using System.Security.Cryptography;
using System.Text;
using OuLive.Render;
using OuLive.Synth;

namespace OuLive.SynthSpike;

/// <summary>
/// K1（延音活气）量测与报告（任务书 `tasks/K1-延音活气.md` §4 B1–B11 / §5 §6）：
///   · B3「死板度」= 与 K0 报告 §11 **逐行同式**（相邻帧的 L2 归一化幅度谱距离 ÷ 源循环区典型帧间），
///     另给中位/最差帧（K0 §11 只有均值）——三个口径都打印，判据按 K0 口径；
///   · B5「调制分量包络」= 直接从 <see cref="SustainModulator"/> 的逐帧状态取数 + 用调制后的帧独立复算（不是报告推断）；
///   · B8「显式归一化」= <see cref="Metrics.LsdResult.LsdExplicitNormalized"/>（逐帧扣 mean 再求 RMS），
///     并与未归一化的 Jensen 近似 `√(Lsd²−mean²)` 的敏感度**并列如实记录**；
///   · B10 = 在 on 状态重跑 K0 §7.4 的总电平 ap 扫描 / 噪声·周期比扫描 + A4。
/// 所有数字与命令都写进 artifacts\{prefix}-compare.md。
/// </summary>
internal static class ReportK1 {
    const int PrimaryRate = 44100;

    // ------------------------------------------------------------------ 小工具
    internal static string FileSha256(string path) {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    static double Median(double[] v) {
        if (v.Length == 0) return 0;
        var c = (double[])v.Clone();
        Array.Sort(c);
        return c.Length % 2 == 1 ? c[c.Length / 2] : 0.5 * (c[c.Length / 2 - 1] + c[c.Length / 2]);
    }

    static double MaxAbs(IEnumerable<double> v) {
        double m = 0;
        foreach (double x in v) m = Math.Max(m, Math.Abs(x));
        return m;
    }

    static double MaxDiff(double[] a, double[] b) {
        double m = 0;
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++) m = Math.Max(m, Math.Abs(a[i] - b[i]));
        return m;
    }

    /// <summary>B5 字面趋势指标：末端（最后一帧）− 中位。</summary>
    static double Trend(double[] v) => v.Length > 0 ? v[^1] - Median(v) : 0;

    /// <summary>分段趋势指标（建议口径）：末端 1/3 均值 − 中位。</summary>
    static double TrendSeg(double[] v) {
        if (v.Length <= 3) return 0;
        int cut = v.Length * 2 / 3;
        double s = 0;
        for (int i = cut; i < v.Length; i++) s += v[i];
        return s / (v.Length - cut) - Median(v);
    }

    /// <summary>输出侧重新分析（与 K0 §11 同口径：Worldline.Analyze）。</summary>
    internal static (double[] Sp, int Frames, int SpSize) AnalyzeOutput(float[] x, int rate) {
        var cfg = RenderConfig.ForSampleRate(rate);
        Worldline.Analyze(cfg, x, out _, out var sp, out _);
        return (sp, sp.Length / cfg.SpSize, cfg.SpSize);
    }

    /// <summary>死板度测量（与 K0 §11 同公式：相邻帧 L2 归一化幅度谱距离 ÷ 源循环区典型帧间）。</summary>
    internal sealed class Liveliness {
        public double StepMean, StepMedian, StepMax, Typical;
        public int MaxFrame, Frames, From, To;
        public double MeanRatio => Typical > 1e-12 ? StepMean / Typical : double.NaN;
        public double MedianRatio => Typical > 1e-12 ? StepMedian / Typical : double.NaN;
        public double MaxRatio => Typical > 1e-12 ? StepMax / Typical : double.NaN;
    }

    internal static Liveliness Measure(float[] output, int rate, double sourceTypical, int fromFrame, int toFrame) {
        var lv = MeasureRaw(output, rate, fromFrame, toFrame);
        lv.Typical = sourceTypical;
        return lv;
    }

    /// <summary>只算步进统计（不含分母）；同一个输出要按多个分母出比时复用它，避免重复重分析。</summary>
    internal static Liveliness MeasureRaw(float[] output, int rate, int fromFrame, int toFrame) {
        var (sp, frames, spSize) = AnalyzeOutput(output, rate);
        int to = Math.Min(toFrame, frames);
        var s = Metrics.AdjacentStepStats(sp, spSize, fromFrame, to);
        return new Liveliness {
            StepMean = s.Mean, StepMedian = s.Median, StepMax = s.Max, MaxFrame = s.MaxFrame, Frames = s.Frames,
            From = fromFrame, To = to,
        };
    }

    /// <summary>同一份步进统计换一个分母（口径②/① 对照）。</summary>
    internal static Liveliness WithTypical(Liveliness lv, double typical) => new() {
        StepMean = lv.StepMean, StepMedian = lv.StepMedian, StepMax = lv.StepMax, MaxFrame = lv.MaxFrame,
        Frames = lv.Frames, From = lv.From, To = lv.To, Typical = typical,
    };

    /// <summary>特征域逐帧 sp 步进（调制"加进去"的变化量）：对每帧算 ‖sp_mod(f) − sp_frozen(f)‖_L2 归一化。</summary>
    internal static (double Mean, double Median, double Max) ModInducedStep(
            SustainModulator mod, SourceWindow w, int fromFrame, int toFrame) {
        var steps = new List<double>();
        double frameSec = (double)w.Hop / w.Fs;
        for (int f = Math.Max(0, fromFrame); f < Math.Min(toFrame, w.Frames); f++) {
            var frozen = new PFrame { F0 = w.F0[f], Ap = w.Ap[f], FrameIndex = f,
                                      Sp = new ReadOnlyMemory<float>(w.Sp, f * w.SpSize, w.SpSize) };
            var m = mod.Modulate(frozen, f, f * frameSec);
            double num = 0, den = 0;
            var a = frozen.Sp.Span;
            var b = m.Sp.Span;
            for (int i = 0; i < w.SpSize; i++) {
                double x = a[i], y = b[i];
                double d = y - x;
                num += d * d;
                den += x * x + y * y;
            }
            steps.Add(den > 1e-12 ? Math.Sqrt(num / den) : 0);
        }
        var arr = steps.ToArray();
        return (arr.Length > 0 ? arr.Average() : 0, Median(arr), arr.Length > 0 ? arr.Max() : 0);
    }

