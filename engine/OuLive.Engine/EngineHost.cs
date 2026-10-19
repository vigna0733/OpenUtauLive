using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using OuLive.Protocol;
using OuLive.Render;
using OuLive.Synth;

namespace OuLive.Engine;

/// <summary>
/// 引擎进程宿主：控制面（TCP+JSON）、事件消费、渲染循环、心跳。
///
/// 渲染模型（M0-12 之后）——**渲染前沿与提交前沿解耦**：
///   · <b>渲染前沿 R</b>：引擎可以远远领先（默认 40 ms），只是为了有时间做合成；
///   · <b>提交前沿 C</b>：紧贴播放头（默认 max(2 块, 5 ms)），只有 C 之前的数据对插件可见；
///   · 每个 voice 用一块按绝对位置索引的暂存环（<see cref="PositionRingBuffer"/>）保存 [C, R) 的音频，
///     提交时把所有 voice 的暂存按位置混合、施加释放淡出，再写进共享内存。
///
/// 收益：**按键落点只受"提交前沿"限制**，不再受渲染前沿或块长限制 ——
/// 首音延迟从"前瞻 + 半个块长"（22.5–102.5 ms）降到"提交前瞻 + 首块渲染时间"，
/// 于是块长可以只为 CPU 服务（`--chunk 6` 的 CPU + `--chunk 3` 的延迟）。
///
/// 有意留的 M1 待办：
///   · 控制面完整消息（loadVoicebank/setLyrics/setMapping/renderRange）与错误模型
///   · 未知长度音符的增量渲染（当前按 MaxNoteMs 预生成特征，长按超过上限会被截断）
///   · 故障注入与看门狗重启（心跳字段已就绪）
///   · 暂存环池化（当前每个音符新分配一块，约 32 KB）
/// </summary>
public sealed class EngineHost : IDisposable {
    public const int RingFrames = 1 << 16;        // 65536 帧 ≈ 1.4 s @48k
    public const int EventCapacity = 1 << 12;     // 4096 事件
    public const int ParamCount = 64;
    /// <summary>
    /// 单个音符的**渲染上限**（不是音符时值）。真实时值由 note_off 决定：
    /// `CreateVoice` 用这个值当"最多渲多长"，收到 note_off 后再把 `StopSample` 夹到 off + 释放。
    ///
    /// 早先写 2000 ms ⇒ **在 DAW 里按住一个长音符，2 秒后就被截断**（FL 真机必然踩到）。
    /// 现在放到 60 s：长按不会断，而内存代价很小（帧计划只有几千项）。
    /// </summary>
    public const int MaxNoteMs = 20000;   // V54：2 s 太短——真机录音里四段"长按"全都恰好 2.00 s（被硬切）
    public const int CrossfadeFrames = 1;
    /// <summary>
    /// 复音上限。超了就**偷最老的一路**。
    ///
    /// 为什么必须有：只要漏掉一个 note_off（DAW 抖动、panic、或宿主只发 note-on），
    /// 声音就会只增不减，直到渲染被压死、整段音频变成大片静音——实测峰值涨到单音的 3 倍、
    /// 静音比例 74%（听起来就是"非常卡顿"）。复音上限是这类故障的兜底。
    /// </summary>
    public const int MaxVoices = 16;
    long _voiceSteals;

    readonly string _instanceId;
    readonly int _sampleRate;
    readonly string? _voicebankDir;
    /// <summary>合成核开关（K3 §12 裁K3）：未启用时 = classic（零代码路径差异）。</summary>
    readonly SynthKernelState _synthKernel;
    readonly int _hostBlockSamples;
    readonly int _steadyChunkFrames;
    readonly int _firstChunkFrames;
    readonly int _renderAheadSamples;     // 内部渲染前瞻（不影响首音）
    int _commitAheadSamples;              // 提交前瞻（这才是插件看到的附加延迟）；setRenderAhead 可改
    readonly int _commitStep;             // 提交步长
    readonly int _stagingCapacity;        // 每个 voice 的暂存环容量（2 的幂）
    readonly int _maxChunkSamples;
    readonly OuLiveSharedMemory _shm;
    /// <summary>
    /// 分析缓存。**必须带落盘缓存** ✗→✓（V87 修）：早先这里是裸的 `new AnalysisCache()` ✗
    /// ⇒ **实时引擎完全不写、也不读落盘缓存** ⇒ 每个会话都要重新分析它用到的样本
    /// （每文件 150–390 ms ✗）⇒ 真机现象"**第一次演奏严重卡顿、重弹几遍就顺了**" ✓✓
    /// （重复后命中的是**内存**缓存 ✓，只在本会话有效 ✗）。
    /// 离线渲染路径（`Program.RunRenderRange`）一直设着落盘缓存 ✓，
    /// 所以此前所有本地测试都没暴露这个差异 ✗ —— 又一个"离线与实时不一致" ✓。
    /// </summary>
    readonly AnalysisCache _cache = new() {
        DiskCacheDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenUtauLive", "analysis"),
    };
    readonly object _voicesLock = new();
    readonly List<Voice> _voices = new();
    readonly CancellationTokenSource _cts = new();
    readonly RenderConfig _config;
    readonly long _releaseSamples;

    TcpListener? _listener;
    string _token = "";
    Thread? _renderThread;
    Thread? _heartbeatThread;
    Thread? _commitThread;
    Voicebank? _voicebank;
    long _prewarmMs = -1;
    long _renderedFrames;
    long _notesStarted;
    public long NotesStarted => Interlocked.Read(ref _notesStarted);
    volatile bool _ready;

    // 渲染线程私有状态
    float[] _commitMix = [];
    float[] _voiceScratch = [];
    readonly RenderScratch _renderScratch = new();
    Voice[] _voiceSnapshot = new Voice[8];
    Voice[] _commitSnapshot = new Voice[8];
    long _commitFrontier;    // 提交线程写；渲染线程只读（判断音符是否该收尾）
    volatile bool _firstChunkPending;

    // **K6 S8 / γ（D141/D142）：首块前沿钳制** -------------------------------------------------
    /// <summary>正在 V85 起音助推（首块还没写完）的新 voice 起点集合；**提交前沿不得越过其中任何一个**。
    /// 通常 0 项或 1 项（渲染线程快路径）；慢路径准备线程与渲染线程各有一项时最多 2 项。
    /// 受 <see cref="_frontierGate"/> 保护。</summary>
    readonly List<long> _pendingVoiceStarts = new(4);
    /// <summary>`_pendingVoiceStarts` 的登记/注销与 <see cref="_commitFrontier"/> 推进的配对锁
    /// （CreateVoice 登记、CommitStep 钳制）。不参与任何其他锁的嵌套 ⇒ 无锁序问题。</summary>
    readonly object _frontierGate = new();

    // M1 惰性预分析：分析未命中的 note_on 排队给准备线程，渲染线程不阻塞
    readonly Queue<NoteRequest> _prepareQueue = new();
    readonly object _prepareLock = new();
    readonly AutoResetEvent _prepareSignal = new(false);
    int _preparePending;
    Thread? _prepareThread;

    /// <summary>控制面收到 `bye` 时置位，进程据此退出（Main 等它或 Ctrl+C）。</summary>
    public readonly ManualResetEventSlim ShutdownRequested = new(false);

    // ---- M1-2 控制面状态 ----
    readonly object _lyricLock = new();
    string[] _lyrics = ["a"];        // 按顺序消耗的音素序列（契约见 docs/01-ipc-protocol.md §3）
    int _lyricIndex;

    /// <summary>**V97**：由 CC 选中的歌词下标（-1 = 没选过 ⇒ 走顺序消耗 ✓）。</summary>
    int _lyricSelect = -1;

    // ---- K6 S6 / D-S5-1：`[bind] word-mode`（取词来源；与 `select-mode` 的生命周期正交）
    /// <summary>**K6 S6**：`word-mode`。0 = `sequence`（缺省：顺位逐字消耗，选择源**生效一次**）；
    /// 1 = `select`（粘滞：最后一次选择决定每音，= S4 之前的 hold 行为）。</summary>
    volatile int _wordMode;
    /// <summary>**K6 S6**：`[bind] select-mode=once`（仅 `word-mode=select` 有意义）；false = hold（缺省）。</summary>
    volatile bool _selectOnce;
    /// <summary>**K6 S6**：表文件显式写了 `word-mode` ⇒ 每个 note_on 打一行“取词”诊断（仪器/owner 可查）。
    /// 未写时保持旧日志面（旧表零新增行）。</summary>
    volatile bool _wordModeConfigured;

    /// <summary>**V97/V119**：`OULIVE_CC_LYRIC` 的**显式**值（未设 = -1）。用于 `[bind] cc` 的优先级判定：
    /// env 显式设定 ⇒ 覆盖 `[bind] cc`（与 legacy 同优先级，兼容既有部署）。</summary>
    readonly int _ccLyricEnv = ParseEnv("OULIVE_CC_LYRIC", -1);

    /// <summary>**V97 / K5 B2**：当前生效的歌词选择 CC 号。优先级（R2/V119）：
    /// **`OULIVE_CC_LYRIC` 显式值 &gt; `[bind] cc` &gt; 20（缺省）**；`[bind] cc=`（空）⇒ -1 = 关闭 CC 选择。</summary>
    int _ccLyric = ParseEnv("OULIVE_CC_LYRIC", 20);

    /// <summary>**K5 B2**：`[bind] cc-mode`。`linear`（缺省）= V97 现状 `round(v×(N−1))`；
    /// `direct` = `round(v×127) − cc-base`。其余（如 `block`，§3-F2 未定义区间字段）⇒ 记诊断、按 linear（不猜）。</summary>
    string _ccMode = "linear";

    /// <summary>**K5 B2**：`[bind] cc-base`（`direct` 模式的减法基；0 = 内部 0 基）。</summary>
    int _ccBase;

    // ---- K5 B3：`[bind] note`（NoteNumber → 表下标选择器；R3 note-sound=1 / R4 缺省关）
    /// <summary>**K5 B3**：`[bind] note` NoteNumber 区间下界（-1 = 关闭 ⇒ 失效安全，R4；keyswitch 同理）。</summary>
    int _bindNoteLo = -1;
    /// <summary>**K5 B3**：`[bind] note` NoteNumber 区间上界（与 <see cref="_bindNoteLo"/> 成对；-1 = 关闭）。</summary>
    int _bindNoteHi = -1;
    /// <summary>**K5 B3**：`[bind] note-mode`。`region`（缺省，派发 §7 表第三行"区间映射"）= 区间线性铺到
    /// 目标下标区间（缺省 = 全表）；`index` = 每个键一项（`idx = tone − note-lo`，§3-F2 样例口径）。</summary>
    string _noteMode = "region";
    /// <summary>**K5 B3**：`[bind] note-sound`（R3 缺省 **1** = select-and-sing：选择键本身发声；
    /// 0 = 静默选择 = keyswitch 语义，只钉"下一个音符用哪个音素"、本键不发声）。</summary>
    bool _noteSound = true;
    /// <summary>**K5 B3**：`[bind] note-target`（仅 `region`；目标下标区间 `t0-t1`；缺省 = 全表 [0,N−1]）。</summary>
    int _noteTargetLo = -1;
    /// <summary>**K5 B3**：`[bind] note-target` 上界（缺省 = 全表）。</summary>
    int _noteTargetHi = -1;

    // ---- K3b 实时连音（相邻音符特征域 morph；只在 new 态存在，classic 完全不可见）
    /// <summary>**K3b-3 定案缺省**（所有者 T12-160 终裁）：morph 窗地板 80 ms（8 帧）= <c>TransConfig.WindowFloorMs</c> 缺省。</summary>
    const double DefaultWindowFloorMs = 80.0;
    /// <summary>**K3b-3 定案缺省**（所有者 T12-160 终裁）：prev-tail 长释出 160 ms 凸形。</summary>
    const double DefaultLongReleaseMs = 160.0;

    /// <summary>开关（`OULIVE_LEGATO`，默认 1 = 开；`=0` ⇒ 完全等同 K3/K4 的 new 态，B2 锚路径）。</summary>
    readonly bool _legatoEnabled = ParseEnv("OULIVE_LEGATO", 1) != 0;
    /// <summary>触发资格：相邻音符音高距离上限（半音；`OULIVE_LEGATO_SEMITONES`，默认 12）。</summary>
    readonly int _legatoMaxSemitones = Math.Max(0, ParseEnv("OULIVE_LEGATO_SEMITONES", 12));
    /// <summary>morph 窗覆盖值（ms；`OULIVE_LEGATO_MS`，默认 0 = 用 oto `overlap`，上限 80）。</summary>
    readonly double _legatoOverlapOverrideMs = ParseEnvDouble0("OULIVE_LEGATO_MS");
    /// <summary>**K3b-3 定案**（所有者 T12-160 终裁）：morph 窗长下限（ms；`OULIVE_LEGATO_MOV_WINDOW_MS`，
    /// 别名 `OULIVE_MOV_WINDOW_MS`）。**缺省 80 ms（8 帧）** ⇒ 窗 = `max(oto overlap, 80 ms)`；
    /// 显式 `=0` ⇒ 关回 oto 原值（K3bx T0 档）。与 <see cref="TransConfig.WindowFloorMs"/> 缺省同值。</summary>
    readonly double _legatoWindowFloorMs = ParseEnvMs("OULIVE_LEGATO_MOV_WINDOW_MS", "OULIVE_MOV_WINDOW_MS", DefaultWindowFloorMs);
    /// <summary>**K3b-3 定案**（所有者 T12-160 终裁）：接续源（prev voice）释放时长（ms；
    /// `OULIVE_LEGATO_LONG_RELEASE_MS`，别名 `OULIVE_LONG_RELEASE_MS`）。**缺省 160 ms 凸形**（仅接续场景；
    /// 其余 release 仍 83 ms 线性）；显式 `=0` ⇒ 关回 83 ms 线性。</summary>
    readonly double _legatoLongReleaseMs = ParseEnvMs("OULIVE_LEGATO_LONG_RELEASE_MS", "OULIVE_LONG_RELEASE_MS", DefaultLongReleaseMs);
    readonly long _legatoLongReleaseSamples;
    /// <summary>morph 曲线/窗长的唯一来源（TransConfig 与 SynthSpike 同默认：FrameMs 取自 RenderConfig）。</summary>
    readonly Transition _legatoTrans;
    long _legatoChains, _legatoSkips;
    /// <summary>复位/keyswitch 等"必须断链"的事件置位；下一次建 voice 时消费并退化。</summary>
    volatile bool _continuationBlocked;
    int _keySwitchLow = -1;
    int _keySwitchHigh = -1;
    string[] _mapping = [];          // CC → 目标参数映射（M3 才真正作用到渲染）
    long _rangeStart, _rangeEnd;     // 离线渲染区间
    long _rangeReported;

    sealed class Voice {
        public int Tone;
        public int Channel;
        public long StartSample;
        public long? EndSample;
        public long StopSample;
        long _lastSample;                // 已渲染音频的结束位置（绝对）
        bool _renderFinished;
        /// <summary>跨线程发布：渲染线程先写暂存、再写这里（release）；提交线程先读这里（acquire）再读暂存。</summary>
        public long LastSample {
            get => Interlocked.Read(ref _lastSample);
            set => Interlocked.Exchange(ref _lastSample, value);
        }
        public bool RenderFinished {
            get => Volatile.Read(ref _renderFinished);
            set => Volatile.Write(ref _renderFinished, value);
        }
        public required INoteStream Stream;
        public required PositionRingBuffer Staging;
        public required Action<long, ReadOnlySpan<float>> Sink;
        /// <summary>**K3b**：本 voice 不能再作为接续源（被偷声 / panic / 已接过一次 / 复位区）。</summary>
        public bool NoContinuation;
        /// <summary>**K3b**：本 voice 的标称 f0（= 首个浊音输出帧的 f0；0 = 全清音）。</summary>
        public double NominalF0;
        /// <summary>**K3b**：本 voice 的 oto 三字段（接续诊断）。</summary>
        public OtoTransFields Oto;
        /// <summary>**K3b-3 定案**：本 voice 的释放采样数覆盖（0 = 用全局 83 ms 线性）。只对被接续的 prev voice 设置（缺省 160 ms）。</summary>
        public long ReleaseSamplesOverride;
        /// <summary>**K3b-3 定案**：释放包络是否走**凸形**（`(1−x)²`）；默认 false = 现行线性（`OULIVE_LONG_RELEASE_MS=0` 时逐位不变）。</summary>
        public bool ReleaseConvex;
    }

    /// <summary>
    /// **暂存优先**的取数口（K3 §12 裁K3 · P2）：把 voice 的 <see cref="PositionRingBuffer"/>
    /// 暴露给窗口驱动。回跳时若暂存里已有该区段（M0-12 主路径），就**不发生重放**。
    /// 只读、不改变任何 classic 行为（classic 下驱动根本不存在）。
    /// </summary>
    sealed class RingStaging : IWindowStaging {
        readonly PositionRingBuffer _ring;
        public RingStaging(PositionRingBuffer ring) => _ring = ring;
        public int TryRead(long samplePos, Span<float> dst) {
            if (dst.Length > _ring.Capacity) return 0;
            _ring.Read(samplePos, dst.Length, dst);
            return dst.Length;
        }
    }

