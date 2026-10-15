using System.Security.Cryptography;

namespace OuLive.SynthSpike;

/// <summary>定长 radix-2 复数 FFT（净室实现；只服务本尖峰的 2048 点需求，无外部依赖）。</summary>
internal sealed class Fft {
    public readonly int N;
    readonly int[] _rev;
    readonly double[] _cos, _sin;

    public Fft(int n) {
        if (n < 2 || (n & (n - 1)) != 0) throw new ArgumentException("N 必须是 2 的幂且 ≥2");
        N = n;
        int bits = 0;
        while ((1 << bits) < n) bits++;
        _rev = new int[n];
        for (int i = 0; i < n; i++) {
            int r = 0;
            for (int b = 0; b < bits; b++) if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
            _rev[i] = r;
        }
        _cos = new double[n / 2];
        _sin = new double[n / 2];
        for (int i = 0; i < n / 2; i++) {
            _cos[i] = Math.Cos(2 * Math.PI * i / n);
            _sin[i] = Math.Sin(2 * Math.PI * i / n);
        }
    }

    /// <summary>正向 DFT（e^{-i2πkn/N}），原地。</summary>
    public void Forward(double[] re, double[] im) {
        int n = N;
        for (int i = 0; i < n; i++) {
            int j = _rev[i];
            if (j > i) {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= n; len <<= 1) {
            int half = len >> 1, step = n / len;
            for (int i = 0; i < n; i += len) {
                for (int j = 0; j < half; j++) {
                    int t = j * step;
                    double wr = _cos[t], wi = _sin[t];
                    int a = i + j, b = a + half;
                    double br = re[b], bi = im[b];
                    double xr = br * wr + bi * wi;    // e^{-iθ}
                    double xi = bi * wr - br * wi;
                    re[b] = re[a] - xr;
                    im[b] = im[a] - xi;
                    re[a] += xr;
                    im[a] += xi;
                }
            }
        }
    }

    /// <summary>逆向 DFT（e^{+i2πkn/N}，含 1/N 归一化），原地。</summary>
    public void Inverse(double[] re, double[] im) {
        for (int i = 0; i < N; i++) im[i] = -im[i];
        Forward(re, im);
        double s = 1.0 / N;
        for (int i = 0; i < N; i++) {
            re[i] *= s;
            im[i] = -im[i] * s;
        }
    }
}

/// <summary>
/// SplitMix64：确定性伪随机流。**按全局帧序号键控**（<see cref="Hash.Mix"/>），
/// 于是"哪一帧"决定"哪串噪声" —— 与块边界、调用次数完全无关（任务书 §3.2/§3.3）。
/// </summary>
internal struct SplitMix64 {
    ulong _s;
    public SplitMix64(ulong seed) => _s = seed;
    public ulong NextUInt64() {
        _s += 0x9E3779B97F4A7C15UL;
        ulong z = _s;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
    /// <summary>[0,1)。</summary>
    public double NextDouble() => (NextUInt64() >> 11) * (1.0 / 9007199254740992.0);
}

internal static class Hash {
    /// <summary>(种子, 序号) → 新的 64 bit 种子。同一个 (种子, 帧序号) 永远得到同一串随机数。</summary>
    public static ulong Mix(ulong seed, long index) {
        ulong z = seed ^ ((ulong)index * 0x9E3779B97F4A7C15UL);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>(种子, 位置) → [0,1)。用于抖动这类"必须是位置的纯函数"的量。</summary>
    public static double Unit(ulong seed, long position) => (Mix(seed, position) >> 11) * (1.0 / 9007199254740992.0);
}

/// <summary>
/// Hann 窗 OLA 的"激励 → 滤波"段（两核共用）。三个构造性质都由它保证：
///   1. **激励流按绝对位置键控**：同一段激励在**重叠窗里是同一批样本**（脉冲串由全局相位游标给出，
///      白噪声由 (帧序号, 帧内偏移) 的函数给出）⇒ Σ(Hann)=1 精确重建整条激励流
///      （脉冲与噪声都精确，不存在"Hann 在 hop=N/2 时功率 Σw² 起伏 3 dB"的问题）；
///   2. 每帧用**该帧的 h** 卷积（2048 点：窗长 2*hop + 1024 tap - 1 = 1905 ≤ 2048，无混叠）；
///   3. 相邻帧的滤波器在重叠窗里被窗权重**平滑插值** ⇒ 避免"逐帧硬切滤波器 + 不加窗"
///      带来的帧率调制（设计理由，不是本尖峰的实测结论：本项目没有保留"硬切"对照臂，
///      故不给具体 dB —— 见报告偏差表 R9 关于 D3 措辞的说明）。
/// 热路径零分配：窗、FFT 缓冲全部在构造时分配。
/// </summary>
internal sealed class OlaSegment {
    public readonly int Hop, W, Taps, FftSize;
    /// <summary>本帧的激励窗（长度 W = 2*hop，核负责填样本；<see cref="AddTo"/> 不会改它）。</summary>
    public readonly double[] Exc;
    readonly double[] _hann;
    readonly double[] _re, _im, _outRe, _outIm;
    readonly Fft _fft;

