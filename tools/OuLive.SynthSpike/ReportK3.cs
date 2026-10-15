using System.Diagnostics;
using System.Text;
using OuLive.Render;
using OuLive.Synth;

namespace OuLive.SynthSpike;

/// <summary>
/// K3 尖峰侧仪器（§12 裁K3 · 阶段二）：<see cref="KernelWindowDriver"/> 的三项自证。
///  ① **重放 == 直接渲染逐位**：真回跳（Reset + 从帧 0 重放）得到的窗口，与整段渲染的同位置切片逐位相等；
///  ② **50× 片段重放逐位**：同一实例上对同一窗口连做 50 次（每次都是真回跳），50 个结果两两逐位相等
///     且都等于整段切片（对齐 Spike M0-11「同一 renderer 反复调同一窗口」的模式）；
///  ③ **20 s 长音重放耗时有界**：整段、单调分窗、真回跳三种路径的墙钟耗时（供 R3 首音门预算）。
/// 另附「暂存优先」自证：注入整段暂存后，回跳**零重放**（<see cref="KernelWindowDriver.StagingServeCount"/>）。
/// </summary>
internal static class ReportK3 {
    public const int PrimaryRate = 44100;

    sealed class ArrayStaging : IWindowStaging {
        readonly float[] _y;
        public ArrayStaging(float[] y) => _y = y;
        public int TryRead(long samplePos, Span<float> dst) {
            if (samplePos < 0 || samplePos + dst.Length > _y.Length) return 0;
            _y.AsSpan((int)samplePos, dst.Length).CopyTo(dst);
            return dst.Length;
        }
    }

    static PFrame[] FramesOf(SourceWindow w, PFrame[] pool) {
        for (int f = 0; f < w.Frames; f++) {
            pool[f].F0 = w.F0[f];
            pool[f].Ap = w.Ap[f];
            pool[f].FrameIndex = f;
            pool[f].Sp = new ReadOnlyMemory<float>(w.Sp, f * w.SpSize, w.SpSize);
        }
        return pool;
    }

    /// <summary>
    /// **复用同一实例**的帧供给（与引擎侧 <c>NoteRenderer.FrameAt</c> 同口径）：
    /// 专门用来证明窗口驱动对"帧供给方返回共享可变实例"是安全的
    /// （驱动内部必须**逐帧 Push**（Push 立即拷贝 Sp），否则只会拷到最后一帧）。
    /// </summary>
    static Func<int, PFrame> SharedFrameAt(SourceWindow w) {
        var fr = new PFrame();
        var row = new float[w.SpSize];
        return f => {
            f = Math.Clamp(f, 0, w.Frames - 1);
            fr.F0 = w.F0[f];
            fr.Ap = w.Ap[f];
            fr.FrameIndex = f;
            Array.Copy(w.Sp, (long)f * w.SpSize, row, 0, w.SpSize);
            fr.Sp = new ReadOnlyMemory<float>(row);
            return fr;
        };
    }

    static PFrame[] NewPool(int n) {
        var a = new PFrame[n];
        for (int i = 0; i < n; i++) a[i] = new PFrame();
        return a;
    }

    static string ShaOf(ReadOnlySpan<float> x) => AudioIo.Sha256(x);

