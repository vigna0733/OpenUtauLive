using System.Text;
using OuLive.Render;
using OuLive.Synth;

namespace OuLive.SynthSpike;

/// <summary>
/// **K4a 仪器**（任务书 `tools/OuLive.SynthSpike/` 白名单）：
///   ① **N1 中性恒等**：把四参数显式为中性（0.5/0.5/1.0/0.5）送进 <see cref="FeatureShaper"/>，
///      与"完全不挂 Shaper"（零代码路径）逐位对照，并对齐 K0–K3b 的 sha 锚（`b2159cc8…`/`17e20a08…`/`aa95c843…`/legato）；
///   ② **N2 方向量测**：单参数 sweep（0 / 0.75 / 1.0 + neutral 对照），真实音源，逐档给
///      RMS / ZCR / 谱重心 / f0 —— 与 `docs/06` §4 方向表逐条对照。
/// N3（引擎离线 vs 尖峰同参逐位）由 shell 命令完成（见报告 §N3）。
/// </summary>
internal static class ReportK4a {
    /// <summary>K0–K3b 记录的锚（sha256，样本字节）。</summary>
    static readonly (string Name, string Sha)[] Anchors = [
        ("单音 harmonic mod off", "b2159cc80073faff6b517defcd79a3016d6be3e3bbfd492c409949539f8a63fa"),
        ("单音 harmonic mod d0.6", "1de29ce4d253b351e8648080ceb342deab05bb19592c2d4e57914eac35adc628"),
        ("单音 harmonic mod d4", "17e20a084896ab05a70cab6ca84793a75f0701812095e70ae52f2f379c5afd26"),
        ("单音 pulse whole", "aa95c843916fd4b97b56bcabab393d7faea882f930e91424dce7cf6336067918"),
        ("legato 67,62,60 off", "5c62fc07312ae52ec7107a561eccd1da6e9159bebcf78831174f7c26e4131748"),
        ("legato 67,62,60 d4", "ef95fffb0927ad86021ac414fdb26fdb3dceeebc94cd8eeef2800ab7f5ddc852"),
    ];

    // ---------------------------------------------------------------- N1

    /// <summary>单音锚渲染（harmonic/pulse，可选调制深度；可挂 Shaper）。</summary>
    static RenderStats Single(Context ctx, string synth, double? modDepth, int rate,
                              FeatureShaper? shaper, FeatureParams fp) {
        var w = ctx.Window(rate);
        SustainModulator? mod = modDepth.HasValue
            ? Harness.ModulatorForConfig(ModConfig.Preset().WithCli(modDepth.Value, ctx.Opt.ModJitterCents,
                ctx.Opt.LevelDeltaMaxDb), unchecked((int)ctx.Opt.ModSeed), w.Frames + 4, w.SustainStartOut)
            : null;
        var k = Harness.Create(synth, ctx.CfgFor(rate), ctx.Opt.Seed, w.Frames + 4, w.SpScale, Program.CliGain,
            ctx.Opt.AmpConvention == "sqrt");
        try {
            return Harness.RenderKernel(k, w, rate, whole: true, chunkFrames: 1, mod, shaper, fp);
        } finally {
            k.Dispose();
        }
    }

    /// <summary>legato 锚渲染（BuildChain 全链；可选调制深度；可挂 Shaper）。</summary>
    static RenderStats LegatoAnchor(Context ctx, string tones, double modDepth, bool withMod, int rate,
                                    FeatureShaper? shaper, FeatureParams fp) {
        var o = ctx.Opt.Clone();
        o.Legato = tones; o.Ms = 800; o.SustainMod = withMod ? "on" : "off"; o.OverlapMs = 0;
        o.ConsStretch = 1; o.GlideCents = 0; o.Rate = rate;
        var c = Program.PrepareWith(ctx.Root, o);
        var notes = Legato.Notes(c, rate, 800);
        var trans = new Transition(Legato.Config(c, o));
        var chain = trans.BuildChain(notes, out _);
        var cfg = c.CfgFor(rate);
        SustainModulator? mod = withMod
            ? Harness.ModulatorForConfig(ModConfig.Preset().WithCli(modDepth, o.ModJitterCents, o.LevelDeltaMaxDb),
                unchecked((int)o.ModSeed), chain.Length + 4, 0)
            : null;
        var k = Harness.Create("harmonic", cfg, o.Seed, chain.Length + 4, 1.0, Program.CliGain,
            o.AmpConvention == "sqrt");
        try {
            return Harness.RenderChain(k, chain, cfg.HopSize, rate, whole: true, chunkFrames: 1, mod, shaper, fp);
        } finally {
            k.Dispose();
        }
    }

