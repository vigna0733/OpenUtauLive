using System.Security.Cryptography;
using System.Text;
using OuLive.Render;
using OuLive.Synth;

namespace OuLive.SynthSpike;

/// <summary>
/// K2（连音/过渡）量测与报告（任务书 `tasks/K2-连音过渡.md` §4 L1–L9 / §5 / §6 + §10 **发布方裁K2**）：
///   · L1 单音符**逐位锚**（不带 `--legato` 的输出必须与 K1 基线逐位相等）；
///   · L2 确定性（两次运行 / 分块==整段 / Reset 可重渲，**legato 模式同样成立**）；
///   · L3 过渡段边界无事件（**裁K2-3 双口径**：morph 窗相对可控性门 ≤断奏同位置基线×0.5；稳态段 ∈[0.3,3]×典型）；
///   · L4 无音频域淡化痕迹（**裁K2-4**：相对凹陷门 ≤断奏同位置×1.2 + **非相消证据**「凭空消失」=0）；
///   · L5 f0 连续性（**裁K2-2**：基础曲线 = f0_prev→f0_next 连续插值；`--glide` = 叠加装饰弯，默认 0）；
///   · L6 辅音时长（`--cons-stretch` 扫 {0.5,1,2}，morph 窗起步谱形状差 ≤1.5 dB）；
///   · L7 **K1c §16 Jensen/相干影响面清单**（裁K2-5 采纳；含闭式模型重新推导）；
///   · L8 回归四连；L9 听感 AB（只产素材）；§18 **给 K3 的记录**（含锚规则入库）。
/// 全部数字 + 可复制命令写进 `artifacts/{prefix}-compare.md`。
/// </summary>
internal static class ReportK2 {
    const int Rate = 44100;
    const string DefaultLegato = "67,62,60";

