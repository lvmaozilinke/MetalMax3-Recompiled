using System.Buffers.Binary;

namespace NTRModern.Wireless;

/// <summary>
/// WM 的 MP（多人）通道帧。
/// <para>
/// 格式来自对 <c>dswan.dll</c> 的 <c>wm_rel_send</c>（构造）与 <c>wm_rel_on_rx</c>（解析）的双向互证，
/// 见 <c>docs/WAN_STATUS.md</c> §18：
/// <code>
///   +0  u8   kind     1 = 数据，2 = 确认
///   +1  u16  seq      大端
///   +3  u16  para     大端
///   +5  u16  field3   大端（含义待确认）
///   +7  u16  len      大端（payload 字节数，≤512）
///   +9  ...  payload
/// </code>
/// 头部固定 9 字节。<c>port</c>（0..7）**不在帧里**，它是发送钩子的独立参数，
/// 因此由调用方在收发时一并携带。
/// </para>
/// </summary>
public sealed class MpFrame
{
    /// <summary>头部字节数。</summary>
    public const int HeaderBytes = 9;

    /// <summary>payload 上限（与 dswan 的 <c>len &lt; 0x201</c> 一致）。</summary>
    public const int MaxPayload = 0x200;

    /// <summary>数据帧。</summary>
    public const byte KindData = 1;

    /// <summary>确认帧。</summary>
    public const byte KindAck = 2;

    public MpFrame(byte port, byte kind, ushort seq, ushort para, ushort field3, ReadOnlySpan<byte> payload)
    {
        if (port >= 8)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "MP 端口号必须 < 8");
        }

        if (payload.Length > MaxPayload)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), $"payload 不能超过 {MaxPayload} 字节");
        }

        Port = port;
        Kind = kind;
        Seq = seq;
        Para = para;
        Field3 = field3;
        Payload = payload.ToArray();
    }

    public byte Port { get; }

    public byte Kind { get; }

    public ushort Seq { get; }

    public ushort Para { get; }

    public ushort Field3 { get; }

    public byte[] Payload { get; }

    /// <summary>整帧字节数。</summary>
    public int Length => HeaderBytes + Payload.Length;

    /// <summary>编码成线上字节（大端头部 + payload）。</summary>
    public byte[] ToBytes()
    {
        var buffer = new byte[Length];
        buffer[0] = Kind;
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(1), Seq);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(3), Para);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(5), Field3);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(7), (ushort)Payload.Length);
        Payload.CopyTo(buffer, HeaderBytes);
        return buffer;
    }

    /// <summary>
    /// 从一段字节里解析一帧。<paramref name="consumed"/> 是这帧占用的字节数；
    /// 字节不够时返回 false（调用方保留未消费部分，等更多数据）。
    /// </summary>
    public static bool TryParse(byte port, ReadOnlySpan<byte> buffer, out MpFrame? frame, out int consumed)
    {
        frame = null;
        consumed = 0;

        if (buffer.Length < HeaderBytes)
        {
            return false;
        }

        byte kind = buffer[0];
        if (kind is not (KindData or KindAck))
        {
            return false;
        }

        ushort seq = BinaryPrimitives.ReadUInt16BigEndian(buffer[1..]);
        ushort para = BinaryPrimitives.ReadUInt16BigEndian(buffer[3..]);
        ushort field3 = BinaryPrimitives.ReadUInt16BigEndian(buffer[5..]);
        ushort len = BinaryPrimitives.ReadUInt16BigEndian(buffer[7..]);

        if (len > MaxPayload)
        {
            return false;
        }

        int total = HeaderBytes + len;
        if (buffer.Length < total)
        {
            return false;
        }

        frame = new MpFrame(port, kind, seq, para, field3, buffer.Slice(HeaderBytes, len));
        consumed = total;
        return true;
    }

    public override string ToString() =>
        $"MP port={Port} kind={Kind} seq={Seq} para=0x{Para:X4} f3=0x{Field3:X4} len={Payload.Length}";

    /// <summary>
    /// 自检：编码 → 逐字节喂给解码器 → 必须还原出同一帧；再测"半帧不给结果"。
    /// </summary>
    public static (bool Ok, string Message) SelfTest()
    {
        var payload = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE };
        var original = new MpFrame(3, KindData, 0x1234, 0xBEEF, 0x0007, payload);
        byte[] wire = original.ToBytes();

        // 1) 头部字段的字节序必须是大端
        bool bigEndian = wire[1] == 0x12 && wire[2] == 0x34
                         && wire[3] == 0xBE && wire[4] == 0xEF
                         && wire[7] == 0x00 && wire[8] == 0x05;

        // 2) 逐字节喂（最坏情况的分片）
        var decoder = new MpStreamDecoder { Port = 3 };
        MpFrame? decoded = null;
        foreach (byte b in wire)
        {
            if (decoder.Feed(b) is { } frame)
            {
                decoded = frame;
            }
        }

        bool roundTrip = decoded is not null
                         && decoded.Kind == original.Kind
                         && decoded.Seq == original.Seq
                         && decoded.Para == original.Para
                         && decoded.Field3 == original.Field3
                         && decoded.Payload.AsSpan().SequenceEqual(payload);

        // 3) 只给半帧必须没有结果（不能提前吐帧）
        var partial = new MpStreamDecoder { Port = 3 };
        bool noPremature = true;
        for (int i = 0; i < wire.Length - 1; i++)
        {
            if (partial.Feed(wire[i]) is not null)
            {
                noPremature = false;
            }
        }

        bool ok = bigEndian && roundTrip && noPremature && decoded!.Port == 3;
        string message = ok
            ? $"mp frame ok: {decoded} round-trip byte-by-byte"
            : $"mp frame FAIL: be={bigEndian} rt={roundTrip} noPremature={noPremature}";

        return (ok, message);
    }
}

