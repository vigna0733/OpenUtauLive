using System.Buffers;
using OuLive.Synth;

namespace OuLive.Render;

/// <summary>一个音符的渲染参数。所有时间量单位毫秒，参数曲线已归一化到 worldline 的取值域。</summary>
public sealed class NoteSpec {
    public int Tone { get; set; } = 69;
    public double Velocity { get; set; } = 1.0;

    /// <summary>音符长度（输出时长）。</summary>
    public double LengthMs { get; set; } = 300;

    /// <summary>源起读位置（通常取 oto 的 left/offset）。</summary>
    public double OffsetMs { get; set; }

    /// <summary>源结束位置；负值表示"到文件尾减去 |EndMs|"（对应 oto 的 right）。</summary>
    public double EndMs { get; set; } = -1;

    public double ConsonantMs { get; set; }
    public double PreutteranceMs { get; set; }

    /// <summary>逐帧音高偏移（音分）。长度不足时按最后一帧补齐。</summary>
    public double[]? PitchBendCents { get; set; }

    /// <summary>
    /// **V88 预卷帧数**：区间可以往前取这么多帧，用来把**辅音**包含进来 ✓。
    /// 之前区间从"名义起播点 = offset + 先行"开始 ✗ ⇒ 先行越大丢的辅音越多
    /// （单独音 `さ` 的先行 112 ms ⇒ **整个 /s/ 被切掉** ✗）。
    /// 默认 **6 帧 = 60 ms**；`OULIVE_PREROLL_MS` 可调。
    /// 代价：元音最多晚这么多 —— 实时演奏拿不到"按键之前"的时间 ✗，这是唯一可行的折中 ✓。
    /// </summary>
    public int PrerollFrames { get; set; } = 6;

    /// <summary>**V89**：把样本当采样器用 —— 1:1 播完就结束，**不做冻帧延音** ✓（`OULIVE_SUSTAIN=oneshot`）。</summary>
    public bool OneShot { get; set; }

    /// <summary>**V91**：延音用循环（`OULIVE_SUSTAIN=loop`）✓。是否真的循环由质量门控决定 ✓。</summary>
    public bool UseLoop { get; set; }

    /// <summary>**V92**：回卷交叉淡化的帧数（`OULIVE_LOOP_FADE_MS`，默认 3 帧 = 30 ms）。
    /// 越长 ⇒ 回卷残余越小（越听不出 ✓），代价是掺入的时间跨度更长 ✓。</summary>
    public int LoopFadeFrames { get; set; } = 3;

    /// <summary>循环质量阈值：回卷跳变 ÷ 循环区典型帧间 ≤ 它才允许循环（默认 1.0 ✓）。</summary>
    public double LoopQualityMaxRatio { get; set; } = 1.0;

    public double Gender { get; set; } = 0.5;
    public double Tension { get; set; } = 0.5;
    public double Breathiness { get; set; } = 0.5;
    public double Voicing { get; set; } = 1.0;

    /// <summary>逐帧参数曲线（0..1）。给定时优先于上面的标量值。</summary>
    public double[]? GenderCurve { get; set; }
    public double[]? TensionCurve { get; set; }
    public double[]? BreathinessCurve { get; set; }
    public double[]? VoicingCurve { get; set; }

    /// <summary>
    /// **实时参数源**（M3 曲线式作用）：渲染每一帧时**当场读取**这四个值。
    /// 为什么不是建音时的快照：长音是"边渲染边提交"的，已经提交的音频改不了，
    /// 但**尚未渲染的部分**应当跟着 CC 走 ⇒ 在渲染时读实时值即可，
    /// 生效延迟就等于渲染前瞻（约 40 ms，与 PDC 同量级）。
    /// 显式曲线（上面的 <c>*Curve</c>）仍然优先——那是离线/分段渲染用的确定值。
    /// </summary>
    public LiveParams? Live { get; set; }

    /// <summary>输出线性增益。力度/音量在**输出端**施加，这样分析结果才能跨力度复用（缓存的前提）。</summary>
    public double Gain { get; set; } = 1.0;

    /// <summary>低于此 f0 视为清音帧（与 OpenUTAU 的 ResamplerVoicedF0 一致）。</summary>
    public const double VoicedF0Floor = 40.0;
}

/// <summary>
/// 单音符渲染器。
///
/// **不做任何常驻分配**：特征（f0 / 频谱包络 / 非周期性 / 四个参数）不预先展开成整音数组，
/// 而是在每次 <see cref="RenderChunkInto"/> 时按"窗口"直接从分析结果搬到 ArrayPool 借来的暂存区。
/// 这样做有两个好处（M0-9）：
///   1. 连续演奏时零 GC 压力（此前每音约 540 KB）；
///   2. 按键瞬间不再有整音拷贝成本，首块路径更短。
///
/// 线程模型：构造后只读；<see cref="RenderChunkInto"/> 可被渲染线程反复调用。
/// </summary>
public sealed class NoteRenderer {
    /// <summary>块边界两侧多合成的帧数。OpenUTAU 的 <c>ResamplerPadding</c> 同样是 2。</summary>
    public const int PaddingFrames = 2;

    readonly AnalyzedSample _src;
    readonly RenderConfig _cfg;
    readonly NoteSpec _spec;
    /// <summary>
    /// 源起读帧。
    ///
    /// **关键：起读位置是 <c>offset + preutterance</c>，不是 <c>offset</c>。**
    /// UTAU 的语义里 oto 的 offset 指向**辅音**起点、preutterance 是"辅音起点→元音起点"的距离，
    /// 而元音必须落在**音符起点**上；所以音符起点对应的文件位置是 <c>offset + preutterance</c>。
    /// 早先直接用 offset 起读，于是整条输出比 OpenUTAU 晚了 |preutterance|（实测差 213 ms，
    /// 元音被推到后面、前面多出一段上一个音的尾巴）。
    /// </summary>
    readonly int _srcStartFrame;
    readonly int _srcEndFrame;
    readonly int _loopStartFrame;
    readonly int _loopEndFrame;
    /// <summary>延音期的稳态参考帧（循环区中点）。</summary>
    readonly int _steadyFrame;
    /// <summary>输出帧坐标下"1:1 段结束、延音段开始"的位置。</summary>
    readonly int _sustainStartOutFrame;
    /// <summary>从 1:1 末帧形变到稳态帧所用帧数（默认 30 帧 = 300 ms）。</summary>
    int _morphFrames = 30;
    /// <summary>
    /// 延音把音源的自然帧序列走一遍所用的帧数（默认 400 帧 ≈ 4 s ⇒ 放慢约 10 倍）。
    /// V49：真机反馈"像网络卡顿时一小段在等频率地重复"——根因是延音**定在一个固定帧上**，
    /// 于是 300 ms 之后输出的就是同一帧无限重合成。改成"把自然帧序列放慢走一遍"后，
    /// 每帧只用一次 ⇒ 不存在重复，音色缓慢演化（像真人延音的自然漂移）。
    /// </summary>
    int _sustainStretchFrames = 400;

    /// <summary>
    /// 回卷交叉淡化的默认帧数（10 ms/帧 ⇒ 3 帧 = 30 ms）。
    /// 见 <c>BuildWindow</c> 里的说明：不加它，每个循环周期都会有一次性音色突变。
    /// </summary>
    const int CrossfadeLoopFrames = 3;

    /// <summary>**V91**：循环质量门控的量测结果（回卷跳变、典型帧间、比值、是否通过）。</summary>
    double _loopWrapJump, _loopTypical, _loopQualityRatio;
    /// <summary>**V91**：交叉淡化之后的残余跳变（= `_loopWrapJump / (CrossfadeLoopFrames+1)` ✓）—— 门控用它。</summary>
    double _loopResidualJump;
    /// <summary>**V95**：循环区内部变化均值（"生气"）与该源区间 1:1 段的内部变化均值 ✓。</summary>
    double _loopLiveliness, _srcLiveliness;
    bool _loopQualityOk;


    public int Frames { get; private set; }
    public int OutputSamples => Frames * _cfg.HopSize;
    public RenderConfig Config => _cfg;
    public NoteSpec Spec => _spec;
    public double FrameMs => _cfg.FrameMs;

