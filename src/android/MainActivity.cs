using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Net;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace MetalMax3.Android;

/// <summary>
/// Android entry point (plan §6.1 ADR-1, §7.4, §8.2).
/// <para>
/// This is a managed <see cref="Activity"/> rather than SDL3's Java <c>SDLActivity</c>: the game is a .NET
/// assembly, so the .NET-for-Android model owns the process. The Activity's only jobs are Android lifecycle
/// plumbing, the <see cref="SurfaceView"/> that owns the <c>ANativeWindow</c>, the SAF ROM picker and the touch
/// routing between the game surface and the virtual pad. Everything else lives in <see cref="AndroidHost"/>.
/// </para>
/// </summary>
[Activity(
    Label = "@string/app_name",
    MainLauncher = true,
    ScreenOrientation = ScreenOrientation.SensorLandscape,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode
                         | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.Navigation,
    LaunchMode = LaunchMode.SingleInstance,
    HardwareAccelerated = true)]
public sealed class MainActivity : Activity, ISurfaceHolderCallback
{
    private const int RomPickRequest = 1001;

    private GameSurfaceView? _gameSurface;
    private VirtualPadView? _pad;
    private TextView? _status;
    private LinearLayout? _bar;
    private System.Threading.Thread? _overlayPollThread;
    private volatile bool _overlayPollStop;
    private bool _overlaysHidden;
    private DiagReceiver? _diagReceiver;
    private LinearLayout? _startOverlay;
    private FrameLayout? _progress;
    private TextView? _progressText;
    private static int s_firstChanceLogCount;
    private static int s_firstOomStackCount;

    private static void OnFirstChanceException(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
    {
        try
        {
            int n = System.Threading.Interlocked.Increment(ref s_firstChanceLogCount);
            if (n <= 300)
            {
                var ex = e.Exception;
                AndroidLog.Warn($"FIRSTCHANCE#{n}: {ex.GetType().FullName} hr=0x{ex.HResult:X8} msg={ex.Message}");
                if (ex is System.OutOfMemoryException && System.Threading.Interlocked.Increment(ref s_firstOomStackCount) <= 3)
                {
                    try
                    {
                        string stack = ex.StackTrace ?? string.Empty;
                        if (stack.Length > 2500) stack = stack[..2500];
                        AndroidLog.Warn($"FIRSTCHANCE_OOM_STACK: {stack.Replace('\r', ' ').Replace('\n', '|')}");
                    }
                    catch (Exception stackEx)
                    {
                        AndroidLog.Warn($"FIRSTCHANCE_OOM_STACK_FAIL: {stackEx.GetType().Name}");
                    }
                }
            }
        }
        catch
        {
        }
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        System.AppDomain.CurrentDomain.FirstChanceException += OnFirstChanceException;
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        ApplyDebugExtras(Intent);
        RegisterDiagReceiver();

        AndroidHost.Initialize(this);

        var root = new FrameLayout(this);
        _gameSurface = new GameSurfaceView(this, RestorePadFromTouch);
        _gameSurface.Holder?.AddCallback(this);
        root.AddView(_gameSurface, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _pad = new VirtualPadView(this);
        ApplyPadPreferences();
        AndroidHost.VirtualPad = _pad;
        root.AddView(_pad, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // Big, unmissable start affordance. Android 15+ forces edge-to-edge, so small top-left controls can sit
        // under the status bar / camera cutout; the centre of the screen is always safe.
        _startOverlay = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _startOverlay.SetGravity(GravityFlags.Center);
        var startBig = MakeButton("▶  开始游戏");
        startBig.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 20f);
        startBig.SetPadding(Dp(28), Dp(12), Dp(28), Dp(12));
        startBig.Click += (_, _) => StartGame();
        _startOverlay.AddView(startBig);
        root.AddView(_startOverlay, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center));

        _bar = BuildToolbar();
        root.AddView(_bar, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Top | GravityFlags.Left) { LeftMargin = Dp(8), TopMargin = Dp(8) });

        _status = new TextView(this)
        {
            TextSize = 12f,
        };
        _status.SetTextColor(Color.Argb(220, 255, 255, 255));
        _status.SetShadowLayer(3f, 1f, 1f, Color.Black);
        root.AddView(_status, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Bottom | GravityFlags.Left) { LeftMargin = Dp(8), BottomMargin = Dp(8) });

        SetContentView(root);

