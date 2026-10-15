using System.Diagnostics;
using System.Text;
using OuLive.Render;
using OuLive.Render.Testing;

namespace OuLive.SynthSpike;

internal sealed class Options {
    public string? Voicebank;
    public string Lyric = "e あ";
    public string? LyricFile;
    public bool ListAliases;
    public int? Tone;
    public double Ms = 1500;
    public string Synth = "";
    public double ChunkMs = 30;
    public bool Whole;
    public bool AssertEqual;
    public bool AssertReset;
    public int Rate = 44100;
    public string Out = "";
    public ulong Seed = Program.DefaultSeed;
    public bool Report;
    public bool Help;
    /// <summary>报告产物前缀（默认 k0；两套音源分开跑时避免 wav 互相覆盖）。</summary>
    public string ArtPrefix = "k0";
    /// <summary>幅度口径：sqrt（默认，物理自洽：|H|=√sp、谐波幅度=√(2·带内功率)）| sum（任务书字面）。</summary>
    public string AmpConvention = "sqrt";
}

/// <summary>
/// K0 尖峰入口：两个候选合成核（pulse / harmonic）+ 与 classic（现行 worldline 封装）的仪器对比。
/// 参数表见任务书 §3.1；报告见 artifacts/k0-compare.md。
/// </summary>
public static class Program {
    /// <summary>固定 RNG 基种子（`--seed` 可覆盖）。</summary>
    public const ulong DefaultSeed = 20261015UL;

    /// <summary>内核输出增益的**唯一来源 = CLI 语义**（K0 无 `--gain` ⇒ 默认 1.0）。
    /// **M1**：不再接收任何渲染前统计量 —— 渲染前 p50 标定已降级为只读诊断
    /// （见 <see cref="Harness.Calibrate"/>），判据依据 docs/10 §4.7「禁止整段统计型非因果常数」。</summary>
    internal const double CliGain = 1.0;

    static Options _opt = new();

    public static int Main(string[] args) {
        Console.OutputEncoding = Encoding.UTF8;
        try {
            return Run(args);
        } catch (Exception e) {
            Console.Error.WriteLine($"\n[失败] {e.GetType().Name}: {e.Message}");
            Console.Error.WriteLine(e.StackTrace);
            return 1;
        }
    }

    static int Run(string[] args) {
        _opt = ParseArgs(args);
        if (_opt.Help) { PrintHelp(); return 0; }
        string root = FindRepoRoot();
        PrintFingerprint();
        BinHzSelfCheck();

        if (_opt.ListAliases) {
            string dir0 = ResolveVoicebankDir(root);
            var bank0 = Voicebank.Load(dir0);
            int i = 0;
            foreach (string alias in bank0.DistinctAliases) Console.WriteLine($"{i++,4}: {alias}");
            return 0;
        }

        var ctx = Prepare(root);
        PrintContext(ctx);

        if (_opt.Report) return Report.Run(ctx);
        return SingleRun(ctx);
    }

    /// <summary>音源目录解析（--voicebank &gt; OULIVE_VOICEBANK &gt; 项目自带合成音源，含 R-30 护栏）。</summary>
    static string ResolveVoicebankDir(string root) {
        if (!string.IsNullOrEmpty(_opt.Voicebank)) return _opt.Voicebank;
        string? env = Environment.GetEnvironmentVariable("OULIVE_VOICEBANK");
        if (!string.IsNullOrEmpty(env)) return env;
        string dir = Path.Combine(root, "testdata", "synth-voicebank");
        SyntheticVoicebank.Generate(dir);       // R-30 护栏在 Generate 内部（拒绝写真实音源目录）
        return dir;
    }