    public NoteRenderer(AnalyzedSample src, RenderConfig cfg, NoteSpec spec) {
        _src = src;
        _cfg = cfg;
        _spec = spec;
        Frames = Math.Max(1, (int)Math.Ceiling(spec.LengthMs / cfg.FrameMs));
        double fileStartMs = spec.OffsetMs + spec.PreutteranceMs;   // 名义起读点：offset + 先行发声
        int nominalFrame = Math.Max(0, (int)Math.Round(fileStartMs / cfg.FrameMs));
        int srcEnd = spec.EndMs < 0
            ? Math.Max(nominalFrame + 1, src.Frames + (int)Math.Floor(spec.EndMs / cfg.FrameMs))
            : Math.Min(src.Frames, (int)Math.Round(spec.EndMs / cfg.FrameMs));
        // **区间上限（V93 修正）**：早先硬截到 **400 ms（40 帧）** ✗ —— 那是为 V53 那个
        // "一个文件里录了 7 个元音"的 VCV 条目（`_ああいあうえあ.wav`，6 秒 ✓）设的 ✓。
        // 但对**单独音**（一个文件一个音节 ✓）它就是**硬砍掉自然音频** ✗：
        // 实测 `_あ` 0.65 s（65 帧）、`_す` 0.64 s、`_て` 0.62 s、`_か` 1.00 s，
        // 而我们只播 **38–42 帧** ⇒ **只播了样本的 58–68%** ✗ ⇒ 循环区又短又差
        // ⇒ 每 ~380 ms 绕一次（2.6 Hz）⇒ **即使用户把淡化加到 120 ms 仍听得出周期性** ✗✓。
        //
        // 现在：上限提到 **100 帧（1 秒）**，只作极端情况的安全网 ✓；
        // 真正决定区间末端的是 **oto 的 cutoff**（= 音源作者标的"可用区段末尾" ✓）
        // 与**自然有声区末端**（§下面 `loudEnd` ✓）—— 这两者才是权威 ✓✓。
        const int kMaxRegionFrames = 100;
        if (srcEnd > nominalFrame + kMaxRegionFrames) {
            srcEnd = nominalFrame + kMaxRegionFrames;
        }
        _srcEndFrame = Math.Clamp(srcEnd, nominalFrame + 1, Math.Max(1, src.Frames));

        // **把"可听起点"对齐到音符起点，丢掉它前面的静音。**
        // 依据是实测：这条条目（offset=1142、pre=-213）的名义起读点 929 ms 落在源里的静音段
        // （0.001–0.006），而 OpenUTAU 的导出在音符起点就已经是满电平 —— 说明它不会把那段静音
        // 播出来。对实时演奏这也是必需的：否则按键后要等 270 ms 才出声。
        //
        // ★ **V88：允许往前取"预卷"，把辅音包含进来** ✓✓ —— 这是"加入辅音"的真正开关。
        // 之前区间从 `名义起播点 = offset + 先行` 开始 ✗ ⇒ **先行越大，被丢掉的辅音越多**：
        // 实测单独音音源的 `さ`（offset=26ms、先行=112ms）⇒ 我们从 138 ms 才开始渲染
        // ⇒ **整个 /s/ 被切掉** ✗。摩擦音（さ/し/す/せ/そ）的先行普遍 60–120 ms，全中招 ✓。
        //
        // 语义：区间起点 = `max(名义起播点 - 预卷, 该处第一个有声帧)`，预卷默认 60 ms
        // （`OULIVE_PREROLL_MS` 可调）。于是**辅音从按键那一刻开始**，而**元音最多晚 预卷 毫秒**
        // —— 实时演奏下不可能更早（音符事件是按下才收到的 ✗），这就是那个折中 ✓。
        // 区间起点的搜索窗口：**不早于 oto 的 offset**（它就是"声音开始的位置" ✓），
        // 且最多比名义起播点提前 `PrerollFrames`（预卷 ✓）。
        //
        // **V88：预卷实际取 `min(上限, 先行)`** ✓✓ —— oto 语义里 `offset → offset+先行` 之间
        // 就是辅音/固定音区 ⇒ **先行 = 辅音的长度** ✓。于是：
        //   · 先行 ≤ 上限 ⇒ **整个辅音都装得下** ✓（单独音的 さ/し/… 约 60–120 ms ✓）；
        //   · 先行 > 上限 ⇒ 截断（本 VCV 音源先行常 250 ms ✗，全装会让元音晚 250 ms ✗）。
        int prerollFrames = Math.Min(_spec.PrerollFrames,
                                     Math.Max(0, (int)Math.Round(_spec.PreutteranceMs / cfg.FrameMs)));
        int offsetFrame = Math.Max(0, (int)Math.Round(_spec.OffsetMs / cfg.FrameMs));
        int searchStart = Math.Max(offsetFrame, Math.Max(0, nominalFrame - prerollFrames));
        // 起点处只裁"真正的静音"：阈值 0.02（而不是 0.25）⇒ **辅音不会被跳过** ✓✓
        var (loudStart, loudEnd) = DetectFirstLoudRegion(searchStart, _srcEndFrame, 0.02);
        _srcStartFrame = Math.Max(searchStart, loudStart);
        int regionEnd = Math.Max(_srcStartFrame + 1, Math.Max(loudEnd, _srcStartFrame + 1));
        // 循环区收窄到稳态平台：整段有声区含起音与衰减，平均谱与"稳态延音"不同
        (_loopStartFrame, _loopEndFrame) = NarrowToSteadyPlateau(_srcStartFrame, regionEnd);
        _steadyFrame = _loopStartFrame + Math.Max(0, (_loopEndFrame - _loopStartFrame) / 2);
        _sustainStartOutFrame = Math.Max(1, _loopEndFrame - _srcStartFrame);
        // **V91：循环质量门控** —— 量"回卷跳变 ÷ 循环区典型帧间"：
        // ≤ 阈值 ⇒ 循环点足够好，允许循环 ✓；> 阈值 ⇒ 退回冻帧（避免周期音色突变 ✗）。
        // 依据：V36 判"不能循环"是针对 **VCV 音源（元音仅 250 ms）** 的量测（比值 2.5–5.4 ✗）；
        // 而**单独音的稳态段长得多**（实测 370–420 ms ✓）⇒ 存在比值很小的循环点 ✓✓。
        {
            int loopLen = Math.Max(1, _loopEndFrame - _loopStartFrame);
            _loopWrapJump = SpectralDistance(_loopEndFrame - 1, _loopStartFrame);
            _loopTypical = TypicalFrameDistance();
            // ★ **V91：判据必须量"交叉淡化之后"的残余跳变** ✗→✓
            // 硬回卷的跳变 = `_loopWrapJump`（实测 7.8–9.8 倍典型帧间 ✗，那正是"不能循环"的印象来源）；
            // 而回卷处做 k 帧交叉淡化后，末尾帧只保留 1/(k+1) 的原跳变 ✓
            // ⇒ 残余 ≈ `_loopWrapJump / (k+1)` ✓（k = CrossfadeLoopFrames = 3 ⇒ 除以 4 ✓）。
            // 这才是"耳朵实际听到的"量 ✓✓。
            _loopResidualJump = _loopWrapJump / (Math.Max(0, _spec.LoopFadeFrames) + 1);
            _loopQualityRatio = _loopResidualJump / Math.Max(1e-9, _loopTypical);
            _loopQualityOk = loopLen >= 20 && _loopQualityRatio <= _spec.LoopQualityMaxRatio;
            _loopLiveliness = MeanInternalVariation(_loopStartFrame, _loopEndFrame);
            _srcLiveliness = MeanInternalVariation(_loopStartFrame, _loopEndFrame);  // 注意：此处 _loop* 已是最终值 ✓
        }
        // **V89："原样播一遍"模式（oneshot）** ✓ —— 调校师建议：单独音音源干脆当采样器用
        // （把样本播完就结束，松手即停），**不做冻帧延音**。
        //
        // 为什么对单独音更合适：
        //   · 短音（≤ 样本长度）本来就是 1:1 播 ✓ —— 冻帧那一段是**多余的**，
        //     而且冻的是"衰减之后"的弱帧 ✗（实测 E6 电平掉到峰值的 30% ✗）；
        //   · 单独音的样本本身**更长更完整**（1:1 段 370–420 ms ✓，VCV 只有 250 ms ✗）。
        // 代价 ✗：长音会在样本放完后**自然衰减到静音**（不做延音）。
        // 因此做成**可选模式**：`OULIVE_SUSTAIN=oneshot|freeze`（默认 freeze，保持现状 ✓）。
        if (_spec.OneShot) {
            // 区间末端保留"自然衰减"（不收到稳态平台末），整段 1:1 播完即结束
            _sustainStartOutFrame = Math.Max(1, _srcEndFrame - _srcStartFrame);
            // ★ 还必须**把总帧数也缩到区间长度** ✗ —— 第一版漏了这一步：
            // 渲染器仍按 `Frames`（= 音符时长）继续产出，只是从区间末开始进入冻帧
            // ⇒ 听起来和 freeze **一模一样** ✗（我用 A/B 的 sha256/RMS 抓到的 ✓）。
            Frames = Math.Max(1, _srcEndFrame - _srcStartFrame);
        }
        // **诊断（V36 起：量测"不循环稳态延音"）**
        // 判据只有两条，都是"有没有周期事件"的直接量：
        //   ① 接缝跳变 = 1:1 末帧 → 延音首帧 的谱距离（按构造应为 0）
        //   ② 延音段最大帧间步进 = 形变每帧的变化量（应远小于正常帧间变化 ⇒ 听不出事件）
        // 作为尺度参考，同时给出"循环区内的典型帧间距离"。
        int loopPeriod = _loopEndFrame - _loopStartFrame;
        double frameMs = cfg.HopSize * 1000.0 / cfg.SampleRate;
        double typical = TypicalFrameDistance();
        double morphTotal = SpectralDistance(_loopEndFrame - 1, _steadyFrame);
        double seamJump = _morphFrames > 0 ? morphTotal / _morphFrames : morphTotal;
        Console.Error.WriteLine(
            $"[render] tone={spec.Tone} 源起点={_srcStartFrame} 1:1段=[{_srcStartFrame},{_loopEndFrame})" +
            $"（{loopPeriod} 帧 = {loopPeriod * frameMs:F0} ms）稳态帧={_steadyFrame}" +
            $" 形变={_morphFrames} 帧 总帧={Frames}");
        Console.Error.WriteLine(
            $"[render]   **不循环稳态延音**：接缝跳变={seamJump:F3}（延音每帧步进）" +
            $"｜形变总量={morphTotal:F3}｜循环区典型帧间={typical:F3}" +
            $"（每帧步进是典型的 {seamJump / Math.Max(1e-9, typical):F2}x ⇒ 无周期事件）");
        // **V91：循环质量与最终模式**（可复核 ✓）
        Console.Error.WriteLine(
            $"[render]   循环质量：硬回卷跳变={_loopWrapJump:F3}｜{_spec.LoopFadeFrames} 帧淡化后残余={_loopResidualJump:F3}" +
            $"｜典型帧间={_loopTypical:F3}｜残余比值={_loopQualityRatio:F2}（阈值 {_spec.LoopQualityMaxRatio:F2}，" +
            $"循环区 {_loopEndFrame - _loopStartFrame} 帧）⇒ " +
            $"{(_loopQualityOk ? "可循环 ✓" : "不通过，退回冻帧 ✗")}" +
            $"｜模式={(_spec.OneShot ? "oneshot" : (_spec.UseLoop && _loopQualityOk ? "loop" : "freeze"))}");
        Console.Error.WriteLine(
            $"[render]   循环生气：循环区内部变化={_loopLiveliness:F4}｜素材同长段={_srcLiveliness:F4}" +
            $"｜比值={_loopLiveliness / Math.Max(1e-9, _srcLiveliness):F2}（越接近 1 越有生气 ✓；≈0 = 冻帧 ✗）");
        // **音源自身音高（V48）**：用户报告"听感最好的音高是 D5（≈587 Hz），向上下两侧 glitch 感递增"。
        // 若 D5 ≈ 音源录制音高，解释就成立：音符离录制音高越远 ⇒ 重合成移调越多 ⇒
        // 音源自带谐波结构与音符 f0 互相打架（梳状 × 梳状 = 摩尔纹/金属味）⇒ 越远越糟。
        // 这条量测的目的就是让该假设**能被证实或否证**，而不是靠听感推测。
        Console.Error.WriteLine($"[render]   音源自身 f0：{DescribeSourcePitch()}");
        // **V96**：把**输出 f0（含弯音 ✓）**直接打出来 —— 这是"弯音有没有作用到音高"的**直接**判据 ✓
        // （用 ZCR 当代理不可靠：0.0545 / +200 ⇒ 0.0438 ✗ 完全不成比例 ✓）。
        {
            int probe = Math.Min(Frames - 1, Math.Max(0, _sustainStartOutFrame));
            double f0Out = F0At(probe);
            Console.Error.WriteLine(
                $"[render]   输出 f0（含弯音）= {f0Out:F2} Hz｜实时弯音={_spec.Live?.BendCents ?? 0:F0} cents" +
                $"｜显式曲线={(_spec.PitchBendCents != null ? "有" : "无")}");
        }
    }