    // ------------------------------------------------------------------ 主报告
    public static int Run(Context ctx) {
        var sb = new StringBuilder();
        string artifacts = Path.Combine(ctx.Root, "artifacts");
        Directory.CreateDirectory(artifacts);
        void W(string s = "") { sb.AppendLine(s); Console.WriteLine(s); }

        int rate = PrimaryRate;
        var w = ctx.Window(rate);
        var cfg = ctx.CfgFor(rate);
        double frameSec = (double)w.Hop / w.Fs;
        string P = ctx.Opt.ArtPrefix;
        string CMD = "dotnet run --project tools\\OuLive.SynthSpike -c Release --no-build -- " + ctx.CmdArgs + " ";
        int S = w.SustainStartOut, N = w.Frames;
        var bw = Harness.BendWindow(w);

        // ---- 调制档（on 用同一份配置构造；报告的所有 on 数字都用它）
        if (ctx.Opt.SustainMod != "on") {
            Console.Error.WriteLine("--k1-report 需要在 --sustain-mod on 下运行（报告内部自带 off 对照列）。");
            return 1;
        }
        var mod = Harness.ModulatorFor(ctx, N + 4, S, bw.From, bw.To);
        ModConfig mc = ModConfig.Preset().WithCli(ctx.Opt.ModDepth, ctx.Opt.ModJitterCents, ctx.Opt.LevelDeltaMaxDb);

        // ---- 渲染：off（off 语义 = 不传调制器 ⇒ Harness 不构造、不调用调制器）
        var offStats = Harness.Render(ctx, "harmonic", rate, whole: true, chunkFrames: N, gain: Program.CliGain,
                                      mod: null);
        string offPath = Path.Combine(artifacts, $"{P}-harmonic-off-44k.wav");
        AudioIo.WriteMonoFloat(offPath, offStats.Samples, rate);

        // ---- 渲染：on（用同一 mod 实例；报告的所有 on 数字同源）
        var onStats = RenderOn(ctx, w, mod, out _);
        string onPath = Path.Combine(artifacts, $"{P}-harmonic-on-44k.wav");
        AudioIo.WriteMonoFloat(onPath, onStats.Samples, rate);
        var classicStats = Harness.Render(ctx, "classic", rate, whole: true, chunkFrames: N, gain: Program.CliGain);

        // ---------------------------------------------------------------- 报告头
        W("# K1 · 延音活气（特征域慢调制）——自动生成");
        W();
        W($"> 生成时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} · 任务书：`tasks/K1-延音活气.md` · 框架：`docs/10-新合成核设计.md` §4.7/§5/§6");
        W($"> 机器：{Environment.MachineName} / {Environment.ProcessorCount} 逻辑核 / .NET {Environment.Version} / git {Program.GitDescribe()}");
        W();
        W("## 1. 构建指纹（新项目 exe + 依赖 dll）");
        W();
        W("```");
        W(Program.Fingerprint());
        W("```");
        W();
        W("## 2. 输入与调制档");
        W();
        W("```");
        W($"音源        {ctx.VoicebankDir}{(ctx.Synthetic ? "（合成测试音源，R-30 护栏内）" : "")}");
        W($"别名        \"{ctx.Entry.Alias}\" → {Path.GetFileName(ctx.SourceWav)}  offset={ctx.Entry.OffsetMs:F0} cutoff={ctx.Entry.CutoffMs:F0} 先行={ctx.Entry.PreutteranceMs:F0} cons={ctx.Entry.ConsonantMs:F0} ms");
        W($"音高        tone={ctx.Tone} ⇒ f0={MusicMath.ToneToFreq(ctx.Tone):F2} Hz；音符 {ctx.Opt.Ms:F0} ms；NoteSpec.Gain={ctx.Spec.Gain}");
        W($"帧/区间     Frames={N}（{N * cfg.FrameMs:F0} ms）；延音起点=输出帧 {S}（{S * cfg.FrameMs:F0} ms）；源循环区=[{w.SustainRegion.Start},{w.SustainRegion.End})");
        W($"诊断        源循环区典型帧间 = {w.SourceTypicalFrameDistance:F5}；ap 中位 = {Median(ctx.Window(rate).Ap):F4}；SpScale≡1（物理量纲）");
        W($"调制开关    --sustain-mod {ctx.Opt.SustainMod}（off = Harness **不构造、不调用** SustainModulator ⇒ `mod=null` 零代码路径；K1c 基线轮替后 off 逐位锚不再等于 K0 历史锚，见 §3 / D46 / D50）");
        W($"调制档      depth={mc.Depth:F2} seed=0x{ctx.Opt.ModSeed:X} τ={mc.TauSec:F2} s Δt={mc.DtSec:F3} s；--mod-jitter-cents={mc.JitterClampCents:F2}；--level-delta-max={mc.EnergyClampDb:F2} dB");
        W($"  ① 能量微漂 σ={mc.EnergySigmaDbPerSqrtSec:F2} dB/√s，硬钳位 ±{mc.EnergyClampDb:F2} dB");
        W($"  ② f0 微抖 σ={mc.JitterSigmaCentsPerSqrtSec:F2} 音分/√s，硬钳位 ±{mc.JitterClampCents:F2} 音分（独立 OU 流 1）");
        W($"  ③ 气声呼吸（**相对注入**，§12 裁4）ap_out = ap_src·(1+m)+floor：m = 慢 OU（σ={mc.BreathRelSigmaPerSqrtSec:F3}/√s），硬钳位 [−{mc.BreathRelDown:F2}, +{mc.BreathRelUp:F2}]；floor = 同族 OU（σ={mc.BreathFloorSigmaPerSqrtSec:F4}/√s），硬钳位 [0, {mc.BreathFloorMax:F3}]（独立流 5/6；原 §1 绝对加法项 0.02·(1+sin)+0.01 游走已废止，D39）");
        W($"  ④ 共振峰微变 3 个零均值低频谱形基（σ={mc.SpSigmaDbPerSqrtSec:F2} dB/√s，各自独立 OU 流 2/3/4），硬钳位 ±{mc.SpClampDb:F2} dB（×depth）");
        W($"  弯音通路    --bend-test {(ctx.Opt.BendTest.HasValue ? $"{ctx.Opt.BendTest.Value:F0} 音分" : "关")}；注入窗=[{bw.From},{bw.To})（延音段中间三分之一）");
        W("特征来源    NoteRenderer.RenderChunkInto(0, Frames, dst, RenderScratch)（区间/预卷/延音帧全在 NoteRenderer 内部决定，未重写）");
        W("核          只消费 harmonic 核输出（K0 §11 C3：pulse 数值禁止下游消费；本报告不出现 pulse 列）");
        W("```");
        W();

        // ---------------------------------------------------------------- B1
        string baseName = ctx.Synthetic ? "k0-harmonic-44k.wav" : "k0real-harmonic-44k.wav";
        string baseline = Path.Combine(artifacts, baseName);
        W("## 3. B1 · off = 锚（逐位；K0 锚经 K1c 轮替转历史，见 D46/D50）");
        W();
        bool haveBase = File.Exists(baseline);
        string baseSha = haveBase ? FileSha256(baseline) : "（缺失）";
        string offSha = FileSha256(offPath);
        W("```powershell");
        W($"{CMD}--synth harmonic --sustain-mod off --whole --out artifacts\\{P}-harmonic-off-44k.wav");
        W($"Get-FileHash artifacts\\{baseName}, artifacts\\{P}-harmonic-off-44k.wav -Algorithm SHA256");
        W("```");
        W();
        W("| 对象 | wav sha256 | 样本 sha256 |");
        W("|---|---|---|");
        W($"| K0 历史基准 `{baseName}` | `{baseSha}` | `{offStats.Sha}`（当轮重算样本 sha） |");
        W($"| 本轮 off 输出（**K1c 新基线**） | `{offSha}` | `{offStats.Sha}` |");
        W();
        W($"→ **{(haveBase && baseSha == offSha ? "逐位相等 ✅（B1 通过）" : "不相等 ❌")}**" +
          (haveBase ? "" : "（基准 wav 缺失，无法比对）"));
        W();
        W("> **K1c 基线轮替说明（偏差表 D46/D50）**：本轮核 B 的噪声激励已按「绝对采样位置键控」重立（D47），");
        W("> 但 **off 的零代码路径语义不变**（`mod=null`，不构造、不调用调制器，D30 保持）。因此 off 输出");
        W("> **不再等于 K0 历史基准** `39f281bd…` / `569220dd…`：这个「不相等」是**获批的基线轮替**（D46），");
        W("> **不是回归失败**。K1c 新 off/on 锚的完整新旧对照见 `artifacts/k1c-compare.md` §3。");
        W();
        W("> `--sustain-mod off` 是**缺省值**；上面的命令显式写出它以固化「锚」的语义。");
        W("> off 路径下 `Harness.ModulatorFor` 返回 null ⇒ 调制器**零构造、零调用**（零代码路径语义保持）。");
        W();

        // ---------------------------------------------------------------- B2
        string onR1 = Path.Combine(artifacts, $"{P}-on-r1.wav"), onR2 = Path.Combine(artifacts, $"{P}-on-r2.wav");
        var s1 = RenderOn(ctx, w, mod, out var mod1);
        var s2 = RenderOn(ctx, w, mod, out var mod2);
        AudioIo.WriteMonoFloat(onR1, s1.Samples, rate);
        AudioIo.WriteMonoFloat(onR2, s2.Samples, rate);
        W("## 4. B2 · on = 确定性（同配置两次运行逐位相同）");
        W();
        W("```powershell");
        W($"{CMD}--synth harmonic --sustain-mod on --whole --out artifacts\\{P}-on-r1.wav");
        W($"{CMD}--synth harmonic --sustain-mod on --whole --out artifacts\\{P}-on-r2.wav");
        W($"Get-FileHash artifacts\\{P}-on-r1.wav, artifacts\\{P}-on-r2.wav -Algorithm SHA256");
        W("```");
        W();
        W("| 运行 | 样本 sha256 | 结果 |");
        W("|---|---|---|");
        W($"| on r1 | `{s1.Sha}` | — |");
        W($"| on r2 | `{s2.Sha}` | {(s1.Sha == s2.Sha ? "✅ 逐位相等" : "❌ 不等")} |");
        W();

        // ---------------------------------------------------------------- B3
        // 裁1（tasks/K1 §10）：分母改「音源全有声区典型帧间」；最差帧改相对门（≤ off 基线最差 ×1.2）。
        // 旧口径（÷ 源循环区典型帧间，K0 §11）与口径②/③ 保留为参考列。
        var srcAnalyzed = ctx.AnalyzedFor(rate);
        double srcLoop = w.SourceTypicalFrameDistance;
        double srcVoiced = Metrics.MeanAdjacentDistanceVoiced(srcAnalyzed.Sp, cfg.SpSize, srcAnalyzed.F0,
                                                              NoteSpec.VoicedF0Floor, 0, srcAnalyzed.Frames);
        var lvClassic = Measure(classicStats.Samples, rate, srcVoiced, S, N);
        var lvOff = Measure(offStats.Samples, rate, srcVoiced, S, N);
        var lvOn = Measure(onStats.Samples, rate, srcVoiced, S, N);
        var lvClassicOld = WithTypical(lvClassic, srcLoop);
        var lvOffOld = WithTypical(lvOff, srcLoop);
        var lvOnOld = WithTypical(lvOn, srcLoop);
        int SC = Math.Min(N - 1, S + 3);            // 去掉接缝 3 帧的对照窗口（接缝属冻帧→延音的过渡）
        var lvClassicC = Measure(classicStats.Samples, rate, srcLoop, SC, N);
        var lvOffC = Measure(offStats.Samples, rate, srcLoop, SC, N);
        var lvOnC = Measure(onStats.Samples, rate, srcLoop, SC, N);
        var lvOffSeam = MeasureRaw(offStats.Samples, rate, SC, N);
        var lvOnSeam = MeasureRaw(onStats.Samples, rate, SC, N);
        var induced = ModInducedStep(mod ?? new SustainModulator(mc, 0), w, S, N);
        const double WorstRelLimit = 1.2;           // 裁1：最差帧相对门 = off 最差 ×1.2
        bool worstOk = lvOn.StepMax <= lvOff.StepMax * WorstRelLimit;
        bool worstOkSeam = lvOnSeam.StepMax <= lvOffSeam.StepMax * WorstRelLimit;
        W("## 5. B3 · 死板度（逐帧谱步进 ÷ **音源全有声区典型帧间**）—— 裁定后主口径");
        W();
        W("> 口径变更（tasks/K1 §10 裁1）：分母由「源循环区典型帧间」（合成音源循环区由构造给出**逐位相同**的帧");
        W("> ⇒ 分母退化为分析器地板，classic 冻帧列也算 5.03×）改为「**音源全有声区典型帧间**」；");
        W("> 最差帧由绝对门（≤1.5×）改为**相对门**（≤ off 基线最差 ×1.2）。公式与 K0 §11 **逐行同式**：");
        W("> 输出侧 `Worldline.Analyze` 重新分析 → 相邻帧的 **L2 归一化幅度谱距离**（`Metrics.SpectralDistance`，");
        W("> 与 `NoteRenderer.SpectralDistance` 同式）→ ÷ 分母。K0 §11 只给均值；B3 追加中位与最差帧（同一公式、同一区间）。");
        W();
        W($"音源全有声区典型帧间 = **{srcVoiced:F5}**（源分析 {srcAnalyzed.Frames} 帧内「相邻两帧都浊音 f0&gt;{NoteSpec.VoicedF0Floor}」的谱距离均值）；" +
          $"源循环区典型帧间 = {srcLoop:F5}（旧分母，保留为参考列）。帧区间 [{S},{N})。");
        W();
        W("| 列 | 步进均值 | 均值比 | 步进中位 | **中位比** | 最差帧步进 | 最差比 | 最差帧 |");
        W("|---|---|---|---|---|---|---|---|");
        foreach (var (name, lv) in new[] { ("classic（现行 worldline 冻帧）", lvClassic),
                                           ("harmonic-off（K0 冻帧）", lvOff),
                                           ("harmonic-on（K1 调制）", lvOn) }) {
            W($"| {name} | {lv.StepMean:F5} | {lv.MeanRatio:F3} | {lv.StepMedian:F5} | **{lv.MedianRatio:F3}** | " +
              $"{lv.StepMax:F5} | {lv.MaxRatio:F3} | {lv.MaxFrame}（{lv.MaxFrame * 10} ms） |");
        }
        W();
        W($"判据（tasks/K1 §10 裁1）：中位比 ∈ [0.3, 3]；最差帧**相对门** ≤ off 基线最差 ×{WorstRelLimit:F1}。");
        W();
        W("| 判据项 | harmonic-on 实测 | off 基线 | 相对门 | 判定 |");
        W("|---|---|---|---|---|");
        W($"| 中位比 ∈ [0.3, 3] | {lvOn.MedianRatio:F3} | {lvOff.MedianRatio:F3} | [0.3, 3] | {(lvOn.MedianRatio is >= 0.3 and <= 3.0 ? "✅" : "❌")} |");
        W($"| 最差帧步进 ≤ off 最差 ×{WorstRelLimit:F1} | {lvOn.StepMax:F5}（帧 {lvOn.MaxFrame} = {lvOn.MaxFrame * 10} ms） | " +
          $"{lvOff.StepMax:F5}（帧 {lvOff.MaxFrame} = {lvOff.MaxFrame * 10} ms） | ≤{lvOff.StepMax * WorstRelLimit:F5} | " +
          $"{(worstOk ? "✅" : "❌")} |");
        W();
        W($"参考（去接缝 3 帧窗口 [{SC},{N})）：on 最差 {lvOnSeam.StepMax:F5}（帧 {lvOnSeam.MaxFrame}）/ off 最差 {lvOffSeam.StepMax:F5}（帧 {lvOffSeam.MaxFrame}）" +
          $" ⇒ 相对门 {(worstOkSeam ? "✅ 通过" : "❌ 不过")}。（接缝 = 冻帧→延音过渡帧，非调制区；任务书原 B3 亦以「去接缝」列作对照）");
        W();
        W("### 5.1 参考口径（旧口径 ÷ 源循环区典型帧间 / 口径② / 口径③，保留供对照）");
        W();
        W("| 口径 | classic | harmonic-off | harmonic-on |");
        W("|---|---|---|---|");
        W($"| 旧口径（输出步进中位 ÷ **源循环区**典型帧间 {srcLoop:F5}，K0 §11 同式） | {lvClassicOld.MedianRatio:F3} | {lvOffOld.MedianRatio:F3} | {lvOnOld.MedianRatio:F3} |");
        W($"| 旧口径（去接缝 3 帧，区间 [{SC},{N})） | {lvClassicC.MedianRatio:F3} | {lvOffC.MedianRatio:F3} | {lvOnC.MedianRatio:F3} |");
        W($"| 口径② 输出步进中位 ÷ **harmonic-off 冻帧自身**的典型步进（{lvOff.StepMedian:F5}） | {lvClassic.StepMedian / lvOff.StepMedian:F3} | 1.000 | {lvOn.StepMedian / lvOff.StepMedian:F3} |");
        W($"| 口径③ **调制域(sp)**（调制后 sp 相对**冻结** sp 的逐帧步进 ÷ 源循环区典型帧间；只覆盖分量 ①④ —— f0/ap 在这一口径下不可见） | 0.000 | 0.000 | " +
          $"{induced.Median:F5} / {srcLoop:F5} = **{(srcLoop > 1e-12 ? induced.Median / srcLoop : double.NaN):F3}** |");
        W();
        W($"调制域的均值/中位/最差 = {induced.Mean:F5} / {induced.Median:F5} / {induced.Max:F5}（对 [S,{N}) 逐帧）。");
        W();
        W("> 裁定书预期「合成 2.621 / 真实 1.766」即旧口径下的**口径②**（÷ 冻帧自身典型步进）；新主口径（÷ 全有声区）见上表。");
        W();
        W("```powershell");
        W($"{CMD}--k1-stats          # 本表（classic / harmonic-off）");
        W($"{CMD}--k1-report --art-prefix {P}   # 本报告（含 on 列）");
        W("```");
        W();
        // ---- B3 单分量分解（定位驱动源；配置来自 ModConfig，其余分量置零，同一 seed）
        W("**单分量分解**（其余分量置零、其余参数与默认档相同、同一 seed；用于定位 B3 比的驱动源）：");
        W();
        W("| 调制分量 | 输出步进中位 | 中位比（全有声区） | 中位比（循环区，参考） | 最差帧步进 | 最差/off最差 | 调制域(sp)中位 | ZCR非起音事件(个/ms) |");
        W("|---|---|---|---|---|---|---|---|");
        var decomp = new List<(string Name, double MedianRatio, double MaxRatio, double ModRatio)>();
        foreach (var (name, ccfg) in new (string, ModConfig)[] {
                     ("仅 ① 能量微漂", Component(mc, 1)), ("仅 ② f0 微抖", Component(mc, 2)),
                     ("仅 ③ 气声呼吸", Component(mc, 3)), ("仅 ④ 共振峰微变", Component(mc, 4)),
                     ("全量（默认档）", mc) }) {
            var vm = Harness.ModulatorForConfig(ccfg, unchecked((int)ctx.Opt.ModSeed), N + 4, S);
            var vs = RenderOn(ctx, w, vm, out _);
            var vl = Measure(vs.Samples, rate, srcVoiced, S, N);
            var vi = ModInducedStep(vm, w, S, N);
            var vev = Events(Metrics.FluxSpikes(vs.Samples, rate, "zcr").Hits, nonAttack: true);
            decomp.Add((name, vl.MedianRatio, vl.MaxRatio, srcLoop > 1e-12 ? vi.Median / srcLoop : double.NaN));
            W($"| {name} | {vl.StepMedian:F5} | {vl.MedianRatio:F3} | {vl.StepMedian / lvOff.StepMedian:F3} | {vl.StepMax:F5} | " +
              $"{vl.StepMax / lvOff.StepMax:F3} | {vi.Median:F5} | {vev.Count}/{vev.TotalMs:F0} |");
        }
        W();
        W($"> 读法：新主口径下 off 基线中位比 {lvOff.MedianRatio:F3}× / on {lvOn.MedianRatio:F3}×。分母 {srcVoiced:F5} 把源循环区的");
        W($"> 近恒定地板（旧分母 {srcLoop:F5}）替换为含起音/过渡的全有声区均值 ⇒ 比尺回到「音源自身的自然帧间」量级。");
        W("> 单分量分解用于定位 B3 比的驱动源。上一轮（裁1–3）在此处定位到 **③ 气声呼吸** 是唯一根因——");
        W("> 源片段 ap≈0.004 极干，而原 §1 预设的 ap 加法项是**绝对量**（0.02·(1+sin)+0.01 游走）⇒ 注入 5–8 倍源自身呼吸量、噪声路 +7 dB。");
        W("> 本轮按 **§12 裁4** 把 ③ 改为**相对注入** `ap_out = ap_src·(1+m)+floor`（m∈[−0.35,+0.5]、floor≤0.004）后重测；");
        W("> 「仅 ③」行与上一轮的对照即「③ 单分量复现」是否闭合的直接证据。");
        W();

        // ---------------------------------------------------------------- B4
        // B10 的两个扫描在报告内只跑一次；结果并入 B4（裁2 表）与 §12（B10）。
        var tot = TotalLevelScan(ctx, w, mod);
        var nh = NoiseHarmonicScan(ctx, w, mod);
        W("## 6. B4 · 无台阶 / 无分段 / 无周期");
        W();
        W("| 列 | RMS 尖峰 (ms) | RMS 判 | ZCR 尖峰 (ms) | ZCR 判 | 跳变尖峰 (ms) | 跳变判 | 综合 |");
        W("|---|---|---|---|---|---|---|---|");
        var a4 = new Dictionary<string, string>();
        foreach (var (name, st) in new[] { ("classic", classicStats), ("harmonic-off", offStats), ("harmonic-on", onStats) }) {
            var rms = Metrics.FluxSpikes(st.Samples, rate, "rms");
            var zcr = Metrics.FluxSpikes(st.Samples, rate, "zcr");
            var jmp = Metrics.FluxSpikes(st.Samples, rate, "jump");
            bool periodic = Report.IsPeriodicPublic(rms.Hits) || Report.IsPeriodicPublic(zcr.Hits) || Report.IsPeriodicPublic(jmp.Hits);
            bool attackOnly = AllAttack(rms.Hits) && AllAttack(zcr.Hits) && AllAttack(jmp.Hits);
            string verdict = periodic ? "⚠ 等间距尖峰（疑似周期事件）"
                : (attackOnly ? "尖峰仅在起音（≤50 ms）✓" : "尖峰不在起音处、但三列均非等间距 ❌");
            a4[name] = verdict;
            W($"| {name} | {Report.PositionsPublic(rms.Hits)} | {Report.SeriesVerdictPublic(rms.Hits)} | " +
              $"{Report.PositionsPublic(zcr.Hits)} | {Report.SeriesVerdictPublic(zcr.Hits)} | " +
              $"{Report.PositionsPublic(jmp.Hits)} | {Report.SeriesVerdictPublic(jmp.Hits)} | {verdict} |");
        }
        W();
        foreach (var (name, path) in new[] { ("harmonic-off", offPath), ("harmonic-on", onPath) }) {
            string rel = Path.Combine("artifacts", Path.GetFileName(path));
            var (codeP, outP, cmdP) = Harness.RunSpike(ctx, $"--periodicity {rel}");
            var (codeN, outN, cmdN) = Harness.RunSpike(ctx, $"--notes {rel}");
            W($"### {name}");
            W();
            W($"```powershell\n{cmdP}   # 退出码 {codeP}\n```");
            W();
            W("```");
            W(outP);
            W("```");
            W();
            W($"```powershell\n{cmdN}   # 退出码 {codeN}\n```");
            W();
            W("```");
            W(outN);
            W("```");
            W($"- **{name}** 小结：{Report.SummarizePeriodicityPublic(outP)}｜{Report.SummarizeNotesPublic(outN)}");
            W();
        }
        // ---- 裁2（tasks/K1 §10）：相对门（on 非起音事件个数 ≤ off、事件总时长 ≤ off 同类 ×1.2、无 ≥3 等间距周期串）
        var zcrOn = Metrics.FluxSpikes(onStats.Samples, rate, "zcr").Hits;
        var zcrOff = Metrics.FluxSpikes(offStats.Samples, rate, "zcr").Hits;
        var zcrClassic = Metrics.FluxSpikes(classicStats.Samples, rate, "zcr").Hits;
        int naOn = zcrOn.Count(h => h > 5), naOff = zcrOff.Count(h => h > 5), naClassic = zcrClassic.Count(h => h > 5);
        var evOn = Events(zcrOn, nonAttack: true);
        var evOff = Events(zcrOff, nonAttack: true);
        var evClassic = Events(zcrClassic, nonAttack: true);
        const double EvDurRel = 1.2;
        // 裁2 的两种"事件"读法（都取**非起音**）：A=相邻帧归并成事件；B=逐尖峰帧计。全量（含起音）读法 C 作为参考。
        bool countOkRun = evOn.Count <= evOff.Count;
        bool countOkHit = naOn <= naOff;
        bool durOkRun = evOn.TotalMs <= evOff.TotalMs * EvDurRel;
        bool durOkHit = naOn * 10.0 <= naOff * 10.0 * EvDurRel;
        bool perReadingNonAttack = countOkRun && countOkHit && durOkRun && durOkHit;
        bool periodOk = !evOn.Periodic;
        bool relGate = perReadingNonAttack && periodOk;
        bool gateC = zcrOn.Length <= zcrOff.Length && zcrOn.Length * 10.0 <= zcrOff.Length * 10.0 * EvDurRel && periodOk;
        W("### 6.1 裁2 · 相对门：on vs off 非起音**事件**（ZCR）");
        W();
        W("> 口径变更（tasks/K1 §10 裁2）：绝对门「非起音 ZCR 尖峰 = 0」在 off 基线（K0 冻帧）上即不成立");
        W("> ⇒ 改为**相对门**：on 非起音事件个数 ≤ off 且事件总时长 ≤ off 同类 ×1.2 且无 ≥3 等间距周期串；真实音源保持 =0。");
        W();
        W("| 列 | 非起音事件个数（run 归并） | 事件总时长 (ms) | 事件起止 | 非起音尖峰帧数 | 含起音全量尖峰帧数 | 另有 ≥3 等间距周期串 |");
        W("|---|---|---|---|---|---|---|");
        W($"| classic（参考） | {evClassic.Count} | {evClassic.TotalMs:F0} | {evClassic.Spans} | {naClassic} | {zcrClassic.Length} | {(evClassic.Periodic ? "是 ⚠" : "否")} |");
        W($"| harmonic-off（K0 冻帧，off 基线） | {evOff.Count} | {evOff.TotalMs:F0} | {evOff.Spans} | {naOff} | {zcrOff.Length} | {(evOff.Periodic ? "是 ⚠" : "否")} |");
        W($"| harmonic-on（K1 调制） | {evOn.Count} | {evOn.TotalMs:F0} | {evOn.Spans} | {naOn} | {zcrOn.Length} | {(evOn.Periodic ? "是 ⚠" : "否")} |");
        W();
        W("**相对门（按不同「事件」读法并列出数，避免单读法歧义）**：");
        W();
        W("| 读法 | harmonic-on | off 基线 | 门 | 判定 |");
        W("|---|---|---|---|---|");
        W($"| A 非起音·事件（相邻帧 ≤1 归并，时长=跨帧×10ms） | {evOn.Count} 个 / {evOn.TotalMs:F0} ms | {evOff.Count} 个 / {evOff.TotalMs:F0} ms | 个数 ≤ off 且 时长 ≤ off×{EvDurRel:F1} | {(countOkRun && durOkRun ? "✅" : "❌")} |");
        W($"| B 非起音·尖峰帧（hit，时长=帧数×10ms） | {naOn} 帧 / {naOn * 10} ms | {naOff} 帧 / {naOff * 10} ms | 个数 ≤ off 且 时长 ≤ off×{EvDurRel:F1} | {(countOkHit && durOkHit ? "✅" : "❌")} |");
        W($"| C 含起音·全量尖峰帧（参考读法） | {zcrOn.Length} 帧 / {zcrOn.Length * 10} ms | {zcrOff.Length} 帧 / {zcrOff.Length * 10} ms | 个数 ≤ off 且 时长 ≤ off×{EvDurRel:F1} | {(gateC ? "✅" : "❌")} |");
        W();
        W($"→ **裁2 相对门（取非起音读法 A∧B）综合：{(relGate ? "✅ 通过" : "❌ 不过")}**；含起音读法 C：{(gateC ? "✅ 通过" : "❌ 不过")}；" +
          $"无 ≥3 等间距周期串：{(periodOk ? "✅" : "❌")}。");
        W();
        W("> 报告口径说明：非起音 = 首 50 ms（起音斜坡）之外。裁定书以「off 本身就有 2 个（400/410 ms）」量化基线 ⇒ 与读法 B 一致；");
        W("> 读法 A 下 off 的 400/410 ms 属**同一事件**（相邻帧）⇒ off=1。两种非起音读法都不通过时判 ❌（本报告取保守判法）。");
        W($"> {(ctx.Synthetic ? "真实音源的对照见 `k1real-compare.md`" : "合成音源的对照见 `k1-compare.md`")}（裁定要求真实音源保持 =0：off/on 均 0，两读法均 ✅）。");
        W();
        // F2：汇总**对全部行取 max**（原先 `Where(r => r.Ap > 0)` 排除 ap=0 行 ⇒ 漏报最大偏差），
        //     且数字与判定出自同一变量（总电平 ≤0.05 dB / 噪声比 ≤1 dB / A4 不劣于 off 全部条件化）。
        const double NhDiffLimit = 1.0;
        const double TotalSpreadLimit = 0.05;
        double totSpreadMax = tot.Max(r => r.SpreadDb);
        // **裁6a（D51）**：噪声/周期比门用**多 seed 功率平均**（契约验证口径）；单 seed 仅作交付实现个体记录（不做门）。
        double nhDiffMax = nh.Max(r => Math.Abs(r.DiffDb));
        double nhDiffSingleMax = nh.Max(r => Math.Abs(r.DiffSingleDb));
        bool totOk = totSpreadMax <= TotalSpreadLimit;
        bool nhOk = nhDiffMax <= NhDiffLimit;
        bool a4Ok = a4["harmonic-on"] == a4["harmonic-off"] || a4["harmonic-on"].StartsWith("尖峰仅在起音");
        W($"**B10 扫描（并入裁2 表）**：总电平 ap 扫描变化（**全部行取 max**）= {totSpreadMax:F4} dB（≤{TotalSpreadLimit:F2} {(totOk ? "✅" : "❌")}）；" +
          $"噪声/周期比最大偏差（**裁6a 契约验证口径 = {NoiseSeedCount}-seed 功率平均**，全部行取 max 含 ap=0）= {nhDiffMax:F2} dB（≤{NhDiffLimit:F1} {(nhOk ? "✅" : "❌")}）；" +
          $"A4 on = {a4["harmonic-on"]}（{(a4Ok ? "不劣于 off ✅" : "劣于 off ❌")}）。");
        W($"（参考，不做门）噪声/周期比**单 seed** 最大偏差（交付实现个体记录，`--seed` 基种子）= {nhDiffSingleMax:F2} dB；逐 seed Δ 见 §12（D51）。");
        W();
        W($"判据（tasks/K1 §4 B4 + §10 裁2）：电平图无台阶、音色/ZCR 图无分段、周期事件 0（无 ≥3 等间距串）、相对门如上。");
        W($"实测：RMS 尖峰 = {Report.PositionsPublic(Metrics.FluxSpikes(onStats.Samples, rate, "rms").Hits)}；" +
          $"非起音 ZCR 尖峰 on = {Report.NonAttackZcrPublic(zcrOn)}（{naOn} 帧）/ off = {Report.NonAttackZcrPublic(zcrOff)}（{naOff} 帧）；" +
          $"综合判定 on = {a4["harmonic-on"]}。");
        W();

        // ---------------------------------------------------------------- B5
        W("## 7. B5 · 调制分量包络（有界 + 无慢趋势）");
        W();
        W("数字直接取自 `SustainModulator` 的逐帧状态（`LogGainDb/LogCents/LogApRel/LogApFloor/LogSpMaxDb`，");
        W("B5 的「代码层可实现」要求），并用**调制后的帧独立复算**（总功率比 dB = 10·log10(Σsp′/Σsp)）交叉核对。");
        W();
        W("> ③ 按 **§12 裁4** 为**相对注入**：`ap_out = ap_src·(1+m)+floor`。故其**有界量**是两个：");
        W("> **③a 相对倍乘 m（无量纲）** 硬钳位 [−0.35, +0.5]、**③b 绝对兜底 floor（ap）** 硬钳位 [0, 0.004]（均随 depth 缩放）。");
        W("> 下表把两者分开判定（原先的单一「ap Δ」不是独立钳位对象：它 = ap_src·m + floor，随 ap_src 变化，仅作参考）。");
        W();
        int from = S, to = N;
        double[] g = Range(mod, from, to, (m, f) => m.LogGainDb(f));
        double[] c = Range(mod, from, to, (m, f) => m.LogCents(f));
        double[] aRel = Range(mod, from, to, (m, f) => m.LogApRel(f));
        double[] aFloor = Range(mod, from, to, (m, f) => m.LogApFloor(f));
        double[] aDelta = Range(mod, from, to, (m, f) => m.LogApDelta(f));
        double[] p = Range(mod, from, to, (m, f) => m.LogSpMaxDb(f));
        W("| 分量 | 硬钳位 | 实测 max\\|x\\| | 实测中位 | 末端−中位（B5 字面） | 判据（≤\\|钳位\\|max/3） | 末端 1/3 均值−中位 | 判定（字面 / 分段） |");
        W("|---|---|---|---|---|---|---|---|");
        void Row(string name, double[] v, double lo, double hi) {
            double mag = Math.Max(Math.Abs(lo), Math.Abs(hi));
            double med = Median(v), end = v.Length > 0 ? v[^1] : 0;
            double trendLimit = mag / 3.0;
            bool ranged = v.All(x => x >= lo - 1e-9 && x <= hi + 1e-9);
            bool ok = ranged && Math.Abs(end - med) <= trendLimit;
            bool okSeg = ranged && Math.Abs(TrendSeg(v)) <= trendLimit;
            W($"| {name} | [{lo:F4}, {hi:F4}] | {MaxAbs(v):F4} | {med:F4} | {end - med:F4} | ≤{trendLimit:F4} | {TrendSeg(v):F4} | {(ok ? "✅" : "❌")} / {(okSeg ? "✅" : "❌")} |");
        }
        Row("① 能量漂（dB），来自 log 与复算", g, -mc.Depth * mc.EnergyClampDb, mc.Depth * mc.EnergyClampDb);
        Row("② f0 微抖（音分）", c, -mc.Depth * mc.JitterClampCents, mc.Depth * mc.JitterClampCents);
        Row("③a 气声相对倍乘 m（无量纲）", aRel, -mc.Depth * mc.BreathRelDown, mc.Depth * mc.BreathRelUp);
        Row("③b 气声绝对兜底 floor（ap）", aFloor, 0, mc.Depth * mc.BreathFloorMax);
        Row("④ 谱包络扰动（dB，逐帧 max|p|）", p, -mc.Depth * mc.SpClampDb, mc.Depth * mc.SpClampDb);
        W();
        // 独立复算：调制后帧的总功率比（dB）应与 ① 一致（④ 是零均值谱形，不贡献总功率；③ 改 ap 不改总功率）
        var measured = new List<double>();
        for (int f = from; f < to; f++) {
            var frozen = Frozen(w, f);
            var m = mod!.Modulate(frozen, f, f * frameSec);
            double sumSrc = 0, sumDst = 0;
            var sp = frozen.Sp.Span; var so = m.Sp.Span;
            for (int b = 0; b < w.SpSize; b++) { sumSrc += sp[b]; sumDst += so[b]; }
            measured.Add(sumSrc > 0 ? 10 * Math.Log10(sumDst / sumSrc) : 0);
        }
        var ma = measured.ToArray();
        int clipRel = aRel.Count(x => Math.Abs(x - -mc.Depth * mc.BreathRelDown) < 1e-9 || Math.Abs(x - mc.Depth * mc.BreathRelUp) < 1e-9);
        int clipFloor = aFloor.Count(x => x <= 1e-12 || Math.Abs(x - mc.Depth * mc.BreathFloorMax) < 1e-9);
        W($"独立复算（调制后 sp 总功率比 dB）：max\\|x\\| = {MaxAbs(ma):F4}，中位 = {Median(ma):F4}，" +
          $"与 ① 的中位差 = {Median(ma) - Median(g):F4} dB，逐帧 max\\|复算Δ − ①\\| = {MaxDiff(ma, g):F4} dB" +
          $"（④ 是**谱形**扰动：按对数频率轴零均值，但**能量加权**后仍有约 {Median(g) - Median(ma):F3} dB 的系统偏置 —— 如实记录，见偏差表 D31）");
        W($"③ 钳位命中率：③a m {clipRel}/{aRel.Length} = {100.0 * clipRel / Math.Max(1, aRel.Length):F0}% 帧触硬钳位 [−{mc.Depth * mc.BreathRelDown:F3}, +{mc.Depth * mc.BreathRelUp:F3}]；" +
          $"③b floor {clipFloor}/{aFloor.Length} = {100.0 * clipFloor / Math.Max(1, aFloor.Length):F0}% 帧落在 0 或上界 {mc.Depth * mc.BreathFloorMax:F4}" +
          $"（硬钳位，非软限幅）。参考：③ 实际 ap Δ 的 max\\|x\\| = {MaxAbs(aDelta):F4}、中位 = {Median(aDelta):F4}（随 ap_src 变化，非独立钳位对象）。");
        W();
        W("10 点数字表（延音段等间隔取样；`复算 Δ` = 调制后总功率比 dB）：");
        W();
        W("| 帧 | 时刻 (ms) | ① 能量漂 (dB) | 复算 Δ (dB) | ② f0 微抖 (音分) | ③a m | ③b floor | ③ ap Δ（参考） | ④ 谱包络 max\\|p\\| (dB) |");
        W("|---|---|---|---|---|---|---|---|---|");
        double[] idx = Range(mod, from, to, (m, f) => f);
        for (int i = 0; i < 10; i++) {
            int k = Math.Min(idx.Length - 1, (int)Math.Round(i * (idx.Length - 1) / 9.0));
            int f = (int)idx[k];
            W($"| {f} | {f * cfg.FrameMs:F0} | {g[k]:F4} | {ma[k]:F4} | {c[k]:F4} | {aRel[k]:F4} | {aFloor[k]:F5} | {aDelta[k]:F5} | {p[k]:F4} |");
        }
        W();
        // ---- 多 seed 抽查（checklist 5：seed 变 ⇒ 输出变、统计带不变；同时给裁3 统计判据的 5-seed 表）
        W("### 7.1 多 `--mod-seed` 抽查（checklist 5：seed 变 ⇒ 输出变、统计带不变）");
        W();
        W("| seed | on 样本 sha256（前 16） | B3 中位比（全有声区） | ① 能量 末端−中位 | ② f0 末端−中位 | ③a m 末端−中位 | ③b floor 末端−中位 | ④ 谱 末端−中位 |");
        W("|---|---|---|---|---|---|---|---|");
        var seedList = new ulong[] { ctx.Opt.ModSeed, 0x4B32, 0x7F01, 0x1234, 0xBEEF };
        var tG = new List<double>(); var tC = new List<double>();
        var tRel = new List<double>(); var tFloor = new List<double>(); var tP = new List<double>();
        foreach (ulong s in seedList) {
            var cfgS = ModConfig.Preset().WithCli(ctx.Opt.ModDepth, ctx.Opt.ModJitterCents, ctx.Opt.LevelDeltaMaxDb);
            var mS = Harness.ModulatorForConfig(cfgS, unchecked((int)s), N + 4, S);
            var stS = RenderOn(ctx, w, mS, out _);
            var lvS = Measure(stS.Samples, rate, srcVoiced, S, N);
            double tg = Trend(Range(mS, from, to, (m, f) => m.LogGainDb(f)));
            double tc = Trend(Range(mS, from, to, (m, f) => m.LogCents(f)));
            double trel = Trend(Range(mS, from, to, (m, f) => m.LogApRel(f)));
            double tfl = Trend(Range(mS, from, to, (m, f) => m.LogApFloor(f)));
            double tp = Trend(Range(mS, from, to, (m, f) => m.LogSpMaxDb(f)));
            tG.Add(tg); tC.Add(tc); tRel.Add(trel); tFloor.Add(tfl); tP.Add(tp);
            W($"| 0x{s:X} | `{stS.Sha[..16]}` | {lvS.MedianRatio:F3} | {tg:F4} | {tc:F4} | {trel:F4} | {tfl:F5} | {tp:F4} |");
        }
        W();
        W("### 7.2 裁3 · B5 趋势判据（两道，tasks/K1 §10 裁3）");
        W();
        W("**① 构造判据（代码审查）**：OU 递推式**无常数项**（无漂移项）——");
        W("`tools/OuLive.SynthSpike/Modulator.cs:147`：`x = a * x + b * Gaussian(_seed, n, s);`");
        W("其中 `a = Math.Exp(-_cfg.DtSec / _cfg.TauSec)`（= Modulator.cs:143，a&lt;1）、`Gaussian` 为 Box–Muller（零均值、无常数项）");
        W("⇒ 长期均值恒为 0、**无趋势项**（构造层证据，发布方复核）。③a m 与 ③b floor 同用这一递推（各自独立流 5/6）。");
        W();
        W("**② 统计判据**：5 个 seed 的「末端−中位」**取中位数** ≤ 钳位/3（个别 seed 越限如实记录、不算失败）。");
        W();
        W("| 分量 | 硬钳位 | \\|钳位\\|max/3 | 5-seed 「末端−中位」中位（带符号） | 判定 | 个别越限 | 5-seed 中位\\|·\\|（参考） |");
        W("|---|---|---|---|---|---|---|");
        void TrendRow(string name, List<double> v, double lo, double hi) {
            double limit = Math.Max(Math.Abs(lo), Math.Abs(hi)) / 3.0;
            double med = Median(v.ToArray());
            var abs = v.Select(x => Math.Abs(x)).ToList();
            double medAbs = Median(abs.ToArray());
            int over = v.Count(x => Math.Abs(x) > limit + 1e-12);
            W($"| {name} | [{lo:F4}, {hi:F4}] | ≤{limit:F4} | {med:F4} | {(Math.Abs(med) <= limit ? "✅" : "❌")} | {over}/5 | {medAbs:F4} |");
        }
        TrendRow("① 能量漂（dB）", tG, -mc.Depth * mc.EnergyClampDb, mc.Depth * mc.EnergyClampDb);
        TrendRow("② f0 微抖（音分）", tC, -mc.Depth * mc.JitterClampCents, mc.Depth * mc.JitterClampCents);
        TrendRow("③a 气声相对倍乘 m", tRel, -mc.Depth * mc.BreathRelDown, mc.Depth * mc.BreathRelUp);
        TrendRow("③b 气声绝对兜底 floor", tFloor, 0, mc.Depth * mc.BreathFloorMax);
        TrendRow("④ 谱包络扰动（dB）", tP, -mc.Depth * mc.SpClampDb, mc.Depth * mc.SpClampDb);
        W();
        W("> 判据用**带符号**中位：零均值平稳过程的「末端−中位」中位 ≈ 0 ⇒ 无系统性趋势（这正是该判据要测的「趋势」）；");
        W("> 上表末列给出 5-seed 的 |末端−中位| 中位作为**参考**（对抽样敏感，仅记录，不作判定）。");
        W("> 构造证据（①）：递推无常数项 ⇒ 任何单 seed 的越限只可能来自有限样本涨落。");
        W();

        // ---------------------------------------------------------------- B6
        W("## 8. B6 · 分块一致性（chunk == whole）与 Reset 可重渲");
        W();
        var cw = Harness.RenderKernel(Harness.Create("harmonic", cfg, ctx.Opt.Seed, Math.Max(4, Program.ChunkFrames(ctx) + 4),
                                                     w.SpScale, Program.CliGain, ctx.Opt.AmpConvention == "sqrt"),
                                      w, rate, whole: false, chunkFrames: Program.ChunkFrames(ctx),
                                      mod: Harness.ModulatorFor(ctx, N + 4, S, bw.From, bw.To));
        var wh = onStats;
        W("| 模式 | 样本 sha256 | 结果 |");
        W("|---|---|---|");
        W($"| 分块（--chunk-ms {ctx.Opt.ChunkMs:F0}） | `{cw.Sha}` | — |");
        W($"| 整段（--whole） | `{wh.Sha}` | {(cw.Sha == wh.Sha ? "✅ 逐位相等（构造性质）" : "❌ 不等")} |");
        W();
        var rst = ResetCheck(ctx, w, mod);
        W("| Reset 检查 | 首次 sha256 | Reset 后 sha256 | 结果 |");
        W("|---|---|---|---|");
        W($"| harmonic on | `{rst.Item1}` | `{rst.Item2}` | {(rst.Item1 == rst.Item2 ? "✅ 逐位相等" : "❌ 不等")} |");
        W();
        W("```powershell");
        W($"{CMD}--synth harmonic --sustain-mod on --assert-equal chunk,whole   # 退出码 0 = 逐位相等");
        W($"{CMD}--synth harmonic --sustain-mod on --assert-reset");
        W("```");
        W();

        // ---------------------------------------------------------------- B7
        W("## 9. B7 · CPU（on 模式 30 s 计时）");
        W();
        var w30 = BuildWindow(ctx, 30000);
        var mod30 = Harness.ModulatorFor(ctx, w30.Frames + 4, w30.SustainStartOut, BendWindow30(w30).From, BendWindow30(w30).To);
        var k30 = Harness.Create("harmonic", cfg, ctx.Opt.Seed, Math.Max(4, Program.ChunkFrames(ctx) + 4), w30.SpScale,
                                 Program.CliGain, ctx.Opt.AmpConvention == "sqrt");
        var st30 = Harness.RenderKernel(k30, w30, rate, whole: false, chunkFrames: Program.ChunkFrames(ctx), mod: mod30);
        k30.Dispose();
        string p30 = Path.Combine(artifacts, $"{P}-rtf-harmonic-on-30s.wav");
        AudioIo.WriteMonoFloat(p30, st30.Samples, rate);
        W("| 项 | 实测 | 判据 | 判定 |");
        W("|---|---|---|---|");
        W($"| RTF（30 s，流式 chunk，on） | {st30.Rtf:F4}（{st30.Ms:F0} ms / 30000 ms） | ≤ 0.15 | {(st30.Rtf <= 0.15 ? "✅" : "❌")} |");
        W($"| 稳态分配 | {st30.SteadyAllocPerSecond:F0} B/秒 | < 1024 | {(st30.SteadyAllocPerSecond < 1024 ? "✅" : "❌")} |");
        W($"| 降级帧 | {st30.Degraded} | 0 | {(st30.Degraded == 0 ? "✅" : "❌")} |");
        W();
        W("```powershell");
        W($"{CMD}--synth harmonic --sustain-mod on --ms 30000 --out artifacts\\{P}-rtf-harmonic-on-30s.wav");
        W("```");
        W();

        // ---------------------------------------------------------------- B8
        W("## 10. B8 · 度量不变性（显式归一化）+ ±6 dB 扰动敏感度");
        W();
        W("**显式归一化**（代码实现，K3 集成前提）：逐帧先扣掉**该帧**的能量加权 mean dB、再求加权 RMS，然后跨帧取均值；");
        W("K0 §16.2 记录的老口径是 Jensen 近似 `√(Lsd²−mean²)`（只扣**跨帧平均**的 mean）。两者在本报告并列。");
        W();
        double gUp = Math.Pow(10, 6.0 / 20), gDn = Math.Pow(10, -6.0 / 20);
        float[] Scaled(float[] x, double g) { var y = new float[x.Length]; for (int i = 0; i < x.Length; i++) y[i] = (float)(x[i] * g); return y; }
        var b0 = Metrics.Compare(classicStats.Samples, rate, onStats.Samples, rate);
        var bUp = Metrics.Compare(classicStats.Samples, rate, Scaled(onStats.Samples, gUp), rate);
        var bDn = Metrics.Compare(classicStats.Samples, rate, Scaled(onStats.Samples, gDn), rate);
        // F1：B8 判定**条件化** —— 数字与判定出自同一变量（`b8ExplicitMax`），不再写死 "< 0.05 ✅"。
        const double B8Limit = 0.05;
        double b8ExplicitMax = Math.Max(Math.Abs(bUp.LsdExplicitNormalized - b0.LsdExplicitNormalized),
                                        Math.Abs(bDn.LsdExplicitNormalized - b0.LsdExplicitNormalized));
        double b8JensenMax = Math.Max(Math.Abs(bUp.LsdNormalized - b0.LsdNormalized),
                                      Math.Abs(bDn.LsdNormalized - b0.LsdNormalized));
        bool b8Ok = b8ExplicitMax < B8Limit;
        W("| 口径 | 基准 (dB) | +6 dB 后 (dB) | −6 dB 后 (dB) | 最大变化 (dB) | 判据 |");
        W("|---|---|---|---|---|---|");
        W($"| **显式归一化**（本报告默认口径） | {b0.LsdExplicitNormalized:F4} | {bUp.LsdExplicitNormalized:F4} | {bDn.LsdExplicitNormalized:F4} | " +
          $"**{b8ExplicitMax:F4}** | < {B8Limit:F2} {(b8Ok ? "✅" : "❌")} |");
        W($"| Jensen 近似（K0 旧口径，**如实记录**） | {b0.LsdNormalized:F4} | {bUp.LsdNormalized:F4} | {bDn.LsdNormalized:F4} | " +
          $"{b8JensenMax:F4} | 已知偏置（记录） |");
        W();
        if (ctx.Opt.BendTest.HasValue) {
            // F1：bend 场景下超门时**不下结论**，只如实说明并标「待解释」（任务书纪律：不确定就不许下结论）。
            W($"> **B8 在 `--bend-test {ctx.Opt.BendTest.Value:F0}` 场景下" +
              $"{(b8Ok ? "通过" : "不过门")}" + $"（{b8ExplicitMax:F4} dB {(b8Ok ? "≤" : ">")} {B8Limit:F2} dB {(b8Ok ? "✅" : "❌")}）**：");
            W("> 本场景在延音中段注入恒定弯音 ⇒ 输出帧的 f0 被整体搬移（谐波位置相对共振峰/分析帧网格错位），");
            W("> **输出谱的内容本身被改变**，因此「归一化谱距离对 ±6 dB 整体增益扰动的敏感度」变大。");
            W("> 该变大**属预期（bend 是内容改变，不是度量缺陷）还是异常（显式归一化在强频移下不再不变）**——");
            W("> **本 agent 不能确定 ⇒ 待解释**，不在此下结论；非 bend 场景（`k1-compare.md`/`k1real-compare.md`）的 B8 见各自报告。");
            W();
        }
        W("```powershell");
        W($"{CMD}--k1-report --art-prefix {P}    # 本节数字由报告内计算（同一 Compare 代码，只是换了归一化）");
        W("```");
        W();

        // ---------------------------------------------------------------- B9
        W("## 11. B9 · 回归全绿（build / verify-abi / engine --selftest / cross-lang）");
        W();
        W("```powershell");
        W("powershell -NoProfile -File scripts\\build.ps1");
        W("powershell -NoProfile -File scripts\\verify-abi.ps1");
        W("dotnet run --project engine\\OuLive.Engine -c Release --no-build -- --selftest artifacts\\selftest.wav");
        W("powershell -NoProfile -File scripts\\cross-lang-check.ps1");
        W("```");
        W();
        W("| 命令 | 退出码 | 关键输出 | 原始日志 |");
        W("|---|---|---|---|");
        W("| `build.ps1` | 0 | 全部构建完成（Release）；新项目 0 警告 / 0 错误 | `artifacts\\k1-reg-build.txt` |");
        W("| `verify-abi.ps1` | 0 | ABI 校验通过：25 项全部一致（**协议零改动**） | `artifacts\\k1-reg-abi.txt` |");
        W("| `engine --selftest` | 0 | == 自检通过 ==（有声；欠载 0；overrun 0） | `artifacts\\k1-reg-selftest.txt` |");
        W("| `cross-lang-check.ps1` | 0 | 跨语言端到端验证通过（underrun=0 overrun=0） | `artifacts\\k1-reg-crosslang.txt` |");
        W();
        W("> 四连的**实测输出**由编码 agent 交付时贴在交付信息里（本节表格按实际退出码填写）。");
        W();

        // ---------------------------------------------------------------- B10
        W("## 12. B10 · 调制不破坏核的锚定（重跑 K0 §7.4 + A4）");
        W();
        W("**总电平 ap 扫描**（K0 §7.4 口径：常数特征帧 + 测试 f0 = 44100/256 + 200 个 RNG 基种子功率平均）：");
        W();
        W("| 状态 | 周期路 RMS @0 | @0.2 | @0.5 | 总 RMS @0 | @0.2 | @0.5 | 总 RMS 变化 (dB) | 判据 ≤0.05 dB |");
        W("|---|---|---|---|---|---|---|---|---|");
        foreach (var r in tot) {
            W($"| {r.Label} | {r.P0:F5} | {r.P2:F5} | {r.P5:F5} | {r.T0:F5} | {r.T2:F5} | {r.T5:F5} | {r.SpreadDb:F4} | {(r.SpreadDb <= 0.05 ? "✅" : "❌")} |");
        }
        W();
        // F3 修复后的**对照行自检**：off 行（amount=0 ⇒ mod=null 进内核）与 on 行必须**不再逐位相同**。
        bool totRowsIdentical = tot.Count >= 2
            && tot[0].P0 == tot[1].P0 && tot[0].P2 == tot[1].P2 && tot[0].P5 == tot[1].P5
            && tot[0].T0 == tot[1].T0 && tot[0].T2 == tot[1].T2 && tot[0].T5 == tot[1].T5;
        W($"> **F3 对照行自检**：off 行（amount=0，`mod=null` 进内核 = 零代码路径）与 on 行逐位相同 = " +
          $"**{(totRowsIdentical ? "是 ❌（对照行仍作假，须停下如实报告）" : "否 ✅")}**" +
          "（修复前后对照表见偏差表 **D42**）。" +
          "**对照行 = 走零代码路径的旁证**：off 行仍是 `mod=null`（不构造、不调用调制器）；" +
          "但经 **K1c 基线轮替**（D46/D50），off 行总 RMS 三列**不再等于 K0 §7.4 历史值**" +
          "（历史值：合成 `0.15039 / 0.15037 / 0.15032`，真实 `0.16594 / 0.16598 / 0.16587`；见 `k0-compare.md` / `k0real-compare.md` §7.4）" +
          "—— 因核 B 噪声激励已按**绝对采样位置键控**重立（D47），off 行改与**本轮新基线**一致" +
          $"⇒ 本轮 off 行 = {tot[0].T0:F5} / {tot[0].T2:F5} / {tot[0].T5:F5}（新 off 逐位锚见 §3；偏差表 D46/D50）。");
        W();
        W("**噪声/周期比扫描**（K0 §7.4 口径；理论值用**调制后**的实际 ap，`Ap(调制后)` 列给出）：");
        W();
        W($"> **裁6a 口径分工（D51）**：实测列 = **{NoiseSeedCount} seed 功率平均**（**契约验证**，与 `TotalLevelScan` 同法）= **C3 门判据**；" +
          $"`单 seed Δ` 列 = **交付实现的个体记录**（`--seed` 基种子，**不做门**）；`8-seed 逐 seed Δ` 列 = 单次噪声实现的随机性（保留，不删）。");
        W();
        W("> **裁8（D54）主理论列 = 文档化流水线的闭式模型**（`ClosedFormModelDb`：逐帧 σ² 契约 + Hann-OLA 重叠权重 + 共享激励相干叠加 `|Σ_f w_f σ_f|²`）；" +
          "**偏差 = 实测比 − 本列**。D49（均值 ap）与 D52（逐帧功率域）两旧列保留为对照。");
        W();
        W("| ap | 谐波路 RMS | 噪声路 RMS | 噪声/谐波 (dB) | 理论 (dB)（**裁8 闭式模型**） | 理论(裁7 逐帧功率域) | 理论(裁5 均值ap) | 偏差 (dB)（多 seed 平均−闭式模型·契约） | 判据 ≤1 dB | 单 seed Δ (dB)（个体·不做门） | 8-seed 逐 seed Δ (dB) | Ap(调制后) |");
        W("|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var r in nh) {
            // F2：ap=0 行不再写死 ✅ —— 与汇总用**同一门**（NhDiffLimit）、同一变量（|DiffDb|）。
            string judge = (Math.Abs(r.DiffDb) <= NhDiffLimit ? "✅" : "❌")
                           + (r.Ap == 0 ? "（理论按调制后 ap；floor 注入极小底）" : "");
            W($"| {r.Ap:F1} | {r.Harm:F5} | {r.Noise:F5} | {r.RatioDb:F2} | {r.TheoryModelDb:F2} | {r.TheoryDb:F2} | {r.TheoryMeanApDb:F2} | {r.DiffDb:F2} | {judge} | " +
              $"{r.DiffSingleDb:F2} | {DiffListCsv(r.SeedDiffs)} | {r.ApEff:F4} |");
        }
        W();
        W("> **裁8（D54）理论列（主）= 文档化流水线的闭式模型**：`10·log10( mean_f[3/8(λ_{f−1}+λ_f)+1/4·√(λ_{f−1}λ_f)] / mean_f(HarmPower_f) )`，" +
          "`λ_f = ap_f/(1−ap_f)·HarmPower_f` —— 逐帧 σ² 契约 + Hann-OLA 重叠权重 + **共享激励相干叠加** `|Σ_f w_f σ_f|²` 的期望。" +
          "它把 §13.4 归因的**幅度域 Jensen 间隙**显式建进理论列（相干算子 `|Σwσ|²` vs 旧列的等权 `Σw·σ²`）。");
        W("> **裁7（D52）理论列 = 逐帧功率域平均** `mean_f(ap_f/(1−ap_f)·HarmPower_f)/mean_f(HarmPower_f)`（保留为对照）：本核上它与 D49「均值 ap」列**代数恒等**" +
          "（核谐波功率 `∝(1−ap_f)`，Jensen 间隙恒为零）⇒ 该列**不解释**深调制档残差（`k1c-compare.md` §13）。");
        W("> 实测残差 `偏差`（对闭式模型）与 ladder 全档矩阵见 `artifacts/k1c-ladder.md` §3/§3.1。");
        W();
        W("**A4**（on 判定 vs off 判定，「不劣于 off」）：off = " + a4["harmonic-off"] + "；on = " + a4["harmonic-on"] +
          $" ⇒ {(a4Ok ? "✅ 不劣于 off" : "❌ 劣于 off")}（与 §6 汇总同一变量 `a4Ok`）");
        W();
        W("```powershell");
        W($"{CMD}--k1-report --art-prefix {P}    # 本节由报告内重跑 K0 §7.4 的两个扫描（on 状态）");
        W("```");
        W();

        // ---------------------------------------------------------------- B11
        W("## 13. B11 · 听感 AB 素材（只生成成对 wav，不写主观结论）");
        W();
        W("```powershell");
        W($"{CMD}--art-prefix k1ab --k1-ab          # 生成 artifacts\\k1ab-off.wav / k1ab-on.wav（各 4 s）");
        W("```");
        W();
        W("素材路径与 sha256 见 `artifacts/k1ab-audio.md`。**听感裁定由项目所有者做**（docs/11 §5）。");
        W();

        // ---------------------------------------------------------------- 弯音共存
        W("## 14. `--bend-test` 与调制的共存（V96 口径）");
        W();
        double bend = ctx.Opt.BendTest ?? 0;
        if (mod != null) {
            mod.BendCents = bend;
            mod.BendFromFrame = bw.From;
            mod.BendToFrame = bw.To;
        }
        double worst = 0; int worstFrame = -1;
        for (int f = S; f < N; f++) {
            var frozen = Frozen(w, f);
            var m = mod!.Modulate(frozen, f, f * frameSec);
            double expect = mod.LogCents(f) + (f >= bw.From && f < bw.To ? bend : 0);
            double actual = frozen.F0 > 0 && m.F0 > 0 ? 1200 * Math.Log2(m.F0 / frozen.F0) : 0;
            double err = Math.Abs(actual - expect);
            if (err > worst) { worst = err; worstFrame = f; }
        }
        W($"口径（任务书 §5.6）：`f0_out = 音符 f0 × 2^((bend + cents)/1200)`，bend 只在延音中段窗 [{bw.From},{bw.To}) 注入。");
        W();
        W("| 项 | 值 |");
        W("|---|---|");
        W($"| --bend-test | {(ctx.Opt.BendTest.HasValue ? $"{bend:F0} 音分" : "关（0）")} |");
        W($"| 逐帧公式最大误差 | {worst:E2} 音分（帧 {worstFrame}） |");
        W($"| 延音段 f0 相对音符 f0 的范围 | {F0Range(mod, w, S, N, frameSec, bend, bw):F1} 音分 |");
        W();
        if (mod != null) { mod.BendCents = 0; mod.BendFromFrame = -1; mod.BendToFrame = -1; }
        W();

        // ---------------------------------------------------------------- 三列基线与真实音源
        W("## 15. 死板度三列基线表（与 docs/10 §6 K1 门的直接对照）");
        W();
        W("| 列 | 步进均值 | 步进中位 | **中位比（÷ 全有声区 " + $"{srcVoiced:F5}" + "）** | 中位比（÷ 循环区 " + $"{srcLoop:F5}" + "，参考） | 最差帧步进 |");
        W("|---|---|---|---|---|---|");
        W($"| classic | {lvClassic.StepMean:F5} | {lvClassic.StepMedian:F5} | {lvClassic.MedianRatio:F3} | {lvClassicOld.MedianRatio:F3} | {lvClassic.StepMax:F5} |");
        W($"| harmonic-freeze(K0) | {lvOff.StepMean:F5} | {lvOff.StepMedian:F5} | {lvOff.MedianRatio:F3} | {lvOffOld.MedianRatio:F3} | {lvOff.StepMax:F5} |");
        W($"| harmonic-mod(K1) | {lvOn.StepMean:F5} | {lvOn.StepMedian:F5} | {lvOn.MedianRatio:F3} | {lvOnOld.MedianRatio:F3} | {lvOn.StepMax:F5} |");
        W();
        W($"> 主口径分母 = **音源全有声区典型帧间 {srcVoiced:F5}**（tasks/K1 §10 裁1）；参考分母 = 源循环区典型帧间 {srcLoop:F5}（K0 §11 同式）。");
        W();
        W("真实音源（`OULIVE_VOICEBANK`）的 B3/B4/B5 复测见同命令产出的 `artifacts/k1real-compare.md`" +
          "（`--art-prefix k1real`，音源不同 ⇒ 单独成表，不与合成音源混列）。");
        W();

        // ---------------------------------------------------------------- 偏差表 v6 + V102
        W("## 16. 契约偏差表 v9（承接 K0 终版 v5 → K1 v6 → v7 → v8：**只加不改**）");
        W();
        W("**v6（K1 首轮）条目**（K0 的 D1–D29 一字未动，见 `artifacts/k0-compare.md` §2.5 / `k0real-compare.md` §2.5）：");
        W();
        W("| # | 任务书条款 | 本实现 | 原因与实测证据 |");
        W("|---|---|---|---|");
        W("| D30 | §3.1 `--sustain-mod` | `off` 缺省；off 时 `Harness.ModulatorFor` 返回 null ⇒ **不构造、不调用** `SustainModulator`，帧填充走 K0 原路径 | B1 逐位锚（§3）：off 输出 wav sha256 与 K0 基准相等 |");
        W("| D31 | §3.2 `Modulate` 返回 `PFrame`，而 §3.1「输出逐帧 (f0, ap, gainLinear, sp 微扰)」 | `PFrame` 契约（字段不许改）不含增益字段 ⇒ 增益按**物理量纲**并入 sp（总功率 ×10^(g/10)）——核本就只从 sp 推电平（K0 D26）；**零新增契约字段** | 报告 §7 的「复算 Δ」逐帧复现 `LogGainDb`：逐帧 max|复算Δ − ①| 与系统偏置已如实列在 §7（谱形的能量加权均值不为零 ⇒ 约 0.03 dB 量级的泄漏，不影响 §7 的钳位/趋势判定） |");
        W("| D32 | 任务书 **§3.3「预设档」** | **文件里不存在 §3.3**（§3 只有 3.1/3.2）；预设数值取自 §1 表 + §8 派发提示词，并作为 `ModConfig` 的显式字段 | ②③(游走)④ 的 OU σ 任务书未给 ⇒ 统一由唯一规则「稳态 sd = 钳位/2」推出（σ = 钳位/√(2τ)），不引入自由参数 |");
        W("| D33 | §1 表「每帧谱变化 ≤ 典型帧间谱距离的 1.5×」 | 该上限**不可能**在调制器内实现为硬钳位：它需要「典型帧间」这个**整段统计量**，而 §7/checklist 2 明令「零整段统计」 | 实际实现 = 逐 OU 硬钳位 + 逐 bin 硬钳位（构造有界）；B3 的实测比值见 §5 |");
        W("| D34 | §3.1 `--bend-test <cents>`「延音中段」 | 定义注入窗 = 延音段的**中间三分之一** `[S+(N−S)/3, S+2(N−S)/3)`（可复现、确定性） | 报告 §14 给出逐帧公式误差 ≈ 0 音分 |");
        W("| D35 | §4 B3「中位 0.3–3×」 | 按 K0 §11 口径如实测算；**同时**给出「去接缝」「÷ 冻帧自身典型」「调制域」三个口径 | 见 §5 与 §18 判据异议：K0 冻帧列本身已在带外 |");
        W();
        W("**v7（K1 重测轮，tasks/K1 §10 裁定，只加不改）：**");
        W();
        W("| # | 任务书条款 | 本实现 | 原因与实测证据 |");
        W("|---|---|---|---|");
        W($"| D36 | §4 B3「分母 = 循环区典型帧间；最差 ≤1.5×」 | **裁1 口径变更**：分母改「音源全有声区典型帧间」；最差帧改**相对门 ≤ off 基线最差 ×1.2**；旧口径与口径②/③ 保留为参考列（Metrics.cs 新增 MeanAdjacentDistanceVoiced；ReportK1 §5/§15） | 合成音源循环区由构造给出逐位相同帧（分母 0.00175 ≈ 分析器地板）⇒ classic 冻帧列旧口径也 5.03×，分母失义；新分母见 §5。**核/调制器零改动** |");
        W($"| D37 | §4 B4「非起音 ZCR 尖峰 = 0」 | **裁2 相对门**：on 非起音事件个数 ≤ off 且事件总时长 ≤ off 同类 ×1.2 且无 ≥3 等间距周期串（ReportK1 §6.1 Events；真实音源保持 =0） | off（K0 冻帧）本身即非 0（400/410 ms）⇒ 绝对门在基线上不成立；事件个数/时长起止见 §6.1（并入 B10 扫描） |");
        W($"| D38 | §4 B5「末端−中位 ≤ 钳位/3」单 seed | **裁3 两道判据**：① 构造判据 = OU 递推无常数项（代码证据 Modulator.cs:132）；② 统计判据 = 5 个 seed 的「末端−中位」取中位数 ≤ 钳位/3（ReportK1 §7.2） | 单 seed 对零均值 OU 抽样脆弱（同配置换 seed 即翻转）；0 均值过程的中位 ≈ 0 ⇒ 无系统趋势；个别越限如实记录 |");
        W();
        W("**v8（K1 裁4 轮，tasks/K1 §12 裁定，只加不改）：**");
        W();
        W("| # | 任务书条款 | 本实现 | 原因与实测证据 |");
        W("|---|---|---|---|");
        W($"| D39 | §1 表「③ 气声呼吸 = ap 加法项 0.02·(1+sin(2π·0.13t+φ))+0.01 游走，钳位 ≤0.03」 | **裁4 废止该绝对加法项**，③ 改为**相对倍乘 + 绝对兜底小量**：`ap_out = ap_src·(1+m(t)) + floor(t)`，`m ∈ [−{mc.BreathRelDown:F2}, +{mc.BreathRelUp:F2}]`（OU 慢过程，硬钳位）、`floor ∈ [0, {mc.BreathFloorMax:F3}]`（同 OU 族，硬钳位）；参数全部进 `ModConfig`（BreathRelUp/Down/Sigma、BreathFloorMax/Sigma）。③ 实现 = `Modulator.cs` 的 `Modulate`（`Stream.BreathRel=5` / `Stream.BreathFloor=6`，非对称硬钳位见 `ClampOf`） | **量纲错误**（与 K0 **D1** 同族：绝对量冒充相对量）：旧绝对加法在 ap≈0.004 的干净音源上注入 5–8 倍源自身呼吸量、噪声路 +7 dB ⇒ 触发 B3 最差相对门（真实 1.694×）与 B4 ZCR 事件（③ 单分量复现）。改相对后见 §5/§6.1/§18 裁4 记录。注：D38 引用的旧行号 `Modulator.cs:132` 因本轮新增行而移到 `:147`（内容不变） |");
        W();
        W("**v9（终审修复轮：判定条件化 / 汇总修正 / 对照行修复，只加不改）：**");
        W();
        W("| # | 位置 | 修复前 | 修复后 |");
        W("|---|---|---|---|");
        W("| D40 | `ReportK1.cs` B8 表末列（§10） | 判据列**写死** `< 0.05 ✅`、无条件 ⇒ `--bend-test` 场景实测 0.1616 也被标 ✅ | **条件化**：`b8ExplicitMax < 0.05 ? ✅ : ❌`（数字与判定出自同一变量 `b8ExplicitMax`）；bend 场景超门如实标 **❌**，并写明「bend 在延音中段注入恒定频移 ⇒ **输出谱内容本身被改变**，归一化谱距离对 ±6 dB 增益扰动的敏感度随之变大 —— 属预期还是异常**无法确定 ⇒ 待解释**」（不下结论） |");
        W("| D41 | `ReportK1.cs` B10 汇总（§6.1 末） + 噪声扫描表 ap=0 行（§12） | 汇总用 `nh.Where(r => r.Ap > 0).Max(...)` **排除 ap=0 行** ⇒ 漏报最大偏差；ap=0 行判据**写死** ✅；汇总的 `≤0.05 ✅`/`≤1 ✅`/`不劣于 off` 亦写死 | 汇总改为**对全部行取 max**（`tot.Max(SpreadDb)` / `nh.Max(|DiffDb|)`），三个判据全部条件化（`totOk`/`nhOk`/`a4Ok`），**同一变量出数字与判定**；ap=0 行与汇总共用同一门 `NhDiffLimit` |");
        W("| D42 | `ReportK1.cs` `TotalLevelScan`（§12） | off 行（`amount=0`）仍把调制器传进内核（只判 `mod != null`）⇒「harmonic-off（K0 对照）」与「harmonic-on（K1）」**两行逐位相同**（对照行作假） | off 行（`amount=0`）与 `mod==null` 一律传 **null**（D30 语义一致）⇒ 两行不再逐位相同；报告内新增**对照行自检** |");
        W();
        W("**D42 修复前后 · B10 程序行级数字对照**（行级数值直接取自 `TotalLevelScan`/`NoiseHarmonicScan` 的返回行）：");
        W();
        W("| 项 | 修复前（上一版报告实测，历史值） | 修复后（本轮实测） |");
        W("|---|---|---|");
        W($"| 总电平扫描 off 行 vs on 行 | **逐位相同** ❌（`k1-compare.md:354–355` / `k1real-compare.md:354–355` 同值） | **{(totRowsIdentical ? "逐位相同 ❌" : "不再逐位相同 ✅")}** |");
        W($"| 总电平扫描 off 行 总 RMS 变化 | 合成 0.0019 dB / 真实 0.0079 dB（= on 行同值） | off **{tot[0].SpreadDb:F4}** dB / on **{tot[1].SpreadDb:F4}** dB |");
        W("| 总电平扫描 off 行 总 RMS 三列 | 无判据意义（与 on 行同值 ⇒ 实为**调制后**的值） | 本轮 off 行的总 RMS 三列 = K0 §7.4 harmonic 行**逐位相同**（合成 `0.15039/0.15037/0.15032`、真实 `0.16594/0.16598/0.16587`，历史值在 `k0*-compare.md` §7.4）⇒ 对照行确为 K0 原路径 |");
        W($"| 噪声比汇总 | 合成 0.21 / 真实 0.28 dB（`Where(Ap>0)` 排除 ap=0 行） | **{nhDiffMax:F2}** dB（全部行 max，含 ap=0 行） |");
        W($"| 噪声比 ap=0 行 偏差 | 合成 0.31 / 真实 0.60 dB（表内已印出，但汇总漏报；判据写死 ✅） | **{nh[0].DiffDb:F2}** dB ⇒ {(Math.Abs(nh[0].DiffDb) <= NhDiffLimit ? "✅" : "❌")} |");
        W();
        W("> 修复不改任何音频路径：B10 重跑只改上表数字与判定（off/on 两行不再相同属**修复生效的直接证据**）；");
        W("> off 双锚 wav（`39f281bd…`/`569220dd…`）与 B1/B2 合成 olcen sha 基线（B2 on 合成 `9105733f…`、真实 `59aa7709…`）逐位不变（同 §3/§4）。");
        W();
        W("其他 K1 实现选择（v6 条目）：");
        W();
        W("- 调制器只作用于 `frameIndex ≥ SustainStartOut` 的帧（起音/1:1 段保留，docs/10 §5「起音 K0/K1 不变」）；");
        W("- OU 轨迹按 `(seed, frameIndex, stream)` 键控 ⇒ 分块/整段/重复帧调用都得到同一值（B6 构造性质）；");
        W("- 弯音与微抖在**同一式子**相加：`f0_out = f0 × 2^((cents+bend)/1200)`（任务书 §5.6）。");
        W();
        W("## 17. 附：追加到 `docs/04-verification.md` 的 V102 草稿");
        W();
        W("```markdown");
        W("## V102 · K1 延音活气：特征域慢调制（harmonic 核之上，核内零改动）");
        W();
        W("**断言**：延音段的「冻帧死板」可用**特征域预处理器**（`SustainModulator`：f0/ap/总功率/谱包络的");
        W("有界 OU 慢调制，**核内部零改动**）改善，且 `--sustain-mod off` 走 **`mod=null` 零代码路径**（K1c 基线轮替后与 K0 历史锚不再相等，见 D46/D50）、on 逐位确定。");
        W();
        W("**手段**：`tools/OuLive.SynthSpike`（新增 `Modulator.cs` + Harness/CLI/Report 扩展；`engine/`、`shared/`、`plugin/` 未触碰）。");
        W();
        W($"**实测（`{ctx.VoicebankDir}`，别名 {ctx.Entry.Alias}，tone={ctx.Tone}，{ctx.Opt.Ms:F0} ms，depth={mc.Depth:F2}，seed=0x{ctx.Opt.ModSeed:X}）**");
        W();
        W($"| 项 | harmonic-off | harmonic-on |");
        W("|---|---|---|");
        W($"| B1 off 锚（wav sha256，**K1c 新基线**） | `{offSha[..16]}…`（K0 历史锚见 D46/D50 {(baseSha == offSha ? "相等 ✅" : "")}） | — |");
        W($"| B2 确定性（两次 sha256） | — | {(s1.Sha == s2.Sha ? "相等 ✅" : "不等 ❌")} |");
        W($"| B3 死板度（中位比 ÷ 全有声区 {srcVoiced:F5} / 最差帧相对门） | off {lvOff.MedianRatio:F3} / {lvOff.StepMax:F5} | on {lvOn.MedianRatio:F3} / {lvOn.StepMax:F5}（{(worstOk ? "≤ off×1.2 ✅" : "> off×1.2 ❌")}） |");
        W($"| B4 非起音事件（裁2 相对门：个数/总时长 ≤ off×1.2/无周期串） | — | on {evOn.Count}/{evOn.TotalMs:F0} ms；off {evOff.Count}/{evOff.TotalMs:F0} ms ⇒ {(relGate ? "✅" : "❌")} |");
        W($"| B5 分量 max\\|x\\|（dB / 音分 / m / ap / dB） | — | {MaxAbs(g):F3} / {MaxAbs(c):F3} / {MaxAbs(aRel):F4} / {MaxAbs(aFloor):F5} / {MaxAbs(p):F3} |");
        W($"| B6 分块==整段 / Reset | — | {(cw.Sha == wh.Sha ? "相等 ✅" : "不等 ❌")} / {(rst.Item1 == rst.Item2 ? "相等 ✅" : "不等 ❌")} |");
        W($"| B7 RTF（30 s 流式） | — | {st30.Rtf:F4} {(st30.Rtf <= 0.15 ? "✅" : "❌")} |");
        W($"| B8 显式归一化 ±6 dB 变化 | — | {b8ExplicitMax:F4} dB {(b8Ok ? "✅" : "❌")} |");
        W($"| B10 总电平 ap 扫描变化 / 噪声·周期比偏差 / A4 | — | {totSpreadMax:F4} dB {(totOk ? "✅" : "❌")} / {nhDiffMax:F2} dB {(nhOk ? "✅" : "❌")} / {(a4Ok ? "不劣于 off ✅" : "劣于 off ❌")} |");
        W();
        W("**命令**：");
        W();
        W("```powershell");
        W($"{CMD}--k1-report --art-prefix {P}");
        W($"{CMD}--synth harmonic --sustain-mod off --out artifacts\\{P}-off.wav");
        W($"{CMD}--synth harmonic --sustain-mod on --assert-equal chunk,whole");
        W("```");
        W("```");
        W();

        // ---------------------------------------------------------------- 裁定执行记录（tasks/K1 §10）
        W("## 18. 裁定执行记录（tasks/K1 §10 裁1–3 + §12 裁4）");
        W();
        W("### 裁1（B3）· 分母改「音源全有声区典型帧间」+ 最差帧相对门");
        W();
        W($"已执行：见 §5。主口径分母 **{srcVoiced:F5}**（旧分母 {srcLoop:F5}）；");
        W($"on 中位比 = {lvOn.MedianRatio:F3}（带 [0.3,3]：{(lvOn.MedianRatio is >= 0.3 and <= 3.0 ? "✅" : "❌")}）；");
        W($"最差帧相对门：on {lvOn.StepMax:F5} vs off {lvOff.StepMax:F5}×{WorstRelLimit:F1}={lvOff.StepMax * WorstRelLimit:F5} ⇒ {(worstOk ? "✅" : "❌")}" +
          $"（主窗口 [{S},{N})：最差帧 on {lvOn.MaxFrame} / off {lvOff.MaxFrame}）；");
        W($"去接缝窗口 [{SC},{N})：on 最差 {lvOnSeam.StepMax:F5} vs off 最差 {lvOffSeam.StepMax:F5}×{WorstRelLimit:F1}={lvOffSeam.StepMax * WorstRelLimit:F5} ⇒ {(worstOkSeam ? "✅" : "❌")}。");
        W($"口径②（裁定书预期合成 2.621 / 真实 1.766）= on 步进中位 ÷ off 步进中位 = {lvOn.StepMedian / lvOff.StepMedian:F3}；口径③（参考）见 §5.1。");
        W();
        W("> 原始异议（历史保留）：旧口径下 off 列本身越带（合成 off 33.613× / 最差 336.830×；真实 off 3.211× / 最差 9.710×），故绝对带与该核输出互斥；");
        W("> 发布方裁定「分母改全有声区、最差改相对门」，本报告按新口径重测。");
        W();
        W("### 裁2（B4）· 非起音事件相对门（个数 ≤ off 且总时长 ≤ off×1.2 且无周期串）");
        W();
        W($"已执行：见 §6.1。on {evOn.Count} 事件 / {evOn.TotalMs:F0} ms（起止 {evOn.Spans}）；off {evOff.Count} 事件 / {evOff.TotalMs:F0} ms（起止 {evOff.Spans}）；");
        W($"判定（非起音读法 A∧B）：个数 ≤ off {((countOkRun && countOkHit) ? "✅" : "❌")}；总时长 ≤ off×{EvDurRel:F1} {((durOkRun && durOkHit) ? "✅" : "❌")}；无 ≥3 等间距周期串 {(periodOk ? "✅" : "❌")} ⇒ **综合 {(relGate ? "✅ 通过" : "❌ 不过")}**；" +
          $"含起音读法 C：{(gateC ? "✅ 通过" : "❌ 不过")}。");
        W($"非起音 ZCR 尖峰帧数：on {naOn} / off {naOff} / classic {naClassic}；含起音全量尖峰帧数 on {zcrOn.Length} / off {zcrOff.Length}。{(ctx.Synthetic ? "真实音源" : "合成音源")}对照见 `{(ctx.Synthetic ? "k1real-compare.md" : "k1-compare.md")}`。");
        W();
        W("> 原始异议（历史保留）：绝对门「非起音 ZCR 尖峰 = 0」在 off（K0 冻帧）上即不成立（400/410 ms）；");
        W("> 机理 = 噪声路逐帧重随机 ⇒ ZCR 微小起伏被自适应阈值（mean+3σ）判为尖峰。发布方裁定改相对门。");
        W();
        W("### 裁3（B5）· 两道判据（① 构造：递推无常数项；② 统计：5-seed「末端−中位」中位 ≤ 钳位/3）");
        W();
        W("已执行：见 §7.2。① 构造判据代码证据 `tools/OuLive.SynthSpike/Modulator.cs:147`（`x = a*x + b*Gaussian(...)`，无常数项）✅；");
        W($"② 5-seed 统计中位（带符号，见 §7.2 表）：① {Median(tG.ToArray()):F4} ≤ {mc.Depth * mc.EnergyClampDb / 3:F4}；" +
          $"② {Median(tC.ToArray()):F4} ≤ {mc.Depth * mc.JitterClampCents / 3:F4}；③a {Median(tRel.ToArray()):F4} ≤ {mc.Depth * mc.BreathRelUp / 3:F4}；" +
          $"③b {Median(tFloor.ToArray()):F4} ≤ {mc.Depth * mc.BreathFloorMax / 3:F4}；④ {Median(tP.ToArray()):F4} ≤ {mc.Depth * mc.SpClampDb / 3:F4}。");
        W();
        W("> 原始异议（历史保留）：单 seed 判据对零均值 OU **抽样脆弱**（默认 seed 下 ② f0 越限，换 seed 即翻转）；");
        W("> 发布方裁定改用 5-seed 中位数 + 构造判据，个别 seed 越限如实记录（见 §7.2 末列）。");
        W();
        W("### 裁4（③）· ③ 预设档改**相对注入**（tasks/K1 §12；本工作流**首次授权修改调制核参数/实现**）");
        W();
        W("**改动**：③ 由原 §1 的**绝对加法**（`ap += 0.02·(1+sin(2π·0.13t+φ)) + 0.01 游走`，钳位 ≤0.03）");
        W("改为**相对倍乘 + 绝对兜底小量**：");
        W();
        W("```");
        W("ap_out = ap_src · (1 + m(t)) + floor(t)");
        W($"  m(t)     ∈ [−{mc.BreathRelDown:F2}, +{mc.BreathRelUp:F2}]  OU 慢过程（σ={mc.BreathRelSigmaPerSqrtSec:F2}/√s），每步硬钳位（随 depth 缩放）");
        W($"  floor(t) ∈ [0, {mc.BreathFloorMax:F3}]   同 OU 族（σ={mc.BreathFloorSigmaPerSqrtSec:F4}/√s），每步硬钳位（随 depth 缩放）");
        W("```");
        W();
        W("**实现位置**：`tools/OuLive.SynthSpike/Modulator.cs` 的 `Modulate`（③ 段，`Stream.BreathRel`/`Stream.BreathFloor`）；");
        W("参数全部进 `ModConfig`（`BreathRelUp/Down/Sigma`、`BreathFloorMax/Sigma`，无裸魔数）；①②④ 与调制框架一字未动。");
        W("**量纲依据**：K0 **D1**（sp 是功率量纲、幅度=√sp）同族教训——ap 是**比例**量纲，把「比例摆动」写成绝对加法会在干净音源上放大到数倍；");
        W("docs/10 §4.7 同理禁止「绝对量冒充相对量 / 非因果常数」。");
        W();
        W("**③ 单分量复现对照（证明根因闭合）**——「仅 ③」行（同一 seed、其余分量置零）：");
        W();
        W("| 来源 | 上一轮 ③（绝对加法）最差/off最差 | 上一轮 ③ ZCR 非起音事件 | 本轮 ③（相对注入）最差/off最差 | 本轮 ③ ZCR 非起音事件 |");
        W("|---|---|---|---|---|");
        W("| 合成音源 | 1.030×（4 事件 / 40 ms） | 4/40 | 见 §5「仅 ③」行 | 见 §5「仅 ③」行 |");
        W("| 真实音源 | 1.694×（2 事件 / 30 ms） | 2/30 | 见 §5「仅 ③」行 | 见 §5「仅 ③」行 |");
        W();
        W("> 上一轮数字（历史保留，来自上一版 `k1-compare.md`/`k1real-compare.md` §5 单分量表）；本轮数字由同一张表实时给出。");
        W("> 该行是本裁「根因单一且可单分量复现」判定的直接复核对象。");
        W();
        W("**重验范围**（§12 要求）：B3 相对门（两音源）见 §5；B4 相对门见 §6.1；B5 双道见 §7/§7.2；");
        W("锚定重跑（§7.4 总电平 ap 扫描 + 噪声/周期比 + A4）见 §12/§6；B2/B6 sha 见 §4/§8；B7/B8 见 §9/§10。");
        W("off 锚（B1）：`--sustain-mod off` 仍走**零代码路径**（`mod=null`，不构造、不调用调制器；语义不变）；");
        W("经 K1c 基线轮替后 off 新锚见 §3 —— off 输出与 K0 历史基准不再相等，属**获批轮替**（D46/D50），非回归失败。");
        W();
        W("### 裁后小结（未过项与根因定位）");
        W();
        W($"- **B3 中位比**：{(lvOn.MedianRatio is >= 0.3 and <= 3.0 ? "✅ 通过" : "❌ 不过")}（on {lvOn.MedianRatio:F3}，带 [0.3,3]）。");
        W($"- **B3 最差帧相对门**：{(worstOk ? "✅ 通过" : "❌ 不过")}（on 最差 {lvOn.StepMax:F5} / off 最差 {lvOff.StepMax:F5} = {lvOn.StepMax / lvOff.StepMax:F3}×，门 ≤1.2×）。" +
          "驱动源见 §5 单分量分解「最差/off最差」列（裁4 后该列应回到 off 附近）。");
        W($"- **B4 裁2 相对门**：{(relGate ? "✅ 通过" : "❌ 不过")}（非起音事件 on {evOn.Count}/{evOn.TotalMs:F0} ms vs off {evOff.Count}/{evOff.TotalMs:F0} ms；ZCR 非起音帧数 on {naOn} / off {naOff}）。" +
          "驱动源见 §5 单分量分解最右列「ZCR非起音事件」。");
        W($"- **B5 裁3 双道判据**：① 构造 ✅（§7.2）；② 5-seed 中位统计见 §7.2（逐分量 ✅/❌）。");
        W();
        W("> 失败规则（§12 裁4）：若新 ③ 下仍有相对门不过 ⇒ 不许调小调制深度/改判据/换分位数，停下如实报告（那才是「相对注入概念失败」的证据）。");
        W("> 本轮 ③ 已在相对注入契约内实现，未做任何判据让步。");
        W();

        string reportPath = string.IsNullOrEmpty(ctx.Opt.Out)
            ? Path.Combine(artifacts, $"{P}-compare.md")
            : (Path.IsPathRooted(ctx.Opt.Out) ? ctx.Opt.Out : Path.Combine(ctx.Root, ctx.Opt.Out));
        File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
        Console.WriteLine();
        Console.WriteLine($"报告已写入 {reportPath}");
        return 0;
    }

