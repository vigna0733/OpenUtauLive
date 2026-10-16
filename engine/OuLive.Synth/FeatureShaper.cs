namespace OuLive.Synth;

/// <summary>
/// **四参数的载体**（K4a）。为什么不由本文件直接吃 <c>OuLive.Render.LiveParams</c>：
/// <see cref="OuLive.Synth"/> 有意**不依赖** <c>OuLive.Render</c>（无环：Render → Synth 单向），
/// 而 <c>LiveParams</c> 定义在 Render 侧 ⇒ 直接引用会造出项目环。
/// 于是 Shaper 只吃这四个标量；接线侧（Render 的 <c>NoteRenderer</c> / 引擎离线）
/// 从 <c>LiveParams</c> 逐帧映射过来。**语义与取值域逐字一致**（tension/breathiness/gender = 0.5 中性、
/// voicing = 1.0 中性）。这是对任务书签名 `Shape(PFrame[], LiveParams)` 的**必要收紧**（登记偏差表 v25）。
/// </summary>
public readonly struct FeatureParams {
    /// <summary>张力（0..1；0.5 = 中性）。听感方向：↑ 更亮（高频增益）。</summary>
    public readonly double Tension;
    /// <summary>气声（0..1；0.5 = 中性）。听感方向：↑ 更噪声（ap 加法）。</summary>
    public readonly double Breathiness;
    /// <summary>浊音度（0..1；1.0 = 中性）。听感方向：↓ 清音化（谐波/噪声比）。</summary>
    public readonly double Voicing;
    /// <summary>性别（0..1；0.5 = 中性）。听感方向：↑ 更暗（共振峰下移 = sp 频轴重采样）。</summary>
    public readonly double Gender;

    public FeatureParams(double tension, double breathiness, double voicing, double gender) {
        Tension = tension;
        Breathiness = breathiness;
        Voicing = voicing;
        Gender = gender;
    }

    /// <summary>四参数中性（与 <c>LiveParams</c> 的缺省值逐位相同：0.5 / 0.5 / 1.0 / 0.5）。</summary>
    public static FeatureParams Neutral => new(0.5, 0.5, 1.0, 0.5);

    /// <summary>
    /// **数学恒等的判据**：四值**逐位**等于中性值。为 true 时 <see cref="FeatureShaper.Shape"/> 直接返回、
    /// **不碰任何帧**（N1 中性恒等的一票否决：默认声音必须与 K4 已交付逐位相同）。
    /// 用精确相等而不是 epsilon：缺省值就是这四个字面量 ⇒ 缺省路径必然命中；
    /// 而"接近中性"的参数本来就该产生"接近恒等"的效果（连续映射），不该被吞成恒等。
    /// </summary>
    public bool IsNeutral =>
        Tension == 0.5 && Breathiness == 0.5 && Voicing == 1.0 && Gender == 0.5;
}

