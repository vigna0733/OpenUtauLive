namespace OuLive.Render;

/// <summary>
/// classic 态适配器（K3 §12 裁K3 · P3）：把 <see cref="StreamingNoteRenderer"/> 接到
/// <see cref="INoteStream"/> 上。**纯转发**（不重排任何语句、不改任何数值）——
/// classic 的合成与记账逐位不变（由 R1 一票否决门证明）。
///
/// 为什么需要适配器而不是直接让 <see cref="StreamingNoteRenderer"/> 实现接口：
/// 任务是「`StreamingNoteRenderer` classic 文件**零 diff**」⇒ 不动它的类声明，
/// 适配器放在新文件里。
/// </summary>
public sealed class ClassicNoteStream : INoteStream {
    readonly StreamingNoteRenderer _inner;

    public ClassicNoteStream(NoteRenderer note, int crossfadeFrames = 1) => _inner = new StreamingNoteRenderer(note, crossfadeFrames);

    public NoteRenderer Note => _inner.Note;
    public int RenderedFrames => _inner.RenderedFrames;
    public long EmittedUpToSample => _inner.EmittedUpToSample;
    public bool IsRendered => _inner.IsRendered;
    public bool HasPending => _inner.HasPending;
    public bool RenderNext(int chunkFrames, Action<long, ReadOnlySpan<float>> sink, RenderScratch? scratch = null)
        => _inner.RenderNext(chunkFrames, sink, scratch);
    public void Flush(Action<long, ReadOnlySpan<float>> sink) => _inner.Flush(sink);
    public void Dispose() => _inner.Dispose();
}