        // Startup progress: Vulkan pipeline compilation blocks for 10-20 s on the first run (the -O0 fallback
        // shaders dominate), and the renderer is now built off the UI thread so this view stays visible and can
        // update until it is ready.
        _progress = new FrameLayout(this);
        _progress.SetBackgroundColor(Color.Argb(255, 12, 16, 12));
        _progressText = new TextView(this)
        {
            Text = AndroidHost.StartupStatusText,
            TextSize = 16f,
        };
        _progressText.SetTextColor(Color.Argb(230, 220, 230, 210));
        _progressText.Gravity = GravityFlags.Center;
        _progressText.SetPadding(Dp(32), Dp(32), Dp(32), Dp(32));
        _progress.AddView(_progressText, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        root.AddView(_progress, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // Keep the controls out of the system bars / cutout, but leave the game surface full-bleed.
        root.SetOnApplyWindowInsetsListener(new ControlInsetsListener(this, root, _bar, _status));
        root.RequestApplyInsets();

        RefreshStatus();
        PrepareEmbeddedContent();
        StartOverlayPolling();
    }

    /// <summary>
    /// The native RmlUi UI is drawn inside the game surface, underneath our Android Views, so the toolbar and the
    /// virtual pad would both cover it and swallow its touches. Poll the UI state on the UI thread and step out of
    /// the way while a UI document is open (the back key closes it).
    /// </summary>
    private void StartOverlayPolling()
    {
        // Dedicated thread instead of System.Threading.Timer: Timer callbacks run on the .NET
        // ThreadPool, and IsUiOpen() can block on the native RmlUi mutex while the presenter is
        // drawing. That made the ThreadPool inject workers during startup, where a Thread.Start
        // OOM from CreateWorkerThread is unhandled and aborts the process. This loop also drives
        // the delayed DVFS boost start, so no Task.Delay/ContinueWith (ThreadPool) is needed.
        _overlayPollStop = false;
        _overlayPollThread = new System.Threading.Thread(() =>
        {
            try { System.Threading.Thread.Sleep(400); } catch { }
            while (!_overlayPollStop)
            {
                try
                {
                    PollOverlayOnce();
                    AndroidHost.PollDelayedBoost();
                }
                catch
                {
                    // Keep polling even if one UI query fails transiently.
                }
                try { System.Threading.Thread.Sleep(250); } catch { }
            }
        })
        {
            IsBackground = true,
            Name = "mm3-overlay-poller",
        };
        _overlayPollThread.Start();
    }

    private void PollOverlayOnce()
    {
            bool uiOpen = AndroidUi.IsUiOpen;
            if (uiOpen) NTRModern.SystemClock.PrewarmHostThreads();
            bool hidePad = uiOpen || AndroidGamepad.LastInputWasPhysical || _pad?.Anchor == PadAnchor.Hidden;
            if (uiOpen != _overlaysHidden)
            {
                _overlaysHidden = uiOpen;
                AndroidLog.Info($"UI open={uiOpen}: native overlays {(uiOpen ? "hidden" : "shown")}");
                if (uiOpen)
                {
                    // One layout dump per open (queued: the element tree may only be walked from the presenter thread).
                    // This is the only way to inspect the layout here - the native toolbar is hidden while the UI is up.
                    AndroidUi.RequestLayoutDump();
                }
            }

            RunOnUiThread(() =>
            {
                if (_bar is not null)
                {
                    _bar.Visibility = uiOpen ? ViewStates.Gone : ViewStates.Visible;
                }

                if (_pad is not null)
                {
                    var desired = hidePad ? ViewStates.Gone : ViewStates.Visible;
                    if (_pad.Visibility != desired)
                    {
                        _pad.Visibility = desired;
                        if (desired == ViewStates.Visible)
                        {
                            _pad.Invalidate();
                        }
                    }
                }

                // The big centred start button must disappear once the game runs (it can now be started from the
                // RmlUi launcher too, which does not go through RefreshStatus) and while a UI document covers it.
                if (_startOverlay is not null)
                {
                    _startOverlay.Visibility = (AndroidHost.IsGameStarted || uiOpen)
                        ? ViewStates.Gone
                        : ViewStates.Visible;
                }

                if (_progress is not null)
                {
                    bool ready = AndroidHost.RendererReady;
                    _progress.Visibility = ready ? ViewStates.Gone : ViewStates.Visible;
                    if (!ready && _progressText is not null)
                    {
                        _progressText.Text = AndroidHost.StartupStatusText;
                    }
                }
        });
    }

    /// <summary>
    /// Android-native settings sheet. This is the mobile equivalent of the desktop RmlUi menus: the RmlUi C++ UI is
    /// still desktop-only (it needs a windowing/eventing backend), so the settings that matter on a phone are
    /// exposed here instead. See docs/ANDROID_PORT_PLAN.md §8.3 for the RmlUi backend plan.
    /// </summary>
    private void ShowSettings()
    {
        var list = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var scroll = new ScrollView(this);
        scroll.AddView(list);

        Button AddRow(string label)
        {
            var button = MakeButton("");
            button.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 14f);
            var lp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            lp.SetMargins(Dp(6), Dp(3), Dp(6), Dp(3));
            list.AddView(button, lp);
            button.Text = label;
            return button;
        }

        void AddSetting(string label, Func<string> value, Action action)
        {
            var button = AddRow("");
            void Sync() => button.Text = $"{label}：{value()}";
            Sync();
            button.Click += (_, _) =>
            {
                action();
                Sync();
                RefreshStatus();
            };
        }

        void AddAction(string label, Action action)
        {
            var button = AddRow(label);
            button.Click += (_, _) => action();
        }

        AddSetting("布局", () => AndroidHost.Settings.Layout switch
        {
            0 => "上下分屏",
            1 => "仅上屏",
            2 => "仅下屏",
            3 => "自动 3D",
            4 => "左右分屏",
            _ => "角落小窗(PiP)",
        }, AndroidHost.CycleLayout);

        AddSetting("交换上下屏", () => AndroidHost.Settings.SwapScreens ? "开" : "关", AndroidHost.ToggleSwapScreens);
        AddSetting("内部画质", () => $"{AndroidHost.Settings.RenderScale}x（越高越清晰越慢）", AndroidHost.CycleRenderScale);

        AddSetting("3D 分辨率", () => AndroidHost.Settings.RenderScale3D switch
        {
            1 => "1x (256x192)",
            2 => "2x (512x384)",
            3 => "3x (768x576)",
            _ => "4x (1024x768)",
        }, () =>
        {
            AndroidHost.Settings.RenderScale3D = AndroidHost.Settings.RenderScale3D >= 4
                ? 1
                : AndroidHost.Settings.RenderScale3D + 1;
            AndroidHost.SaveAndApplySettings();
        });

        // One-tap presets: the two scales are independent, and measured cost is ~67ms for the 2D composite at 1x
        // plus ~35ms extra for 3D at 4x, so "sharp 3D" is affordable while "2D supersampling" is not.
        static string PresetName(int composite, int scale3d) => (composite, scale3d) switch
        {
            (1, 1) => "流畅",
            (1, 2) => "平衡",
            (1, 4) => "清晰",
            _ => "自定义",
        };

        AddSetting("共享存档", () => "点此把本机存档发给对端",
            () =>
            {
                var (ok, message) = AndroidHost.SendSaveToPeer();
                Toast.MakeText(this, message, ToastLength.Long)?.Show();
                AndroidLog.Info($"ui: send save ok={ok} {message}");
            });

        AddSetting("导入收到的存档", () => "把最近收到的存档设为当前存档（原存档自动备份）",
            () =>
            {
                var (ok, message) = AndroidHost.ImportReceivedSave();
                Toast.MakeText(this, message, ToastLength.Long)?.Show();
                AndroidLog.Info($"ui: import save ok={ok} {message}");
            });

        AddSetting("联机抓包（M1）", () => AndroidHost.FifoTapRecording
                ? $"录制中 ↑{NTRModern.FifoWireTap.UpstreamWords} ↓{NTRModern.FifoWireTap.DownstreamWords}"
                    + (NTRModern.FifoWireTap.UpstreamWords == 0 ? "（还没进联机菜单）" : "（已抓到上行！）")
                : "点此开始录制 IPC 流量",
            () =>
            {
                var (ok, message) = AndroidHost.ToggleFifoTap();
                Toast.MakeText(this, message, ToastLength.Long)?.Show();
                AndroidLog.Info($"ui: fifo tap toggle ok={ok} {message}");
            });


        AddSetting("画质预设", () =>
        {
            var s = AndroidHost.Settings;
            return $"{PresetName(s.RenderScale, s.RenderScale3D)}（2D {s.RenderScale}x · 3D {s.RenderScale3D}x）";
        }, () =>
        {
            var s = AndroidHost.Settings;
            (s.RenderScale, s.RenderScale3D) = (s.RenderScale, s.RenderScale3D) switch
            {
                (1, 1) => (1, 2),
                (1, 2) => (1, 4),
                _ => (1, 1),
            };
            AndroidHost.SaveAndApplySettings();
        });
        AddSetting("虚拟键盘大小", () => $"{AndroidHost.Settings.PadScalePercent}%", () =>
        {
            AndroidHost.Settings.PadScalePercent =
                NextStep([60, 80, 100, 120, 140, 160, 180], AndroidHost.Settings.PadScalePercent);
            SavePad();
        });

        AddSetting("虚拟键盘透明度", () => $"{AndroidHost.Settings.PadAlphaPercent}%", () =>
        {
            AndroidHost.Settings.PadAlphaPercent =
                NextStep([30, 50, 70, 85, 100], AndroidHost.Settings.PadAlphaPercent);
            SavePad();
        });

        AddSetting("虚拟键盘位置", () => AndroidHost.Settings.PadAnchor switch
        {
            0 => "两侧",
            1 => "仅左侧摇杆",
            2 => "仅右侧按键",
            _ => "隐藏",
        }, () =>
        {
            AndroidHost.Settings.PadAnchor = (AndroidHost.Settings.PadAnchor + 1) % 4;
            SavePad();
        });

        AddSetting("虚拟键盘高度", () => $"距底 {100 - AndroidHost.Settings.PadVerticalPercent}%", () =>
        {
            AndroidHost.Settings.PadVerticalPercent =
                NextStep([100, 80, 60, 40, 20, 0], AndroidHost.Settings.PadVerticalPercent);
            SavePad();
        });

        // Android has no keyboard, so the desktop FPS hotkey cannot be pressed: the HUD needs this toggle.
        bool perfOverlay = true;
        var perfButton = AddRow("");
        void SyncPerf() => perfButton.Text = $"帧率叠加层：{(perfOverlay ? "开" : "关")}";
        SyncPerf();
        perfButton.Click += (_, _) =>
        {
            perfOverlay = !perfOverlay;
            AndroidUi.SetPerfOverlay(perfOverlay);
            SyncPerf();
        };

        var dialog = new AlertDialog.Builder(this)
            .SetTitle("设置")
            .SetView(scroll)
            .SetNegativeButton("关闭", (_, _) => { })
            .Create();
        dialog.Show();
    }

