using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using OuLive.Protocol;

namespace OuLive.SynthSpike;

/// <summary>
/// **K3b 微型宿主 = 节奏检查器**（任务书 §4 的 B3/B4/B6 仪器）。
///
/// 形态（刻意与部署形态同构）：**真引擎进程**（<c>OuLive.Engine.exe</c>）＋ 共享内存 SPSC 契约——
///   · 事件环：本宿主是唯一写者（note_on / note_off / CC / Panic / Locate）；
///   · 音频环：引擎是唯一写者，本宿主按**宿主块长**读取（`--paced` 时按墙钟节拍 ⇒ 欠载判据）。
/// 容器：控制面走既有 TCP+JSON（`hello` / `setLyrics`），不改协议、不改引擎。
///
/// 为什么不用 `engine --selftest`：那条内置迷你宿主只演**一个音**（B2 锚路径），
/// 无法产出"相邻音符"场景（B3 morph 窗、B4 偷声/CC123/locate/keyswitch）。
///
/// 计时量（墙钟）按 docs/11 §5：只记当轮实测，不入回归锚。
/// </summary>
internal static class MiniHost {
    public sealed class NoteSpec {
        public int Tone;
        public double AtMs;
        public double LenMs;
        public static NoteSpec Parse(string s) {
            var p = s.Split(':', StringSplitOptions.TrimEntries);
            if (p.Length < 3) throw new ArgumentException($"音符格式应为 tone:atMs:lenMs，得到 \"{s}\"");
            return new NoteSpec { Tone = int.Parse(p[0]), AtMs = double.Parse(p[1]), LenMs = double.Parse(p[2]) };
        }
    }

    public sealed class Result {
        public int Rate;
        public float[] Samples = [];
        public int Underruns;
        public long ReadFrames;
        public double Peak, Rms;
        public int BoundaryJumps, SilentBlocks;
        public double FirstSoundMs = double.NaN;
        public double FirstUnderrunMs = double.NaN;
        public double MaxWaitMs;
        public string EngineStdout = "";
        public string EngineStderr = "";
        public long EngineHeartbeat, EnginePid;
        public int NotesStartedLog, LegatoChainsLog, LegatoSkipsLog;
        public string Sha = "";
        public double WallMs;
        /// <summary>**K6 S7**：本 run 实际推进事件环的事件（Type/A/SampleTime/块起点）。
        /// 只用于诊断仪器反推 `ev.SampleTime`（引擎 `CreateVoice` 日志不含它）。</summary>
        public readonly List<(int Type, int A, long SampleTime, long Pos)> PushedEvents = new();
    }

    /// <summary>引擎可执行文件（与 soak.ps1 同路径约定）。</summary>
    public static string EngineExe(string root) {
        string rel = Path.Combine("engine", "OuLive.Engine", "bin", "Release", "net10.0", "OuLive.Engine.exe");
        string p = Path.Combine(root, rel);
        if (File.Exists(p)) return p;
        string dbg = Path.Combine(root, "engine", "OuLive.Engine", "bin", "Debug", "net10.0", "OuLive.Engine.exe");
        if (File.Exists(dbg)) return dbg;
        throw new FileNotFoundException($"找不到引擎可执行文件：{p}（先跑 scripts\\build.ps1）");
    }

