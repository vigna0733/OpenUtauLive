using System.Reflection;
using System.Runtime.InteropServices;

namespace OuLive.Render;

[StructLayout(LayoutKind.Sequential)]
public struct AnalysisConfig {
    public int Fs;
    public int HopSize;
    public int FftSize;
    public float F0Floor;
    public double FrameMs;
}

/// <summary>
/// worldline.dll 的直接绑定。
///
/// 只使用**特征级**入口：分析（<see cref="WorldAnalysisF0In"/>）与合成（<see cref="WorldSynthesis"/>）。
/// 这与 OpenUTAU 的做法一致（OpenUtau.Core/Render/Worldline.cs），但去掉了它的 phrse 级封装，
/// 因为实时路径需要自己控制"何时分析、何时合成、合成哪一段"。
///
/// bool 一律用 byte 传递：C++ 的 bool 是 1 字节，而 C# 的 bool 默认按 4 字节 BOOL 封送。
/// </summary>
public static unsafe class Worldline {
    const string Dll = "worldline";

    static Worldline() {
        NativeLibrary.SetDllImportResolver(typeof(Worldline).Assembly, Resolve);
    }

    static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath) {
        if (libraryName != Dll) return IntPtr.Zero;
        string fileName = OperatingSystem.IsWindows() ? "worldline.dll"
            : OperatingSystem.IsMacOS() ? "libworldline.dylib"
            : "libworldline.so";
        foreach (var dir in CandidateDirectories()) {
            if (string.IsNullOrEmpty(dir)) continue;
            string candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle)) {
                return handle;
            }
        }
        return IntPtr.Zero; // 交给默认搜索（PATH / 应用目录）
    }

    static IEnumerable<string> CandidateDirectories() {
        yield return AppContext.BaseDirectory;
        string? env = Environment.GetEnvironmentVariable("OULIVE_WORLDLINE_DIR");
        if (!string.IsNullOrEmpty(env)) yield return env;
        env = Environment.GetEnvironmentVariable("OULIVE_OPENUTAU_DIR");
        if (!string.IsNullOrEmpty(env)) yield return env;
        if (OperatingSystem.IsWindows()) yield return @"D:\OpenUtau-win-x64";
        yield return "/usr/lib/openutau";
        yield return "/Applications/OpenUtau.app/Contents/MacOS";
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int F0FrameCount(int length, int fs, double framePeriod, int method);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int F0(float[] samples, int length, int fs, double framePeriod, int method, double[] f0);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void InitAnalysisConfig(ref AnalysisConfig config, int fs, int hopSize, int fftSize);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void WorldAnalysisF0In(ref AnalysisConfig config, float[] samples, int numSamples,
        double[] f0In, int numFrames, double[] spEnvOut, double[] apOut);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int WorldSynthesisSampleCount(int f0Length, double framePeriod, int fs);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int WorldSynthesis(double[] f0, int f0Length,
        double[] mgcOrSp, byte isMgc, int mgcSize,
        double[] bapOrAp, byte isBap, int fftSize, double framePeriod, int fs, double[] y,
        double[] gender, double[] tension, double[] breathiness, double[] voicing);

    /// <summary>
    /// 与 <see cref="WorldSynthesis"/> 同签名的**另一个合成入口**（worldline 导出表里的
    /// `WorldSynthesisContinuousNoise`，dumpbin 确认存在；`OpenUtau.Core.dll` 里也引用了它）。
    ///
    /// ⚠ **签名不是这个**：按 `WorldSynthesis` 的签名调用会直接 **0xC0000005 访问违例**
    /// （已实测，崩溃只在离线渲染进程里，未影响 DAW）。
    /// 想用它必须先拿到**正确签名**——最可靠的做法是从 `OpenUtau.Core.dll` 的 `Worldline` 类型
    /// 反射出它的 P/Invoke 声明（引擎已经加载了这个程序集，加一段诊断即可）。
    /// **在拿到正确签名并离线验证之前，不要调用它。**
    /// </summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "WorldSynthesisContinuousNoise")]
    private static extern int WorldSynthesisContinuousNoiseUnverified(double[] f0, int f0Length,
        double[] mgcOrSp, byte isMgc, int mgcSize,
        double[] bapOrAp, byte isBap, int fftSize, double framePeriod, int fs, double[] y,
        double[] gender, double[] tension, double[] breathiness, double[] voicing);

    /// <summary>
    /// **Hn 分析**（V61）：与 <see cref="WorldAnalysisF0In"/> 同形，但**多产出一个谐波谱**
    /// `spHarmonicOut`（长度与 `spEnvOut` 相同）。签名取自反射 `OpenUtau.Core.Render.Worldline`
    /// 的 `HnAnalysisF0In`（原生 → worldline!HnAnalysisF0In）。
    ///
    /// `harmonic` 是一个**输入**数组（OpenUTAU 用它做"带谐波成分的分析"，例如变形/再分析）；
    /// 我们不做那种用法，传与样本等长的**全零**数组。
    /// </summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void HnAnalysisF0In(ref AnalysisConfig config, float[] samples, float[] harmonic,
        int numSamples, double[] f0In, int numFrames, double[] spEnvOut, double[] spHarmonicOut, double[] apOut);

    /// <summary>
    /// **连续噪声合成**（V61）：签名取自反射 `OpenUtau.Core.Render.Worldline` 的
    /// `WorldSynthesisContinuousNoise`（原生 → worldline!WorldSynthesisContinuousNoise）。
    /// 与 <see cref="WorldSynthesis"/> 的差异：多 `harmonicSp` / `stretch` / `seed`，
    /// 且**用 `hopSize` 而不是 `framePeriod`**、没有 `isMgc/isBap` 开关（固定按 sp/ap 解释）。
    ///
    /// ⚠ 这份声明是从反射得到的**权威签名**（此前按 `WorldSynthesis` 的签名调用会 0xC0000005）。
    /// </summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int WorldSynthesisContinuousNoise(double[] f0, int f0Length,
        double[] sp, double[] harmonicSp, double[] ap, double[] stretch,
        int fftSize, int hopSize, int fs, ulong seed, double[] y,
        double[] gender, double[] tension, double[] breathiness, double[] voicing);

    /// <summary>分析一个音素区域，返回逐帧 f0 / 频谱包络 / 非周期性。这是唯一昂贵的步骤，结果必须缓存。</summary>
    public static void Analyze(RenderConfig cfg, float[] samples, out double[] f0, out double[] sp, out double[] ap,
            int f0Method = 2 /* pyin；实测比 dio 更快且更准 */) {
        var native = new AnalysisConfig();
        InitAnalysisConfig(ref native, cfg.SampleRate, cfg.HopSize, cfg.FftSize);
        int frames = F0FrameCount(samples.Length, cfg.SampleRate, cfg.FrameMs, -1);
        if (frames <= 0) throw new InvalidOperationException("源音频太短，无法分析");
        f0 = new double[frames];
        F0(samples, samples.Length, cfg.SampleRate, cfg.FrameMs, f0Method, f0);
        sp = new double[(long)frames * cfg.SpSize];
        ap = new double[(long)frames * cfg.SpSize];
        WorldAnalysisF0In(ref native, samples, samples.Length, f0, frames, sp, ap);
    }

    /// <summary>V61：Hn 分析——与 <see cref="Analyze"/> 相同，但**额外**得到谐波谱。</summary>
    public static void AnalyzeHn(RenderConfig cfg, float[] samples, out double[] f0, out double[] sp,
            out double[] spHarmonic, out double[] ap, int f0Method = 2) {
        var native = new AnalysisConfig();
        InitAnalysisConfig(ref native, cfg.SampleRate, cfg.HopSize, cfg.FftSize);
        int frames = F0FrameCount(samples.Length, cfg.SampleRate, cfg.FrameMs, -1);
        if (frames <= 0) throw new InvalidOperationException("源音频太短，无法分析");
        f0 = new double[frames];
        F0(samples, samples.Length, cfg.SampleRate, cfg.FrameMs, f0Method, f0);
        sp = new double[(long)frames * cfg.SpSize];
        spHarmonic = new double[(long)frames * cfg.SpSize];
        ap = new double[(long)frames * cfg.SpSize];
        float[] harmonic = new float[samples.Length];   // 全零：我们不做"带谐波输入的分析"
        HnAnalysisF0In(ref native, samples, harmonic, samples.Length, f0, frames, sp, spHarmonic, ap);
    }

    /// <summary>
    /// 合成给定帧范围的音频。调用方负责 padding（见 <see cref="ChunkedSynthesizer"/>）。
    ///
    /// V61：若样本带**谐波谱**（`harmonicSp != null`）则走 `WorldSynthesisContinuousNoise`
    /// （谐波/噪声分离 + 连续噪声），否则走经典 `WorldSynthesis`。
    /// `stretch` 逐帧传入，中性值 1.0；`seed` 固定 ⇒ 同一输入必然得到同一输出（可复现 ✓）。
    /// </summary>
    public static int Synthesize(RenderConfig cfg, double[] f0, int frames, double[] sp, double[] ap, double[] y,
            double[] gender, double[] tension, double[] breathiness, double[] voicing,
            double[]? harmonicSp = null, double[]? stretch = null) {
        if (harmonicSp != null) {
            // stretch 缺省 = 逐帧 1.0（中性）。用调用方给的数组，避免热路径分配。
            double[] stretchValues = stretch ?? _neutralStretch;
            if (stretchValues.Length < frames) {
                stretchValues = new double[frames];
                Array.Fill(stretchValues, 1.0);
            }
            return WorldSynthesisContinuousNoise(f0, frames, sp, harmonicSp, ap, stretchValues,
                cfg.FftSize, cfg.HopSize, cfg.SampleRate, kSynthesisSeed, y,
                gender, tension, breathiness, voicing);
        }
        return WorldSynthesis(f0, frames, sp, 0, cfg.SpSize, ap, 0, cfg.FftSize, cfg.FrameMs, cfg.SampleRate, y,
            gender, tension, breathiness, voicing);
    }

    /// <summary>固定种子：保证"同样的输入得到同样的音频"（可复现，便于对比与回归）。</summary>
    const ulong kSynthesisSeed = 20261013;

    static readonly double[] _neutralStretch = CreateNeutralStretch();

    static double[] CreateNeutralStretch() {
        var a = new double[65536];
        Array.Fill(a, 1.0);
        return a;
    }
}
