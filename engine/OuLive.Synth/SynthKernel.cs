namespace OuLive.Synth;

/// <summary>
/// 两核共用的流式骨架。所有"构造性质"都在这里一次性定死：
///
/// 1. **帧按序合成，贡献只落进"绝对位置索引"的累加环**：帧 i 的贡献只写
///    <c>[i*hop, …)</c>，于是"位置 &lt; 已合成帧数*hop"的样本一旦写定就不再被改 ⇒
///    **分块渲染与整段渲染逐位一致**（不是指标，是构造：同一位置被同一个帧序列以同一顺序累加）。
/// 2. **噪声按全局 <see cref="PFrame.FrameIndex"/> 键控**（见 Dsp.cs 的 Hash.Mix）⇒ 与块边界无关。
/// 3. **热路径零分配/零异常/零锁**：队列、累加环、滤波器缓冲全部预分配；
///    异常帧（f0/ap 非有限、频谱长度不对、浊音帧全零包络）**置静音 + 计数**，不抛异常。
/// </summary>
public abstract class SynthKernel : ISynthKernel {
    /// <summary>帧栅格的**基元投影**（K3 §12 裁K3 · P1(b)）：本类**不再持有 <c>RenderConfig</c>**
    /// （那会把核钉死在对 <c>OuLive.Render</c> 的依赖上）。构造时把三个数**显式解构**进来，
    /// 之后只读；数值与语义与原来读 <c>cfg.SampleRate/HopSize/SpSize</c> **逐位相同**。</summary>
    protected readonly int Fs;
    protected readonly int Hop;
    protected readonly int SpSize;
    /// <summary>全局谱标定常数（把 |H| 拉到 O(1)，不影响帧间动态；电平校准仍按 §3.3 走）。</summary>
    protected readonly double SpScale;
    protected readonly ulong Seed;

    /// <summary>输出增益（电平校准系数；由 CLI 在标定后写一次，之后只读）。</summary>
    public double Gain = 1.0;

    /// <summary>降级帧计数（异常帧置零，正常帧数不减少）。</summary>
    public long DegradedFrameCount { get; private set; }
    /// <summary>诊断：频谱里出现的非有限值个数（清音帧的包络在 worldline 里可能是 NaN）。</summary>
    public long NonFiniteSpCount { get; private set; }

    // ---- 帧队列（环形，PFrame 实例预分配并复用 ⇒ Push 不分配）
    PFrame[] _queue = [];
    float[] _spStore = [];
    bool[] _degraded = [];
    int _cap, _head, _count;

    // ---- 时间轴
    /// <summary>已合成帧数（0..）。</summary>
    protected int SynthCount { get; private set; }
    long _flushed;          // 下一个待吐出样本的绝对位置

    // ---- 累加环（绝对位置索引）
    readonly float[] _acc;
    readonly int _accMask;

    /// <summary>合成帧 i 时需要"已推送"的额外帧数（本尖峰两核都是 0：核 B 的帧间插值用**滞后**口径，见 HarmonicKernel）。</summary>
    protected virtual int LookaheadFrames => 0;

    protected readonly double[] _spWork;   // 当前帧的（已 sanitize 的）幅度谱

    /// <summary>最小相位滤波器构造（卷积用频响见 <see cref="FilterRe"/>/<see cref="FilterIm"/>；谐波初相见 <see cref="MpRe"/>）。</summary>
    internal readonly MinPhaseFilter Mp;
    /// <summary>Hann 窗 OLA 段（激励 → 滤波 → OLA）。</summary>
    internal readonly OlaSegment Ola;
    /// <summary>滤波器构造的工作谱（SpSize）：sp × SpScale，DC 置零。</summary>
    internal readonly double[] Amp;

    internal double[] FilterRe => Mp.HwRe;
    internal double[] FilterIm => Mp.HwIm;
    internal double[] MpRe => Mp.MpRe;
    internal double[] MpIm => Mp.MpIm;

    protected SynthKernel(int sampleRate, int hopSize, int spSize, ulong seed, int capacityFrames,
            double spScale = 1.0, int accCapacity = 8192) {
        Fs = sampleRate;
        Hop = hopSize;
        SpSize = spSize;
        Seed = seed;
        SpScale = spScale;
        _spWork = new double[SpSize];
        Amp = new double[SpSize];
        Mp = new MinPhaseFilter(2048);
        Ola = new OlaSegment(Hop, MinPhaseFilter.Taps, 2048);
        if ((accCapacity & (accCapacity - 1)) != 0) throw new ArgumentException("累加环容量必须是 2 的幂");
        _acc = new float[accCapacity];
        _accMask = accCapacity - 1;
        EnsureQueueCapacity(Math.Max(4, capacityFrames));
    }

    /// <summary>幅度口径：true = 把 sp 当能量谱（|H| = √sp、谐波幅度 = √能量）。</summary>
    protected abstract bool AmpSqrt { get; }

    /// <summary>把当前帧的幅度谱变成滤波器工作谱（含 DC 置零）并构造最小相位 FIR。</summary>
    protected void BuildFilter() {
        for (int b = 0; b < SpSize; b++) Amp[b] = _spWork[b] * SpScale;
        Amp[0] = 0;      // DC：sp[0] 是直流分量，参与合成会在波形上叠常量偏移（毁掉周期性与 RMS 标定）
        Mp.Build(Amp, AmpSqrt);
    }

    /// <summary>把 A<->加法暴露给 <see cref="OlaSegment"/>（同程序集）。</summary>
    internal void AccAddPublic(long pos, double value) => AccAdd(pos, value);

    public abstract string Name { get; }