    public EngineHost(string instanceId, int sampleRate, string? voicebankDir,
            int hostBlockSamples = 128, int chunkFrames = 3, string? attachName = null,
            SynthKernelState? synthKernel = null) {
        ProtocolLayout.Assert();
        _instanceId = instanceId;
        _sampleRate = sampleRate;
        _voicebankDir = voicebankDir;
        _hostBlockSamples = Math.Max(1, hostBlockSamples);
        _synthKernel = synthKernel ?? new SynthKernelState { Enabled = false };
        _steadyChunkFrames = Math.Max(CrossfadeFrames + 1, chunkFrames);
        // **V90：首块大小不再跟着宿主块长走** ✗→✓
        //
        // 原来的写法是 `ceil(宿主块长/hop)+1` ✗ ⇒ **块长一变、首块就变 ⇒ 分块节奏变**
        // ⇒ 每块"交叉淡化"的落点跟着变 ✗ —— 而交叉淡化的是**两次独立合成的音频**
        // （相位/噪声并不连续 ✓），于是每次都留下一点幅度/相位痕迹 ✓✓。
        // 真机现象："即使是短音直接播放，也会出现**由 smp 决定**的抽帧" ✓ —— 正是它。
        //
        // 实测证据（同一个短音、单独音、按实时节奏抓音频）：
        //   block=128/512/1024/2048/4096 ⇒ RMS 0.11201 / 0.11111 / 0.10677 / **0.10352** / 0.11046
        //   并且 2048 的峰值突然涨到 0.4756（+20% ✗）⇒ 音频随块长而变 ✓。
        //
        // 现在：**分块节奏与宿主块长无关** ✓ —— 首块就用稳态块长（3 帧 = 30 ms ✓，
        // 本来就比"按块长算"更快出声 ✓）。宿主块长只决定"什么时候来读" ✓。
        _firstChunkFrames = _steadyChunkFrames;
        _config = RenderConfig.ForSampleRate(sampleRate);
        _legatoTrans = new Transition(new TransConfig {
            FrameMs = _config.FrameMs,
            OverlapOverrideMs = _legatoOverlapOverrideMs,
            WindowFloorMs = _legatoWindowFloorMs,   // K3b-3 定案：缺省 80 ms（env `=0` ⇒ 关回 oto overlap）
        });
        _legatoLongReleaseSamples = (long)(_legatoLongReleaseMs / 1000.0 * sampleRate);   // K3b-3 定案：缺省 160 ms 凸形
        _releaseSamples = sampleRate / 12; // ≈83 ms 释放（M1: 用 oto 的尾音 + 包络）
        // 渲染前瞻：既要不小于 40 ms（给合成留时间），又要盖过一个宿主块（否则 2048 采样块一次都供不满）。
        _renderAheadSamples = Math.Max(sampleRate / 25, 2 * hostBlockSamples);
        // 提交前瞻必须**大于引擎一次渲染迭代的耗时**（实测 chunk=6 约 4–7 ms），
        // 否则渲染期间提交被饿死（实测 chunk=6/block=128 在 77 ms 处欠载）。
        // 基础 10 ms，再按块长线性加一点余量。
        // 读者的真实需求只有一条：**提交前沿必须比播放头多出一个宿主块**（它一次读一整块），
        // 再加一次渲染 pass 的时间做余量。早先写成 3*块长，于是大块长下首音被无谓地推高
        // （实测 block=2048 时首音 173 ms，其中一多半是这 3 个块的余量）。
        _commitAheadSamples = Math.Max(_hostBlockSamples + sampleRate / 125,               // 块 + 8 ms
            sampleRate / 100 + (int)(chunkFrames * sampleRate / 1600));                     // 或 ≥10 ms + 0.625 ms/帧（必须盖过一次渲染 pass）
        // **真机卡顿的根因就在这里**：上面算出来只有 ~12 ms 前瞻，引擎侧任何抖动
        // （后台预热狂读几百个文件、GC、磁盘 I/O）都会把前瞻吃穿 ⇒ 该块退化成静音 ⇒ 听起来就是卡顿。
        // 允许宿主（插件）用 `--lookahead-ms`（或环境变量 OULIVE_LOOKAHEAD_MS）把它加到一个能吸收抖动的量级。
        // 这**不是白给的**：它就是附加延迟，必须如实通过 latency 扩展上报给 DAW（PDC），
        // 所以两侧都必须知道最终值——插件在拉起引擎时就把这个数传进来，引擎据此设置 RenderAheadFrames。
        int lookaheadMs = ParseEnv("OULIVE_LOOKAHEAD_MS", 0);
        if (lookaheadMs > 0) {
            _commitAheadSamples = Math.Max(_commitAheadSamples, sampleRate * lookaheadMs / 1000);
            Console.Error.WriteLine($"[engine] 提交前瞻按宿主要求提高到 {_commitAheadSamples} 采样" +
                                    $"（{_commitAheadSamples * 1000.0 / sampleRate:F1} ms），" +
                                    $"插件必须把它作为 PDC 上报");
        }
        // **渲染前瞻必须 ≥ 提交前瞻**（V46，真机根因）：`FinalFrontier()` 用"各 voice 已渲染到哪"
        // 给提交封顶，所以引擎实际能提交的量 = 渲染前瞻，而不是提交前瞻。
        // 早先渲染前瞻只按 `max(rate/25, 2*hostBlock)` 算（=40 ms），于是宿主一次要读
        // **93 ms（4096 帧，FL 的缓冲区长度）** 时，读取必然失败 ⇒ 每块都退化成静音。
        // 真机录音实测：断音周期 80–100 ms ≈ 一个 4096 帧块、占空比约 40% ✓ 完全吻合。
        // 本地块长扫描（修前）：256/512 帧正常；**1024 帧 100% 静音、2048/4096 完全没声音**。
        _renderAheadSamples = Math.Max(_renderAheadSamples, _commitAheadSamples + 2 * _hostBlockSamples);
        _commitStep = Math.Max(64, _hostBlockSamples);
        _maxChunkSamples = (_steadyChunkFrames + 2) * _config.HopSize;
        _stagingCapacity = NextPowerOfTwo(_renderAheadSamples + 4 * _maxChunkSamples + 4 * _hostBlockSamples);
        // **共享内存的所有权在宿主（插件）侧**：M1-7 崩溃隔离要求引擎被杀后共享内存仍然存在，
        // 否则插件连"读静音"都做不到（映射会随引擎进程消失）。所以正常部署是
        // ①宿主先 Create ②引擎用 --attach-shm 附着 ③引擎崩溃/重启都不影响这块内存。
        // 为兼容单进程测试，不传 attachName 时仍由引擎自己 Create。
        if (attachName != null) {
            _shm = OuLiveSharedMemory.Open(attachName);
            if (_shm.SampleRate != sampleRate) {
                throw new InvalidOperationException(
                    $"附着的共享内存采样率不符：附加 {_shm.SampleRate}，本引擎 {sampleRate}");
            }
        } else {
            _shm = OuLiveSharedMemory.Create(ProtocolLayout.SharedMemoryName(instanceId),
                (uint)sampleRate, 2, RingFrames, EventCapacity, ParamCount);
        }
        // 插件据此上报 PDC：实际附加延迟 = 提交前瞻（音符落点被夹到提交前沿 + 首块渲染）
        _shm.RenderAheadFrames = _commitAheadSamples;
    }

    static int NextPowerOfTwo(int value) {
        int result = 1;
        while (result < value) result <<= 1;
        return result;
    }

    readonly bool _verbose = Environment.GetEnvironmentVariable("OULIVE_DEBUG") == "1";
    // **M3：实时参数**（CC/参数事件写入；**渲染线程逐帧读取** ⇒ 长音内的变化也能生效）。
    // 语义见 plugin.cpp：CC 与 PARAM 事件的 `value` 都是 **0..1**。
    // 另可用环境变量 `OULIVE_PARAMS="tension=0.9,breathiness=0.2"` 设定初值——
    // 因为插件**没有自绘界面**，真机里没有可拧的旋钮（用户实测："旋钮拧不动"✗）；
    // 这个开关让"参数是否真的作用到音色"可以脱离 DAW 界面验证。
    public readonly LiveParams Live = new();
    /// <summary>**V71**：先于 voice 到达的 note_off（tone → 释放采样位置队列）。慢路径下必须有它，否则音符不会停 ✗。</summary>
    readonly Dictionary<int, Queue<long>> _pendingNoteOffs = new();
    long _lastPendingNoteOffLogMs;
    /// <summary>**V71**：在起音前就松开的音符数（慢路径下原本会一直响 ✗）。</summary>
    long _notesReleasedBeforeStart;
    /// <summary>**V73**：真正作用到 voice 上的 note_off 数（与起音数对比即可判断丢没丢）。</summary>
    long _noteOffsApplied;
    /// <summary>**V73**：暂存中的 note_off 数（等 voice 建好时补上）。</summary>
    long _pendingNoteOffCount;
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _loggedParamTargets = new();
    /// <summary>"提交被钉住"的量测状态（V41）：起始时刻与上次打印时刻。</summary>
    long _pinStartTicks;
    long _pinLastLogTicks;
    /// <summary>空闲多久无人使用就自行退出（秒）；OULIVE_IDLE_EXIT_S=0 关闭。</summary>
    readonly int _idleExitSeconds =
        int.TryParse(Environment.GetEnvironmentVariable("OULIVE_IDLE_EXIT_S"), out var idleEnv) ? idleEnv : 60;
    long _idleLastPlayhead = -1;
    long _idleLastChangeTicks;

    /// <summary>OULIVE_TRACE=1 时打印按键/建 voice 的时间戳与前沿（诊断落点用）。</summary>
    public static readonly bool TraceEnabled = Environment.GetEnvironmentVariable("OULIVE_TRACE") == "1";

    public int Port { get; private set; }
    public string SharedMemoryName => _shm.Name;
    public bool Ready => _ready;
    public double StatsHitRate => _cache.HitRate;
    public int SteadyChunkFrames => _steadyChunkFrames;
    public int FirstChunkFrames => _firstChunkFrames;
    public long RenderFrontier => FinalFrontier();
    public long CommitFrontier => Interlocked.Read(ref _commitFrontier);
    public int CommitAheadSamples => _commitAheadSamples;
    public int RenderAheadSamples => _renderAheadSamples;
    public int StagingCapacity => _stagingCapacity;

    // 暂存环池：每个音符 32 KB，池化后渲染线程上不再有分配（避免 GC 暂停吃掉提交余量）
    readonly Stack<PositionRingBuffer> _stagingPool = new();
    readonly object _stagingPoolLock = new();
    PositionRingBuffer RentStaging() {
        if (_stagingPool.Count > 0) {
            var buffer = _stagingPool.Pop();
            buffer.Clear(0, buffer.Capacity);
            return buffer;
        }
        return new PositionRingBuffer(_stagingCapacity);
    }
    void ReturnStaging(PositionRingBuffer buffer) {
        lock (_stagingPoolLock) {
            if (_stagingPool.Count < 32) _stagingPool.Push(buffer);
        }
    }

    /// <summary>引擎的音频交付有硬截止时间，GC 暂停会直接表现为欠载。加载完成前进入低延迟模式。</summary>
    static int _latencyModeSet;
    static void EnterLowLatencyGc() {
        if (Interlocked.Exchange(ref _latencyModeSet, 1) != 0) return;
        try {
            System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
        } catch (Exception e) {
            Console.Error.WriteLine($"[engine] 切换低延迟 GC 失败（{e.GetType().Name}）：停顿可能偏大");
        }
    }

    public void Start() {
        EnterLowLatencyGc();
        ApplyParamsFromEnv();
        // **K3b 配方日志**（docs/11 硬纪律 5：开着的实验通路每会话必须打印醒目证据）
        if (_synthKernel.Enabled && _legatoEnabled) {
            double floorMs = _legatoTrans.Config.WindowFloorMs;
            string floorTag = _legatoWindowFloorMs == DefaultWindowFloorMs ? "缺省" : "env 覆盖";
            string relTag = _legatoLongReleaseMs == DefaultLongReleaseMs ? "缺省"
                : _legatoLongReleaseMs <= 0 ? "关闭" : "env 覆盖";
            Console.Error.WriteLine($"[engine] 实时连音=开（K3b：相邻音符特征域 morph）｜**参数已定案（所有者 T12-160 终裁）**" +
                                    $"｜morph 窗 = max(oto overlap, {floorMs:F0} ms = {floorMs / _config.FrameMs:F0} 帧)（{floorTag}" +
                                    $"{(_legatoOverlapOverrideMs > 0 ? $"，窗覆盖 {_legatoOverlapOverrideMs:F0} ms" : "")}）" +
                                    $"｜prev-tail 长释出 = {_legatoLongReleaseMs:F0} ms 凸形（{relTag}，仅接续场景）" +
                                    $"｜资格=同路径顺序 ±{_legatoMaxSemitones} 半音、prev 在发声/释前、尾帧可取" +
                                    $"｜退化=断奏（偷声/panic/locate/keyswitch/CC123）" +
                                    $"｜env 覆盖 OULIVE_MOV_WINDOW_MS / OULIVE_LONG_RELEASE_MS（=0 关）｜关闭键 OULIVE_LEGATO=0");
        } else if (_synthKernel.Enabled) {
            Console.Error.WriteLine("[engine] 实时连音=关（OULIVE_LEGATO=0）⇒ 与 K3/K4 的 new 态逐位相同");
        }
        // **K4a 配方日志**（docs/11 硬纪律 5：开着的通路每会话必须打印醒目证据）
        // 四参数在 new 态由特征域 Shaper 逐帧作用于 PFrame（Push 前）；缺省中性 ⇒ 数学恒等（N1）。
        if (_synthKernel.Enabled) {
            bool neutral = Live.Tension == 0.5 && Live.Breathiness == 0.5 && Live.Voicing == 1.0 && Live.Gender == 0.5;
            Console.Error.WriteLine($"[engine] 四参数映射=开（K4a 特征域 Shaper：tension/breathiness/voicing/gender → PFrame，Push 前逐帧读）" +
                                    $"｜当前 tension={Live.Tension:F3} breathiness={Live.Breathiness:F3} voicing={Live.Voicing:F3} gender={Live.Gender:F3}" +
                                    $"｜{(neutral ? "**中性（0.5/0.5/1.0/0.5）⇒ 数学恒等，缺省声音与 K4 已交付逐位相同**" : "非中性 ⇒ 生效")}" +
                                    $"｜三源=界面旋钮 / CC(1·11·2·4) / OULIVE_PARAMS（缺省不重置）");
        }
        _token = Guid.NewGuid().ToString("N");
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _renderThread = new Thread(RenderLoop) { IsBackground = true, Name = "ou-live-render", Priority = ThreadPriority.Highest };
        _originalError = Console.Error;
        _asyncLogThread = new Thread(AsyncLogLoop) { IsBackground = true, Name = "ou-live-log" };
        _asyncLogThread.Start();
        // **K6 S6 (vi)**：从此引擎内所有 Console.Error.WriteLine 走异步队列（渲染线程零 stderr I/O）。
        Console.SetError(new QueueErrorWriter(this));
        _renderThread.Start();
        _commitThread = new Thread(CommitLoop) { IsBackground = true, Name = "ou-live-commit", Priority = ThreadPriority.Highest };
        _commitThread.Start();
        // M1 惰性预分析：分析未命中的按键由它补成 voice，渲染线程不阻塞
        _prepareThread = new Thread(NotePrepareLoop) { IsBackground = true, Name = "ou-live-prepare" };
        _prepareThread.Start();
        _heartbeatThread = new Thread(HeartbeatLoop) { IsBackground = true, Name = "ou-live-heartbeat" };
        _heartbeatThread.Start();

        if (_voicebankDir != null) {
            new Thread(() => {
                try {
                    LoadVoicebank(_voicebankDir);
                } catch (Exception e) {
                    Console.Error.WriteLine($"[engine] 音源加载失败: {e.Message}");
                }
            }) { IsBackground = true, Name = "ou-live-prewarm" }.Start();
        }
        _ = Task.Run(ControlLoop);
    }

    public void LoadVoicebank(string dir) {
        var vb = Voicebank.Load(dir);
        // M0-7：分析结果落盘，二次启动直接读盘（分析是 13–15× 实时，读盘是内存带宽级）
        _cache.DiskCacheDirectory ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenUtauLive", "analysis");
        _voicebank = vb;
        // 预热渲染路径必须**在开放演奏之前**做完：它要在渲染线程上跑 6 个音符（真实音源下约 1 秒），
        // 若与真实音符并发会直接抢掉首块渲染，实测首音被拖到 217 ms。此时还没有音符，不会互相干扰。
        WarmUpRenderPath();
        // **预测预分析（M1-6）改成后台做**（V40，真机证据）：
        // 它原来是**同步**的（预算 2000 ms），于是引擎在它跑完前不会提交任何音频
        // ⇒ 插件侧出现一波约 **1157 块（≈1.5 s）** 的欠载；而 **FL 每个会话会重启引擎约 10 次**
        //（activate/deactivate）⇒ 每次激活都静音 1.5–2 s，用户听到的就是"只要演奏就周期性静音/发声"。
        // 现在：立刻置 `_ready`、让提交先跑起来，预测分析排到后台预热线程的**最前面**
        //（它的价值是"让最可能被按到的样本先就绪"，早几百毫秒没有 1.5 s 静音那么重要）。
        var priority = System.Diagnostics.Stopwatch.StartNew();
        // **就绪与所有预热解耦**：后台线程先做预测、再做全量，都不挡"可以演奏"。
        _ready = true;
        Console.Error.WriteLine($"[engine] 音源 {vb.Name}: {vb.Entries.Count} 条 oto, " +
                                $"{vb.DistinctWavFiles.Count()} 个 wav, 编码 {vb.TextEncoding}, " +
                                $"prefix.map {vb.PitchMap.Count} 条 —— 已就绪（预测/全量预热均在后台）");

        var prewarm = new System.Diagnostics.Stopwatch();
        prewarm.Start();
        var files = vb.DistinctWavFiles.ToArray();
        // 测试开关：OULIVE_NO_PREWARM=1 时不跑后台全量预热，
        // 于是任何按键都必然"分析未命中"，用来确定性地走到惰性准备那条路径。
        bool skipPrewarm = Environment.GetEnvironmentVariable("OULIVE_NO_PREWARM") == "1";
        if (skipPrewarm) {
            Console.Error.WriteLine("[engine] 后台预热已禁用（OULIVE_NO_PREWARM=1）——按键将走惰性准备路径");
        }
        // **全量预热必须放在独立线程上**：早先它就在本方法里同步跑，于是控制面的
        // `loadVoicebank` 要等整个预热结束才回响应——真实音源冷缓存实测 **381 秒**，
        // 客户端看起来就是"卡死"（M1-2 联调时真实踩到）。
        new Thread(() => {
            // 先做预测（最可能被按到的先就绪），再做全量
            var priorityTimer = System.Diagnostics.Stopwatch.StartNew();
            int predicted = PredictivePrewarm();
            priorityTimer.Stop();
            Console.Error.WriteLine($"[engine] 后台预测预热完成 {predicted} 个文件 " +
                                    $"{priorityTimer.ElapsedMilliseconds} ms（不挡演奏）");
            BackgroundPrewarm(files, skipPrewarm, prewarm);
        }) {
            IsBackground = true, Name = "ou-live-prewarm-full",
        }.Start();
    }

    /// <summary>
    /// 预测预分析（M1-6）：按"歌词表 × 可能用到的音高"预测马上会被按到的样本并提前分析。
    ///
    /// 排序依据（越靠前越可能马上被用到）：
    /// ①歌词表靠前的音素（歌者通常从第一个音节开始用）；②音高按"离中央 C 上方的 69（A4）越近越靠前"。
    /// 同一个文件被不同 (歌词, 音高) 命中只分析一次——多音高音源里大量 (歌词,音高) 会落到同一个 wav。
    ///
    /// 预算（都可调，避免"预测"变成"启动卡住"）：`OULIVE_PRIORITY_LIMIT`（文件数，默认 48）、
    /// `OULIVE_PRIORITY_BUDGET_MS`（毫秒，默认 2000）。超预算就停下，剩下的交给惰性分析。
    /// </summary>
    /// <summary>设置初始歌词表（必须在 Start() 之前调用，预测预分析会用它）。</summary>
    public void SetInitialLyrics(IEnumerable<string> lyrics) {
        var list = lyrics.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        if (list.Length == 0) return;
        lock (_lyricLock) {
            _lyrics = list;
            _lyricIndex = 0;
        }
    }

