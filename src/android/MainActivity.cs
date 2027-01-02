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
    Icon = "@mipmap/ic_launcher",
    RoundIcon = "@mipmap/ic_launcher_round",
    MainLauncher = true,
    ScreenOrientation = ScreenOrientation.SensorLandscape,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode
                         | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.Navigation,
    LaunchMode = LaunchMode.SingleInstance,
    HardwareAccelerated = true)]
public sealed class MainActivity : Activity, ISurfaceHolderCallback
{
    private const int RomPickRequest = 1001;
    private const int SavPickRequest = 1002;
    private const int StatePickRequest = 1003;

    private GameSurfaceView? _gameSurface;
    private VirtualPadView? _pad;
    private TextView? _status;
    private FrameLayout? _drawerOverlay;
    private LinearLayout? _drawerPanel;
    private LinearLayout? _drawerContent;
    private ScrollView? _drawerScroll;
    private readonly List<Button> _drawerButtons = new();
    private int _drawerFocusIndex;
    private long _lastDrawerNavMs;
    private LinearLayout? _padEditBar;
    private TextView? _padEditTitle;
    private TextView? _padEditScaleText;
    private TextView? _padEditAlphaText;
    private volatile bool _drawerOpen;
    private volatile bool _padEditMode;
    private bool _perfOverlay = true;
    private bool _romImporting;
    private bool _savImporting;
    private bool _stateImporting;
    private int _pendingStateImportSlot = 1;
    private int _safeLeft;
    private int _safeTop;
    private int _safeRight;
    private int _safeBottom;
    private System.Threading.Thread? _overlayPollThread;
    private volatile bool _overlayPollStop;
    private bool _overlaysHidden;
    private DiagReceiver? _diagReceiver;
    private global::Android.Window.IOnBackInvokedCallback? _backCallback;
    private LinearLayout? _startOverlay;
    private Button? _startButton;
    private TextView? _startHint;
    private FrameLayout? _progress;
    private TextView? _progressText;
    private ProgressBar? _progressBar;
    private TextView? _progressPercentText;
    private Button? _progressShareLogButton;
    private bool _startupStallAutoExported;
    private Button? _roguelikeButton;
    private TextView? _gamepadBanner;
    private FrameLayout? _root;
    private CustomLayoutEditorView? _customLayoutEditor;
    private Java.Lang.Runnable? _hideBannerRunnable;
    private long _lastGamepadBannerMs;
    private Handler? _uiHandler;
    private Java.Lang.Runnable? _chordLongPressRunnable;
    private bool _chordLongPressed;
    private bool _chordActive;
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
        AndroidHost.HighRefreshModeChanged += high => RunOnUiThread(() => ApplyDisplayRefreshRate(high, _gameSurface?.Holder?.Surface));
        ApplyDisplayRefreshRate(AndroidHost.Settings.Fps120Experimental);

        var root = new FrameLayout(this);
        _root = root;
        _gameSurface = new GameSurfaceView(this, RestorePadFromTouch);
        _gameSurface.Holder?.AddCallback(this);
        root.AddView(_gameSurface, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _pad = new VirtualPadView(this);
        _pad.MenuTapped += () =>
        {
            if (!_drawerOpen && !_padEditMode && !AndroidUi.IsUiOpen)
            {
                OpenDrawer();
            }
        };
        _pad.MenuLongPressed += () =>
        {
            if (!_drawerOpen && !_padEditMode && !AndroidUi.IsUiOpen)
            {
                AndroidUi.ToggleMenu();
            }
        };
        ApplyPadPreferences();
        AndroidHost.VirtualPad = _pad;
        root.AddView(_pad, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // Big, unmissable start/import affordance centered on the screen (clear of cutouts/system bars).
        _startOverlay = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _startOverlay.SetGravity(GravityFlags.Center);
        _startButton = MakeAccentButton("▶  开始游戏");
        _startButton.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 18f);
        _startButton.SetPadding(Dp(32), Dp(14), Dp(32), Dp(14));
        _startButton.Click += (_, _) =>
        {
            if (_romImporting)
            {
                return;
            }
            if (AndroidHost.HasStoredRom)
            {
                StartGame();
            }
            else
            {
                PickRom();
            }
        };
        _startOverlay.AddView(_startButton);

        _startHint = new TextView(this)
        {
            Text = "按返回键可打开左侧设置菜单",
            TextSize = 12f,
        };
        _startHint.SetTextColor(Color.Argb(205, 225, 232, 238));
        _startHint.SetShadowLayer(3f, 0f, 1f, Color.Black);
        _startHint.Gravity = GravityFlags.Center;
        var hintLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        hintLp.TopMargin = Dp(10);
        _startOverlay.AddView(_startHint, hintLp);

        root.AddView(_startOverlay, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center));

