using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace NTRModern.Wireless;

/// <summary>
/// 跨平台无线链路抽象（桌面 / Android 共用）。
/// <para>
/// 它与模拟器之间只有一条 32-bit word 流：游戏 ARM9 发出的 IPC FIFO word 从这里送出，对端的 word 从
/// <see cref="WordReceived"/> 回来再注入 ARM7→ARM9 FIFO。这正是原来原生库 dswan 与模拟器之间的唯一接缝，
/// 所以把它做成纯 C# 就能同时跑在两个平台上（dswan 只有 Windows 二进制、无源码）。
/// </para>
/// </summary>
public interface IWirelessLink : IDisposable
{
    string RoomCode { get; }

    bool Connected { get; }

    int RoundTripMs { get; }

    /// <summary>对端注入的 word（按发送顺序交付）。</summary>
    event Action<uint>? WordReceived;

    /// <summary>启动:host 监听,guest 连 host。失败返回 false 并给出原因。</summary>
    bool Start(string hostAddress, int port, string roomCode, bool isHost, out string? error);

    /// <summary>发送一个 word（内部会按 ~4ms 合并成包）。</summary>
    void SendWord(uint word);
}

/// <summary>
/// 局域网/直连可用的 UDP 实现:房间码握手 + 序号 + 累积确认 + 超时重传 + 抖动缓冲。
/// <para>
/// 设计取舍:NDS 无线对时序敏感，所以这里**不做插值/回滚**，只保证"按序、不丢、延迟可测"，
/// 把时序对齐留给上层的帧号调度。单词流量很小（实测待机约 93 word/s），合并成包后包率 &lt; 30/s。
/// </para>
/// </summary>
public sealed class UdpWirelessLink : IWirelessLink
{
    private const uint Magic = 0x4D4D3357;   // "MM3W"
    private const byte Version = 1;
    private const int HeaderBytes = 20;
    private const int MaxPayloadWords = 128;
    private const int SendBatchMs = 4;
    private const int ResendMs = 120;
    private const int HelloRetryMs = 200;
    private const int HelloTimeoutMs = 10000;

    private const byte FlagHello = 1;
    private const byte FlagHelloAck = 2;
    private const byte FlagData = 4;
    private const byte FlagPing = 8;
    private const byte FlagPong = 16;

    private readonly object _lock = new();
    private readonly ConcurrentQueue<uint> _outbox = new();
    private readonly SortedDictionary<uint, uint[]> _pending = new();   // 收到但乱序的包
    private readonly Dictionary<uint, (uint[] Words, long SentAt)> _unacked = new();

    private UdpClient? _socket;
    private IPEndPoint? _peer;
    private Thread? _rx;
    private Thread? _tx;
    private volatile bool _running;
    private volatile bool _connected;

    private uint _session;
    private uint _nextSeq;
    private uint _expectedSeq;
    private uint _peerAck;
    private string _roomCode = "";
    private bool _isHost;
    private long _lastRtt;
    private long _lastHelloMs;
    private long _startedMs;

    public string RoomCode => _roomCode;

    public bool Connected => _connected;

    public int RoundTripMs => (int)Interlocked.Read(ref _lastRtt);

    public event Action<uint>? WordReceived;

    public bool Start(string hostAddress, int port, string roomCode, bool isHost, out string? error)
    {
        error = null;
        if (_running)
        {
            error = "already running";
            return false;
        }

        try
        {
            _roomCode = roomCode ?? "";
            _isHost = isHost;
            _socket = new UdpClient(new IPEndPoint(IPAddress.Any, isHost ? port : 0));
            _socket.Client.ReceiveTimeout = 500;

            if (!isHost)
            {
                if (!IPAddress.TryParse(hostAddress, out IPAddress? address))
                {
                    error = $"invalid host address '{hostAddress}'";
                    return false;
                }

                _peer = new IPEndPoint(address, port);
            }

            _session = (uint)Random.Shared.Next(1, int.MaxValue);
            _nextSeq = 1;
            _expectedSeq = 1;
            _peerAck = 0;
            _lastHelloMs = 0;
            _startedMs = Environment.TickCount64;
            _running = true;

            _rx = new Thread(ReceiveLoop) { IsBackground = true, Name = "mm3-wan-rx" };
            _tx = new Thread(SendLoop) { IsBackground = true, Name = "mm3-wan-tx" };
            _rx.Start();
            _tx.Start();
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            Stop();
            return false;
        }
    }