    static RenderStats AnchorByIndex(Context ctx, int index, int rate, FeatureShaper? shaper, FeatureParams fp) =>
        index switch {
            0 => Single(ctx, "harmonic", null, rate, shaper, fp),
            1 => Single(ctx, "harmonic", 0.6, rate, shaper, fp),
            2 => Single(ctx, "harmonic", 4.0, rate, shaper, fp),
            3 => Single(ctx, "pulse", null, rate, shaper, fp),
            4 => LegatoAnchor(ctx, "67,62,60", 0, false, rate, shaper, fp),
            5 => LegatoAnchor(ctx, "67,62,60", 4.0, true, rate, shaper, fp),
            _ => throw new ArgumentOutOfRangeException(nameof(index)),
        };

    // ---------------------------------------------------------------- N2 量测

    sealed class Measurement {
        public double Rms, Zcr, CentroidHz, F0Hz;
        /// <summary>重分析的能量加权非周期比例（ap；= 噪声/总功率的整帧比例）——"气声/清音化"的**直接**量。</summary>
        public double Ap;
    }

    /// <summary>对渲染音频在 [fromFrame,toFrame) 量 RMS / ZCR / 能量加权谱重心 / 浊音帧 f0 中位。</summary>
    static Measurement Measure(float[] y, int rate, int fromFrame, int toFrame) {
        var cfg = RenderConfig.ForSampleRate(rate);
        int hop = cfg.HopSize, spSize = cfg.SpSize;
        int s0 = Math.Clamp(fromFrame * hop, 0, y.Length);
        int s1 = Math.Clamp(toFrame * hop, 0, y.Length);
        double sum = 0;
        int cross = 0;
        double prev = s0 > 0 ? y[s0 - 1] : 0;
        for (int i = s0; i < s1; i++) {
            double v = y[i];
            sum += v * v;
            if ((v >= 0) != (prev >= 0)) cross++;
            prev = v;
        }
        int n = s1 - s0;
        double rms = n > 0 ? Math.Sqrt(sum / n) : 0;
        double zcr = n > 0 ? (double)cross / n : 0;

        Worldline.Analyze(cfg, y, out var f0, out var sp, out var ap);
        double num = 0, den = 0, apNum = 0, apDen = 0;
        var voiced = new List<double>();
        int to = Math.Min(toFrame, f0.Length);
        for (int f = Math.Max(0, fromFrame); f < to; f++) {
            if (f0[f] > 40) voiced.Add(f0[f]);
            long off = (long)f * spSize;
            long apOff = off;
            for (int b = 1; b < spSize; b++) {
                double wq = sp[off + b];
                if (!(wq > 0)) continue;
                num += wq * ((double)b * rate / cfg.FftSize);
                den += wq;
                double apv = ap[apOff + b];
                if (!double.IsFinite(apv) || apv < 0) apv = 0;
                apNum += apv * wq;
                apDen += wq;
            }
        }
        voiced.Sort();
        return new Measurement {
            Rms = rms, Zcr = zcr, CentroidHz = den > 0 ? num / den : 0,
            F0Hz = voiced.Count > 0 ? voiced[voiced.Count / 2] : 0,
            Ap = apDen > 0 ? apNum / apDen : 0,
        };
    }

    // ---------------------------------------------------------------- 主入口

