namespace OuLive.Synth;

/// <summary>
/// oto 三字段（**K2 首次启用**）——UTAU 语义（`docs/09`：`offset, consonant(固定範囲), cutoff, preutterance, overlap`）：
///   · <see cref="OverlapMs"/>   = 前音元音尾巴与后音头（辅音/元音）的**交叉窗**（morph 窗长来源）；
///   · <see cref="ConsonantMs"/> = **固定範囲**（固定时长辅音段），K2 用它做辅音时长目标；
///   · <see cref="CutoffMs"/>    = 尾部收束位置（本任务**仅诊断打印**，不做强断言，§3.2）。
/// 三字段都是**逐音符**从 oto 取（不是整段统计），见 `Harness.Legato`。
/// </summary>
public readonly record struct OtoTransFields(double OverlapMs, double ConsonantMs, double CutoffMs);

/// <summary>
/// K2 过渡（跨音符特征域 morph）的**全部曲线参数** —— 与 `ModConfig` 同一纪律：
/// **<see cref="Transition"/> 内不得出现裸魔数**，每条曲线/钳位的数值都从这里取。
/// </summary>
public sealed class TransConfig {
    /// <summary>帧步长（ms）——与核帧网格一致（hop/fs），由 Harness 从 `RenderConfig` 填入。</summary>
    public double FrameMs = 10.0;
    /// <summary>morph 窗长**上限**（ms）：任务书 §3.1「`--overlap-ms` 默认 0 = 用 oto overlap；上限 80」。</summary>
    public double MaxWindowMs = 80.0;
    /// <summary>morph 窗长下限（ms）——保证窗内至少 1 帧。</summary>
    public double MinWindowMs = 10.0;
    /// <summary>`--overlap-ms`：morph 窗长覆盖值（≤0 ⇒ 用 oto `overlap`；&gt;0 ⇒ 覆盖）。</summary>
    public double OverlapOverrideMs = 0.0;
    /// <summary>
    /// morph 窗长**下限**（ms）：窗 = <c>max(oto `overlap`, 该值)</c>（K2 语义的窗长下限）。
    /// **K3b-3 定案（所有者 T12-160 终裁，2026-10-16）**：缺省 = **80 ms（8 帧）** —— 实时连音的 morph 窗
    /// 不再被真实源的小 oto `overlap`（≈20 ms = 2 帧）压扁；`OULIVE_LEGATO_MOV_WINDOW_MS=0` 可显式关回 oto 原值。
    /// 上限仍由 <see cref="MaxWindowMs"/>（80 ms）钳制（下限与天花板同值 ⇒ 有效窗 = 80 ms）。
    /// **离线仪器显式钉 0**（SynthSpike `Harness.Config`、引擎离线 `--legato`）⇒ K2/K3 离线行为逐位不变，
    /// 缺省值只影响**引擎实时接续段**（任务书 §3：缺省值变化只影响 legato 接续段）。
    /// </summary>
    public double WindowFloorMs = 80.0;
    /// <summary>
    /// **基础 f0 插值曲线（L5 判据本体）的过渡带宽**（音分；曲线定义层，**非 CLI 旋钮**）。
    /// 基础 morph 曲线 = **从 f0_prev 连续插值到 f0_next**（平滑、单调、端点严格取值）；
    /// 过渡集中在一个居中带宽 <c>w = clamp(BasePortamentoCents/|Δ|, MinWidthFraction, 1)</c> 内完成。
    /// 取默认 120 与**裁定前默认输出一致** ⇒ `--glide` 默认 0 时音频逐位不变（裁K2-2 / K2-C1）。
    /// </summary>
    public double BasePortamentoCents = 120.0;

    /// <summary>
    /// `--glide`：**附加在基础插值曲线之上的装饰弯**（低频扰动；默认 0 = 无装饰；单位音分）。
    /// 契约口径登记 **K2-C1**（裁K2-2）：<c>f0(u) = f0_base(u) · 2^(GlideCents·D(u)/1200)</c>，
    /// <c>D(u) = sin(2π·GlideCycles·u)</c>（低频、`u=0/1` 处为 0 ⇒ 不破坏 L5 端点性质）。
    /// </summary>
    public double GlideCents = 0.0;
    /// <summary>装饰弯的低频周期数（默认 1 个完整低频弯）。</summary>
    public double GlideCycles = 1.0;
    /// <summary>`--cons-stretch`：辅音目标时长 = oto `consonant` × 该系数（任务书 §3.1）。</summary>
    public double ConsStretch = 1.0;
    /// <summary>`--cons-stretch` 合法域（任务书 §3.1：0..2）。</summary>
    public double ConsStretchMin = 0.0, ConsStretchMax = 2.0;
    /// <summary>过渡带宽占比下限（防止 |Δ| 巨大时过渡退化为 1 帧阶跃 —— 保持 smooth 语义）。</summary>
    public double MinWidthFraction = 0.25;
    /// <summary>
    /// morph 窗长相对**相邻音符帧数**的上限占比：`W ≤ floor(min(n_prev,n_next) · 该值)`。
    /// 保证 morph 窗替换后每个音符仍留下至少 `1 − 2×该值` 的自身帧（缺省 1/3 ⇒ 中间段 ≥ 1/3）。
    /// </summary>
    public double MaxWindowNoteFraction = 1.0 / 3.0;
    /// <summary>`ap` 的物理上限硬顶（比例量纲 ⇒ ≤1；与 `ModConfig.ApHardCeiling` 同值 0.99）。</summary>
    public double ApCeiling = 0.99;
    /// <summary>诊断打印。</summary>
    public bool Verbose = true;
}

