namespace OuLive.Render;

using System.Text;

/// <summary>
/// 一条 oto.ini 记录。字段语义沿用 UTAU：
/// <c>wav=alias,left,right,preutterance,overlap,consonant</c>（毫秒）。
/// <see cref="RightMs"/> 即通常说的 cutoff：正值表示"距文件尾部的固定范围"，
/// 负值表示"从 offset 起的绝对时长"（与 OpenUTAU 的 Wave.GetSamples 语义一致）。
/// </summary>
public sealed record OtoEntry(
    string Alias,
    string WavFile,
    double LeftMs,
    double RightMs,
    double PreutteranceMs,
    double OverlapMs,
    double ConsonantMs) {
    public double OffsetMs => LeftMs;
    public double CutoffMs => RightMs;
    /// <summary>该条记录所在的子目录（多音高音源里就是音高名，如 <c>B4</c>）；顶层为空串。</summary>
    public string Folder => Path.GetDirectoryName(WavFile)?.Replace('\\', '/') ?? "";
}

public sealed class Voicebank {
    public string Directory { get; }
    public string Name { get; }
    public IReadOnlyList<OtoEntry> Entries { get; }

    /// <summary>note 名（如 <c>B7</c>）→ 该音高应使用的目录名（来自 prefix.map 的 suffix 列）。</summary>
    public IReadOnlyDictionary<string, string> PitchMap { get; }

    /// <summary>oto.ini 使用的编码（真实 UTAU 音源普遍是 Shift-JIS，character.yaml 里会写）。</summary>
    public string TextEncoding { get; }

    Voicebank(string dir, string name, IReadOnlyList<OtoEntry> entries,
            IReadOnlyDictionary<string, string> pitchMap, string textEncoding) {
        Directory = dir;
        Name = name;
        Entries = entries;
        PitchMap = pitchMap;
        TextEncoding = textEncoding;
    }

    public IEnumerable<string> DistinctWavFiles =>
        Entries.Select(e => Path.Combine(Directory, e.WavFile)).Distinct(StringComparer.OrdinalIgnoreCase);

    public string WavPathOf(OtoEntry entry) => Path.Combine(Directory, entry.WavFile);

