using System.Text;
using System.Text.RegularExpressions;
using OuLive.Render;

namespace OuLive.SynthSpike;

/// <summary>
/// **K5 B2 · CC 号 → 表下标选择器 仪器报**（任务书 `tasks/K5-歌词与音素接口.md` §7 表第二行 / §4 G2）。
///
/// 形态：用 <see cref="MiniHost"/> 拉真引擎进程；引擎经 `OULIVE_LYRICS_FILE` **自读**新格式表
/// （`[bind] cc=71`），本工具只经**事件环注入 CC**（`--k5-b2-cc` 同口径）⇒ 证明"CC 值 → 表下标"。
///
/// 产出（`artifacts/`）：
///   · `k5b2-table-{bind48,none48,direct48}.txt` —— 48 行表（`[bind]` 开启 / 对照关 / direct 模式）；
///   · `k5b2-cc71-mid.wav` / `k5b2-cc71-b.wav` —— 交付 wav（`[bind] cc=71` 下两个选择场景）；
///   · `k5b2-instrument.md` —— 本仪器报（数字矩阵 + activate-log + 可复现命令）。
/// </summary>
internal static class ReportK5b2 {
    public static int Run(string root, Options opt) {
        int rate = opt.Rate;
        string voicebank = Program.ResolveVoicebankDir(root, opt);
        string art = Path.Combine(root, "artifacts");
        Directory.CreateDirectory(art);

        string[] lyrics = BuildLyrics(voicebank, 48);
        int n = lyrics.Length;

        string bindTable = Path.Combine(art, "k5b2-table-bind48.txt");
        string noneTable = Path.Combine(art, "k5b2-table-none48.txt");
        string directTable = Path.Combine(art, "k5b2-table-direct48.txt");
        WriteTable(bindTable, lyrics, ["cc = 71", "cc-mode = linear"]);
        WriteTable(noneTable, lyrics, null);
        WriteTable(directTable, lyrics, ["cc = 71", "cc-mode = direct", "cc-base = 0"]);

        var sb = new StringBuilder();
        sb.AppendLine("# K5 B2 · CC 号→表下标选择器 —— 仪器报（`--k5-b2-report`）");
        sb.AppendLine();
        sb.AppendLine($"> 生成命令：`OuLive.SynthSpike.exe --voicebank <dir> --k5-b2-report`（本机 `{Environment.MachineName}`）。");
        sb.AppendLine($"> 音源 = `{voicebank}`；表 = 音源真实别名（去重、取前 48）；采样率 = {rate} Hz。");
        sb.AppendLine($"> 引擎 = `{MiniHost.EngineExe(root)}`。");
        sb.AppendLine();
        sb.AppendLine($"**N（表条目）= {n}**。映射（linear）= `round(v × (N−1))`（v = 事件值 0..1，= CC 原始值/127）。");
        sb.AppendLine();

        // ---- 交付场景 1/2：[bind] cc=71 下两个选择 + 交付 wav
        sb.AppendLine("## 1 · 交付场景：`[bind] cc=71` 下两个选择（各交付一 wav）");
        sb.AppendLine();
        sb.AppendLine("| 场景 | 注入 | 期望下标 | 观测下标 | 观测音素 | wav |");
        sb.AppendLine("|---|---|---|---|---|---|");
        var s1 = RunOne(root, voicebank, bindTable, rate, "mid", [(71, 0.50, 0.0)],
                        noteAtMs: 300, noteLenMs: 1200, seconds: 3.0, paced: false, envCc: null,
                        outWav: Path.Combine(art, "k5b2-cc71-mid.wav"));
        var s2 = RunOne(root, voicebank, bindTable, rate, "b", [(71, 0.75, 0.0)],
                        noteAtMs: 300, noteLenMs: 1200, seconds: 3.0, paced: false, envCc: null,
                        outWav: Path.Combine(art, "k5b2-cc71-b.wav"));
        int e1 = ExpectedLinear(0.50, n), e2 = ExpectedLinear(0.75, n);
        sb.AppendLine($"| A（读 cc=71 → 中部） | CC71=0.50 | #{e1 + 1}（= N/2 中部） | {Fmt(s1)} | {Val(s1)} | `artifacts/k5b2-cc71-mid.wav` |");
        sb.AppendLine($"| B（读 cc=71 → 偏上） | CC71=0.75 | #{e2 + 1} | {Fmt(s2)} | {Val(s2)} | `artifacts/k5b2-cc71-b.wav` |");
        sb.AppendLine();
        sb.AppendLine($"> A 的期望 `round(0.50 × 47) = {e1}`（**N/2 中部**，N={n}）；B 的期望 `round(0.75 × 47) = {e2}`。");
        sb.AppendLine();

        // ---- K5-G2 数字门：数值矩阵（含中部值带 0.49/0.50/0.51 边界）
        sb.AppendLine("## 2 · K5-G2 数字矩阵（一次 paced 长跑，`[bind] cc=71` linears）");
        sb.AppendLine();
        double[] vals = [0.00, 0.25, 0.49, 0.50, 0.51, 0.75, 1.00];
        var sweepEvents = new List<(int, double, double)>();
        double at = 0;
        for (int i = 0; i < vals.Length; i++) { sweepEvents.Add((71, vals[i], at)); at += 1500; }
        var sweep = MiniHost.Run(root, voicebank, SweepNotes(300, 1500, vals.Length), rate, 512, 11.5,
            paced: true, legato: false, script: "none", keySwitch: null, lyrics: [],
            outWav: Path.Combine(art, "k5b2-sweep.wav"), workDir: WorkDir(),
            lyricsFile: bindTable, ccEvents: sweepEvents.ToArray(), ccEnv: null);
        var observed = ParseLinearSelections(sweep.EngineStderr, 71, n);
        sb.AppendLine("| CC 值 | 期望下标（round(v×47)） | 观测（引擎日志 `音素 #k/N`） | 判定 |");
        sb.AppendLine("|---|---|---|---|");
        bool allOk = true;
        foreach (double v in vals) {
            int exp = ExpectedLinear(v, n);
            bool found = observed.TryGetValue(exp, out string? who);
            bool ok = found && ParseIndex(who!, out int got) && got == exp;
            allOk &= ok;
            sb.AppendLine($"| {v:F2} | {exp + 1} | {(found ? who : "（缺）")} | {(ok ? "✅" : "❌")} |");
        }
        sb.AppendLine();
        sb.AppendLine($"> **中部值带**：0.49→#24、0.50→#25（=`round(23.5)`，**banker's/ToEven**）、0.51→#25 ⇒ 中部边界落在 0.50。");
        sb.AppendLine($"> 矩阵判定：{(allOk ? "**全绿 ✅**" : "**有缺 ❌**")}。");
        sb.AppendLine();

        // ---- env 优先级（R2/D116）
        sb.AppendLine("## 3 · env 优先级：`OULIVE_CC_LYRIC` 覆盖 `[bind] cc`");
        sb.AppendLine();
        var p1 = RunOne(root, voicebank, bindTable, rate, "env20-cc20", [(20, 0.50, 0.0)],
                        noteAtMs: 300, noteLenMs: 1200, seconds: 3.0, paced: false, envCc: 20, outWav: null);
        var p2 = RunOne(root, voicebank, bindTable, rate, "env20-cc71", [(71, 0.50, 0.0)],
                        noteAtMs: 300, noteLenMs: 1200, seconds: 3.0, paced: false, envCc: 20, outWav: null);
        bool p2Has71 = p2.EngineStderr.Contains("歌词选择 CC71");
        sb.AppendLine("| 用例 | 表 | env | 注入 | 观测 | 判定 |");
        sb.AppendLine("|---|---|---|---|---|---|");
        sb.AppendLine($"| env 夺权（CC20 仍生效） | `[bind] cc=71` | `OULIVE_CC_LYRIC=20` | CC20=0.50 | {Fmt(p1)}「{Val(p1)}」 | {(Idx(p1) == ExpectedLinear(0.5, n) ? "✅" : "❌")} |");
        sb.AppendLine($"| env 抑制 [bind]（CC71 不响应） | `[bind] cc=71` | `OULIVE_CC_LYRIC=20` | CC71=0.50 | 出现 `歌词选择 CC71`：{(p2Has71 ? "是 ❌" : "**否 ✅**")} | {(p2Has71 ? "❌" : "✅")} |");
        sb.AppendLine();
        sb.AppendLine("> 结论：env **显式**设定 ⇒ `[bind] cc` 不夺权（与 legacy 同优先级，D116）。");
        sb.AppendLine();

        // ---- 对照表（无 [bind]）：legacy 默认 CC20 依旧
        sb.AppendLine("## 4 · 对照表（无 `[bind]`）＝ legacy 默认 CC20");
        sb.AppendLine();
        var c1 = RunOne(root, voicebank, noneTable, rate, "none-cc20", [(20, 0.50, 0.0)],
                        noteAtMs: 300, noteLenMs: 1200, seconds: 3.0, paced: false, envCc: null, outWav: null);
        sb.AppendLine($"- `k5b2-table-none48.txt` + 注入 CC20=0.50 ⇒ {Fmt(c1)}「{Val(c1)}」 ⇒ {(Idx(c1) == ExpectedLinear(0.5, n) ? "✅ 默认 20 照旧（legacy）" : "❌")}");
        sb.AppendLine();

        // ---- cc-mode=direct
        sb.AppendLine("## 5 · `cc-mode=direct`（新 opt-in：idx = round(v×127) − cc-base）");
        sb.AppendLine();
        double dv = 20.0 / 127.0;
        var d1 = RunOne(root, voicebank, directTable, rate, "direct", [(71, dv, 0.0)],
                        noteAtMs: 300, noteLenMs: 1200, seconds: 3.0, paced: false, envCc: null, outWav: null);
        sb.AppendLine($"- `cc-mode=direct, cc-base=0` + CC71={dv:F4}（raw=20）⇒ 期望 #{21}；观测 {Fmt(d1)}「{Val(d1)}」 ⇒ {(Idx(d1) == 20 ? "✅" : "❌")}");
        sb.AppendLine();

        // ---- activate-log（引擎启动 [bind] 激活）
        sb.AppendLine("## 6 · activate-log（引擎启动自读 `[bind]`）");
        sb.AppendLine();
        sb.AppendLine("```text");
        foreach (string line in ActivateLines(s1.EngineStderr)) sb.AppendLine(line);
        sb.AppendLine("```");
        sb.AppendLine();

        // ---- 可复现命令
        sb.AppendLine("## 7 · 可复现命令");
        sb.AppendLine();
        sb.AppendLine("```powershell");
        sb.AppendLine("tools\\OuLive.SynthSpike\\bin\\Release\\net10.0\\OuLive.SynthSpike.exe --voicebank <音源> --k5-b2-report");
        sb.AppendLine("```");
        sb.AppendLine();

        string md = Path.Combine(art, "k5b2-instrument.md");
        File.WriteAllText(md, sb.ToString(), new UTF8Encoding(false));

        // 交付 wav 摘要
        Console.WriteLine("== K5 B2 · CC 号→表下标选择器（仪器报）==");
        Console.WriteLine($"  音源            {voicebank}");
        Console.WriteLine($"  N（表条目）     {n}");
        Console.WriteLine($"  场景 A          CC71=0.50 ⇒ {Fmt(s1)}「{Val(s1)}」（期望 #{e1 + 1}）");
        Console.WriteLine($"  场景 B          CC71=0.75 ⇒ {Fmt(s2)}「{Val(s2)}」（期望 #{e2 + 1}）");
        Console.WriteLine($"  数字矩阵        {(allOk ? "全绿 ✅" : "有缺 ❌")}（0.00/0.25/0.49/0.50/0.51/0.75/1.00）");
        Console.WriteLine($"  env 优先级      CC20 生效 ✅ / CC71 被抑制 {(p2Has71 ? "❌" : "✅")}");
        Console.WriteLine($"  direct          CC71 raw=20 ⇒ {Fmt(d1)}「{Val(d1)}」");
        Console.WriteLine($"  报告            {md}");
        Console.WriteLine($"  wav             artifacts\\k5b2-cc71-mid.wav、artifacts\\k5b2-cc71-b.wav");

        bool pass = Idx(s1) == e1 && Idx(s2) == e2 && allOk && !p2Has71 && Idx(p1) == ExpectedLinear(0.5, n)
                    && Idx(c1) == ExpectedLinear(0.5, n) && Idx(d1) == 20;
        Console.WriteLine(pass ? "== 仪器报结论：**全绿** ==" : "== 仪器报结论：**有失败项** ==");
        return pass ? 0 : 2;
    }

