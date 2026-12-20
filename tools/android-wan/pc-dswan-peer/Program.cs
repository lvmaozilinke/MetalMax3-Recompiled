// pc-dswan-peer: PC-side counterpart for the MM3 Android WAN transport.
//
// Loads the real dswan.dll (same flat C ABI that src/host/WanMultiplayer.cs uses),
// allocates the fixed 4 MiB main RAM, registers FIFO/log/chat/event callbacks and
// drives dswan_mm3_update() every ~5 ms. It can host a room (--host) or join one
// (--join CODE / --code-file PATH), then reports link type (LAN_DIRECT / P2P_DIRECT /
// RELAY), RTT, chat and events. It does NOT run the game, so it only implements the
// transport + wm_bridge chat/event layer, not the in-game WM handshake.
//
// Usage:
//   pc-dswan-peer --host [--seconds 60] [--chat "hi"] [--relay] [--code-file PATH]
//   pc-dswan-peer --join CODE [--seconds 30] [--chat "hi"] [--relay]
//   pc-dswan-peer --join --code-file PATH ...          (wait for host's code file)
//
// Common options:
//   --server URL       default http://ffzsws.top:8787
//   --udp PORT         default 8788
//   --version V        default mm3-ntrmodern-1.0
//   --relay            force relay (dswan_mm3_create force_relay = 1)
//   --name NICK        chat sender name (default "PC-Harness")
//   --chat TEXT        chat text to send once a peer link is up (default "hello from PC-<role>")
//   --chat-interval-ms N   default 2000
//   --chat-delay-ms N      default 500 after link up
//   --chat-count N         default 0 = unlimited until --seconds
//   --no-chat              do not send chat
//   --echo-chat            host replies "ECHO:<text>" to received chat
//   --no-chat-seq          do not append " #<n>" to outgoing chat
//   --seconds N        run time after READY (default 25)
//   --summary-ms N     periodic TICK interval (default 1000)
//   --code-file PATH   host: write code file when READY; guest: read code from it
//   --code-wait-ms N   guest wait for code file (default 15000)
//   --require-peer     exit 3 unless a peer link reached >= PROBING/DIRECT/RELAY
//   --require-chat-recv N  exit 3 unless at least N chats were received
//   --dll PATH         explicit dswan.dll (default: auto-detect repo copy)
//   --no-summary       suppress periodic TICK lines
//
// Output is line oriented, UTF-8:
//   CREATE OK dll=... sha256=...
//   MAC <hex>
//   READY role=host|guest code=XXXXXX elapsed_ms=...
//   STATE <old> -> <new>
//   LINK peer=<id> link=<NONE|PROBING|LAN_DIRECT|P2P_DIRECT|RELAY> rtt_ms=<n|-1>
//   CHAT_RECV peer=<id> name="..." text="..."
//   SEND_CHAT seq=<n> rc=<n> text="..."
//   EVENT type=<n> name=<HostLeft|GuestLeft|GuestJoined|...> peer=<id>
//   TICK t_ms=... state=... code=... link[0]=... ...
//   SUMMARY role=... state=... ready=... ever_peer=... links_seen=... last_link=... last_rtt_ms=... chats_sent=... chats_recv=... events=...
//
// Exit codes: 0 ok; 1 usage/create/start/code-file failure; 2 link/state ERROR;
//             3 requirement not met; 130 interrupted.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PcDswanPeer;

