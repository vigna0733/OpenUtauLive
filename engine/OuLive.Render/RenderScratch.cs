namespace OuLive.Render;

/// <summary>
/// 渲染用的暂存区（每个渲染线程一套，按需要增长一次）。
///
/// 为什么不用 ArrayPool：<see cref="NoteRenderer"/> 每次渲染都要 sp/ap 各
/// <c>n * (fft/2+1)</c> 个 double（10 ms 帧、fft 2048 时约 49 KB/块），
/// ArrayPool.Shared 在大块上的租借/归还既可能触发分配，也有桶锁争用——
/// 实测在 64 采样块（1.33 ms/块）下会造成偶发的一两块欠载。渲染线程独享一套缓冲后，
/// 热路径上完全没有分配与锁。
/// </summary>
public sealed class RenderScratch {
    public double[] F0 = [];
    public double[] Sp = [];
    /// <summary>V61：Hn（谐波/噪声分离）通路用的谐波谱；只有 Hn 分析过的样本才需要。</summary>
    public double[] SpHarmonic = [];
    /// <summary>V61：Hn 通路的 `stretch`（逐帧）；中性值 1.0。</summary>
    public double[] Stretch = [];
    public double[] Ap = [];
    public double[] Gender = [];
    public double[] Tension = [];
    public double[] Breathiness = [];
    public double[] Voicing = [];
    public double[] Y = [];

    public int Capacity { get; private set; }
    public int SpSize { get; private set; }

    /// <summary>确保能容纳 <paramref name="frames"/> 帧、每个频谱 <paramref name="spSize"/> 个 bin。只在不够时分配。</summary>
    public void EnsureCapacity(int frames, int spSize, int synthesisSamples) {
        if (Capacity >= frames && SpSize >= spSize) return;
        int capacity = Math.Max(frames, Math.Max(16, Capacity * 2));
        F0 = new double[capacity];
        Sp = new double[(long)capacity * spSize];
        SpHarmonic = new double[(long)capacity * spSize];
        Stretch = new double[capacity];
        Ap = new double[(long)capacity * spSize];
        Gender = new double[capacity];
        Tension = new double[capacity];
        Breathiness = new double[capacity];
        Voicing = new double[capacity];
        Y = new double[Math.Max(synthesisSamples, capacity * 2048)];
        Capacity = capacity;
        SpSize = spSize;
    }
}