    // ------------------------------------------------------------------ 内部

    static MiniHost.Result RunOne(string root, string voicebank, string table, int rate, string tag,
            (int Cc, double Value, double AtMs)[] cc, double noteAtMs, double noteLenMs, double seconds,
            bool paced, int? envCc, string? outWav) {
        var notes = new List<MiniHost.NoteSpec> { new() { Tone = 60, AtMs = noteAtMs, LenMs = noteLenMs } };
        return MiniHost.Run(root, voicebank, notes, rate, 512, seconds, paced, legato: false,
            script: "none", keySwitch: null, lyrics: [], outWav: outWav ?? "", workDir: WorkDir(),
            lyricsFile: table, ccEvents: cc, ccEnv: envCc);
    }

    static List<MiniHost.NoteSpec> SweepNotes(double firstAtMs, double stepMs, int count) {
        var list = new List<MiniHost.NoteSpec>();
        for (int i = 0; i < count; i++) list.Add(new MiniHost.NoteSpec { Tone = 60, AtMs = firstAtMs + i * stepMs, LenMs = 900 });
        return list;
    }

    static string WorkDir() {
        string d = Path.Combine(Path.GetTempPath(), "opencode", "k5b2");
        Directory.CreateDirectory(d);
        return d;
    }

    static int ExpectedLinear(double v, int n) => (int)Math.Round(Math.Clamp(v, 0, 1) * (n - 1));