internal static unsafe class Native
{
    public const string Lib = "dswan";
    public const int MainRamBytes = 0x400000;

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr dswan_mm3_create(
        byte* serverUrl, ushort udpPort, byte* version, int forceRelay,
        byte* mainRam, IntPtr fifoCb, IntPtr logCb, IntPtr user);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void dswan_mm3_destroy(IntPtr handle);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void dswan_mm3_get_mac(IntPtr handle, byte* outMac);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dswan_mm3_host_start(IntPtr handle);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dswan_mm3_guest_join(IntPtr handle, byte* code);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dswan_mm3_on_arm9_fifo(IntPtr handle, uint word);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void dswan_mm3_update(IntPtr handle);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr dswan_mm3_get_code(IntPtr handle);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dswan_mm3_get_state(IntPtr handle);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dswan_mm3_get_peer_link(IntPtr handle, byte peerId);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dswan_mm3_get_peer_rtt(IntPtr handle, byte peerId);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr dswan_mm3_link_name(int link);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void dswan_mm3_set_chat_cb(IntPtr handle, IntPtr cb, IntPtr user);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dswan_mm3_send_chat(IntPtr handle, byte* senderName, byte* text);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void dswan_mm3_set_event_cb(IntPtr handle, IntPtr cb, IntPtr user);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr dswan_mm3_last_error();
}

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void FifoCb(IntPtr user, uint word);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void LogCb(IntPtr user, IntPtr msg);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void ChatCb(IntPtr user, byte peerId, IntPtr name, IntPtr text);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void EventCb(IntPtr user, int eventType, byte peerId);

internal static class Program
{
    private const int StateIdle = 0, StateConnecting = 1, StateReady = 2, StateError = 3;
    private const int LinkNone = 0, LinkProbing = 1, LinkLanDirect = 2, LinkP2pDirect = 3, LinkRelay = 4;

    private static readonly object LogLock = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    private static string _role = "?";
    private static bool _echoChat;
    private static string _ownName = "PC-Harness";
    private static IntPtr _handle;
    private static volatile bool _stop;

    private static FifoCb? _fifoCb;
    private static LogCb? _logCb;
    private static ChatCb? _chatCb;
    private static EventCb? _eventCb;

    private static int _fifoCount;
    private static int _chatRecv;
    private static int _events;
    private static readonly ConcurrentQueue<(byte Peer, string Text)> ReplyQueue = new();

    private static void Emit(string line)
    {
        lock (LogLock)
        {
            Console.Out.WriteLine($"[{Clock.ElapsedMilliseconds,6}ms] {line}");
            Console.Out.Flush();
        }
    }

    private static string StateName(int s) => s switch
    {
        StateIdle => "IDLE",
        StateConnecting => "CONNECTING",
        StateReady => "READY",
        StateError => "ERROR",
        _ => $"UNKNOWN({s})",
    };

    private static string LinkName(int l) => l switch
    {
        LinkNone => "NONE",
        LinkProbing => "PROBING",
        LinkLanDirect => "LAN_DIRECT",
        LinkP2pDirect => "P2P_DIRECT",
        LinkRelay => "RELAY",
        _ => $"UNKNOWN({l})",
    };

    private static string EventName(int e) => e switch
    {
        1 => "HostLeft",
        2 => "GuestLeft",
        3 => "GuestJoined",
        _ => $"Event{e}",
    };

    private static string PtrToUtf8(IntPtr p) => p == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(p) ?? "";

    private static byte[] Utf8Z(string s)
    {
        int n = Encoding.UTF8.GetByteCount(s);
        var b = new byte[n + 1];
        Encoding.UTF8.GetBytes(s, 0, s.Length, b, 0);
        b[n] = 0;
        return b;
    }

    private static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + "\"";

    // ---- native callbacks (invoked on dswan threads / update thread) ----
    private static void OnFifo(IntPtr user, uint word)
    {
        int n = Interlocked.Increment(ref _fifoCount);
        if (n <= 16) Emit($"FIFO_TO_ARM9 word=0x{word:X8}");
    }

    private static void OnLog(IntPtr user, IntPtr msg)
    {
        Emit($"DSWAN_LOG {PtrToUtf8(msg)}");
    }

