namespace OuLive.Render;

/// <summary>
/// 一个音素区域的分析结果。所有数组都是扁平的，便于缓存与跨线程只读共享。
/// <see cref="Sp"/>/<see cref="Ap"/> 长度 = Frames * SpSize（行主序）。
/// </summary>
public sealed class AnalyzedSample {
    public required string WavPath { get; init; }
    public required RenderConfig Config { get; init; }
    public required float[] Samples { get; init; }
    public required double[] F0 { get; init; }
    public required double[] Sp { get; init; }
    public required double[] Ap { get; init; }
    public required int Frames { get; init; }
    public required double WavMax { get; init; }
    /// <summary>
    /// V61：Hn（谐波/噪声分离）分析才会有的**谐波谱**（长度同 <see cref="Sp"/>）。
    /// 为 null 表示这份样本只做过经典分析（`WorldAnalysisF0In`）⇒ 合成走 `WorldSynthesis`；
    /// 非 null 时合成可走 `WorldSynthesisContinuousNoise`（需要它）。
    /// </summary>
    public double[]? SpHarmonic { get; init; }
    public long Bytes => (long)Samples.Length * 4 + (long)Frames * 8
                         + 2L * Frames * Config.SpSize * 8
                         + (SpHarmonic == null ? 0 : (long)Frames * Config.SpSize * 8);
}

/// <summary>
/// 分析缓存 —— 实时化的关键。分析是唯一的瓶颈（实测 13–15× 实时），
/// 但它是 (源音频内容, 配置) 的纯函数，所以只需算一次。
///
/// 线程安全：读多写少，LRU 用单锁保护；分析在锁外进行（同一音素可能被并发分析两次，可接受）。
/// 落盘缓存（M0-7，<c>an-&lt;hash&gt;.bin</c>）把一次分析的结果持久化，二次启动直接读盘。
/// </summary>
public sealed class AnalysisCache {
    readonly object _lock = new();
    readonly Dictionary<string, LinkedListNode<Entry>> _map = new();
    readonly LinkedList<Entry> _lru = new();
    readonly long _maxBytes;
    long _bytes;
    long _hits, _misses, _analyses;
    long _diskHits, _diskWrites, _diskFailures;

    sealed class Entry {
        public required string Key;
        public required AnalyzedSample Sample;
    }

    public AnalysisCache(long maxBytes = 512L * 1024 * 1024) {
        _maxBytes = maxBytes;
    }

    public string? DiskCacheDirectory { get; set; }

    public long Bytes => Interlocked.Read(ref _bytes);
    public long Hits => Interlocked.Read(ref _hits);
    public long DiskHits => Interlocked.Read(ref _diskHits);
    public long DiskWrites => Interlocked.Read(ref _diskWrites);
    public long DiskFailures => Interlocked.Read(ref _diskFailures);
    public long Misses => Interlocked.Read(ref _misses);
    public long AnalysisCount => Interlocked.Read(ref _analyses);
    public double HitRate {
        get {
            long h = Hits, m = Misses;
            return h + m == 0 ? 0 : (double)h / (h + m);
        }
    }

    /// <summary>
    /// 只看**内存**缓存：命中就返回，未命中立刻返回 false，不触发读盘也不触发分析。
    ///
    /// 用途（M1 惰性预分析）：按键时判断"能不能立刻起音"。命中 → 渲染线程直接建 voice；
    /// 未命中 → 交给准备线程分析（真实音源单个文件约 150 ms，绝不能在渲染线程上做，
    /// 否则整条管线停摆、正在发声的音符会欠载）。
    /// </summary>
    public bool TryPeek(string wavPath, RenderConfig config, out AnalyzedSample sample) {
        string key = KeyOf(wavPath, config);
        lock (_lock) {
            if (_map.TryGetValue(key, out var node)) {
                _lru.Remove(node);
                _lru.AddFirst(node);
                sample = node.Value.Sample;
                return true;
            }
        }
        sample = null!;
        return false;
    }