/// <summary>
/// K2 过渡核（任务书 §3.2）：**跨音符特征域 morph** —— sp/ap 在**特征域插值**（不是音频域交叉淡化，
/// V33/V34 淘汰路线明令禁止）、f0 走**滑音曲线**、辅音按 oto `consonant × cons-stretch` 压缩/拉伸进 morph 窗。
///
/// 构造性质：
///   1. **确定性**：输出是 (输入帧链, oto 字段, TransConfig) 的纯函数，无任何全局状态/时间/RNG
///      ⇒ 分块==整段、两次运行逐位相等（L2）；
///   2. **零整段统计**（docs/10 §4.7 同源教训）：只看**边界两侧的局部帧**与配置，
///      不读任何整段/窗内统计量（没有 V49/V52/V54 那类「源素材走帧」的启发式）；
///   3. **无音频域交叉淡化**：morph 只改 PFrame 的 (f0, sp, ap)，音频一律由**同一核管线**生成；
///   4. **凸性登记**：sp 在线性**功率**域插值、ap 线性插值；核随后做 √（幅度）与 ap/(1−ap)（噪声功率）
///      两次**非线性**变换 ⇒ 均值型量测的 Jensen 间隙（K1c §16 清单，见报告 §10）。
/// </summary>
public sealed class Transition {
    readonly TransConfig _c;
    readonly List<float[]> _pools = new();
    readonly List<MorphLog> _log = new();

    public Transition(TransConfig cfg) => _c = cfg;

    public TransConfig Config => _c;
    /// <summary>逐 morph 窗的**逐帧**登记（报告「morph 窗逐帧 sp/ap 对比」的数据来源）。</summary>
    public IReadOnlyList<MorphLog> Log => _log;
    /// <summary>最近一次组装的链信息（供报告取段边界）。</summary>
    public ChainInfo LastChain { get; private set; } = new();

    /// <summary>一条参与连音的**音符**：自身完整帧链（单音符路径产出）+ 音高 + oto 三字段。</summary>
    public sealed class NoteChain {
        public int Tone;
        public double NominalF0;
        public required PFrame[] Frames;
        public OtoTransFields Oto;
        public string Alias = "";
    }

    /// <summary>morph 窗的逐帧登记（数值全部来自本模块，不是报告推断）。</summary>
    public sealed class MorphLog {        public int WindowIndex;
        public int StartFrame, Frames;
        public double OverlapMs, ConsonantMs, CutoffMs;
        public double F0Prev, F0Next, DeltaCents, WidthFraction;
        /// <summary>本窗生效的装饰弯幅度/周期数（裁K2-2 / K2-C1；默认 0 / 1）。</summary>
        public double GlideCents, GlideCycles;
        /// <summary>逐帧插值参数 u∈(0,1)、交叉权重 c（sp/ap）、f0 曲线后的值（Hz）、ap。</summary>
        public double[] U = [], Cross = [], F0 = [], Ap = [];
        /// <summary>逐帧取用的**前音尾帧**索引 / **后音头帧**索引（源帧坐标）。</summary>
        public int[] PrevIndex = [], NextIndex = [];
    }

    /// <summary>
    /// **K3b 增量入口的唯一输入**：上一 voice 的**尾帧摘要**（全部是"过去帧"的常量登记，风险 K3b-R1/R2）。
    /// 实时路径拿不到"整条前音帧链"（离线 BuildChain 的输入），只持有它已经唱过的最多 W 帧（W ≤ 8 帧 ≈ 80 ms）
    /// ⇒ 尾帧、总帧数（cap 计算用）与标称 f0 必须由调用方一并登记。
    /// </summary>
    public sealed class PrevTail {
        /// <summary>尾帧（**时间顺序**；长度 ≥ 1，通常 = morph 窗长 W）。</summary>
        public required PFrame[] Frames;
        /// <summary>上一 voice 的总帧数（窗长 cap 计算用；≤0 ⇒ 取 <see cref="Frames"/>.Length）。</summary>
        public int TotalFrames;
        /// <summary>上一 voice 的标称 f0（Hz）；≤0 ⇒ 由 <see cref="Frames"/> 的首个浊音帧推断。</summary>
        public double NominalF0;
        /// <summary>上一 voice 的 oto 三字段（诊断）。</summary>
        public OtoTransFields Oto;
        /// <summary>上一 voice 的音高（诊断）。</summary>
        public int Tone;
    }

