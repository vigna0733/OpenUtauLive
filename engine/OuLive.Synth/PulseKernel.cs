namespace OuLive.Synth;

/// <summary>
/// 核 A（对照）：最小相位脉冲声码器。任务书 §4.1：
///   每帧 log|sp| → 倒谱法最小相位频响 → 1024 tap FIR（窗化）→
///   激励（按 f0 周期的单样本脉冲串 ±0.1% 抖动 + 噪声）过**同一**滤波器 → Hann 窗 OLA（hop 同帧网格）。
///
/// 与任务书不一致之处（逐条列在报告的"契约偏差表"）：
///   · D1 幅度口径：默认 sqrt（|H| = √sp）；字面口径 `--amp-convention sum` 可复现；
///   · D2/D18（**R3b 物理电平标定**）：`|H| = √sp`（去掉非因果 SpScale），脉冲串幅度
///     c = T·√(B·(1−ap)/N)、噪声方差 = ap —— 两核共用"线幅度基准" A_k = 2·√(S_k/N)，
///     推导见 <see cref="PulseAmp"/>；
///   · D14 sp[0]（DC）不参与合成（否则会在波形上叠常量偏移）。
/// Hann 窗 OLA 的可见性：激励流按绝对位置键控（重叠窗看到同一批样本）⇒ Σ(Hann)=1 精确重建
/// 整条激励流，滤波器在重叠窗里被平滑插值（无帧率调制）。实现见 <see cref="OlaSegment"/>。
/// </summary>
public sealed class PulseKernel : SynthKernel {
    readonly int _fadeSamples;

    double _nextPulse;

    public PulseKernel(int sampleRate, int hopSize, int spSize, ulong seed, int capacityFrames,
            double spScale = 1.0, bool ampSqrt = false)
            : base(sampleRate, hopSize, spSize, seed, capacityFrames, spScale) {
        _ampSqrt = ampSqrt;
        _fadeSamples = (int)(Fs * 0.030);       // 30 ms 渐入（仅整段起点）
    }

    readonly bool _ampSqrt;
    protected override bool AmpSqrt => _ampSqrt;

    public override string Name => "pulse";

    /// <summary>抖动幅度（任务书 §4.1：±0.1%，可设 0 关闭）。</summary>
    public double Jitter = 0.001;
    /// <summary>白噪声开关（关闭时只用脉冲串，便于定位）。</summary>
    public bool NoiseEnabled = true;

    /// <summary>±2 bin 带 = 2·2+1 = 5 个 bin（核 B 的带内功率和口径；核 A 用它把"带内功率"折算回"每 bin 幅度"）。</summary>
    const int BandBins = 5;

    /// <summary>
    /// **R3b 物理电平标定（核 A）**——推导见类注释；脉冲串单样本脉冲的幅度 c。
    ///
    ///   · 分析 FFT 用 WORLD 的单位能量窗（Σw²=1，见 cheap_trick 的 window 归一）；
    ///   · 一个幅度 A_k 的谐波，其双边瓣能量 = 2·S_k（S_k = ±2 bin 带内功率和），
    ///     由 Parseval  Σ_b|X_b|² = N·Σ_n|x_n w_n|²  得  2·S_k = N·(A_k²/2)
    ///     ⇒ 线幅度 A_k = 2·√(S_k/N)（这就是两核共同的"线幅度基准"）；
    ///   · 核 A 用"周期 T 的单样本脉冲串（幅度 c）× 最小相位滤波器 |H|=√sp"实现同一谐波：
    ///     脉冲串第 k 次线（滤波前）幅度 = 2c/T ⇒ 滤波后 = (2c/T)·√sp(f_k)，令它 = A_k；
    ///     又因平滑包络在该带内 S_k ≈ B·sp(f_k)（B = 带内 bin 数）⇒ c = T·√(B·(1−ap)/N)。
    ///   （既不是数据反推的常数，也不依赖整段统计——只用 fs/f0、N、B 与 ap。）
    /// </summary>
    double PulseAmp(double f0, double ap) {
        double a = Math.Clamp(ap, 0.0, 0.99);
        double t = f0 > 20 ? Fs / f0 : Fs / 20.0;
        int n = 2 * (SpSize - 1);          // FFT 长度
        return t * Math.Sqrt(BandBins * (1.0 - a) / n);
    }

    int FftLen => 2 * (SpSize - 1);

    protected override void ResetState() {
        base.ResetState();
        _nextPulse = 0;
    }

    protected override double OutputScale(long position) =>
        position < _fadeSamples ? (position + 1) / (double)_fadeSamples : 1.0;

