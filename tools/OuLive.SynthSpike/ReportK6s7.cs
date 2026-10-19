using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using OuLive.Protocol;
using OuLive.Render;

namespace OuLive.SynthSpike;

/// <summary>
/// **K6 §31 S7 诊断仪器**：宿主块尺寸 × 音头被吃曲线（`--k6s7round`）。
///
/// 被侧对象 = **真引擎进程 + 共享内存**（<see cref="MiniHost"/>），与真机插件同形：
///   · 插件 `activate` 传给引擎 `--block &lt;max_frames&gt;` 与 `--lookahead-ms &lt;block_ms+15，下限 40&gt;`
///     （`plugin/src/plugin.cpp:1458-1474/1201/1207`）——本仪器按同式给 `OULIVE_LOOKAHEAD_MS`；
///   · note_on 的事件时间 = 宿主块时间轴上的绝对样本号（`header.time` 的加法在 plugin.cpp:1742）；
///   · 宿主按**墙钟块节拍**消费（`paced=true`），与真机 process 的调用节奏一致。
///
/// 四档块 512/1024/2048/4096，同一个真音源词（缺省 `さ/す`，S5 `k6s5real` 同款），
/// 同一个标称起点（**16384 样本 = 四档块边界的公倍数** ⇒ 事件偏移 0，夹取量 = 提交前瞻）。
///
/// 三条证据链（分别回答任务 §31）：
///   1. **落点夹取量**：`StartSample − ev.SampleTime`（引擎日志 + 本仪器记录的事件时间）⇒ 曲线；
///   2. **音头是否被“吃”**：把每档的音频与**离线全渲染参照**（`OuLive.Engine --render-range`，
///      无 EngineHost/无提交前沿）逐样本对齐：
///        · 以 `StartSample` 为原点对齐 → 最佳偏移应为 0（= 音素内部轴从 0 开始，辅音完整）；
///        · 以 `ev.SampleTime` 为原点对齐 → 最佳偏移应 = 夹取量（= 整体延迟，不是跳过）；
///      若某档以 voice 起点对齐的最佳偏移 ≈ 夹取量，则说明**音素轴被前移**（辅音起始段跳过）。
///   3. **辅音区能量**：前 60/90/120 ms 的 RMS，分别相对“标称事件时刻”和“voice 起点”两种原点
///      与离线参照比。前者 = owner 听到的“按键后前 N ms”；后者 = 波形里辅音是否还在。
///
/// 产物：`artifacts/k6s7/instrument.md` + `curve.csv` + 各档 wav + 离线参照 wav。
/// **engine/plugin/shared 源码零改动**；只改仪器（本文件 + MiniHost 的事件记录 + Program 的参数）。
/// </summary>
internal static class ReportK6s7 {
    sealed class Trial {
        public required string Word;
        public required int Block;
        public required int LookaheadMs;          // 0 = 不设环境变量（引擎基础式）
        public required string Mode;              // plugin | engine | <ms>
        public int TrialNo;                       // 第几次重复（1 基）
        public required MiniHost.Result Result;
        public int CommitAhead;                   // 引擎实际提交前瞻（样本）
        public int StartSample = -1;              // 引擎 CreateVoice 日志
        public long EventSample = -1;             // 本仪器推进事件环时写的 SampleTime
        public long CommitAtCreate = -1;
        public long PlayheadAtCreate = -1;
        public string Wav = "";
        // 内容诊断（相对离线参照）：首块内被提交线程“跳过”的连续段 [Start, Start+Length)
        public int LossStart = -1;         // 相对 StartSample 的起点（样本）
        public int LossLength;             // 丢失样本数（0 = 无丢失）
        public string LossKind = "";       // prefix-hole / mid-hole / partial / none / other
        public double Corr0;               // run[StartSample..] vs ref[0..]
        public double CorrAfter;           // run[StartSample+End..] vs ref[End..]（丢失段后继续 ⇒ ≈1）
        public double PrefixRms;           // 丢失段前的 RMS（诊断用）
    }