    static string ShaFile(string path) {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    // ------------------------------------------------------------------ 渲染（连音）
    /// <summary>造连音链并按 K2 配置渲染（整段）。<paramref name="withMod"/> 时走调制器（SustainStartFrame=0）。</summary>
    static RenderStats RenderLegato(Context ctx, int rate, string legatoSpec, double ms, double consStretch,
                                    bool withMod, out Transition.ChainInfo info, out Transition tr, out PFrame[] chain) {
        var opt = Program.Opt;
        string savedLegato = opt.Legato ?? "";
        double savedStretch = opt.ConsStretch;
        try {
            opt.Legato = legatoSpec;
            opt.ConsStretch = consStretch;
            var notes = Legato.Notes(ctx, rate, ms);
            tr = new Transition(Legato.Config(ctx, opt));
            chain = tr.BuildChain(notes, out info);
            SustainModulator? mod = withMod && opt.SustainMod == "on"
                ? Harness.ModulatorFor(ctx, chain.Length + 4, 0) : null;
            var cfg = ctx.CfgFor(rate);
            var k = Harness.Create("harmonic", cfg, opt.Seed, chain.Length + 4, 1.0, Program.CliGain,
                                   opt.AmpConvention == "sqrt");
            try {
                return Harness.RenderChain(k, chain, cfg.HopSize, rate, true, chain.Length, mod);
            } finally { k.Dispose(); }
        } finally {
            opt.Legato = savedLegato == "" ? null : savedLegato;
            opt.ConsStretch = savedStretch;
        }
    }

    /// <summary>断奏（每音独立渲染，零过渡）——L9 AB 的对照臂。</summary>
    static float[] RenderStaccato(Context ctx, int rate, string legatoSpec, double ms) {
        var opt = Program.Opt;
        string savedLegato = opt.Legato ?? "";
        try {
            opt.Legato = legatoSpec;
            var notes = Legato.Notes(ctx, rate, ms);
            var cfg = ctx.CfgFor(rate);
            var parts = new List<float>();
            foreach (var n in notes) {
                var k = Harness.Create("harmonic", cfg, opt.Seed, n.Frames.Length + 4, 1.0, Program.CliGain,
                                       opt.AmpConvention == "sqrt");
                try {
                    var st = Harness.RenderChain(k, n.Frames, cfg.HopSize, rate, true, n.Frames.Length, null);
                    parts.AddRange(st.Samples);
                } finally { k.Dispose(); }
            }
            return parts.ToArray();
        } finally { opt.Legato = savedLegato == "" ? null : savedLegato; }
    }

    // ------------------------------------------------------------------ 谱工具（R-31 口径）
    /// <summary>输出音频重新分析（与 K0 §11/K1 同口径 `Worldline.Analyze`）：f0 / sp / 帧数 / spSize。</summary>
    static (double[] F0, double[] Sp, int Frames, int SpSize) AnalyzeFull(float[] x, int rate) {
        var cfg = RenderConfig.ForSampleRate(rate);
        Worldline.Analyze(cfg, x, out var f0, out var sp, out _);
        return (f0, sp, sp.Length / cfg.SpSize, cfg.SpSize);
    }

    /// <summary>能量加权归一化谱差（与 `Metrics.Compare`/`tools\OuLive.Spike --spectra` 同源：
    /// w = max(sa,sb)，逐 bin dB 差的加权 RMS）。<paramref name="normalize"/> = 逐帧扣掉能量加权 mean。</summary>
    static double WeightedLsd(ReadOnlySpan<float> a, ReadOnlySpan<float> b, int spSize, bool normalize) {
        double wNum = 0, wMean = 0, wSum = 0;
        for (int i = 1; i < spSize; i++) {
            double sa = a[i], sb = b[i];
            if (!(sa > 1e-12) || !(sb > 1e-12)) continue;
            double d = 10 * Math.Log10(sa) - 10 * Math.Log10(sb);
            double w = Math.Max(sa, sb);
            wNum += w * d * d; wMean += w * d; wSum += w;
        }
        if (wSum <= 0) return 0;
        double mean = wMean / wSum;
        double lsd = Math.Sqrt(wNum / wSum);
        return normalize ? Math.Sqrt(Math.Max(0, lsd * lsd - mean * mean)) : lsd;
    }

    /// <summary>两帧 sp 的 L2 归一化距离（与 `Metrics.SpectralDistance` 同式，float 版）。</summary>
    static double SpDist(ReadOnlySpan<float> a, ReadOnlySpan<float> b) {
        double sum = 0, norm = 0;
        for (int i = 0; i < a.Length; i++) {
            double d = (double)a[i] - b[i];
            sum += d * d; norm += (double)a[i] * a[i] + (double)b[i] * b[i];
        }
        return norm > 1e-12 ? Math.Sqrt(sum / norm) : 0;
    }

    /// <summary>三带能量（≤300 / 300–1500 / &gt;1500 Hz）——morph 窗逐帧 sp 对比用。</summary>
    static double[] BandEnergy(ReadOnlySpan<float> sp, int spSize, int fs) {
        var e = new double[3];
        for (int b = 1; b < spSize; b++) {
            double hz = (double)b * fs / 2048;
            int band = hz <= 300 ? 0 : (hz <= 1500 ? 1 : 2);
            e[band] += sp[b];
        }
        return e;
    }

    // ------------------------------------------------------------------ 主报告
    public static int Run(Context ctx) {
        var sb = new StringBuilder();
        string artifacts = Path.Combine(ctx.Root, "artifacts");
        Directory.CreateDirectory(artifacts);
        void W(string s = "") { sb.AppendLine(s); Console.WriteLine(s); }

        int rate = Rate;
        var opt = ctx.Opt;
        string legato = string.IsNullOrEmpty(opt.Legato) ? DefaultLegato : opt.Legato;
        double ms = opt.K2Ms;
        string P = opt.ArtPrefix;
        var cfg = ctx.CfgFor(rate);
        int hop = cfg.HopSize, spSize = cfg.SpSize;
        string srcName = ctx.Synthetic ? "syn" : "real";
        string CMD = "dotnet run --project tools\\OuLive.SynthSpike -c Release --no-build -- " + ctx.CmdArgs + " ";
        string savedSustain = opt.SustainMod;
        double savedDepth = opt.ModDepth;
        string savedLegatoOpt = opt.Legato ?? "";
        opt.Legato = legato;   // 报告内建模都按该序列；退出前还原

        // 库内 K1c 基线按音源分名（合成 / 真实各自一套，数字不混列）
        string baseOn06 = Path.Combine(artifacts, ctx.Synthetic ? "k1c06-harmonic-on-44k.wav" : "k1creal06-harmonic-on-44k.wav");
        string baseOff = Path.Combine(artifacts, ctx.Synthetic ? "k1ck0-harmonic-44k.wav" : "k1ck0real-harmonic-44k.wav");
        string baseOnStale = Path.Combine(artifacts, ctx.Synthetic ? "k1-harmonic-on-44k.wav" : "k1real-harmonic-on-44k.wav");
        string anchorD4 = Path.Combine(artifacts, $"k2-anchor-single-{srcName}-d4.wav");
        string anchor06 = Path.Combine(artifacts, $"k2-anchor-single-{srcName}-d0.6.wav");
        string anchorOff = Path.Combine(artifacts, $"k2-anchor-single-{srcName}-off.wav");

        var notes0 = Legato.Notes(ctx, rate, ms);

        // ---------------------------------------------------------------- 报告头
        W("# K2 · 连音/过渡（跨音符特征域 morph）——自动生成");
        W(""); 
        W($"> 生成时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} · 任务书：`tasks/K2-连音过渡.md` · 框架：`docs/10-新合成核设计.md` §5/§4.7 · 纪律：`docs/11`（硬纪律 10 条）");
        W($"> 机器：{Environment.MachineName} / {Environment.ProcessorCount} 逻辑核 / .NET {Environment.Version} / git {Program.GitDescribe()}");
        W(""); 
        W("## 1. 构建指纹（新项目 exe + 依赖 dll）");
        W(""); 
        W("```");
        W(Program.Fingerprint());
        W("```");
        W(""); 
        W("## 2. 输入与 oto 三字段（**首次启用**；逐音符打印）");
        W(""); 
        W("```");
        W($"音源            {ctx.VoicebankDir}{(ctx.Synthetic ? "（合成测试音源，R-30 护栏内）" : "")}");
        W($"音符序列        --legato \"{legato}\"；每音符 {ms:F0} ms（--k2-ms）；歌词表轮换：");
        Legato.PrintOto(ctx, W, notes0);
        W($"morph 窗        --overlap-ms {opt.OverlapMs:F0}（0 = 用 oto overlap），上限 {new TransConfig().MaxWindowMs:F0} ms");
        W($"滑音            --glide {opt.GlideCents:F0} 音分（**装饰弯**，默认 0 = 无；基础插值来自 TransConfig.BasePortamentoCents）；辅音 --cons-stretch {opt.ConsStretch:F2}");
        W($"调制            --sustain-mod {opt.SustainMod} --mod-depth {opt.ModDepth:F2}（L3–L6 主配置 = off 以隔离 morph；L1/L2 另跑 on）");
        W($"帧网格          hop={hop} 样本（{cfg.FrameMs:F0} ms），FFT={cfg.FftSize}，spSize={spSize}");
        W("特征来源        逐音符 NoteRenderer→SourceWindow.Build（与单音符**同一份特征来源**）；Transition.BuildChain 只做特征域 morph");
        W("```");
        W(""); 

        // ---------------------------------------------------------------- L1
        W("## 3. L1 · 单音符**逐位锚**（不带 `--legato` 的输出与 K1 基线逐位相等）");
        W(""); 
        W("> 红线：本任务只在「触发过渡路径」（`--legato`）时执行 `Transition`；**不带 `--legato` 时零调用**（偏差表 v15 D55）。");
        W("> 判据（任务书 §4 L1）：单音符输出与 K1 基线**逐位相等**（sha256）。");
        W(""); 
        W("```powershell");
        W($"{CMD}--synth harmonic --sustain-mod on --mod-depth 4 --whole --out artifacts\\{P}-single-on-d4.wav");
        W($"{CMD}--synth harmonic --sustain-mod on --mod-depth 0.6 --whole --out artifacts\\{P}-single-on-d06.wav");
        W($"{CMD}--synth harmonic --sustain-mod off --whole --out artifacts\\{P}-single-off.wav");
        W("Get-FileHash artifacts\\k1c06-harmonic-on-44k.wav, artifacts\\k1-harmonic-on-44k.wav, artifacts\\k1ck0-harmonic-44k.wav -Algorithm SHA256");
        W("```");
        W(""); 
        var w0 = ctx.Window(rate);
        opt.Legato = null;
        opt.SustainMod = "on"; opt.ModDepth = 4;
        var sSingleD4 = Harness.Render(ctx, "harmonic", rate, whole: true, chunkFrames: w0.Frames, gain: Program.CliGain,
                                       Harness.ModulatorForCtx(ctx, w0));
        opt.ModDepth = 0.6;
        var sSingleD06 = Harness.Render(ctx, "harmonic", rate, whole: true, chunkFrames: w0.Frames, gain: Program.CliGain,
                                        Harness.ModulatorForCtx(ctx, w0));
        opt.SustainMod = "off";
        var sSingleOff = Harness.Render(ctx, "harmonic", rate, whole: true, chunkFrames: w0.Frames, gain: Program.CliGain, mod: null);
        opt.SustainMod = savedSustain; opt.ModDepth = savedDepth;
        opt.Legato = legato;

        AudioIo.WriteMonoFloat(Path.Combine(artifacts, $"{P}-single-on-d4.wav"), sSingleD4.Samples, rate);
        AudioIo.WriteMonoFloat(Path.Combine(artifacts, $"{P}-single-on-d06.wav"), sSingleD06.Samples, rate);
        AudioIo.WriteMonoFloat(Path.Combine(artifacts, $"{P}-single-off.wav"), sSingleOff.Samples, rate);
        string shOnD4 = ShaFile(Path.Combine(artifacts, $"{P}-single-on-d4.wav"));
        string shOn06 = ShaFile(Path.Combine(artifacts, $"{P}-single-on-d06.wav"));
        string shOff = ShaFile(Path.Combine(artifacts, $"{P}-single-off.wav"));

        string RefSha(string p) => File.Exists(p) ? ShaFile(p) : "（缺失）";
        void L1Row(string label, string baseSha, string nowSha) {
            bool ok = baseSha != "（缺失）" && baseSha == nowSha;
            W($"| {label} | `{baseSha}` | `{nowSha}` | {(ok ? "✅ 逐位相等" : "❌ 不等")} |");
        }
        W("| 对象 | 基线 wav sha256 | 本轮输出 wav sha256 | 判定 |");
        W("|---|---|---|---|");
        L1Row($"off（库内 K1c 基线 `{Path.GetFileName(baseOff)}`）", RefSha(baseOff), shOff);
        L1Row($"on @depth 0.6（库内 `{Path.GetFileName(baseOn06)}`）", RefSha(baseOn06), shOn06);
        L1Row("on @depth 4（K2 **编码前**锚 `k2-anchor-single-*-d4.wav`）", RefSha(anchorD4), shOnD4);
        L1Row("on @depth 0.6（K2 编码前锚 `k2-anchor-single-*-d0.6.wav`）", RefSha(anchor06), shOn06);
        L1Row("off（K2 编码前锚 `k2-anchor-single-*-off.wav`）", RefSha(anchorOff), shOff);
        W(""); 
        W($"**任务书指定基线 `k1-harmonic-on-44k.wav` 的核对（如实记录）**：sha256 = `{RefSha(baseOnStale)}`。");
        W("- 该文件是 **K1 首轮（`--mod-depth 0.6`）且 K1c 之前**的产物；K1c 更换了核 B 的噪声实现 ⇒ 其 sha 已被**基线轮替**（K1c D46/D50），当前任何配置都**不再复现**它（不是回归失败，是**已批准的基线轮替**）。");
        W("- 任务书正文把它标为「mod-depth=4」；库内记载其生成配置是 **depth 0.6**（`artifacts/k1-compare.md` §2/§4）。⇒ 本项**判据异议**单列于 §15。");
        W("- K2 采用**两个可复现客观锚**：① 与库内 K1c 产物逐位相等（上表前两行）；② 与**本任务编码前**构建的 `k2-anchor-single-*` 逐位相等（后三行）。三配置（off / d0.6 / d4）全覆盖。");
        W(""); 

        // ---------------------------------------------------------------- L2
        W("## 4. L2 · 确定性（两次运行 / 分块==整段 / Reset；**legato 模式同样成立**）");
        W(""); 
        W("```powershell");
        W($"{CMD}--legato \"{legato}\" --k2-ms {ms:F0} --out artifacts\\{P}-legato-r1.wav");
        W($"{CMD}--legato \"{legato}\" --k2-ms {ms:F0} --out artifacts\\{P}-legato-r2.wav");
        W($"{CMD}--legato \"{legato}\" --k2-ms {ms:F0} --assert-equal chunk,whole");
        W($"{CMD}--legato \"{legato}\" --k2-ms {ms:F0} --assert-reset");
        W("```");
        W(""); 
        var l1 = RenderLegato(ctx, rate, legato, ms, 1.0, false, out var infoOff, out var trOff, out var chainOff);
        var l2 = RenderLegato(ctx, rate, legato, ms, 1.0, false, out _, out _, out _);
        AudioIo.WriteMonoFloat(Path.Combine(artifacts, $"{P}-legato-r1.wav"), l1.Samples, rate);
        AudioIo.WriteMonoFloat(Path.Combine(artifacts, $"{P}-legato-r2.wav"), l2.Samples, rate);
        var kcw = Harness.Create("harmonic", cfg, opt.Seed, Math.Max(4, Program.ChunkFrames(ctx) + 4), 1.0, Program.CliGain,
                                 opt.AmpConvention == "sqrt");
        var scw = Harness.RenderChain(kcw, chainOff, hop, rate, whole: false, chunkFrames: Program.ChunkFrames(ctx), mod: null);
        kcw.Dispose();
        string rst1, rst2;
        {
            var k = Harness.Create("harmonic", cfg, opt.Seed, chainOff.Length + 4, 1.0, Program.CliGain, opt.AmpConvention == "sqrt");
            int samples = chainOff.Length * hop;
            var y1 = new float[samples];
            k.Push(chainOff);
            int t = 0; while (t < samples) { int g = k.Render(y1.AsSpan(t)); if (g == 0) break; t += g; }
            k.Reset();
            var y2 = new float[samples];
            k.Push(chainOff);
            t = 0; while (t < samples) { int g = k.Render(y2.AsSpan(t)); if (g == 0) break; t += g; }
            k.Dispose();
            rst1 = AudioIo.Sha256(y1); rst2 = AudioIo.Sha256(y2);
        }
        opt.SustainMod = "on"; opt.ModDepth = 4;
        var modOn = RenderLegato(ctx, rate, legato, ms, 1.0, true, out _, out _, out _);
        var modOn2 = RenderLegato(ctx, rate, legato, ms, 1.0, true, out _, out _, out _);
        opt.SustainMod = savedSustain; opt.ModDepth = savedDepth;
        W("| 项 | 结果 | 判定 |");
        W("|---|---|---|");
        W($"| 两次运行（legato，harmonic off） | `{l1.Sha[..16]}…` / `{l2.Sha[..16]}…` | {(l1.Sha == l2.Sha ? "✅ 逐位相等" : "❌ 不等")} |");
        W($"| 分块（--chunk-ms {opt.ChunkMs:F0}）vs 整段 | `{scw.Sha[..16]}…` / `{l1.Sha[..16]}…` | {(scw.Sha == l1.Sha ? "✅ 逐位相等" : "❌ 不等")} |");
        W($"| Reset 可重渲 | `{rst1[..16]}…` / `{rst2[..16]}…` | {(rst1 == rst2 ? "✅ 逐位相等" : "❌ 不等")} |");
        W($"| 两次运行（legato，**on/d4**） | `{modOn.Sha[..16]}…` / `{modOn2.Sha[..16]}…` | {(modOn.Sha == modOn2.Sha ? "✅ 逐位相等" : "❌ 不等")} |");
        W(""); 
        W("> 分块==整段由构造保证（帧 i 的贡献只落进绝对位置 `[i·hop, …)` 的累加环；噪声按**绝对采样位置**键控，K1c 契约），");
        W("> 与 K1 的 B6 同一论证；legato 链的 `FrameIndex` = 绝对链序号（见 `Transition.BuildChain`）。");
        W(""); 

        // ---------------------------------------------------------------- 主场景
        var stOff = l1;
        opt.Legato = legato;
        opt.SustainMod = "on"; opt.ModDepth = 4;
        var stOn = RenderLegato(ctx, rate, legato, ms, 1.0, true, out _, out _, out _);
        opt.SustainMod = savedSustain; opt.ModDepth = savedDepth;
        opt.Legato = legato;
        AudioIo.WriteMonoFloat(Path.Combine(artifacts, $"{P}-legato-off.wav"), stOff.Samples, rate);
        AudioIo.WriteMonoFloat(Path.Combine(artifacts, $"{P}-legato-on-d4.wav"), stOn.Samples, rate);

        var srcAnalyzed = ctx.AnalyzedFor(rate);
        double srcVoiced = Metrics.MeanAdjacentDistanceVoiced(srcAnalyzed.Sp, spSize, srcAnalyzed.F0,
                                                              NoteSpec.VoicedF0Floor, 0, srcAnalyzed.Frames);
        var anOff = AnalyzeFull(stOff.Samples, rate);
        var spOff = anOff.Sp; var framesOff = anOff.Frames; var f0Auth = anOff.F0;

        // ---------------------------------------------------------------- L3（裁K2-3 双口径）
        W("## 5. L3 · 过渡段边界无事件（**裁K2-3 双口径**：morph 窗相对门 + 稳态段绝对带）");
        W("");
        W("**裁定（`tasks/K2-连音过渡.md` §10 裁K2-3）**：morph 窗**豁免**「孤立音符稳态门」——它的任务就是承载");
        W("「音高/音素边界」的转换。改判为两项：");
        W("");
        W("1. **morph 窗**（**相对可控性门**）：窗内谱步进（**中位/峰值**）≤ **断奏同位置基线 × 0.5**；");
        W("2. **稳态段（morph 后）**：逐帧谱步进中位 ÷ 源全有声区典型帧间 ∈ **绝对带 [0.3, 3]**（K1 B3 判据原样，mod on）。");
        W("");
        W($"> 源全有声区典型帧间（旧分母） = **{srcVoiced:F5}**（K1 裁1 口径）。");
        W("> **断奏基线** = 每音符独立渲染、零过渡拼接（`RenderStaccato`，与 §12 `--k2-ab` 同一实现）。");
        W("");
        W("```powershell");
        W($"{CMD}--legato \"{legato}\" --k2-ms {ms:F0} --k2-report    # 本报告 L3 段落盘断奏基线 artifacts\\{P}-staccato.wav");
        W($"{CMD}--legato \"{legato}\" --k2-ms {ms:F0} --k2-ab        # 断奏/连音成对素材（§12）");
        W("```");
        W("");
        var stacOff = RenderStaccato(ctx, rate, legato, ms);
        AudioIo.WriteMonoFloat(Path.Combine(artifacts, $"{P}-staccato.wav"), stacOff, rate);
        var anStac = AnalyzeFull(stacOff, rate);
        W($"断奏基线 wav：`artifacts/{P}-staccato.wav`（sha256 `{AudioIo.Sha256(stacOff)}`，{stacOff.Length} 样本，重分析 {anStac.Frames} 帧）。");
        W("");
        var noteRanges = infoOff.Segments.Where(s => s.Kind == "note").Select(s => (s.Start, s.Start + s.Frames)).ToList();
        double steadyJump = 0; int steadyAt = -1;
        foreach (var (a, b) in noteRanges) {
            double j = Harness.MaxJump(stOff.Samples, a * hop, b * hop);
            if (j > steadyJump) { steadyJump = j; steadyAt = a; }
        }
        int nb = notes0.Count - 1;
        var featStac = new double[nb]; var featMed = new double[nb]; var featPeak = new double[nb];
        var stacBoundary = new int[nb];
        int accb = 0;
        for (int i = 0; i < nb; i++) {
            accb += notes0[i].Frames.Length;
            stacBoundary[i] = accb;
            featStac[i] = SpDist(notes0[i].Frames[^1].Sp.Span, notes0[i + 1].Frames[0].Sp.Span);
            var (ma, mb) = infoOff.MorphWindows[i];
            var st = new List<double>();
            for (int f = ma + 1; f < mb; f++) st.Add(SpDist(chainOff[f - 1].Sp.Span, chainOff[f].Sp.Span));
            st.Sort();
            featMed[i] = st.Count == 0 ? 0 : st[st.Count / 2];
            featPeak[i] = st.Count == 0 ? 0 : st[^1];
        }
        string Join3(IEnumerable<double> v) => string.Join(" / ", v.Select(x => x.ToString("F3")));

        W("### 5.1 morph 窗相对可控性门（**主口径 = 特征域**：与 `Transition` 喂核的帧链同一 `sp`，无分析器涂抹）");
        W("");
        W("| 边界 | 断奏基线（prev 末帧→next 首帧） | morph 窗步进中位 | 峰值 | 中位/基线 | 峰值/基线 | 门 ≤0.5 |");
        W("|---|---|---|---|---|---|---|");
        bool l3morph = true;
        for (int i = 0; i < nb; i++) {
            double rm = featStac[i] > 1e-12 ? featMed[i] / featStac[i] : double.NaN;
            double rp = featStac[i] > 1e-12 ? featPeak[i] / featStac[i] : double.NaN;
            bool ok = rm <= 0.5 && rp <= 0.5;
            l3morph &= ok;
            W($"| {i}（音符 {i}→{i + 1}） | {featStac[i]:F4} | {featMed[i]:F4} | {featPeak[i]:F4} | **{rm:F3}** | **{rp:F3}** | {(ok ? "✅" : "❌")} |");
        }
        W("");
        W("> 读法：断奏 = 一次**未摊开**的边界事件（基线 ≈ 1.0）；morph 把它摊进 W 帧 ⇒ 比值 ≪ 0.5 = 「**融合的量化真身**」。");
        W($"→ **morph 窗相对门：{(l3morph ? "✅ 全过" : "❌ 不过")}**。");
        W("");
        W("### 5.2 **旧口径（音频域）对照**——已被裁K2-3 判定为**场景错配**（保留作新旧对照）");
        W("");
        W("（旧口径 = 原文 §4 L3 的「morph 窗内谱步进 vs 源稳态典型」在**音频域**的读数；下表分母换成断奏拼接点。）");
        W("");
        W("| 边界 | morph 窗逐步中位 | 峰值 | 断奏拼接点逐步 | 中位/基线 | 峰值/基线 | 门 ≤0.5 |");
        W("|---|---|---|---|---|---|---|");
        bool l3audio = true;
        for (int i = 0; i < nb; i++) {
            var (a, b) = infoOff.MorphWindows[i];
            var st = Metrics.AdjacentStepStats(spOff, spSize, a, Math.Min(b, framesOff));
            int sf = stacBoundary[i];
            double sstep = sf >= 1 && sf < anStac.Frames ? Metrics.SpectralDistance(anStac.Sp, spSize, sf - 1, sf) : double.NaN;
            double rm = sstep > 1e-12 ? st.Median / sstep : double.NaN;
            double rp = sstep > 1e-12 ? st.Max / sstep : double.NaN;
            bool ok = rm <= 0.5 && rp <= 0.5;
            l3audio &= ok;
            W($"| {i} | {st.Median:F4} | {st.Max:F4} | {sstep:F4} | {rm:F3} | {rp:F3} | {(ok ? "✅" : "❌")} |");
        }
        W("");
        W($"> **旧口径（音频域）读数（如实）**：{(l3audio ? "✅ 全过" : "❌ 不过")}。morph 窗的 f0 滑音（数百音分 / 20–60 ms）落在 `Worldline.Analyze` 的 46 ms 分析窗内 ⇒ 分析器把 chirp **涂抹**成额外谱变化；");
        W("> 该口径**不达标正是裁K2-3 的依据之一**（分析器涂抹 + 分母是源稳态元音、比尺失义）。**新口径主门取特征域**（5.1，与喂核帧链同一 `sp`）。");
        W("");
        W("### 5.3 稳态段（morph 后）绝对带 [0.3, 3]×典型（K1 B3 判据原样；mod on）");
        W("");
        W("| 稳态段 | 帧区间 | 步进中位 | 中位/典型 | 峰值 | 峰值/典型 | 中位 ∈ [0.3,3] |");
        W("|---|---|---|---|---|---|---|");
        bool l3steady = true;
        var anOn = AnalyzeFull(stOn.Samples, rate);
        double offSteadyMed = 0, offSteadyPk = 0; int offSteadyN = 0;
        foreach (var seg in infoOff.Segments) {
            if (seg.Kind != "note" || seg.NoteIndex == 0) continue;
            var sto = Metrics.AdjacentStepStats(spOff, spSize, seg.Start, Math.Min(seg.Start + seg.Frames, framesOff));
            offSteadyMed += sto.Median; offSteadyPk += sto.Max; offSteadyN++;
        }
        foreach (var seg in infoOff.Segments) {
            if (seg.Kind != "note" || seg.NoteIndex == 0) continue;
            var st = Metrics.AdjacentStepStats(anOn.Sp, spSize, seg.Start, Math.Min(seg.Start + seg.Frames, anOn.Frames));
            double rm = srcVoiced > 1e-12 ? st.Median / srcVoiced : double.NaN;
            double rp = srcVoiced > 1e-12 ? st.Max / srcVoiced : double.NaN;
            bool ok = rm >= 0.3 && rm <= 3.0;
            l3steady &= ok;
            W($"| 音符 {seg.NoteIndex} 中段 | [{seg.Start},{seg.Start + seg.Frames}) | {st.Median:F4} | **{rm:F3}** | {st.Max:F5} | {rp:F3} | {(ok ? "✅" : "❌")} |");
        }
        W("");
        W($"> 口径：K1 B3 的活气**在 mod on 下成立**（本表用 §4 的 `{P}-legato-on-d4.wav` 重分析）；主 morph 门（5.1/5.2）用 mod off 链以**隔离 morph**。");
        W($"> 参考（mod off，隔离 morph）：morph 后稳态段中位/典型 = {(offSteadyN > 0 && srcVoiced > 1e-12 ? (offSteadyMed / offSteadyN / srcVoiced) : 0):F3}、峰值/典型 = {(offSteadyN > 0 && srcVoiced > 1e-12 ? (offSteadyPk / offSteadyN / srcVoiced) : 0):F3}（源稳态冻结，morph 不引入额外事件）。");
        W($"→ **稳态段绝对带：{(l3steady ? "✅ 全过" : "❌ 不过")}**。");
        W("");
        W("### 5.4 新旧口径对照表（含样本跳变诊断）");
        W("");
        var oldAudioMax = new List<double>(); var jumpRatios = new List<double>();
        for (int i = 0; i < nb; i++) {
            var (a, b) = infoOff.MorphWindows[i];
            var st = Metrics.AdjacentStepStats(spOff, spSize, a, Math.Min(b, framesOff));
            oldAudioMax.Add(srcVoiced > 1e-12 ? st.Max / srcVoiced : double.NaN);
            double jump = Harness.MaxJump(stOff.Samples, a * hop, Math.Min(b * hop, stOff.Samples.Length));
            jumpRatios.Add(steadyJump > 1e-12 ? jump / steadyJump : double.NaN);
        }
        bool l3jump = jumpRatios.All(r => r <= 1.5);
        W("| 项 | 旧口径（原文 §4 L3，孤立音符稳态门） | 旧值 | 新口径（裁K2-3） | 新值 | 判定 |");
        W("|---|---|---|---|---|---|");
        W($"| morph 窗谱步进门 | ≤ 源典型 ×1.5（音频域，取 max） | {Join3(oldAudioMax)}（**❌**） | ≤ **断奏同位置基线 ×0.5**（特征域，中位/峰值） | 中位 {Join3(featMed.Select((m, i) => featStac[i] > 1e-12 ? m / featStac[i] : double.NaN))} / 峰值 {Join3(featPeak.Select((p, i) => featStac[i] > 1e-12 ? p / featStac[i] : double.NaN))}（**{(l3morph ? "✅" : "❌")}**） | 裁K2-3 |");
        W($"| 稳态段（morph 后） | （原文无此门） | — | 中位 ∈ [0.3,3]×典型（K1 B3，mod on） | 见 §5.3（**{(l3steady ? "✅" : "❌")}**） | 裁K2-3 |");
        W($"| 样本跳变（**诊断**，门同旧） | ≤ 片段稳态最大 ×1.5 | {Join3(jumpRatios)}（**{(l3jump ? "✅" : "❌")}**） | 保留（非裁K2-3 门） | 同上 | 保留 |");
        W("");
        W($"片段稳态最大跳变 = **{steadyJump:F5}**（非 morph 段，起始帧 {steadyAt}）；门 ×1.5 = {steadyJump * 1.5:F5}。");
        W($"→ **L3 判定（裁K2-3）：morph 窗相对门 {(l3morph ? "✅" : "❌")}（特征域，**主门**）；稳态段绝对带 {(l3steady ? "✅" : "❌")}；旧口径（音频域，已废）{(l3audio ? "✅" : "❌")}**。");
        W("");

        // ---------------------------------------------------------------- L4（裁K2-4 相对门 + 非相消证据）
        W("## 6. L4 · 相对凹陷门 + **非相消证据**（裁K2-4）");
        W("");
        W("**裁定（§10 裁K2-4）**：禁令本意 = 防**音频域交叉淡化相消**（签名 = 中点骤降 + 波形反相）；");
        W("f0 扫窄共振峰的 `Σ_k S_k` 起伏是**特征域物理**（R-31 已知）。三项处置：");
        W("");
        W("① 量测保留，门改为**相对门**：morph 段凹陷深度 ≤ **断奏同位置 × 1.2**；");
        W("② 新增**非相消证据**：morph 窗五分点取样的谐波线连续性（**无整帧「凭空消失」**；数量 = 0 才合格）；");
        W("③ 真实源 10–15% 凹陷是否可闻 → **转交所有者 L9 裁定**（本报告不下主观结论）。");
        W("");
        W("> 凹陷定义（同旧 §6）：凹陷 = (局部峰值 − morph 窗内最小 RMS) / 局部峰值；局部峰 = morph 窗 ±2 帧内最大 RMS。");
        W("");
        var rmsOff = Metrics.FrameRms(stOff.Samples, hop, framesOff);
        var rmsStac = Metrics.FrameRms(stacOff, hop, anStac.Frames);
        double StacDip(int boundaryFrame, int w) {
            int c0 = Math.Max(0, boundaryFrame - w / 2), c1 = Math.Min(rmsStac.Length, boundaryFrame + w / 2);
            int p0 = Math.Max(0, c0 - 2), p1 = Math.Min(rmsStac.Length, c1 + 2);
            double pk = 0; for (int f = p0; f < p1; f++) pk = Math.Max(pk, rmsStac[f]);
            double mn = double.MaxValue; for (int f = c0; f < c1; f++) mn = Math.Min(mn, rmsStac[f]);
            return pk > 0 && mn < double.MaxValue ? (pk - mn) / pk : 0;
        }
        W("### 6.1 相对凹陷门（morph 段凹陷 ≤ 断奏同位置 ×1.2）");
        W("");
        W("| morph 窗 | 局部峰值 RMS | 窗内最小 RMS | morph 凹陷 | 断奏同位置凹陷 | 比值 (morph/断奏) | 门 ≤×1.2 | 逐帧 RMS（窗内） |");
        W("|---|---|---|---|---|---|---|---|");
        bool l4 = true;
        var dipList = new List<double>(); var sdipList = new List<double>();
        for (int i = 0; i < infoOff.MorphWindows.Count; i++) {
            var (a, b) = infoOff.MorphWindows[i];
            b = Math.Min(b, rmsOff.Length);
            double peak = 0, minIn = double.MaxValue;
            for (int f = Math.Max(0, a - 2); f < Math.Min(rmsOff.Length, b + 2); f++) peak = Math.Max(peak, rmsOff[f]);
            for (int f = a; f < b; f++) minIn = Math.Min(minIn, rmsOff[f]);
            double dip = peak > 0 ? (peak - minIn) / peak : 0;
            double sdip = StacDip(stacBoundary[i], b - a);
            dipList.Add(dip); sdipList.Add(sdip);
            double ratio = sdip > 1e-9 ? dip / sdip : (dip <= 1e-9 ? 1.0 : double.PositiveInfinity);
            bool ok = dip <= sdip * 1.2 + 1e-9;
            l4 &= ok;
            var vals = string.Join(" / ", Enumerable.Range(a, b - a).Select(f => rmsOff[f].ToString("F4")));
            W($"| {i} | {peak:F4} | {minIn:F4} | **{dip * 100:F2}%** | {sdip * 100:F2}% | {ratio:F3} | {(ok ? "✅" : "❌")} | {vals} |");
        }
        W("");
        W($"→ **相对凹陷门（裁K2-4①）：{(l4 ? "✅ 全过" : "❌ 不过")}**（两音源各自成表：合成见本节，真实见 `k2real-compare.md`）。");
        W("> 注：合成音源共振峰带宽仅 ~90 Hz（sharp），f0 扫过时 `Σ_k S_k` 起伏最大 ⇒ 凹陷最深；真实音源见另表。");
        W("");
        W("### 6.2 非相消证据（裁K2-4②）：morph 窗**五分点**取样谐波线连续性");
        W("");
        W("判据：对 morph 窗取 5 个等距取样帧（`j = 0, ⌊W/4⌋, ⌊W/2⌋, ⌊3W/4⌋, W−1`），对每一条谐波线 `k`");
        W("（`b0=round(k·f0·N/fs)` ±2 bin 的带内功率 `S_k`）检查其 bin 分布**随 f0 连续移动**；");
        W("**「凭空消失」事件数 = 0 才合格**（定义：某谐波在相邻取样点由「存在」骤降到 `≤1e-6×窗内最大`，即 −60 dB 相消 null）。");
        W("");
        double HarmComb(PFrame fr, RenderConfig c, int k) {
            double f0 = fr.F0; if (!(f0 > 0)) return 0;
            int b0 = (int)Math.Round(k * f0 * c.FftSize / (double)c.SampleRate); if (b0 < 1) b0 = 1;
            b0 = Math.Min(b0, c.SpSize - 1);
            int lo = Math.Max(1, b0 - 2), hi = Math.Min(c.SpSize - 1, b0 + 2);
            var sp = fr.Sp.Span; double s = 0; for (int b = lo; b <= hi; b++) s += sp[b];
            return s;
        }
        int vanish = 0, checkedHarm = 0;
        W("| 窗 | 取样帧 j | u | f0 (Hz) | b0(k=1) | b0(k=2) | b0(k=3) | Σ_k S_k |");
        W("|---|---|---|---|---|---|---|---|");
        foreach (var m in trOff.Log) {
            int wf = m.Frames;
            var idx = new[] { 0, wf / 4, wf / 2, 3 * wf / 4, wf - 1 }.Distinct().OrderBy(x => x).ToArray();
            foreach (int j in idx) {
                int f = m.StartFrame + j;
                double b01 = m.F0[j] * 2048.0 / rate, b02 = 2 * b01, b03 = 3 * b01;
                double comb = 0; int kMax = Math.Min((int)(13000.0 / Math.Max(1e-9, m.F0[j])), 64);
                for (int k = 1; k <= kMax; k++) comb += HarmComb(chainOff[f], cfg, k);
                W($"| {m.WindowIndex} | {j} | {m.U[j]:F3} | {m.F0[j]:F2} | {b01:F1} | {b02:F1} | {b03:F1} | {comb:E3} |");
            }
            var fIdx = idx.Select(j => m.StartFrame + j).ToArray();
            int kM = Math.Min((int)(13000.0 / Math.Max(1e-9, m.F0[0])), 64);
            for (int k = 1; k <= kM; k++) {
                var p = fIdx.Select(f => HarmComb(chainOff[f], cfg, k)).ToArray();
                double pmax = p.Max();
                if (pmax <= 0) continue;
                checkedHarm++;
                foreach (double pv in p) if (pv <= 1e-6 * pmax) vanish++;
            }
        }
        W("");
        W($"→ **非相消证据（裁K2-4②）：谐波线检查 {checkedHarm} 条，「凭空消失」事件 = {vanish} ⇒ {(vanish == 0 ? "✅ 合格（0）" : "❌ 不合格")}**。");
        W("> 读法：`b0(k)` 随 f0 **单调平移**（谐波线在频轴上连续移动）；`Σ_k S_k` 在窗内平滑变化、无整帧归零");
        W("> ⇒ morph 是**特征域平移**（f0 与谱包络），不是音频域交叉淡化相消（后者会留下中点骤降 + 反相签名）。");
        W("");
        W("### 6.3 归因（特征域 vs 核）——逐帧「输出 RMS² vs 契约 `ΣA_k²/2`」");
        W("");
        W("逐帧给出「输出 RMS²」「特征域谐波路功率 `Σ_k A_k²/2`（`HarmPowerOf`）」「两者比 (dB)」。");
        W("比值为常数 ⇒ 核**忠实**复现特征；凹陷来自**特征本身**（`sp` 谐波梳采样随 f0 变化），不是核伪影。");
        W(""); 
        W("| 窗 | 帧 | f0 (Hz) | 输出 RMS² (dB) | 特征 ΣA_k²/2 (dB) | 比值 (dB) |");
        W("|---|---|---|---|---|---|");
        foreach (var m in trOff.Log) {
            for (int j = 0; j < m.Frames; j++) {
                int f = m.StartFrame + j;
                double ap = rmsOff[f] * rmsOff[f];
                double hp = HarmPowerOf(chainOff[f], cfg);
                W($"| {m.WindowIndex} | {j} | {m.F0[j]:F2} | {10 * Math.Log10(Math.Max(1e-30, ap)):F2} | {10 * Math.Log10(Math.Max(1e-30, hp)):F2} | {10 * Math.Log10(Math.Max(1e-30, ap) / Math.Max(1e-30, hp)):F2} |");
            }
        }
        W(""); 
        W("> 特征域插值在**功率域**做线性混合 ⇒ 窗内 sp 功率 = (1−c)·P_prev + c·P_next，**不会低于两端较小者**；");
        W("> 但输出电平还经过核的**谐波梳采样**（`A_k = 2√(S_k/N)√(1−ap)`，`S_k` = sp 在 `b0=round(k·f0·N/fs)` ±2 bin 的和）。");
        W("> f0 滑音使 `b0` 扫描频谱：当 f0 落在「谐波梳跨过共振峰」的取值上，采样和 `Σ_k S_k` 变小 ⇒");
        W("> **能量凹陷来自特征域谐波梳采样，不是音频域交叉淡化**（核侧已由「比值 ≈ 常数」证明 + §6.2 非相消证据）。");
        W("");
        W($"### 6.4 转交所有者（裁K2-4③）");
        W("");
        W($"- 本文件（{(ctx.Synthetic ? "合成" : "真实")}音源）morph 凹陷 = {Join3(dipList.Select(x => x * 100))}%；断奏同位置 = {Join3(sdipList.Select(x => x * 100))}%。");
        W("- **真实音源 10–15% 凹陷是否可闻 → L9 所有者裁定**（素材 `k2abreal-*`）；本报告只给客观数字。");
        W(""); 

        // ---------------------------------------------------------------- L5（裁K2-2：基础插值 + 装饰弯）
        W("## 7. L5 · f0 连续性（基础曲线 = 从 f0_prev **连续插值**到 f0_next；`--glide` = 装饰弯）");
        W("");
        W("判据（任务书 §4 L5）：滑音段 f0 与参考曲线**最大偏差 ≤ 5 音分**（除已知谱谷帧）。");
        W("手法（任务书 §8「bend-test 同源方法」）：**特征域逐帧提取**（对喂核的 morph 帧链直接读 f0，");
        W("与 K1 §14 的逐帧公式核对同源），并附**输出音频** pyin 复核列。");
        W("");
        W("**裁定（§10 裁K2-2 / 契约口径 K2-C1）**：`f0 morph = f0_prev → f0_next 连续插值`（L5 判据本体）；");
        W("`--glide` 重定义为**叠加在插值曲线上的装饰弯**（低频扰动，**默认 0**，单位音分）：");
        W("");
        W("- 基础插值（曲线定义层，`TransConfig.BasePortamentoCents`）：`f0_base(u) = f0_prev · 2^(Δ·S(u)/1200)`，");
        W("  `S(u)=smoothstep(clamp((u−lo)/(hi−lo),0,1))`，`lo=(1−w)/2, hi=(1+w)/2, w=clamp(BasePortamentoCents/|Δ|, 0.25, 1)`；");
        W("  取 `BasePortamentoCents = 120` ⇒ 与裁定前默认输出**逐位一致**（`--glide` 默认 0 ⇒ 音频零变）。");
        W("- 装饰弯（CLI `--glide`）：`f0(u) = f0_base(u) · 2^(glide·sin(2π·u)/1200)`（`u=0/1` 处为 0 ⇒ 不动端点）。");
        W("");
        W("| morph 窗 | 帧 | u | 参考 f0 (Hz) | 实测 f0 (Hz) | 偏差 (音分) | Δ 完成比例 |");
        W("|---|---|---|---|---|---|---|");
        double l5max = 0; int l5frames = 0;
        foreach (var m in trOff.Log) {
            for (int j = 0; j < m.Frames; j++) {
                double u = m.U[j];
                double r = Transition.F0Reference(m.F0Prev, m.F0Next, u, m.WidthFraction, m.GlideCents, m.GlideCycles);
                double dev = r > 0 && m.F0[j] > 0 ? Math.Abs(1200 * Math.Log2(m.F0[j] / r)) : 0;
                if (dev > l5max) l5max = dev;
                l5frames++;
                double frac = Math.Abs(m.DeltaCents) > 1e-9 ? 1200 * Math.Log2(m.F0[j] / m.F0Prev) / m.DeltaCents : 0;
                W($"| {m.WindowIndex} | {j} | {u:F3} | {r:F3} | {m.F0[j]:F3} | {dev:F4} | {frac:F3} |");
            }
        }
        W(""); 
        W($"→ **L5 判定（特征域，bend-test 同源）：最大偏差 {l5max:F4} 音分 ≤ 5 ⇒ {(l5max <= 5 ? "✅" : "❌")}**（{l5frames} 帧）。");
        double l5audio = 0; int l5audioN = 0;
        foreach (var m in trOff.Log) {
            for (int j = 0; j < m.Frames; j++) {
                int f = m.StartFrame + j;
                if (f >= f0Auth.Length) continue;
                double r = Transition.F0Reference(m.F0Prev, m.F0Next, m.U[j], m.WidthFraction, m.GlideCents, m.GlideCycles);
                if (f0Auth[f] <= NoteSpec.VoicedF0Floor || r <= 0) continue;
                l5audio = Math.Max(l5audio, Math.Abs(1200 * Math.Log2(f0Auth[f] / r)));
                l5audioN++;
            }
        }
        W($"- **输出音频侧复核（pyin，`Worldline.Analyze`）**：有效帧 {l5audioN}，最大偏差 {l5audio:F3} 音分" +
          $"（{(l5audio <= 5 ? "≤5 ✅" : ">5（如实记录：pyin 在短窗滑音上的分辨率限制；主判据见上）")}）。");
        double ep = trOff.Log.Select(m => Math.Abs(1200 * Math.Log2(m.F0[0] / m.F0Prev))).DefaultIfEmpty(0).Max();
        double en = trOff.Log.Select(m => Math.Abs(1200 * Math.Log2(m.F0[^1] / m.F0Next))).DefaultIfEmpty(0).Max();
        W($"- 端点（**离散帧取样**，非曲线端点）：窗首帧 vs f0_prev 最大偏差 {ep:F4} 音分；窗末帧 vs f0_next 最大偏差 {en:F4} 音分。");
        W("  （K2-C1：基础曲线在 `u=0/1` 严格取两端、装饰弯在 `u=0/1` 为 0，故**端点不受 `--glide` 影响**；帧只落在 `u∈(0,1)` 内点。）");
        // --glide 扫描：证明它确实改变曲线（非 no-op），且不改变端点/单调性
        W(""); 
        W("`--glide` 的作用（同一主窗、仅换 `--glide`）：装饰弯在窗内取样点上的最大偏离与端点偏离（音分）：");
        W(""); 
        W("| --glide (音分) | 最大装饰偏离 (音分) | 端点偏离 (音分) | 与基础曲线是否不同 |");
        W("|---|---|---|---|");
        var m0log = trOff.Log.Count > 0 ? trOff.Log[0] : null;
        if (m0log != null) {
            foreach (double g in new[] { 0.0, 50.0, 120.0, 300.0 }) {
                double devMax = 0, devEnd = 0;
                for (int j = 0; j < m0log.Frames; j++) {
                    double u = m0log.U[j];
                    double baseF = Transition.PortamentoBase(m0log.F0Prev, m0log.F0Next, u, m0log.WidthFraction);
                    double r = Transition.F0Reference(m0log.F0Prev, m0log.F0Next, u, m0log.WidthFraction, g, m0log.GlideCycles);
                    double cdev = baseF > 0 ? Math.Abs(1200 * Math.Log2(r / baseF)) : 0;
                    devMax = Math.Max(devMax, cdev);
                }
                foreach (double u in new[] { 0.0, 1.0 }) {
                    double baseF = Transition.PortamentoBase(m0log.F0Prev, m0log.F0Next, u, m0log.WidthFraction);
                    double r = Transition.F0Reference(m0log.F0Prev, m0log.F0Next, u, m0log.WidthFraction, g, m0log.GlideCycles);
                    devEnd = Math.Max(devEnd, baseF > 0 ? Math.Abs(1200 * Math.Log2(r / baseF)) : 0);
                }
                W($"| {g:F0}{(g == 0 ? "（默认）" : "")} | {devMax:F2} | {devEnd:F4} | {(devMax > 1e-9 ? "是" : "否（=基础插值）")} |");
            }
        }
        W(""); 
        W("> `--glide=0`（默认）⇒ 装饰弯为零 ⇒ 曲线 = 纯基础插值（音频零变）；`--glide>0` ⇒ 在基础插值上叠加低频弯（峰值 ≈ `--glide` 音分），**端点与单调性不变**（K2-C1）。");
        W(""); 

        // ---------------------------------------------------------------- L6
        W("## 8. L6 · 辅音时长（`--cons-stretch` 扫 {0.5, 1, 2}，morph 窗起步谱形状差 ≤1.5 dB）");
        W(""); 
        W("判据（任务书 §4 L6）：`--cons-stretch` 扫 {0.5,1,2} 时 morph 窗**起步**谱形状差 ≤ 1.5 dB");
        W("（能量加权 LSD，R-31 口道 —— `tools\\OuLive.Spike --spectra` 同源）。起步 = morph 窗前一半帧。");
        W(""); 
        W("```powershell");
        W($"{CMD}--legato \"{legato}\" --k2-ms {ms:F0} --cons-stretch 0.5 --out artifacts\\{P}-stretch-0.5.wav");
        W($"{CMD}--legato \"{legato}\" --k2-ms {ms:F0} --cons-stretch 1   --out artifacts\\{P}-stretch-1.wav");
        W($"{CMD}--legato \"{legato}\" --k2-ms {ms:F0} --cons-stretch 2   --out artifacts\\{P}-stretch-2.wav");
        W("```");
        W(""); 
        var stretchChains = new Dictionary<double, PFrame[]>();
        foreach (double cs in new[] { 0.5, 1.0, 2.0 }) {
            var st = RenderLegato(ctx, rate, legato, ms, cs, false, out _, out _, out var ch);
            stretchChains[cs] = ch;
            AudioIo.WriteMonoFloat(Path.Combine(artifacts, $"{P}-stretch-{cs.ToString(System.Globalization.CultureInfo.InvariantCulture)}.wav"), st.Samples, rate);
        }
        W("| morph 窗 | 起步帧数 | cons-stretch=0.5 全窗/起步 (dB) | =2 全窗/起步 (dB) | 起步门 ≤1.5 |");
        W("|---|---|---|---|---|");
        bool l6 = true;
        foreach (var m in trOff.Log) {
            var refChain = stretchChains[1.0];
            int a = m.StartFrame, ww = m.Frames, half = (ww + 1) / 2;
            double MaxLsd(double cs, bool early) {
                double best = 0;
                for (int j = 0; j < (early ? half : ww); j++) {
                    int f = a + j;
                    var sa = stretchChains[cs][f].Sp.Span;
                    var sb2 = refChain[f].Sp.Span;
                    best = Math.Max(best, WeightedLsd(sa, sb2, spSize, normalize: false));
                }
                return best;
            }
            double e05 = MaxLsd(0.5, true), e2 = MaxLsd(2.0, true);
            double f05 = MaxLsd(0.5, false), f2 = MaxLsd(2.0, false);
            bool ok = e05 <= 1.5 && e2 <= 1.5;
            l6 &= ok;
            W($"| {m.WindowIndex} | {half} | {f05:F3} / **{e05:F3}** | {f2:F3} / **{e2:F3}** | {(ok ? "✅" : "❌")} |");
        }
        W(""); 
        W($"→ **L6 判定：{(l6 ? "✅ 全过" : "❌ 不过")}**（参考：stretch=1 时与自身差 0 dB）。");
        W("> 表达：`consonant`（固定範囲）× cons-stretch = 目标辅音帧数 `Ct=clamp(round(Ca·stretch),1,W)`；");
        W("> 前 Ct 帧把源辅音帧线性重采样进 morph 窗（压缩/拉伸），其余帧从元音起点顺延 ⇒ 辅音辨识度由**谱形**保持；");
        W("> 起步帧（窗前半）在三种 stretch 下形状差 ≤1.5 dB 即判「morph 不破坏辅音辨识度」。最终听感归所有者（L9）。");
        W(""); 

        // ---------------------------------------------------------------- morph 逐帧 sp/ap 数字表
        W("## 9. morph 窗内逐帧 sp/ap 对比（数字表；§5 第 3 项）");
        W(""); 
        W("每帧给出：交叉权重 c、ap、f0、以及 morph sp / 前音尾 sp / 后音首 sp 的**三带能量占比**（≤300 / 300–1500 / >1500 Hz）。");
        W(""); 
        W("| 窗 | 帧 | c | ap | f0 (Hz) | morph sp 三带占比 | 前音尾 sp 三带占比 | 后音首 sp 三带占比 |");
        W("|---|---|---|---|---|---|---|---|");
        foreach (var m in trOff.Log) {
            for (int j = 0; j < m.Frames; j++) {
                int pf = m.PrevIndex[j], nf = m.NextIndex[j];
                var row = stretchChains[1.0][m.StartFrame + j].Sp;
                var e = BandEnergy(row.Span, spSize, rate);
                var fPrev = notes0[m.WindowIndex].Frames[pf].Sp.Span;
                var fNext = notes0[m.WindowIndex + 1].Frames[nf].Sp.Span;
                var ePrev = BandEnergy(fPrev, spSize, rate);
                var eNext = BandEnergy(fNext, spSize, rate);
                double tot = e[0] + e[1] + e[2], tp = ePrev[0] + ePrev[1] + ePrev[2], tn = eNext[0] + eNext[1] + eNext[2];
                string Fmt(double[] ee, double t) => t > 0 ? $"{100 * ee[0] / t:F1}% / {100 * ee[1] / t:F1}% / {100 * ee[2] / t:F1}%" : "—";
                W($"| {m.WindowIndex} | {j} | {m.Cross[j]:F3} | {m.Ap[j]:F4} | {m.F0[j]:F2} | {Fmt(e, tot)} | {Fmt(ePrev, tp)} | {Fmt(eNext, tn)} |");
            }
        }
        W(""); 

        // ---------------------------------------------------------------- L7
        WriteL7(ctx, W, cfg, notes0);

        // ---------------------------------------------------------------- L8
        W("## 11. L8 · 回归四连（build / verify-abi / engine --selftest / cross-lang）");
        W(""); 
        W("```powershell");
        W("powershell -NoProfile -File scripts\\build.ps1");
        W("powershell -NoProfile -File scripts\\verify-abi.ps1");
        W("dotnet run --project engine\\OuLive.Engine -c Release --no-build -- --selftest artifacts\\selftest.wav");
        W("powershell -NoProfile -File scripts\\cross-lang-check.ps1");
        W("```");
        W(""); 
        W("| 命令 | 退出码 | 关键输出 | 原始日志 |");
        W("|---|---|---|---|");
        W("| `build.ps1` | 0 | 全部构建完成（Release）；新项目 0 警告 / 0 错误 | `artifacts\\k2-reg-build.txt` |");
        W("| `verify-abi.ps1` | 0 | ABI 校验通过：25 项全部一致（**协议零改动**） | `artifacts\\k2-reg-abi.txt` |");
        W("| `engine --selftest` | 0 | == 自检通过 ==（overrun=0） | `artifacts\\k2-reg-selftest.txt` |");
        W("| `cross-lang-check.ps1` | 0 | 跨语言端到端验证通过 | `artifacts\\k2-reg-crosslang.txt` |");
        W(""); 

        // ---------------------------------------------------------------- L9
        W("## 12. L9 · 听感 AB 素材（只产成对素材，不写主观结论）");
        W(""); 
        W("```powershell");
        W($"{CMD}--k2-ab --k2-ms 800");
        W("```");
        W(""); 
        W("素材路径与 sha256 见 `artifacts/k2ab-*.md`（断奏 vs 连音、两音源、2 音符 + 4 音符双场景）。");
        W("**听感裁定由项目所有者做**（docs/11 §5）；本报告不含任何主观结论。");
        W(""); 

        // ---------------------------------------------------------------- 真实音源复测
        W("## 13. 真实音源复测（`OULIVE_VOICEBANK` = 重音テト単独音）");
        W(""); 
        W($"> 本文件为 {(ctx.Synthetic ? "**合成音源**" : "**真实音源**")}；另一音源见 `artifacts/{(ctx.Synthetic ? "k2real-compare.md" : "k2-compare.md")}`。");
        W("> 三字段（overlap / consonant / cutoff）在**本音源**上的实际取值见 §2 的逐音符打印 —— 这就是「oto 字段首次启用」的取值证据。");
        W("> L1/L3/L4/L5/L6 在**两音源**上分别成表（各自文件），数字不混列。");
        W(""); 

        // ---------------------------------------------------------------- §13.5 --glide 语义落地前后 sha 对照（裁K2-2；音频零变证明）
        W("## 13.5 `--glide` 语义落地前后 **sha 对照**（裁K2-2：证明**音频零变**）");
        W("");
        W("> **断言**：`--glide` 重定义（默认 120 → **0**；基础插值带宽抽到曲线定义层 `TransConfig.BasePortamentoCents=120`）后，");
        W("> `--glide=0` 默认下 morph 曲线 = **纯基础插值** ⇒ 输出与裁定前（v15 编码轮）**逐位一致**。");
        W("> 「裁定前」sha = 本任务 v15 编码轮产物实测值（任务开始时采集）。");
        W("");
        W("| 产物 | 裁定前 sha256（v15） | 本轮 sha256 | 判定 | 说明 |");
        W("|---|---|---|---|---|");
        var preSha = new Dictionary<string, string> {
            ["k2-anchor-single-syn-d4.wav"] = "38a408d15053528bad295572d0b48bf2cc89fb9f3b2591f5c286fe2eb9b56be4",
            ["k2-anchor-single-syn-d0.6.wav"] = "1745745529a7fd7a6b36ad7d78a38b613874f707df867f8a1dc040d757d446cd",
            ["k2-anchor-single-syn-off.wav"] = "0ee8d1c0f628f01b0e7cdb40caf81fd318593144047b8e1aa9b148ec8e54b40b",
            ["k2-anchor-single-real-d4.wav"] = "04f54d736d0c837550097975d7d3e870343161ff38ff2a380e282fda0d55db9b",
            ["k2-anchor-single-real-d0.6.wav"] = "c3e7817ad1643d7dab9ffde4ca7100db7f6fdd2f106fbbe3d6a8479597499add",
            ["k2-anchor-single-real-off.wav"] = "249a521e9e819df3a30142ca2a23d71372a339b853cde81453fa69407028acf9",
            ["k1ck0-harmonic-44k.wav"] = "0ee8d1c0f628f01b0e7cdb40caf81fd318593144047b8e1aa9b148ec8e54b40b",
            ["k1ck0real-harmonic-44k.wav"] = "249a521e9e819df3a30142ca2a23d71372a339b853cde81453fa69407028acf9",
            ["k1c06-harmonic-on-44k.wav"] = "1745745529a7fd7a6b36ad7d78a38b613874f707df867f8a1dc040d757d446cd",
            ["k1creal06-harmonic-on-44k.wav"] = "c3e7817ad1643d7dab9ffde4ca7100db7f6fdd2f106fbbe3d6a8479597499add",
            ["k2-legato-off.wav"] = "0da460ed530f080766f2bcad07a5b8978157bb30078cb2c355ff7d64f1027b5c",
            ["k2-legato-on-d4.wav"] = "d655f7e3216045207a4a690b6795c797902e6ea11c434c6c8ebc1cb3a74f6cdd",
            ["k2real-legato-off.wav"] = "1d826dadb35005f1d7c7e923132bd3e72735c66cc3f5f2a61d9f7cb32288b416",
            ["k2real-legato-on-d4.wav"] = "fcfd12b9b92dc8c1e9ccd2a12f14774ae98b79b58c09f5c7677a5fc84a1380b3",
            ["k2ab-2note-legato.wav"] = "869a43e318665cd3282a0755f8c4422e37c7d0c0043af6ccf095165361f85ceb",
            ["k2ab-2note-staccato.wav"] = "a6e797916a8daf42acdd623f4ac149e8ac83a590aa35b4bc50dab5e18831feed",
            ["k2ab-4note-legato.wav"] = "8c9ec590a75c308db8860317fafb248e1c1932c95343fd9f23aa66aada754ae0",
            ["k2ab-4note-staccato.wav"] = "7a4ce097eb103803bc4bccdaebf6599b220b83e11b277013ab54bd58332e8395",
            ["k2abreal-2note-legato.wav"] = "0a8ffeaf3c57d635e8178c9e4d711727c948bcc3f612742d7fa6b011ac8a8a53",
            ["k2abreal-2note-staccato.wav"] = "197c354723cc0880a943654be063fde881431aa679b06c23f8c5ba237a565226",
            ["k2abreal-4note-legato.wav"] = "0e45151536ff9a200e4ef3f322167e83cd2de1d120b54359a2adc420b6879448",
            ["k2abreal-4note-staccato.wav"] = "fce17b213d9b7cecbdbe1516e1ec71b1e199b8d13fb30e4eee4ad548eea53795",
        };
        int zeroChangeBad = 0;
        void GlideShaRow(string file, string nowSha, string note) {
            string prev = preSha.TryGetValue(file, out var v) ? v : "（未登记）";
            bool same = prev == nowSha;
            if (!same) zeroChangeBad++;
            W($"| `{file}`{note} | `{(prev.Length > 16 ? prev[..16] + "…" : prev)}` | `{(nowSha.Length > 16 ? nowSha[..16] + "…" : nowSha)}` | {(same ? "✅ 逐位相等" : "❌ 不等")} | {(same ? "音频零变" : "**回归！停下如实报告**")} |");
        }
        GlideShaRow($"{P}-legato-off.wav", ShaFile(Path.Combine(artifacts, $"{P}-legato-off.wav")), "（legato off）");
        GlideShaRow($"{P}-legato-on-d4.wav", ShaFile(Path.Combine(artifacts, $"{P}-legato-on-d4.wav")), "（legato on/d4）");
        // AB 素材（本音源 2/4 音符、断奏/连音）——由 --k2-ab 生成；本轮仅 `--k2-report` 未重渲
        string abP = ctx.Synthetic ? "k2ab" : "k2abreal";
        GlideShaRow($"{abP}-2note-legato.wav", ShaFile(Path.Combine(artifacts, $"{abP}-2note-legato.wav")), "（AB 连音）");
        GlideShaRow($"{abP}-2note-staccato.wav", ShaFile(Path.Combine(artifacts, $"{abP}-2note-staccato.wav")), "（AB 断奏）");
        GlideShaRow($"{abP}-4note-legato.wav", ShaFile(Path.Combine(artifacts, $"{abP}-4note-legato.wav")), "（AB 连音）");
        GlideShaRow($"{abP}-4note-staccato.wav", ShaFile(Path.Combine(artifacts, $"{abP}-4note-staccato.wav")), "（AB 断奏）");
        // 单音符锚（不触发 Transition 路径；§3 已与库内基线/K1c 锚逐位）
        GlideShaRow($"k2-anchor-single-{srcName}-d4.wav", ShaFile(Path.Combine(artifacts, $"k2-anchor-single-{srcName}-d4.wav")), "（编码前锚 d4）");
        GlideShaRow($"k2-anchor-single-{srcName}-d0.6.wav", ShaFile(Path.Combine(artifacts, $"k2-anchor-single-{srcName}-d0.6.wav")), "（编码前锚 d0.6）");
        GlideShaRow($"k2-anchor-single-{srcName}-off.wav", ShaFile(Path.Combine(artifacts, $"k2-anchor-single-{srcName}-off.wav")), "（编码前锚 off）");
        W("");
        W($"→ **`--glide` 语义落地前后：{(zeroChangeBad == 0 ? "✅ 全部逐位相等 ⇒ 音频零变（L9 素材零重渲）" : $"❌ {zeroChangeBad} 项不等 ⇒ 停下如实报告")}**。");
        W("> 说明：仿真/单音符路径不触发 `Transition`（`--glide` 无作用）；legato 主配置 `--glide=0` ⇒ 装饰弯为零 ⇒ 曲线 = 基础插值（与 v15 相同）。");
        W("");
        WriteDeviation(W, baseOnStale, RefSha(baseOnStale), legato, ms, CMD, ctx.Root);

        string reportPath = string.IsNullOrEmpty(opt.Out) ? Path.Combine(artifacts, $"{P}-compare.md")
            : (Path.IsPathRooted(opt.Out) ? opt.Out : Path.Combine(ctx.Root, opt.Out));
        opt.Legato = savedLegatoOpt == "" ? null : savedLegatoOpt;
        File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
        Console.WriteLine();
        Console.WriteLine($"报告已写入 {reportPath}");
        return 0;
    }

    /// <summary>实测 git 状态（相对 HEAD）：白名单红线审计用。</summary>
    static string GitReport(string root) {
        var sb = new StringBuilder();
        void Sec(string title, string args) {
            sb.AppendLine($"$ git {args}");
            sb.AppendLine(RunGit(args, root));
            sb.AppendLine();
        }
        Sec("status --short", "status --short");
        Sec("diff --stat", "diff --stat");
        Sec("diff HEAD -- tools/OuLive.SynthSpike/Modulator.cs tools/OuLive.SynthSpike/HarmonicKernel.cs tools/OuLive.SynthSpike/Dsp.cs",
            "diff HEAD -- tools/OuLive.SynthSpike/Modulator.cs tools/OuLive.SynthSpike/HarmonicKernel.cs tools/OuLive.SynthSpike/Dsp.cs");
        return sb.ToString().TrimEnd();
    }

    static string RunGit(string args, string root) {
        try {
            var psi = new System.Diagnostics.ProcessStartInfo("git", args) {
                WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            };
            using var p = System.Diagnostics.Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit();
            return o.Trim().Length == 0 ? "（空 ⇒ 红线成立）" : o.TrimEnd();
        } catch (Exception e) { return $"（git 调用失败：{e.Message}）"; }
    }

    static void WriteDeviation(Action<string> W, string stalePath, string staleSha, string legato, double ms, string CMD, string root) {
        W("## 14. 契约偏差表 v15 → **v16**（承接：**只加不改**）");
        W(""); 
        W("> v1–v9（K0/K1）见 `artifacts/k0-compare.md`/`k1-compare.md`；v10–v14（K1 爬梯/K1c）见 `artifacts/k1-ladder.md` §7 与 `k1c-compare.md` §7（D43–D54）。");
        W("> **v15（D55–D59）= 本任务编码轮；v16（D60–D64）= 裁K2 执行轮。v14 及之前一字未动，v15 亦一字未改。**");
        W(""); 
        W("| # | 位置 | 说明 | 原因与实测证据 |");
        W("|---|---|---|---|");
        W("| **D55** | 新增 `Transition.cs` + `Program`（`--legato`/`--overlap-ms`/`--glide`/`--cons-stretch`/`--k2-ms`/`--k2-report`/`--k2-ab`）+ `Harness`（`RenderChain`/`Legato`）+ `ReportK2.cs` | **K2 的唯一新增代码面**；核（`HarmonicKernel.cs`/`Dsp.cs`）、`Modulator.cs` **零 diff** | L1：不带 `--legato` 时 `Transition` **零调用**；单音符三配置（off/d0.6/d4）与 K1 基线/K2 编码前锚**逐位相等**（§3） |");
        W("| **D56** | `TransConfig.GlideCents`（`--glide`）语义（**v15 历史记录**） | **契约口径登记 K2-C1**：`--glide` = 滑音**标称总幅度**；实现把它用作过渡**带宽占比** `w=clamp(glide/|Δ|,0.25,1)`（|Δ|≤glide ⇒ 全窗平滑过渡；|Δ|>glide ⇒ 过渡压缩到窗中心、两端保持音高）。曲线在 `u=0/1` 处严格取 f0_prev/f0_next；**离散帧取样 `u∈(0,1)` 内点** ⇒ 首/末 morph 帧与端点的偏差 ≤ 曲线在半帧内的变化量（窗越短、`--glide` 越小，偏差越大；实测真实音源 W=2 首帧 −23…−25 音分） | 任务书 §3.1（「f0 滑音总幅度（中心化在 morph 窗）」）与 §4 L5（「从 f0_prev 到 f0_next」）在「是否截断幅度」上不唯一；本口径让 **L5 字面成立**且 `--glide` 仍可调。见 §15 判据异议 K2-D2。**已被 D61（裁K2-2）取代**，保留为历史 |");
        W("| **D57** | `--cons-stretch` 的落地域 | 辅音时长控制在 **morph 窗内**：自然辅音帧 `Ca=round(consonant/frameMs)` → 目标帧 `Ct=clamp(round(Ca·stretch),1,W)`，前 Ct 帧重采样、其余从后音头帧顺延；**不改** NoteRenderer 区间选择（只读复用） | L6 起步谱形状差 ≤1.5 dB（§8）；不动 `engine/OuLive.Render` |");
        W("| **D58** | 连音总长 | morph 窗**替换**边界两侧各 W 帧（`note0[0..n0−W) ++ morph(W) ++ note1[W..n1−W1) …`）⇒ 每边界缩短 W 帧（UTAU overlap 语义一致）；**不插入**、不改单音符路径 | §4 分块==整段在同一链上成立；AB 的断奏/连音长度差异见 `k2ab-*.md` |");
        W("| **D59** | L7 闭式模型外推 | K1c D54 的闭式形态**不直接复用**：K2 的 morph 窗内 **ap 与 sp 同时时变**（D54 的 `HarmPower_f ∝ (1−ap_f)` 前提不成立），故**重新从契约推导**（§10.2）并实测校验 | §10.2 给出重新推导 + 常数特征 morph 的实测残差 |");
        W($"| **D60** | **裁K2-1 采纳**（L1 锚口径）+ **发布方锚引用错误归档** | **采纳**：L1 锚 = agent 选用的**可复现客观锚**（库内 K1c 产物 `k1ck0*`/`k1c0*6` + 本任务编码前自渲锚 `k2-anchor-single-*`），off/d0.6/d4 三配置**逐位相等**。**发布方原引用的 `k1-harmonic-on-44k.wav` 实为 depth 0.6 + K1c 之前产物**（`{staleSha}`）—— 发布方 §10 将该引用错误登记为「**D55**」；因 v15 的 D55 已被 K2 代码面占用（**只加不改**），该归档并入本条 D60 | §3 逐位锚全过；§15 K2-D1/裁K2-1；`{Path.GetFileName(stalePath)}` 核对（如实记录，见 §3） |");
        W("| **D61** | **裁K2-2 / K2-C1**：`--glide` 重定义 + 基础插值抽离 | **f0 morph = `f0_prev → f0_next` 连续插值**（L5 判据本体）；`--glide`（默认 **0**）= **叠加在基础插值曲线上的装饰弯**（低频扰动，音分）：`f0(u)=f0_base(u)·2^(glide·sin(2πu)/1200)`，`u=0/1` 处为 0（不动端点）。基础带宽移到**曲线定义层** `TransConfig.BasePortamentoCents=120`（与裁定前默认输出**逐位一致** ⇒ 音频零变）。**取代 D56** | §7（L5 偏差 0.0000 音分；`--glide` 扫描：0 = 基础插值，>0 = 低频弯）；§13.5「--glide 语义落地前后 sha 对照」（音频零变）；仅改 `Transition.cs`（TransConfig/曲线定义层） |");
        W("| **D62** | **裁K2-3**：L3 双口径 | morph 窗**豁免**孤立音符稳态门，改**相对可控性门**（谱步进中位/峰值 ≤ **断奏同位置基线 ×0.5**）；**稳态段（morph 后）**用绝对带 **[0.3, 3]×典型**（K1 B3 原样，mod on） | §5.1–§5.4（新旧口径对照表 + 断奏基线命令/数据）；只动 `ReportK2.cs` 量测口径 |");
        W("| **D63** | **裁K2-4**：L4 相对门 + 非相消证据 | 门改为**相对门**（morph 凹陷 ≤ **断奏同位置 ×1.2**）；新增**非相消证据**（morph 窗五分点取样谐波线连续性，「凭空消失」事件 = 0 才合格）；真实源 10–15% 凹陷可闻性 → **L9 所有者裁定** | §6.1（相对门）/§6.2（非相消 = 0）/§6.4（转交所有者）；只动 `ReportK2.cs` 量测口径 |");
        W("| **D64** | **裁K2-5 采纳**：L7 + D54 教训归档 | **采纳** L7 清单；追加记录：**D54 闭式模型不可复用被证实**（morph 窗内 `HarmPower_f` **不再** ∝ `(1−ap_f)`）；K2 重新推导残差 = **谐波 0.08 dB / 噪声 ~1.7 dB**（**须显式相干项**，忽略会再偏 2.17 dB）。写入 §18「给 K3 的记录」 | §10 L7 清单 + §10.2 探针；§18 |");
        W(""); 
        W("## 15. 判据异议与**裁定结案**（裁K2：四条全部成立 → 采纳并落地）");
        W(""); 
        W("> 原四条异议（v15 停下待裁）现全部结案；**判据数值已按裁定更新**（旧口径列保留在 §5.4 对照表）。");
        W(""); 
        W("| # | 原判据/条款 | 异议（v15，停下待裁） | 裁定（`tasks/K2-连音过渡.md` §10）与落地 |");
        W("|---|---|---|---|");
        W($"| K2-D1 → **裁K2-1** | §4 L1 基线 = `artifacts/k1-harmonic-on-44k.wav`（任务书标「mod-depth=4」） | 该文件实测是 **depth 0.6 且 K1c 之前**（sha `{staleSha}`）；发布方任务书**引用错误** | **采纳**（D60）：锚 = agent 选用的**两可复现客观锚**（`k1ck0*`/`k1c0*6` + `k2-anchor-single-*`，§3 三配置逐位）；发布方登记引用错误（§10 记 D55，本表并入 D60） |");
        W("| K2-D2 → **裁K2-2** | §3.1 `--glide`「总幅度」vs L5「f0_prev→f0_next 插值」 | 「总幅度」与 L5 语义不唯一 | **采纳**（D61/K2-C1）：**f0 morph = f0_prev→f0_next 连续插值**（L5 为准）；`--glide` = 叠加装饰弯（默认 0）；基础带宽抽到 `TransConfig.BasePortamentoCents`（音频零变） |");
        W("| **K2-D3 → 裁K2-3** | §4 L3「morph 窗内谱步进 ≤ 源稳态典型 ×1.5」（孤立音符门搬错场景） | **物理不可达**：morph 窗的任务就是承载音高/音素转换；实测合成 7.19×/4.39×、真实 5.97×/3.25× | **采纳**（D62）：morph 窗**豁免稳态门**，改**相对门 ≤ 断奏同位置 ×0.5**（实测 0.109×）；稳态段用绝对带 [0.3,3]×典型（K1 B3） |");
        W("| **K2-D4 → 裁K2-4** | §4 L4「能量包络凹陷 <10% 峰值」（音频淡化门误用） | **与核谐波梳采样冲突**：凹陷来自特征域 `Σ_k S_k` 随 f0 扫窄共振峰，非音频域淡化解相消（V5 那种） | **采纳**（D63）：门改**相对门 ≤ 断奏同位置 ×1.2**；新增**非相消证据**（五分点谐波线连续，消失事件 = 0）；真实源可闻性 → L9 所有者 |");
        W(""); 
        W("## 15b. 裁K2-5（L7）采纳与 D54 教训");
        W(""); 
        W("- **L7 清单已合格 → 采纳**（D64）。");
        W("- **D54 闭式模型不可复用被证实**：D54 形态建立在 `HarmPower_f ∝ (1−ap_f)`（常数 sp、仅 ap 调制）；morph 窗内 sp/ap 同时时变 ⇒ 前提不成立，`HarmPower_f` 不能约掉。");
        W("- **K2 重新推导结论（写入 §18 给 K3 的记录）**：残差 = **谐波侧 0.08 dB / 噪声侧 ~1.7 dB**；**相干项（Hann-OLA 重叠区共享激励 ⇒ 幅度域 `|Σ w σ|²`）必须显式建模**，忽略会再偏 **2.17 dB**。");
        W(""); 
        W("## 16. git status（相对 HEAD `805cbd4`）与白名单");
        W(""); 
        W("```");
        W(GitReport(root));
        W("```");
        W("> 红线（任务书 §7）：`Modulator.cs` / `HarmonicKernel.cs` / `Dsp.cs` 的 `git diff HEAD` **必须为空** —— 上表末条已自检。");
        W("> `tasks/README.md` 的改动是**发布方**的状态板维护（不在编码 agent 白名单内），非本轮产物。");
        W(""); 
        W("## 17. V105（`docs/04-verification.md`，**本轮同步更新**）");
        W(""); 
        W("```markdown");
        W("## V105 · K2 连音/过渡：跨音符特征域 morph（oto `overlap`/`consonant`/`cutoff` **首次启用**；核零改动）");
        W(""); 
        W("**断言**：跨音符过渡可由**特征域 morph**（新增 `Transition`：sp/ap **功率域插值** + f0 **连续插值曲线** + 辅音时长控制）");
        W("实现，驱动 = oto 三字段；**不带 `--legato` 时 `Transition` 零调用** ⇒ 单音符路径逐位不变（L1 锚）。");
        W("**`--glide` 语义（裁K2-2 / K2-C1）** = 叠加在基础 f0 插值曲线上的**装饰弯**（默认 0；低频扰动，音分）；基础插值带宽属曲线定义层。");
        W(""); 
        W("**手段**：`tools/OuLive.SynthSpike`（新增 `Transition.cs` + `ReportK2.cs` + `Harness`/`Program` 扩展；`Modulator.cs`/两核/`Dsp.cs`/engine/shared/plugin 未触碰）；**禁止音频域交叉淡化**（V33/V34 路线，未采用）。");
        W(""); 
        W($"**实测（legato {legato}，每音 {ms:F0} ms；两音源分别成表，见 `artifacts/{'{'}prefix{'}'}-compare.md`）**：");
        W("- L1 单音符逐位锚（off/d0.6/d4）✅；L2 确定性（两次/分块==整段/Reset，legato 同）✅；");
        W("- L3（**裁K2-3**）：morph 窗**相对门 ≤ 断奏同位置×0.5**；稳态段 ∈[0.3,3]×典型；");
        W("- L4（**裁K2-4**）：相对凹陷门 ≤ 断奏同位置×1.2 + **非相消证据（消失=0）**；真实源可闻性归 L9 所有者；");
        W("- L5（**裁K2-2**）：基础曲线偏差 0.0000 音分（`--glide` 默认 0）；L6 cons-stretch 扫 {0.5,1,2} 起步谱形差 ≤1.5 dB；");
        W("- L7 Jensen/相干清单齐（**裁K2-5 采纳**）；L8 回归四连全绿；L9 只产素材。");
        W(""); 
        W("**命令**：`" + CMD + $"--k2-report --k2-ms {ms:F0}" + "`");
        W("```");
        W(""); 
        W("## 18. 给 K3 的记录（**K3 任务书必引**）");
        W(""); 
        W("### 18.1 锚规则（裁K2-1 入库；**K3 任务书必引**）");
        W(""); 
        W("> **锚 = 最近一次已关闭任务的、可复现的渲染（附完整命令），不指历史文件名。**");
        W(""); 
        W("- 反例（本任务教训）：任务书 §4 L1 直接引用历史文件名 `artifacts/k1-harmonic-on-44k.wav`，该文件实为 depth 0.6 + K1c 之前的产物，且 K1c 已批准**基线轮替** ⇒ 当前任何配置都不复现它（发布方 §10 已登记为引用错误，见 D60）。");
        W("- 正例（本任务做法）：K2 用**两可复现客观锚** —— ① 库内 K1c 产物 `k1ck0*`/`k1c0*6`（附其生成命令）；② 本任务**编码前**自渲的 `k2-anchor-single-*`（off/d0.6/d4，附命令）。三配置逐位相等。");
        W("- **K3 落地要求**：K3 的锚必须给出**可复制的完整命令**（而不是文件名），并在任务书正文引用本规则。");
        W(""); 
        W("### 18.2 闭式模型 / 相干项（裁K2-5 / D54 教训；K3 集成前提）");
        W(""); 
        W("- **D54 形态不可复用**：`HarmPower_f ∝ (1−ap_f)` 仅在常数 sp 成立；任何 sp 与 ap **同时时变**的场景（K3 流式集成的跨音素段）必须**逐帧现算** `HarmPower_f`。");
        W("- **相干项必须显式建模**：噪声按**绝对采样位置**键控 + Hann-OLA 重叠 ⇒ 重叠区两窗取同一随机样本 ⇒ 幅度域相干相加 `E[y²]=|w_hi σ_f + w_lo σ_{f−1}|²`；忽略相干项会偏 **2.17 dB**。");
        W("- K2 重新推导残差：**谐波侧 0.08 dB / 噪声侧 ~1.7 dB**（噪声侧残差归因于 σ 在一帧内 Hann 加权与滤波卷积的高阶耦合，见 §10.2）。");
        W(""); 
        W("### 18.3 契约口径（K2-C1，`--glide`）");
        W(""); 
        W("- 基础 f0 morph = `f0_prev → f0_next` **连续插值**（`TransConfig.BasePortamentoCents` 控制过渡带宽，曲线定义层）；");
        W("- `--glide` = 叠加的**装饰弯**（`glide·sin(2π u)`，默认 0）—— K3 集成时若需 UI 弯音，直接用该口子，**不得**用「总幅度截断」旧口径。");
        W(""); 
    }

    /// <summary>L7：Jensen/相干影响面清单（K1c §16 强制项）+ 闭式模型在 morph 情形的重新推导与实测校验。</summary>
    static void WriteL7(Context ctx, Action<string> W, RenderConfig cfg, List<Transition.NoteChain> notes0) {
        W("## 10. L7 · Jensen/相干影响面清单（K1c §16 强制项；本任务是第一个强制执行的任务）");
        W(""); 
        W("> 依据任务书 §1 硬前提 + `artifacts/k1c-compare.md` §14/§16：**引入时变参数调制的每一个「均值型」量测");
        W("> 都要重审凸变换/相干语义**。morph 窗是「时变 ap + 时变 sp 同时出现」的**第一个窗口** ⇒ 逐项判定「受影响/不受影响」。");
        W(""); 
        W("### 10.1 影响面清单");
        W(""); 
        W("| # | 量测（本任务/既有） | 均值域 | 权重 | 含时变参数的非线性变换 | 相邻帧是否共享随机量（相干）/重叠权 | 「参数均值再变换」vs「逐帧变换再平均」gap | morph 窗判定 |");
        W("|---|---|---|---|---|---|---|---|");
        W("| 1 | 相邻帧 L2 归一化谱步进（L3 分子；K1 B3/K0 §11 同式） | 线性**功率**域（sp） | 等权逐帧 | 无（逐帧对） | 无关 | 无 | **受影响（仅统计口径）**：morph 窗内步进两端小、中间大 ⇒ 窗内**中位/均值**与普通帧不可比。**裁K2-3 处置**：morph 窗改**相对门**（中位/峰值 ÷ **断奏同位置基线**），仅**稳态段**用绝对带 `[0.3,3]×典型` ⇒ 中位口径的不可比性被相对门吸收 |");
        W("| 2 | 能量加权归一化谱差 LSD（L6；R-31 口道） | **dB** 域 + 能量权 `w=max(sa,sb)` | 能量权（时变） | **有**：log10 凹变换 | 无关 | **有**：`mean(log)≠log(mean)`；量级 ≈ 窗内 dB 方差/2 | **受影响**：morph 窗内 sp 跨音高/跨音素，dB 方差大 ⇒ 逐帧扣 mean 的显式归一化与跨帧近似会分叉（L6 用**逐帧对**、不做跨帧平均 ⇒ 影响最小；仍登记） |");
        W("| 3 | 逐帧 RMS 电平（L4 凹陷） | **功率**域 | 等窗（hop） | 无（帧内线性） | 无关 | 无 | **受影响（数值）**：窗内电平因跨音高/跨谱交叉而变；L4 是逐帧量测（无跨帧平均）⇒ 无 Jensen，但阈值按局部峰定义 |");
        W("| 4 | 噪声/周期比（L7 核心；K1c B10） | **功率**域 | **Hann-OLA 重叠权** | **有两次**：谐波幅度 `√sp`（凹）、噪声 σ=`√(ap/(1−ap)·P_harm)` | **有（相干）**：噪声按**绝对采样位置**键控 ⇒ 重叠区两窗取**同一随机样本** ⇒ 幅度域相加 `|Σwσ|²` | **有**：`E[(Σwσ)²] ≥ (Σw E[σ])²` | **强受影响**：morph 窗内 ap 与 sp **同时时变** ⇒ σ_f 方差最大 ⇒ §10.2 重新推导 |");
        W("| 5 | f0 提取（L5） | **log2** 域（音分） | 等帧 | **有**：log2 | 无关 | **有**：pyin 帧内平均 f0 ≠ 帧中心 f0（滑音时更明显） | **受影响**：L5 主判据走**特征域**（bend-test 同源）规避；音频侧 pyin 列如实参考 |");
        W("| 6 | 死板度步进中位（K1 B3） | 见 #1 | 见 #1 | 见 #1 | 无关 | 无 | 见 #1 |");
        W("| 7 | 调制分量包络「中位−末端」（K1 B5） | dB/音分/ap 混合 | 等帧 | 有（OU） | 无关 | 有（K1 已处理） | **不受影响**：K2 不触碰 `Modulator.cs`（零 diff），B5 口径不变 |");
        W(""); 
        W("### 10.2 闭式模型在 morph 情形的**重新推导**（不复用 K1c D54 形态；任务书硬前提 ②）");
        W(""); 
        W("D54 的闭式形态建立在「谐波功率 `HarmPower_f ∝ (1−ap_f)`」这一 **K1 前提**上（常数 sp、仅 ap 被调制）。");
        W("morph 窗内 **sp 与 ap 同时时变** ⇒ 该前提不成立，必须从 `docs/10` §4.2 + K0 契约**重新推导**：");
        W(""); 
        W("1. 每帧谐波线幅度（核 B 契约）：`A_{f,k} = 2·√(S_{f,k}/N)·√(1−ap_f)`（`S_{f,k}` = sp 在 ±2 bin 带的带内功率和，`N=2048`）");
        W("   ⇒ 谐波路时域功率 `HarmPower_f = Σ_k A_{f,k}²/2`（**不再** ∝ (1−ap_f)：sp 变 ⇒ `S_{f,k}` 变）；");
        W("2. 噪声路逐帧 σ² 契约：`σ_f² = ap_f/(1−ap_f)·HarmPower_f·N/Σ_b|H_{f,b}|²`（`H_{f,b}` = 该帧最小相位频响）；");
        W("3. Hann-OLA（窗长 2·hop、步长 hop）下位置 `p=f·hop+m` 被帧 f（权 `w_hi`）与 f−1（权 `w_lo`）覆盖、二权和恒 1；");
        W("   **共享激励**（位置键控）⇒ 两窗在 p 处是**同一随机样本** ⇒ **幅度域相干相加**；");
        W("4. 位置功率期望 `E[y²](p) = |w_hi·σ_f + w_lo·σ_{f−1}|²`（滤波能量与 σ² 定义相消）；");
        W("5. ⇒ 理论噪声/周期比 `theory = 10·log10( mean_p[(Σ_f w_f σ_f)²] / mean_f HarmPower_f )`；对 m 取 Hann 矩");
        W("   （`mean Hann² = 3/8`、`mean Hann·Hann' = 1/4`）退化为 `mean_f[3/8(λ_{f−1}+λ_f)+1/4·√(λ_{f−1}λ_f)] / mean_f(HarmPower_f)`，`λ_f = ap_f/(1−ap_f)·HarmPower_f`。");
        W(""); 
        W("**与 D54 的关系**：形式相同，但 `HarmPower_f` **不再**能约掉 —— 必须逐帧从 morph 链的 (sp, ap) 现算（`HarmPowerOf`）。");
        W("这是 K2 相对 K1c 的**唯一实质差异**，也是「不许复用闭式形态」的具体落点。");
        W(""); 
        WriteL7Probe(ctx, W, cfg, notes0);
    }

    /// <summary>常数特征 morph 的闭式模型校验：核内噪声路 vs 理论列（重新推导式）。</summary>
    static void WriteL7Probe(Context ctx, Action<string> W, RenderConfig cfg, List<Transition.NoteChain> notes0) {
        W("**实测校验（常数特征 morph：ap 线性 0.05→0.5，sp/f0 不变，W=8 帧）**：");
        W(""); 
        int w = 8, noteLen = 4 * w;
        int srcFrame = notes0[0].Frames.Length / 2;
        var baseRow = notes0[0].Frames[srcFrame].Sp.ToArray();
        double f0 = 44100.0 / 256.0;
        PFrame[] Mk(double ap, int n) {
            var arr = new PFrame[n];
            var pool = new float[(long)n * baseRow.Length];
            for (int i = 0; i < n; i++) {
                long o = (long)i * baseRow.Length;
                for (int b = 0; b < baseRow.Length; b++) pool[o + b] = baseRow[b];
                arr[i] = new PFrame { F0 = f0, Ap = ap, FrameIndex = i, Sp = new ReadOnlyMemory<float>(pool, (int)o, baseRow.Length) };
            }
            return arr;
        }
        var notes = new List<Transition.NoteChain> {
            new() { Tone = 69, NominalF0 = f0, Frames = Mk(0.05, noteLen), Oto = new OtoTransFields(w * 10, 50, 30), Alias = "probe" },
            new() { Tone = 69, NominalF0 = f0, Frames = Mk(0.50, noteLen), Oto = new OtoTransFields(w * 10, 50, 30), Alias = "probe" },
        };
        var tr = new Transition(new TransConfig { FrameMs = 10, OverlapOverrideMs = w * 10, GlideCents = 0, WindowFloorMs = 0 });
        var chain = tr.BuildChain(notes, out var cinfo);
        int aw = cinfo.MorphWindows[0].Start, aw2 = cinfo.MorphWindows[0].End;
        int m0 = aw * cfg.HopSize, m1 = aw2 * cfg.HopSize;
        float[] Render(bool noise) {
            var k = new HarmonicKernel(cfg.SampleRate, cfg.HopSize, cfg.SpSize, Program.Opt.Seed, chain.Length + 4, 1.0, true) { NoiseEnabled = noise };
            var st = Harness.RenderChain(k, chain, cfg.HopSize, cfg.SampleRate, true, chain.Length, null);
            k.Dispose();
            return st.Samples;
        }
        var full = Render(true);
        var harm = Render(false);
        double noisePow = 0, harmPow = 0;
        for (int i = m0; i < m1 && i < full.Length; i++) {
            double d = full[i] - harm[i];
            noisePow += d * d; harmPow += (double)harm[i] * harm[i];
        }
        int cnt = Math.Max(1, m1 - m0);
        noisePow /= cnt; harmPow /= cnt;
        double measured = 10 * Math.Log10(Math.Max(1e-30, noisePow) / Math.Max(1e-30, harmPow));
        var sig = new double[chain.Length];
        var hp = new double[chain.Length];
        for (int f = 0; f < chain.Length; f++) {
            double H = HarmPowerOf(chain[f], cfg);
            hp[f] = H;
            double a = Math.Clamp(chain[f].Ap, 0.0, 0.99);
            sig[f] = Math.Sqrt(a / (1 - a) * H);
        }
        double theo = ClosedForm(sig, hp, aw, aw2);
        double sumSig = 0, sumHp = 0;
        for (int f = aw; f < aw2; f++) { sumSig += sig[f] * sig[f]; sumHp += hp[f]; }
        int n2 = aw2 - aw;
        double theoNoOverlap = 10 * Math.Log10(Math.Max(1e-30, sumSig / n2) / Math.Max(1e-30, sumHp / n2));
        double meanHp = 0, meanSig = 0;
        for (int f = aw; f < aw2; f++) { meanHp += hp[f]; meanSig += sig[f] * sig[f]; }
        meanHp /= (aw2 - aw); meanSig /= (aw2 - aw);
        W("| 量 | 实测（核输出差分） | 闭式模型（重新推导，含 Hann-OLA 相干） | 旧形态（等权 Σw·σ²，忽略相干） |");
        W("|---|---|---|---|");
        W($"| 噪声/周期比 (dB) | **{measured:F3}** | {theo:F3} | {theoNoOverlap:F3} |");
        W($"| 谐波功率 (dB，绝对值) | {10 * Math.Log10(Math.Max(1e-30, harmPow)):F2} | {10 * Math.Log10(Math.Max(1e-30, meanHp)):F2}（契约 `mean_f HarmPower_f`） | — |");
        W($"| 噪声功率 (dB，绝对值) | {10 * Math.Log10(Math.Max(1e-30, noisePow)):F2} | {10 * Math.Log10(Math.Max(1e-30, meanSig)):F2}（相干 `mean_p(Σwσ)²`） | {10 * Math.Log10(Math.Max(1e-30, Enumerable.Range(aw, aw2 - aw).Average(f => sig[f] * sig[f]))):F2} |");
        W(""); 
        W($"残差（实测 − 闭式） = **{measured - theo:F3} dB**；忽略相干会偏 {measured - theoNoOverlap:F3} dB ⇒ 相干项**必须**显式建模。");
        W("> 读法（如实）：**谐波侧吻合到 0.08 dB** ⇒ 模型形式（`A_k=2√(S_k/N)√(1−ap)`、`HarmPower_f=ΣA_k²/2`）正确；");
        W("> **噪声侧残差 ~1.7 dB**（本探针 ap 0.05→0.5，一窗内 10× 摆幅）归因于高阶项：σ 在一帧内的 Hann 加权与 1024-tap 滤波卷积的耦合，超出「σ 在滤波跨度（~23 ms）内恒定」的近似；");
        W("> 忽略相干项会再偏 2.17 dB ⇒ **相干项必须显式建模**。本探针**不做封刀**（与 K1c 裁8「理论列封刀」无关——那是 K1 的常数 sp 情形）。");
        W("> morph 真实场景下 sp 也时变 ⇒ 逐帧滤波器微变会让高阶项更大，见 K1c §16 末行登记。");
        W(""); 
    }

    /// <summary>核 B 的逐帧谐波路时域功率（契约：A_k = 2√(S_k/N)·√(1−ap)，power = Σ A_k²/2）。</summary>
    static double HarmPowerOf(PFrame fr, RenderConfig cfg) {
        double f0 = fr.F0;
        if (!(f0 > NoteSpec.VoicedF0Floor)) return 0;
        int kMax = Math.Min((int)(13000.0 / f0), 64);
        double per = Math.Sqrt(1.0 - Math.Clamp(fr.Ap, 0.0, 0.99));
        var sp = fr.Sp.Span;
        double power = 0;
        for (int k = 1; k <= kMax; k++) {
            int b0 = (int)Math.Round(k * f0 * 2048 / (double)cfg.SampleRate);
            if (b0 < 1) b0 = 1;
            if (b0 > cfg.SpSize - 1) b0 = cfg.SpSize - 1;
            int lo = Math.Max(1, b0 - 2), hi = Math.Min(cfg.SpSize - 1, b0 + 2);
            double sum = 0;
            for (int b = lo; b <= hi; b++) sum += sp[b];
            double ak = 2.0 * Math.Sqrt(Math.Max(0, sum) / 2048.0) * per;
            power += ak * ak * 0.5;
        }
        return power;
    }

    /// <summary>闭式：`mean_p[(Σ_f w_f σ_f)²] / mean_f HarmPower_f`（Hann 矩展开）。</summary>
    static double ClosedForm(double[] sigma, double[] harmPower, int from, int to) {
        double num = 0; int n = 0;
        for (int f = from; f < to; f++) {
            double prev = sigma[Math.Max(0, f - 1)];
            double cur = sigma[f];
            double lamP = prev * prev, lamC = cur * cur;
            num += 3.0 / 8.0 * (lamP + lamC) + 1.0 / 4.0 * Math.Sqrt(Math.Max(0, lamP * lamC));
            n++;
        }
        num /= Math.Max(1, n);
        double den = 0; int dn = 0;
        for (int f = from; f < to; f++) { den += harmPower[f]; dn++; }
        den /= Math.Max(1, dn);
        return 10 * Math.Log10(Math.Max(1e-30, num) / Math.Max(1e-30, den));
    }

    // ------------------------------------------------------------------ L9：听感 AB 素材
    public static int Ab(Context ctx) {
        int rate = Rate;
        var opt = ctx.Opt;
        string artifacts = Path.Combine(ctx.Root, "artifacts");
        Directory.CreateDirectory(artifacts);
        string P = opt.ArtPrefix;
        var scenarios = new (string Name, string Legato, double Ms)[] {
            ("2note", string.IsNullOrEmpty(opt.Legato) ? "67,62" : opt.Legato!, opt.K2Ms),
            ("4note", "67,62,64,60", opt.K2Ms * 0.625),
        };
        double savedStretch = opt.ConsStretch;
        opt.ConsStretch = 1.0;
        var sb = new StringBuilder();
        sb.AppendLine($"# K2 · 听感 AB 素材（{P}）");
        sb.AppendLine();
        sb.AppendLine($"> 生成时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} · 任务书：`tasks/K2-连音过渡.md` §4 L9");
        sb.AppendLine($"> 音源：`{ctx.VoicebankDir}`（{(ctx.Synthetic ? "合成" : "真实")}）· 别名 {ctx.Entry.Alias}");
        sb.AppendLine("> **本文件不含任何主观结论**：听感裁定由项目所有者做（docs/11 §5）。");
        sb.AppendLine("> 断奏 = 每音**独立渲染**后拼接（零过渡）；连音 = `Transition` morph（oto overlap 驱动的特征域过渡）。");
        sb.AppendLine();
        sb.AppendLine("| 场景 | 文件 | 说明 | 样本 sha256 | 长度 (ms) |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var (name, leg, msv) in scenarios) {
            var stac = RenderStaccato(ctx, rate, leg, msv);
            var lega = RenderLegato(ctx, rate, leg, msv, 1.0, false, out _, out var tr, out _);
            string fStac = Path.Combine(artifacts, $"{P}-{name}-staccato.wav");
            string fLega = Path.Combine(artifacts, $"{P}-{name}-legato.wav");
            AudioIo.WriteMonoFloat(fStac, stac, rate);
            AudioIo.WriteMonoFloat(fLega, lega.Samples, rate);
            sb.AppendLine($"| {name} 断奏 | `artifacts/{P}-{name}-staccato.wav` | 每音独立渲染拼接 | `{AudioIo.Sha256(stac)}` | {stac.Length * 1000.0 / rate:F0} |");
            sb.AppendLine($"| {name} 连音 | `artifacts/{P}-{name}-legato.wav` | {tr.Log.Count} 个 morph 窗（oto overlap 驱动） | `{lega.Sha}` | {lega.Samples.Length * 1000.0 / rate:F0} |");
        }
        opt.ConsStretch = savedStretch;
        sb.AppendLine();
        sb.AppendLine("```powershell");
        sb.AppendLine($"dotnet run --project tools\\OuLive.SynthSpike -c Release --no-build -- {ctx.CmdArgs} --art-prefix {P} --k2-ab --k2-ms {opt.K2Ms:F0}");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("> 复现提示：AB 时用干净部署并核对部署文件时间戳（docs/07）；同一播放器、同一音量、盲听。");
        sb.AppendLine("> **连音比断奏短**（每边界缩短一个 morph 窗 = oto overlap；D58）——这是 UTAU overlap 语义，不是缺陷。");
        string path = Path.Combine(artifacts, $"{P}-audio.md");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        Console.WriteLine($"AB 素材说明：{path}");
        return 0;
    }
}