    /// <summary>
    /// **一个 morph 窗的逐帧计划**（窗长、端点 f0、过渡带宽、辅音头映射、逐帧 u/c/s）。
    /// <see cref="Morph"/>（离线）与实时接续（<c>NoteRenderer.FrameAt</c>）**共用**它 + <see cref="ComposeFrame"/>
    /// ⇒ "增量 == 离线" 与 "实时 == 离线" 都是**同一段算术**，不是两份实现。
    /// </summary>
    public sealed class MorphPlan {
        public int W;
        public double F0Prev, F0Next, Delta, Width;
        /// <summary>后音头帧索引映射（长度 W）。</summary>
        public int[] Head = [];
        /// <summary>逐帧插值参数 u、sp/ap 交叉权重 c、f0 过渡完成比例 s（长度 W）。</summary>
        public double[] U = [], Cross = [], Shape = [];
    }

    /// <summary>整条连音链的段边界（报告定位 morph 窗用）。</summary>
    public sealed class ChainInfo {
        public int TotalFrames;
        /// <summary>每段的 [起始帧, 帧数)：note / morph 交替。</summary>
        public List<(string Kind, int NoteIndex, int Start, int Frames)> Segments = new();
        /// <summary>morph 窗在合成链里的 [起, 止) 帧区间。</summary>
        public List<(int Start, int End)> MorphWindows = new();
        /// <summary>每个音符的 oto 三字段（逐音符打印用）。</summary>
        public List<(string Alias, int Tone, double OverlapMs, double ConsonantMs, double CutoffMs)> Oto = new();
        public List<int> NoteLengths = new();
    }

    // ------------------------------------------------------------------ 窗长
    /// <summary>
    /// morph 窗长（帧）：`--overlap-ms` &gt; 0 时覆盖 oto `overlap`；否则用 oto `overlap`。
    /// 钳位到 [MinWindowMs, MaxWindowMs]（任务书 §3.1「上限 80」）。
    /// </summary>
    public int WindowFrames(double overlapMs) {
        double ms = _c.OverlapOverrideMs > 0 ? _c.OverlapOverrideMs : overlapMs;
        if (_c.WindowFloorMs > ms) ms = _c.WindowFloorMs;   // **K3bx T1**：max(oto overlap, 窗下限)；默认 0 = 不生效
        ms = Math.Clamp(ms, _c.MinWindowMs, _c.MaxWindowMs);
        return Math.Max(1, (int)Math.Round(ms / _c.FrameMs));
    }

    /// <summary>
    /// **K3b：morph 窗长的唯一计算式**（离线 <see cref="BuildChain"/> 与增量 <see cref="BeginNote"/> 共用）。
    /// `W = clamp(WindowFrames(oto.overlap), 1, cap)`，`cap = max(1, floor(min(prevTotal, nextLen) × MaxWindowNoteFraction))`
    /// —— 与 K2 BuildChain 逐字同式（保证"增量 == 离线"不是巧合而是同一段代码）。
    /// </summary>
    public int WindowFramesFor(OtoTransFields nextOto, int prevTotalFrames, int nextFrames) {
        int cap = Math.Max(1, (int)(Math.Min(prevTotalFrames, nextFrames) * _c.MaxWindowNoteFraction));
        return Math.Max(1, Math.Min(WindowFrames(nextOto.OverlapMs), cap));
    }

    /// <summary>smoothstep（0..1 → 0..1）：单调、端点为 0/1、对称 —— 「平滑曲线」。</summary>
    static double Smooth(double u) {
        u = Math.Clamp(u, 0.0, 1.0);
        return u * u * (3 - 2 * u);
    }

    /// <summary>f0 滑音曲线的「插值参数 u → 完成比例 S」：过渡带宽占比 w 居中。</summary>
    double GlideShape(double u, double w) {
        double lo = 0.5 - w / 2, hi = 0.5 + w / 2;
        if (hi - lo < 1e-12) return u >= 0.5 ? 1.0 : 0.0;
        return Smooth((u - lo) / (hi - lo));
    }

