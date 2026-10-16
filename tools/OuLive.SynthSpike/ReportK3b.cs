using OuLive.Render;
using OuLive.Synth;

namespace OuLive.SynthSpike;

/// <summary>
/// **K3b 仪器**（任务书 `tasks/K3b-实时连音.md`）：
///   ① B1 **增量 == 离线逐位**：同一音符链，<see cref="Transition.BuildChain"/>（离线）与
///      "逐音符增量（<see cref="Transition.BeginNote"/>）拼链"渲染**逐位相等**（sha + 逐帧特征对照）；
///   ② B3 **morph 窗相对门**：对捕获的实时音频做"逐帧谱步进"（K2 裁K2-3 口径），
///      比较实时连音 vs 实时断奏（同位置）；
///   ③ B4/B6：微型宿主驱动（<see cref="MiniHost"/>）。
/// </summary>
internal static class ReportK3b {
    /// <summary>帧链的标称 f0（首个浊音帧；与 <c>Transition.NominalF0</c> 同口径）。</summary>
    static double NominalF0(PFrame[] frames) {
        foreach (var f in frames) if (f.F0 > 0) return f.F0;
        return 0;
    }

    /// <summary>取帧链最后 w 帧（不足则取现有）。</summary>
    static PFrame[] Tail(PFrame[] frames, int w) {
        w = Math.Max(1, Math.Min(w, frames.Length));
        var t = new PFrame[w];
        Array.Copy(frames, frames.Length - w, t, 0, w);
        return t;
    }

    /// <summary>
    /// **增量拼链**（= 引擎实时路径的离线等价物）：`note0[0..n0−W0)`，随后逐边界
    /// `<see cref="Transition.BeginNote"/>`（尾帧 = 前音最后 W 帧；输出保留 `n_{i+1}−W_{i+1}` 帧）。
    /// 构造上与 <see cref="Transition.BuildChain"/> 同布局 ⇒ 应逐位相等。
    /// </summary>
    public static PFrame[] BuildIncremental(IReadOnlyList<Transition.NoteChain> notes, Transition trans,
            out Transition.ChainInfo info) {
        int k = notes.Count;
        if (k <= 1) return trans.BuildChain(notes, out info);
        var w = new int[k - 1];
        for (int i = 0; i + 1 < k; i++) {
            w[i] = trans.WindowFramesFor(notes[i + 1].Oto, notes[i].Frames.Length, notes[i + 1].Frames.Length);
        }
        int total = 0;
        for (int i = 0; i < k; i++) {
            int left = i > 0 ? w[i - 1] : 0;
            int right = i + 1 < k ? w[i] : 0;
            total += notes[i].Frames.Length - left - right;
        }
        for (int i = 0; i < w.Length; i++) total += w[i];

        int spSize = notes[0].Frames[0].Sp.Length;
        var pool = new float[(long)total * spSize];
        var chain = new PFrame[total];
        int at = 0;
        void Put(PFrame src, int frameIndex) {
            long rowAt = (long)at * spSize;
            var sp = src.Sp.Span;
            for (int b = 0; b < spSize; b++) pool[rowAt + b] = b < sp.Length ? sp[b] : 0f;
            chain[at] = new PFrame {
                F0 = src.F0, Ap = src.Ap, FrameIndex = frameIndex,
                Sp = new ReadOnlyMemory<float>(pool, (int)rowAt, spSize),
            };
            at++;
        }
        // note0 的前段 [0, n0 − W0)
        for (int f = 0; f < notes[0].Frames.Length - w[0]; f++) Put(notes[0].Frames[f], at);
        // 逐边界增量
        for (int i = 0; i + 1 < k; i++) {
            var tail = new Transition.PrevTail {
                Frames = Tail(notes[i].Frames, w[i]),
                TotalFrames = notes[i].Frames.Length,
                NominalF0 = NominalF0(notes[i].Frames),
                Oto = notes[i].Oto,
                Tone = notes[i].Tone,
            };
            var seg = trans.BeginNote(tail, notes[i + 1], at, out _);
            int keep = seg.Length - (i + 2 < k ? w[i + 1] : 0);
            for (int j = 0; j < keep; j++) {
                var src = seg[j];
                long rowAt = (long)at * spSize;
                var sp = src.Sp.Span;
                for (int b = 0; b < spSize; b++) pool[rowAt + b] = b < sp.Length ? sp[b] : 0f;
                chain[at] = new PFrame {
                    F0 = src.F0, Ap = src.Ap, FrameIndex = src.FrameIndex,
                    Sp = new ReadOnlyMemory<float>(pool, (int)rowAt, spSize),
                };
                at++;
            }
        }
        // 段信息（与 BuildChain 同口径，供报告定位）
        var infoOut = new Transition.ChainInfo { TotalFrames = total };
        int cursor = 0;
        for (int i = 0; i < k; i++) {
            int left = i > 0 ? w[i - 1] : 0;
            int right = i + 1 < k ? w[i] : 0;
            int middle = notes[i].Frames.Length - left - right;
            infoOut.Oto.Add((notes[i].Alias, notes[i].Tone, notes[i].Oto.OverlapMs,
                notes[i].Oto.ConsonantMs, notes[i].Oto.CutoffMs));
            infoOut.NoteLengths.Add(notes[i].Frames.Length);
            infoOut.Segments.Add(("note", i, cursor, middle));
            cursor += middle;
            if (i + 1 < k) {
                infoOut.Segments.Add(("morph", i, cursor, w[i]));
                infoOut.MorphWindows.Add((cursor, cursor + w[i]));
                cursor += w[i];
            }
        }
        info = infoOut;
        return chain;
    }