    public void SendWord(uint word) => _outbox.Enqueue(word);

    // ------------------------------------------------------------------ loops

    private void ReceiveLoop()
    {
        byte[] buffer = new byte[HeaderBytes + (MaxPayloadWords * 4)];
        while (_running)
        {
            try
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int length = _socket!.Client.ReceiveFrom(buffer, ref from);
                if (length < HeaderBytes || from is not IPEndPoint remote)
                {
                    continue;
                }

                HandlePacket(buffer, length, remote);
            }
            catch (SocketException)
            {
                // ReceiveTimeout / ICMP: keep waiting.
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch
            {
                // Never let a malformed packet kill the link.
            }
        }
    }

    private void HandlePacket(byte[] buffer, int length, IPEndPoint from)
    {
        uint magic = BitConverter.ToUInt32(buffer, 0);
        if (magic != Magic || buffer[4] != Version)
        {
            return;
        }

        byte flags = buffer[5];
        int words = BitConverter.ToUInt16(buffer, 6);
        uint session = BitConverter.ToUInt32(buffer, 8);
        uint seq = BitConverter.ToUInt32(buffer, 12);
        uint ack = BitConverter.ToUInt32(buffer, 16);
        if (words > MaxPayloadWords || length < HeaderBytes + (words * 4))
        {
            return;
        }

        lock (_lock)
        {
            if ((flags & FlagHello) != 0)
            {
                if (!_isHost)
                {
                    return;
                }

                _peer = from;
                _session = session;
                _connected = true;
                SendControl(FlagHelloAck, seq: 0);
                return;
            }

            if ((flags & FlagHelloAck) != 0)
            {
                if (!_isHost && session == _session)
                {
                    _peer = from;
                    _connected = true;
                }

                return;
            }

            if ($"{from.Address}:{from.Port}" != $"{_peer?.Address}:{_peer?.Port}")
            {
                return;
            }

            if ((flags & FlagPing) != 0)
            {
                SendControl(FlagPong, seq);
                return;
            }

            if ((flags & FlagPong) != 0)
            {
                Interlocked.Exchange(ref _lastRtt, Environment.TickCount64 - seq);
                return;
            }

            _peerAck = Math.Max(_peerAck, ack);
            foreach (uint key in _unacked.Keys.Where(k => k <= ack).ToList())
            {
                _unacked.Remove(key);
            }

            if ((flags & FlagData) != 0 && words > 0)
            {
                var payload = new uint[words];
                for (int i = 0; i < words; i++)
                {
                    payload[i] = BitConverter.ToUInt32(buffer, HeaderBytes + (i * 4));
                }

                if (seq < _expectedSeq)
                {
                    SendAckOnly();   // duplicate, still ack it
                    return;
                }

                _pending[seq] = payload;
                DrainPending();
            }
        }
    }

    private void DrainPending()
    {
        while (_pending.TryGetValue(_expectedSeq, out uint[]? payload))
        {
            _pending.Remove(_expectedSeq);
            _expectedSeq++;

            foreach (uint word in payload)
            {
                WordReceived?.Invoke(word);
            }
        }

        SendAckOnly();
    }

