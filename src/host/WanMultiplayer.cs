using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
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
    /// <summary>默认广域网中继服务器(公网入口, 2026-12 起走 HTTPS: https://mm3.ffzsws.top:2053)。</summary>
    public const string DefaultServerUrl = "https://mm3.ffzsws.top:2053";

    /// <summary>2026-12 之前的旧公网默认地址(旧 IPv6 直连入口, 已下线)。旧配置里存有这个值时自动迁移到 <see cref="DefaultServerUrl"/>。</summary>
    public const string LegacyDefaultServerUrl = "http://ffzsws.top:8787";

    /// <summary>
    /// 把已下线的旧默认服务器地址迁移到当前默认地址; 空值回落默认; 其它自定义地址 (含局域网 / 本机预设) 原样保留。
    /// </summary>
    public static string MigrateLegacyServerUrl(string? url)
    {
        string trimmed = (url ?? "").Trim();
        if (trimmed.Length == 0)
        {
            return DefaultServerUrl;
        }
        if (string.Equals(trimmed.TrimEnd('/'), LegacyDefaultServerUrl, StringComparison.OrdinalIgnoreCase))
        {
            return DefaultServerUrl;
        }
        return trimmed;
    }

    /// <summary>默认广域网 UDP 端口。</summary>
    public const ushort DefaultUdpPort = 8788;

    /// <summary>默认联机昵称。</summary>
    public const string DefaultNickname = "猎人";

    /// <summary>单条聊天正文的最大字符数(超出部分截断,避免超长包影响中继)。</summary>
    private const int ChatMaxChars = 255;

    /// <summary>网络线程待派发的聊天消息上限:超过则丢弃最旧的,保证内存与延迟有界。</summary>
    private const int ChatQueueLimit = 64;

    private const string DllName = "dswan";
    private const string ProtocolVersion = "mm3-ntrmodern-1.0";
    private const int MainRamBytes = 0x400000;
    private const int MaxPeerProbe = 4;
    private const long PollIntervalMs = 5;

    /// <summary>dswan 的「无链路」哨兵值(get_peer_link 返回它表示该 peer 未连接)。</summary>
    private const int DswanLinkNone = 0;

    /// <summary>房主最多容纳的客机 peer_id 上界(1..7 为客机槽位)。</summary>
    private const byte MaxGuestPeerId = 7;

    /// <summary>dswan 的会话状态哨兵:<c>dswan_mm3_get_state()</c> 返回它表示链路已进入错误/断开态。</summary>
    private const int DswanStateError = 3;

    /// <summary>双端断开事件类型:<c>WM_EV_HOST_LEFT</c> —— 房主离开房间,客机应自动断开。</summary>
    public const int EvHostLeft = 1;

    /// <summary>双端断开事件类型:<c>WM_EV_GUEST_LEFT</c> —— 客机离开房间。</summary>
    public const int EvGuestLeft = 2;

    /// <summary>双端断开事件类型:<c>WM_EV_GUEST_JOINED</c> —— 客机加入房间。</summary>
    public const int EvGuestJoined = 3;

    /// <summary>客机侧链路首次连上房主。</summary>
    public const int EvConnectedToHost = 4;

    /// <summary>房间控制消息前缀（复用 WM_CHAN_CHAT 通道，不进入可见聊天列表）。</summary>
    private const string ControlPrefix = "__MM3_SYS__:";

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

    /// <summary>
    /// 聊天消息队列:dswan 网络线程入队、UI 线程(主循环)<see cref="DrainChatMessages"/> 出队,
    /// 保证任何 RmlUi 调用都只发生在 UI 线程上。
    /// </summary>
    private static readonly ConcurrentQueue<(string Sender, string Text)> s_chatQueue = new();

    /// <summary>内部控制消息队列（JOIN/WELCOME/LEAVE/START），仅在 UI 线程消费。</summary>
    private static readonly ConcurrentQueue<(string Sender, string Payload)> s_controlQueue = new();

    /// <summary>
    /// 双端断开事件队列:<c>dswan</c> 网络线程的事件回调只入队,UI 线程(主循环)通过
    /// <see cref="TryDequeueEvent"/> 出队后再调用 Toast,保证任何 RmlUi 调用都只发生在 UI 线程上。
    /// </summary>
    private static readonly ConcurrentQueue<(int EventType, byte PeerId)> s_eventQueue = new();

    /// <summary>心跳兜底:客机侧是否已报告过连上房主。</summary>
    private static bool s_guestConnectedToHost;

    /// <summary>最近一次分配的 6 字节 MAC（重开模拟器进对战模式时重新写入主存）。</summary>
    private static byte[]? s_lastMac;

    /// <summary>心跳兜底:本次会话是否已经报告过「房主已离开」(去重,只触发一次)。</summary>
    private static bool s_hostLeftReported;

    /// <summary>心跳兜底:本次会话是否已经报告过「客机已离开」(去重,客机重新加入后复位)。</summary>
    private static bool s_guestLeftReported;

    /// <summary>心跳兜底:上一轮 Poll 观察到的房主侧在线客机数量。</summary>
    private static int s_lastPeerCount;

    /// <summary>原生事件回调是否注册成功(旧版 dswan.dll 可能没有该导出,此时只靠心跳兜底)。</summary>
    private static bool s_eventCallbackRegistered;

    public static bool IsActive => s_active;

    public static string RoomCode => s_roomCode;

    public static bool IsHost => s_isHost;

    // ------------------------------------------------------------------ Server health probe

    private static readonly System.Net.Http.HttpClient s_healthHttp = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static volatile int s_serverOnline; // 0=checking, 1=online, -1=offline
    private static volatile int s_serverPingMs = -1;
    private static int s_healthProbeInFlight;
    private static long s_lastHealthProbeTicks;
    private static string s_lastHealthProbeUrl = "";

    public static void ProbeServerHealth(string? serverUrl, bool force = false)
    {
        string url = MigrateLegacyServerUrl(serverUrl);
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "http://" + url;
        }

        long now = Stopwatch.GetTimestamp();
        if (!force
            && string.Equals(url, s_lastHealthProbeUrl, StringComparison.OrdinalIgnoreCase)
            && (now - Volatile.Read(ref s_lastHealthProbeTicks)) < Stopwatch.Frequency * 15L)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref s_healthProbeInFlight, 1, 0) != 0)
        {
            return;
        }

        bool urlChanged = !string.Equals(url, s_lastHealthProbeUrl, StringComparison.OrdinalIgnoreCase);
        if (urlChanged || force)
        {
            s_serverOnline = 0;
            s_serverPingMs = -1;
        }

        s_lastHealthProbeUrl = url;
        Volatile.Write(ref s_lastHealthProbeTicks, now);
        string healthUrl = url.TrimEnd('/') + "/health";

        Task.Run(() =>
        {
            int prev = s_serverOnline;
            try
            {
                var sw = Stopwatch.StartNew();
                using var resp = s_healthHttp.GetAsync(healthUrl).GetAwaiter().GetResult();
                sw.Stop();
                if (resp.IsSuccessStatusCode)
                {
                    int ping = (int)Math.Clamp(sw.ElapsedMilliseconds, 0, 99999);
                    s_serverOnline = 1;
                    s_serverPingMs = ping;
                    if (prev != 1)
                    {
                        WriteLog($"server health: ONLINE ({ping}ms) {healthUrl}");
                    }
                }
                else
                {
                    s_serverOnline = -1;
                    s_serverPingMs = -1;
                    if (prev != -1)
                    {
                        WriteLog($"server health: OFFLINE (HTTP {(int)resp.StatusCode}) {healthUrl}");
                    }
                }
            }
            catch (Exception ex)
            {
                s_serverOnline = -1;
                s_serverPingMs = -1;
                if (prev != -1)
                {
                    WriteLog($"server health: OFFLINE ({ex.Message}) {healthUrl}");
                }
            }
            finally
            {
                Volatile.Write(ref s_lastHealthProbeTicks, Stopwatch.GetTimestamp());
                Volatile.Write(ref s_healthProbeInFlight, 0);
            }
        });
    }

    public static void GetServerHealth(out int onlineState, out int pingMs)
    {
        onlineState = s_serverOnline;
        pingMs = s_serverPingMs;
    }

    // ------------------------------------------------------------------ Lobby rooms & room meta API

    internal sealed record WanLobbyRoom(
        string Code,
        string Name,
        string Mode,
        string ModeLabel,
        string ModeRule,
        string Rules,
        string HostName,
        bool HostReady,
        string HostSave,
        string GuestName,
        bool GuestReady,
        string GuestSave,
        string DsState,
        int Players,
        int MaxPlayers,
        bool IsPublic,
        bool IsFull,
        int AgeSeconds);

    private static readonly object s_lobbyLock = new();
    private static WanLobbyRoom[] s_lobbyRooms = [];
    private static int s_lobbyRevision;
    private static int s_lobbyDirty;
    private static int s_lobbyFetchInFlight;
    private static long s_lastLobbyFetchTicks;
    private static int s_lastRoomEventSeq;
    private static string s_localNickname = "";

    public static void SetLocalNickname(string? nickname)
    {
        s_localNickname = string.IsNullOrWhiteSpace(nickname) ? DefaultNickname : nickname.Trim();
    }

    private static string NormalizeHttpBase(string? serverUrl)
    {
        string url = MigrateLegacyServerUrl(serverUrl);
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "http://" + url;
        }
        return url.TrimEnd('/');
    }

    public static void FetchLobbyRooms(string? serverUrl, bool force = false)
    {
        string baseUrl = NormalizeHttpBase(serverUrl);
        long now = Stopwatch.GetTimestamp();
        if (!force && (now - Volatile.Read(ref s_lastLobbyFetchTicks)) < (Stopwatch.Frequency * 6L) / 5L)
        {
            return;
        }
        if (Interlocked.CompareExchange(ref s_lobbyFetchInFlight, 1, 0) != 0)
        {
            return;
        }
        Volatile.Write(ref s_lastLobbyFetchTicks, now);
        string lobbyUrl = baseUrl + "/api/lobby";

        Task.Run(() =>
        {
            try
            {
                using var resp = s_healthHttp.GetAsync(lobbyUrl).GetAwaiter().GetResult();
                if (!resp.IsSuccessStatusCode)
                {
                    WriteLog($"lobby fetch failed: HTTP {(int)resp.StatusCode} {lobbyUrl}");
                    return;
                }
                string json = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("rooms", out var roomsEl)
                    || roomsEl.ValueKind != System.Text.Json.JsonValueKind.Array)
                {
                    return;
                }

                var list = new List<WanLobbyRoom>();
                foreach (var r in roomsEl.EnumerateArray())
                {
                    string code = r.TryGetProperty("code", out var pCode) ? (pCode.GetString() ?? "") : "";
                    if (code.Length == 0) continue;
                    string name = r.TryGetProperty("name", out var pName) ? (pName.GetString() ?? "Room") : "Room";
                    string mode = r.TryGetProperty("mode", out var pMode) ? (pMode.GetString() ?? "free") : "free";
                    string modeLabel = r.TryGetProperty("modeShortLabel", out var pMs) ? (pMs.GetString() ?? "") : "";
                    if (modeLabel.Length == 0)
                    {
                        modeLabel = r.TryGetProperty("modeLabel", out var pMl) ? (pMl.GetString() ?? WanModeValidator.GetModeLabel(mode)) : WanModeValidator.GetModeLabel(mode);
                    }
                    string modeRule = r.TryGetProperty("ruleSummary", out var pRs) ? (pRs.GetString() ?? "") : "";
                    if (modeRule.Length == 0)
                    {
                        modeRule = r.TryGetProperty("modeRule", out var pMr) ? (pMr.GetString() ?? "") : "";
                    }
                    string rules = r.TryGetProperty("rules", out var pRules) ? (pRules.GetString() ?? "") : "";
                    string hostName = r.TryGetProperty("hostName", out var pHn) ? (pHn.GetString() ?? "") : "";
                    bool hostReady = r.TryGetProperty("hostReady", out var pHr) && pHr.ValueKind == System.Text.Json.JsonValueKind.True;
                    string hostSave = r.TryGetProperty("hostSave", out var pHs) ? (pHs.GetString() ?? "") : "";
                    string guestName = r.TryGetProperty("guestName", out var pGn) ? (pGn.GetString() ?? "") : "";
                    bool guestReady = r.TryGetProperty("guestReady", out var pGr) && pGr.ValueKind == System.Text.Json.JsonValueKind.True;
                    string guestSave = r.TryGetProperty("guestSave", out var pGs) ? (pGs.GetString() ?? "") : "";
                    string dsState = r.TryGetProperty("dsState", out var pDs) ? (pDs.GetString() ?? "lobby") : "lobby";
                    int players = r.TryGetProperty("players", out var pPl) && pPl.TryGetInt32(out int pv) ? pv : 1;
                    int maxPlayers = r.TryGetProperty("maxPlayers", out var pMp) && pMp.TryGetInt32(out int mv) ? mv : 8;
                    bool isPublic = r.TryGetProperty("isPublic", out var pPub) && pPub.ValueKind == System.Text.Json.JsonValueKind.True;
                    bool isFull = r.TryGetProperty("status", out var pSt) && string.Equals(pSt.GetString(), "full", StringComparison.OrdinalIgnoreCase);
                    int age = r.TryGetProperty("ageSeconds", out var pAge) && pAge.TryGetInt32(out int av) ? av : 0;
                    list.Add(new WanLobbyRoom(
                        code, name, mode, modeLabel, modeRule, rules,
                        hostName, hostReady, hostSave,
                        guestName, guestReady, guestSave,
                        dsState, players, maxPlayers, isPublic, isFull, age));

                    // 处理当前所在房间的实时大厅信令事件（解决 DS WM 连接前 dswan_mm3_send_chat 不可用）
                    if (s_active && !string.IsNullOrEmpty(s_roomCode)
                        && string.Equals(code, s_roomCode, StringComparison.OrdinalIgnoreCase)
                        && r.TryGetProperty("events", out var eventsEl)
                        && eventsEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        ProcessRoomEvents(eventsEl);
                    }
                }

                bool changed;
                lock (s_lobbyLock)
                {
                    changed = s_lobbyRevision == 0 || !AreLobbyRoomsEquivalent(s_lobbyRooms, list);
                    if (changed)
                    {
                        s_lobbyRooms = [.. list];
                        s_lobbyRevision++;
                        Volatile.Write(ref s_lobbyDirty, 1);
                    }
                }
                if (changed)
                {
                    WriteLog($"lobby updated: {list.Count} room(s) from {lobbyUrl}");
                }
            }
            catch (Exception ex)
            {
                WriteLog($"lobby fetch error: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref s_lastLobbyFetchTicks, Stopwatch.GetTimestamp());
                Volatile.Write(ref s_lobbyFetchInFlight, 0);
            }
        });
    }

    private static bool AreLobbyRoomsEquivalent(WanLobbyRoom[] prev, List<WanLobbyRoom> next)
    {
        if (prev.Length != next.Count)
        {
            return false;
        }

        for (int i = 0; i < prev.Length; i++)
        {
            var a = prev[i];
            var b = next[i];
            if (a.Code != b.Code
                || a.Name != b.Name
                || a.Mode != b.Mode
                || a.ModeLabel != b.ModeLabel
                || a.ModeRule != b.ModeRule
                || a.HostName != b.HostName
                || a.HostReady != b.HostReady
                || a.HostSave != b.HostSave
                || a.GuestName != b.GuestName
                || a.GuestReady != b.GuestReady
                || a.GuestSave != b.GuestSave
                || a.DsState != b.DsState
                || a.Players != b.Players
                || a.MaxPlayers != b.MaxPlayers
                || a.IsPublic != b.IsPublic
                || a.IsFull != b.IsFull)
            {
                return false;
            }
        }

        return true;
    }

    public static bool TryGetActiveRoomSnapshot(out WanLobbyRoom? room)
    {
        room = null;
        string code = s_roomCode;
        if (!s_active || string.IsNullOrEmpty(code)) return false;
        lock (s_lobbyLock)
        {
            for (int i = 0; i < s_lobbyRooms.Length; i++)
            {
                if (string.Equals(s_lobbyRooms[i].Code, code, StringComparison.OrdinalIgnoreCase))
                {
                    room = s_lobbyRooms[i];
                    return true;
                }
            }
        }
        return false;
    }

    public static bool TryConsumeLobbyRooms(out WanLobbyRoom[] rooms, out int revision)
    {
        if (Interlocked.Exchange(ref s_lobbyDirty, 0) == 0)
        {
            rooms = [];
            revision = 0;
            return false;
        }
        lock (s_lobbyLock)
        {
            rooms = s_lobbyRooms;
            revision = s_lobbyRevision;
            return true;
        }
    }

    public static void UpdateRoomMetaAsync(
        string? serverUrl,
        string code,
        string mode,
        string hostName,
        string roomName,
        bool isPublic,
        string? ruleSummary = null,
        string? rules = null)
    {
        if (string.IsNullOrWhiteSpace(code)) return;
        string baseUrl = NormalizeHttpBase(serverUrl);
        string q =
            $"code={Uri.EscapeDataString(code.Trim())}" +
            $"&mode={Uri.EscapeDataString(WanModeValidator.NormalizeMode(mode))}" +
            $"&host={Uri.EscapeDataString((hostName ?? "").Trim())}" +
            $"&name={Uri.EscapeDataString((roomName ?? "").Trim())}" +
            $"&public={(isPublic ? "1" : "0")}";
        if (!string.IsNullOrWhiteSpace(ruleSummary))
        {
            q += $"&ruleSummary={Uri.EscapeDataString(ruleSummary.Trim())}";
        }
        if (!string.IsNullOrWhiteSpace(rules))
        {
            q += $"&rules={Uri.EscapeDataString(rules.Trim())}";
        }
        string url = $"{baseUrl}/api/room/meta?{q}";
        Task.Run(() =>
        {
            try
            {
                using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, url);
                using var resp = s_healthHttp.SendAsync(req).GetAwaiter().GetResult();
                WriteLog($"room meta update ({code}, mode={mode}): HTTP {(int)resp.StatusCode}");
            }
            catch (Exception ex)
            {
                WriteLog($"room meta update error ({code}): {ex.Message}");
            }
        });
    }

    public static void PostRoomSignalAsync(
        string? serverUrl,
        string code,
        string action,
        string sender,
        string? text = null,
        string? rules = null,
        string? ruleSummary = null)
    {
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(action)) return;
        if (!string.IsNullOrWhiteSpace(sender)) s_localNickname = sender.Trim();
        string baseUrl = NormalizeHttpBase(serverUrl);
        string q =
            $"code={Uri.EscapeDataString(code.Trim())}" +
            $"&action={Uri.EscapeDataString(action.Trim())}" +
            $"&sender={Uri.EscapeDataString((sender ?? DefaultNickname).Trim())}";
        if (!string.IsNullOrWhiteSpace(text)) q += $"&text={Uri.EscapeDataString(text.Trim())}";
        if (!string.IsNullOrWhiteSpace(rules)) q += $"&rules={Uri.EscapeDataString(rules.Trim())}";
        if (!string.IsNullOrWhiteSpace(ruleSummary)) q += $"&ruleSummary={Uri.EscapeDataString(ruleSummary.Trim())}";
        string url = $"{baseUrl}/api/room/signal?{q}";
        Task.Run(() =>
        {
            try
            {
                using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, url);
                using var resp = s_healthHttp.SendAsync(req).GetAwaiter().GetResult();
                WriteLog($"room signal ({code}, {action}): HTTP {(int)resp.StatusCode}");
            }
            catch (Exception ex)
            {
                WriteLog($"room signal error ({code}, {action}): {ex.Message}");
            }
        });
    }

    private static void ProcessRoomEvents(System.Text.Json.JsonElement eventsEl)
    {
        int maxSeq = Volatile.Read(ref s_lastRoomEventSeq);
        foreach (var ev in eventsEl.EnumerateArray())
        {
            int seq = ev.TryGetProperty("seq", out var pSeq) && pSeq.TryGetInt32(out int sv) ? sv : 0;
            if (seq <= Volatile.Read(ref s_lastRoomEventSeq)) continue;
            if (seq > maxSeq) maxSeq = seq;

            string type = ev.TryGetProperty("type", out var pType) ? (pType.GetString() ?? "") : "";
            string sender = ev.TryGetProperty("sender", out var pSender) ? (pSender.GetString() ?? "") : "";
            string text = ev.TryGetProperty("text", out var pText) ? (pText.GetString() ?? "") : "";

            // 忽略本机自己发出的信令事件
            if (!string.IsNullOrEmpty(s_localNickname)
                && string.Equals(sender, s_localNickname, StringComparison.Ordinal))
            {
                continue;
            }

            if (type == "join")
            {
                s_controlQueue.Enqueue((sender, $"JOIN|{sender}"));
            }
            else if (type == "ready")
            {
                s_controlQueue.Enqueue((sender, $"READY|{sender}|1"));
            }
            else if (type == "unready")
            {
                s_controlQueue.Enqueue((sender, $"UNREADY|{sender}|0"));
            }
            else if (type == "leave")
            {
                s_controlQueue.Enqueue((sender, $"LEAVE|{sender}"));
            }
            else if (type == "ds_open")
            {
                s_controlQueue.Enqueue((sender, $"DS_OPEN|{text}"));
            }
            else if (type == "chat" && text.Length > 0)
            {
                while (s_chatQueue.Count >= ChatQueueLimit && s_chatQueue.TryDequeue(out _))
                {
                }
                s_chatQueue.Enqueue((sender, text));
            }
        }
        if (maxSeq > Volatile.Read(ref s_lastRoomEventSeq))
        {
            Volatile.Write(ref s_lastRoomEventSeq, maxSeq);
        }
    }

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

    /// <summary>
    /// 仅 Android 版 libdswan.so 导出: 注册托管层 HTTP 实现, 用于 https:// 信令
    /// (C 侧内置 BSD HTTP 客户端只支持 http://)。<paramref name="fn"/> 是与
    /// <c>dswan_http_request</c> 同签名的 C 函数指针。
    /// </summary>
    [DllImport(DllName, EntryPoint = "dswan_mm3_set_http_hook", CallingConvention = CallingConvention.Cdecl)]
    private static extern void dswan_mm3_set_http_hook(IntPtr fn);

    /// <summary>
    /// 注册聊天回调。回调在 dswan 的网络线程上执行,实现里只做入队,
    /// 绝不在该线程触碰 RmlUi(<see cref="UiBridge"/>),由 UI 线程 <see cref="DrainChatMessages"/> 派发。
    /// </summary>
    [DllImport(DllName, EntryPoint = "dswan_mm3_set_chat_cb", CallingConvention = CallingConvention.Cdecl)]
    private static extern void dswan_mm3_set_chat_cb(
        IntPtr handle,
        delegate* unmanaged[Cdecl]<void*, byte, byte*, byte*, void> cb,
        IntPtr user);

    /// <summary>发送一条聊天消息(senderName / text 均为 UTF-8 NUL 结尾;返回 &lt;0 表示失败)。</summary>
    [DllImport(DllName, EntryPoint = "dswan_mm3_send_chat", CallingConvention = CallingConvention.Cdecl)]
    private static extern int dswan_mm3_send_chat(IntPtr handle, byte* senderName, byte* text);

    /// <summary>
    /// 注册双端断开事件回调。<paramref name="cb"/> 在 dswan 的网络线程上执行,
    /// 实现里只做入队,绝不在该线程触碰 RmlUi(<see cref="UiBridge"/>)。
    /// </summary>
    [DllImport(DllName, EntryPoint = "dswan_mm3_set_event_cb", CallingConvention = CallingConvention.Cdecl)]
    private static extern void dswan_mm3_set_event_cb(
        IntPtr handle,
        delegate* unmanaged[Cdecl]<void*, int, byte, void> cb,
        IntPtr user);

    /// <summary>
    /// 统一联机日志入口:日志系统已初始化时全部收敛到 <c>log/mm3_*.log</c>(分类 <c>WAN</c>),
    /// 既不再散落根目录 <c>wan_debug.log</c>,也不再写 <c>Console.Error</c> ——
    /// 后者会被 <see cref="GameLogger"/> 的 <c>TeeTextWriter</c> 再记一遍,造成双重输出。
    /// 未初始化时(理论上只在极早期调用)回退到 stderr。
    /// </summary>
    private static void WriteLog(string message)
    {
        if (GameLogger.IsInitialized)
        {
            GameLogger.Info("WAN", message);
            return;
        }

        Console.Error.WriteLine("[WAN] " + message);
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

    /// <summary>
    /// dswan 聊天回调(网络线程):只做 UTF-8 解码 + 入队,绝不在此线程调用任何 RmlUi / UI 接口。
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static void OnChat(void* user, byte peerId, byte* senderName, byte* text)
    {
        try
        {
            string body = ReadUtf8(text);
            if (body.Length == 0)
            {
                return;
            }

            string sender = ReadUtf8(senderName);
            if (sender.Length == 0)
            {
                sender = $"玩家{peerId + 1}";
            }

            if (body.StartsWith(ControlPrefix, StringComparison.Ordinal))
            {
                string payload = body[ControlPrefix.Length..];
                while (s_controlQueue.Count >= ChatQueueLimit && s_controlQueue.TryDequeue(out _))
                {
                }
                s_controlQueue.Enqueue((sender, payload));
                return;
            }

            // 有界队列:爆量时丢弃最旧的,保证内存与显示延迟可控。
            while (s_chatQueue.Count >= ChatQueueLimit && s_chatQueue.TryDequeue(out _))
            {
            }

            s_chatQueue.Enqueue((sender, body));
        }
        catch
        {
            // 回调线程不允许抛异常穿透到原生代码。
        }
    }

    /// <summary>
    /// dswan 双端断开事件回调(网络线程):只做入队,绝不在此线程调用任何 RmlUi / UI 接口。
    /// <para>事件类型:<c>1=WM_EV_HOST_LEFT</c>、<c>2=WM_EV_GUEST_LEFT</c>、<c>3=WM_EV_GUEST_JOINED</c>。</para>
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static void OnEvent(void* user, int eventType, byte peerId)
    {
        try
        {
            if (eventType is < EvHostLeft or > EvGuestJoined)
            {
                return;
            }

            EnqueueEvent(eventType, peerId);
        }
        catch
        {
            // 回调线程不允许抛异常穿透到原生代码。
        }
    }

    /// <summary>
    /// 把一条事件放入 UI 线程待消费队列(有界:超过上限丢弃最旧的,避免原生回调侧堆积)。
    /// </summary>
    private static void EnqueueEvent(int eventType, byte peerId)
    {
        while (s_eventQueue.Count >= ChatQueueLimit && s_eventQueue.TryDequeue(out _))
        {
        }

        s_eventQueue.Enqueue((eventType, peerId));
    }

    /// <summary>
    /// UI 线程(主循环)取出一条待处理的双端断开事件;队列空时返回 false。
    /// <para>
    /// 消费方必须只在 UI 线程调用,且 <see cref="EvHostLeft"/> 要先执行 <see cref="Shutdown"/> 再弹 Toast。
    /// </para>
    /// </summary>
    public static bool TryDequeueEvent(out int eventType, out byte peerId)
    {
        if (s_eventQueue.TryDequeue(out var item))
        {
            eventType = item.EventType;
            peerId = item.PeerId;
            return true;
        }

        eventType = 0;
        peerId = 0;
        return false;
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

#if ANDROID
    // ------------------------------------------------------------------ Android HTTPS 信令钩子
    //
    // Android 版 libdswan.so 内置的 BSD HTTP 客户端只支持 http://, 而新的默认服务器是
    // https://mm3.ffzsws.top:2053。这里用 .NET 的 HttpClient 实现一个与 dswan_http_request
    // 同签名的 C 回调 (dswan_http_request_fn), 通过 dswan_mm3_set_http_hook 注册给 libdswan.so;
    // C 侧 dswan_http_request() 遇到 https:// 时同步调用它, 把返回的状态码与响应体当作自己的结果。
    //
    // 线程模型: 回调可能从 dswan 的 transport 信令线程或主线程进入 (与 OnLog/OnEvent 类似),
    // 因此只做 HTTP 请求和日志, 绝不触碰 RmlUi/UI。HttpClient 是线程安全的, 整个进程复用一个实例。
    private static readonly HttpClient s_http = CreateAndroidHttpClient();
    private static int s_httpHookRegistered; // 0 = 未注册, 1 = 已注册

    private static HttpClient CreateAndroidHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
    }

    /// <summary>注册 Android HTTPS 信令钩子(幂等)。旧版 libdswan.so 没有该导出时只记日志, 不抛异常。</summary>
    private static void EnsureAndroidHttpHook()
    {
        if (Interlocked.CompareExchange(ref s_httpHookRegistered, 1, 0) != 0)
        {
            return;
        }

        try
        {
            dswan_mm3_set_http_hook((IntPtr)(delegate* unmanaged[Cdecl]<byte*, byte*, byte*, int, int, int>)&OnAndroidHttpRequest);
            WriteLog("Android HTTPS hook registered (managed HttpClient)");
        }
        catch (Exception ex)
        {
            Volatile.Write(ref s_httpHookRegistered, 0);
            WriteLog("Android HTTPS hook registration failed (old libdswan.so?): " + ex.Message);
        }
    }

    /// <summary>
    /// dswan_http_request 的托管实现(仅 Android): 同步发 HTTP(S) 请求, 响应体写入 resp_buf 并以 NUL 结尾。
    /// 返回 HTTP 状态码; DNS/连接/超时/解析失败返回 -1。
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static int OnAndroidHttpRequest(byte* methodPtr, byte* urlPtr, byte* respBuf, int respCap, int timeoutMs)
    {
        try
        {
            string method = methodPtr != null ? (Marshal.PtrToStringUTF8((IntPtr)methodPtr) ?? "GET") : "GET";
            string url = urlPtr != null ? (Marshal.PtrToStringUTF8((IntPtr)urlPtr) ?? "") : "";
            if (url.Length == 0)
            {
                return -1;
            }

            if (method.Length == 0)
            {
                method = "GET";
            }

            int timeout = timeoutMs > 0 ? timeoutMs : 10000;
            using var cts = new CancellationTokenSource(timeout + 2000);
            using var request = new HttpRequestMessage(new HttpMethod(method), url);
            using var response = s_http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
            int status = (int)response.StatusCode;

            // 信令响应都是很小的 JSON; 最多写入 respCap-1 字节, 超出部分丢弃并截断。
            if (respBuf != null && respCap > 0)
            {
                int stored = 0;
                using (Stream stream = response.Content.ReadAsStreamAsync(cts.Token).GetAwaiter().GetResult())
                {
                    byte[] buffer = new byte[4096];
                    while (stored < respCap - 1)
                    {
                        int want = Math.Min(buffer.Length, respCap - 1 - stored);
                        int n = stream.Read(buffer, 0, want);
                        if (n <= 0)
                        {
                            break;
                        }

                        Marshal.Copy(buffer, 0, (IntPtr)(respBuf + stored), n);
                        stored += n;
                    }
                }

                respBuf[stored] = 0;
            }

            return status;
        }
        catch (Exception ex)
        {
            try
            {
                WriteLog("Android HTTPS request failed: " + ex.GetType().Name + ": " + ex.Message);
            }
            catch
            {
                // 回调内日志失败不再抛出, 避免异常穿过原生栈帧。
            }

            if (respBuf != null && respCap > 0)
            {
                respBuf[0] = 0;
            }

            return -1;
        }
    }
#endif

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
#if ANDROID
                // 必须在 CreateHandle / host_start / guest_join 之前注册: 创建与建房/加入信令可能立刻走 https://。
                EnsureAndroidHttpHook();
#endif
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

                // 聊天回调必须在 host_start / guest_join 之前挂上,避免开场阶段的聊天被丢弃。
                RegisterChatCallback(handle);
                // 双端断开事件回调同样提前注册:客机加入 / 房主离开都可能紧跟在 host_start 之后。
                RegisterEventCallback(handle);

                byte[] mac = new byte[6];
                fixed (byte* pMac = mac)
                {
                    dswan_mm3_get_mac(handle, pMac);
                }

                s_lastMac = (byte[])mac.Clone();
                WanHooks.SetFirmwareMacAddress(mac);
                WanHooks.Arm9FifoSendInterceptor = OnArm9FifoSend;

                int rc = isHost ? dswan_mm3_host_start(handle) : JoinRoom(handle, joinCode!);
                if (rc < 0)
                {
                    WanHooks.Arm9FifoSendInterceptor = null;
                    // 销毁前先摘掉原生回调,避免网络线程在 teardown 过程中回调进托管代码。
                    UnregisterEventCallback(handle);
                    UnregisterChatCallback(handle);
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
                // 新会话:复位双端断开的事件去重标记与对端数基线,避免上一局的「已离开」状态串局。
                s_hostLeftReported = false;
                s_guestLeftReported = false;
                s_guestConnectedToHost = false;
                s_lastPeerCount = 0;
                Volatile.Write(ref s_lastRoomEventSeq, 0);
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
                        UnregisterEventCallback(handle);
                        UnregisterChatCallback(handle);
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
                CheckLinkHeartbeat(handle);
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

    /// <summary>
    /// 心跳兜底:事件回调缺失(旧版 dswan.dll)或事件丢失时,靠轮询链路状态补发同样的断开通知。
    /// <list type="bullet">
    /// <item>客机:任意时刻 <c>dswan_mm3_get_state()==3(DSWAN_STATE_ERROR)</c> 视为房主已关闭房间,入队
    /// <see cref="EvHostLeft"/>(去重,仅触发一次)。</item>
    /// <item>房主:在线客机数从 &gt;0 跌回 0 视为客机已离开,入队 <see cref="EvGuestLeft"/>(去重,客机重新加入后复位)。</item>
    /// </list>
    /// <para>调用方必须持有 <see cref="s_lock"/> 并保证 <paramref name="handle"/> 有效。</para>
    /// </summary>
    private static void CheckLinkHeartbeat(IntPtr handle)
    {
        if (!s_isHost)
        {
            // 客机:首次检测到房主链路连通时触发通知（用于互报昵称）。
            bool linked = dswan_mm3_get_peer_link(handle, 0) > DswanLinkNone;
            if (linked && !s_guestConnectedToHost)
            {
                s_guestConnectedToHost = true;
                EnqueueEvent(EvConnectedToHost, 0);
                WriteLog("心跳检测:客机已连通房主。");
            }

            // 客机:心跳断线检测(DSWAN_STATE_ERROR 表示房主侧房间已销毁 / 链路已断)。
            if (!s_hostLeftReported && dswan_mm3_get_state(handle) == DswanStateError)
            {
                s_hostLeftReported = true;
                EnqueueEvent(EvHostLeft, 0);
                WriteLog("心跳检测:state=ERROR,判定房主已关闭房间。");
            }

            return;
        }

        // 房主:在线客机数变化时补发加入/离开通知。
        int peerCount = CountActiveGuests(handle);
        if (peerCount > s_lastPeerCount)
        {
            s_guestLeftReported = false;
            EnqueueEvent(EvGuestJoined, 1);
            WriteLog($"心跳检测:在线客机数上升 ({s_lastPeerCount}->{peerCount})。");
        }
        else if (peerCount > 0)
        {
            s_guestLeftReported = false;
        }
        else if (s_lastPeerCount > 0 && !s_guestLeftReported)
        {
            s_guestLeftReported = true;
            EnqueueEvent(EvGuestLeft, 0);
            WriteLog("心跳检测:在线客机数归零,判定客机已离开房间。");
        }

        s_lastPeerCount = peerCount;
    }

    /// <summary>统计房主侧当前在线客机数(peer_id 1..<see cref="MaxGuestPeerId"/>,link &gt; NONE)。</summary>
    private static int CountActiveGuests(IntPtr handle)
    {
        int count = 0;
        for (byte peer = 1; peer <= MaxGuestPeerId; peer++)
        {
            if (dswan_mm3_get_peer_link(handle, peer) > DswanLinkNone)
            {
                count++;
            }
        }

        return count;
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
                // 先注销聊天 / 事件回调再销毁句柄,保证网络线程不会在销毁过程中回调进托管代码。
                UnregisterEventCallback(handle);
                UnregisterChatCallback(handle);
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
            // 断开后丢弃残留的未派发聊天消息,避免重连后弹出上局的旧消息。
            while (s_chatQueue.TryDequeue(out _))
            {
            }

            // 断开后丢弃残留的断开事件,避免重连后立刻又收到上局的事件。
            while (s_eventQueue.TryDequeue(out _))
            {
            }

            while (s_controlQueue.TryDequeue(out _))
            {
            }

            s_guestConnectedToHost = false;
            s_hostLeftReported = false;
            s_guestLeftReported = false;
            s_lastPeerCount = 0;
            Volatile.Write(ref s_lastRoomEventSeq, 0);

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

    // ------------------------------------------------------------------ Chat

    /// <summary>挂上聊天回调(失败只记日志,不影响联机主流程)。</summary>
    private static void RegisterChatCallback(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            dswan_mm3_set_chat_cb(handle, &OnChat, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            WriteLog("注册聊天回调失败(可能 dswan 版本较旧): " + ex.Message);
        }
    }

    /// <summary>注销聊天回调(必须在 <c>dswan_mm3_destroy</c> 之前调用)。</summary>
    private static void UnregisterChatCallback(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            dswan_mm3_set_chat_cb(
                handle,
                (delegate* unmanaged[Cdecl]<void*, byte, byte*, byte*, void>)null,
                IntPtr.Zero);
        }
        catch (Exception ex)
        {
            WriteLog("注销聊天回调失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 挂上双端断开事件回调。旧版 dswan.dll 没有该导出时会抛 <see cref="EntryPointNotFoundException"/>,
    /// 这里吞掉并记日志,断开检测自动退化为 <see cref="CheckLinkHeartbeat"/> 的心跳兜底。
    /// </summary>
    private static void RegisterEventCallback(IntPtr handle)
    {
        s_eventCallbackRegistered = false;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            dswan_mm3_set_event_cb(handle, &OnEvent, IntPtr.Zero);
            s_eventCallbackRegistered = true;
        }
        catch (EntryPointNotFoundException)
        {
            WriteLog("dswan 未提供 dswan_mm3_set_event_cb,断开检测改用心跳兜底。");
        }
        catch (Exception ex)
        {
            WriteLog("注册双端断开事件回调失败: " + ex.Message);
        }
    }

    /// <summary>注销双端断开事件回调(必须在 <c>dswan_mm3_destroy</c> 之前调用)。</summary>
    private static void UnregisterEventCallback(IntPtr handle)
    {
        bool registered = s_eventCallbackRegistered;
        s_eventCallbackRegistered = false;
        if (handle == IntPtr.Zero || !registered)
        {
            return;
        }

        try
        {
            dswan_mm3_set_event_cb(
                handle,
                (delegate* unmanaged[Cdecl]<void*, int, byte, void>)null,
                IntPtr.Zero);
        }
        catch (EntryPointNotFoundException)
        {
            // 旧版 DLL 没有该导出,注销自然也不需要。
        }
        catch (Exception ex)
        {
            WriteLog("注销双端断开事件回调失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 发送一条聊天消息。昵称为空时回退 <see cref="DefaultNickname"/>;正文为空/超长会被拒绝或截断。
    /// </summary>
    /// <returns>成功返回 true;失败返回 false 并通过 <paramref name="error"/> 给出原因。</returns>
    public static bool SendChat(string nickname, string text, out string? error)
    {
        error = null;

        string body = (text ?? string.Empty).Trim();
        if (body.Length == 0)
        {
            error = "聊天内容为空。";
            return false;
        }

        if (body.Length > ChatMaxChars)
        {
            body = body[..ChatMaxChars];
        }

        string sender = string.IsNullOrWhiteSpace(nickname) ? DefaultNickname : nickname.Trim();
        if (sender.Length > 24)
        {
            sender = sender[..24];
        }

        lock (s_lock)
        {
            IntPtr handle = s_handle;
            if (handle == IntPtr.Zero || !s_active)
            {
                error = "当前未联机。";
                return false;
            }

            IntPtr namePtr = Marshal.StringToCoTaskMemUTF8(sender);
            IntPtr textPtr = Marshal.StringToCoTaskMemUTF8(body);
            try
            {
                int rc = dswan_mm3_send_chat(handle, (byte*)namePtr, (byte*)textPtr);
                if (rc < 0)
                {
                    string detail = GetLastNativeError();
                    error = string.IsNullOrEmpty(detail)
                        ? $"发送聊天失败 (rc={rc})。"
                        : $"发送聊天失败: {detail} (rc={rc})";
                    WriteLog(error);
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = "发送聊天异常: " + ex.Message;
                return false;
            }
            finally
            {
                Marshal.FreeCoTaskMem(namePtr);
                Marshal.FreeCoTaskMem(textPtr);
            }
        }
    }

    public static bool SendControl(string nickname, string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        return SendChat(nickname, ControlPrefix + payload, out _);
    }

    public static bool TryDequeueControlMessage(out string sender, out string payload)
    {
        if (s_controlQueue.TryDequeue(out var item))
        {
            sender = item.Sender;
            payload = item.Payload;
            return true;
        }

        sender = "";
        payload = "";
        return false;
    }

    public static void ResyncMacIfActive()
    {
        byte[]? mac;
        lock (s_lock)
        {
            if (!s_active || s_lastMac is null || s_lastMac.Length != 6)
            {
                return;
            }
            mac = (byte[])s_lastMac.Clone();
        }

        WanHooks.SetFirmwareMacAddress(mac);
    }

    /// <summary>
    /// UI 线程每帧调用:把网络线程排队的聊天消息取出(最多 <paramref name="maxCount"/> 条)写入
    /// <paramref name="messages"/>(调用前会先清空),返回实际条数。
    /// </summary>
    public static int DrainChatMessages(List<(string Sender, string Text)> messages, int maxCount = 8)
    {
        messages.Clear();
        if (maxCount <= 0)
        {
            return 0;
        }

        int count = 0;
        while (count < maxCount && s_chatQueue.TryDequeue(out var msg))
        {
            messages.Add(msg);
            count++;
        }

        return count;
    }

    /// <summary>把原生 UTF-8 指针转成托管字符串(空指针 / 空串统一返回空串)。</summary>
    private static string ReadUtf8(byte* ptr)
    {
        if (ptr is null)
        {
            return "";
        }

        try
        {
            return Marshal.PtrToStringUTF8((IntPtr)ptr) ?? "";
        }
        catch
        {
            return "";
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