/// <summary>
/// **K4a · 四参数特征域 Shaper**（任务书 `tasks/K4a-四参数映射.md` §1）。
///
/// 位置 = **PFrame 送进合成核之前**（"把配方调好再做菜"，不是"改菜谱架构"）：核（<c>HarmonicKernel</c>）/
/// <c>Dsp</c>/<c>Modulator</c>/<c>Transition</c> **零改动**；本类只看"当前帧 + 四个参数"。
///
/// 四个映射（初案，方向必须可量测；判据 = `docs/06` §4 表）：
/// <list type="bullet">
/// <item><c>tension</c>：sp **亮度增益** —— 逐 bin 增益 <c>g(u) = 1 + (t−0.5)·2·<see cref="TensionHighGain"/>·u</c>，
///   <c>u = b/(N−1)</c>（低频 1×、向高频单调抬到全幅 **×3.0**；K4a-2 重校准，原 ×1.5）。tension 0.5 ⇒ 全 1×（恒等）。</item>
/// <item><c>breathiness</c>：**ap 加法** <c>ap ← clamp(ap + <see cref="BreathApMax"/>·2·(br−0.5), 0, <see cref="ApCeiling"/>)</c>
///   （br 0.5 ⇒ 0）。方向：br↑ ⇒ ap↑ ⇒ 噪声↑。</item>
/// <item><c>voicing</c>：**谐波/噪声比缩放** —— 谐波路功率 ×<c>kv</c>、噪声路功率 ×<c>(1 + (1−kv)·<see cref="VoicingNoiseMirror"/>)</c>
///   （<c>kv = voicing</c>；噪声侧关于中性 1.0 的**对称反转**）。核里谐波功率 ∝(1−ap)·sp、噪声 ∝ap·sp
///   ⇒ 由两个方程解出等效的 <c>sp 增益 g_v</c> 与 <c>ap'</c>（见 <see cref="Shape"/> 内联推导）。voicing 1.0 ⇒ 恒等。</item>
/// <item><c>gender</c>：**sp 频轴重采样**（共振峰移动）—— 缩放因子 <c>s = 1 + <see cref="GenderShiftMax"/>·(0.5−gender)</c>
///   ∈[0.85,1.15]，**随功率守恒因子 1/s**；<c>s&gt;1</c> = 更"小/亮"、<c>s&lt;1</c> = 更"大/暗"。gender 0.5 ⇒ s=1（恒等）。</item>
/// </list>
///
/// 构造性质（与仓库纪律一致）：
///   1. **中性 = 零代码路径**：<see cref="FeatureParams.IsNeutral"/> ⇒ 立即返回，**不写任何字节**（N1 逐位锚）；
///   2. **逐帧纯函数**：每一帧的变换只依赖"该帧 sp/ap + 四个参数"⇒ 与分块/调用顺序无关（分块 == 整段）；
///   3. **零整段统计**：不读任何渲染前统计量（docs/10 §4.7）；
///   4. **热路径零分配**：输出行池在 <see cref="EnsureCapacity"/> 预分配；
///   5. **不读核内部状态**：只吃 PFrame[] + <see cref="FeatureParams"/>。
///
/// 输出口径：把变换后的功率谱写进自有行池并**改指向** <see cref="PFrame.Sp"/>（核 <c>Push</c> 立即拷贝 ⇒ 可安全复用）。
/// 与 <see cref="SustainModulator"/> 同一契约（返回对象的 Sp 指向类内行池）。
/// </summary>
public sealed class FeatureShaper {
    /// <summary>tension = 1.0 时**最高 bin** 的**额外**功率增益（<c>2.0</c> ⇒ 全幅顶到 <c>1 + 2.0 = ×3.0</c>）。
    /// **K4a-2 重校准**（所有者 N6 听感：tension 不可闻）：原 <c>0.5</c>（×1.5）→ <c>2.0</c>（×3.0）；
    /// 曲线**形状语义不变**（线性低频 1×）、仅缩放 full-scale 值；中性 0.5 ⇒ 全 1×（与常数无关 ⇒ 恒等不受影响）。</summary>
    public const double TensionHighGain = 2.0;
    /// <summary>breathiness 的 ap 加法系数上界（任务书 §1：w ≤ 0.25；此处 w = 该值 × 2 归一到 ±1）。</summary>
    public const double BreathApMax = 0.25;
    /// <summary>voicing 噪声侧"对称反转"系数（噪声 ×(1 + (1−kv)·该值)；=1 ⇒ ×(2−kv)）。</summary>
    public const double VoicingNoiseMirror = 1.0;
    /// <summary>gender 频轴缩放的最大偏移（s ∈ [1−0.15, 1+0.15]）。</summary>
    public const double GenderShiftMax = 0.15;
    /// <summary>ap 物理上限硬顶（与 <c>Modulator.ModConfig.ApHardCeiling</c> 同值：保留 1% 余量）。</summary>
    public const double ApCeiling = 0.99;

    float[] _rows = [];
    PFrame[] _out = [];
    int _frames;
    int _spSize;

    /// <summary>非恒等调用的累计次数（诊断；中性调用不计）。</summary>
    public long ShapeCalls { get; private set; }
    /// <summary>被实际改写 sp/ap 的累计帧数（诊断）。</summary>
    public long ShapedFrames { get; private set; }

    /// <summary>预计分配帧数（渲染前调用；容量变化只重分配行池/输出帧池，不改任何数值语义）。</summary>
    public void EnsureCapacity(int frames, int spSize) {
        frames = Math.Max(1, frames);
        spSize = Math.Max(1, spSize);
        if (frames == _frames && spSize == _spSize) return;
        _rows = new float[(long)frames * spSize];
        _out = new PFrame[frames];
        for (int i = 0; i < frames; i++) {
            _out[i] = new PFrame { Sp = new ReadOnlyMemory<float>(_rows, i * spSize, spSize) };
        }
        _frames = frames;
        _spSize = spSize;
    }

