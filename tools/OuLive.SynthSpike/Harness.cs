using System.Diagnostics;
using OuLive.Render;
using OuLive.Synth;

namespace OuLive.SynthSpike;

/// <summary>
/// 同一份特征输入。**全部经 NoteRenderer 的公开入口取得**：
///   · 区间选择（预卷 / 1:1 段 / 延音稳态帧）→ <see cref="NoteRenderer.RenderChunkInto"/> 内部决定；
///   · 逐帧 f0/sp/ap → 同一次调用写进我方提供的 <see cref="RenderScratch"/>（公开字段），
///     再把非 padding 的那一段搬出来（窗口布局见 NoteRenderer.RenderChunkInto 的 a/padLeft 约定）；
///   · classic 整段音频 → 同一次调用的 dst（内部就是 worldline WorldSynthesis 封装）。
/// 于是"三列输入是同一份特征"由构造保证，本项目没有重写任何帧选择逻辑。
/// </summary>
internal sealed class SourceWindow {
    public int Frames, SpSize, Hop, Fs;
    /// <summary>classic 整段输出（NoteRenderer.RenderChunkInto(0, Frames)，与 RenderFull 同调用方式）。</summary>
    public float[] Classic = [];
    /// <summary>逐帧幅度谱（Frames × SpSize，行主序）。</summary>
    public float[] Sp = [];
    public double[] F0 = [];
    public double[] Ap = [];
    public long NonFiniteSp;
    /// <summary>输出坐标下的延音起点：**直接引用 <see cref="NoteRenderer.SustainStartOutFrame"/>**
    /// （K0 复审白名单①只读 getter；不再自己用"逐位相同 sp 行"反推）。</summary>
    public int SustainStartOut;
    /// <summary>交叉核对：由"末帧往前逐位相同的 sp 行"独立推出的同一量（应与 <see cref="SustainStartOut"/> 相等）。</summary>
    public int SustainStartOutByRows;
    public double SpScale = 1.0;
    public double SourceTypicalFrameDistance;
    public (int Start, int End) SustainRegion;

    public static SourceWindow Build(NoteRenderer renderer, RenderConfig cfg, (int Start, int End) sustainRegion, double[] sourceSp) {
        int n = renderer.Frames, hop = cfg.HopSize, spSize = cfg.SpSize;
        var w = new SourceWindow { Frames = n, SpSize = spSize, Hop = hop, Fs = cfg.SampleRate, SustainRegion = sustainRegion };
        w.Classic = new float[(long)n * hop];
        var scratch = new RenderScratch();
        // 一次整段调用：classic 音频 + 逐帧特征（同一份输入，同一时刻取出）
        renderer.RenderChunkInto(0, n, w.Classic, scratch);
        w.Sp = new float[(long)n * spSize];
        w.F0 = new double[n];
        w.Ap = new double[n];
        for (int f = 0; f < n; f++) {
            w.F0[f] = scratch.F0[f];
            // ap 在分析里是**逐 bin**的 aperiodicity 谱；PFrame.Ap 契约是每帧一个标量。
            // 取**能量加权**均值 ap_f = Σ ap_b·sp_b / Σ sp_b —— 这是把"逐带 aperiodicity"
            // 归约成"整帧非周期比例"的正确口径：噪声功率 Σ ap_b sp_b、周期功率 Σ (1−ap_b) sp_b
            // ⇒ 两者之比正好是 ap_f/(1−ap_f)。（原实现误读成 `scratch.Ap[f]` = 第 0 帧第 f 个 bin，
            // R3 让噪声功率直接由 ap 驱动后该误读会显著改变电平 ⇒ 纠正，见偏差表 D25。）
            double apNum = 0, apDen = 0;
            long off = (long)f * spSize;
            for (int b = 1; b < spSize; b++) {
                double spv = scratch.Sp[off + b];
                if (!double.IsFinite(spv) || spv <= 0) continue;
                double apv = scratch.Ap[off + b];
                if (!double.IsFinite(apv) || apv < 0) apv = 0;
                apNum += apv * spv;
                apDen += spv;
            }
            w.Ap[f] = apDen > 0 ? Math.Clamp(apNum / apDen, 0.0, 0.99) : 0.0;
            for (int b = 0; b < spSize; b++) w.Sp[off + b] = (float)scratch.Sp[off + b];
        }
        foreach (float v in w.Sp) if (!float.IsFinite(v)) w.NonFiniteSp++;

        // 延音起点（D9 修订）：**引用 NoteRenderer 的权威值**；另用"末帧往前逐位相同的 sp 行"独立复核。
        w.SustainStartOut = renderer.SustainStartOutFrame;
        int s = n - 1;
        while (s > 0 && RowsEqual(w.Sp, spSize, s - 1, n - 1)) s--;
        w.SustainStartOutByRows = s;

        // **R3b**：删除非因果的整段谱标定（原 `SpScale = 1/末帧 sp 均值`，D16）。
        // 电平改由 sp 的**物理量纲**直接推导：sp 已是功率谱（幅度=√sp），
        // 两核各自按 Parseval 得到绝对电平（|H|=√sp；A_k=2·√(S_k/N)；脉冲幅度 c=T·√(B(1−ap)/N)）。
        // 于是 SpScale ≡ 1 —— 这里不再做任何"渲染前整段统计"。
        w.SpScale = 1.0;

        w.SourceTypicalFrameDistance = Metrics.MeanAdjacentDistance(sourceSp, spSize, sustainRegion.Start, sustainRegion.End);
        return w;
    }