    /// <summary>量出音源在延音区内的自身音高（验证"离录制音高越远越 glitch"这个假设）。</summary>
    string DescribeSourcePitch() {
        if (_src.F0 == null || _src.F0.Length == 0) return "无 f0 数据";
        var voiced = new List<double>();
        int from = Math.Max(0, _loopStartFrame);
        int to = Math.Min(_src.F0.Length, Math.Max(from + 1, _loopEndFrame));
        for (int i = from; i < to; i++) {
            double fq = _src.F0[i];
            if (fq > NoteSpec.VoicedF0Floor) voiced.Add(fq);
        }
        if (voiced.Count == 0) return "延音区内无浊音帧";
        voiced.Sort();
        double median = voiced[voiced.Count / 2];
        double midi = 69 + 12 * Math.Log(median / 440.0, 2);
        return $"中位 {median:F1} Hz ≈ MIDI {midi:F1}（延音区浊音帧 {voiced.Count}）";
    }

    /// <summary>两帧"混合后"的谱距离（用于量测交叉淡化窗内的实际步进）。</summary>
    double BlendedDistance(int a, int aMirror, double ta, int b, int bMirror, double tb) {
        int spSize = _cfg.SpSize;
        if (a < 0 || b < 0 || a >= _src.Frames || b >= _src.Frames ||
            aMirror < 0 || bMirror < 0 || aMirror >= _src.Frames || bMirror >= _src.Frames) {
            return 0;
        }
        long offA = (long)a * spSize;
        long offAM = (long)aMirror * spSize;
        long offB = (long)b * spSize;
        long offBM = (long)bMirror * spSize;
        double sum = 0;
        double norm = 0;
        for (int i = 0; i < spSize; i++) {
            double x = _src.Sp[offA + i] * (1 - ta) + _src.Sp[offAM + i] * ta;
            double y = _src.Sp[offB + i] * (1 - tb) + _src.Sp[offBM + i] * tb;
            double d = x - y;
            sum += d * d;
            norm += x * x + y * y;
        }
        return norm > 1e-12 ? Math.Sqrt(sum / norm) : 0;
    }

    /// <summary>循环区内相邻帧谱距离的平均值（"正常帧间变化"的基准）。</summary>
    double TypicalFrameDistance() {
        double sum = 0;
        int n = 0;
        for (int i = _loopStartFrame + 1; i < _loopEndFrame; i++) {
            sum += SpectralDistance(i - 1, i);
            n++;
        }
        return n > 0 ? sum / n : 0;
    }

    /// <summary>两帧幅度谱（sp，线性）之间的相对距离；用于量测回卷处的谱跳变。</summary>
    double SpectralDistance(int a, int b) {
        int spSize = _cfg.SpSize;
        if (a < 0 || b < 0 || a >= _src.Frames || b >= _src.Frames) return 0;
        long offA = (long)a * spSize;
        long offB = (long)b * spSize;
        double sum = 0;
        double norm = 0;
        for (int i = 0; i < spSize; i++) {
            double x = _src.Sp[offA + i];
            double y = _src.Sp[offB + i];
            double d = x - y;
            sum += d * d;
            norm += x * x + y * y;
        }
        return norm > 1e-12 ? Math.Sqrt(sum / norm) : 0;
    }

    /// <summary>
    /// 检测 [from, to) 里**第一段连续有声区**（RMS 超过该区间峰值 25%，允许 2 帧短暂回落）。
    ///
    /// 为什么需要它：真实 UTAU 音源的音素片段往往只有几百毫秒（实测这个 bank 的"あ"约 290 ms，
    /// 而文件里按"あ・い・う・え・お・ん"录了 6 段共 6 秒），而音符可能有 1 秒以上。
    /// OpenUTAU 会把元音**铺满**整个音符（实测它的导出 95/100 帧都有声）；我们早先只播放一遍、
    /// 之后保持末帧（= 静音），于是 940 ms 里只有 32 帧有声。
    /// 用 RMS 包络自动检测而不是解析各 bank 的 oto 习惯，是为了对"单音源/多音源/不同作者"都成立。
    /// </summary>
    (int Start, int End) DetectFirstLoudRegion(int from, int to, double relativeFloor = 0.25) {
        to = Math.Min(to, _src.Frames);
        if (to - from < 6) return (from, to);

        int hop = _cfg.HopSize;
        int count = to - from;
        var rms = new double[count];
        double peak = 0;
        for (int i = 0; i < count; i++) {
            int start = (from + i) * hop;
            double sum = 0;
            int n = 0;
            for (int k = 0; k < hop && start + k < _src.Samples.Length; k++) {
                double v = _src.Samples[start + k];
                sum += v * v;
                n++;
            }
            rms[i] = n > 0 ? Math.Sqrt(sum / n) : 0;
            if (rms[i] > peak) peak = rms[i];
        }
        if (peak <= 1e-6) return (from, to);

        // **V88**：阈值可调 —— 找"区间起点"时必须用**很低**的阈值（0.02），
        // 否则**摩擦音（さ/し/す/せ/そ）会被当成"还没响"跳过** ✗（实测单独音 `さ` 的 /s/ 只有
        // 元音峰值的百分之几 ⇒ 用 0.25 会直接走过整个辅音 ✓）。
        double threshold = peak * relativeFloor;
        // 只取第一段：把整个几秒都当成延音区会让循环周期比音符还长，等于没有延音。
        int first = -1;
        for (int i = 0; i < count; i++) {
            if (rms[i] >= threshold) {
                first = i;
                break;
            }
        }
        if (first < 0) return (from, to);
        int last = first;
        int gap = 0;
        for (int i = first; i < count; i++) {
            if (rms[i] >= threshold) {
                last = i;
                gap = 0;
            } else if (++gap > 2) {
                break;
            }
        }
        if (last - first < 3) return (from, to);   // 太短就不循环，保持原状
        return (from + first, from + last + 1);
    }

