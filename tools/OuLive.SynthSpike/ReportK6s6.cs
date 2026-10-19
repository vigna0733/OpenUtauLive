using System.Text;
using System.Text.RegularExpressions;
using OuLive.Render;

namespace OuLive.SynthSpike;

/// <summary>
/// **K6 §30 S6 仪器**：`--k6s6round`。
///
/// 验证两件事（不改协议、不改音路）：
///   1. `word-mode` 注册表：`sequence`（缺省）= 选择源生效一次、顺位指针 = 选中下标+1；
///      `select` = 粘滞 hold（与 S5 raw 的旧行为逐位相同）。
///   2. (vi) CC 选择日志移出渲染线程后：T（触边）场景不再出现“落点被推 512 样本”。
///
/// 表 = `a | ka | a`（合成音源），CC20=0.5 ⇒ #2 = `ka`。
/// S5 raw（`artifacts/k6s5/*.wav`）作为旧行为对照；落点从 `instrument.md` 读取。
/// </summary>
internal static class ReportK6s6 {
    sealed class Case {
        public required string Tag;
        public required int Tone;
        public required MiniHost.Result Result;
        public int StartSample = -1;
    }

    public static int Run(string root, Options opt) {
        int rate = opt.Rate;
        string voicebank = Program.ResolveVoicebankDir(root, opt);
        string art = Path.Combine(root, "artifacts", "k6s6");
        string s5 = Path.Combine(root, "artifacts", "k6s5");
        Directory.CreateDirectory(art);
        string work = Path.Combine(Path.GetTempPath(), "opencode", "k6s6");
        Directory.CreateDirectory(work);

        string tableSeq = Path.Combine(art, "k6s6-table-seq.txt");
        string tableSelect = Path.Combine(art, "k6s6-table-select.txt");
        string tableDefault = Path.Combine(art, "k6s6-table-default.txt");
        string tableSeq4 = Path.Combine(art, "k6s6-table-seq4.txt");
        WriteTable(tableSeq, ["a", "ka", "a"], "word-mode = sequence");
        WriteTable(tableSelect, ["a", "ka", "a"], "word-mode = select");
        WriteTable(tableDefault, ["a", "ka", "a"], null);
        WriteTable(tableSeq4, ["a", "ka", "a", "ka"], "word-mode = sequence");

        string[] mainLyrics = ["a", "ka", "a"];
        string[] fourLyrics = ["a", "ka", "a", "ka"];
        const double note1At = 300, note1Len = 600, note2At = 1000, note2Len = 1200;

        // A/B/C/D：点选音路与引擎时序锚（对照 S5 raw）
        var aSeq = Go(root, voicebank, rate, work, art, "A-seq(gap)", 62,
            [N(60, note1At, note1Len), N(62, note2At, note2Len)], tableSeq, mainLyrics,
            cc: null, fileTag: "a-seq");
        var bSeq = Go(root, voicebank, rate, work, art, "B-seq(点选 gap)", 62,
            [N(60, note1At, note1Len), N(62, note2At, note2Len)], tableSeq, mainLyrics,
            cc: [(20, 0.5, 500)], fileTag: "b-seq");
        var cRef = Go(root, voicebank, rate, work, art, "C-按住参照(无CC)", 60,
            [N(60, note1At, 2000)], tableSeq, mainLyrics, cc: null, fileTag: "c-ref");
        var cCc = Go(root, voicebank, rate, work, art, "C-按住+中途点选", 60,
            [N(60, note1At, 2000)], tableSeq, mainLyrics,
            cc: [(20, 0.5, 800)], fileTag: "c-cc");
        var dSeq = Go(root, voicebank, rate, work, art, "D-点选后单音(seq once)", 62,
            [N(62, note1At, 1200)], tableSeq, mainLyrics, cc: [(20, 0.5, 200)], fileTag: "d-seq");

        // H：同一事件、三种模式（seq / 未写字段默认 / select）
        var hSeq = Go(root, voicebank, rate, work, art, "H-seq(点选后逐音换词)", 62,
            [N(60, note1At, 800), N(62, note2At, note2Len)], tableSeq, mainLyrics,
            cc: [(20, 0.5, 200)], fileTag: "h-seq", deterministic: true);
        var hDefault = Go(root, voicebank, rate, work, art, "H-default(未写 word-mode)", 62,
            [N(60, note1At, 800), N(62, note2At, note2Len)], tableDefault, mainLyrics,
            cc: [(20, 0.5, 200)], fileTag: "h-default", deterministic: true);
        var hSel = Go(root, voicebank, rate, work, art, "H-select(粘滞 hold)", 62,
            [N(60, note1At, 800), N(62, note2At, note2Len)], tableSelect, mainLyrics,
            cc: [(20, 0.5, 200)], fileTag: "h-select", deterministic: true);
        // H3：选中 ka 后顺位继续 ⇒ ka → a → ka（证明“顺位指针 = 选中 + 1”）
        var hSeq3 = Go(root, voicebank, rate, work, art, "H-seq3(顺位继续)", 62,
            [N(60, note1At, 800), N(62, note2At, 800), N(62, 1600, 800)], tableSeq4, fourLyrics,
            cc: [(20, 0.333333, 200)], fileTag: "h-seq3", deterministic: true);

        // T：触边（n1 与 n2 起音同刻 note_off ⇒ 160 ms 长释出生效）
        var tSeq = Go(root, voicebank, rate, work, art, "T-seq(触边顺位)", 62,
            [N(60, note1At, note2At - note1At), N(62, note2At, note2Len)], tableSeq, mainLyrics,
            cc: null, fileTag: "t-seq", deterministic: true);
        var tQuiet = Go(root, voicebank, rate, work, art, "T-quiet(限流预热 + 异步日志)", 62,
            [N(60, note1At, note2At - note1At), N(62, note2At, note2Len)], tableSeq, mainLyrics,
            cc: [(20, 0.833333, 100), (20, 0.5, 500)], fileTag: "t-quiet", deterministic: true);

        // 独立全渲染参照
        string tableKa = Path.Combine(art, "k6s6-table-ka.txt");
        string tableA = Path.Combine(art, "k6s6-table-a.txt");
        WriteTable(tableKa, ["ka"], null);
        WriteTable(tableA, ["a"], null);
        var refKa = Go(root, voicebank, rate, work, art, "R-ka独立", 62,
            [N(62, note1At, 1200)], tableKa, ["ka"], cc: null, fileTag: "r-ka");
        var refA = Go(root, voicebank, rate, work, art, "R-a独立", 60,
            [N(60, note1At, 1200)], tableA, ["a"], cc: null, fileTag: "r-a");

        // ---------------- 数字 ----------------
        int headMs = 120;
        var sb = new StringBuilder();
        sb.AppendLine("# K6 §30 S6 · word-mode（sequence/select）+ (vi) 日志线程修复 仪器原始数字（`--k6s6round`）");
        sb.AppendLine();
        sb.AppendLine($"> 生成：`OuLive.SynthSpike.exe --k6s6round --voicebank <dir> --rate {rate}`（机器 `{Environment.MachineName}`）");
        sb.AppendLine($"> 音源 = `{voicebank}`；采样率 {rate} Hz；块长 512；`OULIVE_LEGATO=1`。");
        sb.AppendLine("> 表 = `a | ka | a`（合成音源）；CC20=0.5 ⇒ #2 = `ka`。");
        sb.AppendLine("> S5 raw = `artifacts/k6s5/`（旧构建产物，仅作 `select`/A/B/C/T 对照）。");
        sb.AppendLine();

        sb.AppendLine("## 1 · 取词序列（引擎 `[engine] 取词` 行；每次运行只取测量段最后 N 行）");
        sb.AppendLine();
        var hSeqWords = TailWords(hSeq, 2);
        var hDefaultWords = TailWords(hDefault, 2);   // 未写字段 ⇒ 无“取词”行（预期空）
        var hSelWords = TailWords(hSel, 2);
        var hSeq3Words = TailWords(hSeq3, 3);
        sb.AppendLine("| 场景 | word-mode | 测量段词序列 | 判定 |");
        sb.AppendLine("|---|---|---|---|");
        sb.AppendLine($"| H-seq | sequence | `{Join(hSeqWords)}` | {(Same(hSeqWords, ["ka", "a"]) ? "**ka → a：逐音换词 ✓**" : "✗")} |");
        sb.AppendLine($"| H-default | 未写（缺省 sequence） | `{Join(hDefaultWords)}`（无诊断行） | 与 H-seq 对齐样本 diff = {Diff(hDefault, hSeq, rate, 800).Count} |");
        sb.AppendLine($"| H-select | select | `{Join(hSelWords)}` | {(Same(hSelWords, ["ka", "ka"]) ? "**ka → ka：粘滞 hold ✓**" : "✗")} |");
        sb.AppendLine($"| H-seq3 | sequence | `{Join(hSeq3Words)}` | {(Same(hSeq3Words, ["ka", "a", "ka"]) ? "**ka → a → ka：顺位=选中+1 继续 ✓**" : "✗")} |");
        sb.AppendLine();

        sb.AppendLine("## 2 · 场景矩阵（首次越阈/RMS 相对引擎落点）");
        sb.AppendLine();
        sb.AppendLine("| 场景 | 落点 startSample | 首越阈 | RMS 0–20 ms | RMS 0–50 ms | RMS 0–120 ms | 与独立参照互相关 |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
        Row(sb, aSeq, refKa, rate, headMs);
        Row(sb, bSeq, refKa, rate, headMs);
        Row(sb, dSeq, refKa, rate, headMs);
        Row(sb, hSeq, refKa, rate, headMs);
        Row(sb, hDefault, refKa, rate, headMs);
        Row(sb, hSel, refKa, rate, headMs);
        Row(sb, hSeq3, refKa, rate, headMs);
        Row(sb, tSeq, refKa, rate, headMs);
        Row(sb, tQuiet, refKa, rate, headMs);
        Row(sb, refKa, refKa, rate, headMs);
        sb.AppendLine();

        sb.AppendLine("## 3 · 样本级判定");
        sb.AppendLine();
        sb.AppendLine("| # | 对比 | 区段 | 最大样本差 | 不同样本数 | 判定 |");
        sb.AppendLine("|---|---|---|---:|---:|---|");
        var diffAB = Diff(aSeq, bSeq, rate, 800);
        sb.AppendLine($"| 1 | A-seq vs B-seq（同词 ka） | n2 起 800 ms | {diffAB.Max:F8} | {diffAB.Count} | {(diffAB.Count == 0 ? "**逐位相同** ⇒ 点选音路未变" : "有差异")} |");
        var diffC = DiffFrom(cRef, cCc, (int)(800.0 * rate / 1000.0), (int)(1000.0 * rate / 1000.0));
        sb.AppendLine($"| 2 | C 按住（无 CC）vs 按住+中途点选 | CC 时刻起 1000 ms（避开释出尾） | {diffC.Max:F8} | {diffC.Count} | {(diffC.Count == 0 ? "**逐位相同** ⇒ 发声中 voice 未被重取词" : "有差异")} |");
        var diffHD = Diff(hDefault, hSeq, rate, 800);
        sb.AppendLine($"| 3 | H-default（未写字段）vs H-seq | n2 起 800 ms | {diffHD.Max:F8} | {diffHD.Count} | {(diffHD.Count == 0 ? "**逐位相同** ⇒ 缺省=sequence" : "有差异")} |");

        // S5 raw 对照（旧 hold 行为）
        var s5Starts = ReadS5Starts(Path.Combine(s5, "instrument.md"));
        AddS5Row(sb, "4", "A-seq vs S5 raw A（旧顺位）", aSeq, "A-", s5Starts,
            Path.Combine(s5, "k6s5-a-seq-gap.wav"), rate, 800);
        AddS5Row(sb, "5", "B-seq vs S5 raw B（旧点选）", bSeq, "B-", s5Starts,
            Path.Combine(s5, "k6s5-b-sel-gap.wav"), rate, 800);
        AddS5Row(sb, "6", "H-select vs S5 raw H（旧 hold）", hSel, "H-hold", s5Starts,
            Path.Combine(s5, "k6s5-h-hold-two.wav"), rate, 800);
        AddS5Row(sb, "7", "T-seq vs S5 raw T（旧触边顺位）", tSeq, "T-", s5Starts,
            Path.Combine(s5, "k6s5-t-touch-seq.wav"), rate, 800);
        AddS5Row(sb, "8", "D-seq vs S5 raw D（旧点选后单音）", dSeq, "D-", s5Starts,
            Path.Combine(s5, "k6s5-d-sel-before.wav"), rate, 800);
        var diffTQ = Diff(tSeq, tQuiet, rate, 800);
        sb.AppendLine($"| 9 | T-seq vs T-quiet（限流预热，**异步日志**） | n2 起 800 ms | {diffTQ.Max:F8} | {diffTQ.Count} | " +
                      $"{((diffTQ.Count == 0 && tSeq.StartSample == tQuiet.StartSample) ? $"**逐位相同且落点相同（{tSeq.StartSample}）⇒ (vi) 修复 ✓**" : $"有差异/落点不同（{tSeq.StartSample} vs {tQuiet.StartSample}）")} |");
        sb.AppendLine();

        sb.AppendLine("## 4 · 引擎日志（选词 + 落点）");
        sb.AppendLine();
        foreach (var r in new[] { hSeq, hDefault, hSel, hSeq3, tSeq, tQuiet }) {
            sb.AppendLine($"### {r.Tag}");
            sb.AppendLine("```text");
            foreach (string line in PickLines(r.Result.EngineStderr, "词模式", "取词", "歌词选择", "CreateVoice tone="))
                sb.AppendLine(line);
            sb.AppendLine("```");
        }

        File.WriteAllText(Path.Combine(art, "instrument.md"), sb.ToString(), new UTF8Encoding(false));

        bool pass = diffAB.Count == 0 && diffC.Count == 0 && diffHD.Count == 0
                    && Same(hSeqWords, ["ka", "a"])
                    && Same(hSelWords, ["ka", "ka"])
                    && Same(hSeq3Words, ["ka", "a", "ka"])
                    && diffTQ.Count == 0 && tSeq.StartSample == tQuiet.StartSample
                    && hSel.StartSample >= 0 && hSeq.StartSample >= 0;

        Console.WriteLine("== K6 §30 S6 · word-mode + (vi) 日志线程修复 ==");
        Console.WriteLine($"  H-seq 词序列     {Join(hSeqWords)}（期望 ka → a）");
        Console.WriteLine($"  H-select 词序列  {Join(hSelWords)}（期望 ka → ka）");
        Console.WriteLine($"  H-seq3 词序列    {Join(hSeq3Words)}（期望 ka → a → ka）");
        Console.WriteLine($"  A vs B diff      {diffAB.Count}（最大 {diffAB.Max:F8}）");
        Console.WriteLine($"  C 按住中途点选    {diffC.Count}（最大 {diffC.Max:F8}）");
        Console.WriteLine($"  H-default vs seq {diffHD.Count}（最大 {diffHD.Max:F8}）");
        Console.WriteLine($"  T-seq / T-quiet  落点 {tSeq.StartSample}/{tQuiet.StartSample}；diff {diffTQ.Count}（最大 {diffTQ.Max:F8}）");
        Console.WriteLine($"  报告             {Path.Combine(art, "instrument.md")}");
        Console.WriteLine(pass ? "== 结论：sequence=once、select=hold、T 落点不再被日志推后 ✓ =="
                              : "== 结论：存在未达标项（见 instrument.md） ==");
        return pass ? 0 : 2;
    }

    // ------------------------------------------------------------------ 场景执行

    static MiniHost.NoteSpec N(int tone, double at, double len) => new() { Tone = tone, AtMs = at, LenMs = len };

    static Case Go(string root, string voicebank, int rate, string work, string art, string tag,
                   int tone, List<MiniHost.NoteSpec> notes, string table, string[] lyrics,
                   (int Cc, double Value, double AtMs)[]? cc, string fileTag, bool deterministic = false) {
        string wav = Path.Combine(art, $"k6s6-{fileTag}.wav");
        var r = MiniHost.Run(root, voicebank, notes, rate, 512, 3.2, paced: false, legato: true,
            script: "none", keySwitch: null, lyrics: lyrics, outWav: wav, workDir: work,
            lyricsFile: table, ccEvents: cc, ccEnv: null, resetLyricsAfterWarmup: true,
            waitCommitBeforeEvents: deterministic);
        var run = new Case { Tag = tag, Tone = tone, Result = r };
        run.StartSample = LastStart(r.EngineStderr, tone);
        return run;
    }

    static int LastStart(string stderr, int tone) {
        var ms = Regex.Matches(stderr, $@"CreateVoice tone={tone} startSample=(\d+)");
        return ms.Count > 0 ? int.Parse(ms[^1].Groups[1].Value) : -1;
    }

    /// <summary>从 `[engine] 取词 …「词」` 取最后 n 个测量段词。</summary>
    static string[] TailWords(Case r, int n) {
        var all = new List<string>();
        foreach (string line in r.Result.EngineStderr.Split('\n')) {
            if (!line.Contains("取词", StringComparison.Ordinal)) continue;
            var m = Regex.Match(line, "「([^」]+)」");
            if (m.Success) all.Add(m.Groups[1].Value);
        }
        return all.Count <= n ? all.ToArray() : all.Skip(all.Count - n).ToArray();
    }

    // ------------------------------------------------------------------ 度量

    static int Ms(int ms, int rate) => (int)(ms * rate / 1000.0);
    static string Join(string[] xs) => xs.Length == 0 ? "（无）" : string.Join(" → ", xs);
    static bool Same(string[] a, string[] b) => a.Length == b.Length && a.Zip(b).All(p => p.First == p.Second);

    static double Rms(float[] x, int start, int n) {
        if (start < 0 || n <= 0 || start >= x.Length) return 0;
        n = Math.Min(n, x.Length - start);
        double s = 0;
        for (int i = 0; i < n; i++) s += (double)x[start + i] * x[start + i];
        return n > 0 ? Math.Sqrt(s / n) : 0;
    }

    static int FirstAbove(float[] x, int start, int n, double th = 0.01) {
        for (int i = 0; i < n && start + i < x.Length; i++)
            if (Math.Abs(x[start + i]) > th) return i;
        return -1;
    }

    static (double Corr, int Lag) XCorr(Case a, Case b, int headMs, int rate, int maxLagMs = 10) {
        int n = Ms(headMs, rate), maxLag = Ms(maxLagMs, rate);
        int sa = a.StartSample, sb = b.StartSample;
        if (sa < 0 || sb < 0) return (0, 0);
        double best = double.NegativeInfinity; int bestLag = 0;
        for (int lag = -maxLag; lag <= maxLag; lag++) {
            int xa = sa + Math.Max(0, lag), xb = sb + Math.Max(0, -lag), len = n - Math.Abs(lag);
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
        if (a.StartSample < 0 || b.StartSample < 0) return (double.NaN, -1);
        return DiffCore(a.Result.Samples, a.StartSample, b.Result.Samples, b.StartSample, n);
    }

    static (double Max, long Count) DiffFrom(Case a, Case b, int from, int n) {
        if (a.StartSample < 0 || b.StartSample < 0) return (double.NaN, -1);
        return DiffCore(a.Result.Samples, a.StartSample + from, b.Result.Samples, b.StartSample + from, n);
    }

    static (double Max, long Count) DiffCore(float[] a, int sa, float[] b, int sb, int n) {
        double max = 0; long count = 0;
        for (int i = 0; i < n && sa + i < a.Length && sb + i < b.Length; i++) {
            double d = Math.Abs(a[sa + i] - b[sb + i]);
            if (d > max) max = d;
            if (d > 1e-6) count++;
        }
        return (max, count);
    }

    static void Row(StringBuilder sb, Case r, Case refRun, int rate, int headMs) {
        int ss = r.StartSample;
        int onset = ss >= 0 ? FirstAbove(r.Result.Samples, ss, Ms(50, rate)) : -1;
        var xc = XCorr(r, refRun, headMs, rate);
        string onsetTxt = onset < 0 ? "（无）" : $"{onset * 1000.0 / rate:F2} ms";
        sb.AppendLine($"| {r.Tag} | {ss} | {onsetTxt} | " +
                      $"{Rms(r.Result.Samples, ss, Ms(20, rate)):F5} | " +
                      $"{Rms(r.Result.Samples, ss, Ms(50, rate)):F5} | " +
                      $"{Rms(r.Result.Samples, ss, Ms(headMs, rate)):F5} | " +
                      $"{xc.Corr:F5}（lag {xc.Lag * 1000.0 / rate:F2} ms） |");
    }

    // ------------------------------------------------------------------ S5 raw 对照

    /// <summary>从 S5 `instrument.md` 的 §1 矩阵读取各场景 n2 落点（列 4）。</summary>
    static Dictionary<string, int> ReadS5Starts(string path) {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!File.Exists(path)) return d;
        foreach (string line in File.ReadAllLines(path, Encoding.UTF8)) {
            if (!line.StartsWith("| ", StringComparison.Ordinal)) continue;
            var parts = line.Split('|');
            if (parts.Length < 5) continue;
            string tag = parts[1].Trim();
            if (!int.TryParse(parts[3].Trim(), out int start)) continue;
            foreach (string key in new[] { "A-", "B-", "D-", "H-hold", "T-" }) {
                if (tag.StartsWith(key, StringComparison.Ordinal) && !d.ContainsKey(key)) d[key] = start;
            }
        }
        return d;
    }

    static void AddS5Row(StringBuilder sb, string n, string label, Case run, string s5Key,
                         Dictionary<string, int> starts, string s5Wav, int rate, int ms) {
        if (!File.Exists(s5Wav) || !starts.TryGetValue(s5Key, out int s5Start)) {
            sb.AppendLine($"| {n} | {label} | n2 起 {ms} ms | — | — | S5 raw 缺失（跳过） |");
            return;
        }
        var (samples, sr) = WavReader.Read(s5Wav);
        if (sr != rate) {
            sb.AppendLine($"| {n} | {label} | n2 起 {ms} ms | — | — | S5 采样率 {sr} ≠ {rate}（跳过） |");
            return;
        }
        int nn = Ms(ms, rate);
        var diff = DiffCore(run.Result.Samples, run.StartSample, samples, s5Start, nn);
        sb.AppendLine($"| {n} | {label} | n2 起 {ms} ms | {diff.Max:F8} | {diff.Count} | " +
                      $"{(diff.Count == 0 ? "**逐位相同** ⇒ 旧行为未变" : "有差异")}（落点 {run.StartSample} vs {s5Start}） |");
    }

    static IEnumerable<string> PickLines(string stderr, params string[] needles) {
        foreach (string line in stderr.Split('\n')) {
            string t = line.Trim();
            if (t.Length == 0) continue;
            foreach (string n in needles)
                if (t.Contains(n, StringComparison.Ordinal)) { yield return t; break; }
        }
    }

    static void WriteTable(string path, string[] rows, string? extraBind) {
        var sb = new StringBuilder();
        sb.AppendLine("#!oulive-table 1");
        sb.AppendLine("# K6 S6 instrument table (UTF-8)");
        sb.AppendLine();
        sb.AppendLine("[bind]");
        sb.AppendLine("cc = 20");
        sb.AppendLine("cc-mode = linear");
        if (extraBind != null) sb.AppendLine(extraBind);
        sb.AppendLine();
        sb.AppendLine("[table]");
        foreach (string r in rows) sb.AppendLine(r);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }
}
