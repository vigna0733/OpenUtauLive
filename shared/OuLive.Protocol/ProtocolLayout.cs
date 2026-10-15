using System.Runtime.InteropServices;

namespace OuLive.Protocol;

/// <summary>共享内存头。字段顺序/大小必须与 shared/include/ou_live_protocol.h 完全一致。</summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct OuLiveHeader {
    public uint Magic;
    public ushort AbiVersion;
    public ushort HeaderSize;
    public uint SampleRate;
    public uint Channels;
    public uint RingFrames;
    public uint EventCapacity;
    public uint ParamCount;
    public uint Flags;
    public long AudioWriteHead;
    public long AudioReadHead;
    public long AudioPlayhead;
    public long EngineHeartbeatMs;
    public long EnginePid;
    public long UnderrunCount;
    public long OverrunCount;
    public long RenderAheadFrames;
    public long EventWriteHead;
    public long EventReadHead;
    private long _reserved0;
    private long _reserved1;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct OuLiveEvent {
    public int Type;
    public int A;
    public int B;
    public float Value;
    public long SampleTime;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public unsafe struct OuLiveParams {
    public uint Seq;
    public uint Count;
    public fixed float Values[ProtocolLayout.MaxParams];
}

public enum OuLiveEventType {
    None = 0,
    NoteOn = 1,
    NoteOff = 2,
    Cc = 3,
    Param = 4,
    PitchBend = 5,
    TransportStart = 6,
    TransportStop = 7,
    Locate = 8,
    Tempo = 9,
    Panic = 10,
}

[Flags]
public enum OuLiveFlags : uint {
    None = 0,
    EngineAlive = 0x1,
    OfflineRender = 0x2,
    SilentDegraded = 0x4,
}

/// <summary>
/// 协议布局常量与自检。任何与 C 头不一致的地方都在 <see cref="Assert"/> 里失败。
/// </summary>
public static class ProtocolLayout {
    public const uint AbiVersion = 1u;
    public const uint Magic = 0x314C554Fu; // "OUL1"
    public const int HeaderSize = 128;
    public const int EventSize = 24;
    public const int MaxParams = 64;
    public const int MaxChannels = 2;
    public const int EventRingOffset = HeaderSize;
    public const int ParamsSlotSize = 8 + MaxParams * 4; // 264
    public const int ParamsBlockSize = 2 * ParamsSlotSize; // 528

    public static long EventRingBytes(uint eventCapacity) => (long)eventCapacity * EventSize;
    public static long ParamsOffset(uint eventCapacity) => EventRingOffset + EventRingBytes(eventCapacity);
    public static long AudioOffset(uint eventCapacity) => Align64(ParamsOffset(eventCapacity) + ParamsBlockSize);
    public static long TotalBytes(uint eventCapacity, uint ringFrames, uint channels)
        => AudioOffset(eventCapacity) + (long)ringFrames * channels * sizeof(float);

    static long Align64(long v) => (v + 63L) & ~63L;

    /// <summary>启动时调用。C 与 C# 布局漂移会在这里立刻暴露，而不是在音频线程上炸掉。</summary>
    public static unsafe void Assert() {
        Check(nameof(OuLiveHeader), Marshal.SizeOf<OuLiveHeader>(), HeaderSize);
        Check(nameof(OuLiveEvent), Marshal.SizeOf<OuLiveEvent>(), EventSize);
        Check(nameof(OuLiveParams), sizeof(OuLiveParams), ParamsSlotSize);

        Offset<OuLiveHeader>(nameof(OuLiveHeader.Magic), 0);
        Offset<OuLiveHeader>(nameof(OuLiveHeader.AbiVersion), 4);
        Offset<OuLiveHeader>(nameof(OuLiveHeader.SampleRate), 8);
        Offset<OuLiveHeader>(nameof(OuLiveHeader.RingFrames), 16);
        Offset<OuLiveHeader>(nameof(OuLiveHeader.ParamCount), 24);
        Offset<OuLiveHeader>(nameof(OuLiveHeader.Flags), 28);
        Offset<OuLiveHeader>(nameof(OuLiveHeader.AudioWriteHead), 32);
        Offset<OuLiveHeader>(nameof(OuLiveHeader.AudioPlayhead), 48);
        Offset<OuLiveHeader>(nameof(OuLiveHeader.EngineHeartbeatMs), 56);
        Offset<OuLiveHeader>(nameof(OuLiveHeader.UnderrunCount), 72);
        Offset<OuLiveHeader>(nameof(OuLiveHeader.RenderAheadFrames), 88);
        Offset<OuLiveHeader>(nameof(OuLiveHeader.EventWriteHead), 96);
        Offset<OuLiveHeader>(nameof(OuLiveHeader.EventReadHead), 104);

        Offset<OuLiveEvent>(nameof(OuLiveEvent.Type), 0);
        Offset<OuLiveEvent>(nameof(OuLiveEvent.A), 4);
        Offset<OuLiveEvent>(nameof(OuLiveEvent.B), 8);
        Offset<OuLiveEvent>(nameof(OuLiveEvent.Value), 12);
        Offset<OuLiveEvent>(nameof(OuLiveEvent.SampleTime), 16);
    }

    static void Check(string what, int actual, int expected) {
        if (actual != expected) {
            throw new InvalidOperationException($"OuLive 协议布局不一致：{what} 实际 {actual} 字节，期望 {expected}。请同步 shared/include/ou_live_protocol.h");
        }
    }

    static void Offset<T>(string field, int expected) {
        int actual = (int)Marshal.OffsetOf<T>(field);
        if (actual != expected) {
            throw new InvalidOperationException($"OuLive 协议字段偏移不一致：{typeof(T).Name}.{field} 实际 {actual}，期望 {expected}");
        }
    }

    /// <summary>由插件/引擎计算共享内存名。Windows 需要 Local\ 前缀以限制在当前会话。</summary>
    public static string SharedMemoryName(string instanceId) =>
        OperatingSystem.IsWindows() ? $"Local\\OpenUtauLive.{instanceId}" : $"/tmp/OpenUtauLive.{instanceId}";
}