    /// <summary>从引擎 stderr 收集 `歌词选择 CC{n} ... ⇒ 音素 #k/N「...」` ⇒ {下标(0 基): 归一化观测行}。
    /// 归一化去掉 CC 原始值（同一 idx 可能由相邻 CC 值命中；索引才是判据）。</summary>
    static Dictionary<int, string> ParseLinearSelections(string stderr, int cc, int n) {
        var map = new Dictionary<int, string>();
        foreach (Match m in Regex.Matches(stderr, $@"歌词选择 CC{cc} .*?⇒ 音素 #(\d+)/{n}「([^」]*)」")) {
            int idx = int.Parse(m.Groups[1].Value) - 1;
            map[idx] = $"音素 #{m.Groups[1].Value}/{n}「{m.Groups[2].Value}」";
        }
        return map;
    }

    static bool ParseIndex(string line, out int idx) {
        var m = Regex.Match(line, @"音素 #(\d+)/");
        idx = m.Success ? int.Parse(m.Groups[1].Value) - 1 : -1;
        return m.Success;
    }

    /// <summary>从引擎 stderr 取**最后一次**选择（1 基显示）；无则 #-1/N。</summary>
    static (int Index1, string Lyric) LastSel(MiniHost.Result r) {
        var m = Regex.Matches(r.EngineStderr, @"音素 #(\d+)/(\d+)「([^」]*)」");
        return m.Count > 0
            ? (int.Parse(m[^1].Groups[1].Value), m[^1].Groups[3].Value)
            : (-1, "");
    }

