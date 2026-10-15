namespace OuLive.SynthSpike;

/// <summary>
/// K1 调制预设 —— **任务书 `tasks/K1-延音活气.md` §12 裁4（③ 相对注入）+ §1 表（①②④）+ §3.1/§3.2 的数值契约**。
/// 所有 OU 参数与钳位都在这里（<see cref="SustainModulator"/> 内**不得有裸魔数**）。
///
/// 数值来源逐条对齐：
///   · ① 能量微漂：σ = **0.15 dB/√s**、硬钳位 **±0.5 dB**（§1 表）；
///   · ② f0 微抖：硬钳位 **±<see cref="JitterClampCents"/>**（= `--mod-jitter-cents`，缺省 3 音分）；
///   · ③ 气声呼吸：**相对倍乘 + 绝对兜底小量**（§12 裁4）——
///     `ap_out = ap_src·(1 + m(t)) + floor(t)`，`m ∈ [−0.35, +0.5]`（OU 慢过程，硬钳位），
///     `floor ∈ [0, 0.004]` 绝对小量（同 OU 族，硬钳位）；原 §1 的绝对加法项（0.02·(1+sin)+0.01 游走）**已废止**（D39）；
///   · ④ 共振峰微变：逐帧谱包络扰动，硬钳位 **±0.3 dB**（§1 表）。
/// ②③④ 的 **σ** 任务书未给：统一由**唯一一条规则**推出 —— 稳态标准差 = 钳位/2
/// （即 σ = 钳位/√(2τ)，τ = <see cref="TauSec"/> = 0.5 s）⇒ 不引入任务书之外的自由参数。
/// ③ 的**量纲教训**（K0 D1 同族）：sp 是**功率**量纲、ap 是**比例**量纲 —— 把"比例摆动"写成
/// **绝对加法**会在干净音源（ap≈0.004）上注入数倍于源自身的噪声功率（实测噪声路 +7 dB）⇒
/// 违反 docs/10 §4.7「禁止把绝对量冒充相对量」的同类错误。故 ③ 一律**相对**作用于 ap_src，
/// 只留一个 ≤0.004 的绝对兜底 floor（用于 ap_src≈0 时仍有可听的气声底）。
/// 任务书 **§3.3（"预设档"表）在文件里不存在**（§3 只有 3.1/3.2）；数值以 §1 表 + §8 派发提示词为准 —— 见偏差表 v6。
/// </summary>
public sealed class ModConfig {
    /// <summary>预设：`--mod-depth` 的整体缩放（1.0 = §1 表数值 / §12 裁4 数值）。</summary>
    public double Depth = 0.6;
    /// <summary>OU 相关时间（s）——"慢过程"硬约束（任务书 §1：相关时间 ≥ 0.5 s）。</summary>
    public double TauSec = 0.5;
    /// <summary>帧步长（s）——与核的帧网格一致（hop = fs/100 = 10 ms）。</summary>
    public double DtSec = 0.01;

    // ① 能量微漂（dB 域乘子）
    public double EnergySigmaDbPerSqrtSec = 0.15;
    public double EnergyClampDb = 0.5;

    // ② f0 微抖（音分域）
    public double JitterClampCents = 3.0;
    public double JitterSigmaCentsPerSqrtSec = 3.0;

    // ③ 气声呼吸（**相对倍乘 + 绝对兜底**，§12 裁4）
    /// <summary>m(t) 上界（相对倍乘，无量纲）：ap_out = ap_src·(1+m)+floor，m ∈ [−BreathRelDown, +BreathRelUp]。</summary>
    public double BreathRelUp = 0.5;
    /// <summary>m(t) 下界幅值。</summary>
    public double BreathRelDown = 0.35;
    /// <summary>m 的 OU σ（√s）——由唯一规则 σ = 上界/√(2τ) 推出（稳态 sd = 上界/2）。</summary>
    public double BreathRelSigmaPerSqrtSec = 0.5;
    /// <summary>floor(t) 上界（绝对小量，ap 量纲），下界 0。</summary>
    public double BreathFloorMax = 0.004;
    /// <summary>floor 的 OU σ（√s）——由唯一规则 σ = 上界/√(2τ) 推出。</summary>
    public double BreathFloorSigmaPerSqrtSec = 0.004;