    /// <summary>基础插值过渡带宽占比 w ∈ [MinWidthFraction, 1]（|Δ| ≤ BasePortamentoCents ⇒ 全窗）。</summary>
    double WidthFraction(double deltaCents) {
        double a = Math.Abs(deltaCents);
        if (a <= 1e-9) return 1.0;
        if (_c.BasePortamentoCents <= 0) return 1.0;
        return Math.Clamp(_c.BasePortamentoCents / a, _c.MinWidthFraction, 1.0);
    }

    /// <summary>装饰弯的**低频形状** D(u) ∈ [−1,1]，两端为 0（裁K2-2 / K2-C1）。</summary>
    static double DecorShape(double u, double cycles) => Math.Sin(2 * Math.PI * cycles * u);

    /// <summary>
    /// **基础插值曲线**（L5 判据本体）：`f0(u) = f0_prev · 2^(Δ·S(u)/1200)`，`S = smoothstep`，带宽占比 w 居中。
    /// </summary>
    public static double PortamentoBase(double f0Prev, double f0Next, double u, double widthFraction) {
        if (f0Prev <= 0) return f0Next;
        double delta = 1200.0 * Math.Log2(Math.Max(1e-9, f0Next) / f0Prev);
        double lo = 0.5 - widthFraction / 2, hi = 0.5 + widthFraction / 2;
        double s = Smooth((u - lo) / (hi - lo));
        return f0Prev * Math.Pow(2, delta * s / 1200.0);
    }

    /// <summary>
    /// **完整契约曲线** = 基础插值 + 装饰弯（`--glide`）：`f0(u) = PortamentoBase(u) · 2^(decorCents·sin(2π·cycles·u)/1200)`。
    /// `decorCents = 0` ⇒ 退化为纯基础插值（L5 端点严格取 f0_prev/f0_next）。
    /// </summary>
    public static double F0Reference(double f0Prev, double f0Next, double u, double widthFraction,
                                     double decorCents, double decorCycles) {
        double b = PortamentoBase(f0Prev, f0Next, u, widthFraction);
        if (decorCents == 0) return b;
        return b * Math.Pow(2, decorCents * Math.Sin(2 * Math.PI * decorCycles * u) / 1200.0);
    }

    // ------------------------------------------------------------------ 辅音时长控制
    /// <summary>
    /// 把后音**头段**映射成 morph 窗的目标帧索引序列（长度 w）。
    /// 规则（任务书 §3.1/§3.2：`consonant` = 固定时长辅音段，按 `cons-stretch` 压缩/拉伸进 morph 窗）：
    ///   · 自然辅音帧数 <c>Ca = round(consonant / frameMs)</c>；目标帧数 <c>Ct = clamp(round(Ca · stretch), 1, w)</c>；
    ///   · 前 <c>Ct</c> 帧：把源辅音帧 [0, Ca) **线性重采样**到 Ct 帧（拉伸 stretch&gt;1 / 压缩 stretch&lt;1）；
    ///   · 其余帧：从源辅音之后（元音起点）1:1 顺延。
    /// 只有局部量（consonant、stretch、w、后音头帧），**无整段统计**。
    /// </summary>
    int[] HeadMap(double consonantMs, double stretch, int w, int nextLen) {
        int ca = Math.Max(1, (int)Math.Round(consonantMs / _c.FrameMs));
        int ct = (int)Math.Round(ca * stretch);
        ct = Math.Clamp(ct, 1, w);
        int caClamped = Math.Min(ca, nextLen);
        var map = new int[w];
        for (int j = 0; j < w; j++) {
            if (j < ct) {
                int s = (int)Math.Round(j * (double)caClamped / ct);
                map[j] = Math.Clamp(s, 0, Math.Max(0, caClamped - 1));
            } else {
                int s = ca + (j - ct);
                map[j] = Math.Clamp(s, 0, nextLen - 1);
            }
        }
        return map;
    }

    // ------------------------------------------------------------------ §3.2：单边界 morph
    /// <summary>
    /// **接口契约 §3.2**：输入「前一 voice 尾帧 PFrame 序列 + 后一音符首帧序列 + oto 三字段 + 配置」，
    /// 输出 **morph 窗的 PFrame 链**（W 帧，W = <see cref="WindowFrames"/>）。输出帧的 `Sp` 指向本模块
    /// 自有行池（喂核时被 Push 立即拷贝）；`FrameIndex` 由调用方在组装时按**绝对位置**重编（本方法填 0）。
    /// </summary>
    public PFrame[] Morph(PFrame[] prev, PFrame[] next, OtoTransFields oto, int windowIndex, out MorphLog log)
        => Morph(prev, next, oto, windowIndex, 0, 0.0, out log);