    static bool RowsEqual(float[] sp, int spSize, int a, int b) {
        long oa = (long)a * spSize, ob = (long)b * spSize;
        for (int i = 0; i < spSize; i++) {
            if (BitConverter.SingleToInt32Bits(sp[oa + i]) != BitConverter.SingleToInt32Bits(sp[ob + i])) return false;
        }
        return true;
    }
}

internal sealed class Context {
    public required string Root;
    public required Options Opt;
    public required string VoicebankDir;
    public required bool Synthetic;
    public required Voicebank Bank;
    public required OtoEntry Entry;
    public required string SourceWav;
    public required NoteSpec Spec;
    public required int Tone;

    readonly AnalysisCache _cache = new(maxBytes: 1024L * 1024 * 1024);
    readonly Dictionary<int, AnalyzedSample> _analyzed = new();
    readonly Dictionary<int, SourceWindow> _windows = new();

    public RenderConfig CfgFor(int rate) => RenderConfig.ForSampleRate(rate);

    /// <summary>报告里嵌的"可复制命令"的前缀：音源 + 别名（保证换机器也能复现同一份输入）。</summary>
    public string CmdArgs => $"--voicebank \"{VoicebankDir}\" " +
        (Opt.LyricFile != null ? $"--lyric-file \"{Opt.LyricFile}\"" : $"--lyric \"{Opt.Lyric}\"");

    public AnalyzedSample AnalyzedFor(int rate) {
        if (!_analyzed.TryGetValue(rate, out var a)) {
            a = _cache.Get(SourceWav, CfgFor(rate));
            _analyzed[rate] = a;
        }
        return a;
    }

    readonly Dictionary<(string, int), AnalyzedSample> _analyzedWav = new();
    readonly Dictionary<string, OtoEntry?> _entries = new();

    /// <summary>K2：按**任意 wav** 取分析（歌词轮换到不同别名时用；只读复用同一 <see cref="AnalysisCache"/>）。</summary>
    public AnalyzedSample AnalyzedForWav(string wav, int rate) {
        var key = (wav, rate);
        if (!_analyzedWav.TryGetValue(key, out var a)) {
            a = _cache.Get(wav, CfgFor(rate));
            _analyzedWav[key] = a;
        }
        return a;
    }

    /// <summary>K2：按歌词取 oto 记录（缓存；解析不了退化为当前音符的 oto）。</summary>
    public OtoEntry EntryFor(string lyric, int tone) {
        string key = lyric + "\u0000" + tone;
        if (!_entries.TryGetValue(key, out var e)) {
            e = Bank.Lookup(lyric, tone);
            _entries[key] = e;
        }
        return e ?? Entry;
    }

    public SourceWindow Window(int rate) {
        if (_windows.TryGetValue(rate, out var w)) return w;
        var cfg = CfgFor(rate);
        var analyzed = AnalyzedFor(rate);
        var probe = new NoteRenderer(analyzed, cfg, Spec);
        w = SourceWindow.Build(probe, cfg, probe.SustainRegion, analyzed.Sp);
        _windows[rate] = w;
        return w;
    }
}

internal sealed class RenderStats {
    public required float[] Samples;
    public required int Fs;
    public double Ms;
    public long AllocBytes;
    public long SteadyAllocBytes;
    public double SteadySeconds;
    public long Degraded;
    public long NonFiniteSp;
    public string Sha = "";
    public double Rtf => Samples.Length == 0 ? 0 : Ms / (Samples.Length * 1000.0 / Fs);
    public double SteadyAllocPerSecond => SteadySeconds > 0 ? SteadyAllocBytes / SteadySeconds : 0;
}

