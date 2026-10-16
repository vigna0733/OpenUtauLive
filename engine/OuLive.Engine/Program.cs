using System.Diagnostics;
using OuLive.OpenUtau;
using OuLive.Protocol;
using OuLive.Render;
using OuLive.Render.Testing;
using OuLive.Synth;

namespace OuLive.Engine;

/// <summary>
/// 引擎进程入口。
///
/// 正常模式：往 stdout 打印**第一行握手 JSON**，然后常驻，等待插件通过 TCP 连接。
/// 自检模式：
///   --selftest &lt;out.wav&gt;              扮演插件跑通管线（等待引擎供数，验证正确性）
///   --selftest &lt;out.wav&gt; --realtime   按墙钟节拍消费、**不等**引擎，统计欠载（验证跟得上）
///   --sweep                           对 64/128/…/2048 各跑一遍实时模式，输出表格
///
/// 自检同时给出"按键 → 首样本"的**实际测量**（含音符起点被夹到已提交前沿带来的延迟）。
/// </summary>
public static class Program {
    public static int Main(string[] args) {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        // **K3 §12 裁K3 / §3.1 失效安全第一条**：合成核开关必须在 `Options.Parse` **之前**拦截
        // （解析器不认识这个环境变量，但它决定"走不走 new 态"⇒ 越早读越好、且要打印醒目配方）。
        var synthKernel = SynthKernelState.FromEnvironment(out string? synthLog);
        if (synthLog != null) Console.Error.WriteLine(synthLog);
        // 诊断模式必须在 `Options.Parse` **之前**：解析器不认识这个选项会直接报错退出。
        if (args.Contains("--dump-worldline") || args.Contains("--dump-type")) return DumpWorldlineSignatures(args);
        Options options;
        try {
            options = Options.Parse(args);
        } catch (Exception e) {
            Console.Error.WriteLine($"[engine] 参数错误: {e.Message}");
            PrintUsage();
            return 1;
        }
        options.SynthKernel = synthKernel;
        if (options.Help) {
            PrintUsage();
            return 0;
        }
        try {
            // 诊断：把 OpenUTAU 自己封装里对原生 worldline 函数的 P/Invoke 声明打出来
            // （用于取得 `WorldSynthesisContinuousNoise` 的**正确签名**——按 WorldSynthesis 的签名调用会访问违例）
            if (args.Contains("--dump-worldline") || args.Contains("--dump-type")) return DumpWorldlineSignatures(args);
            if (options.Sweep) return RunSweep(options);
            if (options.RenderRange != null) return RunRenderRange(options);
            return options.SelfTest != null ? RunSelfTest(options) : RunServer(options);
        } catch (Exception e) {
            Console.Error.WriteLine($"[engine] 致命错误: {e}");
            return 1;
        }
    }

    /// <summary>
    /// M1-5 离线渲染 `renderRange`：把一段区间（默认 30 s）尽可能快地渲染成 wav。
    ///
    /// **关键设计**：离线路径复用**与实时完全相同的渲染代码**——同一个 <see cref="NoteRenderer"/> +
    /// <see cref="StreamingNoteRenderer"/>，同样的分块序列（首块 = 宿主块长推出，之后稳态块长），
    /// 所以"离线结果与实时结果一致"是可以逐样本验证的，而不是两套实现互相看着像。
    /// 与实时唯一的区别是**音符落点**：实时里音符被夹到"已提交前沿"（这是实时性要求），
    /// 离线里按给定位置精确落点。因此比对时按"音符音频段"对齐，而不是按绝对文件位置。
    ///
    /// 用法：--render-range &lt;out.wav&gt; &lt;lengthMs&gt; [--note tone:atMs:lenMs ...] [--sample-rate N]
    /// </summary>
    /// <summary>
    /// V61：用 **Hn 分析**（`HnAnalysisF0In`）得到一个带谐波谱的样本，供"连续噪声"合成通路使用。
    /// 这一步**故意不进缓存**：先验证这条通路是否可用、音质是否真的更好，再决定要不要动缓存格式
    /// （加一列谐波谱会让内存/落盘都接近翻倍）。
    /// </summary>
    static AnalyzedSample AnalyzeHnSample(string wavPath, RenderConfig cfg) {
        var (samples, rate) = WavReader.Read(wavPath);
        if (rate != cfg.SampleRate) {
            // 采样率不一致时简单线性重采样（实验路径够用；正式接入要走 AnalysisCache 的口径）
            var resampled = new float[(int)((long)samples.Length * cfg.SampleRate / rate)];
            for (int i = 0; i < resampled.Length; i++) {
                double src = (double)i * rate / cfg.SampleRate;
                int i0 = (int)src;
                int i1 = Math.Min(i0 + 1, samples.Length - 1);
                double t = src - i0;
                resampled[i] = (float)(samples[i0] * (1 - t) + samples[i1] * t);
            }
            samples = resampled;
        }
        double max = 0;
        foreach (float s in samples) max = Math.Max(max, Math.Abs(s));
        Worldline.AnalyzeHn(cfg, samples, out var f0, out var sp, out var spHarmonic, out var ap);
        return new AnalyzedSample {
            WavPath = wavPath, Config = cfg, Samples = samples, F0 = f0, Sp = sp, Ap = ap,
            Frames = f0.Length, WavMax = max, SpHarmonic = spHarmonic,
        };
    }