    /// <summary>Pads the overlay controls by the system bars + display cutout, leaving the surface edge-to-edge.</summary>
    private sealed class ControlInsetsListener(MainActivity owner, View root, View bar, View status)
        : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets? OnApplyWindowInsets(View? v, WindowInsets? insets)
        {
            if (insets is null)
            {
                return null;
            }

            int left, top, right, bottom;
            if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
            {
                var bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout())!;
                (left, top, right, bottom) = (bars.Left, bars.Top, bars.Right, bars.Bottom);
            }
            else
            {
                (left, top, right, bottom) = (insets.SystemWindowInsetLeft, insets.SystemWindowInsetTop,
                    insets.SystemWindowInsetRight, insets.SystemWindowInsetBottom);
            }

            if (bar.LayoutParameters is FrameLayout.LayoutParams barParams)
            {
                barParams.LeftMargin = owner.Dp(8) + left;
                barParams.TopMargin = owner.Dp(8) + top;
                bar.LayoutParameters = barParams;
            }

            if (status.LayoutParameters is FrameLayout.LayoutParams statusParams)
            {
                statusParams.LeftMargin = owner.Dp(8) + left;
                statusParams.BottomMargin = owner.Dp(8) + bottom;
                status.LayoutParameters = statusParams;
            }