internal static class Harness {
    public static SynthKernel Create(string synth, RenderConfig cfg, ulong seed, int capacityFrames, double spScale, double gain, bool ampSqrt = false) {
        SynthKernel k = synth switch {
            "pulse" => new PulseKernel(cfg.SampleRate, cfg.HopSize, cfg.SpSize, seed, capacityFrames, spScale, ampSqrt),
            "harmonic" => new HarmonicKernel(cfg.SampleRate, cfg.HopSize, cfg.SpSize, seed, capacityFrames, spScale, ampSqrt),
            _ => throw new ArgumentException($"未知核：{synth}"),
        };
        k.Gain = gain;
        return k;
    }

    static void FillFrames(SourceWindow w, int start, PFrame[] buffer, SustainModulator? mod) {
        double frameSec = (double)w.Hop / w.Fs;
        for (int i = 0; i < buffer.Length; i++) {
            int f = start + i;
            var fr = buffer[i];
            fr.F0 = w.F0[f];
            fr.Ap = w.Ap[f];
            fr.FrameIndex = f;
            fr.Sp = new ReadOnlyMemory<float>(w.Sp, f * w.SpSize, w.SpSize);
            if (mod != null) buffer[i] = mod.Modulate(fr, f, f * frameSec);      // off = null ⇒ 原路径逐位不变
        }
    }

    /// <summary>核渲染：整段 / 分块两条路径（同一个状态机语义 ⇒ 应逐位一致）。
    /// <paramref name="mod"/> = null 时**与 K0 逐位一致**（调制器零调用）。
    /// <paramref name="shaper"/> = null 时**与 K0–K3b 逐位一致**（四参数零调用，K4a）。</summary>
    public static RenderStats RenderKernel(SynthKernel kernel, SourceWindow w, int rate, bool whole, int chunkFrames,
                                           SustainModulator? mod = null, FeatureShaper? shaper = null,
                                           FeatureParams shaperParams = default) {
        int n = w.Frames, hop = w.Hop;
        var result = new float[(long)n * hop];
        int blockFrames = whole ? n : Math.Max(1, chunkFrames);
        var buffer = new PFrame[blockFrames];
        for (int i = 0; i < buffer.Length; i++) buffer[i] = new PFrame();

        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        long allocAtFirstChunk = 0;
        int samplesAtFirstChunk = 0;
        var sw = Stopwatch.StartNew();

        if (whole) {
            FillFrames(w, 0, buffer, mod);
            if (shaper != null) shaper.Shape(buffer, shaperParams);
            kernel.Push(buffer);
            int total = 0;
            while (total < result.Length) {
                int got = kernel.Render(result.AsSpan(total));
                if (got == 0) break;
                total += got;
            }
            allocAtFirstChunk = GC.GetAllocatedBytesForCurrentThread() - alloc0;
            samplesAtFirstChunk = total;
        } else {
            bool first = true;
            for (int start = 0; start < n; start += blockFrames) {
                // 末块不足时用"末帧副本"补齐（frameIndex 钳到末帧 —— 它只影响 n*hop 之后的样本，不改已输出区间）
                FillFramesClamped(w, start, buffer, mod);
                if (shaper != null) shaper.Shape(buffer, shaperParams);
                kernel.Push(buffer);
                int off = start * hop;
                int need = Math.Min(blockFrames * hop, result.Length - off);
                int written = 0;
                while (written < need) {
                    int got = kernel.Render(result.AsSpan(off + written, need - written));
                    if (got == 0) break;
                    written += got;
                }
                if (first) {
                    first = false;
                    allocAtFirstChunk = GC.GetAllocatedBytesForCurrentThread() - alloc0;
                    samplesAtFirstChunk = off + written;
                }
            }
        }
        sw.Stop();
        long alloc = GC.GetAllocatedBytesForCurrentThread() - alloc0;

        return new RenderStats {
            Samples = result,
            Fs = rate,
            Ms = sw.Elapsed.TotalMilliseconds,
            AllocBytes = alloc,
            SteadyAllocBytes = alloc - allocAtFirstChunk,
            SteadySeconds = (result.Length - samplesAtFirstChunk) / (double)rate,
            Degraded = kernel.DegradedFrameCount,
            NonFiniteSp = kernel.NonFiniteSpCount,
            Sha = AudioIo.Sha256(result),
        };
    }

