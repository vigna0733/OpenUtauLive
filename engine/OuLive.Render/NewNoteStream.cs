namespace OuLive.Render;

/// <summary>
/// new 态（`OULIVE_SYNTHK=new`）的**流式直通**渲染器（K3 §12 裁K3 · P3）。
///
/// 与 <see cref="StreamingNoteRenderer"/> 的区别**只有一条**：它**不做**相位对齐/交叉淡化。
/// 原因（构造）：晋升核（<c>HarmonicKernel</c>）的分块==整段是**构造性质**
/// （帧贡献只落进绝对位置索引的累加环、噪声按绝对采样位置键控），不需要任何缝补；
/// 而交叉淡化会改变字节 ⇒ 破坏 R2 的逐位桥。
///
/// 记账与 classic **同形**（<see cref="INoteStream"/>）：<see cref="RenderNext"/> 每次推进
/// <c>count</c> 帧、写出 <c>count*hop</c> 个样本（相对音符起点），<see cref="Flush"/> 无尾巴
/// ⇒ <see cref="EmittedUpToSample"/> 的语义与 classic 一致（差别只在 classic 因交叉淡化
/// 天然落后 CrossfadeFrames 帧，本项目新增 1 帧前瞻由引擎统一承受，与 classic 同量级）。
/// </summary>
public sealed class NewNoteStream : INoteStream {
    readonly NoteRenderer _note;
    readonly int _hop;
    float[] _buf = [];
    int _nextFrame;

    public NewNoteStream(NoteRenderer note) {
        _note = note;
        _hop = note.Config.HopSize;
    }

    public NoteRenderer Note => _note;
    public int RenderedFrames => _nextFrame;
    public long EmittedUpToSample { get; private set; }
    public bool IsRendered => _nextFrame >= _note.Frames;
    public bool HasPending => false;

    public bool RenderNext(int chunkFrames, Action<long, ReadOnlySpan<float>> sink, RenderScratch? scratch = null) {
        if (_nextFrame >= _note.Frames) return false;
        if (chunkFrames <= 0) throw new ArgumentOutOfRangeException(nameof(chunkFrames));

        int count = Math.Min(chunkFrames, _note.Frames - _nextFrame);
        int len = count * _hop;
        if (_buf.Length < len) _buf = new float[len];
        _note.RenderChunkInto(_nextFrame, count, _buf.AsSpan(0, len));
        long pos = (long)_nextFrame * _hop;
        _nextFrame += count;
        EmittedUpToSample = pos + len;
        sink(pos, _buf.AsSpan(0, len));
        return true;
    }

    public void Flush(Action<long, ReadOnlySpan<float>> sink) { /* 直通：没有留尾巴 ⇒ 无操作 */ }

    public void Dispose() => _note.DisposeSynthKernel();
}
