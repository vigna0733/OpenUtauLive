namespace OuLive.SynthSpike;

/// <summary>
/// 合成核接口 —— 与任务书 §3.2 逐字一致（K3 原样迁移）。
/// </summary>
public interface ISynthKernel : IDisposable {
    /// <summary>"pulse" | "harmonic"</summary>
    string Name { get; }
    /// <summary>清回初始状态（流式重渲用；Reset 后再渲同一输入必须逐位一致）。</summary>
    void Reset();
    /// <summary>送特征帧（10 ms 网格，可一次多帧）。</summary>
    void Push(PFrame[] frames);
    /// <summary>渲染 <c>dst.Length</c> 样本；返回实际写出样本数。</summary>
    int Render(Span<float> dst);
}

/// <summary>
/// 一帧特征 —— 与任务书 §3.2 逐字段一致（字段顺序/类型/含义都不许改）。
/// </summary>
public sealed class PFrame {
    /// <summary>基频（Hz）；0 = 清音。</summary>
    public double F0;
    /// <summary>1025 bins 功率谱（FFT 2048，hop=10 ms；能量量纲，幅度 = √sp）。</summary>
    public ReadOnlyMemory<float> Sp;
    /// <summary>非周期比例 0..1。</summary>
    public double Ap;
    /// <summary>全局帧序号 = RNG 键。</summary>
    public int FrameIndex;
}