    /// <summary>
    /// **K5 B2**：`[bind]` 注册表激活。本批生效字段：`cc` / `cc-mode` / `cc-base`；
    /// `select-mode` 缺省 **hold**（= V97 现状：CC 持值 = 持续选择；瞬时 `once` 本批不做 —— R9 + 派发"瞬时值模式取消"）。
    ///
    /// **优先级（兼容既有部署，R2/D116）**：`OULIVE_CC_LYRIC` **显式**值 &gt; `[bind] cc` &gt; **20**（缺省）。
    /// 即：无 `[bind]` ⇒ 一切照旧（20 = legacy）；有 `[bind] cc=71` 且 env 未设 ⇒ 生效 71；
    /// 一旦 env 显式设定（如 20）⇒ `[bind] cc` **不夺权**（与 legacy 的 env 优先级一致）。
    ///
    /// 返回**启动日志描述**（无相关字段时为空串）。解析只在此处做，之后渲染线程只读。
    /// </summary>
    public string ApplyBindRegistry(IReadOnlyDictionary<string, string> bind) {
        if (bind.Count == 0) return string.Empty;
        var notes = new List<string>();

        // ---- cc（env 优先；空值 = 关闭 CC 选择，§3-F2）
        if (bind.TryGetValue("cc", out string? ccRaw)) {
            string ccTrim = ccRaw.Trim();
            if (_ccLyricEnv >= 0) {
                notes.Add($"cc={ccTrim} 被环境变量 OULIVE_CC_LYRIC={_ccLyricEnv} 覆盖（env 优先 ⇒ 兼容 legacy）");
            } else if (ccTrim.Length == 0) {
                _ccLyric = -1;
                notes.Add("cc=（空）⇒ 关闭 CC 选择");
            } else if (int.TryParse(ccTrim, out int cc) && cc is >= 0 and <= 127) {
                _ccLyric = cc;
                notes.Add($"cc={cc}");
            } else {
                notes.Add($"cc=`{ccTrim}` 非法（须 0–127 或空）⇒ 忽略，沿用 {_ccLyric}");
            }
        }

        // ---- cc-mode（linear / direct；block 未定义区间字段 ⇒ 不猜）
        if (bind.TryGetValue("cc-mode", out string? modeRaw)) {
            string mode = modeRaw.Trim().ToLowerInvariant();
            if (mode is "linear" or "direct") {
                _ccMode = mode;
                notes.Add($"cc-mode={mode}");
            } else if (mode.Length == 0) {
                notes.Add("cc-mode=（空）⇒ 按缺省 linear");
            } else {
                notes.Add($"cc-mode=`{modeRaw.Trim()}` 本批未实现（只认 linear/direct）⇒ 按 linear");
            }
        }

        // ---- cc-base（仅 direct 有意义；仍解析以便日志自明）
        if (bind.TryGetValue("cc-base", out string? baseRaw)) {
            if (int.TryParse(baseRaw.Trim(), out int b)) {
                _ccBase = b;
                notes.Add($"cc-base={b}");
            } else {
                notes.Add($"cc-base=`{baseRaw.Trim()}` 非法（须整数）⇒ 忽略");
            }
        }

        // ---- K6 S6 / D-S5-1：word-mode（sequence 缺省 / select 粘滞）
        // 注意：字段可能不存在（旧表）⇒ 默认 sequence；旧输入的音符内容与时序不变，
        // 仅“选择源的生命周期”按 owner §30 裁定改为 once（D-S5-2）。
        _wordModeConfigured = bind.ContainsKey("word-mode");
        if (bind.TryGetValue("word-mode", out string? wmRaw)) {
            string wm = wmRaw.Trim().ToLowerInvariant();
            if (wm == "sequence" || wm.Length == 0) {
                _wordMode = 0;
                notes.Add("word-mode=sequence（顺位逐字消耗；选择源生效一次）");
            } else if (wm == "select") {
                _wordMode = 1;
                notes.Add("word-mode=select（粘滞：最后一次选择决定每音）");
            } else {
                _wordMode = 0;
                _wordModeConfigured = true;   // 显式写了非法值也打取词诊断，便于定位
                notes.Add($"word-mode=`{wmRaw.Trim()}` 未实现（只认 sequence/select）⇒ 按 sequence");
            }
        }

        // ---- select-mode（R9 缺省 hold；K6 S6 起 once 已实现，仅在 select 模式下生效）
        if (bind.TryGetValue("select-mode", out string? selRaw)) {
            string sel = selRaw.Trim().ToLowerInvariant();
            if (sel == "hold" || sel.Length == 0) {
                _selectOnce = false;
                notes.Add(_wordMode == 1
                    ? "select-mode=hold（缺省 = 现状：CC 持值持续选择）"
                    : "select-mode=hold（word-mode=sequence 下忽略：选择源总是生效一次）");
            } else if (sel == "once") {
                _selectOnce = true;
                notes.Add(_wordMode == 1
                    ? "select-mode=once（选择只对下一个音符生效，消费后回到顺位）"
                    : "select-mode=once（word-mode=sequence 下忽略：选择源本来就是一次）");
            } else {
                _selectOnce = false;
                notes.Add($"select-mode=`{selRaw.Trim()}` 未实现（只认 hold/once）⇒ 按 hold");
            }
        } else {
            _selectOnce = false;
        }

        Console.Error.WriteLine($"[engine] 词模式 word-mode={(_wordMode == 1 ? "select" : "sequence")}" +
            (_wordMode == 1
                ? (_selectOnce ? "（粘滞+once：选择只对下一个音符生效）" : "（粘滞 hold：最后一次选中决定每音）")
                : "（缺省：顺位逐字消耗；选择源生效一次）") +
            (_wordModeConfigured ? "" : "｜未写 word-mode ⇒ 按缺省 sequence"));

        // ---- K5 B3：note（NoteNumber 区间；缺省关 = 失效安全，R4）
        //
        // 与 keyswitch 的关系：**keyswitch 优先**（PickEntry 里 note 分支在 keyswitch 分支之后）。
        // 两者区间**重叠** ⇒ 冲突校验打一行明确警告，但**不阻止系统运行**（重叠键只复位、不选音素）。
        bool noteSeen = false;
        if (bind.TryGetValue("note", out string? noteRaw)) {
            noteSeen = true;
            string nv = noteRaw.Trim();
            if (nv.Length == 0) {
                _bindNoteLo = _bindNoteHi = -1;
                notes.Add("note=（空）⇒ 关闭 Note 选择");
            } else if (TryParseMidiRange(nv, out int nlo, out int nhi)) {
                _bindNoteLo = nlo; _bindNoteHi = nhi;
                notes.Add($"note={nlo}-{nhi}");
            } else {
                notes.Add($"note=`{nv}` 非法（须 `lo-hi` / `lo..hi` / 单值，0–127）⇒ 忽略，保持关闭");
            }
        }

        // ---- note-mode（region 缺省 = 派发 §7 表第三行"区间映射"；index = §3-F2 样例口径）
        if (bind.TryGetValue("note-mode", out string? nmRaw)) {
            noteSeen = true;
            string nm = nmRaw.Trim().ToLowerInvariant();
            if (nm is "region" or "index") {
                _noteMode = nm;
                notes.Add($"note-mode={nm}");
            } else if (nm.Length == 0) {
                notes.Add("note-mode=（空）⇒ 按缺省 region");
            } else {
                notes.Add($"note-mode=`{nmRaw.Trim()}` 非法（只认 region/index）⇒ 按 region");
            }
        }

        // ---- note-sound（R3 缺省 1 = select-and-sing；0 = 静默选择）
        if (bind.TryGetValue("note-sound", out string? nsRaw)) {
            noteSeen = true;
            string ns = nsRaw.Trim();
            if (ns == "1") {
                _noteSound = true;
                notes.Add("note-sound=1（select-and-sing：选择键也发声）");
            } else if (ns == "0") {
                _noteSound = false;
                notes.Add("note-sound=0（静默选择：选择键不发声 = keyswitch 语义）");
            } else {
                notes.Add($"note-sound=`{ns}` 非法（须 0/1）⇒ 按缺省 1");
            }
        }

        // ---- note-target（仅 region；目标下标区间；空/缺省 = 全表）
        if (bind.TryGetValue("note-target", out string? ntRaw)) {
            noteSeen = true;
            string nt = ntRaw.Trim();
            if (nt.Length == 0) {
                _noteTargetLo = _noteTargetHi = -1;
                notes.Add("note-target=（空）⇒ 全表");
            } else if (TryParseMidiRange(nt, out int t0, out int t1)) {
                _noteTargetLo = t0; _noteTargetHi = t1;
                notes.Add($"note-target={t0}-{t1}");
            } else {
                notes.Add($"note-target=`{nt}` 非法（须 `t0-t1` / `t0..t1` / 单值）⇒ 全表");
            }
        }

        string active = _ccLyric < 0 ? "（关闭）" : _ccLyric.ToString();
        string noteSummary = noteSeen
            ? (_bindNoteLo >= 0
                ? $"｜note=[{_bindNoteLo},{_bindNoteHi}]（{_noteMode}" +
                  (_noteSound ? "" : "，静默 note-sound=0") + "）"
                : "｜note=（关闭）")
            : string.Empty;
        // keyswitch 此刻多半尚未经 setLyrics 下发 ⇒ 延后到 setLyrics 里再做区间重叠校验（避免误报）。
        CheckNoteKeySwitchOverlap();
        return $"歌词选择 CC={active}｜cc-mode={_ccMode}｜cc-base={_ccBase}{noteSummary}" +
               (notes.Count > 0 ? "｜" + string.Join("；", notes) : "");
    }

    /// <summary>
    /// **K5 B3**：解析 MIDI 区间/单值（`lo-hi`、`lo..hi`、单值 `k` ⇒ [k,k]）。越界或倒置 ⇒ false。
    /// </summary>
    static bool TryParseMidiRange(string s, out int lo, out int hi) {
        lo = hi = -1;
        string t = s.Trim();
        int sep = t.IndexOf("..", StringComparison.Ordinal);
        string a, b;
        if (sep >= 0) { a = t[..sep]; b = t[(sep + 2)..]; }
        else {
            int dash = t.IndexOf('-');
            if (dash <= 0) { a = t; b = t; }        // 单值（或负数 = 非法）
            else { a = t[..dash]; b = t[(dash + 1)..]; }
        }
        if (!int.TryParse(a.Trim(), out lo) || !int.TryParse(b.Trim(), out hi)) { lo = hi = -1; return false; }
        if (lo is < 0 or > 127 || hi is < 0 or > 127 || lo > hi) { lo = hi = -1; return false; }
        return true;
    }

    /// <summary>
    /// **K5 B3**：`[bind] note` 区间与 keyswitch 区间的**冲突校验**（重叠 ⇒ 警告；不重叠 ⇒ 一行确认）。
    ///
    /// 语义（派发 §7 表第三行 / §3-F2-7）：两者**重叠**时 **keyswitch 优先** —— 重叠键只复位、不选音素，
    /// note 源在重叠区静默失效；**只在日志里明确警告一行，不阻止系统运行**。两面都已知才判定（否则静默延后）。
    /// </summary>
    void CheckNoteKeySwitchOverlap() {
        int nlo = Volatile.Read(ref _bindNoteLo), nhi = Volatile.Read(ref _bindNoteHi);
        int klo = Volatile.Read(ref _keySwitchLow), khi = Volatile.Read(ref _keySwitchHigh);
        if (nlo < 0 || nhi < 0) return;       // note 源未开 ⇒ 无冲突可言
        if (klo < 0 || khi < 0) return;       // keyswitch 未设 ⇒ 延后（setLyrics 时再判）
        int olo = Math.Max(nlo, klo), ohi = Math.Min(nhi, khi);
        if (olo <= ohi) {
            Console.Error.WriteLine($"[engine] 冲突校验：[bind] note=[{nlo},{nhi}] 与 keyswitch=[{klo},{khi}] " +
                                    $"**重叠** [{olo},{ohi}] ⇒ **keyswitch 优先**" +
                                    "（重叠键只复位、不选音素；note 源在此区静默失效；系统照常运行）");
        } else {
            Console.Error.WriteLine($"[engine] 冲突校验：[bind] note=[{nlo},{nhi}] 与 keyswitch=[{klo},{khi}] **无重叠** ✓");
        }
    }

    int PredictivePrewarm() {
        if (_voicebank == null) return 0;
        // **V87：默认不再限制文件数** ✓ —— 真机现象："第一次演奏严重卡顿，重弹几遍就顺了" ✗。
        // 根因：预测预热默认只做 **48 个文件 / 2 秒** ✗，而用户的歌词表有 **29 个音素** × 49 个音高
        // ⇒ 只覆盖了不到 2 个音素 ⇒ 其余组合第一次弹都要**现场分析（150–390 ms）** ✗✓。
        // 现在：默认 `-1` = **不限文件数**，只在**时间预算**（默认 5 分钟）内做完；
        // 这些都是后台 BelowNormal 线程 + 一次性成本（之后由磁盘缓存命中 ✓）。
        int maxFiles = ParseEnv("OULIVE_PRIORITY_LIMIT", -1);
        int budgetMs = ParseEnv("OULIVE_PRIORITY_BUDGET_MS", 300000);
        if (maxFiles == 0) {
            Console.Error.WriteLine("[engine] 预测预热已禁用（OULIVE_PRIORITY_LIMIT=0）");
            return 0;
        }
        string[] lyrics;
        lock (_lyricLock) lyrics = _lyrics.Length > 0 ? _lyrics.ToArray() : new[] { "a" };

        // 音高：48..96，按到 69 的距离排序（键盘中段最常用）
        var tones = Enumerable.Range(48, 49).OrderBy(t => Math.Abs(t - 69)).ToArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int analyzed = 0, hits = 0, lookups = 0;
        long lastProgressMs = 0;
        foreach (string lyric in lyrics) {
            foreach (int tone in tones) {
                lookups++;
                if ((maxFiles > 0 && analyzed >= maxFiles) || watch.ElapsedMilliseconds > budgetMs) {
                    Console.Error.WriteLine($"[engine] 预测预热到上限" +
                                            $"（新分析 {analyzed} 个 / {watch.ElapsedMilliseconds} ms，" +
                                            $"文件上限 {maxFiles}、时间预算 {budgetMs} ms）");
                    goto done;
                }
                // **V87：进度可见**（每 10 秒或每 50 个文件一行 ✓）—— 使用者能知道"还要多久变热" ✓
                if (watch.ElapsedMilliseconds - lastProgressMs > 10000 && analyzed > 0) {
                    lastProgressMs = watch.ElapsedMilliseconds;
                    Console.Error.WriteLine($"[engine] 预热进行中：已分析 {analyzed} 个文件、" +
                                            $"已用 {watch.ElapsedMilliseconds / 1000.0:F0} s" +
                                            $"（歌词 {lyrics.Length} 个 × 音高 {tones.Length} 个）");
                }
                var entry = _voicebank.Lookup(lyric, tone);
                if (entry == null) continue;
                string path = _voicebank.WavPathOf(entry);
                if (!seen.Add(path)) continue;
                if (_cache.TryPeek(path, _config, out _)) {
                    hits++;
                    continue;
                }
                try {
                    _cache.Get(path, _config);
                    analyzed++;
                } catch {
                    // 单个文件失败不影响就绪
                }
            }
        }
    done:
        Console.Error.WriteLine($"[engine] 预测预热：歌词 {lyrics.Length} 个 × 音高 {tones.Length} 个 " +
                                $"（{lookups} 次查表）→ 新分析 {analyzed} 个文件、已命中 {hits} 个，" +
                                $"耗时 {watch.ElapsedMilliseconds} ms");
        return analyzed;
    }

    /// <summary>当前正在发声的音符数（预热据此让路）。</summary>
    int ActiveVoiceCount() {
        lock (_voicesLock) return _voices.Count;
    }

    /// <summary>**V96**：弯音日志限流（每秒最多一条 ✓）。</summary>
    long _lastBendLogTicks;
    long _lastLyricLogTicks;

    // ---- K6 S6 (vi)：渲染线程异步日志（F-S5-3）
    /// <summary>
    /// 渲染线程上的选择日志只入队，由 `ou-live-log` 后台线程写 stderr。
    /// 这样 CC 首击不再在渲染 pass 里阻塞（S5 T-q 实测可把落点推后一个宿主块 = 512 样本）。
    /// 有界队列（满则丢弃）保证**永不反压渲染线程**；日志本身只是诊断，丢失优于扰动音路。
    /// </summary>
    readonly BlockingCollection<string> _asyncLog = new(new ConcurrentQueue<string>(), 512);
    Thread? _asyncLogThread;
    TextWriter? _originalError;

    void EnqueueLog(string line) {
        try {
            if (!_asyncLog.IsAddingCompleted) _asyncLog.TryAdd(line);   // 满/已完成 ⇒ false（丢一行诊断），绝不阻塞
        } catch (InvalidOperationException) { }
    }

    void AsyncLogLoop() {
        TextWriter sink = _originalError ?? Console.Error;
        foreach (string line in _asyncLog.GetConsumingEnumerable()) {
            try { sink.WriteLine(line); } catch { /* 进程退出/管道关闭 */ }
        }
    }

    /// <summary>进程级异步 stderr：引擎内所有 `Console.Error.WriteLine`（含渲染线程的 legato/trace/诊断）
    /// 都只入队；`ou-live-log` 线程独占真正的 stderr I/O。⇒ 渲染 pass 不再被日志阻塞（F-S5-3/(vi)）。</summary>
    sealed class QueueErrorWriter(EngineHost host) : TextWriter {
        public override Encoding Encoding => Encoding.UTF8;
        public override void WriteLine(string? value) => host.EnqueueLog(value ?? string.Empty);
        public override void WriteLine() => host.EnqueueLog(string.Empty);
        public override void Write(string? value) { if (value != null) host.EnqueueLog(value); }
        public override void Write(char value) => host.EnqueueLog(value.ToString());
        public override void Flush() {
            // 仅异常路径（Crash）会显式 Flush：等后台线程把已入队行写完，最多 500 ms。
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (host._asyncLog.Count > 0 && sw.ElapsedMilliseconds < 500) Thread.Sleep(1);
        }
    }

    /// <summary>**V97**：歌词选择日志限流（每秒最多一条 ✓）。</summary>
    bool _lyricLogDue() {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (now - _lastLyricLogTicks < System.Diagnostics.Stopwatch.Frequency) return false;
        _lastLyricLogTicks = now;
        return true;
    }
    bool _bendLogDue() {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (now - _lastBendLogTicks < System.Diagnostics.Stopwatch.Frequency) return false;
        _lastBendLogTicks = now;
        return true;
    }

    static int ParseEnv(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out int v) ? v : fallback;

    /// <summary>读 double 型环境变量；缺省/非法/非正 ⇒ 0（K3b 的 `OULIVE_LEGATO_MS`：0 = 用 oto overlap）。</summary>
    static double ParseEnvDouble0(string name) {
        string? raw = Environment.GetEnvironmentVariable(name);
        return raw != null && double.TryParse(raw, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double v) && v > 0 ? v : 0.0;
    }

    /// <summary>**K3b-3**：读 ms 型环境变量（主名 → 短别名；`OULIVE_LEGATO_MOV_WINDOW_MS` ←→ `OULIVE_MOV_WINDOW_MS`）。
    /// 容错：合法值 ≥ 0（**显式 0 = 关闭该档**）；未设/非法 ⇒ <paramref name="fallback"/>（引擎缺省定案值）。
    /// env 覆盖优先于缺省（任务书 §1：`OULIVE_MOV_WINDOW_MS`/`OULIVE_LONG_RELEASE_MS` 手动值优先）。</summary>
    static double ParseEnvMs(string primary, string alias, double fallback) {
        if (TryEnvMs(primary, out double v)) return v;
        if (TryEnvMs(alias, out v)) return v;
        return fallback;
    }