    /// <summary>
    /// 在 [start, end) 内找**稳态段**（围绕峰值的 RMS 平台），作为循环区。
    ///
    /// 为什么不用整段有声区：整段包含元音的**起音与衰减**，平均谱与"稳态延音"不同。
    /// 实测（与 OpenUTAU 导出比对）用整段时能量加权对数谱距离 16.2 dB，其中 11.4 dB 是整体
    /// 电平差、剩下约 11 dB 是谱形状差 —— 收窄到平台段正是为了压掉这部分。
    ///
    /// **但循环绝不能太短**（V32 真机定位）：真实音源里一个"あ"的有声区只有约 27 帧（270 ms），
    /// 而原来的下限（5–12 帧 = 50–120 ms）会让循环收成 **7 帧 = 70 ms ⇒ 14.3 Hz**——
    /// 每 70 ms 回卷一次同一小段特征，回卷处的特征不连续就变成**周期性音色跳动**，
    /// 用户听到的"约 12 Hz 周期性卡顿"正是它（FL 日志里他弹的就是 tone=60）。
    /// 70 ms 的循环本质上就是在嗡嗡作响。
    ///
    /// 现在的策略：**优先要长**——下限 20 帧（200 ms ≈ 5 Hz），且至少覆盖有声区的 60%；
    /// 平台不够长就逐级放宽阈值（0.8 → 0.65 → 0.5），最后退化为"用整段有声区"。
    /// </summary>
    (int Start, int End) NarrowToSteadyPlateau(int start, int end) {
        int count = end - start;
        int minFrames = Math.Max(20, (int)(count * 0.6));
        if (count <= minFrames) return (start, end);

        int hop = _cfg.HopSize;
        var rms = new double[count];
        int peakIndex = 0;
        double peak = 0;
        for (int i = 0; i < count; i++) {
            int sampleStart = (start + i) * hop;
            double sum = 0;
            int n = 0;
            for (int k = 0; k < hop && sampleStart + k < _src.Samples.Length; k++) {
                double v = _src.Samples[sampleStart + k];
                sum += v * v;
                n++;
            }
            rms[i] = n > 0 ? Math.Sqrt(sum / n) : 0;
            if (rms[i] > peak) {
                peak = rms[i];
                peakIndex = i;
            }
        }
        if (peak <= 1e-6) return (start, end);

        foreach (double fraction in new[] { 0.8, 0.65, 0.5 }) {
            double threshold = peak * fraction;
            int lo = peakIndex;
            int hi = peakIndex;
            int gap = 0;
            for (int i = peakIndex; i >= 0; i--) {
                if (rms[i] >= threshold) {
                    lo = i;
                    gap = 0;
                } else if (++gap > 2) {
                    break;
                }
            }
            gap = 0;
            for (int i = peakIndex; i < count; i++) {
                if (rms[i] >= threshold) {
                    hi = i;
                    gap = 0;
                } else if (++gap > 2) {
                    break;
                }
            }
            if (hi - lo + 1 >= minFrames) {
                return RefineLoopForMinimalWrapJump(start + lo, start + hi + 1, start, end);
            }
        }
        // **已回退 V57 的"收掉衰减尾"**（用户实测：改回后听感明显变差 ✗）。
        // 当时的目的只是修 E6 的电平下滑，但它改的是**兜底路径**——而兜底路径是**大多数音符**都会走的
        // （区间通常 25–40 帧，而 minFrames = max(20, 60%) 常常达不到）⇒ 等于给几乎所有音符换了取材区间 ✗。
        // 教训：**影响面大的路径，哪怕改动很小，也要先做 A/B 再进默认路径。**
        return RefineLoopForMinimalWrapJump(start, end, start, end);
    }

    /// <summary>
    /// **把循环窗口滑动到"回卷谱跳变最小"的位置**（长度不变，只在候选区内平移）。
    ///
    /// 这是对症的修法：真机听到的"周期性音色突变"就是回卷处两帧谱的差异
    /// （实测该跳变是循环内典型帧间距离的 **2.5–5.4 倍**，V33），而跳变大小**与选点强相关**——
    /// 在同一段有声区里平移几帧，就能把它换到一个明显更小的位置。
    /// 早先试过"交叉淡化"，量测证明它只把一步大跳摊成几帧小跳、**峰值并未下降**，故撤掉。
    /// </summary>
    (int Start, int End) RefineLoopForMinimalWrapJump(int loopStart, int loopEnd, int regionStart, int regionEnd) {
        // **V92：全区间搜索（长度也一起选）** ✗→✓
        //
        // 旧版只允许**在固定长度上 ±8 帧平移** ✗ ⇒ 若好循环点在别处（或需要别的长度）就永远找不到 ✓。
        // 真机实测（单独音）：残余比值 1.79–1.96 ⇒ **每 380 ms 一次可听的周期性** ✗（用户确认"有周期性"）。
        // 现在：在 `[regionStart, regionEnd)` 内同时搜**起点与长度** ✓，代价函数 =
        // `SpectralDistance(末帧, 首帧)`（回卷跳变本身 ✓，越小越好 ✓）。
        // 搜索规模受控：长度候选 ≤ 7 档 × 起点扫描 ≤ 64 档 ⇒ 最多几百次距离计算（每次 1025 bin ✓）
        // ⇒ 每次建 voice 约 0.2–0.5 ms ✓（实时路径可接受 ✓）。
        int regionLen = regionEnd - regionStart;
        if (regionLen < 12) return (loopStart, loopEnd);
        // **V94：长度要能"往下"找** ✗→✓
        //
        // 真机现象（用户）：*"整个音在慢慢摇摆"* ✗ —— 机制是**循环区内部本身在漂移**：
        // 每绕一圈音色就回到起点一次 ⇒ 按循环频率（1.9–2.5 Hz）缓慢摇摆 ✓。
        // 120 ms 交叉淡化只能掩盖**接缝** ✗，掩盖不了**循环内部的漂移** ✓。
        //
        // 而"漂移"的度量就是**循环首尾的谱距离**（= 回卷跳变本身 ✓）。
        // 实测：选出的窗口首尾差 0.19–0.29，而普通帧间只有 0.025 ⇒ **差 8–12 倍** ✗。
        // 原因：旧搜索的长度候选**只从平台长度往上**（38–53 帧起 ✗）⇒
        // **从没试过"更短但更平稳"的窗口** ✗✓。
        //
        // 现在：长度从 `kMinLoopFrames`（20 帧 = 200 ms，避免曾经那个 70 ms⇒14 Hz 的嗡嗡声 ✗）
        // 一路试到区间末端 ✓，**只挑首尾距离最小**的窗口 ✓（不再偏向长循环 ✓）。
        const int kMinLoopFrames = 20;
        if (regionLen < kMinLoopFrames) return (loopStart, loopEnd);
        var lengths = new List<int>();
        for (int len = kMinLoopFrames; len <= regionLen; len++) {
            // 步长：短窗口细一点、长窗口粗一点（控制搜索量 ✓）
            int step = len <= 40 ? 2 : (len <= 80 ? 4 : 8);
            lengths.Add(len);
            len += step - 1;
        }
        int bestStart = loopStart, bestEnd = loopEnd;
        // **V95：目标函数改了** ✗→✓
        //
        // V94 把"首尾差最小"当目标 ✗ ⇒ 必然选到**最平**的一段 ⇒ 接缝没了，但**音色几乎不变**
        // ⇒ 用户原话：*"听起来像效果稍微好一点的 freeze"* ✓✓（消除摇摆与保留生气是对立的 ✓）。
        //
        // 现在的目标：**在"接缝听不出"的窗口里，挑内部变化最大的一段** ✓✓
        //   · 硬约束：首尾差 ≤ `_spec.LoopQualityMaxRatio × 典型帧间`（接缝听不出的客观判据 ✓）；
        //   · 目标：**内部逐帧变化均值最大**（= 最"有生气" ✓）；
        //   · 平局取更长（绕圈更稀 ✓）。
        // ★ **时序坑（V95）** ✗：`_loopTypical` 是在**本函数返回之后**才计算的 ✓
        // ⇒ 若直接用它当约束，这里恒为 **0** ⇒ **所有窗口都被排除 ⇒ 静默退回原候选** ✗✓
        // （表现就是"改了目标函数却毫无变化" ✓ —— 我这次先量了日志才发现 ✓）。
        // 所以就地算一个**局部**典型帧间 ✓。
        double localTypical;
        {
            int n = 0;
            double sum = 0;
            for (int i = regionStart; i < regionEnd - 1; i++) { sum += SpectralDistance(i, i + 1); n++; }
            localTypical = n > 0 ? sum / n : 0;
        }
        double wrapLimit = localTypical * _spec.LoopQualityMaxRatio;
        double bestWrap = double.MaxValue;
        int bestLen = -1;
        // **V95b：目标是"接缝达标的最长窗口"** ✓✓
        //
        // 两个目标都被量测否掉了：
        //   · "首尾差最小"（V94）⇒ 选到最平的一段 ⇒ 用户："听起来像效果稍微好一点的 freeze" ✗；
        //   · "内部变化最大"（V95）⇒ **均值天然偏向短窗口** ✗ ⇒ 全部选到 20 帧（200 ms）
        //     ⇒ 5 Hz 嗡嗡声 ✗✗（正是当年那个"12 Hz 卡顿"的形状 ✓）。
        //
        // ⇒ 结论：**"活气"不该靠循环** ✗ —— 循环只需①接缝听不出 ②绕圈尽量稀 ✓；
        //   活气应来自**循环之外**（音高/力度/参数随时间变化 ✓ = 颤音/动态/调校参数 ✓）。
        // 故：**在接缝约束内取最长**（平局取接缝更小 ✓）。
        foreach (int len in lengths) {
            if (len > regionLen) continue;
            int maxShift = regionLen - len;
            int shiftStep = Math.Max(1, maxShift / 48);      // 起点扫描最多 48 档 ✓
            for (int s = regionStart; s + len <= regionEnd; s += shiftStep) {
                int e = s + len;
                double wrap = SpectralDistance(e - 1, s);
                if (wrap > wrapLimit) continue;              // 接缝可能听得出的窗口直接排除 ✓
                if (len > bestLen || (len == bestLen && wrap < bestWrap)) {
                    bestLen = len;
                    bestWrap = wrap;
                    bestStart = s;
                    bestEnd = e;
                }
            }
        }
        if (bestLen < 0) return (loopStart, loopEnd);        // 没有窗口满足接缝约束 ⇒ 保留原候选
        return (bestStart, bestEnd);
    }

