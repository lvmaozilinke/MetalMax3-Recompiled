using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MetalMax3;
using MetalMax3.Experimental.EncounterLure;

namespace MetalMax3.Android;

/// <summary>
/// Drives the native RmlUi UI on Android (docs/ANDROID_PORT_PLAN.md §8.3).
/// <para>
/// The native library is the same one the desktop uses; the Android build replaces only its SDL windowing/eventing
/// with a synthetic surface (see src/ui/src/sdl_compat_android.cpp). Everything here is glue: settings struct
/// mapping, telemetry, pointer forwarding and the action callback.
/// </para>
/// </summary>
internal static unsafe class AndroidUi
{
    private static readonly System.Collections.Concurrent.ConcurrentQueue<(string Title, string Message, string Type, int DurationMs)> s_pendingToasts = new();

    public static bool Ready { get; private set; }

    public static bool Initialize()
    {
        if (Ready)
        {
            return true;
        }

        var settings = BuildSettings();
        if (!UiBridge.mm3_ui_init(0, &settings, &OnAction))
        {
            AndroidLog.Warn("UI: mm3_ui_init failed (native RmlUi layer)");
            return false;
        }

        Ready = true;
        // 自定义金手指文件/状态：与桌面端 Program.SyncCustomCheatsUi(force:true) 对齐，UI 一就绪就推送。
        SyncCustomCheatsUi(force: true);
        MetalMax3.Roguelike.RoguelikeRuntime.BindUi();
        AndroidGamepad.SyncGamepadInfoToUi();
        AndroidLog.Info("UI: RmlUi layer initialised");
        return true;
    }

    public static void Shutdown()
    {
        if (!Ready)
        {
            return;
        }

        Ready = false;
        UiBridge.mm3_ui_shutdown();
    }

    public static void SetViewport(int widthPx, int heightPx, float scale)
    {
        UiBridgeAndroid.mm3_ui_android_set_viewport(widthPx, heightPx, scale, 0, 0, 0, 0);
        AndroidLog.Info($"UI viewport: {widthPx}x{heightPx}px scale={scale:F2} " +
                        $"logical={(scale > 0 ? widthPx / scale : 0):F0}x{(scale > 0 ? heightPx / scale : 0):F0} dip");
    }

    /// <summary>Returns true when the UI consumed the pointer, in which case the game must not see it.</summary>
    public static bool Pointer(int phase, float x, float y)
    {
        if (!Ready)
        {
            return false;
        }

        bool handled = UiBridgeAndroid.mm3_ui_android_pointer(phase, x, y);
        if (phase != 1)
        {
            AndroidLog.Info($"UI pointer phase={phase} ({x:F0},{y:F0}) handled={handled}");
        }

        return handled;
    }

    public static bool Scroll(float dy) => Ready && UiBridgeAndroid.mm3_ui_android_scroll(dy);

    public static bool Key(int scancode, bool down) => Ready && UiBridgeAndroid.mm3_ui_android_key(scancode, down);

    public static bool GamepadButton(int sdlButton, bool down) =>
        Ready && UiBridgeAndroid.mm3_ui_android_gamepad_button(sdlButton, down ? 1 : 0);

    public static bool GamepadAxis(int sdlAxis, int value) =>
        Ready && UiBridgeAndroid.mm3_ui_android_gamepad_axis(sdlAxis, value);

    public static void SetGamepadInfo(bool connected, int sdlType, int vendor, string name)
    {
        if (!Ready)
        {
            return;
        }
        UiBridgeAndroid.mm3_ui_android_set_gamepad_info(connected ? 1 : 0, sdlType, vendor, name);
    }

    /// <summary>
    /// Toggles the in-game menu bar (the desktop F1 behaviour). The old version only ever opened it: the F1 hotkey path
    /// inside ui::handle_event requires "no document visible", and the always-present Overlay counts as visible, so a
    /// second press could never close the menu again on a device without a keyboard.
    /// </summary>
    public static void ToggleMenu()
    {
        if (!Ready)
        {
            return;
        }

        bool open = UiBridgeAndroid.mm3_ui_android_toggle_menu();
        AndroidLog.Info($"UI: menu bar toggled, open={open}");
    }

    /// <summary>
    /// Back gesture / button: closes the document that covers the game. Returns true when something was closed.
    /// Escape does not close documents, so this calls the native close path instead.
    /// </summary>
    public static bool Back()
    {
        if (!Ready)
        {
            return false;
        }

        bool closed = UiBridgeAndroid.mm3_ui_android_back();
        AndroidLog.Info($"UI: back -> closed={closed}, ui_open={IsUiOpen}");
        return closed;
    }

    public static bool IsMenuOpen => Ready && UiBridge.mm3_ui_is_menu_open();

    /// <summary>Shows/hides the RmlUi performance HUD. Android has no hotkey, so the host drives it.</summary>
    public static void SetPerfOverlay(bool on)
    {
        if (!Ready)
        {
            return;
        }

        UiBridgeAndroid.mm3_ui_android_set_perf_overlay(on ? 1 : 0);
        AndroidLog.Info($"UI: perf overlay {(on ? "on" : "off")}");
    }

    /// <summary>Dumps the RmlUi element tree (absolute dp offsets/sizes) to logcat for layout debugging.</summary>
    public static void DumpLayout()
    {
        if (!Ready)
        {
            return;
        }

        UiBridgeAndroid.mm3_ui_android_dump_layout();
    }

    /// <summary>
    /// Temporary layout diagnostics: while true, the overlay poller dumps the element tree every few seconds so a
    /// squeezed layout can be measured from logcat (this host has no screen-capture/vision path).
    /// </summary>
    public static bool PeriodicLayoutDump { get; set; }

    private static long s_lastLayoutDumpMs;
    private static volatile bool s_dumpRequested;

    /// <summary>Requests a one-shot layout dump; it runs on the presenter thread on the next tick (thread-safe).</summary>
    public static void RequestLayoutDump() => s_dumpRequested = true;

    /// <summary>
    /// Throttled layout dump. MUST run on the thread that owns the RmlUi context (the presenter thread, via
    /// <see cref="Update"/>): walking the element tree from another thread races with layout and crashed with
    /// SIGSEGV in `mm3-present` when it was driven from the Activity's poller timer.
    /// </summary>
    public static void TickLayoutDump()
    {
        if (!Ready)
        {
            return;
        }

        bool requested = s_dumpRequested;
        s_dumpRequested = false;
        long now = System.Environment.TickCount64;
        if (!requested && (!PeriodicLayoutDump || now - s_lastLayoutDumpMs < 3000))
        {
            return;
        }

        s_lastLayoutDumpMs = now;
        DumpLayout();
    }

    /// <summary>True when a real UI document covers the game; the host hides its own overlay controls then.</summary>
    public static bool IsUiOpen => Ready && UiBridgeAndroid.mm3_ui_android_is_ui_open();
    public static void InvalidateFramebuffers() { if (Ready) UiBridgeAndroid.mm3_ui_vk_invalidate_framebuffers(); }

    /// <summary>Sends the F1 hotkey, used for the UI's own hotkey handling.</summary>
    public static void SendHotkey(int scancode)
    {
        Key(scancode, true);
        Key(scancode, false);
    }

    private static readonly List<(string Sender, string Text)> s_chatMessages = new();

