namespace NTRModern.Wireless;

/// <summary>
/// 在可靠 word 流之上做文件分帧传输（当前用于"共享存档"）。
/// <para>
/// 帧格式（全部是 32-bit word，走既有的按序可靠通道，因此不需要额外重传逻辑）：
/// <code>
///   MAGIC(f1 1e 00 01) | 字节长度 | 校验和 | data[ceil(len/4) words] | END
/// </code>
/// 校验和用简单的 FNV-1a 32 位（足够发现传输/组帧错误，且计算极轻）。
/// </para>
/// <para>
/// 冲突风险：真游戏的 FIFO 上行 word 会与 MAGIC 混淆，但本项目已确认 MM3 的 ARM9 从不发送
/// FIFO 数据（见 docs/WAN_CROSS_PLATFORM_PLAN.md §17），所以这条路只在玩家主动触发时使用。
/// </para>
/// </summary>
public sealed class WirelessFileTransfer
{
    public const uint Magic = 0xF11E_0001u;
    public const uint EndMagic = 0x0D0E_0F00u;

    private enum State
    {
        Idle,
        Length,
        Checksum,
        Data,
    }

    private State _state = State.Idle;
    private uint _length;
    private uint _checksum;
    private byte[] _buffer = [];
    private int _filled;
    private uint _word;

    /// <summary>把一段字节切成分帧 word 逐个交给 <paramref name="send"/>。</summary>
    public static void Send(byte[] data, Action<uint> send)
    {
        send(Magic);
        send((uint)data.Length);
        send(Fnv1a(data, 0, data.Length));

        int padded = (data.Length + 3) & ~3;
        for (int offset = 0; offset < padded; offset += 4)
        {
            uint word = 0;
            for (int i = 0; i < 4; i++)
            {
                int index = offset + i;
                if (index < data.Length)
                {
                    word |= (uint)data[index] << (i * 8);
                }
            }

            send(word);
        }

        send(EndMagic);
    }

    /// <summary>喂一个 word；组帧完成时返回文件字节，否则返回 null。</summary>
    public byte[]? Feed(uint word)
    {
        switch (_state)
        {
            case State.Idle:
                if (word == Magic)
                {
                    _state = State.Length;
                    _buffer = [];
                    _filled = 0;
                }

                return null;

            case State.Length:
                _length = word;
                if (_length == 0 || _length > 4 * 1024 * 1024)
                {
                    _state = State.Idle;
                    return null;
                }

                _buffer = new byte[_length];
                _filled = 0;
                _state = State.Checksum;
                return null;

            case State.Checksum:
                _checksum = word;
                _state = State.Data;
                return null;

            case State.Data:
                if (word == EndMagic)
                {
                    _state = State.Idle;
                    return Finish();
                }

                for (int i = 0; i < 4 && _filled < _length; i++)
                {
                    _buffer[_filled++] = (byte)(word >> (i * 8));
                }

                if (_filled >= _length)
                {
                    // 数据已齐，等 END 确认（END 丢失时下一帧的 MAGIC 也会重置状态）。
                    _state = State.Idle;
                    return Finish();
                }

                return null;

            default:
                _state = State.Idle;
                return null;
        }
    }

    private byte[]? Finish()
    {
        if (_buffer.Length == 0)
        {
            return null;
        }

        byte[] result = _buffer;
        _buffer = [];
        _length = 0;
        _filled = 0;
        return Fnv1a(result, 0, result.Length) == _checksum ? result : null;
    }

    /// <summary>FNV-1a 32 位校验和。</summary>
    public static uint Fnv1a(byte[] data, int offset, int count)
    {
        uint hash = 2166136261u;
        for (int i = 0; i < count; i++)
        {
            hash ^= data[offset + i];
            hash *= 16777619u;
        }

        return hash;
    }
}
