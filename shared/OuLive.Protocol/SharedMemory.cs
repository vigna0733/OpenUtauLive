using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OuLive.Protocol;

/// <summary>
/// 共享内存环的 .NET 侧实现。
///
/// 写者唯一性（与 docs/01-ipc-protocol.md §1 一致）：
///   · 音频环：引擎是唯一写者，插件是唯一读者（SPSC）
///   · 事件环：插件是唯一写者，引擎是唯一读者（SPSC）
///
/// 音频环以**绝对采样位置**为索引，因此跳转/循环/停止都不需要额外同步。
/// </summary>
public sealed unsafe class OuLiveSharedMemory : IDisposable {
    readonly MemoryMappedFile _mmf;
    readonly MemoryMappedViewAccessor _view;
    byte* _base;
    bool _disposed;

    public OuLiveHeader* Header => (OuLiveHeader*)_base;

    /// <summary>音频环在共享内存中的字节偏移。由头里的 EventCapacity 推导，因此始终与创建方一致。</summary>
    public long AudioOffsetBytes => ProtocolLayout.AudioOffset(Header->EventCapacity);
    public string Name { get; }

    OuLiveSharedMemory(string name, MemoryMappedFile mmf, MemoryMappedViewAccessor view) {
        Name = name;
        _mmf = mmf;
        _view = view;
        byte* p = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
        _base = p;
    }

    /// <summary>创建（或打开已存在的）共享内存并完成头初始化。</summary>
    public static OuLiveSharedMemory Create(string name, uint sampleRate, uint channels, uint ringFrames,
            uint eventCapacity, uint paramCount) {
        ProtocolLayout.Assert();
        if (channels is 0 or > ProtocolLayout.MaxChannels) throw new ArgumentOutOfRangeException(nameof(channels));
        if (!IsPowerOfTwo(ringFrames)) throw new ArgumentException("ringFrames 必须是 2 的幂", nameof(ringFrames));
        if (!IsPowerOfTwo(eventCapacity)) throw new ArgumentException("eventCapacity 必须是 2 的幂", nameof(eventCapacity));
        if (paramCount > ProtocolLayout.MaxParams) throw new ArgumentOutOfRangeException(nameof(paramCount));

        long total = ProtocolLayout.TotalBytes(eventCapacity, ringFrames, channels);
        var mmf = MemoryMappedFile.CreateOrOpen(name, total);
        var view = mmf.CreateViewAccessor(0, total, MemoryMappedFileAccess.ReadWrite);
        var shm = new OuLiveSharedMemory(name, mmf, view);
        var h = shm.Header;
        h->Magic = ProtocolLayout.Magic;
        h->AbiVersion = (ushort)ProtocolLayout.AbiVersion;
        h->HeaderSize = (ushort)ProtocolLayout.HeaderSize;
        h->SampleRate = sampleRate;
        h->Channels = channels;
        h->RingFrames = ringFrames;
        h->EventCapacity = eventCapacity;
        h->ParamCount = paramCount;
        h->Flags = 0;
        h->AudioWriteHead = 0;
        h->AudioReadHead = 0;
        h->AudioPlayhead = 0;
        h->EngineHeartbeatMs = 0;
        h->EnginePid = 0;
        h->UnderrunCount = 0;
        h->OverrunCount = 0;
        h->RenderAheadFrames = 0;
        h->EventWriteHead = 0;
        h->EventReadHead = 0;
        return shm;
    }