    public AnalyzedSample Get(string wavPath, RenderConfig config) {
        string key = KeyOf(wavPath, config);
        lock (_lock) {
            if (_map.TryGetValue(key, out var node)) {
                _lru.Remove(node);
                _lru.AddFirst(node);
                _hits++;
                return node.Value.Sample;
            }
            _misses++;
        }

        // 内存未命中 → 先看落盘缓存（M0-7）；命中就省掉一次 13–15× 实时的分析
        // **Hn 模式下停用落盘缓存**：当前落盘格式只存 sp/ap，没有谐波谱列。
        // 与其改格式（要版本迁移 + 双倍体积），先只停用——内存缓存照常，重开进程时重新分析即可。
        if (!UseHnAnalysis) {
            var fromDisk = TryLoadFromDisk(wavPath, config);
            if (fromDisk != null) {
                Insert(key, fromDisk);
                return fromDisk;
            }
        }

        var analyzed = Analyze(wavPath, config);
        Interlocked.Increment(ref _analyses);
        if (!UseHnAnalysis) SaveToDisk(analyzed);
        Insert(key, analyzed);
        return analyzed;
    }

    void Insert(string key, AnalyzedSample sample) {
        lock (_lock) {
            if (_map.TryGetValue(key, out var existing)) {
                // 并发下别人已经放好了，用别人的，丢掉自己这份
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return;
            }
            var node = new LinkedListNode<Entry>(new Entry { Key = key, Sample = sample });
            _lru.AddFirst(node);
            _map[key] = node;
            _bytes += sample.Bytes;
            Trim();
        }
    }

    /// <summary>预热：把音源里所有会用到的源音频先算好。返回处理过的文件数。</summary>
    public int Prewarm(IEnumerable<string> wavPaths, RenderConfig config, int parallelism = 0, Action<int, int>? progress = null) {
        var files = wavPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        int done = 0;
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        var options = new ParallelOptions {
            MaxDegreeOfParallelism = parallelism > 0 ? parallelism : Environment.ProcessorCount,
        };
        Parallel.ForEach(files, options, file => {
            try {
                Get(file, config);
            } catch (Exception e) {
                // 单个音素失败不拖垮整个预热，但**必须**记下来 —— 否则会静默变成"按键没声音"。
                failures.Add($"{Path.GetFileName(file)}: {e.Message}");
            }
            int d = Interlocked.Increment(ref done);
            progress?.Invoke(d, files.Length);
        });
        lock (_lock) {
            _prewarmFailures = failures.ToArray();
        }
        return files.Length;
    }

    string[] _prewarmFailures = [];
    /// <summary>上次预热失败的文件与原因（空数组 = 全部成功）。</summary>
    public IReadOnlyList<string> PrewarmFailures => _prewarmFailures;

    /// <summary>记录一次失败（供调用方自己驱动预热循环时使用，例如引擎的"边就绪边预热"）。</summary>
    public void NotePrewarmFailure(string message) {
        lock (_lock) {
            var list = _prewarmFailures.ToList();
            list.Add(message);
            _prewarmFailures = list.ToArray();
        }
    }

    void Trim() {
        while (_bytes > _maxBytes && _lru.Last != null) {
            var last = _lru.Last;
            _lru.RemoveLast();
            _map.Remove(last.Value.Key);
            _bytes -= last.Value.Sample.Bytes;
        }
    }

    static string KeyOf(string wavPath, RenderConfig config) {
        var fi = new FileInfo(wavPath);
        long stamp = fi.Exists ? fi.LastWriteTimeUtc.Ticks ^ fi.Length : 0;
        return $"{Path.GetFullPath(wavPath)}|{stamp}|{config.Key}";
    }