    public static int Run(string root, Options opt) {
        int rate = opt.Rate;
        string voicebank = Program.ResolveVoicebankDir(root, opt);
        string art = Path.Combine(root, "artifacts", "k6s7");
        string work = Path.Combine(Path.GetTempPath(), "opencode", "k6s7");
        Directory.CreateDirectory(art);
        Directory.CreateDirectory(work);

        var bank = Voicebank.Load(voicebank);
        string[] words = (opt.K6s7Words ?? "さ,す")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int[] blocks = opt.K6s7Block is int one ? [one] : [512, 1024, 2048, 4096];
        foreach (int b in blocks) {
            if (b is not (512 or 1024 or 2048 or 4096))
                throw new ArgumentException($"--k6s7-block 只支持 512/1024/2048/4096（得到 {b}）");
        }

        // 标称起点 = 16384 样本：512/1024/2048/4096 的公倍数 ⇒ 事件恰好落在块边界（偏移 0）。
        // 这样夹取量 = 提交前瞻（不被“事件在块内的偏移”稀释），曲线可逐档复算。
        const long noteAt = 16384;
        double noteAtMs = noteAt * 1000.0 / rate;
        string engine = MiniHost.EngineExe(root);

        // ---------------- 离线全渲染参照（无 EngineHost / 无提交前沿） ----------------
        var refs = new Dictionary<string, (float[] Samples, string Stderr)>(StringComparer.Ordinal);
        for (int wi = 0; wi < words.Length; wi++) {
            string wav = Path.Combine(art, $"k6s7-ref-w{wi}.wav");
            var (ok, err) = RenderOffline(root, engine, voicebank, rate, words[wi], wav);
            if (!ok) {
                Console.Error.WriteLine($"离线参照渲染失败：{words[wi]}（见 stderr）");
                return 2;
            }
            var (samples, sr) = WavReader.Read(wav);
            if (sr != rate) throw new InvalidOperationException($"离线参照采样率 {sr} ≠ {rate}");
            refs[words[wi]] = (samples, err);
        }

        // ---------------- 块扫 ----------------
        var runs = new List<Trial>();
        int repeats = Math.Clamp(opt.K6s7Repeats, 1, 9);
        string laMode = (opt.K6s7Lookahead ?? "plugin").Trim().ToLowerInvariant();
        if (laMode != "plugin" && laMode != "engine" && !int.TryParse(laMode, out _))
            throw new ArgumentException($"--k6s7-lookahead 只接受 plugin / engine / <ms>（得到 \"{opt.K6s7Lookahead}\"）");
        for (int wi = 0; wi < words.Length; wi++) {
            string word = words[wi];
            string table = Path.Combine(art, $"k6s7-table-w{wi}.txt");
            WriteTable(table, word);
            foreach (int block in blocks) {
                for (int rep = 0; rep < repeats; rep++) {
                    // 主口径 = 插件（真机）公式；engine = 引擎基础式；数字 = 显式毫秒。
                    if (laMode == "plugin") {
                        runs.Add(Go(root, voicebank, rate, work, art, engine, word, wi, table, block, noteAtMs,
                            "plugin", PluginLookaheadMs(block, rate), rep));
                    } else if (laMode == "engine") {
                        runs.Add(Go(root, voicebank, rate, work, art, engine, word, wi, table, block, noteAtMs,
                            "engine", 0, rep));
                    } else {
                        int la = int.Parse(laMode);
                        runs.Add(Go(root, voicebank, rate, work, art, engine, word, wi, table, block, noteAtMs,
                            $"la{la}", la, rep));
                    }
                }
                // 对照：插件口径下，第一词每档再跑同次数的“引擎基础式”（分离 block 项与插件 +15/下限 40）。
                if (laMode == "plugin" && wi == 0) {
                    for (int rep = 0; rep < repeats; rep++) {
                        runs.Add(Go(root, voicebank, rate, work, art, engine, word, wi, table, block, noteAtMs,
                            "engine", 0, rep));
                    }
                }
            }
        }
        // 内容诊断：找出“首块静音洞”。口径见 DetectHole 注释。
        foreach (var r in runs) {
            var (refSamples, _) = refs[r.Word];
            if (r.StartSample < 0) continue;
            var d = DetectHole(r.Result.Samples, r.StartSample, refSamples, r.Block, rate);
            r.LossStart = d.Start;
            r.LossLength = d.Length;
            r.LossKind = d.Kind;
            r.Corr0 = d.Corr0;
            r.CorrAfter = d.CorrAfter;
            r.PrefixRms = d.PrefixRms;
        }
        // 内容判据取每档**最坏（静音洞最大，其次夹取最大）**的一次：owner 听到的“最糟情况”。
        var primary = runs
            .GroupBy(r => (r.Word, r.Block, r.Mode))
            .Select(g => g.OrderByDescending(r => r.LossLength).ThenByDescending(r => r.StartSample - r.EventSample).First())
            .ToList();

        // ---------------- 报告 ----------------
        var sb = new StringBuilder();
        sb.AppendLine("# K6 §31 S7 · 宿主块 × 音头被吃曲线（`--k6s7round`）");
        sb.AppendLine();
        sb.AppendLine($"> 音源 = `{voicebank}`；采样率 {rate} Hz；词 = {string.Join(" / ", words.Select(w => $"`{w}`"))}。");
        sb.AppendLine($"> 标称起点 = **{noteAt} 样本**（{noteAtMs:F2} ms，四档块边界的公倍数 ⇒ 块内偏移 0）；" +
                      $"note 长 1600 ms；宿主按墙钟块节拍消费（`paced`）。");
        sb.AppendLine($"> 提交前瞻：插件口径 = `block_ms + 15`、下限 **40 ms**（plugin.cpp:1458-1474）；" +
                      $"引擎基础式 = `max(block + rate/125, rate/100 + 3·rate/1600)`（EngineHost.cs:286-287）。");
        sb.AppendLine("> 参照 = 同一音源/同一词的**离线全渲染**（`OuLive.Engine --render-range --format float`，" +
                      "Program.cs:312-338：`sink` 直接写 `atSample + pos`，不经过 `CreateVoice` 的提交前沿夹取）。");
        sb.AppendLine();

        // 曲线表（每词一张）
        sb.AppendLine("## 1 · 落点夹取曲线（`StartSample − ev.SampleTime`）");
        sb.AppendLine();
        sb.AppendLine("每个 (块, 口径) 重复 `--k6s7-repeats` 次（缺省 3）：**夹取量与提交线程调度之间有一块宽的竞态带**" +
                      "（事件可能在提交线程把前沿推到一个块之前被 drain）⇒ 实测应落在 `[前瞻 − block, 前瞻]`（下界钳 0）。");
        sb.AppendLine();
        foreach (string word in words) {
            sb.AppendLine($"### `{word}`");
            sb.AppendLine();
            sb.AppendLine("| 块 | 前瞻口径 | 请求前瞻 ms | 引擎 commitAhead（样本 / ms） | 次 | ev.SampleTime | CreateVoice startSample | 实测夹取 ms | 竞态带下界 (ahead−block) ms | 公式 (block+384)/44.1k ms | 欠载块 |");
            sb.AppendLine("|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
            foreach (var r in runs.Where(r => r.Word == word)) {
                double delay = r.StartSample >= 0 && r.EventSample >= 0
                    ? (r.StartSample - r.EventSample) * 1000.0 / rate : double.NaN;
                double taskFormula = (r.Block + 384) * 1000.0 / rate;
                double bandLow = Math.Max(0, r.CommitAhead - r.Block) * 1000.0 / rate;
                string req = r.Mode == "engine" ? "引擎基础式" : $"{r.LookaheadMs}（{(r.Mode == "plugin" ? "plugin" : "CLI")}）";
                sb.AppendLine($"| {r.Block} | {req} | {(r.Mode == "engine" ? "—" : r.LookaheadMs.ToString())} | " +
                              $"{r.CommitAhead} / {r.CommitAhead * 1000.0 / rate:F1} | {r.TrialNo} | {r.EventSample} | {r.StartSample} | " +
                              $"**{delay:F2}** | {bandLow:F2} | {taskFormula:F2} | {r.Result.Underruns} |");
            }
            sb.AppendLine();
        }

        sb.AppendLine("### 曲线汇总（min / 中位 / max，按 (词, 块, 口径) 聚合）");
        sb.AppendLine();
        sb.AppendLine("| 词 | 块 | 口径 | 前瞻 ms | 次 | 夹取 min / 中位 / max ms | 理论带 [ahead−block, ahead] ms |");
        sb.AppendLine("|---|---:|---|---:|---:|---|---|");
        foreach (var g in runs.GroupBy(r => (r.Word, r.Block, r.Mode)).OrderBy(g => g.Key.Word).ThenBy(g => g.Key.Block).ThenBy(g => g.Key.Mode)) {
            var ds = g.Select(r => (r.StartSample - r.EventSample) * 1000.0 / rate).OrderBy(x => x).ToArray();
            int ahead = g.First().CommitAhead;
            double lo = Math.Max(0, ahead - g.Key.Block) * 1000.0 / rate, hi = ahead * 1000.0 / rate;
            sb.AppendLine($"| `{g.Key.Word}` | {g.Key.Block} | {g.Key.Mode} | {ahead * 1000.0 / rate:F1} | {ds.Length} | " +
                          $"{ds[0]:F2} / {ds[ds.Length / 2]:F2} / {ds[^1]:F2} | [{lo:F2}, {hi:F2}] |");
        }
        sb.AppendLine();

        // 判决：音素轴 + 首块静音洞
        sb.AppendLine("## 2 · 音素内部时间轴 + 首块丢失段（音头到底怎么没的）");
        sb.AppendLine();
        sb.AppendLine("两种假设的判决口径（把每档与**离线全渲染**逐样本比）：");
        sb.AppendLine("- **轴偏移（发布方假设）**：`run[StartSample+i] ≈ ref[D+i]`（D>0，**整段**平移）⇒ 音素轴被前移，辅音起始段被跳过；");
        sb.AppendLine("- **首块丢失段（本轮实测）**：`run[StartSample+a .. +b)` 与 `ref[a..b)` 不同（常为 0），且 `run[StartSample+b+i] ≈ ref[b+i]`" +
                      "⇒ 音素轴仍是 0，但**第一个提交步内有一段没被提交**（b−a = 丢失长度）；");
        sb.AppendLine("- `corr@0 ≈ 1` 且 `max|Δ| = 0` ⇒ 无丢失（辅音完整，整音只是晚了）。");
        sb.AppendLine();
        sb.AppendLine("`room = playhead_at_create + commitAhead − StartSample`：新 voice 起点之后**提交线程还能自由推进多少**。" +
                      "`room ≈ block` ⇒ 一次 `CommitStep(block)` 就能越过 voice 起点（丢失风险最大）；`room ≈ 0` ⇒ 提交被 voice 钉住（安全）。");
        sb.AppendLine();
        sb.AppendLine("丢失段 `[a,b)` 的含义：`a=0` = 从 voice 起点就丢（首块整段/前缀洞）；`a≈1323`（3 帧）=" +
                      "**首块的前 30 ms 已提交、后 725 样本（至块尾）丢失**（2048 的典型形态，见下）。");
        sb.AppendLine();
        sb.AppendLine("| 词 | 块 | 口径 | 次 | 夹取 ms | room ms | corr@0 | 丢失起/止 ms | 丢失长 ms | 丢失后 corr | 判定 |");
        sb.AppendLine("|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---|");
        foreach (var r in runs.OrderBy(r => r.Word).ThenBy(r => r.Block).ThenBy(r => r.Mode).ThenBy(r => r.TrialNo)) {
            if (r.StartSample < 0 || r.EventSample < 0) {
                sb.AppendLine($"| `{r.Word}` | {r.Block} | {r.Mode} | {r.TrialNo} | — | — | — | — | — | — | 落点缺失 |");
                continue;
            }
            double delay = (r.StartSample - r.EventSample) * 1000.0 / rate;
            double room = r.PlayheadAtCreate >= 0
                ? (r.PlayheadAtCreate + r.CommitAhead - r.StartSample) * 1000.0 / rate : double.NaN;
            string verdict;
            if (r.LossLength <= 0) verdict = "无丢失（轴归零 ✓，辅音完整）";
            else if (r.CorrAfter > 0.999)
                verdict = r.LossStart == 0
                    ? $"**前缀丢失 {r.LossLength * 1000.0 / rate:F1} ms（首块整段；辅音被吃掉）**"
                    : $"**块内丢失 {r.LossLength * 1000.0 / rate:F1} ms（首块前 {r.LossStart * 1000.0 / rate:F1} ms 保住；尾巴被吃掉）**";
            else verdict = "其他（洞后不连续，见 §5）";
            double a = r.LossStart >= 0 ? r.LossStart * 1000.0 / rate : double.NaN;
            double b = r.LossStart >= 0 ? (r.LossStart + r.LossLength) * 1000.0 / rate : double.NaN;
            sb.AppendLine($"| `{r.Word}` | {r.Block} | {r.Mode} | {r.TrialNo} | {delay:F2} | {room:F2} | " +
                          $"{r.Corr0:F5} | {(r.LossLength > 0 ? $"{a:F1} / {b:F1}" : "—")} | " +
                          $"{(r.LossLength > 0 ? $"{r.LossLength * 1000.0 / rate:F2}" : "0")} | " +
                          $"{r.CorrAfter:F5} | {verdict} |");
        }
        sb.AppendLine();
        sb.AppendLine("### 丢失/无丢失汇总（按 (词, 块, 口径)）");
        sb.AppendLine();
        sb.AppendLine("| 词 | 块 | 口径 | 次 | 有丢失次数 | 丢失长 min/中位/max ms | 无丢失次数 |");
        sb.AppendLine("|---|---:|---|---:|---:|---|---:|");
        foreach (var g in runs.GroupBy(r => (r.Word, r.Block, r.Mode))
                              .OrderBy(g => g.Key.Word).ThenBy(g => g.Key.Block).ThenBy(g => g.Key.Mode)) {
            var loss = g.Where(r => r.LossLength > 0).Select(r => r.LossLength * 1000.0 / rate).OrderBy(x => x).ToArray();
            int clean = g.Count(r => r.LossLength == 0);
            sb.AppendLine($"| `{g.Key.Word}` | {g.Key.Block} | {g.Key.Mode} | {g.Count()} | {loss.Length} | " +
                          $"{(loss.Length == 0 ? "—" : $"{loss[0]:F1} / {loss[loss.Length / 2]:F1} / {loss[^1]:F1}")} | {clean} |");
        }
        sb.AppendLine();

        // 辅音能量
        sb.AppendLine("## 3 · 辅音区能量（前 60 / 90 / 120 ms RMS）");
        sb.AppendLine();
        sb.AppendLine("两种原点并列：**标称事件时刻**（`ev.SampleTime` = 按键应当发声的位置 ⇒ owner 的听感口径）" +
                      "与 **voice 起点**（`StartSample` = 引擎实际开始播音素的位置 ⇒ 波形内容口径）。");
        sb.AppendLine();
        sb.AppendLine("| 词 | 块 | 口径 | 参照 RMS 60/90/120 | 标称原点 RMS 60/90/120 | 标称比 60/90/120 | voice 原点 RMS 60/90/120 | voice 比 60/90/120 |");
        sb.AppendLine("|---|---:|---|---:|---:|---:|---:|---:|");
        foreach (var r in primary) {
            var (refSamples, _) = refs[r.Word];
            if (r.StartSample < 0 || r.EventSample < 0) {
                sb.AppendLine($"| `{r.Word}` | {r.Block} | {r.Mode} | — | — | — | — | — |");
                continue;
            }
            var rr = new[] { 60, 90, 120 }.Select(ms => RmsAt(refSamples, 0, Ms(ms, rate))).ToArray();
            var rn = new[] { 60, 90, 120 }.Select(ms => RmsAt(r.Result.Samples, r.EventSample, Ms(ms, rate))).ToArray();
            var rv = new[] { 60, 90, 120 }.Select(ms => RmsAt(r.Result.Samples, r.StartSample, Ms(ms, rate))).ToArray();
            sb.AppendLine($"| `{r.Word}` | {r.Block} | {r.Mode} | {rr[0]:F5}/{rr[1]:F5}/{rr[2]:F5} | " +
                          $"{rn[0]:F5}/{rn[1]:F5}/{rn[2]:F5} | {Ratio(rn[0], rr[0]):F2}/{Ratio(rn[1], rr[1]):F2}/{Ratio(rn[2], rr[2]):F2} | " +
                          $"{rv[0]:F5}/{rv[1]:F5}/{rv[2]:F5} | {Ratio(rv[0], rr[0]):F2}/{Ratio(rv[1], rr[1]):F2}/{Ratio(rv[2], rr[2]):F2} |");
        }
        sb.AppendLine();

        // 起音点
        sb.AppendLine("## 4 · 可闻起音点（首越阈 |x| > 0.01，50 ms 窗）");
        sb.AppendLine();
        sb.AppendLine("| 词 | 块 | 口径 | 参照起音 ms | 标称原点起音 ms（含延迟） | voice 原点起音 ms（音素内部） | 标称−参照 ms |");
        sb.AppendLine("|---|---:|---|---:|---:|---:|---:|");
        foreach (var r in primary) {
            var (refSamples, _) = refs[r.Word];
            if (r.StartSample < 0 || r.EventSample < 0) {
                sb.AppendLine($"| `{r.Word}` | {r.Block} | {r.Mode} | — | — | — | — |");
                continue;
            }
            int refOn = FirstAbove(refSamples, 0, Ms(200, rate));
            int nomOn = FirstAbove(r.Result.Samples, r.EventSample, Ms(400, rate));
            int voiceOn = FirstAbove(r.Result.Samples, r.StartSample, Ms(200, rate));
            sb.AppendLine($"| `{r.Word}` | {r.Block} | {r.Mode} | {refOn * 1000.0 / rate:F2} | " +
                          $"{(nomOn < 0 ? "（无）" : $"{nomOn * 1000.0 / rate:F2}")} | " +
                          $"{(voiceOn < 0 ? "（无）" : $"{voiceOn * 1000.0 / rate:F2}")} | " +
                          $"{((nomOn - refOn) * 1000.0 / rate):F2} |");
        }
        sb.AppendLine();

        // 10 ms 包络（标称原点）——直接看“按键后的前 300 ms”
        sb.AppendLine("## 5 · 标称原点 10 ms RMS 包络（按键后 0–300 ms；`—` = 全零）");
        sb.AppendLine();
        sb.AppendLine("| 词 | 块 | 口径 | " + string.Join(" | ", Enumerable.Range(0, 30).Select(i => $"{i * 10}")) + " |");
        sb.AppendLine("|---|---:|---|" + string.Concat(Enumerable.Repeat("---:|", 30)));
        foreach (var r in primary) {
            if (r.EventSample < 0) continue;
            sb.Append($"| `{r.Word}` | {r.Block} | {r.Mode} |");
            for (int i = 0; i < 30; i++) {
                double v = RmsAt(r.Result.Samples, r.EventSample + Ms(i * 10, rate), Ms(10, rate));
                sb.Append(v <= 1e-9 ? " — |" : $" {v:F4} |");
            }
            sb.AppendLine();
        }
        sb.AppendLine();

        // 代码轴
        sb.AppendLine("## 6 · 代码轴（本仪器只读引用，不改 engine）");
        sb.AppendLine();
        sb.AppendLine("| 事项 | 行 | 值 / 语义 |");
        sb.AppendLine("|---|---|---|");
        sb.AppendLine("| 夹取行 | `EngineHost.cs:1992` | `long startSample = Math.Max(ev.SampleTime, _commitFrontier);`（任务书写作 :1902 = 旧行号，K5b-2 同族） |");
        sb.AppendLine("| 提交前瞻（引擎） | `EngineHost.cs:286-287` | `max(hostBlock + rate/125, rate/100 + 3·rate/1600)` |");
        sb.AppendLine("| 插件追加前瞻 | `plugin.cpp:1458-1474` | `block_ms + 15`、下限 40 ms；`--lookahead-ms` 传给引擎（1201） |");
        sb.AppendLine("| 宿主块传给引擎 | `plugin.cpp:1207` | `--block <max_host_frames>` |");
        sb.AppendLine("| 音素区间选择 | `NoteRenderer.cs:187-198` | `_srcStartFrame` 只由 offset/先行/预卷决定，**不含 `startSample`/`ev.SampleTime`** |");
        sb.AppendLine("| 输出→绝对样本 | `EngineHost.cs:2022-2028` | `absolute = voice.StartSample + pos`；`pos = 0` 即音素帧 0 |");
        sb.AppendLine("| Voice 赋值 | `EngineHost.cs:2009-2021` | `StartSample = startSample`、`StopSample = startSample + Frames·hop`、`LastSample = startSample`；无独立 PhrasePosition 字段（内部位置 = `pos`） |");
        sb.AppendLine("| 夹取前沿来源 | `EngineHost.cs:1258-1275` | `target = min(FinalFrontier(), playhead + commitAhead)` ⇒ 前沿 ≤ 播放头 + 提交前瞻 |");
        sb.AppendLine("| 离线路径（参照） | `Program.cs:312-338` | `atSample = atMs·rate/1000`；`sink` 写 `atSample + pos`；**无 `Math.Max` 夹取** |");
        sb.AppendLine();

        File.WriteAllText(Path.Combine(art, "instrument.md"), sb.ToString(), new UTF8Encoding(false));

        // curve.csv（报告与脚本用；只写主口径 plugin）
        var csv = new StringBuilder();
        csv.AppendLine("word,block,mode,trial,lookahead_ms,commit_ahead,commit_ahead_ms,event_sample,start_sample,delay_ms,delay_formula_block384_ms,underruns");
        foreach (var r in runs) {
            double delay = r.StartSample >= 0 && r.EventSample >= 0
                ? (r.StartSample - r.EventSample) * 1000.0 / rate : double.NaN;
            csv.AppendLine($"{r.Word},{r.Block},{r.Mode},{r.TrialNo},{r.LookaheadMs},{r.CommitAhead}," +
                           $"{r.CommitAhead * 1000.0 / rate:F3},{r.EventSample},{r.StartSample},{delay:F3}," +
                           $"{(r.Block + 384) * 1000.0 / rate:F3},{r.Result.Underruns}");
        }
        File.WriteAllText(Path.Combine(art, "curve.csv"), csv.ToString(), new UTF8Encoding(false));

        // ---------------- 控制台摘要 ----------------
        Console.WriteLine("== K6 §31 S7 · 宿主块 × 音头被吃曲线 ==");
        Console.WriteLine($"  音源            {voicebank}");
        Console.WriteLine($"  标称起点        {noteAt} 样本（{noteAtMs:F2} ms）｜词 {string.Join("/", words)}");
        Console.WriteLine();
        foreach (var g in primary.GroupBy(r => (r.Word, r.Block, r.Mode)).OrderBy(g => g.Key.Word).ThenBy(g => g.Key.Block)) {
            var group = runs.Where(r => r.Word == g.Key.Word && r.Block == g.Key.Block && r.Mode == g.Key.Mode)
                            .Select(r => (r.StartSample - r.EventSample) * 1000.0 / rate).OrderBy(x => x).ToArray();
            var all = runs.Where(r => r.Word == g.Key.Word && r.Block == g.Key.Block && r.Mode == g.Key.Mode).ToList();
            int lossy = all.Count(r => r.LossLength > 0);
            int ahead = g.First().CommitAhead;
            Console.WriteLine($"  {g.Key.Word} block={g.Key.Block,4} {g.Key.Mode,-6} 前瞻={ahead * 1000.0 / rate,6:F1} ms  " +
                              $"夹取 min/中位/max = {group[0]:F2}/{group[group.Length / 2]:F2}/{group[^1]:F2} ms  " +
                              $"首块丢失 {lossy}/{all.Count} 次" +
                              (lossy > 0 ? $"（最长 {all.Max(r => r.LossLength) * 1000.0 / rate:F1} ms）" : "") +
                              $"  落点={g.First().StartSample}");
        }
        Console.WriteLine();
        bool contentOk = true;
        foreach (var r in runs) {
            if (r.StartSample < 0) { contentOk = false; continue; }
            if (r.LossLength <= 0 && r.Corr0 < 0.999) contentOk = false;
            if (r.LossLength > 0 && r.CorrAfter <= 0.999) contentOk = false;
        }
        Console.WriteLine(contentOk
            ? "  内容判据：**不是“音素轴前移/跳辅音”**——无丢失时 voice 起点与离线全渲染逐样本一致；" +
              "有丢失时丢失段后按 ref[b..] 继续 ⇒ **首块提交段丢失（长度 ≤ 宿主块）**"
            : "  ⚠ 有档位既不是无丢失也不是首块丢失（见 instrument.md §2/§5）");
        Console.WriteLine($"  报告            {Path.Combine(art, "instrument.md")}");
        Console.WriteLine($"  曲线 CSV        {Path.Combine(art, "curve.csv")}");
        return contentOk ? 0 : 2;
    }

    // ------------------------------------------------------------------ 场景执行

    static MiniHost.NoteSpec N(int tone, double at, double len) => new() { Tone = tone, AtMs = at, LenMs = len };

    static Trial Go(string root, string voicebank, int rate, string work, string art, string engine,
                  string word, int wi, string table, int block, double noteAtMs, string mode, int lookaheadMs,
                  int rep) {
        string tag = mode == "plugin" ? "plugin" : mode == "engine" ? "engine" : mode;
        string wav = Path.Combine(art, $"k6s7-w{wi}-b{block}-{tag}-r{rep}.wav");
        var r = MiniHost.Run(root, voicebank, [N(60, noteAtMs, 1600)], rate, block, 2.2,
            paced: true, legato: true, script: "none", keySwitch: null, lyrics: [word],
            outWav: wav, workDir: work, lookaheadMs: lookaheadMs, lyricsFile: table,
            ccEvents: null, ccEnv: null, resetLyricsAfterWarmup: true,
            envOverrides: [("OULIVE_PREROLL_MS", "60"),
                           ("OULIVE_LOOKAHEAD_MS", lookaheadMs.ToString(CultureInfo.InvariantCulture))]);

        var run = new Trial {
            Word = word, Block = block, LookaheadMs = lookaheadMs, Mode = mode, Result = r, Wav = wav,
            TrialNo = rep + 1,
        };
        run.CommitAhead = ParseCommitAhead(r.EngineStderr, block, rate);
        var m = LastMatch(r.EngineStderr,
            @"CreateVoice tone=60 startSample=(\d+) commit=(\d+) playhead=(\d+)");
        if (m != null) {
            run.StartSample = int.Parse(m.Groups[1].Value);
            run.CommitAtCreate = long.Parse(m.Groups[2].Value);
            run.PlayheadAtCreate = long.Parse(m.Groups[3].Value);
        }
        var ev = r.PushedEvents.LastOrDefault(x => x.Type == (int)OuLiveEventType.NoteOn && x.A == 60);
        if (ev.SampleTime != 0) run.EventSample = ev.SampleTime;
        return run;
    }

    static Match? LastMatch(string stderr, string pattern) {
        Match? last = null;
        foreach (Match m in Regex.Matches(stderr, pattern)) last = m;
        return last;
    }

    /// <summary>引擎实际提交前瞻：优先读 stderr 的“提高到”；否则按 EngineHost.cs:286-287 基础式复算。</summary>
    static int ParseCommitAhead(string stderr, int block, int rate) {
        var m = Regex.Match(stderr, @"提交前瞻按宿主要求提高到 (\d+) 采样");
        if (m.Success) return int.Parse(m.Groups[1].Value);
        return EngineBaseCommitAhead(block, rate);
    }

    static int EngineBaseCommitAhead(int block, int rate) =>
        Math.Max(block + rate / 125, rate / 100 + 3 * rate / 1600);

    /// <summary>插件 activate 的提交前瞻（plugin.cpp:1458-1474）：`block_ms + 15`，下限 40 ms。</summary>
    static int PluginLookaheadMs(int block, int rate) {
        int blockMs = (int)(block * 1000.0 / rate) + 1;
        return Math.Max(40, blockMs + 15);
    }

    // ------------------------------------------------------------------ 离线全渲染参照

    static (bool Ok, string Stderr) RenderOffline(string root, string engine, string voicebank,
                                                 int rate, string word, string wav) {
        var psi = new ProcessStartInfo(engine) {
            WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--render-range"); psi.ArgumentList.Add(wav);
        psi.ArgumentList.Add("--length"); psi.ArgumentList.Add("2200");
        psi.ArgumentList.Add("--note"); psi.ArgumentList.Add("60:0:1600");
        psi.ArgumentList.Add("--sample-rate"); psi.ArgumentList.Add(rate.ToString());
        psi.ArgumentList.Add("--voicebank"); psi.ArgumentList.Add(voicebank);
        psi.ArgumentList.Add("--lyrics"); psi.ArgumentList.Add(word);
        psi.ArgumentList.Add("--format"); psi.ArgumentList.Add("float");
        // 与 MiniHost 的实时 run 同口径（新核、无连音、预卷 60、调制深度 4）。
        psi.Environment["OULIVE_SYNTHK"] = "new";
        psi.Environment["OULIVE_LEGATO"] = "0";
        psi.Environment["OULIVE_PREROLL_MS"] = "60";
        psi.Environment["OULIVE_MOD_DEPTH"] = "4";
        psi.Environment.Remove("OULIVE_PARAMS");
        psi.Environment.Remove("OULIVE_LOOKAHEAD_MS");
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        if (!p.WaitForExit(60000)) {
            try { p.Kill(entireProcessTree: true); } catch { }
            return (false, err);
        }
        return (p.ExitCode == 0 && File.Exists(wav), err);
    }

    // ------------------------------------------------------------------ 度量

    static int Ms(int ms, int rate) => (int)(ms * rate / 1000.0);

    static double RmsAt(float[] x, long start, int n) {
        if (start < 0 || n <= 0 || start >= x.Length) return 0;
        n = (int)Math.Min(n, x.Length - start);
        double s = 0;
        for (int i = 0; i < n; i++) s += (double)x[start + i] * x[start + i];
        return n > 0 ? Math.Sqrt(s / n) : 0;
    }

    static double Ratio(double a, double b) => b > 1e-12 ? a / b : 0;

    /// <summary>首越阈：从 start 起第一个 |x| &gt; th 的样本偏移；-1 = 窗内没有。</summary>
    static int FirstAbove(float[] x, long start, int n, double th = 0.01) {
        for (int i = 0; i < n && start + i < x.Length; i++)
            if (Math.Abs(x[start + i]) > th) return i;
        return -1;
    }

    static double CorrAtOffset(float[] run, long start, float[] reference, long refStart, int win, int off) {
        long a = start, b = refStart + off;
        if (a < 0 || b < 0 || a + win > run.Length || b + win > reference.Length) return double.NegativeInfinity;
        double dot = 0, ea = 0, eb = 0;
        for (int i = 0; i < win; i++) {
            double va = run[a + i], vb = reference[b + i];
            dot += va * vb; ea += va * va; eb += vb * vb;
        }
        return ea > 1e-20 && eb > 1e-20 ? dot / Math.Sqrt(ea * eb) : 0;
    }

    // 5 ms 包络互相关（对核相位不敏感，专看“辅音/元音的时间形状”）
    const int EnvBinMs = 5;

    static int EnvelopeBins(int windowSamples, int rate) => Math.Max(1, windowSamples * 1000 / (rate * EnvBinMs));

    static double[] Envelope(float[] x, long start, int windowSamples, int rate) {
        int bins = EnvelopeBins(windowSamples, rate);
        int binN = Math.Max(1, Ms(EnvBinMs, rate));
        var e = new double[bins];
        for (int i = 0; i < bins; i++) {
            long s = start + (long)i * binN;
            e[i] = RmsAt(x, s, binN);
        }
        return e;
    }

    static double BestEnvelopeOffset(float[] run, long start, float[] reference, long refStart, int win,
                                     int minOff, int maxOff, int rate) {
        double best = double.NegativeInfinity;
        int bestOff = 0;
        for (int off = minOff; off <= maxOff; off += Math.Max(1, rate / 1000)) {   // 1 ms 步进
            double c = EnvelopeCorrAtOffset(run, start, reference, refStart, win, off, rate);
            if (c > best + 1e-6 || (Math.Abs(c - best) <= 1e-4 && Math.Abs(off) < Math.Abs(bestOff))) {
                best = c; bestOff = off;
            }
        }
        return bestOff;
    }

    /// <summary>
    /// 判定“首块丢失段”：新 voice 的第一个 commit 步可能在其 staging 写入前/中途就被提交线程越过
    /// （V85 的起音助推在 `_voices.Add` **之前**渲染，`FinalFrontier()` 此时看不到这个 voice）
    /// ⇒ 输出在 `StartSample + [a,b)` 与离线参照不同（常为 0），之后从 `ref[b]` 继续。
    /// 这样能同时覆盖：
    ///   · 4096 的 `a=0, b=block`（首块整段丢失；辅音全没）；
    ///   · 2048 的 `a=1323, b=2048`（首块前 3 帧已提交、块尾 725 样本丢失；辅音只被削掉一点）。
    /// 返回 `[a,b)`、`corr0`（按 ref[0] 对齐）、`corrAfter`（按 ref[b] 继续对齐）与丢失段前 RMS。
    /// </summary>
    static (int Start, int Length, double Corr0, double CorrAfter, double PrefixRms, string Kind) DetectHole(
            float[] run, long start, float[] reference, int block, int rate) {
        int win = Ms(200, rate);
        double corr0 = CorrAtOffset(run, start, reference, 0, win, 0);

        // 在首块 [0, block) 内找“与 ref 不同”的连续段（1e-6 = 与浮点写回同量级）。
        int first = -1, last = -1;
        for (int i = 0; i < block && start + i < run.Length && i < reference.Length; i++) {
            if (Math.Abs(run[start + i] - reference[i]) > 1e-6) {
                if (first < 0) first = i;
                last = i;
            }
        }
        if (first < 0) return (0, 0, corr0, 1.0, 0, "none");

        int a = first, b = last + 1;
        double prefix = RmsAt(run, start, a);
        double corrAfter = (start + b + win <= run.Length && b + win <= reference.Length)
            ? CorrAtOffset(run, start + b, reference, b, win, 0) : 0;
        string kind;
        if (corrAfter < 0.99) kind = "other";
        else if (a == 0) kind = b >= block ? "prefix-hole" : "prefix-partial";
        else kind = b >= block ? "mid-hole" : "mid-partial";
        return (a, b - a, corr0, corrAfter, prefix, kind);
    }

    /// <summary>事件原点：搜索 D 使 `run[ev+D .. +win]` 与 `ref[0..win]` 的**样本域**相关最大
    /// （音素轴归零时 D = 夹取量；同一波形平移在真实 D 处相关 = 1.0）。先 5 ms 粗搜再 ±1 样本细搜。</summary>
    static int BestSampleDelay(float[] run, long eventStart, float[] reference, long refStart, int win,
                               int minDelay, int maxDelay, int rate) {
        int step = Math.Max(1, rate / 200);   // 5 ms
        double best = double.NegativeInfinity;
        int bestD = 0;
        for (int d = minDelay; d <= maxDelay; d += step) {
            double c = CorrAtOffset(run, eventStart + d, reference, refStart, win, 0);
            if (c > best) { best = c; bestD = d; }
        }
        int f0 = Math.Max(minDelay, bestD - step), f1 = Math.Min(maxDelay, bestD + step);
        for (int d = f0; d <= f1; d++) {
            double c = CorrAtOffset(run, eventStart + d, reference, refStart, win, 0);
            if (c > best + 1e-9 || (Math.Abs(c - best) <= 1e-6 && d < bestD)) { best = c; bestD = d; }
        }
        return bestD;
    }

    static double EnvelopeCorrAtOffset(float[] run, long start, float[] reference, long refStart, int win,
                                       int off, int rate) {
        var a = Envelope(run, start, win, rate);
        var b = Envelope(reference, refStart + off, win, rate);
        double ma = a.Average(), mb = b.Average();
        double dot = 0, ea = 0, eb = 0;
        for (int i = 0; i < a.Length; i++) {
            double va = a[i] - ma, vb = b[i] - mb;
            dot += va * vb; ea += va * va; eb += vb * vb;
        }
        return ea > 1e-20 && eb > 1e-20 ? dot / Math.Sqrt(ea * eb) : 0;
    }

    static void WriteTable(string path, string word) {
        var sb = new StringBuilder();
        sb.AppendLine("#!oulive-table 1");
        sb.AppendLine("# K6 S7 instrument table (UTF-8)");
        sb.AppendLine();
        sb.AppendLine("[table]");
        sb.AppendLine(word);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }
}