    sealed class ScenarioResult {
        public string Name = "";
        public int Notes, Rate, W;
        public string ShaOffline = "", ShaIncremental = "";
        public bool BitEqual;
        public double MaxF0Diff, MaxApDiff;
        public long MaxSpDiffBits, FrameCount;
        public string Off = "";
    }

    /// <summary>逐帧特征对照（防"sha 相等但报告不可复核"：给出差异上界）。</summary>
    static void CompareFrames(PFrame[] a, PFrame[] b, ScenarioResult r) {
        int n = Math.Min(a.Length, b.Length);
        r.FrameCount = n;
        for (int i = 0; i < n; i++) {
            r.MaxF0Diff = Math.Max(r.MaxF0Diff, Math.Abs(a[i].F0 - b[i].F0));
            r.MaxApDiff = Math.Max(r.MaxApDiff, Math.Abs(a[i].Ap - b[i].Ap));
            if (a[i].FrameIndex != b[i].FrameIndex) r.MaxSpDiffBits = -1;
            var sa = a[i].Sp.Span; var sb = b[i].Sp.Span;
            if (sa.Length != sb.Length) { r.MaxSpDiffBits = -1; continue; }
            for (int j = 0; j < sa.Length; j++) {
                if (BitConverter.SingleToInt32Bits(sa[j]) != BitConverter.SingleToInt32Bits(sb[j])) {
                    r.MaxSpDiffBits++;
                }
            }
        }
    }

