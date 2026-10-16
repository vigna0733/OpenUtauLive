using OuLive.Render;
using OuLive.Synth;

namespace OuLive.SynthSpike;

/// <summary>
/// **K3bp-2 修复轮 · 阶段一离线复现仪器**（任务书：`A#4 466 Hz → 8 帧清音谷 → G#4 415 Hz` 两音链）。
///
/// 与 K3b/K3b-3 **同口径**构建"引擎实时接续段的离线等价物"：
///   · 逐音符帧链 = <see cref="NoteRenderer"/> → <see cref="SourceWindow.Build"/>（与实时同一份特征来源）；
///   · 边界 = <see cref="Transition.BuildChain"/>（与实时 <c>BeginNote</c> **逐位同式**，见 B1）；
///   · 核 = <c>harmonic</c> + **ampSqrt=true**（引擎 new 态口径，<c>SynthKernelState.AmpSqrt=true</c>）；
///   · morph 窗 = <c>WindowFloorMs</c>（缺省 80 ms = 8 帧 = K3b-3 定案 T12-160）。
/// 唯一可调：每音符别名 + 音高（用真实音源取真辅音头）、预卷、窗地板。
///
/// 输出：链信息 + morph 窗**逐帧源浊/清与合成 f0/ap** + 逐帧 RMS/ZCR/跳变（含窗外对照），并落盘 float32 mono wav。
/// </summary>
internal static class ReportK3bp {
    public static int Repro(string root) {
        var opt = Program.Opt;
        if (string.IsNullOrEmpty(opt.K3bpNotes))
            throw new ArgumentException("--k3bp-repro 需要 --k3bp-notes \"alias:tone,alias:tone\"");
        var (aliasA, toneA, aliasB, toneB) = ParseNotes(opt.K3bpNotes);
        double ms = opt.K3bpMs;
        int preroll = opt.K3bpPrerollFrames;
        double windowMs = opt.K3bpWindowMs;
        int rate = opt.Rate;

        var o = opt.Clone();
        o.Lyric = aliasA;
        o.Tone = toneA;
        var ctx = Program.PrepareWith(root, o);
        var cfg = ctx.CfgFor(rate);

        var n0 = MakeChain(ctx, aliasA, toneA, ms, preroll, rate);
        var n1 = MakeChain(ctx, aliasB, toneB, ms, preroll, rate);
        if (opt.K3bpConsMs >= 0)   // 诊断用：强制 HeadMap 的辅音目标时长（1:1 映射时全窗落在清音谷上）
            n1.Oto = new OtoTransFields(n1.Oto.OverlapMs, opt.K3bpConsMs, n1.Oto.CutoffMs);
        var trans = new Transition(new TransConfig { FrameMs = cfg.FrameMs, WindowFloorMs = windowMs });
        var chain = trans.BuildChain([n0, n1], out var info);

        Console.WriteLine("== K3bp-2 · 阶段一离线复现（A#→清音谷→G# 两音链，引擎实时接续同口径）==");
        Console.WriteLine($"  音源            {ctx.VoicebankDir}");
        Console.WriteLine($"  音符 A          tone={toneA}（{MusicMath.ToneToFreq(toneA):F2} Hz）别名 \"{n0.Alias}\"  " +
                          $"帧数={n0.Frames.Length}  oto: ovl={n0.Oto.OverlapMs:F0} cons={n0.Oto.ConsonantMs:F0} cutoff={n0.Oto.CutoffMs:F0}");
        Console.WriteLine($"  音符 B          tone={toneB}（{MusicMath.ToneToFreq(toneB):F2} Hz）别名 \"{n1.Alias}\"  " +
                          $"帧数={n1.Frames.Length}  oto: ovl={n1.Oto.OverlapMs:F0} cons={n1.Oto.ConsonantMs:F0} cutoff={n1.Oto.CutoffMs:F0}");
        Console.WriteLine($"  配置            每音 {ms:F0} ms｜预卷 {preroll} 帧（{preroll * cfg.FrameMs:F0} ms）｜" +
                          $"窗地板 {windowMs:F0} ms = W 上限｜ampSqrt=true（引擎口径）");
        Console.WriteLine($"  合成链          {info.TotalFrames} 帧（{info.TotalFrames * cfg.FrameMs:F0} ms）");
        foreach (var seg in info.Segments)
            Console.WriteLine($"    段 {seg.Kind,-5} 音符{seg.NoteIndex} 起 {seg.Start,4} 帧 × {seg.Frames,4} 帧");
        foreach (var (s, e) in info.MorphWindows) {
            int w = e - s;
            Console.WriteLine($"  **morph 窗**    [{s},{e}) = W {w} 帧 = {w * cfg.FrameMs:F0} ms");
        }

        // ---- morph 窗逐帧源浊/清 + 合成 f0/ap（诊断核心）
        int w0 = info.MorphWindows.Count > 0 ? info.MorphWindows[0].End - info.MorphWindows[0].Start : 0;
        int mstart = info.MorphWindows.Count > 0 ? info.MorphWindows[0].Start : 0;
        if (trans.Log.Count > 0 && w0 > 0) {
            var mlg = trans.Log[0];
            Console.WriteLine("  --- morph 窗逐帧（源 prev/next 浊清 → 合成）：j | prevF0 | nextF0 | 两端都浊 | 合成F0 | 合成Ap ---");
            for (int j = 0; j < w0; j++) {
                double pf = n0.Frames[mlg.PrevIndex[j]].F0;
                double nf = n1.Frames[mlg.NextIndex[j]].F0;
                bool bothV = pf > SynthConstants.VoicedF0Floor && nf > SynthConstants.VoicedF0Floor;
                Console.WriteLine($"    j={j}  prev={pf,7:F1}  next={nf,7:F1}  bothVoiced={(bothV ? "Y" : "n")}  " +
                                  $"合成F0={chain[mstart + j].F0,8:F2}  Ap={chain[mstart + j].Ap:F3}");
            }
        }

        // ---- 音符 B 头部源帧的浊/清分布（清音谷长度）
        int firstVoiced = -1;
        for (int f = 0; f < n1.Frames.Length && f < 16; f++)
            if (n1.Frames[f].F0 > SynthConstants.VoicedF0Floor) { firstVoiced = f; break; }
        Console.Write("  音符 B 头部 16 帧 f0：");
        for (int f = 0; f < Math.Min(16, n1.Frames.Length); f++)
            Console.Write(n1.Frames[f].F0 > SynthConstants.VoicedF0Floor ? "V" : "-");
        Console.WriteLine($"（首个浊音帧={firstVoiced}）");
        Console.WriteLine("  音符 B 头部 16 帧（f0 / ap）：");
        for (int f = 0; f < Math.Min(16, n1.Frames.Length); f++)
            Console.WriteLine($"    B[{f,2}] f0={n1.Frames[f].F0,7:F1}  ap={n1.Frames[f].Ap:F3}");

        // ---- 合成链在窗/体交界附近的**声明** f0/ap（真实喂给核的帧）
        Console.WriteLine("  合成链 [窗−4, 窗+6) 的声明 f0/ap（←窗内 = morph，其余 = 音符B本体）：");
        for (int i = Math.Max(0, mstart - 4); i < Math.Min(chain.Length, mstart + w0 + 6); i++)
            Console.WriteLine($"    chain[{i,3}] f0={chain[i].F0,8:F2}  ap={chain[i].Ap:F3}  FrameIndex={chain[i].FrameIndex}" +
                              (i >= mstart && i < mstart + w0 ? "   ←窗内" : ""));

        // ---- 离线渲染（引擎口径 ampSqrt=true）
        var kernel = Harness.Create("harmonic", cfg, opt.Seed, chain.Length + 4, 1.0, Program.CliGain, true);
        var st = Harness.RenderChain(kernel, chain, cfg.HopSize, rate, whole: true, 1, null);
        kernel.Dispose();

        string outPath = string.IsNullOrEmpty(opt.Out) ? Path.Combine(root, "artifacts", "k3bp2-repro.wav") : opt.Out;
        if (!Path.IsPathRooted(outPath)) outPath = Path.Combine(root, outPath);
        AudioIo.WriteMonoFloat(outPath, st.Samples, rate);

        // ---- 逐帧 RMS/ZCR/跳变（窗外对照 + 窗内细节）
        int frameCount = st.Samples.Length / cfg.HopSize;
        var rms = new double[frameCount];
        var zcr = new double[frameCount];
        var jump = new double[frameCount];
        for (int i = 0; i < frameCount; i++) {
            int s0 = i * cfg.HopSize;
            double acc = 0; int zc = 0; double mj = 0; double prev = st.Samples[s0];
            for (int k = 0; k < cfg.HopSize; k++) {
                double v = st.Samples[s0 + k];
                acc += v * v;
                if (k > 0 && Math.Sign(v) != Math.Sign(prev)) zc++;
                double d = Math.Abs(v - prev); if (d > mj) mj = d;
                prev = v;
            }
            rms[i] = Math.Sqrt(acc / cfg.HopSize);
            zcr[i] = zc / (double)cfg.HopSize;
            jump[i] = mj;
        }
        int lo = Math.Max(0, mstart - 6), hi = Math.Min(frameCount, mstart + w0 + 6);
        Console.WriteLine("  --- 逐帧 RMS/ZCR/跳变（morph 窗 ±6 帧）---");
        Console.WriteLine("      帧    t/ms      RMS       ZCR    跳变");
        for (int i = lo; i < hi; i++)
            Console.WriteLine($"    {i,4}  {i * 10,5}  {rms[i]:F5}  {zcr[i]:F3}  {jump[i]:F4}" +
                              (i >= mstart && i < mstart + w0 ? "   ←窗内" : ""));
        int peakAt = 0;
        for (int i = 0; i < frameCount; i++) if (rms[i] > rms[peakAt]) peakAt = i;
        double med = Median(rms);
        Console.WriteLine($"  帧 RMS：峰值 {rms[peakAt]:F5} @帧 {peakAt}（t={peakAt * 10} ms）｜" +
                          $"全链中位 {med:F5}｜峰值/中位 = {rms[peakAt] / Math.Max(1e-9, med):F2}×");
        Console.WriteLine($"  输出            {outPath}");
        Console.WriteLine($"  sha256(样本字节) {st.Sha}");
        return 0;
    }

