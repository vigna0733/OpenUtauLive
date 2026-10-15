namespace OuLive.Synth;

/// <summary>
/// 核 B（主推）：谐波正弦 + 噪声流式核。任务书 §4.2 逐条：
///   · K = min(⌊13000/f0⌋, 64)；第 k 次谐波幅度 = sp 在**±2 bin 带内的和**；帧间线性插值；
///   · 初相 = 同帧最小相位频响在**谐波 bin 处的辐角**；此后 θ_k += ω_k·dt 连续演化，
///     **帧切换只改 ω，不碰 θ**；
///   · 输出 = Σ a_k·sin θ_k + 噪声路（白噪声 → **功率 = ap/(1−ap) × 谐波路功率** → sp 包络滤波，Hann 窗 OLA）；
///   · 清音帧 f0=0：谐波路静音，**噪声功率 ∝ 谐波路功率 ⇒ 也静音**（按修订后契约的字面口径；见报告 §16 给 K3 的记录）；**浊→清与清→浊边界都做 2 帧幅值斜坡**（R2）。
///
/// 与任务书不一致之处（逐条列在报告的"契约偏差表"）：
///   · D1/D18（**R3b 物理电平标定**）：默认 sqrt —— |H| = √sp，谐波线幅度
///     **A_k = 2·√(S_k/N)**（S_k = ±2 bin 带内功率和，N = 2048；由 Parseval 从 sp 的物理量纲直接推导，
///     见 <c>SynthesizeFrame</c> 内注释）；**M2** 再乘 √(1−ap) 扣掉非周期占比，使总功率 = sp（与核 A 一致）；
///     字面口径 `--amp-convention sum` 可复现；
///   · D4「帧间线性插值」取**滞后**口径（帧 i 的 hop 内从 a_k(i−1) 走到 a_k(i)）—— 接口没有前瞻/结束信号；
///   · D5 θ 的初相在**每次浊音起始**重取一次（清音段谐波路本就静音）；
///   · D14 sp[0]（DC）不参与合成；
///   · D20 噪声路功率随帧、重叠窗做**窗口插值**（时变滤波器 × 单位噪声）。
/// </summary>
public sealed class HarmonicKernel : SynthKernel {
    const int FftSize = 2048;
    const int MaxHarmonics = 64;
    const double HarmonicMaxHz = 13000.0;

    // 谐波状态（索引 1..MaxHarmonics）
    readonly double[] _theta = new double[MaxHarmonics + 1];
    readonly bool[] _thetaValid = new bool[MaxHarmonics + 1];
    readonly double[] _ampPrev = new double[MaxHarmonics + 1];
    readonly double[] _ampCur = new double[MaxHarmonics + 1];
    /// <summary>**R2**：上一次浊音帧的"原始"谐波幅度（不含 _env）——清音斜坡期照它衰减，
    /// 于是 kMax 变 0 时不会整帧直接置零。</summary>
    readonly double[] _raw = new double[MaxHarmonics + 1];

    double _env;                 // 浊/清幅值斜坡（0.5/帧 ⇒ 2 帧斜坡）
    double _lastVoicedF0;        // **R2**：清音斜坡期沿用的最后一次浊音 f0
    readonly bool _ampSqrt;
    protected override bool AmpSqrt => _ampSqrt;

    public HarmonicKernel(int sampleRate, int hopSize, int spSize, ulong seed, int capacityFrames,
            double spScale = 1.0, bool ampSqrt = false)
            : base(sampleRate, hopSize, spSize, seed, capacityFrames, spScale) {
        _ampSqrt = ampSqrt;
    }

    public override string Name => "harmonic";

    /// <summary>噪声路开关（关闭时只有谐波，便于定位）。</summary>
    public bool NoiseEnabled = true;

    protected override void ResetState() {
        base.ResetState();
        Array.Clear(_theta);
        Array.Clear(_thetaValid);
        Array.Clear(_ampPrev);
        Array.Clear(_ampCur);
        Array.Clear(_raw);
        _env = 0;
        _lastVoicedF0 = 0;
    }