    private static void OnChat(IntPtr user, byte peerId, IntPtr name, IntPtr text)
    {
        string n = PtrToUtf8(name);
        string t = PtrToUtf8(text);
        int cnt = Interlocked.Increment(ref _chatRecv);
        Emit($"CHAT_RECV peer={peerId} name={Quote(n)} text={Quote(t)} n={cnt}");
        if (_echoChat && _role == "host")
        {
            ReplyQueue.Enqueue((peerId, "ECHO:" + t));
        }
    }

    private static void OnEvent(IntPtr user, int eventType, byte peerId)
    {
        int cnt = Interlocked.Increment(ref _events);
        Emit($"EVENT type={eventType} name={EventName(eventType)} peer={peerId} n={cnt}");
    }

    private static void SetCallbacks()
    {
        _fifoCb = OnFifo;
        _logCb = OnLog;
        _chatCb = OnChat;
        _eventCb = OnEvent;
        Native.dswan_mm3_set_chat_cb(_handle, Marshal.GetFunctionPointerForDelegate(_chatCb), IntPtr.Zero);
        Native.dswan_mm3_set_event_cb(_handle, Marshal.GetFunctionPointerForDelegate(_eventCb), IntPtr.Zero);
    }

    private static void ClearCallbacks()
    {
        if (_handle == IntPtr.Zero) return;
        Native.dswan_mm3_set_chat_cb(_handle, IntPtr.Zero, IntPtr.Zero);
        Native.dswan_mm3_set_event_cb(_handle, IntPtr.Zero, IntPtr.Zero);
    }