    /// <summary>加载音源目录下的 oto.ini（顶层 + 一级子目录，覆盖 UTAU 的多音高布局）。</summary>
    public static Voicebank Load(string dir) {
        if (!System.IO.Directory.Exists(dir)) throw new DirectoryNotFoundException($"音源目录不存在：{dir}");
        var otoFiles = new List<string>();
        string top = Path.Combine(dir, "oto.ini");
        if (File.Exists(top)) otoFiles.Add(top);
        foreach (var sub in System.IO.Directory.EnumerateDirectories(dir)) {
            string p = Path.Combine(sub, "oto.ini");
            if (File.Exists(p)) otoFiles.Add(p);
        }
        otoFiles.RemoveAll(f => new FileInfo(f).Length == 0);   // 真实的 bank 常有 0 字节顶层 oto.ini
        if (otoFiles.Count == 0) throw new FileNotFoundException($"目录中没有可用的 oto.ini：{dir}");

        var encoding = ResolveEncoding(dir, out string encodingName);
        var entries = new List<OtoEntry>();
        foreach (var oto in otoFiles) {
            string otoDir = Path.GetDirectoryName(oto)!;
            string prefix = Path.GetRelativePath(dir, otoDir).Replace('\\', '/');
            bool isRoot = prefix == ".";
            foreach (var line in ReadAllLines(oto, encoding)) {
                var parsed = ParseLine(line, isRoot ? "" : prefix + "/");
                if (parsed != null) entries.Add(parsed);
            }
        }
        if (entries.Count == 0) throw new InvalidDataException($"oto.ini 中没有可用记录：{dir}");
        var pitchMap = ReadPrefixMap(dir, encoding);
        return new Voicebank(dir, Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar)),
            entries, pitchMap, encodingName);
    }

    /// <summary>
    /// 按 UTAU 的规则查找某个音符该用哪条 oto 记录：
    /// 先按 prefix.map 得到该音高的目录（如 <c>G4</c>），依次尝试 <c>歌词+后缀</c> → <c>后缀+歌词</c> → <c>歌词</c>；
    /// 在同一目录内按"精确别名 → 以候选结尾的别名"排序，并且**避开 <c>-</c> 开头的静音变体**
    /// （<c>- a</c> 是"静音后的 a"，不是独立的元音采样）。目录匹配允许 <c>G4_ex</c> 这类扩展集。
    /// </summary>
    public OtoEntry? Lookup(string lyric, int tone) {
        string note = NoteName(tone);
        // **音高目录要按"最近的音高"选，而不是"必须完全同名"（V57）**：
        // 这个音源只有 B3 / B4 / D#4 / G4 四个目录（prefix.map 里没有 D5 之类），
        // 于是 tone=74(D5) 找不到同名目录 ⇒ `folder=null` ⇒ 候选退化成只有歌词本身，
        // 匹配结果随 oto 顺序漂移（实测落到 **B4** 的条目 ⇒ 起播点整个错位 ✗）。
        // 现在：同名优先；否则在 prefix.map 里取**音高最接近**的目录。
        if (!PitchMap.TryGetValue(note, out string? folder)) {
            folder = NearestFolder(tone);
        }
        var candidates = new List<string>();
        if (folder != null) candidates.Add(lyric + folder);
        candidates.Add(lyric);

        var ordered = Entries
            .Where(e => !e.Alias.StartsWith('-'))
            .Concat(Entries.Where(e => e.Alias.StartsWith('-')))
            .ToList();

        OtoEntry? best = null;
        int bestScore = int.MinValue;
        foreach (var entry in ordered) {
            int candidateRank = candidates.FindIndex(c =>
                string.Equals(entry.Alias, c, StringComparison.Ordinal)
                || (entry.Alias.Contains(' ') && entry.Alias.EndsWith(c, StringComparison.Ordinal)));
            if (candidateRank < 0) continue;
            int score = 0;
            // 精确别名优先于"以候选结尾"的 VCV 别名
            score += string.Equals(entry.Alias, candidates[candidateRank], StringComparison.Ordinal) ? 100 : 50;
            // 目录匹配优先：正好是该音高目录 > 该音高的扩展集（G4_ex）> 其它
            if (folder != null) {
                if (entry.Folder == folder) score += 30;
                else if (entry.Folder.StartsWith(folder + "_", StringComparison.Ordinal)) score += 20;
                else score -= 10;
            }
            score -= candidateRank;                      // 先试的候选优先
            if (entry.Alias.StartsWith('-')) score -= 5; // 静音变体最后考虑
            if (score > bestScore) {
                bestScore = score;
                best = entry;
            }
        }
        return best;
    }

    /// <summary>列出所有别名（去重排序），用于人工核对音源。</summary>
    public IEnumerable<string> DistinctAliases =>
        Entries.Select(e => e.Alias).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal);

    /// <summary>MIDI 音高 → UTAU 记法（C4 = 60）。</summary>
    public static string NoteName(int tone) {
        string[] names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
        int index = ((tone % 12) + 12) % 12;
        int octave = tone / 12 - 1;
        return names[index] + octave;
    }

    /// <summary>把 UTAU 记法（如 <c>D#4</c>）解析回 MIDI 音高；失败返回 <see cref="int.MinValue"/>。</summary>
    static int ToneOfNoteName(string name) {
        string[] names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
        int i = 0;
        while (i < name.Length && (char.IsLetter(name[i]) || name[i] == '#')) i++;
        string pitch = name[..i];
        if (!int.TryParse(name[i..], out int octave)) return int.MinValue;
        int semitone = Array.IndexOf(names, pitch);
        if (semitone < 0) return int.MinValue;
        return (octave + 1) * 12 + semitone;
    }

    /// <summary>在 prefix.map 里找与给定音高**最接近**的目录名（同名已在调用处试过）。</summary>
    string? NearestFolder(int tone) {
        string? best = null;
        int bestDistance = int.MaxValue;
        foreach (string key in PitchMap.Keys) {
            int keyTone = ToneOfNoteName(key);
            if (keyTone == int.MinValue) continue;
            int distance = Math.Abs(keyTone - tone);
            if (distance < bestDistance) {
                bestDistance = distance;
                best = PitchMap[key];
            }
        }
        return best;
    }

    /// <summary>
    /// 解析编码：优先读 character.yaml 的 <c>text_file_encoding</c>（UTAU 音源常见 shift_jis），
    /// 没有声明时先按 UTF-8 严格试，失败再退 Shift-JIS（UTAU 约定），最后才退 Latin-1。
    /// </summary>
    static Encoding ResolveEncoding(string dir, out string name) {
        RegisterCodePages();
        string? declared = null;
        string yaml = Path.Combine(dir, "character.yaml");
        if (File.Exists(yaml)) {
            foreach (var line in File.ReadAllLines(yaml)) {
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                if (!line[..colon].Trim().Equals("text_file_encoding", StringComparison.OrdinalIgnoreCase)) continue;
                declared = line[(colon + 1)..].Trim().Trim('"', '\'');
            }
        }
        if (declared != null) {
            string key = declared.ToLowerInvariant().Replace("-", "").Replace("_", "");
            if (key is "shiftjis" or "sjis" or "cp932" or "windows31j") { name = declared; return ShiftJis; }
            if (key is "utf8" or "utf") { name = declared; return new UTF8Encoding(false, true); }
            name = declared + "（未识别，按 UTF-8）";
            return new UTF8Encoding(false, true);
        }
        name = "自动";
        return null!;   // 交给 ReadAllLines 逐文件探测
    }

    static Encoding? _shiftJis;
    static Encoding? _codePagesRegistered;
    static Encoding ShiftJis {
        get {
            RegisterCodePages();
            return _shiftJis ??= Encoding.GetEncoding(932);
        }
    }

    static void RegisterCodePages() {
        if (_codePagesRegistered != null) return;
        try {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        } catch {
            // 拿不到就只用 UTF-8/Latin-1
        }
        _codePagesRegistered = Encoding.UTF8;
    }

    static IEnumerable<string> ReadAllLines(string path, Encoding? declared) {
        byte[] bytes = File.ReadAllBytes(path);
        string text;
        if (declared != null) {
            text = declared.GetString(bytes);
        } else {
            try {
                text = new UTF8Encoding(false, true).GetString(bytes);
            } catch (DecoderFallbackException) {
                try {
                    text = ShiftJis.GetString(bytes);
                } catch {
                    text = Encoding.Latin1.GetString(bytes);
                }
            }
        }
        return text.Split('\n').Select(l => l.TrimEnd('\r'));
    }

    /// <summary>读 prefix.map：每行 <c>音符\t前缀\t后缀</c>（UTAU 用它把音高映射到目录/前后缀）。</summary>
    static IReadOnlyDictionary<string, string> ReadPrefixMap(string dir, Encoding? encoding) {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        string path = Path.Combine(dir, "prefix.map");
        if (!File.Exists(path)) return map;
        foreach (var line in ReadAllLines(path, encoding)) {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split('\t');
            if (parts.Length < 2) parts = line.Split(' ');
            if (parts.Length < 2) continue;
            string note = parts[0].Trim();
            // 两列时约定为"前缀 后缀"，本工程的多音高 bank 用后缀（第二列）
            string value = (parts.Length >= 3 ? parts[2] : parts[1]).Trim();
            if (note.Length == 0 || value.Length == 0) continue;
            map[note] = value;
        }
        return map;
    }

    static OtoEntry? ParseLine(string line, string subDirPrefix) {
        if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) return null;
        int eq = line.IndexOf('=');
        if (eq <= 0) return null;
        string wav = line[..eq].Trim();
        string rest = line[(eq + 1)..];
        var parts = rest.Split(',');
        if (parts.Length < 6) return null;
        string alias = parts[0].Trim();
        if (alias.Length == 0 || parts[0] == "*") return null; // "*" 表示跳过
        // **oto 字段顺序（UTAU 标准）：offset, consonant(固定范围), cutoff, preutterance(先行), overlap**
        // 这里原来从第 3 项起**整体错位一位**（right=2/pre=3/ovl=4/cons=5），于是把 **cutoff 当成了"先行"**
        // ⇒ 每个音符的起播点都被算歪：实测 `e あD#4` 的 offset=3960ms、先行=-583ms(其实是 cutoff)，
        // 名义起播被算成 3417 ms，比 oto 指定的 4210 ms **早 833 ms** ⇒ 播到了那个多音素文件里
        // 靠前的 "う/え" 录音 ⇒ 真机听起来就是"先后唱了两个音素（u、e）"✗。
        // 这类"差一位"的错误会同时污染**每一个**音符的落点，所以修它必须配一条能看落点的日志
        // （`[render-range] … offset=… 先行=… ⇒ 名义起播 … ms`）。
        if (!double.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out double left)) return null;
        if (!double.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, out double cons)) return null;
        if (!double.TryParse(parts[3], System.Globalization.CultureInfo.InvariantCulture, out double cutoff)) return null;
        if (!double.TryParse(parts[4], System.Globalization.CultureInfo.InvariantCulture, out double pre)) return null;
        if (!double.TryParse(parts[5], System.Globalization.CultureInfo.InvariantCulture, out double ovl)) return null;
        return new OtoEntry(alias, subDirPrefix + wav, left, cutoff, pre, ovl, cons);
    }
}

