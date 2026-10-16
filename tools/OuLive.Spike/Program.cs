using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OuLive.Protocol;
using OuLive.Render;
using OuLive.Render.Testing;

namespace OuLive.Spike;

/// <summary>
/// M0 尖峰：在**没有 DAW、没有插件**的情况下度量实时渲染路径，并把结果写成 artifacts/spike.md。
///
/// 六节分别回答：
///   1. 协议层（共享内存环）能不能用？
///   2. 测试音源
///   3. 分析缓存预热的代价
///   4. 按键 → 首样本要多久？按键路径上分配了多少内存？（M0-9）
///   5. 分块合成的块边界干净吗？（M0-10）
///   6. 不同宿主块长下首块该多大、算得完吗？（M0-11）
/// </summary>
public static class Program {
    const int NoteMs = 300;
    const int Tone = 69;              // A4 = 440 Hz
    const int WarmIterations = 300;
    const int CrossfadeFrames = 1;
    const int SteadyChunkFrames = 3;  // 与引擎默认一致（见 §6 的取舍表）

    public static int Main(string[] args) {
        Console.OutputEncoding = Encoding.UTF8;
        try {
            return Run(args);
        } catch (Exception e) {
            Console.Error.WriteLine($"\n[失败] {e.GetType().Name}: {e.Message}");
            Console.Error.WriteLine(e.StackTrace);
            return 1;
        }
    }

