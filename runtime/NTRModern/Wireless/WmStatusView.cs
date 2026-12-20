using System.Buffers.Binary;

namespace NTRModern.Wireless;

/// <summary>
/// NitroSDK 5.x 的 <c>WMStatus</c> 视图（只读/可写字段封装）。
/// <para>
/// 偏移来自原 dswan 方案的实测对齐（<c>docs/联机功能实现方案.md</c> §2.2，见
/// <c>docs/WAN_CROSS_PLATFORM_PLAN.md</c> §23），NitroSDK 5.x 相对 3.x/4.x 有 +4 字节差异：
/// <code>
///   state               +0x000
///   mp_maxSendSize      +0x03C   (u16)
///   mp_maxRecvSize      +0x03E   (u16)
///   child_ready_bitmap  +0x0C6   (u16)
///   maxEntry            +0x0F8   (u8)
///   children            +0x182
///   aid                 +0x188   (u16)
///   maxSend             +0x192   (u16)
/// </code>
/// </para>
/// <para>
/// 注意：这些偏移是"结构体起点"的相对偏移，不包含任何指针基址；调用方需要先拿到
/// WMStatus 的基址（WM 命令的某个参数就是指向它的指针，具体是哪一个等真实轨迹确认）。
/// </para>
/// </summary>
public readonly struct WmStatusView
{
    /// <summary>state 字段偏移。</summary>
    public const int StateOffset = 0x000;

    /// <summary>MP 单帧最大发送字节数偏移（u16）。</summary>
    public const int MpMaxSendSizeOffset = 0x03C;

    /// <summary>MP 单帧最大接收字节数偏移（u16）。</summary>
    public const int MpMaxRecvSizeOffset = 0x03E;

    /// <summary>已就绪客机位图偏移（u16）。</summary>
    public const int ChildReadyBitmapOffset = 0x0C6;

    /// <summary>最大连接人数偏移（u8）。</summary>
    public const int MaxEntryOffset = 0x0F8;

    /// <summary>子机列表偏移。</summary>
    public const int ChildrenOffset = 0x182;

    /// <summary>本机 AID 偏移（u16）。</summary>
    public const int AidOffset = 0x188;

    /// <summary>最大发送长度偏移（u16）。</summary>
    public const int MaxSendOffset = 0x192;

    /// <summary>访问这些字段所需的最小长度。</summary>
    public const int MinimumLength = MaxSendOffset + 2;

    private readonly Memory<byte> _raw;

    public WmStatusView(Memory<byte> raw)
    {
        if (raw.Length < MinimumLength)
        {
            throw new ArgumentException($"WMStatus 需要至少 {MinimumLength} 字节，实际 {raw.Length}", nameof(raw));
        }

        _raw = raw;
    }

    /// <summary>状态机原始值（语义见 <see cref="Describe"/>）。</summary>
    public uint State => BinaryPrimitives.ReadUInt32LittleEndian(_raw.Span[StateOffset..]);

    /// <summary>MP 单帧最大发送字节数。</summary>
    public ushort MpMaxSendSize => BinaryPrimitives.ReadUInt16LittleEndian(_raw.Span[MpMaxSendSizeOffset..]);

    /// <summary>MP 单帧最大接收字节数。</summary>
    public ushort MpMaxRecvSize => BinaryPrimitives.ReadUInt16LittleEndian(_raw.Span[MpMaxRecvSizeOffset..]);

    /// <summary>已就绪客机位图。</summary>
    public ushort ChildReadyBitmap => BinaryPrimitives.ReadUInt16LittleEndian(_raw.Span[ChildReadyBitmapOffset..]);

    /// <summary>最大连接人数。</summary>
    public byte MaxEntry => _raw.Span[MaxEntryOffset];

    /// <summary>本机 AID。</summary>
    public ushort Aid => BinaryPrimitives.ReadUInt16LittleEndian(_raw.Span[AidOffset..]);

    /// <summary>最大发送长度。</summary>
    public ushort MaxSend => BinaryPrimitives.ReadUInt16LittleEndian(_raw.Span[MaxSendOffset..]);

    /// <summary>
    /// 把 state 的原始值翻译成人能读的名字。
    /// <para>
    /// 只用文档里明确列出的六个状态命名；**具体数值尚未由真实轨迹确认**，
    /// 因此未知值一律原样返回 <c>state#N</c>，不做猜测。
    /// </para>
    /// </summary>
    public string Describe()
    {
        uint state = State;
        string name = state switch
        {
            0 => "IDLE?",
            _ => $"state#{state}",
        };

        return $"{name} mpSend={MpMaxSendSize} mpRecv={MpMaxRecvSize} " +
               $"ready=0x{ChildReadyBitmap:X4} maxEntry={MaxEntry} aid={Aid} maxSend={MaxSend}";
    }

    /// <summary>写字段（桥接侧更新状态时用；调用方需自行保证线程安全）。</summary>
    public void WriteState(uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(_raw.Span[StateOffset..], value);

    /// <inheritdoc cref="WriteState"/>
    public void WriteAid(ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(_raw.Span[AidOffset..], value);

    /// <inheritdoc cref="WriteState"/>
    public void WriteChildReadyBitmap(ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(_raw.Span[ChildReadyBitmapOffset..], value);

    /// <summary>
    /// 自检：按偏移写入 8 个字段再读回，必须逐项一致（同时也验证了偏移没有互相踩踏）。
    /// </summary>
    public static (bool Ok, string Message) SelfTest()
    {
        var buffer = new byte[MinimumLength + 0x20];
        var view = new WmStatusView(buffer);

        view.WriteState(5);
        view.WriteAid(0x1234);
        view.WriteChildReadyBitmap(0x0003);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(MpMaxSendSizeOffset), 0x00F0);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(MpMaxRecvSizeOffset), 0x01E0);
        buffer[MaxEntryOffset] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(MaxSendOffset), 0x0100);

        bool ok = view.State == 5
                  && view.Aid == 0x1234
                  && view.ChildReadyBitmap == 0x0003
                  && view.MpMaxSendSize == 0x00F0
                  && view.MpMaxRecvSize == 0x01E0
                  && view.MaxEntry == 4
                  && view.MaxSend == 0x0100;

        // 偏移两两不重叠（相邻字段之间没有互相覆盖）
        bool distinct = MpMaxSendSizeOffset + 2 <= MpMaxRecvSizeOffset
                        && ChildReadyBitmapOffset > MpMaxRecvSizeOffset
                        && MaxEntryOffset > ChildReadyBitmapOffset
                        && AidOffset > ChildrenOffset
                        && MaxSendOffset > AidOffset;

        string message = ok && distinct
            ? $"wm status ok: {view.Describe()}"
            : $"wm status FAIL: ok={ok} distinct={distinct} [{view.Describe()}]";

        return (ok && distinct, message);
    }
}
