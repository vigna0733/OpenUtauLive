namespace OuLive.Render;

/// <summary>
/// 分析/合成的帧栅格配置。与 OpenUTAU 的 WorldlineRenderer 保持同样的取舍：
/// 10 ms 帧（44.1 kHz 用 hop 441；48 kHz 用 hop 480），fft 2048。
/// </summary>
public sealed record RenderConfig(int SampleRate, int HopSize, int FftSize) {
    /// <summary>帧长（毫秒）。WORLD 的参数与 f0 都在这个栅格上逐帧生效。</summary>
    public double FrameMs => HopSize * 1000.0 / SampleRate;

    /// <summary>频谱包络/非周期性的 bin 数。</summary>
    public int SpSize => FftSize / 2 + 1;

    /// <summary>缓存键的一部分：分析结果与采样率/帧长/FFT 强绑定。</summary>
    public string Key => $"{SampleRate}/{HopSize}/{FftSize}";

    public static RenderConfig ForSampleRate(int sampleRate) => sampleRate switch {
        44100 => new RenderConfig(44100, 441, 2048),
        48000 => new RenderConfig(48000, 480, 2048),
        96000 => new RenderConfig(96000, 960, 4096),
        _ => new RenderConfig(sampleRate, Math.Max(1, (int)Math.Round(sampleRate / 100.0)), 2048),
    };

    /// <summary>
    /// 帧数 → WORLD 合成写入的样本数。**必须**与 worldline.cpp 的
    /// <c>WorldSynthesisSampleCount</c> 一致：<c>1 + (frames - 1) * hop</c>。
    /// 注意它比 frames*hop 少 hop-1 个样本 —— 所以窗口末尾要多带 1 帧（见 NoteRenderer）。
    /// </summary>
    public int SamplesForFrames(int frames) =>
        (frames <= 0) ? 0 : (frames - 1) * HopSize + 1;

    public override string ToString() => $"{SampleRate} Hz / hop {HopSize} ({FrameMs:F2} ms) / fft {FftSize}";
}

public static class MusicMath {
    /// <summary>MIDI 音高（可带小数）→ 频率。与 OpenUTAU 的 ToneToFreq 语义一致。</summary>
    public static double ToneToFreq(double tone) => 440.0 * Math.Pow(2.0, (tone - 69.0) / 12.0);
}