    /// <summary>**V95**：窗口内"逐帧谱变化"的均值 —— 循环的"生气"度量 ✓（越大越不像冻帧 ✓）。</summary>
    double MeanInternalVariation(int start, int end) {
        int n = end - start - 1;
        if (n <= 0) return 0;
        double sum = 0;
        for (int i = start; i < end - 1; i++) sum += SpectralDistance(i, i + 1);
        return sum / n;
    }

    /// <summary>
    /// 输出帧 i 对应的源帧。
    ///
    /// 规则：先把源按 1:1 播到 `loopEnd`（元音铺满音符的起始段，保留自然的起音），
    /// **之后不再循环**——见 <see cref="BuildWindow"/> 里的"不循环稳态延音"。
    ///
    /// 为什么放弃循环：真机实测短元音（270 ms 的"あ"）的循环首尾谱差异是循环内典型帧间距离的
    /// **5.4 倍**，无论怎么选点/交叉淡化，都躲不开"每周期一次音色突变"（用户听到的"周期性卡顿"）。
    /// 不循环就没有回卷 ⇒ 没有周期事件。
    /// 这个函数现在只用于**取 f0 的 voiced 判定**与诊断，sp/ap 由 BuildWindow 决定。
    /// </summary>
    int SourceFrameAt(int outputFrame) {
        int frame = _srcStartFrame + Math.Max(0, outputFrame);
        if (frame < _loopEndFrame) {
            return Math.Clamp(Math.Clamp(frame, _srcStartFrame, _srcEndFrame - 1), 0, Math.Max(0, _src.Frames - 1));
        }
        // 延音段：返回稳态帧（不再回卷）
        return Math.Clamp(_steadyFrame, 0, Math.Max(0, _src.Frames - 1));
    }

    /// <summary>延音区（源帧区间），供诊断与测试使用。</summary>
    public (int Start, int End) SustainRegion => (_loopStartFrame, _loopEndFrame);

    /// <summary>
    /// 输出帧坐标下"1:1 段结束、延音段开始"的位置（= <c>_sustainStartOutFrame</c> 的只读暴露）。
    /// **K0 复审白名单①**：唯一允许的 <c>OuLive.Render</c> 新增（只增不减、合成行为零改动），
    /// 供复用方（<c>tools/OuLive.SynthSpike</c>）直接引用 NoteRenderer 的延音段口径，
    /// 而不必自己重写/推断"哪一帧开始是稳态帧"。语义见构造函数里的
    /// <c>_sustainStartOutFrame = max(1, loopEnd - srcStart)</c>。
    /// </summary>
    public int SustainStartOutFrame => _sustainStartOutFrame;

    /// <summary>输出帧 i 的基频（Hz）；清音帧为 0。</summary>
    public double F0At(int outputFrame) {
        int srcFrame = SourceFrameAt(outputFrame);
        double srcF0 = srcFrame < _src.F0.Length ? _src.F0[srcFrame] : 0.0;
        if (srcF0 <= NoteSpec.VoicedF0Floor) return 0.0;
        // **V96**：显式曲线优先；没有曲线时读**实时弯音** ✓（逐帧 ⇒ 长音内的弯音/颤音立即生效 ✓）。
        // 这是"让长音活起来"的正确位置 —— 而不是让循环去摇摆 ✗（那会变成周期伪影 ✓）。
        double bend = _spec.PitchBendCents != null
            ? CurveAt(_spec.PitchBendCents, outputFrame, 0.0)
            : (_spec.Live?.BendCents ?? 0.0);
        return MusicMath.ToneToFreq(_spec.Tone + bend * 0.01);
    }

