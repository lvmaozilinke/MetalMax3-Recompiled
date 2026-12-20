namespace NTRModern.Wireless;

/// <summary>
/// 把 MP 帧搬到可靠 word 流上的适配层（本项目自有传输层的承载体）。
/// <para>
/// 线上帧（<see cref="MpFrame"/>）自带长度，但**不带端口**——端口是 dswan 发送钩子的独立参数。
/// 所以在 word 层再加一个长度头：<c>port</c> 与帧字节数，随后是帧本身。
/// </para>
/// <code>
///   word0 : 0x4D50_0000 | (port &lt;&lt; 8) | (byteLen &amp; 0xFF)   // 'MP' 魔数 + 端口 + 长度低 8 位
///   word1 : byteLen &gt;&gt; 8                                      // 长度高 8 位
///   word2..: 帧字节，每 word 装 2 字节（小端）
/// </code>
/// <para>
/// 这里的长度只用于把字节流对齐到帧边界；真正的解析仍由 <see cref="MpStreamDecoder"/> 负责，
/// 它会在长度不符时自行重新同步。
/// </para>
/// </summary>
public sealed class Mm3WirelessBridge
{
    /// <summary>word 层魔数（"MP" = 0x4D50）。</summary>
    public const uint Magic = 0x4D50_0000u;

    private readonly byte[] _decoderPorts = new byte[8];
    private readonly MpStreamDecoder[] _decoders = new MpStreamDecoder[8];
    private readonly List<byte> _pending = new(600);

    private int _frameLength = -1;   // -1 = 等首个 word；-2 = 等长度高字节；>=0 = 收帧字节中
    private byte _framePort;
    private int _lengthLow;

    /// <summary>收到一帧时触发。</summary>
    public event Action<MpFrame>? FrameReceived;

    /// <summary>因魔数不符被丢弃的 word 数（诊断用）。</summary>
    public long WordsDropped { get; private set; }

    /// <summary>已解析的帧数（诊断用）。</summary>
    public long FramesDecoded { get; private set; }

    public Mm3WirelessBridge()
    {
        for (byte port = 0; port < _decoders.Length; port++)
        {
            _decoderPorts[port] = port;
            _decoders[port] = new MpStreamDecoder { Port = port };
        }
    }

    /// <summary>把一帧编码成 word（2 字节 / word，小端）。</summary>
    public static uint[] EncodeToWords(MpFrame frame)
    {
        byte[] bytes = frame.ToBytes();
        var output = new uint[2 + (bytes.Length + 1) / 2];
        output[0] = Magic | ((uint)frame.Port << 8) | (uint)(bytes.Length & 0xFF);
        output[1] = (uint)(bytes.Length >> 8);

        for (int i = 0; i < bytes.Length; i += 2)
        {
            uint low = bytes[i];
            uint high = i + 1 < bytes.Length ? bytes[i + 1] : 0u;
            output[2 + i / 2] = low | (high << 8);
        }

        return output;
    }

    /// <summary>
    /// 喂一个 word。返回 true 表示它属于本层（已被消费），false 表示不是（应交给别的处理）。
    /// </summary>
    public bool FeedWord(uint word)
    {
        if (_frameLength == -1)
        {
            if ((word & 0xFFFF_0000u) != Magic)
            {
                WordsDropped++;
                return false;
            }

            _framePort = (byte)((word >> 8) & 0xFF);
            _lengthLow = (int)(word & 0xFF);
            _pending.Clear();
            _frameLength = -2;
            return true;
        }

        if (_frameLength == -2)
        {
            _frameLength = _lengthLow | ((int)(word & 0xFF) << 8);
            return true;
        }

        _pending.Add((byte)(word & 0xFF));
        _pending.Add((byte)((word >> 8) & 0xFF));

        if (_pending.Count < _frameLength)
        {
            return true;
        }

        byte port = _framePort;
        byte[] bytes = _pending.GetRange(0, _frameLength).ToArray();
        _pending.Clear();
        _frameLength = -1;

        if (port < _decoders.Length
            && MpFrame.TryParse(port, bytes, out MpFrame? frame, out _)
            && frame is not null)
        {
            FramesDecoded++;
            FrameReceived?.Invoke(frame);
        }

        return true;
    }

    /// <summary>
    /// 自检：两帧背靠背编码成 word、逐 word 喂回，必须还原出同样的两帧（端口/序号/负载都要对）。
    /// </summary>
    public static (bool Ok, string Message) SelfTest()
    {
        var first = new MpFrame(3, MpFrame.KindData, 0x0007, 0xBEEF, 0x1234, new byte[] { 1, 2, 3, 4, 5 });
        var second = new MpFrame(5, MpFrame.KindAck, 0x0008, 0, 0, Array.Empty<byte>());

        var bridge = new Mm3WirelessBridge();
        var seen = new List<MpFrame>();
        bridge.FrameReceived += frame => seen.Add(frame);

        foreach (uint word in EncodeToWords(first))
        {
            bridge.FeedWord(word);
        }

        foreach (uint word in EncodeToWords(second))
        {
            bridge.FeedWord(word);
        }

        bool ok = seen.Count == 2
                  && seen[0].Port == 3 && seen[0].Seq == 0x0007 && seen[0].Para == 0xBEEF
                  && seen[0].Field3 == 0x1234
                  && seen[0].Payload.AsSpan().SequenceEqual(new byte[] { 1, 2, 3, 4, 5 })
                  && seen[1].Port == 5 && seen[1].Kind == MpFrame.KindAck && seen[1].Payload.Length == 0;

        string message = ok
            ? $"mp bridge ok: {seen.Count} frames ({seen[0]}; {seen[1]})"
            : $"mp bridge FAIL: count={seen.Count}" +
              (seen.Count > 0 ? $" first={seen[0]}" : "") +
              (seen.Count > 1 ? $" second={seen[1]}" : "");

        return (ok, message);
    }
}