    /// <summary>同上，但允许调用方**显式给定窗长** <paramref name="forcedW"/>&gt;0（组装整条链时用，
    /// 保证与 <see cref="BuildChain"/> 预算的段长一致）。</summary>
    public PFrame[] Morph(PFrame[] prev, PFrame[] next, OtoTransFields oto, int windowIndex, int forcedW, out MorphLog log)
        => Morph(prev, next, oto, windowIndex, forcedW, 0.0, out log);

    /// <summary>
    /// 同上，但允许调用方**显式给定前音标称 f0** <paramref name="f0PrevOverride"/>（&gt;0 生效，否则按
    /// <see cref="NominalF0"/> 从帧链扫描）。K3b 的增量入口 <see cref="BeginNote"/> 用它把"上一 voice 的
    /// 标称 f0"作为常量传入：实时侧只持有尾帧，不能像离线那样扫描整条前音帧链。
    /// </summary>
    public PFrame[] Morph(PFrame[] prev, PFrame[] next, OtoTransFields oto, int windowIndex, int forcedW,
                          double f0PrevOverride, out MorphLog log) {
        if (prev.Length == 0 || next.Length == 0) throw new ArgumentException("Transition.Morph：前后帧序列都不得为空");
        int w = forcedW > 0
            ? Math.Max(1, Math.Min(forcedW, Math.Min(prev.Length, next.Length)))
            : Math.Max(1, Math.Min(WindowFrames(oto.OverlapMs), Math.Min(prev.Length, next.Length)));
        int spSize = prev[^1].Sp.Length;
        if (next[0].Sp.Length != spSize) throw new ArgumentException("Transition.Morph：sp 长度不一致（帧网格契约）");

        double f0Prev = f0PrevOverride > 0 ? f0PrevOverride : NominalF0(prev);
        var plan = Plan(w, f0Prev, NominalF0(next), oto, next.Length);

        var pool = new float[(long)w * spSize];
        _pools.Add(pool);
        var outFrames = new PFrame[w];
        var lg = new MorphLog {
            WindowIndex = windowIndex, StartFrame = 0, Frames = w,
            OverlapMs = oto.OverlapMs, ConsonantMs = oto.ConsonantMs, CutoffMs = oto.CutoffMs,
            F0Prev = plan.F0Prev, F0Next = plan.F0Next, DeltaCents = plan.Delta, WidthFraction = plan.Width,
            GlideCents = _c.GlideCents, GlideCycles = _c.GlideCycles,
            U = plan.U, Cross = plan.Cross, F0 = new double[w], Ap = new double[w],
            PrevIndex = new int[w], NextIndex = new int[w],
        };

        for (int j = 0; j < w; j++) {
            int pi = Math.Max(0, prev.Length - w + j);
            int ni = plan.Head[j];
            var pa = prev[pi];
            var nb = next[ni];
            long rowAt = (long)j * spSize;
            // K3bp-2：三处源头 f0 —— 前音帧 pa.F0、后音**频谱源**帧 nb.F0、后音**被窗替换**帧 next[j].F0。
            ComposeFrame(plan, j, pa.Sp.Span, pa.Ap, pa.F0, nb.Sp.Span, nb.Ap, nb.F0, next[j].F0,
                _c.GlideCents, _c.GlideCycles,
                pool.AsSpan((int)rowAt, spSize), out double f0, out double ap);
            var fr = new PFrame {
                F0 = f0, Ap = Math.Clamp(ap, 0.0, _c.ApCeiling), FrameIndex = 0,
                Sp = new ReadOnlyMemory<float>(pool, (int)rowAt, spSize),
            };
            outFrames[j] = fr;
            lg.F0[j] = f0; lg.Ap[j] = fr.Ap;
            lg.PrevIndex[j] = pi; lg.NextIndex[j] = ni;
        }
        log = lg;
        _log.Add(lg);
        return outFrames;
    }

    /// <summary>
    /// **窗计划**：把 (W, f0_prev, f0_next, oto, nextLen) 变成逐帧计划 —— 离线 <see cref="Morph"/> 与
    /// 实时接续共用的唯一来源（<see cref="ComposeFrame"/> 负责逐帧算术）。
    /// </summary>
    public MorphPlan Plan(int w, double f0Prev, double f0Next, OtoTransFields oto, int nextLen) {
        var p = new MorphPlan { W = w, F0Prev = f0Prev, F0Next = f0Next };
        p.Delta = f0Prev > 0 && f0Next > 0 ? 1200.0 * Math.Log2(f0Next / f0Prev) : 0.0;
        p.Width = WidthFraction(p.Delta);
        p.Head = HeadMap(oto.ConsonantMs, _c.ConsStretch, w, nextLen);
        p.U = new double[w]; p.Cross = new double[w]; p.Shape = new double[w];
        for (int j = 0; j < w; j++) {
            double u = (j + 1.0) / (w + 1.0);
            p.U[j] = u;
            p.Cross[j] = Smooth(u);              // sp/ap 交叉曲线（全窗）
            p.Shape[j] = GlideShape(u, p.Width);  // 基础 f0 插值曲线（带宽 w，曲线定义层）
        }
        return p;
    }