    /// <summary>
    /// Drains incoming WAN chat (dswan network thread → queue → this thread) and shows each line as a RmlUi chat
    /// toast. MUST run on the thread that owns the RmlUi context (the presenter thread, via <see cref="Update"/>):
    /// mm3_ui_show_toast is not thread-safe, which is why WanMultiplayer only enqueues from its network thread.
    /// </summary>
    public static void DrainWanMessages()
    {
        if (!Ready)
        {
            return;
        }

        try
        {
            int count = WanMultiplayer.DrainChatMessages(s_chatMessages);
            for (int i = 0; i < count; i++)
            {
                var (sender, text) = s_chatMessages[i];
                AndroidLog.Info($"wan: chat received sender={sender} text={text}");
                ShowToast(sender, text, "chat", 5500);
            }
        }
        catch (Exception e)
        {
            // A failed toast must never take the render thread down.
            AndroidLog.Error("wan: drain chat failed", e);
        }
    }

    /// <summary>
    /// Drains dswan session events (host left / guest left / guest joined) on the UI thread so toasts and
    /// <see cref="WanMultiplayer.Shutdown"/> never race the RmlUi context. Mirrors the PC host's DrainWanEvents:
    /// when the host leaves, the guest auto-disconnects. Called every presenter frame and every idle poll.
    /// </summary>
    public static void DrainWanEvents()
    {
        try
        {
            while (WanMultiplayer.TryDequeueEvent(out int eventType, out byte peerId))
            {
                switch (eventType)
                {
                    case WanMultiplayer.EvHostLeft:
                        AndroidLog.Info($"wan: event host-left peer={peerId}");
                        WanMultiplayer.Shutdown();
                        ShowToast("WAN 联机", "房主已关闭房间，联机已断开", "warning", 6000);
                        break;
                    case WanMultiplayer.EvGuestLeft:
                        AndroidLog.Info($"wan: event guest-left peer={peerId}");
                        ShowToast("WAN 联机", "客机已离开房间", "info", 4000);
                        break;
                    case WanMultiplayer.EvGuestJoined:
                        AndroidLog.Info($"wan: event guest-joined peer={peerId}");
                        ShowToast("WAN 联机", "客机已加入房间", "info", 4000);
                        break;
                    case WanMultiplayer.EvConnectedToHost:
                        AndroidLog.Info($"wan: event connected-to-host peer={peerId}");
                        WanMultiplayer.SetLocalNickname(AndroidHost.WanNickname);
                        WanMultiplayer.SendControl(AndroidHost.WanNickname, $"JOIN|{AndroidHost.WanNickname}");
                        break;
                    default:
                        AndroidLog.Info($"wan: event type={eventType} peer={peerId}");
                        break;
                }
            }
        }
        catch (Exception e)
        {
            AndroidLog.Error("wan: drain events failed", e);
        }
    }

    /// <summary>Writes a NUL-terminated UTF-8 string into a fixed telemetry/settings buffer (truncating to fit).</summary>
    internal static void WriteFixedUtf8Public(byte* dest, int capacity, string? value) => WriteFixedUtf8(dest, capacity, value);

    private static void WriteFixedUtf8(byte* dest, int capacity, string? value)
    {
        if (capacity <= 0)
        {
            return;
        }

        dest[0] = 0;
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(value);
        int copy = Math.Min(utf8.Length, capacity - 1);
        for (int i = 0; i < copy; i++)
        {
            dest[i] = utf8[i];
        }

        dest[copy] = 0;
    }

    /// <summary>Reads a NUL-terminated UTF-8 fixed buffer back into a string.</summary>
    private static string ReadFixedUtf8(byte* src, int capacity)
    {
        int length = 0;
        while (length < capacity && src[length] != 0)
        {
            length++;
        }

        return length == 0 ? "" : System.Text.Encoding.UTF8.GetString(src, length);
    }

    private static string ReadUtf8Arg(byte* path) =>
        path is null ? "" : Marshal.PtrToStringUTF8((IntPtr)path) ?? "";

    // 宿主侧(原生输入对话框 / 诊断广播 / 配置迁移)改过 WAN 设置后置位; 由 presenter 线程在下一次 Update 推回 RmlUi。
    private static volatile bool s_wanSettingsDirty;

    /// <summary>通知 UI 线程: 宿主的 WAN 设置已变, 下次 Update 时把新值同步给原生联机面板 (任意线程可调)。</summary>
    public static void MarkWanSettingsDirty() => s_wanSettingsDirty = true;

    /// <summary>
    /// 把宿主侧最新的 WAN 设置 (服务器地址 / 昵称 / UDP 端口) 推回原生 RmlUi 的 settings 镜像,
    /// 让联机面板的"当前服务器"等文本立即刷新。只能在 presenter 线程 (Update / OnAction) 调用。
    /// </summary>
    public static void PushWanSettingsToUi()
    {
        if (!Ready)
        {
            return;
        }

        var native = new UiBridge.Mm3UiSettings();
        UiBridge.mm3_ui_get_settings(&native);
        WriteFixedUtf8(native.WanServerUrl, 128, AndroidHost.WanServerUrl);
        WriteFixedUtf8(native.WanNickname, 32, AndroidHost.WanNickname);
        native.WanUdpPort = AndroidHost.WanUdpPort;
        UiBridge.mm3_ui_set_settings(&native);
    }

