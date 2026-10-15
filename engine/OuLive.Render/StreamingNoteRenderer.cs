using System.Buffers;

namespace OuLive.Render;

/// <summary>
/// 把一个 <see cref="NoteRenderer"/> 变成"可流式推进"的渲染器，并在块与块之间做**相位对齐 + 交叉淡化**。
///
/// 为什么需要它（M0-10 实测）：WORLD 的 <c>WorldSynthesis</c> 每次调用都把激励相位从调用起点重新开始，
/// 所以"分块合成"与"整段合成"的波形并不等价，直接拼接会在每个块边界留下台阶
/// （实测突跳 3.03x 局部正常跳变 → 每块一次的咔哒）。
///
/// 交叉淡化不足以解决问题：两块之间的相位差在一个块内**基本恒定**，等功率或线性斜坡都会在
/// 交叉中点发生相消（实测帧能量差 40.7% / 33.8%，听感是每块一次的"打嗝"）。
/// 正确做法是先**把相位对齐**：
///   · 块之间的相位错位等价于激励脉冲串的一个时间平移（对所有谐波同时成立）；
///   · 于是在 ±半个基音周期内做互相关，估计出平移量，对留着的尾巴做分数延迟对齐；
///   · 对齐之后两块近似相干，用**线性**斜坡交叉淡化即可保持幅度恒定。
///
/// 记账方式（关键：**不回改已经写出的样本**）：
///   · 每次 <see cref="RenderNext"/> 多渲染尾部 <c>CrossfadeFrames</c> 帧，但**先不写出**，留作 pending；
///   · 下一次调用把"对齐后的 pending 淡出"与"新块头部淡入"相加后写出；
///   · 因此写出序列连续，且每个块边界被一小段交叉淡化缝起来。
/// 代价：写出前沿比渲染前沿滞后 <c>CrossfadeFrames</c> 帧（默认 1 帧 = 10 ms），在渲染前瞻预算内。
///
/// 线程模型：非线程安全；只应由渲染线程顺序调用（每个音符一个实例）。
/// </summary>
public sealed class StreamingNoteRenderer : IDisposable {
    readonly NoteRenderer _note;
    readonly int _hop;
    readonly int _sampleRate;
    readonly float[] _pending;   // 上一块留下的尾巴（raw，未加斜坡）
    readonly float[] _aligned;   // 相位对齐后的尾巴（复用，避免每块分配）

    int _pendingCount;
    long _pendingPos = -1;
    int _nextChunkFrame;

    /// <summary>上一个块边界估计出的相位平移（样本，分数），用于诊断。</summary>
    public double LastAlignmentLag { get; private set; }

    public StreamingNoteRenderer(NoteRenderer note, int crossfadeFrames = 1) {
        if (crossfadeFrames < 0) throw new ArgumentOutOfRangeException(nameof(crossfadeFrames));
        _note = note;
        CrossfadeFrames = crossfadeFrames;
        _hop = note.Config.HopSize;
        _sampleRate = note.Config.SampleRate;
        _pending = new float[Math.Max(1, crossfadeFrames * _hop)];
        _aligned = new float[_pending.Length];
    }

    public NoteRenderer Note => _note;
    public int CrossfadeFrames { get; }

    /// <summary>交叉淡化用等功率（sin/cos）斜坡而不是线性斜坡。相位对齐做得好时线性更准；</summary>
    /// <remarks>残留相位差较大时等功率更能压住能量起伏。默认线性（见 docs/04-verification.md 的实测对比）。</remarks>
    public static bool UseEqualPowerRamp { get; set; } = true;
    public int CrossfadeSamples => _pending.Length;

    /// <summary>已经渲染到的音符帧位置。</summary>
    public int RenderedFrames => _nextChunkFrame;

    /// <summary>已经写出到的位置（相对音符起点的样本数）。</summary>
    public long EmittedUpToSample { get; private set; }

    public bool IsRendered => _nextChunkFrame >= _note.Frames;
    public bool HasPending => _pendingCount > 0;