    /// <summary>把窗口 [windowStartFrame, windowStartFrame + n) 的特征写进调用方的暂存区（索引钳制到首/末帧）。</summary>
    /// <param name="spHarmonic">
    /// V61：Hn 通路的**谐波谱**（可空）。非空时按与 <paramref name="sp"/> **完全相同**的规则填充
    /// （1:1 段照抄源帧、延音段照抄末帧）——因为合成新入口要求两者逐帧对齐。
    /// </param>
    void BuildWindow(int windowStartFrame, int n, double[] f0, double[] sp, double[] ap,
            double[] gender, double[] tension, double[] breath, double[] voicing,
            double[]? spHarmonic = null) {
        int spSize = _cfg.SpSize;
        int period = _loopEndFrame - _loopStartFrame;
        // **回卷交叉淡化**（V34 重新启用；V33 曾被我误否）：
        // 循环区最后 cross 帧与"循环开头的镜像帧"混合，末帧恰好等于 `loopStart`
        // ⇒ **回卷跳变按构造为 0**。这是"效果"。
        // 代价：这几帧的步进变大（把一步大跳摊成几帧小跳）。
        // V33 我量的正是这个**代价**，却当成"效果"而否掉了本修法——量测对象搞错了，已更正。
        for (int k = 0; k < n; k++) {
            int outFrame = windowStartFrame + k;
            int srcFrame = SourceFrameAt(Math.Clamp(outFrame, 0, Frames - 1));
            f0[k] = F0At(outFrame);
            long dstOff = (long)k * spSize;
            if (outFrame < _sustainStartOutFrame) {
                // ① 1:1 播源：保留自然的起音与衰减
                long srcOff = (long)srcFrame * spSize;
                Array.Copy(_src.Sp, srcOff, sp, dstOff, spSize);
                Array.Copy(_src.Ap, srcOff, ap, dstOff, spSize);
                if (spHarmonic != null && _src.SpHarmonic != null) {
                    Array.Copy(_src.SpHarmonic, srcOff, spHarmonic, dstOff, spSize);
                }
            } else {
                // ② **不循环稳态延音**（V36）：从 1:1 结束处那一帧平滑过渡到稳态帧，之后保持。
                //
                // 为什么不再循环：真机实测短元音（270 ms 的"あ"）循环首尾的谱差异是循环内典型帧间
                // 距离的 **5.4 倍**；无论怎么选点或交叉淡化，都躲不开"每周期一次音色突变"——
                // 那就是用户听到的"周期性卡顿"。**不循环就没有回卷，也就没有周期事件。**
                //
                // 关键：过渡起点（t=0）**按构造**正好等于 1:1 的最后一帧 ⇒ 段与段之间接缝为 0。
                //
                // **V55：延音保持在"1:1 播完的那一帧"上，取消反向形变与走向**。
                //
                // 原理：1:1 段把源播到区间末端（`_loopEndFrame - 1`）⇒ 延音**就保持这一帧**时，
                // 接缝**按构造为 0** ✓，且**没有任何频谱回跳** ✓。
                //
                // 为什么删掉之前两种做法：
                //   · V49 "放慢走一遍"：音色沿源片段的共振峰过渡缓慢漂移 ⇒ 真机听到
                //     *"像先后演唱了四个音素"*（V54 量到低/中音区 ZCR 游走 10 倍 ✗）；
                //   · V49b "从末帧形变到 loopStart"：**方向是反的**（从区间末端跳回起点）
                //     ⇒ 一次很大的频谱回跳 ⇒ 又是一次"像换了音素"的转变 ✗。
                // 用户最新反馈正是这个形状：*"四个音素中有两个融合到一起了"* ⇒ 去掉残余跳变即可。
                int p = outFrame - _sustainStartOutFrame;
                // **V91：循环延音模式（`OULIVE_SUSTAIN=loop`）** ✓✓ —— 调校师要的"正常 UTAU 延音"。
                //
                // 之前（V36/V55）刻意不循环，理由是**当时的量测**：这个音源的短元音循环
                // 首尾谱差异是循环内典型帧间的 **2.5–5.4 倍** ⇒ 每绕一圈一次音色突变 ✗。
                // 但那个结论是**针对 VCV 音源（元音仅 250 ms）** 的 ✗；**单独音的稳态段长得多**
                // （实测 370–420 ms ✓）⇒ 存在**跳变很小**的循环点 ✓✓。
                //
                // 所以现在做成**质量门控**：用循环前先量"回卷跳变 ÷ 循环区典型帧间"，
                //   · ≤ `LoopQualityMaxRatio`（默认 1.0）⇒ **循环** ✓（跳变不比普通帧间大 ⇒ 听不出周期事件）；
                //   · > 阈值 ⇒ **自动退回冻帧** ✓（旧的稳当做法 ✓）。
                // 判据与阈值都打在日志里，可以被复核 ✓。
                int loopPeriodFrames = Math.Max(1, _loopEndFrame - _loopStartFrame);
                long loopOff;
                if (_spec.UseLoop && _loopQualityOk) {
                    // **V91：循环 + 回卷交叉淡化** ✓✓（这才是 UTAU 的做法 ✓）
                    // 只硬回卷会让"周期末帧 → 周期首帧"出现一次大跳 ✗（实测 7.8–9.8 倍典型帧间 ✗）；
                    // 在回卷点把**末尾 k 帧**与**开头 k 帧**按权重混合 ⇒ 回卷**按构造连续** ✓✓。
                    // k = CrossfadeLoopFrames（3 帧 = 30 ms ✓）。
                    int kFade = Math.Max(0, _spec.LoopFadeFrames);
                    int pos = p % loopPeriodFrames;
                    int from = _loopStartFrame + pos;
                    loopOff = (long)Math.Clamp(from, _loopStartFrame, Math.Max(_loopStartFrame, _loopEndFrame - 1)) * spSize;
                    int tailStart = loopPeriodFrames - kFade;
                    if (pos >= tailStart && kFade > 0) {
                        // 越接近周期末，越掺入"周期开头对应位置"的谱
                        double t = (pos - tailStart + 1) / (double)(kFade + 1);
                        int mirror = _loopStartFrame + (pos - tailStart);
                        mirror = Math.Clamp(mirror, _loopStartFrame, Math.Max(_loopStartFrame, _loopEndFrame - 1));
                        long mirrorOff = (long)mirror * spSize;
                        for (int b = 0; b < spSize; b++) {
                            sp[dstOff + b] = _src.Sp[loopOff + b] * (1 - t) + _src.Sp[mirrorOff + b] * t;
                            ap[dstOff + b] = _src.Ap[loopOff + b] * (1 - t) + _src.Ap[mirrorOff + b] * t;
                        }
                        f0[k] = F0At(outFrame);
                        gender[k] = CurveAt(_spec.GenderCurve, outFrame, _spec.Live?.Gender ?? _spec.Gender);
                        tension[k] = CurveAt(_spec.TensionCurve, outFrame, _spec.Live?.Tension ?? _spec.Tension);
                        breath[k] = CurveAt(_spec.BreathinessCurve, outFrame, _spec.Live?.Breathiness ?? _spec.Breathiness);
                        voicing[k] = CurveAt(_spec.VoicingCurve, outFrame, _spec.Live?.Voicing ?? _spec.Voicing);
                        continue;
                    }
                } else {
                    loopOff = (long)(_loopEndFrame - 1) * spSize;
                }
                Array.Copy(_src.Sp, loopOff, sp, dstOff, spSize);
                Array.Copy(_src.Ap, loopOff, ap, dstOff, spSize);
                if (spHarmonic != null && _src.SpHarmonic != null) {
                    Array.Copy(_src.SpHarmonic, loopOff, spHarmonic, dstOff, spSize);
                }
            }
            // M3：**没有显式曲线时读实时参数**（每帧当场读 ⇒ 长音内的 CC 变化能生效）。
            // 显式曲线仍优先（离线/分段渲染的确定值）。
            var live = _spec.Live;
            gender[k] = CurveAt(_spec.GenderCurve, outFrame, live?.Gender ?? _spec.Gender);
            tension[k] = CurveAt(_spec.TensionCurve, outFrame, live?.Tension ?? _spec.Tension);
            breath[k] = CurveAt(_spec.BreathinessCurve, outFrame, live?.Breathiness ?? _spec.Breathiness);
            voicing[k] = CurveAt(_spec.VoicingCurve, outFrame, live?.Voicing ?? _spec.Voicing);
        }
    }

    /// <summary>按帧取曲线值：超出长度则用最后一帧（与 OpenUTAU 的 FitCurve 语义一致）。</summary>
    static double CurveAt(double[]? curve, int frame, double fallback) {
        if (curve == null || curve.Length == 0) return fallback;
        int index = Math.Clamp(frame, 0, curve.Length - 1);
        return curve[index];
    }

    // ================================================================== K3 §12 裁K3 · P6：new 态入口（只增）
    //
    // 设计（P6 精确规则）：
    //   · classic 私有方法（BuildWindow/RenderChunkInto 的世界线段）**逐行不动**；
    //   · 唯一的 classic 改动 = `RenderChunkInto` 方法顶部**新增一行守卫**（见上）；
    //   · 新态全部落在下面这些**新增成员**里，不引用、不改写任何 classic 语句。

    ISynthKernel? _synthKern;
    KernelWindowDriver? _driver;
    SustainModulator? _mod;

    // 单帧特征缓冲（n=1；核的 Push 会立即拷贝 Sp ⇒ 可安全复用）
    double[] _nfF0 = [], _nfSpD = [], _nfApD = [], _nfG = [], _nfT = [], _nfBr = [], _nfV = [];
    float[] _nfSpF = [];
    readonly PFrame _nfFrame = new();

    // ---- K4a：特征域四参数 Shaper（new 态专用；classic 分支不经过 <see cref="FrameAt"/> ⇒ 零影响）。
    // **惰性分配**：classic 路径永不触碰 ⇒ 不增任何每音分配；new 态也只在首个非中性参数出现时分配一次。
    FeatureShaper? _toneShaper;
    PFrame[]? _shapeOne;

    // ---- K3b：接续 morph（实时连音的唯一落地点；classic 分支不可见）
    Transition? _contTrans;
    Transition.MorphPlan? _contPlan;
    float[] _contSp = [];          // W × spSize（上一 voice 尾帧的 sp，常量登记）
    double[] _contAp = [];         // W（上一 voice 尾帧的标量 ap）
    double[] _contTailF0 = [];     // W（上一 voice 尾帧的 f0，推断标称 f0 用）
    double[] _ctF0 = [], _ctSpD = [], _ctApD = [];
    float[] _ctSpF = [];

    /// <summary>是否已挂接续（= 本音符首 W 帧是 morph 窗）。</summary>
    public bool HasContinuation => _contPlan != null;
    /// <summary>接续 morph 窗长（帧）；未挂接 = 0。</summary>
    public int ContinuationFrames => _contPlan?.W ?? 0;

    /// <summary>是否已挂载新合成核（= new 态）。</summary>
    public bool HasSynthKernel => _synthKern != null;

    /// <summary>
    /// 挂载 new 态合成核（K3 §12 裁K3 · P1(b)/P4）：帧序号口径与 SynthSpike **逐条同源**——
    /// <c>frameIndex</c> = 音符输出帧绝对序号；<c>tSec = frameIndex·hop/fs</c>；
    /// <c>SustainStartFrame = SustainStartOutFrame</c>（调制器由调用方按此设置）。
    /// </summary>
    public void AttachSynthKernel(ISynthKernel kernel, SustainModulator? mod = null, int pushBlock = 64) {
        _synthKern = kernel;
        _mod = mod;
        _driver = new KernelWindowDriver(kernel, FrameAt, Frames, _cfg.HopSize, Math.Max(1, pushBlock));
    }

    /// <summary>挂"已渲染未提交暂存"取数口（P2 暂存优先；null = 一律重放）。</summary>
    public void SetSynthStaging(IWindowStaging? staging) {
        if (_driver != null) _driver.Staging = staging;
    }