    public static void Update(float fps, long frames, bool running)
    {
        // 槽位动作(保存/读取/删除/切换)必须在 presenter 线程执行: 保存缩略图要调用
        // FrameRenderer.Render/TakeScreenshot, 而渲染器只在 presenter 线程(Present)上使用, 从 Android
        // 主线程的 OnAction 直接调用会和 Present 并发访问 Vulkan 导致闪退。与桌面主循环排空 action 队列同构。
        DrainPendingSlotActions();
        // 自定义金手指动作（保存/重载/打开/逐组开关/全部停用）：同样在 presenter 线程排空，避免碰 RmlUi / 写文件交叉。
        DrainPendingCheatActions();
        // 肉鸽远征动作队列与状态机：在 presenter 线程统一执行，保证 RmlUi 与 Vulkan 线程安全。
        DrainPendingRoguelikeActions();
        AndroidHost.TickRoguelike();
        // 联机事件/聊天: 与 PC 主循环一样在 UI 线程排空 dswan 队列 (只有 presenter 线程可以碰 RmlUi)。
        DrainWanEvents();
        if (!Ready)
        {
            return;
        }

        DrainWanMessages();
        DrainPendingToasts();
        DrainPendingTextInput();
        MetalMax3.Experimental.SoldierTrial.PresentNotice();
        MetalMax3.Experimental.ScrapTransfer.Draw();
        // 文件热重载 / 保存 / 开关分组后版本号自增，把最新正文与状态同步给原生 UI（与桌面端每帧调用一致）。
        SyncCustomCheatsUi(force: false);

        if (s_wanSettingsDirty)
        {
            s_wanSettingsDirty = false;
            PushWanSettingsToUi();
        }

        // 遥测读的是 WanMultiplayer (dswan) 的真实状态: WanActive 0=未联机 1=房主 2=客机,
        // WanPeerCount=在线客机数, WanRttMs=第一条已连接链路的 RTT, WanLink=LAN直连/P2P直连/中继/探测中。
        WanMultiplayer.GetTelemetry(out int wanActive, out int wanPeers, out int wanRttMs, out string wanCode, out string wanLink);
        WanMultiplayer.ProbeServerHealth(AndroidHost.WanServerUrl);
        WanMultiplayer.GetServerHealth(out int srvOnline, out int srvPingMs);
        WanMultiplayer.FetchLobbyRooms(AndroidHost.WanServerUrl, force: false);
        DrainWanLobbyRooms();
        AndroidHost.DrainWanControlMessages();
        AndroidHost.TickWanLobby();

        int scale3d = Math.Clamp(AndroidHost.Settings.RenderScale3D, 1, 4);
        int memMb = (int)(Environment.WorkingSet / (1024 * 1024));
        var telemetry = new UiBridge.Mm3DebugTelemetry
        {
            Fps = fps,
            CpuSpeedPct = fps * (100.0f / 59.83f),
            FrameMs = fps > 0.01f ? 1000.0f / fps : 0.0f,
            MaxFrameMs = 1000.0f / Math.Max(fps, 1.0f),
            FrameCount = (ulong)frames,
            Paused = AndroidHost.IsPaused ? 1 : 0,
            GameRunning = running ? 1 : 0,
            RomReady = AndroidHost.HasStoredRom ? 1 : 0,
            WinWidth = AndroidHost.SurfaceWidth,
            WinHeight = AndroidHost.SurfaceHeight,
            Scale3D = scale3d,
            RenderWidth3D = 256 * scale3d,
            RenderHeight3D = 192 * scale3d,
            SubmitMs = NDSRenderer.FrameRenderer.LastPresentMs,
            MemMb = memMb,
            WanActive = wanActive,
            WanForceRelay = AndroidHost.Settings.WanForceRelay ? 1 : 0,
            WanPeerCount = wanPeers,
            WanRttMs = wanRttMs,
            WanServerOnline = srvOnline,
            WanServerPingMs = srvPingMs,
        };

        // 战斗高清资产加载状态 -> 原生 UI 性能叠加小窗统一显示（与桌面 Program.cs BuildTelemetry 一致）。
        HdStatusOverlay.Snapshot(AndroidHost.Settings.HdStatusOverlay,
            out int hdStatus, out int hdMatched, out int hdTotal,
            out int hdHits, out int hdMs, out int hdCacheMb);
        telemetry.HdStatus = hdStatus;
        telemetry.HdMatched = hdMatched;
        telemetry.HdTotal = hdTotal;
        telemetry.HdCacheHits = hdHits;
        telemetry.HdMs = hdMs;
        telemetry.HdCacheMb = hdCacheMb;

        // fixed buffer 只能在 unsafe 里逐字节写: 链路类型(24) / 房号(16) / 当前信令服务器(128)。
        WriteFixedUtf8(telemetry.WanLink, 24, wanLink);
        WriteFixedUtf8(telemetry.WanCode, 16, wanCode);
        WriteFixedUtf8(telemetry.WanServer, 128, AndroidHost.WanServerUrl);

        UiBridge.mm3_ui_update(&telemetry);
    }

    /// <summary>Shows a RmlUi toast on the presenter thread. type: info / warning / chat (same kinds the PC host uses).</summary>
    private static void DrainWanLobbyRooms()
    {
        if (!Ready || !WanMultiplayer.TryConsumeLobbyRooms(out var rooms, out int revision))
        {
            return;
        }

        int n = Math.Min(rooms.Length, 32);
        var buf = new UiBridge.Mm3WanRoomInfo[Math.Max(1, n)];
        fixed (UiBridge.Mm3WanRoomInfo* ptr = buf)
        {
            for (int i = 0; i < n; i++)
            {
                var r = rooms[i];
                WriteFixedUtf8(ptr[i].Code, 16, r.Code);
                WriteFixedUtf8(ptr[i].Name, 64, r.Name);
                WriteFixedUtf8(ptr[i].Mode, 24, r.Mode);
                WriteFixedUtf8(ptr[i].ModeLabel, 48, r.ModeLabel);
                WriteFixedUtf8(ptr[i].ModeRule, 128, r.ModeRule);
                WriteFixedUtf8(ptr[i].HostName, 48, r.HostName);
                ptr[i].Players = r.Players;
                ptr[i].MaxPlayers = r.MaxPlayers;
                ptr[i].IsPublic = r.IsPublic ? 1 : 0;
                ptr[i].StatusFull = r.IsFull ? 1 : 0;
                ptr[i].AgeSeconds = r.AgeSeconds;
            }

            UiBridge.mm3_ui_set_wan_rooms(ptr, n, revision);
        }
    }

    public static void PublishWanSaveSlots(WanBatterySaveSlot[] slots, int defaultSlot)
    {
        if (!Ready)
        {
            return;
        }

        var native = new UiBridge.Mm3WanSaveSlotInfo[WanBatterySaveReader.SlotCount];
        fixed (UiBridge.Mm3WanSaveSlotInfo* ptr = native)
        {
            int count = Math.Min(slots.Length, WanBatterySaveReader.SlotCount);
            for (int i = 0; i < count; i++)
            {
                var s = slots[i];
                ptr[i].Valid = s.Valid ? 1 : 0;
                ptr[i].Slot = s.Slot;
                ptr[i].Level = s.Level;
                ptr[i].Tanks = s.Tanks;
                ptr[i].Wanted = s.Wanted;
                WriteFixedUtf8(ptr[i].Name, 32, s.Name);
                WriteFixedUtf8(ptr[i].Playtime, 16, s.Playtime);
                WriteFixedUtf8(ptr[i].Summary, 96, s.Summary);
                ptr[i].CharCount = 3;
                string[] cl = s.CharLabels ?? ["1号位", "2号位", "3号位"];
                WriteFixedUtf8(ptr[i].CharLabel0, 48, cl.Length > 0 ? cl[0] : "1号位");
                WriteFixedUtf8(ptr[i].CharLabel1, 48, cl.Length > 1 ? cl[1] : "2号位");
                WriteFixedUtf8(ptr[i].CharLabel2, 48, cl.Length > 2 ? cl[2] : "3号位");
            }

            UiBridge.mm3_ui_set_wan_save_slots(ptr, WanBatterySaveReader.SlotCount, defaultSlot);
        }
    }

    public static void PublishWanRoomState(UiBridge.Mm3WanRoomState state)
    {
        if (!Ready)
        {
            return;
        }

        UiBridge.mm3_ui_set_wan_room_state(&state);
    }

    public static void PublishWanMatchLoading(UiBridge.Mm3WanMatchLoadingState state)
    {
        if (!Ready)
        {
            return;
        }

        UiBridge.mm3_ui_set_wan_match_loading(&state);
    }

    public static void CloseWanWindowAndPrelaunch()
    {
        if (!Ready)
        {
            return;
        }

        UiBridge.mm3_ui_close_wan_window();
        UiBridge.mm3_ui_hide_prelaunch();
    }

    public static void ShowToast(string title, string message, string type = "info", int durationMs = 2500)
    {
        if (!Ready)
        {
            return;
        }

        // ShowToast 可能从 Android 主线程(OnAction)或后台线程调用；统一入队到 presenter 线程执行，避免并发碰 RmlUi 崩溃。
        s_pendingToasts.Enqueue((title, message, type, durationMs));
    }

    private static void DrainPendingToasts()
    {
        while (s_pendingToasts.TryDequeue(out var t))
        {
            UiBridge.mm3_ui_show_toast(t.Type, t.Title, t.Message, t.DurationMs);
        }
    }

