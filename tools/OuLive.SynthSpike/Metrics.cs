using OuLive.Render;

namespace OuLive.SynthSpike;

/// <summary>
/// 量测（R-31 口径）：谱距离、能量加权分段 LSD、动态包络差、电平校准。
/// 公式与 <c>tools/OuLive.Spike --spectra</c> 同源（能量加权 LSD：`w = max(sa,sb)`，
/// 权重避免"听不见的高频噪声底"主导数字 —— 仓库硬教训 R-31/V12）。
/// 差别只有一处（已进偏差表）：分段按任务书要求用 3 段（≤300 / 300–1500 / &gt;1500 Hz），
/// 且不设 8 kHz 上界（能量权重已把高频底的权重压到可忽略，占比列会把它显式打出来）。
/// </summary>
public static class Metrics {
    /// <summary>两帧幅度谱的 L2 归一化距离（与 NoteRenderer.SpectralDistance 同式）。</summary>
    public static double SpectralDistance(ReadOnlySpan<double> sp, int spSize, int a, int b) {
        double sum = 0, norm = 0;
        long oa = (long)a * spSize, ob = (long)b * spSize;
        for (int i = 0; i < spSize; i++) {
            double x = sp[(int)(oa + i)], y = sp[(int)(ob + i)];
            double d = x - y;
            sum += d * d;
            norm += x * x + y * y;
        }
        return norm > 1e-12 ? Math.Sqrt(sum / norm) : 0;
    }

    /// <summary>[from, to) 内相邻帧谱距离的均值（"典型帧间"）。</summary>
    public static double MeanAdjacentDistance(double[] sp, int spSize, int from, int to) {
        double sum = 0;
        int n = 0;
        for (int i = from + 1; i < to; i++) {
            sum += SpectralDistance(sp, spSize, i - 1, i);
            n++;
        }
        return n > 0 ? sum / n : 0;
    }

    /// <summary>
    /// **音源全有声区典型帧间**（裁1 的新分母）：源分析里所有「相邻两帧都浊音（f0 &gt; <paramref name="f0Floor"/>）」
    /// 的相邻帧谱距离均值。与 <see cref="MeanAdjacentDistance"/>（只取循环区）不同，它覆盖**源片段的全有声区**
    /// —— 循环区由构造给出逐位相同的帧（合成音源的解析地板）⇒ 旧分母退化；全有声区把起音/过渡也计入，
    /// 不再退化为分析器地板（裁定理由见 tasks/K1 §10 裁1）。
    /// </summary>
    public static double MeanAdjacentDistanceVoiced(double[] sp, int spSize, double[] f0, double f0Floor, int from, int to) {
        from = Math.Max(1, from);
        to = Math.Min(to, Math.Min(sp.Length / spSize, f0.Length));
        double sum = 0;
        int n = 0;
        for (int i = from; i < to; i++) {
            if (!(f0[i] > f0Floor) || !(f0[i - 1] > f0Floor)) continue;
            sum += SpectralDistance(sp, spSize, i - 1, i);
            n++;
        }
        return n > 0 ? sum / n : 0;
    }

    /// <summary>逐帧 RMS（窗 = hop，与渲染帧网格对齐）。</summary>
    public static double[] FrameRms(ReadOnlySpan<float> x, int hop, int frames) {
        var rms = new double[frames];
        for (int f = 0; f < frames; f++) {
            int start = f * hop;
            if (start + hop > x.Length) break;
            double sum = 0;
            for (int i = 0; i < hop; i++) {
                double v = x[start + i];
                sum += v * v;
            }
            rms[f] = Math.Sqrt(sum / hop);
        }
        return rms;
    }

    /// <summary>
    /// 电平校准（任务书 §3.3）：kernel 与 classic 在**延音段**的逐帧 RMS 差的 p50（dB）。
    /// 返回 (p50 差 dB, classic 中位 RMS dB, kernel 中位 RMS dB)。
    /// </summary>
    public static (double MedianDiffDb, double ClassicDb, double KernelDb) SustainLevel(
            ReadOnlySpan<float> kernel, ReadOnlySpan<float> classic, int hop, int frames, int fromFrame) {
        var rk = FrameRms(kernel, hop, frames);
        var rc = FrameRms(classic, hop, frames);
        var diffs = new List<double>();
        var kdB = new List<double>();
        var cdB = new List<double>();
        for (int f = Math.Max(0, fromFrame); f < frames; f++) {
            if (rk[f] <= 1e-9 || rc[f] <= 1e-9) continue;
            double kd = 20 * Math.Log10(rk[f]);
            double cd = 20 * Math.Log10(rc[f]);
            kdB.Add(kd);
            cdB.Add(cd);
            diffs.Add(kd - cd);
        }
        return (Median(diffs), Median(cdB), Median(kdB));
    }