    /// <summary>打开已存在的共享内存（对端已创建）。</summary>
    public static OuLiveSharedMemory Open(string name) {
        ProtocolLayout.Assert();
        var mmf = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite);
        var view = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
        var shm = new OuLiveSharedMemory(name, mmf, view);
        shm.Validate();
        return shm;
    }

    public void Validate() {
        var h = Header;
        if (h->Magic != ProtocolLayout.Magic) throw new InvalidOperationException($"共享内存 magic 不匹配 (0x{h->Magic:X8})，可能不是 OuLive 实例");
        if (h->AbiVersion != ProtocolLayout.AbiVersion) throw new InvalidOperationException($"ABI 版本不匹配：对端 {h->AbiVersion}，本端 {ProtocolLayout.AbiVersion}");
        if (h->HeaderSize != ProtocolLayout.HeaderSize) throw new InvalidOperationException($"头大小不匹配：对端 {h->HeaderSize}");
        if (h->Channels is 0 or > ProtocolLayout.MaxChannels) throw new InvalidOperationException($"通道数非法：{h->Channels}");
        if (!IsPowerOfTwo(h->RingFrames) || !IsPowerOfTwo(h->EventCapacity)) throw new InvalidOperationException("环容量不是 2 的幂");
    }

    // ---------------- 音频环（引擎写 / 插件读） ----------------

    /// <summary>写入 [pos, pos + frames) 的交错样本。<paramref name="src"/> 长度必须为 frames * channels。</summary>
    public void WriteAudio(long pos, ReadOnlySpan<float> src) {
        var h = Header;
        uint ch = h->Channels;
        uint mask = h->RingFrames - 1;
        float* audio = (float*)(_base + AudioOffsetBytes);
        int frames = src.Length / (int)ch;
        for (int f = 0; f < frames; f++) {
            long slot = (pos + f) & mask;
            for (uint c = 0; c < ch; c++) {
                audio[slot * ch + c] = src[f * (int)ch + (int)c];
            }
        }
    }

    /// <summary>提交：使 [.., endPos) 对读者可见（release 语义）。</summary>
    public void CommitAudio(long endPos) => Volatile.Write(ref Header->AudioWriteHead, endPos);

    public long AudioWriteHead => Volatile.Read(ref Header->AudioWriteHead);

    /// <summary>已映射共享内存的采样率（附着方用它校验配置一致）。</summary>
    public uint SampleRate => Header->SampleRate;

    /// <summary>插件侧读取。[pos, pos + frames) 未就绪时返回 0（调用方应输出静音并计欠载）。</summary>
    public int ReadAudio(long pos, Span<float> dst) {
        var h = Header;
        long need = pos + dst.Length / (int)h->Channels;
        if (AudioWriteHead < need) return 0;
        uint ch = h->Channels;
        uint mask = h->RingFrames - 1;
        float* audio = (float*)(_base + AudioOffsetBytes);
        int frames = dst.Length / (int)ch;
        for (int f = 0; f < frames; f++) {
            long slot = (pos + f) & mask;
            for (uint c = 0; c < ch; c++) {
                dst[f * (int)ch + (int)c] = audio[slot * ch + c];
            }
        }
        return frames;
    }

    public long AudioReadHead {
        get => Volatile.Read(ref Header->AudioReadHead);
        set => Volatile.Write(ref Header->AudioReadHead, value);
    }

    public long Playhead {
        get => Volatile.Read(ref Header->AudioPlayhead);
        set => Volatile.Write(ref Header->AudioPlayhead, value);
    }

    public long RenderAheadFrames {
        get => Volatile.Read(ref Header->RenderAheadFrames);
        set => Volatile.Write(ref Header->RenderAheadFrames, value);
    }

    // ---------------- 事件环（插件写 / 引擎读） ----------------

    /// <summary>插件侧推入事件。环满时返回 false（调用方计 overrun，绝不阻塞）。</summary>
    public bool TryPushEvent(in OuLiveEvent ev) {
        var h = Header;
        long w = Volatile.Read(ref h->EventWriteHead);
        long r = Volatile.Read(ref h->EventReadHead);
        if (w - r >= h->EventCapacity - 1) {
            Volatile.Write(ref h->OverrunCount, Volatile.Read(ref h->OverrunCount) + 1);
            return false;
        }
        var ring = (OuLiveEvent*)(_base + ProtocolLayout.EventRingOffset);
        ring[w & (h->EventCapacity - 1)] = ev;
        Volatile.Write(ref h->EventWriteHead, w + 1);
        return true;
    }

    /// <summary>引擎侧取出事件。</summary>
    public bool TryPopEvent(out OuLiveEvent ev) {
        var h = Header;
        long r = Volatile.Read(ref h->EventReadHead);
        long w = Volatile.Read(ref h->EventWriteHead);
        if (r >= w) {
            ev = default;
            return false;
        }
        var ring = (OuLiveEvent*)(_base + ProtocolLayout.EventRingOffset);
        ev = ring[r & (h->EventCapacity - 1)];
        Volatile.Write(ref h->EventReadHead, r + 1);
        return true;
    }

    public int PendingEventCount => (int)(Volatile.Read(ref Header->EventWriteHead) - Volatile.Read(ref Header->EventReadHead));

    // ---------------- 参数快照（双缓冲） ----------------

    /// <summary>插件侧发布参数快照。</summary>
    public void PublishParams(ReadOnlySpan<float> values) {
        var h = Header;
        uint n = Math.Min((uint)values.Length, h->ParamCount);
        var block = (OuLiveParams*)(_base + ProtocolLayout.ParamsOffset(h->EventCapacity));
        // 选择序号较小（更旧）的槽写入，避免撕裂读者正在读的快照
        int slot = Volatile.Read(ref block[0].Seq) <= Volatile.Read(ref block[1].Seq) ? 0 : 1;
        var target = &block[slot];
        for (uint i = 0; i < n; i++) target->Values[i] = values[(int)i];
        target->Count = n;
        Volatile.Write(ref target->Seq, Volatile.Read(ref target->Seq) + 1);
    }

    /// <summary>引擎侧读取最新一致快照。</summary>
    public int ReadParams(Span<float> dst) {
        var h = Header;
        var block = (OuLiveParams*)(_base + ProtocolLayout.ParamsOffset(h->EventCapacity));
        int slot = Volatile.Read(ref block[0].Seq) >= Volatile.Read(ref block[1].Seq) ? 0 : 1;
        var src = &block[slot];
        uint seqBefore = Volatile.Read(ref src->Seq);
        uint n = Math.Min(src->Count, (uint)dst.Length);
        for (uint i = 0; i < n; i++) dst[(int)i] = src->Values[i];
        return Volatile.Read(ref src->Seq) == seqBefore ? (int)n : 0; // seq 变了说明被覆盖，返回 0 表示"重试"
    }

    // ---------------- 心跳与统计 ----------------

    public void Beat(long monotonicMs, int pid) {
        var h = Header;
        Volatile.Write(ref h->EngineHeartbeatMs, monotonicMs);
        Volatile.Write(ref h->EnginePid, pid);
        h->Flags |= (uint)OuLiveFlags.EngineAlive;
    }

    public void ClearAlive() => Header->Flags &= ~(uint)OuLiveFlags.EngineAlive;

    public bool IsEngineAlive(long nowMs, long timeoutMs = 2000) {
        var h = Header;
        if ((h->Flags & (uint)OuLiveFlags.EngineAlive) == 0) return false;
        long beat = Volatile.Read(ref h->EngineHeartbeatMs);
        return beat != 0 && nowMs - beat <= timeoutMs;
    }

    public long UnderrunCount => Volatile.Read(ref Header->UnderrunCount);
    public long OverrunCount => Volatile.Read(ref Header->OverrunCount);
    public void AddUnderrun() => Volatile.Write(ref Header->UnderrunCount, Volatile.Read(ref Header->UnderrunCount) + 1);

    static bool IsPowerOfTwo(uint v) => v != 0 && (v & (v - 1)) == 0;

    public void Dispose() {
        if (_disposed) return;
        _disposed = true;
        if (_base != null) {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _base = null;
        }
        _view.Dispose();
        _mmf.Dispose();
    }
}
