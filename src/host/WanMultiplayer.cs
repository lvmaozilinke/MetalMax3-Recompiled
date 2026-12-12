using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NTRModern;

namespace MetalMax3;

/// <summary>
/// 广域网联机(dswan)宿主侧封装。
/// <para>
/// 职责:固定 4MB 主存交给 dswan、把 ARM9 发往 ARM7 的 IPC FIFO word 交给 dswan 转发、
/// 把远端回来的 word 注入 ARM7→ARM9 FIFO、用 dswan 分配的 MAC 覆写固件校准区,
/// 并在主循环里驱动 <c>dswan_mm3_update</c>。
/// </para>
/// <para>
/// 线程模型:dswan 的网络线程会异步回调 FIFO/日志;ARM9 发送拦截器在模拟线程上执行。
/// 所有对 <c>on_arm9_fifo</c> / <c>update</c> / <c>destroy</c> 的访问都用
/// <see cref="s_lock"/> 串行化,IPC 队列本身由运行时的 FifoLock 保护(FIFO 回调只碰后者,
/// 不会与 <see cref="s_lock"/> 形成环)。
/// </para>
/// </summary>
internal static unsafe class WanMultiplayer
{
    /// <summary>默认广域网中继服务器(NAS)。</summary>
    public const string DefaultServerUrl = "http://ffzsws.top:8787";

    /// <summary>默认广域网 UDP 端口。</summary>
    public const ushort DefaultUdpPort = 8788;

    private const string DllName = "dswan";
    private const string ProtocolVersion = "mm3-ntrmodern-1.0";
    private const int MainRamBytes = 0x400000;
    private const int MaxPeerProbe = 4;
    private const long PollIntervalMs = 5;

    /// <summary>dswan 的「无链路」哨兵值(get_peer_link 返回它表示该 peer 未连接)。</summary>
    private const int DswanLinkNone = 0;

    /// <summary>房主最多容纳的客机 peer_id 上界(1..7 为客机槽位)。</summary>
    private const byte MaxGuestPeerId = 7;

    private static readonly object s_lock = new();

    private static IntPtr s_handle;
    private static GCHandle s_pinnedRam;
    private static volatile bool s_active;
    private static bool s_isHost;
    private static string s_serverUrl = DefaultServerUrl;
    private static ushort s_udpPort = DefaultUdpPort;
    private static string s_roomCode = "";
    private static string s_joinCode = "";
    private static long s_lastPollTimestamp;
    private static int s_loggedErrors;

    public static bool IsActive => s_active;

    public static string RoomCode => s_roomCode;

    public static bool IsHost => s_isHost;

    // ------------------------------------------------------------------ P/Invoke (Cdecl)