    // ------------------------------------------------------------------ 队列
    void EnsureQueueCapacity(int need) {
        if (need <= _cap) return;
        int cap = Math.Max(_cap, 4);
        while (cap < need) cap *= 2;
        var queue = new PFrame[cap];
        var store = new float[(long)cap * SpSize];
        var degraded = new bool[cap];
        for (int i = 0; i < cap; i++) {
            queue[i] = new PFrame { Sp = new ReadOnlyMemory<float>(store, i * SpSize, SpSize) };
        }
        if (_cap > 0) {
            for (int i = 0; i < _count; i++) {
                int from = (_head + i) % _cap;
                queue[i].F0 = _queue[from].F0;
                queue[i].Ap = _queue[from].Ap;
                queue[i].FrameIndex = _queue[from].FrameIndex;
                Array.Copy(_spStore, (long)from * SpSize, store, (long)i * SpSize, SpSize);
                degraded[i] = _degraded[from];
            }
        }
        _queue = queue;
        _spStore = store;
        _degraded = degraded;
        _cap = cap;
        _head = 0;
    }

    public void Push(PFrame[] frames) {
        if (frames == null || frames.Length == 0) return;
        EnsureQueueCapacity(_count + frames.Length);
        foreach (var frame in frames) {
            int slot = (_head + _count) % _cap;
            var dst = _queue[slot];
            dst.F0 = frame.F0;
            dst.Ap = frame.Ap;
            dst.FrameIndex = frame.FrameIndex;
            bool bad = false;
            var sp = frame.Sp.Span;
            if (sp.Length != SpSize) {
                bad = true;
                Array.Clear(_spStore, slot * SpSize, SpSize);
            } else {
                int at = slot * SpSize;
                for (int b = 0; b < SpSize; b++) _spStore[at + b] = sp[b];
            }
            if (!double.IsFinite(frame.F0) || frame.F0 < 0) bad = true;
            if (!double.IsFinite(frame.Ap) || frame.Ap < 0) bad = true;
            _degraded[slot] = bad;
            _count++;
        }
    }

    // ------------------------------------------------------------------ 渲染
    public int Render(Span<float> dst) {
        int written = 0;
        while (written < dst.Length) {
            long finalized = (long)SynthCount * Hop;      // 帧 0..SynthCount-1 已合成 ⇒ 这些位置写定
            if (_flushed < finalized) {
                int n = (int)Math.Min(dst.Length - written, finalized - _flushed);
                Flush(dst.Slice(written, n), _flushed, n);
                _flushed += n;
                written += n;
                continue;
            }
            if (_count <= LookaheadFrames) break;          // 特征还不够，交还控制权
            SynthesizeNext();
        }
        return written;
    }

    void Flush(Span<float> dst, long pos, int n) {
        for (int i = 0; i < n; i++) {
            int slot = (int)((pos + i) & _accMask);
            float v = _acc[slot];
            _acc[slot] = 0f;
            dst[i] = (float)(v * OutputScale(pos + i) * Gain);
        }
    }

    /// <summary>逐位置的输出缩放（核 A 的 30 ms 渐入挂在这里；核 B 恒为 1）。</summary>
    protected virtual double OutputScale(long position) => 1.0;

    void SynthesizeNext() {
        int slot = _head;
        var frame = _queue[slot];
        long pos = (long)SynthCount * Hop;

        // ① 幅度谱：拷贝 + sanitize（非有限/负值 → 0；这是"置零降级"的一半）
        int at = slot * SpSize;
        bool allZero = true;
        int nonFinite = 0;
        for (int b = 0; b < SpSize; b++) {
            double v = _spStore[at + b];
            if (!double.IsFinite(v)) {
                nonFinite++;
                v = 0;
            } else if (v < 0) {
                v = 0;
            }
            _spWork[b] = v;
            if (v > 0) allZero = false;
        }
        if (nonFinite > 0) NonFiniteSpCount += nonFinite;

        bool voiced = frame.F0 > SynthConstants.VoicedF0Floor;
        bool degraded = _degraded[slot] || (voiced && allZero);

        if (!degraded) {
            SynthesizeFrame(frame.FrameIndex, pos, frame.F0, frame.Ap);
        } else {
            DegradedFrameCount++;               // 静音降级：帧仍然占满它的 hop（长度不变）
        }

        SynthCount++;
        _head = (_head + 1) % _cap;
        _count--;
    }

    /// <summary>
    /// 合成第 <paramref name="frameIndex"/> 帧（绝对位置 <paramref name="pos"/> = frameIndex*hop）。
    /// 幅度谱在 <see cref="_spWork"/>。**禁止分配/异常/锁**；写进累加环用 <see cref="AccAdd"/>。
    /// </summary>
    protected abstract void SynthesizeFrame(int frameIndex, long pos, double f0, double ap);

    /// <summary>
    /// 把一个样本加到绝对位置 <paramref name="pos"/>（float 累加，顺序固定 ⇒ 逐位可复现）。
    /// </summary>
    protected void AccAdd(long pos, double value) {
        int slot = (int)(pos & _accMask);
        _acc[slot] = (float)(_acc[slot] + value);
    }

    /// <summary>绝对位置 <paramref name="pos"/> 上的原始值（诊断用，不修改）。</summary>
    protected float AccPeek(long pos) => _acc[(int)(pos & _accMask)];

    // ------------------------------------------------------------------ 复位
    public void Reset() {
        SynthCount = 0;
        _flushed = 0;
        _head = 0;
        _count = 0;
        DegradedFrameCount = 0;
        NonFiniteSpCount = 0;
        Array.Clear(_acc);
        ResetState();
    }

    /// <summary>核内流式状态（相位/游标/包络斜坡/RNG 游标）复位。</summary>
    protected virtual void ResetState() => Ola.Reset();

    public virtual void Dispose() { }
}
