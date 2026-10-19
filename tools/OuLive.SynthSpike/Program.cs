using System.Diagnostics;
using System.Text;
using OuLive.Render;
using OuLive.Synth;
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
    public bool K1Stats;
    public bool Help;
    /// <summary>报告产物前缀（默认 k0；两套音源分开跑时避免 wav 互相覆盖）。</summary>
    public string ArtPrefix = "k0";
    /// <summary>`--art-prefix` 是否被**显式**指定。K2 命令（`--k2-report`/`--k2-ab`）要求显式给出：
    /// 默认前缀 k0 会覆盖 `artifacts/k0-compare.md`（偏差表 v17 · D65/D66）。</summary>
    public bool ArtPrefixSet;
    /// <summary>幅度口径：sqrt（默认，物理自洽：|H|=√sp、谐波幅度=√(2·带内功率)）| sum（任务书字面）。</summary>
    public string AmpConvention = "sqrt";

    // ---------------- K1（任务书 tasks/K1-延音活气.md §3.1）
    /// <summary>`--sustain-mod {off,on}`：off = 调制器**零代码路径**（K0 逐位锚）。</summary>
    public string SustainMod = "off";
    /// <summary>`--mod-depth <0..1>`：预设调制集合的统一缩放（1.0 = 任务书 §1 表数值）。</summary>
    public double ModDepth = 0.6;
    /// <summary>`--mod-seed <n>`：调制 RNG 基种子（与核 RNG 分离）。</summary>
    public ulong ModSeed = 0x4B31;
    /// <summary>`--mod-jitter-cents`：f0 微抖钳位（音分）。</summary>
    public double ModJitterCents = 3.0;
    /// <summary>`--level-delta-max`：能量微漂钳位（dB）。</summary>
    public double LevelDeltaMaxDb = 0.5;
    /// <summary>`--bend-test <cents>`：延音中段注入恒定弯音（V96 口径；不传 = 关）。</summary>
    public double? BendTest;
    /// <summary>`--k1-report`：跑 B1–B10 并写 artifacts\k1-compare.md。</summary>
    public bool K1Report;
    /// <summary>`--k1-ab`：生成 B11 听感 AB 成对 wav（off/on 各 4 s）。</summary>
    public bool K1Ab;
    /// <summary>`--k1-ab-ms`：B11 素材长度（默认 4000 ms）。</summary>
    public double K1AbMs = 4000;
    /// <summary>`--k1-ladder`（B12 爬梯轮）：深度扫描 + 成对素材 + 逐档客观数字，写 artifacts\k1-ladder.md。</summary>
    public bool K1Ladder;
    /// <summary>`--k1-ladder-alt-voicebank`：爬梯报告里一并测量的第二音源目录（不传 = 只测当前音源）。</summary>
    public string? K1LadderAltVoicebank;
    /// <summary>`--k1-ladder-alt-lyric`：第二音源的别名。</summary>
    public string? K1LadderAltLyric;
    /// <summary>`--k1-ladder-alt-lyric-file`：第二音源的别名文件（UTF-8，避开控制台编码）。</summary>
    public string? K1LadderAltLyricFile;
    /// <summary>临时：K1c 探测。</summary>
    public bool K1cProbe;
    /// <summary>`--k1c-continuity`：K1c 噪声流连续性自检（C2 新仪器）。</summary>
    public bool K1cContinuity;

    // ---------------- K2（任务书 tasks/K2-连音过渡.md §3.1）
    /// <summary>`--legato "<midi1>,<midi2>…"`：音符序列（MIDI 音高列表）；不传 = 单音符模式（L1 锚路径）。</summary>
    public string? Legato;
    /// <summary>`--overlap-ms <ms>`：morph 窗长（0 = 用 oto `overlap`；上限 80）。</summary>
    public double OverlapMs;
    /// <summary>`--glide <音分>`：**叠加在基础 f0 插值曲线上的装饰弯**（低频扰动，默认 0 = 无装饰；语义见 <see cref="TransConfig.GlideCents"/>，裁K2-2 / K2-C1）。</summary>
    public double GlideCents = 0;
    /// <summary>`--cons-stretch <0..2>`：辅音目标时长 = oto `consonant` × 该系数（默认 1）。</summary>
    public double ConsStretch = 1;
    /// <summary>`--k2-ab`：生成断奏（每音独立渲染）vs 连音（morph）成对 wav 素材。</summary>
    public bool K2Ab;
    /// <summary>`--k2-report`：跑 L1–L8 并写 artifacts\{prefix}-compare.md。</summary>
    public bool K2Report;
    /// <summary>`--k2-ms <ms>`：K2 场景的**每音符**长度（默认 800 ms；单音符 `--ms` 语义不变）。</summary>
    public double K2Ms = 800;

    // ---------------- K3（任务书 tasks/K3-流式集成.md §12 裁K3）
    /// <summary>`--k3-driver-selftest`：阶段二 `KernelWindowDriver` 三项自证 + 暂存优先自证。</summary>
    public bool K3DriverSelfTest;

    // ---------------- K3b（任务书 tasks/K3b-实时连音.md）
    /// <summary>`--k3b-report`：B1 增量 == 离线逐位（多场景）。</summary>
    public bool K3bReport;
    /// <summary>`--k3b-live`：微型宿主（节奏检查器）驱动真引擎进程产音频（B3/B4/B6）。</summary>
    public bool K3bLive;
    /// <summary>`--k3b-live-notes "tone:atMs:lenMs[,...]"`：音符序列。</summary>
    public string? K3bLiveNotes;
    /// <summary>`--k3b-live-block N`：宿主块长。</summary>
    public int K3bLiveBlock = 512;
    /// <summary>`--k3b-live-seconds S`：观察时长（秒）。</summary>
    public double K3bLiveSeconds = 2.0;
    /// <summary>`--k3b-live-paced`：按墙钟节拍消费（欠载判据；否则等引擎供数）。</summary>
    public bool K3bLivePaced;
    /// <summary>`--k3b-live-legato {on,off}`：设 `OULIVE_LEGATO`。</summary>
    public string K3bLiveLegato = "on";
    /// <summary>`--k3b-live-out <wav>`：捕获音频落盘（float32 mono）。</summary>
    public string? K3bLiveOut;
    /// <summary>`--k3b-live-script {none,cc123,locate,steal,keyswitch}`：边界场景注入。</summary>
    public string K3bLiveScript = "none";
    /// <summary>`--k3b-live-keyswitch "lo-hi"`：控制面 setLyrics 的复位区。</summary>
    public string? K3bLiveKeySwitch;
    /// <summary>`--k3b-live-lyrics "a|i|u"`：控制面 setLyrics 的歌词表（`|` 分隔）。</summary>
    public string K3bLiveLyrics = "";
    /// <summary>`--k3b-live-workdir <dir>`：引擎日志落盘目录。</summary>
    public string? K3bLiveWorkDir;
    /// <summary>`--k3b-live-engine <path>`：指定引擎可执行文件（默认本仓库 Release 产物；用于 A/B 对照旧构建）。</summary>
    public string? K3bLiveEngine;
    /// <summary>`--k3b-live-lookahead-ms N`：让引擎把提交前瞻提高到 N ms（`OULIVE_LOOKAHEAD_MS`／PDC；
    /// 吸收宿主侧抖动——doc/引擎注释里"宿主可要求更长前瞻"的同一机制）。</summary>
    public int K3bLiveLookaheadMs;
    /// <summary>`--k3b-live-synthk {new,classic}`：子进程的 `OULIVE_SYNTHK`（默认 new；classic 用于回归对照）。</summary>
    public string K3bLiveSynthK = "new";
    /// <summary>**K3b-3**：`--k3b-live-mov-window-ms <ms>` ⇒ 子进程 `OULIVE_LEGATO_MOV_WINDOW_MS`
    /// （morph 窗长下限，窗 = max(oto overlap, 该值)）。**不传 = 不设** ⇒ 引擎缺省 **80 ms = 8 帧**（已定案）；
    /// `=0` 显式关回 oto 原值（T0）。</summary>
    public double K3bLiveMovWindowMs;
    /// <summary>**K3b-3**：`--k3b-live-long-release-ms <ms>` ⇒ 子进程 `OULIVE_LEGATO_LONG_RELEASE_MS`
    /// （接续源 prev voice 的凸形释放时长）。**不传 = 不设** ⇒ 引擎缺省 **160 ms 凸形**（已定案）；
    /// `=0` 显式关回 83 ms 线性。</summary>
    public double K3bLiveLongReleaseMs;

    // ---------------- K5 B2（任务书 tasks/K5-歌词与音素接口.md §7 表第二行：CC 号→表下标选择器）
    /// <summary>`--k5-b2-cc "<n>=<v>[@<ms>][,...]"`：把**下标选择 CC** 注入事件路（引擎侧 `[bind] cc=n` 生效）。
    /// `v ∈ 0..1`（事件值；与引擎 `ev.Value` 同口径），`ms` 默认 0（先于首个音符到达）。</summary>
    public string? K5b2Cc;
    /// <summary>`--k5-b2-table <path>`：给引擎子进程的 `OULIVE_LYRICS_FILE`（引擎自读 `[bind]`；
    /// 本批插件侧零改动 —— 注册表由引擎自读）。</summary>
    public string? K5b2Table;
    /// <summary>`--k5-b2-env-cc <n>`：给引擎子进程设 `OULIVE_CC_LYRIC=n`（测 env 覆盖 `[bind] cc` 的优先级）。</summary>
    public int? K5b2EnvCc;
    /// <summary>`--k5-b2-report`：K5 B2 **CC 选择器仪器报**（数字矩阵 + 交付 wav + activate-log）。</summary>
    public bool K5b2Report;

    // ---------------- K5 B3（任务书 tasks/K5-歌词与音素接口.md §7 表第三行：NoteNumber 选择器 + 冲突校验）
    /// <summary>`--k5-b3-note "<tone>[@<ms>[+<len>]][,...]"` 或 `"<tone>:<atMs>:<lenMs>[,...]"`：
    /// 注入**选择器音符**（NoteOn/NoteOff 进事件环；**不进预热** ⇒ `note-sound=0` 也能测）。
    /// 单值 `48` ⇒ tone=48、at=300 ms、len=900 ms。</summary>
    public string? K5b3Note;
    /// <summary>`--k5-b3-table <path>`：给引擎子进程的 `OULIVE_LYRICS_FILE`（引擎自读 `[bind] note=…`）。</summary>
    public string? K5b3Table;
    /// <summary>`--k5-b3-report`：K5 B3 **NoteNumber 选择器 + 冲突校验仪器报**（K5-G3 数字矩阵）。</summary>
    public bool K5b3Report;

    // ---------------- K6 §29 S5（诊断轮：LISTBOX 点选“音头裁剪感”机制定位）
    /// <summary>`--k6s5round`：K6 S5 诊断仪器（顺位/点选/按住/连音四组场景，样本级 diff + 音头度量）。</summary>
    public bool K6s5Round;
    /// <summary>`--k6s5real`：K6 S5 真音源预卷对照（同词在 `OULIVE_PREROLL_MS`=60/120 下的音头）。</summary>
    public bool K6s5Real;
    /// <summary>`--k6s5real-words "あ,か,…"`：真要测的词（缺省 あ/か/* あ/- あ）。</summary>
    public string? K6s5RealWords;

    // ---------------- K6 §30 S6（word-mode sequence/select + (vi) 日志线程修复）
    /// <summary>`--k6s6round`：S6 仪器（word-mode once/hold + T 落点对照，产物 artifacts/k6s6/）。</summary>
    public bool K6s6Round;

    // ---------------- K6 §31 S7（宿主块 × 音头被吃曲线；夹取机制定案）
    /// <summary>`--k6s7round`：S7 诊断仪器（512/1024/2048/4096 块扫 × 真音源 さ/す；
    /// 产物 `artifacts/k6s7/`）。</summary>
    public bool K6s7Round;
    /// <summary>`--k6s7-block &lt;n&gt;`：只跑该宿主块（512/1024/2048/4096 之一）；不传 = 四档全扫。</summary>
    public int? K6s7Block;
    /// <summary>`--k6s7-words "さ,す"`：真音源被测词（缺省 さ/す = S5 摩擦音先行 112/120 ms）。</summary>
    public string K6s7Words = "さ,す";
    /// <summary>`--k6s7-lookahead {plugin,engine,&lt;ms&gt;}`：提交前瞻口径。
    /// `plugin`（缺省）= 插件 activate 的 `block_ms+15`、下限 40 ms（plugin.cpp:1458-1474，真机同形）；
    /// `engine` = 不传 `OULIVE_LOOKAHEAD_MS`（引擎基础式）；数字 = 显式指定毫秒。</summary>
    public string K6s7Lookahead = "plugin";
    /// <summary>`--k6s7-repeats &lt;n&gt;`：每档重复次数（缺省 3；夹取量与提交线程调度有一块宽的竞态带）。</summary>
    public int K6s7Repeats = 3;

    /// <summary>`--k3b-step "wav,fromFrame,toFrame"` ×2：morph 窗谱步进对照（B3）。</summary>
    public string? K3bStepA, K3bStepB;

    // ---------------- K3bp-2（修复轮 · 阶段一离线复现仪器）
    /// <summary>`--k3bp-repro "aliasA:toneA,aliasB:toneB"`：A#→清音谷→G# 两音链离线复现（引擎实时接续同口径）。</summary>
    public string? K3bpNotes;
    /// <summary>`--k3bp-ms <ms>`：两音符长度（默认 800）。</summary>
    public double K3bpMs = 800;
    /// <summary>`--k3bp-preroll-frames <N>`：V88 预卷帧数（默认 6，与引擎 `OULIVE_PREROLL_MS=60` 缺省同口径）。</summary>
    public int K3bpPrerollFrames = 6;
    /// <summary>`--k3bp-window-ms <ms>`：morph 窗地板（默认 80 = K3b-3 定案 T12-160 = 8 帧）。</summary>
    public double K3bpWindowMs = 80.0;
    /// <summary>`--k3bp-cons-ms <ms>`：覆盖**音符 B** 的 oto `consonant`（HeadMap 用）；&lt;0 = 用音源原值。</summary>
    public double K3bpConsMs = -1;

    // ---------------- R11（K4 · 真机双路一致性）：一次性音频格式转换入口（工具侧，只读复用 WavReader）
    /// <summary>`--convert-stereo &lt;in&gt; &lt;out&gt;`：正规 RIFF walk 读入（JUNK/fact 等前缀块 + 立体声逐帧平均），
    /// 写 **mono float32**。用于把所有者 FL 真机录音（stereo float32）转成与离线素材同口径的 mono 素材。
    /// 只依赖 <see cref="OuLive.Render.WavReader"/>（已支持块遍历 + 多声道平均），**不改读侧**。</summary>
    public string? ConvertStereoIn;
    /// <summary>`--convert-stereo` 的输出路径。</summary>
    public string? ConvertStereoOut;

    // ---------------- K4a（四参数映射；任务书 tasks/K4a-四参数映射.md）
    /// <summary>`--params "tension=0.95,breathiness=0.3,…"`：四参数初值（键值式，0..1；不传 = 中性）。</summary>
    public FeatureParams FeatureParams = FeatureParams.Neutral;
    /// <summary>`--params` 是否被**显式**指定（未指定 = 不构造 Shaper ⇒ 零代码路径，K0–K3b 锚逐位不变）。</summary>
    public bool ParamsSet;
    /// <summary>`--k4a-report`：跑 N1（中性恒等 sha 锚表）+ N2（四参数方向量测矩阵）。</summary>
    public bool K4aReport;
    /// <summary>`--k4a-ab`：生成"四参数各一 vs neutral"的成对听感素材（N6；只产素材，听感归所有者）。</summary>
    public bool K4aAb;
    /// <summary>`--k4a-ab-tension3x`：**K4a-2 重校准**的 fresh 听感对照（只产 tension 一对；
    /// 文件 `k4a-ab-tension3x-{neutral,tension}.wav`；真实音源、tone 同 `--k4a-ab`、mod off）。</summary>
    public bool K4aAbTension3x;
    /// <summary>`--k4a-dump-frame-ap &lt;out-csv&gt;`：**breathiness 的 PFrame 特征层 dump**（裁K4a-1 §10 #2）。
    /// 在 Shaper 之后、核 `Push` 之前逐帧读 `PFrame.Ap` ⇒ **不依赖输出 pyin/ap 估计**（R-31/D105 教训）。
    /// 同场附 `tension/gender/voicing` 对照行（证明 ap 只被 ap 通道改变）。</summary>
    public string? K4aDumpFrameAp;

    /// <summary>浅拷贝（爬梯轮用它为第二音源造一份独立的参数快照，不改动全局 <see cref="Program.Opt"/>）。</summary>
    internal Options Clone() => (Options)MemberwiseClone();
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
        // 防护（偏差表 v17 · D66 / D65）：K2 命令必须显式 --art-prefix —— 默认 k0 会覆盖 artifacts/k0-compare.md。
        if ((_opt.K2Report || _opt.K2Ab) && !_opt.ArtPrefixSet) {
            Console.Error.WriteLine("[拒绝运行] K2 命令（--k2-report / --k2-ab）必须显式指定 --art-prefix："
                + "默认前缀 k0 会覆盖 artifacts/k0-compare.md（偏差表 v17 · D65/D66）。");
            PrintHelp();
            return 2;
        }
        string root = FindRepoRoot();
        PrintFingerprint();
        BinHzSelfCheck();

        // R11 转换入口：与合成核无关，早退（不 Prepare 音源上下文）。
        if (_opt.ConvertStereoIn != null || _opt.ConvertStereoOut != null) return ConvertStereo(root);

        // K3b：morph 窗步进对照（只读两段 wav）与微型宿主（真引擎进程）——都不需要尖峰上下文。
        if (_opt.K3bStepA != null) return ReportK3b.Step(root, _opt.K3bStepA, _opt.K3bStepB!);
        if (_opt.K5b2Report) return ReportK5b2.Run(root, _opt);
        if (_opt.K5b3Report) return ReportK5b3.Run(root, _opt);
        if (_opt.K6s5Round) return ReportK6s5.Run(root, _opt);
        if (_opt.K6s5Real) return ReportK6s5.RunReal(root, _opt);
        if (_opt.K6s6Round) return ReportK6s6.Run(root, _opt);
        if (_opt.K6s7Round) return ReportK6s7.Run(root, _opt);
        if (_opt.K3bLive) return RunK3bLive(root);
        if (_opt.K3bpNotes != null) return ReportK3bp.Repro(root);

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
        if (_opt.K1Report) return ReportK1.Run(ctx);
        if (_opt.K1Ab) return ReportK1.Ab(ctx);
        if (_opt.K1Ladder) return ReportK1.Ladder(ctx, root);
        if (_opt.K1Stats) return ReportK1.Probe(ctx);
        if (_opt.K1cProbe) return ReportK1.ProbeK1c(ctx);
        if (_opt.K1cContinuity) return ReportK1.Continuity(ctx);
        if (_opt.K2Report) return ReportK2.Run(ctx);
        if (_opt.K2Ab) return ReportK2.Ab(ctx);
        if (_opt.K3DriverSelfTest) return ReportK3.DriverSelfTest(ctx);
        if (_opt.K3bReport) return ReportK3b.Run(ctx);
        if (_opt.K4aReport) return ReportK4a.Run(ctx);
        if (_opt.K4aAb) return ReportK4a.Ab(ctx);
        if (_opt.K4aAbTension3x) return ReportK4a.AbTension3x(ctx);
        if (_opt.K4aDumpFrameAp != null) return ReportK4a.DumpFrameAp(ctx);
        return SingleRun(ctx);
    }

    /// <summary>
    /// **K3b 微型宿主（节奏检查器）**：拉起真引擎进程，经共享内存按宿主块长驱动一段音符序列，
    /// 产音频与契约数字（B3/B4/B6）。引擎日志（stderr）落盘到 `--k3b-live-workdir`。
    /// </summary>
    static int RunK3bLive(string root) {
        // **K5 B3**：`--k5-b3-note` 可独立提供"选择器音符"（不进预热）⇒ 允许 `--k3b-live-notes` 为空。
        var injectedNotes = ParseB3Notes(_opt.K5b3Note);
        if (string.IsNullOrEmpty(_opt.K3bLiveNotes) && injectedNotes == null) {
            Console.Error.WriteLine("--k3b-live 需要 --k3b-live-notes \"tone:atMs:lenMs[,...]\"（或 --k5-b3-note）");
            return 1;
        }
        var notes = string.IsNullOrEmpty(_opt.K3bLiveNotes)
            ? new List<MiniHost.NoteSpec>()
            : _opt.K3bLiveNotes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(MiniHost.NoteSpec.Parse).ToList();
        string voicebank = ResolveVoicebankDir(root);
        string work = _opt.K3bLiveWorkDir ?? Path.Combine(Path.GetTempPath(), "opencode", "k3b-live");
        string outWav = _opt.K3bLiveOut ?? "";
        if (outWav.Length > 0 && !Path.IsPathRooted(outWav)) outWav = Path.Combine(root, outWav);
        var lyrics = _opt.K3bLiveLyrics.Length > 0
            ? _opt.K3bLiveLyrics.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : Array.Empty<string>();

        bool legato = _opt.K3bLiveLegato != "off";
        var ccEvents = ParseCcEvents(_opt.K5b2Cc);
        var r = MiniHost.Run(root, voicebank, notes, _opt.Rate, _opt.K3bLiveBlock, _opt.K3bLiveSeconds,
            _opt.K3bLivePaced, legato, _opt.K3bLiveScript, _opt.K3bLiveKeySwitch, lyrics, outWav, work,
            _opt.K3bLiveLookaheadMs, _opt.K3bLiveEngine, _opt.K3bLiveSynthK,
            _opt.K3bLiveMovWindowMs, _opt.K3bLiveLongReleaseMs,
            _opt.K5b2Table ?? _opt.K5b3Table, ccEvents, _opt.K5b2EnvCc, injectedNotes);

        Console.WriteLine("== K3b 微型宿主（节奏检查器，真引擎进程）==");
        Console.WriteLine($"  音源/采样率      {voicebank} / {r.Rate} Hz");
        Console.WriteLine($"  块长/节拍        block={_opt.K3bLiveBlock}｜{(_opt.K3bLivePaced ? "按墙钟（欠载判据）" : "等引擎供数")}" +
                          $"｜时长 {_opt.K3bLiveSeconds:F2} s");
        Console.WriteLine($"  实时连音         OULIVE_LEGATO={(legato ? "1（开）" : "0（关 = K3/K4 new 态）")}｜场景脚本={_opt.K3bLiveScript}" +
                          $"｜窗={(_opt.K3bLiveMovWindowMs > 0 ? $"{_opt.K3bLiveMovWindowMs:F0} ms（CLI）" : "缺省 80 ms")}" +
                          $"｜长释出={(_opt.K3bLiveLongReleaseMs > 0 ? $"{_opt.K3bLiveLongReleaseMs:F0} ms 凸形（CLI）" : "缺省 160 ms 凸形")}");
        Console.WriteLine($"  音符序列         {string.Join(" ", notes.Select(n => $"{n.Tone}@{n.AtMs:F0}+{n.LenMs:F0}"))}");
        if (ccEvents != null || _opt.K5b2Table != null || _opt.K5b2EnvCc != null)
            Console.WriteLine($"  K5 B2 注入       表={_opt.K5b2Table ?? "（未指定）"}｜CC={_opt.K5b2Cc ?? "（无）"}" +
                              $"｜env OULIVE_CC_LYRIC={(_opt.K5b2EnvCc?.ToString() ?? "（已清除 ⇒ 引擎缺省 20）")}");
        Console.WriteLine($"  读取帧数/欠载    {r.ReadFrames}/{_opt.Rate * _opt.K3bLiveSeconds:F0}｜**欠载块 {r.Underruns}**" +
                          (r.Underruns > 0 ? $"（首次 @{r.FirstUnderrunMs:F1} ms）" : ""));
        Console.WriteLine($"  峰值 / RMS       {r.Peak:F4} / {r.Rms:F5}｜按键→首样本 {r.FirstSoundMs:F1} ms");
        Console.WriteLine($"  块边界跳变(>0.25) {r.BoundaryJumps}｜整块全零 {r.SilentBlocks}｜单块最大等待 {r.MaxWaitMs:F1} ms");
        Console.WriteLine($"  引擎计数（stderr）起音={r.NotesStartedLog}｜接续={r.LegatoChainsLog}｜退化={r.LegatoSkipsLog}");
        Console.WriteLine($"  样本字节 sha256  {r.Sha}");
        if (outWav.Length > 0) Console.WriteLine($"  输出            {outWav}");
        Console.WriteLine($"  引擎日志        {work}");

        // ---- 从引擎 stderr 抽出每个音符的**实际落点**（B3 定位 morph 窗；B4 退化证据）
        int hop = RenderConfig.ForSampleRate(r.Rate).HopSize;
        var trace = new List<string>();
        foreach (string line in r.EngineStderr.Split('\n')) {
            string t = line.Trim();
            if (t.Contains("CreateVoice tone=") || t.Contains("[engine][legato]")) trace.Add(t);
        }
        Console.WriteLine("  --- 引擎 trace（落点 + 接续/退化）---");
        foreach (string t in trace.Take(80)) Console.WriteLine($"    {t}");
        // 每个音高**最后一次** CreateVoice 的 startSample（= 测量段那一次；预热段在前）→ 帧号（供 --k3b-step）
        foreach (var g in notes.Select(n => n.Tone).Distinct()) {
            var ms = System.Text.RegularExpressions.Regex.Matches(r.EngineStderr, $"CreateVoice tone={g} startSample=(\\d+)");
            if (ms.Count > 0) {
                long s = long.Parse(ms[ms.Count - 1].Groups[1].Value);
                Console.WriteLine($"  boundary(tone={g}) startSample={s} → 帧 {s / hop}（命中 {ms.Count} 次：[{string.Join(",", ms.Cast<System.Text.RegularExpressions.Match>().Select(m => m.Groups[1].Value))}]）");
            }
        }
        bool ok = r.Peak > 0.01 && (_opt.K3bLivePaced ? r.Underruns == 0 : true);
        Console.WriteLine(ok ? "== 微型宿主结论：有声音（paced 时还需 0 欠载）==" : "== 微型宿主**异常** ==");
        return ok ? 0 : 2;
    }

    /// <summary>音源目录解析（--voicebank &gt; OULIVE_VOICEBANK &gt; 项目自带合成音源，含 R-30 护栏）。</summary>
    static string ResolveVoicebankDir(string root) => ResolveVoicebankDir(root, _opt);

    internal static string ResolveVoicebankDir(string root, Options opt) {
        if (!string.IsNullOrEmpty(opt.Voicebank)) return opt.Voicebank;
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
                case "--k1-stats": o.K1Stats = true; break;
                case "--art-prefix": o.ArtPrefix = Value("--art-prefix") ?? "k0"; o.ArtPrefixSet = true; break;
                case "--amp-convention": o.AmpConvention = Value("--amp-convention") ?? "sum"; break;
                case "--sustain-mod": o.SustainMod = Value("--sustain-mod") ?? "off"; break;
                case "--mod-depth": o.ModDepth = double.Parse(Value("--mod-depth") ?? "0.6"); break;
                case "--mod-seed": o.ModSeed = ParseSeed(Value("--mod-seed") ?? "0x4B31"); break;
                case "--mod-jitter-cents": o.ModJitterCents = double.Parse(Value("--mod-jitter-cents") ?? "3"); break;
                case "--level-delta-max": o.LevelDeltaMaxDb = double.Parse(Value("--level-delta-max") ?? "0.5"); break;
                case "--bend-test": o.BendTest = double.Parse(Value("--bend-test") ?? "0"); break;
                case "--k1-report": o.K1Report = true; break;
                case "--k1-ab": o.K1Ab = true; break;
                case "--k1-ab-ms": o.K1AbMs = double.Parse(Value("--k1-ab-ms") ?? "4000"); break;
                case "--k1-ladder": o.K1Ladder = true; break;
                case "--k1c-probe": o.K1cProbe = true; break;
                case "--k1c-continuity": o.K1cContinuity = true; break;
                case "--k1-ladder-alt-voicebank": o.K1LadderAltVoicebank = Value("--k1-ladder-alt-voicebank"); break;
                case "--k1-ladder-alt-lyric": o.K1LadderAltLyric = Value("--k1-ladder-alt-lyric"); break;
                case "--k1-ladder-alt-lyric-file": o.K1LadderAltLyricFile = Value("--k1-ladder-alt-lyric-file"); break;
                case "--legato": o.Legato = Value("--legato"); break;
                case "--overlap-ms": o.OverlapMs = double.Parse(Value("--overlap-ms") ?? "0"); break;
                case "--glide": o.GlideCents = double.Parse(Value("--glide") ?? "0"); break;
                case "--cons-stretch": o.ConsStretch = double.Parse(Value("--cons-stretch") ?? "1"); break;
                case "--k2-ab": o.K2Ab = true; break;
                case "--k2-report": o.K2Report = true; break;
                case "--k2-ms": o.K2Ms = double.Parse(Value("--k2-ms") ?? "800"); break;
                case "--k3-driver-selftest": o.K3DriverSelfTest = true; break;
                case "--k3b-report": o.K3bReport = true; break;
                case "--k3b-live": o.K3bLive = true; break;
                case "--k3b-live-notes": o.K3bLiveNotes = Value("--k3b-live-notes"); break;
                case "--k3b-live-block": o.K3bLiveBlock = int.Parse(Value("--k3b-live-block") ?? "512"); break;
                case "--k3b-live-seconds": o.K3bLiveSeconds = double.Parse(Value("--k3b-live-seconds") ?? "2.0"); break;
                case "--k3b-live-paced": o.K3bLivePaced = true; break;
                case "--k3b-live-legato": o.K3bLiveLegato = Value("--k3b-live-legato") ?? "on"; break;
                case "--k3b-live-out": o.K3bLiveOut = Value("--k3b-live-out"); break;
                case "--k3b-live-script": o.K3bLiveScript = Value("--k3b-live-script") ?? "none"; break;
                case "--k3b-live-keyswitch": o.K3bLiveKeySwitch = Value("--k3b-live-keyswitch"); break;
                case "--k3b-live-lyrics": o.K3bLiveLyrics = Value("--k3b-live-lyrics") ?? ""; break;
                case "--k3b-live-workdir": o.K3bLiveWorkDir = Value("--k3b-live-workdir"); break;
                case "--k3b-live-engine": o.K3bLiveEngine = Value("--k3b-live-engine"); break;
                case "--k3b-live-lookahead-ms": o.K3bLiveLookaheadMs = int.Parse(Value("--k3b-live-lookahead-ms") ?? "0"); break;
                case "--k3b-live-synthk": o.K3bLiveSynthK = Value("--k3b-live-synthk") ?? "new"; break;
                case "--k3b-live-mov-window-ms": o.K3bLiveMovWindowMs = double.Parse(Value("--k3b-live-mov-window-ms") ?? "0"); break;
                case "--k3b-live-long-release-ms": o.K3bLiveLongReleaseMs = double.Parse(Value("--k3b-live-long-release-ms") ?? "0"); break;
                case "--k5-b2-cc": o.K5b2Cc = Value("--k5-b2-cc"); break;
                case "--k5-b2-table": o.K5b2Table = Value("--k5-b2-table"); break;
                case "--k5-b2-env-cc": o.K5b2EnvCc = int.Parse(Value("--k5-b2-env-cc") ?? "20"); break;
                case "--k5-b2-report": o.K5b2Report = true; break;
                case "--k5-b3-note": o.K5b3Note = Value("--k5-b3-note"); break;
                case "--k5-b3-table": o.K5b3Table = Value("--k5-b3-table"); break;
                case "--k5-b3-report": o.K5b3Report = true; break;
                case "--k6s5round": o.K6s5Round = true; break;
                case "--k6s5real": o.K6s5Real = true; break;
                case "--k6s5real-words": o.K6s5RealWords = Value("--k6s5real-words"); break;
                case "--k6s6round": o.K6s6Round = true; break;
                case "--k6s7round": o.K6s7Round = true; break;
                case "--k6s7-block": o.K6s7Block = int.Parse(Value("--k6s7-block") ?? "512"); break;
                case "--k6s7-words": o.K6s7Words = Value("--k6s7-words") ?? o.K6s7Words; break;
                case "--k6s7-lookahead": o.K6s7Lookahead = Value("--k6s7-lookahead") ?? o.K6s7Lookahead; break;
                case "--k6s7-repeats": o.K6s7Repeats = int.Parse(Value("--k6s7-repeats") ?? "3"); break;
                case "--k3bp-repro": o.K3bpNotes = Value("--k3bp-repro"); break;
                case "--k3bp-notes": o.K3bpNotes = Value("--k3bp-notes"); break;
                case "--k3bp-ms": o.K3bpMs = double.Parse(Value("--k3bp-ms") ?? "800"); break;
                case "--k3bp-preroll-frames": o.K3bpPrerollFrames = int.Parse(Value("--k3bp-preroll-frames") ?? "6"); break;
                case "--k3bp-window-ms": o.K3bpWindowMs = double.Parse(Value("--k3bp-window-ms") ?? "80"); break;
                case "--k3bp-cons-ms": o.K3bpConsMs = double.Parse(Value("--k3bp-cons-ms") ?? "-1"); break;
                case "--params": o.FeatureParams = ParseFeatureParams(Value("--params") ?? ""); o.ParamsSet = true; break;
                case "--k4a-report": o.K4aReport = true; break;
                case "--k4a-ab": o.K4aAb = true; break;
                case "--k4a-ab-tension3x": o.K4aAbTension3x = true; break;
                case "--k4a-dump-frame-ap": o.K4aDumpFrameAp = Value("--k4a-dump-frame-ap"); break;
                case "--k3b-step": {
                    int at0 = Array.IndexOf(args, "--k3b-step");
                    if (args.Length < at0 + 3) throw new ArgumentException("--k3b-step 需要两个参数：\"<wav>,<from>,<to>\" ×2");
                    o.K3bStepA = args[at0 + 1];
                    o.K3bStepB = args[at0 + 2];
                    break;
                }
                case "--convert-stereo": {
                    int at0 = Array.IndexOf(args, "--convert-stereo");
                    if (args.Length < at0 + 3) throw new ArgumentException("--convert-stereo 需要两个参数：<in> <out>");
                    o.ConvertStereoIn = args[at0 + 1];
                    o.ConvertStereoOut = args[at0 + 2];
                    break;
                }
            }
        }
        if (o.Legato != null) {
            if (o.Synth is "classic" or "pulse") throw new ArgumentException("--legato 只走 harmonic 核（任务书 §1：全部过同一核管线）");
            o.Synth = "harmonic";
        }
        if (!o.Help && !o.Report && !o.ListAliases && !o.K1Report && !o.K1Ab && !o.K1Stats && !o.K1Ladder && !o.K1cProbe
            && !o.K1cContinuity && !o.K2Report && !o.K2Ab && !o.K3DriverSelfTest && !o.K3bReport && !o.K3bLive
            && !o.K4aReport && !o.K4aAb && !o.K4aAbTension3x && o.K4aDumpFrameAp == null
            && !o.K5b2Report && !o.K5b3Report && !o.K6s5Round && !o.K6s5Real && !o.K6s6Round
            && !o.K6s7Round
            && o.Legato == null && o.ConvertStereoIn == null && o.K3bStepA == null && o.K3bpNotes == null) {
            if (o.Synth is not ("classic" or "pulse" or "harmonic")) {
                throw new ArgumentException("必须指定 --synth {classic,pulse,harmonic}");
            }
        }
        if (o.ConsStretch < 0 || o.ConsStretch > 2) throw new ArgumentException("--cons-stretch 必须在 0..2（任务书 §3.1）");
        if (o.OverlapMs < 0) throw new ArgumentException("--overlap-ms 不得为负（0 = 用 oto overlap）");
        if (o.GlideCents < 0) throw new ArgumentException("--glide 不得为负（音分）");
        if (o.SustainMod is not ("off" or "on")) throw new ArgumentException("--sustain-mod 只支持 off / on");
        // B12 爬梯轮（tasks/K1 §13/§14）：深度扫描需要 --mod-depth ∈ {1,2,4,8} ⇒ 上界由 1 放宽到 8。
        // 深度缩放实现语义**未改**（Modulate 仍按 _cfg.Depth 线性缩放 + 随 depth 缩放的硬钳位）；仅放宽 CLI 校验。
        if (o.ModDepth < 0 || o.ModDepth > 8) throw new ArgumentException("--mod-depth 必须在 0..8（B12 爬梯轮放宽上界）");
        if (o.Rate is not (44100 or 48000)) throw new ArgumentException("--rate 只支持 44100 / 48000");
        return o;
    }

    /// <summary>
    /// **K5 B2**：解析 `--k5-b2-cc "<n>=<v>[@<ms>][,...]"`。
    /// `n` = CC 号（0–127）、`v` = 事件值（0..1，与引擎 `ev.Value` 同口径）、`ms` = 注入时刻（默认 0）。
    /// </summary>
    internal static (int Cc, double Value, double AtMs)[]? ParseCcEvents(string? spec) {
        if (string.IsNullOrWhiteSpace(spec)) return null;
        var list = new List<(int, double, double)>();
        foreach (string item in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            string s = item;
            double atMs = 0;
            int at = s.IndexOf('@');
            if (at >= 0) {
                atMs = double.Parse(s[(at + 1)..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                s = s[..at];
            }
            int eq = s.IndexOf('=');
            if (eq <= 0) throw new ArgumentException($"--k5-b2-cc 项应为 n=v[@ms]，得到 \"{item}\"");
            int cc = int.Parse(s[..eq].Trim());
            double value = double.Parse(s[(eq + 1)..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            if (cc is < 0 or > 127) throw new ArgumentException($"--k5-b2-cc CC 号越界：{cc}");
            if (value is < 0 or > 1) throw new ArgumentException($"--k5-b2-cc 值须 0..1：{value}");
            list.Add((cc, value, atMs));
        }
        return list.ToArray();
    }

    /// <summary>
    /// **K5 B3**：解析 `--k5-b3-note`。两种写法：
    /// ① `tone:atMs:lenMs`（与 `--k3b-live-notes` 同格式）；② `tone[@atMs[+lenMs]]`（简写；缺省 300/900）。
    /// 多项逗号分隔。这些音符**只进事件环、不进预热**（`note-sound=0` 时它们不发声）。
    /// </summary>
    internal static List<MiniHost.NoteSpec>? ParseB3Notes(string? spec) {
        if (string.IsNullOrWhiteSpace(spec)) return null;
        var list = new List<MiniHost.NoteSpec>();
        foreach (string item in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (item.Contains(':')) { list.Add(MiniHost.NoteSpec.Parse(item)); continue; }
            string s = item;
            double at = 300, len = 900;
            int atIdx = s.IndexOf('@');
            if (atIdx >= 0) {
                string tail = s[(atIdx + 1)..];
                s = s[..atIdx];
                int plus = tail.IndexOf('+');
                if (plus >= 0) {
                    at = double.Parse(tail[..plus], System.Globalization.CultureInfo.InvariantCulture);
                    len = double.Parse(tail[(plus + 1)..], System.Globalization.CultureInfo.InvariantCulture);
                } else {
                    at = double.Parse(tail, System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            int tone = int.Parse(s.Trim());
            if (tone is < 0 or > 127) throw new ArgumentException($"--k5-b3-note 音高越界：{tone}");
            list.Add(new MiniHost.NoteSpec { Tone = tone, AtMs = at, LenMs = len });
        }
        return list;
    }

    /// <summary>接受十进制与 0x 十六进制（K1 的 `--mod-seed` 默认 0x4B31）。</summary>
    internal static ulong ParseSeed(string s) {
        s = s.Trim();
        return s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToUInt64(s[2..], 16)
            : ulong.Parse(s);
    }

    /// <summary>
    /// **K4a**：`--params "tension=0.95,breathiness=0.3,voicing=0.8,gender=0.6"`（键值式，0..1）。
    /// 从**中性**起步 ⇒ 只覆盖写出的键（未写 = 中性）——这正是"缺省值不重置"的落地。
    /// </summary>
    internal static FeatureParams ParseFeatureParams(string spec) {
        var p = FeatureParams.Neutral;
        double t = p.Tension, br = p.Breathiness, v = p.Voicing, g = p.Gender;
        foreach (string item in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            int eq = item.IndexOf('=');
            if (eq <= 0) continue;
            string key = item[..eq].Trim().ToLowerInvariant();
            if (!double.TryParse(item[(eq + 1)..].Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double value)) continue;
            value = Math.Clamp(value, 0.0, 1.0);
            switch (key) {
                case "tension": t = value; break;
                case "breathiness": br = value; break;
                case "voicing": v = value; break;
                case "gender": g = value; break;
                default: throw new ArgumentException($"--params 未知键「{key}」（可用 tension/breathiness/voicing/gender）");
            }
        }
        return new FeatureParams(t, br, v, g);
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
          --art-prefix <pfx>     报告/AB 产物前缀（默认 k0）；**K2 命令必须显式给出**（见偏差表 v17 D65/D66）
          --seed <n>             RNG 基种子（默认固定常量）
          --amp-convention {sqrt,sum}  幅度口径（默认 sqrt = 物理自洽：|H|=√sp、谐波幅度=√(2·带内功率)；sum = 任务书字面）
          --sustain-mod {off,on}  K1 延音活气（默认 off = 与 K0 逐位一致；on = 特征域慢调制）
          --mod-depth <0..8>      预设调制集合的整体缩放（默认 0.6；1.0 = 任务书 §1/§12 数值；B12 爬梯轮放宽上界到 8）
          --mod-seed <n>          调制 RNG 基种子（默认 0x4B31；与核 RNG 分离）
          --mod-jitter-cents <c>  f0 微抖钳位（默认 3 音分）
          --level-delta-max <dB>  能量微漂钳位（默认 0.5 dB）
          --bend-test <cents>     延音中段注入恒定弯音（V96 口径；不传 = 关）
          --report               跑完 A1–A8 并写 artifacts/k0-compare.md
          --k1-report            K1：跑 B1–B11 并写 artifacts/{prefix}-compare.md（需 --sustain-mod on）
          --k1-stats             K1：只打印死板度基线表（classic / harmonic）
          --k1-ab                K1：生成 B11 听感 AB 成对 wav（off/on 各 4 s；--k1-ab-ms 可调）
          --k1-ladder            K1：B12 爬梯轮——深度扫描 {1,2,4,8} + 成对素材 + 逐档客观数字，写 artifacts\k1c-ladder.md
          --k1c-continuity       K1c：噪声流连续性自检（帧界 ±2 样本 vs 随机位置的 |Δ| 分布，p95 比 ≤1.2）
          --legato "<p1>,<p2>[,…]"  K2：音符序列（MIDI 音高），走跨音符特征域 morph；不传 = 单音符模式（L1 锚）
          --overlap-ms <ms>      K2：morph 窗长（0 = 用 oto overlap；上限 80；默认 0）
          --glide <音分>         K2：叠加在基础 f0 插值曲线上的**装饰弯**（低频扰动；默认 0 = 无装饰）
          --cons-stretch <0..2>  K2：辅音目标时长 = oto consonant × 该系数（默认 1）
          --k2-ms <ms>           K2：场景中**每音符**长度（默认 800；单音符 --ms 语义不变）
          --k2-report            K2：跑 L1–L8 并写 artifacts\{prefix}-compare.md（**须显式 --art-prefix**）
          --k2-ab                K2：生成断奏 vs 连音成对 wav（两音源、2/4 音符双场景；**须显式 --art-prefix**）
          --k3-driver-selftest   K3（裁K3 阶段二）：KernelWindowDriver 三项自证 + 暂存优先自证（--out 可落盘）
          --k3b-report           K3b/B1：增量 BeginNote == 离线 BuildChain 逐位（多场景：2/4 音符、ovl/cons/glide/mod/双采样率）
          --k3b-live             K3b/B3/B4/B6：微型宿主（节奏检查器）驱动**真引擎进程**产音频
              --k3b-live-notes "tone:atMs:lenMs[,…]"   音符序列（必填）
              --k3b-live-block <N>                      宿主块长（默认 512）
              --k3b-live-seconds <s>                     观察时长（默认 2.0）
              --k3b-live-paced                           按墙钟节拍消费（欠载判据）
              --k3b-live-legato {on,off}                 设 OULIVE_LEGATO（默认 on）
              --k3b-live-script {none,cc123,locate,steal,keyswitch}  边界场景注入
              --k3b-live-keyswitch "36-47"               控制面 setLyrics 的复位区
              --k3b-live-lyrics "a|i|u"                  控制面 setLyrics 的歌词表
              --k3b-live-out <wav>                       捕获音频落盘（float32 mono）
              --k3b-live-workdir <dir>                   引擎日志落盘目录
              --k3b-live-mov-window-ms <ms>              morph 窗长地板（窗 = max(oto overlap, ms)）；不传 = 引擎缺省 80 ms = 8 帧（K3b-3 定案）；0 = 关回 oto
              --k3b-live-long-release-ms <ms>            接续源 prev 凸形释放；不传 = 引擎缺省 160 ms 凸形（K3b-3 定案）；0 = 关回 83 ms 线性
          --k5-b2-report         K5 B2：CC 号→表下标选择器仪器报（数字矩阵 + 交付 wav + activate-log）
          --k5-b2-cc "<n>=<v>[@<ms>][,...]"  K5 B2：注入下标选择 CC（引擎侧 [bind] cc=n 生效；v∈0..1；默认 ms=0）
          --k5-b2-table <path>   K5 B2：给引擎子进程的 OULIVE_LYRICS_FILE（引擎自读 [bind]；插件侧零改动）
          --k5-b2-env-cc <n>     K5 B2：给引擎子进程设 OULIVE_CC_LYRIC=n（测 env 覆盖 [bind] cc）
          --k5-b3-report         K5 B3：NoteNumber→表下标选择器 + keyswitch 冲突校验仪器报（K5-G3 数字矩阵）
          --k5-b3-note "<tone>[@<ms>[+<len>]][,...]"  K5 B3：注入选择器音符（不进预热；note-sound=0 也能测）
          --k5-b3-table <path>   K5 B3：给引擎子进程的 OULIVE_LYRICS_FILE（引擎自读 [bind] note=…）
          --k6s5round            K6 §29 S5：点选“音头裁剪感”诊断仪器（顺位/点选/按住/连音/独立全渲染；
                                 样本级 diff + 前 120 ms RMS/包络/互相关；产物 artifacts/k6s5/）
          --k6s5real              K6 §29 S5：真音源预卷对照（同词 OULIVE_PREROLL_MS=60/120 的音头）
              --k6s5real-words "あ,か,…"          要测的词（缺省 あ/か/さ/す）
          --k6s6round            K6 §30 S6：word-mode=sequence/select（once/hold）+ T 落点对照；
                                 产物 artifacts/k6s6/（instrument.md + wav）
          --k6s7round            K6 §31 S7：宿主块 × 音头被吃曲线（512/1024/2048/4096 × 真音源 さ/す）；
                                 产物 artifacts/k6s7/（instrument.md + 块扫 wav + 离线全渲染参照）
              --k6s7-block <N>                    只跑该宿主块（512/1024/2048/4096）；不传 = 四档全扫
              --k6s7-words "さ,す"                被测词（缺省 さ/す）
              --k6s7-lookahead {plugin,engine,<ms>}  提交前瞻口径（缺省 plugin = block_ms+15、下限 40 ms）
              --k6s7-repeats <N>                  每档重复次数（缺省 3；夹取量有“一块宽”的提交线程竞态带）
          --k3b-step "wav,from,to" "wav,from,to"    K3b/B3：morph 窗谱步进对照（K2 裁K2-3 口径）
          --k3bp-repro "aliasA:toneA,aliasB:toneB"  K3bp-2：A#→清音谷→G# 两音链**离线复现**（build=BuildChain，核=harmonic+ampSqrt，窗=80ms）
              --k3bp-ms <ms>             两音符长度（默认 800）
              --k3bp-preroll-frames <N>  预卷帧数（默认 6 = 引擎 OULIVE_PREROLL_MS 缺省）
              --k3bp-window-ms <ms>      morph 窗地板（默认 80 = T12-160 = 8 帧）
          --convert-stereo <in> <out>  R11：正规 RIFF walk 读入（JUNK/fact 前缀块 + 立体声平均）→ 写 mono float32
          --params "tension=..,breathiness=..,voicing=..,gender=.."  K4a：四参数初值（0..1；不传 = 中性 ⇒ 零代码路径）
          --k4a-report           K4a：N1（中性恒等 sha 锚表）+ N2（四参数方向量测矩阵，真实音源）
          --k4a-ab               K4a：生成"四参数各一 vs neutral"成对听感素材（N6）
          --k4a-ab-tension3x     K4a-2：生成 tension 重校准 fresh 对照 k4a-ab-tension3x-{neutral,tension}.wav（真实音源，mod off）
          --k4a-dump-frame-ap <out-csv>  K4a（裁K4a-1）：breathiness 五档的 **PFrame 特征层 ap dump**（Shaper 后 / Push 前；不依赖输出分析）+ tension/gender/voicing 对照行
          --k1-ladder-alt-voicebank <dir>   爬梯报告一并测量的第二音源目录（默认不测）
          --k1-ladder-alt-lyric <别名>      第二音源别名
          --k1-ladder-alt-lyric-file <文件> 第二音源别名文件（UTF-8）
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
    static Context Prepare(string root) => PrepareWith(root, _opt);

    /// <summary>按给定的参数快照构造上下文（爬梯轮用它为第二音源造独立上下文，不改动全局参数）。</summary>
    internal static Context PrepareWith(string root, Options opt) {
        string dir = ResolveVoicebankDir(root, opt);
        bool synthetic = dir.Contains(Path.Combine("testdata", "synth-voicebank"), StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(opt.LyricFile)) {
            opt.Lyric = File.ReadAllText(opt.LyricFile, Encoding.UTF8).Trim();
            Console.WriteLine($"[lyric] 从文件读取别名：\"{opt.Lyric}\"（{opt.LyricFile}）");
        }
        var bank = Voicebank.Load(dir);
        int lookupTone = opt.Tone ?? 69;
        var entry = bank.Lookup(opt.Lyric, lookupTone)
                    ?? throw new InvalidOperationException($"音源里找不到别名 \"{opt.Lyric}\"（tone={lookupTone}）");
        string wav = bank.WavPathOf(entry);
        double endMs = entry.CutoffMs > 0 ? -entry.CutoffMs : -entry.CutoffMs + entry.OffsetMs;

        var cfg = RenderConfig.ForSampleRate(opt.Rate);
        var cache = new AnalysisCache();
        var analyzed = cache.Get(wav, cfg);
        var probeSpec = new NoteSpec {
            Tone = lookupTone, LengthMs = opt.Ms, OffsetMs = entry.OffsetMs, EndMs = endMs,
            ConsonantMs = entry.ConsonantMs, PreutteranceMs = entry.PreutteranceMs, Velocity = 1.0, Gain = 0.7,
        };
        var probe = new NoteRenderer(analyzed, cfg, probeSpec);
        int tone = opt.Tone ?? MedianTone(analyzed, probe.SustainRegion, lookupTone);

        var spec = new NoteSpec {
            Tone = tone, LengthMs = opt.Ms, OffsetMs = entry.OffsetMs, EndMs = endMs,
            ConsonantMs = entry.ConsonantMs, PreutteranceMs = entry.PreutteranceMs, Velocity = 1.0, Gain = 0.7,
        };
        return new Context {
            Root = root, Opt = opt, VoicebankDir = dir, Synthetic = synthetic, Bank = bank,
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

    // ------------------------------------------------------------------ K2 连音
    /// <summary>
    /// K2：造连音链并渲染（整段 / 分块两条路径，同一 <see cref="Harness.RenderChain"/> 语义）。
    /// <paramref name="mod"/> = null ⇒ 完全不走调制（K2 主配置；morph 与调制分离）。
    /// </summary>
    internal static RenderStats RenderLegato(Context ctx, int rate, double noteMs, bool whole, int chunk,
                                             out Transition.ChainInfo info, out Transition tr,
                                             bool withMod = false) {
        var notes = Legato.Notes(ctx, rate, noteMs);
        tr = new Transition(Legato.Config(ctx, _opt));
        var chain = tr.BuildChain(notes, out info);
        SustainModulator? mod = null;
        if (withMod && _opt.SustainMod == "on") {
            mod = Harness.ModulatorFor(ctx, chain.Length + 4, 0);
        }
        var cfg = ctx.CfgFor(rate);
        var kernel = Harness.Create("harmonic", cfg, _opt.Seed,
                                    whole ? chain.Length + 4 : Math.Max(4, chunk + 4), 1.0, CliGain,
                                    _opt.AmpConvention == "sqrt");
        try {
            var shaper = _opt.ParamsSet ? new FeatureShaper() : null;
            return Harness.RenderChain(kernel, chain, cfg.HopSize, rate, whole, chunk, mod, shaper, _opt.FeatureParams);
        } finally {
            kernel.Dispose();
        }
    }

    static int LegatoRun(Context ctx) {
        if (_opt.AssertEqual) return LegatoAssertEqual(ctx);
        if (_opt.AssertReset) return LegatoAssertReset(ctx);
        int rate = _opt.Rate;
        int chunk = ChunkFrames(ctx);
        var st = RenderLegato(ctx, rate, _opt.Ms, whole: true, chunk, out var info, out var tr, withMod: true);
        string outPath = string.IsNullOrEmpty(_opt.Out) ? Path.Combine(ctx.Root, "artifacts", "k2.wav") : _opt.Out;
        if (!Path.IsPathRooted(outPath)) outPath = Path.Combine(ctx.Root, outPath);
        AudioIo.WriteMonoFloat(outPath, st.Samples, rate);
        Console.WriteLine();
        Console.WriteLine($"== K2 连音（--legato \"{_opt.Legato}\"，{info.NoteLengths.Count} 音符，每音 {_opt.Ms:F0} ms） ==");
        Legato.PrintOto(ctx, s => Console.WriteLine(s), Legato.Notes(ctx, rate, _opt.Ms));
        Console.WriteLine($"  morph 窗（oto 三字段首次启用；逐边界）：");
        Legato.PrintWindows(tr, info, s => Console.WriteLine(s));
        Console.WriteLine($"  合成链 {info.TotalFrames} 帧（{info.TotalFrames * ctx.CfgFor(rate).FrameMs:F0} ms），" +
                          $"调制 --sustain-mod {_opt.SustainMod}（on 时 SustainStartFrame=0，全链作用）");
        PrintStats("harmonic", st, CliGain);
        Console.WriteLine($"  输出            {outPath}");
        return 0;
    }

    static int LegatoAssertEqual(Context ctx) {
        int rate = _opt.Rate, chunk = ChunkFrames(ctx);
        var a = RenderLegato(ctx, rate, _opt.Ms, whole: false, chunk, out _, out _, withMod: true);
        var b = RenderLegato(ctx, rate, _opt.Ms, whole: true, chunk, out _, out _, withMod: true);
        bool equal = a.Sha == b.Sha;
        Console.WriteLine($"== K2 分块 == 整段（连音，chunk={chunk} 帧 = {_opt.ChunkMs:F0} ms，--sustain-mod {_opt.SustainMod}） ==");
        Console.WriteLine($"  分块 {a.Samples.Length} 样本 sha256={a.Sha}");
        Console.WriteLine($"  整段 {b.Samples.Length} 样本 sha256={b.Sha}");
        Console.WriteLine(equal ? "  → 逐位相等 ✓" : "  → **不相等** ✗");
        return equal ? 0 : 2;
    }

    static int LegatoAssertReset(Context ctx) {
        int rate = _opt.Rate;
        var notes = Legato.Notes(ctx, rate, _opt.Ms);
        var tr = new Transition(Legato.Config(ctx, _opt));
        var chain = tr.BuildChain(notes, out _);
        var cfg = ctx.CfgFor(rate);
        SustainModulator? mod = _opt.SustainMod == "on" ? Harness.ModulatorFor(ctx, chain.Length + 4, 0) : null;
        var kernel = Harness.Create("harmonic", cfg, _opt.Seed, chain.Length + 4, 1.0, CliGain,
                                    _opt.AmpConvention == "sqrt");
        var frames = mod == null ? chain : Harness.ModulateFrames(mod, chain, (double)cfg.HopSize / rate);
        int samples = chain.Length * cfg.HopSize;
        var y1 = new float[samples];
        kernel.Push(frames);
        int t = 0;
        while (t < samples) { int got = kernel.Render(y1.AsSpan(t)); if (got == 0) break; t += got; }
        kernel.Reset();
        var y2 = new float[samples];
        kernel.Push(frames);
        t = 0;
        while (t < samples) { int got = kernel.Render(y2.AsSpan(t)); if (got == 0) break; t += got; }
        kernel.Dispose();
        string s1 = AudioIo.Sha256(y1), s2 = AudioIo.Sha256(y2);
        bool equal = s1 == s2;
        Console.WriteLine($"== K2 Reset 可重渲（连音，{chain.Length} 帧 = {chain.Length * cfg.FrameMs:F0} ms） ==");
        Console.WriteLine($"  首次     {s1}");
        Console.WriteLine($"  Reset 后 {s2}");
        Console.WriteLine(equal ? "  → 逐位相等 ✓" : "  → **不相等** ✗");
        return equal ? 0 : 2;
    }

    // ------------------------------------------------------------------ 单跑
    static int SingleRun(Context ctx) {
        if (_opt.Legato != null) return LegatoRun(ctx);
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
        var stats = Harness.Render(ctx, synth, rate, _opt.Whole, chunk, gain, Harness.ModulatorForCtx(ctx, ctx.Window(rate)));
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
        var a = Harness.Render(ctx, synth, rate, whole: false, chunkFrames: chunk, gain: gain,
                               Harness.ModulatorForCtx(ctx, ctx.Window(rate)));
        var b = Harness.Render(ctx, synth, rate, whole: true, chunkFrames: chunk, gain: gain,
                               Harness.ModulatorForCtx(ctx, ctx.Window(rate)));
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
        var bw = Harness.BendWindow(w);
        var mod = Harness.ModulatorFor(ctx, frames + 4, w.SustainStartOut, bw.From, bw.To);
        if (mod != null) pframes = Harness.ModulateFrames(mod, pframes, (double)w.Hop / w.Fs);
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

    // ------------------------------------------------------------------ R11 转换（立体声 → 单声道）
    /// <summary>
    /// R11（K4 §2.A4/A5）：把所有者 FL 真机录音（stereo float32，RIFF=JUNK+fmt+**fact**+data）转成与离线素材同口径的
    /// **mono float32**。做法 = **正规 RIFF walk**（遍历块、取 data）交给 <see cref="WavReader.Read"/>（其已实现块遍历 +
    /// 多声道逐帧平均 + float32）→ <see cref="AudioIo.WriteMonoFloat"/> 写盘。**不改读侧**（WavReader 无需补丁）。
    /// 用法： --convert-stereo &lt;in.wav&gt; &lt;out.wav&gt;
    /// </summary>
    internal static int ConvertStereo(string root) {
        if (_opt.ConvertStereoIn == null || _opt.ConvertStereoOut == null) {
            Console.Error.WriteLine("用法：--convert-stereo <in.wav> <out.wav>");
            return 1;
        }
        string inPath = Resolve(root, _opt.ConvertStereoIn);
        string outPath = Resolve(root, _opt.ConvertStereoOut);
        Console.WriteLine();
        Console.WriteLine("== R11 立体声 → 单声道（正规 RIFF walk + WavReader 复用）==");
        Console.WriteLine($"  输入            {inPath}");

        var h = ProbeRiff(inPath);
        int bytesPerFrame = (h.Bits / 8) * h.Channels;
        int expected = bytesPerFrame > 0 ? h.DataSize / bytesPerFrame : 0;
        Console.WriteLine($"  fmt             format={h.Format}（{(h.Format == 3 ? "IEEE float" : "PCM")}）"
                          + $" channels={h.Channels} rate={h.Rate} bits={h.Bits} byteRate={h.ByteRate} blockAlign={h.BlockAlign}");
        Console.WriteLine($"  data            偏移={h.DataOffset} 长度={h.DataSize}"
                          + $" ⇒ 期望帧数 = dataSize/(bits/8×channels) = {h.DataSize}/{bytesPerFrame} = {expected}");

        var (samples, rate) = WavReader.Read(inPath);
        bool framesOk = samples.Length == expected;
        Console.WriteLine($"  WavReader.Read  {samples.Length} 帧 @ {rate} Hz（{samples.Length * 1000.0 / rate:F2} ms）"
                          + $" ⇒ {(framesOk ? "与 dataSize 推算一致 ✓" : $"**与推算 {expected} 不一致 ✗**")}");
        double inPeak = Peak(samples), inRms = Rms(samples);
        Console.WriteLine($"  输入 mono 电平  峰值 {inPeak:F5} / RMS {inRms:F5}");

        AudioIo.WriteMonoFloat(outPath, samples, rate);
        var fi = new FileInfo(outPath);
        Console.WriteLine($"  输出            {outPath}（{fi.Length} B）");

        var (back, backRate) = WavReader.Read(outPath);
        double outPeak = Peak(back), outRms = Rms(back);
        bool readbackOk = back.Length == samples.Length && backRate == rate;
        bool peakOk = inPeak > 0 && inPeak <= 1.0 + 1e-3;
        string sha = AudioIo.Sha256(samples);
        Console.WriteLine($"  回读输出        {back.Length} 帧 @ {backRate} Hz，峰值 {outPeak:F5} / RMS {outRms:F5}"
                          + $" ⇒ {(readbackOk ? "可读且帧数/采样率一致 ✓" : "**回读不一致 ✗**")}");
        Console.WriteLine($"  自检            帧数={framesOk}，回读={readbackOk}，峰值(0,1]={peakOk}，样本 sha256={sha}");
        bool ok = framesOk && readbackOk && peakOk;
        Console.WriteLine(ok ? "== 转换自检通过 ✓ ==" : "== 转换自检**失败** ✗ ==");
        return ok ? 0 : 2;
    }

    static string Resolve(string root, string path) =>
        Path.IsPathRooted(path) ? path : Path.Combine(root, path);

    /// <summary>正规 RIFF walk（只读诊断）：打印块清单与 fmt/data，返回关键字段。供转换自检"帧数 = dataSize/(bits/8·ch)"用。</summary>
    internal static RiffHeader ProbeRiff(string path) {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        string Id() => new string(br.ReadChars(4));
        if (Id() != "RIFF") throw new InvalidDataException($"{path}: 不是 RIFF");
        int riffSize = br.ReadInt32();
        if (Id() != "WAVE") throw new InvalidDataException($"{path}: 不是 WAVE");
        Console.WriteLine($"  文件            {Path.GetFileName(path)}：{fs.Length} B，RIFF 声明 {riffSize} B");
        var h = new RiffHeader();
        int guard = 0;
        while (fs.Position + 8 <= fs.Length && guard++ < 64) {
            long cStart = fs.Position;
            string id = Id();
            int size = br.ReadInt32();
            Console.WriteLine($"    块 '{id}' size={size} @{cStart}");
            if (id == "fmt ") {
                h.Format = br.ReadInt16(); h.Channels = br.ReadInt16(); h.Rate = br.ReadInt32();
                h.ByteRate = br.ReadInt32(); h.BlockAlign = br.ReadInt16(); h.Bits = br.ReadInt16();
            } else if (id == "data") {
                h.DataOffset = fs.Position;
                h.DataSize = size;
            }
            long next = cStart + 8 + size + (size & 1);
            if (next <= cStart || next > fs.Length) {
                Console.WriteLine($"      → 下一块 @{next} 越界/无进展，停止遍历（尾部不完整或截断）");
                break;
            }
            fs.Position = next;
        }
        return h;
    }

    internal sealed class RiffHeader {
        public int Format, Channels, Rate, ByteRate, BlockAlign, Bits;
        public long DataOffset = -1;
        public int DataSize = -1;
    }

    // 供 Report 使用
    internal static Options Opt => _opt;
}