    /// <summary>
    /// 渲染下一个块。<paramref name="chunkFrames"/> 是本块的**总帧数**（含重叠部分），
    /// 实际推进 <c>chunkFrames - CrossfadeFrames</c> 帧。
    /// 写出的样本通过 <paramref name="sink"/>(相对音符起点的绝对样本位置, 样本) 交出。
    /// </summary>
    public bool RenderNext(int chunkFrames, Action<long, ReadOnlySpan<float>> sink, RenderScratch? scratch = null) {
        if (_nextChunkFrame >= _note.Frames) return false;
        if (chunkFrames <= 0) throw new ArgumentOutOfRangeException(nameof(chunkFrames));

        int count = Math.Min(chunkFrames, _note.Frames - _nextChunkFrame);
        int rawLen = count * _hop;
        long pos = (long)_nextChunkFrame * _hop;

        float[] raw = ArrayPool<float>.Shared.Rent(rawLen);
        float[] output = ArrayPool<float>.Shared.Rent(rawLen);
        try {
            _note.RenderChunkInto(_nextChunkFrame, count, raw.AsSpan(0, rawLen), scratch);

            int hold = Math.Min(_pending.Length, rawLen);
            int writeLen = rawLen - hold;
            int join = Math.Min(_pendingCount, rawLen);

            Array.Copy(raw, output, rawLen);
            if (join > 8) {
                AlignPending(join, raw.AsSpan(0, rawLen));
                for (int i = 0; i < join; i++) {
                    double t = (double)i / join;
                    if (UseEqualPowerRamp) {
                        double fadeIn = Math.Sin(t * Math.PI / 2);
                        double fadeOut = Math.Cos(t * Math.PI / 2);
                        output[i] = (float)(_aligned[i] * fadeOut + raw[i] * fadeIn);
                    } else {
                        output[i] = (float)(_aligned[i] * (1.0 - t) + raw[i] * t);
                    }
                }
            }

            if (writeLen > 0) {
                // 保存新的尾巴（raw，不加斜坡；斜坡在下一次写出时施加）
                Array.Copy(raw, writeLen, _pending, 0, hold);
                _pendingCount = hold;
                _pendingPos = pos + writeLen;
                // **关键**：下一块从"本块写出的末尾"开始，这样它的头部正好压住刚留下的尾巴。
                _nextChunkFrame += count - CrossfadeFrames;
                sink(pos, output.AsSpan(0, writeLen));
                EmittedUpToSample = pos + writeLen;
            } else {
                // 退化情形（剩余帧不足一个交叉淡化长度）：整块写出，之后不再留尾巴
                _pendingCount = 0;
                _pendingPos = pos + rawLen;
                _nextChunkFrame += count;
                sink(pos, output.AsSpan(0, rawLen));
                EmittedUpToSample = pos + rawLen;
            }
            return true;
        } finally {
            ArrayPool<float>.Shared.Return(raw);
            ArrayPool<float>.Shared.Return(output);
        }
    }

    /// <summary>
    /// 把 pending 尾巴在 ±半个基音周期内平移，使其与新块头部相关性最大（= 相位对齐）。
    /// 这么做不会改变时间轴：pending 只用于这一处交叉淡化，平移量 ≤ 半个周期（约 1–5 ms）。
    /// </summary>
    void AlignPending(int join, ReadOnlySpan<float> raw) {
        LastAlignmentLag = 0;
        double f0 = _note.F0At(_nextChunkFrame);
        if (f0 <= NoteSpec.VoicedF0Floor) {
            // 清音：没有周期相位可对齐，直接线性淡化
            _pending.AsSpan(0, join).CopyTo(_aligned);
            return;
        }
        int period = (int)Math.Round(_sampleRate / f0);
        int maxLag = Math.Min(Math.Max(1, period / 2), join / 2);

        int bestLag = 0;
        double bestScore = double.NegativeInfinity;
        for (int lag = -maxLag; lag <= maxLag; lag++) {
            // 归一化互相关（NCC）：不同 lag 下参与比较的样本数不同，
            // 不做归一化会让估计器系统性偏向 lag=0（实测导致大块长下对齐失效、边界突跳 3.28x）。
            double dot = 0, energyA = 0, energyB = 0;
            int from = Math.Max(0, -lag);
            int to = Math.Min(join, _pendingCount - lag);
            for (int i = from; i < to; i++) {
                double a = _pending[i + lag];
                double b = raw[i];
                dot += a * b;
                energyA += a * a;
                energyB += b * b;
            }
            double denom = Math.Sqrt(energyA * energyB);
            double score = denom > 1e-12 ? dot / denom : double.NegativeInfinity;
            if (score > bestScore) {
                bestScore = score;
                bestLag = lag;
            }
        }

        // 分数延迟，而且**平移量在交叉淡化区间内从 0 线性增长到 bestLag**：
        //   · i=0 处偏移为 0 → 与上一块已经写出的最后样本严格连续，不会造出台阶
        //     （曾经用整体平移，实测在音符末尾制造了 3.28x 的突跳）；
        //   · i=join 处偏移 = bestLag → 与新块头部相位对齐，交叉淡化不会相消。
        // 代价是这 10 ms 内做了极小的时域伸缩（≤ 半个基音周期），听感上等价于微小的相位滑动。
        for (int i = 0; i < join; i++) {
            double offset = bestLag * (double)i / Math.Max(1, join - 1);
            double index = i + offset;
            int i0 = (int)index;
            double frac = index - i0;
            if (i0 >= 0 && i0 + 1 < _pendingCount) {
                _aligned[i] = (float)(_pending[i0] * (1.0 - frac) + _pending[i0 + 1] * frac);
            } else {
                _aligned[i] = _pending[Math.Clamp(i0, 0, _pendingCount - 1)];
            }
        }
        LastAlignmentLag = bestLag;
    }

    /// <summary>音符结束时写出最后留着的尾巴（线性淡出，天然去咔哒）。</summary>
    public void Flush(Action<long, ReadOnlySpan<float>> sink) {
        if (_pendingCount <= 0) return;
        float[] output = ArrayPool<float>.Shared.Rent(_pendingCount);
        try {
            for (int i = 0; i < _pendingCount; i++) {
                double t = (double)i / _pendingCount;
                output[i] = (float)(_pending[i] * (1.0 - t));
            }
            sink(_pendingPos, output.AsSpan(0, _pendingCount));
            EmittedUpToSample = _pendingPos + _pendingCount;
            _pendingCount = 0;
        } finally {
            ArrayPool<float>.Shared.Return(output);
        }
    }

    public void Dispose() { }
}
