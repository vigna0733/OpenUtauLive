namespace OuLive.Engine;

/// <summary>
/// **K5 B1 · F1 表文件格式的"新格式"解析器**（表头 <c>#!oulive-table 1</c>）。
///
/// 设计来源：<c>tasks/K5-歌词与音素接口.md</c> §12 裁定（R1/R2/R5/R7/R11）与
/// <c>artifacts/k5-design-proposal.md</c> §3-F1 / §5.1-B1。
///
/// **铁律（G5 旧输入不变锚）**：本类**只在检测到新表头时**被调用 ——
/// 没有表头的文件一律走 <see cref="Program"/> 里的 legacy 裸列表解析（一字未改）。
/// 因此新格式是**完全 opt-in**：旧 <c>lyrics.txt</c> / 旧 <c>OULIVE_LYRICS</c> 的取词与日志逐字节不变。
///
/// 段落（本批语义）：
///   · <c>[meta]</c>（可选，仅记录；<c>voicebank</c> 只打印、不改运行时音源 —— R11/R-30）
///   · <c>[bind]</c>（可选，**解析存储**进 <see cref="TableFile.Bind"/>；B2 才接线 —— R2；
///     K6 S6 起含 <c>word-mode=sequence|select</c>，由 <c>EngineHost.ApplyBindRegistry</c> 执行）
///   · <c>[table]</c>（可选，缺省 = 空表）：每行 = 一歌词条目，第一列 = 歌词文本；
///     其余 <c>|</c> 分列 = metadata（**本批不做 alias→oto 显式映射** —— R7）
/// </summary>
public static class TableLoader {
    /// <summary>新格式表头的魔数（<c>#!oulive-table</c>；后跟版本号）。</summary>
    public const string Magic = "#!oulive-table";

    /// <summary>本引擎认识的表头版本。</summary>
    public const int SupportedVersion = 1;

    /// <summary>
    /// 判断文本是否为"新格式"：**第一条非空、非注释行**是否为 <c>#!oulive-table</c> 表头。
    ///
    /// 允许表头之前有**空行**与**前导 `#` 注释行**；一旦遇到第一个"实体行"却不是表头 ⇒ 判 legacy
    /// （照 <c>§3.1(d)</c> 的风险登记：表头拼错 = 走 legacy，靠日志一眼可查）。
    /// </summary>
    /// <param name="version">表头版本号；-1 = 有表头但版本号缺失/非法。</param>
    /// <param name="headerLine">表头原文（诊断用）。</param>
    public static bool TryReadHeader(string raw, out int version, out string headerLine) {
        version = 0;
        headerLine = string.Empty;
        // 防 BOM 未剥：V100 教训（PowerShell 5.1 / 记事本）。上层用 `File.ReadAllText(..., UTF8)`
        // 已自动剥 BOM，这里再防御一次，保证解析器自身对 BOM 免疫。
        string text = raw.Length > 0 && raw[0] == '\uFEFF' ? raw[1..] : raw;
        foreach (string rawLine in text.Split('\n')) {
            string t = rawLine.TrimEnd('\r').Trim();
            if (t.Length == 0) continue;                                    // 空行：跳过
            if (t.StartsWith(Magic, StringComparison.Ordinal)) {            // 表头 = 第一条实体行
                headerLine = t;
                string rest = t[Magic.Length..].Trim();
                version = int.TryParse(rest, out int v) ? v : -1;
                return true;
            }
            if (t[0] == '#') continue;                                      // 前导注释：跳过
            return false;                                                   // 第一个实体行不是表头 ⇒ legacy
        }
        return false;
    }

    /// <summary>
    /// 解析新格式表文件。<paramref name="version"/>/<paramref name="headerLine"/> 由
    /// <see cref="TryReadHeader"/> 给出。格式错误一律抛 <see cref="TableFormatException"/>（含 1 基行号）。
    /// </summary>
    public static TableFile ParseModern(string raw, int version, string headerLine) {
        var file = new TableFile { HeaderVersion = version, HeaderLine = headerLine };
        string[] lines = raw.Split('\n');
        int headerLineNo = -1;
        string section = string.Empty;      // 当前段：""（尚未进段）/ meta / bind / table

        for (int i = 0; i < lines.Length; i++) {
            int lineNo = i + 1;
            string t = lines[i].TrimEnd('\r').Trim();
            if (t.Length == 0) continue;                                    // 空行：跳过

            if (headerLineNo < 0 && t.StartsWith(Magic, StringComparison.Ordinal)) {
                headerLineNo = lineNo;                                      // 表头行（TryReadHeader 已验其在实体行首位）
                continue;
            }
            if (t[0] == '#' && !t.StartsWith("#!", StringComparison.Ordinal)) continue;   // `#` 开头的行 = 注释

            if (t[0] == '[') {                                             // 段落头（必须严格 `[name]`）
                string? name = SectionName(t);
                if (name == null) {
                    throw new TableFormatException(lineNo,
                        $"段落名格式非法：`{t}`（应为 [meta] / [bind] / [table]）");
                }
                if (name is not ("meta" or "bind" or "table")) {
                    throw new TableFormatException(lineNo,
                        $"未知段落 `[{name}]`（本引擎认识：[meta] / [bind] / [table]）");
                }
                section = name;
                if (file.Sections.Contains(name)) {
                    file.Diag.Add($"第 {lineNo} 行：段落 [{name}] 重复出现（后段内容并入前段）");
                } else {
                    file.Sections.Add(name);
                }
                continue;
            }

            switch (section) {                                             // 实体行（按当前段归位）
                case "meta": ParseKeyValue(file.Config.Meta, t, lineNo, "meta", file.Diag); break;
                case "bind": ParseKeyValue(file.Config.Bind, t, lineNo, "bind", file.Diag); break;
                case "table": ParseRow(file, t, lineNo); break;
                default:
                    throw new TableFormatException(lineNo,
                        $"内容出现在任何段落之前：`{t}`（应写在 [meta] / [bind] / [table] 段内）");
            }
        }

        if (headerLineNo < 0) {
            throw new TableFormatException(1, $"找不到表头行 `{Magic} {SupportedVersion}`");
        }
        if (version != SupportedVersion) {
            throw new TableFormatException(headerLineNo,
                $"表头版本不支持：`{headerLine}`（本引擎只认 `{Magic} {SupportedVersion}`）");
        }
        return file;
    }