    public static int Run(Context ctx) {
        var opt = ctx.Opt;
        int rate = 44100;
        var sb = new StringBuilder();
        string artifacts = Path.Combine(ctx.Root, "artifacts");
        Directory.CreateDirectory(artifacts);
        void W(string s = "") { sb.AppendLine(s); Console.WriteLine(s); }

        W("# K4a · 四参数映射仪器报告（SynthSpike）");
        W();
        W($"> 命令：`dotnet run --project tools\\OuLive.SynthSpike -c Release --no-build -- {ctx.CmdArgs} " +
          $"--synth harmonic --k4a-report`");
        W($"> N2 音源：{(ctx.Synthetic ? "合成测试音源（**仅作构造自检**；N2 方向量测请用 --voicebank 指向真实音源）" : "**真实音源**")}");
        W("> N1 锚集固定用 `testdata/synth-voicebank`（K0–K3b 锚的定义域），与本次 --voicebank 无关。");
        W();

        // ---------------- N1 中性恒等
        W("## N1 · 中性恒等（四参数 0.5/0.5/1.0/0.5 = 数学恒等；全锚逐位）");
        W();
        var synthOpt = opt.Clone();
        synthOpt.Voicebank = Path.Combine(ctx.Root, "testdata", "synth-voicebank");
        synthOpt.Lyric = "a";
        synthOpt.LyricFile = null;
        var nctx = Program.PrepareWith(ctx.Root, synthOpt);
        W("| # | 锚 | 记录值 | 无 Shaper（零代码路径） | 显式中性 Shaper | 判定 |");
        W("|---|---|---|---|---|---|");
        bool n1 = true;
        var neutral = FeatureParams.Neutral;
        for (int i = 0; i < Anchors.Length; i++) {
            var noShaper = AnchorByIndex(nctx, i, rate, null, default);
            var withNeutral = AnchorByIndex(nctx, i, rate, new FeatureShaper(), neutral);
            bool ok = noShaper.Sha == Anchors[i].Sha && withNeutral.Sha == Anchors[i].Sha;
            n1 &= ok;
            W($"| {i + 1} | {Anchors[i].Name} | `{Anchors[i].Sha[..12]}…` | `{noShaper.Sha[..12]}…` | " +
              $"`{withNeutral.Sha[..12]}…` | {(ok ? "✅ 逐位" : "❌ **不等**")} |");
        }
        W();
        W($"**N1 判定：{(n1 ? "✅ 中性恒等（全锚逐位不变）" : "❌ **中性不恒等**（一票否决）")}**");
        W();

        // ---------------- N2 方向量测
        W("## N2 · 方向量测（单参数 sweep；真实音源，tone = 音源自定，mod off 以隔离参数）");
        W();
        var w = ctx.Window(rate);
        int mFrom = w.SustainStartOut, mTo = w.Frames;
        W($"- 量测区间：帧 [{mFrom},{mTo})（延音段；输出总帧 {w.Frames}）；核 = harmonic（ampSqrt），mod = off");
        W();

        // 各参数的 sweep 档（与中性对照四点）
        var sweeps = new (string Param, (string Label, FeatureParams P)[] Rows)[] {
            ("tension", [("0.0", new FeatureParams(0.0, 0.5, 1.0, 0.5)),
                          ("0.5(neutral)", FeatureParams.Neutral),
                          ("0.75", new FeatureParams(0.75, 0.5, 1.0, 0.5)),
                          ("1.0", new FeatureParams(1.0, 0.5, 1.0, 0.5))]),
            ("breathiness", [("0.0", new FeatureParams(0.5, 0.0, 1.0, 0.5)),
                              ("0.5(neutral)", FeatureParams.Neutral),
                              ("0.75", new FeatureParams(0.5, 0.75, 1.0, 0.5)),
                              ("1.0", new FeatureParams(0.5, 1.0, 1.0, 0.5))]),
            ("voicing", [("0.0", new FeatureParams(0.5, 0.5, 0.0, 0.5)),
                          ("0.75", new FeatureParams(0.5, 0.5, 0.75, 0.5)),
                          ("1.0(neutral)", FeatureParams.Neutral)]),
            ("gender", [("0.0", new FeatureParams(0.5, 0.5, 1.0, 0.0)),
                         ("0.5(neutral)", FeatureParams.Neutral),
                         ("0.75", new FeatureParams(0.5, 0.5, 1.0, 0.75)),
                         ("1.0", new FeatureParams(0.5, 0.5, 1.0, 1.0))]),
        };

        var measured = new Dictionary<(string, string), Measurement>();
        var featureAp = new Dictionary<(string, string), double>();
        var kernel = Harness.Create("harmonic", ctx.CfgFor(rate), opt.Seed, w.Frames + 4, w.SpScale, Program.CliGain,
            opt.AmpConvention == "sqrt");
        try {
            var shaper = new FeatureShaper();
            foreach (var (param, rows) in sweeps) {
                W($"### {param}");
                W();
                W("| 档 | RMS | ZCR | 谱重心 (Hz) | 非周期 ap（输出分析） | 特征层 ap 均值 | f0 中位 (Hz) |");
                W("|---|---|---|---|---|---|---|");
                foreach (var (label, p) in rows) {
                    kernel.Reset();
                    var st = Harness.RenderKernel(kernel, w, rate, whole: true, chunkFrames: 1, null, shaper, p);
                    var m = Measure(st.Samples, rate, mFrom, mTo);
                    measured[(param, label)] = m;
                    // 特征层 ap 均值（Shaper 后 / Push 前；与 DumpFrameAp 同一读法）—— 裁K4a-1 §10 #2 的合法口径
                    var faps = BuildFrames(w);
                    shaper.Shape(faps, p);
                    double fsum = 0;
                    for (int i = 0; i < faps.Length; i++) fsum += faps[i].Ap;
                    double fm = faps.Length > 0 ? fsum / faps.Length : 0;
                    featureAp[(param, label)] = fm;
                    W($"| {label} | {m.Rms:F5} | {m.Zcr:F4} | {m.CentroidHz:F1} | {m.Ap:F4} | {fm:F4} | {m.F0Hz:F2} |");
                }
                W();
            }
        } finally {
            kernel.Dispose();
        }

        // 方向判定（与 docs/06 §4 表对照）
        W("### 方向判定（与 `docs/06` §4 表对照）");
        W();
        W("| 参数 | 期望方向（§4） | 量测 | 判定 |");
        W("|---|---|---|---|");
        bool n2 = true;
        {
            var lo = measured[("tension", "0.0")];
            var hi = measured[("tension", "1.0")];
            string desc = $"tension 1.0 ⇒ 更亮：重心 {lo.CentroidHz:F0}→{hi.CentroidHz:F0} Hz";
            bool ok = hi.CentroidHz > lo.CentroidHz;
            n2 &= ok;
            W($"| tension | ↑更亮（高频增益 ⇒ 谱重心↑） | {desc} | {(ok ? "✅ 一致" : "❌ **相反/不足**")} |");
        }
        {
            // 裁K4a-1 §10 #2：breathiness 判据改用 **特征层 ap**（Shaper 写进帧的值；R-31/D105 口径）。
            // 输出分析 ap 在弱非周期混合能量下失效（br=0.75 读不出、br=1.0 判全清音）⇒ 只作旁证。
            double f0v = featureAp[("breathiness", "0.0")];
            double f50 = featureAp[("breathiness", "0.5(neutral)")];
            double f75 = featureAp[("breathiness", "0.75")];
            double f100 = featureAp[("breathiness", "1.0")];
            double o100 = measured[("breathiness", "1.0")].Ap;
            bool mono = f0v <= f50 && f50 <= f75 && f75 <= f100;
            string desc = $"breathiness 1.0 ⇒ 更噪声：**特征层 ap** {f0v:F4}→{f50:F4}→{f75:F4}→{f100:F4}（0/0.25/0.5/0.75/1.0 单调；" +
                          $"输出分析 ap {measured[("breathiness", "0.0")].Ap:F4}→{o100:F4}，弱非周期读不出，见 D105/D108）";
            bool ok = mono && f100 > f50;
            n2 &= ok;
            W($"| breathiness | ↑更噪声（ap 加法 ⇒ **特征层 ap↑**） | {desc} | {(ok ? "✅ 一致（特征层口径）" : "❌ **相反/不足**")} |");
        }
        {
            var v0 = measured[("voicing", "0.0")];
            var v1 = measured[("voicing", "1.0(neutral)")];
            string desc = $"voicing 0.0 ⇒ 清音化：RMS {v1.Rms:F5}→{v0.Rms:F5}、非周期 ap {v1.Ap:F4}→{v0.Ap:F4}";
            bool ok = v0.Rms < v1.Rms && v0.Ap > v1.Ap;
            n2 &= ok;
            W($"| voicing | ↓清音化（谐波↓、噪声↑） | {desc} | {(ok ? "✅ 一致" : "❌ **相反/不足**")} |");
        }
        {
            var g0 = measured[("gender", "0.0")];
            var g1 = measured[("gender", "1.0")];
            string desc = $"gender 1.0 ⇒ 更暗：重心 {g0.CentroidHz:F0}→{g1.CentroidHz:F0} Hz";
            bool ok = g1.CentroidHz < g0.CentroidHz;
            n2 &= ok;
            W($"| gender | ↑更暗（共振峰下移 ⇒ 谱重心↓） | {desc} | {(ok ? "✅ 一致" : "❌ **相反/不足**")} |");
        }
        {
            // f0 对照：四参数都不改 f0（本 Shaper 只动 sp/ap）。**排除 voicing=0 的"全清音"档**（f0 本就为 0）。
            double f0Ref = measured[("tension", "0.5(neutral)")].F0Hz;
            double maxF0Dev = 0;
            foreach (var m in measured.Values) {
                if (m.F0Hz <= 0) continue;
                maxF0Dev = Math.Max(maxF0Dev, Math.Abs(m.F0Hz - f0Ref));
            }
            W($"| f0 对照 | 四参数都不改 f0（期望偏差 ≈ 0；voicing=0 全清音档除外） | 最大偏差 {maxF0Dev:F3} Hz | " +
              $"{(maxF0Dev < 1.0 ? "✅" : "⚠ 需查")} |");
        }
        W();
        W($"**N2 判定：{(n2 ? "✅ 四方向与 §4 表一致" : "❌ **有方向偏离/不足 —— 停下写判据异议**")}**");
        W();
        W("> 判据：`docs/06` §4「tension↑更亮 / breathiness↑更噪声 / voicing↓清音化 / gender↑更暗（共振峰下移）」。");
        W("> 若方向相反即命中派发三军规 ① 的「停下」条款（例如 tension 与 worldline 语义相反）；本表用于该判定。");
        W();
        W("> **breathiness 口径（裁K4a-1 §10 #2，D108）**：判据用**特征层 ap**（`FeatureShaper` 写进 `PFrame.Ap` 的值，");
        W("> 即上表「特征层 ap 均值」列；= `clamp(输入 ap + 0.25·2·(br−0.5), 0, 0.99)`）。");
        W("> 输出分析（pyin/WORLD ap 估计）在**弱非周期混合能量**下失效——br=0.75 读不出、br=1.0 直接判全清音（f0=0/ap=1.0）；");
        W("> 特征层 ap 只到 ~0.26（工程上界），**不是**官方 w ≤ 0.25 违约，也不等于「整音谐波清零」。");
        W("> 逐档特征层 ap（min/mean/max/p95 + 逐帧）见 `--k4a-dump-frame-ap`（`artifacts/k4a-br-frame-ap.csv`）。");
        W();

        string prefix = opt.ArtPrefixSet ? opt.ArtPrefix : "k4a-instrument";
        string outPath = Path.Combine(artifacts, $"{prefix}-report.md");
        File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));
        Console.WriteLine();
        Console.WriteLine($"== K4a 报告已写入 {outPath} ==");
        return (n1 && n2) ? 0 : 2;
    }

    // ---------------------------------------------------------------- N6 素材

    /// <summary>`--k4a-ab`：四参数各一份"中性 vs 非中性"成对素材（供所有者听感验收 N6）。</summary>
    public static int Ab(Context ctx) {
        int rate = 44100;
        string artifacts = Path.Combine(ctx.Root, "artifacts");
        Directory.CreateDirectory(artifacts);
        string P = ctx.Opt.ArtPrefixSet ? ctx.Opt.ArtPrefix : "k4a";
        var w = ctx.Window(rate);
        var rows = new (string Name, FeatureParams P)[] {
            ("tension-0.90", new FeatureParams(0.90, 0.5, 1.0, 0.5)),
            ("breathiness-0.90", new FeatureParams(0.5, 0.90, 1.0, 0.5)),
            ("voicing-0.20", new FeatureParams(0.5, 0.5, 0.20, 0.5)),
            ("gender-0.90", new FeatureParams(0.5, 0.5, 1.0, 0.90)),
        };
        var kernel = Harness.Create("harmonic", ctx.CfgFor(rate), ctx.Opt.Seed, w.Frames + 4, w.SpScale,
            Program.CliGain, ctx.Opt.AmpConvention == "sqrt");
        try {
            var shaper = new FeatureShaper();
            foreach (var (name, p) in rows) {
                kernel.Reset();
                var neutral = Harness.RenderKernel(kernel, w, rate, true, 1, null, shaper, FeatureParams.Neutral);
                kernel.Reset();
                var shaped = Harness.RenderKernel(kernel, w, rate, true, 1, null, shaper, p);
                string a = Path.Combine(artifacts, $"{P}-ab-{name}-neutral.wav");
                string b = Path.Combine(artifacts, $"{P}-ab-{name}-shaped.wav");
                AudioIo.WriteMonoFloat(a, neutral.Samples, rate);
                AudioIo.WriteMonoFloat(b, shaped.Samples, rate);
                Console.WriteLine($"  {name}: neutral={a}  shaped={b}");
            }
        } finally {
            kernel.Dispose();
        }
        Console.WriteLine("== K4a AB 素材（四参数各一 vs neutral）已生成 ==");
        return 0;
    }

    /// <summary>
    /// **K4a-2 · tension 增益重校准（1.5× → 3.0×）的 fresh 听感对照**：
    /// 只产 tension 一对（`k4a-ab-tension3x-{neutral,tension}.wav`），供所有者**只重听这一对**
    /// （其余三旋钮已在 K4a N6 签过）。真实音源、`tone` 与 `--k4a-ab` 同源（`ctx.Window`）、mod off。
    /// 中性臂 = 数学恒等（零代码路径）；tension 臂 = `tension=0.90`（与 `--k4a-ab` 同档）——
    /// 新全幅 ×3.0 ⇒ 该档最高 bin `1 + (0.9−0.5)·2·2.0 = ×2.6`（原 ×1.4）。
    /// </summary>
    public static int AbTension3x(Context ctx) {
        int rate = 44100;
        string artifacts = Path.Combine(ctx.Root, "artifacts");
        Directory.CreateDirectory(artifacts);
        var w = ctx.Window(rate);
        var tension = new FeatureParams(0.90, 0.5, 1.0, 0.5);
        var kernel = Harness.Create("harmonic", ctx.CfgFor(rate), ctx.Opt.Seed, w.Frames + 4, w.SpScale,
            Program.CliGain, ctx.Opt.AmpConvention == "sqrt");
        try {
            var shaper = new FeatureShaper();
            kernel.Reset();
            var neutral = Harness.RenderKernel(kernel, w, rate, true, 1, null, shaper, FeatureParams.Neutral);
            kernel.Reset();
            var shaped = Harness.RenderKernel(kernel, w, rate, true, 1, null, shaper, tension);
            string a = Path.Combine(artifacts, "k4a-ab-tension3x-neutral.wav");
            string b = Path.Combine(artifacts, "k4a-ab-tension3x-tension.wav");
            AudioIo.WriteMonoFloat(a, neutral.Samples, rate);
            AudioIo.WriteMonoFloat(b, shaped.Samples, rate);
            Console.WriteLine($"  tension3x: neutral={a}  tension={b}");
        } finally {
            kernel.Dispose();
        }
        Console.WriteLine("== K4a-2 tension3x AB 素材（tension=0.90 vs neutral）已生成 ==");
        return 0;
    }

    // ------------------------------------------- 裁K4a-1 §10 #2：特征层 ap dump（只增仪器）

    /// <summary>
    /// **裁K4a-1 · 步骤 1（仪器，只增）**：`--k4a-dump-frame-ap &lt;out-csv&gt;`。
    ///
    /// 对**同一** `--voicebank --lyric --tone` 输入（`ctx.Window`，与核渲染同源同一份特征），
    /// 以 breathiness = 0 / 0.25 / 0.5 / 0.75 / 1.0 五档各过一遍 <see cref="FeatureShaper.Shape"/>（其余三参数中性），
    /// 在 **Shaper 之后、核 `Push` 之前**逐帧读 `PFrame.Ap` ⇒ 输出 CSV（min/mean/max/p95 + 逐帧）。
    /// 同场附 `tension` / `gender` / `voicing` 对照行：tension/gender 只改 sp ⇒ **特征层 ap 不动**（阴性对照）；
    /// voicing 本义即改谐波/噪声比 ⇒ ap 随 kv 动（设计如此）。
    ///
    /// **为何用特征层而非输出分析**：输出 pyin/WORLD ap 估计在"弱非周期混合能量"（ap 0.017→~0.14）
    /// 读不出（实测 br=0.75 输出 ap 仍 0.017；br=1.0 直接判全清音 f0=0/ap=1.0）——即 R-31/D105 登记的
    /// "输出分析口径失效"。特征层直接读 Shaper 写进帧的 ap，判据不受估计器影响。
    /// </summary>
    public static int DumpFrameAp(Context ctx) {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        int rate = ctx.Opt.Rate;
        var w = ctx.Window(rate);
        int n = w.Frames, spSize = w.SpSize;
        int susStart = Math.Clamp(w.SustainStartOut, 0, n);

        string outPath = ctx.Opt.K4aDumpFrameAp!;
        if (!Path.IsPathRooted(outPath)) outPath = Path.Combine(ctx.Root, outPath);
        string? dir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // 五档 breathiness + 三参数对照（同场 dump；阴性对照证明"ap 只被 ap 通道改变"）
        var rows = new (string Channel, string Label, FeatureParams P)[] {
            ("breathiness", "0.00", new FeatureParams(0.5, 0.00, 1.0, 0.5)),
            ("breathiness", "0.25", new FeatureParams(0.5, 0.25, 1.0, 0.5)),
            ("breathiness", "0.50(neutral)", FeatureParams.Neutral),
            ("breathiness", "0.75", new FeatureParams(0.5, 0.75, 1.0, 0.5)),
            ("breathiness", "1.00", new FeatureParams(0.5, 1.00, 1.0, 0.5)),
            ("tension", "0.00", new FeatureParams(0.00, 0.5, 1.0, 0.5)),
            ("tension", "1.00", new FeatureParams(1.00, 0.5, 1.0, 0.5)),
            ("gender", "0.00", new FeatureParams(0.5, 0.5, 1.0, 0.00)),
            ("gender", "1.00", new FeatureParams(0.5, 0.5, 1.0, 1.00)),
            ("voicing", "0.00", new FeatureParams(0.5, 0.5, 0.00, 0.5)),
            ("voicing", "1.00(neutral)", FeatureParams.Neutral),
        };

        var shaper = new FeatureShaper();
        var csv = new StringBuilder();
        var console = new StringBuilder();
        var detail = new StringBuilder();
        csv.AppendLine("# K4a --k4a-dump-frame-ap：PFrame **特征层** ap dump（Shaper 之后 / 核 Push 之前）");
        csv.AppendLine($"# voicebank={ctx.VoicebankDir}");
        csv.AppendLine($"# lyric={(ctx.Opt.LyricFile != null ? ctx.Opt.LyricFile : ctx.Opt.Lyric)}  tone={ctx.Tone}  " +
                        $"rate={rate}  frames={n}  spSize={spSize}  sustainStart={susStart}");
        csv.AppendLine("# breathiness 目标式（voicing=1.0 中性时）：ap_out = clamp(ap_in + 0.25*2*(br-0.5), 0, 0.99)");
        csv.AppendLine("# kind,channel,value,region,n,ap_min,ap_mean,ap_max,ap_p95");
        console.AppendLine("# K4a breathiness 特征层 ap（Shaper 后 / Push 前；不依赖输出 pyin/ap）");
        console.AppendLine($"# voicebank={ctx.VoicebankDir}  lyric={(ctx.Opt.LyricFile != null ? ctx.Opt.LyricFile : ctx.Opt.Lyric)}  " +
                           $"tone={ctx.Tone}  frames={n}");
        detail.AppendLine("channel,value,frame,ap");

        foreach (var (channel, label, p) in rows) {
            var aps = new double[n];
            var frames = BuildFrames(w);      // 每次全新输入帧（避免跨档复用 Shaper 输出池）
            shaper.Shape(frames, p);
            for (int i = 0; i < n; i++) aps[i] = frames[i].Ap;

            var all = Stats(aps, 0, n);
            var sus = Stats(aps, susStart, n);
            csv.AppendLine(string.Format(ci, "summary,{0},{1},all,{2},{3:F5},{4:F5},{5:F5},{6:F5}",
                channel, label, all.N, all.Min, all.Mean, all.Max, all.P95));
            if (sus.N > 0 && susStart > 0)
                csv.AppendLine(string.Format(ci, "summary,{0},{1},sustain,{2},{3:F5},{4:F5},{5:F5},{6:F5}",
                    channel, label, sus.N, sus.Min, sus.Mean, sus.Max, sus.P95));
            for (int i = 0; i < n; i++)
                detail.AppendLine(string.Format(ci, "{0},{1},{2},{3:F5}", channel, label, i, aps[i]));

            if (channel == "breathiness")
                console.AppendLine(string.Format(ci,
                    "  br={0,-14} all[min/mean/max/p95]={1:F4}/{2:F4}/{3:F4}/{4:F4}" +
                    (sus.N > 0 && susStart > 0 ? "  sustain[mean]={5:F4}" : ""),
                    label, all.Min, all.Mean, all.Max, all.P95, sus.Mean));
        }

        csv.AppendLine();
        csv.AppendLine("# ---- 逐帧明细 ----");
        csv.Append(detail);
        File.WriteAllText(outPath, csv.ToString(), new UTF8Encoding(false));

        Console.WriteLine(console.ToString());
        Console.WriteLine($"== 特征层 ap dump 已写入 {outPath} ==");
        return 0;
    }

    /// <summary>从同一份 <see cref="SourceWindow"/> 造一列全新输入帧（与 <c>Harness.FillFrames</c> 同布局，mod = off）。</summary>
    static PFrame[] BuildFrames(SourceWindow w) {
        var frames = new PFrame[w.Frames];
        for (int f = 0; f < w.Frames; f++) {
            frames[f] = new PFrame {
                F0 = w.F0[f],
                Ap = w.Ap[f],
                FrameIndex = f,
                Sp = new ReadOnlyMemory<float>(w.Sp, f * w.SpSize, w.SpSize),
            };
        }
        return frames;
    }

    readonly record struct ApStats(int N, double Min, double Mean, double Max, double P95);

    static ApStats Stats(double[] ap, int from, int to) {
        int n = Math.Max(0, to - from);
        if (n == 0) return new ApStats(0, 0, 0, 0, 0);
        double min = double.PositiveInfinity, max = double.NegativeInfinity, sum = 0;
        var copy = new double[n];
        for (int i = 0; i < n; i++) {
            double v = ap[from + i];
            copy[i] = v;
            if (v < min) min = v;
            if (v > max) max = v;
            sum += v;
        }
        Array.Sort(copy);
        int idx = (int)Math.Floor(0.95 * (n - 1));
        return new ApStats(n, min, sum / n, max, copy[idx]);
    }
}