    // ------------------------------------------------------------------ 参数
    static Options ParseArgs(string[] args) {
        var o = new Options();
        string? Value(string name) {
            int at = Array.IndexOf(args, name);
            return at >= 0 && args.Length > at + 1 ? args[at + 1] : null;
        }
        for (int i = 0; i < args.Length; i++) {
            switch (args[i]) {
                case "--help" or "-h": o.Help = true; break;
                case "--voicebank": o.Voicebank = Value("--voicebank"); break;
                case "--lyric": o.Lyric = Value("--lyric") ?? o.Lyric; break;
                case "--lyric-file": o.LyricFile = Value("--lyric-file"); break;
                case "--list-aliases": o.ListAliases = true; break;
                case "--tone": o.Tone = int.Parse(Value("--tone") ?? "69"); break;
                case "--ms": o.Ms = double.Parse(Value("--ms") ?? "1500"); break;
                case "--synth": o.Synth = Value("--synth") ?? ""; break;
                case "--chunk-ms": o.ChunkMs = double.Parse(Value("--chunk-ms") ?? "30"); break;
                case "--whole": o.Whole = true; break;
                case "--assert-equal": o.AssertEqual = true; break;
                case "--assert-reset": o.AssertReset = true; break;
                case "--rate": o.Rate = int.Parse(Value("--rate") ?? "44100"); break;
                case "--out": o.Out = Value("--out") ?? ""; break;
                case "--seed": o.Seed = ulong.Parse(Value("--seed") ?? DefaultSeed.ToString()); break;
                case "--report": o.Report = true; break;
                case "--art-prefix": o.ArtPrefix = Value("--art-prefix") ?? "k0"; break;
                case "--amp-convention": o.AmpConvention = Value("--amp-convention") ?? "sum"; break;
            }
        }
        if (!o.Help && !o.Report && !o.ListAliases) {
            if (o.Synth is not ("classic" or "pulse" or "harmonic")) {
                throw new ArgumentException("必须指定 --synth {classic,pulse,harmonic}");
            }
        }
        if (o.Rate is not (44100 or 48000)) throw new ArgumentException("--rate 只支持 44100 / 48000");
        return o;
    }

    static void PrintHelp() {
        Console.WriteLine("""
        OuLive.SynthSpike —— K0 合成核尖峰（任务书 tasks/K0-合成核尖峰对比.md §3.1）

          --voicebank <dir>      音源目录（默认 OULIVE_VOICEBANK；否则项目自带合成音源，带 R-30 护栏）
          --lyric "<别名>"       oto 别名（默认 "e あ"；单独音音源请用 "a"、"あ" 之类）
          --lyric-file <文件>    从 UTF-8 文件读别名（避开控制台编码问题）
          --list-aliases         列出该音源的去重别名（序号: 别名）后退出
          --tone <MIDI>          不传 = 按源片段自身 f0（取延音区浊音帧中位 → 最近 MIDI）
          --ms <毫秒>            输出长度（默认 1500）
          --synth {classic,pulse,harmonic}   必填三选一
          --chunk-ms <毫秒>      流式步长（默认 30）
          --whole                一次性整段渲染
          --assert-equal         分块与整段各渲一遍，sha256 必须相等（不等退出码 2）
          --assert-reset         渲 1 s → Reset → 再渲同 1 s，逐位相等（仅 pulse/harmonic）
          --rate {44100,48000}   默认 44100
          --out <wav>            默认 artifacts/k0.wav
          --seed <n>             RNG 基种子（默认固定常量）
          --amp-convention {sqrt,sum}  幅度口径（默认 sqrt = 物理自洽：|H|=√sp、谐波幅度=√(2·带内功率)；sum = 任务书字面）
          --report               跑完 A1–A8 并写 artifacts/k0-compare.md
        """);
    }