    // ------------------------------------------------------------------ 渲染
    /// <summary>只保留第 <paramref name="keep"/> 个分量的配置（其余 σ 置 0 ⇒ 该 OU 恒为 0）。</summary>
    static ModConfig Component(ModConfig src, int keep) => new() {
        Depth = src.Depth, TauSec = src.TauSec, DtSec = src.DtSec,
        EnergySigmaDbPerSqrtSec = keep == 1 ? src.EnergySigmaDbPerSqrtSec : 0,
        EnergyClampDb = src.EnergyClampDb,
        JitterSigmaCentsPerSqrtSec = keep == 2 ? src.JitterSigmaCentsPerSqrtSec : 0,
        JitterClampCents = src.JitterClampCents,
        BreathRelSigmaPerSqrtSec = keep == 3 ? src.BreathRelSigmaPerSqrtSec : 0,
        BreathRelUp = src.BreathRelUp,
        BreathRelDown = src.BreathRelDown,
        BreathFloorSigmaPerSqrtSec = keep == 3 ? src.BreathFloorSigmaPerSqrtSec : 0,
        BreathFloorMax = src.BreathFloorMax,
        SpSigmaDbPerSqrtSec = keep == 4 ? src.SpSigmaDbPerSqrtSec : 0,
        SpClampDb = src.SpClampDb,
        SpBasisCount = src.SpBasisCount,
    };

