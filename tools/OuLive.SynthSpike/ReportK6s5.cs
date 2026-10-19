using System.Text;
using System.Text.RegularExpressions;
using OuLive.Render;

namespace OuLive.SynthSpike;

/// <summary>
/// **K6 §29 S5 诊断轮 · LISTBOX 点选“音头裁剪感”机制定位仪器**（`--k6s5round`）。
///
/// 形态：<see cref="MiniHost"/> 拉**真引擎进程**（共享内存事件环），本工具只注入
/// note_on/note_off/CC —— 零引擎/插件改动。所有场景在**同一音源、同一采样率、同一事件时序**下
/// 只改一个变量（是否注入点选 CC / 音符是否重叠），用**样本级对齐 + 波形 diff + 前 120 ms RMS/互相关**
/// 回答：点选是否改变了发声中 voice；下一个 note_on 的音头是否真的少了。
///
/// 场景（表 = `a | ka | a`；`[bind] cc=20 cc-mode=linear`）：
///   A 顺位基准（不注入 CC）           n1(a)@300 → n2(ka)@1000（不重叠）
///   B 点选模拟（mid-note1 注入 CC）   n1(a)@300 + CC#20=0.5@500 → n2(ka)@1000
///   C 按住不松 + 中途点选             单音 a@300+2000 + CC@800（对照 = 同场景零 CC）
///   D 点选后单音（click-then-play）   CC@200 → ka@300（对照 = ka 独立全渲染）
///   L 连音（重叠 100 ms）顺位 vs 点选 n1@300+800 / n2@1000+1200
///   H hold 语义（点选后连续两音同一词）CC@200 → ka@300 / ka@1000（重叠 100 ms）
///
/// 产出（`artifacts/k6s5/`）：`instrument.md`（数字矩阵）+ 场景 wav + 引擎 stderr 摘要。
/// </summary>
internal static class ReportK6s5 {
    sealed class Case {
        public required string Tag;
        public required string Word;               // 期望：n2（或单音）用的词
        public required int Tone;                  // 被测量音符的音高
        public required double NoteAtMs;           // 被测量音符的标称起点
        public required MiniHost.Result Result;
        public int StartSample = -1;               // 引擎日志里的**精确**落点
    }