    static void FillFramesClamped(SourceWindow w, int start, PFrame[] buffer, SustainModulator? mod) {
        double frameSec = (double)w.Hop / w.Fs;
        for (int i = 0; i < buffer.Length; i++) {
            int f = Math.Min(start + i, w.Frames - 1);
            var fr = buffer[i];
            fr.F0 = w.F0[f];
            fr.Ap = w.Ap[f];
            fr.FrameIndex = f;
            fr.Sp = new ReadOnlyMemory<float>(w.Sp, f * w.SpSize, w.SpSize);
            if (mod != null) buffer[i] = mod.Modulate(fr, f, f * frameSec);
        }
    }

    /// <summary>
    /// K2：把一条**连音帧链**（<see cref="Transition.BuildChain"/> 产出）灌进核并渲染。
    /// 与 <see cref="RenderKernel"/> **逐行同构**（同一累加环/同一位置键控 ⇒ 分块 == 整段是构造性质）。
    /// <paramref name="mod"/> = null ⇒ 完全不走调制（K2 主配置用它隔离 morph）。
    /// </summary>
    public static RenderStats RenderChain(SynthKernel kernel, PFrame[] frames, int hop, int rate, bool whole,
                                          int chunkFrames, SustainModulator? mod = null,
                                          FeatureShaper? shaper = null, FeatureParams shaperParams = default) {
        int n = frames.Length;
        var result = new float[(long)n * hop];
        int blockFrames = whole ? n : Math.Max(1, chunkFrames);
        var buffer = new PFrame[blockFrames];
        for (int i = 0; i < buffer.Length; i++) buffer[i] = new PFrame();
        double frameSec = (double)hop / rate;

        void Fill(int start) {
            for (int i = 0; i < buffer.Length; i++) {
                int f = Math.Min(start + i, n - 1);
                var fr = frames[f];
                buffer[i] = mod != null ? mod.Modulate(fr, f, f * frameSec) : fr;
            }
            // K4a：四参数 Shaper（Push 前）。**不改上游帧对象**（Shape 只替换数组元素）⇒ 重复渲染安全。
            if (shaper != null) shaper.Shape(buffer, shaperParams);
        }

        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        long allocAtFirstChunk = 0;
        int samplesAtFirstChunk = 0;
        var sw = Stopwatch.StartNew();

        if (whole) {
            Fill(0);
            kernel.Push(buffer);
            int total = 0;
            while (total < result.Length) {
                int got = kernel.Render(result.AsSpan(total));
                if (got == 0) break;
                total += got;
            }
            allocAtFirstChunk = GC.GetAllocatedBytesForCurrentThread() - alloc0;
            samplesAtFirstChunk = total;
        } else {
            bool first = true;
            for (int start = 0; start < n; start += blockFrames) {
                Fill(start);
                kernel.Push(buffer);
                int off = start * hop;
                int need = Math.Min(blockFrames * hop, result.Length - off);
                int written = 0;
                while (written < need) {
                    int got = kernel.Render(result.AsSpan(off + written, need - written));
                    if (got == 0) break;
                    written += got;
                }
                if (first) {
                    first = false;
                    allocAtFirstChunk = GC.GetAllocatedBytesForCurrentThread() - alloc0;
                    samplesAtFirstChunk = off + written;
                }
            }
        }
        sw.Stop();
        long alloc = GC.GetAllocatedBytesForCurrentThread() - alloc0;

        return new RenderStats {
            Samples = result, Fs = rate, Ms = sw.Elapsed.TotalMilliseconds,
            AllocBytes = alloc, SteadyAllocBytes = alloc - allocAtFirstChunk,
            SteadySeconds = (result.Length - samplesAtFirstChunk) / (double)rate,
            Degraded = kernel.DegradedFrameCount, NonFiniteSp = kernel.NonFiniteSpCount,
            Sha = AudioIo.Sha256(result),
        };
    }