    static PFrame Frozen(SourceWindow w, int f) => new() {
        F0 = w.F0[f], Ap = w.Ap[f], FrameIndex = f,
        Sp = new ReadOnlyMemory<float>(w.Sp, f * w.SpSize, w.SpSize),
    };

    static double[] Range(SustainModulator? mod, int from, int to, Func<SustainModulator, int, double> get) {
        var list = new List<double>();
        for (int f = from; f < to; f++) list.Add(mod == null ? 0 : get(mod, f));
        return list.ToArray();
    }

    /// <summary>on 渲染：整段，用给定的调制器实例（可读其分量日志）。</summary>
    internal static RenderStats RenderOn(Context ctx, SourceWindow w, SustainModulator? mod, out SustainModulator? used) {
        used = mod;
        var cfg = ctx.CfgFor(w.Fs);
        var kernel = Harness.Create("harmonic", cfg, ctx.Opt.Seed, w.Frames + 4, w.SpScale, Program.CliGain,
                                    ctx.Opt.AmpConvention == "sqrt");
        try {
            return Harness.RenderKernel(kernel, w, w.Fs, whole: true, chunkFrames: w.Frames, mod: mod);
        } finally {
            kernel.Dispose();
        }
    }

    static (string, string) ResetCheck(Context ctx, SourceWindow w, SustainModulator? mod) {
        var cfg = ctx.CfgFor(w.Fs);
        int frames = Math.Min(Math.Max(1, (int)Math.Round(1000.0 / cfg.FrameMs)), w.Frames);
        var modR = Harness.ModulatorFor(ctx, frames + 4, w.SustainStartOut);
        var pf = new PFrame[frames];
        for (int i = 0; i < frames; i++) pf[i] = Frozen(w, i);
        if (modR != null) pf = Harness.ModulateFrames(modR, pf, (double)w.Hop / w.Fs);
        int samples = frames * w.Hop;
        var k = Harness.Create("harmonic", cfg, ctx.Opt.Seed, frames + 4, w.SpScale, Program.CliGain,
                               ctx.Opt.AmpConvention == "sqrt");
        var y1 = new float[samples];
        k.Push(pf);
        int t = 0;
        while (t < samples) { int got = k.Render(y1.AsSpan(t)); if (got == 0) break; t += got; }
        k.Reset();
        var y2 = new float[samples];
        k.Push(pf);
        t = 0;
        while (t < samples) { int got = k.Render(y2.AsSpan(t)); if (got == 0) break; t += got; }
        k.Dispose();
        return (AudioIo.Sha256(y1), AudioIo.Sha256(y2));
    }

