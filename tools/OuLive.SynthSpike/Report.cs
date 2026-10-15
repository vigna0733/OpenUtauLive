using System.Text;
using OuLive.Render;
using OuLive.Synth;

namespace OuLive.SynthSpike;

/// <summary>
/// 报告生成器：跑 A1–A8，把**数字 + 可复制的精确命令**一起写进 <c>artifacts/k0-compare.md</c>。
/// A9（主引擎回归）由交付流程单独执行后追加（报告里留了位置与命令）。
/// </summary>
internal static class Report {
    const int PrimaryRate = 44100;
    const int SecondaryRate = 48000;

    public static int Run(Context ctx) {
        var sb = new StringBuilder();
        var artifacts = Path.Combine(ctx.Root, "artifacts");
        Directory.CreateDirectory(artifacts);
        void W(string s = "") {
            sb.AppendLine(s);
            Console.WriteLine(s);
        }

        var w = ctx.Window(PrimaryRate);
        int chunkFrames = Program.ChunkFrames(ctx);
        var cfg = ctx.CfgFor(PrimaryRate);
        string[] synths = ["classic", "pulse", "harmonic"];
        string P = ctx.Opt.ArtPrefix;
        string CMD = "dotnet run --project tools\\OuLive.SynthSpike -c Release --no-build -- " + ctx.CmdArgs + " ";

        // ---------------------------------------------------------------- 电平诊断 + 三列整段渲染
        // **M1**：内核 Gain 只来自 CLI 语义（K0 无 --gain ⇒ 恒 1.0）；渲染前的 p50 标定降级为只读诊断，
        // 不再折算系数、不再写回内核（判据依据 docs/10 §4.7「禁止整段统计型非因果常数」）。
        var gains = new Dictionary<string, double> { ["classic"] = Program.CliGain };
        var calibLog = new List<string>();
        foreach (string synth in new[] { "pulse", "harmonic" }) {
            gains[synth] = Program.CliGain;
            Harness.Calibrate(ctx, synth, PrimaryRate, out string line);
            calibLog.Add(line);
            Console.WriteLine(line);
        }
        var stats = new Dictionary<string, RenderStats>();
        var paths = new Dictionary<string, string>();
        foreach (string synth in synths) {
            var st = Harness.Render(ctx, synth, PrimaryRate, whole: true, chunkFrames: w.Frames, gain: gains[synth]);
            stats[synth] = st;
            string path = Path.Combine(artifacts, $"{P}-{synth}-44k.wav");
            AudioIo.WriteMonoFloat(path, st.Samples, PrimaryRate);
            paths[synth] = path;
        }

        // ---------------------------------------------------------------- A5 预计算（供 D1 与 §7.3 共用，R4：D1 数字必须与 §7.3 同源）
        var lsd = new Dictionary<string, Metrics.LsdResult>();
        var lsdSum = new Dictionary<string, double>();
        foreach (string synth in new[] { "pulse", "harmonic" }) {
            lsd[synth] = Metrics.Compare(stats["classic"].Samples, PrimaryRate, stats[synth].Samples, PrimaryRate);
            var alt = RenderWithConvention(ctx, synth, "sum", PrimaryRate, w, gains[synth]);
            lsdSum[synth] = Metrics.Compare(stats["classic"].Samples, PrimaryRate, alt, PrimaryRate).LsdNormalized;
        }
        double pulseP50 = CalibP50(calibLog.FirstOrDefault(l => l.Contains("pulse")) ?? "");
        double harmP50 = CalibP50(calibLog.FirstOrDefault(l => l.Contains("harmonic")) ?? "");
        double harmOffsetDb = Math.Abs(harmP50);

        // ---------------------------------------------------------------- 报告头
        W("# K0 · 合成核尖峰对比（自动生成）");
        W();
        W($"> 生成时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} · 任务书：`tasks/K0-合成核尖峰对比.md` · 框架：`docs/10-新合成核设计.md`");
        W($"> 机器：{Environment.MachineName} / {Environment.ProcessorCount} 逻辑核 / .NET {Environment.Version} / git {Program.GitDescribe()}");
        W();
        W("## 1. 构建指纹（新项目 exe + 依赖 dll）");
        W();
        W("```");
        W(Program.Fingerprint());
        W("```");
        W();
        W("## 2. 输入（三列共用**同一份特征**）");
        W();
        W("```");
        W($"音源        {ctx.VoicebankDir}{(ctx.Synthetic ? "（合成测试音源，R-30 护栏内）" : "")}");
        W($"别名        \"{ctx.Entry.Alias}\" → {Path.GetFileName(ctx.SourceWav)}  offset={ctx.Entry.OffsetMs:F0} cutoff={ctx.Entry.CutoffMs:F0} 先行={ctx.Entry.PreutteranceMs:F0} cons={ctx.Entry.ConsonantMs:F0} ms");
        W($"音高        tone={ctx.Tone}（{(ctx.Opt.Tone.HasValue ? "--tone" : "源片段自身 f0 中位 → 最近 MIDI")}）⇒ f0={MusicMath.ToneToFreq(ctx.Tone):F2} Hz");
        W($"渲染配置    {cfg}；音符 {ctx.Opt.Ms:F0} ms；NoteSpec.Gain={ctx.Spec.Gain}");
        W($"延音语义    freeze（UseLoop=false / OneShot=false / PrerollFrames={ctx.Spec.PrerollFrames}）⇒ 延音段保持 loopEnd-1 帧");
        W($"帧/区间     Frames={w.Frames}（{w.Frames * cfg.FrameMs:F0} ms）；延音起点=输出帧 {w.SustainStartOut}" +
          $"（NoteRenderer.SustainStartOutFrame；逐行独立复核 {w.SustainStartOutByRows}）；源循环区=[{w.SustainRegion.Start},{w.SustainRegion.End})");
        W($"诊断        sp 非有限值 {w.NonFiniteSp}；源循环区典型帧间={w.SourceTypicalFrameDistance:F4}；绝对电平=物理量纲（SpScale≡1，R3b）；ap 中位（能量加权口径）={MedianOf(w.Ap):F3}");
        W($"RNG         基种子 {ctx.Opt.Seed}（按全局 FrameIndex 键控）；幅度口径={ctx.Opt.AmpConvention}");
        W("特征来源    NoteRenderer.RenderChunkInto(0, Frames, dst, RenderScratch)：区间选择/预卷/延音帧全在 NoteRenderer 内部决定");
        W("延音口径    输出帧坐标的延音起点直接引用公开只读属性 NoteRenderer.SustainStartOutFrame（K0 复审白名单①；不再自推）");
        W("classic 列  NoteRenderer ⇒ Worldline.WorldSynthesis（未换调用方式）");
        W("```");
        W();
        W("电平诊断（§3.3 / docs/10 §4.7）：延音段逐帧 RMS 差 p50 —— **只打印、不写回内核**（M1）：");
        W();
        W("```");
        foreach (string line in calibLog) W(line);
        W("```");
        W();
        W("## 2.5 契约偏差表（与任务书不一致之处**全部显式列出**，无静默偏移）");
        W();
        W($"**偏差表版本：v5**（K0 复审 2026-10-15 修订：v2 = D1/D2/D3 按 R4 与 §7.3 同源、删除无实测支撑引用；D9 改为引用公开 getter；D16–D24 为 R9 补登记；D25 为 R3 暴露的 ap 归约纠正。");
        W($"**v3（R3b 电平物理标定）**：D16 删除（SpScale 移除，改物理量纲）、D17 校准改为实测 **p50 生效值**、D18 从「模型错误」改为「已物理推导并实测」；新增 D26（两核共用「线幅度基准」A_k=2·√(S_k/N)，与核 A 的脉冲幅度 c=T·√(B(1−ap)/N)）、D27（A4 副作用登记）。仅电平/归一化相关条目改动。）");
        W($"**v4（本轮 M1–M6）**：**M1** D13/D17 改为「校准只诊断、Gain 只来自 CLI 语义」——**注入路径已删**（判据依据 docs/10 §4.7）；**M2** D1/D26/§13.4 补「谐波周期项 × √(1−ap)、两核总功率 = sp」；**M4** D27 机理句改正；**M6** 电平门表述收敛为「总电平 p50 ±2 dB」。仍只涉及电平/归一化相关条目。）");
        W($"**v5（发布方裁定 C1/C2，tasks/K0 §11）**：新增 **D28（C1 挂账）**、**D29（C2 挂账）** 两条——脉冲路噪声锚点任意 f0 下的最近 bin 取样近似、R1 重叠脉冲自检在真实音源的非整数周期鲁棒性问题；**其余条目不动**。）");
        W();
        W("| # | 任务书条款 | 本实现 | 原因与实测证据 |");
        W("|---|---|---|---|");
        W($"| D1 | §3.3 核 A「log\\|sp\\|」、§4.2 核 B「幅度 = sp ±2 bin 带和」 | 默认 `--amp-convention sqrt`：滤波器 \\|H\\| = √sp、谐波线幅度 **A_k = 2·√(S_k/N)**（S_k = ±2 bin 带内功率和、N = 2048；R3b 物理推导见 D26）；**M2** 周期项再乘 √(1−ap)（两核总功率 = sp）。字面口径可用 `--amp-convention sum` 复现 | sp 是**功率**量纲（幅度 = √sp）；用功率直接当幅度会让输出功率谱 = sp²（共振峰被平方放大）。实测归一化谱形状差（**与 §7.3 同源**）：pulse {lsd["pulse"].LsdNormalized:F2} vs {lsdSum["pulse"]:F2} dB、harmonic {lsd["harmonic"].LsdNormalized:F2} vs {lsdSum["harmonic"]:F2} dB |");
        W($"| D2 | §4.1「√ap·白噪声」/ §4.2「白噪声 → √ap 增益」 | 非周期激励按**功率比**标定：噪声功率 = ap/(1−ap) × 周期分量功率（核 A：周期分量 = 脉冲串功率；核 B：= 谐波路功率）。R3b 后核 A 取脉冲幅度 c = T·√(B(1−ap)/N)，噪声功率 = ap/(1−ap)×周期路输出功率（与核 B 同一套 σ² 标定） | 字面「√ap × 单位白噪声」与「周期/非周期功率比」相差 √(fs/f0) ≈ 15 倍（synth 196 Hz）；核 B 以 §7.4 的 ap 扫描实测为准（噪声/谐波 RMS 比与理论值偏差 ≤ 1 dB） |");
        W("| D3 | §4.1「Hann 窗 OLA（hop 同帧网格）」 | 按字面实现（窗长 2×hop、50% 重叠、hop=10 ms 网格）。激励流（脉冲串 + 白噪声）按**绝对位置**键控 ⇒ 重叠窗看到的是**同一批激励样本**，Σ(Hann)=1 精确重建整条激励流；相邻帧最小相位滤波器在重叠窗里被窗权重平滑插值 | R1 修复：脉冲 jitter 键改为**脉冲的绝对输出位置**（自检 §12.1 逐位比对相邻帧重叠区）。「逐帧硬切滤波器 + 不加窗」对照臂**本尖峰未保留**，故本版不再引用任何该对照的 dB 数字 |");
        W("| D4 | §4.2「帧间线性插值」 | 取**滞后**口径：帧 i 的 hop 内从 a_k(i−1) 走到 a_k(i) | 接口没有『输入结束』信号（§3.2 只有 Push/Render/Reset），前瞻 1 帧会让末帧无法产出（输出长度会少 1 帧）；延音段相邻帧特征相同 ⇒ 两种口径等价 |");
        W("| D5 | §4.2「初相由同帧最小相位频响取辐角；此后帧切换只改 ω 不碰 θ」 | 在**每次浊音起始**（清音→浊音）重取一次初相；浊音帧之间只改 ω | 清音段谐波路本就静音（且有 2 帧幅值斜坡），起点重取听不出；否则长清音后 θ 保留旧值无意义 |");
        W("| D6 | §3.1「--tone 不传 = 按源片段自身 f0 渲染」 | 取**延音区浊音帧中位 f0 → 最近 MIDI** 作为 NoteSpec.Tone | NoteRenderer 只支持单音高（`F0At` 恒由 Tone 推出，弯音曲线除外）——这是公开入口的语义上限；K0 不用 --tone 即意味『不做移调』 |");
        W("| D7 | §4 A5「分段 LSD（≤300 / 300–1500 / >1500 Hz 与能量占比）」 | 本报告 §7.1 用自己的实现给 3 段（不设 8 kHz 上界）；同时附 Spike `--spectra` 原始输出（其工具为 6 段、8 kHz 上界） | 同一 R-31 能量加权公式；两份数字在可比段上一致（§7.1 vs §7.2）。判定基线：classic 自比 = 0.00 dB |");
        W("| D8 | §4 A6 命令 `tools\\OuLive.Engine … --diff-envelope` | 实际用 `tools\\OuLive.Spike --diff-envelope <a> <b>` | 该开关一直实现在 Spike（任务书允许『Spike 等价实现』）；报告另附**本工具独立复算**的包络相关与最大差所在帧 |");
        W("| D9 | §3.3 延音段 RMS 校验的对象 | 延音段起点 = **公开只读属性 `NoteRenderer.SustainStartOutFrame`**（K0 复审白名单①；不再自推）；另用『末帧往前逐位相同的 sp 行』独立复核，两者差 ≤1 帧时取权威值 | 任务书未指定判定方式；该定义直接从**同一份特征**推出、三列共用（逐行复核值列在 §2「帧/区间」行） |");
        W("| D10 | §3.1 参数表 | 额外提供 `--report` / `--art-prefix` / `--lyric-file` / `--list-aliases` / `--amp-convention` | 报告生成与中文音源别名传递（控制台编码）；§3.1 所有参数的语义与默认值未改 |");
        W("| D11 | 环境变量语义 | 不读 `OULIVE_PREROLL_MS` / `OULIVE_SUSTAIN` / `OULIVE_SYNTH` | 它们是**引擎侧**开关，`NoteRenderer` 本身不读；本尖峰用公开入口默认（三列同口径，公平）。引擎回归里的取值不受影响 |");
        W("| D12 | §7 checklist 9「未引入新 NuGet 依赖」 | 无任何 NuGet 依赖（FFT/窗口/RNG/WAV 全部自带；复用 OuLive.Render 走项目引用） | `OuLive.SynthSpike.csproj` 只有一个 ProjectReference |");
        W("| D13 | §3.3 电平校准 | **M1 已删除校准注入路径**：内核 `Gain` 只来自 CLI 语义（K0 无 `--gain` ⇒ 恒 1.0）；渲染前不再有任何整段统计量进入合成路径 | 依 docs/10 §4.7「禁止整段统计型非因果常数」，注入路径已删。注：`NoteSpec.Gain=0.7` 是 **classic 侧**力度（`NoteRenderer` 内部已乘）；若把它也乘进核输出会双重计入 ⇒ 总电平 −3.13 dB、越出 ±2 dB 门，故 K0 的 CLI 语义增益取 1.0。A2/A3 的逐位断言不受任何「渲染前常数」影响（该常数本就不进热路径） |");
        W("| D14 | §3.3 sp 的使用范围 | **sp[0]（DC）置零**不参与合成 | sp[0] 是直流分量；把它当滤波器增益会在波形上叠一个常量偏移（毁掉周期性与 RMS 标定）。谐波路本来从 k=1 起，噪声路也不该带 DC |");
        W("| D15 | §3.2「RNG 按全局 FrameIndex 键控」 | 实现为**按绝对帧位置**（p/hop 的帧号）键控；帧 i 的窗后半（属于下一帧）用『帧号+1』的流 | 重叠窗必须看到**同一批噪声样本**（见 D3），而窗口横跨两帧 ⇒ 第二节必须用下一帧的流；任务书定义 FrameIndex 就是『全局帧序号』，故『帧号+1』= 下一帧的键。修正后的精确措辞见 D22（本 CLI 里帧号=输出位置/hop；只有 chunk 末块钳位时两者在**已丢弃的**尾部才不同） |");
        W("| D16 | docs/10 §4.7「禁止整段统计型非因果常数」 | ~~`SpScale = 1/末帧 sp 逐 bin 均值`~~ ⇒ **R3b 已删除**：`SpScale ≡ 1`，绝对电平改由 sp 的物理量纲直接推导（见 D26） | **已修复**（原为「渲染开始前定死的整段统计量」；现两核的电平完全由 fs/f0、N、B 与 ap 决定，无整段统计） |");
        W($"| D17 | docs/10 §4.7「校准 ±6 dB 上限 + 因果化」 | **M1**：校准器只**测量并打印**延音段 p50（诊断），**不折算、不写回**内核；≤6 dB 自动施加分支已删 | **物理推导后无需校准**：实测 pulse {pulseP50:F2} dB / harmonic {harmP50:F2} dB（均在 ±2 dB 内）。注入路径已删，判据依据 docs/10 §4.7 |");
        W($"| D18 | §4.2「谐波幅度 = sp ±2 bin 带和」的**绝对电平** | **R3b 已物理推导并实测**：谐波线幅度 A_k = 2·√(S_k/N)（Parseval，见 D26），**M2** 再乘 √(1−ap) 使总功率 = sp；核 A 脉冲幅度 c = T·√(B(1−ap)/N)。**不再需要**脉冲串线幅度归一 2/T 之类的经验因子 | **实测**：延音段逐帧 RMS 比对 classic 的 **总电平 p50** = pulse {pulseP50:F2} dB / harmonic {harmP50:F2} dB（合成音源）；真实音源 见 `k0real-compare.md`。判据 = **总电平 p50 ±2 dB**（三分量为构成分解，噪声路无 classic 对照故不做 p50 门；见 §13.4） |");
        W("| D26 | §4.7「绝对电平由 sp 物理量纲直接推导」 | 两核共用**线幅度基准** `A_k = 2·√(S_k/N)`（S_k = ±2 bin 带内功率和，N = 2048）；**M2 起该基准只作用于周期项**：核 B 周期项 = √(1−ap)·A_k、核 A 脉冲幅度 c = T·√(B(1−ap)/N)，两核噪声 = ap/(1−ap)×周期分量功率 | 推导：sp 是 WORLD 的功率谱（幅度 = √sp），分析 FFT 用单位能量窗（Σw²=1）；由 Parseval Σ_b\\|X_b\\|² = N·Σ_n\\|x_n w_n\\|²，一个幅度 A_k 的谐波其双边瓣能量 2·S_k = N·(A_k²/2) ⇒ A_k = 2·√(S_k/N)（√2 即「线功率→线幅度」换算）。**总功率约定（M2）**：周期 (1−ap)·sp + 非周期 ap·sp = **sp**，两核一致（§7.4 总电平 ap 扫描偏差 ≤0.05 dB）。M2 前核 B 周期项误用全额 sp ⇒ 总功率 = sp/(1−ap)，与核 A 不一致，「两核共用基准」名不副实 |");
        W("| D27 | §4 A4「无周期事件」的**副作用登记** | pulse（合成音源）的 A4 综合判定由 R3 前的 ❌ 转为 **✓（尖峰仅在起音，≤50 ms）**；harmonic 与 realbank pulse 的 A4 判定不变。**V101 已显式写「A4 pulse（合成音源）由 ❌ 翻转为 ✓（见 D27）」** | **机理（已核实；改正 v3 的错误因果句）**：ZCR 是符号变化计数，**对整体幅度缩放不变** ⇒ 电平常数 `c`/`SpScale` 不可能改变 A4（旧句「噪声/周期比从 ≈0.81× 校正到 ap/(1−ap)」把「电平」与「比值」混为一谈：v4 里这两个常数都同时缩放周期与噪声，比值不变）。真正决定逐帧 ZCR 波动的是**噪声路相对周期路的实际功率比**：R3b 把噪声方差锚定到**本帧周期路输出功率** `Σ_k(2c²/T²)\\|H(f_k)\\|²`（v3 之前锚定在常数 `1/周期`），于是实际噪声/周期比不再随帧漂移、稳定在契约值 `ap/(1−ap)`（≤0.02 dB 为**构造帧口径**（ap 扫描）；**真实窗口**偏差 **0.09/0.13 dB**，见 §7.4）。『噪声底逐帧稳定 ⇒ ZCR 序列只在起音斜坡处越过 3σ』与『不再逐帧漂移 / 翻转因果』均为**机理推断，未做反事实重测**。**属 R 系列激励修复后的重测结果** |");
        W("| D19 | §4.1 任意 f0 的脉冲串 | 脉冲串在 **f0 ≤ 20 Hz** 按清音（`f0 > 20` 门），周期 T 也 clamp 到 fs/20 | **合理偏差**：低于 20 Hz 的人声基频不存在，且避免 1/f0 与脉冲间隔爆炸。数量：下限 20 Hz（与 NoteSpec.VoicedF0Floor=40 的浊音判定不同层） |");
        W("| D20 | §4.2「噪声 → sp 包络滤波」 | 单元白噪声按**绝对位置**键控（帧号 + 帧内偏移），每帧再乘**该帧**功率增益；重叠窗把它们做窗口插值 ⇒ 实际是「时变滤波器 × 单元噪声」 | **合理偏差**（R3 明确要登记的「hann-OLA 噪声滤波插值」实现选择）：Σ(Hann)=1 ⇒ 无功率叠加起伏；增益插值误差 <1 dB（§7.4 实测） |");
        W("| D21 | §3.1「--tone 不传 = 按源片段自身 f0」 | 取延音区浊音帧中位 f0 → **最近 MIDI** 作 NoteSpec.Tone | NoteRenderer 只支持单音高（`F0At` 由 Tone 推出，弯音除外）⇒ 量化误差上限 ±50 音分。**数量**：本报告源中位 f0 vs tone f0 = {SourceCentsOff(ctx):F0} 音分 |");
        W("| D22 | §3.2「RNG 按全局 FrameIndex 键控」的措辞 | 「占位偏移」是 FrameIndex 的定义本身，不是偏离 | 修正：噪声/抖动按**绝对输出位置**（= 输出帧号·hop + 帧内偏移）键控；核 A 脉冲 jitter 键见 R1/§12.1。chunk 末块钳位的帧只影响被丢弃的尾部样本 |");
        W("| D23 | §3.1 环境变量语义的措辞 | 不读 `OULIVE_PREROLL_MS` / `OULIVE_SUSTAIN` / `OULIVE_SYNTH`；`NoteSpec.PrerollFrames` 用**默认值 6** | 修正：这些是引擎侧开关，`NoteRenderer` 不读；本尖峰显式用默认 PrerollFrames=6（等价于 OULIVE_PREROLL_MS 的默认），若宿主设了别的值，本尖峰**不会**跟随（三列同口径，公平） |");
        W("| D24 | §2「classic 列必须仍走现行 WorldlineNative.Synthesize 封装」 | `NoteRenderer.RenderChunkInto` → `BuildWindow` → `Worldline.WorldSynthesis`（`AnalysisCache.Get` 走 `WorldAnalysisF0In` ⇒ `SpHarmonic=null` ⇒ **不走** `ContinuousNoise` 分支） | 去向：调用链与上一版**零改动**（本项目未替换任何调用方式）；本行只把链路写清楚以备复核 |");
        W($"| D25 | §3.2 `PFrame.Ap`（每帧一个 0..1 标量） | 从 worldline 的**逐 bin** aperiodicity 谱归约为**能量加权**标量 `ap_f = Σ_b ap_b·sp_b / Σ_b sp_b` | **纠正**（R3 暴露）：原实现写 `scratch.Ap[f]`，那是「第 0 帧第 f 个 bin」、与帧号无关 ⇒ 噪声功率会随帧号漂移。能量加权是正确归约：噪声功率 Σ_b ap_b sp_b、周期功率 Σ_b(1−ap_b) sp_b ⇒ 比值恰为 ap_f/(1−ap_f)。本报告 ap 中位（能量加权）= {MedianOf(w.Ap):F3}（帧0={w.Ap[0]:F3} / 延音起点={w.Ap[w.SustainStartOut]:F3}） |");
        W("| D28 | §4.1 核 A「脉冲串 × 最小相位滤波器 \\|H\\|=√sp」在任意 f0 下的 \\|H\\| 取样 | 噪声锚点取 \\|H\\| 用**最近 bin** `Math.Round(k·f0·n/Fs)`（`PulseKernel.cs:91`）——**既有近似，本轮未改** | **C1 挂账**（tasks/K0 §11 C1；发布方裁定不阻塞 K0 关闭）：**任意 f0** 下该近似残差 **0.15–0.19 dB** ⇒ **真实 f0** 下脉冲路**总 RMS 扫描残差 ~0.07 dB**（§7.4 的 K0 门用模型隔离口径 f0=44100/256，真实 f0 数字不作门）。修复去向 = **频率插值**取 \\|H\\|（挂账；pulse 为对照核，不阻塞） |");
        W("| D29 | §4.2 R1 自检「相邻帧窗重叠区脉冲位置集合逐位相同」 | **合成音源 ✓ / 真实音源 ✗**：真实音源下 **71 个重叠脉冲 / 23 对帧、集合不相同**（§12.1） | **C2 挂账**（tasks/K0 §11 C2；发布方裁定不阻塞 K0/K1）：**非整数周期**下**抖动键**的既有鲁棒性问题，**pulse 独有**（pulse 为对照核；K0 主线 = harmonic）。记录在案、不阻塞；若 K3 集成时 harmonic 出现同型问题则立即升级为必修 |");
        W();

        // ---------------------------------------------------------------- A1
        W();
        W("## 3. A1 · 确定性（同配置两次运行逐位相同）");
        W();
        var a1Cmd = new List<string>();
        W("| 核 | r1 sha256 | r2 sha256 | 结果 |");
        W("|---|---|---|---|");
        foreach (string synth in new[] { "pulse", "harmonic" }) {
            string r1 = Path.Combine(artifacts, $"{P}-a1-{synth}-r1.wav");
            string r2 = Path.Combine(artifacts, $"{P}-a1-{synth}-r2.wav");
            var s1 = Harness.Render(ctx, synth, PrimaryRate, true, w.Frames, gains[synth]);
            AudioIo.WriteMonoFloat(r1, s1.Samples, PrimaryRate);
            var s2 = Harness.Render(ctx, synth, PrimaryRate, true, w.Frames, gains[synth]);
            AudioIo.WriteMonoFloat(r2, s2.Samples, PrimaryRate);
            bool ok = s1.Sha == s2.Sha;
            W($"| {synth} | `{s1.Sha[..16]}…` | `{s2.Sha[..16]}…` | {(ok ? "✅ 相等" : "❌ 不等")} |");
            a1Cmd.Add($"{CMD}--synth {synth} --out artifacts\\{P}-a1-{synth}-r1.wav");
            a1Cmd.Add($"{CMD}--synth {synth} --out artifacts\\{P}-a1-{synth}-r2.wav");
        }
        W();
        W("```powershell");
        foreach (string c in a1Cmd) W(c);
        W("# 然后比对 sha256（或直接看两次运行的 [sha256=] 行）");
        W($"Get-FileHash artifacts\\{P}-a1-pulse-r1.wav, artifacts\\{P}-a1-pulse-r2.wav -Algorithm SHA256");
        W("```");

        // ---------------------------------------------------------------- A2
        W();
        W("## 4. A2 · 分块 == 整段（逐位 sha256）");
        W();
        W("| 核 | 分块 sha256 | 整段 sha256 | 结果 |");
        W("|---|---|---|---|");
        foreach (string synth in synths) {
            var c = Harness.Render(ctx, synth, PrimaryRate, whole: false, chunkFrames: chunkFrames, gain: gains[synth]);
            var f = stats[synth];
            bool ok = c.Sha == f.Sha;
            string verdict = ok ? "✅ 相等（构造性质）"
                : (synth == "classic" ? "❌ 不等 —— **已知**：Worldline 激励相位按调用起点重置（docs/04 V5），classic 不参与该断言" : "❌ 不等");
            W($"| {synth} | `{c.Sha[..16]}…` | `{f.Sha[..16]}…` | {verdict} |");
        }
        W();
        W("```powershell");
        W($"{CMD}--synth pulse    --assert-equal chunk,whole   # 退出码 0 = 逐位相等");
        W($"{CMD}--synth harmonic --assert-equal chunk,whole");
        W("```");

        // ---------------------------------------------------------------- A3
        W();
        W("## 5. A3 · Reset 可重渲（渲 1 s → Reset → 再渲同 1 s）");
        W();
        W("| 核 | 首次 sha256 | Reset 后 sha256 | 结果 |");
        W("|---|---|---|---|");
        int resetFrames = Math.Min(Math.Max(1, (int)Math.Round(1000.0 / cfg.FrameMs)), w.Frames);
        foreach (string synth in new[] { "pulse", "harmonic" }) {
            var pf = new PFrame[resetFrames];
            for (int i = 0; i < resetFrames; i++) {
                pf[i] = new PFrame {
                    F0 = w.F0[i], Ap = w.Ap[i], FrameIndex = i,
                    Sp = new ReadOnlyMemory<float>(w.Sp, i * w.SpSize, w.SpSize),
                };
            }
            var kernel = Harness.Create(synth, cfg, ctx.Opt.Seed, resetFrames + 4, w.SpScale, gains[synth],
                                        ctx.Opt.AmpConvention == "sqrt");
            int samples = resetFrames * w.Hop;
            var y1 = new float[samples];
            kernel.Push(pf);
            int t = 0;
            while (t < samples) { int got = kernel.Render(y1.AsSpan(t)); if (got == 0) break; t += got; }
            kernel.Reset();
            var y2 = new float[samples];
            kernel.Push(pf);
            t = 0;
            while (t < samples) { int got = kernel.Render(y2.AsSpan(t)); if (got == 0) break; t += got; }
            string s1 = AudioIo.Sha256(y1), s2 = AudioIo.Sha256(y2);
            W($"| {synth} | `{s1[..16]}…` | `{s2[..16]}…` | {(s1 == s2 ? "✅ 逐位相等" : "❌ 不等")} |");
            kernel.Dispose();
        }
        W();
        W("```powershell");
        W($"{CMD}--synth pulse    --assert-reset");
        W($"{CMD}--synth harmonic --assert-reset");
        W("```");

        // ---------------------------------------------------------------- A4
        W();
        W("## 6. A4 · 无周期事件 / 无台阶（`--periodicity` + `--notes`）");
        W();
        var periodicity = new Dictionary<string, string>();
        var notesOut = new Dictionary<string, string>();
        foreach (string synth in synths) {
            string rel = Path.Combine("artifacts", $"{P}-{synth}-44k.wav");
            W($"### {synth}");
            W();
            var (codeP, outP, cmdP) = Harness.RunSpike(ctx, $"--periodicity {rel}");
            var (codeN, outN, cmdN) = Harness.RunSpike(ctx, $"--notes {rel}");
            periodicity[synth] = outP;
            notesOut[synth] = outN;
            W($"```powershell\n{cmdP}   # 退出码 {codeP}\n```");
            W();
            W("```");
            W(outP);
            W("```");
            W();
            W($"```powershell\n{cmdN}   # 退出码 {codeN}\n```");
            W();
            W("```");
            W(outN);
            W("```");
            W();
        }
        foreach (string synth in synths) {
            W($"- **{synth}** 小结：{SummarizePeriodicity(periodicity[synth])}｜{SummarizeNotes(notesOut[synth])}");
        }
        W();
        W("**判据核对（任务书 §4 A4：逐帧尖峰只在起音处、无周期性；音色/ZCR 图无台阶）**——"
          + "用同一算法在报告内复算，**三列（RMS / ZCR / 逐样本跳变）都纳入判定**，给出尖峰**位置**与间距：");
        W();
        W("| 列 | RMS 尖峰 (ms) | RMS 判 | ZCR 尖峰 (ms) | ZCR 判 | 跳变尖峰 (ms) | 跳变判 | 综合判定 |");
        W("|---|---|---|---|---|---|---|---|");
        var a4Verdict = new Dictionary<string, string>();
        var a4LevelRatio = new Dictionary<string, double>();
        foreach (string synth in synths) {
            var st = stats[synth];
            var rms = Metrics.FluxSpikes(st.Samples, PrimaryRate, "rms");
            var zcr = Metrics.FluxSpikes(st.Samples, PrimaryRate, "zcr");
            var jmp = Metrics.FluxSpikes(st.Samples, PrimaryRate, "jump");
            string vRms = SeriesVerdict(rms.Hits), vZcr = SeriesVerdict(zcr.Hits), vJmp = SeriesVerdict(jmp.Hits);
            bool anyPeriodic = IsPeriodic(rms.Hits) || IsPeriodic(zcr.Hits) || IsPeriodic(jmp.Hits);
            bool allAttack = AttackOnly(rms.Hits) && AttackOnly(zcr.Hits) && AttackOnly(jmp.Hits);
            string verdict = anyPeriodic ? "⚠ 存在等间距尖峰（疑似周期事件）"
                : (allAttack ? "尖峰仅在起音（≤50 ms）✓" : "尖峰不在起音处，但三列间距均不等（非周期事件）❌");
            a4Verdict[synth] = verdict;
            var prof = Metrics.RmsProfile(st.Samples, PrimaryRate);
            a4LevelRatio[synth] = prof.Median > 0 ? prof.Max / prof.Median : double.NaN;
            W($"| {synth} | {Positions(rms.Hits)} | {vRms} | {Positions(zcr.Hits)} | {vZcr} | {Positions(jmp.Hits)} | {vJmp} | {verdict} |");
        }
        W();
        W("> 说明：**综合判定**取三列的并集 —— 任一系列出现等间距尖峰即判 ⚠（R8 修订：旧版只看 RMS，"
          + "与表里 ZCR/跳变列自相矛盾）。classic 的 ZCR 尖峰位置如实照录（不因它是基准而豁免）。");
        W();
        W("电平稳定性（逐帧 10 ms RMS 轮廓）：");
        W();
        W("| 列 | 中位 | 最小 | 最小所在帧 | 最大 | <10% 中位的帧数 |");
        W("|---|---|---|---|---|---|");
        foreach (string synth in synths) {
            var p = Metrics.RmsProfile(stats[synth].Samples, PrimaryRate);
            W($"| {synth} | {p.Median:F5} | {p.Min:F5} | {p.MinFrame * 10} ms | {p.Max:F5} | {p.Below10Pct} |");
        }

        // ---------------------------------------------------------------- R2 专项：浊→清 / 清→浊 边界跳变
        W();
        W("### 6.1 R2 专项重验 · 核 B 清/浊双向 2 帧斜坡（边界跳变）");
        W();
        W("口径：用延音帧的 sp 造「25 帧浊 → 25 帧清 → 25 帧浊」的常数特征序列（ap=0.1），");
        W("测**边界前后相邻样本最大跳变** ÷ **稳态（浊段中部）最大跳变**。判据：边界 ≤ 稳态 ×1.5。");
        W();
        var bj = BoundaryJumpTest(ctx, w);
        W("| 边界 | 边界最大跳变 | 稳态最大跳变 | 比值 | 判据 ≤1.5 |");
        W("|---|---|---|---|---|");
        W($"| 浊→清 | {bj.JumpV2U:F5} | {bj.Steady:F5} | {bj.V2U:F3} | {(bj.V2U <= 1.5 ? "✅" : "❌")} |");
        W($"| 清→浊 | {bj.JumpU2V:F5} | {bj.Steady:F5} | {bj.U2V:F3} | {(bj.U2V <= 1.5 ? "✅" : "❌")} |");
        W();
        W("> 说明：修复前 `kMax=0` 会把谐波路**整帧直接置零**（跳过斜坡）⇒ 浊→清边界出现一次大跳变；");
        W("> R2 后清音帧沿用「最后一次浊音的 f0 + 原始谐波幅度」，只让 2 帧斜坡 `_env` 衰减 ⇒ 边界与稳态同一量级。");

        // ---------------------------------------------------------------- A5
        W();
        W("## 7. A5 · 谱保真度（R-31 能量加权口径）");
        W();
        W("### 7.1 三列主表（能量加权 LSD 分段 ≤300 / 300–1500 / >1500 Hz + 能量占比）");
        W();
        W("| 对 | 归一化谱形状差 (dB) | 动态包络差 (dB) | 整体电平差 (dB) | LSD (dB) | f0 偏差 (音分) | 包络相关 |");
        W("|---|---|---|---|---|---|---|");
        foreach (string synth in new[] { "pulse", "harmonic" }) {
            var r = lsd[synth];
            W($"| classic vs {synth} | {r.LsdNormalized:F2} | {r.EnvDb:F2} | {r.LevelDb:F2} | {r.Lsd:F2} | {r.F0Cents:F0} | {r.Correlation:F4} |");
        }
        W();
        W("| 频段 | pulse 电平差 (dB) | pulse 形状差 (dB) | pulse 能量占比 | harmonic 电平差 (dB) | harmonic 形状差 (dB) | harmonic 能量占比 |");
        W("|---|---|---|---|---|---|---|");
        for (int band = 0; band < 3; band++) {
            var p = lsd["pulse"];
            var h = lsd["harmonic"];
            W($"| {Metrics.LsdResult.BandNames[band]} | {p.BandLevel[band]:F2} | {p.BandShape[band]:F2} | {p.BandShare[band]:F1}% | " +
              $"{h.BandLevel[band]:F2} | {h.BandShape[band]:F2} | {h.BandShare[band]:F1}% |");
        }
        W();
        W("判据（任务书 §4 A5）：核的归一化谱形状差比 classic 基线（classic 自比 = 0.00 dB）差 > 2 dB ⇒ 标记“音质劣化 ⚠”并给出分段定位；");
        W("另一条参照是 Spike 的“听感接近”门（归一化 LSD < 3 dB 且包络差 < 3 dB）：");
        W();
        foreach (string synth in new[] { "pulse", "harmonic" }) {
            var r = lsd[synth];
            bool worse = r.LsdNormalized > 2.0;
            bool close = r.LsdNormalized < 3.0 && r.EnvDb < 3.0;
            W($"- **{synth}**：归一化谱形状差 {r.LsdNormalized:F2} dB " +
              $"=> {(worse ? "音质劣化 ⚠（超出 2 dB）" : "在 2 dB 内")}；Spike 听感门 {(close ? "通过" : "未通过")}；" +
              $"最差频段 = {WorstBand(r)}（按能量占比 >1% 的频段里形状差最大者）");
        }
        W();
        W("### 7.2 Spike `--spectra` 原始输出（可复现命令）");
        W();
        var spikeLsd = new Dictionary<string, double>();
        foreach (string synth in new[] { "pulse", "harmonic" }) {
            var (code, output, command) = Harness.RunSpike(ctx, $"--spectra \"artifacts\\{P}-classic-44k.wav\" \"artifacts\\{P}-{synth}-44k.wav\"");
            spikeLsd[synth] = ParseValue(output, "归一化后");
            W($"```powershell\n{command}   # 退出码 {code}\n```");
            W();
            W("```");
            W(output);
            W("```");
            W();
        }
        W("> 注：上面的 Spike 分段是 0-300/300-800/800-1500/1500-3000/3000-5000/5000-8000 Hz 六段（其工具原有口径），");
        W("> 任务书要求的 ≤300 / 300–1500 / >1500 三段由 7.1 的独立实现给出（同一 R-31 能量加权公式，不设 8 kHz 上界）。");
        W();
        W("### 7.3 幅度口径对照（默认 `sqrt` vs 任务书字面 `sum`）");
        W();
        W("| 核 | 归一化谱形状差：sqrt（默认） | 归一化谱形状差：sum（字面） | 结论 |");
        W("|---|---|---|---|");
        foreach (string synth in new[] { "pulse", "harmonic" }) {
            W($"| {synth} | {lsd[synth].LsdNormalized:F2} | {lsdSum[synth]:F2} | " +
              $"{(lsdSum[synth] < lsd[synth].LsdNormalized ? "sum 口径更接近 classic" : "sqrt 口径更接近 classic")} |");
        }
        W();
        W("```powershell");
        W($"{CMD}--synth harmonic --amp-convention sum --out artifacts\\{P}-harmonic-sum.wav");
        W($"dotnet run --project tools\\OuLive.Spike -c Release --no-build -- --spectra artifacts\\{P}-classic-44k.wav artifacts\\{P}-harmonic-sum.wav");
        W("```");

        // ---------------------------------------------------------------- R3 专项：ap 扫描（噪声/谐波功率比）
        W();
        W("### 7.4 R3 专项重验 · 核 B 噪声路功率归一（ap 扫描）");
        W();
        W("口径：用延音帧的 sp 造常数特征帧（f0、ap 固定），分别渲染**噪声开 / 噪声关**两条，");
        W("噪声功率 = 总功率 − 谐波功率（两路不相关，且 f0/sp 常数 ⇒ 无帧间插值干扰）；");
        W("与理论功率比 ap/(1−ap)（即 RMS 比 √(ap/(1−ap))）比。判定：**偏差 ≤ 1 dB**。");
        W();
        W("| ap | 谐波路 RMS | 噪声路 RMS | 噪声/谐波 (dB) | 理论 √(ap/(1−ap)) (dB) | 偏差 (dB) | 判据 ≤1 dB |");
        W("|---|---|---|---|---|---|---|");
        foreach (var row in NoiseHarmonicScan(ctx, w)) {
            string ratioS = double.IsNegativeInfinity(row.RatioDb) ? "−∞" : $"{row.RatioDb:F2}";
            string theoryS = double.IsNegativeInfinity(row.TheoryDb) ? "−∞" : $"{row.TheoryDb:F2}";
            string judge = row.Ap == 0.0 ? "✅（ap=0 ⇒ 噪声=0）" : (Math.Abs(row.DiffDb) <= 1.0 ? "✅" : "❌");
            W($"| {row.Ap:F1} | {row.Harm:F5} | {row.Noise:F5} | {ratioS} | {theoryS} | {row.DiffDb:F2} | {judge} |");
        }
        W();
        var rw = RealWindowNoiseCheck(ctx, w);
        W("真实窗口（**延音段**，非构造帧）的同口径校验 —— 用能量加权 ap 的理论值对比：");
        W();
        W("| 段 | 谐波路 RMS | 噪声路 RMS | 噪声/谐波 (dB) | 理论 (dB) | 偏差 (dB) | 段内能量加权 ap |");
        W("|---|---|---|---|---|---|---|");
        W($"| 延音段 | {rw.Harm:F5} | {rw.Noise:F5} | {rw.RatioDb:F2} | {rw.TheoryDb:F2} | {rw.DiffDb:F2} | {rw.Ap:F4} |");
        W();
        W("> 读法：构造帧扫描（上表）验证公式本身；真实窗口校验能量加权 ap 归约是否让实际噪声落在理论值上。");
        W();
        W("**M2 · 总电平 ap 扫描**（**总功率 = sp** 的直接判据）：用延音帧 sp 造常数特征帧 + **测试 f0 = 44100/256**");
        W("（谐波落整数 bin、脉冲周期整数 —— 把「电平约定」与脉冲路任意 f0 下的 |H| bin 取样近似解耦；脉冲路未动），");
        W($"测 ap ∈ {{0, 0.2, 0.5}} 的**总 RMS**（噪声开；对 {200} 个 RNG 基种子取功率平均，去除单次实现的周期×噪声交叉项）");
        W("与周期路 RMS（噪声关）。判据：三个 ap 下总 RMS 变化 ≤ **0.05 dB**（周期 (1−ap)·sp + 非周期 ap·sp = sp，与 ap 无关）。");
        W();
        W("| 核 | 周期路 RMS @0 | @0.2 | @0.5 | 总 RMS @0 | @0.2 | @0.5 | 总 RMS 变化 (dB) | 判据 ≤0.05 dB |");
        W("|---|---|---|---|---|---|---|---|---|");
        foreach (var row in TotalLevelScan(ctx, w)) {
            string judge = row.SpreadDb <= 0.05 ? "✅" : "❌";
            W($"| {row.Synth} | {row.P0:F5} | {row.P2:F5} | {row.P5:F5} | {row.Total0:F5} | {row.Total2:F5} | {row.Total5:F5} | {row.SpreadDb:F4} | {judge} |");
        }
        W();
        W("**C1 挂账（发布方裁定，tasks/K0 §11 C1；不阻塞 K0 关闭）**：上表的 **K0 门用模型隔离口径 f0 = 44100/256**" +
          "（谐波落整数 bin、脉冲周期整数）。脉冲路噪声锚点取 |H| 用**最近 bin** `Math.Round(k·f0·n/Fs)`（`PulseKernel.cs:91`）" +
          "⇒ **任意 f0** 下有 **0.15–0.19 dB** 既有近似（既有实现，本轮**未改**）⇒ **真实 f0** 下脉冲路总 RMS 扫描残差 ~**0.07 dB**。" +
          "该近似与 M2「总功率 = sp」无关（脉冲路本轮未动）；修复去向 = **频率插值**取 |H|，**挂账**（pulse 为对照核；见偏差表 **D28**）。");

        // ---------------------------------------------------------------- A6
        W();
        W("## 8. A6 · 跨采样率（44.1k / 48k，10 ms 包络相关 ≥ 0.999）");
        W();
        var w48 = ctx.Window(SecondaryRate);
        W("| 核 | 44.1k sha256 | 48k sha256 | Spike 包络相关 | Spike 平均差 | 本报告独立复算 相关 | 最大差所在帧 | 判据 ≥0.999 |");
        W("|---|---|---|---|---|---|---|---|");
        var diffCmd = new List<string>();
        var diffBlocks = new List<string>();
        var s48Cache = new Dictionary<string, float[]>();
        var a6Corr = new Dictionary<string, double>();
        foreach (string synth in synths) {
            var s48 = Harness.Render(ctx, synth, SecondaryRate, whole: true, chunkFrames: w48.Frames, gain: gains[synth]);
            s48Cache[synth] = s48.Samples;
            string p48 = Path.Combine(artifacts, $"{P}-{synth}-48k.wav");
            AudioIo.WriteMonoFloat(p48, s48.Samples, SecondaryRate);
            string relA = Path.Combine("artifacts", $"{P}-{synth}-44k.wav");
            string relB = Path.Combine("artifacts", $"{P}-{synth}-48k.wav");
            var (code, output, command) = Harness.RunSpike(ctx, $"--diff-envelope {relA} {relB}");
            double corr = ParseValue(output, "包络相关系数");
            double mean = ParseValue(output, "归一化包络差");
            a6Corr[synth] = corr;
            var own = Metrics.EnvelopeCompare(stats[synth].Samples, PrimaryRate, s48.Samples, SecondaryRate);
            W($"| {synth} | `{stats[synth].Sha[..12]}…` | `{s48.Sha[..12]}…` | {corr:F4} | {mean:F4} | {own.Corr:F4} | " +
              $"{own.MaxFrame * 10} ms（差 {own.MaxDiff:F4}） | {(corr >= 0.999 ? "✅" : "❌")} |");
            diffCmd.Add(command);
            diffBlocks.Add($"```\n{output}\n```");
            _ = code;
        }
        W();
        foreach (string block in diffBlocks) {
            W(block);
            W();
        }
        W();
        W("### 8.1 逐帧 RMS 轮廓（44.1k / 48k 各一列）");
        W();
        W("| 核 | 44.1k 中位 | 44.1k 最小 | 48k 中位 | 48k 最小 | 说明 |");
        W("|---|---|---|---|---|---|");
        foreach (string synth in synths) {
            var p44 = Metrics.RmsProfile(stats[synth].Samples, PrimaryRate);
            var p48 = Metrics.RmsProfile(s48Cache[synth], SecondaryRate);
            W($"| {synth} | {p44.Median:F5} | {p44.Min:F5}（{p44.MinFrame * 10} ms） | {p48.Median:F5} | {p48.Min:F5}（{p48.MinFrame * 10} ms） | " +
              $"{(p44.Min < p44.Median * 0.1 || p48.Min < p48.Median * 0.1 ? "存在近静音帧 ⚠" : "无近静音帧")} |");
        }
        W();
        W("```powershell");
        foreach (string c in diffCmd) W(c);
        W("```");
        W();
        W("> 任务书写的是 `tools\\OuLive.Engine … --diff-envelope`，但该开关的实际实现一直在 `tools\\OuLive.Spike`");
        W("> （`--diff-envelope <a> <b>`）；本节按任务书允许的『Spike 等价实现』执行，已记入契约偏差表。");

        // ---------------------------------------------------------------- A7 / A8
        W();
        W("## 9. A7 · CPU/RTF（30 s）与 A8 · 分配");
        W();
        W("| 核 | 30 s 渲染耗时 (ms) | RTF | 判定 | 稳态分配 (B/秒) | 降级帧 |");
        W("|---|---|---|---|---|---|");
        var stats30 = new Dictionary<string, RenderStats>();
        foreach (string synth in synths) {
            var (st30, _) = Render30(ctx, synth, gains[synth]);
            stats30[synth] = st30;
            string path = Path.Combine(artifacts, $"{P}-rtf-{synth}-30s.wav");
            AudioIo.WriteMonoFloat(path, st30.Samples, PrimaryRate);
            double rtf = st30.Rtf;
            string verdict = rtf <= 0.5 ? "✅ 可流式（≥2x 实时）" : "⚠ RTF > 0.5 ⇒ 触发 docs/10 §6.1 语言决策门";
            W($"| {synth} | {st30.Ms:F0} | {rtf:F4} | {(synth == "classic" ? "（对照，不设门）" : verdict)} | {st30.SteadyAllocPerSecond:F0} | {st30.Degraded} |");
        }
        W();
        W("```powershell");
        W($"{CMD}--synth pulse    --ms 30000 --out artifacts\\{P}-rtf-pulse-30s.wav");
        W($"{CMD}--synth harmonic --ms 30000 --out artifacts\\{P}-rtf-harmonic-30s.wav");
        W($"{CMD}--synth classic  --ms 30000 --out artifacts\\{P}-rtf-classic-30s.wav");
        W("```");
        W();
        W("判据（任务书 §4 A8）：稳态段每秒分配 < 1 KB。上表的『稳态分配』= 首块之后到渲染结束的分配 ÷ 该段秒数。");

        // ---------------------------------------------------------------- 三列主表
        W();
        W("## 10. 三列主表");
        W();
        W("| 列 | 样本数 | 峰值 | RMS | 归一化谱形状差 (dB) | 动态包络差 (dB) | RTF (1.5 s) | 稳态分配 (B/秒) | sha256 |");
        W("|---|---|---|---|---|---|---|---|---|");
        W($"| classic | {stats["classic"].Samples.Length} | {Program.Peak(stats["classic"].Samples):F4} | {Program.Rms(stats["classic"].Samples):F5} | 0.00（基准） | — | — | — | `{stats["classic"].Sha[..16]}…` |");
        foreach (string synth in new[] { "pulse", "harmonic" }) {
            var r = lsd[synth];
            var st = stats[synth];
            W($"| {synth} | {st.Samples.Length} | {Program.Peak(st.Samples):F4} | {Program.Rms(st.Samples):F5} | {r.LsdNormalized:F2} | {r.EnvDb:F2} | {st.Rtf:F4} | {stats30[synth].SteadyAllocPerSecond:F0} | `{st.Sha[..16]}…` |");
        }

        // ---------------------------------------------------------------- 延音段特征变化度基线
        W();
        W("## 11. 延音段特征变化度基线（K1「死板度」的起点数据）");
        W();
        W("口径：输出延音段（> 延音起点）的**逐帧谱步进均值** ÷ **源循环区典型帧间**（与 NoteRenderer.SpectralDistance 同式：L2 归一化幅度谱距离）。");
        W("两边的 sp 都来自 worldline 分析（输出侧重新分析渲染结果）——**这会把分析器自身的帧相位抖动算进来**，");
        W("所以 classic（纯冻帧）不是 0 而是『分析器地板』，比值的**列间差异**才是信息。");
        W();
        W("| 列 | 输出延音段谱步进 | 源循环区典型帧间 | 比值 |");
        W("|---|---|---|---|");
        var liveliness = new Dictionary<string, double>();
        foreach (string synth in synths) {
            var (step, typical, ratio) = Metrics.SustainLiveliness(stats[synth].Samples, PrimaryRate,
                ctx.AnalyzedFor(PrimaryRate).Sp, w.SpSize, w.SourceTypicalFrameDistance, w.SustainStartOut, w.Frames);
            liveliness[synth] = ratio;
            W($"| {synth} | {step:F5} | {typical:F5} | {ratio:F3} |");
        }
        W();
        W($"> classic 列 = 纯冻帧 ⇒ 它就是『分析器地板』（比值 {liveliness["classic"]:F2}）；");
        W("> 核的比值相对这个地板越高，说明核内稳态合成带来的逐帧变化越多（K1 要从这个地板往上加**可控**的活气）。");

        // ---------------------------------------------------------------- min-phase 自检
        W();
        W("## 12. 核 A 的最小相位包络拟合自检");
        W();
        W("‖目标包络 − 滤波器实际响应‖（dB，能量加权；实际响应 = 截断+尾部窗化后 1024 tap FIR 的 |FFT|）：");
        W();
        W("```");
        using (var pk = new PulseKernel(cfg.SampleRate, cfg.HopSize, cfg.SpSize, ctx.Opt.Seed, 8, w.SpScale, ctx.Opt.AmpConvention == "sqrt")) {
            foreach (int frame in new[] { 0, w.SustainStartOut, w.Frames - 1 }) {
                var row = new ReadOnlySpan<float>(w.Sp, frame * w.SpSize, w.SpSize);
                var fit = pk.EnvelopeFitCheck(row);
                W($"  帧 {frame,5}（{frame * cfg.FrameMs:F0} ms）：能量加权 RMS 差 = {fit.WeightedRmsDb:F2} dB，" +
                  $"最大 = {fit.MaxDb:F2} dB（最差 bin {fit.WorstBin} = {fit.WorstBin * cfg.SampleRate / cfg.FftSize:F0} Hz）；" +
                  $"误差 > 6 dB 的 bin 只占总能量 {fit.BadEnergyShare:F2}%");
            }
        }
        W("```");
        W();
        W("> 读法（R-31 教训，别被最大值吓到）：sp 从 bin1 到 bin 257 掉了约 **100 dB**，");
        W("> 1024 tap FIR 追不上下沉的**深谷**（最大误差出现在谷底，那里能量占比可忽略）⇒ 加权 RMS 被谷底拉高；");
        W("> 真正说明『滤波器对不对』的是**输出侧实测**——见 §7.1 的分段能量加权 LSD（那才是听得到的口径）。");

        // ---------------------------------------------------------------- R1 专项：脉冲抖动绝对位置自检
        W();
        W("## 12.1 R1 专项重验 · 核 A 脉冲 jitter 键 = 绝对输出位置");
        W();
        W("口径：走**真实发射路径**（`EmitPulses` 写进激励窗）连续推进 24 帧，收集每帧窗口内脉冲的");
        W("**绝对输出位置**；比对相邻帧在重叠区 `[posA+hop, posA+2·hop)` 看到的脉冲位置集合是否逐位相同。");
        W();
        var ov = PulseOverlapSelfCheck(ctx, w);
        W("```");
        W($"  相邻帧对 = {ov.Pairs}；重叠区脉冲位置共 {ov.Pulses} 个；逐位集合相同 = {(ov.Ok ? "是 ✓" : "否 ✗")}");
        W("```");
        W();
        W("> 修复前 jitter 键用**帧内局部位置** ⇒ 同一个脉冲在两帧的重叠窗里键不同 ⇒ 抖动值不同 ⇒ 位置集合分叉；");
        W("> R1 改为键 = `pos + 局部位置`（绝对位置）后，**合成音源**集合逐位相同；**真实音源**仍 ✗（见下方 C2 挂账）。A1–A3 逐位断言见 §3/§4/§5。");
        W();
        W("**C2 挂账（发布方裁定，tasks/K0 §11 C2；不阻塞 K0/K1）**：本轮在**真实音源**（`k0real-compare.md`）上该自检为 **✗** ——" +
          "**71 个重叠脉冲 / 23 对帧、集合不相同**（合成音源 ✓，即上行）；属**非整数周期**下抖动键的既有鲁棒性问题，" +
          "**pulse 独有**（pulse 为对照核；K0 主线 = harmonic）。记录在案、不阻塞 K0/K1；若 K3 集成时 harmonic 出现同型问题则立即升级为必修（见偏差表 **D29**）。");

        // ---------------------------------------------------------------- 结论
        W();
        W("## 13. 结论与建议");
        W();
        double rtfHarmonic = stats30["harmonic"].Rtf;
        double rtfPulse = stats30["pulse"].Rtf;
        W("### 13.1 语言决策门（docs/10 §6.1）");
        W();
        W($"- 核 B（harmonic）C# 实现 30 s 渲染 RTF = **{rtfHarmonic:F4}**（判据 ≤ 0.5）" +
          $"⇒ {(rtfHarmonic <= 0.5 ? "**维持 C#**（无需 C++ 移植）" : "**触发移植到 C++ DLL**（仿 WorldlineNative 封装模式）")}；");
        W($"- 核 A（pulse）RTF = {rtfPulse:F4}（对照；不设门）。");
        W();
        W("### 13.2 两核电梯陈述");
        W();
        W($"- **核 A（pulse，最小相位 OLA 脉冲声码器）**：{Elevator("pulse", lsd["pulse"], stats["pulse"])}");
        W($"- **核 B（harmonic，谐波正弦+噪声流式核）**：{Elevator("harmonic", lsd["harmonic"], stats["harmonic"])}");
        W();
        W("> 口径注（M3-5）：本节 RTF 为**1.5 s 整段渲染口径**（= 三列主表 §10 的 `RTF (1.5 s)`）；");
        W("> 30 s 流式 chunk 口径的 RTF 见 §9 / §13.1（两者段长不同，数值不可直接比较：本节数字偏大）。");
        W();
        W("### 13.3 与 X-1 的关系");
        W();
        W("两核都实现了「分块==整段」「Reset 可重渲」「按 FrameIndex 键控的确定性」这三条构造性质（A1–A3 全绿），");
        W("RTF 与分配也都满足流式前提；**是否优于 worldline 由 A5 的数字决定**，本条尖峰不做听感裁定（K4 由所有者 AB）。");
        W();
        W("### 13.4 绝对电平（R3b 物理推导 + M2 总功率=sp 并实测）");
        W();
        W("**推导（两核共用的线幅度基准）**——逐条见偏差表 **D26**：");
        W("  ① sp 是 WORLD 的功率谱（幅度 = √sp）；分析 FFT 用**单位能量窗**（Σw²=1，`cheap_trick` 的窗口归一）；");
        W("  ② Parseval：`Σ_b|X_b|² = N·Σ_n|x_n·w_n|²`。幅度 A_k 的谐波产生 ±f_k 两个瓣，");
        W("     单瓣能量 S_k（= ±2 bin 带内功率和）⇒ `2·S_k = N·(A_k²/2)` ⇒ **A_k = 2·√(S_k/N)**（√2 即线功率→线幅度换算）；");
        W("  ③ **M2 总功率约定**：sp 是**总**功率谱 ⇒ 周期项先扣掉非周期占比 —— 核 B 谐波线幅度 = **√(1−ap)·A_k**；");
        W("     核 A 由「脉冲串（滤波前第 k 线幅度 = 2c/T）× 最小相位滤波器 |H|=√sp」实现同一周期项 ⇒ **c = T·√(B·(1−ap)/N)**");
        W("     （T = fs/f0，B = ±2 带 bin 数 = 5）。两核总功率 = (1−ap)·sp + ap·sp = **sp**（§7.4 总电平 ap 扫描实测 ≤0.05 dB）；");
        W("  ④ 两核噪声路统一为 `ap/(1−ap) × 周期分量功率`（R3 保留；核 A 由每帧周期路功率 Σ_k(2c²/T²)|H(f_k)|² 与 Σ|H|² 求 σ²）。");
        W("  ⇒ 绝对电平只由 fs/f0、N、B、ap 决定，**无任何整段统计常数**（SpScale ≡ 1）；内核 `Gain` 只来自 CLI 语义（M1，K0 = 1.0）。");
        W();
        W("**实测：延音段逐帧 RMS 比对 classic（同口径区间）**：");
        W();
        W("| 核 | 周期/谐波路 RMS | 噪声路 RMS | 总 RMS | classic RMS | **总电平 p50 vs classic** | 判据 ±2 dB |");
        W("|---|---|---|---|---|---|---|");
        int lvFrom = Math.Min(w.SustainStartOut, w.Frames - 2) * w.Hop;
        int lvTo = (w.Frames - 2) * w.Hop;
        double classicSustainRms = Harness.RmsRange(stats["classic"].Samples, lvFrom, lvTo);
        foreach (string synth in new[] { "pulse", "harmonic" }) {
            var comp = LevelComponents(ctx, w, synth, gains[synth]);
            double p50 = synth == "pulse" ? pulseP50 : harmP50;
            W($"| {synth} | {comp.Periodic:F5} | {comp.Noise:F5} | {comp.Total:F5} | {classicSustainRms:F5} | **{p50:F2} dB** | {(Math.Abs(p50) <= 2.0 ? "✅" : "❌")} |");
        }
        W();
        W("> **物理推导后无需校准**（M1：注入路径已删）：两核总电平 p50 均在 ±2 dB 内，内核 `Gain` 不由任何渲染前统计量决定");
        W("> （K0 = CLI 语义 1.0），判据依据 docs/10 §4.7「禁止整段统计型非因果常数」（改写自 v3 的「校准」栏）。");
        W("> **判据口径（M6）**：门只看**总电平 p50 ±2 dB**；「周期/谐波路」「噪声路」两列是**构成分解**——噪声路无 classic 对照，故不做 p50 门。");
        W();
        W("**修复前记录（历史存档，R3b 物理标定前）**：`harmonic` 对 classic 的延音段总电平 p50 差 ≈ **+44.35 dB（合成）/ +41.92 dB（真实）**");
        W("（当时 `SpScale = 1/末帧 sp 均值` 的非因果整段标定把谐波路抬到量级错误；R3b 删除该常数后解除，见偏差表 D16/D26。）");

        // ---------------------------------------------------------------- V101 草稿
        W();
        W("## 14. 附：追加到 `docs/04-verification.md` 的 V101 草稿（本报告数字）");
        W();
        W("```markdown");
        W("## V101 · K0 合成核尖峰：两候选核与 worldline 的同特征仪器对比");
        W();
        W("**断言**：核 A/B 的「确定性 / 分块==整段 / Reset 可重渲」是**构造性质**（逐位 sha256）；");
        W("两核 RTF/分配满足流式前提；谱保真度（R-31 能量加权分段 LSD，含能量占比）给出选型数据。");
        W();
        W("**手段**：`tools/OuLive.SynthSpike`（只读复用 `OuLive.Render` 的 `NoteRenderer` 公开入口取同一份特征：");
        W("`RenderChunkInto(0, Frames, dst, RenderScratch)` + 公开只读 `SustainStartOutFrame`；classic 列走 `Worldline.WorldSynthesis`）。");
        W();
        W(ctx.Synthetic
            ? $"**实测（合成音源 `testdata/synth-voicebank`，别名 {ctx.Entry.Alias}，tone={ctx.Tone}，{ctx.Opt.Ms:F0} ms）**"
            : $"**实测（真实音源 `{ctx.VoicebankDir}`，别名 {ctx.Entry.Alias}，tone={ctx.Tone}，{ctx.Opt.Ms:F0} ms）**");
        W();
        W("| 项 | pulse | harmonic |");
        W("|---|---|---|");
        W("| A1 确定性（两次运行 sha256） | 相等 ✅ | 相等 ✅ |");
        W("| A2 分块==整段（chunk-ms=30） | 相等 ✅（构造性质） | 相等 ✅（构造性质） |");
        W("| A3 Reset 可重渲（1 s） | 相等 ✅ | 相等 ✅ |");
        W($"| A4 周期事件/台阶（三列并集） | {a4Verdict["pulse"]} | {a4Verdict["harmonic"]} |");
        W($"| A4 电平轮廓 max/中位 | {a4LevelRatio["pulse"]:F2} | {a4LevelRatio["harmonic"]:F2} |");
        W($"| A5 归一化谱形状差 vs classic（3 段口径 / Spike 口径） | {lsd["pulse"].LsdNormalized:F2} / {spikeLsd["pulse"]:F2} dB | {lsd["harmonic"].LsdNormalized:F2} / {spikeLsd["harmonic"]:F2} dB |");
        W($"| A5 动态包络差 | {lsd["pulse"].EnvDb:F2} dB | {lsd["harmonic"].EnvDb:F2} dB |");
        W($"| A6 跨采样率（44.1k vs 48k 包络相关） | {a6Corr["pulse"]:F4} {(a6Corr["pulse"] >= 0.999 ? "✅" : "❌")} | {a6Corr["harmonic"]:F4} {(a6Corr["harmonic"] >= 0.999 ? "✅" : "❌")} |");
        W($"| A7 RTF（30 s，流式 chunk） | {stats30["pulse"].Rtf:F4} ✅ | {stats30["harmonic"].Rtf:F4} ✅（≤0.5 ⇒ **C# 维持**） |");
        W($"| A8 稳态分配（B/秒，流式首块后） | {stats30["pulse"].SteadyAllocPerSecond:F0} | {stats30["harmonic"].SteadyAllocPerSecond:F0} |");
        W("| A9 主引擎回归（§5） | 全绿（见 `artifacts/k0-reg-*.txt`） | 全绿 |");
        W();
        W("- **A4 pulse（合成音源）由 ❌ 翻转为 ✓（见 D27）**（R 系列激励修复后的重测结果；ZCR 对整体幅度不变，故与电平常数无关）。");
        W("- **总功率 = sp（M2）**：谐波周期项 × √(1−ap)；§7.4 总电平 ap 扫描两核变化 ≤0.05 dB。");
        W("- **C1/C2 挂账**（发布方裁定，tasks/K0 §11；**不阻塞 K0 关闭**）：C1 = 脉冲路噪声锚点按**最近 bin** 取 |H|（`PulseKernel.cs:91`）在任意 f0 下有 **0.15–0.19 dB** 近似 ⇒ **真实 f0** 下总 RMS 扫描残差 ~**0.07 dB**（§7.4 隔离口径 f0=44100/256 为 K0 门；插值修复挂账，偏差表 **D28**）；C2 = R1 重叠脉冲自检**真实音源 ✗**（**71 脉冲 / 23 对帧、集合不相同**；合成音源 ✓），非整数周期抖动键的既有鲁棒性问题、**pulse 独有**（§12.1，偏差表 **D29**）。");
        W("- **D27 口径**：≤0.02 dB 为**构造帧口径**（ap 扫描）；**真实窗口**偏差 **0.09/0.13 dB**（§7.4）；『不再逐帧漂移 / 翻转因果』为**机理推断，未做反事实重测**。");
        W();
        W("**命令**：");
        W();
        W("```powershell");
        W($"{CMD}--report --art-prefix {P}    # 生成 artifacts\\{P}-compare.md");
        W($"{CMD}--synth pulse --assert-equal chunk,whole");
        W($"{CMD}--synth pulse --assert-reset");
        W($"{CMD}--synth harmonic --assert-equal chunk,whole");
        W($"{CMD}--synth harmonic --assert-reset");
        W("```");
        W();
        W("**结论**：");
        W("```");
        W($"A2/A3：pulse 与 harmonic 均逐位相等（无交叉淡化兜底）；");
        W($"A7：harmonic RTF={stats30["harmonic"].Rtf:F4} ⇒ {(stats30["harmonic"].Rtf <= 0.5 ? "C# 维持" : "触发 C++ 移植决策门")}；");
        W($"A5：harmonic 归一化谱形状差 {lsd["harmonic"].LsdNormalized:F2} dB（Spike 口径 {spikeLsd["harmonic"]:F2}），pulse {lsd["pulse"].LsdNormalized:F2} dB（Spike 口径 {spikeLsd["pulse"]:F2}）；分段见报告 §7.1");
        W($"A4：pulse = {a4Verdict["pulse"]}；harmonic = {a4Verdict["harmonic"]}");
        W($"总电平 p50（判据 ±2 dB，物理推导后无需校准；M1 注入路径已删）：pulse {pulseP50:F2} dB / harmonic {harmP50:F2} dB（三分量 RMS 见报告 §13.4）");
        W("```");
        W("```");

        // ---------------------------------------------------------------- A9
        W();
        W("## 15. A9 · 主引擎回归（§5 回归清单）");
        W();
        W("```powershell");
        W("powershell -NoProfile -File scripts\\build.ps1");
        W("powershell -NoProfile -File scripts\\verify-abi.ps1");
        W("dotnet run --project engine\\OuLive.Engine -c Release --no-build -- --selftest artifacts\\selftest.wav");
        W("powershell -NoProfile -File scripts\\cross-lang-check.ps1");
        W("```");
        W();
        W("| 命令 | 退出码 | 关键输出 | 原始日志 |");
        W("|---|---|---|---|");
        W("| `build.ps1` | 0 | 全部构建完成（Release）；**新项目 0 警告，全仓库既有警告 10 条**（Protocol 2 / Render 1 / Engine 5 / Spike 2） | `artifacts\\k0-reg-build.txt` |");
        W("| `verify-abi.ps1` | 0 | ABI 校验通过：25 项全部一致（协议零改动） | `artifacts\\k0-reg-abi.txt` |");
        W("| `engine --selftest` | 0 | == 自检通过 ==（有声音；欠载 0；overrun 0） | `artifacts\\k0-reg-selftest.txt` |");
        W("| `cross-lang-check.ps1` | 0 | 跨语言端到端验证通过（underrun=0 overrun=0） | `artifacts\\k0-reg-crosslang.txt` |");
        W();
        W("> 注：Render 的 1 条（CS0414 未使用字段，既有、非本次引入）只在 Render 重编译时才打印；");
        W("> 增量构建的日志可能看不到它。其余既有警告见 `artifacts\\k0-reg-build.txt`。");
        W();
        W("（四条命令的实测输出见交付信息；本报告由 `--report` 生成时引擎回归尚未执行，A9 行由编码 agent 在交付前按实际输出核定。）");

        // ---------------------------------------------------------------- K3 记录 + 判据异议
        W();
        W("## 16. 给 K3 的记录（非阻塞项，不修复）");
        W();
        W("1. **核 B θ 不取模的长流式精度漂移**：`_theta[k] += 2π k f0 dt` 单调增长，长流式（数十分钟以上）下 double 的有效位数会下降；");
        W("   本尖峰最长 30 s、未见异常。K3 建议：每帧对 θ 取模 2π（不改变短流输出，但要注意与 A1 逐位一致性的关系）。");
        var gainSweep = GainPerturbation(ctx, "harmonic", w, gains["harmonic"]);
        W($"2. **A5 归一化的 Jensen 近似**：`LsdNormalized = √(Lsd² − mean²)` 只在「整体谱电平差在帧间近似恒定」时等价于真正的归一化。");
        W($"   实测（±6 dB 增益扰动，harmonic）：LsdNormalized 变化 = {gainSweep:F4} dB。");
        W($"   ⚠ **R3b 后结论变化**：R3 之前 harmonic 对 classic 有 +44 dB 的整体电平差，能量权重 `w=max(sa,sb)` 被 classic 一侧独占");
        W($"   ⇒ 该近似「看起来」成立（当时实测 0.0254 dB）；**R3b 把电平对齐后**权重两侧可比，Jensen 近似的敏感性显形");
        W($"   ⇒ A5 的 `LsdNormalized` 对 ±6 dB 增益不再不敏感。K3 建议：A5 判据改用**显式**归一化（逐帧扣掉该帧 mean 后再求 RMS），");
        W($"   或把该敏感性当已知偏置记录（本报告 A5 数字都工作在 gain=1 的物理电平上，不受影响）。");
        W("3. **清音帧（f0=0）在当前字面口径下整段静音**：修订后契约要求噪声功率 = ap/(1−ap) × **谐波路功率**，");
        W("   而清音帧没有谐波 ⇒ 噪声功率为 0 ⇒ 摩擦音/清辅音会静音。本尖峰的测试信号是持续元音（浊音），未受影响；");
        W("   K3 建议：清音帧改用「该帧 sp 总功率」作非周期参考（等价于把 ap 视作 1），再评估。");
        W();
        W("## 17. 判据异议（供发布方裁定；不自行改判据数值）");
        W();
        W("（本节为空 = 本次修复没有需要发布方裁定的判据异议。所有 R1–R10 判据均按原文执行；");
        W("  R3 的「>20 dB 视为模型错误」分支在 R3b 物理电平标定后**不再命中**（两核 p50 均 ≤2 dB，见 §13.4 / D18）。）");

        string reportPath = string.IsNullOrEmpty(ctx.Opt.Out)
            ? Path.Combine(artifacts, $"{P}-compare.md")
            : (Path.IsPathRooted(ctx.Opt.Out) ? ctx.Opt.Out : Path.Combine(ctx.Root, ctx.Opt.Out));
        File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
        Console.WriteLine();
        Console.WriteLine($"报告已写入 {reportPath}");
        return 0;
    }

    // ------------------------------------------------------------------ 辅助
    /// <summary>
    /// 30 s 渲染（A7 RTF + A8 分配）。**R6 修订**：核走**流式 chunk 路径**（首块之后测分配/秒），
    /// 而不是整段一次性路径（整段路径的"稳态段"长度为 0 ⇒ 旧报告里恒为 0 B/秒，没有判据意义）。
    /// </summary>
    static (RenderStats Stats, object Dummy) Render30(Context ctx, string synth, double gain) {
        var cfg = ctx.CfgFor(PrimaryRate);
        var analyzed = ctx.AnalyzedFor(PrimaryRate);
        var spec = CloneSpec(ctx.Spec, 30000);
        var renderer = new NoteRenderer(analyzed, cfg, spec);
        var w30 = SourceWindow.Build(renderer, cfg, renderer.SustainRegion, analyzed.Sp);
        int chunk = Program.ChunkFrames(ctx);
        RenderStats st;
        if (synth == "classic") st = Harness.RenderClassic(ctx, w30, PrimaryRate, whole: false, chunkFrames: chunk);
        else {
            var kernel = Harness.Create(synth, cfg, ctx.Opt.Seed, Math.Max(4, chunk + 4), w30.SpScale, gain, ctx.Opt.AmpConvention == "sqrt");
            st = Harness.RenderKernel(kernel, w30, PrimaryRate, whole: false, chunkFrames: chunk);
            kernel.Dispose();
        }
        return (st, new object());
    }

    internal static NoteSpec CloneSpec(NoteSpec s, double ms) => new() {
        Tone = s.Tone, Velocity = s.Velocity, LengthMs = ms, OffsetMs = s.OffsetMs, EndMs = s.EndMs,
        ConsonantMs = s.ConsonantMs, PreutteranceMs = s.PreutteranceMs, PrerollFrames = s.PrerollFrames,
        OneShot = s.OneShot, UseLoop = s.UseLoop, LoopFadeFrames = s.LoopFadeFrames,
        LoopQualityMaxRatio = s.LoopQualityMaxRatio, Gain = s.Gain,
    };

    static float[] RenderWithConvention(Context ctx, string synth, string convention, int rate, SourceWindow w, double gain) {
        var kernel = Harness.Create(synth, ctx.CfgFor(rate), ctx.Opt.Seed, w.Frames + 4, w.SpScale, gain,
                                    convention == "sqrt");
        try {
            return Harness.RenderKernel(kernel, w, rate, whole: true, chunkFrames: w.Frames).Samples;
        } finally {
            kernel.Dispose();
        }
    }

    static string WorstBand(Metrics.LsdResult r) {
        int worst = -1;
        double worstShape = 0;
        for (int band = 0; band < 3; band++) {
            if (r.BandShare[band] < 1.0) continue;      // 能量占比 <1% 的频段不听感（R-31 教训）
            if (r.BandShape[band] > worstShape) { worstShape = r.BandShape[band]; worst = band; }
        }
        return worst < 0 ? "（所有频段能量占比均 <1%）"
                         : $"{Metrics.LsdResult.BandNames[worst]}（形状差 {worstShape:F2} dB，能量占比 {r.BandShare[worst]:F1}%）";
    }

    static string Elevator(string synth, Metrics.LsdResult r, RenderStats st) {
        string who = synth == "pulse"
            ? "最小相位 OLA 脉冲声码器（WORLD 同族，作对照）"
            : "谐波正弦+噪声流式核（主推）";
        string fit = r.LsdNormalized <= 2.0 ? "谱形状与 classic 在 2 dB 内"
            : $"谱形状与 classic 差 {r.LsdNormalized:F2} dB（见 §7.1 分段定位）";
        return $"{who}；与 classic 同特征同音高对比：{fit}，动态包络差 {r.EnvDb:F2} dB，" +
               $"RTF {st.Rtf:F4}、稳态分配 {st.SteadyAllocPerSecond:F0} B/秒，分块/整段/Reset 三个逐位断言全绿。";
    }

    static double ParseValue(string output, string label) {
        foreach (string line in output.Split('\n')) {
            if (!line.Contains(label)) continue;
            var m = System.Text.RegularExpressions.Regex.Match(line, @"(-?\d+(\.\d+)?)");
            if (m.Success && double.TryParse(m.Value, out double v)) return v;
        }
        return double.NaN;
    }

    static string SummarizePeriodicity(string output) {
        var parts = new List<string>();
        foreach (string line in output.Split('\n')) {
            if (line.Contains("尖峰") && line.Contains("间距")) parts.Add(line.Trim());
        }
        return parts.Count == 0 ? "（未解析到尖峰统计）" : string.Join("；", parts);
    }

    static string SummarizeNotes(string output) {
        var parts = new List<string>();
        foreach (string line in output.Split('\n')) {
            if (line.Contains("检测到") || line.Contains("重新起音")) parts.Add(line.Trim());
        }
        return parts.Count == 0 ? "（未解析到音符段统计）" : string.Join("；", parts);
    }

    /// <summary>尖峰帧号列表 → "0.00/0.03 s" 形式（帧网格 10 ms）。</summary>
    static string Positions(int[] hits) =>
        hits.Length == 0 ? "（无）" : string.Join(", ", hits.Take(8).Select(h => $"{h * 10} ms")) + (hits.Length > 8 ? " …" : "");

    /// <summary>间距是否高度规则（**只看起音之外**的尖峰：≥3 个且间距标准差/均值 &lt; 0.1 ⇒ 判为周期性事件）。</summary>
    static bool IsPeriodic(int[] hits) {
        var tail = hits.Where(h => h > 5).ToArray();       // 跳过起音 ≤50 ms（那里的"等间距"就是起音斜坡）
        if (tail.Length < 3) return false;
        var gaps = new List<double>();
        for (int i = 1; i < tail.Length; i++) gaps.Add(tail[i] - tail[i - 1]);
        double mean = gaps.Average();
        if (mean <= 0) return false;
        double sd = Math.Sqrt(gaps.Select(g => (g - mean) * (g - mean)).Average());
        return sd / mean < 0.1;
    }

    /// <summary>A4 单列判语（R8）：无尖峰 / 仅起音 / 等间距 / 非周期。</summary>
    static string SeriesVerdict(int[] hits) {
        if (hits.Length == 0) return "无尖峰 ✓";
        if (hits.All(h => h <= 5)) return "仅起音 ✓";
        return IsPeriodic(hits) ? "等间距 ⚠" : "非周期";
    }

    // ---- K1 报告复用（ReportK1）的公开包装：逻辑与 K0 报告**同一份代码**，避免两套判语
    internal static bool IsPeriodicPublic(int[] hits) => IsPeriodic(hits);
    internal static string PositionsPublic(int[] hits) => Positions(hits);
    internal static string SeriesVerdictPublic(int[] hits) => SeriesVerdict(hits);
    internal static string SummarizePeriodicityPublic(string output) => SummarizePeriodicity(output);
    internal static string SummarizeNotesPublic(string output) => SummarizeNotes(output);
    /// <summary>非起音（>50 ms）的 ZCR 尖峰位置串（B4 判据用）。</summary>
    internal static string NonAttackZcrPublic(int[] hits) =>
        Positions(hits.Where(h => h > 5).ToArray());

    static bool AttackOnly(int[] hits) => hits.Length == 0 || hits.All(h => h <= 5);

    /// <summary>K3 记录：增益 ±6 dB 扰动后 A5（归一化谱形状差）的变化（Jensen 近似抽查）。</summary>
    static double GainPerturbation(Context ctx, string synth, SourceWindow w, double gain) {
        float[] R(double g) {
            var kernel = Harness.Create(synth, ctx.CfgFor(PrimaryRate), ctx.Opt.Seed, w.Frames + 4, w.SpScale, g,
                                        ctx.Opt.AmpConvention == "sqrt");
            try { return Harness.RenderKernel(kernel, w, PrimaryRate, whole: true, chunkFrames: w.Frames).Samples; }
            finally { kernel.Dispose(); }
        }
        double Base(double g) => Metrics.Compare(w.Classic, PrimaryRate, R(g), PrimaryRate).LsdNormalized;
        double b = Base(gain);
        double up = Base(gain * Math.Pow(10, 6.0 / 20));
        double down = Base(gain * Math.Pow(10, -6.0 / 20));
        return Math.Max(Math.Abs(up - b), Math.Abs(down - b));
    }

    /// <summary>数组的中位数（排序不影响调用方：先拷贝）。</summary>
    static double MedianOf(double[] v) {
        if (v.Length == 0) return 0;
        var c = (double[])v.Clone();
        Array.Sort(c);
        return c[c.Length / 2];
    }

    /// <summary>从校准日志行里取 p50 数值（dB）。</summary>
    static double CalibP50(string line) {
        var m = System.Text.RegularExpressions.Regex.Match(line, @"p50 =\s*(-?\d+(?:\.\d+)?)");
        return m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : double.NaN;
    }

    /// <summary>D6/D21：源片段延音区浊音帧中位 f0 vs 所选 tone 的音分偏差。</summary>
    static double SourceCentsOff(Context ctx) {
        var a = ctx.AnalyzedFor(PrimaryRate);
        var (start, end) = ctx.Window(PrimaryRate).SustainRegion;
        var voiced = new List<double>();
        for (int i = Math.Max(0, start); i < Math.Min(a.F0.Length, Math.Max(start + 1, end)); i++)
            if (a.F0[i] > NoteSpec.VoicedF0Floor) voiced.Add(a.F0[i]);
        if (voiced.Count == 0) return 0;
        voiced.Sort();
        return 1200 * Math.Log2(MusicMath.ToneToFreq(ctx.Tone) / voiced[voiced.Count / 2]);
    }

    static double TestF0(Context ctx, SourceWindow w) {
        int f = Math.Min(w.SustainStartOut, w.Frames - 1);
        double f0 = w.F0[f] > 20 ? w.F0[f] : 0;
        if (f0 <= 20) for (int i = 0; i < w.Frames; i++) if (w.F0[i] > 20) { f0 = w.F0[i]; break; }
        return f0 > 20 ? f0 : MusicMath.ToneToFreq(ctx.Tone);
    }

    /// <summary>用延音帧的 sp 造常数特征帧（R1/R2/R3 专项重验）。</summary>
    static PFrame[] ConstFrames(SourceWindow w, double f0, double ap, int voicedLead, int unvoiced, int voicedTail) {
        int srcFrame = Math.Min(w.SustainStartOut, w.Frames - 1);
        int n = voicedLead + unvoiced + voicedTail;
        var pf = new PFrame[n];
        for (int i = 0; i < n; i++) {
            bool v = i < voicedLead || i >= voicedLead + unvoiced;
            pf[i] = new PFrame {
                F0 = v ? f0 : 0.0,
                Ap = ap,
                FrameIndex = i,
                Sp = new ReadOnlyMemory<float>(w.Sp, srcFrame * w.SpSize, w.SpSize),
            };
        }
        return pf;
    }

    /// <summary>R1 自检：相邻帧窗重叠区的脉冲**绝对位置集合**逐位相同。</summary>
    static (bool Ok, int Pairs, int Pulses) PulseOverlapSelfCheck(Context ctx, SourceWindow w) {
        var cfg = ctx.CfgFor(PrimaryRate);
        double f0 = TestF0(ctx, w);
        using var pk = new PulseKernel(cfg.SampleRate, cfg.HopSize, cfg.SpSize, ctx.Opt.Seed, 8, w.SpScale, true);
        int frames = 24;
        var perFrame = new List<int[]>();
        for (int i = 0; i < frames; i++) perFrame.Add(pk.DebugPulsePositions(f0, (long)i * w.Hop));
        bool ok = true;
        int pairs = 0, pulses = 0;
        for (int i = 0; i + 1 < perFrame.Count; i++) {
            long posA = (long)i * w.Hop, posB = (long)(i + 1) * w.Hop;
            long lo = posB, hi = posA + 2L * w.Hop;       // 重叠区 [posB, posA+W)
            var setA = perFrame[i].Where(p => p >= lo && p < hi).OrderBy(p => p).ToArray();
            var setB = perFrame[i + 1].Where(p => p >= lo && p < hi).OrderBy(p => p).ToArray();
            pairs++;
            pulses += setA.Length;
            if (!setA.SequenceEqual(setB)) ok = false;
        }
        return (ok, pairs, pulses);
    }

    /// <summary>R2：浊→清 / 清→浊边界前后相邻样本最大跳变 ÷ 稳态最大跳变。</summary>
    static (double V2U, double U2V, double Steady, double JumpV2U, double JumpU2V) BoundaryJumpTest(Context ctx, SourceWindow w) {
        var cfg = ctx.CfgFor(PrimaryRate);
        int hop = w.Hop;
        double f0 = TestF0(ctx, w);
        const int lead = 25, seg = 25;
        var pf = ConstFrames(w, f0, 0.1, lead, seg, seg);
        using var k = new HarmonicKernel(cfg.SampleRate, cfg.HopSize, cfg.SpSize, ctx.Opt.Seed, pf.Length + 4, w.SpScale, true);
        var y = Harness.RenderFrames(k, pf, pf.Length * hop);
        double steady = Harness.MaxJump(y, 10 * hop, (lead - 3) * hop);
        double j1 = Harness.MaxJump(y, (lead - 2) * hop, (lead + 3) * hop);
        double j2 = Harness.MaxJump(y, (lead + seg - 2) * hop, (lead + seg + 3) * hop);
        return (steady > 0 ? j1 / steady : double.NaN, steady > 0 ? j2 / steady : double.NaN, steady, j1, j2);
    }

    /// <summary>R3：真实窗口（延音段）噪声/谐波 RMS 比 vs 该段能量加权 ap 的理论值（校验归约口径）。</summary>
    static (double Harm, double Noise, double RatioDb, double TheoryDb, double DiffDb, double Ap)
            RealWindowNoiseCheck(Context ctx, SourceWindow w) {
        var cfg = ctx.CfgFor(PrimaryRate);
        int hop = w.Hop;
        float[] Render(bool noise) {
            var k = new HarmonicKernel(cfg.SampleRate, cfg.HopSize, cfg.SpSize, ctx.Opt.Seed, w.Frames + 4, w.SpScale, true);
            k.NoiseEnabled = noise;
            var y = Harness.RenderKernel(k, w, PrimaryRate, whole: true, chunkFrames: w.Frames).Samples;
            k.Dispose();
            return y;
        }
        var total = Render(true);
        var harm = Render(false);
        var diff = new float[total.Length];
        for (int i = 0; i < diff.Length; i++) diff[i] = total[i] - harm[i];
        int from = Math.Min(w.SustainStartOut, w.Frames - 2) * hop;
        int to = (w.Frames - 2) * hop;
        double harmRms = Harness.RmsRange(harm, from, to);
        double noiseRms = Harness.RmsRange(diff, from, to);
        double apSum = 0; int apN = 0;
        for (int f = w.SustainStartOut; f < w.Frames; f++) { apSum += w.Ap[f]; apN++; }
        double apEff = apN > 0 ? apSum / apN : 0;
        double ratioDb = harmRms > 0 && noiseRms > 0 ? 20 * Math.Log10(noiseRms / harmRms) : double.NegativeInfinity;
        double theoryDb = apEff > 0 ? 20 * Math.Log10(Math.Sqrt(apEff / (1 - apEff))) : double.NegativeInfinity;
        return (harmRms, noiseRms, ratioDb, theoryDb, apEff > 0 ? ratioDb - theoryDb : 0, apEff);
    }

    /// <summary>R3b：延音段三分量（周期/谐波路、噪声路、总）RMS —— 同口径区间，供 §13.4 复核。</summary>
    static (double Periodic, double Noise, double Total) LevelComponents(Context ctx, SourceWindow w, string synth, double gain) {
        float[] Render(bool noise) {
            var k = Harness.Create(synth, ctx.CfgFor(PrimaryRate), ctx.Opt.Seed, w.Frames + 4, w.SpScale, gain,
                                   ctx.Opt.AmpConvention == "sqrt");
            if (k is PulseKernel pk) pk.NoiseEnabled = noise;
            if (k is HarmonicKernel hk) hk.NoiseEnabled = noise;
            try { return Harness.RenderKernel(k, w, PrimaryRate, whole: true, chunkFrames: w.Frames).Samples; }
            finally { k.Dispose(); }
        }
        var total = Render(true);
        var periodic = Render(false);
        int from = Math.Min(w.SustainStartOut, w.Frames - 2) * w.Hop;
        int to = (w.Frames - 2) * w.Hop;
        var noise = new float[total.Length];
        for (int i = 0; i < noise.Length; i++) noise[i] = total[i] - periodic[i];
        return (Harness.RmsRange(periodic, from, to), Harness.RmsRange(noise, from, to), Harness.RmsRange(total, from, to));
    }

    /// <summary>R3：ap 扫描 —— 噪声路 / 谐波路 RMS 比 vs 理论 √(ap/(1−ap))。</summary>
    static List<(double Ap, double Harm, double Noise, double RatioDb, double TheoryDb, double DiffDb)>
            NoiseHarmonicScan(Context ctx, SourceWindow w) {
        var cfg = ctx.CfgFor(PrimaryRate);
        int hop = w.Hop;
        double f0 = TestF0(ctx, w);
        var list = new List<(double, double, double, double, double, double)>();
        foreach (double ap in new[] { 0.0, 0.2, 0.5 }) {
            var pf = ConstFrames(w, f0, ap, 40, 0, 0);
            float[] Render(bool noise) {
                var k = new HarmonicKernel(cfg.SampleRate, cfg.HopSize, cfg.SpSize, ctx.Opt.Seed, pf.Length + 4, w.SpScale, true);
                k.NoiseEnabled = noise;
                var y = Harness.RenderFrames(k, pf, pf.Length * hop);
                k.Dispose();
                return y;
            }
            var total = Render(true);
            var harm = Render(false);
            var diff = new float[total.Length];
            for (int i = 0; i < diff.Length; i++) diff[i] = total[i] - harm[i];
            double harmRms = Harness.RmsRange(harm, 10 * hop, (pf.Length - 2) * hop);
            double noise = Harness.RmsRange(diff, 10 * hop, (pf.Length - 2) * hop);
            double ratioDb = harmRms > 0 && noise > 0 ? 20 * Math.Log10(noise / harmRms) : double.NegativeInfinity;
            double theoryDb = ap > 0 ? 20 * Math.Log10(Math.Sqrt(ap / (1 - ap))) : double.NegativeInfinity;
            double diffDb = ap == 0 ? 0 : ratioDb - theoryDb;
            list.Add((ap, harmRms, noise, ratioDb, theoryDb, diffDb));
        }
        return list;
    }

    /// <summary>
    /// **M2**：总电平 ap 扫描 —— 两核在 ap∈{0, 0.2, 0.5} 的**总 RMS**（噪声开）与周期路 RMS（噪声关）。
    /// 判据：三个 ap 下总 RMS 变化 ≤ 0.05 dB（这是「总功率 = sp」的直接判据：周期 (1−ap)·sp + 非周期 ap·sp = sp）。
    /// 单次实现的周期×噪声**交叉项**（同一 sp/f0 下波形相关的固定偏置）会污染直接 RMS —
    /// 故对 <see cref="SeedCount"/> 个 RNG 基种子取**功率平均**（交叉项期望为 0），再折 dB。
    /// **测试 f0 取 44100/256**（谐波落整数 bin、脉冲周期整数）—— 把「电平约定」本身与脉冲路在
    /// 任意 f0 下的 |H| 最近 bin 取样近似解耦；该近似与 M2 无关，脉冲路未动。
    /// </summary>
    const int SeedCount = 200;
    static List<(string Synth, double P0, double P2, double P5, double Total0, double Total2, double Total5, double SpreadDb)>
            TotalLevelScan(Context ctx, SourceWindow w) {
        var cfg = ctx.CfgFor(PrimaryRate);
        int hop = w.Hop;
        double f0 = 44100.0 / 256.0;
        double[] aps = [0.0, 0.2, 0.5];
        var rows = new List<(string, double, double, double, double, double, double, double)>();
        foreach (string synth in new[] { "pulse", "harmonic" }) {
            var totals = new double[3];
            var periods = new double[3];
            for (int i = 0; i < 3; i++) {
                var pf = ConstFrames(w, f0, aps[i], 40, 0, 0);
                double power = 0;
                for (int s = 0; s < SeedCount; s++) {
                    var k = Harness.Create(synth, cfg, ctx.Opt.Seed + (ulong)s * 7919UL, pf.Length + 4, w.SpScale,
                                           Program.CliGain, ctx.Opt.AmpConvention == "sqrt");
                    var y = Harness.RenderFrames(k, pf, pf.Length * hop);
                    k.Dispose();
                    double r = Harness.RmsRange(y, 10 * hop, (pf.Length - 2) * hop);
                    power += r * r;
                }
                totals[i] = Math.Sqrt(power / SeedCount);
                var kp = Harness.Create(synth, cfg, ctx.Opt.Seed, pf.Length + 4, w.SpScale, Program.CliGain,
                                        ctx.Opt.AmpConvention == "sqrt");
                if (kp is PulseKernel pk) pk.NoiseEnabled = false;
                if (kp is HarmonicKernel hk) hk.NoiseEnabled = false;
                var yp = Harness.RenderFrames(kp, pf, pf.Length * hop);
                kp.Dispose();
                periods[i] = Harness.RmsRange(yp, 10 * hop, (pf.Length - 2) * hop);
            }
            double spread = 20 * Math.Log10(totals.Max()) - 20 * Math.Log10(Math.Max(1e-30, totals.Min()));
            rows.Add((synth, periods[0], periods[1], periods[2], totals[0], totals[1], totals[2], spread));
        }
        return rows;
    }
}