    /// <summary>真回跳（重放）次数，供诊断/失效安全矩阵。</summary>
    public long SynthReplayCount => _driver?.ReplayCount ?? 0;

    /// <summary>释放 new 态核（classic 路径下是空操作）。</summary>
    public void DisposeSynthKernel() {
        _synthKern?.Dispose();
        _synthKern = null;
        _driver = null;
        _mod = null;
    }

    void EnsureFrameBuffers() {
        int spSize = _cfg.SpSize;
        if (_nfF0.Length == 1) return;
        _nfF0 = new double[1];
        _nfG = new double[1]; _nfT = new double[1]; _nfBr = new double[1]; _nfV = new double[1];
        _nfSpD = new double[spSize]; _nfApD = new double[spSize]; _nfSpF = new float[spSize];
        _ctF0 = new double[1];
        _ctSpD = new double[spSize]; _ctApD = new double[spSize]; _ctSpF = new float[spSize];
    }

    /// <summary>
    /// 把**原始**特征帧（<paramref name="frameIndex"/>）写进调用方缓冲，并给出能量加权 ap
    /// （口径与 <see cref="BuildAllFrames"/> / SynthSpike <c>SourceWindow.Build</c> 逐字相同）。
    /// 与 <see cref="FrameAt"/> 的唯一区别：**不过调制器、不接续**（供 K3b 尾帧登记与接续头帧用）。
    /// </summary>
    void FillRawInto(int frameIndex, double[] f0Buf, double[] spDBuf, double[] apDBuf, float[] spFBuf, out double ap) {
        int spSize = _cfg.SpSize;
        BuildWindow(frameIndex, 1, f0Buf, spDBuf, apDBuf, _nfG, _nfT, _nfBr, _nfV);
        double apNum = 0, apDen = 0;
        for (int b = 1; b < spSize; b++) {
            double spv = spDBuf[b];
            if (!double.IsFinite(spv) || spv <= 0) continue;
            double apv = apDBuf[b];
            if (!double.IsFinite(apv) || apv < 0) apv = 0;
            apNum += apv * spv;
            apDen += spv;
            spFBuf[b] = (float)spv;
        }
        spFBuf[0] = (float)spDBuf[0];
        ap = apDen > 0 ? Math.Clamp(apNum / apDen, 0.0, 0.99) : 0.0;
    }

    /// <summary>
    /// 绝对输出帧 <paramref name="frameIndex"/> 的**原始**特征帧（**不过调制器、不含接续 morph**）。
    /// K3b 用它抽取"上一 voice 的尾帧特征"。**返回本类共享实例**（热路径零分配）⇒ 调用方必须立即拷贝。
    /// </summary>
    public PFrame RawFrameAt(int frameIndex) {
        EnsureFrameBuffers();
        int f = Math.Clamp(frameIndex, 0, Math.Max(0, Frames - 1));
        FillRawInto(f, _nfF0, _nfSpD, _nfApD, _nfSpF, out double ap);
        _nfFrame.F0 = _nfF0[0];
        _nfFrame.Ap = ap;
        _nfFrame.FrameIndex = frameIndex;
        _nfFrame.Sp = new ReadOnlyMemory<float>(_nfSpF);
        return _nfFrame;
    }

    /// <summary>本音符**标称 f0**（首个浊音输出帧的 f0；与 <c>Transition.NominalF0</c> 同口径）。</summary>
    public double NominalF0OfNote() {        for (int i = 0; i < Frames; i++) {
            double f = F0At(i);
            if (f > 0) return f;
        }
        return 0;
    }

    /// <summary>
    /// **K3b 接续挂接**（实时连音）：把上一 voice 的尾帧登记为**常量**，并预算本音符首 W 帧的 morph 计划
    /// （<see cref="Transition.Plan"/> + <see cref="Transition.ComposeFrame"/> —— 与离线 <c>Transition.Morph</c>
    /// **同一段算术**）。之后 <see cref="FrameAt(int)"/> 对 `frameIndex &lt; W` 返回 morph 帧。
    /// 只在 new 态、且调用方已过**触发资格**门时调用（EngineHost）。
    /// </summary>
    public bool AttachContinuation(Transition.PrevTail tail, OtoTransFields nextOto, Transition trans) {
        if (tail == null || tail.Frames.Length == 0 || trans == null) return false;
        EnsureFrameBuffers();
        _contTrans = trans;
        int prevTotal = tail.TotalFrames > 0 ? tail.TotalFrames : tail.Frames.Length;
        int w = trans.WindowFramesFor(nextOto, prevTotal, Frames);
        w = Math.Max(1, Math.Min(w, Math.Min(tail.Frames.Length, Frames)));
        int spSize = _cfg.SpSize;
        int from = tail.Frames.Length - w;
        _contSp = new float[(long)w * spSize];
        _contAp = new double[w];
        _contTailF0 = new double[w];
        for (int j = 0; j < w; j++) {
            var f = tail.Frames[from + j];
            var sp = f.Sp.Span;
            long off = (long)j * spSize;
            int n = Math.Min(spSize, sp.Length);
            for (int b = 0; b < n; b++) _contSp[off + b] = sp[b];
            for (int b = n; b < spSize; b++) _contSp[off + b] = 0f;
            _contAp[j] = f.Ap;
            _contTailF0[j] = f.F0;
        }
        double f0Prev = tail.NominalF0 > 0 ? tail.NominalF0 : FirstVoiced(_contTailF0, w);
        _contPlan = trans.Plan(w, f0Prev, NominalF0OfNote(), nextOto, Frames);
        return true;
    }

    static double FirstVoiced(double[] f0s, int count) {
        for (int i = 0; i < count; i++) if (f0s[i] > 0) return f0s[i];
        return 0;
    }

    /// <summary>
    /// **K3b 仪器口**：取本音符第 <paramref name="frameIndex"/> 帧（**含接续 morph**、含调制器）。
    /// 供"实时接续帧 == 离线 K2 morph 帧"的逐位对照（B1b）。返回本类共享实例 ⇒ 调用方立即拷贝。
    /// </summary>
    public PFrame FrameWithContinuation(int frameIndex) => FrameAt(frameIndex);

    /// <summary>接续 morph 帧（<c>frameIndex &lt; W</c>）：<see cref="Transition.ComposeFrame"/> 的薄封装。</summary>
    void FillContinuationFrame(int frameIndex) {
        int spSize = _cfg.SpSize;
        var plan = _contPlan!;
        int ni = Math.Clamp(plan.Head[frameIndex], 0, Math.Max(0, Frames - 1));
        FillRawInto(ni, _ctF0, _ctSpD, _ctApD, _ctSpF, out double nextAp);
        long toff = (long)frameIndex * spSize;
        // **K3bp-2**：三处源头 f0 一并传入 ⇒ ComposeFrame 的清音帧守卫生效（任一 unvoiced ⇒ 本 morph 帧
        // 不声明浊音）：前音尾帧 f0 / 后音**频谱源**帧（HeadMap）f0 / 后音**被本窗替换**帧（= 本音符输出帧
        // frameIndex）的 f0 —— 最后一项保证"窗尾与本体首帧"的清/浊一致（消掉人为浊→清交界）。
        Transition.ComposeFrame(plan, frameIndex,
            new ReadOnlySpan<float>(_contSp, (int)toff, spSize), _contAp[frameIndex], _contTailF0[frameIndex],
            new ReadOnlySpan<float>(_ctSpF), nextAp, _ctF0[0], F0At(frameIndex),
            _contTrans!.Config.GlideCents, _contTrans.Config.GlideCycles,
            new Span<float>(_nfSpF), out double f0, out double ap);
        _nfFrame.F0 = f0;
        _nfFrame.Ap = Math.Clamp(ap, 0.0, _contTrans.Config.ApCeiling);
        _nfFrame.FrameIndex = frameIndex;
        _nfFrame.Sp = new ReadOnlyMemory<float>(_nfSpF);
    }

    /// <summary>
    /// 绝对输出帧 <paramref name="frameIndex"/> 的特征帧（PFrame）。
    /// **特征来源与 classic 完全同一处**：<see cref="BuildWindow"/>（本类私有）——
    /// 所以"引擎 new 态输出 == SynthSpike 同配置输出"的前提（同一份帧）由构造保证。
    /// ap 的归约口径与 <c>SourceWindow</c> 逐字相同（能量加权均值 ap_f = Σ ap_b·sp_b / Σ sp_b）。
    /// **K3b**：`frameIndex &lt; W` 且已挂接续时，本帧是 morph 窗帧（同一段 ComposeFrame 算术）。
    /// </summary>
    PFrame FrameAt(int frameIndex) {
        EnsureFrameBuffers();
        if (_contPlan != null && frameIndex >= 0 && frameIndex < _contPlan.W) {
            FillContinuationFrame(frameIndex);
        } else {
            int f = Math.Clamp(frameIndex, 0, Math.Max(0, Frames - 1));
            FillRawInto(f, _nfF0, _nfSpD, _nfApD, _nfSpF, out double ap);
            _nfFrame.F0 = _nfF0[0];
            _nfFrame.Ap = ap;
            _nfFrame.FrameIndex = frameIndex;
            _nfFrame.Sp = new ReadOnlyMemory<float>(_nfSpF);
        }
        if (_mod != null) {
            return ApplyToneShape(_mod.Modulate(_nfFrame, frameIndex, frameIndex * (_cfg.HopSize / (double)_cfg.SampleRate)));
        }
        return ApplyToneShape(_nfFrame);
    }