    static bool TryEnvMs(string name, out double value) {
        string? raw = Environment.GetEnvironmentVariable(name);
        if (raw != null && double.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double v) && v >= 0) {
            value = v;
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>**V91**：读 double 型环境变量（容错 + 必须为正 ✓）。用于循环质量阈值。</summary>
    static double ParseEnvDouble(string name, double fallback) {
        string? raw = Environment.GetEnvironmentVariable(name);
        if (raw != null && double.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double v) && v > 0) {
            return v;
        }
        return fallback;
    }

    /// <summary>
    /// 后台全量预热：把音源里所有 wav 都分析并写入落盘缓存。
    ///
    /// **它必须给实时路径让路**（真机卡顿的直接来源）：预热会连续读几百个 wav 并写落盘缓存，
    /// 把 CPU 与磁盘都吃满，而引擎的提交前瞻只有十几毫秒 ⇒ 前瞻被吃穿 ⇒ 播放听起来一顿一顿的。
    /// 所以：①线程降到 BelowNormal；②有按键等着分析时让路；③**有音符在响时让路**；④每个文件后小睡一下。
    /// </summary>
    void BackgroundPrewarm(string[] files, bool skipPrewarm, System.Diagnostics.Stopwatch prewarm) {
        try {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
        } catch {
            // 优先级设置失败不影响功能
        }
        int done = 0;
        foreach (var file in skipPrewarm ? Array.Empty<string>() : files) {
            if (_cts.IsCancellationRequested) break;
            // 有按键在等分析时先让路：否则它要排在几百个文件后面（真实音源一个文件 ~150 ms）
            while (Volatile.Read(ref _preparePending) > 0 && !_cts.IsCancellationRequested) {
                Thread.Sleep(2);
            }
            // **有音符正在发声就让路**：这是"播放时不卡顿"最重要的一条。
            while (!_cts.IsCancellationRequested && ActiveVoiceCount() > 0) {
                Thread.Sleep(4);
            }
            if (_cache.TryPeek(file, _config, out _)) {
                done++;
                continue;
            }
            try {
                _cache.Get(file, _config);
            } catch (Exception e) {
                _cache.NotePrewarmFailure($"{file}: {e.Message}");
            }
            done++;
            Thread.Sleep(1);   // 别把磁盘和 CPU 一次性吃满
            if (done % 64 == 0) {
                Console.Error.WriteLine($"[engine] 预热进度 {done}/{files.Length}（{prewarm.Elapsed.TotalSeconds:F0}s，" +
                                        $"内存 {_cache.Bytes / 1024 / 1024} MB，读盘 {_cache.DiskHits}）");
            }
        }
        prewarm.Stop();
        _prewarmMs = prewarm.ElapsedMilliseconds;
        Console.Error.WriteLine($"[engine] 预热完成 {_prewarmMs} ms（{files.Length} 个文件，" +
                                $"分析 {_cache.AnalysisCount} 次，读盘命中 {_cache.DiskHits}，写盘 {_cache.DiskWrites}，" +
                                $"内存 {_cache.Bytes / 1024 / 1024} MB）");
        if (_cache.PrewarmFailures.Count > 0) {
            Console.Error.WriteLine($"[engine] **预热失败 {_cache.PrewarmFailures.Count} 个文件**（这些音素会没有声音）：");
            foreach (var f in _cache.PrewarmFailures.Take(5)) Console.Error.WriteLine($"           {f}");
        }
    }

    /// <summary>
    /// 加载音源后先把渲染路径走一遍：JIT、暂存池、提交缓冲都在这里捂热。
    /// **必须走引擎真实使用的那条路径**（带 scratch 的 RenderChunkInto + StreamingNoteRenderer.RenderNext）：
    /// 早先只预热了 ArrayPool 分支，真实分支要等第一个音符才被 JIT（tier-0），
    /// 单个 pass 要 17.6 ms，直接把提交余量吃穿（实测 chunk=6 在 21.3 ms 处欠载）。
    /// </summary>
    void WarmUpRenderPath() {
        try {
            var entry = PickEntry(69);
            if (entry == null || _voicebank == null) return;
            var analyzed = _cache.Get(_voicebank.WavPathOf(entry), _config);
            double end = entry.CutoffMs > 0 ? -entry.CutoffMs : -entry.CutoffMs + entry.OffsetMs;
            var staging = RentStaging();
            for (int pass = 0; pass < 6; pass++) {
                var renderer = new NoteRenderer(analyzed, _config, new NoteSpec {
                    Tone = 69, LengthMs = 400, OffsetMs = entry.OffsetMs, EndMs = end, Gain = 0.5,
                });
                using var stream = _synthKernel.CreateStream(renderer);
                int chunk = pass % 2 == 0 ? _firstChunkFrames : _steadyChunkFrames;
                while (!stream.IsRendered) {
                    stream.RenderNext(chunk, (pos, span) => staging.Set(pos, span), null);
                }
                stream.Flush((pos, span) => staging.Set(pos, span));
            }
            ReturnStaging(staging);
            Console.Error.WriteLine($"[engine] 渲染路径预热完成（scratch 容量 {_renderScratch.Capacity} 帧）");
        } catch (Exception e) {
            Console.Error.WriteLine($"[engine] 渲染路径预热失败（不影响运行）：{e.Message}");
        }
    }

    /// <summary>
    /// **V73：卡住的 voice 告警**。每秒最多查一次；若有 voice 已经响了超过 3 秒却一直没有收到
    /// note_off，就点名打日志（连同"起音/停音"的账）。
    ///
    /// 为什么需要它：用户报告"松开不停、再按同一个音高有概率停止"，而日志里**没有任何证据**
    /// 能区分"宿主没发 note_off"与"引擎没处理"⇒ 只能靠猜 ✗。有了这条，下一次日志就能定案。
    /// </summary>
    void LogStuckVoices() {
        long now = Environment.TickCount64;
        if (now - _lastStuckCheckMs < 1000) return;
        _lastStuckCheckMs = now;
        int stuck = 0;
        int overCap = 0;
        long oldestSeconds = 0;
        int oldestTone = -1;
        long playhead = _shm.Playhead;
        lock (_voicesLock) {
            foreach (var v in _voices) {
                if (v.EndSample != null) continue;
                // **V78 修正（关键）**：不能用 `playhead - StartSample` ✗ —— `StartSample` 是
                // **提交前沿**（比播放头更靠前），那样算出来是**负数**，永远不会判为超时 ✓
                // （第一版就是这么错的：本地把上限压到 1 s 也怎么都不触发 ✗）。
                // 用 **voice 自己已经渲染出来的时长**才是"已经响了多久" ✓。
                long ago = v.LastSample - v.StartSample;
                if (ago < 0) ago = 0;
                if (ago > _config.SampleRate * 3) {
                    stuck++;
                    if (ago / _config.SampleRate > oldestSeconds) {
                        oldestSeconds = ago / _config.SampleRate;
                        oldestTone = v.Tone;
                    }
                }
                // **V78：上限判据必须与"告警判据"分开** —— 第一版让强制释放沿用了 3 s 的告警阈值
                // ⇒ 把上限设成 1/2 秒时永远不会被统计到 ✗（本地怎么测都不触发 ✓）。
                if (_maxHoldSeconds > 0 && ago > _config.SampleRate * (long)_maxHoldSeconds) overCap++;
            }
        }
        if (stuck > 0 && now - _lastStuckLogMs > 2000) {
            _lastStuckLogMs = now;
            Console.Error.WriteLine($"[engine] ⚠ **有 {stuck} 个 voice 一直没有收到 note_off**" +
                                    $"（最老 tone={oldestTone} 已响 {oldestSeconds} s）｜" +
                                    $"起音={Interlocked.Read(ref _notesStarted)} " +
                                    $"停音={Interlocked.Read(ref _noteOffsApplied)} " +
                                    $"暂存={Interlocked.Read(ref _pendingNoteOffCount)} " +
                                    $"起音前已松开={Interlocked.Read(ref _notesReleasedBeforeStart)}");
        }
        // **V78：兜底的时间上限** —— 前面的告警只能"看见"卡住的音，救不了它 ✗。
        // 由于"漏发 note_off"与"用户故意长按"在引擎侧**无法区分**，唯一可靠的做法是：
        // 超过 `_maxHoldSeconds`（默认 10 s，`OULIVE_MAX_HOLD_S` 可改）仍没有 note_off ⇒ **强制释放** ✓。
        // 取舍：故意长按超过该秒数会被切断（现场演唱的正常按住在几秒内）✗，
        // 而换来的是"漏事件导致的永久卡音"变成"最多卡 10 秒" ✓。
        if (overCap > 0) {
            int forced = 0;
            lock (_voicesLock) {
                foreach (var v in _voices) {
                    if (v.EndSample != null) continue;
                    // 与上面同一个口径：用**已渲染时长**（不是 playhead - StartSample ✗）
                    long rendered = v.LastSample - v.StartSample;
                    if (rendered <= _config.SampleRate * (long)_maxHoldSeconds) continue;
                    v.EndSample = v.LastSample;
                    v.StopSample = Math.Min(v.StopSample, v.LastSample + _releaseSamples / 4);
                    forced++;
                }
            }
            if (forced > 0) {
                Interlocked.Add(ref _forcedReleases, forced);
                Console.Error.WriteLine($"[engine] 强制释放 {forced} 个超时未停的发声" +
                                        $"（超过 {_maxHoldSeconds} s 没等到 note_off ⇒ 判定为漏事件）" +
                                        $"｜累计强制释放 {Interlocked.Read(ref _forcedReleases)} 次");
            }
        }
    }

    /// <summary>没有 note_off 多久就强制释放（秒）。`OULIVE_MAX_HOLD_S` 可改；0 = 关闭。</summary>
    readonly int _maxHoldSeconds = ReadMaxHoldSeconds();

    static int ReadMaxHoldSeconds() {
        string? raw = Environment.GetEnvironmentVariable("OULIVE_MAX_HOLD_S");
        if (raw != null && int.TryParse(raw, out int v)) return Math.Max(0, v);
        return 10;
    }

    long _forcedReleases;
    /// <summary>**V79**：同音高重触发导致旧发声被释放的次数。</summary>
    long _sameToneRetriggers;

    long _lastStuckCheckMs;
    long _lastStuckLogMs;
    /// <summary>**V84**：长 pass 日志的限流（真机曾一次会话打 18578 行 ✗，日志本身成了负担）。</summary>
    long _longPassLastLogTicks;

    // ---------------------------------------------------------------- 渲染循环