    /// <summary>
    /// V62：是否用 **Hn 分析**（多产出一个谐波谱，供"连续噪声"合成通路使用）。
    /// 由环境变量 `OULIVE_SYNTH=hn` 打开。打开后：
    ///   · 分析改用 `HnAnalysisF0In`（多算一份谐波谱，内存与耗时都会增加）；
    ///   · 合成自动改走 `WorldSynthesisContinuousNoise`（见 `NoteRenderer`）；
    ///   · **落盘缓存停用**（避免与旧格式混用；内存缓存照常工作）。
    ///
    /// ⚠ **实测音质失真（真机确认），不要用它** ✗：
    /// 我们只是把"谐波谱 + stretch=1.0 + 固定 seed"喂进新入口，**并不知道这些参数的真正语义**
    /// （OpenUTAU 里它配合的是 `HnAnalysisF0In` 的谐波分离与 `stretch` 的用法，我们只拿到签名）。
    /// 想继续这条线，必须先弄清 OpenUTAU 内部怎么用它（例如反编译/读它的调用点），而不是照签名硬填。
    /// </summary>
    public static readonly bool UseHnAnalysis = false;

    static AnalysisCache() {
        if (Environment.GetEnvironmentVariable("OULIVE_SYNTH") == "hn") {
            Console.Error.WriteLine("[engine] 注意：检测到 OULIVE_SYNTH=hn，但该实验通路（谐波/噪声分离 + " +
                                    "连续噪声）**已停用**（实测音质失真）——本次按**经典通路**渲染；" +
                                    "请删除该环境变量以免混淆（环境变量要重启 FL 才会在引擎进程生效）");
        }
    }

    static AnalyzedSample Analyze(string wavPath, RenderConfig config) {
        var (raw, sourceRate) = WavReader.Read(wavPath);
        var samples = WavReader.ResampleLinear(raw, sourceRate, config.SampleRate);
        if (samples.Length == 0) throw new InvalidDataException($"{wavPath}: 空音频");
        double[] f0, sp, ap;
        double[]? spHarmonic = null;
        if (UseHnAnalysis) {
            Worldline.AnalyzeHn(config, samples, out f0, out sp, out spHarmonic, out ap);
        } else {
            Worldline.Analyze(config, samples, out f0, out sp, out ap);
        }
        int frames = f0.Length;
        double max = 0;
        foreach (var s in samples) max = Math.Max(max, Math.Abs(s));
        return new AnalyzedSample {
            WavPath = wavPath,
            Config = config,
            Samples = samples,
            F0 = f0,
            Sp = sp,
            Ap = ap,
            Frames = frames,
            WavMax = max,
            SpHarmonic = spHarmonic,
        };
    }

    // ---------------------------------------------------------------- 落盘缓存（M0-7）

    /// <summary>落盘缓存的格式版本；布局或分析参数语义变化时必须 +1（旧文件自动失效）。</summary>
    const int DiskFormatVersion = 1;
    static readonly byte[] DiskMagic = "OUAN"u8.ToArray();

    string DiskPathOf(string wavPath, RenderConfig config) {
        var fi = new FileInfo(wavPath);
        string identity = $"{Path.GetFullPath(wavPath)}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}|{config.Key}|v{DiskFormatVersion}";
        ulong hash = Fnv1a64(identity);
        return Path.Combine(DiskCacheDirectory!, $"an-{hash:x16}.bin");
    }

    static ulong Fnv1a64(string text) {
        ulong hash = 14695981039346656037UL;
        foreach (char c in text) {
            hash ^= c;
            hash *= 1099511628211UL;
        }
        return hash;
    }