    public static double Median(List<double> v) {
        if (v.Count == 0) return 0;
        v.Sort();
        return v[v.Count / 2];
    }

    /// <summary>跨采样率/同级对比的统一量测结果。</summary>
    public sealed class LsdResult {
        public double Correlation;
        public int BestLagFrames;
        public double LevelDb;
        public double EnvDb;
        public double Lsd;
        public double LsdNormalized;
        /// <summary>**B8 显式归一化**：逐帧先扣掉该帧自己的能量加权 mean dB、再求加权 RMS，然后跨帧取均值
        /// （替代 Jensen 近似 <c>√(Lsd² − mean²)</c>；K3 集成前提，K0 §16.2 建议）。</summary>
        public double LsdExplicitNormalized;
        public double F0Cents;
        public int Frames;
        public int VoicedA, VoicedB;
        /// <summary>3 段：≤300 / 300–1500 / &gt;1500 Hz。</summary>
        public readonly double[] BandLevel = new double[3];
        public readonly double[] BandShape = new double[3];
        public readonly double[] BandShare = new double[3];
        public static readonly string[] BandNames = ["≤300 Hz", "300–1500 Hz", ">1500 Hz"];
    }

    /// <summary>
    /// 两段音频的谱保真度（A5）。**两段都重新走 worldline 分析** —— 比的是"听得到的谱包络"，
    /// 不是波形（参数化重合成不重建相位，波形相关没有判别力，见 V4/— Spike 注释）。
    /// </summary>
    public static LsdResult Compare(float[] a, int rateA, float[] b, int rateB) {
        var cfg = RenderConfig.ForSampleRate(rateA);
        Worldline.Analyze(cfg, a, out var f0a, out var spa, out var apa);
        Worldline.Analyze(cfg, b, out var f0b, out var spb, out var apb);
        int spSize = cfg.SpSize;
        int hop = cfg.HopSize;
        var rmsA = FrameRms(a, hop, f0a.Length);
        var rmsB = FrameRms(b, hop, f0b.Length);

        var result = new LsdResult {
            VoicedA = f0a.Count(v => v > 40),
            VoicedB = f0b.Count(v => v > 40),
        };

        int bestLag = 0;
        double bestCorr = double.NegativeInfinity;
        for (int lag = -30; lag <= 30; lag++) {
            double dot = 0, na = 0, nb = 0;
            for (int i = 0; i < rmsA.Length; i++) {
                int j = i + lag;
                if (j < 0 || j >= rmsB.Length) continue;
                dot += rmsA[i] * rmsB[j];
                na += rmsA[i] * rmsA[i];
                nb += rmsB[j] * rmsB[j];
            }
            if (na <= 0 || nb <= 0) continue;
            double corr = dot / Math.Sqrt(na * nb);
            if (corr > bestCorr) {
                bestCorr = corr;
                bestLag = lag;
            }
        }
        result.Correlation = bestCorr;
        result.BestLagFrames = bestLag;

        double levelSum = 0, envSum = 0, f0Sum = 0, lsdSum = 0, meanSum = 0, lsdExplicitSum = 0;
        int levelFrames = 0, envFrames = 0, f0Frames = 0, lsdFrames = 0, meanFrames = 0, lsdExplicitFrames = 0;
        var bandW = new double[3];
        var bandNum = new double[3];
        var bandMean = new double[3];

        for (int i = 0; i < rmsA.Length; i++) {
            int j = i + bestLag;
            if (j < 0 || j >= rmsB.Length) continue;
            if (rmsA[i] > 1e-4 && rmsB[j] > 1e-4) {
                levelSum += 20 * Math.Log10(rmsA[i] / rmsB[j]);
                levelFrames++;
            }
            if (f0a[i] <= 40 || f0b[j] <= 40) continue;
            f0Sum += Math.Abs(1200 * Math.Log2(f0a[i] / f0b[j]));
            f0Frames++;

            double wSum = 0, wNum = 0, wMean = 0;
            for (int bin = 1; bin < spSize; bin += 2) {
                double sa = spa[(long)i * spSize + bin];
                double sb = spb[(long)j * spSize + bin];
                if (!(sa > 1e-12) || !(sb > 1e-12)) continue;
                double d = 10 * Math.Log10(sa) - 10 * Math.Log10(sb);
                double w = Math.Max(sa, sb);
                wNum += w * d * d;
                wMean += w * d;
                wSum += w;
                double hz = (double)bin * rateA / cfg.FftSize;
                int band = hz <= 300 ? 0 : (hz <= 1500 ? 1 : 2);
                bandNum[band] += w * d * d;
                bandMean[band] += w * d;
                bandW[band] += w;
            }
            if (wSum > 0) {
                lsdSum += Math.Sqrt(wNum / wSum);
                meanSum += wMean / wSum;
                lsdFrames++;
                meanFrames++;
                // **B8 显式归一化**：逐帧扣掉该帧 mean 后再求 RMS（与 Jensen 近似的差别就在"逐帧"二字）
                double frameMean = wMean / wSum;
                lsdExplicitSum += Math.Sqrt(Math.Max(0, wNum / wSum - frameMean * frameMean));
                lsdExplicitFrames++;
            }
        }

        result.LevelDb = levelFrames > 0 ? levelSum / levelFrames : 0;
        double levelDb = result.LevelDb;
        for (int i = 0; i < rmsA.Length; i++) {
            int j = i + bestLag;
            if (j < 0 || j >= rmsB.Length) continue;
            if (rmsA[i] <= 1e-4 || rmsB[j] <= 1e-4) continue;
            envSum += Math.Abs(20 * Math.Log10(rmsA[i] / rmsB[j]) - levelDb);
            envFrames++;
        }
        result.EnvDb = envFrames > 0 ? envSum / envFrames : double.NaN;
        result.Lsd = lsdFrames > 0 ? lsdSum / lsdFrames : double.NaN;
        double spectralMean = meanFrames > 0 ? meanSum / meanFrames : 0;
        result.LsdNormalized = Math.Sqrt(Math.Max(0, result.Lsd * result.Lsd - spectralMean * spectralMean));
        result.LsdExplicitNormalized = lsdExplicitFrames > 0 ? lsdExplicitSum / lsdExplicitFrames : double.NaN;
        result.F0Cents = f0Frames > 0 ? f0Sum / f0Frames : 0;
        result.Frames = lsdFrames;
        double total = bandW.Sum();
        for (int band = 0; band < 3; band++) {
            if (bandW[band] <= 0) continue;
            double mean = bandMean[band] / bandW[band];
            result.BandLevel[band] = mean;
            result.BandShape[band] = Math.Sqrt(Math.Max(0, bandNum[band] / bandW[band] - mean * mean));
            result.BandShare[band] = total > 0 ? bandW[band] / total * 100 : 0;
        }
        return result;
    }

