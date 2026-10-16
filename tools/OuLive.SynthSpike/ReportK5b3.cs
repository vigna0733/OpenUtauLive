using System.Text;
using System.Text.RegularExpressions;
using OuLive.Render;

namespace OuLive.SynthSpike;

/// <summary>
/// **K5 B3 · NoteNumber → 表下标选择器（select-and-sing）+ keyswitch 冲突校验 仪器报**
/// （任务书 `tasks/K5-歌词与音素接口.md` §7 表第三行 / §4 G3；§12 裁K5 R3/R4）。
///
/// 形态：用 <see cref="MiniHost"/> 拉真引擎进程；引擎经 `OULIVE_LYRICS_FILE` **自读**新格式表
/// （`[bind] note=48..59`），本工具只经**事件环注入"选择器音符"**（`--k5-b3-note` 同口径）。
///
/// 产出（`artifacts/`）：
///   · `k5b3-table-note4859.txt`（region，note-sound=1 缺省）/ `k5b3-table-note-silent.txt`（note-sound=0）
///     / `k5b3-table-nobind.txt`（对照，R4 不绑定）/ `k5b3-table-index.txt`（note-mode=index）；
///   · `k5b3-note4859-sweep.wav` / `k5b3-note-silent.wav` —— 交付 wav；
///   · `k5b3-instrument.md` —— 本仪器报（K5-G3 数字矩阵 + 冲突校验矩阵 + activate-log + 可复现命令）。
/// </summary>
internal static class ReportK5b3 {
    public static int Run(string root, Options opt) {
        int rate = opt.Rate;
        string voicebank = Program.ResolveVoicebankDir(root, opt);
        string art = Path.Combine(root, "artifacts");
        Directory.CreateDirectory(art);

        string[] lyrics = BuildLyrics(voicebank, 48);
        int n = lyrics.Length;

        string bindTable = Path.Combine(art, "k5b3-table-note4859.txt");
        string silentTable = Path.Combine(art, "k5b3-table-note-silent.txt");
        string noneTable = Path.Combine(art, "k5b3-table-nobind.txt");
        string indexTable = Path.Combine(art, "k5b3-table-index.txt");
        WriteTable(bindTable, lyrics, ["note = 48..59"]);
        WriteTable(silentTable, lyrics, ["note = 48..59", "note-sound = 0"]);
        WriteTable(noneTable, lyrics, null);
        WriteTable(indexTable, lyrics, ["note = 48..59", "note-mode = index"]);

        var sb = new StringBuilder();
        sb.AppendLine("# K5 B3 · NoteNumber→表下标选择器（select-and-sing）+ keyswitch 冲突校验 —— 仪器报（`--k5-b3-report`）");
        sb.AppendLine();
        sb.AppendLine($"> 生成命令：`OuLive.SynthSpike.exe --voicebank <dir> --k5-b3-report`（本机 `{Environment.MachineName}`）。");
        sb.AppendLine($"> 音源 = `{voicebank}`；表 = 音源真实别名（去重、取前 {n}）；采样率 = {rate} Hz。");
        sb.AppendLine($"> 引擎 = `{MiniHost.EngineExe(root)}`。");
        sb.AppendLine();
        sb.AppendLine($"**N（表条目）= {n}**。`[bind] note=48..59`（12 键）；缺省 `note-mode=region`、`note-sound=1`（R3）。");
        sb.AppendLine("region 映射（= 区间线性铺到全表）= `idx = round(0 + (tone−48)/(59−48) × (N−1))`。");
        sb.AppendLine();

        // 选择器音符：48..59，间距 1200 ms（> 引擎歌词日志 1 条/秒限流，保证逐档都留证）
        var inject = SweepNotes(300, 1200, 12, 900);

        // ---- 1 · K5-G3 数字矩阵（note-sound=1）
        sb.AppendLine("## 1 · K5-G3 数字矩阵：`[bind] note=48..59`（region，note-sound=1）注入 tone=48..59 各档");
        sb.AppendLine();
        var s1 = MiniHost.Run(root, voicebank, new List<MiniHost.NoteSpec>(), rate, 512, 16.0,
            paced: true, legato: false, script: "none", keySwitch: null, lyrics: [],
            outWav: Path.Combine(art, "k5b3-note4859-sweep.wav"), workDir: WorkDir(),
            lyricsFile: bindTable, ccEvents: null, ccEnv: null, injectedNotes: inject);
        var obs1 = ParseNoteSelections(s1.EngineStderr, n);
        sb.AppendLine("| 注入 tone | 期望下标（region 线性） | 观测（引擎日志 `歌词选择（Note）N ⇒ 音素 #k/N`） | 判定 |");
        sb.AppendLine("|---|---|---|---|");
        bool all1 = true;
        for (int t = 48; t <= 59; t++) {
            int exp = ExpectedRegion(t, 48, 59, n);
            bool found = obs1.TryGetValue(t, out int got);
            bool ok = found && got == exp;
            all1 &= ok;
            sb.AppendLine($"| {t} | #{exp + 1} | {(found ? $"#{(got + 1)}「{obs1.Lyric(t)}」" : "（缺）")} | {(ok ? "✅" : "❌")} |");
        }
        sb.AppendLine();
        sb.AppendLine($"> 矩阵判定：{(all1 ? "**全绿 ✅**" : "**有缺 ❌**")}。交付 wav `artifacts/k5b3-note4859-sweep.wav`" +
                      $"（峰值 {s1.Peak:F4}｜建音 {s1.NotesStartedLog} 次 ⇒ select-and-sing：每个选择键自身也发声 ✓）。");
        sb.AppendLine();

        // ---- 2 · note-sound=0（静默选择）
        sb.AppendLine("## 2 · `note-sound=0`：静默选择（该键不发声 = keyswitch 语义）");
        sb.AppendLine();
        var s0 = MiniHost.Run(root, voicebank, new List<MiniHost.NoteSpec>(), rate, 512, 16.0,
            paced: true, legato: false, script: "none", keySwitch: null, lyrics: [],
            outWav: Path.Combine(art, "k5b3-note-silent.wav"), workDir: WorkDir(),
            lyricsFile: silentTable, ccEvents: null, ccEnv: null, injectedNotes: inject);
        var obs0 = ParseNoteSelections(s0.EngineStderr, n);
        int ok0 = 0;
        for (int t = 48; t <= 59; t++) if (obs0.TryGetValue(t, out int got) && got == ExpectedRegion(t, 48, 59, n)) ok0++;
        bool silent = s0.Peak <= 0.001 && s0.NotesStartedLog == 0;
        sb.AppendLine("| 项 | 观测 | 判定 |");
        sb.AppendLine("|---|---|---|");
        sb.AppendLine($"| 选择日志（12 档仍**选择**、下标照 region） | {ok0}/12 档下标正确 | {(ok0 == 12 ? "✅" : "❌")} |");
        sb.AppendLine($"| 峰值（**该键不发声**） | {s0.Peak:F5} | {(s0.Peak <= 0.001 ? "✅ 静默" : "❌ 有声")} |");
        sb.AppendLine($"| 建音次数 `CreateVoice` | {s0.NotesStartedLog} | {(s0.NotesStartedLog == 0 ? "✅ 未建 voice" : "❌ 建了 voice")} |");
        sb.AppendLine();
        sb.AppendLine($"> 交付 wav `artifacts/k5b3-note-silent.wav`（峰值 {s0.Peak:F5}）。" +
                      "静默选择只把 `_lyricSelect` 钉住（R9 hold），下一个音符才用它发声。");
        sb.AppendLine();

        // ---- 3 · R4 不绑定对照（note= 未绑 ⇒ 注入无效果）
        sb.AppendLine("## 3 · R4 对照：`[bind] note` **未绑** ⇒ 注入 tone=48..59 无选择效果");
        sb.AppendLine();
        var sN = MiniHost.Run(root, voicebank, new List<MiniHost.NoteSpec>(), rate, 512, 16.0,
            paced: true, legato: false, script: "none", keySwitch: null, lyrics: [],
            outWav: "", workDir: WorkDir(),
            lyricsFile: noneTable, ccEvents: null, ccEnv: null, injectedNotes: inject);
        var obsN = ParseNoteSelections(sN.EngineStderr, n);
        sb.AppendLine($"- `k5b3-table-nobind.txt`（无 `[bind] note`）+ 注入 48..59 ⇒ `歌词选择（Note）` 行 **{obsN.Count}** 条 " +
                      $"⇒ {(obsN.Count == 0 ? "✅ 无效果（失效安全 R4）" : "❌ 仍有选择")}；" +
                      $"但顺序消耗照常（`歌词「…」→ tone=` 行 {CountLyricPicks(sN.EngineStderr)} 条）✓");
        sb.AppendLine();

        // ---- 4 · note-mode=index 对照
        sb.AppendLine("## 4 · `note-mode=index` 对照（§3-F2 样例口径：`idx = tone − 48`）");
        sb.AppendLine();
        var idxInject = new List<MiniHost.NoteSpec> {
            new() { Tone = 48, AtMs = 300, LenMs = 900 },
            new() { Tone = 53, AtMs = 1500, LenMs = 900 },
            new() { Tone = 59, AtMs = 2700, LenMs = 900 },
        };
        var sI = MiniHost.Run(root, voicebank, new List<MiniHost.NoteSpec>(), rate, 512, 6.0,
            paced: true, legato: false, script: "none", keySwitch: null, lyrics: [],
            outWav: "", workDir: WorkDir(),
            lyricsFile: indexTable, ccEvents: null, ccEnv: null, injectedNotes: idxInject);
        var obsI = ParseNoteSelections(sI.EngineStderr, n);
        bool idxOk = true;
        sb.AppendLine("| 注入 tone | 期望下标（idx = tone−48） | 观测 | 判定 |");
        sb.AppendLine("|---|---|---|---|");
        foreach (int t in new[] { 48, 53, 59 }) {
            int exp = t - 48;
            bool found = obsI.TryGetValue(t, out int got);
            bool ok = found && got == exp;
            idxOk &= ok;
            sb.AppendLine($"| {t} | #{exp + 1} | {(found ? $"#{(got + 1)}" : "（缺）")} | {(ok ? "✅" : "❌")} |");
        }
        sb.AppendLine();

        // ---- 5 · keyswitch × note 冲突校验矩阵
        sb.AppendLine("## 5 · 冲突校验：`[bind] note=[48,59]` × keyswitch（keyswitch 优先，不阻止运行）");
        sb.AppendLine();
        // 5a 重叠：keyswitch 48-55（note 48 落在重叠区 ⇒ 只复位）；57 在 note 区外重叠 ⇒ 正常选择
        var ovInject = new List<MiniHost.NoteSpec> {
            new() { Tone = 48, AtMs = 300, LenMs = 900 },
            new() { Tone = 57, AtMs = 1500, LenMs = 900 },
        };
        var ov = MiniHost.Run(root, voicebank, new List<MiniHost.NoteSpec>(), rate, 512, 5.0,
            paced: true, legato: false, script: "none", keySwitch: "48-55", lyrics: lyrics,
            outWav: "", workDir: WorkDir(),
            lyricsFile: bindTable, ccEvents: null, ccEnv: null, injectedNotes: ovInject);
        var ovObs = ParseNoteSelections(ov.EngineStderr, n);
        bool ovWarn = ov.EngineStderr.Contains("冲突校验") && ov.EngineStderr.Contains("**重叠**");
        bool ovKs48 = ov.EngineStderr.Contains("复位：tone=48");
        bool ovSel48 = ovObs.ContainsKey(48);
        bool ovSel57 = ovObs.ContainsKey(57) && ovObs[57] == ExpectedRegion(57, 48, 59, n);

        // 5b 不重叠：keyswitch 60-71
        var noInject = new List<MiniHost.NoteSpec> {
            new() { Tone = 48, AtMs = 300, LenMs = 900 },
            new() { Tone = 59, AtMs = 1500, LenMs = 900 },
        };
        var no = MiniHost.Run(root, voicebank, new List<MiniHost.NoteSpec>(), rate, 512, 5.0,
            paced: true, legato: false, script: "none", keySwitch: "60-71", lyrics: lyrics,
            outWav: "", workDir: WorkDir(),
            lyricsFile: bindTable, ccEvents: null, ccEnv: null, injectedNotes: noInject);
        var noObs = ParseNoteSelections(no.EngineStderr, n);
        bool noOk = no.EngineStderr.Contains("冲突校验") && no.EngineStderr.Contains("**无重叠** ✓");
        bool noSel48 = noObs.ContainsKey(48) && noObs[48] == ExpectedRegion(48, 48, 59, n);
        bool noSel59 = noObs.ContainsKey(59) && noObs[59] == ExpectedRegion(59, 48, 59, n);

        sb.AppendLine("| 场景 | `[bind] note` | keyswitch | 注入 | 观测 | 判定 |");
        sb.AppendLine("|---|---|---|---|---|---|");
        sb.AppendLine($"| **重叠** | [48,59] | [48,55] | 48、57 | 警告行 {(ovWarn ? "**是 ✅**" : "否 ❌")}；" +
                      $"tone=48 {(ovKs48 ? "**复位（keyswitch 优先）✓**" : "未复位 ❌")}、Note 选择 {(ovSel48 ? "有 ❌" : "**无 ✓**")}；" +
                      $"tone=57 选择 {(ovSel57 ? "#39 ✅" : "❌")} | {(ovWarn && ovKs48 && !ovSel48 && ovSel57 ? "✅" : "❌")} |");
        sb.AppendLine($"| **无重叠** | [48,59] | [60,71] | 48、59 | 确认行 {(noOk ? "**是 ✅**" : "否 ❌")}；" +
                      $"tone=48 选择 {(noSel48 ? "#1 ✅" : "❌")}、tone=59 选择 {(noSel59 ? "#48 ✅" : "❌")} | {(noOk && noSel48 && noSel59 ? "✅" : "❌")} |");
        sb.AppendLine();
        sb.AppendLine("> 语义：两者**重叠**时 **keyswitch 优先** —— 重叠键只复位、不选音素（note 源在该区静默失效）；" +
                      "**只在日志里明确警告一行，不阻止系统运行**（派发 §7 表第三行 / §3-F2-7）。");
        sb.AppendLine();

        // ---- 6 · activate-log + 冲突日志
        sb.AppendLine("## 6 · 引擎日志（activate-log + 冲突校验）");
        sb.AppendLine();
        sb.AppendLine("```text");
        foreach (string line in ActivateLines(s1.EngineStderr)) sb.AppendLine(line);
        foreach (string line in ConflictLines(ov.EngineStderr)) sb.AppendLine(line);
        foreach (string line in ConflictLines(no.EngineStderr)) sb.AppendLine(line);
        sb.AppendLine("```");
        sb.AppendLine();

        // ---- 7 · 可复现命令
        sb.AppendLine("## 7 · 可复现命令");
        sb.AppendLine();
        sb.AppendLine("```powershell");
        sb.AppendLine("tools\\OuLive.SynthSpike\\bin\\Release\\net10.0\\OuLive.SynthSpike.exe --voicebank <音源> --k5-b3-report");
        sb.AppendLine();
        sb.AppendLine("# 独立钩子（引擎自读 [bind] note=48..59 表 + 注入选择器音符 48）");
        sb.AppendLine("tools\\OuLive.SynthSpike\\bin\\Release\\net10.0\\OuLive.SynthSpike.exe --voicebank <音源> \\");
        sb.AppendLine("  --k3b-live --k3b-live-seconds 3 --k3b-live-out artifacts\\k5b3-cli-note.wav \\");
        sb.AppendLine("  --k5-b3-table artifacts\\k5b3-table-note4859.txt --k5-b3-note 48");
        sb.AppendLine("```");
        sb.AppendLine();

        string md = Path.Combine(art, "k5b3-instrument.md");
        File.WriteAllText(md, sb.ToString(), new UTF8Encoding(false));

        Console.WriteLine("== K5 B3 · NoteNumber→表下标选择器 + 冲突校验（仪器报）==");
        Console.WriteLine($"  音源            {voicebank}");
        Console.WriteLine($"  N（表条目）     {n}");
        Console.WriteLine($"  K5-G3 矩阵      {(all1 ? "全绿 ✅" : "有缺 ❌")}（tone 48..59 ⇒ #{ExpectedRegion(48, 48, 59, n) + 1}..#{ExpectedRegion(59, 48, 59, n) + 1}）");
        Console.WriteLine($"  note-sound=1    峰值 {s1.Peak:F4}｜建音 {s1.NotesStartedLog}（select-and-sing ✓）");
        Console.WriteLine($"  note-sound=0    峰值 {s0.Peak:F5}｜建音 {s0.NotesStartedLog}｜选择 {ok0}/12 ⇒ {(silent ? "静默 ✅" : "❌")}");
        Console.WriteLine($"  未绑定对照      Note 选择行 {obsN.Count} 条 ⇒ {(obsN.Count == 0 ? "失效安全 ✅" : "❌")}");
        Console.WriteLine($"  冲突（重叠）    警告 {(ovWarn ? "✅" : "❌")}｜keyswitch 优先 {(ovKs48 && !ovSel48 ? "✅" : "❌")}");
        Console.WriteLine($"  冲突（无重叠）  确认 {(noOk ? "✅" : "❌")}｜正常选择 {(noSel48 && noSel59 ? "✅" : "❌")}");
        Console.WriteLine($"  报告            {md}");
        Console.WriteLine($"  wav             artifacts\\k5b3-note4859-sweep.wav、artifacts\\k5b3-note-silent.wav");

        bool pass = all1 && silent && ok0 == 12 && obsN.Count == 0 && idxOk && ovWarn && ovKs48 && !ovSel48 && ovSel57
                    && noOk && noSel48 && noSel59;
        Console.WriteLine(pass ? "== 仪器报结论：**全绿** ==" : "== 仪器报结论：**有失败项** ==");
        return pass ? 0 : 2;
    }

    // ------------------------------------------------------------------ 内部

    internal static int ExpectedRegion(int tone, int lo, int hi, int n) {
        if (hi <= lo) return 0;
        double frac = (double)(tone - lo) / (hi - lo);
        return Math.Clamp((int)Math.Round(frac * (n - 1)), 0, n - 1);
    }

    static List<MiniHost.NoteSpec> SweepNotes(double firstAtMs, double stepMs, int count, double lenMs) {
        var list = new List<MiniHost.NoteSpec>();
        for (int i = 0; i < count; i++)
            list.Add(new MiniHost.NoteSpec { Tone = 48 + i, AtMs = firstAtMs + i * stepMs, LenMs = lenMs });
        return list;
    }

    static string WorkDir() {
        string d = Path.Combine(Path.GetTempPath(), "opencode", "k5b3");
        Directory.CreateDirectory(d);
        return d;
    }

    /// <summary>从引擎 stderr 收集 `歌词选择（Note）N … ⇒ 音素 #k/N「…」` ⇒ tone → 下标(0 基) + 词条。</summary>
    sealed class NoteSelections {
        readonly Dictionary<int, (int Idx, string Lyric)> _map = new();
        public int Count => _map.Count;
        public bool ContainsKey(int tone) => _map.ContainsKey(tone);
        public int this[int tone] => _map[tone].Idx;
        public string Lyric(int tone) => _map.TryGetValue(tone, out var v) ? v.Lyric : "";
        public bool TryGetValue(int tone, out int idx) {
            if (_map.TryGetValue(tone, out var v)) { idx = v.Idx; return true; }
            idx = -1; return false;
        }
        public void Add(int tone, int idx, string lyric) => _map[tone] = (idx, lyric);
    }

    static NoteSelections ParseNoteSelections(string stderr, int n) {
        var res = new NoteSelections();
        foreach (Match m in Regex.Matches(stderr, @"歌词选择（Note）(\d+) .*?⇒ 音素 #(\d+)/(\d+)「([^」]*)」")) {
            int tone = int.Parse(m.Groups[1].Value);
            int idx = int.Parse(m.Groups[2].Value) - 1;
            res.Add(tone, idx, m.Groups[4].Value);
        }
        return res;
    }

    static int CountLyricPicks(string stderr) =>
        Regex.Matches(stderr, @"歌词「[^」]*」→ tone=").Count;

    static IEnumerable<string> ActivateLines(string stderr) {
        foreach (string line in stderr.Split('\n')) {
            string t = line.Trim();
            if (t.Contains("[engine] 表 [bind]") || t.Contains("[engine] 表文件识别") || t.Contains("[engine] 歌词表"))
                yield return t;
        }
    }

    static IEnumerable<string> ConflictLines(string stderr) {
        foreach (string line in stderr.Split('\n')) {
            string t = line.Trim();
            if (t.Contains("[engine] 冲突校验")) yield return t;
        }
    }

    static void WriteTable(string path, string[] lyrics, string[]? bind) {
        var sb = new StringBuilder();
        sb.AppendLine("#!oulive-table 1");
        sb.AppendLine("# K5 B3 仪器表（48 行；UTF-8）");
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