    void RenderLoop() {
        RaiseTimerResolution();
        while (!_cts.IsCancellationRequested) {
            try {
                long passTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                DrainEvents();
                // **V73：卡住的 voice 告警**（"松开不停"的真凶指示器）——
                // 若某 voice 已经响了很久却始终没有 note_off，就在这里点名：
                //   · 有这条 ⇒ 宿主没发 note_off（或插件丢了，看插件的"事件环溢出/停音"计数）；
                //   · 没这条而声音仍不停 ⇒ 是引擎侧的处理问题，需要另找。
                LogStuckVoices();
                // 顺序很重要：**先渲染、后提交**。
                // 早先是"先提交、后渲染"，于是刚渲染出来的音频要等下一个 pass 才可能被提交，
                // 提交前沿因此总落后一个 pass —— 实测消费者正好卡在这个窗口里欠载
                // （commit=570 而 final=1050，就差 6 个样本读不到）。
                if (NeedsRender()) RenderAhead();
                // **空闲自退（V43）**：插件 deactivate 后引擎被保留（供复用，避免每次激活重装音源
                // 带来的约 1 s 静音）。但若宿主既不 deactivate 也不 destroy（FL 扫描时会创建大量
                // 实例），保留就会变成泄漏（V29 曾因此把内存耗尽、FL 卡死）。
                // 所以：一段时间内播放头毫无推进 ⇒ 判定"已无人使用" ⇒ 自己退出。
                // `OULIVE_IDLE_EXIT_S=0` 可关闭（测试用），默认 60 s。
                {
                    long ph = _shm.Playhead;
                    if (ph != _idleLastPlayhead) {
                        _idleLastPlayhead = ph;
                        _idleLastChangeTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                    } else if (_idleExitSeconds > 0 && _idleLastChangeTicks != 0) {
                        double idleS = (System.Diagnostics.Stopwatch.GetTimestamp() - _idleLastChangeTicks)
                                       / (double)System.Diagnostics.Stopwatch.Frequency;
                        if (idleS > _idleExitSeconds) {
                            Console.Error.WriteLine($"[engine] 空闲 {idleS:F0} s 无人使用（播放头停在 {ph}）⇒ 自行退出");
                            break;
                        }
                    }
                }
                // **提交被钉住的量测（V41）**：真机欠载是"每弹一个新音就 0.3–0.6 s 一波"，
                // 而 `FinalFrontier()` 取各 voice 的最小值 ⇒ 新建的 voice 起点就在当前前沿，
                // **它渲染出第一块之前，整条提交都停住**。这里把"钉住多久 + 是谁钉的"直接打出来，
                // 不再靠推测（可能是首次 WORLD 合成、暂存区分配或 GC）。
                {
                    long final = FinalFrontier();
                    long playhead = _shm.Playhead;
                    long target = Math.Min(final, playhead + _commitAheadSamples);
                    bool pinned = target <= _commitFrontier;
                    // **只在真的有宿主在读的时候记录**：无宿主的独立运行里 playhead 恒为 0，
                    // "提交停在 playhead+前瞻"是正常行为，会产出误导性的日志（我踩过）。
                    bool hostReading = _shm.AudioReadHead > 0 || playhead > 0;
                    long now = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (pinned && hostReading) {
                        if (_pinStartTicks == 0) _pinStartTicks = now;
                        double pinnedMs = (now - _pinStartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        if (pinnedMs >= 100 && now - _pinLastLogTicks > System.Diagnostics.Stopwatch.Frequency / 2) {
                            _pinLastLogTicks = now;
                            Console.Error.WriteLine($"[engine] 提交被钉住 {pinnedMs:F0} ms（" +
                                                    $"final={final} commit={_commitFrontier} ph={playhead} " +
                                                    $"读头={_shm.AudioReadHead} 写入头={_shm.AudioWriteHead}）" +
                                                    DescribeVoices());
                        }
                    } else if (_pinStartTicks != 0) {
                        double pinnedMs = (now - _pinStartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        if (pinnedMs >= 100) {
                            Console.Error.WriteLine($"[engine] 提交钉住解除（共 {pinnedMs:F0} ms）" + DescribeVoices());
                        }
                        _pinStartTicks = 0;
                    }
                }
                if (_verbose) {
                    double passMs = (System.Diagnostics.Stopwatch.GetTimestamp() - passTicks) * 1000.0
                                    / System.Diagnostics.Stopwatch.Frequency;
                    // **V84：限流** —— 真机会话里这条日志打了 **18578 行** ✗（每 2 次 pass 一条），
                    // 而每条都要经管道传给插件进程再写文件 ⇒ 它本身成了负担与噪声 ✓。
                    // 每秒最多一条，仍足以判断"引擎是否被拖慢" ✓。
                    long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (passMs > 4 && nowTicks - _longPassLastLogTicks > System.Diagnostics.Stopwatch.Frequency) {
                        _longPassLastLogTicks = nowTicks;
                        Console.Error.WriteLine($"[engine] 长 pass {passMs:F1} ms（ph={_shm.Playhead} commit={_commitFrontier} final={FinalFrontier()}）");
                    }
                }
            } catch (Exception e) {
                Console.Error.WriteLine($"[engine] 渲染异常: {e}");
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// **提交线程**：只做提交，绝不做合成。
    ///
    /// 为什么必须分开：提交与渲染共用一条线程时，一次渲染 pass（实测 chunk=3 要 4.8–7.4 ms、
    /// chunk=6 要 8 ms）期间提交被完全饿住，于是提交前瞻必须大于一次 pass 才不欠载 ——
    /// 而这个前瞻直接等于首音延迟（11.9 ms 起）。分开之后提交前沿独立于渲染节奏推进，
    /// 前瞻可以压到几毫秒，首音延迟随之降到 10 ms 以内。
    /// </summary>
    void CommitLoop() {
        while (!_cts.IsCancellationRequested) {
            try {
                if (Stalled()) {
                    Thread.Sleep(2);
                    continue;
                }
                CommitAvailable();
                ReportRenderProgress();   // M1-2：离线区间推进时发 renderProgress / renderDone
                if (!CommitDue()) {
                    var spin = System.Diagnostics.Stopwatch.StartNew();
                    while (!_cts.IsCancellationRequested && spin.Elapsed.TotalMilliseconds < 0.5 && !CommitDue()) {
                        Thread.SpinWait(100);
                    }
                    if (!CommitDue()) Thread.Sleep(1);
                }
            } catch (Exception e) {
                Console.Error.WriteLine($"[engine] 提交异常: {e}");
                Thread.Sleep(20);
            }
        }
    }

    /// <summary>
    /// "所有活跃音符都已渲染到位"的位置 = 各 voice 暂存进度的最小值。
    ///
    /// 这里有 M0-12 最容易踩的坑：**不能用"引擎渲染到哪"当作前沿**。
    /// 新音符的落点通常在既有前沿之后，如果按"引擎已领先"就不再渲染，
    /// 新音符会卡在暂存里直到播放头追上来（实测首音被拖到 69 ms）。
    /// 用各 voice 的进度最小值来判定，新音符天然把前沿"拉回来"，立刻获得渲染。
    /// </summary>
    long FinalFrontier() {
        // **K6 S8 / γ**：新 voice 在 V85 首块渲染完成前还没进 `_voices`；这里把它的起点也计入最小值，
        // 否则提交线程看不到它、可能把首块还没写的那段提交成 0（S7 首块丢失段）。
        // 无 pending 时（常态）这一项 = MaxValue ⇒ 与改动前逐位等价；**K5b-2 空闲钉住（无 voice ⇒ MaxValue）语义不变**。
        long min;
        lock (_frontierGate) {
            min = long.MaxValue;
            foreach (long pending in _pendingVoiceStarts) if (pending < min) min = pending;
        }
        lock (_voicesLock) {
            foreach (var voice in _voices) {
                // **防御**：已渲染完、且音频已全部提交的音符不该再限制前沿。
                // 正常路径上 ReclaimFinishedVoices() 会移除它们；万一有残留，
                // 它们会把前沿永久钉死 —— V39 的真机死锁正是这个形状（commit/final 冻在同一个值）。
                if (voice.RenderFinished && voice.LastSample <= _commitFrontier) continue;
                // ⚠ **V84 的那条"`LastSample <= 提交前沿` 也跳过"已被撤销（V85）** ✗✗
                // 它有致命的**循环依赖**：若所有 voice 都被跳过 ⇒ `FinalFrontier()` 返回 `long.MaxValue`
                // ⇒ `NeedsRender()`（`final < ph + renderAhead`）永远为 false ⇒ **引擎再也不渲染**
                // ⇒ 永久无声 ✗✓（用户实测："这次怎么直接没声了"）。
                // 新音符的 `LastSample == StartSample == 提交前沿` 确实会**暂时**限制提交，
                // 正确的解法是**让它在建 voice 时当场渲染第一块**（见 CreateVoice 的 V85 预热），
                // 把 `LastSample` 推过去 —— 而不是把它从前沿里剔除 ✗。
                if (voice.LastSample < min) min = voice.LastSample;
            }
            return min;   // MaxValue = 没有任何"仍在贡献"的音符 ⇒ 不限制
        }
    }

    /// <summary>把提交前沿推进到 min(最终前沿, 播放头 + 提交前瞻)。</summary>
    /// <summary>把各 voice 的"已渲染到哪里 / 起点 / 是否已完成"打成一行，用于定位提交被钉住的原因。</summary>
    string DescribeVoices() {
        lock (_voicesLock) {
            if (_voices.Count == 0) return "（无 voice）";
            var sb = new System.Text.StringBuilder("  voices=");
            sb.Append(_voices.Count);
            foreach (var v in _voices) {
                sb.Append($" [start={v.StartSample} last={v.LastSample} 已渲染={v.LastSample - v.StartSample} 完成={v.RenderFinished}]");
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// 把时间线归零（V43）：清空音符、提交前沿与环上的三个头。
    /// 供"引擎在 deactivate 后仍然存活、下次 activate 复用它"这条路径使用
    /// （插件每次 activate 都会重新 `hello`，它的计数器也从 0 开始）。
    /// </summary>
    public void RewindTimeline() {
        lock (_voicesLock) {
            foreach (var v in _voices) ReturnStaging(v.Staging);
            _voices.Clear();
        }
        _commitFrontier = 0;
        _shm.CommitAudio(0);        // 写入头归零
        _shm.AudioReadHead = 0;     // 读头归零
        _shm.Playhead = 0;          // 播放头归零
    }

    void CommitAvailable() {
        // **先回收"已渲染完且已提交完"的音符**，再算目标——顺序至关重要。
        //
        // 真机死锁（V39，日志铁证）：音符唱完后 `RenderFinished = true` 但仍留在 `_voices` 里，
        // 而 `FinalFrontier()` 取**所有** voice 的 `LastSample` 最小值 ⇒ 被这个已唱完的音符永久钉住
        // ⇒ 提交前沿永远推不到 `>= LastSample` ⇒ 而回收代码只在 `CommitStep` 内部、
        // `remaining <= 0` 时根本走不到 ⇒ **提交前沿冻死、引擎从此只输出静音**（表现为周期性闸门）。
        // 所以回收必须放在这里、每次调用都做，且**不依赖是否发生了一次提交**。
        ReclaimFinishedVoices();
        // 注意：最后一步**必须允许短步**。曾经只按固定步长推进，
        // 于是目标落在"非整步"位置时永远差一点提交不完 → 音符无法回收 → 前沿冻结 → 全线欠载
        // （实测 block=256 时欠载 73 块，commit 卡在 24576 而目标 24768）。
        while (true) {
            long target = Math.Min(FinalFrontier(), _shm.Playhead + _commitAheadSamples);
            long remaining = target - _commitFrontier;
            if (remaining <= 0) break;
            CommitStep((int)Math.Min(_commitStep, remaining));
        }
    }

    /// <summary>回收"已渲染完、且其音频已全部提交"的音符（释放暂存区）。</summary>
    void ReclaimFinishedVoices() {
        lock (_voicesLock) {
            for (int i = _voices.Count - 1; i >= 0; i--) {
                var voice = _voices[i];
                if (!voice.RenderFinished || _commitFrontier < voice.LastSample) continue;
                ReturnStaging(voice.Staging);
                _voices.RemoveAt(i);
            }
        }
    }

    void CommitStep(int count) {
        long start = _commitFrontier;
        if (_commitMix.Length < count * 2) _commitMix = new float[count * 2];
        if (_voiceScratch.Length < count) _voiceScratch = new float[count];
        Array.Clear(_commitMix, 0, count * 2);

        Voice[] snapshot;
        int snapshotCount;
        lock (_voicesLock) {
            if (_commitSnapshot.Length < _voices.Count) _commitSnapshot = new Voice[Math.Max(8, _voices.Count * 2)];
            _voices.CopyTo(_commitSnapshot);
            snapshot = _commitSnapshot;
            snapshotCount = _voices.Count;
        }
        {
            for (int vi = 0; vi < snapshotCount; vi++) {
                var voice = snapshot[vi];
                if (voice.RenderFinished && _commitFrontier >= voice.LastSample) continue;
                long from = Math.Max(start, voice.StartSample);
                long to = Math.Min(start + count, voice.LastSample);
                if (to <= from) continue;
                int offset = (int)(from - start);
                int n = (int)(to - from);
                voice.Staging.Read(from, n, _voiceScratch.AsSpan(0, n));
                long sustainEnd = voice.EndSample ?? long.MaxValue;
                // **K3b-3**：只有接续源（prev）会被设为覆盖值/凸形；未覆盖（`=0`）与非凸形与 HEAD 逐位相同。
                long release = voice.ReleaseSamplesOverride > 0 ? voice.ReleaseSamplesOverride : _releaseSamples;
                for (int i = 0; i < n; i++) {
                    long pos = from + i;
                    double fade = 1.0;
                    if (sustainEnd != long.MaxValue && pos > sustainEnd) {
                        fade = 1.0 - (double)(pos - sustainEnd) / release;
                        if (fade <= 0) continue;
                        if (voice.ReleaseConvex) fade *= fade;   // K3b-3：凸形（(1−x)²）
                    }
                    float value = (float)(_voiceScratch[i] * fade);
                    int index = (offset + i) * 2;
                    _commitMix[index] += value;
                    _commitMix[index + 1] += value;
                }
            }
        }

        lock (_frontierGate) {
            // **K6 S8 / γ**：提交前沿不得已越过"首块还没写完"的新 voice 起点。
            // 这一步堵住 `CommitAvailable` 先算 target、pending 随后才登记的窄窗：
            // 混音已经按原 `count` 算好，这里只截断**写入/推进**的样本数 ⇒
            // 已提交样本逐位不变，只把原本会被 0 越过的那段改成"等待"。
            long pending = long.MaxValue;
            foreach (long pendingStart in _pendingVoiceStarts) if (pendingStart < pending) pending = pendingStart;
            if (pending < start + count) {
                long allowed = pending - start;
                if (allowed <= 0) return;          // 前沿已到钉住点 ⇒ 本次不提交（下一次 CommitAvailable 会因 target <= commit 退出）
                count = (int)allowed;
            }
            _shm.WriteAudio(start, _commitMix.AsSpan(0, count * 2));
            _shm.CommitAudio(start + count);
            _commitFrontier = start + count;
        }

        ReclaimFinishedVoices();   // 提交后立刻回收（与 CommitAvailable 里同一份逻辑）
    }

    bool NeedsRender() {
        long final = FinalFrontier();
        if (final >= _shm.Playhead + _renderAheadSamples) return false;
        // 暂存环的**边界**必须留够余量：渲染写入的末端不能碰到"最老的未提交样本"。
        // 早先写成 `> capacity - maxChunk`，于是允许的极值是 final + maxChunk = commit + capacity —
        // 而该位置取模后正好压在 commit 那一格上，会**覆盖尚未提交的样本**。
        // 实测表现：块长 3 时每 ~120 ms 丢掉 1–3 整帧（chunk=2 恰好不触界，所以看着正常）。
        if (final - _commitFrontier > _stagingCapacity - 2 * _maxChunkSamples) return false;
        return true;
    }

    /// <summary>一次渲染迭代：让**落后于目标**的每个音符推进一个 chunk（写进各自的暂存环）。</summary>
    void RenderAhead() {
        long target = _shm.Playhead + _renderAheadSamples;
        int chunk = _firstChunkPending ? _firstChunkFrames : _steadyChunkFrames;
        if (chunk <= CrossfadeFrames) chunk = CrossfadeFrames + 1;
        _firstChunkPending = false;

        // **不持锁渲染**：渲染一个 chunk 要 4–8 ms，持锁会让提交线程整整饿一个 pass
        // （实测：把提交拆成独立线程后，若渲染持锁，64 采样块下反而恶化到 35 块欠载）。
        Voice[] snapshot;
        lock (_voicesLock) {
            if (_voiceSnapshot.Length < _voices.Count) _voiceSnapshot = new Voice[Math.Max(8, _voices.Count * 2)];
            _voices.CopyTo(_voiceSnapshot);
            snapshot = _voiceSnapshot;
        }
        int count = 0;
        lock (_voicesLock) count = _voices.Count;
        for (int i = 0; i < count; i++) {
            var voice = snapshot[i];
            if (voice == null) continue;
            if (voice.LastSample >= target) continue;       // 这个音符已经够领先，不必再渲
            RenderVoiceChunk(voice, chunk);
        }
    }

    /// <summary>
    /// 给一个 voice 推进一个 chunk（**渲染循环与"起音助推"共用**，V85 提取 ✓）。
    ///
    /// 注意：这里**故意给 `RenderNext` 传 null**，即走 ArrayPool 路径，而不是零分配的 `_renderScratch`。
    /// 实测（见 docs/03-risk-register.md R-28）：用私有暂存区时 worldline 的合成结果会变
    /// —— 长音符每 ~120 ms 出现整帧塌陷、峰值约为整段渲染的 2 倍；换成 ArrayPool 后
    /// 峰值 0.2731 / RMS 0.0783、逐帧 RMS 平直，与单次整段渲染一致。
    /// 结论：WorldSynthesis 会读取传入数组**超出 n 帧的部分**，池化数组里恰好是上一块的数据，
    /// 因此结果连续；新建的零数组里是 0，于是边界帧被当成静音。要启用零分配必须先显式填好边界帧。
    /// </summary>
    void RenderVoiceChunk(Voice voice, int chunk) {
        if (voice.RenderFinished) return;
        if (_commitFrontier >= voice.StopSample || voice.Stream.IsRendered) {
            voice.Stream.Flush(voice.Sink);
            voice.RenderFinished = true;
            return;
        }
        voice.Stream.RenderNext(chunk, voice.Sink, null);
    }

    void WaitForWork() {
        var spin = System.Diagnostics.Stopwatch.StartNew();
        while (!_cts.IsCancellationRequested && spin.Elapsed.TotalMilliseconds < 0.5) {
            // 事件一到就立刻醒：实测"睡到 4 ms 才看到 note_on"会直接把首音延迟拉长三分之一
            if (NeedsRender() || _shm.PendingEventCount > 0) break;
            Thread.SpinWait(200);
        }
        if (!NeedsRender() && _shm.PendingEventCount == 0) {
            Thread.Sleep(1);
        }
    }

    bool CommitDue() =>
        _commitFrontier < Math.Min(FinalFrontier(), _shm.Playhead + _commitAheadSamples);

    /// <summary>
    /// 离线渲染（`renderRange`）的进度回报：提交前沿每推进 10% 通知一次，到区间末尾发 `renderDone`。
    /// 通知无 `id`（契约 §3：通知不带 id，请求才带）。
    /// </summary>
    void ReportRenderProgress() {
        long end = Interlocked.Read(ref _rangeEnd);
        long start = Interlocked.Read(ref _rangeStart);
        if (end <= start) return;
        long done = Math.Min(_commitFrontier, end);
        int percent = (int)((done - start) * 100 / (end - start));
        // 注意 -1/10 在 C# 里等于 0，所以"首次必报"不能靠哨兵值比较，改用显式判断
        long reported = Interlocked.Read(ref _rangeReported);
        bool finished = done >= end;
        if (!finished && reported >= 0 && percent / 10 == reported / 10) return;
        Interlocked.Exchange(ref _rangeReported, finished ? 100 : percent);
        if (finished) {
            Interlocked.Exchange(ref _rangeEnd, 0);   // 区间结束，停止再报
            Notify("renderDone", JsonSerializer.Serialize(new { startSample = start, endSample = end }));
        } else {
            Notify("renderProgress", JsonSerializer.Serialize(new { done = done - start, total = end - start }));
        }
    }

    /// <summary>向所有已连接的控制客户端发一条通知（无 id）。</summary>
    void Notify(string type, string payload) {
        string line = $"{{\"type\":\"{type}\",\"data\":{payload}}}";
        lock (_clientsLock) {
            foreach (var client in _clients) {
                try { client.WriteLine(line); } catch { }
            }
        }
    }

    readonly List<ControlClient> _clients = new();
    readonly object _clientsLock = new();

    /// <summary>一个控制连接（引擎侧只做行写入，读循环在 ServeClient 里）。</summary>
    sealed class ControlClient {
        public required StreamWriter Writer;
        public void WriteLine(string line) {
            lock (Writer) Writer.WriteLine(line);
        }
    }

    static int _timerResolutionRaised;
    static void RaiseTimerResolution() {
        if (Interlocked.Exchange(ref _timerResolutionRaised, 1) != 0) return;
        if (!OperatingSystem.IsWindows()) return;
        try {
            timeBeginPeriod(1);   // Win10 2004+ 起只影响本进程
        } catch (Exception e) {
            Console.Error.WriteLine($"[engine] timeBeginPeriod 失败（{e.GetType().Name}）：调度粒度可能偏大");
        }
    }

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    static extern uint timeBeginPeriod(uint milliseconds);

    void HeartbeatLoop() {
        while (!_cts.IsCancellationRequested) {
            _shm.Beat(Environment.TickCount64, Environment.ProcessId);
            Thread.Sleep(500);
        }
    }

    // ---------------------------------------------------------------- M1-7 故障注入

    long _stallUntilTicks;

    /// <summary>
    /// 故障注入：暂停**提交**指定毫秒（模拟引擎卡死/被调度饿住）。
    /// 渲染线程不受影响，所以这恰好测"只有提交停了"这一种最危险的情形——
    /// 宿主的读路径必须立刻退化成静音，而不是被拖住。
    /// </summary>
    public void StallFor(int milliseconds) {
        Interlocked.Exchange(ref _stallUntilTicks, Environment.TickCount64 + milliseconds);
        Console.Error.WriteLine($"[engine] **故障注入：提交暂停 {milliseconds} ms**");
    }

    /// <summary>故障注入：立刻硬杀本进程（模拟引擎崩溃）。宿主的共享内存必须仍然有效。</summary>
    public static void Crash() {
        Console.Error.WriteLine("[engine] **故障注入：硬杀进程**");
        Console.Out.Flush();
        Console.Error.Flush();
        System.Diagnostics.Process.GetCurrentProcess().Kill();
    }

    /// <summary>是否处于注入的暂停窗口内。</summary>
    bool Stalled() => Interlocked.Read(ref _stallUntilTicks) > Environment.TickCount64;

    // ---------------------------------------------------------------- 事件消费

    public int DrainEvents(int max = 256) {
        int handled = 0;
        while (handled < max && _shm.TryPopEvent(out var ev)) {
            HandleEvent(ev);
            handled++;
        }
        return handled;
    }

    void HandleEvent(in OuLiveEvent ev) {
        switch ((OuLiveEventType)ev.Type) {
            case OuLiveEventType.NoteOn:
                StartNote(ev);
                break;
            case OuLiveEventType.NoteOff: {
                int offTone = ev.A;
                long offTime = ev.SampleTime;
                bool matchedAny = false;
                lock (_voicesLock) {
                    foreach (var v in _voices.Where(v => v.Tone == offTone && v.EndSample == null)) {
                        v.EndSample = offTime;
                        v.StopSample = Math.Min(v.StartSample + (long)v.Stream.Note.Frames * _config.HopSize,
                                                offTime + _releaseSamples);
                        matchedAny = true;
                    }
                    if (matchedAny) Interlocked.Increment(ref _noteOffsApplied);
                }
                // **V71 真机 bug：慢路径下 note_off 找不到 voice 就被丢掉** ✗
                // 分析未命中时 note_on 会排进准备队列（voice 尚未创建），而上面只遍历 `_voices`
                // ⇒ note_off 落空 ⇒ 准备完成后那个音**一直唱到 20 s 上限** ✗。
                // 用户现象："松开不停，再按同一个音高有概率停止"（第二次的 note_off 才匹配上）✓。
                //
                // ⚠ 但**不能无条件暂存**：残留的记录会误杀"后续合法按键"——
                // 第一版就这么写了，回归立刻出现 22% 静音 / 中段静音 52 ✗。
                // 精确条件：只有**该音高此刻确实还排在准备队列里**（即真的会晚建 voice）才暂存。
                if (!matchedAny && HasPendingPrepare(offTone)) {
                    lock (_voicesLock) {
                        if (!_pendingNoteOffs.TryGetValue(offTone, out var queue)) {
                            queue = new Queue<long>();
                            _pendingNoteOffs[offTone] = queue;
                        }
                        queue.Enqueue(offTime);
                        while (queue.Count > 8) queue.Dequeue();
                        long nowTicks = Environment.TickCount64;
                        if (nowTicks - _lastPendingNoteOffLogMs > 1000) {
                            _lastPendingNoteOffLogMs = nowTicks;
                            Console.Error.WriteLine($"[engine] note_off 先于 voice 到达：tone={offTone} " +
                                                    $"t={offTime}（已暂存，等 voice 建好时补上）");
                        }
                    }
                }
                break;
            }
            // **M3：CC / 参数事件作用到音色** ✓
            // 语义（见 plugin.cpp）：两者的 `value` 都是 **0..1**；CC 用 `a` 作 CC 号（再由 setMapping
            // 映射成目标参数名），PARAM 用 `a` 作参数序号（与插件声明的顺序一致）。
            // 这些值会写进"实时参数"，**在下一个 note_on 建 voice 时**生效（曲线式逐帧作用见后续工作）。
            // **V96：DAW 的弯音（`a` = cents ✓）** —— 长音"活气"的正路 ✓✓
            //
            // 以前插件把 MIDI `0xE0` 落进 `else` **直接丢掉** ✗ ⇒ FL 里的弯音/颤音自动化完全不生效 ✓
            // ⇒ 循环延音无论怎么优化，音色都是恒定的 ✗（用户："听起来像效果稍微好一点的 freeze" ✓）。
            case OuLiveEventType.PitchBend: {
                Live.BendCents = ev.A;   // cents（100 = 一个半音 ✓）
                if (_bendLogDue()) {
                    Console.Error.WriteLine($"[engine] 收到弯音：{ev.A} cents ⇒ 实时作用到音高 ✓（逐帧 ✓）");
                }
                break;
            }
            case OuLiveEventType.Cc: {
                // **V97：歌词选择 CC 优先** ✓ —— 必须在参数映射**之前**判断 ✓
                // （否则用户若把 20 映射成某个参数，就会互相打架 ✗）。
                // **K5 B2**：`_ccLyric` 现由 `[bind] cc` 决定（env `OULIVE_CC_LYRIC` 仍最高优先，见 ApplyBindRegistry）；
                // `_ccMode=linear` 走 V97 原语句（**逐字节不变**），`direct` 为新 opt-in 分支。
                if (ev.A == _ccLyric) {
                    int n = 0;
                    lock (_lyricLock) n = _lyrics.Length;
                    // **K5 B2**：`direct` 模式 = 新 opt-in 分支（先返回）；其余（含缺省 `linear`）走下方 **V97 原语句**。
                    if (_ccMode == "direct" && n > 0) {
                        int raw = (int)Math.Round(Math.Clamp(ev.Value, 0.0, 1.0) * 127.0);
                        _lyricSelect = Math.Clamp(raw - _ccBase, 0, n - 1);
                        if (_lyricLogDue()) {
                            EnqueueLog(
                                $"[engine] 歌词选择（direct）CC{ev.A} = {raw} − base {_ccBase} ⇒ 音素 #{_lyricSelect + 1}/{n}「{_lyrics[_lyricSelect]}」" +
                                $"（{(_wordMode == 1 ? "select=hold ⇒ 之后保持 ✓" : "sequence=once ⇒ 下一个音符用它，随后顺位继续 ✓")}）");
                        }
                        break;
                    }
                    if (n > 0) {
                        double v = Math.Clamp(ev.Value, 0.0, 1.0);
                        int idx = (int)Math.Round(v * (n - 1));
                        _lyricSelect = Math.Clamp(idx, 0, n - 1);
                        if (_lyricLogDue()) {
                            EnqueueLog(
                                $"[engine] 歌词选择 CC{ev.A} = {ev.Value * 127:F0} ⇒ 音素 #{_lyricSelect + 1}/{n}「{_lyrics[_lyricSelect]}」" +
                                $"（{(_wordMode == 1 ? "select=hold ⇒ 之后保持 ✓" : "sequence=once ⇒ 下一个音符用它，随后顺位继续 ✓")}）");
                        }
                    } else if (_lyricLogDue()) {
                        EnqueueLog($"[engine] 歌词选择 CC{ev.A} 收到，但歌词表为空（用 OULIVE_LYRICS 设置 ✓）");
                    }
                    break;
                }
                string? target = CcTarget(ev.A);
                if (target != null) ApplyLiveParam(target, ev.Value);
                break;
            }
            case OuLiveEventType.Param:
                ApplyLiveParam(ParamIndexTarget(ev.A), ev.Value);
                break;
            // **V74**：Panic 原来直接 `_voices.Clear()` ⇒ 硬切（有爆音 ✗）。
            // 宿主"停止"时会发 CC 123/120（插件转成 Panic）⇒ 这里改成**快速释放**更自然；
            // Locate / TransportStop 仍旧硬清空（时间线跳转，必须立刻断）。
            case OuLiveEventType.Panic: {
                long nowPlayhead = _shm.Playhead;
                int released;
                lock (_voicesLock) {
                    released = _voices.Count;
                    foreach (var v in _voices.Where(v => v.EndSample == null)) {
                        v.EndSample = nowPlayhead;
                        v.StopSample = Math.Min(v.StopSample, nowPlayhead + _releaseSamples / 4);
                    }
                    // **K3b**：panic 之后不接续（任务书 §3 规则 1：panic ⇒ 断奏）。
                    foreach (var v in _voices) v.NoContinuation = true;
                }
                _continuationBlocked = true;
                // **V78/V80：只有当宿主"明确要求全部关闭"（CC 120/123，插件置 b=1）时，
                // 才作废"排队中等分析的 note_on"与"暂存的 note_off"** ✗
                // ⚠ V80 修正：我们自己的"空闲 Panic"（b=0）**绝不能**这么做 ——
                // 它在正常演奏的**间隙**就会触发（真机实测一次会话触发 35 次 ✗），
                // 会把正在分析排队的音符全部丢掉 ⇒ 音符不响、无法正常演奏 ✗✓（用户实测"已经无法正常演奏"）。
                int dropped = 0;
                if (ev.B != 0) {
                    lock (_prepareLock) {
                        while (_prepareQueue.Count > 0) {
                            _prepareQueue.Dequeue();
                            Interlocked.Decrement(ref _preparePending);
                            dropped++;
                        }
                    }
                    lock (_voicesLock) {
                        foreach (var queue in _pendingNoteOffs.Values) queue.Clear();
                    }
                }
                Console.Error.WriteLine($"[engine] 收到 panic（{(ev.B != 0 ? "宿主全部关闭" : "空闲兜底")}）" +
                                        $"⇒ 释放 {released} 个发声" +
                                        (dropped > 0 ? $"，并作废 {dropped} 个排队中的 note_on" : ""));
                break;
            }
            case OuLiveEventType.Locate:
            case OuLiveEventType.TransportStop:
                lock (_voicesLock) _voices.Clear();
                _continuationBlocked = true;   // **K3b**：时间线跳转 ⇒ 断链（复位 = 乐句边界）
                break;
            default:
                break; // PITCH_BEND / TRANSPORT_START / TEMPO：后续接入
        }
    }

    /// <summary>
    /// `OULIVE_PARAMS="tension=0.9,breathiness=0.2,..."` 设定实时参数初值（M3 的验证开关）。
    /// 为什么需要它：插件**没有自绘界面** ⇒ 真机里没有可拧的旋钮（用户实测"旋钮拧不动"✗），
    /// 但这个开关能让"参数是否真的作用到音色"在不碰 DAW 界面的情况下验证/试听。
    /// </summary>
    void ApplyParamsFromEnv() {
        string? spec = Environment.GetEnvironmentVariable("OULIVE_PARAMS");
        if (string.IsNullOrWhiteSpace(spec)) return;
        foreach (string item in spec.Split(',', StringSplitOptions.RemoveEmptyEntries)) {
            int eq = item.IndexOf('=');
            if (eq <= 0) continue;
            string key = item[..eq].Trim().ToLowerInvariant();
            if (!double.TryParse(item[(eq + 1)..].Trim(), System.Globalization.CultureInfo.InvariantCulture,
                    out double value)) continue;
            ApplyLiveParam(key, value);
            Console.Error.WriteLine($"[engine] 实时参数（环境变量）：{key} = {Math.Clamp(value, 0, 1):F3}");
        }
    }

    /// <summary>CC 号 → 目标参数名（由控制面 `setMapping` 决定；未映射返回 null）。</summary>
    string? CcTarget(int cc) {
        string[] mapping;
        lock (_lyricLock) mapping = _mapping;
        foreach (string entry in mapping) {
            int arrow = entry.IndexOf("->", StringComparison.Ordinal);
            if (arrow <= 0) continue;
            if (int.TryParse(entry.AsSpan(0, arrow), out int mapped) && mapped == cc) {
                return entry[(arrow + 2)..];
            }
        }
        return null;
    }

    /// <summary>参数序号 → 目标参数名（与插件 `kParams` 的声明顺序一致）。</summary>
    static string ParamIndexTarget(int index) => index switch {
        0 => "tension",
        1 => "breathiness",
        2 => "voicing",
        3 => "gender",
        // **V98**：歌词选择旋钮（`Lyric` ✓；0 = 不指定 ⇒ 顺序消耗 ✓）
        4 => "lyric",
        _ => "",
    };

    /// <summary>把 0..1 的参数值写进"实时参数"（M3）。渲染线程逐帧读取 ⇒ 长音内变化也会生效。</summary>
    void ApplyLiveParam(string target, double value01) {
        // **V98**：歌词旋钮与"歌词选择 CC"取"**最后到达者生效**"✓ —— 
        // 用旋钮（或画它的包络）时清掉 CC 选择，避免两者打架 ✓。
        if (target == "lyric") _lyricSelect = -1;
        if (!Live.Set(target, value01)) {
            // 未知目标只记一次，避免刷屏（映射表是用户可配的，打出来便于排查）
            if (_loggedParamTargets.TryAdd(target, 0)) {
                Console.Error.WriteLine($"[engine] 未知的参数目标「{target}」（已忽略；" +
                                        $"可用：tension / breathiness / voicing / gender）");
            }
            return;
        }
        // **记录参数变化（V65）**：真机反馈"当前部署与 17:35 那版听感差很远"，
        // 而 17:35 之后我做的改动之一就是**把参数接到音色上** ⇒ 必须能看出宿主到底推了什么值。
        // 宿主常把它保存的参数值推给插件（有时是 0）；若真是 0，音色会明显变差。
        // 只在"变化 > 0.02"且"距上次打印 > 1 s"时记录，避免刷屏。
        long now = Environment.TickCount64;
        double previous = target switch {
            "tension" => Live.Tension, "breathiness" => Live.Breathiness,
            "voicing" => Live.Voicing, "gender" => Live.Gender, _ => value01,
        };
        if (Math.Abs(previous - value01) > 0.02 && now - _lastParamLogMs > 1000) {
            _lastParamLogMs = now;
            Console.Error.WriteLine($"[engine] 参数来自宿主：{target} = {value01:F3}" +
                                    $"（tension={Live.Tension:F3} breath={Live.Breathiness:F3}" +
                                    $" voicing={Live.Voicing:F3} gender={Live.Gender:F3}）");
        }
    }

    /// <summary>
    /// 该音高此刻是否"**还没建出 voice**"——两种情形都算：
    /// ① 还在准备队列里排队；② **已被准备线程取出、正在分析**（V81 补上的洞 ✓）。
    ///
    /// 为什么必须有 ②：分析要 150–390 ms，这期间 note_off 到达时**既没有 voice、也不在队列里**
    /// ⇒ 旧代码 `HasPendingPrepare` 返回 false ⇒ note_off 被丢弃 ✗ ⇒ 稍后建出的 voice 永远不结束 ✗。
    /// 真机日志的对应现象：插件侧账目**平衡**（宿主确实发了 note_off ✓）而引擎侧仍有
    /// `⚠ 有 1 个 voice 一直没有收到 note_off` ✗ —— 丢在引擎，不是宿主 ✓。
    /// </summary>
    bool HasPendingPrepare(int tone) {
        lock (_prepareLock) {
            if (_preparingTones.Contains(tone)) return true;
            foreach (var request in _prepareQueue) {
                if (request.Event.A == tone) return true;
            }
        }
        return false;
    }

    /// <summary>**V81**：正在分析中的音高（已出队、voice 还没建）。</summary>
    readonly HashSet<int> _preparingTones = new();

    long _lastParamLogMs;

    /// <summary>**V88**：预卷帧数（`OULIVE_PREROLL_MS`，默认 60 ms）—— 用来把辅音包含进来 ✓。</summary>
    readonly int _prerollFrames = Math.Max(0, ParseEnv("OULIVE_PREROLL_MS", 60)) / 10;

    /// <summary>**V89**：`OULIVE_SUSTAIN=oneshot` ⇒ 样本播完即止（不做冻帧延音 ✓）。</summary>
    readonly bool OneshotMode = Environment.GetEnvironmentVariable("OULIVE_SUSTAIN") == "oneshot";
    /// <summary>**V91**：`OULIVE_SUSTAIN=loop` ⇒ 循环延音（是否循环由循环质量门控决定 ✓）。</summary>
    readonly bool LoopMode = Environment.GetEnvironmentVariable("OULIVE_SUSTAIN") == "loop";
    /// <summary>**V91**：循环质量阈值（`OULIVE_LOOP_MAX_RATIO`，默认 1.0 ✓）。
    /// 判据 = **淡化后残余跳变 ÷ 循环区典型帧间**；≤ 阈值才循环，否则退回冻帧 ✓。</summary>
    readonly double _loopMaxRatio = ParseEnvDouble("OULIVE_LOOP_MAX_RATIO", 1.0);

    /// <summary>**V92**：回卷交叉淡化帧数（`OULIVE_LOOP_FADE_MS`，默认 3 帧 = 30 ms ✓）。</summary>
    readonly int _loopFadeFrames = Math.Max(0, ParseEnv("OULIVE_LOOP_FADE_MS", 120)) / 10;

    void StartNote(in OuLiveEvent ev) {
        if (_voicebank == null || !_ready) {
            Console.Error.WriteLine("[engine] 音源尚未就绪，丢弃 note_on");
            return;
        }
        // **V75：把"每个见过的音高编号"记进日志** —— 这是标定复位键的唯一可靠办法。
        // 起因：宿主与音源的**音名约定不同**（FL 把中央 C 显示为 C5，而 UTAU/我们按 C4=60）
        // ⇒ 用户在 FL 里按"标着 C2 的键"，实际 MIDI 编号是 **24** 而不是 36 ✗，
        // 于是 `OULIVE_KEYSWITCH=C2`（=36）永远匹配不上 ⇒ 复位看起来完全没作用 ✗。
        // 每个音高只报一次（有上限），所以按一遍键盘就能在日志里看到全部编号。
        if (_loggedTones.TryAdd(ev.A, 0)) {
            int seen = _loggedTones.Count;
            if (seen <= 128) {
                Console.Error.WriteLine($"[engine] 收到音高 MIDI {ev.A}" +
                                        (ev.A < 60 ? "（低音区，适合做复位键）" : "") +
                                        $"｜已见过的音高共 {seen} 个（用它来设 OULIVE_KEYSWITCH）");
            }
            // **V76：差点又让使用者白跑一轮的提醒** —— 用户按"FL 里标着 C2 的键"，
            // 实际编号是 24（FL 把中央 C 显示成 C5 ✗），而复位区设的是 [36,47] ⇒ 怎么按都不复位 ✗。
            // 这里直接点名："这个键很像你想用来复位的那个"。
            if (_keySwitchLow >= 0 && ev.A < _keySwitchLow && _keySwitchLow - ev.A <= 24) {
                Console.Error.WriteLine($"[engine] ⚠ 你刚按的 MIDI {ev.A} **不在复位区** " +
                                        $"[{_keySwitchLow},{_keySwitchHigh}] 内 —— " +
                                        $"如果它就是你想要的复位键，请把 OULIVE_KEYSWITCH 设成 {ev.A}" +
                                        $"（注意宿主音名约定：FL 的中央 C 是 C5，我们是 C4=60 ✗）");
            }
        }
        var entry = PickEntry(ev.A);
        if (entry == null) return;
        string wavPath = _voicebank.WavPathOf(entry);

        // 快路径：样本已在内存缓存里 → 渲染线程直接起音（按键路径零阻塞）
        if (_cache.TryPeek(wavPath, _config, out var analyzed)) {
            Console.Error.WriteLine($"[trace] {Environment.TickCount64} note_on(快路径) tone={ev.A} " +
                                    $"playhead={_shm.Playhead} commit={_commitFrontier}");
            // **K3b**：渲染线程快路径才允许接续（无并发；慢路径的尾帧已陈旧 ⇒ 断奏）。
            CreateVoice(ev, entry, analyzed, allowContinuation: true);
            return;
        }

        // 慢路径（M1 惰性预分析）：真实音源单个文件分析约 150 ms，**绝不能**在渲染线程上做——
        // 那会让整条管线停摆 150 ms，正在发声的音符必然欠载。交给准备线程，渲染线程立刻返回。
        lock (_prepareLock) {
            _prepareQueue.Enqueue(new NoteRequest { Event = ev, Entry = entry });
            Interlocked.Increment(ref _preparePending);
        }
        Console.Error.WriteLine($"[engine] 惰性准备：tone={ev.A} 分析未命中（{Path.GetFileName(entry.WavFile)}），交给准备线程");
        _prepareSignal.Set();
    }

    /// <summary>音符准备请求（分析未命中时排队）。</summary>
    struct NoteRequest {
        public OuLiveEvent Event;
        public OtoEntry Entry;
    }

    /// <summary>
    /// 准备线程：把"分析未命中的 note_on"补成真正的 voice，不阻塞渲染线程。
    ///
    /// **必须比渲染/提交线程低优先级**：真机日志（V31）显示欠载是"爆发式"的，
    /// 而那一波欠载正好对应 `惰性准备：分析未命中` —— 临场分析一个真实样本要 150–330 ms 重 CPU，
    /// 会把渲染/提交线程饿住，产生一段静音（听起来就是"卡顿"）。
    /// 渲染线程本来就是 Highest，把这里降到 BelowNormal 就不会抢占它。
    /// 代价：该音符会稍晚一点出声（等分析完），但**整条管线不再掉音**——对现场演奏这是正确的取舍。
    /// </summary>
    void NotePrepareLoop() {
        try {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
        } catch {
            // 优先级设置失败不影响功能
        }
        while (!_cts.IsCancellationRequested) {
            NoteRequest request;
            lock (_prepareLock) {
                if (_prepareQueue.Count == 0) {
                    request = default;
                } else {
                    request = _prepareQueue.Dequeue();
                }
            }
            if (request.Entry == null) {
                _prepareSignal.WaitOne(20);
                continue;
            }
            // **V71：这个键早就松开了就别浪费 150–390 ms 去分析** ✓
            // 只在"有暂存的 note_off"时跳过，并且**消费掉一条**暂存记录
            // （这样"松开后再按同一个音高"不会被误跳过 ✓）。
            lock (_voicesLock) {
                if (_pendingNoteOffs.TryGetValue(request.Event.A, out var pending) && pending.Count > 0) {
                    long offTime = pending.Dequeue();
                    Interlocked.Increment(ref _notesReleasedBeforeStart);
                    Console.Error.WriteLine($"[engine] 跳过准备：tone={request.Event.A} 在起音前已松开" +
                                            $"（note_off t={offTime}）⇒ 不发声、也不分析");
                    Interlocked.Decrement(ref _preparePending);
                    continue;
                }
            }
            // **V81：把"正在分析中"登记下来** —— 这段窗口（150–390 ms）里到达的 note_off
            // 既找不到 voice、也不在队列里，旧代码会把它丢掉 ✗ ⇒ 建出来的 voice 永远不结束 ✗。
            lock (_prepareLock) _preparingTones.Add(request.Event.A);
            try {
                var analyzed = _cache.Get(_voicebank!.WavPathOf(request.Entry), _config);
                CreateVoice(request.Event, request.Entry, analyzed);
            } catch (Exception e) {
                Console.Error.WriteLine($"[engine] 音符准备失败（tone={request.Event.A}）: {e.Message}");
            } finally {
                // 先摘掉"分析中"标记，再减计数：这样 note_off 若在 CreateVoice 内部到达，
                // 也一定能看到"该音高还没建好"（CreateVoice 里的 pending 检查已经处理过它 ✓）。
                lock (_prepareLock) _preparingTones.Remove(request.Event.A);
                Interlocked.Decrement(ref _preparePending);
            }
        }
    }

    /// <summary>
    /// **K3b 触发资格 + 尾帧登记**（任务书 §3 规则 1/2）。全部在**渲染线程**上、只读上一 voice 的特征：
    ///   ① 存在"上一 voice"（= 最近启动的一路）且它**未被失格**（偷声/panic/复位/已接过一次）；
    ///   ② 同歌词路径顺序（= 最近一路，且中间没有复位/keyswitch 的置位标志）；
    ///   ③ |Δ音高| ≤ `OULIVE_LEGATO_SEMITONES`（默认 12）；
    ///   ④ 上一 voice 仍**发声或处于释前**（`StopSample > startSample`）；
    ///   ⑤ **尾帧可取**：边界帧号 b = (startSample − prev.StartSample)/hop（钳到"已渲染帧数"，causal），且 b ≥ W。
    /// 任何一条不满足 ⇒ 返回 false ⇒ **退化为现行断奏路径**（绝对安全，K3b-R2）。
    /// </summary>
    bool TryAttachContinuation(in OuLiveEvent ev, OtoEntry entry, NoteRenderer renderer, long startSample, out string reason) {
        reason = "（接续成功）";
        if (_continuationBlocked) {
            _continuationBlocked = false;
            reason = "复位/keyswitch/panic/locate 已置位（断链）";
            return false;
        }
        Voice? prev;
        lock (_voicesLock) {
            prev = _voices.Count > 0 ? _voices[^1] : null;
        }
        if (prev == null) { reason = "无上一 voice（第一个音符 ⇒ B2 锚路径）"; return false; }
        if (prev.NoContinuation) { reason = "上一 voice 已失格（偷声/panic/复位/已接过一次）"; return false; }
        if (!prev.Stream.Note.HasSynthKernel) { reason = "上一 voice 非 new 态"; return false; }
        int distance = Math.Abs(ev.A - prev.Tone);
        if (distance > _legatoMaxSemitones) { reason = $"音高距离 {distance} > {_legatoMaxSemitones} 半音"; return false; }
        if (prev.EndSample != null && prev.StopSample <= startSample) { reason = "上一 voice 已完全释放"; return false; }

        int hop = _config.HopSize;
        int b = (int)((startSample - prev.StartSample) / hop);
        if (b <= 0) { reason = "边界早于上一 voice 起点"; return false; }
        int rendered = prev.Stream.RenderedFrames;
        if (b > rendered) b = rendered;                    // **causal**：只取"已渲染过的"帧
        int prevTotal = prev.Stream.Note.Frames;
        var oto = new OtoTransFields(entry.OverlapMs, entry.ConsonantMs, entry.CutoffMs);
        int w = _legatoTrans.WindowFramesFor(oto, prevTotal, renderer.Frames);
        if (b < w) { reason = $"尾帧不足（边界帧 b={b} < W={w}）"; return false; }

        // 尾帧 = 上一 voice 的 [b−W, b)：**过去帧的常量登记**（风险 K3b-R1：W ≤ 8 帧 ≈ 32 KB）。
        int spSize = _config.SpSize;
        var frames = new PFrame[w];
        var pool = new float[(long)w * spSize];
        var prevNote = prev.Stream.Note;
        for (int j = 0; j < w; j++) {
            var src = prevNote.RawFrameAt(b - w + j);
            var sp = src.Sp.Span;
            long off = (long)j * spSize;
            int n = Math.Min(spSize, sp.Length);
            for (int bb = 0; bb < n; bb++) pool[off + bb] = sp[bb];
            for (int bb = n; bb < spSize; bb++) pool[off + bb] = 0f;
            frames[j] = new PFrame {
                F0 = src.F0, Ap = src.Ap, FrameIndex = src.FrameIndex,
                Sp = new ReadOnlyMemory<float>(pool, (int)off, spSize),
            };
        }
        var tail = new Transition.PrevTail {
            Frames = frames, TotalFrames = prevTotal, NominalF0 = prev.NominalF0,
            Oto = prev.Oto, Tone = prev.Tone,
        };
        if (!renderer.AttachContinuation(tail, oto, _legatoTrans)) { reason = "挂接失败"; return false; }
        prev.NoContinuation = true;    // 同一 prev 只作一次接续源（防和弦/重复触发）
        // **K3b-3 定案**：把"被接续的 prev voice"的释放放宽为 long-release（仅接续场景；缺省 160 ms 凸形）。
        // 「实时推迟限制依旧」：只在 prev 已经开始释放（EndSample 已定）时生效，且不越过该 voice 的自然渲染终点。
        // `OULIVE_LONG_RELEASE_MS=0` ⇒ 关回现行 83 ms 线性（逐位不变）。
        if (_legatoLongReleaseSamples > 0 && prev.EndSample != null) {
            prev.ReleaseSamplesOverride = _legatoLongReleaseSamples;
            prev.ReleaseConvex = true;
            prev.StopSample = Math.Min(prev.StartSample + (long)prev.Stream.Note.Frames * hop,
                                       prev.EndSample.Value + _legatoLongReleaseSamples);
        }
        Interlocked.Increment(ref _legatoChains);
        double floorMs = _legatoTrans.Config.WindowFloorMs;
        if (_verbose || Environment.GetEnvironmentVariable("OULIVE_LEGATO_LOG") == "1") {
            Console.Error.WriteLine($"[engine][legato] 接续 tone={prev.Tone}→{ev.A}（Δ={distance} 半音）" +
                                    $"｜窗 = max(oto overlap, {floorMs:F0} ms = {floorMs / _config.FrameMs:F0} 帧) ⇒ 本接续 W={w} 帧" +
                                    $"（边界帧 b={b}/{prevTotal}，尾帧已登记 {w * spSize * 4 / 1024} KB）" +
                                    $"｜prev-tail 长释出 = {_legatoLongReleaseMs:F0} ms 凸形（已定案 · 所有者 T12-160 终裁）");
        }
        return true;
    }

    /// <summary>用已分析好的样本建 voice（渲染线程与准备线程都会调用）。</summary>
    /// <param name="allowContinuation">**K3b**：是否允许尝试"接续上一 voice"（实时连音）。
    /// 只有**渲染线程**的快路径给 true —— 准备线程（慢路径）与渲染线程并发，读上一 voice 的
    /// 特征缓冲会数据竞争（docs/11 硬纪律：核心循环不加锁）；慢路径本就晚了 150–390 ms，
    /// 其尾帧已陈旧 ⇒ 按规则 1 退化为断奏。</param>
    void CreateVoice(in OuLiveEvent ev, OtoEntry entry, AnalyzedSample analyzed, bool allowContinuation = false) {
        double end = entry.CutoffMs > 0 ? -entry.CutoffMs : -entry.CutoffMs + entry.OffsetMs;
        var spec = new NoteSpec {
            Tone = ev.A,
            LengthMs = MaxNoteMs,
            OffsetMs = entry.OffsetMs,
            EndMs = end,
            ConsonantMs = entry.ConsonantMs,
            PreutteranceMs = entry.PreutteranceMs,
            Gain = Math.Clamp(ev.Value, 0.05f, 1.5f) * 0.7,
            // **M3：把实时参数源带进这个音符** —— 渲染每一帧时**当场读取**，
            // 所以长音进行中拧旋钮/发 CC 也会生效（生效延迟 = 渲染前瞻 ≈ 40 ms）。
            Live = Live,
            // **V88**：预卷（把辅音包含进来）—— 见 NoteRenderer.PrerollFrames 的说明 ✓
            PrerollFrames = _prerollFrames,
            OneShot = OneshotMode,   // V89：OULIVE_SUSTAIN=oneshot 时"原样播一遍" ✓
            UseLoop = LoopMode,      // V91：OULIVE_SUSTAIN=loop 时用循环延音（质量门控决定是否真的循环 ✓）
            LoopQualityMaxRatio = _loopMaxRatio,   // V91：OULIVE_LOOP_MAX_RATIO（默认 1.0，保守 ✓）
            LoopFadeFrames = _loopFadeFrames,      // V92：OULIVE_LOOP_FADE_MS（默认 3 帧 = 30 ms ✓）
        };
        // 落点只受**提交前沿**限制：更早的位置已经发给插件，改不了。
        //
        // **K6 S8 / γ（D142）**：算出落点后**立刻**登记"新 voice 起点"，再开始任何可能耗时的构造/渲染。
        // V85 起音助推（首块 ~30 ms）完成、voice 加入 `_voices` 之前，提交前沿都不得越过这个起点——
        // 否则提交线程会把首块还没写的那段提交成 0（S7 定案的首块丢失段 ≡ 吃辅音）。
        // 登记与 `_commitFrontier` 的推进在 `_frontierGate` 里配对（见 CommitStep）。
        long startSample;
        lock (_frontierGate) {
            startSample = Math.Max(ev.SampleTime, _commitFrontier);
            _pendingVoiceStarts.Add(startSample);
        }
        try {
            var renderer = new NoteRenderer(analyzed, _config, spec);
            // **K3b 接续**（只在 new 态、渲染线程快路径、且过了触发资格门时挂接）。
            if (allowContinuation && _legatoEnabled && _synthKernel.Enabled) {
                if (!TryAttachContinuation(ev, entry, renderer, startSample, out string why)) {
                    Interlocked.Increment(ref _legatoSkips);
                    if ((Interlocked.Read(ref _legatoSkips) <= 8) ||
                        Environment.GetEnvironmentVariable("OULIVE_LEGATO_LOG") == "1") {
                        Console.Error.WriteLine($"[engine][legato] 退化(tone={ev.A})：{why} ⇒ 断奏（现行行为）");
                    }
                }
            }
            var staging = RentStaging();
            var stream = _synthKernel.CreateStream(renderer);
            _synthKernel.AttachStaging(renderer, new RingStaging(staging));
            Console.Error.WriteLine($"[trace] {Environment.TickCount64} CreateVoice tone={ev.A} " +
                                    $"startSample={startSample} commit={_commitFrontier} playhead={_shm.Playhead}");
            var voice = new Voice {
                Tone = ev.A,
                Channel = ev.B,
                StartSample = startSample,
                StopSample = startSample + (long)renderer.Frames * _config.HopSize,
                LastSample = startSample,
                Stream = stream,
                Staging = staging,
                Sink = null!,
                // K3b：标称 f0 只在 new 态需要（接续源登记）；classic 路径不做任何额外计算。
                NominalF0 = _synthKernel.Enabled ? renderer.NominalF0OfNote() : 0.0,
                Oto = new OtoTransFields(entry.OverlapMs, entry.ConsonantMs, entry.CutoffMs),
            };
            voice.Sink = (pos, span) => {
                long absolute = voice.StartSample + pos;
                voice.Staging.Set(absolute, span);
                long end2 = absolute + span.Length;
                if (end2 > voice.LastSample) voice.LastSample = end2;
                Interlocked.Add(ref _renderedFrames, span.Length);
            };
            // **V85：起跑助推 —— 在把 voice 加入 `_voices` 之前，先把它第一块渲染出来** ✓✓
            //
            // 为什么：`FinalFrontier()` 取**所有 voice 的 `LastSample` 最小值** ✓，
            // 而新 voice 的 `LastSample == StartSample == 提交前沿` ✗ ⇒ 它把提交前沿**钉在原地** ✗，
            // 直到渲染循环下一次轮到它（≈9 ms）。用户"歌词表快速连续触发"时新 voice 不断出现
            // ⇒ 提交前沿**持续被钉住** ⇒ 宿主读不到数据 ⇒ 真机 13.8% 欠载 ✗（日志：`写头 = pos + 31`）。
            //
            // **必须放在 `_voices.Add` 之前** ✗：此时只有本线程能碰到这个 voice ✓，
            // 渲染循环不可能并发渲染它（放在加入之后会产生数据竞争 ✗）。
            try {
                RenderVoiceChunk(voice, _firstChunkFrames);
            } catch (Exception e) {
                Console.Error.WriteLine($"[engine] 起音助推渲染失败（tone={ev.A}，不影响后续）：{e.Message}");
            }
            lock (_voicesLock) {
                // **V71：补上"先于 voice 到达的 note_off"**（慢路径 bug）——
                // 若不补，这个音会一直唱到 20 s 上限（真机现象：松开不停 ✗）。
                // 释放时刻通常早于 voice 的起音（`startSample` 已被夹到提交前沿）⇒ `StopSample` 会小于
                // `startSample` ⇒ 这个音**不发声**。这是正确的语义（键已经松开了）。
                if (_pendingNoteOffs.TryGetValue(ev.A, out var pending) && pending.Count > 0) {
                    long offTime = pending.Dequeue();
                    voice.EndSample = offTime;
                    voice.StopSample = Math.Min(voice.StopSample, offTime + _releaseSamples);
                    Console.Error.WriteLine($"[engine] 起音时发现早已松开（tone={ev.A}）：" +
                                            $"note_off t={offTime}，起音 t={startSample} ⇒ " +
                                            (voice.StopSample <= startSample ? "该音不发声" : "按松开时刻截断"));
                }
                // **V79 已撤销（V80）**：那条"同音高重触发 ⇒ 释放旧发声"的判据是**猜**的 ✗ ——
                // 宿主也可能**故意**让两个同音高音符重叠（合法的复音 ✓），砍掉旧音就会破坏正常演奏 ✓。
                // 实测：该判据在真机上**一次都没触发**（0 行），而它带来的风险是实打实的 ⇒ 撤掉 ✓。
                // **复音上限 + 偷声**：漏掉一个 note_off（DAW 抖动、panic、或宿主只发 note-on）
                // 就会让声音只增不减，直到渲染被压死、整段音频变成大片静音（真机与自测都踩到过：
                // 峰值涨到单音的 3 倍、静音比例 74%）。这里到上限就偷掉最老的一路，给它一个短释放。
                if (_voices.Count >= MaxVoices) {
                    Voice? oldest = null;
                    foreach (var v in _voices) {
                        if (oldest == null || v.StartSample < oldest.StartSample) oldest = v;
                    }
                    if (oldest != null) {
                        oldest.EndSample = startSample;
                        oldest.StopSample = Math.Min(oldest.StopSample, startSample + _releaseSamples / 2);
                        // **K3b**：被偷声的 voice 不能作为接续源（任务书 §3 规则 1）。
                        oldest.NoContinuation = true;
                        Interlocked.Increment(ref _voiceSteals);
                    }
                }
                _voices.Add(voice);
                // **V81：建好之后再查一次"待处理的 note_off"** ✓
                // 前面那次检查发生在建 voice **之前**；若 note_off 恰好落在"检查之后、加入 _voices 之前"
                // 的极窄窗口里，它会被存进 pending 而**没人消费** ✗ ⇒ 既让这个音继续响、
                // 又会把那条 pending 留给**下一个同音高音符**（错误地把它静音 ✗）。
                // 现在在同一把锁里补一次，两条路都堵上 ✓。
                if (_pendingNoteOffs.TryGetValue(ev.A, out var late) && late.Count > 0) {
                    long offTime = late.Dequeue();
                    voice.EndSample = offTime;
                    voice.StopSample = Math.Min(voice.StopSample, offTime + _releaseSamples);
                    Console.Error.WriteLine($"[engine] 起音后立刻收到松开的 note_off（tone={ev.A}）⇒ 按松开时刻截断");
                }
            }
            Interlocked.Increment(ref _notesStarted);
            _firstChunkPending = true; // 下一次渲染迭代用首块尺寸，尽快交出第一段声音
        } finally {
            // 首块已写完（或构造/渲染失败）：解除钉住。此时 voice 要么已在 `_voices` 里（`LastSample` 接管前沿），
            // 要么根本建不出来（不发声）——两种情况下都不该再按住提交。
            lock (_frontierGate) _pendingVoiceStarts.Remove(startSample);
        }
    }

    /// <summary>
    /// M0 占位：按 MIDI 音高在音源里挑音素。走 <see cref="Voicebank.Lookup"/>（prefix.map 定音高目录 +
    /// UTAU 别名规则），所以真实的多音高 VCV 音源也能拿到音高正确的样本；
    /// M1 换成 phonemizer + 歌词表 + 连音逻辑（那时才是真正的"按歌词逐个音素渲染"）。
    /// </summary>
    /// <summary>已经打过日志的歌词（每个歌词只报一次匹配结果，避免演奏时刷屏）。</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _loggedLyrics = new();

    /// <summary>**V75**：见过的音高（每个只报一次）—— 用于标定复位键的 MIDI 编号。</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _loggedTones = new();

    OtoEntry? PickEntry(int tone) {
        if (_voicebank == null) return null;
        string lyric;
        lock (_lyricLock) {
            // key switch 区间内的音符复位歌词表指针（Alter/Ego 风格，契约见 §3）
            // **V73：加日志** —— 以前复位是"静默"的，使用者与我都无法判断它到底有没有生效 ✗
            // （用户报告"按 C2 没触发复位"，而日志里连一行证据都没有 ⇒ 只能靠猜 ✗）。
            if (_keySwitchLow >= 0 && tone >= _keySwitchLow && tone <= _keySwitchHigh) {
                bool changed = _lyricIndex != 0 || _lyricSelect >= 0;
                _lyricIndex = 0;
                _lyricSelect = -1;   // **V97**：复位同时取消"CC 选择"，回到顺序消耗 ✓
                _continuationBlocked = true;   // **K3b**：keyswitch 命中 ⇒ 断链（下一音退化断奏）
                Console.Error.WriteLine($"[engine] 复位：tone={tone} 落在复位区 " +
                                        $"[{_keySwitchLow},{_keySwitchHigh}] ⇒ 歌词回到第一个音素、并取消 CC 选择" +
                                        (changed ? "" : "（本来就在开头）"));
                // **复位键不唱歌（V73）**：它比音源最低录音往往低很多（C2=36 而音源最低 B3=59 ✗），
                // 唱出来又闷又轻，使用者会以为"按了没反应" ✗。复位键的职责只是拨回开头。
                // 返回 null ⇒ `StartNote` 直接返回，不建 voice；歌词指针也**不前进**。
                Console.Error.WriteLine($"[engine] 复位键 tone={tone} 只复位、不发声（避免远处移调的怪声）");
                return null;
            }
            // **K5 B3：`[bind] note` NoteNumber → 表下标选择器** ✓
            //
            // 位置**必须在 keyswitch 分支之后**（K3 纪律：keyswitch 复位优先）——
            // 两者区间重叠时 keyswitch 赢（重叠键上面已 return null ⇒ 这里根本走不到），
            // 冲突校验（`CheckNoteKeySwitchOverlap`）在启动/setLyrics 时打一行明确警告。
            // 缺省关（不写 `[bind] note` ⇒ 本节零生效，R4 失效安全）。
            // `note-sound=1`（缺省，R3）：选择键本身也发声（select-and-sing）；
            // `note-sound=0`：静默选择（= keyswitch 语义，只钉"下一个音符用哪个音素"，本键不发声）。
            if (_bindNoteLo >= 0 && tone >= _bindNoteLo && tone <= _bindNoteHi && _lyrics.Length > 0) {
                int noteIdx = MapNoteToIndex(tone, _lyrics.Length);
                _lyricSelect = noteIdx;   // 选择槽（word-mode=sequence ⇒ 下一次消费后复位；select ⇒ hold）
                if (_lyricLogDue()) {
                    EnqueueLog($"[engine] 歌词选择（Note）{tone} 落在 note 区 [{_bindNoteLo},{_bindNoteHi}]" +
                                            $"（{_noteMode}）⇒ 音素 #{noteIdx + 1}/{_lyrics.Length}「{_lyrics[noteIdx]}」" +
                                            (_noteSound
                                                ? "（note-sound=1：select-and-sing ⇒ 本键也发声 ✓；" +
                                                  (_wordMode == 1 ? "select=hold ⇒ 之后保持 ✓）" : "sequence=once ⇒ 仅下一个音符 ✓）")
                                                : "（note-sound=0：静默选择 ⇒ 本键不发声，只钉下一个音符 ✓）"));
                }
                if (!_noteSound) return null;   // 静默选择：照 keyswitch 语义只选不唱
            }
            // **V97：CC 直接选音素** ✓✓ —— 即兴的关键。
            //
            // 原来只有"顺序消耗"（每弹一个音取表里的下一个 ✗）⇒ 想弹哪句必须**按顺序弹到那里** ✗。
            // 现在：`OULIVE_CC_LYRIC`（默认 **20** ✓）的**值**映射到歌词表下标 ✓
            // ⇒ 画 CC 就能"当场选音素" ✓✓ ⇒ 即兴时想唱哪个音就选哪个 ✓。
            //
            // 映射规则：`index = round(value/127 × (N-1))`（把 CC 的 0–127 线性铺满整张表 ✓；
            // 表 ≤ 128 项时是一一对应 ✓）。选过之后**顺序指针接着它往下走** ✓
            // （⇒ 选一次可以继续顺唱 ✓，也可以每个音都选 ✓）。
            // **V98**：歌词旋钮（`Lyric` ✓）—— >0 时选到对应音素 ✓；0 = 不指定 ✓
            int knob = -1;
            double k = Live.Lyric01;
            if (k > 0.0005 && _lyrics.Length > 0) {
                knob = Math.Clamp((int)Math.Floor((k - 0.0005) / 0.9995 * _lyrics.Length), 0, _lyrics.Length - 1);
            }
            if (knob >= 0 && _lyricLogDue()) {
                EnqueueLog($"[engine] 歌词旋钮 Lyric01={k:F4} ⇒ 音素 #{knob + 1}/{_lyrics.Length}「{_lyrics[knob]}」✓" +
                                        $"（0 = 不指定 ⇒ 顺序消耗 ✓）");
            }
            bool usedSelect = false;
            int chosenIdx = 0;
            if (knob >= 0) {
                chosenIdx = knob;
                lyric = _lyrics[knob];
                _lyricIndex = knob + 1;          // 顺序指针接在旋钮选中的项之后 ✓
            } else if (_lyricSelect >= 0 && _lyricSelect < _lyrics.Length && _lyrics.Length > 0) {
                usedSelect = true;
                chosenIdx = _lyricSelect;
                lyric = _lyrics[_lyricSelect];
                _lyricIndex = _lyricSelect + 1;   // 顺序指针接在选中项之后（K5-B2 公文：顺位=下标+1）
                // **K6 S6 / D-S5-2**：sequence = 选择源生效一次（消费后复位）；
                // select = 粘滞 hold（`select-mode=once` 时才复位）。
                if (_wordMode == 0 || _selectOnce) _lyricSelect = -1;
            } else {
                chosenIdx = _lyrics.Length > 0 ? _lyricIndex % _lyrics.Length : 0;
                lyric = _lyrics.Length > 0 ? _lyrics[chosenIdx] : "a";
                _lyricIndex++;
            }
            // **K6 S6**：显式写了 `word-mode` 的表 ⇒ 每音一行取词证据（仪器/owner 核对 once 与顺位+1）。
            // 走异步日志队列：与 CC 选择日志同族，渲染线程只入队、不做 stderr I/O（F-S5-3/(vi)）。
            if (_wordModeConfigured) {
                string src = knob >= 0 ? "旋钮" : (usedSelect
                    ? (_wordMode == 1 ? (_selectOnce ? "选择(once)" : "选择(hold)") : "选择(once)")
                    : "顺位");
                EnqueueLog($"[engine] 取词 word-mode={(_wordMode == 1 ? "select" : "sequence")}：" +
                           $"tone={tone} ⇒ 音素 #{chosenIdx + 1}/{_lyrics.Length}「{lyric}」" +
                           $"（来源={src}；顺位指针={_lyricIndex}）");
            }
        }
        var exact = _voicebank.Lookup(lyric, tone);
        var entry = exact ?? _voicebank.Lookup("a", tone) ?? _voicebank.Entries[0];
        // **把"歌词 → 实际用到的 oto 别名/文件"打出来（V51）**。
        // 真机发现：UTAU 里单独写 `あ` 是灰的（不发声），必须写 `e あ`（VCV 别名）才有声；
        // 而本引擎的多义匹配（别名以候选结尾即算命中）会让 `あ` 同时命中
        // `a あ / i あ / e あ / o あ` …，得分相同 ⇒ **挑哪条取决于 oto 顺序** ✗。
        // 也就是说：用户以为在弹 `あ`，我们可能在放另一条采样 ⇒ 与 UTAU 的音色不可能一致。
        // 这条日志用于核对"是不是同一条采样"；每个歌词只报一次。
        if (_loggedLyrics.TryAdd(lyric, 0)) {
            // 命中类型要写清楚：`- aG4` 这种"以候选结尾"的匹配**看着像命中，其实可能是另一条录音**
            // （带 `-` 前缀 = 前面是静音的那条）。真正可靠的判据是 **别名以歌词开头**（如 `e あ` → `e あG4`）。
            bool prefixHit = entry.Alias.StartsWith(lyric, StringComparison.Ordinal);
            Console.Error.WriteLine($"[engine] 歌词「{lyric}」→ tone={tone} 匹配别名「{entry.Alias}」" +
                                    $"（文件 {Path.GetFileName(entry.WavFile)}，" +
                                    $"offset={entry.OffsetMs:F0}ms 先行={entry.PreutteranceMs:F0}ms）；" +
                                    (prefixHit ? "别名以歌词开头 ✓（可靠）"
                                               : (exact != null ? "仅后缀命中 ✗（可能是另一条录音）"
                                                                : "**未命中，走了兜底** ✗✗")));
        }
        return entry;
    }

    /// <summary>
    /// **K5 B3**：NoteNumber → 表下标（`[bind] note` 源）。
    ///
    /// · `note-mode=region`（缺省，派发 §7 表第三行"区间映射"）：把 `[note-lo, note-hi]` **线性**铺到
    ///   目标下标区间 `[t0,t1]`（缺省 = 全表 `[0,N−1]`；`note-target` 可覆盖）——
    ///   `idx = round(t0 + (tone−lo)/(hi−lo) × (t1−t0))`；端点在位（`tone=lo ⇒ t0`、`tone=hi ⇒ t1`）。
    /// · `note-mode=index`（§3-F2 样例口径）：每个键 = 一行，`idx = clamp(tone − lo, 0, N−1)`。
    ///
    /// 结果一律夹进 `[0,N−1]`；调用方已保证 `N>0` 且 `tone ∈ [lo,hi]`。
    /// </summary>
    int MapNoteToIndex(int tone, int n) {
        int lo = _bindNoteLo, hi = _bindNoteHi;
        if (_noteMode == "index") return Math.Clamp(tone - lo, 0, n - 1);
        int t0 = _noteTargetLo >= 0 ? _noteTargetLo : 0;
        int t1 = _noteTargetHi >= 0 ? _noteTargetHi : n - 1;
        int a = Math.Clamp(Math.Min(t0, t1), 0, n - 1);
        int b = Math.Clamp(Math.Max(t0, t1), 0, n - 1);
        if (hi <= lo || b <= a) return Math.Clamp(t0, 0, n - 1);
        double frac = (double)(tone - lo) / (hi - lo);
        return Math.Clamp((int)Math.Round(a + frac * (b - a)), a, b);
    }

    // ---------------------------------------------------------------- 控制面

    async Task ControlLoop() {
        while (!_cts.IsCancellationRequested) {
            TcpClient client;
            try {
                client = await _listener!.AcceptTcpClientAsync(_cts.Token);
            } catch (OperationCanceledException) {
                return;
            } catch (Exception e) {
                Console.Error.WriteLine($"[engine] accept 失败: {e.Message}");
                continue;
            }
            _ = Task.Run(() => ServeClient(client));
        }
    }

    async Task ServeClient(TcpClient client) {
        using var _ = client;
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        var control = new ControlClient { Writer = writer };
        lock (_clientsLock) _clients.Add(control);
        try {
            while (!_cts.IsCancellationRequested) {
                string? line = await reader.ReadLineAsync(_cts.Token);
                if (line == null) return;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                string? id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                switch (type) {
                    case "hello": {
                        string token = root.TryGetProperty("token", out var tk) ? tk.GetString() ?? "" : "";
                        if (token != _token) {
                            await writer.WriteLineAsync(Reply(id, false, null, "token 不匹配"));
                            return;
                        }
                        // **时间线归零（V43）**：插件每次 activate 都会重新 `hello`，而它自己的计数器
                        // 也从 0 开始。复用"仍然存活的引擎"时若不同步归零，插件会读到上一次会话的陈旧音频。
                        RewindTimeline();
                        var payload = JsonSerializer.Serialize(new {
                            shmName = _shm.Name,
                            renderAheadFrames = _shm.RenderAheadFrames,
                            engineVersion = typeof(EngineHost).Assembly.GetName().Version?.ToString() ?? "0.0.0",
                            latencySamples = _shm.RenderAheadFrames,
                            sampleRate = _sampleRate,
                            steadyChunkFrames = _steadyChunkFrames,
                            firstChunkFrames = _firstChunkFrames,
                            internalRenderAhead = _renderAheadSamples,
                            commitAhead = _commitAheadSamples,
                        });
                        await writer.WriteLineAsync(Reply(id, true, payload, null));
                        break;
                    }
                    case "loadVoicebank": {
                        string path = root.TryGetProperty("path", out var pe) ? pe.GetString() ?? "" : "";
                        if (path.Length == 0 || !Directory.Exists(path)) {
                            await writer.WriteLineAsync(Reply(id, false, null, $"音源目录不存在：{path}"));
                            break;
                        }
                        var loadWatch = System.Diagnostics.Stopwatch.StartNew();
                        LoadVoicebank(path);          // 挂载 + 优先预热（全量预热在后台继续）
                        lock (_voicesLock) _voices.Clear();
                        var payload = JsonSerializer.Serialize(new {
                            name = _voicebank?.Name,
                            phonemes = _voicebank?.Entries.Count ?? 0,
                            wavs = _voicebank?.DistinctWavFiles.Count() ?? 0,
                            encoding = _voicebank?.TextEncoding,
                            prewarmMs = loadWatch.ElapsedMilliseconds,
                            bytes = _cache.Bytes,
                        });
                        await writer.WriteLineAsync(Reply(id, true, payload, null));
                        break;
                    }
                    case "unloadVoicebank":
                        lock (_voicesLock) _voices.Clear();
                        _ready = false;
                        _voicebank = null;
                        Console.Error.WriteLine("[engine] 音源已卸载");
                        await writer.WriteLineAsync(Reply(id, true, null, null));
                        break;
                    case "setLyrics": {
                        // 契约：lines 是"音节序列"，按顺序消耗；keySwitch 区间内的音符会复位（Alter/Ego 风格）
                        var lyrics = new List<string>();
                        if (root.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array) {
                            foreach (var group in lines.EnumerateArray()) {
                                if (group.ValueKind == JsonValueKind.Array) {
                                    foreach (var item in group.EnumerateArray()) {
                                        string? s = item.GetString();
                                        if (!string.IsNullOrWhiteSpace(s)) lyrics.Add(s);
                                    }
                                } else if (group.ValueKind == JsonValueKind.String) {
                                    string? s = group.GetString();
                                    if (!string.IsNullOrWhiteSpace(s)) lyrics.Add(s);
                                }
                            }
                        }
                        if (lyrics.Count == 0) {
                            await writer.WriteLineAsync(Reply(id, false, null, "setLyrics: lines 为空"));
                            break;
                        }
                        lock (_lyricLock) {
                            _lyrics = lyrics.ToArray();
                            _lyricIndex = 0;
                            _keySwitchLow = root.TryGetProperty("keySwitchLow", out var kl) ? kl.GetInt32() : -1;
                            _keySwitchHigh = root.TryGetProperty("keySwitchHigh", out var kh) ? kh.GetInt32() : -1;
                        }
                        Console.Error.WriteLine($"[engine] 歌词表：{_lyrics.Length} 个音素，" +
                                                $"key switch [{_keySwitchLow}, {_keySwitchHigh}]");
                        // **K5 B3**：setLyrics 带来 keyswitch ⇒ 此刻才能判 `[bind] note` 与它的区间重叠。
                        CheckNoteKeySwitchOverlap();
                        await writer.WriteLineAsync(Reply(id, true,
                            JsonSerializer.Serialize(new { count = _lyrics.Length }), null));
                        break;
                    }
                    case "setMapping": {
                        // 契约：map:[{cc,target,curve}]。M1 只做校验与存储（CC 事件的处理在 M3）。
                        var entries = new List<string>();
                        if (root.TryGetProperty("map", out var map) && map.ValueKind == JsonValueKind.Array) {
                            foreach (var item in map.EnumerateArray()) {
                                int cc = item.TryGetProperty("cc", out var c) ? c.GetInt32() : -1;
                                string target = item.TryGetProperty("target", out var tg) ? tg.GetString() ?? "" : "";
                                if (cc < 0 || cc > 127) {
                                    await writer.WriteLineAsync(Reply(id, false, null, $"setMapping: cc 越界 {cc}"));
                                    return;
                                }
                                if (target.Length == 0) {
                                    await writer.WriteLineAsync(Reply(id, false, null, "setMapping: target 为空"));
                                    return;
                                }
                                entries.Add($"{cc}->{target}");
                            }
                        }
                        lock (_lyricLock) _mapping = entries.ToArray();
                        Console.Error.WriteLine($"[engine] CC 映射：{(entries.Count == 0 ? "（清空）" : string.Join("，", entries))}");
                        await writer.WriteLineAsync(Reply(id, true,
                            JsonSerializer.Serialize(new { count = entries.Count }), null));
                        break;
                    }
                    case "renderRange": {
                        long start = root.TryGetProperty("startSample", out var ss) ? ss.GetInt64() : 0;
                        long end = root.TryGetProperty("endSample", out var ee) ? ee.GetInt64() : 0;
                        if (end <= start) {
                            await writer.WriteLineAsync(Reply(id, false, null, "renderRange: endSample 必须大于 startSample"));
                            break;
                        }
                        // 离线渲染的语义：引擎照常"按块渲染并提交到环"，只是**不等实时时钟**；
                        // 插件在 process() 里连续读即可。这里记录区间，由提交线程推进进度并回报。
                        Interlocked.Exchange(ref _rangeStart, start);
                        Interlocked.Exchange(ref _rangeEnd, end);
                        Interlocked.Exchange(ref _rangeReported, -1);
                        Console.Error.WriteLine($"[engine] 离线区间 [{start}, {end})（{end - start} 帧）");
                        await writer.WriteLineAsync(Reply(id, true,
                            JsonSerializer.Serialize(new { startSample = start, endSample = end }), null));
                        break;
                    }
                    case "setRenderAhead": {
                        int frames = root.TryGetProperty("frames", out var fr) ? fr.GetInt32() : 0;
                        if (frames < 64 || frames > _sampleRate) {
                            await writer.WriteLineAsync(Reply(id, false, null, $"setRenderAhead: frames 越界 {frames}"));
                            break;
                        }
                        Interlocked.Exchange(ref _commitAheadSamples, frames);
                        _shm.RenderAheadFrames = frames;   // 插件据此重算 PDC
                        await writer.WriteLineAsync(Reply(id, true,
                            JsonSerializer.Serialize(new { renderAheadFrames = frames }), null));
                        break;
                    }
                    case "stats": {
                        string payload = JsonSerializer.Serialize(new {
                            underruns = _shm.UnderrunCount,
                            overruns = _shm.OverrunCount,
                            voicebank = _voicebank?.Name,
                            prewarmMs = _prewarmMs,
                            cacheBytes = _cache.Bytes,
                            cacheHitRate = _cache.HitRate,
                            activeVoices = _voices.Count,
                            voiceSteals = Interlocked.Read(ref _voiceSteals),
                            // **V73：起音/停音的账** —— 用于判断"松开不停"到底是
                            // 宿主没发 note_off、插件丢了、还是引擎没处理 ✓
                            notesStarted = Interlocked.Read(ref _notesStarted),
                            noteOffsApplied = Interlocked.Read(ref _noteOffsApplied),
                            noteOffsPending = Interlocked.Read(ref _pendingNoteOffCount),
                            notesReleasedBeforeStart = Interlocked.Read(ref _notesReleasedBeforeStart),
                            renderedFrames = _renderedFrames,
                            renderFrontier = FinalFrontier(),
                            commitFrontier = _commitFrontier,
                            playhead = _shm.Playhead,
                            steadyChunkFrames = _steadyChunkFrames,
                            firstChunkFrames = _firstChunkFrames,
                        });
                        // **K3b**：new 态追加只读诊断字段（`ready` 供微型宿主判就绪；legato 计数供 B4）。
                        // **classic 不追加** ⇒ classic 的 stats 响应**逐字节不变**（零变化）。
                        if (_synthKernel.Enabled) {
                            payload = payload[..^1]
                                + $",\"ready\":{(_ready ? "true" : "false")}"
                                + $",\"legatoEnabled\":{(_legatoEnabled ? "true" : "false")}"
                                + $",\"legatoChains\":{Interlocked.Read(ref _legatoChains)}"
                                + $",\"legatoSkips\":{Interlocked.Read(ref _legatoSkips)}}}";
                        }
                        await writer.WriteLineAsync(Reply(id, true, payload, null));
                        break;
                    }
                    case "bye":
                        // 契约 §3：bye 是"发完即退"，引擎不回响应。但**必须真的退出**——
                        // 早先只取消内部 CTS，Main 还在等 Ctrl+C，于是"bye 之后进程不退"。
                        Console.Error.WriteLine("[engine] 收到 bye，准备退出");
                        ShutdownRequested.Set();
                        _cts.Cancel();
                        return;
                    default:
                        await writer.WriteLineAsync(Reply(id, false, null,
                            $"未实现的消息类型: {type}（见 docs/01-ipc-protocol.md §3 与 docs/02-roadmap.md M1）"));
                        break;
                }
            }
        } catch (OperationCanceledException) {
            // 正常退出
        } catch (Exception e) {
            Console.Error.WriteLine($"[engine] 控制连接异常: {e.Message}");
        } finally {
            lock (_clientsLock) _clients.Remove(control);
        }
    }

    static string Reply(string? id, bool ok, string? data, string? error) {
        var obj = new Dictionary<string, object?> { ["id"] = id, ["success"] = ok };
        obj["data"] = data != null ? JsonSerializer.Deserialize<JsonElement>(data) : null;
        obj["error"] = error;
        return JsonSerializer.Serialize(obj);
    }

    public string HandshakeJson() => JsonSerializer.Serialize(new {
        port = Port, token = _token, shmName = _shm.Name, pid = Environment.ProcessId,
    });

    public OuLiveSharedMemory Shared => _shm;

    public void Dispose() {
        _cts.Cancel();
        try {
            _asyncLog.CompleteAdding();
            _asyncLogThread?.Join(1000);
        } catch { }
        if (_originalError != null) {
            try { Console.SetError(_originalError); } catch { }
        }
        _shm.ClearAlive();
        _listener?.Stop();
        _shm.Dispose();
        _cts.Dispose();
    }
}