    /// <summary>
    /// **单个 morph 帧的特征合成**（<see cref="Morph"/> 与实时接续共用的唯一实现，K3b）：
    /// `sp = (1−c)·sa + c·sb`（线性**功率**域）、`f0 = f0_prev·2^(Δ·s/1200)`（+ 装饰弯）、`ap = (1−c)·apA + c·apB`。
    /// 调用方负责钳位 ap（<see cref="TransConfig.ApCeiling"/>）与帧序号重编。
    ///
    /// **K3bp-2 · 清音帧守卫（类别守卫，D100 现场修复）** —— 本方法对**帧的浊/清声明**做一次守卫：
    ///   · 三个 f0 入参 = 该 morph 帧的三处**形态源头** f0：
    ///     <paramref name="f0Prev"/>（前音源帧）、<paramref name="f0NextMap"/>（后音头**频谱源**帧，= <c>HeadMap[j]</c>）、
    ///     <paramref name="f0NextPos"/>（后音**被本窗替换的那一帧**，= <c>next[j]</c>；实时 = 本音符输出帧 <c>j</c> 的 f0）；
    ///   · 规则：**三处都 voiced（f0 &gt; <see cref="SynthConstants.VoicedF0Floor"/>）才把本帧声明为浊音**
    ///     （输出滑音曲线 f0，走谐波/浊音 road）；**任一为 unvoiced（f0 ≤ 该地板 = 清音谷/清辅音）⇒ 本帧
    ///     输出 f0 = 0（走清音/噪声 road）**，即 **不被声明为浊音帧**；
    ///   · 语义动机（K3bp 现场 D100）：morph 窗原来对窗内每帧都发布"滑音浊音 f0"（恒 &gt;0），于是
    ///     ① 把以清辅音/清音谷为主的混合帧（sp 摩擦、ap 高）**声明成浊音**——核的噪声路功率
    ///     ∝ `ap/(1−ap)·谐波功率`，对"声明浊音 + 高 ap"帧以大增益激励噪声；
    ///     ② `HeadMap` 在辅音段长于窗（`ca &gt; W`）时会把窗尾几帧**重采样到后音的浊元音**，
    ///     而窗后紧接着的**本体帧 j=W 仍是清音** ⇒ 人为造出"浊→清"交界；核的 R2 斜坡会拿上一浊帧的
    ///     `_raw`谐波功率 × `ap/(1−ap)`（ap≈0.99 ⇒ ×99）激励噪声 ⇒ ~10 kHz 宽频爆音。
    ///     加入 <paramref name="f0NextPos"/> 条件后，被窗替换的清音帧一律随本帧走清音路，于是
    ///     **窗尾与本体首帧的清/浊一致**，交界消失。
    ///   · 与 K1c/K3b **清→浊邻接 2 帧斜坡**的关系：输出 f0=0 的帧在核里走既有的 unvoiced 路径，
    ///     核的 R2 双向 2 帧幅值斜坡语义**原样保留**（本守卫不改核、不改窗长/释出/LEGATO 缺省）。
    /// </summary>
    public static void ComposeFrame(MorphPlan plan, int j, ReadOnlySpan<float> sa, double apA, double f0Prev,
            ReadOnlySpan<float> sb, double apB, double f0NextMap, double f0NextPos, double glideCents, double glideCycles,
            Span<float> dst, out double f0, out double ap) {
        double c = plan.Cross[j];
        for (int b = 0; b < dst.Length; b++) dst[b] = (float)((1 - c) * sa[b] + c * sb[b]);
        double s = plan.Shape[j];
        double f0base = plan.Delta == 0 ? plan.F0Prev : plan.F0Prev * Math.Pow(2, plan.Delta * s / 1200.0);
        double voicedF0 = glideCents == 0 ? f0base
            : f0base * Math.Pow(2, glideCents * DecorShape(plan.U[j], glideCycles) / 1200.0);
        // **K3bp-2 清音帧守卫**：三处源头都 voiced 才声明浊音；任一 unvoiced ⇒ f0=0（走清音/噪声 road）。
        bool allVoiced = f0Prev > SynthConstants.VoicedF0Floor
                         && f0NextMap > SynthConstants.VoicedF0Floor
                         && f0NextPos > SynthConstants.VoicedF0Floor;
        f0 = allVoiced ? voicedF0 : 0.0;
        ap = (1 - c) * apA + c * apB;
    }