    /// <summary>classic 列：现行 WorldlineNative.Synthesize 封装（NoteRenderer），不换调用方式。</summary>
    public static RenderStats RenderClassic(Context ctx, SourceWindow w, int rate, bool whole, int chunkFrames) {
        int n = w.Frames, hop = w.Hop;
        var result = new float[(long)n * hop];
        var analyzed = ctx.AnalyzedFor(rate);
        if (whole) {
            // 整段 = RenderFull 的同一调用方式（一次 RenderChunkInto(0, Frames)）；这里真跑一遍以便计时（A7）
            var r0 = new NoteRenderer(analyzed, ctx.CfgFor(rate), ctx.Spec);
            long a00 = GC.GetAllocatedBytesForCurrentThread();
            var watch0 = Stopwatch.StartNew();
            r0.RenderChunkInto(0, n, result);
            watch0.Stop();
            long alloc00 = GC.GetAllocatedBytesForCurrentThread() - a00;
            return new RenderStats {
                Samples = result, Fs = rate, Ms = watch0.Elapsed.TotalMilliseconds,
                AllocBytes = alloc00, Sha = AudioIo.Sha256(result),
            };
        }
        var renderer = new NoteRenderer(analyzed, ctx.CfgFor(rate), ctx.Spec);
        var scratch = new RenderScratch();
        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        long allocFirst = 0;
        int atFirst = 0;
        bool first = true;
        var sw = Stopwatch.StartNew();
        for (int start = 0; start < n; start += chunkFrames) {
            int count = Math.Min(chunkFrames, n - start);
            renderer.RenderChunkInto(start, count, result.AsSpan(start * hop, count * hop), scratch);
            if (first) {
                first = false;
                allocFirst = GC.GetAllocatedBytesForCurrentThread() - alloc0;
                atFirst = (start + count) * hop;
            }
        }
        sw.Stop();
        long alloc = GC.GetAllocatedBytesForCurrentThread() - alloc0;
        return new RenderStats {
            Samples = result, Fs = rate, Ms = sw.Elapsed.TotalMilliseconds,
            AllocBytes = alloc, SteadyAllocBytes = alloc - allocFirst,
            SteadySeconds = (result.Length - atFirst) / (double)rate,
            Sha = AudioIo.Sha256(result),
        };
    }

    /// <summary>
    /// K1：调制器工厂。`--sustain-mod off` ⇒ **返回 null**（Harness 不构造、不调用 ⇒ off = 零代码路径，B1 逐位锚）。
    /// 弯音窗（`--bend-test`）= 延音段的**中间三分之一**（"延音中段"，可复现，公式见报告偏差表 v6）。
    /// </summary>
    public static SustainModulator? ModulatorFor(Context ctx, int capacity, int sustainStart,
                                                 int bendFrom = -1, int bendTo = -1) {
        var o = ctx.Opt;
        if (o.SustainMod != "on") return null;
        var cfg = ModConfig.Preset().WithCli(o.ModDepth, o.ModJitterCents, o.LevelDeltaMaxDb);
        var mod = new SustainModulator(cfg, unchecked((int)o.ModSeed)) { SustainStartFrame = sustainStart };
        if (o.BendTest.HasValue) {
            mod.BendCents = o.BendTest.Value;
            mod.BendFromFrame = bendFrom;
            mod.BendToFrame = bendTo;
        }
        mod.EnsureCapacity(capacity);
        return mod;
    }

    /// <summary>`--bend-test` 的注入窗：延音段的中间三分之一（[S+(N−S)/3, S+2(N−S)/3)）。</summary>
    public static (int From, int To) BendWindow(SourceWindow w) {
        int s = Math.Max(0, w.SustainStartOut), n = w.Frames;
        int span = Math.Max(0, n - s);
        return (s + span / 3, s + 2 * span / 3);
    }

    /// <summary>统一渲染入口（含 classic）。<paramref name="mod"/> = null ⇒ **完全不走调制**（K0 原路径）。</summary>
    public static RenderStats Render(Context ctx, string synth, int rate, bool whole, int chunkFrames, double gain,
                                     SustainModulator? mod = null) {
        var w = ctx.Window(rate);
        if (synth == "classic") return RenderClassic(ctx, w, rate, whole, chunkFrames);
        var kernel = Create(synth, ctx.CfgFor(rate), ctx.Opt.Seed,
                            whole ? w.Frames + 4 : Math.Max(4, chunkFrames + 4), w.SpScale, gain,
                            ctx.Opt.AmpConvention == "sqrt");
        try {
            var shaper = ctx.Opt.ParamsSet ? new FeatureShaper() : null;
            return RenderKernel(kernel, w, rate, whole, chunkFrames, mod, shaper, ctx.Opt.FeatureParams);
        } finally {
            kernel.Dispose();
        }
    }

