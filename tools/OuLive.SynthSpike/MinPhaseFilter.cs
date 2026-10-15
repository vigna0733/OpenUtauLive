namespace OuLive.SynthSpike;

/// <summary>
/// 最小相位频响构造（两核共用）：
///   log|A(f)| → 倒谱 → 最小相位倒谱 → 最小相位复频响 → 时域冲激响应（截前 1024 tap，尾部窗化）。
///
/// 任务书 §4.1 的"倒谱法构造最小相位频响 → 截取 1024 tap FIR（窗化）"就是这条链；
/// §4.2 的核 B 初相"由同帧最小相位频响在谐波 bin 处取辐角"直接用这里保留的复频响
/// （<see cref="MpRe"/>/<see cref="MpIm"/>，未截断的那一份 —— 那才是"最小相位频响"本身）。
///
/// 本类**不含任何分配**：所有缓冲在构造时一次分配，<see cref="Build"/> 是纯计算。
/// </summary>
internal sealed class MinPhaseFilter {
    /// <summary>FIR 长度（任务书 §3.3：min-phase FIR 1024 tap）。</summary>
    public const int Taps = 1024;
    /// <summary>尾部窗化长度：只有最后 128 tap 做余弦渐落，主体保持原响应（避免把包络抹平）。</summary>
    const int TaperTaps = 128;

    public readonly int FftSize;
    public readonly int SpSize;

    readonly Fft _fft;
    readonly double[] _workRe;
    readonly double[] _workIm;
    readonly double[] _hRe;
    readonly double[] _hIm;

    /// <summary>时域 FIR（1024 tap，已窗化）。</summary>
    public readonly double[] H = new double[Taps];
    /// <summary>FIR 的 FFT（2048，与 sp 同一 bin 网格）：既用于卷积，也用于包络拟合自检。</summary>
    public readonly double[] HwRe;
    public readonly double[] HwIm;
    /// <summary>最小相位复频响（非负 bin 0..SpSize-1）—— 核 B 的初相来源。</summary>
    public readonly double[] MpRe;
    public readonly double[] MpIm;

    public MinPhaseFilter(int fftSize = 2048) {
        FftSize = fftSize;
        SpSize = fftSize / 2 + 1;
        _fft = new Fft(fftSize);
        _workRe = new double[fftSize];
        _workIm = new double[fftSize];
        _hRe = new double[fftSize];
        _hIm = new double[fftSize];
        HwRe = new double[fftSize];
        HwIm = new double[fftSize];
        MpRe = new double[SpSize];
        MpIm = new double[SpSize];
    }

    /// <summary>
    /// 由目标幅度谱构造最小相位 FIR。
    /// <paramref name="amp"/> 长度必须 = <see cref="SpSize"/>；非有限值按 1e-30 处理（等价该 bin 静音）。
    /// <paramref name="sqrtDomain"/>=true 时把 amp 当**能量**谱（|H| = √amp），这是 `--amp-convention sqrt`
    /// 的灵敏度对照口径；默认 false = 任务书字面口径（log|sp|）。
    /// </summary>
    public void Build(ReadOnlySpan<double> amp, bool sqrtDomain = false) {
        int n = FftSize, half = n / 2;
        double logScale = sqrtDomain ? 0.5 : 1.0;

        // ① 对数幅度谱（实、偶对称）
        for (int b = 0; b <= half; b++) {
            double m = amp[b];
            if (!double.IsFinite(m) || m < 1e-30) m = 1e-30;
            _workRe[b] = Math.Log(m) * logScale;
            _workIm[b] = 0;
        }
        for (int b = half + 1; b < n; b++) {
            _workRe[b] = _workRe[n - b];
            _workIm[b] = 0;
        }

        // ② 实倒谱
        _fft.Inverse(_workRe, _workIm);

        // ③ 最小相位倒谱（因果化：n=0 保留、1..half-1 加倍、n>half 清零）
        _workRe[0] = _workRe[0];
        for (int i = 1; i < half; i++) _workRe[i] *= 2;
        for (int i = half + 1; i < n; i++) _workRe[i] = 0;
        for (int i = 0; i < n; i++) _workIm[i] = 0;

        // ④ 最小相位复频响 = exp(对数谱)
        _fft.Forward(_workRe, _workIm);
        for (int b = 0; b < n; b++) {
            double mag = Math.Exp(_workRe[b]);
            double ph = _workIm[b];
            _workRe[b] = mag * Math.Cos(ph);
            _workIm[b] = mag * Math.Sin(ph);
        }
        for (int b = 0; b < SpSize; b++) {
            MpRe[b] = _workRe[b];
            MpIm[b] = _workIm[b];
        }

        // ⑤ 时域冲激响应（取实部前 1024 tap，尾部窗化）
        _fft.Inverse(_workRe, _workIm);
        for (int i = 0; i < Taps; i++) H[i] = _workRe[i] * Taper(i);

        // ⑥ 实际参与合成/自检的频响（截断 + 窗化之后的；与 sp 同一 2048 bin 网格）
        Array.Clear(HwRe);
        Array.Clear(HwIm);
        for (int i = 0; i < Taps; i++) HwRe[i] = H[i];
        _fft.Forward(HwRe, HwIm);
    }

    static double Taper(int i) {
        int start = Taps - TaperTaps;
        if (i < start) return 1.0;
        double t = (i - start) / (double)TaperTaps;
        return 0.5 * (1.0 + Math.Cos(Math.PI * t));
    }

    /// <summary>
    /// 叠加校验（任务书 §4.1）：‖目标包络 − 滤波器实际响应‖（dB）。
    /// 目标包络 = 本次构造用的幅度谱；实际响应 = 截断+窗化后 FIR 的 |FFT|。
    /// 权重 = 目标**能量**（t²；幅度谱的平方才是功率）—— 听不见的高频底不许主导数字（R-31 教训），
    /// 同时给出"误差 &gt; 6 dB 的 bin 占多少能量"这一列，避免用最大值误判整体质量。
    /// </summary>
    public (double WeightedRmsDb, double MaxDb, double WorstBin, double BadEnergyShare) SelfCheck(ReadOnlySpan<double> target) {
        double wSum = 0, wSq = 0, max = 0, eSum = 0, eBad = 0;
        int worstBin = 0;
        for (int b = 1; b < SpSize; b++) {
            double t = target[b];
            if (!double.IsFinite(t) || t < 1e-30) continue;
            double mag = Math.Sqrt(HwRe[b] * HwRe[b] + HwIm[b] * HwIm[b]);
            double d = 20 * Math.Log10(Math.Max(mag, 1e-30)) - 20 * Math.Log10(t);
            double w = t * t;                                  // 能量权重
            wSum += w;
            wSq += w * d * d;
            eSum += w;
            if (Math.Abs(d) > 6.0) eBad += w;
            double ad = Math.Abs(d);
            if (ad > max) { max = ad; worstBin = b; }
        }
        return (wSum > 0 ? Math.Sqrt(wSq / wSum) : 0, max, worstBin, eSum > 0 ? eBad / eSum * 100 : 0);
    }
}