    public static int DriverSelfTest(Context ctx) {
        int rate = PrimaryRate;
        var log = new StringBuilder();
        void W(string s) { Console.WriteLine(s); log.AppendLine(s); }

        var w = ctx.Window(rate);
        var cfg = ctx.CfgFor(rate);
        int hop = cfg.HopSize;
        var frames = FramesOf(w, NewPool(w.Frames));
        Func<int, PFrame> frameAt = SharedFrameAt(w);

        W("## 阶段二自证 · KernelWindowDriver（窗口驱动 + 单调游标 + 回跳重放）");
        W("");
        W($"> 输入：别名「{ctx.Entry.Alias}」tone={ctx.Tone}，{w.Frames} 帧（{w.Frames * cfg.FrameMs:F0} ms），hop={hop}，核=harmonic，seed={Program.Opt.Seed}，amp-convention sqrt。");
        W($"> 命令：`dotnet run --project tools\\OuLive.SynthSpike -c Release --no-build -- {ctx.CmdArgs} --synth harmonic --whole --k3-driver-selftest`");
        W("");

        // ---------- 参照：整段渲染（同一份帧序列）
        var kRef = Harness.Create("harmonic", cfg, Program.Opt.Seed, w.Frames + 4, w.SpScale, Program.CliGain, true);
        var reference = Harness.RenderFrames(kRef, frames, w.Frames * hop);
        kRef.Dispose();
        string refSha = ShaOf(reference);
        W($"参照整段：{reference.Length} 样本 sha256 = `{refSha}`");
        W("");

        // ---------- ① 单调分窗 == 整段
        int chunk = Program.ChunkFrames(ctx);
        var kA = Harness.Create("harmonic", cfg, Program.Opt.Seed, chunk + 4, w.SpScale, Program.CliGain, true);
        var drvA = new KernelWindowDriver(kA, frameAt, w.Frames, hop, Math.Max(1, chunk));
        var seq = new float[w.Frames * hop];
        for (int s = 0; s < w.Frames; s += chunk) {
            int c = Math.Min(chunk, w.Frames - s);
            int got = drvA.Render(s, c, seq.AsSpan(s * hop, c * hop));
            if (got != c * hop) throw new InvalidOperationException($"① 顺序分窗写不足：s={s} got={got}/{c * hop}");
        }
        bool seqOk = ShaOf(seq) == refSha;
        W($"### ① 单调分窗 == 整段（chunk={chunk} 帧 = {Program.Opt.ChunkMs:F0} ms，ReplayCount={drvA.ReplayCount}）");
        W("");
        W("| 路径 | sha256（样本字节） | 判定 |");
        W("|---|---|---|");
        W($"| 顺序分窗（driver） | `{ShaOf(seq)}` | {(seqOk ? "✅ 逐位相等" : "❌ 不等")} |");
        W($"| 整段参照 | `{refSha}` | — |");
        W("");
        kA.Dispose();

        // ---------- ①b 真回跳
        int jf = Math.Max(1, w.SustainStartOut);
        int cf = Math.Min(chunk, w.Frames - jf);
        var kB = Harness.Create("harmonic", cfg, Program.Opt.Seed, w.Frames + 4, w.SpScale, Program.CliGain, true);
        var drvB = new KernelWindowDriver(kB, frameAt, w.Frames, hop, Math.Max(1, chunk));
        var whole = new float[w.Frames * hop];
        drvB.Render(0, w.Frames, whole);
        var frag = new float[cf * hop];
        drvB.Render(jf, cf, frag);
        string wantFragSha = ShaOf(reference.AsSpan(jf * hop, cf * hop));
        bool replayOk = ShaOf(frag) == wantFragSha;
        W($"### ①b 真回跳（游标推进到 {w.Frames} 帧后请求 [{jf},{jf + cf}) ⇒ Reset + 从帧 0 重放）");
        W("");
        W("| 对象 | sha256 | 判定 |");
        W("|---|---|---|");
        W($"| 回跳窗口（ReplayCount={drvB.ReplayCount}） | `{ShaOf(frag)}` | {(replayOk ? "✅ 与整段同位置切片逐位相等" : "❌ 不等")} |");
        W($"| 整段切片 [{jf},{jf + cf}) | `{wantFragSha}` | — |");
        W("");

        // ---------- ② 50× 片段重放逐位
        var hashes = new List<string>();
        long replayBefore = drvB.ReplayCount;
        for (int i = 0; i < 50; i++) {
            var y = new float[cf * hop];
            drvB.Render(jf, cf, y);
            hashes.Add(ShaOf(y));
        }
        bool allSame = hashes.All(h => h == hashes[0]);
        bool allRef = hashes.All(h => h == wantFragSha);
        W("### ② 50× 片段重放逐位（同一实例同一窗口连续 50 次；对齐 Spike M0-11 模式）");
        W("");
        W($"- 50 次 sha256 去重后 = **{hashes.Distinct().Count()}** 个值；全部 = 整段切片：**{(allRef ? "✅" : "❌")}**；50 次两两相同：**{(allSame ? "✅" : "❌")}**");
        W($"- 50 次全部走**真回跳**：ReplayCount {replayBefore} → {drvB.ReplayCount}（Δ={drvB.ReplayCount - replayBefore}）");
        W($"- 样值：`{hashes[0]}`");
        W("");

        // ---------- ②b 暂存优先
        var kC = Harness.Create("harmonic", cfg, Program.Opt.Seed, w.Frames + 4, w.SpScale, Program.CliGain, true);
        var drvC = new KernelWindowDriver(kC, frameAt, w.Frames, hop, Math.Max(1, chunk), new ArrayStaging(reference));
        drvC.Render(0, w.Frames, new float[w.Frames * hop]);   // 先把游标推到末尾（一次前向整段）
        long r0 = drvC.ReplayCount, s0 = drvC.StagingServeCount;
        bool stagedOk = true;
        for (int i = 0; i < 50; i++) {
            var y = new float[cf * hop];
            drvC.Render(jf, cf, y);
            if (ShaOf(y) != wantFragSha) stagedOk = false;
        }
        W("### ②b 暂存优先（P2：重放只在真回跳）：注入整段暂存后回跳零重放");
        W("");
        W($"- 50 次回跳：ReplayCount Δ={drvC.ReplayCount - r0}（必须 0），StagingServeCount Δ={drvC.StagingServeCount - s0}（必须 50）；结果 50 次全部等于整段切片：**{(stagedOk ? "✅" : "❌")}**");
        W("");
        kC.Dispose();
        kB.Dispose();

        // ---------- ③ 20 s 长音
        var o20 = Program.Opt.Clone();
        o20.Ms = 20000;
        var ctx20 = Program.PrepareWith(ctx.Root, o20);
        var w20 = ctx20.Window(rate);
        int n20 = w20.Frames;
        var frames20 = FramesOf(w20, NewPool(n20));
        Func<int, PFrame> at20 = SharedFrameAt(w20);
        double sec20 = n20 * cfg.FrameMs / 1000.0;

        var swWhole = Stopwatch.StartNew();
        var k20 = Harness.Create("harmonic", cfg, Program.Opt.Seed, n20 + 4, w20.SpScale, Program.CliGain, true);
        var y20 = Harness.RenderFrames(k20, frames20, n20 * hop);
        swWhole.Stop();
        k20.Dispose();
        string sha20 = ShaOf(y20);

        var k20b = Harness.Create("harmonic", cfg, Program.Opt.Seed, chunk + 4, w20.SpScale, Program.CliGain, true);
        var d20 = new KernelWindowDriver(k20b, at20, n20, hop, Math.Max(1, chunk));
        var seq20 = new float[n20 * hop];
        var swSeq = Stopwatch.StartNew();
        for (int s = 0; s < n20; s += chunk) {
            int c = Math.Min(chunk, n20 - s);
            d20.Render(s, c, seq20.AsSpan(s * hop, c * hop));
        }
        swSeq.Stop();
        bool seq20Ok = ShaOf(seq20) == sha20;

        int j20 = n20 - 10, c20 = 10;
        var rep = new float[c20 * hop];
        var swReplay = Stopwatch.StartNew();
        int got20 = d20.Render(j20, c20, rep);
        swReplay.Stop();
        bool rep20Ok = ShaOf(rep) == ShaOf(y20.AsSpan(j20 * hop, c20 * hop));

        W($"### ③ 20 s 长音（{n20} 帧 = {sec20:F1} s @ {rate} Hz）重放耗时有界（R3 首音门预算）");
        W("");
        W("| 路径 | 墙钟 (ms) | 相对 20 s 音频 | 输出样本 | sha 一致 |");
        W("|---|---|---|---|---|");
        W($"| 整段一次渲染（整段推帧 + 一次拉满） | {swWhole.Elapsed.TotalMilliseconds:F1} | ×{swWhole.Elapsed.TotalSeconds / sec20:F4} | {y20.Length} | `{sha20}` |");
        W($"| 单调分窗（chunk={chunk} 帧） | {swSeq.Elapsed.TotalMilliseconds:F1} | ×{swSeq.Elapsed.TotalSeconds / sec20:F4} | {seq20.Length} | {(seq20Ok ? "✅" : "❌")} |");
        W($"| **真回跳**（游标 {n20} → 请求 [{j20},{j20 + c20}) ⇒ 复位 + 重放 {n20} 帧） | **{swReplay.Elapsed.TotalMilliseconds:F1}** | ×{swReplay.Elapsed.TotalSeconds / sec20:F4} | {got20} | {(rep20Ok ? "✅" : "❌")} |");
        W("");
        W("> 读法（R3 预算）：最坏回跳 = **从帧 0 重放整条音**，上表第三行就是「20 s 上限音符」的最坏值");
        W($"> （引擎 <c>MaxNoteMs=20000</c>）⇒ 首块渲染时间的上界 ≈ {swReplay.Elapsed.TotalMilliseconds:F1} ms/次；");
        W($"> 而引擎主路径（顺序推进、暂存优先）不触发它 ⇒ 稳态首个 chunk 的成本 ≈ {swSeq.Elapsed.TotalMilliseconds / (n20 / (double)chunk):F2} ms/块（{chunk} 帧）。");
        W("> 计时量按 docs/11 §5 记当轮实测值（RTF 类量不参与回归锚）。");
        k20b.Dispose();

        bool pass = seqOk && replayOk && allSame && allRef && stagedOk && seq20Ok && rep20Ok;
        W("");
        W($"**阶段二自证判定：{(pass ? "✅ 三项全绿（含暂存优先）" : "❌ 有未通过项")}**");

        if (!string.IsNullOrEmpty(Program.Opt.Out)) {
            string p = Program.Opt.Out;
            if (!Path.IsPathRooted(p)) p = Path.Combine(ctx.Root, p);
            // **K2 §18.4 产物覆盖防护**（K3 必引）：目标已存在且不是本轮登记产物 ⇒ 拒绝覆盖（宁停勿猜）。
            if (File.Exists(p) && Environment.GetEnvironmentVariable("OULIVE_OVERWRITE") != "1") {
                Console.Error.WriteLine($"[拒绝覆盖] {p} 已存在。若确认这是本轮登记产物，设 OULIVE_OVERWRITE=1 再跑" +
                                        "（K2 §18.4 / 偏差表 v17 D66）。");
                return 3;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(p))!);
            File.WriteAllText(p, log.ToString(), new UTF8Encoding(false));
            Console.WriteLine($"  输出            {p}");
        }
        return pass ? 0 : 2;
    }
}