    public static Result Run(string root, string voicebankDir, IReadOnlyList<NoteSpec> notes, int rate,
            int block, double seconds, bool paced, bool legato, string script, string? keySwitch,
            string[] lyrics, string outWav, string workDir, int lookaheadMs = 0, string? engineExe = null,
            string synthK = "new", double movWindowMs = 0, double longReleaseMs = 0,
            string? lyricsFile = null, (int Cc, double Value, double AtMs)[]? ccEvents = null, int? ccEnv = null,
            IReadOnlyList<NoteSpec>? injectedNotes = null, bool resetLyricsAfterWarmup = false,
            IReadOnlyList<(string Key, string Value)>? envOverrides = null,
            bool waitCommitBeforeEvents = false) {
        var result = new Result { Rate = rate };
        string exe = engineExe != null
            ? (Path.IsPathRooted(engineExe) ? engineExe : Path.Combine(root, engineExe))
            : EngineExe(root);
        if (!File.Exists(exe)) throw new FileNotFoundException($"找不到引擎可执行文件：{exe}");
        int totalFrames = (int)(rate * seconds);
        string instance = "k3b" + Guid.NewGuid().ToString("N")[..12];
        string stdoutPath = Path.Combine(workDir, $"minihost-{instance}.out.txt");
        string stderrPath = Path.Combine(workDir, $"minihost-{instance}.err.txt");
        Directory.CreateDirectory(workDir);

        var psi = new ProcessStartInfo(exe) {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--instance"); psi.ArgumentList.Add(instance);
        psi.ArgumentList.Add("--voicebank"); psi.ArgumentList.Add(voicebankDir);
        psi.ArgumentList.Add("--block"); psi.ArgumentList.Add(block.ToString());
        psi.ArgumentList.Add("--sample-rate"); psi.ArgumentList.Add(rate.ToString());
        psi.Environment["OULIVE_SYNTHK"] = synthK == "classic" ? "classic" : "new";
        psi.Environment["OULIVE_MOD_DEPTH"] =
            Environment.GetEnvironmentVariable("OULIVE_MOD_DEPTH") is string md && md.Length > 0 ? md : "4";
        psi.Environment["OULIVE_LEGATO"] = legato ? "1" : "0";
        psi.Environment["OULIVE_LEGATO_LOG"] = "1";
        // **K3b-3**：只经环境变量传参；不传（=0）⇒ **不设** ⇒ 引擎缺省（窗 80 ms / 长释出 160 ms 凸形，已定案）。
        if (movWindowMs > 0) {
            psi.Environment["OULIVE_LEGATO_MOV_WINDOW_MS"] =
                movWindowMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (longReleaseMs > 0) {
            psi.Environment["OULIVE_LEGATO_LONG_RELEASE_MS"] =
                longReleaseMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        psi.Environment["OULIVE_IDLE_EXIT_S"] = "0";
        if (lookaheadMs > 0) psi.Environment["OULIVE_LOOKAHEAD_MS"] = lookaheadMs.ToString();
        // 歌词表优先从**文件**读（V99）：测试期间清掉环境变量，避免上一轮残留干扰。
        psi.Environment.Remove("OULIVE_LYRICS");
        psi.Environment.Remove("OULIVE_SYNTH");
        // **K5 B2**：`[bind]` 由**引擎自读表文件**（本批插件侧零改动）⇒ 用 `OULIVE_LYRICS_FILE`
        // 指向测试表；`OULIVE_CC_LYRIC` 显式清掉（默认 = 引擎 20），需要测 env 优先级时再由 `ccEnv` 设回。
        psi.Environment.Remove("OULIVE_LYRICS_FILE");
        psi.Environment.Remove("OULIVE_CC_LYRIC");
        if (lyricsFile != null) psi.Environment["OULIVE_LYRICS_FILE"] = lyricsFile;
        if (ccEnv is int ccEnvValue) psi.Environment["OULIVE_CC_LYRIC"] = ccEnvValue.ToString();
        // **K6 S5**：诊断专用环境覆盖（例如 `OULIVE_PREROLL_MS` = 60/120 的预卷对照）。
        if (envOverrides != null)
            foreach (var (key, value) in envOverrides) psi.Environment[key] = value;

        using var proc = Process.Start(psi)!;
        var errBuf = new StringBuilder();
        var outBuf = new StringBuilder();
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (errBuf) errBuf.AppendLine(e.Data); };
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) lock (outBuf) outBuf.AppendLine(e.Data); };
        proc.BeginErrorReadLine();
        proc.BeginOutputReadLine();

        try {
            // ---- 握手（stdout 第一行 JSON）
            string? handshake = null;
            var hsWatch = Stopwatch.StartNew();
            while (hsWatch.ElapsedMilliseconds < 30000) {
                lock (outBuf) {
                    foreach (string line in outBuf.ToString().Split('\n')) {
                        string t = line.Trim();
                        if (t.StartsWith('{') && t.Contains("shmName")) { handshake = t; break; }
                    }
                }
                if (handshake != null) break;
                Thread.Sleep(20);
            }
            if (handshake == null) throw new InvalidOperationException("引擎未给出握手 JSON（30 s）");
            using var doc = JsonDocument.Parse(handshake);
            string shmName = doc.RootElement.GetProperty("shmName").GetString()!;
            int port = doc.RootElement.GetProperty("port").GetInt32();
            string token = doc.RootElement.GetProperty("token").GetString()!;

            // ---- 控制面：hello（时间线归零）＋ 就绪轮询（音源加载在后台线程；未就绪的 note_on 会被丢弃）
            // 用**控制面 stats 的 ready 字段**判就绪（与编码无关；stderr 的中文在不同代码页下会乱码）。
            using var ctl = new Control(port);
            ctl.Send(JsonSerializer.Serialize(new { type = "hello", id = "h1", token }));
            var readyWatch = Stopwatch.StartNew();
            bool ready = false;
            bool sawReadyField = false;
            while (readyWatch.ElapsedMilliseconds < 60000) {
                string stats = ctl.Send(JsonSerializer.Serialize(new { type = "stats", id = "s" }));
                if (stats.Contains("\"ready\":true")) { ready = true; break; }
                if (!stats.Contains("\"ready\":")) {
                    // 旧构建（stats 里没有 ready 字段）回退：voicebank 非空 + 固定等待（音源加载后还有预热）
                    if (stats.Contains("\"voicebank\":\"")) { ready = true; sawReadyField = true; break; }
                }
                if (proc.HasExited) throw new InvalidOperationException("引擎提前退出（音源加载失败？）");
                Thread.Sleep(50);
            }
            if (!ready) throw new InvalidOperationException("引擎音源未就绪（60 s）");
            if (sawReadyField) Thread.Sleep(800);   // 旧构建：给后台预热留时间
            if (lyrics.Length > 0 || keySwitch != null) {
                string[] table = lyrics.Length > 0 ? lyrics : ["a"];
                var ls = table.Select(x => new[] { x }).ToArray();
                int lo = -1, hi = -1;
                if (keySwitch != null) {
                    var p = keySwitch.Split('-');
                    lo = int.Parse(p[0]); hi = int.Parse(p[1]);
                }
                ctl.Send(JsonSerializer.Serialize(new { type = "setLyrics", id = "h2", lines = ls, keySwitchLow = lo, keySwitchHigh = hi }));
            }
            using var shm = OuLiveSharedMemory.Open(shmName);
            // ---- 就绪轮询之外：再演一个**预热音**（不测量）并 hello 归零 ——
            // 消除"首次建 voice / 首次分配调制器状态"的一次性瞬态（实测首音那次渲染 pass 14.7 ms，
            // 会把引擎的提交前瞻吃穿 ⇒ 启动期 1–2 块欠载，属**仪器冷启动伪影**、非 K3b 行为）。
            // 真实宿主里引擎早在用户演奏前就跑热了；这里显式复现同一前提。
            {
                shm.Playhead = 0;
                Prime(shm, block);
                var wbuf = new float[block * 2];
                long warmPos = 0;
                foreach (int tone in notes.Select(n => n.Tone).Distinct()) {
                    long before = StatsNotesStarted(ctl);
                    shm.TryPushEvent(new OuLiveEvent { Type = (int)OuLiveEventType.NoteOn, A = tone, B = 0, Value = 1f, SampleTime = warmPos });
                    // 等**该音真的建出 voice**（慢路径要现场分析样本 150–400 ms）——否则 note_off 会把它作废
                    var wwatch = Stopwatch.StartNew();
                    while (StatsNotesStarted(ctl) <= before && wwatch.ElapsedMilliseconds < 5000) {
                        shm.Playhead = warmPos;
                        while (shm.AudioWriteHead < warmPos + block && wwatch.ElapsedMilliseconds < 5000) Thread.Sleep(1);
                        if (shm.ReadAudio(warmPos, wbuf.AsSpan(0, block * 2)) > 0) shm.AudioReadHead = warmPos + block;
                        warmPos += block;
                        Thread.Sleep(5);
                    }
                    for (int k = 0; k < 16; k++) {   // 冲一会儿（让首音那次重渲染 pass 走完）
                        shm.Playhead = warmPos;
                        while (shm.AudioWriteHead < warmPos + block) Thread.Sleep(1);
                        if (shm.ReadAudio(warmPos, wbuf.AsSpan(0, block * 2)) > 0) shm.AudioReadHead = warmPos + block;
                        warmPos += block;
                    }
                    shm.TryPushEvent(new OuLiveEvent { Type = (int)OuLiveEventType.NoteOff, A = tone, B = 0, Value = 0.5f, SampleTime = warmPos });
                    for (int k = 0; k < 16; k++) {
                        shm.Playhead = warmPos;
                        while (shm.AudioWriteHead < warmPos + block) Thread.Sleep(1);
                        if (shm.ReadAudio(warmPos, wbuf.AsSpan(0, block * 2)) > 0) shm.AudioReadHead = warmPos + block;
                        warmPos += block;
                    }
                }
                ctl.Send(JsonSerializer.Serialize(new { type = "hello", id = "h0", token }));   // 时间线归零
            }
            // **K6 S5 诊断**：预热按音高顺序消耗歌词指针（`PickEntry` 在 note_on 即推进）⇒
            // 需要"测量段从表首开始"时重发一次 `setLyrics`（引擎既有语义：`_lyricIndex = 0`；零协议新增）。
            if (resetLyricsAfterWarmup && lyrics.Length > 0) {
                var ls2 = lyrics.Select(x => new[] { x }).ToArray();
                ctl.Send(JsonSerializer.Serialize(new {
                    type = "setLyrics", id = "h2r", lines = ls2, keySwitchLow = -1, keySwitchHigh = -1 }));
            }
            shm.Playhead = 0;
            Prime(shm, block);

            // ---- 事件时间线（同一时间戳：先 note_off 后 note_on —— 与真实腿连奏同序）
            var evs = new List<(long At, int Type, int A, int B, float V)>();
            for (int i = 0; i < notes.Count; i++) {
                var n = notes[i];
                long on = (long)(n.AtMs * rate / 1000.0);
                long off = (long)(Math.Min(n.AtMs + n.LenMs, i + 1 < notes.Count ? notes[i + 1].AtMs : n.AtMs + n.LenMs) * rate / 1000.0);
                evs.Add((on, (int)OuLiveEventType.NoteOn, n.Tone, 0, 1.0f));
                evs.Add((off, (int)OuLiveEventType.NoteOff, n.Tone, 0, 0.5f));
            }
            // **K5 B2**：把注入的 CC 事件写进同一时间线（`n=v[@ms]`；默认 ms=0 ⇒ 先于首个音符到达）。
            if (ccEvents != null) {
                foreach (var cc in ccEvents)
                    evs.Add(((long)(cc.AtMs * rate / 1000.0), (int)OuLiveEventType.Cc, cc.Cc, 0, (float)cc.Value));
            }
            // **K5 B3**：注入"选择器音符"（`--k5-b3-note`）——与 `notes` 不同，它**不进预热**：
            // `note-sound=0` 时该键不发声（PickEntry 返回 null）⇒ 若进预热会白等"该音建出 voice"。
            if (injectedNotes != null) {
                foreach (var n in injectedNotes) {
                    long on = (long)(n.AtMs * rate / 1000.0);
                    long off = (long)((n.AtMs + n.LenMs) * rate / 1000.0);
                    evs.Add((on, (int)OuLiveEventType.NoteOn, n.Tone, 0, 1.0f));
                    evs.Add((off, (int)OuLiveEventType.NoteOff, n.Tone, 0, 0.5f));
                }
            }
            long mid = (long)(seconds * 0.5 * rate);
            switch (script) {
                case "cc123":
                    // 插件把 CC123/CC120 转成 Panic（`ev.B != 0` = 宿主全部关闭）；这里直接发引擎侧事件
                    // （与真机同形：CC→Panic 的翻译在插件里，本仪器不改协议）。
                    evs.Add((mid, (int)OuLiveEventType.Panic, 0, 1, 0f));
                    break;
                case "locate":
                    evs.Add((mid, (int)OuLiveEventType.Locate, 0, 0, 0f));
                    break;
                case "steal":
                    for (int k = 0; k < 17; k++) {
                        evs.Add((0, (int)OuLiveEventType.NoteOn, 55, 0, 1.0f));
                        evs.Add((totalFrames - 1, (int)OuLiveEventType.NoteOff, 55, 0, 0.5f));
                    }
                    break;
                case "keyswitch": {
                    int lo = int.Parse(keySwitch!.Split('-')[0]);
                    evs.Add(((long)(0.25 * rate), (int)OuLiveEventType.NoteOn, lo, 0, 1.0f));
                    evs.Add(((long)(0.45 * rate), (int)OuLiveEventType.NoteOff, lo, 0, 0.5f));
                    break;
                }
            }
            evs.Sort((a, b) => a.At != b.At ? a.At.CompareTo(b.At) : b.Type.CompareTo(a.Type));  // 同时刻先 NoteOff 再 NoteOn（真实腿连奏同序）

            var samples = new float[totalFrames];
            var buffer = new float[block * 2];
            int ei = 0;
            bool haveLast = false;
            float lastSample = 0;
            int readFrames = 0;
            double peak = 0, sumSq = 0;
            long firstSound = -1;
            var wall = Stopwatch.StartNew();

            for (long pos = 0; pos < totalFrames; pos += block) {
                int n = (int)Math.Min(block, totalFrames - pos);
                shm.Playhead = pos;
                while (ei < evs.Count && evs[ei].At < pos + n) {
                    var e = evs[ei++];
                    // **K6 S6 确定性门**：NoteOn 的落点钉到“本块结束 + 352 样本”
                    // （= 非 paced 下 `commitFrontier` 的稳定值；S5 raw 的 H/T 落点即由此而来）。
                    // NoteOff / CC 保持原口径 ⇒ 触边/长释出的相对时序与 S5 完全同形。
                    long at = e.At;
                    if (waitCommitBeforeEvents && !paced && e.Type == (int)OuLiveEventType.NoteOn)
                        at = pos + n + 352;
                    else
                        at = Math.Max(0, Math.Min(e.At, pos + n - 1));
                    shm.TryPushEvent(new OuLiveEvent {
                        Type = e.Type, A = e.A, B = e.B, Value = e.V,
                        SampleTime = at,
                    });
                    result.PushedEvents.Add((e.Type, e.A, at, pos));
                }
                if (paced) {
                    double targetMs = pos * 1000.0 / rate;
                    while (wall.Elapsed.TotalMilliseconds < targetMs) {
                        double remain = targetMs - wall.Elapsed.TotalMilliseconds;
                        if (remain > 1.0) Thread.Sleep(0); else Thread.SpinWait(60);
                    }
                } else {
                    var wait = Stopwatch.StartNew();
                    while (shm.AudioWriteHead < pos + n && wait.ElapsedMilliseconds < 5000) Thread.Sleep(1);
                    if (wait.Elapsed.TotalMilliseconds > result.MaxWaitMs) result.MaxWaitMs = wait.Elapsed.TotalMilliseconds;
                }
                int got = shm.ReadAudio(pos, buffer.AsSpan(0, n * 2));
                if (got == 0) {
                    if (result.Underruns == 0) result.FirstUnderrunMs = pos * 1000.0 / rate;
                    result.Underruns++;
                    shm.AddUnderrun();
                    continue;   // 静音缺口：不参与跳变检测（与探针 V86 同口径）
                }
                bool allZero = true;
                for (int i = 0; i < n; i++) {
                    float v = buffer[i * 2];
                    samples[pos + i] = v;
                    if (v != 0f) allZero = false;
                    if (v > peak) peak = v;
                    if (-v > peak) peak = -v;
                    sumSq += (double)v * v;
                    if (firstSound < 0 && Math.Abs(v) > 0.01) firstSound = pos + i;
                }
                if (allZero) result.SilentBlocks++;
                if (haveLast) {
                    float d = Math.Abs(samples[pos] - lastSample);
                    if (d > 0.25f) result.BoundaryJumps++;
                }
                lastSample = samples[pos + n - 1];
                haveLast = true;
                readFrames += n;
                shm.AudioReadHead = pos + n;
            }
            wall.Stop();
            result.WallMs = wall.Elapsed.TotalMilliseconds;
            result.Samples = samples;
            result.ReadFrames = readFrames;
            result.Peak = peak;
            result.Rms = readFrames > 0 ? Math.Sqrt(sumSq / readFrames) : 0;
            result.FirstSoundMs = firstSound < 0 ? double.NaN : firstSound * 1000.0 / rate;
            result.Sha = AudioIo.Sha256(samples);
            unsafe {
                result.EngineHeartbeat = shm.Header->EngineHeartbeatMs;
                result.EnginePid = shm.Header->EnginePid;
            }
            if (!string.IsNullOrEmpty(outWav)) AudioIo.WriteMonoFloat(outWav, samples, rate);
        } finally {
            try {
                if (!proc.HasExited) { proc.Kill(entireProcessTree: true); proc.WaitForExit(3000); }
            } catch { }
            try { lock (errBuf) result.EngineStderr = errBuf.ToString(); } catch { }
            try { lock (outBuf) result.EngineStdout = outBuf.ToString(); } catch { }
            try { File.WriteAllText(stderrPath, result.EngineStderr, new UTF8Encoding(false)); } catch { }
            try { File.WriteAllText(stdoutPath, result.EngineStdout, new UTF8Encoding(false)); } catch { }
        }
        result.LegatoChainsLog = CountOccurrences(result.EngineStderr, "[engine][legato] 接续");
        result.LegatoSkipsLog = CountOccurrences(result.EngineStderr, "[engine][legato] 退化");
        result.NotesStartedLog = CountOccurrences(result.EngineStderr, "CreateVoice tone=");
        return result;
    }