    // ------------------------------------------------------------------ K3b：增量 Builder
    /// <summary>把尾帧链截到长度 <paramref name="w"/>（取**最后** w 帧；不足则取现有）。
    /// 与离线 `prev.Length − w + j` 的取帧口径一致。</summary>
    static PFrame[] TakeTail(PFrame[] frames, int w) {
        if (frames.Length == w) return frames;
        var t = new PFrame[w];
        for (int i = 0; i < w; i++) t[i] = frames[frames.Length - w + i];
        return t;
    }

    /// <summary>
    /// **K3b 增量 Builder**（任务书 §1）：把"上一 voice 已唱过的尾巴 + 后一音符"变成**边界 + 后音**的帧链：
    /// <c>[morph(W)] ++ next[W..n1)</c>。前置的 `prev[0..n0−W)` 由调用方（= 已经唱出去的那一段）自己持有
    /// ⇒ 拼起来**逐位等于** <see cref="BuildChain"/> 对同一两音符的输出（B1 锚）。
    ///
    /// 实现上**直接调用离线同一个 <see cref="Morph"/>**（同一 <see cref="Plan"/>/<see cref="ComposeFrame"/>），
    /// 差别只有一处：前音标称 f0 由 <see cref="PrevTail.NominalF0"/> **常量登记**（实时拿不到整条前音帧链）。
    /// </summary>
    /// <param name="frameIndexBase">输出首帧的**绝对链序号**（离线 = n0−W；实时/报告可给 0）。</param>
    public PFrame[] BeginNote(PrevTail prevTail, NoteChain next, out ChainInfo info)
        => BeginNote(prevTail, next, 0, out info);

    /// <summary>同上，显式指定绝对帧序号基（构造上保证与 BuildChain 的位置键控一致，见 B1）。</summary>
    public PFrame[] BeginNote(PrevTail prevTail, NoteChain next, int frameIndexBase, out ChainInfo info) {
        if (prevTail == null) throw new ArgumentNullException(nameof(prevTail));
        if (prevTail.Frames.Length == 0) throw new ArgumentException("Transition.BeginNote：上一 voice 尾帧为空");
        if (next.Frames.Length == 0) throw new ArgumentException("Transition.BeginNote：后一音符帧链为空");
        int prevTotal = prevTail.TotalFrames > 0 ? prevTail.TotalFrames : prevTail.Frames.Length;
        int n1 = next.Frames.Length;
        int w = WindowFramesFor(next.Oto, prevTotal, n1);
        w = Math.Max(1, Math.Min(w, Math.Min(prevTail.Frames.Length, n1)));
        var tail = TakeTail(prevTail.Frames, w);
        double f0Prev = prevTail.NominalF0 > 0 ? prevTail.NominalF0 : 0.0;
        var morph = Morph(tail, next.Frames, next.Oto, 0, w, f0Prev, out var mlg);

        int spSize = next.Frames[0].Sp.Length;
        int total = morph.Length + (n1 - w);
        var pool = new float[(long)total * spSize];
        _pools.Add(pool);
        var chain = new PFrame[total];
        int at = 0;
        for (int j = 0; j < morph.Length; j++) PutFrame(chain, pool, spSize, ref at, frameIndexBase, morph[j]);
        for (int f = w; f < n1; f++) PutFrame(chain, pool, spSize, ref at, frameIndexBase, next.Frames[f]);

        mlg.WindowIndex = 0;
        mlg.StartFrame = 0;
        var infoOut = new ChainInfo { TotalFrames = total };
        infoOut.Segments.Add(("morph", 0, 0, morph.Length));
        infoOut.Segments.Add(("note", 0, morph.Length, total - morph.Length));
        infoOut.MorphWindows.Add((0, morph.Length));
        infoOut.Oto.Add((next.Alias, next.Tone, next.Oto.OverlapMs, next.Oto.ConsonantMs, next.Oto.CutoffMs));
        infoOut.NoteLengths.Add(n1);
        LastChain = infoOut;
        info = infoOut;
        return chain;
    }

    /// <summary>把一帧（含 sp）拷进组装池并重编 FrameIndex。</summary>
    static void PutFrame(PFrame[] dst, float[] pool, int spSize, ref int at, int baseIndex, PFrame src) {
        long rowAt = (long)at * spSize;
        var sp = src.Sp.Span;
        for (int b = 0; b < spSize; b++) pool[rowAt + b] = b < sp.Length ? sp[b] : 0f;
        dst[at] = new PFrame {
            F0 = src.F0, Ap = src.Ap, FrameIndex = baseIndex + at,
            Sp = new ReadOnlyMemory<float>(pool, (int)rowAt, spSize),
        };
        at++;
    }