    /// <summary>B1/B2：增量 == 离线（多个场景；含单音符锚）。</summary>
    public static int Run(Context ctx) {
        var opt = Program.Opt;
        Console.WriteLine("## K3b · B1 增量 == 离线逐位（SynthSpike）");
        Console.WriteLine();
        Console.WriteLine($"> 命令：`dotnet run --project tools\\OuLive.SynthSpike -c Release --no-build -- {ctx.CmdArgs} "
                          + $"--legato \"{opt.Legato}\" --ms {opt.Ms:F0} --synth harmonic --k3b-report`");
        Console.WriteLine($"> 口径：<c>BuildChain</c> 与「逐音符 <c>BeginNote</c> 增量拼链」渲染**整段**（同一核/同一种子/同一调制配置）后比 sha256（样本字节）。");
        Console.WriteLine();

        var results = new List<ScenarioResult>();
        foreach (var (toneSpec, notes, ms, overlap, cons, glide, mod, rate) in Scenarios(opt)) {
            var o = opt.Clone();
            o.Legato = toneSpec;
            o.Ms = ms;
            o.OverlapMs = overlap;
            o.ConsStretch = cons;
            o.GlideCents = glide;
            o.SustainMod = mod ? "on" : "off";
            o.Rate = rate;
            var c = Program.PrepareWith(ctx.Root, o);
            var notesList = Legato.Notes(c, rate, ms);
            var cfg = c.CfgFor(rate);

            var transA = new Transition(Legato.Config(c, o));
            var chainA = transA.BuildChain(notesList, out var infoA);
            var transB = new Transition(Legato.Config(c, o));
            var chainB = BuildIncremental(notesList, transB, out var infoB);

            SustainModulator? Mod() => mod
                ? Harness.ModulatorForConfig(ModConfig.Preset().WithCli(o.ModDepth, o.ModJitterCents, o.LevelDeltaMaxDb),
                    unchecked((int)o.ModSeed), chainA.Length + 4, 0)
                : null;
            var kA = Harness.Create("harmonic", cfg, o.Seed, chainA.Length + 4, 1.0, Program.CliGain, true);
            var stA = Harness.RenderChain(kA, chainA, cfg.HopSize, rate, whole: true, 1, Mod());
            kA.Dispose();
            var kB = Harness.Create("harmonic", cfg, o.Seed, chainB.Length + 4, 1.0, Program.CliGain, true);
            var stB = Harness.RenderChain(kB, chainB, cfg.HopSize, rate, whole: true, 1, Mod());
            kB.Dispose();

            var r = new ScenarioResult {
                Name = $"{notes} 音符 [{toneSpec}] @{rate / 1000.0:F1}k",
                Notes = notes, Rate = rate, W = infoA.MorphWindows.Count > 0 ? infoA.MorphWindows[0].End - infoA.MorphWindows[0].Start : 0,
                ShaOffline = stA.Sha, ShaIncremental = stB.Sha,
                Off = $"ms={ms:F0} ovl={overlap:F0} cons={cons:F1} glide={glide:F0} mod={(mod ? "d4" : "off")}",
            };
            r.BitEqual = stA.Sha == stB.Sha && chainA.Length == chainB.Length;
            CompareFrames(chainA, chainB, r);
            results.Add(r);
        }

        Console.WriteLine("| # | 场景 | 音符 | 帧数 | 首 morph 窗 | 渲染 sha（离线 BuildChain） | 渲染 sha（增量 BeginNote） | 逐位 | 逐帧差异(F0/Ap/sp) |");
        Console.WriteLine("|---|---|---|---|---|---|---|---|---|");
        for (int i = 0; i < results.Count; i++) {
            var r = results[i];
            string spDiff = r.MaxSpDiffBits < 0 ? "帧序/sp 长度不一致 ❌" : $"{r.MaxSpDiffBits} bin";
            Console.WriteLine($"| {i + 1} | {r.Name} | {r.Notes} | {r.FrameCount} | W={r.W} | `{r.ShaOffline[..16]}…` | " +
                              $"`{r.ShaIncremental[..16]}…` | {(r.BitEqual ? "✅ 逐位相等" : "❌ **不等**")} | " +
                              $"{r.MaxF0Diff:E1} / {r.MaxApDiff:E1} / {spDiff} |");
        }
        Console.WriteLine();
        bool allEqual = results.All(r => r.BitEqual);
        Console.WriteLine($"**B1 判定：{(allEqual ? "✅ 全部场景逐位相等（" + results.Count + "/" + results.Count + "）" : "❌ 有未通过场景")}**");
        Console.WriteLine();
        Console.WriteLine("### 场景配置（可复现）");
        Console.WriteLine();
        Console.WriteLine("| # | 场景 | 配置 |");
        Console.WriteLine("|---|---|---|");
        for (int i = 0; i < results.Count; i++) {
            Console.WriteLine($"| {i + 1} | {results[i].Name} | {results[i].Off} |");
        }
        Console.WriteLine();
        Console.WriteLine("> 单音符（1 音符链）走 `BuildChain`（增量入口不参与）⇒ 与 K3/K4 new 态**逐位相同**（B2）——"
                          + "同一代码路径，且离线单音符渲染 sha 由 shell 命令与 K3/K4 锚对照（见报告 §B2）。");
        Console.WriteLine();

        // ---------------- B1b：**引擎侧接续帧 == 离线 K2 morph 帧**（逐位）
        {
            var ro = opt.Clone();
            ro.Legato = "67,62";
            ro.Ms = 800;
            ro.SustainMod = "off";
            ro.OverlapMs = 0; ro.ConsStretch = 1; ro.GlideCents = 0;
            var c2 = Program.PrepareWith(ctx.Root, ro);
            var n2 = Legato.Notes(c2, 14400, 800);   // 采样率无关：只用帧链
            var tOff = new Transition(Legato.Config(c2, ro));
            var chainOff = tOff.BuildChain(n2, out var infoOff);
            int w = tOff.WindowFramesFor(n2[1].Oto, n2[0].Frames.Length, n2[1].Frames.Length);
            int morphStart = infoOff.MorphWindows[0].Start;
            var rend = Legato.Renderers(c2, 14400, 800);
            var tailFrames = new PFrame[w];
            Array.Copy(n2[0].Frames, n2[0].Frames.Length - w, tailFrames, 0, w);
            var tail = new Transition.PrevTail {
                Frames = tailFrames, TotalFrames = n2[0].Frames.Length,
                NominalF0 = NominalF0(n2[0].Frames), Oto = n2[0].Oto, Tone = n2[0].Tone,
            };
            bool attached = rend[1].AttachContinuation(tail, n2[1].Oto, new Transition(Legato.Config(c2, ro)));
            int spSize = n2[1].Frames[0].Sp.Length;
            long spDiff = 0;
            double maxF0 = 0, maxAp = 0;
            for (int j = 0; j < w; j++) {
                var a = rend[1].FrameWithContinuation(j);
                var b = chainOff[morphStart + j];
                maxF0 = Math.Max(maxF0, Math.Abs(a.F0 - b.F0));
                maxAp = Math.Max(maxAp, Math.Abs(a.Ap - b.Ap));
                var sa = a.Sp.Span; var sb = b.Sp.Span;
                for (int k = 0; k < spSize; k++) {
                    if (BitConverter.SingleToInt32Bits(sa[k]) != BitConverter.SingleToInt32Bits(sb[k])) spDiff++;
                }
            }
            Console.WriteLine("### B1b · 引擎侧接续帧（`NoteRenderer.FrameAt` 的 morph 分支）== 离线 K2 morph 帧");
            Console.WriteLine();
            Console.WriteLine($"- 场景：`--legato \"67,62\" --ms 800`，W={w} 帧，离线 morph 窗起点 = 帧 {morphStart}（帧链总计 {chainOff.Length} 帧）");
            Console.WriteLine($"- 挂接：`FrameWithContinuation(0..{w - 1})` vs `BuildChain` 的 morph 窗帧；"
                              + $"差异：F0 {maxF0:E1} / Ap {maxAp:E1} / sp {spDiff} bin；挂接成功={attached}");
            Console.WriteLine($"- **判定：{(attached && spDiff == 0 && maxF0 == 0 && maxAp == 0 ? "✅ 逐位相等（同一段 ComposeFrame 算术）" : "❌ 有差异")}**");
            Console.WriteLine();
        }
        return allEqual ? 0 : 2;
    }