    private static UiBridge.Mm3UiSettings BuildSettings()
    {
        var settings = new UiBridge.Mm3UiSettings();
        var current = AndroidHost.Settings;
        settings.Language = 0; // zh-CN, matches the default UI language
        settings.ScreenLayout = current.Layout;
        settings.SwapScreens = current.SwapScreens ? 1 : 0;
        settings.WindowScale = 1;
        settings.Fullscreen = 1;
        settings.MarginWidth = current.MarginWidth;
        settings.Volume = current.Volume;
        settings.Muted = current.Muted ? 1 : 0;
        settings.SkipLauncher = 0; // show the RmlUi launcher, like the desktop build
        settings.UiScale = 0.0f;    // auto: derive from display density
        settings.PipCorner = current.PipCorner;
        settings.PipSize = current.PipSize;
        settings.PipPreferOutside = current.PipPreferOutside ? 1 : 0;
        settings.GraphicsFilter = Math.Clamp(current.Filter, 0, 12);
        settings.FilterStrength = Math.Clamp(current.FilterStrength, 0, 100);
        settings.BottomFilter = Math.Clamp(current.BottomFilter, 0, 12);
        settings.BottomFilterStrength = Math.Clamp(current.BottomFilterStrength, 0, 100);
        settings.FastForwardSpeed = 0;
        settings.PauseUnfocused = 0;
        settings.BattleHudSplit = current.BattleHudSplit ? 1 : 0;
        settings.HorizontalSplitBias = Math.Clamp(current.HorizontalSplit + 151, 1, 301);
        settings.HorizontalSmallPosBias = Math.Clamp(current.HorizontalSmallPos + 1, 1, 3);
        settings.RenderScale3D = Math.Clamp(current.RenderScale3D, 1, 4);
        settings.HdBattleBg = current.HdBattleBg ? 1 : 0;
        settings.Fps120Experimental = current.Fps120Experimental ? 1 : 0;
        settings.FieldCameraDist = Math.Clamp(current.FieldCameraDist, 0, 3);
        settings.BattleCameraZoom = Math.Clamp(current.BattleCameraZoom, 0, 3);
        settings.TankMenuYSwitch = current.TankMenuYSwitch ? 1 : 0;
        settings.EnemyHpScope = Math.Clamp(current.EnemyHpScope, 0, 3);
        settings.EnemyHpStyle = Math.Clamp(current.EnemyHpStyle, 0, 2);
        settings.EncounterRateOpt = current.EncounterRateOpt ? 1 : 0;
        // 与 SettingsWindow::hide() 的重启判定字段对齐，避免重启后被 BuildSettings() 清零。
        settings.RmiWindowed = current.RmiWindowed ? 1 : 0;
        settings.RmiWindowedDebug = current.RmiWindowedDebug ? 1 : 0;
        settings.NpcDialogueGlyphDebug = current.NpcDialogueGlyphDebug ? 1 : 0;
        settings.DisabledNpcDialogueModes = current.DisabledNpcDialogueModes;
        settings.HdDialogText = current.HdDialogText ? 1 : 0;
        settings.HdDialogFont = Math.Clamp(current.HdDialogFont, 0, 3);
        settings.HdDialogSize = Math.Clamp(current.HdDialogSize, 0, 4);
        settings.HdDialogTint = Math.Clamp(current.HdDialogTint, 0, 4);
        settings.StampShopSellUi = current.StampShopSellUi ? 1 : 0;
        settings.StampShopSellUiDebug = current.StampShopSellUiDebug ? 1 : 0;
        settings.Subjobs = current.Subjobs ? 1 : 0;
        settings.SubjobDedup = current.SubjobDedup ? 1 : 0;
        settings.ScrapTransfer = current.ScrapTransfer ? 1 : 0;
        settings.NgDifficulty = current.NgDifficulty ? 1 : 0;
        // 与桌面 Settings.ToNative 对齐：补全剩余 Mm3UiSettings 字段，避免清空数据后被置 0。
        settings.PipBorderWidthBias = Math.Clamp(current.PipBorderWidth, NDSRenderer.ViewOptions.MinPipBorderWidth, NDSRenderer.ViewOptions.MaxPipBorderWidth)
            - NDSRenderer.ViewOptions.MinPipBorderWidth + 1;
        settings.TankReplaceConfirm = current.TankReplaceConfirm ? 1 : 0;
        settings.UiStyle = current.UiStyle == 2 ? 2 : 1;
        settings.BattleActionGap = Math.Clamp(current.BattleActionGap, 1, 4);
        settings.BattleMessageSpeed = current.BattleMessageSpeed == -1 ? -1 : Math.Clamp(current.BattleMessageSpeed, 1, 4);
        settings.BattleAnimationSpeed = current.BattleAnimationSpeed == 2 ? 2 : 1;
        settings.BattleSettlement = current.BattleSettlement ? 1 : 0;
        settings.BattleBikeSkills = current.BattleBikeSkills ? 1 : 0;
        settings.EnemyForceDefaults = current.EnemyForceDefaults ? 1 : 0;
        settings.EnemyHpPct = Math.Clamp(current.EnemyHpPct, 1, 1000000);
        settings.EnemyAttackPct = Math.Clamp(current.EnemyAttackPct, 1, 6553500);
        settings.EnemyDefensePct = Math.Clamp(current.EnemyDefensePct, 1, 6553500);
        settings.EnemySpeedPct = Math.Clamp(current.EnemySpeedPct, 1, 6553500);
        settings.EnemyStatsHud = current.EnemyStatsHud ? 1 : 0;
        settings.BattleActorHighlight = current.BattleActorHighlight ? 1 : 0;
        settings.ActorColor = Math.Clamp(current.ActorColor, 0, 7);
        settings.ActorSpeed = Math.Clamp(current.ActorSpeed, 0, 200);
        settings.ActorWidth = Math.Clamp(current.ActorWidth, 50, 200);
        settings.ActorRed = Math.Clamp(current.ActorRed, 0, 255);
        settings.ActorGreen = Math.Clamp(current.ActorGreen, 0, 255);
        settings.ActorBlue = Math.Clamp(current.ActorBlue, 0, 255);
        settings.BattleCommands = current.BattleCommands ? 1 : 0;
        settings.AllowUnsafeSavestate = current.AllowUnsafeSavestate ? 1 : 0;
        // 1.9.2 主分支合并：遇敌转场、图鉴/赏金首诱敌、快捷攻击记忆与变身控制（与桌面 Settings.ToNative 对齐）。
        settings.BattleTransitionMode = Math.Clamp(current.BattleTransitionMode, 0, 9) + 1;
        settings.BattleTransitionStrength = Math.Clamp(current.BattleTransitionStrength, 1, 100);
        settings.GuideEncounter = current.GuideEncounter ? 1 : 0;
        settings.BountyEncounter = current.BountyEncounter ? 1 : 0;
        settings.GuideEncounterMixNeighbors = current.GuideEncounterMixNeighbors ? 1 : 0;
        settings.GuideEncounterMaxEnemies = Math.Clamp(current.GuideEncounterMaxEnemies, 1, GuideEncounterInput.MaxCatalogEnemies);
        settings.BattleAttackMemoryMode = Math.Clamp(current.BattleAttackMemoryMode, 0, 2);
        settings.BattleTransformControl = current.BattleTransformControl ? 1 : 0;
        settings.BattleTransformAutoRelease = current.BattleTransformAutoRelease ? 1 : 0;
        settings.BattleTransformReleaseHpPercent = Math.Clamp(current.BattleTransformReleaseHpPercent, 0, 99);
        settings.BattleRoarArmorPercent = Math.Clamp(current.BattleRoarArmorPercent, 0, 100);
        settings.BattleRoarExtraActionPercent = Math.Clamp(current.BattleRoarExtraActionPercent, 0, 100);
        settings.BattleSteelClawDamagePercent = Math.Clamp(current.BattleSteelClawDamagePercent, 10, 300);
        settings.BattleAtSlashDamagePercent = Math.Clamp(current.BattleAtSlashDamagePercent, 10, 300);
        settings.BattleHunterKillerDamagePercent = Math.Clamp(current.BattleHunterKillerDamagePercent, 10, 300);
        // 战斗调试与 HD 加载状态叠加层：与桌面 Settings.ToNative 对齐。
        settings.BattleEnemyHpOverride = Math.Clamp(current.EnemyHpOverride, 0, 65535);
        settings.BattleEnemyDamageMult = Math.Clamp(current.EnemyDamageMultiplier, 1, 5);
        settings.HdStatusOverlay = current.HdStatusOverlay ? 1 : 0;
        // 载具共乘：与桌面 Settings.ToNative 对齐，座位上限逐项裁剪到 1..4。
        settings.VehiclePassengers = current.VehiclePassengers ? 1 : 0;
        settings.AllowDogVehicle = current.AllowDogVehicle ? 1 : 0;
        for (int i = 0; i < 15; i++)
        {
            settings.VehicleSeatLimits[i] = Math.Clamp(current.VehicleSeatLimits[i], 1, 4);
        }
        // WAN 联机: 服务器/端口/昵称/强制中继开关传入 RmlUi 面板 (与 PC 端 Settings.ToNative 对齐)。
        settings.WanUdpPort = Math.Clamp(current.WanUdpPort, 1, 65535);
        WriteFixedUtf8(settings.WanServerUrl, 128, AndroidHost.WanServerUrl);
        WriteFixedUtf8(settings.WanNickname, 32, AndroidHost.WanNickname);
        // 与 PC 端 Settings.cs / defaults.ini 对齐：性能叠加层默认关闭，并支持在设置中开关与持久化。
        settings.ShowPerfOverlay = current.ShowPerfOverlay ? 1 : 0;
        settings.OverlayFlags = current.OverlayFlags & 0x0F;
        // 金手指：与桌面 Settings.ToNative 对齐，拆成低/高 32 位传给原生 UI（持久化值来自 android.ini）。
        settings.CheatFlags = (uint)(current.CheatFlags & 0xFFFFFFFFUL);
        settings.CheatFlagsHi = (uint)((current.CheatFlags >> 32) & AndroidSettings.CheatFlagsHiMask);
        return settings;
    }