    // ④ 共振峰微变（谱包络逐帧扰动，dB 域）
    public double SpClampDb = 0.3;
    public double SpSigmaDbPerSqrtSec = 0.3;
    /// <summary>谱形基函数个数（低频谱形；每个一个独立 OU 流 ⇒ 独立种子）。</summary>
    public int SpBasisCount = 3;

    /// <summary>
    /// `ap_out` 的**物理上限硬顶**。ap 是**比例**量纲（噪声/谐波功率比 ⇒ 物理上 ≤1；同族量纲依据见
    /// K0 **D1** 与 docs/10 §4.7），取 0.99 = 保留 1% 余量的实现取值（任务书只给 ③ 的相对注入契约
    /// `ap_out = ap_src·(1+m)+floor`（§12 裁4）与「硬钳位」要求，未规定具体顶值 ⇒ 顶值属实现选择）。
    /// 本字段是把原先 `SustainModulator.Modulate` 里的**裸魔数 0.99 迁入 ModConfig**：**数值不变、行为逐位不变**。
    /// </summary>
    public double ApHardCeiling = 0.99;

    /// <summary>§1 表默认档（所有者已确认）。</summary>
    public static ModConfig Preset() => new();

    /// <summary>把 `--mod-depth` / `--mod-jitter-cents` / `--level-delta-max` 的 CLI 值写进来（σ 按同一条规则跟随）。</summary>
    public ModConfig WithCli(double depth, double jitterClampCents, double levelDeltaMaxDb) {
        Depth = depth;
        JitterClampCents = jitterClampCents;
        JitterSigmaCentsPerSqrtSec = jitterClampCents / Math.Sqrt(2 * TauSec);
        EnergyClampDb = levelDeltaMaxDb;
        return this;
    }
}

/// <summary>
/// **K1 特征域预处理器**（任务书 §3.2）：在 <see cref="PFrame"/> 送进核**之前**逐帧变换
/// f0 / ap / 总功率（增益）/ 谱包络。**核内部零改动**（`HarmonicKernel` 等一字未动）。
///
/// 构造性质：
///   1. **确定性**：全部随机性来自 `Hash.Mix(seed, frameIndex, stream)` 键控的 OU 轨迹
///      ⇒ 调制量是 (种子, 帧序号, 流号) 的**纯函数**，与分块/调用顺序无关（B6 分块==整段的前提）；
///   2. **有界**：每个 OU **每步硬钳位**（<c>Math.Clamp</c>，不是软限幅），f0/ap/sp 三类各自再钳一次；
///   3. **零整段统计**：只看"当前帧 + 帧序号"（+ tSec 的相位函数），**不读任何整段/窗内统计量**（docs/10 §4.7；V49/V52/V54 判据）；
///   4. **热路径零分配**：OU 轨迹、sp 行池、PFrame 池、分量日志全部在 <see cref="EnsureCapacity"/> 预分配；
///   5. **off = 零代码路径**：`--sustain-mod off` 时 Harness **不构造、不调用**本类（B1 逐位锚）。
///
/// 不做（任务书 §1/§7 明令）：不回放源素材帧序列（输入只有稳态帧与 frameIndex，无源区间句柄）、
/// 无趋势项、不跨音素、不含颤音/弯音（弯音只走 `--bend-test` 的独立通路，与 cents 相加进同一式子）。
/// </summary>
public sealed class SustainModulator {
    /// <summary>OU 流编号（各自独立键控 ⇒ 互不相关、独立种子）。</summary>
    enum Stream { Energy = 0, Cents = 1, Sp0 = 2, BreathRel = 5, BreathFloor = 6 }
    const int StreamCount = 8;

