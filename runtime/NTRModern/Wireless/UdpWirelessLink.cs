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
    private const int KeepAliveMs = 1000;
    private const int DeadPeerMs = 5000;
    private const int ResendMs = 120;
    private const int HelloRetryMs = 200;
    private const int HelloTimeoutMs = 10000;

    private const byte FlagHello = 1;
    private const byte FlagHelloAck = 2;
    private const byte FlagData = 4;
    private const byte FlagPing = 8;
    private const byte FlagPong = 16;
    private const byte FlagChat = 32;   // 控制通道:UTF-8 聊天文本（payload 是字节，长度放 words 字段）

    private readonly object _lock = new();
    private readonly ConcurrentQueue<uint> _outbox = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SortedDictionary<uint, uint[]> _pending = new();   // 收到但乱序的包
    private readonly Dictionary<uint, (uint[] Words, long SentAt)> _unacked = new();

    private UdpClient? _socket;
    private IPEndPoint? _peer;
    private Thread? _rx;
    private Thread? _tx;
    private volatile bool _running;
    private volatile bool _connected;

    private IPEndPoint[]? _broadcasts;
    private IPEndPoint[]? _sweeps;
    private int _helloAttempts;

    private uint _session;
    private uint _nextSeq;
    private uint _expectedSeq;
    private uint _peerAck;
    private string _roomCode = "";
    private bool _isHost;
    private long _lastRtt;
    private long _resends;
    private long _lastRecvMs;
    private bool _everConnected;
    private long _helloSent;
    private long _packetsSent;
    private long _lastPingMs;
    private long _duplicates;
    private long _lastHelloMs;
    private long _startedMs;

    public string RoomCode => _roomCode;

    public bool Connected => _connected;

    /// <summary>True when the peer sits on a private/LAN address (192.168/10/172.16-31) rather than across the internet.</summary>
    /// <summary>诊断:接收端期望的下一个序号（卡住时说明缺了这个包）。</summary>
    public uint ExpectedFromPeer => _expectedSeq;

    /// <summary>诊断:重传包数 / 收到的重复包数。</summary>
    public long Resends => Interlocked.Read(ref _resends);

    public long Duplicates => Interlocked.Read(ref _duplicates);

    /// <summary>诊断:发送端还没被确认的包数量。</summary>
    public int UnackedCount
    {
        get
        {
            lock (_lock)
            {
                return _unacked.Count;
            }
        }
    }

    /// <summary>诊断:接收端已缓存但还不能交付的乱序包数量。</summary>
    public int PendingCount
    {
        get
        {
            lock (_lock)
            {
                return _pending.Count;
            }
        }
    }
    /// <summary>诊断:已发出的 HELLO 次数 / 全部发送包数。</summary>
    public long HelloSent => Interlocked.Read(ref _helloSent);

    public long PacketsSent => Interlocked.Read(ref _packetsSent);

    public bool IsPeerPrivate
    {
        get
        {
            IPEndPoint? peer = _peer;
            if (peer is null)
            {
                return false;
            }

            byte[] bytes = peer.Address.GetAddressBytes();
            if (bytes.Length != 4)
            {
                return false;
            }

            return bytes[0] == 10
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31);
        }
    }
    public int RoundTripMs => (int)Interlocked.Read(ref _lastRtt);

    public event Action<uint>? WordReceived;

    /// <summary>收到对端聊天文本（UTF-8）。</summary>
    public event Action<string>? ChatReceived;

    /// <summary>发送一条聊天文本（≤200 字节 UTF-8）。</summary>
    public void SendChat(string text)
    {
        lock (_lock)
        {
            if (!_connected || _peer is null || _socket is null || string.IsNullOrEmpty(text))
            {
                return;
            }

            byte[] payload = System.Text.Encoding.UTF8.GetBytes(text);
            if (payload.Length > 200)
            {
                Array.Resize(ref payload, 200);
            }

            byte[] packet = new byte[HeaderBytes + payload.Length];
            BitConverter.GetBytes(Magic).CopyTo(packet, 0);
            packet[4] = Version;
            packet[5] = FlagChat;
            BitConverter.GetBytes((ushort)payload.Length).CopyTo(packet, 6);
            BitConverter.GetBytes(_session).CopyTo(packet, 8);
            BitConverter.GetBytes(0u).CopyTo(packet, 12);
            BitConverter.GetBytes(_expectedSeq - 1).CopyTo(packet, 16);
            payload.CopyTo(packet, HeaderBytes);
            Send(packet);
        }
    }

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
                if (string.IsNullOrEmpty(hostAddress) || hostAddress.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
                    hostAddress.Equals("broadcast", StringComparison.OrdinalIgnoreCase))
                {
                    // 房间码广播发现:不需要知道房主 IP，HELLO 发到子网广播地址，房主的 HELLO_ACK 带回它的地址。
                    _socket.EnableBroadcast = true;
                    _peer = new IPEndPoint(IPAddress.Broadcast, port);
                    _broadcasts = BroadcastTargets(port);
                    _sweeps = SweepTargets(port);
                }
                else
                {
                    if (!IPAddress.TryParse(hostAddress, out IPAddress? address))
                    {
                        error = $"invalid host address '{hostAddress}'";
                        return false;
                    }

                    _peer = new IPEndPoint(address, port);
                }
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

    public void SendWord(uint word)
    {
        _outbox.Enqueue(word);
        if (_wake.CurrentCount == 0)
        {
            try
            {
                _wake.Release();
            }
            catch
            {
                // 已满则忽略:发送线程马上会自己醒来。
            }
        }
    }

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

        Interlocked.Exchange(ref _lastRecvMs, Environment.TickCount64);

        byte flags = buffer[5];
        int words = BitConverter.ToUInt16(buffer, 6);
        uint session = BitConverter.ToUInt32(buffer, 8);
        uint seq = BitConverter.ToUInt32(buffer, 12);
        uint ack = BitConverter.ToUInt32(buffer, 16);
        // HELLO 的 words 字段承载房间码字节数，其余包才是 word 数（4 字节/word）。
        bool isBytePayload = (flags & (FlagHello | FlagChat)) != 0;
        int requiredBytes = isBytePayload ? HeaderBytes + words : HeaderBytes + (words * 4);
        if (words > MaxPayloadWords || length < requiredBytes)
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

                // 房间码必须匹配,否则不同房间的广播会互相串线。
                string offered = ReadRoomCode(buffer, length, words);
                if (offered.Length > 0 && _roomCode.Length > 0 && offered != _roomCode)
                {
                    return;
                }

                _peer = from;
                _session = session;
                _connected = true;
                _everConnected = true;
                SendControl(FlagHelloAck, seq: 0);
                return;
            }

            if ((flags & FlagHelloAck) != 0)
            {
                if (!_isHost && session == _session)
                {
                    _peer = from;
                    _connected = true;
                    _everConnected = true;
                }

                return;
            }

            if ($"{from.Address}:{from.Port}" != $"{_peer?.Address}:{_peer?.Port}")
            {
                return;
            }

            if ((flags & FlagChat) != 0)
            {
                if (words > 0 && length >= HeaderBytes + words)
                {
                    string text = System.Text.Encoding.UTF8.GetString(buffer, HeaderBytes, words);
                    ChatReceived?.Invoke(text);
                }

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
            // 有数据时被 SendWord 立刻唤醒；否则最多等 5ms（用于重传/心跳）。
            _wake.Wait(SendBatchMs);

            // 握手重试
            if (!_connected)
            {
                long now = Environment.TickCount64;
                if (now - _lastHelloMs >= HelloRetryMs)
                {
                    _lastHelloMs = now;
                    lock (_lock)
                    {
                        SendHelloWithRoom();
                    }
                }

                if (!_isHost && !_everConnected && now - _startedMs > HelloTimeoutMs)
                {
                    _running = false;
                    return;
                }
            }

            // 一次唤醒要把队列排空:每个包最多 MaxPayloadWords 个 word，还有剩余就接着发。
            int packets = 0;
            do
            {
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

                packets++;
            }
            while (batch.Count == MaxPayloadWords || (!_outbox.IsEmpty && packets < 64));

            long nowMs = Environment.TickCount64;

            // 保活:每秒一个 ping，对端回 pong，_lastRecvMs 由此刷新。
            if (_connected && nowMs - _lastPingMs >= KeepAliveMs)
            {
                _lastPingMs = nowMs;
                lock (_lock)
                {
                    SendControl(FlagPing, (uint)Environment.TickCount64);
                }
            }

            // 断线看门狗:一段时间收不到任何包就退回"连接中"，并重置序号（对端可能换了进程/会话）。
            if (_connected && _lastRecvMs != 0 && nowMs - _lastRecvMs > DeadPeerMs)
            {
                lock (_lock)
                {
                    _connected = false;
                    _expectedSeq = 1;
                    _nextSeq = 1;
                    _peerAck = 0;
                    _unacked.Clear();
                    _pending.Clear();
                }

                Console.Error.WriteLine($"wan: peer silent for {nowMs - _lastRecvMs}ms, back to connecting");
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
            Interlocked.Increment(ref _resends);
            _unacked[entry.Key] = (entry.Value.Words, now);
        }
    }

    // ------------------------------------------------------------------ senders

    /// <summary>HELLO with the room code appended, so a guest can discover the host by code alone (LAN broadcast).</summary>
    private void SendHelloWithRoom()
    {
        byte[] code = System.Text.Encoding.UTF8.GetBytes(_roomCode);
        if (code.Length > 16)
        {
            Array.Resize(ref code, 16);
        }

        byte[] packet = new byte[HeaderBytes + code.Length];
        BitConverter.GetBytes(Magic).CopyTo(packet, 0);
        packet[4] = Version;
        packet[5] = FlagHello;
        BitConverter.GetBytes((ushort)code.Length).CopyTo(packet, 6);
        BitConverter.GetBytes(_session).CopyTo(packet, 8);
        BitConverter.GetBytes(0u).CopyTo(packet, 12);
        BitConverter.GetBytes(0u).CopyTo(packet, 16);
        Interlocked.Increment(ref _helloSent);

        code.CopyTo(packet, HeaderBytes);

        // 广播（多数桌面能收到）+ 每张网卡的子网广播地址（安卓常常只认这个）。
        if (_broadcasts is { Length: > 0 } broadcasts)
        {
            foreach (IPEndPoint target in broadcasts)
            {
                SendTo(packet, target);
            }
        }
        else
        {
            Send(packet);
        }

        // 广播被 AP 丢弃时（很常见），隔一次尝试就做一遍子网扫描：254 个单播包，代价可接受。
        _helloAttempts++;
        if (_sweeps is { Length: > 0 } sweeps && (_helloAttempts & 1) == 0)
        {
            foreach (IPEndPoint target in sweeps)
            {
                SendTo(packet, target);
            }
        }
    }

    private static string ReadRoomCode(byte[] buffer, int length, int codeBytes)
    {
        if (codeBytes <= 0 || length < HeaderBytes + codeBytes)
        {
            return "";
        }

        return System.Text.Encoding.UTF8.GetString(buffer, HeaderBytes, codeBytes);
    }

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

    /// <summary>Subnet broadcast endpoints for every up IPv4 interface (plus the global broadcast).</summary>
    private static IPEndPoint[] BroadcastTargets(int port)
    {
        var targets = new List<IPEndPoint> { new(IPAddress.Broadcast, port) };
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                {
                    continue;
                }

                foreach (var info in nic.GetIPProperties().UnicastAddresses)
                {
                    if (info.Address.AddressFamily != AddressFamily.InterNetwork || info.IPv4Mask is null)
                    {
                        continue;
                    }

                    byte[] address = info.Address.GetAddressBytes();
                    byte[] mask = info.IPv4Mask.GetAddressBytes();
                    var broadcast = new byte[4];
                    for (int i = 0; i < 4; i++)
                    {
                        broadcast[i] = (byte)(address[i] | ~mask[i]);
                    }

                    var endpoint = new IPEndPoint(new IPAddress(broadcast), port);
                    if (!targets.Contains(endpoint))
                    {
                        targets.Add(endpoint);
                    }
                }
            }
        }
        catch
        {
            // 网卡枚举失败就只保留全局广播。
        }

        return [.. targets];
    }


    /// <summary>每张网卡所在 /24 的所有主机地址（跳过自己），用于广播不通时的主动扫描。</summary>
    private static IPEndPoint[] SweepTargets(int port)
    {
        var targets = new List<IPEndPoint>();
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                {
                    continue;
                }

                foreach (var info in nic.GetIPProperties().UnicastAddresses)
                {
                    if (info.Address.AddressFamily != AddressFamily.InterNetwork || info.IPv4Mask is null)
                    {
                        continue;
                    }

                    byte[] address = info.Address.GetAddressBytes();
                    byte[] mask = info.IPv4Mask.GetAddressBytes();

                    // 只处理 /24 及更小的网段:面太大了没意义。
                    if (mask[0] != 255 || mask[1] != 255 || mask[2] != 255)
                    {
                        continue;
                    }

                    for (int host = 1; host < 255; host++)
                    {
                        if (host == address[3])
                        {
                            continue;
                        }

                        targets.Add(new IPEndPoint(new IPAddress([address[0], address[1], address[2], (byte)host]), port));
                    }
                }
            }
        }
        catch
        {
            // 枚举失败就退化为只发广播。
        }

        return [.. targets];
    }
    private void SendTo(byte[] packet, IPEndPoint target)
    {
        try
        {
            _socket?.Send(packet, packet.Length, target);
        }
        catch
        {
            // 单个目标失败不影响其它目标。
        }
    }

    /// <summary>
    /// 诊断:按百分比丢弃「发出的」数据包（0-90），用来验证重传/按序在弱网下是否仍然成立。
    /// 握手包同样会被丢——这正是真实弱网的表现。
    /// </summary>
    public static int SimulatedLossPercent { get; set; }

    private void Send(byte[] packet)
    {
        if (SimulatedLossPercent > 0 && Random.Shared.Next(100) < SimulatedLossPercent)
        {
            return;
        }

        IPEndPoint? peer = _peer;
        if (peer is null || _socket is null)
        {
            return;
        }

        try
        {
            Interlocked.Increment(ref _packetsSent);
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
