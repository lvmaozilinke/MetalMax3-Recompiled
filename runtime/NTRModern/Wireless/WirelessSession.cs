namespace NTRModern.Wireless;

/// <summary>
/// 把 <see cref="UdpWirelessLink"/> 接到模拟器的 IPC FIFO 接缝上。
/// <para>
/// 接法与原来 dswan 的语义一致：ARM9 发往 ARM7 的 word 被拦截后送给对端（本地 ARM7 因此看不到它，
/// 避免本端固件在"没有对手"的状态下自行应答）；对端送来的 word 直接注入 ARM7→ARM9 FIFO。
/// </para>
/// <para>
/// 重要局限：这只是"把 word 可靠送到对端"。DS 无线握手/帧同步的**语义**（哪些 word 该转发、哪些该由
/// 本端固件合成、时序如何对齐）还需要真实的握手抓包（见 docs/WAN_CROSS_PLATFORM_PLAN.md M1）。
/// 因此本会话默认关闭，打开后能不能真的开一局取决于那一步。
/// </para>
/// </summary>
public static class WirelessSession
{
    private static UdpWirelessLink? s_link;

    /// <summary>
    /// 无线协议适配层。默认直通；抓包逆出语义后替换成实现真实握手/帧同步的版本即可。
    /// </summary>
    public static IWirelessProtocol Protocol { get; set; } = new PassThroughProtocol();

    private static long s_frameIndex;
    private static bool s_isHost;
    private static long s_sent;
    private static long s_received;

    public static bool Active => s_link is not null;

    public static bool IsHost => s_isHost;

    public static string RoomCode => s_link?.RoomCode ?? "";

    public static bool Connected => s_link?.Connected ?? false;

    public static int RoundTripMs => s_link?.RoundTripMs ?? 0;

    public static long WordsSent => Interlocked.Read(ref s_sent);

    public static long WordsReceived => Interlocked.Read(ref s_received);

    /// <summary>
    /// 链路类型标签，供 HUD 显示。局域网/私网地址记 LAN_DIRECT，公网或组网工具地址记 P2P_DIRECT，
    /// 未连接记 PROBING（与 overlay.cpp 的 wan_link_label 约定一致）。
    /// </summary>
    public static string LinkKind
    {
        get
        {
            UdpWirelessLink? link = s_link;
            if (link is null)
            {
                return "NONE";
            }

            if (!link.Connected)
            {
                return "PROBING";
            }

            return link.IsPeerPrivate ? "LAN_DIRECT" : "P2P_DIRECT";
        }
    }
    public static string State =>
        s_link is null ? "停止" : (s_link.Connected ? "已连接" : "连接中");

    public static bool Start(string hostAddress, int port, string roomCode, bool isHost, out string? error)
    {
        error = null;
        if (s_link is not null)
        {
            error = "link already running";
            return false;
        }

        var link = new UdpWirelessLink();
        link.ChatReceived += text => ChatReceived?.Invoke(text);

        link.WordReceived += word =>
        {
            Interlocked.Increment(ref s_received);

            // 文件帧优先:命中则不注入 FIFO（共享存档等控制数据）。
            if (s_fileReceiver.Feed(word) is { } file)
            {
                FileReceived?.Invoke(file);
                return;
            }

            Protocol.OnRemoteWord(word, WanHooks.InjectArm7ToArm9Fifo);
        };

        if (!link.Start(hostAddress, port, roomCode, isHost, out error))
        {
            link.Dispose();
            return false;
        }

        s_isHost = isHost;
        s_link = link;
        Interlocked.Exchange(ref s_sent, 0);
        Interlocked.Exchange(ref s_received, 0);

        // 拦截 ARM9→ARM7 的 word:转给对端,并消费掉(本地 ARM7 不应在没有对手时自行应答)。
        WanHooks.Arm9FifoSendInterceptor = word =>
        {
            Interlocked.Increment(ref s_sent);
            return Protocol.OnLocalWord(word, link.SendWord);
        };

        return true;
    }

    /// <summary>Called once per emulated frame so a protocol can drive its own pacing.</summary>
    /// <summary>诊断透出:已发送包数 / HELLO 次数。</summary>
    public static long DebugPacketsSent => s_link?.PacketsSent ?? 0;

    public static long DebugHelloSent => s_link?.HelloSent ?? 0;

    /// <summary>收到对端聊天文本。</summary>
    public static event Action<string>? ChatReceived;

    /// <summary>发送一条聊天文本（先看有没有会话）。</summary>
    public static bool SendChat(string text)
    {
        UdpWirelessLink? link = s_link;
        if (link is null || !link.Connected || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        link.SendChat(text);
        return true;
    }
    public static void OnFrame()
    {
        if (s_link is not null)
        {
            Protocol.OnFrame(++s_frameIndex);
        }
    }

    private static readonly WirelessFileTransfer s_fileReceiver = new();

    /// <summary>收到对端发来的文件（目前用于共享存档）。参数是完整字节。</summary>
    public static event Action<byte[]>? FileReceived;

    /// <summary>把一段字节通过可靠 word 流发给对端。</summary>
    public static bool SendFile(byte[] data)
    {
        UdpWirelessLink? link = s_link;
        if (link is null || !link.Connected || data.Length == 0)
        {
            return false;
        }

        WirelessFileTransfer.Send(data, link.SendWord);
        return true;
    }
    /// <summary>当前协议适配层（null = 还没开会话）。诊断/取证用。</summary>
    public static IWirelessProtocol CurrentProtocol => Protocol;

    /// <summary>装一个协议适配层（不动传输层）。用于把 WM 解码器接到 FIFO 取证路径上。</summary>
    public static void InstallProtocol(IWirelessProtocol protocol) => Protocol = protocol;
    public static void Stop()
    {
        WanHooks.Arm9FifoSendInterceptor = null;
        UdpWirelessLink? link = s_link;
        s_link = null;
        link?.Dispose();
    }
}
