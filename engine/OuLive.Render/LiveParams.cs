namespace OuLive.Render;

/// <summary>
/// **实时音色参数**（M3）：由 CC / 参数事件写入，由渲染线程逐帧读取。
///
/// 线程模型：控制/事件线程写、渲染线程读。四个字段都是 <see cref="double"/>，
/// 在 x64 上对齐的 64 位读写是原子的 ⇒ 不需要锁（读到"上一拍"的值无害：参数本来就是连续的）。
///
/// 取值域 0..1；默认值 = worldline 的中性值（gender/tension/breathiness = 0.5、voicing = 1.0）。
/// </summary>
public sealed class LiveParams {
    public double Gender { get; set; } = 0.5;
    public double Tension { get; set; } = 0.5;
    public double Breathiness { get; set; } = 0.5;
    public double Voicing { get; set; } = 1.0;

    /// <summary>
    /// **V96：DAW 的弯音（cents，100 = 一个半音）** —— 长音"活气"的正路 ✓✓。
    ///
    /// 为什么必须有：循环延音无论怎么优化，**音色都是恒定的** ✗ ——
    /// 用户对循环的评价正是*"听起来像效果稍微好一点的 freeze"* ✓。
    /// 让长音活起来的标准做法不是让循环摇摆 ✗，而是**音高随时间变化**（VOCALOID/UTAU 的 PIT 与颤音 ✓）。
    /// 而此前**插件把 MIDI 弯音（0xE0）直接丢掉** ✗✓，引擎的 `PitchBendCents` 也从没被填过
    /// ⇒ FL 里的弯音/颤音自动化**完全没生效** ✓。
    ///
    /// 与其余四个参数同一条路：**渲染时逐帧读** ✓ ⇒ 长音进行中变化立即生效（延迟 = 渲染前瞻 ✓）。
    /// </summary>
    public double BendCents { get; set; }

    /// <summary>**V98**：歌词选择旋钮（0 = 不指定 ⇒ 顺序消耗 ✓；>0 ⇒ 选到第 `floor(…)` 项 ✓）。</summary>
    public double Lyric01 { get; set; }

    /// <summary>按目标参数名写入（`tension` / `breathiness` / `voicing` / `gender`）；未知目标返回 false。</summary>
    public bool Set(string target, double value01) {
        double v = Math.Clamp(value01, 0.0, 1.0);
        switch (target) {
            case "tension": Tension = v; return true;
            case "breathiness": Breathiness = v; return true;
            case "voicing": Voicing = v; return true;
            case "gender": Gender = v; return true;
            case "lyric": Lyric01 = v; return true;   // **V98**：歌词选择旋钮 ✓（0 = 不指定 ✓）
            default: return false;
        }
    }
}