    /// <summary>`--sustain-mod on` 时按当前 ctx 造一个调制器（off ⇒ null）；供 CLI 单跑/断言路径用。</summary>
    public static SustainModulator? ModulatorForCtx(Context ctx, SourceWindow w) {
        var bw = BendWindow(w);
        return ModulatorFor(ctx, w.Frames + 4, w.SustainStartOut, bw.From, bw.To);
    }

    /// <summary>用**指定配置**造调制器（K1 报告的"单分量分解"诊断用；BendCents=0）。</summary>
    public static SustainModulator ModulatorForConfig(ModConfig cfg, int seed, int capacity, int sustainStart) {
        var mod = new SustainModulator(cfg, seed) { SustainStartFrame = sustainStart };
        mod.EnsureCapacity(capacity);
        return mod;
    }

    /// <summary>把一列 PFrame 灌进核并整段渲染（供 R1/R2/R3 专项重验用）。</summary>
    public static float[] RenderFrames(SynthKernel kernel, PFrame[] frames, int samples) {
        var buf = new float[samples];
        kernel.Push(frames);
        int written = 0;
        while (written < samples) {
            int got = kernel.Render(buf.AsSpan(written));
            if (got == 0) break;
            written += got;
        }
        return buf;
    }

    /// <summary>特征域预处理：把一列帧逐帧过调制器（`mod == null` 时**原样返回同一数组** ⇒ off 零调用）。
    /// 只在专项重验路径上分配（流式热路径不经过这里）。</summary>
    public static PFrame[] ModulateFrames(SustainModulator? mod, PFrame[] frames, double frameSec) {
        if (mod == null) return frames;
        var outFrames = new PFrame[frames.Length];
        for (int i = 0; i < frames.Length; i++) {
            var fr = frames[i];
            outFrames[i] = mod.Modulate(fr, fr.FrameIndex, fr.FrameIndex * frameSec);
        }
        return outFrames;
    }

    /// <summary>[from, to) 区间内的 RMS（供专项重验用）。</summary>
    public static double RmsRange(ReadOnlySpan<float> x, int from, int to) {
        from = Math.Max(0, from); to = Math.Min(x.Length, to);
        if (to <= from) return 0;
        double s = 0;
        for (int i = from; i < to; i++) s += (double)x[i] * x[i];
        return Math.Sqrt(s / (to - from));
    }

    /// <summary>[from, to) 区间内逐样本最大跳变 |x[i]-x[i-1]|（供 R2 边界跳变判据用）。</summary>
    public static double MaxJump(ReadOnlySpan<float> x, int from, int to) {
        from = Math.Max(1, from); to = Math.Min(x.Length, to);
        double m = 0, prev = x[from - 1];
        for (int i = from; i < to; i++) { double d = Math.Abs(x[i] - prev); if (d > m) m = d; prev = x[i]; }
        return m;
    }

    /// <summary>
    /// 电平**诊断**（§3.3 / docs/10 §4.7）：渲染前做一次 gain=1 的整段渲染，测延音段逐帧 RMS 差的 p50，
    /// 只**打印**作为诊断信息。
    /// **M1**：删除"把 p50 折算成 Gain 写回内核"的整条路径（含 ≤6 dB 自动施加分支）——
    /// 内核 <c>Gain</c> 的唯一来源是 CLI 语义（K0 无 --gain ⇒ 恒为 <see cref="Program.CliGain"/>）。
    /// 判据依据 docs/10 §4.7「禁止整段统计型非因果常数」：任何渲染前统计量都不得进入合成路径。
    /// </summary>
    public static void Calibrate(Context ctx, string synth, int rate, out string log) {
        var w = ctx.Window(rate);
        var raw = Render(ctx, synth, rate, whole: true, chunkFrames: w.Frames, gain: Program.CliGain);
        var (medDb, classicDb, kernelDb) = Metrics.SustainLevel(raw.Samples, w.Classic, w.Hop, w.Frames, w.SustainStartOut);
        log = $"[diag] {synth} @{rate}: 延音段逐帧 RMS 差 p50 = {medDb,6:F2} dB" +
              $"（classic 中位 {classicDb:F2} dB / 核中位 {kernelDb:F2} dB）" +
              $" → 诊断信息，**不写回内核**（M1：注入路径已删，判据依据 docs/10 §4.7；" +
              $"内核 Gain 恒 = CLI 语义 {Program.CliGain:F1}）";
    }