    /// <summary>帧网格契约（任务书 §3.3 / K0）：1025 bins。调制器不改它。</summary>
    public const int ContractSpSize = 1025;

    readonly ModConfig _cfg;
    readonly ulong _seed;

    readonly double[][] _ou = new double[StreamCount][];
    PFrame[] _frames = [];
    float[] _rows = [];
    int _capacity;
    double _lastSpSumDb;

    double[] _logGainDb = [], _logCents = [], _logApDelta = [], _logApRel = [], _logApFloor = [], _logSpMaxDb = [];
    int _logCount;

    /// <summary>延音段起点（输出帧坐标；Harness 在渲染前设置）。**起点之前的帧完全不碰**（起音/1:1 段保留，docs/10 §5）。</summary>
    public int SustainStartFrame { get; set; }
    /// <summary>`--bend-test`：延音中段注入的恒定弯音（音分）。0 = 关（缺省）。</summary>
    public double BendCents;
    /// <summary>弯音注入窗（输出帧坐标，[from,to)）。</summary>
    public int BendFromFrame = -1, BendToFrame = -1;

    public SustainModulator(ModConfig cfg, int seed) {
        _cfg = cfg;
        _seed = (ulong)seed;
        for (int s = 0; s < StreamCount; s++) _ou[s] = [];
    }

    /// <summary>有效帧容量（=<see cref="EnsureCapacity"/> 的入参）。</summary>
    public int Capacity => _capacity;

    /// <summary>逐帧分量日志（B5 的数字直接来自这里，不是报告推断）。</summary>
    public int LogCount => _logCount;
    public double LogGainDb(int frame) => _logGainDb[frame];
    public double LogCents(int frame) => _logCents[frame];
    /// <summary>③ 相对倍乘 m(t)（无量纲；**有界量**，§12 裁4 的硬钳位对象）。</summary>
    public double LogApRel(int frame) => _logApRel[frame];
    /// <summary>③ 绝对兜底 floor(t)（ap 量纲；**有界量**，§12 裁4 的硬钳位对象）。</summary>
    public double LogApFloor(int frame) => _logApFloor[frame];
    /// <summary>③ 实际 ap 变化 Δ = ap_out − ap_src（参考量；由 m/floor 与 ap_src 共同决定，非独立钳位对象）。</summary>
    public double LogApDelta(int frame) => _logApDelta[frame];
    public double LogSpMaxDb(int frame) => _logSpMaxDb[frame];
    /// <summary>诊断：上一帧调制后 sp 总功率相对变化（dB，能量分量 + 谱形的合成结果）。</summary>
    public double LastSpSumDb => _lastSpSumDb;

    /// <summary>预分配（渲染前调用，非热路径）。容量变化 = 重算 OU 轨迹（轨迹只依赖 (seed, 帧序号)，与容量无关的部分逐位不变）。</summary>
    public void EnsureCapacity(int frames) {
        frames = Math.Max(1, frames);
        if (frames == _capacity) return;
        for (int s = 0; s < StreamCount; s++) {
            var t = new double[frames];
            double sigma = SigmaOf(s);
            var (lo, hi) = ClampOf(s);
            if (sigma > 0) {
                double a = Math.Exp(-_cfg.DtSec / _cfg.TauSec);
                double b = sigma * Math.Sqrt(_cfg.TauSec / 2 * (1 - a * a));
                double x = 0;
                for (int n = 0; n < frames; n++) {
                    x = a * x + b * Gaussian(_seed, n, s);
                    x = Math.Clamp(x, lo, hi);               // **硬钳位**（每步；不是软限幅）
                    t[n] = x;
                }
            }
            _ou[s] = t;
        }
        _rows = new float[(long)frames * ContractSpSize];
        var pool = new PFrame[frames];                            // PFrame 池：槽位 Sp 绑定到自己的行
        for (int n = 0; n < frames; n++) {
            pool[n] = new PFrame { Sp = new ReadOnlyMemory<float>(_rows, n * ContractSpSize, ContractSpSize) };
        }
        _frames = pool;
        _logGainDb = new double[frames];
        _logCents = new double[frames];
        _logApDelta = new double[frames];
        _logApRel = new double[frames];
        _logApFloor = new double[frames];
        _logSpMaxDb = new double[frames];
        _logCount = 0;
        _capacity = frames;
    }