    /// <summary>尝试从落盘缓存读取；格式不符/文件损坏一律返回 null（当作未命中，不抛异常）。</summary>
    AnalyzedSample? TryLoadFromDisk(string wavPath, RenderConfig config) {
        if (DiskCacheDirectory == null) return null;
        string path = DiskPathOf(wavPath, config);
        if (!File.Exists(path)) return null;
        try {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);
            if (reader.ReadBytes(4).AsSpan().SequenceEqual(DiskMagic) == false) return null;
            if (reader.ReadInt32() != DiskFormatVersion) return null;
            int sampleRate = reader.ReadInt32();
            int hopSize = reader.ReadInt32();
            int fftSize = reader.ReadInt32();
            int frames = reader.ReadInt32();
            int sampleCount = reader.ReadInt32();
            double wavMax = reader.ReadDouble();
            if (sampleRate != config.SampleRate || hopSize != config.HopSize || fftSize != config.FftSize) return null;
            if (frames <= 0 || sampleCount <= 0) return null;
            int spSize = config.SpSize;

            var samples = new float[sampleCount];
            ReadFloats(reader, samples);
            var f0 = new double[frames];
            ReadDoubles(reader, f0);
            var sp = new double[(long)frames * spSize];
            ReadDoubles(reader, sp);
            var ap = new double[(long)frames * spSize];
            ReadDoubles(reader, ap);

            Interlocked.Increment(ref _diskHits);
            return new AnalyzedSample {
                WavPath = wavPath, Config = config, Samples = samples, F0 = f0, Sp = sp, Ap = ap,
                Frames = frames, WavMax = wavMax,
            };
        } catch {
            Interlocked.Increment(ref _diskFailures);
            return null;
        }
    }

    void SaveToDisk(AnalyzedSample sample) {
        if (DiskCacheDirectory == null) return;
        try {
            Directory.CreateDirectory(DiskCacheDirectory);
            string path = DiskPathOf(sample.WavPath, sample.Config);
            string temp = path + ".tmp";
            using (var stream = File.Create(temp))
            using (var writer = new BinaryWriter(stream)) {
                writer.Write(DiskMagic);
                writer.Write(DiskFormatVersion);
                writer.Write(sample.Config.SampleRate);
                writer.Write(sample.Config.HopSize);
                writer.Write(sample.Config.FftSize);
                writer.Write(sample.Frames);
                writer.Write(sample.Samples.Length);
                writer.Write(sample.WavMax);
                WriteFloats(writer, sample.Samples);
                WriteDoubles(writer, sample.F0);
                WriteDoubles(writer, sample.Sp);
                WriteDoubles(writer, sample.Ap);
            }
            File.Move(temp, path, overwrite: true);
            Interlocked.Increment(ref _diskWrites);
            Interlocked.Add(ref _diskBytesEstimate, new FileInfo(path).Length);
            MaybeTrimDisk();
        } catch (Exception e) {
            Interlocked.Increment(ref _diskFailures);
            Console.Error.WriteLine($"[cache] 写落盘缓存失败（不影响运行）：{e.Message}");
        }
    }

    /// <summary>
    /// 落盘缓存总量上限（默认 1.5 GB，`OULIVE_CACHE_MAX_MB` 可覆盖；0 或负数 = 不限制）。
    ///
    /// 为什么必须有：真实音源 822 个文件、每个文件的 48 kHz 分析约 10 MB 量级，
    /// 实测这个目录长到过 **3.86 GB**（R-33）。
    /// </summary>
    public long MaxDiskBytes { get; set; } = ReadMaxDiskBytes();

    static long ReadMaxDiskBytes() {
        string? raw = Environment.GetEnvironmentVariable("OULIVE_CACHE_MAX_MB");
        if (long.TryParse(raw, out long mb)) return mb <= 0 ? 0 : mb * 1024 * 1024;
        // **V87：默认从 1500 MB 提到 6000 MB** ✗→✓
        // 真机现象："第一次演奏严重卡顿，重弹几遍就顺了"。量测发现：
        // 分析数据约 **10 MB/文件**（该音源 816 个 wav）⇒ 工作集 3–5 GB ✗，
        // 而 1500 MB 上限意味着**缓存一直在淘汰自己刚写的东西** ✗
        // （实测：一轮预热后缓存文件数 276 → **134**，越跑越少 ✓✓）。
        // 于是每个会话都要重新分析大部分文件 ⇒ 第一次弹到就卡 ✓✓。
        // 磁盘紧张时用 `OULIVE_CACHE_MAX_MB` 调回去（例如 1500）✓。
        return 6000L * 1024 * 1024;
    }

    long _diskBytesEstimate = -1;
    long _diskEvictions;

    /// <summary>被淘汰掉的落盘缓存文件数（诊断用）。</summary>
    public long DiskEvictions => Interlocked.Read(ref _diskEvictions);

    /// <summary>落盘缓存的当前总量（字节）；目录不存在时为 0。</summary>
    public long DiskBytes {
        get {
            if (DiskCacheDirectory == null) return 0;
            try {
                var dir = new DirectoryInfo(DiskCacheDirectory);
                return dir.Exists ? dir.GetFiles("an-*.bin").Sum(f => f.Length) : 0;
            } catch {
                return 0;
            }
        }
    }

    /// <summary>
    /// 超限就按"写入时间从旧到新"淘汰到 80% 上限（留余量，避免每次写盘都淘汰）。
    ///
    /// 说明：这里用**创建时间**近似 LRU，而不是精确的"最后使用时间"——
    /// 精确 LRU 需要在每次命中时写文件元数据，而磁盘命中可能发生在按键路径上，
    /// 不值得为此加 I/O。对"启动时批量预热、之后重复使用同一批样本"的负载，两者基本等价。
    /// </summary>
    void MaybeTrimDisk() {
        if (DiskCacheDirectory == null || MaxDiskBytes <= 0) return;
        // 增量估算：首次未知时扫一遍目录（只发生一次），之后靠每次写盘累加。
        // 早先用"每 8 次写盘统计一次"，结果短跑（只写 4 个文件）永远触发不了淘汰（实测漏检）。
        long estimate = Interlocked.Read(ref _diskBytesEstimate);
        if (estimate < 0) {
            estimate = DiskBytes;
            Interlocked.Exchange(ref _diskBytesEstimate, estimate);
        }
        if (estimate <= MaxDiskBytes) return;
        try {
            var dir = new DirectoryInfo(DiskCacheDirectory);
            if (!dir.Exists) return;
            var files = dir.GetFiles("an-*.bin");
            long total = files.Sum(f => f.Length);
            long target = (long)(MaxDiskBytes * 0.8);
            int removed = 0;
            if (total > MaxDiskBytes) {
                foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc)) {
                    long length = file.Length;
                    file.Delete();
                    total -= length;
                    removed++;
                    if (total <= target) break;
                }
            }
            Interlocked.Exchange(ref _diskBytesEstimate, total);
            if (removed > 0) {
                Interlocked.Add(ref _diskEvictions, removed);
                Console.Error.WriteLine($"[cache] 落盘缓存超限（上限 {MaxDiskBytes / 1024 / 1024} MB），" +
                                        $"已淘汰 {removed} 个文件，现 {total / 1024 / 1024} MB");
            }
        } catch (Exception e) {
            Interlocked.Increment(ref _diskFailures);
            Console.Error.WriteLine($"[cache] 淘汰落盘缓存失败（不影响运行）：{e.Message}");
            Interlocked.Exchange(ref _diskBytesEstimate, -1);
        }
    }

    static void ReadFloats(BinaryReader reader, float[] target) {
        var bytes = reader.ReadBytes(target.Length * sizeof(float));
        if (bytes.Length != target.Length * sizeof(float)) throw new EndOfStreamException();
        Buffer.BlockCopy(bytes, 0, target, 0, bytes.Length);
    }

    static void ReadDoubles(BinaryReader reader, double[] target) {
        var bytes = reader.ReadBytes(target.Length * sizeof(double));
        if (bytes.Length != target.Length * sizeof(double)) throw new EndOfStreamException();
        Buffer.BlockCopy(bytes, 0, target, 0, bytes.Length);
    }

    static void WriteFloats(BinaryWriter writer, float[] source) {
        var bytes = new byte[source.Length * sizeof(float)];
        Buffer.BlockCopy(source, 0, bytes, 0, bytes.Length);
        writer.Write(bytes);
    }

    static void WriteDoubles(BinaryWriter writer, double[] source) {
        var bytes = new byte[source.Length * sizeof(double)];
        Buffer.BlockCopy(source, 0, bytes, 0, bytes.Length);
        writer.Write(bytes);
    }
}