    /// <summary>跑 Spike 子工具（--spectra / --notes / --periodicity / --diff-envelope）。</summary>
    public static (int Code, string Output, string Command) RunSpike(Context ctx, string args) {
        string command = $"dotnet run --project tools\\OuLive.Spike -c Release --no-build -- {args}";
        var psi = new ProcessStartInfo("dotnet") {
            WorkingDirectory = ctx.Root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in new[] { "run", "--project", "tools\\OuLive.Spike", "-c", "Release", "--no-build", "--" }) psi.ArgumentList.Add(a);
        foreach (var a in SplitArgs(args)) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        string output = stdout + (string.IsNullOrWhiteSpace(stderr) ? "" : "\n[stderr]\n" + stderr);
        return (proc.ExitCode, output.TrimEnd(), command);
    }

    static IEnumerable<string> SplitArgs(string args) {
        var list = new List<string>();
        var cur = new System.Text.StringBuilder();
        bool quoted = false;
        foreach (char c in args) {
            if (c == '"') { quoted = !quoted; continue; }
            if (c == ' ' && !quoted) {
                if (cur.Length > 0) { list.Add(cur.ToString()); cur.Clear(); }
            } else cur.Append(c);
        }
        if (cur.Length > 0) list.Add(cur.ToString());
        return list;
    }
}