        // Top native buttons are intentionally removed; pressing Back opens the left side drawer.
        // 肉鸽模式专属浮动按钮：仅在肉鸽模式下显示，点击切换外部肉鸽 UI 与游戏画面。
        _roguelikeButton = new Button(this)
        {
            Text = "肉鸽",
            TextSize = 13f,
            Visibility = ViewStates.Gone,
        };
        _roguelikeButton.SetAllCaps(false);
        _roguelikeButton.SetTextColor(Color.Rgb(255, 248, 230));
        _roguelikeButton.SetPadding(Dp(12), Dp(6), Dp(12), Dp(6));
        _roguelikeButton.SetMinimumWidth(0);
        _roguelikeButton.SetMinimumHeight(0);
        var rlBg = new global::Android.Graphics.Drawables.GradientDrawable();
        rlBg.SetColor(Color.Argb(205, 26, 36, 28));
        rlBg.SetCornerRadius(Dp(16));
        rlBg.SetStroke(Dp(1), Color.Rgb(242, 188, 78));
        _roguelikeButton.Background = rlBg;
        _roguelikeButton.Click += (_, _) => AndroidUi.RequestToggleRoguelike();
        root.AddView(_roguelikeButton, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Top | GravityFlags.Right)
        { TopMargin = Dp(8), RightMargin = Dp(72) });

        _status = new TextView(this)
        {
            TextSize = 11f,
        };
        _status.SetTextColor(Color.Argb(200, 235, 240, 244));
        _status.SetShadowLayer(3f, 1f, 1f, Color.Black);
        root.AddView(_status, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Bottom | GravityFlags.Left) { LeftMargin = Dp(10), BottomMargin = Dp(8) });

        // Left-side slide-in drawer (toggled by pressing the Back key).
        BuildSideDrawer(root);

        // Floating top-center bar shown only while freely dragging virtual pad buttons.
        BuildPadEditBar(root);

        // Top toast banner shown when a physical gamepad becomes active.
        _gamepadBanner = new TextView(this)
        {
            TextSize = 12.5f,
            Visibility = ViewStates.Gone,
        };
        _gamepadBanner.SetTextColor(Color.Rgb(255, 248, 228));
        _gamepadBanner.SetPadding(Dp(16), Dp(8), Dp(16), Dp(8));
        _gamepadBanner.Gravity = GravityFlags.Center;
        _gamepadBanner.Background = MakeRoundedBg(Color.Argb(230, 22, 30, 24), Color.Rgb(240, 198, 102), 18);
        _gamepadBanner.Elevation = Dp(8);
        root.AddView(_gamepadBanner, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Top | GravityFlags.CenterHorizontal)
        { TopMargin = Dp(14) });

        SetContentView(root);
        AndroidHost.EditCustomLayoutRequested = () => RunOnUiThread(ShowCustomLayoutEditor);

        // Startup progress: Vulkan pipeline compilation blocks for 10-20 s on the first run (the -O0 fallback
        // shaders dominate), and the renderer is now built off the UI thread so this view stays visible and can
        // update until it is ready.
        _progress = new FrameLayout(this);
        _progress.SetBackgroundColor(Color.Argb(255, 12, 16, 12));
        var progressBox = new LinearLayout(this) { Orientation = Orientation.Vertical };
        progressBox.SetGravity(GravityFlags.CenterHorizontal);
        progressBox.SetPadding(Dp(40), Dp(28), Dp(40), Dp(28));

        _progressText = new TextView(this)
        {
            Text = AndroidHost.StartupStatusText,
            TextSize = 15.5f,
        };
        _progressText.SetTextColor(Color.Argb(235, 224, 232, 214));
        _progressText.Gravity = GravityFlags.Center;
        progressBox.AddView(_progressText, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        _progressBar = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Max = 100,
            Progress = AndroidHost.StartupProgressPercent,
            Indeterminate = false,
        };
        _progressBar.ProgressTintList = global::Android.Content.Res.ColorStateList.ValueOf(Color.Rgb(240, 198, 102));
        _progressBar.ProgressBackgroundTintList = global::Android.Content.Res.ColorStateList.ValueOf(Color.Argb(90, 220, 230, 210));
        var barLp = new LinearLayout.LayoutParams(Dp(340), Dp(10));
        barLp.TopMargin = Dp(18);
        progressBox.AddView(_progressBar, barLp);

        _progressPercentText = new TextView(this)
        {
            Text = $"{AndroidHost.StartupProgressPercent}%",
            TextSize = 12.5f,
        };
        _progressPercentText.SetTextColor(Color.Argb(200, 240, 198, 102));
        _progressPercentText.Gravity = GravityFlags.Center;
        var pctLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        pctLp.TopMargin = Dp(8);
        progressBox.AddView(_progressPercentText, pctLp);

        _progressShareLogButton = new Button(this)
        {
            Text = "编译超时？保存并分享日志",
            TextSize = 13.5f,
            Visibility = ViewStates.Gone,
        };
        _progressShareLogButton.SetAllCaps(false);
        _progressShareLogButton.SetTextColor(Color.Rgb(255, 248, 228));
        _progressShareLogButton.SetPadding(Dp(20), Dp(10), Dp(20), Dp(10));
        _progressShareLogButton.Background = MakeRoundedBg(Color.Argb(220, 44, 58, 44), Color.Rgb(240, 198, 102), 18);
        _progressShareLogButton.Click += (_, _) => ExportAndShareStartupLogs();
        var shareLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        shareLp.TopMargin = Dp(22);
        progressBox.AddView(_progressShareLogButton, shareLp);

        _progress.AddView(progressBox, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center));
        root.AddView(_progress, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // Keep the controls out of the system bars / cutout, but leave the game surface full-bleed.
        root.SetOnApplyWindowInsetsListener(new ControlInsetsListener(this, _status));
        root.RequestApplyInsets();

        _uiHandler = new Handler(Looper.MainLooper!);
        _hideBannerRunnable = new Java.Lang.Runnable(() =>
        {
            if (_gamepadBanner is null) return;
            _gamepadBanner.Animate()?.Alpha(0f).SetDuration(260).WithEndAction(new Java.Lang.Runnable(() =>
            {
                if (_gamepadBanner is not null)
                {
                    _gamepadBanner.Visibility = ViewStates.Gone;
                }
            })).Start();
        });
        _chordLongPressRunnable = new Java.Lang.Runnable(() =>
        {
            if (_chordActive && !_padEditMode)
            {
                _chordLongPressed = true;
                _gameSurface?.PerformHapticFeedback(FeedbackConstants.LongPress);
                if (_drawerOpen)
                {
                    CloseDrawer();
                }
                AndroidUi.ToggleMenu();
            }
        });
        AndroidGamepad.SettingsChordDown += OnSettingsChordDown;
        AndroidGamepad.SettingsChordUp += OnSettingsChordUp;
        AndroidGamepad.GamepadActivated += OnGamepadActivated;

        RefreshStatus();
        PrepareEmbeddedContent();
        StartOverlayPolling();

        if (AndroidHost.ConsumePendingPreviousCrash() is { } prevCrash)
        {
            // Pause Vulkan shader compilation BEFORE the surface callback starts compiling,
            // so devices that crash during shader compile can still share/save logs safely.
            AndroidHost.DeferRendererInit = true;
            ShowPreviousCrashDialog(prevCrash);
        }

        // Android 13+ (mandatory for targetSdk 36 on Android 16/17): register predictive-back callback
        // so edge-swipe / back gestures route to HandleBack() instead of finishing the Activity.
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
        {
            _backCallback = new BackCallback(HandleBack);
            OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(
                global::Android.Window.IOnBackInvokedDispatcher.PriorityDefault,
                _backCallback);
        }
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
            AndroidGamepad.SuppressGameInput = uiOpen || _drawerOpen || _padEditMode;
            if (uiOpen) NTRModern.SystemClock.PrewarmHostThreads();
            bool showMenuGear = !uiOpen && !_drawerOpen && AndroidHost.RendererReady && !AndroidGamepad.LastInputWasPhysical;
            bool hidePad = uiOpen || _drawerOpen || (!_padEditMode && (AndroidGamepad.LastInputWasPhysical || (!showMenuGear && _pad?.Anchor == PadAnchor.Hidden)));
            if (uiOpen != _overlaysHidden)
            {
                bool closingUi = _overlaysHidden && !uiOpen;
                _overlaysHidden = uiOpen;
                if (closingUi)
                {
                    AndroidGamepad.ClearStateAndSuppress(220);
                }
                AndroidLog.Info($"UI open={uiOpen}: native overlays {(uiOpen ? "hidden" : "shown")}");
                if (uiOpen)
                {
                    // One layout dump per open (queued: the element tree may only be walked from the presenter thread).
                    // This is the only way to inspect the layout here - native overlays are hidden while the UI is up.
                    AndroidUi.RequestLayoutDump();
                }
            }

            RunOnUiThread(() =>
            {
                if (_pad is not null)
                {
                    _pad.SetShowMenuButton(showMenuGear);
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

                // Hide the centred start/import button once the game runs or an overlay covers it.
                if (_startOverlay is not null)
                {
                    _startOverlay.Visibility = (AndroidHost.IsGameStarted || uiOpen || _drawerOpen || _padEditMode)
                        ? ViewStates.Gone
                        : ViewStates.Visible;
                }

                if (_status is not null)
                {
                    _status.Visibility = (AndroidHost.IsGameStarted || uiOpen || _drawerOpen || _padEditMode)
                        ? ViewStates.Gone
                        : ViewStates.Visible;
                }

                if (_progress is not null)
                {
                    bool ready = AndroidHost.RendererReady;
                    _progress.Visibility = ready ? ViewStates.Gone : ViewStates.Visible;
                    if (!ready)
                    {
                        int pct = Math.Clamp(AndroidHost.StartupProgressPercent, 0, 100);
                        long elapsedSec = Math.Max(0, (System.Environment.TickCount64 - AndroidHost.StartupInitTimestampMs) / 1000);
                        // While Vulkan shader compilation blocks inside FrameRenderer ctor (10%), gently creep up to 48%
                        // so the bar visibly reflects progress instead of looking frozen.
                        int displayPct = pct == 10 ? Math.Min(48, 10 + (int)(elapsedSec * 2)) : pct;
                        if (_progressText is not null)
                        {
                            _progressText.Text = AndroidHost.StartupStatusText;
                        }
                        if (_progressBar is not null)
                        {
                            _progressBar.SetProgress(displayPct, animate: true);
                        }
                        if (_progressPercentText is not null)
                        {
                            _progressPercentText.Text = $"{displayPct}% · 已耗时 {elapsedSec} 秒";
                        }
                        if (_progressShareLogButton is not null)
                        {
                            bool showShare = elapsedSec >= 180;
                            if (showShare && !_startupStallAutoExported)
                            {
                                _startupStallAutoExported = true;
                                try
                                {
                                    AndroidHost.ExportLogs(this);
                                    Toast.MakeText(this, "着色器编译耗时较长，已自动保存日志到 Download/mm3logs/", ToastLength.Long)?.Show();
                                }
                                catch (Exception ex)
                                {
                                    AndroidLog.Warn($"Auto-export startup logs failed: {ex.Message}");
                                }
                            }
                            var desired = showShare ? ViewStates.Visible : ViewStates.Gone;
                            if (_progressShareLogButton.Visibility != desired)
                            {
                                _progressShareLogButton.Visibility = desired;
                            }
                        }
                    }
                }

                if (_roguelikeButton is not null)
                {
                    bool showRl = AndroidHost.IsGameStarted
                        && MetalMax3.Roguelike.RoguelikeRuntime.IsDedicatedSaveSession
                        && !_drawerOpen
                        && !_padEditMode
                        && AndroidHost.RendererReady;
                    var desiredRl = showRl ? ViewStates.Visible : ViewStates.Gone;
                    if (_roguelikeButton.Visibility != desiredRl)
                    {
                        _roguelikeButton.Visibility = desiredRl;
                    }
                }
        });
    }

    /// <summary>Builds the left slide-in control drawer opened with the Back key.</summary>
    private void BuildSideDrawer(FrameLayout root)
    {
        var overlay = new FrameLayout(this)
        {
            Visibility = ViewStates.Gone,
            Clickable = true,
            Focusable = true,
        };
        overlay.SetBackgroundColor(Color.Argb(140, 0, 0, 0));
        overlay.Click += (_, _) => CloseDrawer();

        var panel = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Clickable = true,
        };
        panel.SetBackgroundColor(Color.Argb(245, 20, 24, 28));
        var panelBg = new global::Android.Graphics.Drawables.GradientDrawable();
        panelBg.SetColor(Color.Argb(245, 20, 24, 28));
        panelBg.SetStroke(Dp(1), Color.Argb(90, 210, 220, 230));
        panel.Background = panelBg;

        var scroll = new ScrollView(this);
        var content = new LinearLayout(this) { Orientation = Orientation.Vertical };
        content.SetPadding(Dp(14), Dp(14), Dp(14), Dp(18));
        scroll.AddView(content);
        panel.AddView(scroll, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, 0, 1f));

        // Pinned footer with Exit Game button
        var footer = new LinearLayout(this) { Orientation = Orientation.Vertical };
        footer.SetPadding(Dp(14), Dp(8), Dp(14), Dp(14));
        var divider = new View(this);
        divider.SetBackgroundColor(Color.Argb(45, 255, 255, 255));
        footer.AddView(divider, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Math.Max(1, Dp(1)))
        {
            BottomMargin = Dp(8),
        });
        var exitBtn = MakeDangerButton("退出游戏");
        exitBtn.Click += (_, _) => ConfirmExitGame();
        footer.AddView(exitBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        panel.AddView(footer, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        var panelParams = new FrameLayout.LayoutParams(Dp(300), ViewGroup.LayoutParams.MatchParent, GravityFlags.Left);
        overlay.AddView(panel, panelParams);

        root.AddView(overlay, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _drawerOverlay = overlay;
        _drawerPanel = panel;
        _drawerContent = content;
        _drawerScroll = scroll;
    }

    private void OpenDrawer()
    {
        if (_drawerOpen || _drawerOverlay is null || _drawerPanel is null)
        {
            return;
        }

        PopulateDrawer();
        _drawerOpen = true;
        AndroidGamepad.SuppressGameInput = true;
        AndroidGamepad.ClearStateAndSuppress(120);
        _drawerOverlay.Visibility = ViewStates.Visible;
        _drawerOverlay.Alpha = 0f;
        _drawerPanel.TranslationX = -Dp(320);
        _drawerOverlay.Animate()?.Alpha(1f).SetDuration(160).Start();
        _drawerPanel.Animate()?.TranslationX(0f).SetDuration(200)
            .SetInterpolator(new global::Android.Views.Animations.DecelerateInterpolator()).Start();
        if (_pad is not null)
        {
            _pad.Visibility = ViewStates.Gone;
        }
        if (_startOverlay is not null)
        {
            _startOverlay.Visibility = ViewStates.Gone;
        }
        if (_status is not null)
        {
            _status.Visibility = ViewStates.Gone;
        }
        FocusDrawerItem(0);
        _drawerOverlay.Post(() =>
        {
            if (_drawerOpen)
            {
                FocusDrawerItem(_drawerFocusIndex);
            }
        });
    }

    private void CloseDrawer()
    {
        if (!_drawerOpen || _drawerOverlay is null || _drawerPanel is null)
        {
            return;
        }

        _drawerOpen = false;
        AndroidGamepad.ClearStateAndSuppress(250);
        AndroidGamepad.SuppressGameInput = AndroidUi.IsUiOpen || _padEditMode;
        _drawerPanel.Animate()?.TranslationX(-Dp(320)).SetDuration(160).Start();
        _drawerOverlay.Animate()?.Alpha(0f).SetDuration(160).WithEndAction(new Java.Lang.Runnable(() =>
        {
            if (!_drawerOpen && _drawerOverlay is not null)
            {
                _drawerOverlay.Visibility = ViewStates.Gone;
            }
            if (!_padEditMode)
            {
                RefreshStatus();
                ApplyPadPreferences();
            }
        })).Start();
    }

    private void ShowSettings() => OpenDrawer();

    private void PopulateDrawer()
    {
        if (_drawerContent is null)
        {
            return;
        }

        _drawerContent.RemoveAllViews();
        _drawerButtons.Clear();
        _drawerFocusIndex = 0;
        _drawerContent.SetPadding(Dp(14) + _safeLeft, Dp(14) + _safeTop, Dp(14), Dp(16) + _safeBottom);

        // Header
        var title = new TextView(this)
        {
            Text = "重装机兵3",
            TextSize = 19f,
        };
        title.SetTextColor(Color.Rgb(240, 198, 102));
        title.SetTypeface(title.Typeface, TypefaceStyle.Bold);
        _drawerContent.AddView(title);

        var sub = new TextView(this)
        {
            Text = $"{(AndroidHost.HasStoredRom ? "ROM 已就绪" : "未导入 ROM")} · {(AndroidHost.IsGameStarted ? "运行中" : "待启动")}",
            TextSize = 12f,
        };
        sub.SetTextColor(Color.Argb(190, 205, 215, 224));
        var subLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        subLp.BottomMargin = Dp(10);
        _drawerContent.AddView(sub, subLp);

        void AddSection(string name)
        {
            var header = new TextView(this)
            {
                Text = name,
                TextSize = 11f,
            };
            header.SetTextColor(Color.Argb(170, 224, 184, 96));
            header.SetTypeface(header.Typeface, TypefaceStyle.Bold);
            var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            lp.SetMargins(Dp(2), Dp(10), Dp(2), Dp(4));
            _drawerContent.AddView(header, lp);
        }

        Button AddRow(string label, bool accent = false)
        {
            var button = accent ? MakeAccentButton(label) : MakeDrawerRowButton(label);
            button.Focusable = true;
            button.FocusableInTouchMode = false;
            var lp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            lp.SetMargins(0, Dp(2), 0, Dp(2));
            _drawerContent.AddView(button, lp);
            _drawerButtons.Add(button);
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

        void AddAction(string label, Action action, bool accent = false)
        {
            var button = AddRow(label, accent);
            button.Click += (_, _) => action();
        }

        // Quick actions
        AddSection("快捷操作");
        AddAction("继续游戏", CloseDrawer, accent: true);
        if (!AndroidHost.IsGameStarted && AndroidHost.HasStoredRom)
        {
            AddAction("启动游戏", () =>
            {
                CloseDrawer();
                StartGame();
            });
        }
        AddAction("打开游戏内菜单", () =>
        {
            CloseDrawer();
            AndroidUi.ToggleMenu();
        });
        AddAction(AndroidHost.HasStoredRom ? "更换 ROM 文件" : "导入 ROM 文件", () =>
        {
            CloseDrawer();
            PickRom();
        });

        // Display & Graphics
        AddSection("画面与布局");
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

        static string PresetName(int composite, int scale3d) => (composite, scale3d) switch
        {
            (1, 1) => "流畅",
            (2, 2) => "平衡",
            (4, 4) => "清晰",
            _ => "自定义",
        };

        AddSetting("画质预设", () =>
        {
            var s = AndroidHost.Settings;
            return $"{PresetName(s.RenderScale, s.RenderScale3D)}（2D {s.RenderScale}x · 3D {s.RenderScale3D}x）";
        }, () =>
        {
            var s = AndroidHost.Settings;
            (s.RenderScale, s.RenderScale3D) = (s.RenderScale, s.RenderScale3D) switch
            {
                (1, 1) => (2, 2),
                (2, 2) => (4, 4),
                _ => (1, 1),
            };
            AndroidHost.SaveAndApplySettings();
        });

        AddSetting("3D 分辨率", () => AndroidHost.Settings.RenderScale3D switch
        {
            1 => "1x (256x192)",
            2 => "2x (512x384)",
            3 => "3x (768x576)",
            _ => "4x (1024x768)",
        }, () =>
        {
            int next = AndroidHost.Settings.RenderScale3D >= 4
                ? 1
                : AndroidHost.Settings.RenderScale3D + 1;
            AndroidHost.Settings.RenderScale3D = next;
            AndroidHost.Settings.RenderScale = next;
            AndroidHost.SaveAndApplySettings();
        });

        AddSetting("2D 内部画质", () => $"{AndroidHost.Settings.RenderScale}x", AndroidHost.CycleRenderScale);

        AddSetting("120FPS 流畅插值", () => AndroidHost.Settings.Fps120Experimental ? "开" : "关", () =>
        {
            AndroidHost.Settings.Fps120Experimental = !AndroidHost.Settings.Fps120Experimental;
            ApplyDisplayRefreshRate(AndroidHost.Settings.Fps120Experimental, _gameSurface?.Holder?.Surface);
            AndroidHost.SaveAndApplySettings();
        });

        AddSetting("帧率叠加层", () => _perfOverlay ? "开" : "关", () =>
        {
            _perfOverlay = !_perfOverlay;
            AndroidUi.SetPerfOverlay(_perfOverlay);
        });

        // 游戏速度：0.5x 慢放 / 1x 原始 / 1.5x / 2x / 3x / 4x 快进，点一下切换一档并立即生效（写入 android.ini）。
        AddSetting("游戏速度", () => AndroidHost.Settings.GameSpeedLabel, () =>
        {
            AndroidHost.CycleGameSpeed();
            Toast.MakeText(this, $"游戏速度：{AndroidHost.Settings.GameSpeedLabel}", ToastLength.Short)?.Show();
        });

        // Virtual Pad
        AddSection("虚拟按键与手柄");
        AddSetting("手柄 AB/XY 互换", () => AndroidHost.Settings.GamepadSwapAbXy
            ? "开（下确定 / 右取消）"
            : "关（右确定 / 下取消）", () =>
        {
            AndroidHost.Settings.GamepadSwapAbXy = !AndroidHost.Settings.GamepadSwapAbXy;
            AndroidGamepad.SwapAbXy = AndroidHost.Settings.GamepadSwapAbXy;
            AndroidHost.SaveAndApplySettings();
        });

        AddSetting("显示位置", () => AndroidHost.Settings.PadAnchor switch
        {
            0 => "两侧",
            1 => "仅左侧方向键",
            2 => "仅右侧按键",
            _ => "隐藏",
        }, () =>
        {
            AndroidHost.Settings.PadAnchor = (AndroidHost.Settings.PadAnchor + 1) % 4;
            SavePad();
        });

        AddSetting("按键大小", () => $"{AndroidHost.Settings.PadScalePercent}%", () =>
        {
            AndroidHost.Settings.PadScalePercent =
                NextStep([60, 80, 100, 120, 140, 160, 180], AndroidHost.Settings.PadScalePercent);
            SavePad();
        });

        AddSetting("透明度", () => $"{AndroidHost.Settings.PadAlphaPercent}%", () =>
        {
            AndroidHost.Settings.PadAlphaPercent =
                NextStep([30, 50, 70, 85, 100], AndroidHost.Settings.PadAlphaPercent);
            SavePad();
        });

        AddSetting("垂直高度", () => $"距底 {100 - AndroidHost.Settings.PadVerticalPercent}%", () =>
        {
            AndroidHost.Settings.PadVerticalPercent =
                NextStep([100, 80, 60, 40, 20, 0], AndroidHost.Settings.PadVerticalPercent);
            SavePad();
        });

        AddAction("自由拖动调整按键位置", () =>
        {
            if (AndroidHost.Settings.PadAnchor == (int)PadAnchor.Hidden)
            {
                AndroidHost.Settings.PadAnchor = (int)PadAnchor.Both;
                SavePad();
            }
            CloseDrawer();
            EnterPadEditMode();
        }, accent: true);

        AddAction("重置按键位置与单键样式", () =>
        {
            AndroidHost.Settings.ResetPadOffsets();
            AndroidHost.Settings.ResetPadGroupStyles();
            SavePad();
            Toast.MakeText(this, "虚拟按键位置、大小与透明度已重置。", ToastLength.Short)?.Show();
        });

        // Saves & Multiplayer
        AddSection("存档与联机");
        AddAction("导入存档 (.sav)", () =>
        {
            CloseDrawer();
            PickSav();
        });
        AddAction("导入即时存档", () =>
        {
            CloseDrawer();
            ShowImportStateSlotPicker();
        });
        AddAction("分享存档 (.sav)", () =>
        {
            CloseDrawer();
            var (_, message) = AndroidHost.ShareCurrentSave(this);
            Toast.MakeText(this, message, ToastLength.Short)?.Show();
        });
        AddAction("分享即时存档", () =>
        {
            CloseDrawer();
            ShowShareStateSlotPicker();
        });
        AddAction("导出存档", ExportSave);
        AddAction("共享存档给对端", () =>
        {
            var (ok, message) = AndroidHost.SendSaveToPeer();
            Toast.MakeText(this, message, ToastLength.Long)?.Show();
            AndroidLog.Info($"ui: send save ok={ok} {message}");
        });
        AddAction("导入收到的存档", () =>
        {
            var (ok, message) = AndroidHost.ImportReceivedSave();
            Toast.MakeText(this, message, ToastLength.Long)?.Show();
            AndroidLog.Info($"ui: import save ok={ok} {message}");
        });
        AddAction("导出日志", ExportLogs);
        AddSetting("性能报告录制（F9）", () => PerfRecorder.IsRecording
                ? "录制中（点此结束）"
                : "关闭（点此开始）",
            () =>
            {
                if (PerfRecorder.IsRecording)
                {
                    PerfRecorder.Stop();
                    string saved = PerfRecorder.LastReportPath ?? "(无)";
                    AndroidLog.Info($"perf-recorder: stop saved={saved}");
                    Toast.MakeText(this, $"性能报告已保存：{saved}", ToastLength.Long)?.Show();
                }
                else
                {
                    PerfRecorder.Start();
                    AndroidLog.Info($"perf-recorder: start dir={PerfRecorder.OutputDirectory}");
                    Toast.MakeText(this, "已开始 F9 性能报告录制，复现卡顿后再次点击结束。", ToastLength.Long)?.Show();
                }
            });
        AddSetting("联机抓包（M1）", () => AndroidHost.FifoTapRecording
                ? $"录制中 ↑{NTRModern.FifoWireTap.UpstreamWords} ↓{NTRModern.FifoWireTap.DownstreamWords}"
                : "关闭",
            () =>
            {
                var (ok, message) = AndroidHost.ToggleFifoTap();
                Toast.MakeText(this, message, ToastLength.Long)?.Show();
                AndroidLog.Info($"ui: fifo tap toggle ok={ok} {message}");
            });
    }

    private void ConfirmExitGame()
    {
        var dialog = new AlertDialog.Builder(this)
            .SetTitle("退出游戏")
            .SetMessage("确定要保存并退出《重装机兵3》吗？")
            .SetPositiveButton("退出", (_, _) =>
            {
                CloseDrawer();
                AndroidHost.RequestQuit();
                Finish();
            })
            .SetNegativeButton("取消", (_, _) => { })
            .Create();
        dialog.Show();
    }

    /// <summary>Pads overlay controls and virtual pad by the system bars + display cutout, leaving the surface edge-to-edge.</summary>
    private sealed class ControlInsetsListener(MainActivity owner, View status)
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

            owner._safeLeft = left;
            owner._safeTop = top;
            owner._safeRight = right;
            owner._safeBottom = bottom;
            owner._pad?.SetSafeInsets(left, top, right, bottom);

            if (status.LayoutParameters is FrameLayout.LayoutParams statusParams)
            {
                statusParams.LeftMargin = owner.Dp(10) + left;
                statusParams.BottomMargin = owner.Dp(8) + bottom;
                status.LayoutParameters = statusParams;
            }

            if (owner._roguelikeButton?.LayoutParameters is FrameLayout.LayoutParams rlParams)
            {
                rlParams.TopMargin = owner.Dp(8) + top;
                rlParams.RightMargin = owner.Dp(66) + right;
                owner._roguelikeButton.LayoutParameters = rlParams;
            }

            if (owner._gamepadBanner?.LayoutParameters is FrameLayout.LayoutParams bannerParams)
            {
                bannerParams.TopMargin = owner.Dp(14) + top;
                owner._gamepadBanner.LayoutParameters = bannerParams;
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

    private void BuildPadEditBar(FrameLayout root)
    {
        var bar = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone,
        };
        bar.SetGravity(GravityFlags.CenterHorizontal);
        bar.Background = MakeRoundedBg(Color.Argb(232, 20, 24, 28), Color.Argb(185, 240, 198, 102), 10);
        bar.SetPadding(Dp(12), Dp(6), Dp(10), Dp(8));

        // Row 1: selected group title + reset + done
        var topRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        topRow.SetGravity(GravityFlags.CenterVertical);

        var title = new TextView(this)
        {
            Text = "点选或拖动按键",
            TextSize = 13f,
        };
        title.SetTextColor(Color.Rgb(240, 198, 102));
        title.SetTypeface(title.Typeface, TypefaceStyle.Bold);
        var titleLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        titleLp.RightMargin = Dp(12);
        topRow.AddView(title, titleLp);

        var resetBtn = MakeButton("全部重置");
        resetBtn.Click += (_, _) =>
        {
            AndroidHost.Settings.ResetPadOffsets();
            AndroidHost.Settings.ResetPadGroupStyles();
            _pad?.ApplyOffsets(AndroidHost.Settings);
            AndroidHost.SaveAndApplySettings();
        };
        var resetLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        resetLp.RightMargin = Dp(6);
        topRow.AddView(resetBtn, resetLp);

        var doneBtn = MakeAccentButton("完成");
        doneBtn.SetPadding(Dp(16), Dp(5), Dp(16), Dp(5));
        doneBtn.Click += (_, _) => ExitPadEditMode();
        topRow.AddView(doneBtn);
        bar.AddView(topRow);

        // Row 2: per-group scale & opacity controls
        var tuneRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        tuneRow.SetGravity(GravityFlags.CenterVertical);
        var tuneRowLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        tuneRowLp.TopMargin = Dp(6);

        TextView MakeLabel(string text, int rightMarginDp = 4)
        {
            var tv = new TextView(this) { Text = text, TextSize = 12f };
            tv.SetTextColor(Color.Rgb(225, 232, 238));
            var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
            lp.RightMargin = Dp(rightMarginDp);
            tuneRow.AddView(tv, lp);
            return tv;
        }

        Button MakeMiniBtn(string text, Action onClick, int rightMarginDp = 4)
        {
            var b = MakeButton(text);
            b.SetPadding(Dp(10), Dp(2), Dp(10), Dp(2));
            b.SetMinWidth(Dp(34));
            b.SetMinimumWidth(Dp(34));
            b.SetMinHeight(Dp(28));
            b.SetMinimumHeight(Dp(28));
            b.Click += (_, _) => onClick();
            var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
            lp.RightMargin = Dp(rightMarginDp);
            tuneRow.AddView(b, lp);
            return b;
        }

        MakeLabel("大小");
        MakeMiniBtn("－", () => _pad?.AdjustSelectedScale(-10));
        var scaleVal = MakeLabel("100%", 4);
        scaleVal.SetMinWidth(Dp(40));
        scaleVal.Gravity = GravityFlags.Center;
        MakeMiniBtn("＋", () => _pad?.AdjustSelectedScale(10), 12);

        MakeLabel("透明度");
        MakeMiniBtn("－", () => _pad?.AdjustSelectedAlpha(-10));
        var alphaVal = MakeLabel("100%", 4);
        alphaVal.SetMinWidth(Dp(40));
        alphaVal.Gravity = GravityFlags.Center;
        MakeMiniBtn("＋", () => _pad?.AdjustSelectedAlpha(10), 0);

        bar.AddView(tuneRow, tuneRowLp);

        root.AddView(bar, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Top | GravityFlags.CenterHorizontal) { TopMargin = Dp(12) });

        _padEditBar = bar;
        _padEditTitle = title;
        _padEditScaleText = scaleVal;
        _padEditAlphaText = alphaVal;

        if (_pad is not null)
        {
            _pad.EditSelectionChanged += (name, scalePct, alphaPct) => RunOnUiThread(() =>
            {
                if (_padEditTitle is not null)
                {
                    _padEditTitle.Text = string.IsNullOrEmpty(name) ? "点选或拖动按键" : $"当前选中：{name}";
                }
                if (_padEditScaleText is not null)
                {
                    _padEditScaleText.Text = $"{scalePct}%";
                }
                if (_padEditAlphaText is not null)
                {
                    _padEditAlphaText.Text = $"{alphaPct}%";
                }
            });
        }
    }

    private void EnterPadEditMode()
    {
        if (_padEditMode || _pad is null)
        {
            return;
        }

        _padEditMode = true;
        AndroidGamepad.LastInputWasPhysical = false;
        _pad.ApplyOffsets(AndroidHost.Settings);
        _pad.SetEditMode(true);
        if (_padEditBar is not null)
        {
            if (_padEditBar.LayoutParameters is FrameLayout.LayoutParams lp)
            {
                lp.TopMargin = Dp(12) + _safeTop;
                _padEditBar.LayoutParameters = lp;
            }
            _padEditBar.Visibility = ViewStates.Visible;
        }
        if (_startOverlay is not null)
        {
            _startOverlay.Visibility = ViewStates.Gone;
        }
        if (_status is not null)
        {
            _status.Visibility = ViewStates.Gone;
        }
    }

    private void ExitPadEditMode()
    {
        if (!_padEditMode)
        {
            return;
        }

        _padEditMode = false;
        if (_pad is not null)
        {
            _pad.SaveOffsetsTo(AndroidHost.Settings);
            _pad.SetEditMode(false);
        }
        AndroidHost.SaveAndApplySettings();
        if (_padEditBar is not null)
        {
            _padEditBar.Visibility = ViewStates.Gone;
        }
        RefreshStatus();
        ApplyPadPreferences();
        Toast.MakeText(this, "已保存虚拟按键位置。", ToastLength.Short)?.Show();
    }

    private void ApplyPadPreferences()
    {
        var s = AndroidHost.Settings;
        _pad?.ApplyPreferences(s.PadScalePercent, s.PadAlphaPercent, s.PadAnchor, s.PadVerticalPercent);
        _pad?.ApplyOffsets(s);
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

    /// <summary>
    /// Shown on the shader compilation screen after 3+ minutes: exports logs to Download/mm3logs/,
    /// packages a zip under crashes/ for CrashShareProvider, and opens the system Share Sheet.
    /// </summary>
    private void ExportAndShareStartupLogs()
    {
        try
        {
            long elapsedSec = Math.Max(0, (System.Environment.TickCount64 - AndroidHost.StartupInitTimestampMs) / 1000);
            AndroidHost.ExportLogs(this);

            string crashesDir = System.IO.Path.Combine(AndroidPaths.LogDir, "crashes");
            Directory.CreateDirectory(crashesDir);
            string zipName = $"mm3_shader_stall_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
            string zipPath = System.IO.Path.Combine(crashesDir, zipName);

            string deviceInfo =
                $"{Build.Manufacturer} {Build.Model} / " +
                $"Android {Build.VERSION.Release} (API {(int)Build.VERSION.SdkInt})";

            using (var fs = File.Create(zipPath))
            using (var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
            {
                var addedEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                var summaryEntry = zip.CreateEntry("startup_status.txt");
                addedEntries.Add("startup_status.txt");
                using (var sw = new StreamWriter(summaryEntry.Open()))
                {
                    sw.WriteLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                    sw.WriteLine($"ElapsedSeconds: {elapsedSec}");
                    sw.WriteLine($"ProgressPercent: {AndroidHost.StartupProgressPercent}");
                    sw.WriteLine($"Device: {deviceInfo}");
                    sw.WriteLine($"StatusText:\n{AndroidHost.StartupStatusText}");
                }

                foreach (string file in Directory.EnumerateFiles(AndroidPaths.LogDir))
                {
                    string name = System.IO.Path.GetFileName(file);
                    if (!addedEntries.Add(name)) continue;
                    using var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var entry = zip.CreateEntry(name);
                    using var dst = entry.Open();
                    src.CopyTo(dst);
                }

                string flight = AndroidLog.FlightRecorderPath;
                if (!string.IsNullOrWhiteSpace(flight) && File.Exists(flight))
                {
                    string name = System.IO.Path.GetFileName(flight);
                    if (addedEntries.Add(name))
                    {
                        using var src = new FileStream(flight, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        var entry = zip.CreateEntry(name);
                        using var dst = entry.Open();
                        src.CopyTo(dst);
                    }
                }
            }

            var (savedOk, savedMsg) = AndroidHost.SaveFileToDownloadsLogs(this, zipPath, zipName);
            Toast.MakeText(
                this,
                savedOk ? $"已保存日志到 {savedMsg}" : "日志打包完成，正在打开分享面板",
                ToastLength.Long)?.Show();

            var uri = CrashShareProvider.GetUriForFile(zipName);
            var sendIntent = new Intent(Intent.ActionSend);
            sendIntent.SetType("application/zip");
            sendIntent.PutExtra(Intent.ExtraStream, uri);
            sendIntent.PutExtra(Intent.ExtraSubject, $"MM3 着色器编译卡住日志 ({elapsedSec}s)");
            sendIntent.PutExtra(Intent.ExtraText, $"Metal Max 3 着色器编译超时报告\n已等待：{elapsedSec} 秒\n当前状态：{AndroidHost.StartupStatusText}");
            sendIntent.AddFlags(ActivityFlags.GrantReadUriPermission);
            StartActivity(Intent.CreateChooser(sendIntent, "分享编译日志给作者"));
        }
        catch (Exception ex)
        {
            AndroidLog.Error("ExportAndShareStartupLogs failed", ex);
            Toast.MakeText(this, $"保存或分享日志失败：{ex.Message}", ToastLength.Long)?.Show();
        }
    }

    private void ShowPreviousCrashDialog(CrashReportBundle bundle)
    {
        try
        {
            // Auto-copy crash zip to Download/mm3logs/ immediately so even if the user taps Cancel or the device
            // crashes again, the log is already accessible in the system Downloads folder.
            var (savedOk, savedPath) = AndroidHost.SaveFileToDownloadsLogs(this, bundle.ZipPath);
            string autoSavedHint = savedOk ? $"\n已自动保存到：{savedPath}" : "";
            string dumpHint = bundle.HasDumpOrTrace ? "（已包含原生崩溃追踪信息）" : "";
            string body = $"检测到上次游戏可能未正常退出，已打包崩溃日志{dumpHint}。\n" +
                          $"已暂停着色器编译，请先分享或保存日志后再继续启动。\n\n" +
                          $"时间：{bundle.StartedAtLocal:yyyy-MM-dd HH:mm:ss}\n" +
                          $"原因：{bundle.ReasonSummary}{autoSavedHint}\n\n" +
                          $"原始包位置：\n{bundle.DisplayPath}";

            var dialog = new AlertDialog.Builder(this)
                .SetTitle("检测到上次异常退出")
                .SetMessage(body)
                .SetCancelable(false)
                .SetPositiveButton("一键分享日志", (_, _) => { })
                .SetNeutralButton("保存到 Download", (_, _) => { })
                .SetNegativeButton("继续启动", (_, _) =>
                {
                    AndroidHost.ResumeDeferredRendererInit();
                })
                .Create();
            if (dialog is null)
            {
                AndroidHost.ResumeDeferredRendererInit();
                return;
            }

            dialog.Show();

            // Override Positive & Neutral click listeners so tapping Share / Save does NOT dismiss the dialog
            // or trigger shader compilation until the user explicitly taps「继续启动」.
            var shareBtn = dialog.GetButton((int)DialogButtonType.Positive);
            if (shareBtn is not null)
            {
                shareBtn.Click += (_, _) =>
                {
                    AndroidCrashHandler.ShareCrashBundle(this, bundle);
                };
            }

            var saveBtn = dialog.GetButton((int)DialogButtonType.Neutral);
            if (saveBtn is not null)
            {
                saveBtn.Click += (_, _) =>
                {
                    var (ok, pathOrErr) = AndroidHost.SaveFileToDownloadsLogs(this, bundle.ZipPath);
                    Toast.MakeText(this,
                        ok ? $"已保存到 {pathOrErr}" : $"保存失败：{pathOrErr}",
                        ToastLength.Long)?.Show();
                };
            }
        }
        catch (Exception ex)
        {
            AndroidLog.Warn($"ShowPreviousCrashDialog failed: {ex.Message}");
            AndroidHost.ResumeDeferredRendererInit();
        }
    }

    private void FocusDrawerItem(int index)
    {
        if (_drawerButtons.Count == 0)
        {
            return;
        }

        _drawerFocusIndex = Math.Clamp(index, 0, _drawerButtons.Count - 1);
        for (int i = 0; i < _drawerButtons.Count; i++)
        {
            _drawerButtons[i].Selected = (i == _drawerFocusIndex);
        }
        var btn = _drawerButtons[_drawerFocusIndex];
        btn.RequestFocus();
        if (_drawerScroll is not null)
        {
            _drawerScroll.Post(() =>
            {
                var rect = new Rect(0, 0, btn.Width, btn.Height);
                _drawerScroll.RequestChildRectangleOnScreen(btn, rect, false);
            });
        }
    }

    private void MoveDrawerFocus(int delta)
    {
        if (_drawerButtons.Count == 0)
        {
            return;
        }

        int next = (_drawerFocusIndex + delta + _drawerButtons.Count) % _drawerButtons.Count;
        FocusDrawerItem(next);
    }

    private global::Android.Graphics.Drawables.StateListDrawable MakeSelectableRoundedBg(
        Color fill, Color stroke, Color focusFill, Color focusStroke, int radiusDp = 8)
    {
        var list = new global::Android.Graphics.Drawables.StateListDrawable();
        var focused = MakeRoundedBg(focusFill, focusStroke, radiusDp);
        focused.SetStroke(Math.Max(2, Dp(2)), focusStroke);
        list.AddState([global::Android.Resource.Attribute.StateSelected], focused);
        list.AddState([global::Android.Resource.Attribute.StateFocused], focused);
        list.AddState([global::Android.Resource.Attribute.StatePressed], focused);
        list.AddState([], MakeRoundedBg(fill, stroke, radiusDp));
        return list;
    }

    private global::Android.Graphics.Drawables.GradientDrawable MakeRoundedBg(Color fill, Color stroke, int radiusDp = 8)
    {
        var bg = new global::Android.Graphics.Drawables.GradientDrawable();
        bg.SetShape(global::Android.Graphics.Drawables.ShapeType.Rectangle);
        bg.SetCornerRadius(Dp(radiusDp));
        bg.SetColor(fill);
        bg.SetStroke(Math.Max(1, Dp(1)), stroke);
        return bg;
    }

    private Button MakeDrawerRowButton(string text)
    {
        var button = new Button(this) { Text = text };
        button.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 13.5f);
        button.SetTextColor(Color.Rgb(234, 240, 245));
        button.Gravity = GravityFlags.Left | GravityFlags.CenterVertical;
        button.Background = MakeSelectableRoundedBg(
            Color.Argb(215, 36, 44, 52), Color.Argb(90, 145, 162, 178),
            Color.Argb(240, 62, 74, 58), Color.Rgb(242, 198, 92), 8);
        button.SetPadding(Dp(12), Dp(9), Dp(12), Dp(9));
        button.SetAllCaps(false);
        return button;
    }

    private Button MakeAccentButton(string text)
    {
        var button = new Button(this) { Text = text };
        button.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 14f);
        button.SetTextColor(Color.Rgb(28, 22, 10));
        button.SetTypeface(button.Typeface, TypefaceStyle.Bold);
        button.Background = MakeSelectableRoundedBg(
            Color.Rgb(234, 184, 82), Color.Rgb(255, 224, 148),
            Color.Rgb(250, 206, 108), Color.Rgb(255, 248, 220), 10);
        button.SetPadding(Dp(14), Dp(10), Dp(14), Dp(10));
        button.SetAllCaps(false);
        return button;
    }

    private Button MakeDangerButton(string text)
    {
        var button = new Button(this) { Text = text };
        button.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 14f);
        button.SetTextColor(Color.Rgb(255, 232, 230));
        button.SetTypeface(button.Typeface, TypefaceStyle.Bold);
        button.Background = MakeSelectableRoundedBg(
            Color.Argb(225, 146, 44, 42), Color.Argb(180, 228, 108, 102),
            Color.Argb(245, 180, 56, 54), Color.Rgb(255, 220, 140), 8);
        button.SetPadding(Dp(14), Dp(10), Dp(14), Dp(10));
        button.SetAllCaps(false);
        return button;
    }

    private Button MakeButton(string text)
    {
        var button = new Button(this) { Text = text };
        button.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 12f);
        button.SetTextColor(Color.White);
        button.Background = MakeRoundedBg(Color.Argb(150, 24, 30, 36), Color.Argb(110, 210, 222, 232), 8);
        button.SetPadding(Dp(10), Dp(4), Dp(10), Dp(4));
        button.SetAllCaps(false); // Android upper-cases button text by default, which mangles CJK/URLs
        return button;
    }

    private int Dp(int value) => (int)(value * (Resources?.DisplayMetrics?.Density ?? 1f));

    private void RefreshStatus()
    {
        bool hasRom = AndroidHost.HasStoredRom;
        bool running = AndroidHost.IsGameStarted;

        if (_status is not null)
        {
            string rom = _romImporting ? "正在导入 ROM…" : (hasRom ? "ROM 已就绪" : "未导入 ROM");
            string game = running ? "运行中" : "待启动";
            _status.Text = $"{rom} · {game} · 按返回键打开菜单";
            _status.Visibility = (running || AndroidUi.IsUiOpen || _drawerOpen || _padEditMode) ? ViewStates.Gone : ViewStates.Visible;
        }

        if (_startButton is not null)
        {
            _startButton.Enabled = !_romImporting;
            _startButton.Text = _romImporting
                ? "正在导入 ROM…"
                : (hasRom ? "▶  开始游戏" : "导入 ROM 文件");
        }

        if (_startOverlay is not null)
        {
            _startOverlay.Visibility = (running || AndroidUi.IsUiOpen || _drawerOpen || _padEditMode)
                ? ViewStates.Gone
                : ViewStates.Visible;
        }
    }

    // ------------------------------------------------------------------ ROM

    private string ResolveDisplayName(global::Android.Net.Uri uri)
    {
        try
        {
            using var cursor = ContentResolver?.Query(
                uri,
                [global::Android.Provider.OpenableColumns.DisplayName],
                null, null, null);
            if (cursor is not null && cursor.MoveToFirst())
            {
                string? name = cursor.GetString(0);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    return name;
                }
            }
        }
        catch
        {
        }

        string fallback = uri.LastPathSegment ?? "rom.nds";
        int slash = fallback.LastIndexOf('/');
        return slash >= 0 && slash + 1 < fallback.Length ? fallback[(slash + 1)..] : fallback;
    }

    private void PickRom()
    {
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.PutExtra(Intent.ExtraMimeTypes, new[] { "application/octet-stream", "application/x-nintendo-ds-rom", "*/*" });
        try
        {
            StartActivityForResult(intent, RomPickRequest);
        }
        catch (ActivityNotFoundException)
        {
            Toast.MakeText(this, "没有可用的文件选择器。", ToastLength.Long)?.Show();
        }
    }

    private void PickSav()
    {
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.PutExtra(Intent.ExtraMimeTypes, new[] { "application/octet-stream", "*/*" });
        try
        {
            StartActivityForResult(intent, SavPickRequest);
        }
        catch (ActivityNotFoundException)
        {
            Toast.MakeText(this, "没有可用的文件选择器。", ToastLength.Long)?.Show();
        }
    }

    private void ShowImportStateSlotPicker()
    {
        var (labels, _) = AndroidHost.GetSaveSlotLabels();
        new AlertDialog.Builder(this)
            .SetTitle("选择要导入的目标槽位")
            .SetItems(labels, (_, args) =>
            {
                _pendingStateImportSlot = args.Which + 1;
                PickState();
            })
            .SetNegativeButton("取消", (_, _) => { })
            .Show();
    }

    private void ShowShareStateSlotPicker()
    {
        var (labels, exists) = AndroidHost.GetSaveSlotLabels();
        if (!exists.Any(e => e))
        {
            Toast.MakeText(this, "当前没有可分享的即时存档槽位。", ToastLength.Short)?.Show();
            return;
        }

        new AlertDialog.Builder(this)
            .SetTitle("选择要分享的即时存档")
            .SetItems(labels, (_, args) =>
            {
                int slot = args.Which + 1;
                var (_, message) = AndroidHost.ShareSaveState(this, slot);
                Toast.MakeText(this, message, ToastLength.Short)?.Show();
            })
            .SetNegativeButton("取消", (_, _) => { })
            .Show();
    }

    private void PickState()
    {
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.PutExtra(Intent.ExtraMimeTypes, new[] { "application/octet-stream", "*/*" });
        try
        {
            StartActivityForResult(intent, StatePickRequest);
        }
        catch (ActivityNotFoundException)
        {
            Toast.MakeText(this, "没有可用的文件选择器。", ToastLength.Long)?.Show();
        }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (resultCode != Result.Ok || data?.Data is not global::Android.Net.Uri uri)
        {
            return;
        }

        if (requestCode == SavPickRequest)
        {
            HandleSavPicked(uri);
            return;
        }

        if (requestCode == StatePickRequest)
        {
            HandleStatePicked(uri, _pendingStateImportSlot);
            return;
        }

        if (requestCode != RomPickRequest)
        {
            return;
        }

        if (_romImporting)
        {
            Toast.MakeText(this, "正在导入中，请稍候…", ToastLength.Short)?.Show();
            return;
        }

        string displayName = ResolveDisplayName(uri);
        _romImporting = true;
        RefreshStatus();
        Toast.MakeText(this, $"正在导入并校验：{displayName}", ToastLength.Short)?.Show();

        // Copy & validate on a background thread so large NDS ROMs never block the UI thread (no ANR).
        var thread = new Thread(() =>
        {
            bool ok = false;
            string message;
            try
            {
                using var stream = ContentResolver?.OpenInputStream(uri);
                if (stream is null)
                {
                    message = "无法读取所选文件。";
                }
                else
                {
                    (ok, message) = AndroidHost.ImportRom(stream, displayName);
                    AndroidLog.Info($"SAF import ok={ok} name={displayName} uri={uri}");
                }
            }
            catch (Exception e)
            {
                AndroidLog.Error("SAF read failed", e);
                message = "导入失败：" + e.Message;
            }

            RunOnUiThread(() =>
            {
                _romImporting = false;
                RefreshStatus();
                Toast.MakeText(this, message, ToastLength.Long)?.Show();
            });
        })
        {
            IsBackground = true,
            Name = "mm3-rom-import",
        };
        thread.Start();
    }

    private void HandleSavPicked(global::Android.Net.Uri uri)
    {
        if (_savImporting)
        {
            Toast.MakeText(this, "正在导入存档中，请稍候…", ToastLength.Short)?.Show();
            return;
        }

        string displayName = ResolveDisplayName(uri);
        _savImporting = true;
        Toast.MakeText(this, $"正在导入存档：{displayName}", ToastLength.Short)?.Show();

        var thread = new Thread(() =>
        {
            bool ok = false;
            string message;
            try
            {
                using var stream = ContentResolver?.OpenInputStream(uri);
                if (stream is null)
                {
                    message = "无法读取所选存档文件。";
                }
                else
                {
                    (ok, message) = AndroidHost.ImportSave(stream, displayName);
                    AndroidLog.Info($"SAF sav import ok={ok} name={displayName} uri={uri}");
                }
            }
            catch (Exception e)
            {
                AndroidLog.Error("SAF sav read failed", e);
                message = "存档导入失败：" + e.Message;
            }

            RunOnUiThread(() =>
            {
                _savImporting = false;
                if (ok && AndroidHost.IsGameStarted)
                {
                    new AlertDialog.Builder(this)
                        .SetTitle("存档导入成功")
                        .SetMessage($"{message}\n\n当前游戏正在运行，建议立即重启以加载新存档。")
                        .SetPositiveButton("立即重启", (_, _) => AndroidHost.RequestRestart())
                        .SetNegativeButton("稍后", (_, _) => { })
                        .Show();
                }
                else
                {
                    Toast.MakeText(this, message, ToastLength.Long)?.Show();
                }
            });
        })
        {
            IsBackground = true,
            Name = "mm3-sav-import",
        };
        thread.Start();
    }

    private void HandleStatePicked(global::Android.Net.Uri uri, int slot)
    {
        if (_stateImporting)
        {
            Toast.MakeText(this, "正在导入即时存档中，请稍候…", ToastLength.Short)?.Show();
            return;
        }

        string displayName = ResolveDisplayName(uri);
        _stateImporting = true;
        Toast.MakeText(this, $"正在导入即时存档到槽位 {slot}：{displayName}", ToastLength.Short)?.Show();

        var thread = new Thread(() =>
        {
            string message;
            try
            {
                using var stream = ContentResolver?.OpenInputStream(uri);
                if (stream is null)
                {
                    message = "无法读取所选即时存档文件。";
                }
                else
                {
                    var (ok, msg) = AndroidHost.ImportSaveState(stream, displayName, slot);
                    message = msg;
                    AndroidLog.Info($"SAF state import ok={ok} slot={slot} name={displayName} uri={uri}");
                }
            }
            catch (Exception e)
            {
                AndroidLog.Error("SAF state read failed", e);
                message = "即时存档导入失败：" + e.Message;
            }

            RunOnUiThread(() =>
            {
                _stateImporting = false;
                Toast.MakeText(this, message, ToastLength.Long)?.Show();
            });
        })
        {
            IsBackground = true,
            Name = "mm3-state-import",
        };
        thread.Start();
    }

    private void StartGame()
    {
        if (!AndroidHost.HasStoredRom)
        {
            PickRom();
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

    private void ApplyDisplayRefreshRate(bool highRefresh, Surface? surface = null)
    {
        try
        {
            float targetHz = 60f;
            if (OperatingSystem.IsAndroidVersionAtLeast(23) && Window is not null)
            {
                var display = OperatingSystem.IsAndroidVersionAtLeast(30) ? Display : WindowManager?.DefaultDisplay;
                var modes = display?.GetSupportedModes();
                if (display is not null && modes is { Length: > 0 })
                {
                    var current = display.GetMode();
                    int curW = current?.PhysicalWidth ?? 0;
                    int curH = current?.PhysicalHeight ?? 0;
                    Display.Mode? chosen = null;

                    foreach (var mode in modes)
                    {
                        if (mode is null) continue;
                        if (curW > 0 && curH > 0 && (mode.PhysicalWidth != curW || mode.PhysicalHeight != curH))
                        {
                            continue;
                        }

                        if (highRefresh)
                        {
                            if (mode.RefreshRate <= 120.5f && (chosen is null || mode.RefreshRate > chosen.RefreshRate))
                            {
                                chosen = mode;
                            }
                        }
                        else
                        {
                            if (chosen is null || Math.Abs(mode.RefreshRate - 60f) < Math.Abs(chosen.RefreshRate - 60f))
                            {
                                chosen = mode;
                            }
                        }
                    }

                    if (chosen is not null)
                    {
                        targetHz = chosen.RefreshRate;
                        var attrs = Window.Attributes;
                        if (attrs is not null)
                        {
                            attrs.PreferredDisplayModeId = chosen.ModeId;
                            attrs.PreferredRefreshRate = chosen.RefreshRate;
                            Window.Attributes = attrs;
                        }
                    }
                }
            }

            if (surface is not null && surface.IsValid && OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                try
                {
                    float reqHz = highRefresh ? Math.Min(targetHz, 120f) : 60f;
                    // Surface.FRAME_RATE_COMPATIBILITY_DEFAULT = 0
                    surface.SetFrameRate(reqHz, 0);
                }
                catch
                {
                }
            }

            int roundedHz = (int)Math.Clamp(Math.Round(targetHz), 60, 120);
            AndroidHost.TargetDisplayRefreshHz = highRefresh ? roundedHz : 60;
            AndroidLog.Info($"display-hz: highRefresh={highRefresh} target={targetHz:F2}Hz effective={AndroidHost.TargetDisplayRefreshHz}Hz");
        }
        catch (Exception e)
        {
            AndroidLog.Error("ApplyDisplayRefreshRate failed", e);
        }
    }

    public void SurfaceCreated(ISurfaceHolder holder)
    {
        var frame = holder.SurfaceFrame;
        ApplyDisplayRefreshRate(AndroidHost.Settings.Fps120Experimental, holder.Surface);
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
        ApplyDisplayRefreshRate(AndroidHost.Settings.Fps120Experimental, _gameSurface?.Holder?.Surface);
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
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && _backCallback is not null)
        {
            try { OnBackInvokedDispatcher.UnregisterOnBackInvokedCallback(_backCallback); } catch { }
            _backCallback = null;
        }
        if (_diagReceiver is not null)
        {
            try { UnregisterReceiver(_diagReceiver); } catch { /* already gone */ }
            _diagReceiver = null;
        }

        AndroidGamepad.SettingsChordDown -= OnSettingsChordDown;
        AndroidGamepad.SettingsChordUp -= OnSettingsChordUp;
        AndroidGamepad.GamepadActivated -= OnGamepadActivated;
        if (_uiHandler is not null)
        {
            if (_chordLongPressRunnable is not null) _uiHandler.RemoveCallbacks(_chordLongPressRunnable);
            if (_hideBannerRunnable is not null) _uiHandler.RemoveCallbacks(_hideBannerRunnable);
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
                AndroidHost.Settings.RenderScale = Math.Clamp(scale, 1, 4);
                AndroidHost.SaveAndApplySettings();
                AndroidLog.Info($"diag: render scale -> {scale}x");
            }

            // `--ei scale3d 4` sets the *3D* internal scale (256*N x 192*N) independently of the 2D composite.
            int scale3d = intent?.GetIntExtra("scale3d", 0) ?? 0;
            if (scale3d > 0)
            {
                AndroidHost.Settings.RenderScale3D = Math.Clamp(scale3d, 1, 4);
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

            // `--ei speedidx 1`: set GameSpeed index (0=0.5x, 1=1.0x, 2=1.5x, 3=2.0x, ...).
            if (intent?.HasExtra("speedidx") == true)
            {
                int idx = Math.Clamp(intent.GetIntExtra("speedidx", 1), 0, AndroidSettings.GameSpeedMultipliers.Length - 1);
                AndroidHost.Settings.GameSpeed = idx;
                NTRModern.Video.SetSpeedMultiplier(AndroidHost.Settings.GameSpeedMultiplier);
                AndroidHost.SaveAndApplySettings();
                AndroidLog.Info($"diag: game speed -> {AndroidHost.Settings.GameSpeedLabel}");
            }

            // `--ei pipborder 32`: adjust PiP black-bg border width (-32..32; 32 skips full-screen PostFilter).
            if (intent?.HasExtra("pipborder") == true)
            {
                int pipBorder = Math.Clamp(
                    intent.GetIntExtra("pipborder", NDSRenderer.ViewOptions.MaxPipBorderWidth),
                    NDSRenderer.ViewOptions.MinPipBorderWidth,
                    NDSRenderer.ViewOptions.MaxPipBorderWidth);
                AndroidHost.Settings.PipBorderWidth = pipBorder;
                AndroidHost.SaveAndApplySettings();
                AndroidLog.Info($"diag: pipborder -> {pipBorder}");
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

            if (intent?.HasExtra("hwcomp") == true)
            {
                NDSRenderer.FrameRenderer.HwCompositeEnabled = intent.GetBooleanExtra("hwcomp", true);
                AndroidLog.Info($"diag: hwcomp -> {NDSRenderer.FrameRenderer.HwCompositeEnabled}");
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

            // ---- WAN (dswan) live config: adb broadcast can point the app at a test server / UDP port / nickname / relay ----
            //   am broadcast -a io.github.mm3recomp.diag --es wanserver http://127.0.0.1:8787
            //   am broadcast -a io.github.mm3recomp.diag --ei wanudp 8788
            //   am broadcast -a io.github.mm3recomp.diag --es wannick 猎人 --ez wanrelay true
            string? wanServerExtra = intent?.GetStringExtra("wanserver");
            if (wanServerExtra is not null)
            {
                AndroidHost.ApplyWanConfig(wanServer: wanServerExtra);
                AndroidLog.Info($"diag: wanserver='{wanServerExtra}' -> {AndroidHost.WanServerUrl}");
            }
            if (intent?.HasExtra("wanudp") == true)
            {
                int wanUdpExtra = intent.GetIntExtra("wanudp", 0);
                AndroidHost.ApplyWanConfig(wanUdpPort: wanUdpExtra);
                AndroidLog.Info($"diag: wanudp={wanUdpExtra} -> {AndroidHost.WanUdpPort}");
            }
            string? wanNickExtra = intent?.GetStringExtra("wannick");
            if (wanNickExtra is not null)
            {
                AndroidHost.ApplyWanConfig(wanNickname: wanNickExtra);
                AndroidLog.Info($"diag: wannick='{wanNickExtra}' -> {AndroidHost.WanNickname}");
            }
            if (intent?.HasExtra("wanrelay") == true)
            {
                bool wanRelayExtra = intent.GetBooleanExtra("wanrelay", false);
                AndroidHost.ApplyWanConfig(forceRelay: wanRelayExtra);
                AndroidLog.Info($"diag: wanrelay={wanRelayExtra} -> {AndroidHost.Settings.WanForceRelay}");
            }

            // Live session control (dswan): `--ez wanhost true` hosts with the configured server/UDP port; `--ez wanguest true
            // --es wanroom ABC123` (or `--es wanjoin ABC123`) joins; `--ez wanstop true`, `--ez wanreport true`.
            // Legacy `--ei wanport` / `--es waniP` are still honoured as overrides when present.
            if (intent?.GetBooleanExtra("wanhost", false) == true || intent?.GetBooleanExtra("wanguest", false) == true)
            {
                bool isHost = intent.GetBooleanExtra("wanhost", false);
                int port = intent.GetIntExtra("wanport", 0);
                string room = intent.GetStringExtra("wanroom") ?? "MM3";
                string hostIp = intent.GetStringExtra("waniP") ?? "";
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

    private sealed class BackCallback(Action onBack) : Java.Lang.Object, global::Android.Window.IOnBackInvokedCallback
    {
        public void OnBackInvoked() => onBack();
    }

    private void HandleBack()
    {
        // 0) If currently dragging virtual pad buttons, Back exits edit mode and saves positions.
        if (_padEditMode)
        {
            ExitPadEditMode();
            return;
        }

        // 1) If the left drawer is already open, Back closes it.
        if (_drawerOpen)
        {
            CloseDrawer();
            return;
        }

        // 2) If a native RmlUi document is open, Back closes it first.
        if (AndroidUi.IsUiOpen)
        {
            bool closed = AndroidUi.Back();
            if (!closed)
            {
                AndroidLog.Info("UI: back ignored, UI still open");
            }

            return;
        }

        // 3) Otherwise, open the left slide-in settings / exit drawer.
        OpenDrawer();
    }

    private void OnGamepadActivated()
    {
        long now = System.Environment.TickCount64;
        if (now - _lastGamepadBannerMs < 15000)
        {
            return;
        }
        _lastGamepadBannerMs = now;

        RunOnUiThread(() =>
        {
            if (_pad is not null && !_padEditMode)
            {
                _pad.SetShowMenuButton(false);
                _pad.Visibility = ViewStates.Gone;
            }

            if (_gamepadBanner is null || _uiHandler is null || _hideBannerRunnable is null)
            {
                return;
            }

            string chord = AndroidGamepad.TriggerChordLabel;
            _gamepadBanner.Text = $"已检测到手柄 · 虚拟按键已隐藏\n短按 {chord} 打开侧栏 · 长按 {chord} 打开 F1 菜单";
            _gamepadBanner.Alpha = 0f;
            _gamepadBanner.Visibility = ViewStates.Visible;
            _gamepadBanner.Animate()?.Alpha(1f).SetDuration(180).Start();
            _uiHandler.RemoveCallbacks(_hideBannerRunnable);
            _uiHandler.PostDelayed(_hideBannerRunnable, 4500);
        });
    }

    private void OnSettingsChordDown()
    {
        RunOnUiThread(() =>
        {
            if (_padEditMode || _chordActive)
            {
                return;
            }
            _chordActive = true;
            _chordLongPressed = false;
            if (_uiHandler is not null && _chordLongPressRunnable is not null)
            {
                _uiHandler.RemoveCallbacks(_chordLongPressRunnable);
                _uiHandler.PostDelayed(_chordLongPressRunnable, ViewConfiguration.LongPressTimeout);
            }
        });
    }

    private void OnSettingsChordUp()
    {
        RunOnUiThread(() =>
        {
            if (_uiHandler is not null && _chordLongPressRunnable is not null)
            {
                _uiHandler.RemoveCallbacks(_chordLongPressRunnable);
            }
            bool wasTap = _chordActive && !_chordLongPressed;
            _chordActive = false;
            _chordLongPressed = false;
            if (!wasTap || _padEditMode)
            {
                return;
            }
            if (_drawerOpen)
            {
                CloseDrawer();
            }
            else if (AndroidUi.IsUiOpen)
            {
                AndroidUi.Back();
            }
            else
            {
                OpenDrawer();
            }
        });
    }

    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e is not null)
        {
            if (e.KeyCode == Keycode.Back)
            {
                if (e.Action == KeyEventActions.Down)
                {
                    HandleBack();
                }

                return true;
            }

            if (e.Action is KeyEventActions.Down or KeyEventActions.Up)
            {
                bool down = e.Action == KeyEventActions.Down;
                bool uiOpen = AndroidUi.IsUiOpen;
                bool forwardToUi = uiOpen && !_drawerOpen;
                bool handled = AndroidGamepad.OnKeyEvent(e, down, forwardToUi: forwardToUi);
                if (handled)
                {
                    if (_drawerOpen && down && e.RepeatCount == 0)
                    {
                        var confirmKey = AndroidGamepad.SwapAbXy ? Keycode.ButtonA : Keycode.ButtonB;
                        var cancelKey = AndroidGamepad.SwapAbXy ? Keycode.ButtonB : Keycode.ButtonA;
                        if (e.KeyCode == Keycode.DpadUp)
                        {
                            MoveDrawerFocus(-1);
                        }
                        else if (e.KeyCode == Keycode.DpadDown)
                        {
                            MoveDrawerFocus(1);
                        }
                        else if (e.KeyCode == confirmKey)
                        {
                            if (_drawerButtons.Count > 0 && _drawerFocusIndex >= 0 && _drawerFocusIndex < _drawerButtons.Count)
                            {
                                _drawerButtons[_drawerFocusIndex].PerformClick();
                            }
                        }
                        else if (e.KeyCode == cancelKey)
                        {
                            CloseDrawer();
                        }
                    }
                    // Always consume gamepad keys so Android does not convert ButtonB into Back (OpenDrawer).
                    return true;
                }
            }
        }

        return base.DispatchKeyEvent(e);
    }

    public override bool DispatchGenericMotionEvent(MotionEvent? e)
    {
        if (e is not null)
        {
            bool uiOpen = AndroidUi.IsUiOpen;
            AndroidGamepad.OnMotionEvent(e, forwardToUi: uiOpen && !_drawerOpen);
            if (_drawerOpen)
            {
                float ly = e.GetAxisValue(Axis.Y);
                float hatY = e.GetAxisValue(Axis.HatY);
                int dir = (ly < -0.55f || hatY < -0.5f) ? -1 : ((ly > 0.55f || hatY > 0.5f) ? 1 : 0);
                if (dir != 0)
                {
                    long now = System.Environment.TickCount64;
                    if (now - _lastDrawerNavMs > 180)
                    {
                        _lastDrawerNavMs = now;
                        MoveDrawerFocus(dir);
                    }
                }
                else
                {
                    _lastDrawerNavMs = 0;
                }
                return true;
            }
            if (uiOpen)
            {
                return true;
            }
        }

        return base.DispatchGenericMotionEvent(e);
    }

    private void RestorePadFromTouch()
    {
        AndroidGamepad.LastInputWasPhysical = false;
        if (_pad is not null && !AndroidUi.IsUiOpen && !_drawerOpen && AndroidHost.RendererReady)
        {
            _pad.SetShowMenuButton(true);
            if (_pad.Visibility != ViewStates.Visible)
            {
                _pad.Visibility = ViewStates.Visible;
            }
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

    private void ShowCustomLayoutEditor()
    {
        if (_root is null || _customLayoutEditor is not null) return;
        var editor = new CustomLayoutEditorView(
            this,
            AndroidHost.GetCustomScreenLayout(),
            AndroidHost.UpdateCustomLayoutPreview,
            layout =>
            {
                AndroidHost.SaveCustomLayout(layout);
                HideCustomLayoutEditor();
                Toast.MakeText(this, "已保存自定义上下屏布局", ToastLength.Short)?.Show();
            },
            () =>
            {
                AndroidHost.CancelCustomLayoutEdit();
                HideCustomLayoutEditor();
            },
            AndroidHost.DefaultCustomScreenLayout);
        _customLayoutEditor = editor;
        _root.AddView(editor, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
    }

    private void HideCustomLayoutEditor()
    {
        if (_customLayoutEditor is null) return;
        _root?.RemoveView(_customLayoutEditor);
        _customLayoutEditor = null;
    }
}