    private static string? FindDll(string? explicitPath)
    {
        if (!string.IsNullOrEmpty(explicitPath))
            return File.Exists(explicitPath) ? Path.GetFullPath(explicitPath) : null;

        string? env = Environment.GetEnvironmentVariable("DSWAN_DLL");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return Path.GetFullPath(env);

        var candidates = new List<string> { Path.Combine(AppContext.BaseDirectory, "dswan.dll") };
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            candidates.Add(Path.Combine(dir.FullName, "src", "host", "native", "dswan.dll"));
        }
        candidates.Add(@"C:\Games\MM3\MM3-StaticRecomp\src\host\native\dswan.dll");
        candidates.Add(@"C:\Games\MM3\MM3-StaticRecomp2\src\host\native\dswan.dll");
        foreach (var c in candidates)
        {
            if (File.Exists(c)) return Path.GetFullPath(c);
        }
        return null;
    }

    private static string Sha256File(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static unsafe int Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { /* redirected/legacy console */ }

        var opt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var boolFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "host", "relay", "force-relay", "no-chat", "echo-chat", "no-chat-seq",
            "require-peer", "no-summary", "help", "h", "version-info",
        };
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--"))
            {
                Console.Error.WriteLine($"pc-dswan-peer: unexpected argument '{a}' (use --help)");
                return 1;
            }
            string key = a[2..];
            string? val = null;
            int eq = key.IndexOf('=');
            if (eq >= 0)
            {
                val = key[(eq + 1)..];
                key = key[..eq];
            }
            if (boolFlags.Contains(key))
            {
                flags.Add(key);
                continue;
            }
            if (val == null)
            {
                // `--join` may stand alone when the code is read asynchronously from
                // `--code-file PATH` (documented usage: `--join --code-file PATH`).
                if (key.Equals("join", StringComparison.OrdinalIgnoreCase) &&
                    (i + 1 >= args.Length || args[i + 1].StartsWith("--")))
                {
                    val = "";
                }
                else
                {
                    if (i + 1 >= args.Length)
                    {
                        Console.Error.WriteLine($"pc-dswan-peer: missing value for --{key}");
                        return 1;
                    }
                    val = args[++i];
                }
            }
            opt[key] = val;
        }

        if (flags.Contains("help") || flags.Contains("h") || args.Length == 0)
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }

        bool isHost = flags.Contains("host");
        bool hasJoin = opt.ContainsKey("join");
        bool hasCodeFile = opt.ContainsKey("code-file");
        if (isHost == hasJoin)
        {
            Console.Error.WriteLine("pc-dswan-peer: specify exactly one of --host or --join CODE (or --join with --code-file)");
            return 1;
        }
        _role = isHost ? "host" : "guest";
        bool forceRelay = flags.Contains("relay") || flags.Contains("force-relay");
        bool noChat = flags.Contains("no-chat");
        bool noChatSeq = flags.Contains("no-chat-seq");
        bool requirePeer = flags.Contains("require-peer");
        bool noSummary = flags.Contains("no-summary");
        _echoChat = flags.Contains("echo-chat");

        string server = Get(opt, "server", "http://ffzsws.top:8787");
        int udp = GetInt(opt, "udp", 8788);
        string version = Get(opt, "version", "mm3-ntrmodern-1.0");
        _ownName = Get(opt, "name", "PC-Harness");
        string defaultChat = isHost ? "hello from PC host" : "hello from PC guest";
        string chatText = Get(opt, "chat", defaultChat);
        int chatIntervalMs = GetInt(opt, "chat-interval-ms", 2000);
        int chatDelayMs = GetInt(opt, "chat-delay-ms", 500);
        int chatCount = GetInt(opt, "chat-count", 0);
        double seconds = GetDouble(opt, "seconds", 25);
        int summaryMs = GetInt(opt, "summary-ms", 1000);
        int codeWaitMs = GetInt(opt, "code-wait-ms", 15000);
        int requireChatRecv = GetInt(opt, "require-chat-recv", 0);
        string? codeFile = opt.TryGetValue("code-file", out var cf) ? cf : null;
        string? dllOpt = opt.TryGetValue("dll", out var dp) ? dp : null;

        string? dllPath = FindDll(dllOpt);
        if (dllPath == null)
        {
            Console.Error.WriteLine("pc-dswan-peer: dswan.dll not found (use --dll PATH or set DSWAN_DLL)");
            return 1;
        }
        IntPtr loaded = IntPtr.Zero;
        NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, (name, asm, search) =>
        {
            if (name != Native.Lib) return IntPtr.Zero;
            if (loaded == IntPtr.Zero) loaded = NativeLibrary.Load(dllPath);
            return loaded;
        });

        string dllHash = Sha256File(dllPath);
        Emit($"CREATE_BEGIN role={_role} server={server} udp={udp} version={version} relay={(forceRelay ? 1 : 0)} name={Quote(_ownName)} dll={dllPath} sha256={dllHash}");

        byte[] mainRam = new byte[Native.MainRamBytes];
        GCHandle ramHandle = GCHandle.Alloc(mainRam, GCHandleType.Pinned);
        IntPtr ramPtr = ramHandle.AddrOfPinnedObject();

        byte[] serverZ = Utf8Z(server);
        byte[] versionZ = Utf8Z(version);
        IntPtr handle;
        fixed (byte* pServer = serverZ)
        fixed (byte* pVersion = versionZ)
        {
            _fifoCb = OnFifo;
            _logCb = OnLog;
            handle = Native.dswan_mm3_create(
                pServer, (ushort)udp, pVersion, forceRelay ? 1 : 0,
                (byte*)ramPtr,
                Marshal.GetFunctionPointerForDelegate(_fifoCb),
                Marshal.GetFunctionPointerForDelegate(_logCb),
                IntPtr.Zero);
        }

        if (handle == IntPtr.Zero)
        {
            string why = PtrToUtf8(Native.dswan_mm3_last_error());
            Emit($"CREATE_FAILED last_error={Quote(why)}");
            Console.Error.WriteLine("pc-dswan-peer: dswan_mm3_create failed: " + why);
            ramHandle.Free();
            return 1;
        }
        _handle = handle;
        Emit("CREATE OK");
        SetCallbacks();

        byte* mac = stackalloc byte[6];
        Native.dswan_mm3_get_mac(handle, mac);
        string macStr = string.Join(":", Enumerable.Range(0, 6).Select(i => mac[i].ToString("X2")));
        Emit($"MAC {macStr}");

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            _stop = true;
        };

        int exit = 0;
        string code = "";
        try
        {
            // ---- start / join ----
            if (isHost)
            {
                Emit("CALL host_start");
                int rc = Native.dswan_mm3_host_start(handle);
                if (rc != 0)
                {
                    Emit($"HOST_START_FAILED rc={rc} state={StateName(Native.dswan_mm3_get_state(handle))} last_error={Quote(PtrToUtf8(Native.dswan_mm3_last_error()))}");
                    return 1;
                }
                Emit("HOST_START OK");
            }
            else
            {
                if (!opt.TryGetValue("join", out var joinCode) || string.IsNullOrEmpty(joinCode))
                {
                    if (codeFile == null)
                    {
                        Emit("GUEST_JOIN_FAILED reason=no_code");
                        return 1;
                    }
                    var waitSw = Stopwatch.StartNew();
                    while (true)
                    {
                        string? c = TryReadCodeFile(codeFile);
                        if (c != null) { joinCode = c; break; }
                        if (waitSw.ElapsedMilliseconds >= codeWaitMs)
                        {
                            Emit($"GUEST_CODE_TIMEOUT file={Quote(codeFile)} waited_ms={waitSw.ElapsedMilliseconds}");
                            return 1;
                        }
                        Thread.Sleep(50);
                    }
                    Emit($"GUEST_CODE_FROM_FILE code={joinCode}");
                }
                joinCode = joinCode.Trim().ToUpperInvariant();
                if (joinCode.Length != 6)
                {
                    Emit($"GUEST_JOIN_FAILED reason=bad_code code={Quote(joinCode)}");
                    return 1;
                }
                Emit($"CALL guest_join code={joinCode}");
                byte[] codeZ = Utf8Z(joinCode);
                int rc;
                fixed (byte* pCode = codeZ)
                {
                    rc = Native.dswan_mm3_guest_join(handle, pCode);
                }
                if (rc != 0)
                {
                    Emit($"GUEST_JOIN_FAILED rc={rc} state={StateName(Native.dswan_mm3_get_state(handle))} last_error={Quote(PtrToUtf8(Native.dswan_mm3_last_error()))}");
                    return 1;
                }
                Emit("GUEST_JOIN OK");
            }

            // ---- main loop ----
            int lastState = -1;
            bool readyLogged = false;
            bool everPeer = false;
            var linksSeen = new List<string>();
            var lastLink = new int[8];
            var lastRtt = new int[8];
            for (int i = 0; i < 8; i++) { lastLink[i] = 0; lastRtt[i] = -2; }
            string activeLink = "NONE";
            int activeRtt = -1;
            bool linkUpAnnounced = false;
            long linkUpAtMs = -1;
            int sent = 0;
            long nextSendAtMs = -1;
            long nextPollAtMs = 0;
            long nextSummaryAtMs = 0;
            long readyAtMs = 0;
            bool codeWritten = false;

            while (!_stop)
            {
                Native.dswan_mm3_update(handle);
                long now = Clock.ElapsedMilliseconds;

                // state transitions
                int state = Native.dswan_mm3_get_state(handle);
                if (state != lastState)
                {
                    Emit($"STATE {(lastState < 0 ? "NEW" : StateName(lastState))} -> {StateName(state)}");
                    lastState = state;
                    if (state == StateReady && !readyLogged)
                    {
                        readyLogged = true;
                        readyAtMs = now;
                        code = PtrToUtf8(Native.dswan_mm3_get_code(handle));
                        Emit($"READY role={_role} code={code} elapsed_ms={now}");
                        if (isHost && codeFile != null && !codeWritten)
                        {
                            try
                            {
                                string tmp = codeFile + ".tmp";
                                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(codeFile))!);
                                File.WriteAllText(tmp, code + "\n");
                                File.Move(tmp, codeFile, overwrite: true);
                                codeWritten = true;
                                Emit($"CODE_FILE_WRITTEN path={Quote(codeFile)} code={code}");
                            }
                            catch (Exception ex)
                            {
                                Emit($"CODE_FILE_WRITE_FAILED path={Quote(codeFile)} err={Quote(ex.Message)}");
                            }
                        }
                        nextSummaryAtMs = now + summaryMs;
                        nextPollAtMs = now;
                    }
                    if (state == StateError)
                    {
                        Emit($"STATE_ERROR last_error={Quote(PtrToUtf8(Native.dswan_mm3_last_error()))}");
                        exit = 2;
                        break;
                    }
                }

                if (readyLogged && now >= nextPollAtMs)
                {
                    nextPollAtMs = now + 100;
                    int lo = isHost ? 1 : 0;
                    int hi = isHost ? 7 : 0;
                    for (int pid = lo; pid <= hi; pid++)
                    {
                        int link = Native.dswan_mm3_get_peer_link(handle, (byte)pid);
                        int rtt = link >= 2 ? Native.dswan_mm3_get_peer_rtt(handle, (byte)pid) : -1;
                        if (link != lastLink[pid] || (link >= 2 && rtt != lastRtt[pid]))
                        {
                            bool firstUp = link >= 2 && lastLink[pid] < 2;
                            Emit($"LINK peer={pid} link={LinkName(link)} rtt_ms={rtt}" + (firstUp ? " (up)" : ""));
                            lastLink[pid] = link;
                            lastRtt[pid] = rtt;
                            if (link >= 2)
                            {
                                if (!everPeer) everPeer = true;
                                string ln = LinkName(link);
                                if (!linksSeen.Contains(ln)) linksSeen.Add(ln);
                                activeLink = ln;
                                activeRtt = rtt;
                                if (!linkUpAnnounced)
                                {
                                    linkUpAnnounced = true;
                                    linkUpAtMs = now;
                                    nextSendAtMs = now + chatDelayMs;
                                    Emit($"LINK_UP peer={pid} link={ln} rtt_ms={rtt}");
                                }
                            }
                            else if (link == 0)
                            {
                                // peer went away; if no other peer remains >=2, reflect NONE
                                bool any = false;
                                for (int j = lo; j <= hi; j++) if (lastLink[j] >= 2) any = true;
                                if (!any) { activeLink = "NONE"; activeRtt = -1; }
                            }
                        }
                    }
                }

                // outbound chat
                if (readyLogged && !noChat && linkUpAnnounced && now >= nextSendAtMs && (chatCount == 0 || sent < chatCount))
                {
                    int seq = sent + 1;
                    string text = noChatSeq ? chatText : $"{chatText} #{seq}";
                    byte[] nameZ = Utf8Z(_ownName);
                    byte[] textZ = Utf8Z(text);
                    int rc;
                    fixed (byte* pName = nameZ)
                    fixed (byte* pText = textZ)
                    {
                        rc = Native.dswan_mm3_send_chat(handle, pName, pText);
                    }
                    sent++;
                    Emit($"SEND_CHAT seq={seq} rc={rc} text={Quote(text)}");
                    nextSendAtMs = now + Math.Max(50, chatIntervalMs);
                }

                // queued echo replies
                while (ReplyQueue.TryDequeue(out var rq))
                {
                    string text = rq.Text;
                    byte[] nameZ = Utf8Z(_ownName);
                    byte[] textZ = Utf8Z(text);
                    int rc;
                    fixed (byte* pName = nameZ)
                    fixed (byte* pText = textZ)
                    {
                        rc = Native.dswan_mm3_send_chat(handle, pName, pText);
                    }
                    Emit($"SEND_CHAT echo=1 rc={rc} text={Quote(text)}");
                }

                // periodic summary
                if (readyLogged && !noSummary && now >= nextSummaryAtMs)
                {
                    nextSummaryAtMs = now + Math.Max(100, summaryMs);
                    var sb = new StringBuilder();
                    sb.Append($"TICK t_ms={now} state={StateName(state)} code={code}");
                    for (int pid = 0; pid < 8; pid++)
                    {
                        if (lastLink[pid] != 0)
                            sb.Append($" link[{pid}]={LinkName(lastLink[pid])}/{lastRtt[pid]}ms");
                    }
                    sb.Append($" chats_sent={sent} chats_recv={_chatRecv} events={_events} fifo={_fifoCount}");
                    Emit(sb.ToString());
                }

                if (readyLogged && seconds > 0 && now - readyAtMs >= (long)(seconds * 1000))
                {
                    Emit("TIME_LIMIT_REACHED");
                    break;
                }
                Thread.Sleep(5);
            }

            // ---- summary ----
            int finalState = Native.dswan_mm3_get_state(handle);
            code = PtrToUtf8(Native.dswan_mm3_get_code(handle));
            string links = linksSeen.Count == 0 ? "none" : string.Join(",", linksSeen);
            Emit($"SUMMARY role={_role} state={StateName(finalState)} ready={(readyLogged ? 1 : 0)} code={code} ever_peer={(everPeer ? 1 : 0)} links_seen={links} last_link={activeLink} last_rtt_ms={activeRtt} chats_sent={sent} chats_recv={_chatRecv} events={_events} fifo={_fifoCount}");

            if (exit == 0)
            {
                if (!readyLogged) exit = 1;
                else if (requirePeer && !everPeer) exit = 3;
                else if (requireChatRecv > 0 && _chatRecv < requireChatRecv) exit = 3;
            }
            return exit;
        }
        finally
        {
            Emit("SHUTDOWN");
            ClearCallbacks();
            Native.dswan_mm3_destroy(handle);
            _handle = IntPtr.Zero;
            ramHandle.Free();
        }
    }

    private static string? TryReadCodeFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            string s = File.ReadAllText(path).Trim();
            if (s.Length == 6) return s;
            // allow "CODE" or "code XXXXXX" style first token
            foreach (var tok in s.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (tok.Length == 6) return tok;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string Get(Dictionary<string, string> opt, string key, string dflt) =>
        opt.TryGetValue(key, out var v) ? v : dflt;

    private static int GetInt(Dictionary<string, string> opt, string key, int dflt) =>
        opt.TryGetValue(key, out var v) && int.TryParse(v, out var n) ? n : dflt;

    private static double GetDouble(Dictionary<string, string> opt, string key, double dflt) =>
        opt.TryGetValue(key, out var v) && double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : dflt;

    private static void PrintUsage()
    {
        Console.WriteLine("pc-dswan-peer -- PC-side dswan.dll peer for MM3 Android WAN transport tests");
        Console.WriteLine("usage: pc-dswan-peer --host | --join CODE | --join --code-file PATH");
        Console.WriteLine("       [--server URL] [--udp PORT] [--version V] [--relay]");
        Console.WriteLine("       [--seconds N] [--name NICK] [--chat TEXT] [--chat-interval-ms N]");
        Console.WriteLine("       [--chat-delay-ms N] [--chat-count N] [--no-chat] [--echo-chat]");
        Console.WriteLine("       [--code-file PATH] [--code-wait-ms N] [--summary-ms N] [--no-summary]");
        Console.WriteLine("       [--require-peer] [--require-chat-recv N] [--dll PATH]");
        Console.WriteLine("Defaults: server=http://ffzsws.top:8787 udp=8788 version=mm3-ntrmodern-1.0 seconds=25");
        Console.WriteLine("Exit codes: 0 ok, 1 usage/create/start/code-file failure, 2 state ERROR, 3 requirement unmet, 130 interrupted");
    }
}
