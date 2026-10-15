namespace OuLive.Synth;

/// <summary>
/// 合成核的**基元常量**（K3 §12 裁K3 · P1(b) 分层）。
///
/// 这是把原先由 <c>OuLive.Render</c> 提供的两个常量**下沉**到 <c>OuLive.Synth</c> 的结果：
///   · <see cref="VoicedF0Floor"/> = 40.0 Hz，与 <c>OuLive.Render.NoteSpec.VoicedF0Floor</c> **同值**
///     （后者保留，防其它调用点破；本项目的核只用这里的常量 ⇒ 两个程序集无依赖方向）。
/// 值本身一字未改：<c>NoteSpec.VoicedF0Floor</c> 原值就是 40.0（K0/K1/K1c/K2 全部基线口径）。
/// </summary>
public static class SynthConstants {
    /// <summary>低于此 f0 视为清音帧（与 OpenUTAU 的 ResamplerVoicedF0 / <c>NoteSpec.VoicedF0Floor</c> 一致）。</summary>
    public const double VoicedF0Floor = 40.0;
}