    protected override void SynthesizeFrame(int frameIndex, long pos, double f0, double ap) {
        bool voiced = f0 > SynthConstants.VoicedF0Floor;

        // ---- R2：清↔浊 双向 2 帧幅值斜坡（0.5/帧；target=1/0）
        _env = Math.Clamp(voiced ? 1.0 : 0.0, _env - 0.5, _env + 0.5);
        if (voiced) _lastVoicedF0 = f0;

        // 浊音帧用本帧 f0；清音帧若还在斜坡内，用"最后一次浊音 f0"把已有谐波衰减下去
        // （R2：kMax=0 时**不得**直接整帧置零跳过斜坡）。
        double f0Eff = voiced ? f0 : _lastVoicedF0;
        int kMax = (f0Eff > SynthConstants.VoicedF0Floor && _env > 0.0)
            ? Math.Min((int)(HarmonicMaxHz / f0Eff), MaxHarmonics) : 0;

        // ---- 同帧最小相位频响（初相来源 + 噪声路滤波器）
        BuildFilter();
        // **M2 总电平约定**：sp 是**总**功率谱（周期 + 非周期）。核 B 的周期项要先扣掉非周期占比，
        //   谐波线幅度 A_k' = √(1−ap)·A_k（A_k = 2·√(S_k/N)），噪声功率 = ap/(1−ap)×周期功率
        //   ⇒ 总功率 = (1−ap)·sp + ap·sp = sp，与核 A 的 c = T·√(B(1−ap)/N) 完全一致（两核共用"总功率=sp"）。
        double perScale = Math.Sqrt(1.0 - Math.Clamp(ap, 0.0, 0.99));
        for (int k = 1; k <= MaxHarmonics; k++) {
            if (k > kMax) {
                _ampCur[k] = 0;
                _thetaValid[k] = false;       // 消失的谐波下次出现时按新帧的辐角重取初相
                continue;
            }
            int b0 = (int)Math.Round(k * f0Eff * FftSize / (double)Fs);
            if (b0 < 1) b0 = 1;
            if (b0 > SpSize - 1) b0 = SpSize - 1;
            if (voiced) {
                int lo = Math.Max(1, b0 - 2), hi = Math.Min(SpSize - 1, b0 + 2);
                double sum = 0;
                for (int b = lo; b <= hi; b++) sum += Amp[b];       // ±2 bin 带和（= 该谐波带内功率 S_k）
                // **R3b 线幅度基准**（与核 A 共用，推导见类注释）：
                //   sp 是 WORLD 的功率谱（幅度 = √sp）；分析 FFT 用单位能量窗（Σw²=1, cheap_trick），
                //   由 Parseval  Σ_b|X_b|² = N·Σ_n|x_n w_n|²，一个幅度 A_k 的谐波的
                //   双边瓣能量 2·S_k = N·(A_k²/2) ⇒ **A_k = 2·√(S_k/N)**（√2 是"线功率→线幅度"换算）。
                //   这给出的时域功率 Σ_k A_k²/2 直接落在 classic 电平上（不再需要 SpScale 之类的整段常数）。
                _raw[k] = _ampSqrt ? 2.0 * Math.Sqrt(Math.Max(0, sum) / FftSize) * perScale : sum * perScale;
            }
            // 清音斜坡帧：沿用上一次浊音的原始幅度，只让 _env 衰减（R2）
            _ampCur[k] = _raw[k] * _env;
            if (!_thetaValid[k]) {
                _theta[k] = Math.Atan2(MpIm[b0], MpRe[b0]);
                _thetaValid[k] = true;
            }
        }

        // ---- 谐波正弦（θ 连续演化；帧切换只改 ω）
        double dt = 1.0 / Fs;
        double twoPi = 2 * Math.PI;
        for (int n = 0; n < Hop; n++) {
            double t = (n + 1) / (double)Hop;
            double s = 0;
            for (int k = 1; k <= kMax; k++) {
                double a = _ampPrev[k] + (_ampCur[k] - _ampPrev[k]) * t;
                _theta[k] += twoPi * k * f0Eff * dt;
                s += a * Math.Sin(_theta[k]);
            }
            AccAdd(pos + n, s);
        }

        // ---- R3：噪声路功率与谐波路统一 —— 噪声功率 = ap/(1−ap) × 谐波路功率。
        // 谐波路功率 (时域) = Σ_k a_k²/2；又因噪声激励经每帧最小相位 FIR 卷积，
        // 输出功率 = σ²·Σ_n h[n]² = σ²·(Σ_b|H_b|²)/N（Parseval）⇒
        //   σ² = ap/(1−ap) · Σ_k a_k²/2 · N / Σ_b|H_b|²
        // 白噪声用均匀分布（方差 σ² ⇒ 幅度 scale = √(3σ²)）。
        if (NoiseEnabled) {
            double harmPower = 0;
            for (int k = 1; k <= kMax; k++) harmPower += _ampCur[k] * _ampCur[k] * 0.5;
            double filtEnergy = 0;
            double[] hre = FilterRe, him = FilterIm;
            for (int b = 0; b < FftSize; b++) filtEnergy += hre[b] * hre[b] + him[b] * him[b];
            double a = Math.Clamp(ap, 0.0, 0.99);
            double sigma2 = a / (1 - a) * harmPower * FftSize / Math.Max(1e-30, filtEnergy);
            double scale = Math.Sqrt(3.0 * sigma2);
            Array.Clear(Ola.Exc);
            // **K1c 连续噪声流**：激励按**绝对采样位置**逐样本键控（不再是"每帧换 seed 批量造"）。
            // 窗覆盖绝对位置 [pos, pos+2*hop)：前半（属于本帧）位置 pos..pos+hop-1，
            // 后半（属于下一帧）位置 pos+hop..pos+2*hop-1 —— 两半都用**位置的纯函数**取值，
            // 于是相邻帧的重叠窗看到的必然是同一批样本（D3/Σ(Hann)=1 的构造性质保持不变）。
            Ola.AddNoisePositionKeyed(scale, 0, Hop, Seed, pos);
            Ola.AddNoisePositionKeyed(scale, Hop, Hop, Seed, pos + Hop);
            Ola.AddTo(this, pos);
        }

        // ---- 本帧 → 上一帧（滞后插值的口径）
        Array.Copy(_ampCur, _ampPrev, MaxHarmonics + 1);
    }

    public override void Dispose() { }
}