/// <summary>最小 WAV 读取器（PCM 16/24/32 与 float32），输出单声道 float。刻意不依赖 NAudio。</summary>
public static class WavReader {
    public static (float[] Samples, int SampleRate) Read(string path) {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        if (new string(br.ReadChars(4)) != "RIFF") throw new InvalidDataException($"{path}: 不是 RIFF");
        br.ReadInt32();                                   // 容器总长，忽略
        if (new string(br.ReadChars(4)) != "WAVE") throw new InvalidDataException($"{path}: 不是 WAVE");
        // 注意：RIFF/WAVE 是容器头，不能当成普通 chunk 处理（否则会把它的 size 当块长而跳到文件尾）

        int format = 1, channels = 1, sampleRate = 44100, bits = 16;
        float[]? samples = null;
        while (fs.Position + 8 <= fs.Length) {
            string id = new string(br.ReadChars(4));
            int size = br.ReadInt32();
            long next = fs.Position + size + (size & 1);
            if (id == "fmt ") {
                format = br.ReadInt16();
                channels = br.ReadInt16();
                sampleRate = br.ReadInt32();
                br.ReadInt32();
                br.ReadInt16();
                bits = br.ReadInt16();
            } else if (id == "data") {
                samples = ReadData(br, size, channels, bits, format);
            }
            // 位置校正：chunk 未对齐时跳到下一个块。注意 next == Position 是**正常**情况
            // （块已被完整读取），不能当成异常提前 break。
            if (next < fs.Position || next > fs.Length) break;
            fs.Position = next;
        }
        if (samples == null) throw new InvalidDataException($"{path}: 缺少 data 块");
        return (samples, sampleRate);
    }