/// <summary>
/// K2 连音：把「音符序列 + 歌词轮换 + oto 三字段」变成一条**单音符同源**的帧链，再交给 <see cref="Transition"/>
/// 做跨音符特征域 morph。所有音符的帧都经 <see cref="NoteRenderer"/> → <see cref="SourceWindow.Build"/>
/// 取得（与单音符路径**同一份特征来源**，本类不重写任何帧选择逻辑）。
/// </summary>
internal static class Legato {
    /// <summary>`--legato "67,62,60"` → 音高序列。</summary>
    public static int[] Tones(string spec) =>
        spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.Parse(s, System.Globalization.CultureInfo.InvariantCulture)).ToArray();

    /// <summary>
    /// 歌词轮换表：`--lyric` 用**逗号/分号**分隔多个别名（不用空格 —— UTAU 的 VCV 别名本身含空格，
    /// 如默认 `"e あ"`）；单个别名 ⇒ 所有音符共用（最常见）。
    /// </summary>
    public static string[] Lyrics(Options opt) {
        var parts = opt.Lyric.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? [opt.Lyric] : parts;
    }

    /// <summary>从 CLI 造 TransConfig（帧步长取自 RenderConfig，保证与核网格一致）。
    /// **K3b-3**：`WindowFloorMs = 0` **显式钉死** —— 尖峰/离线仪器是 K2/K3 的复现器，
    /// 必须保持"oto overlap 原值"口径（B1/B2/K2 legato 锚逐位不变）；
    /// 缺省 80 ms 的窗地板只作用于**引擎实时接续段**（`EngineHost`）。</summary>
    public static TransConfig Config(Context ctx, Options opt) {
        var cfg = ctx.CfgFor(opt.Rate);
        return new TransConfig {
            FrameMs = cfg.FrameMs,
            OverlapOverrideMs = opt.OverlapMs,
            GlideCents = opt.GlideCents,
            ConsStretch = opt.ConsStretch,
            WindowFloorMs = 0.0,   // K3b-3：离线仪器钉 0（= oto overlap 原值）
        };
    }

    /// <summary>逐音符造链（音高来自 `--legato`，别名来自歌词表轮换；oto 三字段逐音符取）。</summary>
    public static List<Transition.NoteChain> Notes(Context ctx, int rate, double ms) {
        var list = new List<Transition.NoteChain>();
        var renderers = Renderers(ctx, rate, ms);
        var opt = ctx.Opt;
        var tones = Tones(opt.Legato!);
        for (int i = 0; i < tones.Length; i++) {
            string lyric = Lyrics(opt)[i % Lyrics(opt).Length];
            var entry = ctx.EntryFor(lyric, tones[i]);
            var w = SourceWindow.Build(renderers[i], ctx.CfgFor(rate), renderers[i].SustainRegion,
                ctx.AnalyzedForWav(ctx.Bank.WavPathOf(entry), rate).Sp);
            var frames = new PFrame[w.Frames];
            for (int f = 0; f < w.Frames; f++) {
                frames[f] = new PFrame {
                    F0 = w.F0[f], Ap = w.Ap[f], FrameIndex = f,
                    Sp = new ReadOnlyMemory<float>(w.Sp, f * w.SpSize, w.SpSize),
                };
            }
            list.Add(new Transition.NoteChain {
                Tone = tones[i], NominalF0 = MusicMath.ToneToFreq(tones[i]),
                Frames = frames,
                Oto = new OtoTransFields(entry.OverlapMs, entry.ConsonantMs, entry.CutoffMs),
                Alias = entry.Alias,
            });
        }
        return list;
    }

    /// <summary>
    /// **K3b 仪器口**：与 <see cref="Notes"/> **同一构造**的逐音符 <see cref="NoteRenderer"/>
    /// （供"实时接续帧 == 离线 morph 帧"的对照：给第 i 个 renderer 挂尾帧后取帧即可）。
    /// </summary>
    public static List<NoteRenderer> Renderers(Context ctx, int rate, double ms) {
        var opt = ctx.Opt;
        if (string.IsNullOrEmpty(opt.Legato)) throw new InvalidOperationException("未给 --legato");
        var tones = Tones(opt.Legato);
        if (tones.Length == 0) throw new InvalidOperationException("--legato 音高列表为空");
        var lyrics = Lyrics(opt);
        var cfg = ctx.CfgFor(rate);
        var list = new List<NoteRenderer>();
        for (int i = 0; i < tones.Length; i++) {
            string lyric = lyrics[i % lyrics.Length];
            var entry = ctx.EntryFor(lyric, tones[i]);
            var analyzed = ctx.AnalyzedForWav(ctx.Bank.WavPathOf(entry), rate);
            list.Add(new NoteRenderer(analyzed, cfg, SpecFor(ctx, entry, tones[i], ms)));
        }
        return list;
    }

    /// <summary>与 <see cref="Notes"/>/<see cref="Renderers"/> 逐字段同口径的 <see cref="NoteSpec"/>。</summary>
    public static NoteSpec SpecFor(Context ctx, OtoEntry entry, int tone, double ms) {
        double endMs = entry.CutoffMs > 0 ? -entry.CutoffMs : -entry.CutoffMs + entry.OffsetMs;
        return new NoteSpec {
            Tone = tone, LengthMs = ms, OffsetMs = entry.OffsetMs, EndMs = endMs,
            ConsonantMs = entry.ConsonantMs, PreutteranceMs = entry.PreutteranceMs,
            Velocity = 1.0, Gain = ctx.Spec.Gain, PrerollFrames = ctx.Spec.PrerollFrames,
        };
    }

    /// <summary>歌词表轮换 + oto 三字段的**可复制打印**（任务书 §6：oto 字段首次启用，先打印 per syllable）。</summary>
    public static void PrintOto(Context ctx, Action<string> w, IReadOnlyList<Transition.NoteChain> notes) {
        var lyrics = Lyrics(ctx.Opt);
        w($"  歌词轮换表      {lyrics.Length} 个别名：[{string.Join(", ", lyrics.Select(x => $"\"{x}\""))}]（音符 i 用 lyrics[i % {lyrics.Length}]）");
        for (int i = 0; i < notes.Count; i++) {
            var n = notes[i];
            w($"    音符 {i}: tone={n.Tone}（{MusicMath.ToneToFreq(n.Tone):F2} Hz） 别名 \"{n.Alias}\"  " +
              $"oto: overlap={n.Oto.OverlapMs:F0} ms  consonant={n.Oto.ConsonantMs:F0} ms  cutoff={n.Oto.CutoffMs:F0} ms  " +
              $"帧数={n.Frames.Length}");
        }
    }

    /// <summary>morph 窗参数的可复制打印（每个边界一行）。</summary>
    public static void PrintWindows(Transition tr, Transition.ChainInfo info, Action<string> w) {
        for (int i = 0; i < tr.Log.Count; i++) {
            var m = tr.Log[i];
            w($"    窗 {i}（音符 {i}→{i + 1}）: W={m.Frames} 帧（overlap={m.OverlapMs:F0} ms，上限 {tr.Config.MaxWindowMs:F0}）  " +
              $"f0 {m.F0Prev:F2} → {m.F0Next:F2} Hz（Δ={m.DeltaCents:F1} 音分，滑音带宽占比 w={m.WidthFraction:F3}，--glide={tr.Config.GlideCents:F0}）  " +
              $"consonant={m.ConsonantMs:F0} ms × cons-stretch={tr.Config.ConsStretch:F2}  cutoff={m.CutoffMs:F0} ms  合成帧 [{m.StartFrame},{m.StartFrame + m.Frames})");
        }
    }
}
