using System.Security.Cryptography;

namespace OuLive.SynthSpike;

/// <summary>
/// SHA-256 工具与 WAV 写出：默认输出 **32 bit float** 单声道（任务书要求"44.1k float"）。
///
/// **K3 §12 裁K3 · P1(b) 晋升的边界**：原 <c>Dsp.cs</c> 在晋升时被**拆分**——
/// 噪声/RNG/FFT/OLA 部分（<c>Fft</c>/<c>SplitMix64</c>/<c>Hash</c>/<c>OlaSegment</c>）随核进
/// <c>engine/OuLive.Synth</c>；**本 I/O 工具留在仪器侧**（它依赖 SHA-256/文件系统，不属于合成核，
/// 也不被核调用）。内容与迁移前**逐字相同**（行为零变化）。
/// </summary>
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