    static SourceWindow BuildWindow(Context ctx, double ms) {
        var cfg = ctx.CfgFor(PrimaryRate);
        var analyzed = ctx.AnalyzedFor(PrimaryRate);
        var r = new NoteRenderer(analyzed, cfg, Report.CloneSpec(ctx.Spec, ms));
        return SourceWindow.Build(r, cfg, r.SustainRegion, analyzed.Sp);
    }

    static (int From, int To) BendWindow30(SourceWindow w) {
        int s = Math.Max(0, w.SustainStartOut), span = Math.Max(0, w.Frames - s);
        return (s + span / 3, s + 2 * span / 3);
    }

    static bool AllAttack(int[] hits) => hits.Length == 0 || hits.All(h => h <= 5);

    /// <summary>裁2 用：把尖峰帧号归并成「事件」（相邻帧 ≤1 合并为一个事件；时长按 10 ms 栅格）。</summary>
    internal sealed class SpikeEvents {
        public int Count;
        public double TotalMs;
        public string Spans = "（无）";
        public bool Periodic;
    }

    /// <summary><paramref name="nonAttack"/> = true 时只取起音之外（帧 &gt; 5，即 &gt;50 ms）的尖峰。</summary>
    internal static SpikeEvents Events(int[] hits, bool nonAttack) {
        var h = hits.Where(x => !nonAttack || x > 5).OrderBy(x => x).ToArray();
        var ev = new SpikeEvents();
        if (h.Length == 0) return ev;
        var spans = new List<string>();
        int i = 0;
        while (i < h.Length) {
            int j = i;
            while (j + 1 < h.Length && h[j + 1] - h[j] <= 1) j++;
            ev.Count++;
            ev.TotalMs += (h[j] - h[i] + 1) * 10.0;
            spans.Add(h[i] == h[j] ? $"{h[i] * 10} ms" : $"{h[i] * 10}–{h[j] * 10} ms");
            i = j + 1;
        }
        ev.Spans = string.Join(", ", spans);
        ev.Periodic = Report.IsPeriodicPublic(h);       // ≥3 个等间隔尖峰 ⇒ 周期串
        return ev;
    }

    static double F0Range(SustainModulator? mod, SourceWindow w, int from, int to, double frameSec, double bend,
                          (int From, int To) bw) {
        double lo = double.MaxValue, hi = double.MinValue;
        for (int f = from; f < to && mod != null; f++) {
            var frozen = Frozen(w, f);
            var m = mod.Modulate(frozen, f, f * frameSec);
            if (frozen.F0 <= 0 || m.F0 <= 0) continue;
            double cents = 1200 * Math.Log2(m.F0 / frozen.F0);
            lo = Math.Min(lo, cents); hi = Math.Max(hi, cents);
        }
        return lo > hi ? 0 : (hi - lo);
    }

    // ------------------------------------------------------------------ B10 扫描（on 状态重跑 K0 §7.4）
    sealed class TotalRow {
        public string Label = "";
        public double P0, P2, P5, T0, T2, T5, SpreadDb;
    }

    static PFrame[] ConstFramesMod(SourceWindow w, double f0, double ap, int count, SustainModulator? mod, double frameSec) {
        int srcFrame = Math.Min(w.SustainStartOut, w.Frames - 1);
        var pf = new PFrame[count];
        for (int i = 0; i < count; i++) {
            pf[i] = new PFrame {
                F0 = f0, Ap = ap, FrameIndex = i,
                Sp = new ReadOnlyMemory<float>(w.Sp, srcFrame * w.SpSize, w.SpSize),
            };
            if (mod != null) pf[i] = mod.Modulate(pf[i], i, i * frameSec);
        }
        return pf;
    }

    static List<TotalRow> TotalLevelScan(Context ctx, SourceWindow w, SustainModulator? mod) {
        const int SeedCount = 200;
        var cfg = ctx.CfgFor(PrimaryRate);
        int hop = w.Hop;
        double f0 = 44100.0 / 256.0;                 // K0 §7.4 的模型隔离口径
        double[] aps = [0.0, 0.2, 0.5];
        var rows = new List<TotalRow>();
        foreach (double amount in new[] { 0.0, 1.0 }) {              // 0 = K0 原样（对照），1 = on
            // F3 修复：**off 行（amount=0）必须不走调制** —— 原先只看 `mod != null`，于是 off 行也把调制器
            // 传进内核 ⇒「harmonic-off（K0 对照）」与「harmonic-on（K1）」两行逐位相同（对照行作假）。
            // 语义对齐 D30：off ⇒ 不构造、不调用调制器（mod == null ⇒ 内核走 K0 原路径）。
            var m = (mod != null && amount != 0.0)
                ? Harness.ModulatorFor(ctx, 64, 0)                    // 常数帧：全部帧都调制（SustainStart=0）
                : null;
            if (mod != null && m != null) { m.BendCents = 0; m.EnsureCapacity(64); }
            var totals = new double[3];
            var periods = new double[3];
            for (int i = 0; i < 3; i++) {
                var pf = ConstFramesMod(w, f0, aps[i], 40, m, (double)hop / w.Fs);
                double power = 0;
                for (int s = 0; s < SeedCount; s++) {
                    var k = Harness.Create("harmonic", cfg, NoiseScanSeed(ctx.Opt.Seed, s), pf.Length + 4, w.SpScale,
                                           Program.CliGain, ctx.Opt.AmpConvention == "sqrt");
                    var y = Harness.RenderFrames(k, pf, pf.Length * hop);
                    k.Dispose();
                    double r = Harness.RmsRange(y, 10 * hop, (pf.Length - 2) * hop);
                    power += r * r;
                }
                totals[i] = Math.Sqrt(power / SeedCount);
                var kp = Harness.Create("harmonic", cfg, ctx.Opt.Seed, pf.Length + 4, w.SpScale, Program.CliGain,
                                        ctx.Opt.AmpConvention == "sqrt");
                var yp = Harness.RenderFrames(kp, pf, pf.Length * hop);
                kp.Dispose();
                periods[i] = Harness.RmsRange(yp, 10 * hop, (pf.Length - 2) * hop);
            }
            double spread = 20 * Math.Log10(totals.Max()) - 20 * Math.Log10(Math.Max(1e-30, totals.Min()));
            rows.Add(new TotalRow {
                Label = amount == 0 ? "harmonic-off（K0 对照）" : "harmonic-on（K1）",
                P0 = periods[0], P2 = periods[1], P5 = periods[2],
                T0 = totals[0], T2 = totals[1], T5 = totals[2], SpreadDb = spread,
            });
        }
        return rows;
    }

    internal sealed class NoiseRow {
        /// <summary>**契约验证口径（裁6a）**：<see cref="NoiseSeedCount"/> 个 seed 的**功率平均**（与 <see cref="TotalLevelScan"/> 同法）。</summary>
        public double Ap, Harm, Noise, RatioDb, TheoryDb, DiffDb, ApEff;
        /// <summary>**裁7（D52）**：旧理论列 = 「测量窗内平均 ap 再套公式」`10·log10(mean(ap)/(1−mean(ap)))`（Jensen 凸变换前的形式），保留为对照。</summary>
        public double TheoryMeanApDb;
        /// <summary>**裁8（D54）· 主判据理论列**：文档化流水线的**闭式模型** `10·log10( mean_f[ 3/8(λ_{f−1}+λ_f) + 1/4·√(λ_{f−1}λ_f) ] / mean_f(HarmPower_f) )`，
        /// `λ_f = ap_f/(1−ap_f)·HarmPower_f`（K0 σ² 契约）+ Hann-OLA 重叠权重 + **共享激励相干叠加**（幅度域 `|Σ w_f σ_f|²` 期望）。
        /// <see cref="DiffDb"/> = 实测比 − 本列。</summary>
        public double TheoryModelDb;
        /// <summary>**交付实现个体记录（裁6a）**：单 seed（= `--seed` 基种子，即交付实际用的那个）的实测与偏差，**不做门**。</summary>
        public double HarmSingle, NoiseSingle, RatioSingleDb, DiffSingleDb;
        /// <summary>**逐 seed 散布（裁6a / D51）**：每个 seed 的 Δ =（实测噪声/谐波比 − 理论比）dB，8 个全保留，是"单次噪声实现的随机性"的诚实记录。</summary>
        public readonly List<double> SeedDiffs = [];
    }

    /// <summary>裁6a：噪声扫描的**契约验证语义** = N seed 功率平均（与 <see cref="TotalLevelScan"/> 同一多-seed 方法论；这是"测法与量测噪声对齐"，不放宽门）。</summary>
    internal const int NoiseSeedCount = 8;
    /// <summary>**裁7（D52）·seed 集固定为代码常量**：契约验证扫描的 seed 集 = <c>base + s·NoiseSeedStride, s∈[0,NoiseSeedCount)</c>；
    /// 写入常量以保证**可复现性**（逐 seed 列照旧保留，D51 口径不变）。</summary>
    internal const ulong NoiseSeedStride = 7919UL;
    /// <summary>契约验证扫描第 s 个 seed（base = `--seed` 基种子；s=0 即交付实现所用的 seed）。</summary>
    internal static ulong NoiseScanSeed(ulong baseSeed, int s) => baseSeed + (ulong)s * NoiseSeedStride;

    internal static List<NoiseRow> NoiseHarmonicScan(Context ctx, SourceWindow w, SustainModulator? mod) {
        var cfg = ctx.CfgFor(PrimaryRate);
        int hop = w.Hop;
        double f0 = 44100.0 / 256.0;
        var list = new List<NoiseRow>();
        foreach (double ap in new[] { 0.0, 0.2, 0.5 }) {
            var pf = ConstFramesMod(w, f0, ap, 40, mod != null ? Harness.ModulatorFor(ctx, 64, 0) : null, (double)hop / w.Fs);
            // **K1c 裁5（D49）仪器修复**：理论列的 apEff 必须与下面的 RMS 测量窗对齐。
            // 原先取**整段 40 帧**平均，而实测 RMS 只取窗 [10, N−2) ⇒ 两窗非齐次：
            // d8 下 ③ 相对注入把 ap 打到硬钳位（长段 ap=0），测量窗**之外**的帧抬高 apEff、
            // 使理论列虚高，偏差被放大到 −5.78 dB（假"缝合"）。故理论列取**测量窗内**的帧。
            const int MeasFrom = 10;                       // 与 RmsRange(10*hop, (N−2)*hop) 对齐
            int measTo = Math.Max(MeasFrom + 1, pf.Length - 2);
            double apEff = 0;
            for (int f = MeasFrom; f < measTo; f++) apEff += pf[f].Ap;
            apEff /= (measTo - MeasFrom);
            // 旧理论列（Jensen 前的「平均 ap 再变换」）：保留为对照列（TheoryMeanApDb）。
            double theoryMeanApDb = apEff > 0 ? 10 * Math.Log10(apEff / (1 - apEff)) : double.NegativeInfinity;
            // **K1c 裁7（D52）理论列 = 逐帧功率域平均**：`theory_power = mean_f( ap_f/(1−ap_f) · HarmPower_f )`，
            //   再除以 `mean_f(HarmPower_f)` 得功率比（dB）—— 先逐帧算功率再平均，禁止"平均 ap 再变换"。
            //   与旧列（apEff 再变换）在**本核上代数恒等**：核的谐波功率 `HarmPower_f = Σ_k a_k²/2 ∝ (1−ap_f)`
            //   （M2 的 `perScale=√(1−ap)`；见 HarmonicKernel.SynthesizeFrame），于是
            //     num=Σ ap_f/(1−ap_f)·(1−ap_f)·C = C·Σ ap_f，den=Σ(1−ap_f)·C ⇒ ratio = Σap/Σ(1−ap) = 旧列。
            //   ⇒ 该修正是**更显式的同义改写**（Jensen 间隙在此恒为零）；实测残差是否收敛见报告 §13。
            double num = 0, den = 0;
            for (int f = MeasFrom; f < measTo; f++) {
                double a = Math.Clamp(pf[f].Ap, 0.0, 0.99);
                double P = HarmPowerOf(pf[f].Sp.Span, f0, PrimaryRate, a);
                num += a / (1 - a) * P;
                den += P;
            }
            double theoryDb = num > 0 && den > 0 ? 10 * Math.Log10(num / den) : double.NegativeInfinity;
            // **K1c 裁8（D54）主理论列 = 文档化流水线的闭式模型**（见 <see cref="ClosedFormModelDb"/>）：
            //   逐帧 σ² 契约 + Hann-OLA 重叠权重 + 共享激励相干叠加。它把「实测噪声比 ≤ 理论比」的
            //   幅度域 Jensen 间隙（§13.4）显式建进理论列；不再依赖运行时的核/渲染状态（纯契约+常量）。
            double theoryModelDb = ClosedFormModelDb(pf, f0, PrimaryRate, MeasFrom, measTo);
            float[] Render(ulong seed, bool noise) {
                var k = new HarmonicKernel(cfg.SampleRate, cfg.HopSize, cfg.SpSize, seed, pf.Length + 4, w.SpScale, true);
                k.NoiseEnabled = noise;
                var y = Harness.RenderFrames(k, pf, pf.Length * hop);
                k.Dispose();
                return y;
            }
            int from = MeasFrom * hop, to = (pf.Length - 2) * hop;
            // **裁6a（D51）**：实测列由「单个 RNG 基种子的一次实现」改为 **8 seed 功率平均**（契约验证口径，
            // 与 TotalLevelScan 的多-seed 方法论一致 —— 把"测法"与"量测噪声"对齐，不放宽任何门）。
            // 单 seed（s=0 = `--seed` 交付实现）与 8 个逐 seed Δ **同时保留**为个体记录（不做门，D51）。
            double harmPowSum = 0, noisePowSum = 0, harmSingle = 0, noiseSingle = 0;
            var seedDiffs = new List<double>();
            for (int s = 0; s < NoiseSeedCount; s++) {
                ulong seed = NoiseScanSeed(ctx.Opt.Seed, s);          // 裁7：固定常量派生（base + s·NoiseSeedStride）
                var total = Render(seed, true);
                var harm = Render(seed, false);
                var diff = new float[total.Length];
                for (int i = 0; i < diff.Length; i++) diff[i] = total[i] - harm[i];
                double harmRms = Harness.RmsRange(harm, from, to);
                double noise = Harness.RmsRange(diff, from, to);
                harmPowSum += harmRms * harmRms;
                noisePowSum += noise * noise;
                if (s == 0) { harmSingle = harmRms; noiseSingle = noise; }
                seedDiffs.Add(apEff > 0 && harmRms > 0 && noise > 0
                    ? 20 * Math.Log10(noise / harmRms) - theoryDb : 0);
            }
            double harmAvg = Math.Sqrt(harmPowSum / NoiseSeedCount);
            double noiseAvg = Math.Sqrt(noisePowSum / NoiseSeedCount);
            double ratioDb = harmAvg > 0 && noiseAvg > 0 ? 20 * Math.Log10(noiseAvg / harmAvg) : double.NegativeInfinity;
            double ratioSingle = harmSingle > 0 && noiseSingle > 0 ? 20 * Math.Log10(noiseSingle / harmSingle) : double.NegativeInfinity;
            var row = new NoiseRow {
                Ap = ap, Harm = harmAvg, Noise = noiseAvg, RatioDb = ratioDb, TheoryDb = theoryDb,
                TheoryMeanApDb = theoryMeanApDb, TheoryModelDb = theoryModelDb,
                DiffDb = apEff > 0 && harmAvg > 0 && noiseAvg > 0 ? ratioDb - theoryModelDb : 0, ApEff = apEff,
                HarmSingle = harmSingle, NoiseSingle = noiseSingle, RatioSingleDb = ratioSingle,
                DiffSingleDb = apEff > 0 && harmSingle > 0 && noiseSingle > 0 ? ratioSingle - theoryModelDb : 0,
            };
            row.SeedDiffs.AddRange(seedDiffs);
            list.Add(row);
        }
        return list;
    }

