using OuLive.Render;
using OuLive.Synth;

namespace OuLive.Engine;

/// <summary>
/// **合成核开关状态**（K3 §12 裁K3 / 任务书 §3.1 失效安全第一条）。
///
/// 读入时机（硬要求）：<c>OULIVE_SYNTHK</c> / <c>OULIVE_MOD_DEPTH</c> 在 `Options.Parse`
/// **之前**于 <c>Program.Main</c> 拦截（见 <see cref="FromEnvironment"/>）；
/// **K4 阶段 B**：未设/留空 = **new（默认）**；`OULIVE_SYNTHK=classic` = 回退键（classic 原路径零变化）。
///
/// 数字口径（P4）：
///   · `OULIVE_MOD_DEPTH` 默认 **4**（K1 裁6 的默认档）；**0 = off**（完全不挂调制器）；
///   · R2/R5 逐位桥两侧都必须**显式**给 `--mod-depth 4`（不依赖各自默认值）；
///   · 调制器 seed = 0x4B31、jitter 3 音分、level-delta 0.5 dB —— 与 SynthSpike CLI 默认同值。
/// </summary>
public sealed class SynthKernelState {
    /// <summary>是否启用 new 态（`OULIVE_SYNTHK=new`）。</summary>
    public bool Enabled;
    /// <summary>调制深度（默认 4；0 = off 不挂）。</summary>
    public double ModDepth = 4.0;
    /// <summary>核 RNG 基种子（与 SynthSpike `Program.DefaultSeed` 同值 ⇒ 逐位桥前提）。</summary>
    public ulong Seed = 20261015UL;
    /// <summary>调制器 RNG 基种子（与 SynthSpike `--mod-seed` 默认 0x4B31 同值）。</summary>
    public int ModSeed = 0x4B31;
    /// <summary>幅度口径：sqrt（与 SynthSpike 默认一致）。</summary>
    public bool AmpSqrt = true;
    /// <summary>谱标定常数（R3b 之后恒 1.0）。</summary>
    public double SpScale = 1.0;
    /// <summary>窗口驱动的推帧块长。</summary>
    public int PushBlock = 64;

    public const string RecipeLog = "[engine] 合成核=新（谐波+活气4+连音）| classic 可用 OULIVE_SYNTHK=classic";

    /// <summary>
    /// 在 `Options.Parse` **之前**读环境变量。返回 null 表示未启用（classic，零路径差异）。
    /// <paramref name="log"/> = 需打印的醒目配方日志（未启用时为 null）。
    /// </summary>
    public static SynthKernelState? FromEnvironment(out string? log) {
        log = null;
        string? raw = Environment.GetEnvironmentVariable("OULIVE_SYNTHK");
        string val = (raw ?? "").Trim().ToLowerInvariant();
        // K4 阶段 B：缺省态 = new（未设/留空均走 new）；`classic` 为回退键（原路径零变化）。
        if (val == "classic") {
            log = "[engine] 合成核=classic（显式）";
            return null;
        }
        // 未知值 = 排版错误防御：不拒绝启动，按**默认 new** 继续并打醒目"未知值已忽略"警告（K4/D79）。
        if (val.Length > 0 && val != "new") {
            log = $"[engine] **OULIVE_SYNTHK=\"{raw}\" 不认识** ⇒ 未知值已忽略，按默认 new（可用取值：classic / new）\n";
        }
        var st = new SynthKernelState { Enabled = true };
        string? depthRaw = Environment.GetEnvironmentVariable("OULIVE_MOD_DEPTH");
        if (depthRaw != null && double.TryParse(depthRaw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double d) && d >= 0) {
            st.ModDepth = d;
        }
        log = (log ?? "") + RecipeLog + $" | OULIVE_MOD_DEPTH={st.ModDepth:F2}" +
              (st.ModDepth <= 0 ? "（**调制器不挂**）" : "") +
              $" | seed=0x{st.Seed:X} mod-seed=0x{st.ModSeed:X}";
        return st;
    }

    /// <summary>按音符建流式渲染器（P3：classic 用适配器包 <c>StreamingNoteRenderer</c>；new 用直通类）。</summary>
    public INoteStream CreateStream(NoteRenderer renderer) {
        if (!Enabled) return new ClassicNoteStream(renderer, EngineHost.CrossfadeFrames);
        SustainModulator? mod = null;
        if (ModDepth > 0) {
            mod = new SustainModulator(ModConfig.Preset().WithCli(ModDepth, 3.0, 0.5), ModSeed) {
                SustainStartFrame = renderer.SustainStartOutFrame,
            };
            mod.EnsureCapacity(renderer.Frames + 4);
        }
        var cfg = renderer.Config;
        var kernel = new HarmonicKernel(cfg.SampleRate, cfg.HopSize, cfg.SpSize, Seed, renderer.Frames + 4,
            SpScale, AmpSqrt) { Gain = renderer.Spec.Gain };
        renderer.AttachSynthKernel(kernel, mod, PushBlock);
        return new NewNoteStream(renderer);
    }

    /// <summary>把"已渲染未提交暂存"接上（P2 暂存优先）。classic 下为空操作。</summary>
    public void AttachStaging(NoteRenderer renderer, IWindowStaging staging) {
        if (Enabled) renderer.SetSynthStaging(staging);
    }
}