    static float[] ReadData(BinaryReader br, int size, int channels, int bits, int format) {
        int bytesPerSample = bits / 8;
        int frames = size / (bytesPerSample * channels);
        var result = new float[frames];
        for (int f = 0; f < frames; f++) {
            double sum = 0;
            for (int c = 0; c < channels; c++) {
                sum += ReadOne(br, bits, format);
            }
            result[f] = (float)(sum / channels);
        }
        return result;
    }

    static double ReadOne(BinaryReader br, int bits, int format) {
        if (format == 3) {
            return bits switch {
                32 => br.ReadSingle(),
                64 => br.ReadDouble(),
                _ => 0,
            };
        }
        switch (bits) {
            case 8: return (br.ReadByte() - 128) / 128.0;
            case 16: return br.ReadInt16() / 32768.0;
            case 24: {
                int b0 = br.ReadByte(), b1 = br.ReadByte(), b2 = br.ReadByte();
                int v = (b2 << 16) | (b1 << 8) | b0;
                if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                return v / 8388608.0;
            }
            case 32: return br.ReadInt32() / 2147483648.0;
            default: return 0;
        }
    }

    /// <summary>线性插值重采样。M1 换成 WdlResampling（NAudio）或 r8brain。</summary>
    public static float[] ResampleLinear(float[] src, int srcRate, int dstRate) {
        if (srcRate == dstRate) return src;
        int dstLen = (int)((long)src.Length * dstRate / srcRate);
        var dst = new float[dstLen];
        double ratio = (double)srcRate / dstRate;
        for (int i = 0; i < dstLen; i++) {
            double pos = i * ratio;
            int i0 = (int)pos;
            int i1 = Math.Min(i0 + 1, src.Length - 1);
            double t = pos - i0;
            dst[i] = (float)(src[i0] * (1 - t) + src[i1] * t);
        }
        return dst;
    }

    public static void WriteMono16(string path, float[] samples, int sampleRate) {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        int dataBytes = samples.Length * 2;
        bw.Write("RIFF".ToCharArray());
        bw.Write(36 + dataBytes);
        bw.Write("WAVE".ToCharArray());
        bw.Write("fmt ".ToCharArray());
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data".ToCharArray());
        bw.Write(dataBytes);
        foreach (var s in samples) {
            bw.Write((short)Math.Clamp(s * 32767.0, -32768, 32767));
        }
    }

    /// <summary>
    /// **K3 §12 裁K3 · P7**：写 32 bit float 单声道 WAV（与仪器侧
    /// <c>OuLive.SynthSpike.AudioIo.WriteMonoFloat</c> **逐字节同格式**：44 字节头 + IEEE float 采样）
    /// ⇒ 两侧的"样本字节 sha256"（跳过 44 字节头）可直接比较。只增，不改 <see cref="WriteMono16"/>。
    /// </summary>
    public static void WriteMonoFloat(string path, ReadOnlySpan<float> samples, int sampleRate) {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        int dataBytes = samples.Length * 4;
        bw.Write("RIFF".ToCharArray());
        bw.Write(36 + dataBytes);
        bw.Write("WAVE".ToCharArray());
        bw.Write("fmt ".ToCharArray());
        bw.Write(16);
        bw.Write((short)3);            // IEEE float
        bw.Write((short)1);            // 单声道
        bw.Write(sampleRate);
        bw.Write(sampleRate * 4);
        bw.Write((short)4);
        bw.Write((short)32);
        bw.Write("data".ToCharArray());
        bw.Write(dataBytes);
        foreach (float s in samples) bw.Write(s);
    }
}