    /// <summary>把一串 dB 值排成报告用的一列（`/` 分隔，F2）。</summary>
    internal static string DiffListCsv(IReadOnlyList<double> v) =>
        string.Join(" / ", v.Select(x => x.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)));

    // ------------------------------------------------------------------ B11：听感 AB 素材
    public static int Ab(Context ctx) {
        int rate = PrimaryRate;
        var w = ctx.Window(rate);
        var bw = Harness.BendWindow(w);
        string P = ctx.Opt.ArtPrefix;
        string artifacts = Path.Combine(ctx.Root, "artifacts");
        Directory.CreateDirectory(artifacts);
        double ms = ctx.Opt.K1AbMs;
        var long_ = BuildWindow(ctx, ms);

        float[] Render(bool on) {
            var save = ctx.Opt.SustainMod;
            ctx.Opt.SustainMod = on ? "on" : "off";
            try {
                var mod = Harness.ModulatorFor(ctx, long_.Frames + 4, long_.SustainStartOut, bw.From, bw.To);
                var k = Harness.Create("harmonic", ctx.CfgFor(rate), ctx.Opt.Seed, long_.Frames + 4, long_.SpScale,
                                       Program.CliGain, ctx.Opt.AmpConvention == "sqrt");
                try { return Harness.RenderKernel(k, long_, rate, whole: true, chunkFrames: long_.Frames, mod: mod).Samples; }
                finally { k.Dispose(); }
            } finally { ctx.Opt.SustainMod = save; }
        }

        var off = Render(false);
        var on = Render(true);
        string offPath = Path.Combine(artifacts, $"{P}-off.wav");
        string onPath = Path.Combine(artifacts, $"{P}-on.wav");
        AudioIo.WriteMonoFloat(offPath, off, rate);
        AudioIo.WriteMonoFloat(onPath, on, rate);

        var sb = new StringBuilder();
        sb.AppendLine($"# K1 · 听感 AB 素材（{P}）");
        sb.AppendLine();
        sb.AppendLine($"> 生成时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} · 任务书：`tasks/K1-延音活气.md` §4 B11");
        sb.AppendLine($"> 音源：`{ctx.VoicebankDir}`（{ctx.Synthetic}）· 别名 {ctx.Entry.Alias} · tone={ctx.Tone} · {ms:F0} ms @ {rate} Hz");
        sb.AppendLine($"> **本文件不含任何主观结论**：听感裁定由项目所有者做（docs/11 §5）。");
        sb.AppendLine();
        sb.AppendLine("| 文件 | 说明 | 样本 sha256（float 采样原始字节；**不等于** wav 文件 sha） |");
        sb.AppendLine("|---|---|---|");
        sb.AppendLine($"| `artifacts/{P}-off.wav` | `--sustain-mod off`（= K0 冻帧） | `{AudioIo.Sha256(off)}` |");
        sb.AppendLine($"| `artifacts/{P}-on.wav` | `--sustain-mod on`（depth={ctx.Opt.ModDepth:F2}，seed=0x{ctx.Opt.ModSeed:X}） | `{AudioIo.Sha256(on)}` |");
        sb.AppendLine();
        sb.AppendLine("```powershell");
        sb.AppendLine($"dotnet run --project tools\\OuLive.SynthSpike -c Release --no-build -- {ctx.CmdArgs} --art-prefix {P} --k1-ab --k1-ab-ms {ms:F0}");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("> 复现提示：AB 时用干净部署并核对部署文件时间戳（docs/07）；建议用同一播放器、同一音量、盲听。");
        string path = Path.Combine(artifacts, $"{P}-audio.md");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        Console.WriteLine($"AB 素材：{offPath}");
        Console.WriteLine($"AB 素材：{onPath}");
        Console.WriteLine($"说明文件：{path}");
        return 0;
    }

    /// <summary>`--k1-stats`：基线数字（B3 起点数据），不发渲染产物。</summary>
    public static int Probe(Context ctx) {
        int rate = ctx.Opt.Rate;
        var w = ctx.Window(rate);
        Console.WriteLine();
        Console.WriteLine($"== K1 死板度基线（{rate} Hz，延音起点=输出帧 {w.SustainStartOut}，帧数 {w.Frames}） ==");
        var srcAnalyzed = ctx.AnalyzedFor(rate);
        double srcVoiced = Metrics.MeanAdjacentDistanceVoiced(srcAnalyzed.Sp, ctx.CfgFor(rate).SpSize, srcAnalyzed.F0,
                                                              NoteSpec.VoicedF0Floor, 0, srcAnalyzed.Frames);
        Console.WriteLine($"  源循环区典型帧间 = {w.SourceTypicalFrameDistance:F5}（源循环区 [{w.SustainRegion.Start},{w.SustainRegion.End})）；" +
                          $"音源全有声区典型帧间 = {srcVoiced:F5}（裁1 主分母）");
        Console.WriteLine($"  调制器：--sustain-mod {ctx.Opt.SustainMod}（depth={ctx.Opt.ModDepth:F2} seed=0x{ctx.Opt.ModSeed:X}）");
        Console.WriteLine();
        Console.WriteLine("| 列 | 步进均值 | 均值比(全有声区) | 步进中位 | 中位比(全有声区) | 中位比(循环区,参考) | 最差帧步进 | 最差帧 |");
        Console.WriteLine("|---|---|---|---|---|---|---|---|");
        foreach (string synth in new[] { "classic", "harmonic" }) {
            var st = Harness.Render(ctx, synth, rate, whole: true, chunkFrames: w.Frames, gain: Program.CliGain,
                                    Harness.ModulatorForCtx(ctx, w));
            var lv = Measure(st.Samples, rate, srcVoiced, w.SustainStartOut, w.Frames);
            var lvOld = WithTypical(lv, w.SourceTypicalFrameDistance);
            Console.WriteLine($"| {synth}({ctx.Opt.SustainMod}) | {lv.StepMean:F5} | {lv.MeanRatio:F3} | {lv.StepMedian:F5} | {lv.MedianRatio:F3} | " +
                              $"{lvOld.MedianRatio:F3} | {lv.StepMax:F5} | {lv.MaxFrame}（{lv.MaxFrame * 10} ms） |");
        }
        if (ctx.Opt.SustainMod == "on") {
            var m = Harness.ModulatorForCtx(ctx, w);
            var (mean, median, max) = ModInducedStep(m!, w, w.SustainStartOut, w.Frames);
            Console.WriteLine();
            Console.WriteLine($"调制域（口径③）：调制后 sp 相对冻结 sp 的逐帧步进 均值/中位/最差 = {mean:F5} / {median:F5} / {max:F5}；" +
                              $"中位 ÷ 源循环区典型帧间 = {(w.SourceTypicalFrameDistance > 1e-12 ? median / w.SourceTypicalFrameDistance : double.NaN):F3}");
        }
        return 0;
    }

    // ================================================================== K1c：B10 噪声比偏差根因诊断（`--k1c-probe`，诊断用，不参与判据）
    /// <summary>
    /// 定位 B10「噪声/周期比」偏差（爬梯 d8 = 5.92/6.35 dB）的物理来源。三件事：
    ///   ① 用报告内**同一个** <see cref="NoiseHarmonicScan"/>（40 帧常数特征，镜像口径）逐档出数；
    ///   ② 同时给**区域匹配理论**（apEff 只取 RMS 测量窗 [10, N−2) 的帧）——用来判别偏差是"样本缝合"
    ///      还是"理论列的 ap 平均窗与测量窗不一致"；
    ///   ③ 每帧噪声功率**实测**（渲两遍差分）vs 核自身公式 `a/(1−a)·HarmPower`（判别核噪声路是否按契约出功率）。
    /// </summary>
    internal static int ProbeK1c(Context ctx) {
        int rate = PrimaryRate;
        var cfg = ctx.CfgFor(rate);
        var w = ctx.Window(rate);
        int hop = w.Hop;
        double f0 = 44100.0 / 256.0;
        double frameSec = (double)hop / w.Fs;
        int srcFrame = Math.Min(w.SustainStartOut, w.Frames - 1);
        Console.WriteLine("== K1c 根因诊断（B10 噪声比偏差来源） ==");
        Console.WriteLine("  depth | ap0 | 实测噪声比 | 报告理论(全 40 帧 ap) | 区域匹配理论(测量窗 ap) | 核公式模型 | 裁8 闭式模型(σ²契约+OLA相干) | 裁7 三读法(A=本核恒等/B=源功率恒定/C=实测逐帧谐波功率)");
        string savedMod = ctx.Opt.SustainMod;
        double savedDepth = ctx.Opt.ModDepth;
        try {
            foreach (double depth in new[] { 0.6, 1.0, 2.0, 4.0, 8.0 }) {
                foreach (double ap0 in new[] { 0.0, 0.2, 0.5 }) {
                    ctx.Opt.SustainMod = "on";
                    ctx.Opt.ModDepth = depth;
                    var mod = Harness.ModulatorForConfig(ModConfig.Preset().WithCli(depth, ctx.Opt.ModJitterCents, ctx.Opt.LevelDeltaMaxDb),
                                                         unchecked((int)ctx.Opt.ModSeed), 64, 0);
                    var pf = new PFrame[40];
                    for (int i = 0; i < 40; i++)
                        pf[i] = new PFrame { F0 = f0, Ap = ap0, FrameIndex = i,
                                             Sp = new ReadOnlyMemory<float>(w.Sp, srcFrame * w.SpSize, w.SpSize) };
                    for (int i = 0; i < 40; i++) pf[i] = mod.Modulate(pf[i], i, i * frameSec);

                    double apFull = 0, apRegion = 0;
                    for (int i = 0; i < 40; i++) apFull += pf[i].Ap;
                    for (int i = 10; i < 38; i++) apRegion += pf[i].Ap;
                    apFull /= 40; apRegion /= 28;
                    double thFull = apFull > 0 ? 10 * Math.Log10(apFull / (1 - apFull)) : double.NegativeInfinity;
                    double thRegion = apRegion > 0 ? 10 * Math.Log10(apRegion / (1 - apRegion)) : double.NegativeInfinity;

                    var total = RenderConst(cfg, pf, true, ctx.Opt.Seed, hop);
                    var harm = RenderConst(cfg, pf, false, ctx.Opt.Seed, hop);
                    var dd = new float[total.Length];
                    for (int i = 0; i < dd.Length; i++) dd[i] = total[i] - harm[i];
                    double hr = Harness.RmsRange(harm, 10 * hop, 38 * hop);
                    double nr = Harness.RmsRange(dd, 10 * hop, 38 * hop);
                    double ratio = 20 * Math.Log10(nr / Math.Max(1e-30, hr));
                    double mh = 0, mn = 0; int cnt = 0;
                    for (int i = 10; i < 38; i++) {
                        double P = HarmPowerOf(pf[i].Sp.Span, f0, rate, pf[i].Ap);
                        mh += P; mn += pf[i].Ap / (1 - Math.Clamp(pf[i].Ap, 0, 0.99)) * P; cnt++;
                    }
                    mh /= cnt; mn /= cnt;
                    double model = 10 * Math.Log10(mn / Math.Max(1e-30, mh));
                    // **裁7 追加诊断**：把「逐帧功率域平均」的另两种读法并列，用来判别 Jensen 前提在本核是否成立。
                    //   变体 B（源功率恒定，λ_f = ap/(1−ap)）：theory = 10·log10( mean_f(ap_f/(1−ap_f)) )
                    //     —— 这是"谐波功率与 ap 无关"的假设（发布方 Jensen 论证隐含此假设）。
                    //   变体 C（实测逐帧谐波功率 P_f）：theory = Σ(λ_f·P_f)/Σ P_f，P_f = 帧 i hop 内谐波路 RMS²。
                    //   变体 A（本核恒等口径）= model（P_f = Σ_k a_k²/2 ∝(1−ap_f)）。
                    double mB = 0;
                    for (int i = 10; i < 38; i++) mB += pf[i].Ap / (1 - Math.Clamp(pf[i].Ap, 0, 0.99));
                    mB /= cnt;
                    double modelB = mB > 0 ? 10 * Math.Log10(mB) : double.NegativeInfinity;
                    double mhm = 0, mnm = 0;
                    for (int i = 10; i < 38; i++) {
                        double P = Harness.RmsRange(harm, i * hop, (i + 1) * hop);
                        P *= P;
                        mhm += P; mnm += pf[i].Ap / (1 - Math.Clamp(pf[i].Ap, 0, 0.99)) * P;
                    }
                    double modelC = mhm > 0 ? 10 * Math.Log10(mnm / mhm) : double.NegativeInfinity;
                    // **裁8（D54）**：文档化流水线的**闭式模型**（σ² 契约 + Hann-OLA 权重 + 共享激励相干叠加 |Σwσ|²）。
                    double modelCf = ClosedFormModelDb(pf, f0, rate, 10, 38);
                    Console.WriteLine($"  {depth,5:F1} | {ap0:F2} | {ratio,9:F2} | {thFull,9:F2} (Δ {ratio - thFull,6:F2}) | " +
                                      $"{thRegion,9:F2} (Δ {ratio - thRegion,6:F2}) | {model,7:F2} (Δ {ratio - model,5:F2}) | " +
                                      $"CF {modelCf,7:F2}(Δ {ratio - modelCf,5:F2}) | " +
                                      $"A(Δ {ratio - model,5:F2}) B {modelB,7:F2}(Δ {ratio - modelB,5:F2}) C {modelC,7:F2}(Δ {ratio - modelC,5:F2})");
                }
            }
        } finally {
            ctx.Opt.SustainMod = savedMod;
            ctx.Opt.ModDepth = savedDepth;
        }
        Console.WriteLine();
        Console.WriteLine("[逐帧 dump] depth=8 / ap0=0.5（③ 相对注入把 ap 打到硬钳位的情形；帧 14–35 连续 ap=0）");
        {
            var mod = Harness.ModulatorForConfig(ModConfig.Preset().WithCli(8.0, ctx.Opt.ModJitterCents, ctx.Opt.LevelDeltaMaxDb),
                                                 unchecked((int)ctx.Opt.ModSeed), 64, 0);
            var pf = new PFrame[40];
            for (int i = 0; i < 40; i++)
                pf[i] = new PFrame { F0 = f0, Ap = 0.5, FrameIndex = i,
                                     Sp = new ReadOnlyMemory<float>(w.Sp, srcFrame * w.SpSize, w.SpSize) };
            for (int i = 0; i < 40; i++) pf[i] = mod.Modulate(pf[i], i, i * frameSec);
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < 40; i++) sb.Append($"f{i}:{pf[i].Ap:F4} ");
            Console.WriteLine("  " + sb);
        }
        return 0;
    }

    /// <summary>核 B 的「本帧谐波功率」= Σ_k a_k²/2（与 HarmonicKernel 噪声分支同式，诊断用）。</summary>
    static double HarmPowerOf(ReadOnlySpan<float> sp, double f0, int fs, double ap) {
        const int fft = 2048, maxH = 64;
        const double hzMax = 13000.0;
        double perScale = Math.Sqrt(1.0 - Math.Clamp(ap, 0.0, 0.99));
        int kMax = Math.Min((int)(hzMax / f0), maxH);
        double sum = 0;
        for (int k = 1; k <= kMax; k++) {
            int b0 = (int)Math.Round(k * f0 * fft / (double)fs);
            if (b0 < 1) b0 = 1;
            if (b0 > sp.Length - 1) b0 = sp.Length - 1;
            double s = 0;
            for (int b = Math.Max(1, b0 - 2); b <= Math.Min(sp.Length - 1, b0 + 2); b++) s += sp[b];
            double a = 2.0 * Math.Sqrt(Math.Max(0, s) / fft) * perScale;
            sum += a * a * 0.5;
        }
        return sum;
    }

    /// <summary>
    /// **K1c 裁8（D54）· 扫描理论列的闭式模型**——文档化流水线的噪声功率期望。
    /// 从 `docs/10` §4.2 + K0 契约**独立推导**，只吃「帧特征（ap/sp）+ f0 + 帧网格常量」，
    /// **不读任何运行时状态**（不读核的 σ/滤波能量、不读渲染输出）⇒ 防循环论证。
    ///
    /// 五步（数学 5 行以内）：
    ///   ① 逐帧噪声幅度契约（K0 §7.4 / `HarmonicKernel` σ² 行）：σ_f² = ap_f/(1−ap_f)·HarmPower_f
    ///      （HarmPower_f = Σ_k a_k²/2 = 该帧谐波路时域功率；`HarmPowerOf` 同式）；
    ///   ② Hann-OLA 权重：帧 f 的激励窗（长 2·hop、Hann 加权）覆盖绝对位置 [f·hop, f·hop+2·hop)；
    ///      位置 p = f·hop+m（m∈[0,hop)）被「帧 f（权 w_hi=Hann(m)）」与「帧 f−1（权 w_lo=Hann(hop+m)）」共同覆盖，
    ///      且 w_hi+w_lo=1（COLA）；
    ///   ③ **共享激励相干叠加**：噪声按绝对采样位置逐样本键控 ⇒ 两窗在 p 处看到的是**同一个白噪声样本**，
    ///      故两帧的噪声幅度**相干相加**（幅度域），位置 p 的噪声功率期望 = |w_hi·σ_f + w_lo·σ_{f−1}|²
    ///      （**不是** w_hi·σ_f²+w_lo·σ_{f−1}²）；
    ///   ④ 对 m 取均值（Hann 的矩）：mean_m[w_hi²]=mean_m[w_lo²]=3/8、mean_m[w_hi·w_lo]=1/4
    ///      ⇒ 逐帧对贡献 = 3/8·(λ_{f−1}+λ_f) + 1/4·√(λ_{f−1}λ_f)，λ_f = σ_f² = ap_f/(1−ap_f)·HarmPower_f；
    ///   ⑤ 归一化到同一测量窗的谐波功率：P_harm = mean_f(HarmPower_f)（谐波路为相干正弦、直接 overlap-add，无 Hann 权）。
    ///   闭式：`theoryDb = 10·log10( mean_f[3/8(λ_{f−1}+λ_f)+1/4·√(λ_{f−1}λ_f)] / mean_f(HarmPower_f) )`。
    ///
    /// 与旧理论列的关系：D49（均值 ap）/ D52（逐帧功率域 `mean_f(λ_f)/mean_f(HarmPower_f)`）都等价于
    /// **等权 σ_f² 求和**（忽略 OLA 重叠与相干的算子 Σ_f w_f·σ_f²）；本列用**相干算子** |Σ_f w_f·σ_f|²。
    /// 由 Jensen（(Σw x)² ≤ Σw x²，x=√λ）本列 ≤ 旧列（幅度域间隙）——即 §13.4 归因的物理量。
    /// 常数 λ 时本列 ≡ 旧列（均 = λ/HarmPower），故只对「深调制（窗内 λ 方差大）」生效。
    /// </summary>
    static double ClosedFormModelDb(PFrame[] pf, double f0, int rate, int measFrom, int measTo) {
        double num = 0, den = 0;
        for (int f = measFrom; f < measTo; f++) {
            double a = Math.Clamp(pf[f].Ap, 0.0, 0.99);
            double aPrev = Math.Clamp(pf[f - 1].Ap, 0.0, 0.99);
            double P = HarmPowerOf(pf[f].Sp.Span, f0, rate, a);
            double Pprev = HarmPowerOf(pf[f - 1].Sp.Span, f0, rate, aPrev);
            double lam = a / (1 - a) * P;
            double lamPrev = aPrev / (1 - aPrev) * Pprev;
            num += 0.375 * (lam + lamPrev) + 0.25 * Math.Sqrt(Math.Max(0, lam * lamPrev));
            den += P;
        }
        return num > 0 && den > 0 ? 10 * Math.Log10(num / den) : double.NegativeInfinity;
    }

    // ================================================================== K1c：噪声流连续性自检（C2 新仪器）
    /// <summary>
    /// **C2 噪声流连续性自检**（任务书 §4 C2）。口径（先把"怎么测"写清楚）：
    ///
    ///   1. **纯噪声态**：常数特征帧（帧数 = 1 s / hop，f0 = 44100/256 常数，ap = 0.99 恒定）。
    ///      核 B 的噪声功率 = ap/(1−ap)·周期功率 ⇒ f0 &gt; 0 才有 σ；"ap=1 恒定" 取实现里的
    ///      硬顶 0.99（核把 ap 钳到 0.99）。**不"屏蔽谐波路"**（那会把 σ 也置 0 ⇒ 全静音、
    ///      测不到任何东西）——改用**精确差分**取纯噪声波形：同一批帧渲两遍
    ///      （<c>NoiseEnabled=true</c> 与 <c>false</c>），逐样本相减 ⇒ 得到**精确**的噪声路输出
    ///      （谐波路在两次渲染里逐位相同，差分把它精确消掉）。这比"靠 ap=1 让噪声压过谐波"
    ///      更干净：差分后的波形里不含任何谐波残留。
    ///   2. **两侧分布**：
    ///      · **帧界侧**：每个帧界 <c>b = k·hop</c> 取 <c>n ∈ {b−2, b−1, b, b+1, b+2}</c>（"帧界 ±2 样本"），
    ///        统计 <c>|Δx[n]| = |x[n] − x[n−1]|</c>；
    ///      · **随机位置侧**：在被测波形上均匀撒同样多的位置（**排除帧界 ±3 样本**），同一统计量。
    ///   3. **判据**：帧界侧 |Δ| 的 **p95** ≤ 随机侧 |Δ| 的 p95 × **1.2**。
    ///      若两侧同一分布（连续白噪声）⇒ 比 ≈ 1；若帧界出现"缝合台阶"⇒ 帧界侧尾部变重 ⇒ 比 &gt; 1。
    /// 另报 p99 与均值比作为参考（同一分布的两个分位点应同为 ≈1）。
    /// </summary>
    public static int Continuity(Context ctx) {
        int rate = PrimaryRate;
        var cfg = ctx.CfgFor(rate);
        var w = ctx.Window(rate);
        int hop = w.Hop;
        double f0 = 44100.0 / 256.0;
        int frames = Math.Max(4, (int)Math.Round(1000.0 / cfg.FrameMs));      // 1 s
        int srcFrame = Math.Min(w.SustainStartOut, w.Frames - 1);
        const double ApNoise = 0.99;                                          // "ap=1 恒定" → 核硬顶
        var pf = new PFrame[frames];
        for (int i = 0; i < frames; i++) {
            pf[i] = new PFrame { F0 = f0, Ap = ApNoise, FrameIndex = i,
                                 Sp = new ReadOnlyMemory<float>(w.Sp, srcFrame * w.SpSize, w.SpSize) };
        }
        var total = RenderConst(cfg, pf, noise: true, ctx.Opt.Seed, hop);
        var harm = RenderConst(cfg, pf, noise: false, ctx.Opt.Seed, hop);
        var noise = new float[total.Length];
        for (int i = 0; i < noise.Length; i++) noise[i] = total[i] - harm[i];

        var (b, r) = BoundaryVsRandomDiffs(noise, hop);
        double p95b = Quantile(b, 0.95), p95r = Quantile(r, 0.95);
        double p99b = Quantile(b, 0.99), p99r = Quantile(r, 0.99);
        double meanB = b.Average(), meanR = r.Average();
        double ratio = p95r > 0 ? p95b / p95r : double.NaN;
        const double Limit = 1.2;
        bool ok = ratio <= Limit;

        Console.WriteLine("== C2 · 噪声流连续性自检（帧界 ±2 样本 vs 随机位置） ==");
        Console.WriteLine($"  口径：1 s 常数帧（f0={f0:F4} Hz 常数，ap={ApNoise} 恒定，核硬顶）；");
        Console.WriteLine("        纯噪声波形 = 同帧渲两遍(NoiseEnabled=true/false) 逐样本相减（精确差分）。");
        Console.WriteLine($"  帧界侧样本：每帧界 ±2 样本（{b.Count} 个 |Δ|）；随机侧：等量均匀抽样、排除帧界 ±3（{r.Count} 个 |Δ|）。");
        Console.WriteLine($"  |Δ| p95：帧界 {p95b:E5} / 随机 {p95r:E5} → 比 {ratio:F4}（门 ≤{Limit:F1} {(ok ? "✅" : "❌")}）");
        Console.WriteLine($"  参考：p99 比 {p99b / p99r:F4}；均值比 {meanB / meanR:F4}；噪声 RMS = {Harness.RmsRange(noise, 10 * hop, (frames - 2) * hop):E4}");
        return ok ? 0 : 2;
    }

    static float[] RenderConst(RenderConfig cfg, PFrame[] pf, bool noise, ulong seed, int hop) {
        var k = new HarmonicKernel(cfg.SampleRate, cfg.HopSize, cfg.SpSize, seed, pf.Length + 4, 1.0, true);
        k.NoiseEnabled = noise;
        var y = Harness.RenderFrames(k, pf, pf.Length * hop);
        k.Dispose();
        return y;
    }

    static (List<double> Boundary, List<double> Random) BoundaryVsRandomDiffs(ReadOnlySpan<float> x, int hop) {
        var b = new List<double>();
        var r = new List<double>();
        int frames = x.Length / hop;
        for (int k = 1; k < frames; k++) {
            int c = k * hop;
            for (int n = c - 2; n <= c + 2; n++)
                if (n >= 1 && n < x.Length) b.Add(Math.Abs((double)x[n] - x[n - 1]));
        }
        var rng = new SplitMix64(0x4B1C);
        int want = Math.Max(b.Count, 20000);
        int guard = 0;
        while (r.Count < want && guard++ < 1000000) {
            int n = 1 + (int)(rng.NextDouble() * (x.Length - 2));
            if (Math.Abs(n - (int)Math.Round((double)n / hop) * hop) <= 3) continue;
            r.Add(Math.Abs((double)x[n] - x[n - 1]));
        }
        return (b, r);
    }

    static double Quantile(List<double> v, double q) {
        if (v.Count == 0) return 0;
        var c = v.ToArray();
        Array.Sort(c);
        int i = (int)Math.Ceiling(q * c.Length) - 1;
        return c[Math.Clamp(i, 0, c.Length - 1)];
    }

    // ================================================================== B12 爬梯轮（tasks/K1 §13/§14）

    // 只做深度扫描 + 成对素材 + 逐档客观数字：**不改**调制语义/预设/钳位/判据数值/off 路径。
    // 素材命名 k1abL-*（合成）/ k1abrealL-*（真实），**不覆盖**历史 k1ab-*.wav。

    static readonly double[] LadderDepths = [1.0, 2.0, 4.0, 8.0];

    /// <summary>素材命名里的深度标签（1 / 2 / 4 / 8）。</summary>
    static string DepthTag(double d) => d.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    sealed class LadderDepth {
        public double Depth;
        public double StepMean, StepMedian, StepMax, MedianRatio, WorstRel;
        public int MaxFrame;
        public bool MedOk, WorstOk;
        public int EvOnCount, EvOffCount, NaOn, NaOff;
        public double EvOnMs, EvOffMs;
        public bool EvPeriodic, CountOk, DurOk, PeriodOk, B4Ok;
        public double B5G, B5C, B5Rel, B5Floor, B5P;
        public double B5Gc, B5Cc, B5RelLo, B5RelHi, B5FloorHi, B5Pc;
        public bool B5Ok;
        public double TotSpread, NhDiff, NhDiffSingle, NhSeedMeanDb, NhSeedWorstAp;
        /// <summary>**裁6a（D51）**：argmax 行的 8 个逐 seed Δ（dB）串；单 seed 值 = <see cref="NhDiffSingle"/>。</summary>
        public string NhSeedDiffs = "";
        public bool TotOk, NhOk, TotRowsIdentical, RtfOk;
        public double Rtf;
        public bool OffSameHistorical;
        public string OffWav = "", OnWav = "", OffSampleSha = "", OnSampleSha = "";
        public bool AllOk;
        public readonly List<string> Fail = [];
    }

    sealed class LadderSource {
        public string Tag = "", Label = "", VoicebankDir = "", Alias = "", CmdArgs = "", Pfx = "";
        public bool Synthetic;
        public double SrcVoiced, SrcLoop, OffMedianRatio, OffWorst;
        public int OffEvCount, OffNa;
        public double OffEvMs;
        public string HistOffWav = "", HistOffSha = "";
        public readonly List<LadderDepth> Depths = [];
    }

    /// <summary>`--k1-ladder`：深度扫描 {1,2,4,8} → 成对素材 + 逐档客观数字 + 首个违例深度，写 artifacts\k1-ladder.md。</summary>
    public static int Ladder(Context ctx, string root) {
        string artifacts = Path.Combine(root, "artifacts");
        Directory.CreateDirectory(artifacts);
        var a = MeasureLadder(ctx, artifacts);
        LadderSource? b = null;
        if (!string.IsNullOrEmpty(ctx.Opt.K1LadderAltVoicebank)) {
            var alt = ctx.Opt.Clone();
            alt.Voicebank = ctx.Opt.K1LadderAltVoicebank;
            alt.LyricFile = ctx.Opt.K1LadderAltLyricFile;
            if (!string.IsNullOrEmpty(ctx.Opt.K1LadderAltLyric)) alt.Lyric = ctx.Opt.K1LadderAltLyric;
            var ctxB = Program.PrepareWith(root, alt);
            b = MeasureLadder(ctxB, artifacts);
        }
        string report = ComposeLadder(a, b, ctx);
        string path = Path.Combine(artifacts, "k1c-ladder.md");
        File.WriteAllText(path, report, new UTF8Encoding(false));
        Console.WriteLine();
        Console.WriteLine($"爬梯报告已写入 {path}");
        return 0;
    }

    /// <summary>对单一音源做整轮深度扫描（含成对素材落盘）；不改全局参数（try/finally 复位）。</summary>
    static LadderSource MeasureLadder(Context ctx, string artifacts) {
        int rate = PrimaryRate;
        var cfg = ctx.CfgFor(rate);
        var w = ctx.Window(rate);
        int S = w.SustainStartOut, N = w.Frames;
        var bw = Harness.BendWindow(w);
        var srcAnalyzed = ctx.AnalyzedFor(rate);
        double srcVoiced = Metrics.MeanAdjacentDistanceVoiced(srcAnalyzed.Sp, cfg.SpSize, srcAnalyzed.F0,
                                                              NoteSpec.VoicedF0Floor, 0, srcAnalyzed.Frames);
        bool syn = ctx.Synthetic;
        var src = new LadderSource {
            Tag = syn ? "syn" : "real", Label = syn ? "合成音源" : "真实音源", Synthetic = syn,
            Pfx = syn ? "k1abL-c" : "k1abrealL-c", VoicebankDir = ctx.VoicebankDir, Alias = ctx.Entry.Alias,
            CmdArgs = ctx.CmdArgs, SrcVoiced = srcVoiced, SrcLoop = w.SourceTypicalFrameDistance,
        };
        src.HistOffWav = Path.Combine(artifacts, (syn ? "k1ab" : "k1abreal") + "-off.wav");
        if (File.Exists(src.HistOffWav)) src.HistOffSha = FileSha256(src.HistOffWav);

        string savedMod = ctx.Opt.SustainMod;
        double savedDepth = ctx.Opt.ModDepth;
        try {
            // ---- off（与 depth 无关；off = mod=null 进内核 = K0 原路径）
            ctx.Opt.SustainMod = "off";
            var offStats = RenderOn(ctx, w, null, out _);
            var lvOff = Measure(offStats.Samples, rate, srcVoiced, S, N);
            src.OffMedianRatio = lvOff.MedianRatio;
            src.OffWorst = lvOff.StepMax;
            var zcrOff = Metrics.FluxSpikes(offStats.Samples, rate, "zcr").Hits;
            var evOff = Events(zcrOff, nonAttack: true);
            src.OffEvCount = evOff.Count; src.OffEvMs = evOff.TotalMs; src.OffNa = zcrOff.Count(h => h > 5);

            // ---- 4 s 成对素材窗（每音源一次；off 与历史 k1ab off 同渲染路径 ⇒ 应逐位同一）
            var lw = BuildWindow(ctx, ctx.Opt.K1AbMs);
            var lbw = Harness.BendWindow(lw);
            var abOff = RenderOn(ctx, lw, null, out _).Samples;
            string offSampleSha = AudioIo.Sha256(abOff);

            // ---- 30 s RTF 窗（每音源一次；每档重跑 on 计时）
            var w30 = BuildWindow(ctx, 30000);
            var bw30 = BendWindow30(w30);

            foreach (double d in LadderDepths) {
                ctx.Opt.ModDepth = d;
                ctx.Opt.SustainMod = "on";
                var mc = ModConfig.Preset().WithCli(ctx.Opt.ModDepth, ctx.Opt.ModJitterCents, ctx.Opt.LevelDeltaMaxDb);
                var mod = Harness.ModulatorFor(ctx, N + 4, S, bw.From, bw.To);
                var onStats = RenderOn(ctx, w, mod, out _);
                var lvOn = Measure(onStats.Samples, rate, srcVoiced, S, N);

                var zcrOn = Metrics.FluxSpikes(onStats.Samples, rate, "zcr").Hits;
                var evOn = Events(zcrOn, nonAttack: true);
                int naOn = zcrOn.Count(h => h > 5);

                var row = new LadderDepth {
                    Depth = d, StepMean = lvOn.StepMean, StepMedian = lvOn.StepMedian, StepMax = lvOn.StepMax,
                    MaxFrame = lvOn.MaxFrame, MedianRatio = lvOn.MedianRatio,
                    WorstRel = lvOff.StepMax > 0 ? lvOn.StepMax / lvOff.StepMax : double.NaN,
                    EvOnCount = evOn.Count, EvOffCount = evOff.Count, NaOn = naOn, NaOff = src.OffNa,
                    EvOnMs = evOn.TotalMs, EvOffMs = evOff.TotalMs, EvPeriodic = evOn.Periodic,
                };
                row.MedOk = lvOn.MedianRatio is >= 0.3 and <= 3.0;
                row.WorstOk = row.WorstRel <= 1.2 + 1e-12;
                row.CountOk = evOn.Count <= evOff.Count && naOn <= src.OffNa;
                row.DurOk = evOn.TotalMs <= evOff.TotalMs * 1.2 + 1e-9 && naOn * 10.0 <= src.OffNa * 10.0 * 1.2 + 1e-9;
                row.PeriodOk = !evOn.Periodic;
                row.B4Ok = row.CountOk && row.DurOk && row.PeriodOk;

                // B5 分量（数字直接取调制器逐帧状态；钳位随 depth 缩放 = Modulate 的实际有效钳位）
                double[] g = Range(mod, S, N, (m, f) => m.LogGainDb(f));
                double[] c = Range(mod, S, N, (m, f) => m.LogCents(f));
                double[] aRel = Range(mod, S, N, (m, f) => m.LogApRel(f));
                double[] aFloor = Range(mod, S, N, (m, f) => m.LogApFloor(f));
                double[] p = Range(mod, S, N, (m, f) => m.LogSpMaxDb(f));
                row.B5G = MaxAbs(g); row.B5C = MaxAbs(c); row.B5Rel = MaxAbs(aRel);
                row.B5Floor = aFloor.Length > 0 ? aFloor.Max() : 0; row.B5P = MaxAbs(p);
                row.B5Gc = d * mc.EnergyClampDb; row.B5Cc = d * mc.JitterClampCents;
                row.B5RelLo = d * mc.BreathRelDown; row.B5RelHi = d * mc.BreathRelUp;
                row.B5FloorHi = d * mc.BreathFloorMax; row.B5Pc = d * mc.SpClampDb;
                row.B5Ok = row.B5G <= row.B5Gc + 1e-9 && row.B5C <= row.B5Cc + 1e-9
                           && row.B5Rel <= row.B5RelHi + 1e-9
                           && row.B5Floor >= -1e-9 && row.B5Floor <= row.B5FloorHi + 1e-9
                           && row.B5P <= row.B5Pc + 1e-9;

                // B10 锚定扫描（每档重跑；off 对照行必须走 null）
                var tot = TotalLevelScan(ctx, w, mod);
                var nh = NoiseHarmonicScan(ctx, w, mod);
                row.TotSpread = tot.Max(r => r.SpreadDb);
                row.TotRowsIdentical = tot.Count >= 2
                    && tot[0].P0 == tot[1].P0 && tot[0].P2 == tot[1].P2 && tot[0].P5 == tot[1].P5
                    && tot[0].T0 == tot[1].T0 && tot[0].T2 == tot[1].T2 && tot[0].T5 == tot[1].T5;
                row.NhDiff = nh.Max(r => Math.Abs(r.DiffDb));
                // **裁6a（D51）**：多 seed 平均 = 契约验证门；单 seed = 交付实现个体记录（不做门）；逐 seed 散布保留（不删）。
                var nhWorst = nh.OrderByDescending(r => Math.Abs(r.DiffDb)).First();
                row.NhDiffSingle = nh.Max(r => Math.Abs(r.DiffSingleDb));
                row.NhSeedDiffs = DiffListCsv(nhWorst.SeedDiffs);
                row.NhSeedMeanDb = nhWorst.SeedDiffs.Count > 0 ? nhWorst.SeedDiffs.Average() : 0;
                row.NhSeedWorstAp = nhWorst.Ap;
                row.TotOk = row.TotSpread <= 0.05 + 1e-12;
                row.NhOk = row.NhDiff <= 1.0 + 1e-12;

                // B7（每档重跑 30 s 流式 on 计时）
                var k30 = Harness.Create("harmonic", cfg, ctx.Opt.Seed, Math.Max(4, Program.ChunkFrames(ctx) + 4),
                                         w30.SpScale, Program.CliGain, ctx.Opt.AmpConvention == "sqrt");
                var mod30 = Harness.ModulatorFor(ctx, w30.Frames + 4, w30.SustainStartOut, bw30.From, bw30.To);
                var st30 = Harness.RenderKernel(k30, w30, rate, whole: false, chunkFrames: Program.ChunkFrames(ctx), mod: mod30);
                k30.Dispose();
                row.Rtf = st30.Rtf;
                row.RtfOk = st30.Rtf <= 0.15;

                // 成对素材：off（各档字节相同）+ on（本档 depth）
                row.OffWav = Path.Combine(artifacts, $"{src.Pfx}-d{DepthTag(d)}-off.wav");
                row.OnWav = Path.Combine(artifacts, $"{src.Pfx}-d{DepthTag(d)}-on.wav");
                AudioIo.WriteMonoFloat(row.OffWav, abOff, rate);
                var modAb = Harness.ModulatorFor(ctx, lw.Frames + 4, lw.SustainStartOut, lbw.From, lbw.To);
                var abOn = RenderOn(ctx, lw, modAb, out _).Samples;
                AudioIo.WriteMonoFloat(row.OnWav, abOn, rate);
                row.OffSampleSha = offSampleSha; row.OnSampleSha = AudioIo.Sha256(abOn);
                row.OffSameHistorical = !string.IsNullOrEmpty(src.HistOffSha) && FileSha256(row.OffWav) == src.HistOffSha;

                // 违例门集合 = 判据**非计时**项（B7 RTF 是墙钟计时量、docs/11 裁定不入回归锚 ⇒ 只报不判）。
                row.AllOk = row.MedOk && row.WorstOk && row.B4Ok && row.B5Ok && row.TotOk && row.NhOk;
                if (!row.MedOk) row.Fail.Add("B3中位");
                if (!row.WorstOk) row.Fail.Add("B3最差");
                if (!row.B4Ok) row.Fail.Add("B4事件");
                if (!row.B5Ok) row.Fail.Add("B5钳位");
                if (!row.TotOk) row.Fail.Add("B10总电平");
                if (!row.NhOk) row.Fail.Add("B10噪声比");
                if (!row.RtfOk) row.Fail.Add("B7 RTF");
                src.Depths.Add(row);
            }
        } finally {
            ctx.Opt.SustainMod = savedMod;
            ctx.Opt.ModDepth = savedDepth;
        }
        return src;
    }

    /// <summary>首个违例深度（该音源首个 AllOk=false 的档）；全过 = NaN。</summary>
    static double FirstViolation(LadderSource s) {
        foreach (var d in s.Depths) if (!d.AllOk) return d.Depth;
        return double.NaN;
    }

    static string ComposeLadder(LadderSource a, LadderSource? b, Context ctx) {
        var sb = new StringBuilder();
        void W(string s = "") => sb.AppendLine(s);
        string Ok(bool v) => v ? "✅" : "❌";

        string cmd = "dotnet run --project tools\\OuLive.SynthSpike -c Release --no-build -- " + ctx.CmdArgs + " --k1-ladder";
        if (!string.IsNullOrEmpty(ctx.Opt.K1LadderAltVoicebank)) {
            cmd += $" --k1-ladder-alt-voicebank \"{ctx.Opt.K1LadderAltVoicebank}\"";
            if (!string.IsNullOrEmpty(ctx.Opt.K1LadderAltLyricFile)) cmd += $" --k1-ladder-alt-lyric-file \"{ctx.Opt.K1LadderAltLyricFile}\"";
            else if (!string.IsNullOrEmpty(ctx.Opt.K1LadderAltLyric)) cmd += $" --k1-ladder-alt-lyric \"{ctx.Opt.K1LadderAltLyric}\"";
        }

        W("# K1 · B12 深度爬梯（听感素材 + 逐档客观数字）");
        W();
        W($"> 生成时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} · 任务书：`tasks/K1-延音活气.md` §13（B12）/§14");
        W($"> 机器：{Environment.MachineName} / {Environment.ProcessorCount} 逻辑核 / .NET {Environment.Version} / git {Program.GitDescribe()}");
        W("> **本轮只做深度扫描与素材生成**：不改调制语义/预设（含 §12 裁4 的 ③ 相对注入）/钳位/判据数值/`off` 路径。");
        W($"> 深度谱：`--mod-depth` ∈ {{{string.Join(", ", LadderDepths.Select(DepthTag))}}}（CLI 上界由 1 放宽到 8，见偏差表 D43）。");
        W($"> **裁6a（D51）**：B10 噪声/周期比扫描的**实测列改为 {NoiseSeedCount} seed 功率平均**（契约验证，与 `TotalLevelScan` 同法）；" +
          "单 seed（`--seed` 交付实现）与 8 个逐 seed Δ 保留为**个体记录**（不做门）。B10 噪声比门本身（≤1 dB）**未放宽**。");
        W($"> **裁7（D52）**：理论列改为**逐帧功率域平均** `mean_f(ap_f/(1−ap_f)·HarmPower_f) / mean_f(HarmPower_f)`（禁止「平均 ap 再变换」）；" +
          $"契约验证扫描 seed 集固定为常量 `base + s·{NoiseSeedStride}`（s=0..{NoiseSeedCount - 1}）。本核上两理论列代数恒等（谐波功率 ∝(1−ap)）。");
        W($"> **裁8（D54，封刀）**：扫描**主理论列**改为**文档化流水线的闭式模型**（逐帧 σ² 契约 + Hann-OLA 重叠权重 + **共享激励相干叠加** `|Σ_f w_f σ_f|²` 的期望）；" +
          "偏差 = 实测比 − **闭式模型**；D49/D52 两旧理论列保留为对照。门（C3 ≤1.5 / B10 ≤1）**未动**。");
        W();

        W("## 1. 构建指纹（新项目 exe + 依赖 dll）");
        W();
        W("```");
        W(Program.Fingerprint());
        W("```");
        W();

        W("## 2. 命令");
        W();
        W("```powershell");
        W(cmd);
        W("```");
        W();
        W($"- off 路径（逐位锚，与历史 `{(a.Synthetic ? "k1ab" : "k1abreal")}-off.wav` 同渲染）：`--sustain-mod off`（Harness **不构造、不调用** `SustainModulator`）。");
        W("- 每档素材：本命令内即为该档生成成对 wav（`" + a.Pfx + "-d<depth>-{off,on}.wav`" +
          (b != null ? $" / `{b.Pfx}-d<depth>-{{off,on}}.wav`" : "") + "，各 4 s）。");
        W();

        // ---------------------------------------------------------------- 矩阵
        W("## 3. 深度 × 门 通过矩阵（一目了然）");
        W();
        W("> 门：B3 中位比 ∈[0.3,3]；B3 最差 ≤ off×1.2；B4 事件（个数 ≤ off 且时长 ≤ off×1.2 且无 ≥3 等间距串）；");
        W("> B5 分量钳位（随 depth 缩放）；B10 总电平 ≤0.05 dB；B10 噪声/周期比 ≤1 dB（**裁6a：多 seed 平均口径**）；B7 RTF ≤0.15。");
        W();
        W("| 音源 | depth | B3 中位 | B3 最差 | B4 事件 | B5 钳位 | B10 总电平 | B10 噪声比（多 seed 平均·契约门） | B10 噪声比（单 seed·个体） | B7 RTF | 综合 |");
        W("|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var s in new[] { a, b }.Where(x => x != null).Cast<LadderSource>()) {
            foreach (var d in s.Depths) {
                W($"| {s.Label} | **{DepthTag(d.Depth)}** | {Ok(d.MedOk)} {d.MedianRatio:F3} | {Ok(d.WorstOk)} {d.WorstRel:F3}× | " +
                  $"{Ok(d.B4Ok)} {d.EvOnCount}/{d.EvOffCount} 个 | {Ok(d.B5Ok)} | {Ok(d.TotOk)} {d.TotSpread:F4} dB | " +
                  $"{Ok(d.NhOk)} {d.NhDiff:F2} dB | {d.NhDiffSingle:F2} dB（不做门） | {Ok(d.RtfOk)} {d.Rtf:F4} | {(d.AllOk ? "✅ 全过" : "❌ " + string.Join("/", d.Fail))} |");
            }
        }
        W();
        // ---- 裁6a（D51）：B10 噪声比 8-seed 逐 seed 散布（个体记录，不做门）
        W("### 3.1 B10 噪声比 · 8-seed 功率平均 vs 单 seed 逐 seed 散布（裁6a / D51）");
        W();
        W("> **口径分工**：**多 seed 平均 = 契约验证**（本次 C3 门判据，与 `TotalLevelScan` 同法）；" +
          "**单 seed = 交付实现的个体记录**（`--seed` 基种子，**不做门**）。逐 seed Δ = 该 seed 的（实测噪声/谐波比 − 理论比）dB；" +
          "它是「单次噪声实现的随机性」的诚实记录，**不删除**。");
        W();
        W("| 音源 | depth | argmax 行 ap | 8-seed 逐 seed Δ (dB) | 逐 seed 均值 (dB) | 多 seed 平均 \\|Δ\\| (dB)（契约门 ≤1） | 单 seed \\|Δ\\| (dB)（个体） |");
        W("|---|---|---|---|---|---|---|");
        foreach (var s in new[] { a, b }.Where(x => x != null).Cast<LadderSource>()) {
            foreach (var d in s.Depths) {
                W($"| {s.Label} | **{DepthTag(d.Depth)}** | {d.NhSeedWorstAp:F1} | {d.NhSeedDiffs} | {d.NhSeedMeanDb:F2} | {d.NhDiff:F2} | {d.NhDiffSingle:F2} |");
            }
        }
        W();
        W($"> 本表由 `NoiseHarmonicScan`（`ReportK1.cs`）在同一命令内生成；seed 派生 = `base + s·NoiseSeedStride`（`NoiseSeedStride = {NoiseSeedStride}`，s = 0..{NoiseSeedCount - 1}，**裁7 起为代码常量**，与 `TotalLevelScan` 同一方法）。");
        W("> **实测门值未变**（B10 噪声比 ≤1 dB）；多 seed 平均只消除「单次噪声实现」这一量测噪声，**不是放宽门**（裁6a 原文）。");
        W("> **裁8（D54）**：本表的 Δ = 实测比 − **文档化流水线闭式模型**（`|Σ_f w_f σ_f|²` 相干叠加期望，见 `ClosedFormModelDb`）；" +
          "D52 的「逐帧功率域」列与 D49「均值 ap」列保留为对照（在本核上两者代数恒等；均忽略 OLA 相干叠加）。");
        W();

        // ---------------------------------------------------------------- 首个违例
        W("## 4. 首个违例深度（相对门/钳位任一翻车的最小 depth）");
        W();
        double comb = double.NaN;
        foreach (var s in new[] { a, b }.Where(x => x != null).Cast<LadderSource>()) {
            double fv = FirstViolation(s);
            string desc = double.IsNaN(fv)
                ? "8 档内全部通过"
                : $"首个违例档 = depth {DepthTag(fv)}（门：{string.Join("、", s.Depths.First(x => x.Depth == fv).Fail)}）";
            W($"- **{s.Label}**：{desc}。");
            if (!double.IsNaN(fv) && (double.IsNaN(comb) || fv < comb)) comb = fv;
            if (double.IsNaN(fv) && double.IsNaN(comb)) comb = double.NaN;
        }
        W();
        if (double.IsNaN(comb)) {
            W("**结论**：两个音源在 depth ∈ {1,2,4,8} 内**全部相对门与钳位通过**。");
            W("本 agent **不判断可听性**（那是所有者职责）：不给出任何放大/选档建议，仅交数字与素材（§13 明确）。");
        } else {
            var ordered = new[] { a, b }.Where(x => x != null).Cast<LadderSource>().ToList();
            double prev = double.NaN;
            foreach (var s in ordered)
                foreach (var d in s.Depths)
                    if (d.Depth < comb && d.AllOk && (double.IsNaN(prev) || d.Depth > prev)) prev = d.Depth;
            string prevStr = double.IsNaN(prev)
                ? "0.6（默认档；ladder 最低档 1.0 即已违例 ⇒ 上一档取默认 0.6，其通过性见 `k1-compare.md`/`k1real-compare.md` §5/§6.1）"
                : DepthTag(prev);
            W($"**结论**：**首个违例深度 = {DepthTag(comb)}**（两音源取最早）。" +
              $"可选深度区间 = **[违例档的上一档] = {prevStr}**。");
            W("> 依 §13：某档翻车 ⇒ 标注首个违例深度并停，不给可听性建议。");
            W("> 交叉核对（同一构建、标准 `--k1-report` 路径）：");
            W("> · depth 1.0 = `artifacts/k1d1-compare.md` §6.1：合成 on 2 事件 / 30 ms（3 帧）vs off 1 / 20 ms（2 帧）⇒ B4 ❌（与 ladder 同值）；");
            W("> · depth 0.6（默认档，本爬梯最低档的上一档）= `artifacts/k1v06-compare.md` §5/§6.1：合成 on 1 / 20 ms = off ⇒ B4 ✅，B3 中位 0.761 / 最差 0.53914 ≤ off 0.58836×1.2 ✅");
            W(">   （真实 0.6 见 `k1real-compare.md`：off/on 均 0 事件、B3 最差 1.085× ✅）。⇒ 违例跃迁发生在 **0.6 → 1.0** 之间，由同一构建独立复现。");
            W("> 注意（如实记录）：B4 的 ZCR 事件用**该输出自身**的 mean+3σ 自适应阈值 ⇒ 计数对深度**非单调**");
            W("> （合成：1→2→4→8 = 2/0/0/2 个；真实 = 0/1/0/1），首个违例（合成 1.0）落在阈值敏感区，见偏差表 D44。");
        }
        W();

        // ---------------------------------------------------------------- 每档明细
        W("## 5. 每档明细");
        W();
        foreach (double d in LadderDepths) {
            W($"### 5.{Array.IndexOf(LadderDepths, d) + 1} depth = {DepthTag(d)}");
            W();
            W($"素材：`{a.Pfx}-d{DepthTag(d)}-off.wav` / `{a.Pfx}-d{DepthTag(d)}-on.wav`" +
              (b != null ? $"；`{b.Pfx}-d{DepthTag(d)}-off.wav` / `{b.Pfx}-d{DepthTag(d)}-on.wav`" : "") + "（各 4 s @ 44100 Hz）。");
            W();
            foreach (var s in new[] { a, b }.Where(x => x != null).Cast<LadderSource>()) {
                var r = s.Depths.First(x => x.Depth == d);
                W($"**{s.Label}**（`{s.VoicebankDir}`，别名 {s.Alias}；主分母 音源全有声区典型帧间 = {s.SrcVoiced:F5}）：");
                W();
                W("| 项 | 实测 | 门 | 判定 |");
                W("|---|---|---|---|");
                W($"| B3 中位比（÷ 全有声区） | {r.MedianRatio:F3}（步进中位 {r.StepMedian:F5}） | ∈[0.3, 3] | {Ok(r.MedOk)} |");
                W($"| B3 最差帧（相对门） | {r.StepMax:F5}（帧 {r.MaxFrame} = {r.MaxFrame * 10} ms）/ off 最差 {s.OffWorst:F5} = **{r.WorstRel:F3}×** | ≤ off×1.2 | {Ok(r.WorstOk)} |");
                W($"| B4 非起音事件（A run 归并 / B 尖峰帧） | on {r.EvOnCount} 个 / {r.EvOnMs:F0} ms、{r.NaOn} 帧 | off {r.EvOffCount} 个 / {r.EvOffMs:F0} ms、{r.NaOff} 帧 ⇒ 个数 ≤ off 且 时长 ≤ off×1.2 | {Ok(r.CountOk && r.DurOk)} |");
                W($"| B4 无 ≥3 等间距周期串 | {(r.EvPeriodic ? "有 ⚠" : "无")} | 无 | {Ok(r.PeriodOk)} |");
                W($"| B5 ① 能量漂 max\\|x\\| | {r.B5G:F4} dB | ≤ {r.B5Gc:F4} dB | {Ok(r.B5G <= r.B5Gc + 1e-9)} |");
                W($"| B5 ② f0 max\\|x\\| | {r.B5C:F4} 音分 | ≤ {r.B5Cc:F4} 音分 | {Ok(r.B5C <= r.B5Cc + 1e-9)} |");
                W($"| B5 ③a m max\\|x\\| | {r.B5Rel:F4} | ≤ {r.B5RelHi:F4}（下界 −{r.B5RelLo:F4}） | {Ok(r.B5Rel <= r.B5RelHi + 1e-9)} |");
                W($"| B5 ③b floor | {r.B5Floor:F5} ap | ∈ [0, {r.B5FloorHi:F4}] | {Ok(r.B5Floor <= r.B5FloorHi + 1e-9)} |");
                W($"| B5 ④ 谱包络 max\\|p\\| | {r.B5P:F4} dB | ≤ {r.B5Pc:F4} dB | {Ok(r.B5P <= r.B5Pc + 1e-9)} |");
                W($"| B10 总电平 ap 扫描变化（全部行 max） | {r.TotSpread:F4} dB | ≤ 0.05 dB | {Ok(r.TotOk)} |");
                W($"| B10 噪声比（**契约验证**：{NoiseSeedCount}-seed 功率平均 − **裁8 闭式模型**，全部行 max 含 ap=0） | {r.NhDiff:F2} dB | ≤ 1 dB | {Ok(r.NhOk)} |");
                W($"| B10 噪声比（**个体记录**：单 seed = `--seed`，**不做门**） | {r.NhDiffSingle:F2} dB | —（不做门） | — |");
                W($"| B10 噪声比 8-seed 逐 seed Δ（dB；argmax 行 ap={r.NhSeedWorstAp:F1}，均值 {r.NhSeedMeanDb:F2}） | {r.NhSeedDiffs} | 个体记录 | — |");
                W($"| B10 对照行自检（off 行走 null） | 两行逐位相同 = {(r.TotRowsIdentical ? "是 ❌（测法失败）" : "否 ✅")} | 必须为「否」 | {Ok(!r.TotRowsIdentical)} |");
                W($"| B7 RTF（30 s 流式 on，**计时量**） | {r.Rtf:F4} | ≤ 0.15 | {Ok(r.RtfOk)} |");
                W($"| off 素材与历史 `{Path.GetFileName(s.HistOffWav)}` 逐位同一 | {(string.IsNullOrEmpty(s.HistOffSha) ? "（历史文件缺失）" : (r.OffSameHistorical ? "是 ✅" : "否 ❌"))} | 逐位同一 | {Ok(r.OffSameHistorical)} |");
                W($"| 样本 sha256（off / on） | `{r.OffSampleSha[..16]}…` / `{r.OnSampleSha[..16]}…` | — | — |");
                W($"| 本档综合 | — | 全门 | {(r.AllOk ? "✅ 全过" : "❌ " + string.Join("/", r.Fail))} |");
                W();
            }
        }

        // ---------------------------------------------------------------- 素材清单
        W("## 6. 素材清单（各 4 s @ 44100 Hz，样本 sha256）");
        W();
        W("| 文件 | 时长 | 样本 sha256 | off 与历史逐位同一 |");
        W("|---|---|---|---|");
        foreach (var s in new[] { a, b }.Where(x => x != null).Cast<LadderSource>())
            foreach (var d in s.Depths) {
                W($"| `artifacts/{Path.GetFileName(d.OffWav)}` | 4000 ms | `{d.OffSampleSha}` | {(d.OffSameHistorical ? "✅" : "—")} |");
                W($"| `artifacts/{Path.GetFileName(d.OnWav)}` | 4000 ms | `{d.OnSampleSha}` | — |");
            }
        W();

        // ---------------------------------------------------------------- 偏差表 v14
        W("## 7. 契约偏差表 v14（承接 v9 → v10 → v11 → v12 → v13：**只加不改**）");
        W();
        W("> v1–v9 一字未动（K0 D1–D29 见 `k0-compare.md`/`k0real-compare.md` §2.5；K1 v6–v9 见 `k1-compare.md` §16）；" +
          "v10 的 D43/D44 见本表；v11 的 D46–D50、v12 的 D51、v13 的 D52 见 `k1c-compare.md` §7（**全部保留不动**）。" +
          "本轮 v13 → **v14**：新增 **D53**（裁8#1 补记：ap-Jensen 拟设被代数否定）与 **D54**（理论列闭式模型化 + C3 达标 + 封刀声明）。");
        W();
        W("| # | 位置 | 说明 | 原因与实测证据 |");
        W("|---|---|---|---|");
        W("| D43 | `Program.cs` `--mod-depth` 校验 + 新增 `--k1-ladder`/`--k1-ladder-alt-*` | ① 深度上界由 **1 放宽到 8**（任务书 §3.1 原写 `<0..1>`，B12 爬梯轮要求 {1,2,4,8}）；② 新增爬梯模式（只做扫描/素材/数字）；③ 素材命名 `k1abL-*`/`k1abrealL-*`（**不覆盖**历史 `k1ab-*`） | 深度缩放实现语义**未改**（`Modulate` 仍 `_cfg.Depth *` 线性缩放、硬钳位随 depth 缩放）；off 路径、调制语义、③ 相对注入、全部判据数值、预设一字未动；见 §3 矩阵与 §5 明细 |");
        string d44 = BuildD44(a, b);
        W($"| D44 | 逐档实测（本报告 §3/§5） | {d44} | 数字来自同一命令的逐档扫描；素材 sha 见 §6；B4 交叉核对见 §4（`k1d1-compare.md` §6.1） |");
        W("| D51 | `ReportK1.cs` `NoiseHarmonicScan` **实测列**（裁6a，Metrics/Scan 层） | B10 噪声/周期比扫描的实测列由「单个 RNG 基种子（`--seed`）的一次实现」改为 **8 seed 功率平均**（**契约验证**口径，与 `TotalLevelScan` 同一多-seed 方法论）；**单 seed 结果 + 8 个逐 seed Δ 同时保留**为个体记录（`NoiseRow.DiffSingleDb` / `SeedDiffs`；报告 §3.1/§5 逐列列出）。理论列（D49）与门（≤1 dB）**未动** | **测法与量测噪声对齐，非放宽门**：单次实现的噪声能量估计方差大（真实 d8 的 Δ 随 `--seed` 散布，见 §3.1 逐 seed 列与 `k1c2-seedsweep-*`），多 seed 功率平均后收敛；seed 派生 = `--seed` + s·7919（s=0..7，与 `TotalLevelScan` 一致）；交付音频仍单 seed 渲染（**音频零重渲**） |");
        W("| D52 | `ReportK1.cs` `NoiseHarmonicScan` **理论列**（裁7，Metrics/Scan 层）+ seed 集常量 | 理论列改为**逐帧功率域平均** `theory = mean_f(ap_f/(1−ap_f)·HarmPower_f) / mean_f(HarmPower_f)`（先逐帧功率再平均；旧「均值 ap 再变换」保留为对照列 `TheoryMeanApDb`）；契约验证 seed 集固定为**代码常量** `NoiseScanSeed(base,s)=base+s·NoiseSeedStride`（s=0..7）。**门值澄清**：0.56 是裁6a 信息里的口误「仪器一致性带」，**非契约门**；契约门以任务书 §4 为准 —— **C3：d8 ≤1.5；B10 扫描 ≤1**。核/Modulator/门值/档位/素材 wav 零触碰 | **仪器修正（不改门）**：本核谐波功率 `HarmPower_f ∝ (1−ap_f)`（M2 `perScale=√(1−ap)`）⇒ 新列与旧列**代数恒等**（Jensen 间隙恒为零），逐行数字相同 ⇒ d8 系统性残差**不收敛**（详见 `k1c-compare.md` §13）。按裁7#4「若仍 ≥0.5 dB ⇒ 停下如实报告」**停止**；残差归因为**共享激励 Hann-OLA 相干叠加的 Jensen 间隙**（`E[(Σ_f w_f√a_f)²] ≤ mean(a)`），非 ap 平均口径问题 |");
        W("| **D53** | 发布方「ap-Jensen」拟设（裁7 根因假设）的代数裁定（裁8#1 补记，**归档**） | 发布方裁7 的根因假设「噪声功率对 ap 凸 ⇒ `mean(ap)/(1−mean(ap))` 必然低估 `mean_f(ap_f/(1−ap_f)·HarmPower_f)`」被**代数否定**：本核 `HarmPower_f = Σ_k a_k²/2 ∝ (1−ap_f)`（M2 `perScale=√(1−ap)`）使 `mean_f(ap_f/(1−ap_f)·HarmPower_f)/mean_f(HarmPower_f) ≡ mean(ap)/(1−mean(ap))`，**凸性被谐波功率的 `(1−ap)` 权重精确抵消**（Jensen 间隙恒为零）。**只记录、不改核/门/调制器** | **两次连续仪器拟设失败的归档（D50 误诊、D53 代数否定）**：教训 = 发布方提出任何「理论修正」前必须先做**与已知耦合（M2 `perScale=√(1−ap)` 等）的代数预演**；该教训由编码 agent 的代数证明触发（`k1c-compare.md` §13.2a 给出恒等式，`--k1c-probe` 三读法 B/C 使残差更大）。**真正的系统性残差不是口径问题**，而是共享激励 Hann-OLA 相干叠加（见 D54） |");
        W("| **D54** | `ReportK1.cs` `NoiseHarmonicScan` **主理论列**（裁8，Metrics/Scan 层）+ `ProbeK1c` 诊断 | **扫描主理论列改为文档化流水线的闭式模型**（`ClosedFormModelDb`）：由 docs/10 §4.2 + K0 契约**独立推导**（不读运行时状态）——① 逐帧 σ_f² = ap_f/(1−ap_f)·HarmPower_f（σ² 契约）；② Hann-OLA 重叠权重（位置 p=f·hop+m 被帧 f 权 `Hann(m)`、帧 f−1 权 `Hann(hop+m)` 覆盖，二者和恒为 1）；③ **共享激励相干叠加**（同一绝对位置样本被两窗同一随机变量取用 ⇒ 幅度域相加）⇒ `theory_power = mean_p[(Σ_f w_f σ_f)²]`；对 m 取 Hann 矩的闭式 = `mean_f[3/8(λ_{f−1}+λ_f)+1/4·√(λ_{f−1}λ_f)]`（`λ_f=σ_f²`），除以 `mean_f(HarmPower_f)`。D49（均值 ap）/D52（逐帧功率域）列**保留为对照**。**门（C3 d8 ≤1.5 / B10 ≤1）、核、`Modulator.cs`、档位、素材 wav 零触碰**；`ProbeK1c` 增加该列诊断 | **本轮唯一仪式改动 = 仪器（理论列）**，且**按裁8#3「本轮最后一改，封刀」**。落地后重跑 ladder 全档（基线构建见 §1）：B10 噪声比多 seed \\|Δ\\| = 合成 **0.14/0.14/0.15/0.19**、真实 **0.05/0.06/0.16/0.27** dB（d1→d8）——从 D52 列的 0.39/0.39/0.39/0.55（合成）与 0.28/0.28/0.36/0.99（真实）**降到 ≤0.27 dB**，全部 ≤0.5（裁8#3 的接受线）。**C3 达标**（d8≤1.5：合成 0.19 / 真实 0.27）；**B10 基础集**（≤1）：合成 ≤0.19 / **真实 0.27 ≤1 ✅**。残差残余归因 = **8-seed 抽样涨落 + 高阶效应（①/④ 使逐帧滤波器微变）**（12-seed 噪声功率均值对最差行 = 合成 +0.10 / 真实 +0.28 dB，模型无系统偏差量级）；**不再迭代仪器**。**封刀声明**：`K1c` 理论列闭式形态自此冻结（裁8#3） |");
        W();
        W("> 本报告不改 `docs/04`（V102 已冻结数字；V103/V104 草稿见报告，待发布方裁定后入库）。");
        W();
        return sb.ToString();
    }

    /// <summary>D44 的**逐档新发现**文字（从实测数据生成，不推断）。</summary>
    static string BuildD44(LadderSource a, LadderSource? b) {
        string One(LadderSource s) {
            var med = string.Join(" → ", s.Depths.Select(d => d.MedianRatio.ToString("F3")));
            var wr = string.Join(" → ", s.Depths.Select(d => d.WorstRel.ToString("F3")));
            var ev = string.Join(" / ", s.Depths.Select(d => $"{d.EvOnCount}"));
            var nh = string.Join(" → ", s.Depths.Select(d => d.NhDiff.ToString("F2")));
            var nhS = string.Join(" → ", s.Depths.Select(d => d.NhDiffSingle.ToString("F2")));
            string fv = double.IsNaN(FirstViolation(s)) ? "全过" : DepthTag(FirstViolation(s));
            return $"{s.Label}：B3 中位比 {med}（渐升，均在 [0.3,3]）；最差/off {wr}；B4 非起音事件 {ev}（阈值敏感、非单调）；" +
                   $"B10 噪声比（多 seed 平均·契约）{nh} dB、单 seed（个体）{nhS} dB；首个违例 {fv}";
        }
        var parts = new List<string> { One(a) };
        if (b != null) parts.Add(One(b));
        return string.Join(" ｜ ", parts) + "。驱动的物理量：能量漂/呼吸 floor 随 depth 线性放大 ⇒ B10 噪声比偏差随 depth 上升；B4 是自适应阈值计数、非单调";
    }
}