    /// <summary>
    /// **B3 死板度**：逐帧谱步进的统计（mean / median / max），与 K0 报告 §11 **同式** ——
    /// 相邻帧的 L2 归一化幅度谱距离 <see cref="SpectralDistance"/>，帧网格 10 ms。
    /// K0 §11 用的是 [from,to) 上的**均值**；B3 要的"中位"与"最差帧"由本函数同时给出（同一公式，同一帧区间）。
    /// </summary>
    public static (double Mean, double Median, double Max, int MaxFrame, int Frames, double[] Steps)
            AdjacentStepStats(double[] sp, int spSize, int from, int to) {
        from = Math.Max(1, from);
        to = Math.Min(to, sp.Length / spSize);
        int n = Math.Max(0, to - from);
        var steps = new double[n];
        double sum = 0, max = 0;
        int maxFrame = -1;
        for (int i = 0; i < n; i++) {
            int f = from + i;
            double d = SpectralDistance(sp, spSize, f - 1, f);
            steps[i] = d;
            sum += d;
            if (d > max) { max = d; maxFrame = f; }
        }
        var sorted = (double[])steps.Clone();
        Array.Sort(sorted);
        double median = n > 0 ? (n % 2 == 1 ? sorted[n / 2] : 0.5 * (sorted[n / 2 - 1] + sorted[n / 2])) : 0;
        return (n > 0 ? sum / n : 0, median, max, maxFrame, n, steps);
    }

    /// <summary>延音段特征变化度基线（报告 §11）：输出延音段的逐帧谱步进 ÷ 源循环区典型帧间。</summary>
    public static (double OutputStep, double SourceTypical, double Ratio) SustainLiveliness(
            float[] output, int rate, double[] sourceSp, int spSize, double sourceTypical, int fromFrame, int frames) {
        var cfg = RenderConfig.ForSampleRate(rate);
        Worldline.Analyze(cfg, output, out var f0, out var sp, out _);
        int to = Math.Min(frames, f0.Length);
        double step = MeanAdjacentDistance(sp, spSize, Math.Max(1, fromFrame), to);
        return (step, sourceTypical, sourceTypical > 1e-12 ? step / sourceTypical : double.NaN);
    }