    static (string, int, string, int) ParseNotes(string spec) {
        var parts = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2) throw new ArgumentException("--k3bp-notes 需要恰好两音符：\"alias:tone,alias:tone\"");
        (string, int) One(string p) {
            int c = p.LastIndexOf(':');
            if (c <= 0) throw new ArgumentException($"音符规格应形如 alias:tone（收到 \"{p}\"）");
            return (p[..c], int.Parse(p[(c + 1)..]));
        }
        var a = One(parts[0]);
        var b = One(parts[1]);
        return (a.Item1, a.Item2, b.Item1, b.Item2);
    }

    static Transition.NoteChain MakeChain(Context ctx, string alias, int tone, double ms, int preroll, int rate) {
        var entry = ctx.Bank.Lookup(alias, tone)
                    ?? throw new InvalidOperationException($"音源里找不到别名 \"{alias}\"（tone={tone}）");
        var cfg = ctx.CfgFor(rate);
        double endMs = entry.CutoffMs > 0 ? -entry.CutoffMs : -entry.CutoffMs + entry.OffsetMs;
        var spec = new NoteSpec {
            Tone = tone, LengthMs = ms, OffsetMs = entry.OffsetMs, EndMs = endMs,
            ConsonantMs = entry.ConsonantMs, PreutteranceMs = entry.PreutteranceMs,
            Velocity = 1.0, Gain = ctx.Spec.Gain, PrerollFrames = preroll,
        };
        var analyzed = ctx.AnalyzedForWav(ctx.Bank.WavPathOf(entry), rate);
        var rend = new NoteRenderer(analyzed, cfg, spec);
        var w = SourceWindow.Build(rend, cfg, rend.SustainRegion, analyzed.Sp);
        var frames = new PFrame[w.Frames];
        for (int f = 0; f < w.Frames; f++) {
            frames[f] = new PFrame {
                F0 = w.F0[f], Ap = w.Ap[f], FrameIndex = f,
                Sp = new ReadOnlyMemory<float>(w.Sp, f * w.SpSize, w.SpSize),
            };
        }
        return new Transition.NoteChain {
            Tone = tone, NominalF0 = MusicMath.ToneToFreq(tone), Frames = frames,
            Oto = new OtoTransFields(entry.OverlapMs, entry.ConsonantMs, entry.CutoffMs),
            Alias = entry.Alias,
        };
    }

    static double Median(double[] v) {
        var c = (double[])v.Clone();
        Array.Sort(c);
        return c.Length > 0 ? c[c.Length / 2] : 0;
    }
}