            return insets;
        }
    }

    /// <summary>
    /// Installs bundled content off the UI thread. A local test package can carry the player's own ROM/firmware/save
    /// (see android/build-android.ps1 -EmbedRom); a normal build carries none and this is a no-op.
    /// </summary>
    private void PrepareEmbeddedContent()
    {
        var thread = new Thread(() =>
        {
            AndroidHost.InstallEmbeddedContent(this, message => RunOnUiThread(() =>
            {
                if (_status is not null)
                {
                    _status.Text = message;
                }
            }));
            RunOnUiThread(RefreshStatus);
        })
        {
            IsBackground = true,
            Name = "mm3-bundle",
        };
        thread.Start();
    }

    /// <summary>Next value in a fixed ladder (used by the pad-setting rows so every tap is a visible step).</summary>
    private static int NextStep(int[] steps, int current)
    {
        int index = Array.IndexOf(steps, current);
        return steps[(index + 1) % steps.Length];
    }

    /// <summary>Persists pad preferences and re-applies them immediately.</summary>
    private void SavePad()
    {
        AndroidHost.SaveAndApplySettings();
        if (AndroidHost.Settings.PadAnchor != (int)PadAnchor.Hidden)
        {
            AndroidGamepad.LastInputWasPhysical = false;
        }

        ApplyPadPreferences();
    }

    private void ApplyPadPreferences()
    {
        var s = AndroidHost.Settings;
        _pad?.ApplyPreferences(s.PadScalePercent, s.PadAlphaPercent, s.PadAnchor, s.PadVerticalPercent);
    }

    private LinearLayout BuildToolbar()
    {
        // Only two native controls on purpose: everything else lives inside the RmlUi UI (or, as a stopgap, inside
        // the native settings sheet). Fewer overlays also means fewer touches stolen from the game surface.
        var bar = new LinearLayout(this) { Orientation = Orientation.Horizontal };

        var settings = MakeButton("设置");
        settings.Click += (_, _) => ShowSettings();
        bar.AddView(settings);

        var menu = MakeButton("菜单");
        menu.Click += (_, _) => AndroidUi.ToggleMenu();
        bar.AddView(menu);

        return bar;
    }

    /// <summary>Copies the save into the app's external files dir, which <c>adb pull</c> can read.</summary>
    private void ExportSave()
    {
        var (ok, message) = AndroidHost.ExportSaves(this);
        Toast.MakeText(this, message, ToastLength.Long)?.Show();
        AndroidLog.Info($"Export save ok={ok}: {message}");
    }

    private void ExportLogs()
    {
        var (ok, message) = AndroidHost.ExportLogs(this);
        Toast.MakeText(this, message, ToastLength.Long)?.Show();
        AndroidLog.Info($"Export logs ok={ok}: {message}");
    }

    private Button MakeButton(string text)
    {
        var button = new Button(this) { Text = text };
        button.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 12f);
        button.SetTextColor(Color.White);
        button.SetBackgroundColor(Color.Argb(120, 0, 0, 0));
        button.SetPadding(Dp(10), Dp(2), Dp(10), Dp(2));
        button.SetAllCaps(false); // Android upper-cases button text by default, which mangles CJK/URLs
        return button;
    }

    private int Dp(int value) => (int)(value * (Resources?.DisplayMetrics?.Density ?? 1f));

    private void RefreshStatus()
    {
        if (_status is null)
        {
            return;
        }

        string rom = AndroidHost.HasStoredRom ? "ROM 已导入" : "未导入 ROM";
        string game = AndroidHost.IsGameStarted ? "运行中" : "未启动";
        _status.Text = $"{rom} · {game} · 布局={AndroidHost.Settings.Layout} · 画质={AndroidHost.Settings.RenderScale}x";

        if (_startOverlay is not null)
        {
            _startOverlay.Visibility = AndroidHost.IsGameStarted ? ViewStates.Gone : ViewStates.Visible;
        }
    }

    // ------------------------------------------------------------------ ROM

    private void PickRom()
    {
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        try
        {
            StartActivityForResult(intent, RomPickRequest);
        }
        catch (ActivityNotFoundException)
        {
            Toast.MakeText(this, "没有可用的文件选择器。", ToastLength.Long)?.Show();
        }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != RomPickRequest || resultCode != Result.Ok || data?.Data is not global::Android.Net.Uri uri)
        {
            return;
        }

        // The read grant dies with this Activity, so the bytes are copied immediately (plan §8.2).
        try
        {
            using var stream = ContentResolver?.OpenInputStream(uri);
            if (stream is null)
            {
                Toast.MakeText(this, "无法读取所选文件。", ToastLength.Long)?.Show();
                return;
            }

            var (ok, message) = AndroidHost.ImportRom(stream, uri.LastPathSegment ?? "rom.nds");
            Toast.MakeText(this, message, ToastLength.Long)?.Show();
            AndroidLog.Info($"SAF import ok={ok} uri={uri}");
        }
        catch (Exception e)
        {
            AndroidLog.Error("SAF read failed", e);
            Toast.MakeText(this, "导入失败：" + e.Message, ToastLength.Long)?.Show();
        }

        RefreshStatus();
    }

    private void StartGame()
    {
        if (!AndroidHost.HasStoredRom)
        {
            Toast.MakeText(this, "请先导入 ROM。", ToastLength.Short)?.Show();
            return;
        }

        AndroidHost.EnsureAudio();
        AndroidHost.StartGame(message =>
        {
            RunOnUiThread(() => Toast.MakeText(this, "游戏错误：" + message, ToastLength.Long)?.Show());
        });
        RefreshStatus();
    }

    // ------------------------------------------------------- surface events

    public void SurfaceCreated(ISurfaceHolder holder)
    {
        var frame = holder.SurfaceFrame;
        AndroidHost.OnSurfaceAvailable(holder.Surface!, frame?.Width() ?? 0, frame?.Height() ?? 0);
        AndroidHost.EnsureAudio();
        RefreshStatus();
    }

    public void SurfaceChanged(ISurfaceHolder holder, Format format, int width, int height) =>
        AndroidHost.OnSurfaceSizeChanged(width, height);

    public void SurfaceDestroyed(ISurfaceHolder holder) => AndroidHost.OnSurfaceDestroyed();

    // ----------------------------------------------------------- lifecycle

    protected override void OnResume()
    {
        base.OnResume();
        if (AndroidGamepad.Sample() == NTRModern.Buttons.None)
        {
            AndroidGamepad.LastInputWasPhysical = false;
        }

        AndroidHost.OnResume();
    }

    protected override void OnPause()
    {
        AndroidHost.OnPause();
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        _overlayPollStop = true;
        var pollThread = _overlayPollThread;
        _overlayPollThread = null;
        if (pollThread is not null && pollThread.IsAlive)
        {
            try { pollThread.Join(500); } catch { }
        }
        if (_diagReceiver is not null)
        {
            try { UnregisterReceiver(_diagReceiver); } catch { /* already gone */ }
            _diagReceiver = null;
        }

        AndroidHost.VirtualPad = null;
        AndroidHost.Shutdown();
        base.OnDestroy();
    }

    // --------------------------------------------------------------- input

    /// <summary>
    /// Diagnostics: <c>adb shell am start ... --ei skip 4</c> disables present phases (see
    /// <see cref="NDSRenderer.FrameRenderer.DebugSkipMask"/>) so GPU time can be attributed from the perf log without a
    /// profiler or a rebuild. Also usable while the app is already running (OnNewIntent).
    /// </summary>
    private static void ApplyDebugExtras(Intent? intent)
    {
        int skip = intent?.GetIntExtra("skip", 0) ?? 0;
        NDSRenderer.FrameRenderer.DebugSkipMask = skip;
        if (skip != 0)
        {
            AndroidLog.Info($"diag: DebugSkipMask={skip}");
        }
    }

    /// <summary>
    /// Diagnostics channel that reliably reaches a *running* app: <c>adb shell am broadcast -a io.github.mm3recomp.diag
    /// --ei skip 4</c>. <c>am start</c> with an extra is NOT enough - the platform resumes the existing single-instance
    /// Activity without calling OnNewIntent, so the mask silently never changed.
    /// </summary>
    private void RegisterDiagReceiver()
    {
        _diagReceiver = new DiagReceiver();
        var filter = new IntentFilter("io.github.mm3recomp.diag");
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
        {
            RegisterReceiver(_diagReceiver, filter, ReceiverFlags.Exported);
        }
        else
        {
            RegisterReceiver(_diagReceiver, filter);
        }
    }

    private sealed class DiagReceiver : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            int skip = intent?.GetIntExtra("skip", 0) ?? 0;
            NDSRenderer.FrameRenderer.DebugSkipMask = skip;
            AndroidLog.Info($"diag: DebugSkipMask={skip}");
            if (intent?.GetBooleanExtra("dump", false) == true)
            {
                // Queued onto the presenter thread; safe to call from the broadcast thread.
                AndroidUi.RequestLayoutDump();
                AndroidLog.Info("diag: layout dump requested");
            }

            // `--ei scale 4` sets the internal render scale (1/2/4/6) so performance can be compared at each
            // resolution without driving the settings sheet by hand.
            int scale = intent?.GetIntExtra("scale", 0) ?? 0;
            if (scale > 0)
            {
                AndroidHost.Settings.RenderScale = scale;
                AndroidHost.SaveAndApplySettings();
                AndroidLog.Info($"diag: render scale -> {scale}x");
            }

            // `--ei scale3d 4` sets the *3D* internal scale (256*N x 192*N) independently of the 2D composite.
            int scale3d = intent?.GetIntExtra("scale3d", 0) ?? 0;
            if (scale3d > 0)
            {
                AndroidHost.Settings.RenderScale3D = scale3d;
                AndroidHost.SaveAndApplySettings();
                AndroidLog.Info($"diag: 3D render scale -> {scale3d}x");
            }

            // `--ez fps120 false`: toggle experimental 120Hz/GX interpolation at runtime for A/B.
            if (intent?.HasExtra("fps120") == true)
            {
                bool fps120 = intent.GetBooleanExtra("fps120", false);
                AndroidHost.Settings.Fps120Experimental = fps120;
                AndroidHost.SaveAndApplySettings();
                AndroidLog.Info($"diag: fps120 -> {fps120}");
            }

            // `--es perf start|stop|toggle`: F9 性能录制器（桌面 Program.cs 的 F9 等价入口）。
            string? perfAction = intent?.GetStringExtra("perf");
            if (!string.IsNullOrEmpty(perfAction))
            {
                switch (perfAction.ToLowerInvariant())
                {
                    case "start":
                        AndroidHost.StartPerfRecording();
                        break;
                    case "stop":
                        AndroidHost.StopPerfRecording();
                        break;
                    case "toggle":
                        MetalMax3.PerfRecorder.Toggle();
                        break;
                }
                AndroidLog.Info($"diag: perf -> {perfAction}");
            }

            if (intent?.GetBooleanExtra("quit", false) == true)
            {
                AndroidLog.Info("diag: quit requested");
                AndroidHost.RequestQuit();
            }

            // `--ei cpubench 20`: time the CPU scanline 2D compositor on the latest frame (architecture probe).
            // `--ei debugflags N`: runtime render diagnostics (bit0 = disable VRAM reads) for frozen-scene A/B.
            int debugFlags = intent?.GetIntExtra("debugflags", -1) ?? -1;
            if (debugFlags >= 0)
            {
                NDSRenderer.FrameRenderer.DebugFlags = (uint)debugFlags;
                AndroidLog.Info($"diag: render debugFlags={debugFlags}");
            }

            if (intent?.HasExtra("volume") == true || intent?.HasExtra("mute") == true)
            {
                int v = intent.GetIntExtra("volume", AndroidHost.Settings.Volume);
                bool m = intent.HasExtra("mute")
                    ? intent.GetBooleanExtra("mute", false)
                    : AndroidHost.Settings.Muted;
                AndroidHost.SetAudio(v, m);
            }

            if (intent?.GetBooleanExtra("wmdump", false) == true)
            {
                AndroidHost.DumpWmStatusCandidates();
            }

            if (intent?.GetBooleanExtra("wminject", false) == true)
            {
                AndroidHost.InjectSyntheticWmFrame();
            }

            if (intent?.HasExtra("cpu2d") == true)
            {
                NDSRenderer.FrameRenderer.UseCpuComposition = intent.GetBooleanExtra("cpu2d", false);
                AndroidLog.Info($"diag: cpu2d -> {NDSRenderer.FrameRenderer.UseCpuComposition}");
            }

            if (intent?.HasExtra("fast2d") == true)
            {
                NDSRenderer.FrameRenderer.Fast2DEnabled = intent.GetBooleanExtra("fast2d", true);
                AndroidLog.Info($"diag: fast2d -> {NDSRenderer.FrameRenderer.Fast2DEnabled}");
            }

            if (intent?.HasExtra("hw3d") == true)
            {
                NDSRenderer.FrameRenderer.Hw3DEnabled = intent.GetBooleanExtra("hw3d", false);
                AndroidLog.Info($"diag: hw3d -> {NDSRenderer.FrameRenderer.Hw3DEnabled}");
            }

            if (intent?.HasExtra("hw3dmode") == true)
            {
                NDSRenderer.FrameRenderer.Hw3DDebugMode = intent.GetIntExtra("hw3dmode", 0);
                AndroidLog.Info($"diag: hw3dmode -> {NDSRenderer.FrameRenderer.Hw3DDebugMode}");
            }

            if (intent?.GetBooleanExtra("startgame", false) == true && !AndroidHost.IsGameStarted && AndroidHost.HasStoredRom)
            {
                AndroidHost.EnsureAudio();
                AndroidHost.StartGame(msg => AndroidLog.Error("GAME ERROR (diag startgame): " + msg));
                AndroidLog.Info("diag: startgame triggered");
            }

            if (intent?.HasExtra("hw3dcheck") == true)
            {
                NDSRenderer.FrameRenderer.Hw3DCheckRequested = intent.GetBooleanExtra("hw3dcheck", false);
                AndroidLog.Info($"diag: hw3dcheck -> {NDSRenderer.FrameRenderer.Hw3DCheckRequested}");
            }

            // `--ez skip3d true`:整帧 3D 输入没变时跳过 Rasterize/FinishRendering（量收益用）。
            if (intent?.HasExtra("skip3d") == true)
            {
                NDSRenderer.FrameRenderer.SkipUnchanged3D = intent.GetBooleanExtra("skip3d", false);
                AndroidLog.Info($"diag: skip unchanged 3D -> {NDSRenderer.FrameRenderer.SkipUnchanged3D}");
            }

            // `--ez skipjitter true`:整帧哈希跳过每帧抖动但不影响画面的两个槽位（实验）。
            if (intent?.HasExtra("skipjitter") == true)
            {
                NDSRenderer.FrameRenderer.SkipJitterWords = intent.GetBooleanExtra("skipjitter", false);
                AndroidLog.Info($"diag: skip jitter words -> {NDSRenderer.FrameRenderer.SkipJitterWords}");
            }
            // `--ez framediff true`:抓两帧快照逐字 diff，打印"每帧都在变"的字（诊断去重命中率低的原因）。
            if (intent?.GetBooleanExtra("framediff", false) == true)
            {
                NDSRenderer.FrameRenderer.DumpFrameDiffOnce = true;
            }
            // `--ez skipframe true`:整帧去重（输入与绘制参数都没变时连 DrawFrame 也跳过）。
            if (intent?.HasExtra("skipframe") == true)
            {
                NDSRenderer.FrameRenderer.SkipUnchangedFrame = intent.GetBooleanExtra("skipframe", false);
                AndroidLog.Info($"diag: skip unchanged frame -> {NDSRenderer.FrameRenderer.SkipUnchangedFrame}");
            }
            // `--ez bgdiag true`:开着 BG 快速路径 + 着色器自证诊断（不一致时记录并返回原路径结果）。
            if (intent?.HasExtra("bgdiag") == true)
            {
                bool on = intent.GetBooleanExtra("bgdiag", true);
                AndroidHost.ClearBgDiag();
                NDSRenderer.FrameRenderer.DebugFlags = on
                    ? NDSRenderer.FrameRenderer.DebugFlags | 128u
                    : NDSRenderer.FrameRenderer.DebugFlags & ~128u;
                AndroidLog.Info($"diag: bg self-check -> {on} (debugFlags=0x{NDSRenderer.FrameRenderer.DebugFlags:X})");
            }

            if (intent?.GetBooleanExtra("bgdump", false) == true)
            {
                AndroidHost.DumpBgDiag();
            }
            // `--ez cpudump true`:把已发布的 BG 平面与逐像素精确版逐点比对（排查画面缺失层）。
            if (intent?.GetBooleanExtra("cpudump", false) == true)
            {
                AndroidHost.DumpBgPlaneComparison();
            }

            if (intent?.HasExtra("handoffspin") == true)
            {
                NTRModern.HostTuning.HandoffSpin = intent.GetIntExtra("handoffspin", 300);
                AndroidLog.Info($"diag: handoff spin -> {NTRModern.HostTuning.HandoffSpin}");
            }

            if (intent?.HasExtra("emubench") == true)
            {
                AndroidHost.StartEmulationBenchmark(intent.GetIntExtra("emubench", 5));
            }

            if (intent?.HasExtra("cpupin") == true && intent.GetBooleanExtra("cpupin", true) == false)
            {
                AndroidHost.ClearCpuAffinity();
            }
            else if (intent?.GetBooleanExtra("cpupin", false) == true)
            {
                AndroidHost.ApplyCpuAffinity();
            }

            if (intent?.HasExtra("synclead") == true)
            {
                long lead = intent.GetIntExtra("synclead", (int)NTRModern.Video.SyncLeadLines);
                NTRModern.Video.SyncLeadLines = Math.Clamp(lead, 1, 4096);
                AndroidLog.Info($"diag: sync lead -> {NTRModern.Video.SyncLeadLines} line(s)");
            }

            if (intent?.HasExtra("unlockge") == true)
            {
                bool unlock = intent.GetBooleanExtra("unlockge", true);
                NTRModern.GeometryDebug.UnlockGeometryCycles = unlock;
                AndroidLog.Info($"diag: unlockge -> {unlock}");
            }

            if (intent?.HasExtra("fasttiming") == true)
            {
                bool ft = intent.GetBooleanExtra("fasttiming", true);
                NTRModern.ARM9.Memory.FastTiming = ft;
                AndroidLog.Info($"diag: fasttiming -> {ft}");
            }

            if (intent?.GetBooleanExtra("wanwm", false) == true)
            {
                NTRModern.Wireless.WirelessSession.InstallProtocol(new NTRModern.Wireless.Mm3WirelessProtocol());
                AndroidLog.Info("wan: WM decoder installed (FIFO words will be parsed as WM commands)");
            }

            if (intent?.GetBooleanExtra("resetdebug", false) == true)
            {
                AndroidHost.ResetDebugSwitches();
            }

            if (intent?.HasExtra("freeze") == true)
            {
                AndroidHost.SetFrozen(intent.GetBooleanExtra("freeze", false));
            }

            // Live session control: `--ez wanhost true --ei wanport 7777 --es wanroom ABC123` (or --ez wanguest true
            // --es waniP 192.168.1.8 ...), `--ez wanstop true`, `--ez wanreport true`.
            if (intent?.GetBooleanExtra("wanhost", false) == true || intent?.GetBooleanExtra("wanguest", false) == true)
            {
                bool isHost = intent.GetBooleanExtra("wanhost", false);
                int port = intent.GetIntExtra("wanport", 7777);
                string room = intent.GetStringExtra("wanroom") ?? "MM3";
                string hostIp = intent.GetStringExtra("waniP") ?? "127.0.0.1";
                AndroidHost.StartWireless(isHost, hostIp, port, room);
            }

            int wanfake = intent?.GetIntExtra("wanfake", 0) ?? 0;
            if (wanfake > 0)
            {
                AndroidHost.InjectFakeWanWords(wanfake);
            }
            if (intent?.GetBooleanExtra("wanjoinclip", false) == true)
            {
                var (ok, message) = AndroidHost.JoinWirelessRoom("");
                AndroidLog.Info($"wan: join-from-clipboard ok={ok} message={message}");
            }

            string? clipCopy = intent?.GetStringExtra("clipcopy");
            if (!string.IsNullOrEmpty(clipCopy))
            {
                AndroidLog.Info($"clipboard: copy ok={AndroidHost.CopyToClipboard(clipCopy)}");
            }

            if (intent?.GetBooleanExtra("clipread", false) == true)
            {
                AndroidLog.Info($"clipboard: read [{AndroidHost.ReadClipboard()}]");
            }

            if (intent?.GetBooleanExtra("wanimport", false) == true)
            {
                var (ok, message) = AndroidHost.ImportReceivedSave();
                AndroidLog.Info($"wan: import save ok={ok} {message}");
            }

            if (intent?.GetBooleanExtra("wansave", false) == true)
            {
                var (ok, message) = AndroidHost.SendSaveToPeer();
                AndroidLog.Info($"wan: send save ok={ok} {message}");
            }

            string? wanChat = intent?.GetStringExtra("wanchat");
            if (!string.IsNullOrEmpty(wanChat))
            {
                var (ok, message) = AndroidHost.SendWirelessChat(wanChat);
                AndroidLog.Info($"wan: chat ok={ok} {message}");
            }

            if (intent?.GetBooleanExtra("fiforeport", false) == true)
            {
                AndroidLog.Info($"fifo: recording={AndroidHost.FifoTapRecording} " +
                                $"up={NTRModern.FifoWireTap.UpstreamWords} down={NTRModern.FifoWireTap.DownstreamWords}");
            }

            if (intent?.GetBooleanExtra("exportsaves", false) == true && context is not null)
            {
                var (ok, message) = AndroidHost.ExportSaves(context);
                AndroidLog.Info($"diag: export saves ok={ok} {message}");
            }

            if (intent?.GetBooleanExtra("padinfo", false) == true)
            {
                AndroidLog.Info("pad: " + (AndroidHost.VirtualPad?.DescribeGeometry() ?? "no pad"));
            }

            // Same entry point the 联机 panel "加入" button calls: room code or explicit host address.
            string? wanJoin = intent?.GetStringExtra("wanjoin");
            if (!string.IsNullOrEmpty(wanJoin))
            {
                var (ok, message) = AndroidHost.JoinWirelessRoom(wanJoin);
                AndroidLog.Info($"wan: join ok={ok} message={message}");
            }
            // Same entry point the settings sheet's「联机抓包」row calls (one-tap M1 capture).
            if (intent?.GetBooleanExtra("wanfifotap", false) == true)
            {
                var (ok, message) = AndroidHost.ToggleFifoTap();
                AndroidLog.Info($"wan: fifo tap toggle ok={ok} message={message}");
            }
            // Exercises the exact function the UI's 创建房间 button calls (same code path, no blind tapping).
            if (intent?.GetBooleanExtra("wancreateroom", false) == true)
            {
                var (ok, message) = AndroidHost.CreateWirelessRoom();
                AndroidLog.Info($"wan: create room ok={ok} message={message}");
            }
            if (intent?.GetBooleanExtra("wanstop", false) == true)
            {
                AndroidHost.StopWireless();
            }

            if (intent?.GetBooleanExtra("wanreport", false) == true)
            {
                AndroidHost.ReportWireless();
            }
            if (intent?.GetBooleanExtra("wantest", false) == true)
            {
                AndroidHost.RunWirelessSelfTest();
            }

            if (intent?.GetBooleanExtra("cpudump", false) == true)
            {
                AndroidHost.DumpCpu2D();
            }

            int cpuBench = intent?.GetIntExtra("cpubench", 0) ?? 0;
            if (cpuBench > 0)
            {
                AndroidHost.BenchmarkCpu2DPaused(cpuBench);
            }

            // `--es fifotap start|stop`: record the IPC FIFO word stream (the only seam a cross-platform PVP
            // transport can reuse). The capture lands in the log directory, so "导出日志" copies it out.
            string? fifoTap = intent?.GetStringExtra("fifotap");
            if (!string.IsNullOrEmpty(fifoTap))
            {
                if (fifoTap == "start")
                {
                    string path = System.IO.Path.Combine(AndroidPaths.LogDir, "mm3_fifotap.csv");
                    bool ok = NTRModern.FifoWireTap.Start(path);
                    AndroidLog.Info($"diag: fifo tap start ok={ok} path={path}");
                }
                else if (fifoTap == "stop")
                {
                    string? result = NTRModern.FifoWireTap.Stop();
                    AndroidLog.Info($"diag: fifo tap stop {result}");
                }
            }

            // `--ez exportlogs true`: copy the log/capture directory to Download/mm3save so `adb pull` can read it
            // (release builds are not debuggable, so run-as is unavailable).
            if (intent?.GetBooleanExtra("exportlogs", false) == true && context is not null)
            {
                var (ok, message) = AndroidHost.ExportLogs(context);
                AndroidLog.Info($"diag: export logs ok={ok} {message}");
            }
        }
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        ApplyDebugExtras(intent);
    }

    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e is not null)
        {
            // Back closes whatever RmlUi document covers the game, so the player is never trapped behind the UI.
            // (Synthesizing Escape never worked: documents do not handle it - the native close path does the work.)
            if (e.KeyCode == Keycode.Back && e.Action == KeyEventActions.Down && AndroidUi.IsUiOpen)
            {
                bool closed = AndroidUi.Back();
                if (!closed)
                {
                    // Still covered by something the back path will not dismiss (e.g. the launcher): swallow the key
                    // instead of letting Android exit the app by surprise.
                    AndroidLog.Info("UI: back ignored, UI still open");
                }

                return true;
            }

            AndroidGamepad.OnKeyEvent(e, e.Action == KeyEventActions.Down);
        }

        return base.DispatchKeyEvent(e);
    }

    public override bool DispatchGenericMotionEvent(MotionEvent? e)
    {
        if (e is not null)
        {
            AndroidGamepad.OnMotionEvent(e);
        }

        return base.DispatchGenericMotionEvent(e);
    }

    private void RestorePadFromTouch()
    {
        AndroidGamepad.LastInputWasPhysical = false;
        if (_pad is not null && !AndroidUi.IsUiOpen &&
            _pad.Anchor != PadAnchor.Hidden && _pad.Visibility != ViewStates.Visible)
        {
            _pad.Visibility = ViewStates.Visible;
            _pad.Invalidate();
        }
    }

    /// <summary>
    /// The game picture. Touches here are NDS stylus input; the virtual pad is a separate view stacked on top,
    /// so it consumes its own touches first (plan §8.4).
    /// </summary>
    private sealed class GameSurfaceView : SurfaceView
    {
        private readonly Action _onTouchRestorePad;
        private bool _tracking;

        public GameSurfaceView(Context context, Action onTouchRestorePad) : base(context)
        {
            _onTouchRestorePad = onTouchRestorePad;
            Clickable = true;
            Focusable = true;
        }

        public override bool OnTouchEvent(MotionEvent? e)
        {
            if (e is null)
            {
                return false;
            }

            switch (e.ActionMasked)
            {
                case MotionEventActions.Down:
                case MotionEventActions.PointerDown:
                    if (e.GetToolType(e.ActionIndex) != MotionEventToolType.Mouse)
                    {
                        _onTouchRestorePad();
                    }

                    _tracking = true;
                    AndroidHost.HandleGameTouch(e.GetX(), e.GetY(), 0);
                    return true;
                case MotionEventActions.Move when _tracking:
                    AndroidHost.HandleGameTouch(e.GetX(), e.GetY(), 1);
                    return true;
                case MotionEventActions.Up:
                case MotionEventActions.PointerUp:
                case MotionEventActions.Cancel:
                    _tracking = false;
                    AndroidHost.HandleGameTouch(e.GetX(), e.GetY(), 2);
                    return true;
            }

            return base.OnTouchEvent(e);
        }
    }
}
