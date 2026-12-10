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
    private LinearLayout? _startOverlay;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);

        AndroidHost.Initialize(this);

        var root = new FrameLayout(this);
        _gameSurface = new GameSurfaceView(this);
        _gameSurface.Holder?.AddCallback(this);
        root.AddView(_gameSurface, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _pad = new VirtualPadView(this);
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

        // Keep the controls out of the system bars / cutout, but leave the game surface full-bleed.
        root.SetOnApplyWindowInsetsListener(new ControlInsetsListener(this, root, _bar, _status));
        root.RequestApplyInsets();

        RefreshStatus();
        PrepareEmbeddedContent();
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

    private LinearLayout BuildToolbar()
    {
        var bar = new LinearLayout(this) { Orientation = Orientation.Vertical };

        var row1 = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var import = MakeButton("导入 ROM");
        import.Click += (_, _) => PickRom();
        row1.AddView(import);

        var start = MakeButton("开始");
        start.Click += (_, _) => StartGame();
        row1.AddView(start);

        var layout = MakeButton("布局");
        layout.Click += (_, _) =>
        {
            AndroidHost.CycleLayout();
            RefreshStatus();
        };
        row1.AddView(layout);
        bar.AddView(row1);

        var row2 = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var exportSave = MakeButton("导出存档");
        exportSave.Click += (_, _) => ExportSave();
        row2.AddView(exportSave);

        var exportLog = MakeButton("导出日志");
        exportLog.Click += (_, _) => ExportLogs();
        row2.AddView(exportLog);

        var screenshot = MakeButton("截图");
        screenshot.Click += (_, _) =>
        {
            AndroidHost.RequestScreenshot();
            Toast.MakeText(this, "已排队截图 → Download/mm3save/mm3_frame.png", ToastLength.Short)?.Show();
        };
        row2.AddView(screenshot);

        var quality = MakeButton("画质");
        quality.Click += (_, _) =>
        {
            AndroidHost.CycleRenderScale();
            RefreshStatus();
        };
        row2.AddView(quality);

        bar.AddView(row2);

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
        AndroidHost.OnResume();
    }

    protected override void OnPause()
    {
        AndroidHost.OnPause();
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        AndroidHost.VirtualPad = null;
        AndroidHost.Shutdown();
        base.OnDestroy();
    }

    // --------------------------------------------------------------- input

    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e is not null)
        {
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

    /// <summary>
    /// The game picture. Touches here are NDS stylus input; the virtual pad is a separate view stacked on top,
    /// so it consumes its own touches first (plan §8.4).
    /// </summary>
    private sealed class GameSurfaceView : SurfaceView
    {
        private bool _tracking;

        public GameSurfaceView(Context context) : base(context)
        {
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
                    _tracking = true;
                    AndroidHost.HandleGameTouch(e.GetX(), e.GetY(), down: true);
                    return true;
                case MotionEventActions.Move when _tracking:
                    AndroidHost.HandleGameTouch(e.GetX(), e.GetY(), down: true);
                    return true;
                case MotionEventActions.Up:
                case MotionEventActions.PointerUp:
                case MotionEventActions.Cancel:
                    _tracking = false;
                    AndroidHost.HandleGameTouch(e.GetX(), e.GetY(), down: false);
                    return true;
            }

            return base.OnTouchEvent(e);
        }
    }
}