    static int Run(string[] args) {
        if (args.Contains("--abi")) {
            PrintAbi();
            return 0;
        }
        if (args.Contains("--diskcache")) {
            return DiskCacheCheck(FindRepoRoot());
        }
        if (args.Contains("--render")) {
            return RenderNoteToWav(args);
        }
        if (args.Contains("--ab")) {
            return CompareWavs(args);
        }
        if (args.Contains("--streamcheck")) {
            return StreamCheck(args);
        }
        if (args.Contains("--voicebank")) {
            return InspectVoicebank(args);
        }
        if (args.Contains("--analyze")) {
            return AnalyzeWav(args);
        }
        if (args.Contains("--map")) {
            return MapToSource(args);
        }
        if (args.Contains("--spectra")) {
            return CompareSpectra(args);
        }
        if (args.Contains("--slice")) {
            return SliceWav(args);
        }
        if (args.Contains("--watchdog")) {
            return RunWatchdog(args);
        }
        if (args.Contains("--diff")) {
            return DiffWavs(args);
        }
        if (args.Contains("--control-plane")) {
            return RunControlPlane(args);
        }
        if (args.Contains("--diff-envelope")) {
            return DiffEnvelope(args);
        }
        if (args.Contains("--periodicity-frames")) {
            return AnalyzePeriodicityFrames(args);
        }
        if (args.Contains("--pitch-frames")) {
            return AnalyzePitchFrames(args);
        }
        if (args.Contains("--periodicity")) {
            return AnalyzePeriodicity(args);
        }
        if (args.Contains("--notes")) {
            return AnalyzeNoteSegments(args);
        }
        string repoRoot = FindRepoRoot();
        string voicebankDir = Path.Combine(repoRoot, "testdata", "synth-voicebank");
        string artifactsDir = Path.Combine(repoRoot, "artifacts");
        Directory.CreateDirectory(artifactsDir);
        var log = new List<string>();
        void Say(string s = "") {
            Console.WriteLine(s);
            log.Add(s);
        }

        Say("== OpenUtauLive · M0 尖峰 ==");
        Say($"仓库根   : {repoRoot}");
        Say($"构建配置 : {(IsDebug() ? "Debug（延迟数字会偏低，请用 Release 复测）" : "Release")}");
        Say($"worldline: 已加载（30 帧@44.1k 的输出样本数 = {Worldline.WorldSynthesisSampleCount(30, 10.0, 44100)}）");

        // ---------------------------------------------------------------- 1
        Say();
        Say("[1/6] 协议层自检（共享内存环 + 事件环 + 参数快照 + 心跳）");
        ProtocolLayout.Assert();
        string shmName = ProtocolLayout.SharedMemoryName(Guid.NewGuid().ToString("N"));
        using (var shm = OuLiveSharedMemory.Create(shmName, 48000, 2, ringFrames: 4096, eventCapacity: 1024, paramCount: 16)) {
            var write = new float[128 * 2];
            for (int i = 0; i < 128; i++) {
                write[i * 2] = i * 0.001f;
                write[i * 2 + 1] = -i * 0.001f;
            }
            shm.WriteAudio(1000, write);
            shm.CommitAudio(1000 + 128);
            var read = new float[128 * 2];
            int got = shm.ReadAudio(1000, read);
            float maxDiff = 0;
            for (int i = 0; i < read.Length; i++) maxDiff = Math.Max(maxDiff, Math.Abs(read[i] - write[i]));
            int notReady = shm.ReadAudio(10_000_000, read);

            bool pushed = shm.TryPushEvent(new OuLiveEvent { Type = (int)OuLiveEventType.NoteOn, A = 69, B = 0, Value = 1f, SampleTime = 12345 });
            bool popped = shm.TryPopEvent(out var ev);

            var paramValues = new float[16];
            paramValues[0] = 0.25f;
            paramValues[1] = 0.75f;
            shm.PublishParams(paramValues);
            var paramBack = new float[16];
            int paramCount = shm.ReadParams(paramBack);
            shm.Beat(1000, Environment.ProcessId);
            bool alive = shm.IsEngineAlive(1000);

            Say($"  音频环读写      : 读回 {got} 帧, 最大偏差 {maxDiff:E2}  {(maxDiff == 0 ? "OK" : "**异常**")}");
            Say($"  未就绪判定      : 越界读取返回 {notReady} 帧 {(notReady == 0 ? "OK" : "**异常**")}");
            Say($"  事件环          : push={pushed} pop={popped} tone={ev.A} time={ev.SampleTime} {(popped && ev.A == 69 ? "OK" : "**异常**")}");
            Say($"  参数快照        : 读回 {paramCount} 个 [1]={paramBack[1]:F2} {(paramCount == 16 && Math.Abs(paramBack[1] - 0.75f) < 1e-6 ? "OK" : "**异常**")}");
            Say($"  心跳            : alive={alive} {(alive ? "OK" : "**异常**")}");
        }

        // ---------------------------------------------------------------- 2
        Say();
        Say("[2/6] 测试音源");
        SyntheticVoicebank.Generate(voicebankDir);
        var voicebank = Voicebank.Load(voicebankDir);
        var cfg = RenderConfig.ForSampleRate(44100);
        Say($"  音源            : {voicebank.Name}, {voicebank.Entries.Count} 条 oto, {voicebank.DistinctWavFiles.Count()} 个 wav");
        Say($"  渲染配置        : {cfg}");

        // ---------------------------------------------------------------- 3
        Say();
        Say("[3/6] 分析缓存预热（「冷启动」的代价，只付一次）");
        var cache = new AnalysisCache(maxBytes: 256L * 1024 * 1024);
        var prewarmWatch = Stopwatch.StartNew();
        int prewarmed = cache.Prewarm(voicebank.DistinctWavFiles, cfg);
        prewarmWatch.Stop();
        double totalSourceSeconds = 0;
        foreach (var f in voicebank.DistinctWavFiles) {
            var (s, r) = WavReader.Read(f);
            totalSourceSeconds += (double)s.Length / r;
        }
        if (cache.PrewarmFailures.Count > 0) {
            Say($"  **预热失败 {cache.PrewarmFailures.Count} 个**：{cache.PrewarmFailures[0]}");
        }
        Say($"  预热            : {prewarmed} 个文件 / 源音频 {totalSourceSeconds:F2} s, 用时 {prewarmWatch.Elapsed.TotalMilliseconds:F1} ms");
        Say($"  缓存占用        : {cache.Bytes / 1024.0 / 1024.0:F2} MB（{cache.Bytes / Math.Max(1.0, totalSourceSeconds) / 1024 / 1024:F2} MB / 秒源音频）");
        Say($"  等价实时率      : {totalSourceSeconds / prewarmWatch.Elapsed.TotalSeconds:F1}x（越大越好，这是可缓存的证据）");

        var entry = voicebank.Entries.First(e => e.Alias == "a");
        var analyzed = cache.Get(voicebank.WavPathOf(entry), cfg);
        var spec = FromOto(entry, Tone, NoteMs);

        if (args.Contains("--matrix")) {
            RunMatrix(analyzed, cfg, spec);
            return 0;
        }

        // ---------------------------------------------------------------- 4
        Say();
        Say($"[4/6] 按键路径（{WarmIterations} 次；音符 {NoteMs} ms，f0={MusicMath.ToneToFreq(Tone):F1} Hz）");
        int firstChunkFrames = FirstChunkFramesFor(128, cfg.HopSize);
        var featureTimes = new double[WarmIterations];
        var chunkTimes = new double[WarmIterations];
        var fullTimes = new double[WarmIterations];
        var keyPress = new double[WarmIterations];
        var firstChunk = new float[firstChunkFrames * cfg.HopSize];
        long[] keyPressAlloc = new long[WarmIterations];
        long fullAlloc = 0;

        // 预热 ArrayPool：首次租借会分配，不能算进"按键路径分配"。
        // 而且要用**和被测路径相同的请求大小**预热，否则第一次测量会包含 pool 扩容。
        for (int i = 0; i < 32; i++) {
            new NoteRenderer(analyzed, cfg, spec).RenderChunkInto(0, firstChunkFrames, firstChunk);
        }

        // 复用计时器：Stopwatch.StartNew() 自己会分配对象，会污染"按键路径分配"的测量。
        var watch = new Stopwatch();

        for (int i = 0; i < WarmIterations; i++) {
            long before = GC.GetAllocatedBytesForCurrentThread();
            watch.Restart();
            var renderer = new NoteRenderer(analyzed, cfg, spec);   // M0-9：不应再分配特征数组
            renderer.RenderChunkInto(0, firstChunkFrames, firstChunk);
            watch.Stop();
            keyPress[i] = watch.Elapsed.TotalMilliseconds;
            keyPressAlloc[i] = GC.GetAllocatedBytesForCurrentThread() - before;
            _ = featureTimes[i];

            watch.Restart();
            renderer.RenderChunkInto(0, firstChunkFrames, firstChunk);
            watch.Stop();
            chunkTimes[i] = watch.Elapsed.TotalMilliseconds;

            long fullBefore = GC.GetAllocatedBytesForCurrentThread();
            watch.Restart();
            var full = renderer.RenderFull();
            watch.Stop();
            fullAlloc = GC.GetAllocatedBytesForCurrentThread() - fullBefore;
            fullTimes[i] = watch.Elapsed.TotalMilliseconds;
            GC.KeepAlive(full);
        }

        Say($"  首块 {firstChunkFrames} 帧 = {firstChunkFrames * cfg.FrameMs:F0} ms（覆盖 128 采样块的 {firstChunkFrames * cfg.HopSize / 128.0:F1} 倍）");
        Say($"  按键 → 首样本  : best {Best(keyPress):F3} / p50 {Percentile(keyPress, 50):F3} / p95 {Percentile(keyPress, 95):F3} / max {keyPress.Max():F3} ms");
        Say($"  整音合成({NoteMs} ms): best {Best(fullTimes):F3} / p95 {Percentile(fullTimes, 95):F3} ms → 持续演唱 {Best(fullTimes) / NoteMs * 100:F1}% 单核（best）");
        long keyPressAllocMax = keyPressAlloc.Max();
        Say($"  [M0-9] 按键路径分配: max {keyPressAllocMax} B / 平均 {keyPressAlloc.Average():F0} B  {(keyPressAllocMax <= 4096 ? "→ 已池化 OK" : "→ **仍在分配**")}");
        Say($"  [M0-9] 整音返回数组: {fullAlloc / 1024.0:F1} KB（调用方持有的结果数组，引擎侧可用复用缓冲消除）");

        // ---------------------------------------------------------------- 5
        Say();
        Say($"[5/6] 块边界质量（M0-10）：朴素分块 vs 交叉淡化分块（稳态块长 {SteadyChunkFrames} 帧，交叉淡化 {CrossfadeFrames} 帧）");
        var reference = new NoteRenderer(analyzed, cfg, spec).RenderFull();

        // (a) 朴素分块：每块 [k*chunk, (k+1)*chunk) 直接拼接
        var naive = new float[reference.Length];
        var naiveBoundaries = new List<int>();
        var naiveRenderer = new NoteRenderer(analyzed, cfg, spec);
        var tmp = new float[SteadyChunkFrames * cfg.HopSize];
        for (int frame = 0; frame < naiveRenderer.Frames; frame += SteadyChunkFrames) {
            int count = Math.Min(SteadyChunkFrames, naiveRenderer.Frames - frame);
            naiveRenderer.RenderChunkInto(frame, count, tmp.AsSpan(0, count * cfg.HopSize));
            Array.Copy(tmp, 0, naive, frame * cfg.HopSize, count * cfg.HopSize);
            if (frame > 0) naiveBoundaries.Add(frame * cfg.HopSize);
        }

        // (b) 流式分块 + 相位对齐 + 交叉淡化，扫几种块长看"质量 vs CPU"
        var naiveRatio = BoundaryJumpRatio(reference, naive, naiveBoundaries);
        var (naiveEnv, naiveEnvFrame) = MaxRelFrameEnergyDiff(reference, naive, cfg.HopSize);
        int pad = NoteRenderer.PaddingFrames;
        Say($"  朴素分块（{SteadyChunkFrames} 帧直拼）: 边界突跳 {naiveRatio:F2}x，帧能量差 {naiveEnv:P1}（第 {naiveEnvFrame} 帧）← 反面参照");
        Say("  块长  边界突跳  能量中位  >10%帧  最差帧  流式CPU/路  窗口开销  说明");
        double streamRatio = double.NaN, streamMedian = 1, streamWorst = 1;
        int streamOver10 = 99;
        bool crossfadeOk = false;
        foreach (int chunkFrames in new[] { 2, 3, 4, 6, 10 }) {
            var streamed = new float[reference.Length];
            var boundaries = new List<int>();
            for (int rep = 0; rep < 2; rep++) StreamRender(new NoteRenderer(analyzed, cfg, spec), streamed, boundaries, chunkFrames);
            boundaries.Clear();
            var streamWatch = Stopwatch.StartNew();
            StreamRender(new NoteRenderer(analyzed, cfg, spec), streamed, boundaries, chunkFrames);
            streamWatch.Stop();
            double ratio = BoundaryJumpRatio(reference, streamed, boundaries);
            var (worst, _) = MaxRelFrameEnergyDiff(reference, streamed, cfg.HopSize);
            var (median, over5, over10, frameCount) = FrameEnergyStats(reference, streamed, cfg.HopSize);
            double cpu = streamWatch.Elapsed.TotalMilliseconds / NoteMs * 100;
            double overhead = (double)(chunkFrames + 2 * pad) / (chunkFrames - CrossfadeFrames);
            string note = chunkFrames == SteadyChunkFrames ? " ← 默认" : "";
            Say($"  {chunkFrames,4}  {ratio,8:F2}x  {median,8:P1}  {over10,6}/{frameCount - 1}  {worst,6:P1}  {cpu,9:F1}%  {overhead,7:F2}x  " +
                $"{(ratio <= 1.2 ? "边界干净" : "**有台阶**")}{note}");
            if (chunkFrames == SteadyChunkFrames) {
                streamRatio = ratio;
                streamMedian = median;
                streamOver10 = over10;
                streamWorst = worst;
                // 判据用**分布**而不是最差帧：相位重置本身会让个别帧有 ~1-2 dB 起伏，
                // 真正要防的是"每块都抖"（中位大）或"多处尖峰"（>10% 的帧多）。
                crossfadeOk = ratio <= 1.2 && median <= 0.05 && over10 <= 2;
                WavReader.WriteMono16(Path.Combine(artifactsDir, "note-crossfaded.wav"), streamed, cfg.SampleRate);
            }
        }
        Say($"  说明  : 能量差跳过最后一帧（流式渲染刻意淡出末尾一个交叉淡化长度以去咔哒）");
        Say($"  [M0-10] 判据  : 突跳 ≤1.2x 且 能量中位 ≤5% 且 >10% 的帧 ≤2  " +
            $"(默认块长 {SteadyChunkFrames} 帧: 突跳 {streamRatio:F2}x, 中位 {streamMedian:P1}, >10% {streamOver10} 帧, 最差 {streamWorst:P1})  " +
            $"{(crossfadeOk ? "→ 通过" : "→ **未通过**")}");

        // ---------------------------------------------------------------- 6
        Say();
        Say("[6/6] 首块尺寸与宿主块长（M0-11）");
        Say("  宿主块  首块帧数  覆盖时长   首块耗时(best)  余量(覆盖/耗时)");
        double worstMargin = double.MaxValue;
        foreach (int block in new[] { 64, 128, 256, 512, 1024, 2048 }) {
            int firstFrames = FirstChunkFramesFor(block, cfg.HopSize);
            var r = new NoteRenderer(analyzed, cfg, spec);
            var buf = new float[firstFrames * cfg.HopSize];
            double best = double.MaxValue;
            for (int rep = 0; rep < 50; rep++) {
                var sw = Stopwatch.StartNew();
                r.RenderChunkInto(0, firstFrames, buf);
                sw.Stop();
                best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
            }
            double coveredMs = firstFrames * cfg.FrameMs;
            double margin = coveredMs / best;
            worstMargin = Math.Min(worstMargin, margin);
            Say($"  {block,6}  {firstFrames,8}  {coveredMs,8:F1} ms  {best,12:F3} ms  {margin,12:F1}x");
        }
        bool firstChunkOk = worstMargin >= 2.0;
        Say($"  [M0-11] 判据     : 余量 ≥2x（算得比播得快）  {(firstChunkOk ? "→ 通过" : "→ **未通过**")}");

        // ---------------------------------------------------------------- 产物
        Say();
        Say("产物");
        string noteWav = Path.Combine(artifactsDir, $"note-{Tone}-{NoteMs}ms.wav");
        WavReader.WriteMono16(noteWav, reference, cfg.SampleRate);
        WavReader.WriteMono16(Path.Combine(artifactsDir, "note-naive-chunked.wav"), naive, cfg.SampleRate);
        Say($"  试听            : {noteWav} / note-naive-chunked.wav / note-crossfaded.wav");

        string reportPath = Path.Combine(artifactsDir, "spike.md");
        var report = new StringBuilder();
        report.AppendLine("# M0 尖峰结果（自动生成）");
        report.AppendLine();
        report.AppendLine($"- 时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        report.AppendLine($"- 机器：{Environment.MachineName} / {Environment.ProcessorCount} 逻辑核 / .NET {Environment.Version}");
        report.AppendLine($"- 配置：{cfg}，音符 {NoteMs} ms，f0 = {MusicMath.ToneToFreq(Tone):F1} Hz，迭代 {WarmIterations} 次");
        report.AppendLine();
        report.AppendLine("```");
        foreach (var line in log) report.AppendLine(line);
        report.AppendLine("```");
        File.WriteAllText(reportPath, report.ToString(), new UTF8Encoding(false));
        Say($"  报告            : {reportPath}");

        bool pass = keyPressAllocMax <= 4096
            && crossfadeOk
            && firstChunkOk
            && Percentile(keyPress, 95) < 5.0;
        Say();
        Say(pass
            ? $"== 结论：M0-9/10/11 全部通过（按键 p95 {Percentile(keyPress, 95):F3} ms，分配 {keyPressAllocMax} B，边界 {streamRatio:F2}x）=="
            : $"== 结论：未通过（p95 {Percentile(keyPress, 95):F3} ms，分配 {keyPressAllocMax} B，边界 {streamRatio:F2}x，首块余量 {worstMargin:F1}x）==");
        return pass ? 0 : 2;
    }

    /// <summary>块长 × 斜坡形状的对比矩阵（选默认值时用）。</summary>
    static void RunMatrix(AnalyzedSample analyzed, RenderConfig cfg, NoteSpec spec) {
        var reference = new NoteRenderer(analyzed, cfg, spec).RenderFull();
        Console.WriteLine("== 块长 × 斜坡形状 ==");
        Console.WriteLine("  块长  斜坡     边界突跳   帧能量差   流式CPU/路");
        foreach (int chunk in new[] { 2, 3, 4, 6, 10 }) {
            foreach (bool equalPower in new[] { false, true }) {
                StreamingNoteRenderer.UseEqualPowerRamp = equalPower;
                var dst = new float[reference.Length];
                var bounds = new List<int>();
                StreamRender(new NoteRenderer(analyzed, cfg, spec), dst, bounds, chunk);   // 预热
                bounds.Clear();
                var watch = Stopwatch.StartNew();
                StreamRender(new NoteRenderer(analyzed, cfg, spec), dst, bounds, chunk);
                watch.Stop();
                double ratio = BoundaryJumpRatio(reference, dst, bounds);
                var (env, _) = MaxRelFrameEnergyDiff(reference, dst, cfg.HopSize);
                var (median, over5, over10, frames) = FrameEnergyStats(reference, dst, cfg.HopSize);
                Console.WriteLine($"  {chunk,4}  {(equalPower ? "等功率" : "线性  ")}  {ratio,8:F2}x  {env,9:P1}  " +
                                  $"中位 {median:P1}  >5% 的帧 {over5}/{frames}  >10% {over10}  {watch.Elapsed.TotalMilliseconds / NoteMs * 100,9:F1}%");
            }
        }
        StreamingNoteRenderer.UseEqualPowerRamp = false;
    }

    /// <summary>帧能量差的分布：中位数、超 5% / 超 10% 的帧数、总帧数。</summary>
    static (double Median, int Over5, int Over10, int Frames) FrameEnergyStats(float[] a, float[] b, int frameSamples) {
        var diffs = new List<double>();
        int frames = Math.Min(a.Length, b.Length) / frameSamples;
        for (int f = 0; f < frames - 1; f++) {
            int start = f * frameSamples;
            double ea = 0, eb = 0;
            for (int i = 0; i < frameSamples; i++) {
                ea += (double)a[start + i] * a[start + i];
                eb += (double)b[start + i] * b[start + i];
            }
            double ra = Math.Sqrt(ea), rb = Math.Sqrt(eb);
            diffs.Add(Math.Abs(ra - rb) / Math.Max(1e-9, Math.Max(ra, rb)));
        }
        diffs.Sort();
        double median = diffs.Count == 0 ? 0 : diffs[diffs.Count / 2];
        return (median, diffs.Count(d => d > 0.05), diffs.Count(d => d > 0.10), diffs.Count);
    }

    /// <summary>用流式渲染器把一个音符完整渲染进 dst（含相位对齐与交叉淡化）。</summary>
    static void StreamRender(NoteRenderer renderer, float[] dst, List<int> boundaries, int chunkFrames) {
        using var stream = new StreamingNoteRenderer(renderer, CrossfadeFrames);
        int guard = 0;
        while (!stream.IsRendered && guard++ < 100000) {
            stream.RenderNext(chunkFrames, (pos, span) => {
                span.CopyTo(dst.AsSpan((int)pos));
                if (pos > 0) boundaries.Add((int)pos);
            });
        }
        stream.Flush((pos, span) => span.CopyTo(dst.AsSpan((int)pos)));
    }

    /// <summary>首块帧数：覆盖宿主一个块 + 一帧余量，且至少 2 帧（worldline 需要末尾多带帧）。</summary>
    static int FirstChunkFramesFor(int hostBlockSamples, int hopSize) =>
        Math.Max(2, (int)Math.Ceiling((double)hostBlockSamples / hopSize) + 1);

    /// <summary>块边界处的相邻样本突跳，相对"该处附近的正常跳变"。</summary>
    static double BoundaryJumpRatio(float[] reference, float[] signal, List<int> boundaries) =>
        WorstBoundary(reference, signal, boundaries, 441).Ratio;

    /// <summary>找出最差的那个边界（位置/跳变/局部正常跳变），用于定位问题。</summary>
    static (double Ratio, int Index, int Position, double Jump, double LocalMax) WorstBoundary(
            float[] reference, float[] signal, List<int> boundaries, int frameSamples) {
        double worst = 0;
        int worstIndex = -1, worstPos = -1;
        double worstJump = 0, worstLocal = 0;
        for (int b = 0; b < boundaries.Count; b++) {
            int position = boundaries[b];
            if (position <= 0 || position >= signal.Length) continue;
            double localMax = 0;
            for (int i = Math.Max(1, position - 5 * frameSamples); i < Math.Min(reference.Length, position + 5 * frameSamples); i++) {
                localMax = Math.Max(localMax, Math.Abs(reference[i] - reference[i - 1]));
            }
            double jump = 0;
            for (int i = Math.Max(1, position - 2); i < Math.Min(signal.Length, position + 3); i++) {
                jump = Math.Max(jump, Math.Abs(signal[i] - signal[i - 1]));
            }
            double ratio = jump / Math.Max(1e-9, localMax);
            if (ratio > worst) {
                worst = ratio;
                worstIndex = b;
                worstPos = position;
                worstJump = jump;
                worstLocal = localMax;
            }
        }
        return (worst, worstIndex, worstPos, worstJump, worstLocal);
    }

    /// <summary>
    /// 逐 10 ms 帧的能量包络最大相对差（相位差听不出来，包络差听得出来）。
    /// **跳过最后一帧**：流式渲染器会刻意把音符末尾一个交叉淡化长度淡出（去咔哒），
    /// 而参考的"整段渲染"没有这个淡出，直接比较会得到假警报。
    /// </summary>
    static (double Worst, int Frame) MaxRelFrameEnergyDiff(float[] a, float[] b, int frameSamples) {
        double worst = 0;
        int worstFrame = -1;
        int frames = Math.Min(a.Length, b.Length) / frameSamples;
        for (int f = 0; f < frames - 1; f++) {
            int start = f * frameSamples;
            double ea = 0, eb = 0;
            for (int i = 0; i < frameSamples; i++) {
                ea += (double)a[start + i] * a[start + i];
                eb += (double)b[start + i] * b[start + i];
            }
            double ra = Math.Sqrt(ea), rb = Math.Sqrt(eb);
            double rel = Math.Abs(ra - rb) / Math.Max(1e-9, Math.Max(ra, rb));
            if (rel > worst) {
                worst = rel;
                worstFrame = f;
            }
        }
        return (worst, worstFrame);
    }

    static double Best(double[] values) => values.Min();

    static double Percentile(double[] values, int percentile) {
        var sorted = values.OrderBy(v => v).ToArray();
        int index = (int)Math.Round(percentile / 100.0 * (sorted.Length - 1));
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    static bool IsDebug() {
#if DEBUG
        return true;
#else
        return false;
#endif
    }

    static string FindRepoRoot() {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null) {
            if (File.Exists(Path.Combine(dir.FullName, "docs", "00-architecture.md"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到仓库根（应包含 docs/00-architecture.md）");
    }

    /// <summary>把 oto 记录转成音符参数。cutoff 语义与 OpenUTAU 一致：正值 = 距文件尾。</summary>
    static NoteSpec FromOto(OtoEntry entry, int tone, double lengthMs) {
        double end = entry.CutoffMs > 0 ? -entry.CutoffMs : -entry.CutoffMs + entry.OffsetMs;
        return new NoteSpec {
            Tone = tone,
            LengthMs = lengthMs,
            OffsetMs = entry.OffsetMs,
            EndMs = end,
            ConsonantMs = entry.ConsonantMs,
            PreutteranceMs = entry.PreutteranceMs,
            Velocity = 1.0,
            Gain = 0.7,
        };
    }

    /// <summary>打印 C# 侧的布局数值，供 scripts/verify-abi.ps1 与 C 头逐行比对。</summary>
    static unsafe void PrintAbi() {
        ProtocolLayout.Assert();
        Console.WriteLine($"sizeof.header {Marshal.SizeOf<OuLiveHeader>()}");
        Console.WriteLine($"sizeof.event {Marshal.SizeOf<OuLiveEvent>()}");
        Console.WriteLine($"sizeof.params {sizeof(OuLiveParams)}");
        Console.WriteLine($"offset.magic {(long)Marshal.OffsetOf<OuLiveHeader>(nameof(OuLiveHeader.Magic))}");
        Console.WriteLine($"offset.abi_version {(long)Marshal.OffsetOf<OuLiveHeader>(nameof(OuLiveHeader.AbiVersion))}");
        Console.WriteLine($"offset.sample_rate {(long)Marshal.OffsetOf<OuLiveHeader>(nameof(OuLiveHeader.SampleRate))}");
        Console.WriteLine($"offset.ring_frames {(long)Marshal.OffsetOf<OuLiveHeader>(nameof(OuLiveHeader.RingFrames))}");
        Console.WriteLine($"offset.param_count {(long)Marshal.OffsetOf<OuLiveHeader>(nameof(OuLiveHeader.ParamCount))}");
        Console.WriteLine($"offset.flags {(long)Marshal.OffsetOf<OuLiveHeader>(nameof(OuLiveHeader.Flags))}");
        Console.WriteLine($"offset.audio_write_head {(long)Marshal.OffsetOf<OuLiveHeader>(nameof(OuLiveHeader.AudioWriteHead))}");
        Console.WriteLine($"offset.audio_playhead {(long)Marshal.OffsetOf<OuLiveHeader>(nameof(OuLiveHeader.AudioPlayhead))}");
        Console.WriteLine($"offset.engine_heartbeat_ms {(long)Marshal.OffsetOf<OuLiveHeader>(nameof(OuLiveHeader.EngineHeartbeatMs))}");
        Console.WriteLine($"offset.underrun_count {(long)Marshal.OffsetOf<OuLiveHeader>(nameof(OuLiveHeader.UnderrunCount))}");
        Console.WriteLine($"offset.render_ahead_frames {(long)Marshal.OffsetOf<OuLiveHeader>(nameof(OuLiveHeader.RenderAheadFrames))}");
        Console.WriteLine($"offset.event_write_head {(long)Marshal.OffsetOf<OuLiveHeader>(nameof(OuLiveHeader.EventWriteHead))}");
        Console.WriteLine($"offset.event_read_head {(long)Marshal.OffsetOf<OuLiveHeader>(nameof(OuLiveHeader.EventReadHead))}");
        Console.WriteLine($"offset.event.type {(long)Marshal.OffsetOf<OuLiveEvent>(nameof(OuLiveEvent.Type))}");
        Console.WriteLine($"offset.event.a {(long)Marshal.OffsetOf<OuLiveEvent>(nameof(OuLiveEvent.A))}");
        Console.WriteLine($"offset.event.b {(long)Marshal.OffsetOf<OuLiveEvent>(nameof(OuLiveEvent.B))}");
        Console.WriteLine($"offset.event.value {(long)Marshal.OffsetOf<OuLiveEvent>(nameof(OuLiveEvent.Value))}");
        Console.WriteLine($"offset.event.sample_time {(long)Marshal.OffsetOf<OuLiveEvent>(nameof(OuLiveEvent.SampleTime))}");
        Console.WriteLine($"layout.event_ring_offset {ProtocolLayout.EventRingOffset}");
        Console.WriteLine($"layout.params_offset_1024 {ProtocolLayout.ParamsOffset(1024)}");
        Console.WriteLine($"layout.audio_offset_1024 {ProtocolLayout.AudioOffset(1024)}");
        Console.WriteLine($"layout.total_1024_4096_2 {ProtocolLayout.TotalBytes(1024, 4096, 2)}");
    }

    // ---------------------------------------------------------------- M0-7 落盘缓存验证

    /// <summary>
    /// 验证落盘分析缓存：首次真分析+写盘 → 二次全新内存缓存只读盘 → 与真分析逐字节比对，
    /// 再验证**缓存文件损坏时不会崩，而是回落成重新分析**。
    /// </summary>
    /// <summary>
    /// 等价判定：清音帧的谱包络是 NaN（用 != 会把"一致"误判为不一致），
    /// 而 worldline 的分析本身**不是逐位确定的**（同一段音频两次分析会在尾数低位差 ~1e-13，
    /// 实测 Sp[0] = 3F50EA4DDB6ACF08 vs 3F50EA4DDB21112F）。所以用相对容差比较。
    /// </summary>
    static bool BitsEqual(double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);
    static bool BitsEqual(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    const double Eps = 1e-6;   // 仅供粗校验使用（worldline 分析非逐位确定）
    static bool Same(double a, double b) {
        if (double.IsNaN(a) && double.IsNaN(b)) return true;
        if (double.IsInfinity(a) || double.IsInfinity(b)) return a.Equals(b);
        double scale = Math.Max(Math.Abs(a), Math.Abs(b));
        return Math.Abs(a - b) <= Eps * Math.Max(1.0, scale);
    }
    static bool Same(float a, float b) {
        if (float.IsNaN(a) && float.IsNaN(b)) return true;
        if (float.IsInfinity(a) || float.IsInfinity(b)) return a.Equals(b);
        double scale = Math.Max(Math.Abs((double)a), Math.Abs((double)b));
        return Math.Abs((double)a - b) <= Eps * Math.Max(1.0, scale);
    }

    static int DiskCacheCheck(string repoRoot) {
        Console.WriteLine("== M0-7 落盘分析缓存验证 ==");
        string voicebankDir = Path.Combine(repoRoot, "testdata", "synth-voicebank");
        SyntheticVoicebank.Generate(voicebankDir);      // 幂等：已存在就不重写（重写会打乱时间戳键）
        var vb = Voicebank.Load(voicebankDir);
        var cfg = RenderConfig.ForSampleRate(44100);
        var wavs = vb.DistinctWavFiles.ToArray();
        string cacheDir = Path.Combine(Path.GetTempPath(), "oulive-dc-" + Guid.NewGuid().ToString("N")[..8]);
        int failures = 0;

        var cold = new AnalysisCache { DiskCacheDirectory = cacheDir };
        var t1 = Stopwatch.StartNew();
        cold.Prewarm(wavs, cfg);
        t1.Stop();

        var warm = new AnalysisCache { DiskCacheDirectory = cacheDir };
        var t2 = Stopwatch.StartNew();
        warm.Prewarm(wavs, cfg);
        t2.Stop();

        Console.WriteLine($"  音素文件        {wavs.Length} 个");
        Console.WriteLine($"  首次（分析+写盘）{t1.Elapsed.TotalMilliseconds:F0} ms（分析 {cold.AnalysisCount} 次，写盘 {cold.DiskWrites}）");
        Console.WriteLine($"  二次（只读盘）  {t2.Elapsed.TotalMilliseconds:F0} ms（读盘命中 {warm.DiskHits}）");
        double speedup = t2.Elapsed.TotalMilliseconds > 0.01 ? t1.Elapsed.TotalMilliseconds / t2.Elapsed.TotalMilliseconds : 0;
        Console.WriteLine($"  加速比          {speedup:F1}x");
        long cacheBytes = Directory.GetFiles(cacheDir).Sum(f => new FileInfo(f).Length);
        Console.WriteLine($"  缓存体积        {cacheBytes / 1024 / 1024.0:F2} MB（内存缓存 {cold.Bytes / 1024 / 1024.0:F2} MB）");

        if (warm.DiskHits != wavs.Length) {
            Console.WriteLine($"  **读盘命中数应为 {wavs.Length}，实际 {warm.DiskHits}**");
            failures++;
        }

        // 断言一（严格）：读盘读回的数据必须与**写盘时那份分析**逐位相等。
        // 注意不能拿"重新分析一次"做逐位基准：worldline 的分析输出本身在部分单元上不可复现
        // （实测两次分析的差异位置每次随机、幅度约 1e-5 相对值，疑似某些 bin 未初始化），
        // 这属于 worldline 内部行为，不影响缓存正确性判断。
        string mismatch = "";
        foreach (var wav in wavs) {
            var src = cold.Get(wav, cfg);    // 内存命中：就是写盘时的那份
            var dst = warm.Get(wav, cfg);    // 从盘读回
            if (src.Frames != dst.Frames || src.Samples.Length != dst.Samples.Length
                || src.Sp.Length != dst.Sp.Length || src.Ap.Length != dst.Ap.Length) {
                mismatch = $"{Path.GetFileName(wav)}: 长度/帧数不一致";
                break;
            }
            if (!BitsEqual(src.WavMax, dst.WavMax)) { mismatch = $"{Path.GetFileName(wav)}: WavMax 不一致"; break; }
            for (int i = 0; i < src.Samples.Length && mismatch == ""; i++) {
                if (!BitsEqual(src.Samples[i], dst.Samples[i])) mismatch = $"{Path.GetFileName(wav)}: Samples[{i}] 不一致";
            }
            for (int i = 0; i < src.F0.Length && mismatch == ""; i++) {
                if (!BitsEqual(src.F0[i], dst.F0[i])) mismatch = $"{Path.GetFileName(wav)}: F0[{i}] 不一致";
            }
            for (int i = 0; i < src.Sp.Length && mismatch == ""; i++) {
                if (!BitsEqual(src.Sp[i], dst.Sp[i])) mismatch = $"{Path.GetFileName(wav)}: Sp[{i}] 不一致";
            }
            for (int i = 0; i < src.Ap.Length && mismatch == ""; i++) {
                if (!BitsEqual(src.Ap[i], dst.Ap[i])) mismatch = $"{Path.GetFileName(wav)}: Ap[{i}] 不一致";
            }
            if (mismatch != "") break;
        }
        if (mismatch != "") {
            Console.WriteLine($"  **读盘数据与写盘时不一致：{mismatch}**");
            failures++;
        } else {
            Console.WriteLine("  往返一致性      读盘 == 写盘时那份分析（Samples/F0/Sp/Ap 逐位相等）OK");
        }

        // 断言二（粗）：读盘内容必须对应**正确的音频与配置**（键算错/串文件会得到完全不同的数据）
        var reference = new AnalysisCache();
        string coarse = "";
        foreach (var wav in wavs) {
            var fresh = reference.Get(wav, cfg);
            var cached = warm.Get(wav, cfg);
            if (fresh.Frames != cached.Frames) { coarse = $"{Path.GetFileName(wav)}: 帧数不同"; break; }
            double peak = 0;
            for (int i = 0; i < fresh.Samples.Length; i++) {
                peak = Math.Max(peak, Math.Abs((double)fresh.Samples[i] - cached.Samples[i]));
            }
            if (peak > 1e-3) { coarse = $"{Path.GetFileName(wav)}: 样本最大差 {peak:E3}"; break; }
        }
        if (coarse != "") {
            Console.WriteLine($"  **缓存内容与真分析明显不符：{coarse}**");
            failures++;
        } else {
            Console.WriteLine("  键与内容对应    与真分析一致（样本最大差 < 1e-3）OK");
        }

        // 损坏容错：截断一个缓存文件，应当回落成重新分析且不抛异常
        string victim = Directory.GetFiles(cacheDir)[0];
        using (var fs = new FileStream(victim, FileMode.Open, FileAccess.Write)) fs.SetLength(64);
        var damaged = new AnalysisCache { DiskCacheDirectory = cacheDir };
        int okCount = 0;
        foreach (var wav in wavs) {
            var s = damaged.Get(wav, cfg);
            if (s.Frames > 0) okCount++;
        }
        bool tolerant = okCount == wavs.Length;
        Console.WriteLine($"  损坏容错        截断 1 个缓存文件后仍全部可用：{(tolerant ? "OK" : "**失败**")}" +
                          $"（重新分析 {damaged.AnalysisCount} 次，失败计数 {damaged.DiskFailures}）");
        if (!tolerant) failures++;

        try {
            Directory.Delete(cacheDir, recursive: true);
        } catch {
            // 清理失败不影响结论
        }

        Console.WriteLine(failures == 0
            ? "== 结论：M0-7 通过（二次加载走读盘，读盘与写盘逐位相等，损坏可容错）=="
            : $"== 结论：M0-7 未通过（{failures} 项）==");
        return failures == 0 ? 0 : 2;
    }

    // ---------------------------------------------------------------- M0-8 真实音源 AB 比对

    // ---------------------------------------------------------------- 流式路径校验

    /// <summary>
    /// 校验"流式渲染 + 按绝对位置暂存"这条路径：用引擎真实的块长序列
    /// （首块 = FirstChunkFramesFor(block)，稳态 = chunk）逐块渲染并写进 PositionRingBuffer，
    /// 再与"整段一次渲染"的参考逐帧比对能量与相关性。
    /// 这是 M0-12 之后新增的路径，必须有工具能把它和参考渲染对齐。
    /// </summary>
    static int EngineNoteMs = 400;   // 用 --streamcheck <block> <chunk> <rate> [noteMs] 对照引擎的音符长度
    static int StreamCheck(string[] args) {
        int at = Array.IndexOf(args, "--streamcheck");
        int block = args.Length > at + 1 ? int.Parse(args[at + 1]) : 128;
        int chunk = args.Length > at + 2 ? int.Parse(args[at + 2]) : 3;
        int sampleRate = args.Length > at + 3 ? int.Parse(args[at + 3]) : 48000;
        EngineNoteMs = args.Length > at + 4 ? int.Parse(args[at + 4]) : 400;

        string repoRoot = FindRepoRoot();
        string voicebankDir = Path.Combine(repoRoot, "testdata", "synth-voicebank");
        SyntheticVoicebank.Generate(voicebankDir);
        var vb = Voicebank.Load(voicebankDir);
        var entry = vb.Entries.First(e => e.Alias == "a");
        var cfg = RenderConfig.ForSampleRate(sampleRate);
        var cache = new AnalysisCache();
        var analyzed = cache.Get(vb.WavPathOf(entry), cfg);
        double end = entry.CutoffMs > 0 ? -entry.CutoffMs : -entry.CutoffMs + entry.OffsetMs;
        var spec = new NoteSpec {
            Tone = 69, LengthMs = EngineNoteMs, OffsetMs = entry.OffsetMs, EndMs = end,
            ConsonantMs = entry.ConsonantMs, PreutteranceMs = entry.PreutteranceMs, Gain = 0.7,
        };

        // 参考：一次渲染整段
        var referenceRenderer = new NoteRenderer(analyzed, cfg, spec);
        int total = referenceRenderer.Frames * cfg.HopSize;
        var reference = new float[total];
        var scratch = new RenderScratch();
        for (int pos = 0; pos < referenceRenderer.Frames; pos += 8) {
            int count = Math.Min(8, referenceRenderer.Frames - pos);
            var buffer = new float[count * cfg.HopSize];
            referenceRenderer.RenderChunkInto(pos, count, buffer, scratch);
            Array.Copy(buffer, 0, reference, (long)pos * cfg.HopSize, buffer.Length);
        }

        int firstChunk = FirstChunkFramesFor(block, cfg.HopSize);
        var renderer = new NoteRenderer(analyzed, cfg, spec);
        using var stream = new StreamingNoteRenderer(renderer, CrossfadeFrames);
        var staging = new PositionRingBuffer(1 << 16);
        bool firstPass = true;
        int guard = 0;
        while (!stream.IsRendered && guard++ < 100000) {
            stream.RenderNext(firstPass ? firstChunk : chunk, (pos, span) => staging.Set(pos, span), scratch);
            firstPass = false;
        }
        stream.Flush((pos, span) => staging.Set(pos, span));

        var streamed = new float[total];
        staging.Read(0, total, streamed);

        Console.WriteLine("== 流式路径校验 ==");
        Console.WriteLine($"  采样率/首块/稳态 {sampleRate} Hz / {firstChunk} 帧 / {chunk} 帧（宿主块 {block}，音符 {EngineNoteMs} ms）");
        double peakRef = 0, peakStream = 0;
        for (int i = 0; i < total; i++) {
            peakRef = Math.Max(peakRef, Math.Abs(reference[i]));
            peakStream = Math.Max(peakStream, Math.Abs(streamed[i]));
        }
        Console.WriteLine($"  峰值            参考 {peakRef:F4} / 流式 {peakStream:F4}（比值 {peakStream / Math.Max(1e-9, peakRef):F3}）");

        // 逐帧能量差
        var diffs = new List<double>();
        for (int f = 0; f < renderer.Frames; f++) {
            double ea = 0, eb = 0;
            for (int i = 0; i < cfg.HopSize; i++) {
                int index = f * cfg.HopSize + i;
                ea += (double)reference[index] * reference[index];
                eb += (double)streamed[index] * streamed[index];
            }
            diffs.Add(Math.Abs(Math.Sqrt(ea) - Math.Sqrt(eb)) / Math.Max(1e-9, Math.Max(Math.Sqrt(ea), Math.Sqrt(eb))));
        }
        var sorted = diffs.OrderBy(d => d).ToList();
        double median = sorted[sorted.Count / 2];
        int bad = diffs.Count(d => d > 0.10);
        int dead = diffs.Count(d => d > 0.90);       // 近乎静音的帧
        Console.WriteLine($"  逐帧能量差      中位 {median * 100:F1}% / >10% 的帧 {bad} / 近乎静音的帧 {dead}（共 {diffs.Count} 帧）");

        // 相关性（允许整体平移）
        double best = -1;
        int bestLag = 0;
        for (int lag = -cfg.HopSize * 2; lag <= cfg.HopSize * 2; lag++) {
            double sum = 0, na = 0, nb = 0;
            for (int i = Math.Max(0, -lag); i < total - Math.Max(0, lag); i += 3) {
                double x = reference[i];
                double y = streamed[i + lag];
                sum += x * y;
                na += x * x;
                nb += y * y;
            }
            double corr = na > 0 && nb > 0 ? sum / Math.Sqrt(na * nb) : 0;
            if (corr > best) {
                best = corr;
                bestLag = lag;
            }
        }
        Console.WriteLine($"  相关性          {best:F4}（最佳延迟 {bestLag} 样本）");

        bool ok = median < 0.05 && bad <= 2 && dead == 0 && best > 0.95;
        Console.WriteLine(ok
            ? "== 结论：流式路径与参考渲染一致 =="
            : "== 结论：**流式路径与参考渲染不一致**（块长序列 / 暂存环有 bug）==");
        return ok ? 0 : 2;
    }

    // ---------------------------------------------------------------- 真实音源体检

    /// <summary>
    /// 真实 UTAU 音源体检：编码、多音高目录、prefix.map、别名数量、按音符查找、
    /// 以及（可选）预热耗时与缓存体积。用法：--voicebank &lt;目录&gt; [--tone 69] [--lyric a] [--prewarm]
    /// </summary>
    static int InspectVoicebank(string[] args) {
        int at = Array.IndexOf(args, "--voicebank");
        if (args.Length < at + 2) {
            Console.Error.WriteLine("用法：--voicebank <目录> [--tone 69] [--lyric a] [--prewarm]");
            return 1;
        }
        string dir = args[at + 1];
        int tone = 69;
        int toneAt = Array.IndexOf(args, "--tone");
        if (toneAt >= 0 && args.Length > toneAt + 1) tone = int.Parse(args[toneAt + 1]);
        string lyric = "a";
        int lyricAt = Array.IndexOf(args, "--lyric");
        if (lyricAt >= 0 && args.Length > lyricAt + 1) lyric = args[lyricAt + 1];
        bool prewarm = args.Contains("--prewarm");

        var watch = Stopwatch.StartNew();
        var vb = Voicebank.Load(dir);
        watch.Stop();
        Console.WriteLine("== 真实音源体检 ==");
        Console.WriteLine($"  目录            {vb.Directory}");
        Console.WriteLine($"  名称            {vb.Name}");
        Console.WriteLine($"  编码            {vb.TextEncoding}");
        Console.WriteLine($"  加载耗时        {watch.Elapsed.TotalMilliseconds:F0} ms");
        Console.WriteLine($"  oto 记录        {vb.Entries.Count} 条，去重别名 {vb.DistinctAliases.Count()} 个");
        Console.WriteLine($"  WAV 文件        {vb.DistinctWavFiles.Count()} 个");
        var folders = vb.Entries.GroupBy(e => e.Folder).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        Console.WriteLine($"  目录分布        {string.Join("，", folders.Select(g => $"{g.Key}({g.Count()})"))}");
        if (vb.PitchMap.Count > 0) {
            var sample = vb.PitchMap.OrderBy(kv => kv.Key, StringComparer.Ordinal).Take(4)
                .Select(kv => $"{kv.Key}→{kv.Value}");
            Console.WriteLine($"  prefix.map      {vb.PitchMap.Count} 条；例如 {string.Join("，", sample)}");
        } else {
            Console.WriteLine("  prefix.map      （无）");
        }
        Console.WriteLine($"  别名示例        {string.Join(" | ", vb.DistinctAliases.Take(5))}");

        string note = Voicebank.NoteName(tone);
        var entry = vb.Lookup(lyric, tone);
        Console.WriteLine($"  查找            lyric=\"{lyric}\" tone={tone}({note}) → " +
                          (entry == null ? "**没找到**"
                           : $"\"{entry.Alias}\" @ {entry.Folder} ({Path.GetFileName(entry.WavFile)}) " +
                             $"offset={entry.OffsetMs:F0}ms cutoff={entry.CutoffMs:F0}ms cons={entry.ConsonantMs:F0}ms"));
        bool ok = entry != null && vb.TextEncoding is not "自动" or "自动";
        if (entry == null) {
            Console.WriteLine("  **查找失败：真实音源下这条路径不可用**");
        }

        if (prewarm) {
            var cfg = RenderConfig.ForSampleRate(44100);
            var cache = new AnalysisCache { DiskCacheDirectory = Path.Combine(Path.GetTempPath(), "oulive-vbcheck") };
            var files = vb.DistinctWavFiles.ToArray();
            var w2 = Stopwatch.StartNew();
            cache.Prewarm(files, cfg);
            w2.Stop();
            Console.WriteLine($"  预热            {files.Length} 个文件 {w2.Elapsed.TotalMilliseconds:F0} ms " +
                              $"（{w2.Elapsed.TotalMilliseconds / Math.Max(1, files.Length):F1} ms/文件），" +
                              $"内存 {cache.Bytes / 1024 / 1024.0:F1} MB，分析 {cache.AnalysisCount}，读盘 {cache.DiskHits}");
            if (cache.PrewarmFailures.Count > 0) {
                Console.WriteLine($"  **预热失败 {cache.PrewarmFailures.Count} 个**：{cache.PrewarmFailures.First()}");
            }
        }
        Console.WriteLine("== 体检完成 ==");
        return 0;
    }

    // ---------------------------------------------------------------- M1-8 跨采样率自洽

    /// <summary>
    /// 跨采样率比对：**逐样本比对在两个采样率之间没有意义**（一个是 44.1k、一个是 48k）。
    /// 正确的判据是"10 ms 帧 RMS 包络 + 峰值"一致：包络是采样率无关的音乐内容描述。
    /// 用法：--diff-envelope &lt;44k.wav&gt; &lt;48k.wav&gt;
    /// </summary>
    static int DiffEnvelope(string[] args) {
        int at = Array.IndexOf(args, "--diff-envelope");
        if (args.Length < at + 3) {
            Console.Error.WriteLine("用法：--diff-envelope <a.wav> <b.wav>");
            return 1;
        }
        var (a, rateA) = WavReader.Read(args[at + 1]);
        var (b, rateB) = WavReader.Read(args[at + 2]);

        double[] Envelope(float[] x, int rate) {
            int win = rate / 100;                     // 10 ms
            int frames = x.Length / win;
            var env = new double[frames];
            for (int f = 0; f < frames; f++) {
                double sum = 0;
                for (int i = f * win; i < (f + 1) * win; i++) sum += (double)x[i] * x[i];
                env[f] = Math.Sqrt(sum / win);
            }
            return env;
        }
        int FirstAudible(double[] env) {
            double peak = env.Max();
            for (int i = 0; i < env.Length; i++) {
                if (env[i] > peak * 0.05) return i;
            }
            return 0;
        }
        var envA = Envelope(a, rateA);
        var envB = Envelope(b, rateB);
        int offA = FirstAudible(envA), offB = FirstAudible(envB);
        int length = Math.Min(envA.Length - offA, envB.Length - offB);
        if (length <= 4) {
            Console.WriteLine("**可比区间太短**");
            return 2;
        }
        double peakA = envA.Max(), peakB = envB.Max();
        double maxDiff = 0, sumDiff = 0, sumProd = 0, sumAA = 0, sumBB = 0;
        for (int i = 0; i < length; i++) {
            double x = envA[offA + i] / peakA, y = envB[offB + i] / peakB;
            double d = Math.Abs(x - y);
            maxDiff = Math.Max(maxDiff, d);
            sumDiff += d;
            sumProd += x * y;
            sumAA += x * x;
            sumBB += y * y;
        }
        double correlation = sumProd / Math.Sqrt(Math.Max(1e-12, sumAA * sumBB));
        Console.WriteLine("== M1-8 跨采样率自洽：10 ms 包络比对 ==");
        Console.WriteLine($"  A {Path.GetFileName(args[at + 1])}: {rateA} Hz，{a.Length} 帧，起始有声帧 {offA}");
        Console.WriteLine($"  B {Path.GetFileName(args[at + 2])}: {rateB} Hz，{b.Length} 帧，起始有声帧 {offB}");
        Console.WriteLine($"  比较帧数        {length}（= {length * 10} ms 音频）");
        Console.WriteLine($"  包络相关系数    {correlation:F4}");
        Console.WriteLine($"  归一化包络差    max {maxDiff:F4} / 平均 {sumDiff / length:F4}");
        Console.WriteLine($"  峰值            {peakA:F4} vs {peakB:F4}");
        bool ok = correlation >= 0.99 && sumDiff / length <= 0.05;
        Console.WriteLine(ok
            ? "== 结论：两个采样率下的音乐内容一致（包络相关 ≥0.99 且平均差 ≤0.05）=="
            : "== 结论：**不一致** ==");
        return ok ? 0 : 2;
    }

    // ---------------------------------------------------------------- 周期性事件检测

    /// <summary>
    /// **周期事件检测**：真机报"周期性跳动"，而我的前几个量（包络、回卷谱跳变）都没能对上耳朵。
    /// 这里换一类**时域**仪器，三个量各自做自相关，谁在哪个周期上重复就看得见：
    ///   ① RMS（音量周期）② 零交叉率（音色/亮度周期，对谱变化很敏感）③ 逐样本最大跳变（咔哒/不连续）
    /// 用法：--periodicity &lt;wav&gt; [--frames 10]
    /// </summary>
    static int AnalyzePeriodicity(string[] args) {
        int at = Array.IndexOf(args, "--periodicity");
        var (samples, rate) = WavReader.Read(args[at + 1]);
        double frameMs = ArgValue(args, "--frames", 10.0);
        int win = Math.Max(32, (int)(rate * frameMs / 1000.0));
        int frames = samples.Length / win;
        if (frames < 16) {
            Console.Error.WriteLine("音频太短");
            return 1;
        }
        var rms = new double[frames];
        var zcr = new double[frames];
        var jump = new double[frames];
        for (int f = 0; f < frames; f++) {
            int start = f * win;
            double sum = 0;
            int crossings = 0;
            double maxJump = 0;
            double prev = samples[start];
            for (int i = 0; i < win; i++) {
                double v = samples[start + i];
                sum += v * v;
                if ((v >= 0) != (prev >= 0)) crossings++;
                double d = Math.Abs(v - prev);
                if (d > maxJump) maxJump = d;
                prev = v;
            }
            rms[f] = Math.Sqrt(sum / win);
            zcr[f] = (double)crossings / win;
            jump[f] = maxJump;
        }
        Console.WriteLine($"== 周期事件检测：{Path.GetFileName(args[at + 1])} ==");
        Console.WriteLine($"  采样率 {rate} Hz，帧长 {frameMs:F0} ms，共 {frames} 帧（{frames * frameMs / 1000:F1} s）");
        Console.WriteLine($"  RMS 均值 {rms.Average():F4}／最小 {rms.Min():F4}／最大 {rms.Max():F4}" +
                          $"（最小/均值={rms.Min() / Math.Max(1e-9, rms.Average()):F2}）");
        Console.WriteLine($"  零交叉率 均值 {zcr.Average():F4}／跳变均值 {jump.Average():F4}／最大 {jump.Max():F4}");
        ReportSpikes("RMS", rms, frameMs);
        ReportSpikes("零交叉率", zcr, frameMs);
        ReportSpikes("逐样本跳变", jump, frameMs);
        return 0;

        // **尖峰 + 间距** 比自相关更好读：平滑信号的小 lag 自相关天然就高，容易误判成"周期"。
        // 这里找"逐帧变化显著超过常态"的位置，再看它们的间距是否规则——那才是耳朵听到的周期事件。
        void ReportSpikes(string label, double[] series, double ms) {
            var flux = new double[series.Length - 1];
            for (int i = 1; i < series.Length; i++) flux[i - 1] = Math.Abs(series[i] - series[i - 1]);
            double mean = flux.Average();
            double sd = Math.Sqrt(flux.Select(v => (v - mean) * (v - mean)).Average());
            double threshold = mean + 3 * sd;
            var hits = new List<int>();
            for (int i = 0; i < flux.Length; i++) {
                if (flux[i] > threshold) hits.Add(i);
            }
            string gaps = "";
            if (hits.Count >= 2) {
                var g = new List<int>();
                for (int i = 1; i < hits.Count; i++) g.Add(hits[i] - hits[i - 1]);
                gaps = "  间距(帧)：" + string.Join(",", g.Take(20));
            }
            Console.WriteLine($"  [{label}] 逐帧变化 均值 {mean:F5}／σ {sd:F5}／阈值 {threshold:F5}" +
                              $"  尖峰 {hits.Count} 处{gaps}");
        }
    }

    // ---------------------------------------------------------------- 周期事件逐帧定位（K3bp 只增读法）

    /// <summary>
    /// **周期事件的逐帧时间戳**：`--periodicity` 只给"尖峰 N 处 + 间距串"，不给尖峰落在哪一帧；
    /// 本命令用**完全相同的帧长/RMS/ZCR/跳变定义与同一 3σ 判据**，把每个尖峰的**帧号 → 时间 / 幅值 / Δ帧**
    /// 逐条列出（只增读法，不改 `--periodicity` 的任何行为）。
    /// 帧号定义：flux[i] = |x[i+1] − x[i]| ⇒ 变化落入帧号 i+1（即"新值所在的帧"）；时间 = 帧号 × 帧长。
    /// 用法：--periodicity-frames &lt;wav&gt; [--frames 10]
    /// </summary>
    static int AnalyzePeriodicityFrames(string[] args) {
        int at = Array.IndexOf(args, "--periodicity-frames");
        var (samples, rate) = WavReader.Read(args[at + 1]);
        double frameMs = ArgValue(args, "--frames", 10.0);
        int win = Math.Max(32, (int)(rate * frameMs / 1000.0));
        int frames = samples.Length / win;
        if (frames < 16) {
            Console.Error.WriteLine("音频太短");
            return 1;
        }
        var rms = new double[frames];
        var zcr = new double[frames];
        var jump = new double[frames];
        for (int f = 0; f < frames; f++) {
            int start = f * win;
            double sum = 0;
            int crossings = 0;
            double maxJump = 0;
            double prev = samples[start];
            for (int i = 0; i < win; i++) {
                double v = samples[start + i];
                sum += v * v;
                if ((v >= 0) != (prev >= 0)) crossings++;
                double d = Math.Abs(v - prev);
                if (d > maxJump) maxJump = d;
                prev = v;
            }
            rms[f] = Math.Sqrt(sum / win);
            zcr[f] = (double)crossings / win;
            jump[f] = maxJump;
        }
        Console.WriteLine($"== 周期事件逐帧定位：{Path.GetFileName(args[at + 1])} ==");
        Console.WriteLine($"  采样率 {rate} Hz，帧长 {frameMs:F0} ms，共 {frames} 帧（{frames * frameMs / 1000:F3} s）");
        Console.WriteLine($"  帧号定义 = 变化落入的帧（flux[i]=|x[i+1]−x[i]| ⇒ 帧号 i+1）；时间 = 帧号 × {frameMs:F0} ms");
        PrintSpikeFrames("RMS", rms, frameMs);
        PrintSpikeFrames("零交叉率", zcr, frameMs);
        PrintSpikeFrames("逐样本跳变", jump, frameMs);
        return 0;

        // 与 --periodicity 内的 ReportSpikes 同一套 3σ 判据（此处独立重算，用于逐条打印）
        void PrintSpikeFrames(string label, double[] series, double ms) {
            var flux = new double[series.Length - 1];
            for (int i = 1; i < series.Length; i++) flux[i - 1] = Math.Abs(series[i] - series[i - 1]);
            double mean = flux.Average();
            double sd = Math.Sqrt(flux.Select(v => (v - mean) * (v - mean)).Average());
            double threshold = mean + 3 * sd;
            var hits = new List<int>();
            for (int i = 0; i < flux.Length; i++) {
                if (flux[i] > threshold) hits.Add(i);
            }
            Console.WriteLine();
            Console.WriteLine($"  [{label}] 逐帧变化 均值 {mean:F5}／σ {sd:F5}／阈值 {threshold:F5}  尖峰 {hits.Count} 处");
            Console.WriteLine($"    {"#",4}  {"帧号",6}  {"时间s",9}  {"幅值",10}  {"跳变Δ",10}  {"Δ帧",5}");
            int prevFrame = -1;
            for (int k = 0; k < hits.Count; k++) {
                int frame = hits[k] + 1;                       // 变化落入的帧（新值所在帧）
                double time = frame * ms / 1000.0;
                double value = series[frame];
                double delta = Math.Abs(series[frame] - series[frame - 1]);
                string gap = prevFrame >= 0 ? (frame - prevFrame).ToString() : "-";
                Console.WriteLine($"    {k + 1,4}  {frame,6}  {time,9:F3}  {value,10:F5}  {delta,10:F5}  {gap,5}");
                prevFrame = frame;
            }
        }
    }

    // ---------------------------------------------------------------- 逐帧 f0 轨迹（K3bp 只增读法）

    /// <summary>
    /// **逐帧 f0 轨迹**：把 worldline 分析出的 f0 按帧列出（帧号 → 时间 / f0 / 音名 / 相邻有声帧音分差），
    /// 供"音高台阶与爆音尖峰的时间对照"。只增读法，不动任何既有命令与参数默认值。
    /// 用法：--pitch-frames &lt;wav&gt; [--from 秒] [--to 秒]
    /// </summary>
    static int AnalyzePitchFrames(string[] args) {
        int at = Array.IndexOf(args, "--pitch-frames");
        var (samples, rate) = WavReader.Read(args[at + 1]);
        var cfg = RenderConfig.ForSampleRate(rate);
        Worldline.Analyze(cfg, samples, out var f0, out _, out _);
        double from = ArgValue(args, "--from", 0.0);
        double to = ArgValue(args, "--to", double.MaxValue);
        Console.WriteLine($"== 逐帧 f0 轨迹：{Path.GetFileName(args[at + 1])} ==");
        Console.WriteLine($"  {rate} Hz，帧长 {cfg.FrameMs:F2} ms，共 {f0.Length} 帧（{f0.Length * cfg.FrameMs / 1000:F3} s）" +
                          $"；列出 [{from:F3}, {to:F3}] s");
        Console.WriteLine($"    {"帧号",6}  {"时间s",9}  {"f0Hz",9}  {"音名",7}  {"相对上帧音分",10}");
        double prev = -1;
        for (int i = 0; i < f0.Length; i++) {
            double t = i * cfg.FrameMs / 1000.0;
            double v = f0[i];
            if (t < from || t > to) {
                if (v > 0) prev = v;
                continue;
            }
            string cents = "-";
            double tone = 12 * Math.Log2(Math.Max(1e-9, v) / 440.0) + 69;
            string name = v > 0 ? $"{Voicebank.NoteName((int)Math.Round(tone))}({tone:F2})" : "—";
            if (v > 0 && prev > 0) cents = (1200 * Math.Log2(v / prev)).ToString("F1");
            Console.WriteLine($"    {i,6}  {t,9:F3}  {v,9:F2}  {name,7}  {cents,10}");
            if (v > 0) prev = v;
        }
        return 0;
    }

    // ---------------------------------------------------------------- 音符段分析（三家族判别）

    /// <summary>
    /// **三家族判别**：把录音切成一个个"音符段"，对每段量：
    ///   ① **重新起音**次数（音量从 &lt;10% 峰值升到 &gt;50% 峰值）——若一次长按里出现多次，说明被重复起音；
    ///   ② **深度下陷**段数（&lt;30% 峰值且持续 &gt;30 ms）——周期性掉零属于传输/缓冲问题；
    ///   ③ 包络图（便于一眼看出形状）。
    /// 用途：区分"重复起音 / 音色分段 / 周期性掉零"这三类完全不同的病因。
    /// 用法：--notes &lt;wav&gt; [--frame 10]
    /// </summary>
    static int AnalyzeNoteSegments(string[] args) {
        int at = Array.IndexOf(args, "--notes");
        var (samples, rate) = WavReader.Read(args[at + 1]);
        double frameMs = ArgValue(args, "--frame", 10.0);
        int win = Math.Max(32, (int)(rate * frameMs / 1000.0));
        int frames = samples.Length / win;
        if (frames < 16) {
            Console.Error.WriteLine("音频太短");
            return 1;
        }
        var rms = new double[frames];
        var zcr = new double[frames];
        for (int f = 0; f < frames; f++) {
            int start = f * win;
            double sum = 0;
            int crossings = 0;
            double prev = samples[start];
            for (int i = 0; i < win; i++) {
                double v = samples[start + i];
                sum += v * v;
                if ((v >= 0) != (prev >= 0)) crossings++;
                prev = v;
            }
            rms[f] = Math.Sqrt(sum / win);
            zcr[f] = (double)crossings / win;
        }
        double peak = rms.Max();
        Console.WriteLine($"== 音符段分析：{Path.GetFileName(args[at + 1])} ==");
        Console.WriteLine($"  {rate} Hz，总长 {frames * frameMs / 1000:F2} s，全局 RMS 峰值 {peak:F4}");
        double gate = peak * 0.12;
        var notes = new List<(int Start, int End)>();
        bool inNote = false;
        int startF = 0, quiet = 0;
        for (int f = 0; f < frames; f++) {
            if (rms[f] > gate) {
                if (!inNote) { inNote = true; startF = f; }
                quiet = 0;
            } else if (inNote) {
                quiet++;
                if (quiet > 20) {   // 静音 >200 ms 才算音符结束
                    notes.Add((startF, f - quiet));
                    inNote = false;
                }
            }
        }
        if (inNote) notes.Add((startF, frames - 1));
        Console.WriteLine($"  检测到 {notes.Count} 个音符段");
        int index = 0;
        foreach (var (s, e) in notes) {
            index++;
            double pk = 0;
            for (int f = s; f <= e; f++) pk = Math.Max(pk, rms[f]);
            int attacks = 0;
            bool rising = false;
            for (int f = s; f <= e; f++) {
                if (rms[f] < pk * 0.1) rising = true;
                else if (rising && rms[f] > pk * 0.5) { attacks++; rising = false; }
            }
            int dips = 0, below = 0;
            for (int f = s; f <= e; f++) {
                if (rms[f] < pk * 0.3) below++;
                else { if (below > 3) dips++; below = 0; }
            }
            if (below > 3) dips++;
            var map = new System.Text.StringBuilder();
            int span = e - s + 1;
            int stride = Math.Max(1, span / 70);
            for (int f = s; f <= e; f += stride) {
                double v = rms[f];
                map.Append(v < pk * 0.05 ? '.' : v < pk * 0.3 ? '-' : v < pk * 0.7 ? '+' : '#');
            }
            Console.WriteLine($"  音符 {index}：起 {s * frameMs / 1000:F2}s，长 {span * frameMs / 1000:F2}s，峰值 {pk:F4}" +
                              $"  **重新起音 {attacks}**／深度下陷 {dips}");
            Console.WriteLine($"      电平 {map}");
            // **音色走势（零交叉率）**：电平看不出的"音色分段"在这里会显形——
            // 每个音符内的 ZCR 若明显地分成几段平台/跳变，就是"听起来像唱了几个音素"的来源。
            double zmin = double.MaxValue, zmax = 0;
            for (int f = s; f <= e; f++) { zmin = Math.Min(zmin, zcr[f]); zmax = Math.Max(zmax, zcr[f]); }
            var zmap = new System.Text.StringBuilder();
            for (int f = s; f <= e; f += stride) {
                double t = zmax > zmin ? (zcr[f] - zmin) / (zmax - zmin) : 0;
                zmap.Append(t < 0.25 ? '.' : t < 0.5 ? '-' : t < 0.75 ? '+' : '#');
            }
            Console.WriteLine($"      音色 {zmap}   （ZCR {zmin:F4}–{zmax:F4}）");
        }
        return 0;
    }

    // ---------------------------------------------------------------- M1-2 控制面验收

    /// <summary>
    /// 扮演插件走一遍控制面：握手 → loadVoicebank → setLyrics → setMapping → renderRange
    /// （边推进播放头边读环）→ 收 renderProgress / renderDone → stats → bye。
    /// 用法：--control-plane &lt;音源目录&gt;
    /// </summary>
    static int RunControlPlane(string[] args) {
        int at = Array.IndexOf(args, "--control-plane");
        string voicebank = args[at + 1];
        const int sampleRate = 48000;
        const int block = 128;
        string shmName = "Local\\OuLiveControl." + Guid.NewGuid().ToString("N")[..8];
        string engineExe = Path.Combine(FindRepoRoot(), "engine", "OuLive.Engine", "bin", "Release", "net10.0",
                                        "OuLive.Engine.exe");
        using var shm = OuLiveSharedMemory.Create(shmName, sampleRate, 2, 65536, 4096, 64);
        string log = Path.Combine(FindRepoRoot(), "artifacts", "control_plane_engine.log");
        File.WriteAllText(log, "");

        var psi = new ProcessStartInfo(engineExe) {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in new[] {
            "--attach-shm", shmName, "--voicebank", voicebank,
            "--sample-rate", sampleRate.ToString(), "--block", block.ToString(),
        }) psi.ArgumentList.Add(arg);
        var proc = Process.Start(psi)!;
        proc.ErrorDataReceived += (_, e) => {
            if (e.Data != null) {
                lock (log) { try { File.AppendAllText(log, e.Data + Environment.NewLine); } catch { } }
            }
        };
        proc.BeginErrorReadLine();

        Console.WriteLine("== M1-2 控制面验收 ==");
        string? handshake = proc.StandardOutput.ReadLine();
        if (handshake == null || !handshake.Contains("\"port\"")) {
            Console.Error.WriteLine($"**拿不到握手**：{handshake}");
            try { proc.Kill(true); } catch { }
            return 2;
        }
        using var doc = JsonDocument.Parse(handshake);
        int port = doc.RootElement.GetProperty("port").GetInt32();
        string token = doc.RootElement.GetProperty("token").GetString() ?? "";
        Console.WriteLine($"  握手            port={port}（stdout 第一行，符合契约）");

        using var client = new TcpClient("127.0.0.1", port);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        int nextId = 0;
        var notifications = new List<string>();

        JsonElement? Request(string type, Dictionary<string, object?>? extra = null) {
            string id = (++nextId).ToString();
            var payload = new Dictionary<string, object?> { ["id"] = id, ["type"] = type };
            if (extra != null) foreach (var kv in extra) payload[kv.Key] = kv.Value;
            writer.WriteLine(JsonSerializer.Serialize(payload));
            while (true) {
                string? line = reader.ReadLine();
                if (line == null) return null;
                var parsed = JsonDocument.Parse(line);
                if (parsed.RootElement.TryGetProperty("id", out var rid) && rid.GetString() == id) {
                    return parsed.RootElement.Clone();
                }
                if (parsed.RootElement.TryGetProperty("type", out var ntype)) {
                    notifications.Add(ntype.GetString() ?? "");
                }
            }
        }
        bool Ok(JsonElement? response, string what) {
            bool success = response != null && response.Value.TryGetProperty("success", out var s) && s.GetBoolean();
            string detail = "";
            if (response != null && response.Value.TryGetProperty("data", out var d) &&
                d.ValueKind == JsonValueKind.Object) {
                detail = " " + string.Join(" ", d.EnumerateObject().Select(p => $"{p.Name}={p.Value}"));
            }
            if (response != null && response.Value.TryGetProperty("error", out var err) &&
                err.ValueKind == JsonValueKind.String) {
                detail += " error=" + err.GetString();
            }
            Console.WriteLine($"  {what,-16}{(success ? "OK" : "**失败**")}{detail}");
            return success;
        }

        bool allOk = true;
        allOk &= Ok(Request("hello", new() { ["token"] = token }), "hello");
        allOk &= Ok(Request("loadVoicebank", new() { ["path"] = voicebank }), "loadVoicebank");
        allOk &= Ok(Request("setLyrics", new() {
            ["lines"] = new[] { new[] { "a", "ka" } },
            ["keySwitchLow"] = 60, ["keySwitchHigh"] = 64,
        }), "setLyrics");
        allOk &= Ok(Request("setMapping", new() {
            ["map"] = new object[] {
                new Dictionary<string, object?> { ["cc"] = 1, ["target"] = "tension", ["curve"] = "linear" },
                new Dictionary<string, object?> { ["cc"] = 11, ["target"] = "breathiness", ["curve"] = "linear" },
            },
        }), "setMapping");
        allOk &= Ok(Request("setRenderAhead", new() { ["frames"] = 512 }), "setRenderAhead");

        // 离线渲染：发区间后，边推进播放头边读环（扮演插件在离线模式下的连续读）
        long start = 0, end = sampleRate * 2;
        allOk &= Ok(Request("renderRange", new() {
            ["startSample"] = start, ["endSample"] = end, ["format"] = "f32",
        }), "renderRange");

        var buffer = new float[block * 2];
        long pos = 0;
        int underruns = 0, readFrames = 0;
        double peak = 0;
        var renderWatch = Stopwatch.StartNew();
        // 先推一个音符，让这段区间里有东西可听
        shm.TryPushEvent(new OuLiveEvent {
            Type = (int)OuLiveEventType.NoteOn, A = 69, B = 0, Value = 1.0f, SampleTime = 0,
        });
        while (pos < end && renderWatch.Elapsed.TotalSeconds < 30) {
            shm.Playhead = pos;
            int got = shm.ReadAudio(pos, buffer.AsSpan(0, block * 2));
            if (got == 0) {
                underruns++;
                Thread.Sleep(1);
                continue;
            }
            for (int i = 0; i < block; i++) peak = Math.Max(peak, Math.Abs(buffer[i * 2]));
            readFrames += block;
            pos += block;
        }
        renderWatch.Stop();
        Console.WriteLine($"  离线区间        [{start}, {end}) 用 {renderWatch.Elapsed.TotalMilliseconds:F0} ms 读完" +
                          $"（{end * 1000.0 / sampleRate / renderWatch.Elapsed.TotalMilliseconds:F1}x 实时），" +
                          $"读 {readFrames} 帧、峰值 {peak:F4}、等待 {underruns} 次");
        // 排空音频环期间我们没读 TCP，通知积在套接字里——这里带超时把它们收回来。
        // （真实插件是多线程的：控制连接有自己的读线程，不会漏掉通知。）
        client.ReceiveTimeout = 500;
        var collect = Stopwatch.StartNew();
        while (collect.Elapsed.TotalMilliseconds < 500) {
            string? line;
            try {
                line = reader.ReadLine();
            } catch {
                break;
            }
            if (line == null) break;
            var parsed = JsonDocument.Parse(line);
            if (parsed.RootElement.TryGetProperty("type", out var nt)) notifications.Add(nt.GetString() ?? "");
        }
        Console.WriteLine($"  通知            {string.Join("，", notifications.Distinct())}" +
                          $"（进度 {notifications.Count(n => n == "renderProgress")} 条）");
        bool progressOk = notifications.Count(n => n == "renderProgress") >= 5 &&
                          notifications.Contains("renderDone");
        Console.WriteLine($"  进度/完成通知   {(progressOk ? "OK（≥5 条进度 + 1 条完成）" : "**缺失**")}");
        allOk &= progressOk;

        allOk &= Ok(Request("stats"), "stats");
        // bye 按契约是"发完即退"，引擎不应答（docs/01-ipc-protocol.md §3）
        writer.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object?> {
            ["id"] = (++nextId).ToString(), ["type"] = "bye",
        }));
        Thread.Sleep(400);
        bool exited = proc.HasExited;
        Console.WriteLine($"  {"bye",-16}{(exited ? "OK（引擎已退出，符合契约）" : "**引擎未退出**")}");
        allOk &= exited;
        try { proc.Kill(true); } catch { }

        Console.WriteLine(allOk
            ? "== 结论：控制面契约满足（六个消息 + 进度/完成通知）=="
            : "== 结论：**未通过** ==");
        return allOk ? 0 : 2;
    }

    // ---------------------------------------------------------------- M1-5 离线/实时一致性

    /// <summary>
    /// 逐样本比对两个 wav，可选按"第一段有声"对齐（离线与实时音符落点不同：实时会被夹到已提交前沿，
    /// 离线按给定位置落点），给出最大绝对差与不一致样本数。这是 M1-5"离线结果与实时一致"的判据。
    /// 用法：--diff &lt;a.wav&gt; &lt;b.wav&gt; [--align] [--tolerance 1e-6]
    /// </summary>
    static int DiffWavs(string[] args) {
        int at = Array.IndexOf(args, "--diff");
        if (args.Length < at + 3) {
            Console.Error.WriteLine("用法：--diff <a.wav> <b.wav> [--align] [--tolerance 1e-6]");
            return 1;
        }
        var (a, rateA) = WavReader.Read(args[at + 1]);
        var (b, rateB) = WavReader.Read(args[at + 2]);
        bool align = args.Contains("--align");
        double tolerance = ArgValue(args, "--tolerance", 1e-6);
        if (rateA != rateB) {
            Console.WriteLine($"**采样率不同（{rateA} vs {rateB}）**");
            return 2;
        }

        int Offset(float[] x) {
            if (!align) return 0;
            for (int i = 0; i < x.Length; i++) {
                if (Math.Abs(x[i]) > 0.01) return i;
            }
            return 0;
        }
        int offA = Offset(a), offB = Offset(b);
        int limit = (int)ArgValue(args, "--limit", 0);
        int length = Math.Min(a.Length - offA, b.Length - offB);
        if (limit > 0) length = Math.Min(length, limit);
        if (length <= 0) {
            Console.WriteLine("**没有可比较的重叠区间**");
            return 2;
        }
        double maxDiff = 0, sumSq = 0;
        int differing = 0, firstDiff = -1;
        for (int i = 0; i < length; i++) {
            double d = Math.Abs(a[offA + i] - b[offB + i]);
            if (d > maxDiff) maxDiff = d;
            sumSq += d * d;
            if (d > tolerance) {
                differing++;
                if (firstDiff < 0) firstDiff = i;
            }
        }
        Console.WriteLine("== M1-5 离线 vs 实时：逐样本比对 ==");
        Console.WriteLine($"  A {Path.GetFileName(args[at + 1])}: {a.Length} 帧，起始有声 {offA}");
        Console.WriteLine($"  B {Path.GetFileName(args[at + 2])}: {b.Length} 帧，起始有声 {offB}");
        Console.WriteLine($"  比较区间        {length} 帧（{(align ? "已按第一段有声对齐" : "按绝对位置")}" +
                          $"{(limit > 0 ? $"，上限 {limit} 帧" : "")}），容差 {tolerance:E0}");
        Console.WriteLine($"  最大绝对差      {maxDiff:E3}");
        Console.WriteLine($"  均方根差        {Math.Sqrt(sumSq / length):E3}");
        Console.WriteLine($"  超容差样本数    {differing} / {length}" +
                          (firstDiff >= 0 ? $"（首个在第 {firstDiff} 帧）" : ""));
        bool ok = differing == 0 || maxDiff <= Math.Max(tolerance, 2e-4);   // 2e-4 ≈ 16 bit 量化台阶
        Console.WriteLine(ok
            ? "== 结论：一致（差异不超过 16 bit 量化台阶给的余量）=="
            : "== 结论：**不一致** ==");
        return ok ? 0 : 2;
    }

    // ---------------------------------------------------------------- M1-7 崩溃隔离验收

    /// <summary>
    /// **宿主侧看门狗**（将来插件要做的逻辑，先在这里验证）：
    /// ① 宿主自己 Create 共享内存（引擎死掉它也必须还在）
    /// ② 启动引擎用 `--attach-shm` 附着
    /// ③ 按墙钟节拍消费；引擎被硬杀后读路径必须立刻退化成静音（不阻塞、不爆音）
    /// ④ 检测到引擎死亡后重启、重推当前音符状态（重同步），音频恢复
    ///
    /// 用法：--watchdog &lt;音源&gt; [--seconds 6] [--crash-at 1500] [--stall-at 0 --stall-ms 800]
    /// </summary>
    static int RunWatchdog(string[] args) {
        int at = Array.IndexOf(args, "--watchdog");
        string voicebank = args[at + 1];
        double seconds = ArgValue(args, "--seconds", 6.0);
        int crashAt = (int)ArgValue(args, "--crash-at", 1500);
        int stallAt = (int)ArgValue(args, "--stall-at", -1);
        int stallMs = (int)ArgValue(args, "--stall-ms", 0);

        const int sampleRate = 48000;
        const int block = 128;
        string shmName = "Local\\OuLiveWatchdog." + Guid.NewGuid().ToString("N")[..8];
        string engineExe = Path.Combine(FindRepoRoot(), "engine", "OuLive.Engine", "bin", "Release", "net10.0",
                                        "OuLive.Engine.exe");
        if (!File.Exists(engineExe)) {
            Console.Error.WriteLine($"找不到引擎可执行文件：{engineExe}");
            return 1;
        }

        Console.WriteLine("== M1-7 崩溃隔离：宿主侧看门狗 ==");
        Console.WriteLine($"  共享内存由**宿主**创建：{shmName}");
        using var shm = OuLiveSharedMemory.Create(shmName, sampleRate, 2, 65536, 4096, 64);

        string logDir = Path.Combine(FindRepoRoot(), "artifacts");
        int generation = 0;

        Process Launch(bool firstGeneration) {
            generation++;
            string log = Path.Combine(logDir, $"watchdog_engine{generation}.log");
            File.WriteAllText(log, "");
            var psi = new ProcessStartInfo(engineExe) {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // 用 ArgumentList 而不是拼命令行：路径里有空格/反斜杠时不会出错
            psi.ArgumentList.Add("--attach-shm");
            psi.ArgumentList.Add(shmName);
            psi.ArgumentList.Add("--voicebank");
            psi.ArgumentList.Add(voicebank);
            psi.ArgumentList.Add("--sample-rate");
            psi.ArgumentList.Add(sampleRate.ToString());
            psi.ArgumentList.Add("--block");
            psi.ArgumentList.Add(block.ToString());
            // 只有首代注入故障；重启的那一代必须干净启动
            if (firstGeneration && crashAt >= 0) {
                psi.ArgumentList.Add("--simulate-crash");
                psi.ArgumentList.Add(crashAt.ToString());
            } else if (firstGeneration && stallAt >= 0) {
                psi.ArgumentList.Add("--simulate-stall");
                psi.ArgumentList.Add(stallAt.ToString());
                psi.ArgumentList.Add(stallMs.ToString());
            }
            var p = Process.Start(psi)!;
            var logLock = new object();
            void Append(string? line) {
                if (line == null) return;
                lock (logLock) {
                    try { File.AppendAllText(log, line + Environment.NewLine); } catch { }
                }
            }
            p.OutputDataReceived += (_, e) => Append(e.Data);
            p.ErrorDataReceived += (_, e) => Append(e.Data);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            string fault = firstGeneration && crashAt >= 0 ? $"--simulate-crash {crashAt}"
                : firstGeneration && stallAt >= 0 ? $"--simulate-stall {stallAt} {stallMs}" : "（无注入）";
            Console.WriteLine($"  引擎第 {generation} 代启动（{fault}）→ {Path.GetFileName(log)}");
            return p;
        }

        var proc = Launch(firstGeneration: true);
        var waitStart = Stopwatch.StartNew();
        // 注意：引擎只提交到"播放头 + 提交前瞻"，而宿主此刻还没推进播放头，
        // 所以只能等"写头前进过"（早先等 4800 会永远等不到——那是测试自己的 bug）。
        while (shm.AudioWriteHead == 0 && waitStart.Elapsed.TotalSeconds < 30) Thread.Sleep(10);
        if (shm.AudioWriteHead == 0) {
            Console.Error.WriteLine("**引擎始终没有开始提交音频**");
            try { proc.Kill(true); } catch { }
            return 2;
        }
        Console.WriteLine($"  引擎已开始提交（{waitStart.Elapsed.TotalMilliseconds:F0} ms）");
        // 还要等"音源就绪"才能按键：引擎启动时要加载 OpenUTAU.Core 并跑原生自检（1–3 s），
        // 这期间 StartNote 会直接丢弃 note_on（早先没等，导致峰值 0.0000 —— 音符根本没进来）。
        var readyWatch = Stopwatch.StartNew();
        string readyLog = Path.Combine(logDir, "watchdog_engine1.log");
        while (readyWatch.Elapsed.TotalSeconds < 30) {
            try {
                if (File.Exists(readyLog) && File.ReadAllText(readyLog).Contains("—— 已就绪")) break;
            } catch { }
            Thread.Sleep(20);
        }
        Console.WriteLine($"  音源就绪（累计 {waitStart.Elapsed.TotalMilliseconds + readyWatch.Elapsed.TotalMilliseconds:F0} ms）");

        int totalFrames = (int)(sampleRate * seconds);
        var buffer = new float[block * 2];
        var samples = new float[totalFrames];
        var clock = Stopwatch.StartNew();
        bool noteOnSent = false, noteOffSent = false, engineDead = false, restarted = false;
        double maxReadMs = 0, deathMs = -1, restartMs = -1, resumeMs = -1;
        long lastWriteHead = 0;
        double lastWriteChangeMs = 0;
        int outageBlocks = 0;

        for (long pos = 0; pos < totalFrames; pos += block) {
            shm.Playhead = pos;
            double targetMs = pos * 1000.0 / sampleRate;
            while (clock.Elapsed.TotalMilliseconds < targetMs) Thread.SpinWait(40);

            if (!noteOnSent && clock.Elapsed.TotalMilliseconds > 200) {
                shm.TryPushEvent(new OuLiveEvent {
                    Type = (int)OuLiveEventType.NoteOn, A = 69, B = 0, Value = 1.0f, SampleTime = pos,
                });
                noteOnSent = true;
            }
            if (!noteOffSent && clock.Elapsed.TotalMilliseconds > seconds * 1000 * 0.75) {
                shm.TryPushEvent(new OuLiveEvent {
                    Type = (int)OuLiveEventType.NoteOff, A = 69, B = 0, SampleTime = pos,
                });
                noteOffSent = true;
            }

            var readWatch = Stopwatch.StartNew();
            int got = shm.ReadAudio(pos, buffer.AsSpan(0, block * 2));
            readWatch.Stop();
            maxReadMs = Math.Max(maxReadMs, readWatch.Elapsed.TotalMilliseconds);

            if (got == 0) {
                outageBlocks++;
                for (int i = 0; i < block; i++) samples[pos + i] = 0;   // 退化成静音，绝不阻塞
            } else {
                // 恢复时刻只统计"死亡之后第一次重新有声音"
                if (resumeMs < 0 && engineDead && clock.Elapsed.TotalMilliseconds > deathMs) {
                    resumeMs = clock.Elapsed.TotalMilliseconds;
                }
                for (int i = 0; i < block; i++) samples[pos + i] = buffer[i * 2];
            }

            long head = shm.AudioWriteHead;
            if (head != lastWriteHead) {
                lastWriteHead = head;
                lastWriteChangeMs = clock.Elapsed.TotalMilliseconds;
            } else if (!restarted && clock.Elapsed.TotalMilliseconds - lastWriteChangeMs > 500) {
                if (!engineDead) {
                    engineDead = true;
                    deathMs = lastWriteChangeMs;
                    Console.WriteLine($"  **检测到引擎停止提交**（{deathMs:F0} ms）：宿主继续输出静音，" +
                                      $"此刻读路径最大耗时 {maxReadMs:F2} ms");
                }
                if (crashAt >= 0) {
                    restarted = true;
                    var restartWatch = Stopwatch.StartNew();
                    try { proc.Kill(true); } catch { }
                    proc = Launch(firstGeneration: false);
                    long before = shm.AudioWriteHead;
                    var waitEngine = Stopwatch.StartNew();
                    while (waitEngine.Elapsed.TotalSeconds < 20) {
                        if (shm.AudioWriteHead > before) break;
                        Thread.Sleep(5);
                    }
                    restartWatch.Stop();
                    restartMs = clock.Elapsed.TotalMilliseconds - deathMs;
                    // 重同步：把当前按键状态重推给新一代引擎（旧的那代已经带走了事件）
                    if (clock.Elapsed.TotalMilliseconds < seconds * 1000 * 0.7) {
                        shm.TryPushEvent(new OuLiveEvent {
                            Type = (int)OuLiveEventType.NoteOn, A = 69, B = 0, Value = 1.0f, SampleTime = pos,
                        });
                    }
                    Console.WriteLine($"  引擎已重启并重新提交（第 {generation} 代，重启耗时 {restartWatch.Elapsed.TotalMilliseconds:F0} ms）");
                }
            }
        }
        clock.Stop();

        double boundaryJump = 0, localJump = 0;
        if (resumeMs > 0) {
            int resumePos = (int)(resumeMs / 1000.0 * sampleRate);
            for (int i = Math.Max(1, resumePos - 2); i < Math.Min(samples.Length, resumePos + 3); i++) {
                boundaryJump = Math.Max(boundaryJump, Math.Abs(samples[i] - samples[i - 1]));
            }
            for (int i = Math.Max(1, resumePos - sampleRate / 200); i < resumePos; i++) {
                localJump = Math.Max(localJump, Math.Abs(samples[i] - samples[i - 1]));
            }
        }
        double peak = 0;
        foreach (var s in samples) peak = Math.Max(peak, Math.Abs(s));

        Console.WriteLine($"  演奏时长        {seconds:F1} s，峰值 {peak:F4}");
        Console.WriteLine($"  读路径最大耗时  {maxReadMs:F2} ms  ← 判据：宿主从不被阻塞（一个音频块 2.67 ms）");
        Console.WriteLine($"  静音块数        {outageBlocks}（{outageBlocks * block * 1000.0 / sampleRate:F0} ms）");
        if (deathMs >= 0) {
            Console.WriteLine($"  死亡/重启/恢复  {deathMs:F0} ms → {restartMs:F0} ms → {resumeMs:F0} ms");
        }
        if (boundaryJump > 0) {
            Console.WriteLine($"  恢复处跳变      {boundaryJump:F4}（断点前 5 ms 的正常最大跳变 {localJump:F4}，" +
                              $"比值 {boundaryJump / Math.Max(1e-9, localJump):F2}x）");
        }
        try { proc.Kill(true); } catch { }

        bool blockedOk = maxReadMs < 1.0;
        bool silentOk = outageBlocks > 0;
        // 场景判据不同：崩溃场景必须"重启后恢复"；卡死场景引擎自己会恢复，**不应**要求重启
        bool resumeOk = crashAt >= 0 ? (resumeMs > 0 && restartMs > 0) : resumeMs > 0;
        bool noClick = localJump <= 0 || boundaryJump <= Math.Max(0.02, localJump * 3);
        Console.WriteLine(blockedOk && silentOk && resumeOk && noClick
            ? "== 结论：崩溃隔离成立（宿主不阻塞、退化为静音、随后恢复、恢复点无爆音）=="
            : $"== 结论：**未通过**（不阻塞 {blockedOk} / 静音 {silentOk} / 恢复 {resumeOk} / 无爆音 {noClick}）==");
        return blockedOk && silentOk && resumeOk && noClick ? 0 : 2;
    }

    static double ArgValue(string[] args, string name, double fallback) {
        int at = Array.IndexOf(args, name);
        return at >= 0 && args.Length > at + 1 && double.TryParse(args[at + 1], out double v) ? v : fallback;
    }

    // ---------------------------------------------------------------- 切源片段

    /// <summary>
    /// 把源 wav 的一段切出来写成 wav，用于"我们的输出 vs 源里那段本身"的谱比对——
    /// 这是区分"选样不同"与"我们的合成改了共振峰"的关键实验。
    /// 用法：--slice &lt;源.wav&gt; &lt;起点ms&gt; &lt;长度ms&gt; &lt;输出.wav&gt; [采样率]
    /// </summary>
    static int SliceWav(string[] args) {
        int at = Array.IndexOf(args, "--slice");
        if (args.Length < at + 5) {
            Console.Error.WriteLine("用法：--slice <源.wav> <起点ms> <长度ms> <输出.wav> [采样率]");
            return 1;
        }
        var (samples, rate) = WavReader.Read(args[at + 1]);
        double startMs = double.Parse(args[at + 2]);
        double lengthMs = double.Parse(args[at + 3]);
        string outPath = args[at + 4];
        int outRate = args.Length > at + 5 ? int.Parse(args[at + 5]) : rate;
        if (outRate != rate) samples = WavReader.ResampleLinear(samples, rate, outRate);
        int start = Math.Clamp((int)(startMs * outRate / 1000.0), 0, Math.Max(0, samples.Length - 1));
        int length = Math.Min((int)(lengthMs * outRate / 1000.0), samples.Length - start);
        var slice = new float[length];
        Array.Copy(samples, start, slice, 0, length);
        WavReader.WriteMono16(outPath, slice, outRate);
        Console.WriteLine($"切片 {startMs:F0}–{startMs + lengthMs:F0} ms → {Path.GetFileName(outPath)}" +
                          $"（{length} 帧 @ {outRate} Hz）");
        return 0;
    }

    // ---------------------------------------------------------------- 参数化重合成下的 AB

    /// <summary>
    /// **M0-8 的正确判据**：两个 wav 都用 worldline 分析，比较
    /// ①逐帧幅度包络差（dB）②有声帧的对数谱距离 LSD（dB）③f0 偏差（音分）。
    ///
    /// 为什么不比波形相关：WORLD 是参数化重合成，只保留 f0 / 谱包络 / 非周期性，
    /// **不重建原始相位** —— 两次独立渲染同一段音频的波形相关系数天然接近 0（实测 0.06），
    /// 那个数字没有判别力。谱包络与幅度包络才是听感的载体。
    /// 用法：--spectra &lt;a.wav&gt; &lt;b.wav&gt;
    /// </summary>
    static int CompareSpectra(string[] args) {
        int at = Array.IndexOf(args, "--spectra");
        if (args.Length < at + 3) {
            Console.Error.WriteLine("用法：--spectra <a.wav> <b.wav>");
            return 1;
        }
        var (a, rateA) = WavReader.Read(args[at + 1]);
        var (b, rateB) = WavReader.Read(args[at + 2]);
        if (rateA != rateB) {
            Console.WriteLine($"**采样率不同（{rateA} vs {rateB}）**");
            return 2;
        }
        var cfg = RenderConfig.ForSampleRate(rateA);
        Worldline.Analyze(cfg, a, out var f0a, out var spa, out var apa);
        Worldline.Analyze(cfg, b, out var f0b, out var spb, out var apb);
        // 诊断：确认 sp 的量纲（线性功率还是已是 dB），LSD 的算法依赖它
        {
            int mid = f0a.Length / 2;
            var probe = new List<string>();
            for (int bin = 1; bin < cfg.SpSize && probe.Count < 6; bin += cfg.SpSize / 8) {
                probe.Add($"bin{bin}={spa[(long)mid * cfg.SpSize + bin]:E3}");
            }
            Console.WriteLine($"  [诊断] sp 样本（第 {mid} 帧）: {string.Join("  ", probe)}");
        }

        double[] Rms(double[] f0, float[] samples) {
            var r = new double[f0.Length];
            for (int i = 0; i < f0.Length; i++) {
                int start = i * cfg.HopSize;
                double sum = 0;
                int n = 0;
                for (int k = 0; k < cfg.HopSize && start + k < samples.Length; k++) {
                    sum += (double)samples[start + k] * samples[start + k];
                    n++;
                }
                r[i] = n > 0 ? Math.Sqrt(sum / n) : 0;
            }
            return r;
        }
        var rmsA = Rms(f0a, a);
        var rmsB = Rms(f0b, b);

        int bestLag = 0;
        double bestCorr = double.NegativeInfinity;
        for (int lag = -30; lag <= 30; lag++) {
            double dot = 0, na = 0, nb = 0;
            for (int i = 0; i < rmsA.Length; i++) {
                int j = i + lag;
                if (j < 0 || j >= rmsB.Length) continue;
                dot += rmsA[i] * rmsB[j];
                na += rmsA[i] * rmsA[i];
                nb += rmsB[j] * rmsB[j];
            }
            if (na <= 0 || nb <= 0) continue;
            double corr = dot / Math.Sqrt(na * nb);
            if (corr > bestCorr) {
                bestCorr = corr;
                bestLag = lag;
            }
        }

        int spSize = cfg.SpSize;
        double lsdSum = 0, envSum = 0, f0Sum = 0, levelSum = 0, spectralMeanSum = 0;
        int spectralMeanFrames = 0;
        int lsdFrames = 0, envFrames = 0, f0Frames = 0, levelFrames = 0;
        // 分段诊断：差异落在哪个频段（判断"整体倾斜"还是"局部共振峰"）
        double[] bandEdges = [300, 800, 1500, 3000, 5000, 8000];
        var bandW = new double[bandEdges.Length];
        var bandNum = new double[bandEdges.Length];
        var bandMean = new double[bandEdges.Length];
        int voicedA = f0a.Count(v => v > 40);
        int voicedB = f0b.Count(v => v > 40);
        for (int i = 0; i < rmsA.Length; i++) {
            int j = i + bestLag;
            if (j < 0 || j >= rmsB.Length) continue;
            if (rmsA[i] > 1e-4 && rmsB[j] > 1e-4) {
                levelSum += 20 * Math.Log10(rmsA[i] / rmsB[j]);   // 第一遍只累计整体电平差
                levelFrames++;
            }
            if (f0a[i] <= 40 || f0b[j] <= 40) continue;
            f0Sum += Math.Abs(1200 * Math.Log2(f0a[i] / f0b[j]));
            f0Frames++;
            double frameSum = 0;
            int binLimit = Math.Min(spSize, 8000 * cfg.FftSize / rateA);   // 只比到 8 kHz
            // **按能量加权的对数谱距离**：`sp` 是线性量，谱从 1e-3 跨到 1e-10（约 70 dB），
            // 高频噪声底（-100 dB，听不见）在两个渲染器之间能差 30 dB，若等权平均会完全主导结果
            // ——这正是早先"包络差 2 dB 却报 LSD 29 dB"的原因。取每 bin 的能量做权重后，
            // 差异回到听得见的频段（标准做法：weighted log spectral distortion）。
            double wSum = 0, wNum = 0, wMean = 0;
            for (int bin = 1; bin < binLimit; bin += 2) {
                double sa = spa[(long)i * spSize + bin];
                double sb = spb[(long)j * spSize + bin];
                if (sa <= 1e-12 || sb <= 1e-12) continue;
                double d = 10 * Math.Log10(sa) - 10 * Math.Log10(sb);
                double w = Math.Max(sa, sb);
                wNum += w * d * d;
                wMean += w * d;
                wSum += w;
                double hz = (double)bin * rateA / cfg.FftSize;
                for (int band = 0; band < bandEdges.Length; band++) {
                    if (hz <= bandEdges[band]) {
                        bandNum[band] += w * d * d;
                        bandMean[band] += w * d;
                        bandW[band] += w;
                        break;
                    }
                }
            }
            if (wSum > 0) {
                lsdSum += Math.Sqrt(wNum / wSum);
                spectralMeanSum += wMean / wSum;      // 每帧的能量加权平均谱差
                spectralMeanFrames++;
                lsdFrames++;
            }
        }

        // 整体电平差 vs 包络形状差：先把中位电平差扣掉，才是"动态包络"的差别
        double levelDb = levelFrames > 0 ? levelSum / levelFrames : 0;
        envSum = 0;
        envFrames = 0;
        for (int i = 0; i < rmsA.Length; i++) {
            int j = i + bestLag;
            if (j < 0 || j >= rmsB.Length) continue;
            if (rmsA[i] <= 1e-4 || rmsB[j] <= 1e-4) continue;
            double d = 20 * Math.Log10(rmsA[i] / rmsB[j]) - levelDb;
            envSum += Math.Abs(d);
            envFrames++;
        }
        double lsd = lsdFrames > 0 ? lsdSum / lsdFrames : 999;
        double env = envFrames > 0 ? envSum / envFrames : 999;
        Console.WriteLine("== M0-8 参数化重合成比对 ==");
        Console.WriteLine($"  A  {Path.GetFileName(args[at + 1])}: {a.Length * 1000.0 / rateA:F0} ms，有声帧 {voicedA}/{f0a.Length}");
        Console.WriteLine($"  B  {Path.GetFileName(args[at + 2])}: {b.Length * 1000.0 / rateB:F0} ms，有声帧 {voicedB}/{f0b.Length}");
        Console.WriteLine($"  包络对齐        {bestLag * cfg.FrameMs:F0} ms（逐帧 RMS 包络相关 {bestCorr:F3}）");
        Console.WriteLine($"  整体电平差      {levelDb:F2} dB（A/B，正=我们更响）");
        Console.WriteLine($"  动态包络差      {env:F2} dB（扣掉整体电平后，{envFrames} 帧）");
        double spectralMean = spectralMeanFrames > 0 ? spectralMeanSum / spectralMeanFrames : 0;
        // E[(d-μ)²] = E[d²] - μ²：归一化后的"谱形状"差（把整体电平差从谱距离里剥掉）
        double lsdNormalized = Math.Sqrt(Math.Max(0, lsd * lsd - spectralMean * spectralMean));
        Console.WriteLine($"  对数谱距离 LSD  {lsd:F2} dB（{lsdFrames} 帧有声重叠，能量加权）");
        Console.WriteLine($"  └ 归一化后      {lsdNormalized:F2} dB（扣掉 {spectralMean:F2} dB 的整体谱电平差，剩下的才是谱形状）");
        Console.WriteLine("  分段谱差（能量加权；正=我们更响）:");
        double low = 0;
        double totalBandEnergy = bandW.Sum();
        for (int band = 0; band < bandEdges.Length; band++) {
            if (bandW[band] <= 0) continue;
            double mean = bandMean[band] / bandW[band];
            double lsdBand = Math.Sqrt(Math.Max(0, bandNum[band] / bandW[band] - mean * mean));
            double share = totalBandEnergy > 0 ? bandW[band] / totalBandEnergy * 100 : 0;
            // 能量占比很低的频段（>3 kHz 常常只占零点几个百分点）差多少 dB 都不影响听感，
            // 标注出来避免把它当成"重要差异"（这正是先前把 -50 dB 当严重问题展示的错误）。
            string note = share < 1.0 ? "  ← 能量占比极低，听不出" : "";
            Console.WriteLine($"    {low,5:F0}–{bandEdges[band],-5:F0} Hz  电平差 {mean,7:F2} dB   形状差 {lsdBand,6:F2} dB" +
                              $"   能量占比 {share,5:F1}%{note}");
            low = bandEdges[band];
        }
        Console.WriteLine($"  f0 平均偏差     {(f0Frames > 0 ? f0Sum / f0Frames : 0):F0} 音分（{f0Frames} 帧）");
        bool ok = lsdNormalized < 3.0 && env < 3.0;
        Console.WriteLine(ok
            ? "== 结论：谱包络与幅度包络都在 3 dB 内 —— 听感接近 =="
            : $"== 结论：仍有差距（归一化 LSD {lsdNormalized:F1} dB / 包络 {env:F1} dB）；3 dB 内才算听感接近 ==");
        return ok ? 0 : 2;
    }

    // ---------------------------------------------------------------- 源定位（反推循环规则）

    /// <summary>
    /// 把参考音频逐段"对回"源音频：对参考里每 <paramref name="stepMs"/> 毫秒的位置，
    /// 在源里搜出归一化相关最高的位置，从而反推出渲染器用的是"1:1 播放 + 从哪循环"。
    /// 这个是 M0-8 用来**不靠猜**确定延音规则的工具。
    /// 用法：--map &lt;参考.wav&gt; &lt;源.wav&gt; [窗口ms=20] [步进ms=20]
    /// </summary>
    static int MapToSource(string[] args) {
        int at = Array.IndexOf(args, "--map");
        if (args.Length < at + 3) {
            Console.Error.WriteLine("用法：--map <参考.wav> <源.wav> [窗口ms=20] [步进ms=20]");
            return 1;
        }
        var (reference, refRate) = WavReader.Read(args[at + 1]);
        var (source, srcRate) = WavReader.Read(args[at + 2]);
        if (refRate != srcRate) {
            Console.WriteLine($"**采样率不同（{refRate} vs {srcRate}）**");
            return 2;
        }
        int winMs = args.Length > at + 3 ? int.Parse(args[at + 3]) : 20;
        int stepMs = args.Length > at + 4 ? int.Parse(args[at + 4]) : 20;
        int win = refRate * winMs / 1000;
        int step = refRate * stepMs / 1000;
        int searchStep = Math.Max(1, refRate / 400);          // 源侧搜索步进 2.5 ms

        Console.WriteLine("== 源定位（参考 → 源）==");
        Console.WriteLine($"  参考 {Path.GetFileName(args[at + 1])}: {reference.Length * 1000.0 / refRate:F0} ms");
        Console.WriteLine($"  源   {Path.GetFileName(args[at + 2])}: {source.Length * 1000.0 / srcRate:F0} ms");
        Console.WriteLine($"  窗口 {winMs} ms / 步进 {stepMs} ms / 源搜索步进 {searchStep * 1000.0 / refRate:F1} ms");
        Console.WriteLine("  参考位置 →  源位置   相关");
        var map = new List<(double OutMs, double SrcMs, double Corr)>();
        for (int pos = 0; pos + win <= reference.Length; pos += step) {
            // 参考窗口的均值/能量
            double refMean = 0;
            for (int i = 0; i < win; i++) refMean += reference[pos + i];
            refMean /= win;
            double refEnergy = 0;
            for (int i = 0; i < win; i++) {
                double v = reference[pos + i] - refMean;
                refEnergy += v * v;
            }
            if (refEnergy < 1e-9) continue;
            double best = double.NegativeInfinity;
            int bestPos = 0;
            for (int sp = 0; sp + win <= source.Length; sp += searchStep) {
                double srcMean = 0;
                for (int i = 0; i < win; i++) srcMean += source[sp + i];
                srcMean /= win;
                double dot = 0, srcEnergy = 0;
                for (int i = 0; i < win; i++) {
                    double a = reference[pos + i] - refMean;
                    double b = source[sp + i] - srcMean;
                    dot += a * b;
                    srcEnergy += b * b;
                }
                if (srcEnergy < 1e-9) continue;
                double corr = dot / Math.Sqrt(refEnergy * srcEnergy);
                if (corr > best) {
                    best = corr;
                    bestPos = sp;
                }
            }
            double outMs = pos * 1000.0 / refRate;
            double srcMs = bestPos * 1000.0 / refRate;
            map.Add((outMs, srcMs, best));
            Console.WriteLine($"  {outMs,7:F0} ms → {srcMs,7:F0} ms   {best,6:F3}");
        }

        // 归纳：找出"两次落在同一源区间"的模式，推断循环长度
        Console.WriteLine();
        if (map.Count >= 3) {
            var good = map.Where(m => m.Corr > 0.5).ToList();
            Console.WriteLine($"  相关 > 0.5 的段：{good.Count}/{map.Count}");
            if (good.Count >= 2) {
                double srcStart = good.Min(m => m.SrcMs);
                double srcEnd = good.Max(m => m.SrcMs);
                Console.WriteLine($"  源区间跨度      {srcStart:F0} → {srcEnd:F0} ms");
                // 相邻输出位置之间源位置的回退（= 循环发生处）
                for (int i = 1; i < good.Count; i++) {
                    double delta = good[i].SrcMs - good[i - 1].SrcMs;
                    if (delta < -1) {
                        Console.WriteLine($"  **循环**：输出 {good[i - 1].OutMs:F0} → {good[i].OutMs:F0} ms 时，" +
                                          $"源位置从 {good[i - 1].SrcMs:F0} 回退到 {good[i].SrcMs:F0} ms" +
                                          $"（循环长度 ≈ {good[i - 1].SrcMs - good[i].SrcMs + (good[i].OutMs - good[i - 1].OutMs):F0} ms）");
                    }
                }
            }
        }
        return 0;
    }

    /// <summary>
    /// 体检一个渲染出来的 wav：时长、峰值/RMS、以及用 worldline 自己分析得到的 f0
    /// （这是 M0-8 最硬的一条断言：渲染出来的音高必须等于按键的音高）。
    /// 用法：--analyze &lt;wav&gt; [期望频率 Hz]
    /// </summary>
    static int AnalyzeWav(string[] args) {
        int at = Array.IndexOf(args, "--analyze");
        if (args.Length < at + 2) {
            Console.Error.WriteLine("用法：--analyze <wav> [期望频率Hz]");
            return 1;
        }
        string path = args[at + 1];
        double? expected = args.Length > at + 2 && double.TryParse(args[at + 2], out double e) ? e : null;
        var (samples, rate) = WavReader.Read(path);
        var cfg = RenderConfig.ForSampleRate(rate);
        var watch = Stopwatch.StartNew();
        Worldline.Analyze(cfg, samples, out var f0, out _, out _);
        watch.Stop();

        double peak = 0, sum = 0;
        foreach (var s in samples) {
            peak = Math.Max(peak, Math.Abs(s));
            sum += (double)s * s;
        }
        var voiced = f0.Where(v => v > 1).ToList();
        voiced.Sort();
        double median = voiced.Count > 0 ? voiced[voiced.Count / 2] : 0;
        double p10 = voiced.Count > 0 ? voiced[(int)(voiced.Count * 0.1)] : 0;
        double p90 = voiced.Count > 0 ? voiced[(int)(voiced.Count * 0.9)] : 0;
        Console.WriteLine("== 渲染结果体检 ==");
        Console.WriteLine($"  文件            {Path.GetFileName(path)}");
        Console.WriteLine($"  时长/采样率     {samples.Length * 1000.0 / rate:F0} ms / {rate} Hz");
        Console.WriteLine($"  峰值 / RMS      {peak:F4} / {Math.Sqrt(sum / Math.Max(1, samples.Length)):F5}");
        Console.WriteLine($"  有声帧          {voiced.Count} / {f0.Length}");
        Console.WriteLine($"  f0 中位          {median:F1} Hz（10% {p10:F1}，90% {p90:F1}）");
        Console.WriteLine($"  分析耗时        {watch.Elapsed.TotalMilliseconds:F1} ms");
        if (expected.HasValue && median > 0) {
            double cents = 1200 * Math.Log2(median / expected.Value);
            bool ok = Math.Abs(cents) < 50;
            Console.WriteLine($"  音高偏差        {cents:F0} 音分（期望 {expected:F1} Hz）{(ok ? "OK" : "**偏离 > 50 音分**")}");
            return ok ? 0 : 2;
        }
        return 0;
    }

    /// <summary>
    /// 用本引擎渲染一个音符并写成 wav，供与 OpenUTAU 导出的同一音符做 AB 比对。
    /// 参数可以是 `--render <音源> <别名> <音高> <毫秒> <输出> [采样率]`，
    /// 也可以是 `--render <音源> --lyric a --tone 69 --ms 900 <输出> [采样率]`（按 UTAU 规则查找）。
    /// 用法：--render &lt;音源目录&gt; &lt;oto 别名&gt; &lt;midi 音高&gt; &lt;毫秒&gt; &lt;输出.wav&gt; [采样率]
    /// </summary>
    static int RenderNoteToWav(string[] args) {
        int at = Array.IndexOf(args, "--render");
        if (args.Length < at + 3) {
            Console.Error.WriteLine("用法：--render <音源目录> <oto别名> <midi音高> <毫秒> <输出.wav> [采样率]");
            Console.Error.WriteLine("  或：--render <音源目录> --lyric a --tone 69 --ms 900 <输出.wav> [采样率]");
            return 1;
        }
        string voicebankDir = args[at + 1];
        bool byLyric = args[at + 2].StartsWith("--", StringComparison.Ordinal);
        string alias = byLyric ? "" : args[at + 2];
        int tone = byLyric ? 69 : int.Parse(args[at + 3]);
        double ms = byLyric ? 900 : double.Parse(args[at + 4]);
        string outPath;
        int sampleRate;
        string lyric = "a";
        if (byLyric) {
            int lyricAt = Array.IndexOf(args, "--lyric");
            if (lyricAt >= 0 && args.Length > lyricAt + 1) lyric = args[lyricAt + 1];
            int toneAt = Array.IndexOf(args, "--tone");
            if (toneAt >= 0 && args.Length > toneAt + 1) tone = int.Parse(args[toneAt + 1]);
            int msAt = Array.IndexOf(args, "--ms");
            if (msAt >= 0 && args.Length > msAt + 1) ms = double.Parse(args[msAt + 1]);
            // 显式参数优先，避免"最后一个非 -- 参数"这种含糊规则把采样率当成文件名
            int outAt = Array.IndexOf(args, "--out");
            int rateAt = Array.IndexOf(args, "--rate");
            var rest = args.Skip(at + 2).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
            outPath = outAt >= 0 && args.Length > outAt + 1 ? args[outAt + 1] : rest[^1];
            sampleRate = rateAt >= 0 && args.Length > rateAt + 1 ? int.Parse(args[rateAt + 1]) : 48000;
            if (outAt < 0) {
                // 兼容旧写法：路径后紧跟采样率
                if (rest.Count > 1 && int.TryParse(rest[^2], out int r) && r >= 8000) {
                    sampleRate = r;
                    outPath = rest[rest.Count - 2];
                }
            }
        } else {
            outPath = args[at + 5];
            sampleRate = args.Length > at + 6 ? int.Parse(args[at + 6]) : 44100;
        }

        var vb = Voicebank.Load(voicebankDir);
        var entry = byLyric
            ? vb.Lookup(lyric, tone) ?? throw new InvalidOperationException(
                $"按 UTAU 规则找不到 lyric=\"{lyric}\" tone={tone}({Voicebank.NoteName(tone)}) 对应的条目")
            : vb.Entries.FirstOrDefault(e => e.Alias == alias)
              ?? throw new InvalidOperationException($"音源里没有别名 '{alias}'（共 {vb.Entries.Count} 条）");
        if (byLyric) {
            Console.WriteLine($"音源：{vb.Directory}（{vb.Entries.Count} 条，{vb.DistinctWavFiles.Count()} 个 wav）");
            Console.WriteLine($"查找结果：\"{entry.Alias}\" @ {(entry.Folder == "" ? "顶层" : entry.Folder)}（{entry.WavFile}，" +
                              $"offset={entry.OffsetMs:F0}ms cutoff={entry.CutoffMs:F0}ms pre={entry.PreutteranceMs:F0}ms " +
                              $"cons={entry.ConsonantMs:F0}ms）");
        }
        var cfg = RenderConfig.ForSampleRate(sampleRate);
        var cache = new AnalysisCache();
        var analyzed = cache.Get(vb.WavPathOf(entry), cfg);
        double end = entry.CutoffMs > 0 ? -entry.CutoffMs : -entry.CutoffMs + entry.OffsetMs;
        var spec = new NoteSpec {
            Tone = tone, LengthMs = ms, OffsetMs = entry.OffsetMs, EndMs = end,
            ConsonantMs = entry.ConsonantMs, PreutteranceMs = entry.PreutteranceMs, Gain = 0.7,
        };
        var renderer = new NoteRenderer(analyzed, cfg, spec);
        var sustain = renderer.SustainRegion;
        double frameMs = cfg.FrameMs;
        Console.WriteLine($"延音区: 源 {sustain.Start * frameMs:F0} → {sustain.End * frameMs:F0} ms" +
                          $"（长 {(sustain.End - sustain.Start) * frameMs:F0} ms）" +
                          $"，起读 {analyzed.Frames} 帧的源，输出 {renderer.Frames} 帧" +
                          $"（源总长 {analyzed.Samples.Length * 1000.0 / cfg.SampleRate:F0} ms）");
        var samples = new float[(long)renderer.Frames * cfg.HopSize];
        int pos = 0;
        var scratch = new RenderScratch();
        while (pos < renderer.Frames) {
            int chunk = Math.Min(8, renderer.Frames - pos);
            var buffer = new float[chunk * cfg.HopSize];
            renderer.RenderChunkInto(pos, chunk, buffer, scratch);
            Array.Copy(buffer, 0, samples, (long)pos * cfg.HopSize, buffer.Length);
            pos += chunk;
        }
        WriteWav16(outPath, samples, sampleRate);
        double peak = samples.Max(Math.Abs);
        Console.WriteLine($"已渲染 {alias} tone={tone}：{samples.Length} 帧（{samples.Length * 1000.0 / sampleRate:F0} ms），" +
                          $"峰值 {peak:F4} → {outPath}");
        return 0;
    }

    /// <summary>
    /// 两个 wav 的 AB 比对：长度/峰值/RMS、最佳延迟下的相关性、分窗能量差与频谱重心差。
    /// 用于"本引擎渲染 vs OpenUTAU 导出同一音符"的听感接近度判断。
    /// </summary>
    static int CompareWavs(string[] args) {
        int at = Array.IndexOf(args, "--ab");
        if (args.Length < at + 3) {
            Console.Error.WriteLine("用法：--ab <a.wav> <b.wav>");
            return 1;
        }
        var (a, rateA) = WavReader.Read(args[at + 1]);
        var (b, rateB) = WavReader.Read(args[at + 2]);
        if (rateA != rateB) {
            Console.WriteLine($"**采样率不同（{rateA} vs {rateB}）：请先统一采样率再比对**");
            return 2;
        }
        Console.WriteLine("== M0-8 AB 比对 ==");
        Console.WriteLine($"  A  {Path.GetFileName(args[at + 1])}: {a.Length} 帧（{a.Length * 1000.0 / rateA:F0} ms），峰值 {Peak(a):F4}，RMS {Rms(a):F5}");
        Console.WriteLine($"  B  {Path.GetFileName(args[at + 2])}: {b.Length} 帧（{b.Length * 1000.0 / rateB:F0} ms），峰值 {Peak(b):F4}，RMS {Rms(b):F5}");

        // 最佳延迟（±50 ms）下的归一化相关：允许录音/渲染起点有一点偏移
        int maxLag = rateA / 20;
        double best = double.NegativeInfinity;
        int bestLag = 0;
        int n = Math.Min(a.Length, b.Length);
        for (int lag = -maxLag; lag <= maxLag; lag += 8) {
            double sum = 0, na = 0, nb = 0;
            for (int i = 0; i < n; i += 4) {
                int j = i + lag;
                if (j < 0 || j >= b.Length) continue;
                sum += (double)a[i] * b[j];
                na += (double)a[i] * a[i];
                nb += (double)b[j] * b[j];
            }
            double corr = (na > 0 && nb > 0) ? sum / Math.Sqrt(na * nb) : 0;
            if (corr > best) {
                best = corr;
                bestLag = lag;
            }
        }
        Console.WriteLine($"  最佳延迟/相关    {bestLag * 1000.0 / rateA:F1} ms / 相关系数 {best:F3}" +
                          $"（1.000 = 波形完全一致；> 0.8 通常表示同音高同音色）");

        // 分窗能量差（20 ms 窗，比较动态包络）与频谱重心差
        int win = rateA / 50;
        double energySum = 0, centroidSum = 0;
        int windows = 0;
        for (int start = 0; start + win <= n; start += win) {
            double ea = WindowEnergy(a, start, win);
            double eb = WindowEnergy(b, start + bestLag, win);
            if (ea > 1e-9 && eb > 1e-9) {
                energySum += Math.Abs(10 * Math.Log10(ea / eb));
                windows++;
            }
            double ca = Centroid(a, start, win, rateA);
            double cb = Centroid(b, start + bestLag, win, rateA);
            if (ca > 0 && cb > 0) centroidSum += Math.Abs(1200 * Math.Log2(ca / cb));   // 以音分计
        }
        double energyDb = windows > 0 ? energySum / windows : 0;
        double centroidCents = windows > 0 ? centroidSum / windows : 0;
        Console.WriteLine($"  分窗能量差       {energyDb:F2} dB（20 ms 窗内的动态包络平均差）");
        Console.WriteLine($"  频谱重心差       {centroidCents:F0} 音分（音色亮度平均差）");

        bool close = best > 0.8 && energyDb < 3 && centroidCents < 200;
        Console.WriteLine(close
            ? "== 结论：听感接近（相关性 > 0.8，包络差 < 3 dB，亮度差 < 200 音分）=="
            : "== 结论：差异偏大，需要排查（相位对齐 / oto 参数 / 增益 / 重采样）==");
        return close ? 0 : 2;
    }

    static double Peak(float[] x) {
        double peak = 0;
        foreach (var v in x) peak = Math.Max(peak, Math.Abs(v));
        return peak;
    }

    static double Rms(float[] x) {
        if (x.Length == 0) return 0;
        double sum = 0;
        foreach (var v in x) sum += (double)v * v;
        return Math.Sqrt(sum / x.Length);
    }

    static double WindowEnergy(float[] x, int start, int length) {
        double sum = 0;
        for (int i = 0; i < length; i++) {
            int index = start + i;
            if (index < 0 || index >= x.Length) return 0;
            sum += (double)x[index] * x[index];
        }
        return sum;
    }

    /// <summary>用一阶矩估计频谱重心（不需要 FFT，量级足够比较音色亮度）。</summary>
    static double Centroid(float[] x, int start, int length, int sampleRate) {
        double num = 0, den = 0, prev = 0;
        for (int i = 0; i < length; i++) {
            int index = start + i;
            if (index < 0 || index >= x.Length) return 0;
            double diff = x[index] - prev;
            prev = x[index];
            num += Math.Abs(diff) * i;
            den += Math.Abs(diff);
        }
        if (den < 1e-9) return 0;
        return num / den / length * sampleRate * 0.5 + 1;
    }

    /// <summary>写 16 位 PCM 单声道 wav（比对用；正式导出走引擎的共享内存路径）。</summary>
    static void WriteWav16(string path, float[] samples, int sampleRate) {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        int dataBytes = samples.Length * 2;
        writer.Write("RIFF"u8.ToArray());
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray());
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8.ToArray());
        writer.Write(dataBytes);
        foreach (var s in samples) {
            writer.Write((short)Math.Clamp(s * 32767.0, -32768, 32767));
        }
    }
}
