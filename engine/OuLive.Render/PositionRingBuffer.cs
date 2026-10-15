namespace OuLive.Render;

/// <summary>
/// 按**绝对采样位置**索引的环形缓冲（单声道）。
///
/// 用途（M0-12）：引擎把"已渲染但还没提交给插件"的音频按 voice 暂存起来。
/// 这样做的直接收益是：**渲染前沿可以遥遥领先，而提交前沿紧贴播放头**——
/// 于是按键时新音符只要落在"未提交区"里就能原样插入，不必被夹到渲染前沿去等，
/// 首音延迟从"前瞻 + 半个块长"降到"提交前瞻 + 首块渲染时间"。
///
/// 每个位置只被同一 voice 写入一次（<see cref="StreamingNoteRenderer"/> 写出的区段是连续不重叠的），
/// 所以写入用赋值而不是累加；跨 voice 的混合发生在提交阶段。
/// </summary>
public sealed class PositionRingBuffer {
    readonly float[] _buffer;
    readonly int _mask;

    /// <summary><paramref name="capacityFrames"/> 必须是 2 的幂。</summary>
    public PositionRingBuffer(int capacityFrames) {
        if (capacityFrames <= 0 || (capacityFrames & (capacityFrames - 1)) != 0) {
            throw new ArgumentException("容量必须是 2 的幂", nameof(capacityFrames));
        }
        _buffer = new float[capacityFrames];
        _mask = capacityFrames - 1;
    }

    public int Capacity => _buffer.Length;

    /// <summary>区间 [from, to) 清零（循环缓冲绕回时会分成两段）。</summary>
    public void Clear(long from, long to) {
        if (to <= from) return;
        long count = to - from;
        if (count >= _buffer.Length) {
            Array.Clear(_buffer);
            return;
        }
        int start = (int)(from & _mask);
        int first = Math.Min((int)count, _buffer.Length - start);
        Array.Clear(_buffer, start, first);
        if (count > first) {
            Array.Clear(_buffer, 0, (int)(count - first));
        }
    }

    /// <summary>从 <paramref name="pos"/> 起写入（覆盖）。</summary>
    public void Set(long pos, ReadOnlySpan<float> src) {
        int start = (int)(pos & _mask);
        int first = Math.Min(src.Length, _buffer.Length - start);
        src[..first].CopyTo(_buffer.AsSpan(start));
        if (src.Length > first) {
            src[first..].CopyTo(_buffer);
        }
    }

    /// <summary>读出 [pos, pos + count) 到 <paramref name="dst"/>（dst 长度至少 count）。</summary>
    public void Read(long pos, int count, Span<float> dst) {
        int start = (int)(pos & _mask);
        int first = Math.Min(count, _buffer.Length - start);
        _buffer.AsSpan(start, first).CopyTo(dst);
        if (count > first) {
            _buffer.AsSpan(0, count - first).CopyTo(dst[first..]);
        }
    }

    /// <summary>容量是否够覆盖 [from, to)（超过容量说明渲染跑得比提交快太多，需要先停下来提交）。</summary>
    public bool CanHold(long from, long to) => to - from <= _buffer.Length;
}