    /// <summary>严格段落名：`[name]`，name 仅字母/数字/`_`/`-`；否则返回 null（不当段落处理）。</summary>
    static string? SectionName(string t) {
        if (t.Length < 3 || t[^1] != ']') return null;
        string inner = t[1..^1];
        if (inner.Length == 0) return null;
        foreach (char c in inner) {
            if (!(char.IsLetterOrDigit(c) || c is '_' or '-')) return null;
        }
        return inner.ToLowerInvariant();
    }

    /// <summary>`[meta]`/`[bind]` 的 `键 = 值` 行；值里的**行内 `#` 注释**（`#` 位于行首或空白之后）剥除。</summary>
    static void ParseKeyValue(Dictionary<string, string> dict, string t, int lineNo,
                              string section, List<string> diag) {
        int eq = t.IndexOf('=');
        if (eq <= 0) {
            throw new TableFormatException(lineNo, $"[{section}] 段应为 `键 = 值`：`{t}`");
        }
        string key = t[..eq].Trim();
        if (key.Length == 0) {
            throw new TableFormatException(lineNo, $"[{section}] 段的键为空：`{t}`");
        }
        string value = StripInlineComment(t[(eq + 1)..]).Trim();
        if (dict.ContainsKey(key)) {
            diag.Add($"第 {lineNo} 行：[{section}] 键 `{key}` 重复（后值覆盖前值）");
        }
        dict[key] = value;
    }

    /// <summary>剥除行内注释：第一个"行首或空白之后"的 `#` 起截断（`a#b` 不算注释）。</summary>
    static string StripInlineComment(string s) {
        for (int i = 0; i < s.Length; i++) {
            if (s[i] == '#' && (i == 0 || char.IsWhiteSpace(s[i - 1]))) return s[..i];
        }
        return s;
    }

    /// <summary>`[table]` 一行 = 一歌词条目：`|` 分列（无 `|` 时接受 TAB）；第一列 = 歌词文本。</summary>
    static void ParseRow(TableFile file, string t, int lineNo) {
        string[] cols = t.Contains('|')
            ? t.Split('|').Select(c => c.Trim()).ToArray()
            : t.Split('\t').Select(c => c.Trim()).ToArray();
        string lyric = cols.Length > 0 ? cols[0] : string.Empty;
        if (lyric.Length == 0) {
            throw new TableFormatException(lineNo, $"表条目的歌词列（第一列）为空：`{t}`");
        }
        file.Rows.Add(new TableRow { Line = lineNo, Columns = cols });
    }
}

/// <summary>解析结果：段落内容 + 文件级诊断。**本批只有 <see cref="Rows"/> 的歌词列驱动取词**。</summary>
public sealed class TableFile {
    /// <summary>表头版本（= <see cref="TableLoader.SupportedVersion"/>）。</summary>
    public int HeaderVersion { get; init; }

    /// <summary>表头原文（诊断打印用）。</summary>
    public string HeaderLine { get; init; } = string.Empty;

    /// <summary>出现过的段落名（按出现顺序）。</summary>
    public List<string> Sections { get; } = [];

    /// <summary>`[meta]` + `[bind]` 的配置存储（**B2 接线用**）。</summary>
    public TableConfig Config { get; } = new();

    /// <summary>`[table]` 行（按文件次序 = 歌词条目次序）。</summary>
    public List<TableRow> Rows { get; } = [];

    /// <summary>文件级诊断（可打印的行级提示，非致命）。</summary>
    public List<string> Diag { get; } = [];
}

/// <summary>
/// 表文件的**配置段**（新 `TableConfig`）：`[meta]` + `[bind]`。
/// **本批行为零生效** —— `[bind]` 仅解析存储（B2 才接线，R2）；`[meta]` 仅记录（R11/R-30）。
/// </summary>
public sealed class TableConfig {
    /// <summary>`[meta]`：仅记录（R11；`voicebank` 不接运行时源）。</summary>
    public Dictionary<string, string> Meta { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>`[bind]`：**解析存储**，本批行为零生效（B2 接线，R2）。
    /// 键集合开放（未名键照既有容忍策略：存储 + 诊断，不报错）；K6 S6 的 `word-mode` 也走这里。</summary>
    public Dictionary<string, string> Bind { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>`[table]` 的一行：第一列 = 歌词文本，其余列 = metadata（本批仅存储，R7）。</summary>
public sealed class TableRow {
    /// <summary>源文件 1 基行号（诊断用）。</summary>
    public int Line { get; init; }

    /// <summary>原样分列（已 trim）。</summary>
    public string[] Columns { get; init; } = [];

    /// <summary>歌词文本（第一列）。</summary>
    public string Lyric => Columns.Length > 0 ? Columns[0] : string.Empty;
}

/// <summary>表文件格式错误（含 **1 基行号**）。引擎据此打印"明确报错行号"。</summary>
public sealed class TableFormatException : Exception {
    /// <summary>出错行的 1 基行号。</summary>
    public int Line { get; }

    public TableFormatException(int line, string message) : base(message) => Line = line;
}
