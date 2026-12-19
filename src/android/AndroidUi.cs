using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MetalMax3;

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

    /// <summary>Sends the F1 hotkey, used for the UI's own hotkey handling.</summary>
    public static void SendHotkey(int scancode)
    {
        Key(scancode, true);
        Key(scancode, false);
    }

    private static bool s_chatSubscribed;

    /// <summary>Subtle one-time subscription so incoming peer chat shows up as a toast.</summary>
    private static void EnsureChatSubscription()
    {
        if (s_chatSubscribed)
        {
            return;
        }

        s_chatSubscribed = true;
        NTRModern.Wireless.WirelessSession.ChatReceived += text =>
        {
            try
            {
                AndroidLog.Info($"wan: chat received text={text}");
                ShowToast("联机消息", text);
            }
            catch
            {
                // A failed toast must never take the render thread down.
            }
        };
    }
    public static void Update(float fps, long frames, bool running)
    {
        EnsureChatSubscription();
        if (!Ready)
        {
            return;
        }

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
            WanActive = NTRModern.Wireless.WirelessSession.Active
                ? (NTRModern.Wireless.WirelessSession.IsHost ? 1 : 2)
                : 0,
            WanRttMs = NTRModern.Wireless.WirelessSession.Connected
                ? NTRModern.Wireless.WirelessSession.RoundTripMs
                : -1,
        };

        // 链路类型写进 wan_link（fixed byte[24]），HUD 的联机行据此显示 LAN直连/P2P直连/中继/探测中。
        string linkKind = NTRModern.Wireless.WirelessSession.LinkKind;
        if (linkKind.Length > 0)
        {
            unsafe
            {
                byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(linkKind);
                int copy = Math.Min(utf8.Length, 23);
                for (int i = 0; i < copy; i++)
                {
                    telemetry.WanLink[i] = utf8[i];
                }

                telemetry.WanLink[copy] = 0;
            }
        }
        // 房号写进 fixed byte[16] 遥测字段，面板才能显示房间号（fixed buffer 只能在 unsafe 里逐字节写）。
        string room = NTRModern.Wireless.WirelessSession.RoomCode;
        if (room.Length > 0)
        {
            unsafe
            {
                byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(room);
                int copy = Math.Min(utf8.Length, 15);
                for (int i = 0; i < copy; i++)
                {
                    telemetry.WanCode[i] = utf8[i];
                }

                telemetry.WanCode[copy] = 0;
            }
        }

        UiBridge.mm3_ui_update(&telemetry);
    }

    public static void ShowToast(string title, string message) =>
        UiBridge.mm3_ui_show_toast("info", title, message, 2500);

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
        // Android has no keyboard, so the player can never press the desktop FPS hotkey: show the HUD by default.
        settings.ShowPerfOverlay = 1;
        settings.OverlayFlags = 0x0F;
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
        current.PipPreferOutside = native.PipPreferOutside != 0;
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
            current.RenderScale = Math.Clamp(newScale3d, 1, 2);
        }
        current.HdBattleBg = native.HdBattleBg != 0;
        current.Fps120Experimental = native.Fps120Experimental != 0;
        current.FieldCameraDist = Math.Clamp(native.FieldCameraDist, 0, 3);
        current.BattleCameraZoom = Math.Clamp(native.BattleCameraZoom, 0, 3);
        current.TankMenuYSwitch = native.TankMenuYSwitch != 0;
        current.EnemyHpScope = Math.Clamp(native.EnemyHpScope, 0, 3);
        current.EnemyHpStyle = Math.Clamp(native.EnemyHpStyle, 0, 2);
        current.EncounterRateOpt = native.EncounterRateOpt != 0;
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
                    AndroidHost.StartGameFromUi();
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
                // 联机动作:RmlUi 面板的「创建房间 / 加入 / 离开 / 复制房号」。
                case Mm3Action.WanHost:
                {
                    var (ok, message) = AndroidHost.CreateWirelessRoom();
                    ShowToast(ok ? "联机" : "联机失败", message);
                    break;
                }

                case Mm3Action.WanJoin:
                {
                    string code = path is null
                        ? ""
                        : System.Runtime.InteropServices.Marshal.PtrToStringUTF8((IntPtr)path) ?? "";
                    var (ok, message) = AndroidHost.JoinWirelessRoom(code);
                    ShowToast(ok ? "联机" : "联机失败", message);
                    break;
                }

                case Mm3Action.WanLeave:
                    AndroidHost.StopWireless();
                    ShowToast("联机", "已离开房间");
                    break;

                case Mm3Action.WanSendChat:
                {
                    string chat = path is null
                        ? ""
                        : System.Runtime.InteropServices.Marshal.PtrToStringUTF8((IntPtr)path) ?? "";
                    bool ok = NTRModern.Wireless.WirelessSession.SendChat(chat);
                    if (!ok)
                    {
                        ShowToast("联机", "未连接，无法发送");
                    }

                    break;
                }
                case Mm3Action.WanCopyCode:
                {
                    string code = NTRModern.Wireless.WirelessSession.RoomCode;
                    if (string.IsNullOrEmpty(code))
                    {
                        ShowToast("联机", "当前没有房间号");
                    }
                    else
                    {
                        bool copied = AndroidHost.CopyToClipboard(code);
                        ShowToast("联机", copied ? $"已复制房号 {code}" : $"房号 {code}（复制失败）");
                    }

                    break;
                }

                default:
                    break;
                    break;
            }
        }
        catch (Exception e)
        {
            AndroidLog.Error("UI action failed", e);
        }
    }
}
