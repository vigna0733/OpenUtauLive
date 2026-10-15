namespace OuLive.Render;

/// <summary>
/// **流式音符渲染器**的记账接口（K3 §12 裁K3 · P3）。
///
/// 存在的理由：new 态（`OULIVE_SYNTHK=new`）必须**旁路** <see cref="StreamingNoteRenderer"/> 的
/// 「相位对齐 + 交叉淡化」——那套东西只为 WORLD 的"每次调用重置激励相位"而存在
/// （见其类注释）；晋升核自带跨块连续（分块==整段是**构造性质**），再淡化就会让
/// 「new 态引擎输出 == SynthSpike 同配置输出」的逐位桥（R2）不可能成立。
///
/// 因此 new 态走新的**流式直通类** <see cref="NewNoteStream"/>；classic 态继续用
/// <see cref="StreamingNoteRenderer"/>（**该类文件零 diff**，保留为 WORLD 专用），
/// 由 <see cref="ClassicNoteStream"/> 适配到本接口。两者在引擎眼里"同形"：
/// <see cref="RenderNext"/> / <see cref="Flush"/> / <see cref="EmittedUpToSample"/> / sink 记账一致。
/// </summary>
public interface INoteStream : IDisposable {
    /// <summary>底层单音符渲染器（引擎用它的 <see cref="NoteRenderer.Frames"/> 定音符长度）。</summary>
    NoteRenderer Note { get; }

    /// <summary>已渲染到的音符帧位置。</summary>
    int RenderedFrames { get; }

    /// <summary>已写出到的位置（相对音符起点的样本数）。</summary>
    long EmittedUpToSample { get; }

    /// <summary>音符是否已渲染完。</summary>
    bool IsRendered { get; }

    /// <summary>是否还留着未写出的样本（等下一块或 <see cref="Flush"/>）。</summary>
    bool HasPending { get; }

    /// <summary>渲染下一个块（本块总帧数含重叠部分）；写出的样本经 <paramref name="sink"/>(相对位置, 样本) 交出。</summary>
    bool RenderNext(int chunkFrames, Action<long, ReadOnlySpan<float>> sink, RenderScratch? scratch = null);

    /// <summary>音符结束时写出最后留着的尾巴。</summary>
    void Flush(Action<long, ReadOnlySpan<float>> sink);
}