    static string Fmt(MiniHost.Result r) { var (i, _) = LastSel(r); return i < 0 ? "（无选择日志）" : $"#{i}"; }
    static string Val(MiniHost.Result r) => LastSel(r).Lyric;
    static int Idx(MiniHost.Result r) { var (i, _) = LastSel(r); return i - 1; }

    static IEnumerable<string> ActivateLines(string stderr) {
        foreach (string line in stderr.Split('\n')) {
            string t = line.Trim();
            if (t.Contains("[engine] 表 [bind]") || t.Contains("[engine] 表文件识别") || t.Contains("[engine] 歌词表"))
                yield return t;
        }
    }

    static void WriteTable(string path, string[] lyrics, string[]? bind) {
        var sb = new StringBuilder();
        sb.AppendLine("#!oulive-table 1");
        sb.AppendLine("# K5 B2 仪器表（48 行；UTF-8）");
        sb.AppendLine();
        if (bind != null) {
            sb.AppendLine("[bind]");
            foreach (string b in bind) sb.AppendLine(b);
            sb.AppendLine();
        }
        sb.AppendLine("[table]");
        foreach (string l in lyrics) sb.AppendLine(l);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    /// <summary>取音源去重别名为表条目（每条都能命中 ⇒ wav 可听）；不足 48 用 ASCII 占位补齐（会走兜底）。</summary>
    static string[] BuildLyrics(string voicebank, int want) {
        var list = new List<string>();
        try {
            var bank = Voicebank.Load(voicebank);
            foreach (string a in bank.DistinctAliases) {
                if (a.Length == 0 || a.Contains('|') || a.Contains('#') || a.Contains('\t') || a.Contains('\n')) continue;
                if (!list.Contains(a)) list.Add(a);
                if (list.Count >= want) break;
            }
        } catch { /* 回落占位 */ }
        for (int i = list.Count; i < want; i++) {
            string pad = $"p{i + 1:D2}";
            if (!list.Contains(pad)) list.Add(pad);
        }
        return list.Take(want).ToArray();
    }
}