/// <summary>
/// 把连续的 MP 帧字节流切成帧。帧自带长度（+7 处 u16），所以**不需要额外分帧**。
/// </summary>
public sealed class MpStreamDecoder
{
    private byte[] _buffer = new byte[MpFrame.HeaderBytes];
    private int _filled;

    /// <summary>目标 MP 端口（0..7）。由上层在建立通道时指定。</summary>
    public byte Port { get; set; }

    /// <summary>喂一个字节；凑够一帧就返回它，否则返回 null。</summary>
    public MpFrame? Feed(byte value)
    {
        if (_filled == _buffer.Length)
        {
            Array.Resize(ref _buffer, _filled + 256);
        }

        _buffer[_filled++] = value;

        if (_filled < MpFrame.HeaderBytes)
        {
            return null;
        }

        ushort len = BinaryPrimitives.ReadUInt16BigEndian(_buffer.AsSpan(7));
        if (len > MpFrame.MaxPayload)
        {
            // 头部不合法：丢掉首字节重新同步，避免整条通道卡死。
            Shift();
            return null;
        }

        int total = MpFrame.HeaderBytes + len;
        if (_filled < total)
        {
            return null;
        }

        if (!MpFrame.TryParse(Port, _buffer.AsSpan(0, total), out MpFrame? frame, out int consumed))
        {
            Shift();
            return null;
        }

        var remaining = _buffer.AsSpan(consumed, _filled - consumed).ToArray();
        _buffer = new byte[Math.Max(MpFrame.HeaderBytes, remaining.Length)];
        remaining.CopyTo(_buffer, 0);
        _filled = remaining.Length;
        return frame;
    }

    private void Shift()
    {
        var rest = _buffer.AsSpan(1, _filled - 1).ToArray();
        _buffer = new byte[Math.Max(MpFrame.HeaderBytes, rest.Length)];
        rest.CopyTo(_buffer, 0);
        _filled = rest.Length;
    }
}