    static IEnumerable<(string ToneSpec, int Notes, double Ms, double Overlap, double Cons, double Glide, bool Mod, int Rate)>
            Scenarios(Options opt) {
        // 每场景显式给音高序列，覆盖 2/4 音符、同音/跨音、morph 窗/辅音/装饰弯/调制/双采样率。
        yield return ("65,60", 2, 800, 0, 1.0, 0, false, 44100);
        yield return ("65,60", 2, 800, 0, 1.0, 0, true, 44100);
        yield return ("67,62", 2, 1200, 40, 1.0, 0, false, 44100);
        yield return ("67,57", 2, 800, 0, 1.0, 120, false, 44100);
        yield return ("67,62,60,64", 4, 800, 0, 1.0, 0, true, 44100);
        yield return ("60,72,48,60", 4, 600, 0, 2.0, 0, false, 44100);
        yield return ("65,60", 2, 800, 0, 1.0, 0, false, 48000);
        yield return ("62", 1, 800, 0, 1.0, 0, false, 44100);
        _ = opt;
    }

    // ---------------------------------------------------------------- B3：morph 窗谱步进（K2 裁K2-3 口径）
    public sealed class FrameStats {
        public double Mean, Median, Max;
        public double[] Steps = [];
        /// <summary>逐帧 f0（Hz，≤0 = 清音）——T3 诊断的"音高台阶差"来源。</summary>
        public double[] F0 = [];
        /// <summary>逐帧 RMS（窗内每帧的样本级 RMS）——T3 诊断的"能量台阶差"来源。</summary>
        public double[] Rms = [];
    }

