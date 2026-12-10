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

    public static bool Key(int scancode, bool down) => Ready && UiBridgeAndroid.mm3_ui_android_key(scancode, down);

    /// <summary>
    /// Opens the in-game menu bar. The F1 hotkey path inside ui::handle_event only fires when no document is
    /// visible, and the always-present Overlay counts as visible, so the explicit API is used instead.
    /// </summary>
    public static void ToggleMenu()
    {
        if (!Ready)
        {
            return;
        }

        UiBridge.mm3_ui_open_menu_bar();
        AndroidLog.Info($"UI: menu bar requested, open={UiBridge.mm3_ui_is_menu_open()}");
    }

    /// <summary>Sends the F1 hotkey, used for the UI's own hotkey handling (e.g. closing the menu).</summary>
    public static void SendHotkey(int scancode)
    {
        Key(scancode, true);
        Key(scancode, false);
    }

    public static bool IsMenuOpen => Ready && UiBridge.mm3_ui_is_menu_open();

    /// <summary>True when a real UI document covers the game; the host hides its own overlay controls then.</summary>
    public static bool IsUiOpen => Ready && UiBridgeAndroid.mm3_ui_android_is_ui_open();

    /// <summary>Closes the top UI document (Escape), used by the Android back button.</summary>
    public static void CloseTopDocument()
    {
        const int ScancodeEscape = 41;
        SendHotkey(ScancodeEscape);
    }

    public static void Update(float fps, long frames, bool running)
    {
        if (!Ready)
        {
            return;
        }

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
        };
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
        settings.GraphicsFilter = current.Filter;
        settings.FastForwardSpeed = 0;
        settings.PauseUnfocused = 0;
        settings.BattleHudSplit = current.BattleHudSplit ? 1 : 0;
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
        current.Filter = native.GraphicsFilter;
        current.BattleHudSplit = native.BattleHudSplit != 0;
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
                default:
                    break;
            }
        }
        catch (Exception e)
        {
            AndroidLog.Error("UI action failed", e);
        }
    }
}