    /// <summary>
    /// 打印 `OpenUtau.Core.dll` 里 `Worldline` 类型对**原生 worldline 函数**的 P/Invoke 声明。
    ///
    /// 为什么需要它：`worldline.dll` 导出了两个合成入口，而 `WorldSynthesisContinuousNoise`
    /// 的签名与 `WorldSynthesis` **不同**（按后者调用会 0xC0000005 访问违例，已实测）。
    /// OpenUTAU 自己的封装里必然写着正确签名 ⇒ 反射出来即可（比猜安全得多）。
    /// </summary>
    static int DumpWorldlineSignatures(string[] args = null!) {
        args ??= [];
        if (!CoreBridge.EnsureLoaded(out string message)) {
            Console.Error.WriteLine($"[engine] OpenUTAU 未加载：{message}");
            return 1;
        }
        Console.WriteLine($"[engine] OpenUTAU.Core {message}");
        var core = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => a.GetName().Name == "OpenUtau.Core");
        if (core == null) {
            Console.Error.WriteLine("[engine] 找不到已加载的 OpenUtau.Core 程序集");
            return 1;
        }
        Type? worldline = null;
        string wantType = "Worldline";
        for (int ai = 0; ai < args.Length - 1; ai++) {
            if (args[ai] == "--dump-type") wantType = args[ai + 1];
        }
        try {
            worldline = core.GetTypes().FirstOrDefault(t => t.Name == wantType);
        } catch (System.Reflection.ReflectionTypeLoadException e) {
            worldline = e.Types.FirstOrDefault(t => t?.Name == wantType);
        }
        if (worldline == null) {
            Console.Error.WriteLine($"[engine] 找不到类型 {wantType}（可用：{string.Join(", ",
                core.GetTypes().Where(t => t.Name is "Worldline" or "ResamplerItem" or "WorldlineRenderer")
                    .Select(t => t.Name))}）");
            return 1;
        }
        Console.WriteLine($"[engine] 类型 {worldline.FullName}（{core.GetName().Version}）的成员：");
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
            | System.Reflection.BindingFlags.Instance;
        // 字段与属性（M3 语义对齐用）：`ResamplerItem` 的属性名就是 UTAU flag 的来源
        foreach (var p in worldline.GetProperties(flags).OrderBy(p => p.Name, StringComparer.Ordinal)) {
            Console.WriteLine($"  [属性] {p.PropertyType.Name} {p.Name}");
        }
        foreach (var fi in worldline.GetFields(flags).OrderBy(f => f.Name, StringComparer.Ordinal)) {
            Console.WriteLine($"  [字段] {fi.FieldType.Name} {fi.Name}");
        }
        foreach (var m in worldline.GetMethods(flags).OrderBy(m => m.Name, StringComparer.Ordinal)) {
            bool native = (m.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0;
            var dllAttr = m.GetCustomAttributes(typeof(System.Runtime.InteropServices.DllImportAttribute), false)
                .OfType<System.Runtime.InteropServices.DllImportAttribute>().FirstOrDefault();
            string parameters = string.Join(", ",
                m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"));
            string tag = native
                ? $"  [原生 → {(dllAttr?.Value ?? "?")}!{dllAttr?.EntryPoint ?? m.Name}]"
                : "  [托管]";
            Console.WriteLine($"  {m.ReturnType.Name} {m.Name}({parameters}){tag}");
        }
        return 0;
    }

    /// <summary>**V88**：预卷帧数（`OULIVE_PREROLL_MS`，默认 60 ms）。离线与实时同规则 ✓。</summary>
    /// <summary>**V91**：循环质量阈值（`OULIVE_LOOP_MAX_RATIO`，默认 1.0 ✓）。离线与实时同规则 ✓。</summary>
    /// <summary>**V92**：读毫秒型环境变量（默认值 + 容错 ✓）。</summary>
    static int EnvMs(string name, int fallback) {
        string? raw = Environment.GetEnvironmentVariable(name);
        return (raw != null && int.TryParse(raw, out int v)) ? v : fallback;
    }

    static double LoopMaxRatioFromEnv() {
        string? raw = Environment.GetEnvironmentVariable("OULIVE_LOOP_MAX_RATIO");
        if (raw != null && double.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double v) && v > 0) return v;
        return 1.0;
    }

    static int PrerollFramesFromEnv() {
        string? raw = Environment.GetEnvironmentVariable("OULIVE_PREROLL_MS");
        int ms = 60;
        if (raw != null && int.TryParse(raw, out int v)) ms = v;
        return Math.Max(0, ms) / 10;
    }

    /// <summary>
    /// **K4a**：离线 new 态的实时参数源 —— 与实时 <c>EngineHost.ApplyParamsFromEnv</c> / <c>--params</c>
    /// **同一取值域与同一「缺省不重置」语义**：
    ///   ① 起步 = <c>--params "tension,breathiness,voicing,gender"</c>（缺省 0.5/0.5/1.0/0.5 = 中性）；
    ///   ② 再用 <c>OULIVE_PARAMS="tension=…,…"</c> 覆盖（环境变量 = 实时初值那条路，手动值优先）。
    /// 这样 `OULIVE_PARAMS="tension=0.95"` 的引擎离线渲染才能与尖峰同参渲染逐位对照（N3）。
    /// 只用于 new 态（classic 的 spec.Live 保持 null ⇒ classic 逐字节不变，N4）。
    /// </summary>
    static LiveParams BuildOfflineLiveParams(Options o) {
        var live = new LiveParams { BendCents = o.LiveBendCents };
        live.Set("tension", o.Params[0]);
        live.Set("breathiness", o.Params[1]);
        live.Set("voicing", o.Params[2]);
        live.Set("gender", o.Params[3]);
        string? spec = Environment.GetEnvironmentVariable("OULIVE_PARAMS");
        if (!string.IsNullOrWhiteSpace(spec)) {
            foreach (string item in spec.Split(',', StringSplitOptions.RemoveEmptyEntries)) {
                int eq = item.IndexOf('=');
                if (eq <= 0) continue;
                string key = item[..eq].Trim().ToLowerInvariant();
                if (double.TryParse(item[(eq + 1)..].Trim(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double value)) {
                    live.Set(key, value);
                }
            }
        }
        return live;
    }

    static int RunRenderRange(Options options) {
        // K3 §12 裁K3 · P5：离线连音（new 态）走独立方法（复用 Transition 全链）。
        if (!string.IsNullOrEmpty(options.Legato)) return RunRenderRangeLegato(options);
        // **离线渲染也要能指定歌词**（V56）：真机用的是 VCV 别名（如 `e あ`），
        // 而这里原来写死 `Lookup("a", tone)` ⇒ 我所有离线验证其实跑的都是**另一条 oto**
        // （`- aG4`）✗，根本验证不到用户真正听到的路径 —— 这就是"本地无法复现"的原因之一。
        // 与**实时路径一致地轮换音素表**（V68）：实时是"每弹一个音取下一个音素、
        // 遇到 key switch 复位"（Alter/Ego 风格）；离线原来只取 `Lyrics[0]` ✗
        // ⇒ 离线测试/导出与真机行为不一致（也就无法用离线验证"歌词→按键"这条能力）。
        string[] renderLyrics = options.Lyrics.Length > 0
            ? options.Lyrics.Where(l => !string.IsNullOrWhiteSpace(l)).ToArray()
            : new[] { "a" };
        if (renderLyrics.Length == 0) renderLyrics = new[] { "a" };
        int renderLyricIndex = 0;
        Console.Error.WriteLine($"[render-range] 歌词表=[{string.Join(" / ", renderLyrics)}]（{renderLyrics.Length} 个，按音符顺序取）");
        string outPath = options.RenderRange!;
        double lengthMs = options.RenderLengthMs;
        var notes = options.RenderNotes.Count > 0
            ? options.RenderNotes
            : new List<(int Tone, double AtMs, double LenMs, double ReleaseMs)> { (69, 200, 900, -1) };

        string voicebankDir = options.Voicebank ?? DefaultVoicebank();
        if (voicebankDir == null) {
            Console.Error.WriteLine("[render-range] 找不到音源，请显式传 --voicebank <dir>");
            return 1;
        }
        var vb = Voicebank.Load(voicebankDir);
        var cfg = RenderConfig.ForSampleRate(options.SampleRate);
        var cache = new AnalysisCache {
            DiskCacheDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OpenUtauLive", "analysis"),
        };

        int totalFrames = (int)(lengthMs * cfg.SampleRate / 1000.0);
        var mix = new float[totalFrames];
        var watch = Stopwatch.StartNew();
        long renderedSamples = 0;
        int voiceIndex = 0;

        foreach (var (tone, atMs, lenMs, releaseMs) in notes) {
            // key switch（复位区）：与**实时路径同规则** —— 落在该音高区间内的音符
            // 把歌词指针复位到第一个音素，并且**它自己就唱第一个音素**
            // （实时路径见 EngineHost 的 `_keySwitchLow/_keySwitchHigh`）。
            bool firstNote = true;   // V97：只对第一个音符应用 --lyric-index ✓
            if (options.KeySwitchLow >= 0 && tone >= options.KeySwitchLow && tone <= options.KeySwitchHigh) {
                renderLyricIndex = 0;
                Console.Error.WriteLine($"[render-range] tone={tone} 落在复位区 " +
                                        $"[{options.KeySwitchLow},{options.KeySwitchHigh}] ⇒ 歌词指针复位到第一个音素");
            }
            // 每个音符取下一个音素（与实时路径的 `_lyricIndex` 同规则）
            // **V97 测试钩子**：`--lyric-index <i>`（1 基 ✓）= 等价于"把选择 CC 画在第 i 档" ✓
            // ⇒ 直接把顺序指针指到它 ⇒ 渲染的歌词就是被选中的那一个 ✓（可客观验证 ✓）。
            if (options.LyricIndex > 0 && firstNote) {
                renderLyricIndex = Math.Clamp(options.LyricIndex - 1, 0, renderLyrics.Length - 1);
                Console.Error.WriteLine($"[render-range] **--lyric-index {options.LyricIndex}** ⇒ " +
                                        $"本音用歌词表第 {renderLyricIndex + 1}/{renderLyrics.Length} 项「{renderLyrics[renderLyricIndex]}」✓");
            }
            string renderLyric = renderLyrics[renderLyricIndex % renderLyrics.Length];
            renderLyricIndex++;
            firstNote = false;
            var entry = vb.Lookup(renderLyric, tone) ?? vb.Lookup("a", tone);
            if (entry == null) {
                Console.Error.WriteLine($"[render-range] 找不到 tone={tone} 的样本，跳过");
                continue;
            }
            // **把"用了哪条 oto、offset 是多少"打出来（V56）**：真机发现我们播的位置比 oto 指定的
            // 早 540 ms（于是播到了文件里靠前的"う/え"录音 ⇒ 听起来像唱了两个音素）。
            // 离线路径原来完全看不到这条信息，是"本地复现不了"的另一个原因。
            Console.Error.WriteLine($"[render-range] tone={tone} 歌词「{renderLyric}」→ 别名「{entry.Alias}」" +
                                    $" 文件 {Path.GetFileName(entry.WavFile)}" +
                                    $" offset={entry.OffsetMs:F0}ms 先行={entry.PreutteranceMs:F0}ms" +
                                    $" ⇒ 名义起播 {(entry.OffsetMs + entry.PreutteranceMs):F0} ms（帧 {(int)Math.Round((entry.OffsetMs + entry.PreutteranceMs) / 10.0)}）");
            var analyzed = options.Synth == "hn"
                ? AnalyzeHnSample(vb.WavPathOf(entry), cfg)
                : cache.Get(vb.WavPathOf(entry), cfg);
            double end = entry.CutoffMs > 0 ? -entry.CutoffMs : -entry.CutoffMs + entry.OffsetMs;
            var spec = new NoteSpec {
                Tone = tone, LengthMs = lenMs, OffsetMs = entry.OffsetMs, EndMs = end,
                ConsonantMs = entry.ConsonantMs, PreutteranceMs = entry.PreutteranceMs,
                // K3 §12 裁K3 · P7：增益与"起点覆盖"都可由 CLI 给（默认 0.7 / 原 atMs ⇒ classic 零变化）。
                Gain = options.NoteGain,
                // **M3：离线渲染也要能设置音色参数**，否则无法证明 CC/参数真的作用到音色。
                // `--params "tension,breathiness,voicing,gender"`（0..1）。默认 = worldline 中性值。
                Tension = options.Params[0],
                Breathiness = options.Params[1],
                Voicing = options.Params[2],
                Gender = options.Params[3],
                // **V88：预卷必须与实时路径同规则** ✗→✓
                // （只接实时、没接离线 ⇒ 我本地测"辅音有没有包含进来"时怎么调都一样 ✗，白跑一轮 ✓）
                PrerollFrames = PrerollFramesFromEnv(),
                OneShot = Environment.GetEnvironmentVariable("OULIVE_SUSTAIN") == "oneshot",   // V89 ✓
                UseLoop = Environment.GetEnvironmentVariable("OULIVE_SUSTAIN") == "loop",       // V91 ✓
                LoopQualityMaxRatio = LoopMaxRatioFromEnv(),                                     // V91 ✓
                LoopFadeFrames = Math.Max(0, EnvMs("OULIVE_LOOP_FADE_MS", 120)) / 10,             // V92 ✓
                // **V96**：实时参数容器 —— 用 `--live-bend` 时把弯音写进去，
                // 走的就是插件弯音事件那条路 ✓（这样"弯音有没有作用到音高"可以被客观验证 ✓）
                // **K4a**：new 态时同一容器还承载**四个音色参数**（`--params` 起步 + `OULIVE_PARAMS` 覆盖）
                // ⇒ 离线 new 渲染与实时 new 逐帧读同一份 LiveParams（N3 一致性前提）。
                Live = options.SynthKernel?.Enabled == true
                    ? BuildOfflineLiveParams(options)
                    : (options.LiveBendCents != 0
                        ? new LiveParams { BendCents = options.LiveBendCents }
                        : null),
            };
            var renderer = new NoteRenderer(analyzed, cfg, spec);
            using var stream = options.SynthKernel?.CreateStream(renderer) ?? new ClassicNoteStream(renderer, 1);
            // 与实时完全相同的分块序列：首块由宿主块长推出，随后稳态块长
            int firstChunk = Math.Max(2,
                (int)Math.Ceiling((double)options.HostBlock / cfg.HopSize) + 1);
            long atSample = (long)((options.AtMs ?? atMs) * cfg.SampleRate / 1000.0);
            // 释放：与实时提交路径完全相同的规则（note_off 之后线性淡出 sampleRate/12 个样本）
            long releaseAt = (!options.NoRelease && releaseMs > 0) ? (long)(releaseMs * cfg.SampleRate / 1000.0) : -1;
            // K3 §12 裁K3 · P7：`--no-release` ⇒ 关掉淡出（R2 逐位桥口径；classic 默认不变）
            long releaseSamples = cfg.SampleRate / 12;
            bool firstPass = true;
            voiceIndex++;
            Action<long, ReadOnlySpan<float>> sink = (pos, span) => {
                long absolute = atSample + pos;
                for (int i = 0; i < span.Length; i++) {
                    long index = absolute + i;
                    if (index < 0 || index >= mix.Length) continue;
                    double value = span[i];
                    if (releaseAt >= 0 && index > releaseAt) {
                        double fade = 1.0 - (double)(index - releaseAt) / releaseSamples;
                        if (fade <= 0) continue;
                        value *= fade;
                    }
                    mix[index] += (float)value;
                }
                renderedSamples += span.Length;
            };
            while (!stream.IsRendered) {
                stream.RenderNext(firstPass ? firstChunk : options.ChunkFrames, sink);
                firstPass = false;
            }
            stream.Flush(sink);
        }
        watch.Stop();

        double peak = 0, sum = 0;
        foreach (var s in mix) {
            peak = Math.Max(peak, Math.Abs(s));
            sum += (double)s * s;
        }
        if (options.Format == "float") {
            WavReader.WriteMonoFloat(options.RenderRange!, mix, cfg.SampleRate);
        } else {
            WavReader.WriteMono16(options.RenderRange!, mix, cfg.SampleRate);
        }
        double seconds = lengthMs / 1000.0;
        Console.WriteLine("== M1-5 离线渲染（renderRange）==");
        Console.WriteLine($"  合成核          {(options.SynthKernel?.Enabled == true ? "new（谐波+活气+连音）" : "classic")}" +
                          $"｜格式={options.Format}｜release={(options.NoRelease ? "关" : "开")}｜gain={options.NoteGain:F3}" +
                          $"｜at={(options.AtMs?.ToString("F0") ?? "（按 --note）")}");
        Console.WriteLine($"  音源/采样率     {vb.Name} / {cfg.SampleRate} Hz");
        Console.WriteLine($"  区间            {lengthMs:F0} ms（{totalFrames} 帧），{notes.Count} 个音符");
        Console.WriteLine($"  渲染耗时        {watch.Elapsed.TotalMilliseconds:F0} ms ⇒ **{seconds / watch.Elapsed.TotalSeconds:F1}x 实时**");
        Console.WriteLine($"  峰值 / RMS      {peak:F4} / {Math.Sqrt(sum / Math.Max(1, totalFrames)):F5}");
        Console.WriteLine($"  输出            {outPath}");
        return 0;
    }

    /// <summary>
    /// **K3 §12 裁K3 · P5**：引擎**离线**连音渲染（`--render-range <out> --legato "67,62,60"`）。
    /// 复用 <c>Transition</c> 全链（BuildChain：oto 三字段 + 特征域 morph），核渲染口径与
    /// SynthSpike 的 <c>Harness.RenderChain(whole:true)</c> **逐行同构**（整链一次 Push + 拉满）
    /// ⇒ R5「引擎版 legato == SynthSpike 版逐位」的前提由构造保证。
    /// 仅 new 态支持（classic 没有 Transition）；classic 下退回错误而非静默降级（宁停勿猜）。
    /// </summary>
    static int RunRenderRangeLegato(Options options) {
        var state = options.SynthKernel;
        if (state == null || !state.Enabled) {
            Console.Error.WriteLine("[render-range][legato] **离线连音只支持 new 态**（OULIVE_SYNTHK=new）；" +
                                    "当前是 classic ⇒ 失效安全：不猜，直接退出（可用 classic 的单音符 --note 路径）");
            return 3;
        }
        if (options.ModDepthOverride.HasValue) state.ModDepth = options.ModDepthOverride.Value;
        string voicebankDir = options.Voicebank ?? DefaultVoicebank();
        if (voicebankDir == null) {
            Console.Error.WriteLine("[render-range][legato] 找不到音源，请显式传 --voicebank <dir>");
            return 1;
        }
        var vb = Voicebank.Load(voicebankDir);
        var cfg = RenderConfig.ForSampleRate(options.SampleRate);
        var cache = new AnalysisCache {
            DiskCacheDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OpenUtauLive", "analysis"),
        };
        var tones = options.Legato!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.Parse(s, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var lyrics = options.Lyrics.Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
        if (lyrics.Length == 0) lyrics = ["a"];
        Console.Error.WriteLine($"[render-range][legato] {tones.Length} 音符，每音 {options.LegatoMs:F0} ms；" +
                                $"歌词轮换表=[{string.Join(" / ", lyrics)}]；合成核=new(mod depth={state.ModDepth:F2})");

        var notes = new List<Transition.NoteChain>();
        for (int i = 0; i < tones.Length; i++) {
            string lyric = lyrics[i % lyrics.Length];
            var entry = vb.Lookup(lyric, tones[i]) ?? vb.Lookup("a", tones[i]);
            if (entry == null) {
                Console.Error.WriteLine($"[render-range][legato] 找不到 tone={tones[i]} 的样本，退出");
                return 1;
            }
            var analyzed = cache.Get(vb.WavPathOf(entry), cfg);
            double end = entry.CutoffMs > 0 ? -entry.CutoffMs : -entry.CutoffMs + entry.OffsetMs;
            var spec = new NoteSpec {
                Tone = tones[i], LengthMs = options.LegatoMs, OffsetMs = entry.OffsetMs, EndMs = end,
                ConsonantMs = entry.ConsonantMs, PreutteranceMs = entry.PreutteranceMs,
                Gain = options.NoteGain, PrerollFrames = PrerollFramesFromEnv(),
                OneShot = Environment.GetEnvironmentVariable("OULIVE_SUSTAIN") == "oneshot",
                UseLoop = Environment.GetEnvironmentVariable("OULIVE_SUSTAIN") == "loop",
                LoopQualityMaxRatio = LoopMaxRatioFromEnv(),
                LoopFadeFrames = Math.Max(0, EnvMs("OULIVE_LOOP_FADE_MS", 120)) / 10,
            };
            var r = new NoteRenderer(analyzed, cfg, spec);
            notes.Add(new Transition.NoteChain {
                Tone = tones[i], NominalF0 = MusicMath.ToneToFreq(tones[i]),
                Frames = r.BuildAllFrames(),                       // 原始帧（调制在链上逐帧施加，与 SynthSpike 同口径）
                Oto = new OtoTransFields(entry.OverlapMs, entry.ConsonantMs, entry.CutoffMs),
                Alias = entry.Alias,
            });
            Console.Error.WriteLine($"[render-range][legato]   音符 {i}: tone={tones[i]} 别名「{entry.Alias}」" +
                                    $" oto overlap={entry.OverlapMs:F0} consonant={entry.ConsonantMs:F0} cutoff={entry.CutoffMs:F0} ms" +
                                    $" 帧数={notes[^1].Frames.Length}");
        }
        var trans = new Transition(new TransConfig { FrameMs = cfg.FrameMs, OverlapOverrideMs = 0, GlideCents = 0, ConsStretch = 1, WindowFloorMs = 0 });
        var chain = trans.BuildChain(notes, out var info);
        SustainModulator? mod = null;
        if (state.ModDepth > 0) {
            mod = new SustainModulator(ModConfig.Preset().WithCli(state.ModDepth, 3.0, 0.5), state.ModSeed) { SustainStartFrame = 0 };
            mod.EnsureCapacity(chain.Length + 4);
        }
        int hop = cfg.HopSize;
        var result = new float[(long)chain.Length * hop];
        var kernel = new HarmonicKernel(cfg.SampleRate, cfg.HopSize, cfg.SpSize, state.Seed, chain.Length + 4,
            state.SpScale, state.AmpSqrt) { Gain = options.NoteGain };
        double frameSec = (double)hop / cfg.SampleRate;
        var buf = new PFrame[chain.Length];
        for (int i = 0; i < chain.Length; i++) {
            buf[i] = mod != null ? mod.Modulate(chain[i], i, i * frameSec) : chain[i];
        }
        // **K4a**：四参数特征域 Shaper（Push 前；与实时 new 的 FrameAt 同一处语义）。
        // 中性时 Shaper 直接返回 ⇒ 现有 legato 锚逐位不变。
        {
            var live = BuildOfflineLiveParams(options);
            var fp = new FeatureParams(live.Tension, live.Breathiness, live.Voicing, live.Gender);
            if (!fp.IsNeutral) new FeatureShaper().Shape(buf, fp);
        }
        kernel.Push(buf);
        int total = 0;
        while (total < result.Length) {
            int got = kernel.Render(result.AsSpan(total));
            if (got == 0) break;
            total += got;
        }
        kernel.Dispose();

        string outPath = options.RenderRange!;
        if (options.Format == "float") WavReader.WriteMonoFloat(outPath, result, cfg.SampleRate);
        else WavReader.WriteMono16(outPath, result, cfg.SampleRate);
        Console.WriteLine("== K3 离线连音（renderRange --legato，new 核）==");
        Console.WriteLine($"  音符序列        {string.Join(",", tones)}（每音 {options.LegatoMs:F0} ms）");
        Console.WriteLine($"  合成链          {info.TotalFrames} 帧（{info.TotalFrames * cfg.FrameMs:F0} ms），morph 窗 {info.MorphWindows.Count} 个");
        Console.WriteLine($"  调制            depth={state.ModDepth:F2}（0=off），seed=0x{state.ModSeed:X}，SustainStartFrame=0");
        Console.WriteLine($"  格式/增益       {options.Format} / {options.NoteGain:F3}");
        Console.WriteLine($"  输出            {outPath}（{result.Length} 样本，sha256={Sha256Hex(result)}）");
        return 0;
    }

    /// <summary>样本字节 sha256（与仪器侧 <c>AudioIo.Sha256</c> 同口径：对 float 原始字节，不含 WAV 头）。</summary>
    internal static string Sha256Hex(ReadOnlySpan<float> samples) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples))).ToLowerInvariant();

    /// <summary>
    /// M1-7 故障注入调度：`--simulate-crash N` 在 N 毫秒后硬杀进程，
    /// `--simulate-stall N M` 在 N 毫秒后暂停提交 M 毫秒。两者都只影响引擎自身，
    /// 宿主（插件）那边必须自己活着并把读路径退化成静音。
    /// </summary>
    static void ScheduleFaultInjection(EngineHost host, Options options) {
        if (options.CrashAfterMs < 0 && options.StallAfterMs < 0) return;
        new Thread(() => {
            if (options.StallAfterMs >= 0) {
                Thread.Sleep(Math.Max(0, options.StallAfterMs));
                host.StallFor(options.StallDurationMs);
            }
            if (options.CrashAfterMs >= 0) {
                Thread.Sleep(Math.Max(0, options.CrashAfterMs));
                EngineHost.Crash();
            }
        }) { IsBackground = true, Name = "ou-live-fault" }.Start();
    }

    static int RunServer(Options options) {
        ReportOpenUtau();
        // **服务模式也必须有一个音源**：插件部署形态下引擎是被 DAW 拉起来的，
        // 若没有 --voicebank 又没人设 OULIVE_VOICEBANK，早先这里就"什么都不加载"⇒
        // 每个音符都被 StartNote 静默丢弃 ⇒ 插件永远没声音、且毫无报错（FL 实测踩到）。
        // 所以这里显式兜底到合成音源，并把最终用的音源打进日志。
        string? voicebankDir = options.Voicebank ?? DefaultVoicebank();
        if (voicebankDir != null && !Directory.Exists(voicebankDir)) {
            try {
                SyntheticVoicebank.Generate(voicebankDir);
            } catch (Exception e) {
                Console.Error.WriteLine($"[engine] 合成音源生成失败：{e.Message}");
            }
        }
        if (options.Voicebank == null) {
            Console.Error.WriteLine($"[engine] 未指定 --voicebank（也没设 OULIVE_VOICEBANK），" +
                                    $"回退到合成音源：{voicebankDir ?? "（无可用音源）"}");
        }
        if (voicebankDir == null || !Directory.Exists(voicebankDir)) {
            Console.Error.WriteLine("[engine] **没有可用音源**：按键不会有声音。" +
                                    "请用 --voicebank <dir> 或设置环境变量 OULIVE_VOICEBANK");
        }
        using var host = new EngineHost(options.Instance, options.SampleRate, voicebankDir,
            options.HostBlock, options.ChunkFrames, options.AttachShm, options.SynthKernel);
        host.Start();
        // **V99：歌词表优先从"文件"读** ✓✓ —— 优先级 **文件 > 环境变量** ✓
        //
        // 为什么：环境变量方式换歌要**粘贴一条几十上百项的巨长字符串** ✗（用户已遇到：
        // "原本的歌词表还在呢" ✓ —— 老表留在用户环境里一直生效，新表反而没生效 ✓）。
        // 现在改成：
        //   · 文件 `%LOCALAPPDATA%\OpenUtauLive\lyrics.txt`（可用 `OULIVE_LYRICS_FILE` 指定 ✓）
        //   · 分隔符：`|` **或换行**都可以 ✓（一行一个音素最直观 ✓）
        //   · **文件存在 ⇒ 文件优先** ✓ ⇒ 旧环境变量不会再干扰 ✓
        //   · 两者都没有 ⇒ 保持默认（只有 `a`）✓
        //
        // **K5 B1（F1 表格式）**：同一文件里**出现 `#!oulive-table 1` 表头 ⇒ 走新解析器**
        // （`TableLoader.ParseModern`：`[meta]/[bind]/[table]` 三段 + `#` 注释 + 行尾 metadata 列）。
        // **没有表头 ⇒ 下面这段 legacy 裸列表解析一字未改** —— 这就是"旧输入逐字节不变"的 opt-in 锚
        // （G5 口径，`tasks/K5` §12 R1）。
        // **K5 B2/B3**：`[bind]` 现已**生效**（`cc` / `cc-mode` / `cc-base`；`select-mode` 缺省 hold = 现状；
        // **B3** `note` / `note-mode` / `note-sound` / `note-target` = NoteNumber→表下标选择器，缺省关 R4），
        // 由 `EngineHost.ApplyBindRegistry` 接线 —— 只在**新格式文件**（opt-in）里出现 `[bind]` 时才起作用，
        // legacy/env 输入完全不受影响。env `OULIVE_CC_LYRIC` 仍可覆盖 `[bind] cc`（兼容既有部署）。
        // `[meta] voicebank` 仍只打印、不改运行时音源（R11/R-30）。
        {
            string? tablePath = Environment.GetEnvironmentVariable("OULIVE_LYRICS_FILE");
            if (string.IsNullOrWhiteSpace(tablePath)) {
                tablePath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OpenUtauLive", "lyrics.txt");
            }
            string? source = null;
            string[] parts = Array.Empty<string>();
            // 新格式已自行处理（含诊断/报错）⇒ 不再回落 env / 默认「a」日志（那些是 legacy 语义）。
            bool tableFileHandled = false;
            if (File.Exists(tablePath)) {
                string raw = File.ReadAllText(tablePath, System.Text.Encoding.UTF8);
                if (TableLoader.TryReadHeader(raw, out int tableVersion, out string tableHeader)) {
                    tableFileHandled = true;
                    LoadModernTable(host, raw, tableVersion, tableHeader, tablePath);
                } else {
                    // ==== legacy 裸列表（K5 之前原样；G5 铁律：旧输入逐字节不变）====
                    parts = raw.Split(new[] { '|', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                               .Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
                    source = $"文件 {tablePath}";
                }
            }
            if (!tableFileHandled) {
                if (parts.Length == 0) {
                    string? envLyrics = Environment.GetEnvironmentVariable("OULIVE_LYRICS");
                    if (!string.IsNullOrWhiteSpace(envLyrics)) {
                        parts = envLyrics.Split('|', StringSplitOptions.RemoveEmptyEntries)
                                         .Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
                        source = "环境变量 OULIVE_LYRICS";
                    }
                }
                if (parts.Length > 0) {
                    host.SetInitialLyrics(parts);
                    Console.Error.WriteLine($"[engine] 歌词表来自 {source}：{parts.Length} 项" +
                                            $"（首项「{parts[0]}」、末项「{parts[parts.Length - 1]}」）✓");
                } else {
                    Console.Error.WriteLine($"[engine] 没有歌词表 ⇒ 只有默认的「a」" +
                                            $"（可以写 {tablePath}，或用 OULIVE_LYRICS ✓）");
                }
            }
        }
        ScheduleFaultInjection(host, options);
        Console.WriteLine(host.HandshakeJson());   // 契约：握手必须是 stdout 的第一行
        Console.Out.Flush();
        Console.Error.WriteLine($"[engine] 已就绪：port={host.Port} shm={host.SharedMemoryName} " +
                                $"rate={options.SampleRate} block={options.HostBlock} " +
                                $"chunk={host.SteadyChunkFrames}/首块={host.FirstChunkFrames} 帧");
        using var stop = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) => {
            e.Cancel = true;
            stop.Set();
        };
        // 控制面的 `bye`（插件卸载/DAW 退出）也必须能让进程退出：
        // 早先 `bye` 只取消引擎内部的 CTS，Main 仍在等 Ctrl+C，于是"bye 之后进程不退"（M1-2 联调发现）。
        WaitHandle.WaitAny(new[] { stop.WaitHandle, host.ShutdownRequested.WaitHandle });
        Console.Error.WriteLine("[engine] 退出");
        return 0;
    }

    /// <summary>
    /// **K5 B1**：新格式表文件（`#!oulive-table N`）的引擎接线 —— 解析 → **文件级诊断日志** → 建表。
    ///
    /// 只在检测到新表头时调用；legacy / env 路径一字未改（G5 旧输入不变锚）。
    /// **格式错误** ⇒ 打印**明确报错行号**，并**澄清兼容分支选择**：表头存在即**不降级为 legacy**
    /// （降级会把表头/段名当成歌词音素），本文件不加载表（保留默认「a」）。
    /// </summary>
    static void LoadModernTable(EngineHost host, string raw, int version, string headerLine, string tablePath) {
        TableFile table;
        try {
            table = TableLoader.ParseModern(raw, version, headerLine);
        } catch (TableFormatException e) {
            Console.Error.WriteLine($"[engine] **表文件格式错误**（{tablePath} 第 {e.Line} 行）：{e.Message}");
            Console.Error.WriteLine("[engine] ⇒ 表头 `#!oulive-table` 存在 ⇒ **不降级为 legacy**" +
                                    "（否则会把表头/段名当成歌词音素）；本文件**不加载表**（保留默认「a」）。" +
                                    "请修正该行，或删掉表头改回 legacy 一行一式。");
            return;
        }
        string sections = table.Sections.Count > 0 ? string.Join("/", table.Sections) : "（无）";
        string span = table.Rows.Count > 0
            ? $"（首项「{table.Rows[0].Lyric}」、末项「{table.Rows[^1].Lyric}」）"
            : string.Empty;
        Console.Error.WriteLine($"[engine] 表文件识别为**新格式** `{headerLine}`：来源=文件 {tablePath}；" +
                                $"段=[{sections}]；表条目 {table.Rows.Count} 项{span} ✓");
        foreach (string d in table.Diag) Console.Error.WriteLine($"[engine] 表文件诊断：{d}");
        if (table.Config.Meta.Count > 0) {
            Console.Error.WriteLine($"[engine] 表 [meta]：{DescribeKv(table.Config.Meta)}" +
                                    "（**仅记录**，不影响运行时音源 —— R11/R-30）");
        }
        if (table.Config.Bind.Count > 0) {
            string applied = host.ApplyBindRegistry(table.Config.Bind);
            Console.Error.WriteLine($"[engine] 表 [bind]：激活 {table.Config.Bind.Count} 项 ⇒ {applied}");
        }
        if (table.Rows.Count > 0) {
            host.SetInitialLyrics(table.Rows.Select(r => r.Lyric).ToArray());
        } else {
            Console.Error.WriteLine("[engine] 表文件（新格式）没有 [table] 条目 ⇒ 只有默认的「a」");
        }
    }

    static string DescribeKv(Dictionary<string, string> kv) =>
        string.Join("；", kv.Select(p => $"{p.Key}={p.Value}"));

    // ---------------------------------------------------------------- 自检

    static int RunSelfTest(Options options) {
        string voicebankDir = options.Voicebank ?? DefaultVoicebank();
        if (voicebankDir == null) {
            Console.Error.WriteLine("[selftest] 找不到测试音源，请显式传 --voicebank <dir>");
            return 1;
        }
        // **只有默认的测试音源才由我们生成**。用户用 --voicebank 指定的音源一律只读：
        // 早先无条件调用生成器，把它指向用户音源时写进了合成样本（R-30 记录的事故）。
        if (options.Voicebank == null) {
            SyntheticVoicebank.Generate(voicebankDir);
        } else if (!Directory.Exists(voicebankDir)) {
            Console.Error.WriteLine($"[selftest] 音源目录不存在：{voicebankDir}");
            return 1;
        }

        using var host = new EngineHost(options.Instance, options.SampleRate, voicebankDir, options.HostBlock, options.ChunkFrames, options.AttachShm, options.SynthKernel);
        host.Start();
        var readyWatch = Stopwatch.StartNew();
        while (!host.Ready && readyWatch.Elapsed < TimeSpan.FromSeconds(30)) Thread.Sleep(20);
        if (!host.Ready) {
            Console.Error.WriteLine("[selftest] 音源预热超时");
            return 1;
        }

        Console.WriteLine("== OuLive.Engine 端到端自检 ==");
        Console.WriteLine($"  采样率/块长     : {options.SampleRate} Hz / {options.HostBlock} 帧" +
                          $"（{options.HostBlock * 1000.0 / options.SampleRate:F2} ms）");
        Console.WriteLine($"  块长策略        : 首块 {host.FirstChunkFrames} 帧 / 稳态 {host.SteadyChunkFrames} 帧" +
                          $"（交叉淡化 {EngineHost.CrossfadeFrames} 帧）");
        Console.WriteLine($"  提交前瞻        : {host.Shared.RenderAheadFrames} 帧" +
                          $"（{host.Shared.RenderAheadFrames * 1000.0 / options.SampleRate:F1} ms）");

        var result = Play(host, options, paced: options.Realtime, seconds: 0.9);
        Console.WriteLine($"  演奏时长        : {result.TotalFrames} 帧（{result.TotalFrames * 1000.0 / options.SampleRate:F0} ms）");
        Console.WriteLine($"  起音音符数      : {host.NotesStarted}");
        Console.WriteLine($"  峰值 / RMS      : {result.Peak:F4} / {result.Rms:F5}  {(result.Peak > 0.01 ? "有声音 OK" : "**静音，异常**")}");
        Console.WriteLine($"  预热用时        : {result.PrimeMs:F1} ms");
        Console.WriteLine($"  按键→首样本     : {result.OnsetMs:F1} ms  {(result.OnsetMs < 60 ? "OK" : "**偏大**")}");
        Console.WriteLine($"  欠载块数        : {result.Underruns}（引擎未及时供数的块）{(result.Underruns == 0 ? " OK" : " **异常**")}");
        Console.WriteLine($"  首块最大等待    : {result.MaxWaitMs:F1} ms（非实时模式下的等待，仅作参考）");
        Console.WriteLine($"  引擎统计        : 已提交 {host.Shared.AudioWriteHead} 帧, overrun={host.Shared.OverrunCount}, 缓存命中率={host.StatsHitRate:P0}");

        if (options.SelfTest != null) {
            string outPath = options.SelfTest;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            WavReader.WriteMono16(outPath, result.Samples, options.SampleRate);
            Console.WriteLine($"  输出            : {outPath}");
        }

        bool pass = result.Peak > 0.01 && result.Underruns == 0;
        Console.WriteLine(pass ? "== 自检通过 ==" : "== 自检未通过 ==");
        return pass ? 0 : 2;
    }

    /// <summary>对多种宿主块长各跑一遍**实时节拍**消费，看引擎是否跟得上、首音延迟多少。</summary>
    static int RunSweep(Options options) {
        string voicebankDir = options.Voicebank ?? DefaultVoicebank();
        if (voicebankDir == null) {
            Console.Error.WriteLine("[sweep] 找不到测试音源");
            return 1;
        }
        if (options.Voicebank == null) {
            SyntheticVoicebank.Generate(voicebankDir);   // 同 RunSelfTest：用户音源只读
        } else if (!Directory.Exists(voicebankDir)) {
            Console.Error.WriteLine($"[sweep] 音源目录不存在：{voicebankDir}");
            return 1;
        }
        Console.WriteLine("== 宿主块长扫描（实时节拍消费，不等引擎）==");
        Console.WriteLine("  块长    首块帧  提交前瞻   欠载块  按键→首样本   峰值     引擎余量");
        int failures = 0;
        foreach (int block in new[] { 64, 128, 256, 512, 1024, 2048 }) {
            var probe = new Options {
                Instance = Guid.NewGuid().ToString("N"),
                SampleRate = options.SampleRate,
                Voicebank = voicebankDir,
                HostBlock = block,
                ChunkFrames = options.ChunkFrames,
                SynthKernel = options.SynthKernel,
            };
            using var host = new EngineHost(probe.Instance, probe.SampleRate, voicebankDir, options.HostBlock, options.ChunkFrames, options.AttachShm, probe.SynthKernel);
            host.Start();
            var ready = Stopwatch.StartNew();
            while (!host.Ready && ready.Elapsed < TimeSpan.FromSeconds(30)) Thread.Sleep(20);
            var result = Play(host, probe, paced: true, seconds: 0.6);
            double covered = host.FirstChunkFrames * 1000.0 / (probe.SampleRate / 100.0); // 首块覆盖毫秒
            if (result.Underruns > 0 || result.Peak <= 0.01) failures++;
            Console.WriteLine($"  {block,5}  {host.FirstChunkFrames,6}  {host.Shared.RenderAheadFrames,8}  " +
                              $"{result.Underruns,6}  {result.OnsetMs,10:F1} ms  {result.Peak,6:F3}  " +
                              $"{(result.Underruns == 0 ? "跟得上" : $"**跟不上**（首次 {result.FirstUnderrunMs:F1} ms, " +
                                $"ring={result.FrontierAtUnderrun}, engine={result.EngineFrontier}）")}");
        }
        Console.WriteLine(failures == 0
            ? "== 扫描通过：所有块长下 0 欠载 =="
            : $"== 扫描未通过：{failures} 个块长出现欠载 ==");
        return failures == 0 ? 0 : 2;
    }

    sealed class PlayResult {
        public float[] Samples = [];
        public int TotalFrames;
        public double Peak;
        public double Rms;
        public int Underruns;
        public double MaxWaitMs;
        public double OnsetMs;
        public double PrimeMs;
        public double FirstUnderrunMs;
        public long FrontierAtUnderrun;
        public long EngineFrontier;
    }

    /// <summary>扮演插件的播放循环。<paramref name="paced"/> = true 时按墙钟节拍消费（真实宿主行为）。</summary>
    static PlayResult Play(EngineHost host, Options options, bool paced, double seconds) {
        var shm = host.Shared;
        int sampleRate = options.SampleRate;
        int block = options.HostBlock;
        int totalFrames = (int)(sampleRate * seconds);
        var result = new PlayResult { TotalFrames = totalFrames, Samples = new float[totalFrames] };
        var buffer = new float[block * 2];

        // 预热：等引擎把**内部渲染前瞻**填满（这样提交随时有料可发），再开始消费。
        // 真实插件也一样——进程在加载/激活阶段就在跑，轮到用户演奏时早就在产数据了；
        // 不等的话测到的是"进程刚起来的冷启动"，不是稳态跟随能力。
        shm.Playhead = 0;
        var prime = Stopwatch.StartNew();
        while ((host.RenderFrontier < host.RenderAheadSamples || shm.AudioWriteHead < host.CommitAheadSamples)
               && prime.ElapsedMilliseconds < 2000) {
            Thread.Sleep(1);
        }
        result.PrimeMs = prime.Elapsed.TotalMilliseconds;

        // 预热完成之后才按键：这样测到的首音延迟就是稳态的（首音会被夹到当前已提交前沿）
        if (EngineHost.TraceEnabled) {
            Console.Error.WriteLine($"[trace] {Environment.TickCount64} 测试按键推送（playhead={shm.Playhead} " +
                                    $"writeHead={shm.AudioWriteHead} primeMs={result.PrimeMs:F1}）");
        }
        shm.TryPushEvent(new OuLiveEvent {
            Type = (int)OuLiveEventType.NoteOn, A = 69, B = 0, Value = 1.0f, SampleTime = 0,
        });

        var clock = Stopwatch.StartNew();
        var wait = new Stopwatch();
        bool noteOffSent = false;
        int firstSound = -1;

        for (long pos = 0; pos < totalFrames; pos += block) {
            int n = (int)Math.Min(block, totalFrames - pos);
            shm.Playhead = pos;

            if (paced) {
                // 真实宿主：到点就必须交付，不会等引擎。
                // 但节拍方式要像驱动：先用 Sleep(0) 让出时间片，最后 1 ms 才自旋。
                // 紧自旋会把同进程的引擎渲染线程挤掉（实测渲染线程被饿 15 ms → 欠载）。
                double targetMs = pos * 1000.0 / sampleRate;
                while (true) {
                    double remaining = targetMs - clock.Elapsed.TotalMilliseconds;
                    if (remaining <= 0) break;
                    if (remaining > 1.0) Thread.Sleep(0);
                    else Thread.SpinWait(40);
                }
            } else {
                // 只验证管线正确性：等引擎供数
                wait.Restart();
                while (shm.AudioWriteHead < pos + n && wait.ElapsedMilliseconds < 3000) Thread.Sleep(1);
                wait.Stop();
                result.MaxWaitMs = Math.Max(result.MaxWaitMs, wait.Elapsed.TotalMilliseconds);
            }

            if (!noteOffSent && pos >= sampleRate * 0.4) {
                shm.TryPushEvent(new OuLiveEvent {
                    Type = (int)OuLiveEventType.NoteOff, A = 69, B = 0, Value = 0.5f, SampleTime = pos,
                });
                noteOffSent = true;
            }

            int got = shm.ReadAudio(pos, buffer.AsSpan(0, n * 2));
            if (got == 0) {
                if (result.Underruns == 0) {
                    result.FirstUnderrunMs = pos * 1000.0 / sampleRate;
                    result.FrontierAtUnderrun = shm.AudioWriteHead;
                    result.EngineFrontier = host.CommitFrontier;
                    Console.Error.WriteLine($"[consumer t={clock.Elapsed.TotalMilliseconds:F2}ms] 欠载 pos={pos} ring={shm.AudioWriteHead} commit={host.CommitFrontier} final={host.RenderFrontier} voices={shm.PendingEventCount}");
                }
                result.Underruns++;
                continue;
            }
            for (int i = 0; i < n; i++) {
                float value = buffer[i * 2];
                result.Samples[pos + i] = value;
                result.Peak = Math.Max(result.Peak, Math.Abs(value));
                if (firstSound < 0 && Math.Abs(value) > 0.01) firstSound = (int)(pos + i);
            }
            shm.AudioReadHead = pos + n;
        }

        double sum = 0;
        foreach (var s in result.Samples) sum += (double)s * s;
        result.Rms = Math.Sqrt(sum / Math.Max(1, totalFrames));
        result.OnsetMs = firstSound < 0 ? double.NaN : firstSound * 1000.0 / sampleRate;
        return result;
    }

    // ---------------------------------------------------------------- 杂项

    /// <summary>
    /// 构建指纹：**取所有 `OuLive.*.dll` 里最新的一个**。
    ///
    /// 踩过两次坑：①只看 apphost exe——.NET 重新编译不会重写它；②只看 `OuLive.Engine.dll`——
    /// 而渲染改动落在 `OuLive.Render.dll`（实测：Render 12:18 而 Engine 11:51，指纹会给出错误结论）。
    /// </summary>
    static string BuildStamp() {
        var parts = new List<string>();
        try {
            string exePath = Environment.ProcessPath ?? "";
            if (exePath.Length > 0 && File.Exists(exePath)) {
                parts.Add($"exe={new FileInfo(exePath).LastWriteTime:HH:mm:ss}");
            }
            string? dir = Path.GetDirectoryName(exePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) {
                DateTime newest = DateTime.MinValue;
                string newestName = "";
                foreach (string dll in Directory.GetFiles(dir, "OuLive.*.dll")) {
                    var info = new FileInfo(dll);
                    if (info.LastWriteTime > newest) {
                        newest = info.LastWriteTime;
                        newestName = info.Name;
                    }
                }
                if (newestName.Length > 0) {
                    parts.Add($"最新程序集={newestName}@{newest:yyyy-MM-dd HH:mm:ss}");
                }
            }
        } catch { }
        return parts.Count > 0 ? string.Join(" ", parts) : "未知";
    }

    static void ReportOpenUtau() {
        // **构建指纹**：宿主（FL）拉起的到底是哪一版引擎，必须一眼可见——
        // 上一轮就吃过亏：用户复制时 FL 还开着，引擎文件被占用没换成功，
        // 而引擎日志里没有任何版本信息，于是"修复没生效"被误读成"修复无效"。
        Console.Error.WriteLine($"[engine] 构建={BuildStamp()} 文件={Environment.ProcessPath}");
        // 诊断绝不能让引擎起不来：任何一步失败都只记日志（对应风险 R-20）。
        try {
            if (!CoreBridge.EnsureLoaded(out string message)) {
                Console.Error.WriteLine($"[engine] OpenUTAU 未加载：{message}");
                return;
            }
            Console.Error.WriteLine($"[engine] OpenUTAU.Core {message}");
            var failed = CoreBridge.SelfCheck().Where(c => !c.Ok).ToArray();
            if (failed.Length > 0) {
                Console.Error.WriteLine($"[engine] 自检缺失 {failed.Length} 项：" + string.Join(", ", failed.Select(f => f.Name)));
            } else {
                Console.Error.WriteLine("[engine] OpenUTAU 自检通过（关键类型/方法齐备）");
            }
            if (CoreBridge.SmokeTestNative(out string detail)) {
                Console.Error.WriteLine($"[engine] 原生 smoke test OK：{detail}");
            } else {
                Console.Error.WriteLine($"[engine] 原生 smoke test 失败：{detail}");
            }
        } catch (Exception e) {
            Console.Error.WriteLine($"[engine] OpenUTAU 自检异常（已忽略，不影响引擎启动）：{e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// 没指定 `--voicebank` 时的兜底：用合成音源（只为自检/没有音源时不至于全哑）。
    ///
    /// **必须落在可写目录**：插件部署形态下引擎就住在 `C:\Program Files\Common Files\CLAP`，
    /// 那里普通权限不可写；早先这里返回仓库里的 `testdata/synth-voicebank`，
    /// 在 Program Files 下会生成失败 ⇒ 引擎没有音源 ⇒ 插件永远静音且看不出原因。
    /// 所以部署形态优先用 `%LOCALAPPDATA%\OpenUtauLive\synth-voicebank`。
    /// </summary>
    static string? DefaultVoicebank() {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null) {
            if (File.Exists(Path.Combine(dir.FullName, "docs", "00-architecture.md"))) {
                return Path.Combine(dir.FullName, "testdata", "synth-voicebank");
            }
            dir = dir.Parent;
        }
        string? local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local)) {
            return Path.Combine(local, "OpenUtauLive", "synth-voicebank");
        }
        return Path.Combine(Path.GetTempPath(), "OpenUtauLive", "synth-voicebank");
    }

    static void PrintUsage() {
        Console.WriteLine("""
            OuLive.Engine — OpenUtauLive 渲染引擎（独立进程）

            用法：
              OuLive.Engine --instance <id> [--voicebank <dir>] [--sample-rate 48000] [--block 128] [--chunk 3]
              OuLive.Engine --selftest <out.wav> [--realtime]
              OuLive.Engine --sweep

            选项：
              --instance <id>       实例标识（决定共享内存名），默认随机 GUID
              --voicebank <dir>     音源目录（含 oto.ini）；自检默认 testdata/synth-voicebank
              --sample-rate <hz>    引擎原生采样率，默认 48000
              --block <samples>     宿主音频块长，默认 128（决定"首块"大小与提交前瞻）
              --chunk <frames>      稳态渲染块长（帧），默认 3；越小延迟越低、CPU 越高
              --selftest <file>     自检：扮演插件跑通 IPC 管线并输出 wav
              --realtime            自检按墙钟节拍消费、不等引擎（统计真实欠载）
              --sweep               对 64/128/…/2048 各跑一遍实时自检
              --help

            契约：正常模式下 **stdout 第一行** 是握手 JSON：
              {"port":N,"token":"...","shmName":"...","pid":N}
            其余诊断信息一律走 stderr。
            """);
    }

    sealed class Options {
        public string Instance = Guid.NewGuid().ToString("N");
        public int SampleRate = 48000;
        public int HostBlock = 128;
        public int ChunkFrames = 3;
        public string? Voicebank;
        public string? SelfTest;
        public bool Realtime;
        public bool Sweep;
        public bool Help;
        /// <summary>**V96 测试钩子**：实时弯音（cents）—— 走 `LiveParams.BendCents` 那条路 ✓（= 插件弯音事件写的那条 ✓）。</summary>
        public int LiveBendCents;
        /// <summary>**V97 测试钩子**：固定用第 N 个音素（1 基 ✓；0 = 走顺序 ✓）。</summary>
        public int LyricIndex;
        /// <summary>M1-7：附着到宿主已创建的共享内存（崩溃隔离的前提：内存归宿主所有）。</summary>
        public string? AttachShm;
        /// <summary>M1-6：启动时的歌词表（逗号分隔），驱动预测预分析。</summary>
        public string[] Lyrics = ["a"];
        /// <summary>M3：离线渲染用的音色参数 `tension, breathiness, voicing, gender`（0..1）。</summary>
        public double[] Params = [0.5, 0.5, 1.0, 0.5];
        /// <summary>V70：复位区（key switch）音高区间；-1 = 关闭。与实时路径同规则。</summary>
        public int KeySwitchLow = -1;
        public int KeySwitchHigh = -1;
        /// <summary>V61：合成通路——`classic`（WorldSynthesis）或 `hn`（谐波/噪声分离 + 连续噪声）。</summary>
        public string Synth = "classic";
        /// <summary>M1-5：离线渲染输出路径（非空即进入 renderRange 模式）。</summary>
        public string? RenderRange;
        public double RenderLengthMs = 30000;
        public int RenderRate;
        public List<(int Tone, double AtMs, double LenMs, double ReleaseMs)> RenderNotes = new();
        /// <summary>M1-7 故障注入：启动 N 毫秒后硬杀自己（模拟崩溃）。</summary>
        public int CrashAfterMs = -1;
        /// <summary>M1-7 故障注入：启动 N 毫秒后暂停提交 M 毫秒（模拟卡死）。</summary>
        public int StallAfterMs = -1;
        public int StallDurationMs;
        /// <summary>K3 §12 裁K3：合成核开关状态（`Main` 在 `Parse` **之前**读环境变量后填入）。</summary>
        public SynthKernelState? SynthKernel;
        /// <summary>P7：离线产物格式——`wav16`（默认，保持现状）或 `float`（32-bit float 单声道）。</summary>
        public string Format = "wav16";
        /// <summary>P7：关闭 release 淡出（R2 逐位桥口径要求"无 release"）。</summary>
        public bool NoRelease;
        /// <summary>P7：音符起点覆盖（R2 逐位桥口径要求"同起点"= `--at 0`）。</summary>
        public double? AtMs;
        /// <summary>P7：单音符输出增益（默认 0.7 = 现状；R2 桥用 `--gain 1` 对齐 SynthSpike 的 CLI 增益）。</summary>
        public double NoteGain = 0.7;
        /// <summary>P5/R5/R9：离线连音音高序列（`--legato "67,62,60"`；仅 new 态）。</summary>
        public string? Legato;
        /// <summary>离线连音的每音长度（ms）。</summary>
        public double LegatoMs = 800;
        /// <summary>离线连音的调制深度覆盖（默认走 OULIVE_MOD_DEPTH）。</summary>
        public double? ModDepthOverride;

        public static Options Parse(string[] args) {
            var o = new Options();
            for (int i = 0; i < args.Length; i++) {
            // **V96 测试钩子**：`--live-bend <cents>` 走**实时参数**那条路（= 插件弯音事件写的那条 ✓）
            // **V97 测试钩子**：`--lyric-index <i>`（1 基，与日志一致 ✓）—— 等价于把 CC 画在那一档 ✓
            if (args[i] == "--lyric-index" && i + 1 < args.Length && int.TryParse(args[i + 1], out int li)) {
                o.LyricIndex = li;
                i++;
                continue;
            }
            if (args[i] == "--live-bend" && i + 1 < args.Length && int.TryParse(args[i + 1], out int lb)) {
                o.LiveBendCents = lb;
                i++;
                continue;
            }
                switch (args[i]) {
                    case "--instance": o.Instance = Next(args, ref i); break;
                    case "--sample-rate": o.SampleRate = int.Parse(Next(args, ref i)); break;
                    case "--block": o.HostBlock = int.Parse(Next(args, ref i)); break;
                    case "--chunk": o.ChunkFrames = int.Parse(Next(args, ref i)); break;
                    case "--voicebank": o.Voicebank = Next(args, ref i); break;
                    case "--selftest": o.SelfTest = Next(args, ref i); break;
                    case "--realtime": o.Realtime = true; break;
                    case "--sweep": o.Sweep = true; break;
                    case "--attach-shm": o.AttachShm = Next(args, ref i); break;
                    case "--lookahead-ms":
                        // 宿主（插件）要求更大的提交前瞻以吸收抖动。EngineHost 在构造时读这个环境变量，
                        // 而参数解析发生在构造之前，所以这里直接落环境变量。
                        Environment.SetEnvironmentVariable("OULIVE_LOOKAHEAD_MS", Next(args, ref i));
                        break;
                    case "--lyrics":
                        o.Lyrics = Next(args, ref i).Split(',', StringSplitOptions.RemoveEmptyEntries);
                        if (o.Lyrics.Length == 0) o.Lyrics = ["a"];
                        break;
                    case "--params": {                        // M3：`--params "tension,breathiness,voicing,gender"`（0..1），用于离线验证参数是否作用到音色。
                        var parts = Next(args, ref i).Split(',', StringSplitOptions.RemoveEmptyEntries);
                        for (int pi = 0; pi < Math.Min(4, parts.Length); pi++) {
                            if (double.TryParse(parts[pi], System.Globalization.CultureInfo.InvariantCulture,
                                    out double pv)) {
                                o.Params[pi] = Math.Clamp(pv, 0.0, 1.0);
                            }
                        }
                        break;
                    }
                    case "--keyswitch": {
                        // V70：`--keyswitch "36-47"`，与 OULIVE_KEYSWITCH 同一语义
                        var ks = Next(args, ref i).Split('-');
                        if (ks.Length == 2 && int.TryParse(ks[0], out int klo) && int.TryParse(ks[1], out int khi)) {
                            o.KeySwitchLow = klo;
                            o.KeySwitchHigh = khi;
                        }
                        break;
                    }
                    case "--synth": {
                        // V61：选择合成通路。`hn` = 用 HnAnalysisF0In 分析 + WorldSynthesisContinuousNoise 合成
                        // （谐波/噪声分离 + 连续噪声），`classic` = 现状。
                        o.Synth = Next(args, ref i).Trim().ToLowerInvariant();
                        if (o.Synth != "hn") o.Synth = "classic";
                        break;
                    }
                    case "--render-range": o.RenderRange = Next(args, ref i); break;
                    case "--length": o.RenderLengthMs = double.Parse(Next(args, ref i)); break;
                    case "--render-rate": o.RenderRate = int.Parse(Next(args, ref i)); break;
                    case "--note": {
                        var parts = Next(args, ref i).Split(':');
                        if (parts.Length is < 3 or > 4) {
                            throw new ArgumentException("--note 需要 tone:atMs:lenMs[:releaseAtMs]");
                        }
                        o.RenderNotes.Add((int.Parse(parts[0]), double.Parse(parts[1]), double.Parse(parts[2]),
                                           parts.Length == 4 ? double.Parse(parts[3]) : -1));
                        break;
                    }
                    case "--simulate-crash": o.CrashAfterMs = int.Parse(Next(args, ref i)); break;
                    case "--simulate-stall":
                        o.StallAfterMs = int.Parse(Next(args, ref i));
                        o.StallDurationMs = int.Parse(Next(args, ref i));
                        break;
                    case "--format": o.Format = Next(args, ref i).Trim().ToLowerInvariant(); break;
                    case "--no-release": o.NoRelease = true; break;
                    case "--at": o.AtMs = double.Parse(Next(args, ref i)); break;
                    case "--gain": o.NoteGain = double.Parse(Next(args, ref i)); break;
                    case "--legato": o.Legato = Next(args, ref i); break;
                    case "--legato-ms": o.LegatoMs = double.Parse(Next(args, ref i)); break;
                    case "--mod-depth": o.ModDepthOverride = double.Parse(Next(args, ref i)); break;
                    case "--help" or "-h": o.Help = true; break;
                    default: throw new ArgumentException($"未知参数：{args[i]}（用 --help 查看用法）");
                }
            }
            return o;
        }

        static string Next(string[] args, ref int i) {
            if (i + 1 >= args.Length) throw new ArgumentException($"{args[i]} 缺少取值");
            return args[++i];
        }
    }
}