    [DllImport(DllName, EntryPoint = "dswan_mm3_create", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr dswan_mm3_create(
        byte* serverUrl,
        ushort udpPort,
        byte* version,
        int forceRelay,
        byte* mainRam4mb,
        delegate* unmanaged[Cdecl]<void*, uint, void> fifoCb,
        delegate* unmanaged[Cdecl]<void*, byte*, void> logCb,
        IntPtr user);

    [DllImport(DllName, EntryPoint = "dswan_mm3_destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern void dswan_mm3_destroy(IntPtr handle);

    [DllImport(DllName, EntryPoint = "dswan_mm3_get_mac", CallingConvention = CallingConvention.Cdecl)]
    private static extern void dswan_mm3_get_mac(IntPtr handle, byte* outMac);

    [DllImport(DllName, EntryPoint = "dswan_mm3_host_start", CallingConvention = CallingConvention.Cdecl)]
    private static extern int dswan_mm3_host_start(IntPtr handle);

    [DllImport(DllName, EntryPoint = "dswan_mm3_guest_join", CallingConvention = CallingConvention.Cdecl)]
    private static extern int dswan_mm3_guest_join(IntPtr handle, byte* code);

    [DllImport(DllName, EntryPoint = "dswan_mm3_on_arm9_fifo", CallingConvention = CallingConvention.Cdecl)]
    private static extern int dswan_mm3_on_arm9_fifo(IntPtr handle, uint word);

    [DllImport(DllName, EntryPoint = "dswan_mm3_update", CallingConvention = CallingConvention.Cdecl)]
    private static extern void dswan_mm3_update(IntPtr handle);

    [DllImport(DllName, EntryPoint = "dswan_mm3_get_code", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr dswan_mm3_get_code(IntPtr handle);

    [DllImport(DllName, EntryPoint = "dswan_mm3_get_state", CallingConvention = CallingConvention.Cdecl)]
    private static extern int dswan_mm3_get_state(IntPtr handle);

    [DllImport(DllName, EntryPoint = "dswan_mm3_get_peer_link", CallingConvention = CallingConvention.Cdecl)]
    private static extern int dswan_mm3_get_peer_link(IntPtr handle, byte peerId);

    [DllImport(DllName, EntryPoint = "dswan_mm3_get_peer_rtt", CallingConvention = CallingConvention.Cdecl)]
    private static extern int dswan_mm3_get_peer_rtt(IntPtr handle, byte peerId);

    [DllImport(DllName, EntryPoint = "dswan_mm3_link_name", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr dswan_mm3_link_name(int link);

    [DllImport(DllName, EntryPoint = "dswan_mm3_last_error", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr dswan_mm3_last_error();

    private static readonly object s_logLock = new();
    private static readonly string s_logPath = Path.Combine(AppContext.BaseDirectory, "wan_debug.log");

    private static void WriteLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
        Console.Error.WriteLine("[WAN] " + message);
        try
        {
            lock (s_logLock)
            {
                File.AppendAllText(s_logPath, line + Environment.NewLine);
            }
        }
        catch
        {
            // 日志落盘失败不影响主流程。
        }
    }

    private static string GetLastNativeError()
    {
        try
        {
            IntPtr p = dswan_mm3_last_error();
            return p != IntPtr.Zero ? (Marshal.PtrToStringUTF8(p) ?? "") : "";
        }
        catch
        {
            return "";
        }
    }

    // ------------------------------------------------------------------ Native callbacks

    /// <summary>dswan 收到远端数据时回调:把 word 注入本地 ARM7→ARM9 FIFO。</summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static void OnFifoToArm9(void* user, uint word)
    {
        WanHooks.InjectArm7ToArm9Fifo(word);
    }

    /// <summary>dswan 日志回调:统一走 stderr,避免污染 WinExe 的 stdout。</summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static void OnLog(void* user, byte* msg)
    {
        if (msg is null)
        {
            return;
        }

        string? text = Marshal.PtrToStringUTF8((IntPtr)msg);
        if (!string.IsNullOrEmpty(text))
        {
            WriteLog(text);
        }
    }

    /// <summary>ARM9 发送 IPC FIFO 的拦截器:仅当 dswan 认领(Service 10 WM)时拦截,其余服务正常转发 ARM7。</summary>
    private static bool OnArm9FifoSend(uint word)
    {
        if (!s_active)
        {
            return false;
        }

        lock (s_lock)
        {
            IntPtr handle = s_handle;
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            return dswan_mm3_on_arm9_fifo(handle, word) != 0;
        }
    }

    // ------------------------------------------------------------------ Lifecycle

    /// <summary>
    /// 启动广域网联机。成功时返回 true 并给出房间码;
    /// 失败时返回 false 并通过 <paramref name="error"/> 说明原因。
    /// </summary>
    public static bool Start(
        string serverUrl,
        ushort udpPort,
        bool isHost,
        string? joinCode,
        bool forceRelay,
        out string? roomCode,
        out string? error)
    {
        roomCode = null;
        error = null;

        if (!isHost && string.IsNullOrWhiteSpace(joinCode))
        {
            error = "以客户端身份加入时需要提供房间码(--wan-join <CODE>)。";
            return false;
        }

        // 已经处于联机中(重复点「建房」/ 换服务器重连)时先彻底销毁旧句柄,避免 dswan 重复建房报错。
        if (s_active || s_handle != IntPtr.Zero)
        {
            Console.Error.WriteLine("[WAN] 检测到已有联机会话,先自动断开再重新创建。");
            Shutdown();
        }

        lock (s_lock)
        {
            if (s_handle != IntPtr.Zero)
            {
                roomCode = s_roomCode;
                error = "WAN 联机已在运行。";
                return false;
            }

            string url = string.IsNullOrWhiteSpace(serverUrl) ? DefaultServerUrl : serverUrl.Trim();
            if (!s_pinnedRam.IsAllocated)
            {
                try
                {
                    s_pinnedRam = GCHandle.Alloc(WanHooks.MainRam, GCHandleType.Pinned);
                }
                catch (Exception ex)
                {
                    error = "固定 4MB 主存失败: " + ex.Message;
                    return false;
                }
            }

            IntPtr handle = IntPtr.Zero;
            try
            {
                byte* ram = (byte*)s_pinnedRam.AddrOfPinnedObject();
                if (WanHooks.MainRam.Length != MainRamBytes)
                {
                    error = $"主存大小异常(0x{WanHooks.MainRam.Length:X},期望 0x{MainRamBytes:X})。";
                    ReleasePinnedRam();
                    return false;
                }

                WriteLog($"Start: url={url}, udp={udpPort}, isHost={isHost}, joinCode={joinCode ?? "-"}, forceRelay={forceRelay}");
                handle = CreateHandle(url, udpPort, forceRelay, ram);
                if (handle == IntPtr.Zero)
                {
                    string detail = GetLastNativeError();
                    error = string.IsNullOrEmpty(detail)
                        ? "dswan_mm3_create 返回了空句柄。"
                        : $"初始化失败: {detail}";
                    WriteLog("Start failed: " + error);
                    ReleasePinnedRam();
                    return false;
                }

                byte[] mac = new byte[6];
                fixed (byte* pMac = mac)
                {
                    dswan_mm3_get_mac(handle, pMac);
                }

                WanHooks.SetFirmwareMacAddress(mac);
                WanHooks.Arm9FifoSendInterceptor = OnArm9FifoSend;

                int rc = isHost ? dswan_mm3_host_start(handle) : JoinRoom(handle, joinCode!);
                if (rc < 0)
                {
                    WanHooks.Arm9FifoSendInterceptor = null;
                    dswan_mm3_destroy(handle);
                    ReleasePinnedRam();
                    error = isHost
                        ? $"dswan_mm3_host_start 失败 (rc={rc})。"
                        : $"dswan_mm3_guest_join 失败 (rc={rc})。";
                    return false;
                }

                s_handle = handle;
                s_isHost = isHost;
                s_joinCode = joinCode ?? "";
                s_serverUrl = url;
                s_udpPort = udpPort;
                s_roomCode = GetCode(handle) ?? "";
                s_lastPollTimestamp = Stopwatch.GetTimestamp();
                s_loggedErrors = 0;
                s_active = true;

                roomCode = s_roomCode;
                WriteLog(
                    $"Started: role={(isHost ? "host" : "guest")} code={s_roomCode} " +
                    $"mac={FormatMac(mac)} state={dswan_mm3_get_state(handle)}");
                Console.Error.WriteLine(
                    $"[WAN] started role={(isHost ? "host" : "guest")} server={url} udp={udpPort} " +
                    $"code={s_roomCode} mac={FormatMac(mac)} state={dswan_mm3_get_state(handle)}");
                return true;
            }
            catch (Exception ex)
            {
                if (handle != IntPtr.Zero)
                {
                    WanHooks.Arm9FifoSendInterceptor = null;
                    try
                    {
                        dswan_mm3_destroy(handle);
                    }
                    catch
                    {
                        // 启动阶段已经失败,清理失败不再抛出。
                    }
                }

                ReleasePinnedRam();
                error = "启动 WAN 联机异常: " + ex.Message;
                return false;
            }
        }
    }

    /// <summary>主循环里每轮调用:驱动 dswan 的心跳 / 收发 / 重传(限频 ~200Hz)。</summary>
    public static void Poll()
    {
        if (!s_active)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        long elapsedMs = (now - s_lastPollTimestamp) * 1000L / Stopwatch.Frequency;
        if (elapsedMs < PollIntervalMs)
        {
            return;
        }

        s_lastPollTimestamp = now;

        lock (s_lock)
        {
            IntPtr handle = s_handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            try
            {
                dswan_mm3_update(handle);
            }
            catch (Exception ex)
            {
                if (s_loggedErrors < 8)
                {
                    s_loggedErrors++;
                    Console.Error.WriteLine("[WAN] update 异常: " + ex.Message);
                }
            }
        }
    }

    /// <summary>关闭联机:卸载 FIFO 拦截器、销毁 dswan 句柄并解除主存固定。</summary>
    public static void Shutdown()
    {
        lock (s_lock)
        {
            WanHooks.Arm9FifoSendInterceptor = null;

            IntPtr handle = s_handle;
            s_handle = IntPtr.Zero;
            s_active = false;

            if (handle != IntPtr.Zero)
            {
                try
                {
                    dswan_mm3_destroy(handle);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("[WAN] destroy 异常: " + ex.Message);
                }
            }

            s_roomCode = "";
            s_joinCode = "";
            ReleasePinnedRam();
        }
    }

    /// <summary>一行状态摘要(角色 / 状态码 / 房间码 / 每个 peer 的链路与 RTT)。</summary>
    public static string GetStatusSummary()
    {
        lock (s_lock)
        {
            IntPtr handle = s_handle;
            if (handle == IntPtr.Zero)
            {
                return "WAN: 未连接";
            }

            var sb = new StringBuilder(128);
            sb.Append(s_isHost ? "WAN 房主" : "WAN 客户端")
              .Append(" state=").Append(dswan_mm3_get_state(handle))
              .Append(" code=").Append(GetCode(handle) ?? "-")
              .Append(" server=").Append(s_serverUrl)
              .Append(" udp=").Append(s_udpPort);

            for (byte peer = 0; peer < MaxPeerProbe; peer++)
            {
                int link = dswan_mm3_get_peer_link(handle, peer);
                if (link < 0)
                {
                    continue;
                }

                int rtt = dswan_mm3_get_peer_rtt(handle, peer);
                string? linkName = LinkName(link);
                sb.Append(" | peer").Append(peer).Append('=')
                  .Append(linkName ?? ("link" + link))
                  .Append(" rtt=").Append(rtt).Append("ms");
            }

            return sb.ToString();
        }
    }

    /// <summary>
    /// 结构化只读状态快照(供 UI 遥测使用,不做任何字符串拼接分配之外的工作)。
    /// <para>
    /// 未激活:<c>active=0, peerCount=0, rttMs=-1, code="", link="NONE"</c>。
    /// 激活时:<c>active = IsHost ? 1 : 2</c>,<c>code = RoomCode</c>。
    /// Guest 查 peer_id=0;Host 遍历 peer_id=1..7 统计在线客机,取第一个在线客机的 link/rtt,
    /// 无客机时返回 <c>link="WAITING", rtt=-1</c>。
    /// </para>
    /// </summary>
    public static void GetTelemetry(
        out int active,
        out int peerCount,
        out int rttMs,
        out string code,
        out string link)
    {
        active = 0;
        peerCount = 0;
        rttMs = -1;
        code = "";
        link = "NONE";

        lock (s_lock)
        {
            IntPtr handle = s_handle;
            if (handle == IntPtr.Zero || !s_active)
            {
                return;
            }

            active = s_isHost ? 1 : 2;
            code = s_roomCode;

            if (!s_isHost)
            {
                int guestLink = dswan_mm3_get_peer_link(handle, 0);
                if (guestLink > DswanLinkNone)
                {
                    peerCount = 1;
                    link = LinkName(guestLink) ?? "UNKNOWN";
                    int guestRtt = dswan_mm3_get_peer_rtt(handle, 0);
                    rttMs = guestRtt >= 0 ? guestRtt : 0;
                }

                return;
            }

            link = "WAITING";
            for (byte peer = 1; peer <= MaxGuestPeerId; peer++)
            {
                int guestLink = dswan_mm3_get_peer_link(handle, peer);
                if (guestLink <= DswanLinkNone)
                {
                    continue;
                }

                peerCount++;
                if (peerCount == 1)
                {
                    link = LinkName(guestLink) ?? "UNKNOWN";
                    int peerRtt = dswan_mm3_get_peer_rtt(handle, peer);
                    rttMs = peerRtt >= 0 ? peerRtt : 0;
                }
            }
        }
    }

    // ------------------------------------------------------------------ Helpers

    private static IntPtr CreateHandle(string serverUrl, ushort udpPort, bool forceRelay, byte* mainRam)
    {
        IntPtr urlPtr = Marshal.StringToCoTaskMemUTF8(serverUrl);
        IntPtr versionPtr = Marshal.StringToCoTaskMemUTF8(ProtocolVersion);
        try
        {
            return dswan_mm3_create(
                (byte*)urlPtr,
                udpPort,
                (byte*)versionPtr,
                forceRelay ? 1 : 0,
                mainRam,
                &OnFifoToArm9,
                &OnLog,
                IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeCoTaskMem(urlPtr);
            Marshal.FreeCoTaskMem(versionPtr);
        }
    }

    private static int JoinRoom(IntPtr handle, string joinCode)
    {
        IntPtr codePtr = Marshal.StringToCoTaskMemUTF8(joinCode.Trim());
        try
        {
            return dswan_mm3_guest_join(handle, (byte*)codePtr);
        }
        finally
        {
            Marshal.FreeCoTaskMem(codePtr);
        }
    }

    private static string? GetCode(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        IntPtr ptr = dswan_mm3_get_code(handle);
        return ptr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(ptr);
    }

    private static string? LinkName(int link)
    {
        IntPtr ptr = dswan_mm3_link_name(link);
        return ptr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(ptr);
    }

    private static void ReleasePinnedRam()
    {
        if (s_pinnedRam.IsAllocated)
        {
            s_pinnedRam.Free();
        }

        s_pinnedRam = default;
    }

    private static string FormatMac(ReadOnlySpan<byte> mac) =>
        $"{mac[0]:X2}:{mac[1]:X2}:{mac[2]:X2}:{mac[3]:X2}:{mac[4]:X2}:{mac[5]:X2}";
}