    public OlaSegment(int hop, int taps, int fftSize) {
        Hop = hop;
        W = 2 * hop;
        Taps = taps;
        FftSize = fftSize;
        if (W + taps - 1 > fftSize) throw new ArgumentException($"FFT 太小：窗 {W} + tap {taps} - 1 > {fftSize}");
        Exc = new double[W];
        _hann = new double[W];
        for (int n = 0; n < W; n++) _hann[n] = 0.5 * (1 - Math.Cos(2 * Math.PI * n / W));
        _re = new double[fftSize];
        _im = new double[fftSize];
        _outRe = new double[fftSize];
        _outIm = new double[fftSize];
        _fft = new Fft(fftSize);
    }

    /// <summary>清空激励窗（Reset 用）。</summary>
    public void Reset() => Array.Clear(Exc);

    /// <summary>把位置键控的白噪声（系数 <paramref name="scale"/>）加进激励窗的 [offset, offset+count)。</summary>
    public void AddNoise(double scale, int offset, int count, ulong seed, int frameNumber) {
        if (scale == 0) return;
        var rng = new SplitMix64(Hash.Mix(seed, frameNumber));
        for (int i = 0; i < count; i++) Exc[offset + i] += (rng.NextDouble() * 2 - 1) * scale;
    }

    /// <summary>
    /// **K1c 契约**：按**绝对采样位置**逐样本键控的确定性白噪声 ——
    /// <c>noise(s) = G(σ_frame(t) · hash(seedGroup, s))</c>，<c>s</c> = 绝对采样位置、
    /// <c>hash</c> = 逐样本独立取值的确定性 PRNG（<see cref="Hash.Unit(ulong,long)"/>，SplitMix64 风格）。
    ///
    /// 与旧 <see cref="AddNoise"/>（"每帧换 seed 批量造 1 个 hop 的样本"）的区别：
    ///   · 旧实现**看起来**是逐帧批量：每次进入一帧都 <c>new SplitMix64(Hash.Mix(seed, frameNumber))</c>
    ///     再造 count 个样本 —— 靠"窗后半用下一帧的流、偏移相同"两条**隐式**约定才让重叠窗看到同一批样本；
    ///   · 本实现把它变成**显式的绝对位置纯函数**：同一位置 s 在任何帧、任何分块、任何 Reset 之后取值恒等
    ///     （<c>Hash.Unit</c> 只吃 (seed, s)），帧界处不再有"新 seed 随机跳变"这一**形**；
    ///   · 逐样本独立（白噪声的构造性定义），s 与 s+1 无关 —— 是"白"而不是"缝"。
    /// 系数 <paramref name="scale"/> 仍由核逐帧按 <c>σ²=ap/(1−ap)·周期功率·N/Σ|H|²</c> 物理标定（契约不变），
    /// 相邻帧在 Hann 重叠窗里对 σ 做插值（σ 的帧界过渡，任务书 §3 允许）。
    /// </summary>
    /// <param name="positionAtOffset">激励窗 <paramref name="offset"/> 处对应的**绝对采样位置**。</param>
    public void AddNoisePositionKeyed(double scale, int offset, int count, ulong seed, long positionAtOffset) {
        if (scale == 0) return;
        for (int i = 0; i < count; i++) {
            long s = positionAtOffset + i;
            Exc[offset + i] += (Hash.Unit(seed, s) * 2 - 1) * scale;
        }
    }

    /// <summary>单样本脉冲（脉冲串用；<paramref name="amp"/> = 该脉冲的物理幅度）。</summary>
    public void AddPulse(int offset, double amp = 1.0) {
        if (offset >= 0 && offset < W) Exc[offset] += amp;
    }

    /// <summary>窗化 → 与 h 卷积 → OLA 累加到 <paramref name="kernel"/> 的绝对位置 <paramref name="pos"/>。</summary>
    public void AddTo(SynthKernel kernel, long pos) {
        Array.Clear(_re);
        Array.Clear(_im);
        for (int n = 0; n < W; n++) _re[n] = Exc[n] * _hann[n];
        _fft.Forward(_re, _im);
        Array.Clear(_outRe);
        Array.Clear(_outIm);
        int len = W + Taps - 1;
        for (int b = 0; b < FftSize; b++) {
            double xr = _re[b], xi = _im[b];
            double hr = kernel.FilterRe[b], hi = kernel.FilterIm[b];
            _outRe[b] = xr * hr - xi * hi;
            _outIm[b] = xr * hi + xi * hr;
        }
        _fft.Inverse(_outRe, _outIm);
        for (int n = 0; n < len; n++) kernel.AccAddPublic(pos + n, _outRe[n]);
    }
}

/// <summary>SHA-256 工具与 WAV 写出：默认输出 **32 bit float** 单声道（任务书要求"44.1k float"）。</summary>
internal static class AudioIo {
    /// <summary>SHA-256（对 float 样本的原始字节；与 wav 封装无关，便于判"逐位相等"）。</summary>
    public static string Sha256(ReadOnlySpan<float> samples) =>
        Convert.ToHexString(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples))).ToLowerInvariant();

    /// <summary>写 32 bit float 单声道 WAV（任务书要求"输出 44.1k float"）。</summary>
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