    /// <summary>该音符链的标称音高：首次出现的浊音 f0（音符 f0 在窗口内恒定 = ToneToFreq）。</summary>
    static double NominalF0(PFrame[] frames) {
        for (int i = 0; i < frames.Length; i++) {
            double f = frames[i].F0;
            if (f > 0) return f;
        }
        return 0;
    }

    // ------------------------------------------------------------------ 组装整条链
    /// <summary>
    /// 把 N 个音符链组装成**一条连音帧链**：<c>note0[0..n0−W0) ++ morph0(W0) ++ note1[W0..n1−W1) ++ …</c>。
    /// morph 窗**替换**边界两侧各 W 帧（不是插入 ⇒ 总长按 overlap 语义缩短，与 UTAU 一致）。
    /// 输出帧的 `FrameIndex` = **绝对链序号**（= 核 RNG/相位键，构造上保证分块==整段）。
    /// </summary>
    public PFrame[] BuildChain(IReadOnlyList<NoteChain> notes, out ChainInfo info) {
        if (notes.Count == 0) throw new ArgumentException("Transition.BuildChain：音符序列为空");
        int k = notes.Count;
        var w = new int[Math.Max(0, k - 1)];
        for (int i = 0; i + 1 < k; i++) {
            // K3b：窗长计算与增量入口 BeginNote 共用同一式（WindowFramesFor）⇒ W 必然一致。
            w[i] = WindowFramesFor(notes[i + 1].Oto, notes[i].Frames.Length, notes[i + 1].Frames.Length);
        }

        var infoOut = new ChainInfo();
        int total = 0;
        for (int i = 0; i < k; i++) {
            int left = i > 0 ? w[i - 1] : 0;
            int right = i + 1 < k ? w[i] : 0;
            int middle = notes[i].Frames.Length - left - right;
            if (middle < 1) throw new InvalidOperationException(
                $"Transition：音符 {i} 太短（{notes[i].Frames.Length} 帧），放不下 morph 窗（left={left}, right={right}）");
            total += middle;
        }
        for (int i = 0; i < w.Length; i++) total += w[i];

        int spSize = notes[0].Frames[0].Sp.Length;
        var pool = new float[(long)total * spSize];
        _pools.Add(pool);
        var chain = new PFrame[total];
        int at = 0;

        for (int i = 0; i < k; i++) {
            var n = notes[i];
            infoOut.Oto.Add((n.Alias, n.Tone, n.Oto.OverlapMs, n.Oto.ConsonantMs, n.Oto.CutoffMs));
            infoOut.NoteLengths.Add(n.Frames.Length);
            int left = i > 0 ? w[i - 1] : 0;
            int right = i + 1 < k ? w[i] : 0;
            int middle = n.Frames.Length - left - right;
            int segStart = at;
            for (int f = left; f < n.Frames.Length - right; f++) {
                var src = n.Frames[f];
                long rowAt = (long)at * spSize;
                var sp = src.Sp.Span;
                for (int b = 0; b < spSize; b++) pool[rowAt + b] = sp[b];
                chain[at] = new PFrame {
                    F0 = src.F0, Ap = src.Ap, FrameIndex = at,
                    Sp = new ReadOnlyMemory<float>(pool, (int)rowAt, spSize),
                };
                at++;
            }
            infoOut.Segments.Add(("note", i, segStart, middle));

            if (i + 1 < k) {
                int mStart = at;
                var morph = Morph(n.Frames, notes[i + 1].Frames, notes[i + 1].Oto, i, w[i], out var mlg);
                for (int j = 0; j < morph.Length; j++) {
                    var mf = morph[j];
                    long rowAt = (long)at * spSize;
                    var sp = mf.Sp.Span;
                    for (int b = 0; b < spSize; b++) pool[rowAt + b] = sp[b];
                    chain[at] = new PFrame {
                        F0 = mf.F0, Ap = mf.Ap, FrameIndex = at,
                        Sp = new ReadOnlyMemory<float>(pool, (int)rowAt, spSize),
                    };
                    at++;
                }
                mlg.StartFrame = mStart;
                infoOut.Segments.Add(("morph", i, mStart, morph.Length));
                infoOut.MorphWindows.Add((mStart, mStart + morph.Length));
            }
        }

        infoOut.TotalFrames = total;
        LastChain = infoOut;
        info = infoOut;
        return chain;
    }

    /// <summary>
    /// 滑音曲线参考值（Hz），**旧签名保留为薄封装**（= <see cref="PortamentoBase"/>，纯基础插值，无装饰）：
    /// u ∈ (0,1) 处 <c>f0 = f0_prev · 2^(Δ·S(u)/1200)</c>。新口径请用 <see cref="F0Reference"/>。
    /// </summary>
    public static double GlideReference(double f0Prev, double f0Next, double u, double widthFraction)
        => PortamentoBase(f0Prev, f0Next, u, widthFraction);
}