    protected override void SynthesizeFrame(int frameIndex, long pos, double f0, double ap) {
        BuildFilter();
        double c = PulseAmp(f0, ap);

        // ---- 激励窗（长度 2*hop）：前半属于本帧、后半属于下一帧（同一批样本 ⇒ 重叠窗一致）
        Array.Clear(Ola.Exc);
        EmitPulses(f0, pos, c);

        // ---- R3b：非周期路与**同一基**标定 —— 噪声输出功率 = ap/(1−ap) × 周期路输出功率。
        // 与核 B 同一套（`σ² = ap/(1−ap)·周期功率·N/Σ|H|²`）；周期路输出功率由
        // 脉冲串第 k 线（±对，幅度 (2c/T)·|H(f_k)|）求出：Σ_k (2c²/T²)·|H(f_k)|²。
        // 这样两路的公共基准都是"谐波线幅度 A_k = 2·√(S_k/N)"，噪声/周期比恰为 ap/(1−ap)。
        if (NoiseEnabled && f0 > 20.0) {
            double a = Math.Clamp(ap, 0.0, 0.99);
            double t = Fs / f0;
            double[] hre = FilterRe, him = FilterIm;
            double hper = 0;
            int n = FftLen;
            for (int k = 1; k * f0 < Fs / 2.0; k++) {
                int b = (int)Math.Round(k * f0 * n / (double)Fs);
                if (b < 0) b = 0; if (b > n - 1) b = n - 1;
                hper += hre[b] * hre[b] + him[b] * him[b];
            }
            hper *= 2.0 * c * c / (t * t);
            double filtEnergy = 0;
            for (int b = 0; b < n; b++) filtEnergy += hre[b] * hre[b] + him[b] * him[b];
            double sigma2 = a / (1 - a) * hper * n / Math.Max(1e-30, filtEnergy);
            double scale = Math.Sqrt(3.0 * sigma2);      // 均匀分布，方差 = 1/3
            Ola.AddNoise(scale, 0, Hop, Seed, frameIndex);
            Ola.AddNoise(scale, Hop, Hop, Seed, frameIndex + 1);
        }

        Ola.AddTo(this, pos);
    }

    /// <summary>
    /// 脉冲串：按 f0 周期的单样本脉冲（±0.1% 抖动）。**R1 修复**：抖动键 = 脉冲的
    /// <b>绝对输出位置</b>（<c>pos + 局部位置</c>），是位置的纯函数 ⇒ 相邻帧窗口重叠区
    /// 看到的脉冲位置集合逐位相同（自检见 <see cref="DebugPulsePositions"/>）。
    /// 持久游标每帧只推进自身的 hop；窗的后半（属于下一帧的 hop）用**同一绝对位置公式**生成。
    /// </summary>
    void EmitPulses(double f0, long pos, double amp) {
        if (!(f0 > 20.0)) {
            _nextPulse = 0;      // 清音：脉冲串相位归零（下一段浊音从帧起点重新起）
            return;
        }
        double period = Fs / f0;
        double p = _nextPulse;
        int guard = 0;
        while (p < Hop && guard++ < 4096) {
            int at = (int)Math.Round(p);
            Ola.AddPulse(at, amp);
            p += period * (1.0 + Jitter * (2.0 * Hash.Unit(Seed, pos + at) - 1.0));
        }
        _nextPulse = p;
        double q = p;
        guard = 0;
        while (q < Ola.W && guard++ < 4096) {
            int at = (int)Math.Round(q);
            Ola.AddPulse(at, amp);
            q += period * (1.0 + Jitter * (2.0 * Hash.Unit(Seed, pos + at) - 1.0));
        }
        _nextPulse = p - Hop;      // 下一帧的窗相对它自己的起点
    }

    /// <summary>
    /// **R1 自检**：按真实发射路径推进一帧（只生成激励、不卷积），返回窗口内脉冲的
    /// **绝对输出位置**（升序）。读的是 <see cref="EmitPulses"/> 真实写进 <c>Ola.Exc</c> 的样本
    /// ⇒ 与热路径同源、不会脱钩（调用方需保证本次不掺噪声：本方法只调 EmitPulses）。
    /// </summary>
    public int[] DebugPulsePositions(double f0, long pos) {
        Array.Clear(Ola.Exc);
        EmitPulses(f0, pos, 1.0);       // 幅度与位置无关（自检只比位置集合）
        var list = new List<int>();
        for (int i = 0; i < Ola.W; i++) {
            if (Ola.Exc[i] != 0.0) list.Add((int)(pos + i));
        }
        return list.ToArray();
    }

    /// <summary>包络拟合自检（报告用）：对当前帧的幅度谱量 ‖目标 − 实际响应‖（dB）。</summary>
    public (double WeightedRmsDb, double MaxDb, double WorstBin, double BadEnergyShare) EnvelopeFitCheck(ReadOnlySpan<float> sp) {
        for (int b = 0; b < SpSize; b++) {
            double v = sp[b];
            if (!double.IsFinite(v) || v < 0) v = 0;
            Amp[b] = v * SpScale;
        }
        Amp[0] = 0;
        Mp.Build(Amp, AmpSqrt);
        var target = new double[SpSize];
        for (int b = 0; b < SpSize; b++) target[b] = AmpSqrt ? Math.Sqrt(Amp[b]) : Amp[b];
        return Mp.SelfCheck(target);
    }

    public override void Dispose() { }
}