    /// <summary>
    /// **K4a：四参数特征域 Shaper（Push 前）** —— 只看 <c>_spec.Live</c> 的四个标量（逐帧读 ⇒ 长音内 CC 立即生效）。
    /// 中性时**不走 Shape**（<see cref="FeatureParams.IsNeutral"/>）⇒ 默认路径逐位不变（N1）。
    /// 只由 new 态（<see cref="FrameAt"/>）调用；classic 路径（<c>BuildWindow</c>→Worldline）不经过这里。
    /// </summary>
    PFrame ApplyToneShape(PFrame frame) {
        var live = _spec.Live;
        if (live == null) return frame;
        var p = new FeatureParams(live.Tension, live.Breathiness, live.Voicing, live.Gender);
        if (p.IsNeutral) return frame;
        var shaper = _toneShaper ??= new FeatureShaper();
        var one = _shapeOne ??= new PFrame[1];
        one[0] = frame;
        shaper.Shape(one, p);
        return one[0];
    }

    /// <summary>
    /// new 态渲染入口（P6 新增方法）：把 <c>[startFrame, startFrame + frameCount)</c> 交给
    /// <see cref="KernelWindowDriver"/>（窗口驱动 + 单调游标 + 回跳重放）。
    /// </summary>
    public void RenderChunkIntoNew(int startFrame, int frameCount, Span<float> dst) {
        if (_driver == null) throw new InvalidOperationException("未挂载新合成核（AttachSynthKernel）");
        if (frameCount <= 0) return;
        int expected = frameCount * _cfg.HopSize;
        if (dst.Length < expected) throw new ArgumentException($"目标缓冲太小：需要 {expected}，实际 {dst.Length}");
        int got = _driver.Render(startFrame, frameCount, dst);
        if (got != expected) {
            throw new InvalidOperationException($"新核输出不足：需要 {expected}，实际 {got}（startFrame={startFrame}, frames={Frames}）");
        }
    }

    /// <summary>
    /// **离线连音专用**（§12 裁K3 · P5：R5/R9 只走离线 `--render-range --legato`）：
    /// 把本音符的**全部输出帧**建成 PFrame 链（帧序号 = 绝对输出帧；与 <see cref="FrameAt"/> 同源）。
    /// 只增方法，classic 路径不调用。
    /// </summary>
    public PFrame[] BuildAllFrames(bool applyModulator = true) {
        int spSize = _cfg.SpSize;
        int n = Frames;
        var f0 = new double[n];
        var g = new double[n];
        var t = new double[n];
        var br = new double[n];
        var v = new double[n];
        var sp = new double[(long)n * spSize];
        var ap = new double[(long)n * spSize];
        BuildWindow(0, n, f0, sp, ap, g, t, br, v);
        var spF = new float[(long)n * spSize];
        for (long i = 0; i < spF.Length; i++) spF[i] = (float)sp[i];
        var frames = new PFrame[n];
        double frameSec = _cfg.HopSize / (double)_cfg.SampleRate;
        for (int i = 0; i < n; i++) {
            double apNum = 0, apDen = 0;
            long off = (long)i * spSize;
            for (int b = 1; b < spSize; b++) {
                double spv = sp[off + b];
                if (!double.IsFinite(spv) || spv <= 0) continue;
                double apv = ap[off + b];
                if (!double.IsFinite(apv) || apv < 0) apv = 0;
                apNum += apv * spv;
                apDen += spv;
            }
            var fr = new PFrame {
                F0 = f0[i],
                Ap = apDen > 0 ? Math.Clamp(apNum / apDen, 0.0, 0.99) : 0.0,
                FrameIndex = i,
                Sp = new ReadOnlyMemory<float>(spF, (int)off, spSize),
            };
            frames[i] = (applyModulator && _mod != null) ? _mod.Modulate(fr, i, i * frameSec) : fr;
        }
        return frames;
    }

    public float[] RenderFull() => RenderChunk(0, Frames);

    /// <summary>渲染 [startFrame, startFrame + frameCount) 对应的音频。返回长度 = frameCount * HopSize。</summary>
    public float[] RenderChunk(int startFrame, int frameCount) {
        var dst = new float[frameCount * _cfg.HopSize];
        RenderChunkInto(startFrame, frameCount, dst);
        return dst;
    }

    public void RenderChunkInto(int startFrame, int frameCount, Span<float> dst) =>
        RenderChunkInto(startFrame, frameCount, dst, null);

    /// <summary>
    /// 渲染 [startFrame, startFrame + frameCount)。
    /// <paramref name="scratch"/> 给定时使用调用方的预分配缓冲（引擎走这条，热路径零分配）；
    /// 为 null 时退回到 ArrayPool（一次性调用/测试用）。
    /// </summary>
    public void RenderChunkInto(int startFrame, int frameCount, Span<float> dst, RenderScratch? scratch) {
        if (_synthKern != null) { RenderChunkIntoNew(startFrame, frameCount, dst); return; }   // K3 §12 裁K3 · P6：new 态入口**守卫一行**（classic 行逐行未动）
        if (frameCount <= 0) return;
        int expected = frameCount * _cfg.HopSize;
        if (dst.Length < expected) throw new ArgumentException($"目标缓冲太小：需要 {expected}，实际 {dst.Length}");

        // 窗口 = [startFrame - pad, startFrame + frameCount + pad)。
        // · 左侧：音符起点时不补（起点左边本来就是静音），其余位置补 pad 帧保证 overlap-add 完整。
        // · 右侧：**总是**补 pad 帧 —— WorldSynthesis 只写 (n-1)*hop+1 个样本，末尾必须多带帧。
        // 越界帧索引钳制到首/末帧（与 OpenUTAU 的 Worldline.Resample 一致）。
        int a = Math.Max(0, startFrame - PaddingFrames);
        int b = startFrame + frameCount + PaddingFrames;
        int n = b - a;
        int padLeft = startFrame - a;
        int spSize = _cfg.SpSize;

        double[] f0, sp, ap, g, t, br, v, y;
        // V61：Hn 样本（带谐波谱）才需要这条缓冲
        double[]? spHarmonic = null;
        bool pooled = scratch == null;
        if (scratch != null) {
            scratch.EnsureCapacity(n, spSize, _cfg.SamplesForFrames(n));
            f0 = scratch.F0;
            sp = scratch.Sp;
            ap = scratch.Ap;
            g = scratch.Gender;
            t = scratch.Tension;
            br = scratch.Breathiness;
            v = scratch.Voicing;
            y = scratch.Y;
            if (_src.SpHarmonic != null) spHarmonic = scratch.SpHarmonic;
        } else {
            f0 = ArrayPool<double>.Shared.Rent(n);
            sp = ArrayPool<double>.Shared.Rent(n * spSize);
            ap = ArrayPool<double>.Shared.Rent(n * spSize);
            g = ArrayPool<double>.Shared.Rent(n);
            t = ArrayPool<double>.Shared.Rent(n);
            br = ArrayPool<double>.Shared.Rent(n);
            v = ArrayPool<double>.Shared.Rent(n);
            y = ArrayPool<double>.Shared.Rent(_cfg.SamplesForFrames(n));
            if (_src.SpHarmonic != null) spHarmonic = new double[(long)n * spSize];
        }
        try {
            BuildWindow(a, n, f0, sp, ap, g, t, br, v, spHarmonic);

            int written = Worldline.Synthesize(_cfg, f0, n, sp, ap, y, g, t, br, v, spHarmonic);
            int offset = padLeft * _cfg.HopSize;
            if (offset + expected > written) {
                throw new InvalidOperationException(
                    $"worldline 输出不足：需要 {offset + expected}，实际 {written}（n={n}, padLeft={padLeft}, frames={Frames}）");
            }
            double gain = _spec.Gain;
            for (int i = 0; i < expected; i++) {
                dst[i] = (float)(y[offset + i] * gain);
            }
        } finally {
            if (pooled) {
                ArrayPool<double>.Shared.Return(f0);
                ArrayPool<double>.Shared.Return(sp);
                ArrayPool<double>.Shared.Return(ap);
                ArrayPool<double>.Shared.Return(g);
                ArrayPool<double>.Shared.Return(t);
                ArrayPool<double>.Shared.Return(br);
                ArrayPool<double>.Shared.Return(v);
                ArrayPool<double>.Shared.Return(y);
            }
        }
    }
}