    /// <summary>
    /// 把 <paramref name="frames"/> 逐帧做四参数变换。**不修改传入的 PFrame 对象**（上游可能是调制器/源窗口的
    /// 复用帧）——而是把变换结果写进类内行池，并用类内输出帧**替换数组元素**（<c>frames[i] = _out[i]</c>）。
    /// 调用方 Push 时核立即拷贝 ⇒ 行池可安全复用。中性时**直接返回**（数组一字不动）。
    /// </summary>
    public void Shape(PFrame[] frames, in FeatureParams p) {
        if (frames == null || frames.Length == 0) return;
        // ① 中性恒等：**一票否决** —— 一个字节都不碰，默认声音与 K4 已交付逐位相同（N1）。
        if (p.IsNeutral) return;

        int n = frames.Length;
        int spSize = frames[0].Sp.Length;
        if (spSize < 2) return;
        if (_rows.Length < (long)n * spSize || _spSize != spSize) EnsureCapacity(n, spSize);

        double tension = Math.Clamp(p.Tension, 0.0, 1.0);
        double breath = Math.Clamp(p.Breathiness, 0.0, 1.0);
        double voicing = Math.Clamp(p.Voicing, 0.0, 1.0);
        double gender = Math.Clamp(p.Gender, 0.0, 1.0);

        // gender：频轴缩放 s（gender 0.5 ⇒ 1.0）；按功率守恒乘 1/s。
        double s = 1.0 + GenderShiftMax * (0.5 - gender);
        double genderScale = 1.0 / s;
        bool genderIdentity = s == 1.0;      // s==1 时重采样逐位恒等（frac=0）⇒ 可跳过读邻居
        // tension：低频 1× → 高频 ×(1 + TensionHighGain)（= ×3.0；中性 0.5 ⇒ 全 1× 恒等）。
        double tensionScale = (tension - 0.5) * 2.0 * TensionHighGain;   // ±2.0
        double invDenom = spSize > 1 ? 1.0 / (spSize - 1) : 0.0;
        // breathiness：ap 加法（br 0.5 ⇒ 0）。
        double apAdd = BreathApMax * (breath - 0.5) * 2.0;               // ±0.25
        // voicing：谐波 ×kv、噪声 ×(1 + (1−kv)·mirror)。
        double kv = voicing;
        double noiseScale = 1.0 + (1.0 - kv) * VoicingNoiseMirror;

        for (int i = 0; i < n; i++) {
            var f = frames[i];
            var src = f.Sp.Span;
            if (src.Length != spSize) continue;   // 契约长度不符：本帧原样（不改数组）

            double a0 = Math.Clamp(f.Ap, 0.0, ApCeiling);
            double a1 = Math.Clamp(a0 + apAdd, 0.0, ApCeiling);
            // 等效 sp 增益与目标 ap：谐波'=(1−ap')·g·sp = kv·(1−a1)·sp；噪声'=ap'·g·sp = noiseScale·a1·sp。
            double gv = kv * (1.0 - a1) + noiseScale * a1;
            double apOut = gv > 0 ? Math.Clamp(noiseScale * a1 / gv, 0.0, ApCeiling) : a1;

            long off = (long)i * spSize;
            for (int b = 0; b < spSize; b++) {
                // ① gender：new[b] = old[b/s]（功率轴），乘 1/s 保持总功率
                double v;
                if (genderIdentity) {
                    v = src[b];
                } else {
                    double x = b * genderScale;
                    int i0 = (int)x;
                    if (i0 >= spSize - 1) {
                        v = src[spSize - 1];
                    } else {
                        double frac = x - i0;
                        v = src[i0] * (1.0 - frac) + src[i0 + 1] * frac;
                    }
                    v *= genderScale;
                }
                // ② tension：逐 bin 亮度增益（线性频率轴 0..1）
                if (tensionScale != 0.0) v *= 1.0 + tensionScale * (b * invDenom);
                // ③ voicing：谐波/噪声比缩放（等效 sp 增益）
                v *= gv;
                _rows[off + b] = (float)(v > 0 ? v : 0.0);
            }
            var dst = _out[i];
            dst.F0 = f.F0;
            dst.FrameIndex = f.FrameIndex;
            dst.Ap = apOut;
            dst.Sp = new ReadOnlyMemory<float>(_rows, (int)off, spSize);
            frames[i] = dst;                     // 替换数组元素（**不改上游帧对象**）
            ShapedFrames++;
        }
        ShapeCalls++;
    }
}