    // ------------------------------------------------------------------ 环境
    internal static string FindRepoRoot() {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null) {
            if (File.Exists(Path.Combine(dir.FullName, "docs", "00-architecture.md"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到仓库根（应包含 docs/00-architecture.md）");
    }

    /// <summary>构建指纹（docs/11 硬纪律 7）：新项目 exe + 依赖 dll 的时间戳与哈希，"换没换成功"一眼可见。</summary>
    internal static string Fingerprint() {
        var sb = new StringBuilder();
        string dir = AppContext.BaseDirectory;
        var files = new List<string>();
        void Add(string name) {
            string p = Path.Combine(dir, name);
            if (File.Exists(p)) files.Add(p);
        }
        Add("OuLive.SynthSpike.exe");
        Add("OuLive.SynthSpike.dll");
        Add("OuLive.Render.dll");
        Add("OuLive.Protocol.dll");
        Add("worldline.dll");
        foreach (string p in files) {
            var fi = new FileInfo(p);
            string hash;
            using (var s = File.OpenRead(p)) hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(s))[..16].ToLowerInvariant();
            sb.AppendLine($"  {fi.Name,-26} {fi.LastWriteTime:yyyy-MM-dd HH:mm:ss}  {fi.Length,10} B  sha256:{hash}");
        }
        var exe = new FileInfo(Path.Combine(dir, "OuLive.SynthSpike.dll"));
        var dll = new FileInfo(Path.Combine(dir, "OuLive.Render.dll"));
        sb.AppendLine($"  构建={exe.LastWriteTime:HH:mm:ss}+{dll.LastWriteTime:HH:mm:ss}");
        return sb.ToString().TrimEnd();
    }

    static void PrintFingerprint() {
        Console.WriteLine("== OuLive.SynthSpike · K0 合成核尖峰 ==");
        Console.WriteLine("构建指纹：");
        Console.WriteLine(Fingerprint());
        Console.WriteLine($"  机器={Environment.MachineName} / {Environment.ProcessorCount} 逻辑核 / .NET {Environment.Version}");
        Console.WriteLine($"  git={GitDescribe()}");
    }

    internal static string GitDescribe() {
        try {
            var psi = new ProcessStartInfo("git", "rev-parse --short HEAD") {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
            };
            psi.WorkingDirectory = FindRepoRoot();
            using var p = Process.Start(psi)!;
            string s = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            return string.IsNullOrEmpty(s) ? "?" : s;
        } catch {
            return "?";
        }
    }

    /// <summary>bin↔Hz 自检（任务书 §3.3）：freq(i) = i·fs/2048，打印 binHz 并断言 44.1k/48k 两档。</summary>
    static void BinHzSelfCheck() {
        const int fft = 2048;
        double hz44 = 44100.0 / fft;
        double hz48 = 48000.0 / fft;
        bool ok = hz44 == 21.533203125 && hz48 == 23.4375;
        Console.WriteLine($"[binHz] 44100/2048 = {hz44:R} Hz/bin；48000/2048 = {hz48:R} Hz/bin；" +
                          $"bin1000Hz(44.1k)={1000.0 / hz44:F2} bin(48k)={1000.0 / hz48:F2} → {(ok ? "断言通过" : "**断言失败**")}");
        if (!ok) throw new InvalidOperationException("bin↔Hz 自检失败");
    }

    // ------------------------------------------------------------------ 上下文
    static Context Prepare(string root) {
        string dir = ResolveVoicebankDir(root);
        bool synthetic = dir.Contains(Path.Combine("testdata", "synth-voicebank"), StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(_opt.LyricFile)) {
            _opt.Lyric = File.ReadAllText(_opt.LyricFile, Encoding.UTF8).Trim();
            Console.WriteLine($"[lyric] 从文件读取别名：\"{_opt.Lyric}\"（{_opt.LyricFile}）");
        }
        var bank = Voicebank.Load(dir);
        int lookupTone = _opt.Tone ?? 69;
        var entry = bank.Lookup(_opt.Lyric, lookupTone)
                    ?? throw new InvalidOperationException($"音源里找不到别名 \"{_opt.Lyric}\"（tone={lookupTone}）");
        string wav = bank.WavPathOf(entry);
        double endMs = entry.CutoffMs > 0 ? -entry.CutoffMs : -entry.CutoffMs + entry.OffsetMs;

        var cfg = RenderConfig.ForSampleRate(_opt.Rate);
        var cache = new AnalysisCache();
        var analyzed = cache.Get(wav, cfg);
        var probeSpec = new NoteSpec {
            Tone = lookupTone, LengthMs = _opt.Ms, OffsetMs = entry.OffsetMs, EndMs = endMs,
            ConsonantMs = entry.ConsonantMs, PreutteranceMs = entry.PreutteranceMs, Velocity = 1.0, Gain = 0.7,
        };
        var probe = new NoteRenderer(analyzed, cfg, probeSpec);
        int tone = _opt.Tone ?? MedianTone(analyzed, probe.SustainRegion, lookupTone);

        var spec = new NoteSpec {
            Tone = tone, LengthMs = _opt.Ms, OffsetMs = entry.OffsetMs, EndMs = endMs,
            ConsonantMs = entry.ConsonantMs, PreutteranceMs = entry.PreutteranceMs, Velocity = 1.0, Gain = 0.7,
        };
        return new Context {
            Root = root, Opt = _opt, VoicebankDir = dir, Synthetic = synthetic, Bank = bank,
            Entry = entry, SourceWav = wav, Spec = spec, Tone = tone,
        };
    }

    /// <summary>"按源片段自身 f0"：延音区浊音帧中位 f0 → 最近 MIDI 音高（NoteRenderer 只支持单音高）。</summary>
    static int MedianTone(AnalyzedSample analyzed, (int Start, int End) sustain, int fallback) {
        var voiced = new List<double>();
        int from = Math.Max(0, sustain.Start), to = Math.Min(analyzed.F0.Length, Math.Max(from + 1, sustain.End));
        for (int i = from; i < to; i++) {
            double f = analyzed.F0[i];
            if (f > NoteSpec.VoicedF0Floor) voiced.Add(f);
        }
        if (voiced.Count == 0) return fallback;
        voiced.Sort();
        double median = voiced[voiced.Count / 2];
        return (int)Math.Round(69 + 12 * Math.Log2(median / 440.0));
    }

    static void PrintContext(Context ctx) {
        var w = ctx.Window(ctx.Opt.Rate);
        var analyzed = ctx.AnalyzedFor(ctx.Opt.Rate);
        Console.WriteLine();
        Console.WriteLine("== 输入（三列共用同一份特征） ==");
        Console.WriteLine($"  音源            {ctx.VoicebankDir}{(ctx.Synthetic ? "（合成测试音源）" : "")}");
        Console.WriteLine($"  别名            \"{ctx.Entry.Alias}\" → {Path.GetFileName(ctx.SourceWav)}" +
                          $"（offset={ctx.Entry.OffsetMs:F0} cutoff={ctx.Entry.CutoffMs:F0} 先行={ctx.Entry.PreutteranceMs:F0} cons={ctx.Entry.ConsonantMs:F0} ms）");
        Console.WriteLine($"  音高            tone={ctx.Tone}（{(ctx.Opt.Tone.HasValue ? "--tone 指定" : "源片段自身 f0 中位 → 最近 MIDI")}，" +
                          $"f0={MusicMath.ToneToFreq(ctx.Tone):F2} Hz）");
        Console.WriteLine($"  渲染配置        {ctx.CfgFor(ctx.Opt.Rate)}，音符 {ctx.Opt.Ms:F0} ms，增益 {ctx.Spec.Gain}");
        Console.WriteLine($"  延音语义        freeze（UseLoop={ctx.Spec.UseLoop} / OneShot={ctx.Spec.OneShot}，PrerollFrames={ctx.Spec.PrerollFrames}）" +
                          $" ⇒ NoteRenderer 延音段保持 loopEnd-1 帧（任务书 §1「延音段一律取稳态帧」）");
        Console.WriteLine($"  帧数与区间      Frames={w.Frames}（{w.Frames} 帧 = {w.Frames * ctx.CfgFor(ctx.Opt.Rate).FrameMs:F0} ms）" +
                          $"，延音起点=输出帧 {w.SustainStartOut}（{w.SustainStartOut * ctx.CfgFor(ctx.Opt.Rate).FrameMs:F0} ms）；" +
                          $"源循环区=[{w.SustainRegion.Start},{w.SustainRegion.End})");
        Console.WriteLine($"  诊断            sp 非有限值 {w.NonFiniteSp} 个；源循环区典型帧间={w.SourceTypicalFrameDistance:F4}；全局谱标定={w.SpScale:E3}" +
                          $"；ap 中位={MedianAp(w):F3}");
        Console.WriteLine($"  源分析          {Path.GetFileName(analyzed.WavPath)}：{analyzed.Frames} 帧 / WavMax={analyzed.WavMax:F4}");
        Console.WriteLine($"  classic 参考    峰值={Peak(w.Classic):F4} RMS={Rms(w.Classic):F5}" +
                          $"（classic 整段 = NoteRenderer.RenderChunkInto(0,{w.Frames}) ⇒ Worldline.WorldSynthesis）");
    }

    static double MedianAp(SourceWindow w) {
        var v = new List<double>(w.Ap);
        v.Sort();
        return v.Count > 0 ? v[v.Count / 2] : 0;
    }

    internal static double Peak(ReadOnlySpan<float> x) {        double p = 0;
        foreach (float v in x) p = Math.Max(p, Math.Abs(v));
        return p;
    }

    internal static double Rms(ReadOnlySpan<float> x) {
        double s = 0;
        foreach (float v in x) s += (double)v * v;
        return x.Length > 0 ? Math.Sqrt(s / x.Length) : 0;
    }

    internal static int ChunkFrames(Context ctx) {
        double frameMs = ctx.CfgFor(ctx.Opt.Rate).FrameMs;
        return Math.Max(1, (int)Math.Round(_opt.ChunkMs / frameMs));
    }

    // ------------------------------------------------------------------ 单跑
    static int SingleRun(Context ctx) {
        if (_opt.AssertEqual) return AssertEqual(ctx);
        if (_opt.AssertReset) return AssertReset(ctx);
        int rate = _opt.Rate;
        string synth = _opt.Synth;
        int chunk = ChunkFrames(ctx);
        double gain = CliGain;
        if (synth != "classic") {
            Harness.Calibrate(ctx, synth, rate, out string log);        // M1：只诊断，不写回 Gain
            Console.WriteLine(log);
        }
        var stats = Harness.Render(ctx, synth, rate, _opt.Whole, chunk, gain);
        string outPath = string.IsNullOrEmpty(_opt.Out) ? Path.Combine(ctx.Root, "artifacts", "k0.wav") : _opt.Out;
        if (!Path.IsPathRooted(outPath)) outPath = Path.Combine(ctx.Root, outPath);
        AudioIo.WriteMonoFloat(outPath, stats.Samples, rate);
        PrintStats(synth, stats, gain);
        Console.WriteLine($"  输出            {outPath}");
        return 0;
    }

    internal static void PrintStats(string synth, RenderStats s, double gain) {
        Console.WriteLine($"  [{synth}] 样本={s.Samples.Length}（{s.Samples.Length * 1000.0 / s.Fs:F0} ms @ {s.Fs} Hz）" +
                          $" 峰值={Peak(s.Samples):F4} RMS={Rms(s.Samples):F5}");
        Console.WriteLine($"  [{synth}] 渲染={s.Ms:F1} ms RTF={s.Rtf:F4} 分配={s.AllocBytes} B（稳态 {s.SteadyAllocPerSecond:F0} B/秒）" +
                          $" 降级帧={s.Degraded} 非有限 sp={s.NonFiniteSp} 增益={gain:F6}");
        Console.WriteLine($"  [{synth}] sha256={s.Sha}");
    }

    // ------------------------------------------------------------------ A2/A3 断言
    static int AssertEqual(Context ctx) {
        int rate = _opt.Rate;
        string synth = _opt.Synth;
        int chunk = ChunkFrames(ctx);
        double gain = CliGain;
        if (synth != "classic") {
            Harness.Calibrate(ctx, synth, rate, out string log);        // M1：只诊断，不写回 Gain
            Console.WriteLine(log);
        }
        var a = Harness.Render(ctx, synth, rate, whole: false, chunkFrames: chunk, gain: gain);
        var b = Harness.Render(ctx, synth, rate, whole: true, chunkFrames: chunk, gain: gain);
        bool equal = a.Sha == b.Sha;
        Console.WriteLine($"== A2 分块 == 整段（{synth}@{rate}，chunk={chunk} 帧 = {_opt.ChunkMs:F0} ms，增益 {gain:F6}） ==");
        Console.WriteLine($"  分块 {a.Samples.Length} 样本 sha256={a.Sha}");
        Console.WriteLine($"  整段 {b.Samples.Length} 样本 sha256={b.Sha}");
        if (!equal && synth == "classic") {
            Console.WriteLine("  → 不相等；这是**已知**行为（Worldline 激励相位按调用起点重置，docs/04 V5）：" +
                              "A2 是核的构造性质，classic 列不参与该断言。");
            return 2;
        }
        Console.WriteLine(equal ? "  → 逐位相等 ✓" : "  → **不相等** ✗");
        return equal ? 0 : 2;
    }

    static int AssertReset(Context ctx) {
        string synth = _opt.Synth;
        if (synth == "classic") {
            Console.Error.WriteLine("--assert-reset 只适用于 pulse/harmonic：classic 没有流式状态可 Reset" +
                                    "（Worldline 相位按调用起点重置，见 docs/04 V5）。");
            return 1;
        }
        int rate = _opt.Rate;
        var w = ctx.Window(rate);
        var cfg = ctx.CfgFor(rate);
        int seconds = 1;
        int frames = Math.Max(1, (int)Math.Round(seconds * 1000.0 / cfg.FrameMs));
        frames = Math.Min(frames, w.Frames);
        int hop = w.Hop;
        var pframes = new PFrame[frames];
        for (int i = 0; i < frames; i++) {
            pframes[i] = new PFrame {
                F0 = w.F0[i], Ap = w.Ap[i], FrameIndex = i,
                Sp = new ReadOnlyMemory<float>(w.Sp, i * w.SpSize, w.SpSize),
            };
        }
        Harness.Calibrate(ctx, synth, rate, out string log);            // M1：只诊断，不写回 Gain
        Console.WriteLine(log);
        var kernel = Harness.Create(synth, cfg, _opt.Seed, frames + 4, w.SpScale, CliGain, _opt.AmpConvention == "sqrt");
        var first = RenderTwice(kernel, pframes, frames * hop, out var second);
        string shaFirst = AudioIo.Sha256(first);
        string shaSecond = AudioIo.Sha256(second.Span);

        Console.WriteLine($"== A3 Reset 可重渲（{synth}@{rate}，{frames} 帧 = {frames * cfg.FrameMs:F0} ms） ==");
        Console.WriteLine($"  首次     {shaFirst}");
        Console.WriteLine($"  Reset 后 {shaSecond}");
        bool equal = shaFirst == shaSecond;
        Console.WriteLine(equal ? "  → 逐位相等 ✓" : "  → **不相等** ✗");
        kernel.Dispose();
        return equal ? 0 : 2;
    }

    static float[] RenderTwice(SynthKernel kernel, PFrame[] frames, int samples, out ReadOnlyMemory<float> second) {
        var a = new float[samples];
        kernel.Push(frames);
        int total = 0;
        while (total < samples) {
            int got = kernel.Render(a.AsSpan(total));
            if (got == 0) break;
            total += got;
        }
        kernel.Reset();
        var b = new float[samples];
        kernel.Push(frames);
        total = 0;
        while (total < samples) {
            int got = kernel.Render(b.AsSpan(total));
            if (got == 0) break;
            total += got;
        }
        second = b;
        return a;
    }

    // 供 Report 使用
    internal static Options Opt => _opt;
}