    /// <summary>
    /// 跨采样率包络比对（A6，与 Spike --diff-envelope 同口径的独立实现）：
    /// 10 ms 帧 RMS、按首个有声帧对齐、各自归一化到峰值后比较。额外给出最大差所在帧，便于定位。
    /// </summary>
    public static (double Corr, double MeanDiff, double MaxDiff, int MaxFrame, int Frames) EnvelopeCompare(
            float[] a, int rateA, float[] b, int rateB) {
        double[] Env(float[] x, int rate) {
            int win = rate / 100;
            int frames = x.Length / win;
            var env = new double[frames];
            for (int f = 0; f < frames; f++) {
                double sum = 0;
                for (int i = f * win; i < (f + 1) * win; i++) sum += (double)x[i] * x[i];
                env[f] = Math.Sqrt(sum / win);
            }
            return env;
        }
        int FirstAudible(double[] env) {
            double peak = env.Max();
            for (int i = 0; i < env.Length; i++) if (env[i] > peak * 0.05) return i;
            return 0;
        }
        var ea = Env(a, rateA);
        var eb = Env(b, rateB);
        int oa = FirstAudible(ea), ob = FirstAudible(eb);
        int length = Math.Min(ea.Length - oa, eb.Length - ob);
        if (length <= 4) return (double.NaN, double.NaN, double.NaN, -1, 0);
        double pa = ea.Max(), pb = eb.Max();
        double sumDiff = 0, sumProd = 0, sumAA = 0, sumBB = 0, maxDiff = 0;
        int maxFrame = -1;
        for (int i = 0; i < length; i++) {
            double x = ea[oa + i] / pa, y = eb[ob + i] / pb;
            double d = Math.Abs(x - y);
            if (d > maxDiff) { maxDiff = d; maxFrame = i; }
            sumDiff += d;
            sumProd += x * y;
            sumAA += x * x;
            sumBB += y * y;
        }
        return (sumProd / Math.Sqrt(Math.Max(1e-12, sumAA * sumBB)), sumDiff / length, maxDiff, maxFrame, length);
    }

    /// <summary>A4/A6 用：逐帧 RMS 轮廓（中位/最小/最大 + 中位 10% 以下的帧数）——电平稳定性诊断。</summary>
    public static (double Median, double Min, int MinFrame, double Max, int Below10Pct) RmsProfile(
            ReadOnlySpan<float> x, int rate, double frameMs = 10.0) {
        int win = Math.Max(32, (int)(rate * frameMs / 1000.0));
        int frames = x.Length / win;
        if (frames == 0) return (0, 0, -1, 0, 0);
        var series = new double[frames];
        for (int f = 0; f < frames; f++) {
            int start = f * win;
            double sum = 0;
            for (int i = 0; i < win; i++) sum += (double)x[start + i] * x[start + i];
            series[f] = Math.Sqrt(sum / win);
        }
        var sorted = series.OrderBy(v => v).ToArray();
        double median = sorted[sorted.Length / 2];
        double min = double.MaxValue, max = 0;
        int minFrame = -1;
        for (int f = 0; f < frames; f++) {
            if (series[f] < min) { min = series[f]; minFrame = f; }
            if (series[f] > max) max = series[f];
        }
        int below = series.Count(v => v < median * 0.1);
        return (median, min, minFrame, max, below);
    }

    /// <summary>A4 用的周期事件统计（与 Spike --periodicity 同式）：逐帧变化的 3σ 尖峰位置与间距。</summary>
    public static (double Mean, double Sigma, int[] Hits) FluxSpikes(ReadOnlySpan<float> x, int rate, string series, double frameMs = 10.0) {
        int win = Math.Max(32, (int)(rate * frameMs / 1000.0));
        int frames = x.Length / win;
        var vals = new double[frames];
        for (int f = 0; f < frames; f++) {
            int start = f * win;
            double sum = 0;
            int crossings = 0;
            double maxJump = 0;
            double prev = x[start];
            for (int i = 0; i < win; i++) {
                double v = x[start + i];
                sum += v * v;
                if ((v >= 0) != (prev >= 0)) crossings++;
                double d = Math.Abs(v - prev);
                if (d > maxJump) maxJump = d;
                prev = v;
            }
            vals[f] = series switch {
                "rms" => Math.Sqrt(sum / win),
                "zcr" => (double)crossings / win,
                _ => maxJump,
            };
        }
        var flux = new double[Math.Max(0, frames - 1)];
        for (int i = 1; i < frames; i++) flux[i - 1] = Math.Abs(vals[i] - vals[i - 1]);
        if (flux.Length == 0) return (0, 0, []);
        double mean = flux.Average();
        double sd = Math.Sqrt(flux.Select(v => (v - mean) * (v - mean)).Average());
        double threshold = mean + 3 * sd;
        var hits = new List<int>();
        for (int i = 0; i < flux.Length; i++) if (flux[i] > threshold) hits.Add(i + 1);   // 帧号
        return (mean, sd, hits.ToArray());
    }
}