    double SigmaOf(int stream) => stream switch {
        (int)Stream.Energy => _cfg.EnergySigmaDbPerSqrtSec,
        (int)Stream.Cents => _cfg.JitterSigmaCentsPerSqrtSec,
        (int)Stream.Sp0 or ((int)Stream.Sp0 + 1) or ((int)Stream.Sp0 + 2) => _cfg.SpSigmaDbPerSqrtSec,
        (int)Stream.BreathRel => _cfg.BreathRelSigmaPerSqrtSec,
        (int)Stream.BreathFloor => _cfg.BreathFloorSigmaPerSqrtSec,
        _ => 0,
    };

    /// <summary>逐流硬钳位区间（**允许非对称**：③ 的 m ∈ [−0.35, +0.5]、floor ∈ [0, 0.004]）。</summary>
    (double Lo, double Hi) ClampOf(int stream) => stream switch {
        (int)Stream.Energy => (-_cfg.EnergyClampDb, _cfg.EnergyClampDb),
        (int)Stream.Cents => (-_cfg.JitterClampCents, _cfg.JitterClampCents),
        (int)Stream.Sp0 or ((int)Stream.Sp0 + 1) or ((int)Stream.Sp0 + 2) => (-_cfg.SpClampDb, _cfg.SpClampDb),
        (int)Stream.BreathRel => (-_cfg.BreathRelDown, _cfg.BreathRelUp),
        (int)Stream.BreathFloor => (0.0, _cfg.BreathFloorMax),
        _ => (0.0, 0.0),
    };

    /// <summary>Box–Muller（键控种子 ⇒ 确定性；各流独立键控 ⇒ 互不相关）。</summary>
    static double Gaussian(ulong seed, int frameIndex, int stream) {
        var rng = new SplitMix64(Hash.Mix(seed ^ ((ulong)stream << 56), frameIndex));
        double u1 = Math.Max(1e-12, rng.NextDouble());
        double u2 = rng.NextDouble();
        return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }

    /// <summary>
    /// 任务书 §3.2 契约：输入单条延音稳态帧 + 全局帧序号（+ 秒时刻），输出该帧的调制结果。
    /// **输出长度/帧网格/1025 bins 契约不变**；返回对象的 Sp 指向调制器自有行池（核 Push 立即拷贝）。
    /// 延音起点之前的帧、以及 off 模式，都**原样返回**（零调制路径）。
    /// </summary>
    public PFrame Modulate(PFrame frozen, int frameIndex, double tSec) {
        int spSize = frozen.Sp.Length;
        if (frameIndex < SustainStartFrame || _cfg.Depth <= 0 || spSize != ContractSpSize || frameIndex >= _capacity) {
            RecordZero(frameIndex);
            return frozen;                                  // ← 起点前 / off：**零调制路径**
        }
        int n = frameIndex;

        double gainDb = _cfg.Depth * _ou[(int)Stream.Energy][n];
        double cents = _cfg.Depth * _ou[(int)Stream.Cents][n];
        bool bendOn = BendCents != 0 && BendFromFrame >= 0 && frameIndex >= BendFromFrame && frameIndex < BendToFrame;
        double bend = bendOn ? BendCents : 0;

        // ③ 气声呼吸（§12 裁4：**相对倍乘 + 绝对兜底小量**）：ap_out = ap_src·(1 + m) + floor
        //    · m   = Depth·OU（硬钳位 [−0.35, +0.5]，随 --mod-depth 缩放）；"在源自身呼吸量基础上摆动"
        //    · floor = Depth·OU（硬钳位 [0, 0.004]）；ap_src≈0 时的绝对气声底（量纲教训见 ModConfig 注释）
        //    旧实现的**绝对加法**（0.02·(1+sin)+0.01 游走，钳位 0.03）在 ap≈0.004 的干净音源上
        //    注入 5–8 倍源自身呼吸量、噪声路 +7 dB ⇒ 已废止（D39；K0 D1 同族量纲错误）。
        double m = _cfg.Depth * _ou[(int)Stream.BreathRel][n];
        double floor = _cfg.Depth * _ou[(int)Stream.BreathFloor][n];

        // ④ 共振峰微变：3 个零均值低频谱形基函数（每基一个独立 OU）；|p| ≤ Depth·SpClampDb 由构造保证 + 逐 bin 硬钳位
        var src = frozen.Sp.Span;
        double c1 = _ou[(int)Stream.Sp0][n], c2 = _ou[(int)Stream.Sp0 + 1][n], c3 = _ou[(int)Stream.Sp0 + 2][n];
        int mBasis = Math.Max(1, _cfg.SpBasisCount);
        double clampDb = _cfg.Depth * _cfg.SpClampDb;
        double gainPow = Math.Pow(10, gainDb / 10.0);          // 功率域总功率乘子
        double logDen = Math.Log(spSize - 1.0);
        var dst = _frames[n];
        long rowAt = (long)n * spSize;
        double spMax = 0, sumSrc = 0, sumDst = 0;
        for (int b = 0; b < spSize; b++) {
            double s = src[b];
            double sv = s > 0 ? s : 0;
            double u = b <= 1 ? 0.0 : Math.Log((double)b) / logDen;               // 对数频率轴 0..1（"低频"谱形）
            double t2 = 2 * u - 1;                                                // Legendre P3 自变量
            double shape = c1 * Math.Cos(Math.PI * u) + c2 * Math.Cos(2 * Math.PI * u)
                           + c3 * (5 * t2 * t2 * t2 - 3 * t2) / 2;
            double pDb = Math.Clamp(_cfg.Depth * shape / mBasis, -clampDb, clampDb);   // 硬钳位（逐 bin）
            double abs = Math.Abs(pDb);
            if (abs > spMax) spMax = abs;
            double v = sv * gainPow * Math.Pow(10, pDb / 10.0);
            _rows[rowAt + b] = (float)(v > 0 ? v : 0);
            sumSrc += sv;
            sumDst += v;
        }
        dst.FrameIndex = frozen.FrameIndex;
        dst.F0 = frozen.F0 > 0 ? frozen.F0 * Math.Pow(2, (cents + bend) / 1200.0) : 0;
        double apOut = Math.Clamp(frozen.Ap * (1 + m) + floor, 0.0, _cfg.ApHardCeiling);
        dst.Ap = apOut;
        _lastSpSumDb = sumSrc > 0 && sumDst > 0 ? 10 * Math.Log10(sumDst / sumSrc) : 0;

        _logGainDb[frameIndex] = gainDb;
        _logCents[frameIndex] = cents;
        _logApRel[frameIndex] = m;
        _logApFloor[frameIndex] = floor;
        _logApDelta[frameIndex] = apOut - frozen.Ap;
        _logSpMaxDb[frameIndex] = spMax;
        if (frameIndex + 1 > _logCount) _logCount = frameIndex + 1;
        return dst;
    }

    void RecordZero(int frameIndex) {
        if (frameIndex < 0 || frameIndex >= _logGainDb.Length) return;
        _logGainDb[frameIndex] = 0; _logCents[frameIndex] = 0;
        _logApDelta[frameIndex] = 0; _logApRel[frameIndex] = 0; _logApFloor[frameIndex] = 0;
        _logSpMaxDb[frameIndex] = 0;
        if (frameIndex + 1 > _logCount) _logCount = frameIndex + 1;
    }
}
