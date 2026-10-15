namespace OuLive.Synth;

/// <summary>
/// **已渲染未提交暂存**的只读取数口（K3 §12 裁K3 · P2「暂存优先、重放只在真回跳」）。
/// 引擎侧的真身是每个 voice 的 <c>PositionRingBuffer</c>（M0-12 主路径）；
/// 尖峰侧用同一接口注入一个"参考实现的暂存"，以证明"回跳可被判为可服务、从而免重放"。
/// </summary>
public interface IWindowStaging {
    /// <summary>尝试从暂存取 <c>[samplePos, samplePos + dst.Length)</c>；返回实际写入的样本数。</summary>
    int TryRead(long samplePos, Span<float> dst);
}

/// <summary>
/// **K3 §12 裁K3 · P2 的窗口驱动**（V85 军规：先在尖峰造 + 三项自证全绿，**之后**才晋升到本项目）。
/// 尖峰侧自证（`--k3-driver-selftest`）：① 单调分窗 + 真回跳 == 整段逐位；② 50× 片段重放逐位；
/// ③ 20 s 长音回跳耗时有界；②b 暂存优先（回跳零重放）。
///
/// 语义（与 <c>NoteRenderer.RenderChunkInto</c> 的"可对任意窗口调用"兼容）：
///   · **per-instance 单调游标** <see cref="Cursor"/> = 自上次复位以来**已 Push 的帧数**
///     （核的 <c>SynthCount</c>；每次 <see cref="Render"/> 出口处二者相等，构造见下）；
///   · 请求窗口起点 <c>startFrame &lt; Cursor</c> ⇒ **真回跳** ⇒ <c>Reset()</c> + **从帧 0 重放**
///     （保持"同一输入 ⇒ 逐位同一输出"的纯函数语义）；
///   · **暂存优先**：回跳时若 <see cref="Staging"/> 能整窗供数（引擎里 = 尚未提交的暂存样本），
///     则**不发生重放**（<see cref="StagingServeCount"/> 自增，<see cref="ReplayCount"/> 不动）。
///
/// 为什么正确（构造，不是指标）：核的累加环按**绝对位置**索引、噪声按绝对位置键控
/// （K1c 契约）⇒ 任意前缀之后继续合成 = 整段合成；而 Reset 后从帧 0 重放得到的
/// 又是同一个纯函数值 ⇒ 回跳窗口与"直接整段渲染的同位置切片"逐位相等。
/// </summary>
public sealed class KernelWindowDriver {
    readonly ISynthKernel _kernel;
    readonly int _hop;
    readonly Func<int, PFrame> _frameAt;
    readonly int _frameCount;
    readonly float[] _discard;
    readonly PFrame[] _one = new PFrame[1];

    int _pushed;      // 已 Push 的帧数（Reset 后从 0 起）
    long _emitted;    // 已从核吐出的样本数

    /// <summary>每次向核 Push 的帧块（默认 64；越小越省队列内存、越大越少调用）。</summary>
    public int PushBlock = 64;

    /// <summary>回跳时优先查的暂存（null = 不查，一律重放）。</summary>
    public IWindowStaging? Staging;

    /// <summary>真回跳（Reset + 从 0 重放）次数。</summary>
    public long ReplayCount { get; private set; }
    /// <summary>回跳被暂存免掉的次数（= P2「暂存优先」生效计数）。</summary>
    public long StagingServeCount { get; private set; }
    /// <summary>本驱动的 <see cref="Render"/> 调用次数 / 其中触发的 Reset 次数。</summary>
    public long WindowCount { get; private set; }
    /// <summary>累计 Push 的帧数（重放会让它超过 <see cref="MaxCursor"/>）。</summary>
    public long TotalPushedFrames { get; private set; }
    /// <summary>游标历史最大值（= 该实例干过的"最深"位置）。</summary>
    public int MaxCursor { get; private set; }
    /// <summary>最近一次重放的耗时（ms），供 R3 首音预算用。</summary>
    public double LastReplayMs { get; private set; }

    /// <summary>单调游标（已 Push 的帧数）。</summary>
    public int Cursor => _pushed;

    public KernelWindowDriver(ISynthKernel kernel, Func<int, PFrame> frameAt, int frameCount, int hop,
            int pushBlock = 64, IWindowStaging? staging = null) {
        _kernel = kernel;
        _frameAt = frameAt;
        _frameCount = frameCount;
        _hop = hop;
        PushBlock = Math.Max(1, pushBlock);
        Staging = staging;
        _discard = new float[Math.Max(hop * 4, 8192)];
    }

    void EnsurePushed(int upToExclusive) {
        upToExclusive = Math.Min(upToExclusive, _frameCount);
        while (_pushed < upToExclusive) {
            // **逐帧 Push**（不是先填一块再 Push）：帧供给方允许返回**同一个复用实例**
            // （引擎侧的 FrameAt 复用 PFrame + 行缓冲以做到热路径零分配），
            // 若把 n 个引用塞进一个数组再 Push，核只会拷到最后一帧 ⇒ 必须先物化再拷。
            // Push 内部立即拷贝 Sp，所以"逐帧 Push"与"整块 Push"对核的状态**完全等价**。
            _one[0] = _frameAt(_pushed);
            _kernel.Push(_one);
            _pushed++;
            TotalPushedFrames++;
            if (_pushed > MaxCursor) MaxCursor = _pushed;
        }
    }

    /// <summary>
    /// 渲染帧窗口 <c>[startFrame, startFrame + count)</c> 对应的 <c>count*hop</c> 个样本。
    /// 返回实际写出的样本数。回跳时按上述语义复位/重放（或由暂存免掉）。
    /// </summary>
    public int Render(int startFrame, int count, Span<float> dst) {
        if (count <= 0) return 0;
        int len = count * _hop;
        if (dst.Length < len) throw new ArgumentException($"目标缓冲太小：需要 {len}，实际 {dst.Length}");
        WindowCount++;

        if (startFrame < _pushed) {
            // ---- 回跳：先看暂存（M0-12 主路径），能整窗供数就不重放
            if (Staging != null && Staging.TryRead((long)startFrame * _hop, dst.Slice(0, len)) >= len) {
                StagingServeCount++;
                return len;
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _kernel.Reset();
            _pushed = 0;
            _emitted = 0;
            ReplayCount++;
            // 重放：帧 0..startFrame+count-1 全部重 Push
            EnsurePushed(startFrame + count);
            int w0 = Pump(startFrame, len, dst);
            sw.Stop();
            LastReplayMs = sw.Elapsed.TotalMilliseconds;
            return w0;
        }

        EnsurePushed(startFrame + count);
        return Pump(startFrame, len, dst);
    }

    int Pump(int startFrame, int len, Span<float> dst) {
        long a = (long)startFrame * _hop;
        long target = a + len;
        int written = 0;
        while (_emitted < target) {
            if (_emitted < a) {
                int want = (int)Math.Min(_discard.Length, a - _emitted);
                int got = _kernel.Render(_discard.AsSpan(0, want));
                if (got == 0) break;              // 特征不够（不应发生：已 EnsurePushed）
                _emitted += got;
            } else {
                int off = (int)(_emitted - a);
                int want = (int)Math.Min(len - off, target - _emitted);
                int got = _kernel.Render(dst.Slice(off, want));
                if (got == 0) break;
                _emitted += got;
                written += got;
            }
        }
        return written;
    }
}