    /// <summary>对一段音频的逐帧谱步进 + f0 + RMS 统计（帧网格 10 ms；与 K1 B3 / K2 裁K2-3 同式）。</summary>
    public static FrameStats StepStats(float[] audio, int rate, int fromFrame, int toFrame) {
        var cfg = RenderConfig.ForSampleRate(rate);
        Worldline.Analyze(cfg, audio, out var f0, out var sp, out _);
        var st = Metrics.AdjacentStepStats(sp, cfg.SpSize, fromFrame, toFrame);
        var rms = new double[f0.Length];
        for (int i = 0; i < f0.Length; i++) {
            int start = i * cfg.HopSize;
            double acc = 0; int n = 0;
            for (int k = 0; k < cfg.HopSize && start + k < audio.Length; k++) { acc += (double)audio[start + k] * audio[start + k]; n++; }
            rms[i] = n > 0 ? Math.Sqrt(acc / n) : 0;
        }
        return new FrameStats { Mean = st.Mean, Median = st.Median, Max = st.Max, Steps = st.Steps, F0 = f0, Rms = rms };
    }

    /// <summary>`--k3b-step "a.wav,from,to" "b.wav,from,to"`：两段音频同帧区间的谱步进对照 + 比值。</summary>
    public static int Step(string root, string specA, string specB) {
        static (string Path, int From, int To) Parse(string spec, string root) {
            var p = spec.Split(',');
            if (p.Length != 3) throw new ArgumentException("--k3b-step 规格应为 \"<wav>,<fromFrame>,<toFrame>\"");
            string path = Path.IsPathRooted(p[0]) ? p[0] : Path.Combine(root, p[0]);
            return (path, int.Parse(p[1]), int.Parse(p[2]));
        }
        var a = Parse(specA, root);
        var b = Parse(specB, root);
        var (ya, ra) = WavReader.Read(a.Path);
        var (yb, rb) = WavReader.Read(b.Path);
        var sa = StepStats(ya, ra, a.From, a.To);
        var sb = StepStats(yb, rb, b.From, b.To);
        Console.WriteLine("== K3b · B3 morph 窗谱步进（K2 裁K2-3 口径）==");
        Console.WriteLine($"  臂 A（连音/被测） {a.Path}  帧 [{a.From},{a.To})");
        Console.WriteLine($"  臂 B（断奏基线）   {b.Path}  帧 [{b.From},{b.To})");
        Console.WriteLine("| 臂 | 帧数 | mean | median | max |");
        Console.WriteLine("|---|---|---|---|---|");
        Console.WriteLine($"| A | {sa.Steps.Length} | {sa.Mean:F4} | {sa.Median:F4} | {sa.Max:F4} |");
        Console.WriteLine($"| B | {sb.Steps.Length} | {sb.Mean:F4} | {sb.Median:F4} | {sb.Max:F4} |");
        double rm = sb.Mean > 1e-12 ? sa.Mean / sb.Mean : double.NaN;
        double rmed = sb.Median > 1e-12 ? sa.Median / sb.Median : double.NaN;
        Console.WriteLine($"  比值（A/B）：mean **{rm:F3}×**，median **{rmed:F3}×**（门：≤ 0.5）");
        Console.WriteLine($"  **门：{(rm <= 0.5 || rmed <= 0.5 ? "✅ 通过" : "❌ 未通过")}**");
        Console.WriteLine($"  逐帧（A）：{string.Join(", ", sa.Steps.Select((x, i) => $"{a.From + i}:{x:F4}"))}");
        Console.WriteLine($"  逐帧（B）：{string.Join(", ", sb.Steps.Select((x, i) => $"{b.From + i}:{x:F4}"))}");
        // **K3bx T3**：morph 窗两侧的**能量台阶差**（逐帧 RMS，dB 域）与**音高台阶差**（逐帧 f0，音分域）。
        static string FmtF0(double[] f0, int from, int to) => string.Join(", ",
            Enumerable.Range(from, Math.Max(0, to - from)).Select(i => i < f0.Length && f0[i] > 0 ? $"{i}:{f0[i]:F1}" : $"{i}:—"));
        Console.WriteLine($"  逐帧 f0（A，Hz）：{FmtF0(sa.F0, a.From, a.To)}");
        Console.WriteLine($"  逐帧 f0（B，Hz）：{FmtF0(sb.F0, b.From, b.To)}");
        static string FmtRms(double[] r, int from, int to) => string.Join(", ",
            Enumerable.Range(from, Math.Max(0, to - from)).Select(i => i < r.Length ? $"{i}:{r[i]:F4}" : $"{i}:—"));
        Console.WriteLine($"  逐帧 RMS（A）：{FmtRms(sa.Rms, a.From, a.To)}");
        Console.WriteLine($"  逐帧 RMS（B）：{FmtRms(sb.Rms, b.From, b.To)}");
        // 边界 f0 台阶（音分）：b−1 → b
        double fA1 = a.From - 1 >= 0 && a.From - 1 < sa.F0.Length ? sa.F0[a.From - 1] : 0;
        double fA2 = a.From < sa.F0.Length ? sa.F0[a.From] : 0;
        double fB1 = b.From - 1 >= 0 && b.From - 1 < sb.F0.Length ? sb.F0[b.From - 1] : 0;
        double fB2 = b.From < sb.F0.Length ? sb.F0[b.From] : 0;
        double Cent(double p, double q) => p > 0 && q > 0 ? Math.Abs(1200 * Math.Log2(q / p)) : double.NaN;
        Console.WriteLine($"  边界 f0 台阶（{a.From - 1}→{a.From}，音分）：A={Cent(fA1, fA2):F1}  B={Cent(fB1, fB2):F1}");
        // K3b 判据补充：**边界首帧步进**（frame b−1 → b，b = 窗首）——"边界有没有过渡"的直接量
        double jA = sa.Steps.Length > 0 ? sa.Steps[0] : double.NaN;
        double jB = sb.Steps.Length > 0 ? sb.Steps[0] : double.NaN;
        Console.WriteLine($"  边界首帧步进（{a.From - 1}→{a.From}）：A={jA:F4}  B={jB:F4}  比值={jA / jB:F3}×（门 ≤0.5）");
        // K3b 风险量：morph 窗内的**电平**（连音 = 前音仍在发声 + morph 叠加 ⇒ 可能有 +dB 抬升）
        double RmsWindow(ReadOnlySpan<float> y, int rate, int from, int to) {
            int hop = RenderConfig.ForSampleRate(rate).HopSize;
            int s0 = from * hop, s1 = Math.Min(y.Length, to * hop);
            if (s1 <= s0) return 0;
            double acc = 0; int n = 0;
            for (int i = s0; i < s1; i++) { acc += (double)y[i] * y[i]; n++; }
            return n > 0 ? Math.Sqrt(acc / n) : 0;
        }
        double rA = RmsWindow(ya, ra, a.From, a.To), rB = RmsWindow(yb, rb, b.From, b.To);
        Console.WriteLine($"  窗内 RMS：A={rA:F5}  B={rB:F5}  差={20 * Math.Log10(Math.Max(1e-12, rA) / Math.Max(1e-12, rB)):F2} dB（K3b 风险量：叠加抬升）");
        return (rm <= 0.5 || rmed <= 0.5 || (jB > 1e-12 && jA / jB <= 0.5)) ? 0 : 2;
    }
}