    public static int Run(string root, Options opt) {
        int rate = opt.Rate;
        string voicebank = Program.ResolveVoicebankDir(root, opt);
        string art = Path.Combine(root, "artifacts", "k6s5");
        Directory.CreateDirectory(art);
        string work = Path.Combine(Path.GetTempPath(), "opencode", "k6s5");
        Directory.CreateDirectory(work);

        // 表：主场景 3 行（a/ka/a）；独立全渲染参照各 1 行。
        string tableMain = Path.Combine(art, "k6s5-table-main.txt");
        string tableKa = Path.Combine(art, "k6s5-table-ka.txt");
        string tableA = Path.Combine(art, "k6s5-table-a.txt");
        WriteTable(tableMain, ["a", "ka", "a"]);
        WriteTable(tableKa, ["ka"]);
        WriteTable(tableA, ["a"]);

        string[] mainLyrics = ["a", "ka", "a"];
        const double note1At = 300, note1Len = 600, note2At = 1000, note2Len = 1200;
        const double overlap1Len = 800;   // 连音场景：n1 在 1100 结束，n2 在 1000 起 ⇒ 重叠 100 ms

        // ---------------- 场景执行 ----------------
        var seqGap = Go(root, voicebank, rate, work, art, "A-顺位基准(gap)", "ka", 62, note2At,
            [N(60, note1At, note1Len), N(62, note2At, note2Len)], tableMain, mainLyrics, legato: true,
            cc: null, fileTag: "a-seq-gap");

        var selGap = Go(root, voicebank, rate, work, art, "B-点选(gap)", "ka", 62, note2At,
            [N(60, note1At, note1Len), N(62, note2At, note2Len)], tableMain, mainLyrics, legato: true,
            cc: [(20, 0.5, 500)], fileTag: "b-sel-gap");

        var holdRef = Go(root, voicebank, rate, work, art, "C-按住参照(无CC)", "a", 60, note1At,
            [N(60, note1At, 2000)], tableMain, mainLyrics, legato: true,
            cc: null, fileTag: "c-hold-ref");

        var holdCc = Go(root, voicebank, rate, work, art, "C-按住+中途点选", "a", 60, note1At,
            [N(60, note1At, 2000)], tableMain, mainLyrics, legato: true,
            cc: [(20, 0.5, 800)], fileTag: "c-hold-cc");

        var selBefore = Go(root, voicebank, rate, work, art, "D-点选后单音", "ka", 62, note1At,
            [N(62, note1At, 1200)], tableMain, mainLyrics, legato: true,
            cc: [(20, 0.5, 200)], fileTag: "d-sel-before");

        var legatoSeq = Go(root, voicebank, rate, work, art, "L-连音顺位", "ka", 62, note2At,
            [N(60, note1At, overlap1Len), N(62, note2At, note2Len)], tableMain, mainLyrics, legato: true,
            cc: null, fileTag: "l-seq");

        var legatoSel = Go(root, voicebank, rate, work, art, "L-连音点选", "ka", 62, note2At,
            [N(60, note1At, overlap1Len), N(62, note2At, note2Len)], tableMain, mainLyrics, legato: true,
            cc: [(20, 0.5, 500)], fileTag: "l-sel");

        // L-q：**先消耗日志限流**（100 ms 先发一次“选 a”，与顺位 n1 的词相同），
        // 500 ms 的换词不再打日志 ⇒ 排除“CC 日志 I/O 把落点推后一个宿主块”这个混杂变量。
        var legatoQuiet = Go(root, voicebank, rate, work, art, "L-连音点选(限流预热)", "ka", 62, note2At,
            [N(60, note1At, overlap1Len), N(62, note2At, note2Len)], tableMain, mainLyrics, legato: true,
            cc: [(20, 0.833333, 100), (20, 0.5, 500)], fileTag: "l-sel-quiet");

        // hold：点选一次后连续两音都唱 ka（R9 缺省 hold = `_lyricSelect` 持值）
        var holdTwo = Go(root, voicebank, rate, work, art, "H-hold点选后两音同词", "ka", 62, note2At,
            [N(60, note1At, overlap1Len), N(62, note2At, note2Len)], tableMain, mainLyrics, legato: true,
            cc: [(20, 0.5, 200)], fileTag: "h-hold-two");

        // T：**触边**（n1 在 n2 起音同一时刻 note_off ⇒ EndSample 已定 ⇒ T12-160 长释出生效）。
        // 真实 DAW 里连续音最常见的形态（离键与下一键同一时间戳；事件同刻先 off 后 on）。
        var touchSeq = Go(root, voicebank, rate, work, art, "T-触边顺位(160ms长释出)", "ka", 62, note2At,
            [N(60, note1At, note2At - note1At), N(62, note2At, note2Len)], tableMain, mainLyrics, legato: true,
            cc: null, fileTag: "t-touch-seq");

        var touchSel = Go(root, voicebank, rate, work, art, "T-触边点选(160ms长释出)", "ka", 62, note2At,
            [N(60, note1At, note2At - note1At), N(62, note2At, note2Len)], tableMain, mainLyrics, legato: true,
            cc: [(20, 0.5, 500)], fileTag: "t-touch-sel");

        var touchQuiet = Go(root, voicebank, rate, work, art, "T-触边点选(限流预热)", "ka", 62, note2At,
            [N(60, note1At, note2At - note1At), N(62, note2At, note2Len)], tableMain, mainLyrics, legato: true,
            cc: [(20, 0.833333, 100), (20, 0.5, 500)], fileTag: "t-touch-quiet");

        var refKa = Go(root, voicebank, rate, work, art, "R-ka独立全渲染", "ka", 62, note1At,
            [N(62, note1At, 1200)], tableKa, ["ka"], legato: true,
            cc: null, fileTag: "r-ka");

        var refA = Go(root, voicebank, rate, work, art, "R-a独立全渲染", "a", 60, note1At,
            [N(60, note1At, 1200)], tableA, ["a"], legato: true,
            cc: null, fileTag: "r-a");

        // ---------------- 数字 ----------------
        int headMs = 120;
        var sb = new StringBuilder();
        sb.AppendLine("# K6 §29 S5 · LISTBOX 点选“音头裁剪感”诊断仪器原始数字（`--k6s5round`）");
        sb.AppendLine();
        sb.AppendLine($"> 生成：`OuLive.SynthSpike.exe --k6s5round --voicebank <dir> --rate {rate}`（机器 `{Environment.MachineName}`）");
        sb.AppendLine($"> 音源 = `{voicebank}`；采样率 {rate} Hz；块长 512；`OULIVE_LEGATO=1`（引擎缺省窗 80 ms / 长释出 160 ms）。");
        sb.AppendLine($"> 表 = `k6s5-table-main.txt`（`a | ka | a`，`[bind] cc=20 cc-mode=linear`）；点选 CC 值 0.5 ⇒ 下标 #2 = `ka`。");
        sb.AppendLine();

        sb.AppendLine("## 1 · 场景矩阵（被测量音符：n2 = `ka`，或 D 的单音）");
        sb.AppendLine();
        sb.AppendLine("| 场景 | 事件 | 引擎落点 startSample | 期望词 | 首越阈延迟 | RMS 0–20 ms | RMS 0–50 ms | RMS 0–120 ms | RMS 80–800 ms | 与独立 `ka` 互相关（前 120 ms） |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
        Row(sb, seqGap, refKa, headMs, rate);
        Row(sb, selGap, refKa, headMs, rate);
        Row(sb, selBefore, refKa, headMs, rate);
        Row(sb, legatoSeq, refKa, headMs, rate);
        Row(sb, legatoSel, refKa, headMs, rate);
        Row(sb, legatoQuiet, refKa, headMs, rate);
        Row(sb, touchSeq, refKa, headMs, rate);
        Row(sb, touchSel, refKa, headMs, rate);
        Row(sb, touchQuiet, refKa, headMs, rate);
        Row(sb, holdTwo, refKa, headMs, rate);
        Row(sb, refKa, refKa, headMs, rate);
        sb.AppendLine();

        sb.AppendLine("## 2 · 波形级判定（点选路径是否改变样本）");
        sb.AppendLine();
        // 800 ms = 音头 + 主体（避开 note_off 附近：不同 run 的落点可能差一个宿主块 ⇒ 释放段时基差 512 样本）
        var diffAB = Diff(seqGap, selGap, rate, ms: 800);
        var diffLL = Diff(legatoSeq, legatoSel, rate, ms: 800);
        var diffAH = Diff(seqGap, holdTwo, rate, ms: 800);
        var diffTH = Diff(touchSeq, touchSel, rate, ms: 800);
        var diffLQ = Diff(legatoSeq, legatoQuiet, rate, ms: 800);
        var diffTQ = Diff(touchSeq, touchQuiet, rate, ms: 800);
        // 连音 vs 独立全渲染：分“morph 窗内(0–80 ms)”与“窗外(80–800 ms)”
        var diffLegHead = DiffFromSample(legatoSeq, refKa, 0, Ms(80, rate));
        var diffLegBody = DiffFromSample(legatoSeq, refKa, Ms(80, rate), Ms(720, rate));
        var diffTouchHead = DiffFromSample(touchSeq, refKa, 0, Ms(80, rate));
        var diffTouchBody = DiffFromSample(touchSeq, refKa, Ms(80, rate), Ms(720, rate));
        var xcBody = XCorrRange(legatoSeq, refKa, 80, 120, rate);
        var xcTouch = XCorrRange(touchSeq, refKa, 80, 120, rate);
        sb.AppendLine("| 对比 | 比较区段 | 最大绝对样本差 | 不同样本数（>1e-6） | 判定 |");
        sb.AppendLine("|---|---|---|---|---|");
        sb.AppendLine($"| A 顺位 vs B 点选（gap，同一 n2 词 = ka） | n2 起点起 800 ms | {diffAB.Max:F8} | {diffAB.Count} | {(diffAB.Count == 0 ? "**逐位相同** ⇒ 点选未改变音路" : "有差异")} |");
        sb.AppendLine($"| L 连音顺位 vs 连音点选（同一 n2 词 = ka） | n2 起点起 800 ms | {diffLL.Max:F8} | {diffLL.Count} | {(diffLL.Count == 0 ? "**逐位相同** ⇒ 点选未改变音路" : "有差异")} |");
        sb.AppendLine($"| A 顺位 vs H hold（n1/n2 同词 ka） | n2 起点起 800 ms | {diffAH.Max:F8} | {diffAH.Count} | {(diffAH.Count == 0 ? "逐位相同" : "不同（n1 词不同 ⇒ 预期）")} |");
        sb.AppendLine($"| T 触边顺位 vs 触边点选（同一 n2 词 = ka） | n2 起点起 800 ms | {diffTH.Max:F8} | {diffTH.Count} | {(diffTH.Count == 0 ? "**逐位相同** ⇒ 点选未改变音路" : "有差异")} |");
        sb.AppendLine($"| L 连音顺位 vs 点选（**限流预热**，落点对齐） | n2 起点起 800 ms | {diffLQ.Max:F8} | {diffLQ.Count} | {(diffLQ.Count == 0 ? "**逐位相同** ⇒ 点选未改变音路" : $"有差异（落点 {legatoSeq.StartSample} vs {legatoQuiet.StartSample}）")} |");
        sb.AppendLine($"| T 触边顺位 vs 点选（**限流预热**，落点对齐） | n2 起点起 800 ms | {diffTQ.Max:F8} | {diffTQ.Count} | {(diffTQ.Count == 0 ? "**逐位相同** ⇒ 点选未改变音路" : $"有差异（落点 {touchSeq.StartSample} vs {touchQuiet.StartSample}）")} |");
        sb.AppendLine($"| L 连音 vs R-ka 独立全渲染 | morph 窗内 0–80 ms | {diffLegHead.Max:F8} | {diffLegHead.Count} | {(diffLegHead.Count == 0 ? "相同" : "**窗内被改写**（前 80 ms = morph）")} |");
        sb.AppendLine($"| L 连音 vs R-ka 独立全渲染 | 窗外 80–800 ms | {diffLegBody.Max:F8} | {diffLegBody.Count} | {(diffLegBody.Count == 0 ? "**逐位相同** ⇒ morph 只动前 80 ms" : "仍有差异")}（80–200 ms 互相关 {xcBody.Corr:F5}） |");
        sb.AppendLine($"| T 触边 vs R-ka 独立全渲染 | morph 窗内 0–80 ms | {diffTouchHead.Max:F8} | {diffTouchHead.Count} | {(diffTouchHead.Count == 0 ? "相同" : "**窗内被改写**（前 80 ms = morph）")} |");
        sb.AppendLine($"| T 触边 vs R-ka 独立全渲染 | 窗外 80–800 ms | {diffTouchBody.Max:F8} | {diffTouchBody.Count} | {(diffTouchBody.Count == 0 ? "**逐位相同** ⇒ morph 只动前 80 ms" : "仍有差异")}（80–200 ms 互相关 {xcTouch.Corr:F5}） |");
        sb.AppendLine();
        sb.AppendLine("> **体段逐样本比较的已知限制**：接续路径的首帧是 morph 帧，核的谐波初相由首帧分析相位初始化");
        sb.AppendLine("> （`HarmonicKernel.cs:103-106`）⇒ 与“独立全渲染”相比会留下**固定相位差**：逐样本 diff 恒不为 0，");
        sb.AppendLine($"> 但 80–800 ms 的 RMS 相同（见 §1 末列：连音 {Rms(legatoSeq.Result.Samples, legatoSeq.StartSample + Ms(80, rate), Ms(720, rate)):F5} vs 独立 {Rms(refKa.Result.Samples, refKa.StartSample + Ms(80, rate), Ms(720, rate)):F5}）。");
        sb.AppendLine("> 因此“窗外是否被 morph 改动”以 **RMS/包络**判定；**音头（0–80 ms）**才用逐样本/互相关。");
        sb.AppendLine();

        // C：按住中途点选 —— 比较 CC 时刻之后整段
        var diffC = DiffFromSample(holdRef, holdCc, (int)(800.0 * rate / 1000.0), (int)(1200.0 * rate / 1000.0));
        sb.AppendLine("| C 按住（无 CC）vs 按住+中途点选 | CC 时刻 800 ms 起 1200 ms | " +
                      $"{diffC.Max:F8} | {diffC.Count} | {(diffC.Count == 0 ? "**逐位相同** ⇒ 发声中 voice 未被重取词" : "有差异 ⇒ 需追")} |");
        sb.AppendLine();

        sb.AppendLine("## 3 · 音头（前 120 ms）逐 10 ms RMS 包络（相对引擎落点）");
        sb.AppendLine();
        sb.AppendLine("| 场景 | " + string.Join(" | ", Enumerable.Range(0, 12).Select(i => $"{i * 10}–{i * 10 + 10}")) + " |");
        sb.AppendLine("|---" + string.Concat(Enumerable.Repeat("|---", 12)) + "|");
        Env(sb, seqGap, rate);
        Env(sb, selGap, rate);
        Env(sb, selBefore, rate);
        Env(sb, legatoSeq, rate);
        Env(sb, legatoSel, rate);
        Env(sb, legatoQuiet, rate);
        Env(sb, touchSeq, rate);
        Env(sb, touchSel, rate);
        Env(sb, touchQuiet, rate);
        Env(sb, holdTwo, rate);
        Env(sb, refKa, rate);
        sb.AppendLine();

        sb.AppendLine("## 4 · 引擎日志（测量段）");
        sb.AppendLine();
        foreach (var r in new[] { selGap, holdCc, selBefore, legatoSeq, legatoSel, legatoQuiet, touchSeq, touchSel, touchQuiet, holdTwo }) {
            sb.AppendLine($"### {r.Tag}");
            sb.AppendLine("```text");
            foreach (string line in PickLines(r.Result.EngineStderr,
                         "歌词选择", "[engine][legato]", "CreateVoice tone="))
                sb.AppendLine(line);
            sb.AppendLine("```");
        }

        File.WriteAllText(Path.Combine(art, "instrument.md"), sb.ToString(), new UTF8Encoding(false));

        Console.WriteLine("== K6 §29 S5 · 点选音头裁剪感（诊断仪器） ==");
        Console.WriteLine($"  音源            {voicebank}");
        Console.WriteLine($"  A 顺位 n2 落点   {seqGap.StartSample}｜RMS0-120={Rms(seqGap.Result.Samples, seqGap.StartSample, Ms(headMs, rate)):F5}");
        Console.WriteLine($"  B 点选 n2 落点   {selGap.StartSample}｜RMS0-120={Rms(selGap.Result.Samples, selGap.StartSample, Ms(headMs, rate)):F5}");
        Console.WriteLine($"  A vs B 样本 diff {diffAB.Count}（最大 {diffAB.Max:F8}）");
        Console.WriteLine($"  L 顺位 vs 点选   {diffLL.Count}（最大 {diffLL.Max:F8}）");
        Console.WriteLine($"  C 按住中途点选   {diffC.Count}（最大 {diffC.Max:F8}）");
        Console.WriteLine($"  D 点选后单音     与独立 ka 互相关 {XCorr(selBefore, refKa, headMs, rate).Corr:F5}");
        Console.WriteLine($"  L 连音 vs 独立   窗内 diff {diffLegHead.Count} / 窗外 diff {diffLegBody.Count}" +
                          $"（80–200 ms 互相关 {xcBody.Corr:F5}）");
        Console.WriteLine($"  T 触边 vs 点选   {diffTH.Count}（最大 {diffTH.Max:F8}）；vs 独立 窗内 {diffTouchHead.Count} / 窗外 {diffTouchBody.Count}");
        Console.WriteLine($"  限流预热对照     L {diffLQ.Count}（落点 {legatoSeq.StartSample}/{legatoQuiet.StartSample}）" +
                          $"｜T {diffTQ.Count}（{touchSeq.StartSample}/{touchQuiet.StartSample}）");
        Console.WriteLine($"  报告            {Path.Combine(art, "instrument.md")}");

        // T-q 的 CC 首击日志可能把落点推后一个宿主块（F-S5-3）⇒ 落点不同时按“时序扰动”放行，
        // 但要求至少有一个落点对齐的连音对照为 0（L/L-q/T 已覆盖）。
        bool pass = diffAB.Count == 0 && diffC.Count == 0 && diffLQ.Count == 0
                    && diffLL.Count == 0 && diffTH.Count == 0
                    && (diffTQ.Count == 0 || touchSeq.StartSample != touchQuiet.StartSample)
                    && selBefore.StartSample >= 0 && refKa.StartSample >= 0;
        Console.WriteLine(pass ? "== 结论：点选路径在样本级**未改变发声中/下一个 voice** =="
                              : "== 结论：存在样本级差异（见 instrument.md） ==");
        return pass ? 0 : 2;
    }

    // ------------------------------------------------------------------ 真音源预卷对照（机制 iv）

    /// <summary>
    /// **真音源 · 预卷 vs oto 先行（preutterance）**：同一词、同一音符，只改 `OULIVE_PREROLL_MS`（60/120）。
    /// 引擎区间起点 = `max(offset, 名义起点 − min(预卷, round(先行)))`（NoteRenderer.cs:187-190）⇒
    /// **先行 &gt; 预卷 ⇒ 音头前 (先行 − 预卷) ms 被丢弃**。这是“点选到某个词后音头变短”的**词相关**机制
    /// （与点选/顺位无关）—— 用真实音源把数字钉死。
    /// </summary>
    public static int RunReal(string root, Options opt) {
        int rate = opt.Rate;
        string voicebank = Program.ResolveVoicebankDir(root, opt);
        string art = Path.Combine(root, "artifacts", "k6s5");
        Directory.CreateDirectory(art);
        string work = Path.Combine(Path.GetTempPath(), "opencode", "k6s5");
        Directory.CreateDirectory(work);
        var bank = Voicebank.Load(voicebank);

        string[] words = (opt.K6s5RealWords ?? "あ,か,さ,す")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int[] preRolls = [60, 120];
        var runs = new Dictionary<(string Word, int PreRoll), Case>();
        var entries = new Dictionary<string, OtoEntry?>();

        for (int wi = 0; wi < words.Length; wi++) {
            string word = words[wi];
            entries[word] = bank.Lookup(word, 60);
            string table = Path.Combine(art, $"k6s5-table-real{wi}.txt");
            WriteTable(table, [word], bind: false);
            foreach (int p in preRolls) {
                var r = MiniHost.Run(root, voicebank, [N(60, 300, 1200)], rate, 512, 3.2,
                    paced: false, legato: true, script: "none", keySwitch: null, lyrics: [word],
                    outWav: Path.Combine(art, $"k6s5-real{wi}-p{p}.wav"), workDir: work,
                    lyricsFile: table, ccEvents: null, ccEnv: null,
                    resetLyricsAfterWarmup: true,
                    envOverrides: [("OULIVE_PREROLL_MS", p.ToString())]);
                runs[(word, p)] = new Case {
                    Tag = $"{word} @ preroll {p} ms", Word = word, Tone = 60, NoteAtMs = 300, Result = r,
                    StartSample = LastStart(r.EngineStderr, 60),
                };
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("# K6 §29 S5 · 真音源预卷对照（`--k6s5real`）");
        sb.AppendLine();
        sb.AppendLine($"> 音源 = `{voicebank}`；采样率 {rate} Hz；单音 tone=60 @300 ms +1200 ms；`OULIVE_LEGATO=1`。");
        sb.AppendLine("> 预卷 = `OULIVE_PREROLL_MS`（引擎缺省 **60**；本机父进程环境为 120）。");
        sb.AppendLine();
        sb.AppendLine("| 词 | oto offset / 先行 / 辅音 / overlap (ms) | 预卷 60 首越阈 | RMS 0–50 | 预卷 120 首越阈 | RMS 0–50 | 预测裁掉 (先行−预卷) | 60 vs 120 前 120 ms 互相关（±5 ms） | 对齐后（±120 ms，前 200 ms） |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|");
        foreach (string word in words) {
            var e = entries[word];
            var r60 = runs[(word, 60)];
            var r120 = runs[(word, 120)];
            var xc = XCorrRange(r60, r120, 0, 120, rate);
            var xcAligned = XCorrRange(r60, r120, 0, 200, rate, maxLagMs: 120);
            int first60 = FirstAbove(r60.Result.Samples, r60.StartSample, Ms(60, rate));
            int first120 = FirstAbove(r120.Result.Samples, r120.StartSample, Ms(60, rate));
            string oto = e == null ? "（未命中）"
                : $"{e.OffsetMs:F0} / {e.PreutteranceMs:F0} / {e.ConsonantMs:F0} / {e.OverlapMs:F0}";
            double cut = e == null ? double.NaN : Math.Max(0, e.PreutteranceMs - 60);
            sb.AppendLine($"| `{word}` | {oto} | {(first60 < 0 ? "（无）" : $"{first60 * 1000.0 / rate:F2} ms")} | " +
                          $"{Rms(r60.Result.Samples, r60.StartSample, Ms(50, rate)):F5} | " +
                          $"{(first120 < 0 ? "（无）" : $"{first120 * 1000.0 / rate:F2} ms")} | " +
                          $"{Rms(r120.Result.Samples, r120.StartSample, Ms(50, rate)):F5} | " +
                          $"{(double.IsNaN(cut) ? "—" : $"{cut:F0} ms")} | {xc.Corr:F5}（lag {xc.Lag * 1000.0 / rate:F2} ms） | " +
                          $"{xcAligned.Corr:F5}（lag {xcAligned.Lag * 1000.0 / rate:F2} ms） |");
        }
        File.WriteAllText(Path.Combine(art, "real-preroll.md"), sb.ToString(), new UTF8Encoding(false));
        Console.Write(sb.ToString());
        Console.WriteLine($"  报告            {Path.Combine(art, "real-preroll.md")}");
        return 0;
    }

    // ------------------------------------------------------------------ 场景执行

    static MiniHost.NoteSpec N(int tone, double at, double len) => new() { Tone = tone, AtMs = at, LenMs = len };

    static Case Go(string root, string voicebank, int rate, string work, string art, string tag, string word,
                  int tone, double noteAtMs, List<MiniHost.NoteSpec> notes, string table, string[] lyrics,
                  bool legato, (int Cc, double Value, double AtMs)[]? cc, string fileTag) {
        string wav = Path.Combine(art, $"k6s5-{fileTag}.wav");
        var r = MiniHost.Run(root, voicebank, notes, rate, 512, 3.2, paced: false, legato: legato,
            script: "none", keySwitch: null, lyrics: lyrics, outWav: wav, workDir: work,
            lyricsFile: table, ccEvents: cc, ccEnv: null, resetLyricsAfterWarmup: true);
        var run = new Case { Tag = tag, Word = word, Tone = tone, NoteAtMs = noteAtMs, Result = r };
        run.StartSample = LastStart(r.EngineStderr, tone);
        return run;
    }

    /// <summary>取引擎日志里该音高**最后一次** `CreateVoice` 的 startSample（预热在前 ⇒ 最后 = 测量段）。</summary>
    static int LastStart(string stderr, int tone) {
        var ms = Regex.Matches(stderr, $@"CreateVoice tone={tone} startSample=(\d+)");
        return ms.Count > 0 ? int.Parse(ms[^1].Groups[1].Value) : -1;
    }

    // ------------------------------------------------------------------ 度量

    static int Ms(int ms, int rate) => (int)(ms * rate / 1000.0);

    static double Rms(float[] x, int start, int n) {
        if (start < 0 || n <= 0 || start >= x.Length) return 0;
        n = Math.Min(n, x.Length - start);
        double s = 0;
        for (int i = 0; i < n; i++) s += (double)x[start + i] * x[start + i];
        return n > 0 ? Math.Sqrt(s / n) : 0;
    }

    /// <summary>首越阈延迟（样本）：从 start 起第一个 |x| &gt; 0.01 的位置；-1 = 120 ms 内无。</summary>
    static int FirstAbove(float[] x, int start, int n, double th = 0.01) {
        for (int i = 0; i < n && start + i < x.Length; i++)
            if (Math.Abs(x[start + i]) > th) return i;
        return -1;
    }

    /// <summary>归一化互相关（同一长度，允许 ±maxLagMs 对齐；用于“与独立全渲染的音头”同族判据）。</summary>
    static (double Corr, int Lag) XCorr(Case a, Case b, int headMs, int rate, int maxLagMs = 10) {
        int n = Ms(headMs, rate);
        int maxLag = Ms(maxLagMs, rate);
        int sa = a.StartSample, sb = b.StartSample;
        if (sa < 0 || sb < 0) return (0, 0);
        double best = double.NegativeInfinity;
        int bestLag = 0;
        for (int lag = -maxLag; lag <= maxLag; lag++) {
            int xa = sa + Math.Max(0, lag);
            int xb = sb + Math.Max(0, -lag);
            int len = n - Math.Abs(lag);
            if (len <= 0) continue;
            double dot = 0, ea = 0, eb = 0;
            for (int i = 0; i < len; i++) {
                double va = a.Result.Samples[xa + i], vb = b.Result.Samples[xb + i];
                dot += va * vb; ea += va * va; eb += vb * vb;
            }
            double c = ea > 1e-20 && eb > 1e-20 ? dot / Math.Sqrt(ea * eb) : 0;
            if (c > best) { best = c; bestLag = lag; }
        }
        return (best, bestLag);
    }

    /// <summary>任意区段的归一化互相关（区段从各自引擎落点 + fromMs 起，长度 lenMs）。</summary>
    static (double Corr, int Lag) XCorrRange(Case a, Case b, int fromMs, int lenMs, int rate, int maxLagMs = 5) {
        int from = Ms(fromMs, rate), n = Ms(lenMs, rate), maxLag = Ms(maxLagMs, rate);
        if (a.StartSample < 0 || b.StartSample < 0) return (0, 0);
        double best = double.NegativeInfinity;
        int bestLag = 0;
        for (int lag = -maxLag; lag <= maxLag; lag++) {
            int xa = a.StartSample + from + Math.Max(0, lag);
            int xb = b.StartSample + from + Math.Max(0, -lag);
            int len = n - Math.Abs(lag);
            if (len <= 0) continue;
            double dot = 0, ea = 0, eb = 0;
            for (int i = 0; i < len; i++) {
                double va = a.Result.Samples[xa + i], vb = b.Result.Samples[xb + i];
                dot += va * vb; ea += va * va; eb += vb * vb;
            }
            double c = ea > 1e-20 && eb > 1e-20 ? dot / Math.Sqrt(ea * eb) : 0;
            if (c > best) { best = c; bestLag = lag; }
        }
        return (best, bestLag);
    }

    static (double Max, long Count) Diff(Case a, Case b, int rate, int ms) {
        int n = Ms(ms, rate);
        int sa = a.StartSample, sb = b.StartSample;
        if (sa < 0 || sb < 0) return (double.NaN, -1);
        return DiffCore(a.Result.Samples, sa, b.Result.Samples, sb, n);
    }

    static (double Max, long Count) DiffFromSample(Case a, Case b, int from, int n) {
        int sa = a.StartSample, sb = b.StartSample;
        if (sa < 0 || sb < 0) return (double.NaN, -1);
        return DiffCore(a.Result.Samples, sa + from, b.Result.Samples, sb + from, n);
    }

    static (double Max, long Count) DiffCore(float[] a, int sa, float[] b, int sb, int n) {
        double max = 0;
        long count = 0;
        for (int i = 0; i < n && sa + i < a.Length && sb + i < b.Length; i++) {
            double d = Math.Abs(a[sa + i] - b[sb + i]);
            if (d > max) max = d;
            if (d > 1e-6) count++;
        }
        return (max, count);
    }

    static void Row(StringBuilder sb, Case r, Case refRun, int headMs, int rate) {
        int ss = r.StartSample;
        int onset = ss >= 0 ? FirstAbove(r.Result.Samples, ss, Ms(50, rate)) : -1;
        var xc = XCorr(r, refRun, headMs, rate);
        string onsetTxt = onset < 0 ? "（无）" : $"{onset * 1000.0 / rate:F2} ms";
        sb.AppendLine($"| {r.Tag} | n1/n2 见 wav | {ss} | `{r.Word}` | {onsetTxt} | " +
                      $"{Rms(r.Result.Samples, ss, Ms(20, rate)):F5} | " +
                      $"{Rms(r.Result.Samples, ss, Ms(50, rate)):F5} | " +
                      $"{Rms(r.Result.Samples, ss, Ms(headMs, rate)):F5} | " +
                      $"{Rms(r.Result.Samples, ss + Ms(80, rate), Ms(720, rate)):F5} | " +
                      $"{xc.Corr:F5}（lag {xc.Lag * 1000.0 / rate:F2} ms） |");
    }

    static void Env(StringBuilder sb, Case r, int rate) {
        sb.Append($"| {r.Tag} |");
        for (int i = 0; i < 12; i++)
            sb.Append($" {Rms(r.Result.Samples, r.StartSample + Ms(i * 10, rate), Ms(10, rate)):F5} |");
        sb.AppendLine();
    }

    static IEnumerable<string> PickLines(string stderr, params string[] needles) {
        foreach (string line in stderr.Split('\n')) {
            string t = line.Trim();
            if (t.Length == 0) continue;
            foreach (string n in needles)
                if (t.Contains(n, StringComparison.Ordinal)) { yield return t; break; }
        }
    }

    static void WriteTable(string path, string[] rows, bool bind = true) {
        var sb = new StringBuilder();
        sb.AppendLine("#!oulive-table 1");
        sb.AppendLine("# K6 S5 诊断仪器表（UTF-8）");
        sb.AppendLine();
        if (bind) {
            sb.AppendLine("[bind]");
            sb.AppendLine("cc = 20");
            sb.AppendLine("cc-mode = linear");
            sb.AppendLine();
        }
        sb.AppendLine("[table]");
        foreach (string r in rows) sb.AppendLine(r);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }
}