    /// <summary>预热：等引擎把提交前瞻填满（真实宿主在加载阶段就已在产数据）。</summary>
    static void Prime(OuLiveSharedMemory shm, int block) {
        shm.Playhead = 0;
        var prime = Stopwatch.StartNew();
        while (shm.AudioWriteHead < Math.Max(shm.RenderAheadFrames, 2L * block) && prime.ElapsedMilliseconds < 8000) {
            Thread.Sleep(1);
        }
    }

    /// <summary>从控制面 stats 取 `notesStarted`（供预热阶段判"该音真的建出 voice 了"）。</summary>
    static long StatsNotesStarted(Control ctl) {
        string s = ctl.Send(JsonSerializer.Serialize(new { type = "stats", id = "w" }));
        var m = System.Text.RegularExpressions.Regex.Match(s, "\"notesStarted\":(\\d+)");
        return m.Success ? long.Parse(m.Groups[1].Value) : -1;
    }

    public static int CountOccurrences(string text, string needle) {
        int n = 0, at = 0;
        while ((at = text.IndexOf(needle, at, StringComparison.Ordinal)) >= 0) { n++; at += needle.Length; }
        return n;
    }

    /// <summary>控制面客户端（hello / setLyrics / stats）—— 只发既有消息类型，不改协议。</summary>
    sealed class Control : IDisposable {
        readonly TcpClient _client;
        readonly StreamReader _reader;
        readonly StreamWriter _writer;
        public Control(int port) {
            _client = new TcpClient("127.0.0.1", port);
            var stream = _client.GetStream();
            _reader = new StreamReader(stream, Encoding.UTF8);
            _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        }
        public string Send(string json) {
            _writer.WriteLine(json);
            return _reader.ReadLine() ?? "";
        }
        public void Dispose() {
            try { _reader.Dispose(); } catch { }
            try { _writer.Dispose(); } catch { }
            try { _client.Dispose(); } catch { }
        }
    }
}