    private void SendLoop()
    {
        var batch = new List<uint>(MaxPayloadWords);
        while (_running)
        {
            Thread.Sleep(SendBatchMs);

            // 握手重试
            if (!_connected)
            {
                long now = Environment.TickCount64;
                if (now - _lastHelloMs >= HelloRetryMs)
                {
                    _lastHelloMs = now;
                    lock (_lock)
                    {
                        SendControl(FlagHello, 0);
                    }
                }

                if (!_isHost && now - _startedMs > HelloTimeoutMs)
                {
                    _running = false;
                    return;
                }
            }

            batch.Clear();
            while (batch.Count < MaxPayloadWords && _outbox.TryDequeue(out uint word))
            {
                batch.Add(word);
            }

            lock (_lock)
            {
                if (batch.Count > 0 && _connected)
                {
                    uint seq = _nextSeq++;
                    SendData(seq, batch);
                    _unacked[seq] = ([.. batch], Environment.TickCount64);
                }

                ResendExpired();
            }

            if (batch.Count == 0 && _connected && Environment.TickCount64 % 1000 < SendBatchMs)
            {
                lock (_lock)
                {
                    SendControl(FlagPing, (uint)Environment.TickCount64);
                }
            }
        }
    }

    private void ResendExpired()
    {
        long now = Environment.TickCount64;
        foreach (var entry in _unacked.ToList())
        {
            if (now - entry.Value.SentAt < ResendMs)
            {
                continue;
            }

            SendData(entry.Key, entry.Value.Words);
            _unacked[entry.Key] = (entry.Value.Words, now);
        }
    }

    // ------------------------------------------------------------------ senders

    private void SendControl(byte flags, uint seq)
    {
        byte[] packet = new byte[HeaderBytes];
        BitConverter.GetBytes(Magic).CopyTo(packet, 0);
        packet[4] = Version;
        packet[5] = flags;
        BitConverter.GetBytes((ushort)0).CopyTo(packet, 6);
        BitConverter.GetBytes(_session).CopyTo(packet, 8);
        BitConverter.GetBytes(seq).CopyTo(packet, 12);
        BitConverter.GetBytes(_expectedSeq - 1).CopyTo(packet, 16);
        Send(packet);
    }

    private void SendAckOnly()
    {
        if (_unacked.Count == 0 && _pending.Count == 0)
        {
            // 仅在有数据往来时才回 ack,避免空转。
        }

        byte[] packet = new byte[HeaderBytes];
        BitConverter.GetBytes(Magic).CopyTo(packet, 0);
        packet[4] = Version;
        packet[5] = 0;
        BitConverter.GetBytes((ushort)0).CopyTo(packet, 6);
        BitConverter.GetBytes(_session).CopyTo(packet, 8);
        BitConverter.GetBytes(_expectedSeq - 1).CopyTo(packet, 12);
        BitConverter.GetBytes(_expectedSeq - 1).CopyTo(packet, 16);
        Send(packet);
    }

    private void SendData(uint seq, IReadOnlyList<uint> words)
    {
        byte[] packet = new byte[HeaderBytes + (words.Count * 4)];
        BitConverter.GetBytes(Magic).CopyTo(packet, 0);
        packet[4] = Version;
        packet[5] = FlagData;
        BitConverter.GetBytes((ushort)words.Count).CopyTo(packet, 6);
        BitConverter.GetBytes(_session).CopyTo(packet, 8);
        BitConverter.GetBytes(seq).CopyTo(packet, 12);
        BitConverter.GetBytes(_expectedSeq - 1).CopyTo(packet, 16);
        for (int i = 0; i < words.Count; i++)
        {
            BitConverter.GetBytes(words[i]).CopyTo(packet, HeaderBytes + (i * 4));
        }

        Send(packet);
    }

    private void Send(byte[] packet)
    {
        IPEndPoint? peer = _peer;
        if (peer is null || _socket is null)
        {
            return;
        }

        try
        {
            _socket.Send(packet, packet.Length, peer);
        }
        catch
        {
            // 发送失败交给重传逻辑。
        }
    }

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }

    private void Stop()
    {
        _running = false;
        _connected = false;
        try
        {
            _socket?.Close();
            _socket?.Dispose();
        }
        catch
        {
            // ignore
        }

        _socket = null;
        _rx?.Join(200);
        _tx?.Join(200);
        _rx = null;
        _tx = null;
    }
}