    /// <summary>Reads the settings the user changed inside the RmlUi UI back into the Android host.</summary>
    public static void PullSettings()
    {
        if (!Ready)
        {
            return;
        }

        var native = new UiBridge.Mm3UiSettings();
        UiBridge.mm3_ui_get_settings(&native);
        var current = AndroidHost.Settings;
        current.Layout = native.ScreenLayout;
        current.SwapScreens = native.SwapScreens != 0;
        current.MarginWidth = native.MarginWidth;
        current.Volume = native.Volume;
        current.Muted = native.Muted != 0;
        current.PipCorner = native.PipCorner;
        current.PipSize = native.PipSize;
        bool oldPipPreferOutside = current.PipPreferOutside;
        current.PipPreferOutside = native.PipPreferOutside != 0;
        AndroidHost.OnPipPreferOutsideChanged(oldPipPreferOutside, current.PipPreferOutside);
        current.Filter = Math.Clamp(native.GraphicsFilter, 0, 12);
        if (native.FilterStrength is >= 1 and <= 100)
        {
            current.FilterStrength = native.FilterStrength;
        }
        current.BottomFilter = Math.Clamp(native.BottomFilter, 0, 12);
        if (native.BottomFilterStrength is >= 1 and <= 100)
        {
            current.BottomFilterStrength = native.BottomFilterStrength;
        }
        current.BattleHudSplit = native.BattleHudSplit != 0;
        if (native.HorizontalSplitBias is >= 1 and <= 301)
        {
            current.HorizontalSplit = native.HorizontalSplitBias - 151;
        }
        if (native.HorizontalSmallPosBias is >= 1 and <= 3)
        {
            current.HorizontalSmallPos = native.HorizontalSmallPosBias - 1;
        }
        int newScale3d = Math.Clamp(native.RenderScale3D, 1, 4);
        if (newScale3d != current.RenderScale3D)
        {
            current.RenderScale3D = newScale3d;
            current.RenderScale = newScale3d;
        }
        current.HdBattleBg = native.HdBattleBg != 0;
        current.Fps120Experimental = native.Fps120Experimental != 0;
        current.FieldCameraDist = Math.Clamp(native.FieldCameraDist, 0, 3);
        current.BattleCameraZoom = Math.Clamp(native.BattleCameraZoom, 0, 3);
        current.TankMenuYSwitch = native.TankMenuYSwitch != 0;
        current.EnemyHpScope = Math.Clamp(native.EnemyHpScope, 0, 3);
        current.EnemyHpStyle = Math.Clamp(native.EnemyHpStyle, 0, 2);
        current.EncounterRateOpt = native.EncounterRateOpt != 0;
        // 与桌面 Settings.FromNative 对齐，持久化需重启生效的实验性设置。
        current.RmiWindowed = native.RmiWindowed != 0;
        current.RmiWindowedDebug = native.RmiWindowedDebug != 0;
        current.NpcDialogueGlyphDebug = native.NpcDialogueGlyphDebug != 0;
        current.DisabledNpcDialogueModes = native.DisabledNpcDialogueModes;
        current.HdDialogText = native.HdDialogText != 0;
        current.HdDialogFont = Math.Clamp(native.HdDialogFont, 0, 3);
        current.HdDialogSize = Math.Clamp(native.HdDialogSize, 0, 4);
        current.HdDialogTint = Math.Clamp(native.HdDialogTint, 0, 4);
        current.StampShopSellUi = native.StampShopSellUi != 0;
        current.StampShopSellUiDebug = native.StampShopSellUiDebug != 0;
        current.Subjobs = native.Subjobs != 0;
        current.SubjobDedup = native.SubjobDedup != 0;
        current.ScrapTransfer = native.ScrapTransfer != 0;
        current.NgDifficulty = native.NgDifficulty != 0;
        // 与桌面 Settings.FromNative 对齐：回写剩余 Mm3UiSettings 字段并持久化到 android.ini。
        if (native.PipBorderWidthBias is >= 1 and <= 65)
        {
            current.PipBorderWidth = native.PipBorderWidthBias + NDSRenderer.ViewOptions.MinPipBorderWidth - 1;
        }
        current.TankReplaceConfirm = native.TankReplaceConfirm != 0;
        if (native.UiStyle is 1 or 2)
        {
            current.UiStyle = native.UiStyle;
        }
        if (native.BattleActionGap > 0) current.BattleActionGap = Math.Clamp(native.BattleActionGap, 1, 4);
        if (native.BattleMessageSpeed != 0) current.BattleMessageSpeed = native.BattleMessageSpeed == -1 ? -1 : Math.Clamp(native.BattleMessageSpeed, 1, 4);
        if (native.BattleAnimationSpeed > 0) current.BattleAnimationSpeed = native.BattleAnimationSpeed == 2 ? 2 : 1;
        current.BattleSettlement = native.BattleSettlement != 0;
        current.BattleBikeSkills = native.BattleBikeSkills != 0;
        current.EnemyForceDefaults = native.EnemyForceDefaults != 0;
        if (native.EnemyHpPct > 0) current.EnemyHpPct = Math.Clamp(native.EnemyHpPct, 1, 1000000);
        if (native.EnemyAttackPct > 0) current.EnemyAttackPct = Math.Clamp(native.EnemyAttackPct, 1, 6553500);
        if (native.EnemyDefensePct > 0) current.EnemyDefensePct = Math.Clamp(native.EnemyDefensePct, 1, 6553500);
        if (native.EnemySpeedPct > 0) current.EnemySpeedPct = Math.Clamp(native.EnemySpeedPct, 1, 6553500);
        if (native.EnemyHpPct > 0) current.EnemyStatsHud = native.EnemyStatsHud != 0;
        current.BattleActorHighlight = native.BattleActorHighlight != 0;
        current.ActorColor = Math.Clamp(native.ActorColor, 0, 7);
        current.ActorSpeed = Math.Clamp(native.ActorSpeed, 0, 200);
        current.ActorWidth = Math.Clamp(native.ActorWidth, 50, 200);
        current.ActorRed = Math.Clamp(native.ActorRed, 0, 255);
        current.ActorGreen = Math.Clamp(native.ActorGreen, 0, 255);
        current.ActorBlue = Math.Clamp(native.ActorBlue, 0, 255);
        current.BattleCommands = native.BattleCommands != 0;
        current.AllowUnsafeSavestate = native.AllowUnsafeSavestate != 0;
        current.ShowPerfOverlay = native.ShowPerfOverlay != 0;
        current.OverlayFlags = native.OverlayFlags & 0x0F;
        // 与桌面 Settings.FromNative 对齐：模式 1..10 → 内部 0..9，强度 1..100；其余为直接映射。
        if (native.BattleTransitionMode is >= 1 and <= 10)
        {
            current.BattleTransitionMode = native.BattleTransitionMode - 1;
        }
        if (native.BattleTransitionStrength is >= 1 and <= 100)
        {
            current.BattleTransitionStrength = native.BattleTransitionStrength;
        }
        current.GuideEncounter = native.GuideEncounter != 0;
        current.BountyEncounter = native.BountyEncounter != 0;
        current.GuideEncounterMixNeighbors = native.GuideEncounterMixNeighbors != 0;
        current.GuideEncounterMaxEnemies = Math.Clamp(native.GuideEncounterMaxEnemies, 1, GuideEncounterInput.MaxCatalogEnemies);
        current.BattleAttackMemoryMode = Math.Clamp(native.BattleAttackMemoryMode, 0, 2);
        current.BattleTransformControl = native.BattleTransformControl != 0;
        current.BattleTransformAutoRelease = native.BattleTransformAutoRelease != 0;
        current.BattleTransformReleaseHpPercent = Math.Clamp(native.BattleTransformReleaseHpPercent, 0, 99);
        current.BattleRoarArmorPercent = Math.Clamp(native.BattleRoarArmorPercent, 0, 100);
        current.BattleRoarExtraActionPercent = Math.Clamp(native.BattleRoarExtraActionPercent, 0, 100);
        current.BattleSteelClawDamagePercent = Math.Clamp(native.BattleSteelClawDamagePercent, 10, 300);
        current.BattleAtSlashDamagePercent = Math.Clamp(native.BattleAtSlashDamagePercent, 10, 300);
        current.BattleHunterKillerDamagePercent = Math.Clamp(native.BattleHunterKillerDamagePercent, 10, 300);
        // 金手指：与桌面 Settings.FromNative 对齐，把 UI 勾选的位掩码写回 AndroidSettings（再落盘 android.ini）。
        current.CheatFlags = ((ulong)native.CheatFlags) |
                              (((ulong)(native.CheatFlagsHi & AndroidSettings.CheatFlagsHiMask)) << 32);
        current.CheatFlags &= AndroidSettings.CheatFlagsMask;
        // 与桌面 Settings.FromNative 对齐：全 0 表示旧版原生 UI 没有写这组字段，保留 android.ini 已加载的值。
        if (native.BattleEnemyHpOverride != 0 || native.BattleEnemyDamageMult != 0)
        {
            current.EnemyHpOverride = Math.Clamp(native.BattleEnemyHpOverride, 0, 65535);
            current.EnemyDamageMultiplier = Math.Clamp(native.BattleEnemyDamageMult, 1, 5);
        }
        current.HdStatusOverlay = native.HdStatusOverlay != 0;
        current.VehiclePassengers = native.VehiclePassengers != 0;
        // 与桌面 Settings.FromNative 对齐：全 0 表示旧版原生 UI 没有写这组字段，保留 android.ini 已加载的值。
        var vehicleNative = native; // 局部可寻址副本，fixed 缓冲区才能逐项读取。
        bool legacyVehicleOptions = true;
        for (int i = 0; i < 15; i++)
        {
            if (vehicleNative.VehicleSeatLimits[i] != 0)
            {
                legacyVehicleOptions = false;
                break;
            }
        }
        if (!legacyVehicleOptions)
        {
            current.AllowDogVehicle = vehicleNative.AllowDogVehicle != 0;
            for (int i = 0; i < 15; i++)
            {
                current.VehicleSeatLimits[i] = Math.Clamp(vehicleNative.VehicleSeatLimits[i], 1, 4);
            }
        }
        // WAN 联机字段: 面板/动作改过的值回写到 AndroidSettings (再经 SaveAndApplySettings 落盘 android.ini)。
        if (native.WanUdpPort is >= 1 and <= 65535)
        {
            current.WanUdpPort = native.WanUdpPort;
        }
        string wanServer = ReadFixedUtf8(native.WanServerUrl, 128).Trim();
        if (wanServer.Length > 0)
        {
            current.WanServerUrl = wanServer;
        }
        string wanNickname = ReadFixedUtf8(native.WanNickname, 32).Trim();
        if (wanNickname.Length > 0)
        {
            current.WanNickname = wanNickname;
        }
        AndroidHost.SaveAndApplySettings();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAction(int action, int arg, byte* path)
    {
        try
        {
            switch ((Mm3Action)action)
            {
                case Mm3Action.LaunchGame:
                    if (string.Equals(ReadUtf8Arg(path), "roguelike", StringComparison.OrdinalIgnoreCase))
                    {
                        s_pendingRoguelikeActions.Enqueue("__launch__");
                    }
                    else
                    {
                        AndroidHost.StartGameFromUi();
                    }
                    break;
                case Mm3Action.Roguelike:
                    s_pendingRoguelikeActions.Enqueue(ReadUtf8Arg(path));
                    break;
                case Mm3Action.ResumeGame:
                    AndroidHost.SetPausedFromUi(false);
                    break;
                case Mm3Action.PauseGame:
                    AndroidHost.SetPausedFromUi(true);
                    break;
                case Mm3Action.ResetGame:
                    AndroidHost.RequestPauseToggle();
                    break;
                case Mm3Action.Quit:
                    AndroidHost.RequestQuit();
                    break;
                case Mm3Action.RestartApp:
                    AndroidHost.RequestRestart();
                    break;
                case Mm3Action.SettingsChanged:
                    PullSettings();
                    break;
                case Mm3Action.ToggleFullscreen:
                case Mm3Action.CycleLayout:
                case Mm3Action.ToggleSwap:
                case Mm3Action.CycleFilter:
                case Mm3Action.SelectRom:
                case Mm3Action.ImportSave:
                case Mm3Action.ExportSave:
                    AndroidLog.Info($"UI action {(Mm3Action)action} arg={arg}");
                    break;
                // 联机动作: RmlUi 面板的「创建房间 / 加入 / 离开 / 复制房号 / 切服务器 / 强制中继 / 聊天」。
                // 全部走 WanMultiplayer (P/Invoke "dswan" → libdswan.so), 与 PC 端同一套实现、同一套 UI 动作。
                case Mm3Action.WanOpenLobby:
                    AndroidHost.WanOpenLobby();
                    break;

                case Mm3Action.WanRefreshRooms:
                    AndroidHost.WanRefreshRooms();
                    break;

                case Mm3Action.WanSelectSave:
                    AndroidHost.WanSelectSave(arg);
                    break;

                case Mm3Action.WanSelectChar:
                    AndroidHost.WanSelectChar(arg);
                    break;

                case Mm3Action.WanSetReady:
                {
                    var (ok, message) = AndroidHost.WanSetReady(arg != 0);
                    if (!string.IsNullOrEmpty(message))
                    {
                        ShowToast("联机对战", message, ok ? "wan_sys" : "warning", 3500);
                    }
                    break;
                }

                case Mm3Action.WanGuestReady:
                {
                    var (ok, message) = AndroidHost.WanSetReady(true);
                    if (!string.IsNullOrEmpty(message))
                    {
                        ShowToast("联机对战", message, ok ? "wan_sys" : "warning", 3500);
                    }
                    break;
                }

                case Mm3Action.WanStartBattle:
                    AndroidHost.WanStartBattle();
                    break;

                case Mm3Action.WanHost:
                {
                    var (ok, message) = AndroidHost.WanHost(ReadUtf8Arg(path));
                    ShowToast("WAN 联机", message, ok ? "info" : "warning", 5000);
                    break;
                }

                case Mm3Action.WanJoin:
                {
                    string code = ReadUtf8Arg(path);
                    var (ok, message) = AndroidHost.WanJoin(code);
                    ShowToast("WAN 联机", message, ok ? "info" : "warning", 5000);
                    break;
                }

                case Mm3Action.WanLeave:
                    AndroidHost.WanLeave();
                    ShowToast("WAN 联机", "已断开联机", "info", 3000);
                    break;

                case Mm3Action.WanSendChat:
                {
                    string chat = ReadUtf8Arg(path).Trim();
                    if (chat.Length == 0)
                    {
                        break;
                    }

                    var (ok, message) = AndroidHost.WanSendChat(chat);
                    if (ok)
                    {
                        ShowToast($"我 ({AndroidHost.WanNickname})", chat, "chat", 5500);
                    }
                    else
                    {
                        ShowToast("聊天", message, "warning", 4000);
                    }

                    break;
                }
                case Mm3Action.WanCopyCode:
                {
                    string code = WanMultiplayer.RoomCode;
                    if (!WanMultiplayer.IsActive || string.IsNullOrEmpty(code))
                    {
                        ShowToast("WAN 联机", "当前没有可复制的房间码。", "warning", 3000);
                    }
                    else
                    {
                        bool copied = AndroidHost.CopyToClipboard(code);
                        ShowToast("WAN 联机", copied ? $"已复制房间码: {code}" : $"房间码: {code}（复制失败）", "info", 3000);
                    }

                    break;
                }

                case Mm3Action.WanSetServer:
                {
                    // arg: 1 = 局域网预设, 2 = 本机预设, 其它 = 恢复默认服务器 (与 PC 的 WanSetServer 一致)。
                    string url = AndroidHost.WanSetServer(arg);
                    ShowToast("WAN 服务器", url, "info", 3000);
                    break;
                }

                case Mm3Action.WanToggleRelay:
                {
                    bool relay = AndroidHost.WanToggleRelay();
                    ShowToast("WAN 中继", relay ? "强制中继: 开启" : "强制中继: 关闭", "info", 3000);
                    break;
                }

                // 安卓专属: 原生 EditText 对话框输入服务器地址 / 房间码 (RmlUi 在安卓上没有软键盘, 不能直接编辑文本)。
                case Mm3Action.WanEditServer:
                    AndroidHost.ShowWanServerDialog();
                    break;

                case Mm3Action.WanJoinPrompt:
                    AndroidHost.ShowWanJoinDialog();
                    break;

                // 自定义金手指（文件驱动 / AR 码）：与桌面端 Program.ProcessActionQueue 同一套行为。
                // 入队后交给 presenter 线程执行（写文件 + 调原生 UI 推正文/状态），此处只拷贝 path 参数。
                case Mm3Action.CustomCheatsSave:
                case Mm3Action.CustomCheatsOpen:
                case Mm3Action.CustomCheatsToggle:
                    s_pendingCheatActions.Enqueue(((Mm3Action)action, arg, ReadUtf8Arg(path)));
                    break;
                case Mm3Action.CustomCheatsReload:
                case Mm3Action.CustomCheatsDisableAll:
                    s_pendingCheatActions.Enqueue(((Mm3Action)action, arg, null));
                    break;

                // 即时存档槽位（与桌面端 Program.ProcessActionQueue 同一套行为）。本回调在 Android 主线程
                // (触摸事件 → mm3_ui_android_pointer → RmlUi → emit) 同步执行; 保存要抓缩略图(碰渲染器)、
                // 读取要停/重建游戏线程, 都不能在这里直接做 —— 只入队, 交给 presenter 线程排空执行。
                case Mm3Action.SaveSlot:
                case Mm3Action.LoadSlot:
                case Mm3Action.NextSlot:
                case Mm3Action.PrevSlot:
                case Mm3Action.DeleteSlot:
                case Mm3Action.SetSlot:
                    s_pendingSlotActions.Enqueue(((Mm3Action)action, arg));
                    break;

                case Mm3Action.LoadAutoSave:
                case Mm3Action.DeleteAutoSave:
                case Mm3Action.PromoteAutoSave:
                case Mm3Action.ToggleAutoSave:
                    s_pendingAutoSaveActions.Enqueue(((Mm3Action)action, arg, ReadUtf8Arg(path)));
                    break;

                case Mm3Action.EditCustomLayout:
                    AndroidHost.RequestEditCustomLayout();
                    break;

                default:
                    break;
            }
        }
        catch (Exception e)
        {
            AndroidLog.Error("UI action failed", e);
        }
    }

    // 槽位动作队列: OnAction(Android 主线程) 入队, presenter 线程 (Update / 暂停分支) 排空执行。
    private static readonly System.Collections.Concurrent.ConcurrentQueue<(Mm3Action Action, int Arg)> s_pendingSlotActions = new();
    private static readonly System.Collections.Concurrent.ConcurrentQueue<(Mm3Action Action, int Arg, string? Path)> s_pendingAutoSaveActions = new();

    // 自定义金手指动作队列（OnAction 主线程入队，presenter 线程排空；path 已在入队时从原生缓冲区拷成托管字符串）。
    private static readonly System.Collections.Concurrent.ConcurrentQueue<(Mm3Action Action, int Arg, string? Path)> s_pendingCheatActions = new();
    // 肉鸽远征动作队列（OnAction 主线程入队，presenter 线程排空执行）。
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> s_pendingRoguelikeActions = new();
    private static long s_customCheatsUiVersion = -1;

    /// <summary>
    /// 把自定义金手指正文/状态同步给原生 UI（与 PC 端 Program.SyncCustomCheatsUi 同构）：只在 CustomCheats.Version
    /// 变化或强制时拷贝，避免每帧分配。必须在 presenter 线程调用。
    /// </summary>
    private static void SyncCustomCheatsUi(bool force)
    {
        if (!Ready)
        {
            return;
        }

        long version = CustomCheats.Version;
        if (!force && version == s_customCheatsUiVersion)
        {
            return;
        }

        s_customCheatsUiVersion = version;
        UiBridge.mm3_ui_set_custom_cheats_text(CustomCheats.CurrentText);
        UiBridge.mm3_ui_set_custom_cheats_status(CustomCheats.Status);
    }

    private readonly record struct PendingTextInputResult(int Seq, bool Committed, string Text);

    private static readonly System.Collections.Concurrent.ConcurrentQueue<PendingTextInputResult> s_pendingTextInputResults = new();
    private static readonly byte[] s_textInputBuf = new byte[4096];

    private static void DrainPendingTextInput()
    {
        while (s_pendingTextInputResults.TryDequeue(out var result))
        {
            try
            {
                UiBridgeAndroid.mm3_ui_android_commit_text_input(
                    result.Seq, result.Committed ? 1 : 0, result.Text);
            }
            catch (Exception e)
            {
                AndroidLog.Error("rml text input commit failed", e);
            }
        }

        if (UiBridgeAndroid.mm3_ui_android_poll_text_input(
                out int seq, out int isNumber, out int maxLen, s_textInputBuf, s_textInputBuf.Length) != 0)
        {
            int nul = Array.IndexOf(s_textInputBuf, (byte)0);
            int len = nul >= 0 ? nul : s_textInputBuf.Length;
            string initial = System.Text.Encoding.UTF8.GetString(s_textInputBuf, 0, len);
            AndroidHost.ShowRmlTextInputDialog(seq, isNumber != 0, maxLen, initial,
                (resSeq, committed, text) =>
                    s_pendingTextInputResults.Enqueue(new PendingTextInputResult(resSeq, committed, text)));
        }
    }

    /// <summary>
    /// Drains queued custom-cheat actions on the presenter thread (same role as the desktop ProcessActionQueue).
    /// Must not be called while the native UI lock is held.
    /// </summary>
    public static void DrainPendingCheatActions()
    {
        while (s_pendingCheatActions.TryDequeue(out var pending))
        {
            try
            {
                switch (pending.Action)
                {
                    case Mm3Action.CustomCheatsSave:
                    {
                        // 菜单内编辑器点击保存：path 为整段 UTF-8 文本，由宿主落盘并立即重载生效。
                        bool saved = CustomCheats.SaveText(pending.Path ?? "", out string saveSummary);
                        SyncCustomCheatsUi(force: true);
                        ShowToast("自定义金手指", saveSummary, saved ? "info" : "warning", 4500);
                        break;
                    }
                    case Mm3Action.CustomCheatsReload:
                    {
                        CustomCheats.ReloadNow(out string reloadSummary);
                        SyncCustomCheatsUi(force: true);
                        ShowToast("自定义金手指", reloadSummary, "info", 4500);
                        break;
                    }
                    case Mm3Action.CustomCheatsOpen:
                        // RmlUi 的多行输入框在安卓上没有软键盘，改用系统原生多行 EditText 对话框编辑。
                        AndroidHost.ShowCustomCheatsDialog();
                        break;
                    case Mm3Action.CustomCheatsToggle:
                    {
                        int sectionIndex = pending.Arg >> 1;
                        bool enabled = (pending.Arg & 1) != 0;
                        bool toggled = CustomCheats.SetSectionEnabled(
                            sectionIndex, pending.Path ?? "", enabled, out string toggleSummary);
                        SyncCustomCheatsUi(force: true);
                        if (!toggled)
                        {
                            ShowToast("自定义金手指", toggleSummary, "warning", 4500);
                        }
                        break;
                    }
                    case Mm3Action.CustomCheatsDisableAll:
                    {
                        bool disabled = CustomCheats.DisableAllSections(out string disableSummary);
                        SyncCustomCheatsUi(force: true);
                        ShowToast("自定义金手指", disableSummary, disabled ? "info" : "warning", 4500);
                        break;
                    }
                }
            }
            catch (Exception e)
            {
                AndroidLog.Error($"cheat action {pending.Action} failed", e);
            }
        }
    }

    /// <summary>
    /// Drains queued save-slot actions on the presenter thread (the same role as the desktop
    /// <c>ProcessActionQueue</c>). MUST NOT be called while the native UI lock is held: the actions call back into
    /// <see cref="ShowToast"/> / <c>mm3_ui_set_save_slots</c>.
    /// </summary>
    public static void RequestToggleRoguelike() => s_pendingRoguelikeActions.Enqueue("__toggle__");

    public static void DrainPendingRoguelikeActions()
    {
        while (s_pendingRoguelikeActions.TryDequeue(out var cmd))
        {
            try
            {
                if (cmd == "__launch__")
                {
                    AndroidHost.StartRoguelikeFromUi();
                }
                else if (cmd == "__toggle__")
                {
                    MetalMax3.Roguelike.RoguelikeRuntime.ToggleOverlayFromHost();
                }
                else
                {
                    AndroidHost.HandleRoguelikeCommand(cmd);
                }
            }
            catch (Exception e)
            {
                AndroidLog.Error($"roguelike action '{cmd}' failed", e);
            }
        }
    }

    public static void DrainPendingSlotActions()
    {
        while (s_pendingSlotActions.TryDequeue(out var pending))
        {
            try
            {
                switch (pending.Action)
                {
                    case Mm3Action.SaveSlot:
                        AndroidHost.SaveSlot(pending.Arg);
                        break;
                    case Mm3Action.LoadSlot:
                        AndroidHost.LoadSlot(pending.Arg);
                        break;
                    case Mm3Action.NextSlot:
                        AndroidHost.NextSlot();
                        break;
                    case Mm3Action.PrevSlot:
                        AndroidHost.PrevSlot();
                        break;
                    case Mm3Action.DeleteSlot:
                        AndroidHost.DeleteSlot(pending.Arg);
                        break;
                    case Mm3Action.SetSlot:
                        AndroidHost.SetSlot(pending.Arg);
                        break;
                }
            }
            catch (Exception e)
            {
                AndroidLog.Error($"slot action {pending.Action} failed", e);
            }
        }

        while (s_pendingAutoSaveActions.TryDequeue(out var auto))
        {
            try
            {
                switch (auto.Action)
                {
                    case Mm3Action.LoadAutoSave:
                        AndroidHost.LoadAutoSave(auto.Path ?? "");
                        break;
                    case Mm3Action.DeleteAutoSave:
                        AndroidHost.DeleteAutoSave(auto.Path ?? "");
                        break;
                    case Mm3Action.PromoteAutoSave:
                        AndroidHost.PromoteAutoSave(auto.Path ?? "", auto.Arg);
                        break;
                    case Mm3Action.ToggleAutoSave:
                        AndroidHost.ToggleAutoSave(auto.Arg != 0);
                        break;
                }
            }
            catch (Exception e)
            {
                AndroidLog.Error($"auto-save action {auto.Action} failed", e);
            }
        }
    }
}
