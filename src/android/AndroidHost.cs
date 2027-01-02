using Android.Content;
using Android.App;
using Android.OS;
using Android.Provider;
using Android.Views;
using Android.Widget;
using LibRecomp;
using MetalMax3.Experimental;
using MetalMax3.Experimental.BattleDebug;
using MetalMax3.Experimental.EncounterLure;
using MetalMax3.NativeGame;
using NDSRenderer;
using NTRModern;
using System.Runtime.InteropServices;

namespace MetalMax3.Android;

/// <summary>
/// Android game host (plan 搂7.4, 搂9). Owns the renderer, the frame submission hook, the present loop and the
/// Android lifecycle state machine.
/// <para>
/// The desktop host in <c>src/host/Program.cs</c> keeps its SDL pipeline; this class only reuses the
/// platform-neutral pieces: the recompiled-code patches (<c>Program.Patches.cs</c>), the runtime assemblies and
/// <see cref="NDSRenderer.FrameRenderer"/>.
/// </para>
/// </summary>
internal static unsafe class AndroidHost
{
    private const int PR_SET_NAME = 15;
    private const int PR_SET_TIMERSLACK = 29;
    private const string GameId = "mm3";
    private const string RomSha1 = "BAC7455BFDB8F350E3F36E6CC7DAAB0E035847E0";
    private const string InternalName = "METALMAX3";

    public static volatile int TargetDisplayRefreshHz = 60;
    public static event Action<bool>? HighRefreshModeChanged;

    [DllImport("libc", EntryPoint = "prctl")]
    private static extern int prctl(int option, byte* arg2, nuint arg3, nuint arg4, nuint arg5);

    [DllImport("libc", EntryPoint = "prctl")]
    private static extern int prctl(int option, nint arg2, nint arg3, nint arg4, nint arg5);

    /// <summary>璁剧疆褰撳墠 Linux 绾跨▼鐨勫師鐢熷悕绉帮紙鏈€闀?15 瀛楄妭锛夛紱浠呯敤浜庤瘖鏂紝澶辫触涓嶅奖鍝嶈繍琛屻€?/summary>
    private static void SetNativeThreadName(string name)
    {
        try
        {
            if (string.IsNullOrEmpty(name))
            {
                return;
            }

            byte* buffer = stackalloc byte[16];
            int length = Math.Min(name.Length, 15);
            for (int i = 0; i < length; i++)
            {
                buffer[i] = (byte)name[i];
            }

            buffer[length] = 0;
            prctl(PR_SET_NAME, buffer, 0, 0, 0);
        }
        catch
        {
        }
    }

    /// <summary>
    /// 鍑哄巶榛樿鐨勬覆鏌撳紑鍏筹細娣峰悎 2D(bit3=8锛孊G 平面由?CPU 线程预合成? + 对应的?CPU 合成线程。?
    /// 实测画面与?GPU 原路径差异?0.1~0.2%(鍣０)锛孊G 重的场景 gpuWait 绾﹀噺鍗娿€?
    /// 闇€瑕佸鐓у熀绾挎椂鐢ㄥ箍鎾叧鎺夛細`--ei debugflags 0 --ez cpu2d false`銆?
    /// </summary>
    static AndroidHost()
    {
        NDSRenderer.FrameRenderer.DebugFlags = 8u;
        NDSRenderer.FrameRenderer.UseCpuComposition = true;
        // 纭欢 3D 榛樿寮€鍚紙闃舵 2 已在小米平板 5 通过 97.34% IoU 涓?60 绉掔ǔ瀹氭€ч獙鏀讹級锛涘彲通过 `--ez hw3d false` 鍥為€€ Compute 3D銆?
        NDSRenderer.FrameRenderer.Hw3DEnabled = true;
        NDSRenderer.FrameRenderer.HwCompositeEnabled = true;
        // 解锁几何引擎 FIFO 鍛ㄦ湡闃诲涓?GXSTAT 忙等，避免每帧在 0x0201E51C 澶勭┖杞嚜鏃嬨€?
        NTRModern.GeometryDebug.UnlockGeometryCycles = true;
        // 每个模拟线程(Game/ARM9/ARM7/瀹綋鍐呯嚎绋?鍚姩鏃惰嚜鍔ㄦ妸鍏ㄩ儴妯℃嫙绾跨▼閽夊埌澶ф牳 4~7锛?
        // 不再依赖 DiagReceiver 广播触发。?
        NTRModern.HostTuning.OnEmulationThreadStarted = () =>
        {
            string? threadName = Thread.CurrentThread.Name;
            if (threadName == "Game")
            {
                SetNativeThreadName("mm3-game");
            }
            else if (!string.IsNullOrEmpty(threadName))
            {
                SetNativeThreadName(threadName);
            }

            ApplyCpuAffinity();
        };
    }

    private static readonly FrameMargins Margins = new();

    private static FrameRenderer? _renderer;
    private static AndroidAudioOut? _audio;
    private static nint _nativeWindow;
    private static int _width;
    private static int _height;

    private static volatile bool _paused = true;
    private static volatile bool _running;
    private static volatile bool _surfaceReady;
    private static volatile bool _gameStarted;
    private static volatile bool _rendererBusy;
    private static volatile bool _initializing;
    private static bool s_hotMethodsWarmed;

    private static OverlayLayoutStore s_overlayLayouts = new();
    private static int s_overlayActivePreset = -1;
    private static long s_overlayNextDetectTicks;
    private static long s_overlayNextDiagTicks;
    private static OverlayLayout? s_editingCustomLayout;
    public static Action? EditCustomLayoutRequested;
    private const int OverlayDetectIntervalMs = 40;
    private static readonly long OverlayDetectIntervalTicks =
        System.Diagnostics.Stopwatch.Frequency * OverlayDetectIntervalMs / 1000;
    private static volatile bool _initCancelled;
    private static long _gameStartedAtMs;
    private static volatile bool _boostDelayedDone;

    /// <summary>True once the Vulkan renderer and the native UI are up; the progress view hides then.</summary>
    public static bool RendererReady => _surfaceReady && _renderer is not null;

    /// <summary>鍚姩閬僵涓婂睍绀虹殑瀹炴椂鍒濆鍖?鐑紪璇戣繘搴︽彁绀恒€?/summary>
    public static volatile string StartupStatusText = "正在初始化渲染器…\n\n首次启动需要编译着色器与预热引擎\n之后启动会复用缓存，快很多";
    public static volatile int StartupProgressPercent = 5;
    public static readonly long StartupInitTimestampMs = System.Environment.TickCount64;
    /// <summary>When true, Vulkan shader compilation waits until the previous-crash dialog is dismissed.</summary>
    public static volatile bool DeferRendererInit;
    private static volatile bool _rendererInitPending;

    private static Thread? _presentThread;
    private static Context? _context;

    public static AndroidSettings Settings { get; } = new();

    // ---- WAN 联机 (dswan → libdswan.so, 与 PC 端 WanMultiplayer 同一套实现) -------------------------------------
    /// <summary>当前信令服务器 URL (空值回退 WanMultiplayer.DefaultServerUrl)。</summary>
    public static string WanServerUrl =>
        string.IsNullOrWhiteSpace(Settings.WanServerUrl) ? WanMultiplayer.DefaultServerUrl : Settings.WanServerUrl.Trim();

    /// <summary>当前 UDP 端口 (1..65535)。</summary>
    public static int WanUdpPort => Math.Clamp(Settings.WanUdpPort, 1, 65535);

    /// <summary>聊天昵称 (空值回退 WanMultiplayer.DefaultNickname)。</summary>
    public static string WanNickname =>
        string.IsNullOrWhiteSpace(Settings.WanNickname) ? WanMultiplayer.DefaultNickname : Settings.WanNickname.Trim();

    /// <summary>
    /// adb 诊断广播用的 WAN 实时配置 (wanserver / wanudp / wannick / wanrelay)。只改内存设置并落盘 android.ini,
    /// 不调用 ApplyDisplayOptions (广播线程上不碰渲染/音频)。返回是否至少应用了一项。
    /// </summary>
    public static bool ApplyWanConfig(string? wanServer = null, int? wanUdpPort = null, string? wanNickname = null,
        bool? forceRelay = null)
    {
        bool changed = false;
        if (wanServer is not null)
        {
            string url = wanServer.Trim();
            Settings.WanServerUrl = url.Length == 0 ? WanMultiplayer.DefaultServerUrl : url;
            changed = true;
        }

        if (wanUdpPort is not null)
        {
            Settings.WanUdpPort = Math.Clamp(wanUdpPort.Value, 1, 65535);
            changed = true;
        }

        if (wanNickname is not null)
        {
            string nick = wanNickname.Trim();
            Settings.WanNickname = nick.Length == 0 ? WanMultiplayer.DefaultNickname : nick;
            changed = true;
        }

        if (forceRelay is not null)
        {
            Settings.WanForceRelay = forceRelay.Value;
            changed = true;
        }

        if (changed)
        {
            try
            {
                Settings.Save(AndroidPaths.SettingsPath);
                // 让原生联机面板的"服务器地址 / 昵称"显示跟上宿主侧改动。
                AndroidUi.MarkWanSettingsDirty();
            }
            catch (Exception e)
            {
                AndroidLog.Error("wan: save config failed", e);
            }
        }

        return changed;
    }

    /// <summary>Best-effort WAN teardown for exit paths; never throws (dswan destroy is quick and idempotent).</summary>
    private static void StopWanQuietly(string reason)
    {
        try
        {
            if (WanMultiplayer.IsActive || WanMultiplayer.RoomCode.Length > 0)
            {
                AndroidLog.Info($"wan: shutdown ({reason})");
            }

            WanMultiplayer.Shutdown();
        }
        catch (Exception e)
        {
            AndroidLog.Error($"wan: shutdown ({reason}) failed", e);
        }
    }

    /// <summary>
    /// Idle WAN pump on the presenter (UI) thread while emulation is parked (paused / surface torn down):
    /// keeps the dswan heartbeat alive and drains chat/events. Mirrors the PC loop's
    /// `if (!_emulationStarted || _paused) WanMultiplayer.Poll();` branch.
    /// </summary>
    private static void WanPollIdle()
    {
        try
        {
            WanMultiplayer.Poll();
            AndroidUi.DrainWanEvents();
            AndroidUi.DrainWanMessages();
        }
        catch (Exception e)
        {
            AndroidLog.Error("wan: idle poll failed", e);
        }
    }

    public static VirtualPadView? VirtualPad { get; set; }

    public static bool IsGameStarted => _gameStarted;
    internal static long GameFrame => Interlocked.Read(ref _frameCount);

    public static bool IsPaused => _paused;

    /// <summary>
    /// DIP ratio for the native UI. Android's raw display density is physical (2.25 on the tablet, up to 4.0 on a
    /// dense phone) and would leave the UI only ~790x360 DIP on a 3168-wide phone - the desktop layouts are built
    /// for roughly 1280x720 DIP and get squeezed. Cap the ratio so the logical viewport never drops below that.
    /// </summary>
    private static float UiDensity()
    {
        float density = _context?.Resources?.DisplayMetrics?.Density ?? 1.0f;
        if (_width <= 0 || _height <= 0)
        {
            return density;
        }

        float cap = Math.Min(_width / 1280.0f, _height / 720.0f);
        return Math.Max(1.0f, Math.Min(density, cap));
    }

    // --- callbacks the native RmlUi layer uses (see AndroidUi.OnAction) -------------------------------------------

    public static void RequestStartFromUi() => RequestPauseToggle(); // UI start/resume behaves like the toolbar button

    /// <summary>Starts the game on behalf of the native UI's "launch" action.</summary>
    public static void StartGameFromUi()
    {
        if (_gameStarted)
        {
            SetPausedFromUi(false);
            return;
        }

        EnsureAudio();
        StartGame(message => AndroidLog.Error("GAME ERROR (from UI): " + message));
    }

    public static void SetPausedFromUi(bool paused)
    {
        _paused = paused;
        if (paused)
        {
            _audio?.Pause();
        }
        else
        {
            _audio?.Resume();
        }
    }

    public static void RequestPauseToggle() => SetPausedFromUi(!_paused);

    internal static int SurfaceWidth => _width;
    internal static int SurfaceHeight => _height;
    internal static NDSRenderer.FrameRenderer? Renderer => _renderer;

    public static void RequestQuit()
    {
        // Android cannot re-launch the process; quitting means ending it (the save is flushed first).
        PerfRecorder.Stop();
        StopWanQuietly("quit");
        SaveNow();
        System.Environment.Exit(0);
    }

    public static void RequestRestart()
    {
        PerfRecorder.Stop();
        StopWanQuietly("restart");
        Settings.Save(AndroidPaths.SettingsPath);
        SaveNow();
        var ctx = _context;
        if (ctx is not null)
        {
            var intent = ctx.PackageManager?.GetLaunchIntentForPackage(ctx.PackageName ?? "");
            if (intent is not null)
            {
                intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTask);
                ctx.StartActivity(intent);
            }
        }
        System.Environment.Exit(0);
    }

    /// <summary>Persists + re-applies host settings after the native UI changed them.</summary>
    public static void SaveAndApplySettings() => SaveAndApply();

    private static bool s_initialized;
    private static CrashReportBundle? s_pendingPreviousCrash;

    /// <summary>Returns and clears the previous crash report detected during cold process startup.</summary>
    public static CrashReportBundle? ConsumePendingPreviousCrash()
    {
        CrashReportBundle? bundle = s_pendingPreviousCrash;
        s_pendingPreviousCrash = null;
        return bundle;
    }

    /// <summary>
    /// Called from <c>MainActivity.OnCreate</c>. Must be idempotent: Android recreates the Activity without killing the
    /// process (task switch, display-size change, theme change), and a second <c>Game.Register</c> throws
    /// "A game with the id mm3 is already registered" on the UI thread, which leaves the app running but with a dead
    /// UI (observed when the display size changed, and the likely cause of "after quitting and relaunching the menu
    /// bar buttons do nothing").
    /// </summary>
    public static void Initialize(Context context)
    {
        _context = context;
        AndroidPaths.Initialize(context);
        if (!s_initialized)
        {
            // Check previous session sentinel BEFORE AndroidLog.Initialize rotates flight_recorder.log.
            s_pendingPreviousCrash = AndroidCrashHandler.CheckPreviousCrash(context);
        }
        AndroidLog.Initialize(context);
        if (!s_initialized)
        {
            AndroidCrashHandler.InstallProcessHooks();
            AndroidCrashHandler.BeginNewSession(context);
        }
        string? perfDir = Path.GetDirectoryName(AndroidLog.FlightRecorderPath);
        if (!string.IsNullOrEmpty(perfDir))
        {
            PerfRecorder.OutputDirectory = perfDir;
        }
        if (s_initialized)
        {
            AndroidLog.Info("Android host init: already initialised, reusing the process-wide state");
            return;
        }

        s_initialized = true;

        // 涓?PC 绔?Program.cs 搂InjectSettingsEnvDefaults 瀵归綈锛氬繀椤诲湪棣栨瑙﹀彂 SystemClock/Video 闈欐€佹瀯閫犱箣鍓?
        // 娉ㄥ叆 2.0x 姣忓抚妯℃嫙鍛ㄦ湡棰勭畻 + 瑙ｉ櫎鍑犱綍寮曟搸鍛ㄦ湡闄愬埗锛岄伩鍏?67MHz 瀹綋 ARM9 鍦ㄥ煄闀?澶т笘鐣?鎴樻枟涓?
        // 璺岃嚦 7~20 swapFps 鍛堢幇鎱㈠姩浣滐紙瀹炴満 flight_recorder 宸茶瘉瀹炲涓?pacerWaitMs=10~16ms 鏋佸害绌洪棽锛夈€?
        // R9: BudgetScale=2.0 doubles the DS cycles per VBlank (FrameCycles=2,240,760) so the
        // host's fixed per-frame overhead (Video.StartLine/OnFrameFinished/Submit/cpu2d) is
        // amortised over 2x guest work. FramePacer now divides by the ORIGINAL 67,027,964
        // cycles/s (not ScaledCyclesPerSecond), targeting 33.43ms/VBlank = 67.03M cycles/s =
        // 100% hardware clock (old combination allowed 134.06M = 200%: EB 129.7% pacerWait=0).
        if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("MM3_CPU_BUDGET_SCALE")))
        {
            // 2+ Prime cores (e.g. OnePlus 13 SD8 Elite): 2.5x eliminates room-entry slow motion.
            // 1 Prime core (e.g. Xiaomi Pad 5 SD860): stay at 2.0x to avoid VBlank overflow & audio underruns.
            int primeCount = CpuAffinity.EnsureTopology();
            System.Environment.SetEnvironmentVariable("MM3_CPU_BUDGET_SCALE", primeCount >= 2 ? "2.5" : "2.0");
        }

        if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("MM3_UNLOCK_GE_CYCLES")))
        {
            System.Environment.SetEnvironmentVariable("MM3_UNLOCK_GE_CYCLES", "1");
        }

        NTRModern.GeometryDebug.UnlockGeometryCycles = true;
        AndroidLog.Info($"Android host init: data={AndroidPaths.DataDir} user={AndroidPaths.UserDir} flight={AndroidLog.FlightRecorderPath} budget={Video.CpuBudgetScale:0.##}x unlockGe={NTRModern.GeometryDebug.UnlockGeometryCycles}");

        Settings.Load(AndroidPaths.SettingsPath);
        AndroidGamepad.SwapAbXy = Settings.GamepadSwapAbXy;
        LoadOverlayLayouts();
        // 金手指：文件驱动自定义金手指（AR 码）统一位于 user/cheats/custom.txt（不存在则生成模板）。
        // 必须在 UI 初始化前完成，这样「设置 → 金手指」页一打开就能看到状态与分组列表（与桌面 Program 启动顺序一致）。
        CustomCheats.Initialize(AndroidPaths.UserDir);
        AndroidLog.Info($"cheats: initialized custom file={CustomCheats.FilePath} status={CustomCheats.Status}");
        // 肉鸽远征：独立存档位于 user/saves/roguelike，不占用原版存档槽。
        MetalMax3.Roguelike.RoguelikeRuntime.Initialize(AndroidPaths.UserDir);
        // 后台自动即时存档管理器：统一存储在 user/saves/slots/auto/，与 PC 端同格式。
        s_autoSaveManager = new AutoSaveManager(
            AndroidPaths.UserDir,
            Settings.AutoSaveEnabled,
            Settings.AutoSaveIntervalMinutes,
            WritePngRgba);
        s_lastAutoSaveTickMs = System.Environment.TickCount64;
        // 侧边抽屉里选择的游戏速度（0.5x~4x）：帧节拍倍率，跨启动持久化。
        Video.SetSpeedMultiplier(Settings.GameSpeedMultiplier);
        if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("MM3_HD_BATTLE_BG")))
        {
            System.Environment.SetEnvironmentVariable("MM3_HD_BATTLE_BG", Settings.HdBattleBg ? "1" : "0");
        }

        // Thread handoffs are a futex round trip on Android; the desktop default of one scanline of lead costs tens
        // of thousands of handoffs per emulated second. Four scanlines cuts that several-fold while keeping the two
        // CPUs within ~1/65 of a frame of each other.
        Video.SyncLeadLines = 48;
        // R12 tested same-core ARM9+ARM7 (CPU6) with HandoffSpin=0: it was ~10% slower
        // (cycles 55.1M->48.8M, submit 1.9->8.3ms) due to same-core scheduler/semaphore contention
        // and downclock (c6 2419->1056MHz). Reverted to R11c: cross-core ARM7=CPU4, spin=1500.
        NTRModern.HostTuning.HandoffSpin = 12000;
        AndroidLog.Info($"sync lead: {Video.SyncLeadLines} line(s), handoff spin: {NTRModern.HostTuning.HandoffSpin}");

        FrameRenderer.LogSink = AndroidLog.Info;
        // Reuse the driver's compiled pipelines across runs: shader compilation dominates the Android startup wait.
        // Persist into DataDir (filesDir) rather than CacheDir so MIUI does not evict it.
        FrameRenderer.DefaultPipelineCachePath = Path.Combine(AndroidPaths.DataDir, "vk-pipelines.cache");

        Game.RegisterConfigPath(AndroidPaths.DataDir);
        Game.RegisterUserPath(AndroidPaths.UserDir);
        Game.Register(new GameEntry(GameId, InternalName, RomSha1, SaveType.EEPROM64K));

        Program.RegisterRecompiledSections();
        Program.InstallCleanPatches();
        WanNativeBattleDriver.SetDataFolder(AndroidPaths.UserDir);
        WanNativeBattleDriver.InstallHooks();

        // Shared battle HD backdrop pack & experimental features (same code as desktop host).
        BattleBackdropPack.RootOverride = Path.Combine(AndroidPaths.DataDir, "texturepack");
        BattleBackdropPack.Init();
        // 1.9.2 主分支合并：图鉴/赏金首诱敌、快捷攻击记忆、变身控制与大世界远景高清（与桌面共用实现）。
        bool supportedRom = RomSha1 is RomVersions.ChineseMerged or RomVersions.ChineseBase;
        NativeEncounterLauncher.Reset();
        if (supportedRom)
        {
            NativeEncounterLauncher.Install();
            GuideEncounter.Install();
            if (System.Environment.GetEnvironmentVariable("MM3_ENC_PROBE") == "1")
            {
                EncounterProbe.Install(true);
            }
        }
        s_battleAttackMemorySupported = supportedRom;
        s_battleTransformControlSupported = supportedRom;
        MetalMax3.Experimental.BattleActorHighlight.Supported = supportedRom;
        MetalMax3.Experimental.BattleIntroWait.Install(RomSha1);
        MetalMax3.Experimental.BattleTempo.Install(RomSha1, static () => Program.IsInBattleNow);
        if (supportedRom)
        {
            MetalMax3.Experimental.TankReplaceConfirm.Install();
            MetalMax3.Experimental.BattleCommandBar.Install();
            BattleTransformControl.Install();
        }
        if (RomSha1 == RomVersions.ChineseMerged)
        {
            MetalMax3.Experimental.SoldierTrial.InstallLevelText();
            if (Settings.Subjobs)
            {
                MetalMax3.Experimental.SoldierTrial.Install(Settings.Subjobs, Settings.SubjobDedup);
            }
            MetalMax3.Experimental.SoldierTrial.InstallNativeRecords();
            MetalMax3.Experimental.SoldierTrial.InstallEffectPacks();
            if (Settings.NgDifficulty)
            {
                MetalMax3.Experimental.NgDifficulty.Install();
            }
            if (Settings.ScrapTransfer)
            {
                MetalMax3.Experimental.ScrapTransfer.Install();
            }
        }
        MetalMax3.Experimental.EncounterRate.Enabled = Settings.EncounterRateOpt;
        MetalMax3.Experimental.EncounterRate.Install();
        MetalMax3.Experimental.EnemyHp.Install();
        // 战斗调试（敌人属性倍率 / 入场 HP 覆盖 / 敌方伤害倍率）：与桌面端共用同一份 ARM9 钩子，联机中强制关闭。
        MetalMax3.Experimental.BattleDebug.EnemyEntryStats.Install();
        MetalMax3.Experimental.BattleDebug.EnemyHpOverride.Install();
        MetalMax3.Experimental.BattleDebug.EnemyDamageMultiplier.Install();
        MetalMax3.Experimental.BattleDebug.BattleDebugOptions.ApplyLiveSettings(
            Settings.EnemyHpOverride, Settings.EnemyDamageMultiplier, WanMultiplayer.IsActive);
        if (Settings.TankMenuYSwitch)
        {
            MetalMax3.Experimental.TankMenuSwitch.Install(RomSha1);
        }
        // 载具共乘：与桌面 ExperimentalFeatures.Install 的载具分支对齐（仅在开关打开且 ROM 受支持时启用）。
        bool vehiclePassengers = Settings.VehiclePassengers
            && RomSha1 is RomVersions.ChineseMerged or RomVersions.ChineseBase;
        NTRModern.VehiclePassengerHooks.Enabled = vehiclePassengers;
        NTRModern.VehiclePassengerHooks.SetSeatLimits(Settings.VehicleSeatLimits);
        NTRModern.VehicleDogRowHooks.Enabled = vehiclePassengers;
        NTRModern.VehicleDogRowHooks.AllowDogVehicle = Settings.AllowDogVehicle;
        if (vehiclePassengers)
        {
            Func<bool> inBattle = static () => Program.IsInBattleNow;
            MetalMax3.Experimental.VehicleDogSeat.Install(inBattle);
            MetalMax3.Experimental.VehicleDogRow.Install();
            MetalMax3.Experimental.VehiclePassengerCombat.Install(inBattle);
            MetalMax3.Experimental.VehiclePassengerField.Install(inBattle);
        }
        ApplyLiveExperimentalSettings();
        var hostSettings = HostSettings.FromAndroid(Settings);
        MetalMax3.Ui.UiModuleRegistry.InstallAll(new MetalMax3.Ui.UiModuleContext(RomSha1, hostSettings.RmiWindowedDebug, hostSettings));

        LibRecomp.Game.OnMissingFunction = OnMissingFunction;

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AndroidLog.Error("Unhandled exception", e.ExceptionObject as Exception ?? new Exception("unknown"));

        Video.FrameFinished += OnFrameFinished;
        Sound.SamplesReady += OnSamplesReady;
        // 即时存档捕获在 VBlank 钩子里冻结两个 CPU 并保存现场；Android 端之前没订阅这个事件，
        // 导致 Savestate.Capture 3 秒超时、保存看起来"无反应"。与桌面端 Program.Start 保持一致。
        Video.VBlank += LibRecomp.Savestate.OnVBlank;
    }

    private static void OnMissingFunction(uint address, string reason) =>
        AndroidLog.Error($"MISSING_FUNC 0x{address:X8} {reason}");

    // ---------------------------------------------------------------- ROM

    /// <summary>
    /// True when a validated ROM copy exists. <see cref="Game.SelectROM"/> stores the authoritative copy at
    /// <c>filesDir/mm3.nds</c>, so that file (and not a second copy) is the marker.
    /// </summary>
    public static bool HasStoredRom => File.Exists(Path.Combine(AndroidPaths.DataDir, $"{GameId}.nds"));

    /// <summary>Copies a SAF-selected ROM into app-private storage and validates it (plan §8.2).</summary>
    public static (bool Ok, string Message) ImportRom(Stream input, string displayName)
    {
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            string ext = Path.GetExtension(displayName);
            if (!string.IsNullOrEmpty(ext) && !ext.Equals(".nds", StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"请选择 .nds 格式的 ROM 文件（当前：{ext}）。");
            }
        }

        string temp = Path.Combine(AndroidPaths.RomDir, "incoming.nds");
        try
        {
            Directory.CreateDirectory(AndroidPaths.RomDir);
            long totalBytes = 0;
            using (var output = File.Create(temp))
            {
                byte[] buffer = new byte[128 * 1024];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    output.Write(buffer, 0, read);
                    totalBytes += read;
                }
            }

            if (totalBytes < 1024 * 1024)
            {
                TryDelete(temp);
                return (false, "所选文件过小，不是有效的 NDS ROM。");
            }

            var error = Game.SelectROM(temp, GameId);
            if (error != ROMValidationError.Good)
            {
                TryDelete(temp);
                return (false, error switch
                {
                    ROMValidationError.FailedToOpen => "无法读取该文件。",
                    ROMValidationError.NotAROM => "这不是一个有效的 NDS ROM 文件。",
                    ROMValidationError.IncorrectROM => "这不是《重装机兵3》的 ROM。",
                    ROMValidationError.IncorrectVersion => "ROM 版本不匹配（请使用本项目重编译对应的版本）。",
                    _ => "ROM 校验失败。",
                });
            }

            // Game.SelectROM already stored the authoritative copy at filesDir/mm3.nds.
            TryDelete(temp);
            AndroidLog.Info($"ROM imported: {displayName} ({totalBytes / (1024 * 1024)} MB, sha1={RomSha1})");
            return (true, $"ROM 导入成功：{displayName}");
        }
        catch (Exception e)
        {
            AndroidLog.Error("ROM import failed", e);
            TryDelete(temp);
            return (false, $"ROM 导入失败：{e.Message}");
        }
    }

    /// <summary>Copies a SAF-selected <c>.sav</c> file into active save storage (backing up any existing save to <c>.bak</c>).</summary>
    public static (bool Ok, string Message) ImportSave(Stream input, string displayName)
    {
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            string ext = Path.GetExtension(displayName);
            if (!string.IsNullOrEmpty(ext) && !ext.Equals(".sav", StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"请选择 .sav 格式的存档文件（当前：{ext}）。");
            }
        }

        const int maxSavBytes = 0x20000;
        try
        {
            using var memory = new MemoryStream();
            byte[] buffer = new byte[16 * 1024];
            int total = 0;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxSavBytes)
                {
                    return (false, $"无效的 .sav 存档大小（超过 128 KB 上限）。");
                }

                memory.Write(buffer, 0, read);
            }

            if (total == 0)
            {
                return (false, "所选存档文件为空。");
            }

            byte[] data = memory.ToArray();
            string targetPath = Game.ApplySave(data, GameId);
            AndroidLog.Info($"SAV imported: {displayName} ({data.Length} bytes) -> {targetPath}");
            return (true, $"存档导入成功：{displayName}（{data.Length} 字节，原存档已备份为 .bak）");
        }
        catch (Exception e)
        {
            AndroidLog.Error("SAV import failed", e);
            return (false, $"存档导入失败：{e.Message}");
        }
    }

    /// <summary>Returns human-readable labels for save-state slots 1..8 (for picker dialogs).</summary>
    public static (string[] Labels, bool[] Exists) GetSaveSlotLabels()
    {
        int count = SaveSlots.Count;
        string[] labels = new string[count];
        bool[] exists = new bool[count];
        for (int i = 0; i < count; i++)
        {
            int slot = i + 1;
            string path = SaveSlots.StatePathOf(AndroidPaths.UserDir, slot);
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                exists[i] = true;
                labels[i] = $"槽位 {slot}（{info.Length / 1024} KB · {info.LastWriteTime:MM-dd HH:mm}）";
            }
            else
            {
                labels[i] = $"槽位 {slot}（空）";
            }
        }

        return (labels, exists);
    }

    /// <summary>Imports a SAF-selected <c>.mm3state</c> / <c>.state</c> file into the chosen slot (backing up existing to <c>.bak</c>).</summary>
    public static (bool Ok, string Message) ImportSaveState(Stream input, string displayName, int slot)
    {
        slot = Math.Clamp(slot, 1, SaveSlots.Count);
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            string ext = Path.GetExtension(displayName);
            if (!string.IsNullOrEmpty(ext)
                && !ext.Equals(".mm3state", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".state", StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"请选择 .mm3state 或 .state 格式的即时存档（当前：{ext}）。");
            }
        }

        const long maxStateBytes = 64L * 1024 * 1024;
        string dir = SaveSlots.DirectoryOf(AndroidPaths.UserDir);
        string targetPath = SaveSlots.StatePathOf(AndroidPaths.UserDir, slot);
        string tempPath = targetPath + ".incoming";
        try
        {
            Directory.CreateDirectory(dir);
            long total = 0;
            using (var output = File.Create(tempPath))
            {
                byte[] buffer = new byte[64 * 1024];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > maxStateBytes)
                    {
                        TryDelete(tempPath);
                        return (false, "即时存档文件过大（超过 64 MB 上限）。");
                    }

                    output.Write(buffer, 0, read);
                }
            }

            if (total == 0)
            {
                TryDelete(tempPath);
                return (false, "所选即时存档文件为空。");
            }

            if (File.Exists(targetPath))
            {
                File.Copy(targetPath, targetPath + ".bak", overwrite: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
            SaveSlots.DeleteScreenshots(AndroidPaths.UserDir, slot);
            PublishSaveSlots();
            AndroidLog.Info($"STATE imported: {displayName} ({total} bytes) -> slot {slot}");
            return (true, $"已导入即时存档到槽位 {slot}：{displayName}（{total / 1024} KB）");
        }
        catch (Exception e)
        {
            AndroidLog.Error("STATE import failed", e);
            TryDelete(tempPath);
            return (false, $"即时存档导入失败：{e.Message}");
        }
    }

    /// <summary>Copies the active <c>.sav</c> to <c>files/shared_saves</c> and launches Android's Share Sheet.</summary>
    public static (bool Ok, string Message) ShareCurrentSave(Activity activity)
    {
        try
        {
            string shareDir = SaveShareProvider.GetSharedSavesDir(activity);
            string stamp = DateTime.Now.ToString("MMdd-HHmmss");
            string savName = $"mm3_{stamp}.sav";
            string destPath = Path.Combine(shareDir, savName);
            if (!Game.ExportSave(destPath, GameId, out string exportMsg))
            {
                return (false, $"没有可分享的 .sav 存档：{exportMsg}");
            }

            string extSrc = Path.ChangeExtension(Game.GetSavePath(GameId), ".mm3save");
            if (File.Exists(extSrc))
            {
                string extName = $"mm3_{stamp}.mm3save";
                File.Copy(extSrc, Path.Combine(shareDir, extName), overwrite: true);
                var uris = new List<global::Android.OS.IParcelable>
                {
                    SaveShareProvider.GetUriForFile(savName),
                    SaveShareProvider.GetUriForFile(extName),
                };
                var multiIntent = new Intent(Intent.ActionSendMultiple);
                multiIntent.SetType("application/octet-stream");
                multiIntent.PutParcelableArrayListExtra(Intent.ExtraStream, uris);
                multiIntent.PutExtra(Intent.ExtraText, $"MM3 存档（含扩展存档）：{savName} + {extName}");
                multiIntent.AddFlags(ActivityFlags.GrantReadUriPermission);
                var chooser = Intent.CreateChooser(multiIntent, "分享 MM3 存档（含扩展存档）");
                chooser?.AddFlags(ActivityFlags.GrantReadUriPermission);
                activity.StartActivity(chooser ?? multiIntent);
                AndroidLog.Info($"save-share: shared {savName} + {extName}");
                return (true, $"正在分享：{savName} + {extName}");
            }

            LaunchShareFileIntent(activity, savName, "分享 MM3 存档 (.sav)", $"MM3 存档文件：{savName}");
            AndroidLog.Info($"save-share: shared {savName}");
            return (true, $"正在分享：{savName}");
        }
        catch (Exception e)
        {
            AndroidLog.Error("save-share: .sav failed", e);
            return (false, $"分享存档失败：{e.Message}");
        }
    }

    /// <summary>Copies the specified slot's <c>.mm3state</c> to <c>files/shared_saves</c> and launches Android's Share Sheet.</summary>
    public static (bool Ok, string Message) ShareSaveState(Activity activity, int slot)
    {
        slot = Math.Clamp(slot, 1, SaveSlots.Count);
        try
        {
            string srcPath = SaveSlots.StatePathOf(AndroidPaths.UserDir, slot);
            if (!File.Exists(srcPath))
            {
                return (false, $"槽位 {slot} 为空，没有可分享的即时存档。");
            }

            string shareDir = SaveShareProvider.GetSharedSavesDir(activity);
            string fileName = $"slot{slot}_{DateTime.Now:MMdd-HHmmss}.mm3state";
            string destPath = Path.Combine(shareDir, fileName);
            File.Copy(srcPath, destPath, overwrite: true);

            LaunchShareFileIntent(activity, fileName, $"分享即时存档（槽位 {slot}）", $"MM3 即时存档槽位 {slot}：{fileName}");
            AndroidLog.Info($"save-share: shared {fileName} (slot {slot})");
            return (true, $"正在分享：{fileName}");
        }
        catch (Exception e)
        {
            AndroidLog.Error("save-share: state failed", e);
            return (false, $"分享即时存档失败：{e.Message}");
        }
    }

    private static void LaunchShareFileIntent(Activity activity, string fileName, string chooserTitle, string text)
    {
        var uri = SaveShareProvider.GetUriForFile(fileName);
        var shareIntent = new Intent(Intent.ActionSend);
        shareIntent.SetType("application/octet-stream");
        shareIntent.PutExtra(Intent.ExtraStream, uri);
        shareIntent.PutExtra(Intent.ExtraText, text);
        shareIntent.AddFlags(ActivityFlags.GrantReadUriPermission);

        var chooser = Intent.CreateChooser(shareIntent, chooserTitle);
        chooser?.AddFlags(ActivityFlags.GrantReadUriPermission);
        activity.StartActivity(chooser ?? shareIntent);
    }

    /// <summary>
    /// Installs content that was bundled into the APK at build time (<c>src/android/Assets/</c>). This exists only for
    /// a local, personal test package; normal builds embed nothing (see docs/BUILDING_ANDROID.md).
    /// </summary>
    public static void InstallEmbeddedContent(Context context, Action<string> status)
    {
        var assets = context.Assets;
        if (assets is null)
        {
            return;
        }

        try
        {
            if (!HasStoredRom && AssetExists(assets, "rom/mm3.nds"))
            {
                status("正在安装内置 ROM…");
                using var rom = assets.Open("rom/mm3.nds");
                var (ok, message) = ImportRom(rom, "bundled mm3.nds");
                AndroidLog.Info($"Embedded ROM: {message}");
                if (!ok)
                {
                    status(message);
                    return;
                }
            }

            // Firmware goes where SaveFile looks for it: <model>.firmware, and the model must be Model.DS.
            string firmwareTarget = Path.Combine(AndroidPaths.SavesDir, $"{GameId}.DS.firmware");
            if (!File.Exists(firmwareTarget) && AssetExists(assets, "saves/mm3.DS.firmware"))
            {
                status("正在安装内置固件…");
                using var source = assets.Open("saves/mm3.DS.firmware");
                using var target = File.Create(firmwareTarget);
                source.CopyTo(target);
                AndroidLog.Info("Embedded firmware installed.");
            }

            string saveTarget = Path.Combine(AndroidPaths.SavesDir, $"{GameId}.sav");
            if (!File.Exists(saveTarget) && AssetExists(assets, "saves/mm3.sav"))
            {
                status("正在安装内置存档…");
                using var source = assets.Open("saves/mm3.sav");
                using var target = File.Create(saveTarget);
                source.CopyTo(target);
                AndroidLog.Info("Embedded save installed.");
            }

            // 含高清素材包的整合包：把 APK assets/texturepack/battle_3d 解包到应用可写目录
            // filesDir/texturepack/battle_3d（BattleBackdropPack.RootOverride 指向 filesDir/texturepack）。
            InstallEmbeddedHdPack(assets, status);

            status(HasStoredRom ? "内置内容已就绪" : "未找到 ROM");
        }
        catch (Exception e)
        {
            AndroidLog.Error("Embedded content install failed", e);
            status("内置内容安装失败：" + e.Message);
        }
    }

    private static bool AssetExists(global::Android.Content.Res.AssetManager assets, string path)
    {
        try
        {
            using var probe = assets.Open(path);
            return true;
        }
        catch (Java.IO.IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// 安装 APK 内置的高清素材包（battle_3d 战斗 + world_3d 大世界远景，
    /// assets/texturepack/* → filesDir/texturepack/*）。
    /// manifest.json 最后落盘作为完成标记；已安装且 manifest 与 APK 内一致时跳过。普通（不含 HD）APK 无此目录，直接返回。
    /// </summary>
    private static void InstallEmbeddedHdPack(global::Android.Content.Res.AssetManager assets, Action<string> status)
    {
        InstallEmbeddedHdPackRoot(assets, "texturepack/battle_3d", status);
        InstallEmbeddedHdPackRoot(assets, "texturepack/world_3d", status);
        InstallEmbeddedSubmenuZhPack(assets);
    }

    private static void InstallEmbeddedSubmenuZhPack(global::Android.Content.Res.AssetManager assets)
    {
        const string assetRoot = "texturepack/submenu_zh_opt20";
        try
        {
            string[] names = assets.List(assetRoot) ?? Array.Empty<string>();
            if (names.Length == 0)
            {
                return;
            }
            string destDir = Path.Combine(AndroidPaths.DataDir, "texturepack", "submenu_zh_opt20");
            Directory.CreateDirectory(destDir);
            int copied = 0;
            foreach (string name in names)
            {
                if (string.IsNullOrEmpty(name) || !name.EndsWith(".pak", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string dest = Path.Combine(destDir, name);
                if (File.Exists(dest) && AssetMatchesFile(assets, assetRoot + "/" + name, dest))
                {
                    continue;
                }
                string tmp = dest + ".tmp";
                using (var src = assets.Open(assetRoot + "/" + name))
                using (var dst = File.Create(tmp))
                {
                    src.CopyTo(dst);
                }
                File.Move(tmp, dest, overwrite: true);
                copied++;
            }
            if (copied > 0)
            {
                AndroidLog.Info($"Installed {copied} submenu_zh_opt20 pak file(s) to {destDir}");
            }
        }
        catch (Exception ex)
        {
            AndroidLog.Warn($"Failed to install embedded submenu_zh_opt20 pack: {ex.Message}");
        }
    }

    private static bool InstallEmbeddedHdPackRoot(
        global::Android.Content.Res.AssetManager assets, string assetRoot, Action<string> status)
    {
        if (!AssetExists(assets, assetRoot + "/manifest.json"))
        {
            return false;
        }

        string hdRoot = Path.Combine(AndroidPaths.DataDir, "texturepack", assetRoot[(assetRoot.LastIndexOf('/') + 1)..]);
        string hdManifest = Path.Combine(hdRoot, "manifest.json");
        try
        {
            if (File.Exists(hdManifest) && AssetMatchesFile(assets, assetRoot + "/manifest.json", hdManifest))
            {
                AndroidLog.Info($"Embedded HD pack already installed: {assetRoot}");
                return true;
            }

            status("正在安装内置高清素材包…");
            Directory.CreateDirectory(Path.Combine(hdRoot, "hd"));
            string manifestTmp = hdManifest + ".tmp";
            using (var src = assets.Open(assetRoot + "/manifest.json"))
            using (var dst = File.Create(manifestTmp))
            {
                src.CopyTo(dst);
            }

            string[] names = assets.List(assetRoot + "/hd") ?? Array.Empty<string>();
            int copied = 0;
            foreach (string name in names)
            {
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }
                string dest = Path.Combine(hdRoot, "hd", name);
                string tmp = dest + ".tmp";
                using (var src = assets.Open(assetRoot + "/hd/" + name))
                using (var dst = File.Create(tmp))
                {
                    src.CopyTo(dst);
                }
                File.Move(tmp, dest, true);
                copied++;
            }

            // manifest 最后就位：只有全部素材拷贝完成后，BattleBackdropPack.HasHashManifest 才会变真。
            File.Move(manifestTmp, hdManifest, true);
            AndroidLog.Info($"Embedded HD pack installed: {copied} files -> {hdRoot}");
            status("高清素材包已就绪");
            return true;
        }
        catch (Exception e)
        {
            AndroidLog.Error("Embedded HD pack install failed", e);
            status("高清素材包安装失败：" + e.Message);
            return false;
        }
    }

    private static bool AssetMatchesFile(global::Android.Content.Res.AssetManager assets, string assetPath, string filePath)
    {
        try
        {
            using var src = assets.Open(assetPath);
            using var dst = File.OpenRead(filePath);
            if (src.Length != dst.Length)
            {
                return false;
            }
            byte[] a = new byte[81920];
            byte[] b = new byte[81920];
            while (true)
            {
                int na = src.Read(a, 0, a.Length);
                int nb = dst.Read(b, 0, b.Length);
                if (na != nb)
                {
                    return false;
                }
                if (na == 0)
                {
                    return true;
                }
                if (!a.AsSpan(0, na).SequenceEqual(b.AsSpan(0, nb)))
                {
                    return false;
                }
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Copies the save (and firmware) into the app's external files dir so a plain <c>adb pull</c> can read them,
    /// which works even for a non-debuggable build where <c>run-as</c> is unavailable.
    /// </summary>
    public static (bool Ok, string Message) ExportSaves(Context context)
    {
        try
        {
            string? external = context.GetExternalFilesDir(null)?.AbsolutePath;
            if (string.IsNullOrEmpty(external))
            {
                return (false, "外部文件目录不可用。");
            }

            string target = Path.Combine(external, "export");
            Directory.CreateDirectory(target);

            int copied = 0;
            foreach (string file in Directory.EnumerateFiles(AndroidPaths.SavesDir))
            {
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
                copied++;
            }

            // Also publish to Download/ through MediaStore: on Android 11+ adb (and most file managers) cannot read
            // /sdcard/Android/data/<pkg>, so this is what makes the save actually retrievable.
            string published = PublishToDownloads(context);

            return copied > 0
                ? (true, $"已导出 {copied} 个文件到\n{published}")
                : (false, "没有存档文件可导出。");
        }
        catch (Exception e)
        {
            AndroidLog.Error("Export saves failed", e);
            return (false, "导出失败：?" + e.Message);
        }
    }

    /// <summary>Queues a capture of the renderer's own composed frame (independent of the swapchain/WSI).</summary>
    public static void RequestScreenshot() => _screenshotPending = true;

    private static void SaveRendererScreenshot(FrameRenderer renderer)
    {
        try
        {
            var shot = renderer.TakeScreenshot();
            if (shot is null)
            {
                AndroidLog.Warn("screenshot: renderer has no output yet");
                return;
            }

            var bitmap = global::Android.Graphics.Bitmap.CreateBitmap(
                shot.Width, shot.Height, global::Android.Graphics.Bitmap.Config.Argb8888!);
            if (bitmap is null)
            {
                return;
            }

            var pixels = new int[shot.Width * shot.Height];
            for (int i = 0, p = 0; i < pixels.Length; i++, p += 4)
            {
                pixels[i] = (shot.Pixels[p + 3] << 24) | (shot.Pixels[p] << 16)
                            | (shot.Pixels[p + 1] << 8) | shot.Pixels[p + 2];
            }

            bitmap.SetPixels(pixels, 0, shot.Width, 0, 0, shot.Width, shot.Height);
            using var stream = new MemoryStream();
            bitmap.Compress(global::Android.Graphics.Bitmap.CompressFormat.Png!, 100, stream);
            bitmap.Recycle();
            PublishBytes("mm3_frame.png", "image/png", stream.ToArray());
            AndroidLog.Info($"screenshot saved: {shot.Width}x{shot.Height}");
        }
        catch (Exception e)
        {
            AndroidLog.Error("screenshot failed", e);
        }
    }

    /// <summary>Writes bytes into Download/mm3save via MediaStore (adb-readable on Android 11+).</summary>
    private static void PublishBytes(string name, string mimeType, byte[] data)
    {
        var resolver = _context?.ContentResolver;
        if (resolver is null)
        {
            return;
        }

        var values = new ContentValues();
        values.Put("_display_name", name);
        values.Put("mime_type", mimeType);
        values.Put("relative_path", "Download/mm3save");
        var uri = resolver.Insert(MediaStore.Downloads.ExternalContentUri!, values);
        if (uri is null)
        {
            return;
        }

        using var output = resolver.OpenOutputStream(uri);
        output?.Write(data, 0, data.Length);
    }

    /// <summary>
    /// Publishes the save files to <c>Download/mm3save</c> via MediaStore. On Android 11+ neither adb nor file
    /// managers can read <c>/sdcard/Android/data/&lt;pkg&gt;</c>, so without this the export would be unreachable.
    /// </summary>
    private static string PublishToDownloads(Context context)
    {
        var resolver = context.ContentResolver;
        if (resolver is null || Build.VERSION.SdkInt < BuildVersionCodes.Q)
        {
            return "应用私有目录（Android 10 及以下可被 adb 直接读取）";
        }

        try
        {
            var collection = MediaStore.Downloads.ExternalContentUri;
            if (collection is null)
            {
                return "外部文件目录";
            }

            int published = 0;
            foreach (string file in Directory.EnumerateFiles(AndroidPaths.SavesDir))
            {
                var values = new ContentValues();
                values.Put("_display_name", Path.GetFileName(file));
                values.Put("mime_type", "application/octet-stream");
                values.Put("relative_path", "Download/mm3save");

                var uri = resolver.Insert(collection, values);
                if (uri is null)
                {
                    continue;
                }

                using var output = resolver.OpenOutputStream(uri);
                if (output is null)
                {
                    continue;
                }

                using var input = File.OpenRead(file);
                input.CopyTo(output);
                published++;
            }

            return published > 0 ? "Download/mm3save（可用 adb pull 或文件管理器读取）" : "导出失败";
        }
        catch (Exception e)
        {
            AndroidLog.Error("MediaStore publish failed", e);
            return "应用外部目录（MediaStore 导出失败）";
        }
    }

    /// <summary>Copies a crash report zip into Download/mm3logs/ via MediaStore (Android 10+).</summary>
    public static (bool Ok, string Message) SaveFileToDownloadsLogs(Context context, string sourcePath, string? displayName = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return (false, "源文件不存在。");
        }

        string fileName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(sourcePath) : displayName;
        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            {
                var resolver = context.ContentResolver;
                if (resolver is not null)
                {
                    var collection = MediaStore.Downloads.ExternalContentUri!;
                    string mime = fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                        ? "application/zip"
                        : "text/plain";
                    var values = new ContentValues();
                    values.Put(MediaStore.IMediaColumns.DisplayName, fileName);
                    values.Put(MediaStore.IMediaColumns.MimeType, mime);
                    values.Put(MediaStore.IMediaColumns.RelativePath, "Download/mm3logs");
                    var uri = resolver.Insert(collection, values);
                    if (uri is not null)
                    {
                        using var output = resolver.OpenOutputStream(uri);
                        if (output is not null)
                        {
                            using var input = File.OpenRead(sourcePath);
                            input.CopyTo(output);
                            return (true, $"Download/mm3logs/{fileName}");
                        }
                    }
                }
            }

            string? external = context.GetExternalFilesDir(null)?.AbsolutePath;
            if (!string.IsNullOrEmpty(external))
            {
                string target = Path.Combine(external, "export", "logs");
                Directory.CreateDirectory(target);
                string dest = Path.Combine(target, fileName);
                File.Copy(sourcePath, dest, overwrite: true);
                return (true, dest);
            }

            return (false, "外部目录不可用。");
        }
        catch (Exception e)
        {
            AndroidLog.Error("SaveFileToDownloadsLogs failed", e);
            return (false, e.Message);
        }
    }

    /// <summary>Copies the app's log files to the external files dir and Download/mm3logs/.</summary>
    public static (bool Ok, string Message) ExportLogs(Context context)
    {
        try
        {
            string? external = context.GetExternalFilesDir(null)?.AbsolutePath;
            if (string.IsNullOrEmpty(external))
            {
                return (false, "外部文件目录不可用。");
            }

            string target = Path.Combine(external, "export", "logs");
            Directory.CreateDirectory(target);

            int copied = 0;
            int published = 0;
            foreach (string file in Directory.EnumerateFiles(AndroidPaths.LogDir))
            {
                string name = Path.GetFileName(file);
                File.Copy(file, Path.Combine(target, name), overwrite: true);
                copied++;
                if (SaveFileToDownloadsLogs(context, file, name).Ok)
                {
                    published++;
                }
            }

            string flight = AndroidLog.FlightRecorderPath;
            if (!string.IsNullOrWhiteSpace(flight) && File.Exists(flight))
            {
                string name = Path.GetFileName(flight);
                File.Copy(flight, Path.Combine(target, name), overwrite: true);
                copied++;
                if (SaveFileToDownloadsLogs(context, flight, name).Ok)
                {
                    published++;
                }
            }

            if (copied == 0)
            {
                return (false, "没有日志文件可导出。");
            }

            return published > 0
                ? (true, $"已导出 {published} 个日志到\nDownload/mm3logs/")
                : (true, $"已导出 {copied} 个日志到\n{target}");
        }
        catch (Exception e)
        {
            AndroidLog.Error("Export logs failed", e);
            return (false, "导出失败：?" + e.Message);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }

    // ---------------------------------------------------------------- game

    public static bool StartGame(Action<string> onError, byte[]? state = null)
    {
        if (_gameStarted)
        {
            return true;
        }

        if (!HasStoredRom)
        {
            onError("还没有导入 ROM。请先点「导入 ROM」。");
            return false;
        }

        var userSettings = new UserSettings("PLAYER", "", Language.English, 0, 1, 1);
        Model model = File.Exists(Path.Combine(AndroidPaths.SavesDir, $"{GameId}.DS.firmware"))
            ? Model.DS
            : Model.DSLite;

        BattleAttackMemory.ResetBattle();
        MetalMax3.Experimental.BattleCommandBar.Reset();
        // 战斗桥仅在肉鸽专属会话下安装，绝不干扰普通单机游戏。
        if (MetalMax3.Roguelike.RoguelikeRuntime.IsDedicatedSaveSession)
            MetalMax3.Roguelike.RoguelikeBattleBridge.Install();
        else
            MetalMax3.Roguelike.RoguelikeBattleBridge.ResetActive();
        Game.SavePathOverride = MetalMax3.Roguelike.RoguelikeRuntime.DedicatedSavePathForStartup;

        // 扩展存档（SaveExtensions）：与 PC 端完全一致地注册子职业/多周目难度等扩展模块，
        // 并在读档时自动恢复配对的扩展模块数据。
        MetalMax3.Ui.GameDialogs.CancelActive();
        SaveExtensions.Begin(RomSha1);
        RecordExtensions.Begin();
        if (RomSha1 == RomVersions.ChineseMerged)
        {
            MetalMax3.Experimental.SoldierTrial.RegisterSaveData();
        }
        MetalMax3.Experimental.NgDifficulty.RegisterSaveData();
        SaveExtensions.Restore(s_pendingStatePath, state);
        if (SaveExtensions.Warning is string extWarn)
        {
            AndroidLog.Warn($"[SAVE-EXT] {extWarn}");
            AndroidUi.ShowToast("扩展存档", extWarn, "warning", 6500);
        }
        if (RomSha1 == RomVersions.ChineseMerged)
        {
            MetalMax3.Experimental.SoldierTrial.PreparePackage();
        }
        s_pendingStatePath = null;

        ResetBattleTransition();
        ResetFieldHdAndroid();
        bool ok = Game.Start(GameId, model, userSettings, message =>
        {
            AndroidLog.Error("GAME ERROR: " + message);
            try
            {
                var gi = GC.GetGCMemoryInfo();
                AndroidLog.Error(
                    $"OOM-DIAG: totalMem={GC.GetTotalMemory(false) / (1024 * 1024)}MB " +
                    $"heapSize={gi.HeapSizeBytes / (1024 * 1024)}MB committed={gi.TotalCommittedBytes / (1024 * 1024)}MB " +
                    $"avail={gi.TotalAvailableMemoryBytes / (1024 * 1024)}MB highLoad={gi.HighMemoryLoadThresholdBytes / (1024 * 1024)}MB " +
                    $"frag={gi.FragmentedBytes / (1024 * 1024)}MB {FormatProcMemoryDiag()}");
            }
            catch
            {
            }
            AndroidCrashHandler.RecordFatal("GameThread", null, message);
            onError(message);
        }, state, rom =>
        {
            if (RomSha1 != RomVersions.ChineseMerged)
            {
                return rom;
            }
            return MetalMax3.Experimental.SubmenuZhPackPatcher.Apply(rom, AndroidPaths.DataDir);
        });

        if (ok)
        {
            _gameStarted = true;
            _paused = false;
            _gameStartedAtMs = System.Environment.TickCount64;
            _boostDelayedDone = false;
            // 鍦?UI 绾跨▼棰勫垱寤猴紙缁ф壙涓荤嚎绋嬪鎺╃爜锛夛紝闅忓悗绾跨▼鑷繁閽夊皬鏍革紱閬垮厤浠庡凡閽夊ぇ鏍哥殑妯℃嫙绾跨▼鍒涘缓鍚庣户鎵垮ぇ鏍告帺鐮併€?
            EnsureCpu2dWorker();
            AndroidJitWarmup.Start();
            AndroidLog.Info("Game started.");
        }
        else
        {
            AndroidLog.Error("Game.Start returned false.");
        }

        return ok;
    }

    /// <summary>
    /// Called from the activity's dedicated overlay-poll thread (NOT ThreadPool). After the startup
    /// SystemClock/guest thread burst has settled for ~6 s, start the DVFS boost threads. Keeping
    /// this off ThreadPool avoids worker injection right after game start (a ThreadPool worker
    /// creation OOM aborts the CoreCLR process because it is unhandled).
    /// </summary>
    public static void PollDelayedBoost()
    {
        if (!_running || !_surfaceReady || _paused || _boostDelayedDone)
        {
            return;
        }
        if (System.Environment.GetEnvironmentVariable("MM3_CPU_BOOST") != "1")
        {
            return;
        }

        try
        {
            if (!CpuAffinity.IsBoostRunning)
            {
                AndroidLog.Info(CpuAffinity.StartDvfsBoost());
            }
            _boostDelayedDone = true;
        }
        catch (Exception e)
        {
            AndroidLog.Error("delayed boost start failed (will retry): " + e.Message);
        }
    }

    // ------------------------------------------------------------- surface

    /// <summary>Creates the renderer against a freshly available <see cref="Surface"/>.</summary>
    public static void OnSurfaceAvailable(Surface surface, int width, int height)
    {
        if (_surfaceReady || _initializing)
        {
            OnSurfaceSizeChanged(width, height);
            return;
        }

        _nativeWindow = AndroidVulkan.NativeWindowFromSurface(surface);
        _width = width > 0 ? width : AndroidVulkan.QueryWidth(_nativeWindow);
        _height = height > 0 ? height : AndroidVulkan.QueryHeight(_nativeWindow);
        AndroidLog.Info($"Surface available {_width}x{_height} (window=0x{_nativeWindow:X})");

        if (DeferRendererInit)
        {
            _rendererInitPending = true;
            StartupProgressPercent = 0;
            StartupStatusText = "检测到上次异常退出\n请先分享或保存崩溃日志，再点击「继续启动」";
            AndroidLog.Info("Renderer init deferred until previous-crash dialog is dismissed");
            return;
        }

        StartRendererInitThread();
    }

    /// <summary>Starts Vulkan shader compilation after the previous-crash dialog is dismissed.</summary>
    public static void ResumeDeferredRendererInit()
    {
        DeferRendererInit = false;
        if (!_rendererInitPending || _surfaceReady || _initializing || _nativeWindow == 0)
        {
            return;
        }

        _rendererInitPending = false;
        StartRendererInitThread();
    }

    private static void StartRendererInitThread()
    {
        // Vulkan device creation plus shader/pipeline compilation takes 10-20 s on an Adreno 6xx (the -O0 fallback
        // shaders dominate), so run it off the UI thread; MainActivity shows a progress view meanwhile. On later
        // runs the persisted pipeline cache makes this much shorter.
        _initializing = true;
        _initCancelled = false;
        var thread = new Thread(InitializeRenderer) { IsBackground = true, Name = "mm3-vk-init" };
        thread.Start();
    }

    private static void InitializeRenderer()
    {
        SetNativeThreadName("mm3-vk-init");
        try
        {
            var createSurface = AndroidVulkan.CreateSurfaceFactory(_nativeWindow, (w, h) =>
            {
                if (w > 0) _width = w;
                if (h > 0) _height = h;
            });

            StartupProgressPercent = 10;
            StartupStatusText = "正在创建 Vulkan 渲染器与编译着色器…\n\n首次启动需要编译着色器，之后会复用缓存";
            FrameRenderer.PipelineProgressSink = (stage, pct) =>
            {
                StartupProgressPercent = pct;
                StartupStatusText = $"正在编译着色器：{stage}…\n\n首次启动需要编译着色器，之后会复用缓存";
            };
            var renderer = new FrameRenderer(AndroidVulkan.InstanceExtensions, createSurface, new UiBridge.VulkanRenderHooks(() => _renderer),
                AndroidVulkan.NativeContext);
            StartupProgressPercent = 55;
            StartupStatusText = "正在应用渲染配置与分辨率…";
            int scale3d = Math.Clamp(Settings.RenderScale3D, 1, 4);
            int effectiveRenderScale = Math.Max(Math.Clamp(Settings.RenderScale, 1, 4), scale3d);
            renderer.MaxRenderScale = (uint)effectiveRenderScale;
            NTRModern.GeometryDebug.RenderScale3D = scale3d;
            renderer.SetScale3D(scale3d);
            renderer.SetHighRefreshMode(Settings.Fps120Experimental);
            renderer.SetDisplayOptions(EffectiveSizing(), ViewOptions());
            renderer.SwapchainRecreated += AndroidUi.InvalidateFramebuffers;
            HighRefreshModeChanged?.Invoke(Settings.Fps120Experimental);

            if (_initCancelled)
            {
                // The surface went away while we were compiling; throw the half-built renderer away.
                renderer.Dispose();
                AndroidLog.Info("Renderer init cancelled (surface lost)");
                return;
            }

            _renderer = renderer;
            s_hashHdDone = false;
            ResetFieldHdAndroid();

            if (!s_hotMethodsWarmed)
            {
                StartupProgressPercent = 65;
                StartupStatusText = "正在预热核心引擎（热编译）…";
                WarmupHotMethods();
                s_hotMethodsWarmed = true;
            }

            StartupProgressPercent = 85;
            StartupStatusText = "正在初始化界面系统（RmlUi）…";
            AndroidUi.SetViewport(_width, _height, UiDensity());
            AndroidUi.Initialize();
            StartupProgressPercent = 95;
            StartupStatusText = "正在同步存档槽位与启动画面循环…";
            // 把 8 个即时存档槽位的存在/时间/缩略图路径推给原生 UI（之前 Android 从未调用，槽位卡片一直是空的）。
            PublishSaveSlots();
            // Set _running = true BEFORE _surfaceReady becomes true, so OnFrameFinished()
            // can never spawn mm3-cpu2d while _running is still false.
            _running = true;
            StartupProgressPercent = 100;
            _surfaceReady = true;
            StartPresentLoop();
            _paused = false;
            AndroidLog.Info("Renderer ready");
        }
        catch (Exception e)
        {
            AndroidLog.Error("Renderer creation failed", e);
        }
        finally
        {
            _initializing = false;
        }
    }

    private static void WarmupHotMethods()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int count = 0;
        var ntrAsm = typeof(NTRModern.Video).Assembly;
        var recompAsm = typeof(LibRecomp.RecompContext).Assembly;
        Type?[] hotTypes =
        [
            typeof(NTRModern.Video),
            typeof(NTRModern.ARM9.Memory),
            typeof(NTRModern.ARM9.Scheduler),
            typeof(NTRModern.GeometryDebug),
            typeof(NTRModern.HostTuning),
            ntrAsm.GetType("NTRModern.SystemClock"),
            ntrAsm.GetType("NTRModern.GeometryEngine"),
            ntrAsm.GetType("NTRModern.CpuScanline"),
            ntrAsm.GetType("NTRModern.Timers"),
            ntrAsm.GetType("NTRModern.GameCard"),
            ntrAsm.GetType("NTRModern.DMA"),
            ntrAsm.GetType("NTRModern.ARM7.Memory"),
            typeof(NDSRenderer.FrameRenderer),
            typeof(LibRecomp.ARM9.Recomp),
            typeof(LibRecomp.ARM7.Recomp),
            recompAsm.GetType("LibRecomp.Functions"),
            typeof(NativeFastPatches),
        ];

        const System.Reflection.BindingFlags Flags =
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.DeclaredOnly;

        foreach (var type in hotTypes)
        {
            if (type is null || type.IsGenericTypeDefinition || type.IsInterface)
            {
                continue;
            }

            foreach (var method in type.GetMethods(Flags))
            {
                if (method.IsAbstract || method.IsGenericMethodDefinition || method.ContainsGenericParameters)
                {
                    continue;
                }

                try
                {
                    System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(method.MethodHandle);
                    count++;
                }
                catch
                {
                }
            }
        }

        sw.Stop();
        AndroidLog.Info($"warmup: prepared {count} methods in {sw.ElapsedMilliseconds} ms");
    }

    public static void OnSurfaceSizeChanged(int width, int height)
    {
        if (width > 0) _width = width;
        if (height > 0) _height = height;
        AndroidUi.SetViewport(_width, _height, UiDensity());
    }

    /// <summary>Called before the surface goes away. Parks the game thread, then tears the renderer down.</summary>
    public static void OnSurfaceDestroyed()
    {
        AndroidLog.Info("Surface destroyed.");
        _paused = true;
        _surfaceReady = false;

        // If the renderer is still being built (shader compilation), mark it cancelled and return immediately
        // instead of blocking the Android main thread for up to 20s (which triggers ANR during long Adreno compiles).
        // InitializeRenderer() checks _initCancelled as soon as FrameRenderer finishes and disposes it off-thread.
        _initCancelled = true;
        if (_initializing)
        {
            AndroidLog.Info("Surface destroyed while renderer init is running; deferring disposal to worker thread.");
            return;
        }

        WaitForParked(500);

        _running = false;
        _presentThread?.Join(1500);
        _presentThread = null;

        // Wake and join mm3-cpu2d before disposing the renderer: otherwise the old Thread exits when
        // _running becomes false, stays non-null, and on resume EnsureCpu2dWorker() never restarts it
        // (leaving _cpu2dDone unset -> ARM9 deadlock and _cpu2dCompletedSeq < _lastFrameSeq -> permanent black game screen).
        _cpu2dSignal.Set();
        _cpu2dWorker?.Join(1500);
        _cpu2dWorker = null;
        lock (_cpu2dLock)
        {
            _cpu2dPending = null;
            _cpu2dPendingSeq = 0;
        }
        _cpu2dDone.Set();
        Interlocked.Exchange(ref _cpu2dCompletedSeq, Volatile.Read(ref _lastFrameSeq));

        // Tear the native UI down *before* the Vulkan device goes away: it owns VMA allocations, pipelines and
        // textures created against that device. Leaving it initialised across a surface recreation made the next
        // vk_init/draw use stale handles and aborted the process (SIGABRT in monodroid, device-verified).
        AndroidUi.Shutdown();

        _renderer?.Dispose();
        _renderer = null;

        AndroidVulkan.ReleaseNativeWindow(_nativeWindow);
        _nativeWindow = 0;
    }

    public static void OnPause()
    {
        CrashReporter.MarkCleanBackground(AndroidPaths.LogDir, true);
        _paused = true;
        AndroidLog.Info(CpuAffinity.StopDvfsBoost());
        _boostDelayedDone = false;
        _audio?.Pause();
        SaveNow();
        AndroidLog.Info("Paused.");
    }

    public static void OnResume()
    {
        CrashReporter.MarkCleanBackground(AndroidPaths.LogDir, false);
        _audio?.Resume();
        if (_surfaceReady)
        {
            _paused = false;
            _boostDelayedDone = false;
            if (System.Environment.GetEnvironmentVariable("MM3_CPU_BOOST") == "1")
            {
                AndroidLog.Info(CpuAffinity.StartDvfsBoost());
            }
        }

        AndroidLog.Info("Resumed.");
    }

    public static void SaveNow()
    {
        try
        {
            if (_gameStarted)
            {
                Game.FlushSave();
                if (MetalMax3.Roguelike.RoguelikeRuntime.IsDedicatedSaveSession && !Program.IsInBattleNow &&
                    SaveSlots.SaveStateToPath(MetalMax3.Roguelike.RoguelikeRuntime.RunResumeStatePath, out _))
                {
                    MetalMax3.Roguelike.RoguelikeRuntime.WriteRunResumeJson();
                }
            }
        }
        catch (Exception e)
        {
            AndroidLog.Error("Save failed", e);
        }
    }

    public static void Shutdown()
    {
        PerfRecorder.Stop();
        _paused = true;
        AndroidLog.Info(CpuAffinity.StopDvfsBoost());
        _running = false;
        // 退出清理: 先销毁 dswan 句柄并摘掉聊天/事件回调, 再拆 RmlUi, 避免网络线程回调整已销毁的 UI。
        StopWanQuietly("shutdown");
        AndroidUi.Shutdown();
        SaveNow();
        Video.FrameFinished -= OnFrameFinished;
        Sound.SamplesReady -= OnSamplesReady;
        _audio?.Dispose();
        _audio = null;
        try
        {
            if (_gameStarted)
            {
                Game.Quit();
            }
        }
        catch (Exception e)
        {
            AndroidLog.Error("Quit failed", e);
        }

        OnSurfaceDestroyed();
        if (!AndroidCrashHandler.FatalOccurred)
        {
            CrashReporter.ClearActiveSentinel(AndroidPaths.LogDir);
        }
        AndroidLog.Info("Shutdown complete.");
    }

    // ------------------------------------------------------------- frames

    private static volatile bool _parked;
    private static long _frameCount;
    private static long _presentCount;
    private static long _lastPresentedFrame;
    private static readonly AutoResetEvent _frameAvailable = new(false);
    private static volatile bool _screenshotPending;
    private static long _lastPerfMs;

    /// <summary>Latest emulated frame, kept so the CPU-2D experiment can read the same snapshot the shader reads.</summary>
    private static VideoFrame? _lastFrame;
    private static long _lastPerfSubmits;
    private static long _lastPerfPresents;
    private static volatile float _lastFps;

    // F9 性能录制器（Android 通过 diag broadcast --es perf start|stop|toggle 驱动）。
    private static long _perfLastFrameTs;
    private static int _perfLastGc0;
    private static int _perfLastGc1;
    private static int _perfLastGc2;

    public static void StartPerfRecording()
    {
        _perfLastFrameTs = 0;
        _perfLastGc0 = GC.CollectionCount(0);
        _perfLastGc1 = GC.CollectionCount(1);
        _perfLastGc2 = GC.CollectionCount(2);
        PerfRecorder.Start();
        AndroidLog.Info($"perf-recorder: start dir={PerfRecorder.OutputDirectory}");
    }

    public static void StopPerfRecording()
    {
        PerfRecorder.Stop();
        AndroidLog.Info($"perf-recorder: stop saved={PerfRecorder.LastReportPath ?? "(none)"}");
    }

    private static volatile bool _frozen;

    /// <summary>
    /// Diagnostics: park emulation while keeping the presenter alive, and force the shader passes to re-run on every
    /// present. That yields a frozen, repeatable GPU benchmark scene - cross-scene numbers are not comparable (the
    /// same build measured 66 ms and 140 ms in different scenes).
    /// </summary>
    /// <summary>
    /// 鎶婃湰杞皟璇曟湡闂村彲鑳芥墦寮€鐨勫紑鍏冲叏閮ㄥ浣嶏紙娓叉煋闃舵鍏虫柇 / 渲染调试位?/ 强制重绘 / 模拟丢包 / FIFO 褰曞埗锛夈€?
    /// 方便在?调过参之后?涓€閿洖鍒板嚭鍘傜姸鎬侊紝閬垮厤鎶婅皟璇曠姸鎬佸綋鎴?bug銆?
    /// </summary>
    public static void ResetDebugSwitches()
    {
        NDSRenderer.FrameRenderer.DebugSkipMask = 0;
        // bit3(8) = 混合 2D 骞抽潰蹇€熻矾寰勶紝鐜板湪鏄粯璁ゅ紑鍚殑浼樺寲锛屽浣嶆椂淇濈暀瀹冦€?
        NDSRenderer.FrameRenderer.DebugFlags = 8u;
        NDSRenderer.FrameRenderer.DebugForceRender = false;
        NTRModern.Wireless.UdpWirelessLink.SimulatedLossPercent = 0;
        _frozen = false;

        if (NTRModern.FifoWireTap.IsRecording)
        {
        NTRModern.FifoWireTap.Stop();
        }

        s_fifoTapRecording = false;
        AndroidLog.Info("diag: debug switches reset (skip=0 flags=0 forceRender=false loss=0 freeze=false tap=stopped)");
    }

    /// <summary>
    /// 诊断:把一帧合成?WM 命令从?ARM9 渚у杩?IPC FIFO，用来验证?IPC 钩子 鈫?WM 解码器?整条链路。?
    /// 鍙啓 FIFO锛屼笉纰版父鎴忛€昏緫锛堥厤鍚?--ez wanwm 浣跨敤锛夈€?
    /// </summary>
    /// <summary>瑙ｉ櫎妯℃嫙绾跨▼鐨勬牳缁戝畾锛圓/B 瀵圭収鐢級銆?/summary>
    public static string ClearCpuAffinity()
    {
        string report = CpuAffinity.Clear();
        AndroidLog.Info(report);
        return report;
    }

    private static long _benchStartTicks;
    private static long _benchStartCycles;
    private static int _benchSeconds;

    /// <summary>
    /// 模拟吞吐基准：关掉渲染，测量"姣忕湡瀹炵妯℃嫙浜嗗灏?ARM9 周期"銆?
    /// <para>
    /// 这个指标直接反映模拟器核心的速度，不受帧 pacing銆佸満鏅鏉傚害銆佹覆鏌撹礋杞藉奖鍝嶏紝
    /// 鏄仛鎬ц兘浼樺寲鏃跺敮涓€鍙潬鐨勫鐓х粍锛坒ps 在本机会因降频抖动?2 倍以上）。?
    /// </para>
    /// </summary>
    public static void StartEmulationBenchmark(int seconds)
    {
        if (seconds <= 0)
        {
            return;
        }

        NDSRenderer.FrameRenderer.DebugSkipMask |= 15;   // 关掉 2D 鎵弿/Blit/hooks/clear
        _benchSeconds = seconds;
        _benchStartCycles = NTRModern.ARM9.Scheduler.Cycles;
        _benchStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        AndroidLog.Info($"emubench: start ({seconds}s, rendering skipped)");
    }

    /// <summary>鍦ㄥ抚鍥炶皟閲屾鏌ユ槸鍚﹀埌鐐癸紱鍒扮偣鎵撳嵃鍚炲悙骞剁粨鏉熴€?/summary>
    private static void PollEmulationBenchmark()
    {
        if (_benchSeconds <= 0)
        {
            return;
        }

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double elapsed = (now - _benchStartTicks) / (double)System.Diagnostics.Stopwatch.Frequency;
        if (elapsed < _benchSeconds)
        {
            return;
        }

        long cycles = NTRModern.ARM9.Scheduler.Cycles - _benchStartCycles;
        double perSecond = cycles / elapsed;
        double realTime = perSecond / 67027964.0;   // DS 鐨?67.03MHz

        AndroidLog.Info($"emubench: {cycles} cycles in {elapsed:F2}s = {perSecond / 1e6:F1}M cycles/s " +
                        $"({realTime:F2}x real-time)");
        _benchSeconds = 0;
    }
    /// <summary>把模拟线程钉到大核（由?MainActivity 鍦ㄦ父鎴忓惎鍔ㄥ悗璋冪敤锛屽彲閲嶅璋冪敤锛夈€?/summary>
    public static string ApplyCpuAffinity()
    {
        string report = CpuAffinity.Apply();
        AndroidLog.Info(report);
        return report;
    }
    /// <summary>诊断:鎵富瀛樻壘鐤戜技 WMStatus銆?/summary>
    public static void DumpWmStatusCandidates()
    {
        byte[] ram = NTRModern.WanHooks.MainRam;
        var (count, report) = WmStatusScan.Scan(ram);
        AndroidLog.Info($"wm: status scan hits={count} {report}");
        AndroidLog.Info("wm: peek " + WmStatusScan.Peek(ram, 0x0227AE74u, 16));
        var (nearCount, nearReport) = WmStatusScan.ScanRange(ram, 0x0227AE40u, 0x400);
        AndroidLog.Info($"wm: singleton window hits={nearCount} {nearReport}");
        AndroidLog.Info("wm: peek " + WmStatusScan.Peek(ram, 0x0227AF20u, 8));
    }

    public static void InjectSyntheticWmFrame()
    {
        var frame = NTRModern.Wireless.Mm3WirelessProtocol.Encode(
            0x12, 0x11223344, 0x55667788, 0x99AABBCC, 0xDDEEFF00, 0x03);

        foreach (uint word in frame)
        {
            NTRModern.WanHooks.SendFromArm9(word);
        }

        AndroidLog.Info($"wan: injected synthetic WM frame ({frame.Length} words) into ARM9 FIFO");
    }
    /// <summary>诊断/UI:调整音量与静音（立即应用到音频输出）。?/summary>
    public static void SetAudio(int volume, bool muted)
    {
        Settings.Volume = Math.Clamp(volume, 0, 100);
        Settings.Muted = muted;
        _audio?.SetVolume(Settings.Volume, Settings.Muted);
        AndroidLog.Info($"audio: settings volume={Settings.Volume} muted={Settings.Muted}");
    }

    public static void SetFrozen(bool frozen)
    {
        _frozen = frozen;
        NDSRenderer.FrameRenderer.DebugForceRender = frozen;
        AndroidLog.Info($"diag: freeze={frozen}");
    }

    private static long _submitTicks;
    private static long _framesMeasured;
    private static long _lastFrameFinishTicks;
    private static long _intervalTicks;
    private static long _lastArm9Cycles;
    private static long _lastArm7Cycles;
    private static long _bgCopyTicks;
    private static long _bgCopyFrames;

    private static double TakeBgCopyTiming()
    {
        long frames = Interlocked.Exchange(ref _bgCopyFrames, 0);
        long ticks = Interlocked.Exchange(ref _bgCopyTicks, 0);
        double freq = System.Diagnostics.Stopwatch.Frequency / 1000.0;
        return frames == 0 ? 0 : ticks / freq / frames;
    }

    /// <summary>Accumulates the cost of the emulation thread's per-frame Submit (packing + object-line scan).</summary>
    private static void RecordSubmitTiming(long submitStart)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        Interlocked.Add(ref _submitTicks, now - submitStart);
        if (_lastFrameFinishTicks != 0)
        {
            Interlocked.Add(ref _intervalTicks, now - _lastFrameFinishTicks);
        }

        _lastFrameFinishTicks = now;
        Interlocked.Increment(ref _framesMeasured);
    }

    /// <summary>Diagnostics: average Submit cost and average frame interval since the last call.</summary>
    public static (double SubmitMs, double IntervalMs, long Frames) TakeSubmitTiming()
    {
        long frames = Interlocked.Exchange(ref _framesMeasured, 0);
        long submit = Interlocked.Exchange(ref _submitTicks, 0);
        long interval = Interlocked.Exchange(ref _intervalTicks, 0);
        double freq = System.Diagnostics.Stopwatch.Frequency / 1000.0;
        return frames == 0
            ? (0, 0, 0)
            : (submit / freq / frames, interval / freq / Math.Max(1, frames), frames);
    }
    private static readonly uint[] _cpu2d = new uint[256 * 192 * 2];
    private static long _cpu2dTicks;
    private static int _cpu2dFrames;
    private static long _cpu2dLastLog;
    private static int _cpu2dDropped;
    private static int _cpu2dSlotWaits;
    private static double _cpu2dLastAvgMs;
    private static int _cpu2dLastSecFrames;
    private static readonly ManualResetEventSlim _cpu2dDone = new(true);

    // ---- 鑷姩椋炶璁板綍浠紙姣忓抚闂撮殧鐩存柟鍥?+ 鍗￠】灏栧嘲 + 3D SwapFps + GC/RSS + 杈撳叆鐘舵€侊級 ----
    private const int DtRingCap = 128;
    private static readonly double[] _gameDtRing = new double[DtRingCap];
    private static int _gameDtCount;
    private static long _lastGameFrameTs;
    private static bool _paceDiagLogged;
    private static int _gameSpike22;
    private static int _gameSpike33;
    private static readonly double[] _presDtRing = new double[DtRingCap];
    private static int _presDtCount;
    private static long _lastPresFrameTs;
    private static int _presSpike22;
    private static int _presSpike33;
    private static long _lastSwapCount;
    private static int _lastGc0;
    private static int _lastGc1;
    private static int _lastGc2;
    private static int _heldButtonsMask;
    private static long _lastCpuFreqReadMs;
    private static string _lastCpuFreqText = "n/a";
    private static int _memDiagTick;

    private static string FormatProcMemoryDiag()
    {
        try
        {
            long vmPeakKb = 0, vmSizeKb = 0, vmRssKb = 0, vmDataKb = 0, threads = 0;
            foreach (var line in System.IO.File.ReadLines("/proc/self/status"))
            {
                if (line.StartsWith("VmPeak:", StringComparison.Ordinal)) vmPeakKb = ParseStatusKb(line);
                else if (line.StartsWith("VmSize:", StringComparison.Ordinal)) vmSizeKb = ParseStatusKb(line);
                else if (line.StartsWith("VmRSS:", StringComparison.Ordinal)) vmRssKb = ParseStatusKb(line);
                else if (line.StartsWith("VmData:", StringComparison.Ordinal)) vmDataKb = ParseStatusKb(line);
                else if (line.StartsWith("Threads:", StringComparison.Ordinal)) threads = ParseStatusKb(line);
            }

            int mapsCount = 0, dmCount = 0, rwxCount = 0, rxCount = 0;
            long rwxBytes = 0, rxBytes = 0, anonBytes = 0, kgslBytes = 0;
            var bigMaps = new System.Collections.Generic.List<(long Size, string Label)>();
            foreach (var line in System.IO.File.ReadLines("/proc/self/maps"))
            {
                mapsCount++;
                int dash = line.IndexOf('-');
                int space = line.IndexOf(' ', dash + 1);
                if (dash <= 0 || space <= dash) continue;
                if (!ulong.TryParse(line.AsSpan(0, dash), System.Globalization.NumberStyles.HexNumber, null, out ulong start) ||
                    !ulong.TryParse(line.AsSpan(dash + 1, space - dash - 1), System.Globalization.NumberStyles.HexNumber, null, out ulong end) ||
                    end <= start)
                {
                    continue;
                }
                long size = (long)(end - start);
                if (size >= 128L * 1024 * 1024)
                {
                    int lastSpace = line.LastIndexOf(' ');
                    string label = lastSpace > 0 ? line[(lastSpace + 1)..].Trim() : "[anon]";
                    if (label.Length > 44) label = label[^44..];
                    bigMaps.Add((size, label));
                }
                int permsEnd = line.IndexOf(' ', space + 1);
                if (permsEnd <= space + 1) continue;
                var perms = line.AsSpan(space + 1, permsEnd - space - 1);
                if (line.Contains("doublemapper", StringComparison.Ordinal)) dmCount++;
                if (perms.Contains("rwx", StringComparison.Ordinal)) { rwxCount++; rwxBytes += size; }
                else if (perms.Contains("r-x", StringComparison.Ordinal)) { rxCount++; rxBytes += size; }
                if (line.Contains("kgsl", StringComparison.Ordinal) || line.Contains("dmabuf", StringComparison.Ordinal) || line.Contains("ashmem", StringComparison.Ordinal))
                {
                    kgslBytes += size;
                }
                else if (perms.SequenceEqual("rw-p") && line.TrimEnd().EndsWith(" 0", StringComparison.Ordinal))
                {
                    anonBytes += size;
                }
            }

            long jitM = System.Runtime.JitInfo.GetCompiledMethodCount();
            long jitIlKb = System.Runtime.JitInfo.GetCompiledILBytes() / 1024;
            bigMaps.Sort((a, b) => b.Size.CompareTo(a.Size));
            var bigBuilder = new System.Text.StringBuilder("big=");
            int bigShown = 0;
            foreach (var (bigSize, bigLabel) in bigMaps)
            {
                if (bigShown++ > 0) bigBuilder.Append('|');
                bigBuilder.Append(bigSize / (1024 * 1024)).Append("MB:").Append(bigLabel);
                if (bigShown >= 5) break;
            }
            return $"vmPeak={vmPeakKb / 1024}MB vmSize={vmSizeKb / 1024}MB rss={vmRssKb / 1024}MB vmData={vmDataKb / 1024}MB thr={threads} " +
                   $"maps={mapsCount} dm={dmCount} rwx={rwxCount}({rwxBytes / (1024 * 1024)}MB) rx={rxCount}({rxBytes / (1024 * 1024)}MB) " +
                   $"anon={anonBytes / (1024 * 1024)}MB kgsl={kgslBytes / (1024 * 1024)}MB jitM={jitM} jitIL={jitIlKb}KB {FormatLimitDiag()} {bigBuilder}";
        }
        catch (Exception ex)
        {
            return $"rss={ReadRssMb()}MB diagErr={ex.GetType().Name}";
        }
    }

    private static long ParseStatusKb(string line)
    {
        int colon = line.IndexOf(':');
        if (colon < 0) return 0;
        var span = line.AsSpan(colon + 1).Trim();
        int sp = span.IndexOf(' ');
        if (sp > 0) span = span[..sp];
        return long.TryParse(span, out long val) ? val : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RLimit
    {
        public ulong Cur;
        public ulong Max;
    }

    [DllImport("libc", EntryPoint = "sysconf")]
    private static extern long Sysconf(int name);

    [DllImport("libc", EntryPoint = "getrlimit")]
    private static extern int Getrlimit(int resource, out RLimit limit);

    private static string FormatLimitDiag()
    {
        try
        {
            long pages = Sysconf(98);   // bionic _SC_PHYS_PAGES
            long pageSize = Sysconf(40); // bionic _SC_PAGE_SIZE
            string fsize = "?";
            string asLimit = "?";
            if (Getrlimit(1, out RLimit rf) == 0) fsize = (rf.Cur / (1024 * 1024)).ToString();
            if (Getrlimit(9, out RLimit ra) == 0) asLimit = (ra.Cur / (1024 * 1024)).ToString();
            return $"physMB={pages * pageSize / (1024 * 1024)} fsizeMB={fsize} asMB={asLimit}";
        }
        catch (Exception ex)
        {
            return $"limitsErr={ex.GetType().Name}";
        }
    }

    private static long _lastGameSpikeLogTs;
    private static long _lastPresSpikeLogTs;

    private static void RecordFrameInterval(long nowTs, ref long lastTs, double[] ring, ref int count, ref int spike22, ref int spike33, string kind)
    {
        if (lastTs != 0)
        {
            double dtMs = (nowTs - lastTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (dtMs > 0.0 && dtMs < 5000.0)
            {
                int idx = Interlocked.Increment(ref count) - 1;
                if (idx < DtRingCap) ring[idx] = dtMs;
                if (dtMs > 22.0) Interlocked.Increment(ref spike22);
                if (dtMs > 33.0) Interlocked.Increment(ref spike33);
                if (dtMs > 50.0 && _gameStarted)
                {
                    ref long lastLogTs = ref kind == "game" ? ref _lastGameSpikeLogTs : ref _lastPresSpikeLogTs;
                    long prevLogTs = Volatile.Read(ref lastLogTs);
                    long minInterval = System.Diagnostics.Stopwatch.Frequency / 4;
                    if (prevLogTs == 0 || nowTs - prevLogTs >= minInterval)
                    {
                        Volatile.Write(ref lastLogTs, nowTs);
                        AndroidLog.Telemetry(
                            $"spike({kind}): dt={dtMs:F1}ms polys={NDSRenderer.FrameRenderer.SubmitPolygons} " +
                            $"lay={NDSRenderer.FrameRenderer.SubmitLayoutsCount} stL={NDSRenderer.FrameRenderer.SubmitLockWaitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} " +
                            $"gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} " +
                            $"in=0x{Volatile.Read(ref _heldButtonsMask):X4} arm9=0x{LibRecomp.ARM9.Recomp.LastPC:X8}");
                    }
                }
            }
        }
        lastTs = nowTs;
    }

    private static string SummarizeDtRing(double[] ring, ref int count, ref int spike22, ref int spike33)
    {
        int n = Math.Min(Interlocked.Exchange(ref count, 0), DtRingCap);
        int s22 = Interlocked.Exchange(ref spike22, 0);
        int s33 = Interlocked.Exchange(ref spike33, 0);
        if (n <= 0) return "0/0/0(0,0)";
        Span<double> tmp = stackalloc double[n];
        ring.AsSpan(0, n).CopyTo(tmp);
        tmp.Sort();
        double min = tmp[0];
        double p95 = tmp[(int)((n - 1) * 0.95)];
        double max = tmp[n - 1];
        return $"{min:F1}/{p95:F1}/{max:F1}({s22},{s33})";
    }

    internal static int ReadRssMbValue()
    {
        try
        {
            string[] parts = File.ReadAllText("/proc/self/statm").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && long.TryParse(parts[1], out long pages))
            {
                return (int)(pages * 4 / 1024);
            }
        }
        catch { }
        return 0;
    }

    private static string ReadRssMb()
    {
        int mb = ReadRssMbValue();
        return mb > 0 ? mb.ToString() : "?";
    }

    private static string ReadCpuFreqs(long nowMs)
    {
        if (nowMs - _lastCpuFreqReadMs < 5000) return _lastCpuFreqText;
        _lastCpuFreqReadMs = nowMs;
        static string ReadMhz(int cpu)
        {
            try
            {
                string raw = File.ReadAllText($"/sys/devices/system/cpu/cpu{cpu}/cpufreq/scaling_cur_freq").Trim();
                return long.TryParse(raw, out long khz) ? $"{khz / 1000}" : "?";
            }
            catch { return "?"; }
        }
        _lastCpuFreqText = $"c7={ReadMhz(7)}/c6={ReadMhz(6)}/c5={ReadMhz(5)}/c4={ReadMhz(4)}MHz";
        return _lastCpuFreqText;
    }
    private static readonly object _cpu2dLock = new();
    private static readonly System.Threading.AutoResetEvent _cpu2dSignal = new(false);
    private static VideoFrame? _cpu2dPending;
    // R10: dedicated reusable snapshot for mm3-cpu2d (double-buffered 2D snapshot). The live
    // Video.Frame keeps being written by the emulation thread while cpu2d reads this copy.
    private static VideoFrame? _cpu2dSnapshot;
    private static long _cpu2dPendingSeq;
    private static long _cpu2dSubmitSeq;
    private static long _cpu2dCompletedSeq;
    private static long _lastFrameSeq;
    // R11 hidden-cost instrumentation (stats only): snapshot copy, wait-for-previous-cpu2d, and
    // PresentLoop skips caused by completedSeq < _lastFrameSeq.
    private static long _c2dCopyTicks, _c2dWaitTicks;
    private static int _c2dCopyCount, _c2dWaitCount;
    private static int _presentC2dSkips;
    private static Thread? _cpu2dWorker;
    // 鍚堟垚绾跨▼鍏堝啓鏅€氭墭绠℃暟缁勶紙瀹屽叏鍛戒腑 L1/L2锛夛紝鏁村抚瀹屾垚鍚庝竴娆℃€ц繛缁嫹鍒?staging 槽位。?
    private static readonly uint[] _cpu2dScratch =
        new uint[NTRModern.CpuScanline.BgPlaneWidth * NTRModern.CpuScanline.BgPlaneHeight];

    /// <summary>鎸夐渶鍚姩 CPU 2D 合成线程（§?.8锛夈€?/summary>
    private static void EnsureCpu2dWorker()
    {
        if (!_running || _cpu2dWorker is { IsAlive: true })
        {
            return;
        }
        _cpu2dWorker = new Thread(Cpu2dWorkerLoop) { IsBackground = true, Name = "mm3-cpu2d" };
        _cpu2dWorker.Start();
    }

    /// <summary>鐙珛鍚堟垚绾跨▼:鍙栨渶鏂板彂甯冪殑甯с€佸崟绾跨▼椤哄簭鍚堟垚鍙屽紩鎿庯紙閬垮厤 CpuScanline 闈欐€佺紦瀛樼珵鎬侊級銆佺粺璁¤€楁椂銆?/summary>
    private static void Cpu2dWorkerLoop()
    {
        SetNativeThreadName("mm3-cpu2d");
        // 钉到大核 [4,5]（与 ARM9 鐨勭嫭浜牳蹇冮殧绂伙級锛岄伩鍏嶅皬鏍?20ms+ 拖慢 2D 合成。?
        AndroidLog.Info(CpuAffinity.Apply(raisePriority: false));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
        while (_running)
        {
            _cpu2dSignal.WaitOne(100);
            if (!_running)
            {
                break;
            }
            VideoFrame? frame;
            long jobSeq;
            lock (_cpu2dLock)
            {
                frame = _cpu2dPending;
                jobSeq = _cpu2dPendingSeq;
                _cpu2dPending = null;
            }
            if (frame is null)
            {
                _cpu2dDone.Set();
                continue;
            }
            var renderer = _renderer;
            if (renderer is null)
            {
                _cpu2dDone.Set();
                Thread.Sleep(1);
                continue;
            }

            bool doneSignaled = false;
            try
            {
                int slot = -1;
                while (_running && !renderer.TryAcquireBgPlaneSlot(out slot))
                {
                    Interlocked.Increment(ref _cpu2dSlotWaits);
                    Thread.Sleep(1);
                }
                if (!_running)
                {
                    break;
                }

                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                // 椤哄簭鍚堟垚鍙屽紩鎿庡埌鎵樼鏁扮粍锛堝畬鍏ㄥ懡涓?L1/L2 涓旀棤闈欐€佺紦瀛樼珵鎬侊級锛屾暣甯у畬鎴愬悗涓€娆℃€ц繛缁嫹鍏ョ┖闂?staging 槽位。?
                NTRModern.CpuScanline.ComposeBgPlanes(frame, _cpu2dScratch);
                Span<uint> target = renderer.GetBgPlaneSlotSpan(slot);
                if (target.Length < _cpu2dScratch.Length)
                {
                    Thread.Sleep(1);
                    continue;
                }

                _cpu2dScratch.AsSpan().CopyTo(target);
                renderer.PublishBgPlaneSlot(slot);
                // R10: mark the frame's 2D planes ready only after publish so PresentLoop never
                // pairs this frame's 3D with the previous frame's bg planes.
                Interlocked.Exchange(ref _cpu2dCompletedSeq, jobSeq);

                long jobElapsed = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                _cpu2dTicks += jobElapsed;
                _cpu2dFrames++;

                // Release ARM9 & PresentLoop BEFORE calling ADPF Binder IPC so a slow Power HAL
                // round-trip can never hold _cpu2dDone unset and stall both threads in lockstep.
                _cpu2dDone.Set();
                doneSignaled = true;

                // R11 ADPF: report actual cpu2d work for this job (non-blocking best effort).
                try
                {
                    AndroidAdpf.ReportCpu2dWork(jobElapsed * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                }
                catch
                {
                }
            }
            finally
            {
                if (!doneSignaled)
                {
                    _cpu2dDone.Set();
                }
            }
            long now = System.Environment.TickCount64;
            if (now - _cpu2dLastLog >= 1000 && _cpu2dFrames > 0)
            {
                double ms = _cpu2dTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / _cpu2dFrames;
                _cpu2dLastAvgMs = ms;
                _cpu2dLastSecFrames = _cpu2dFrames;
                var kinds = NTRModern.CpuScanline.LastKinds;
                var disp = NTRModern.CpuScanline.LastDispControl;
                AndroidLog.Info($"cpu2d(thread): {ms:F2} ms/frame ({_cpu2dFrames} frames, both engines) " +
                                $"dispA=0x{disp[0]:X2} dispB=0x{disp[1]:X2} " +
                                $"kindsA={kinds[0]}/{kinds[1]}/{kinds[2]}/{kinds[3]} " +
                                $"kindsB={kinds[4]}/{kinds[5]}/{kinds[6]}/{kinds[7]} (1=text 2=affine 3=ext 4=large 5=3D)");
                if (NTRModern.CpuScanline.LastLineFallbacks > 0)
                {
                    AndroidLog.Warn($"cpu2d: {NTRModern.CpuScanline.LastLineFallbacks} 琛?层没有?CPU 结果，已回落 VRAM");
                }
                _cpu2dTicks = 0;
                _cpu2dFrames = 0;
                _cpu2dLastLog = now;
            }
        }
        }
        finally
        {
            _cpu2dDone.Set();
        }
    }

    private static void OnFrameFinished(VideoFrame frame)
    {
        // Kept for the CPU-scanline 2D experiment (needs the same per-line register/VRAM snapshot the shader reads).
        _lastFrame = frame;
        long frameSeq = Interlocked.Increment(ref _cpu2dSubmitSeq);
        if (!_paceDiagLogged)
        {
            _paceDiagLogged = true;
            AndroidLog.Info(
                $"pace-diag: paced={NTRModern.Video.PacerActive} speedMul={NTRModern.Video.PacerSpeedMultiplier:0.00} " +
                $"budgetScale={NTRModern.Video.CpuBudgetScale:0.00} frameCycles={NTRModern.Video.FrameCycleBudget} " +
                $"cyclesPerSec={NTRModern.Video.HardwareCyclesPerSecond} scaledCps={NTRModern.Video.ScaledCyclesPerSecond} " +
                $"targetMs={NTRModern.Video.PacerTargetMs:F2} " +
                $"pacerWaitMs={NTRModern.GeometryDebug.LastPacerWaitMs:F2}");
        }

        PollEmulationBenchmark();

        // WAN 联机 (dswan): 每帧驱动心跳/收发/重传, 与 PC 的 FrameFinished → WanMultiplayer.Poll() 同位置。
        // Poll() 内部吞掉一切异常 (含缺库时 DllNotFound → 启动阶段就被 Start 捕获), 不会拖垮模拟线程。
        WanMultiplayer.Poll();

        // 金手指每帧即时生效（与桌面 Program.cs FrameFinished 同位置）：
        // - 内置金手指标志位（面板勾选 → AndroidSettings.CheatFlags，持久化到 android.ini 的 cheats.flags）：
        //   RAM 类由 Cheats.ApplyFrame 写主存；ARM9 代码补丁类写 WanHooks.ActiveCheatFlags 供重编译 ARM9 分支读取。
        // - 自定义金手指（文件驱动 / AR 码）：CustomCheats.Apply 内部按半秒节流热重载。
        // 两套引擎在联机激活（WanMultiplayer.IsActive）时都会自动停用：ActiveCheatFlags 清零、自定义码整体跳过。
        Cheats.ApplyFrame((CheatFlags)Settings.CheatFlags, WanMultiplayer.IsActive);
        CustomCheats.Apply();
        ApplyLiveExperimentalSettings();

        // 狗座位每帧复核：车上没人（或只剩摩托）时狗自动回到步行（与桌面 FrameFinished 钩子同位置）。
        MetalMax3.Experimental.VehicleDogSeat.Update();

        // 战斗调试每帧复核：把设置同步给 ARM9 钩子，联机中强制关闭（与桌面 Program.cs FrameFinished 同位置）。
        MetalMax3.Experimental.BattleDebug.BattleDebugOptions.ApplyLiveSettings(
            Settings.EnemyHpOverride, Settings.EnemyDamageMultiplier, WanMultiplayer.IsActive);

        // Frozen benchmark scene: hold emulation while the presenter keeps timing the shader passes.
        while (_frozen && _running)
        {
            Thread.Sleep(4);
        }

        // Android can destroy the surface at any time. Park the emulation thread here instead of blocking the
        // UI thread on a renderer that is being torn down (same idea as the desktop pause path).
        if (_paused)
        {
            _parked = true;
            while (_paused && _running)
            {
                Thread.Sleep(4);
            }

            _parked = false;
        }

        // Never spawn mm3-cpu2d or reset _cpu2dDone while paused or tearing down the surface:
        // if _running is false, a newly spawned worker exits before _cpu2dDone.Reset() and ARM9 deadlocks forever.
        if (!_running || !_surfaceReady || _paused)
        {
            return;
        }

        // 搂7.3 绗?2 步（仅测时）:寮€鍏虫墦寮€鏃跺湪妯℃嫙绾跨▼涓婅窇涓€娆?CPU 鍚堟垚锛岄噺瀹冨拰妯℃嫙骞惰鏃剁殑鐪熷疄鎴愭湰銆?
        // 涓嶆帴娓叉煋璺緞锛堢敾闈粛鐢?GPU 鍑猴級锛屽彧缁熻鑰楁椂銆?
        // 鍙湁 debugFlags bit3 鐪熸鐢ㄥ钩闈㈡椂鎵嶉渶瑕?CPU 鍚堟垚锛岄伩鍏嶇櫧鐑т竴涓嚎绋嬨€?
        // R10 double-buffered 2D snapshot: wait ONLY for the PREVIOUS cpu2d job before reusing
        // the single snapshot buffer. In steady state it already finished during the last frame
        // interval, so this wait is ~0; ARM9 no longer waits for the CURRENT frame's cpu2d.
        // If the surface is being torn down, never touch the snapshot while the worker reads it.
        bool cpu2dWanted = NDSRenderer.FrameRenderer.UseCpuComposition && (NDSRenderer.FrameRenderer.DebugFlags & 8u) != 0;
        if (cpu2dWanted && _cpu2dWorker is not null)
        {
            if (_surfaceReady)
            {
                // R11 instrumentation: measure the actual blocking time of waiting for the
                // PREVIOUS cpu2d job (expected ~0 in steady state).
                long c2dWaitStart = System.Diagnostics.Stopwatch.GetTimestamp();
                while (!_cpu2dDone.Wait(250))
                {
                    if (!_running || !_surfaceReady || _paused || _cpu2dWorker is not { IsAlive: true })
                    {
                        _cpu2dDone.Set();
                        cpu2dWanted = false;
                        break;
                    }
                }
                long c2dWaitTicks = System.Diagnostics.Stopwatch.GetTimestamp() - c2dWaitStart;
                Interlocked.Add(ref _c2dWaitTicks, c2dWaitTicks);
                Interlocked.Increment(ref _c2dWaitCount);
            }
            else
            {
                cpu2dWanted = false;
            }
        }
        if (cpu2dWanted && _running && _surfaceReady && !_paused)
        {
            // 鍦ㄧ嫭绔嬪ぇ鏍哥嚎绋嬩笂涓?Submit 骞惰鍚堟垚 2D BG 骞抽潰锛屼絾鍦?OnFrameFinished 杩斿洖鍓嶇瓑寰呭畬鎴愶細
            // 1) 閬垮厤 VideoFrame 鍗曚緥琚笅涓€甯ф壂鎻忕嚎杈瑰啓杈硅瀵艰嚧婊氬姩鎾曡/榛戝潡锛?
            // 2) 淇濊瘉 2D BG 平面与逐像素精确版逐点对比（纯?3D Hw3D 涓ユ牸鍚屽抚鍙戝竷锛岄浂涓㈠抚銆?
            EnsureCpu2dWorker();
            // Copy the live frame into the dedicated snapshot (no per-frame allocations once warm).
            // Video.Frame can now be overwritten by the next emulated frame while cpu2d composes
            // this snapshot on its own thread.
            var snapshot = _cpu2dSnapshot ??= new VideoFrame();
            // R11 instrumentation: measure the double-buffer snapshot copy cost on the ARM9 thread.
            long c2dCopyStart = System.Diagnostics.Stopwatch.GetTimestamp();
            snapshot.CopySnapshotFrom(frame);
            long c2dCopyTicks = System.Diagnostics.Stopwatch.GetTimestamp() - c2dCopyStart;
            Interlocked.Add(ref _c2dCopyTicks, c2dCopyTicks);
            Interlocked.Increment(ref _c2dCopyCount);
            lock (_cpu2dLock)
            {
                if (_cpu2dPending is not null)
                {
                    Interlocked.Increment(ref _cpu2dDropped);
                }
                _cpu2dPending = snapshot;
                _cpu2dPendingSeq = frameSeq;
                _cpu2dDone.Reset();
            }

            _cpu2dSignal.Set();
        }
        var renderer = _renderer;
        if (renderer is null || !_surfaceReady)
        {
            return;
        }

        try
        {
            long submitStart = System.Diagnostics.Stopwatch.GetTimestamp();
            _rendererBusy = true;
            Margins.Clear();
            Margins.Width = Settings.MarginWidth;
            if (Margins.Width > 0)
            {
                PopulateWidescreenBackgroundMargins(frame, Margins);
            }
            bool inBattleNow = Program.IsInBattleNow;
            bool reloadBattle3D = BattleBackdropPack.OnFrame(inBattleNow, Margins.Width, FrameRenderer.LastFrameHasFarBackground);
            FrameRenderer.MarginBackdropEnabled = !BattleBackdropPack.Enabled;
            NTRModern.GeometryDebug.HideFarBackground = false;
            if (inBattleNow != s_prevBattleForHd)
            {
                s_prevBattleForHd = inBattleNow;
                s_hashHdDone = false;
                ResetFieldHdAndroid();
                if (!inBattleNow)
                {
                    // 离开战斗时清掉上一场的高清加载状态，避免性能小窗显示过期信息。
                    HdStatusOverlay.Clear();
                }
                if (BattleBackdropPack.Enabled || FieldBackdropPack.Enabled)
                {
                    renderer.SetHdTextures(Array.Empty<FrameRenderer.HdTexture>());
                }
            }
            if (reloadBattle3D)
            {
                s_hashHdDone = false;
                ResetFieldHdAndroid();
                if (BattleBackdropPack.Enabled && BattleBackdropPack.HasHashManifest)
                {
                    renderer.SetHdTextures(Array.Empty<FrameRenderer.HdTexture>());
                }
                else
                {
                    ApplyBattle3DTexturesAndroid(renderer);
                }
            }
            var pendingHd = Interlocked.Exchange(ref s_pendingHdTextures, null);
            if (pendingHd is not null)
            {
                renderer.SetHdTextures(pendingHd);
            }
            if (BattleBackdropPack.Enabled && BattleBackdropPack.HasHashManifest
                && inBattleNow && !s_hashHdDone && FrameRenderer.LastFrameHasFarBackground)
            {
                if (TryBeginBattleHashHdLoadAndroid(frame))
                {
                    s_hashHdDone = true;
                }
            }
            else if (!inBattleNow && FieldBackdropPack.Enabled && FieldBackdropPack.HasHashManifest)
            {
                FieldHdOnFrameAndroid(frame, renderer);
            }
            int engineBWordOffset = (VideoFrame.WordsPerLine - 4) / 2;
            UpdateBattleHudReveal();
            UpdateBattleTransition(frame, engineBWordOffset);
            renderer.Submit(frame, EffectiveSizing(), Margins, 0, null, ViewOptions(),
                MetalMax3.Experimental.EnemyHp.TakeOverlay(inBattleNow, Settings.EnemyHpScope, Settings.EnemyHpStyle),
                battleEffect: MetalMax3.Experimental.BattleEffects.NextFrame(inBattleNow),
                battleBar: MetalMax3.Experimental.BattleCommandBar.Snapshot());
            // R10: NO wait for this frame's cpu2d here. Submit returns immediately; the snapshot
            // copy + cpu2d run in parallel with the next emulated frame. submitMs no longer
            // includes the ~7-10ms _cpu2dDone.Wait(50).
            RecordSubmitTiming(submitStart);
            RecordFrameInterval(submitStart, ref _lastGameFrameTs, _gameDtRing, ref _gameDtCount, ref _gameSpike22, ref _gameSpike33, "game");
            Volatile.Write(ref _lastFrameSeq, frameSeq);
            Interlocked.Increment(ref _frameCount);
            _frameAvailable.Set();
                if (PerfRecorder.IsRecording)
                {
                    long perfNow = System.Diagnostics.Stopwatch.GetTimestamp();
                    double perfDtMs = _perfLastFrameTs == 0 || (perfNow - _perfLastFrameTs) > System.Diagnostics.Stopwatch.Frequency * 2
                        ? 16.6667
                        : (perfNow - _perfLastFrameTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    _perfLastFrameTs = perfNow;
                int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
                PerfRecorder.OnFrame(frameSeq, perfDtMs,
                    (perfNow - submitStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
                    gc0 - _perfLastGc0, gc1 - _perfLastGc1, gc2 - _perfLastGc2);
                _perfLastGc0 = gc0;
                _perfLastGc1 = gc1;
                _perfLastGc2 = gc2;
            }
            // R11 ADPF: report actual ARM9 frame interval (target 33.43ms = 67.03M cycles/s).
            try
            {
                AndroidAdpf.ReportArm9Frame();
            }
            catch
            {
            }
        }
        catch (Exception e)
        {
            AndroidLog.Error("Submit failed", e);
        }
        finally
        {
            _rendererBusy = false;
        }
    }

    private static void WaitForInit(int timeoutMs)
    {
        long deadline = System.Environment.TickCount64 + timeoutMs;
        while (_initializing && System.Environment.TickCount64 < deadline)
        {
            Thread.Sleep(5);
        }
    }

    private static void WaitForParked(int timeoutMs)    {
        long deadline = System.Environment.TickCount64 + timeoutMs;
        while (_rendererBusy && System.Environment.TickCount64 < deadline)
        {
            Thread.Sleep(2);
        }

        _ = _parked;
    }

    private static void StartPresentLoop()
    {
        if (_presentThread is not null)
        {
            return;
        }

        _running = true;
        _presentThread = new Thread(PresentLoop) { IsBackground = true, Name = "mm3-present" };
        _presentThread.Start();
    }

    private static void PresentLoop()
    {
        SetNativeThreadName("mm3-present");
        try { _ = prctl(PR_SET_TIMERSLACK, 1, 0, 0, 0); } catch { }
        ApplyCpuAffinity();
        long lastPresentTs = 0;
        long nextPresentDeadline = System.Diagnostics.Stopwatch.GetTimestamp();
        double recentGameFps = 0;
        long nextAffinityAuditTs = 0;
        while (_running && _surfaceReady)
        {
            PollInput();

            if (_paused)
            {
                // 暂停/未开始时模拟线程停在 OnFrameFinished 里, 改由 presenter 线程维持 dswan 心跳与聊天/事件排空。
                WanPollIdle();
                // 暂停时 PresentLoop 不会走到下面的 AndroidUi.Update, 槽位动作队列也要在这里排空,
                // 否则暂停状态下点即时存档会一直没反应。SaveSlot 内部会临时放行游戏线程再恢复暂停。
                AndroidUi.DrainPendingSlotActions();
                AndroidUi.DrainPendingRoguelikeActions();
                TickRoguelike();
                Thread.Sleep(16);
                continue;
            }

            var renderer = _renderer;
            if (renderer is null)
            {
                Thread.Sleep(16);
                continue;
            }

            // 无新游戏帧时：若 UI 鎵撳紑鎴栧皻鏈繘娓告垙锛屽皢绾?UI 鍛堢幇闄愰鍒?~60Hz（避免?700+ FPS 绌鸿浆寮曞彂鍙戠儹闄嶉涓庢牳7屏蔽）；
            // 鑻?UI 也未打开，则等待新帧信号（?00ms 鍏滃簳鍒锋柊锛夈€?
            long submittedNow = Interlocked.Read(ref _frameCount);
            long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
            // R11: guarantee mm3-present stays on CPU4 in both 1X and 4X runs. On 4X launches the
            // inherited mask can transiently exclude CPU4 (allowed=0x6A) and the initial Apply
            // falls back to little CPU1; re-widen + re-pin once per second until it sticks.
            if (nowTs >= nextAffinityAuditTs)
            {
                // Devices without ADPF (e.g. Xiaomi Pad 5 / Android 13 MIUI Auto CpuSet) can
                // evict ARM9 onto an unboosted 825MHz Prime core; audit every 200ms there so
                // it snaps back quickly while keeping 1s audit cadence on ADPF devices.
                long auditInterval = AndroidAdpf.IsArm9SessionActive
                    ? System.Diagnostics.Stopwatch.Frequency
                    : System.Diagnostics.Stopwatch.Frequency / 5;
                nextAffinityAuditTs = nowTs + auditInterval;
                bool wasPinned = CpuAffinity.PresentPinnedToCpu4;
                bool pinnedNow = CpuAffinity.RetryPinPresentToCpu4();
                if (pinnedNow && !wasPinned)
                {
                    AndroidLog.Info("present-repin: mm3-present pinned to CPU4 (1s affinity audit)");
                }

                // R11: re-assert ARM9 on CPU7/CPU6 once per second (transient allowed masks can
                // leave it on the fallback [4,5,6] at launch).
                CpuAffinity.RetryPinArm9ToBestCore();
                CpuAffinity.RetryPinArm7SameCore();
                // R17: only cpu2d is audited onto prime CPU7; ARM7 back on CPU5.
                CpuAffinity.RetryPinCpu2dToCpu7();
            }
            bool hasNewGameFrame = submittedNow != _lastPresentedFrame;
            bool uiActive = !_gameStarted || AndroidUi.IsUiOpen;
            double sinceLastPresent = lastPresentTs == 0
                ? 1000.0
                : (nowTs - lastPresentTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            // R10: when a new 3D frame has been submitted but its 2D bg planes are not published
            // yet, do NOT call Present (the packed _frame already holds the new 3D; presenting
            // now would pair it with the previous frame's bg planes). ARM9 keeps running; we
            // simply retry 1ms later. In practice cpu2d finishes well within one frame.
            if (hasNewGameFrame
                && NDSRenderer.FrameRenderer.UseCpuComposition
                && (NDSRenderer.FrameRenderer.DebugFlags & 8u) != 0
                && _cpu2dWorker is { IsAlive: true }
                && Interlocked.Read(ref _cpu2dCompletedSeq) < Volatile.Read(ref _lastFrameSeq))
            {
                Interlocked.Increment(ref _presentC2dSkips);
                _frameAvailable.WaitOne(1);
                continue;
            }
            bool interpActive = NDSRenderer.FrameRenderer.InterpolationEnabled;
            int targetHz = Math.Clamp(TargetDisplayRefreshHz, 60, 120);
            long targetFrameTicks = Math.Max(1L, System.Diagnostics.Stopwatch.Frequency / targetHz);
            double targetIntervalMs = 1000.0 / targetHz;
            bool inGameInterp = interpActive && !uiActive;
            bool canBlendNow = interpActive && renderer.WouldInterpolateNow();
            bool interpDue = canBlendNow && sinceLastPresent >= targetIntervalMs * 0.85;
            bool staticDue = inGameInterp && sinceLastPresent >= targetIntervalMs;
            bool newFrameDue = hasNewGameFrame && (!inGameInterp || canBlendNow || sinceLastPresent >= targetIntervalMs * 0.85);
            // Redraw on blended/new frames or periodic cadence so 120Hz interpolated output stays smooth.
            NDSRenderer.FrameRenderer.ForceRedrawPresent = inGameInterp && !hasNewGameFrame && (canBlendNow || sinceLastPresent >= targetIntervalMs);
            bool needPresent = newFrameDue ||
                               _screenshotPending ||
                               NDSRenderer.FrameRenderer.DebugForceRender ||
                               interpDue || staticDue ||
                               (uiActive ? sinceLastPresent >= 16 : sinceLastPresent >= 100);
            if (!needPresent)
            {
                int waitMs = interpActive && !uiActive
                    ? (int)Math.Clamp(targetIntervalMs - sinceLastPresent, 1.0, 4.0)
                    : (uiActive ? (int)Math.Clamp(16.0 - sinceLastPresent, 1.0, 16.0) : 16);
                _frameAvailable.WaitOne(waitMs);
                continue;
            }

            try
            {
                _lastPresentedFrame = submittedNow;
                lastPresentTs = nowTs;
                renderer.Present(_width, _height);
                MetalMax3.Ui.GameDialogs.UpdateUi(renderer.MainScreenBounds, renderer.SubScreenBounds);
                MetalMax3.Ui.BitmapOverlay.Flush();
                UpdateOverlayLayoutDetection(renderer);
                TickAutoSave();
                NDSRenderer.FrameRenderer.ForceRedrawPresent = false;
                if (hasNewGameFrame)
                {
                    RecordFrameInterval(System.Diagnostics.Stopwatch.GetTimestamp(), ref _lastPresFrameTs, _presDtRing, ref _presDtCount, ref _presSpike22, ref _presSpike33, "pres");
                }

                if (_screenshotPending)
                {
                    _screenshotPending = false;
                    SaveRendererScreenshot(renderer);
                }
                // Telemetry once per second (time based, not present based: a stalled loop must still report).
                // gameFps = 妯℃嫙鍣ㄩ€昏緫甯х巼锛沝isplayFps = GPU 实际新帧渲染率；presentFps = swapchain 鎻愪氦鐜囥€?
                ++_presentCount;
                long now = System.Environment.TickCount64;
                if (_lastPerfMs != 0 && now - _lastPerfMs >= 1000)
                {
                    long submits = Interlocked.Read(ref _frameCount);
                    long presents = _presentCount;
                    double dt = (now - _lastPerfMs) / 1000.0;
                    double gameFps = (submits - _lastPerfSubmits) / dt;
                    double presentFps = (presents - _lastPerfPresents) / dt;
                    recentGameFps = gameFps;
                    double frameMs = gameFps > 0.01 ? 1000.0 / gameFps : 0.0;
                    (double submitMs, double intervalMs, long measured) = TakeSubmitTiming();
                    double bgCopyMs = TakeBgCopyTiming();
                    renderer.TakeGpuWaitStats(out double gpuAvg, out double gpuP95, out int gpuFrames);
                    double displayFps = gpuFrames / dt;
                    renderer.TakeFast2DStats(out long fast2dFrames, out long drawFrameFrames);
                    double fast2dPercent = drawFrameFrames > 0 ? fast2dFrames * 100.0 / drawFrameFrames : 0;
                    renderer.TakeHw3DStats(out long hw3dFrames, out long hw3dDrawFrames, out double hw3dPackMs);
                    double hw3dPercent = drawFrameFrames > 0 ? hw3dFrames * 100.0 / drawFrameFrames : 0;
                    renderer.TakeHwCompStats(out long hwCompFrames);
                    double hwCompPercent = drawFrameFrames > 0 ? hwCompFrames * 100.0 / drawFrameFrames : 0;
                    long framesDelta = submits - _lastPerfSubmits;
                    NTRModern.HostTuning.TakeSchedulerTicks(out long handoffTicks, out long eventTicks);
                    NTRModern.HostTuning.TakeExecTicks(out long arm9Ticks, out long arm7Ticks);
                    NTRModern.HostTuning.TakeSyncStats(out long arm9SyncsRaw, out long arm7SyncsRaw, out long arm9HaltRaw, out long arm7HaltRaw);
                    NTRModern.HostTuning.ReadCycles(out long arm9CyclesTotal, out long arm7CyclesTotal);
                    long captureTicks = NTRModern.HostTuning.TakeCaptureTicks();
                    double perFrameDivisor = framesDelta > 0 ? framesDelta : 1;
                    double simHandoffMs = handoffTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / perFrameDivisor;
                    double simEventsMs = eventTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / perFrameDivisor;
                    double simCaptureMs = captureTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / perFrameDivisor;
                    double simExecMs = Math.Max(0, frameMs - submitMs - simHandoffMs - simEventsMs - simCaptureMs);
                    double arm9ExecMs = arm9Ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / perFrameDivisor;
                    double arm7ExecMs = arm7Ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / perFrameDivisor;
                    double simEventsNetMs = Math.Max(0, simEventsMs - simCaptureMs - submitMs);
                    double simSwitchMs = Math.Max(0, frameMs - (arm9ExecMs + arm7ExecMs + simEventsNetMs + simCaptureMs + submitMs));
                    long arm9CycleDelta = Math.Max(0, arm9CyclesTotal - _lastArm9Cycles);
                    long arm7CycleDelta = Math.Max(0, arm7CyclesTotal - _lastArm7Cycles);
                    _lastArm9Cycles = arm9CyclesTotal;
                    _lastArm7Cycles = arm7CyclesTotal;
                    double arm9SyncsPerFrame = arm9SyncsRaw / perFrameDivisor;
                    double arm7SyncsPerFrame = arm7SyncsRaw / perFrameDivisor;
                    double arm9CyclesPerFrame = arm9CycleDelta / perFrameDivisor;
                    double arm7CyclesPerFrame = arm7CycleDelta / perFrameDivisor;
                    double arm9HaltPerFrame = arm9HaltRaw / perFrameDivisor;
                    double arm7HaltPerFrame = arm7HaltRaw / perFrameDivisor;
                    (_lastPerfMs, _lastPerfSubmits, _lastPerfPresents) = (now, submits, presents);
                    // 显示真实呈现到屏幕的帧率：开启 120FPS 插值时取 min(displayFps, presentFps)，避免掉帧时虚高。
                    _lastFps = (float)(_gameStarted
                        ? (NDSRenderer.FrameRenderer.InterpolationEnabled && displayFps > 0.5
                            ? Math.Min(displayFps, presentFps)
                            : Math.Min(gameFps, presentFps))
                        : presentFps);
                    AndroidLog.Info($"perf: gameFps={gameFps:F1} displayFps={displayFps:F1} presentFps={presentFps:F1} frameMs={frameMs:F1} " +
                                    $"gpuWaitMs={NDSRenderer.FrameRenderer.LastWaitGpuMs:F1} " +
                                    $"presentCallMs={NDSRenderer.FrameRenderer.LastPresentCallMs:F1} " +
                                    $"presentMs={NDSRenderer.FrameRenderer.LastPresentMs:F1} " +
                                    $"presParts(acq={NDSRenderer.FrameRenderer.LastTryAcquireMs:F1},prep={NDSRenderer.FrameRenderer.LastPrepareMs:F1},up={NDSRenderer.FrameRenderer.LastUploadMs:F1},rsh={NDSRenderer.FrameRenderer.LastShaderMs:F1},rf={NDSRenderer.FrameRenderer.LastRenderFrameMs:F1}) " +
                                    $"rfWait={NDSRenderer.FrameRenderer.LastRenderWaitFenceMs:F1} upParts(lock={NDSRenderer.FrameRenderer.LastUploadLockMs:F1},c1={NDSRenderer.FrameRenderer.LastUploadCopy1Ms:F1},c2={NDSRenderer.FrameRenderer.LastUploadCopy2Ms:F1},crc={NDSRenderer.FrameRenderer.LastUploadCrcMs:F1},cmd={NDSRenderer.FrameRenderer.LastUploadCmdMs:F1},kb={NDSRenderer.FrameRenderer.LastUploadBytes / 1024}) " +
                                    $"gx(mix={NDSRenderer.FrameRenderer.GxDebugLastBlended},poly={NDSRenderer.FrameRenderer.GxDebugLastPolygonCount},ent={NDSRenderer.FrameRenderer.GxDebugLastEntryCount},a={NDSRenderer.FrameRenderer.GxDebugLastAlpha:F2},build={NDSRenderer.FrameRenderer.GxDebugLastBuildMs:F1},replay={NDSRenderer.FrameRenderer.GxDebugLastReplayMs:F1},write={NDSRenderer.FrameRenderer.GxDebugLastWriteMs:F1}) " +
                                    $"dbg(interp={NDSRenderer.FrameRenderer.DbgInterp},early={renderer.DbgEarlyReused},tryup={NDSRenderer.FrameRenderer.DbgTryUpload},gxup={NDSRenderer.FrameRenderer.DbgGxUploadedPath},wok={NDSRenderer.FrameRenderer.DbgWriteOk},wend={NDSRenderer.FrameRenderer.DbgWriteEnd},wcap={NDSRenderer.FrameRenderer.DbgWriteCap},ran={renderer.DbgLastRanShader},skip={NDSRenderer.FrameRenderer.DbgSkipEverything},mb={NDSRenderer.FrameRenderer.DbgMainBlend},mgb={NDSRenderer.FrameRenderer.DbgMarginBlend},rm={NDSRenderer.FrameRenderer.DbgRealMain},rmg={NDSRenderer.FrameRenderer.DbgRealMargin}) " +
                                    $"gxstate({renderer.DescribeGxState()}) " +
                                    $"{NDSRenderer.FrameRenderer.GxPerfReport()} " +
                                    $"sortMs={NDSRenderer.FrameRenderer.SubmitSortTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} polys={NDSRenderer.FrameRenderer.SubmitPolygons} " +
                                    $"st1={NDSRenderer.FrameRenderer.SubmitLinesTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} " +
                                    $"st2={NDSRenderer.FrameRenderer.SubmitObjectLinesTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} " +
                                    $"st3={NDSRenderer.FrameRenderer.SubmitRestTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} " +
                                    $"stL={NDSRenderer.FrameRenderer.SubmitLockWaitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} " +
                                    $"st4={NDSRenderer.FrameRenderer.SubmitTailTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} cp={NDSRenderer.FrameRenderer.SubmitCopiesBytes / 1024}KB lay={NDSRenderer.FrameRenderer.SubmitLayoutsCount} " +
                                    $"submitMs={submitMs:F1} bgCopyMs={bgCopyMs:F2} intervalMs={intervalMs:F1} " +
                                    $"simHandoffMs={simHandoffMs:F1} simEventsMs={simEventsMs:F1} simCaptureMs={simCaptureMs:F1} simExecMs={simExecMs:F1} " +
                                    $"arm9ExecMs={arm9ExecMs:F1} arm7ExecMs={arm7ExecMs:F1} simEventsNetMs={simEventsNetMs:F1} simSwitchMs={simSwitchMs:F1} " +
                                    $"arm9Syncs={arm9SyncsPerFrame:F1} arm7Syncs={arm7SyncsPerFrame:F1} arm9Cycles={arm9CyclesPerFrame:F0} arm7Cycles={arm7CyclesPerFrame:F0} arm9Halt={arm9HaltPerFrame:F0} arm7Halt={arm7HaltPerFrame:F0} " +
                                    $"gpuAvg={gpuAvg:F1} gpuP95={gpuP95:F1} gpuFrames={gpuFrames} " +
                                    $"fast2d={fast2dPercent:F0}% " +
                                    $"hwcomp={hwCompPercent:F0}% " +
                                    $"hw3d={hw3dPercent:F0}% hw3dPackMs={hw3dPackMs:F2} " +
                                    $"hz={targetHz} vsync={renderer.PresentIsVsyncLocked} ui={uiActive} gi={inGameInterp} cb={canBlendNow} " +
                                    $"target={NDSRenderer.FrameRenderer.LastRenderTarget} " +
                                    $"frames={submits} presents={presents} " +
                                    $"handoffs={Interlocked.Read(ref Video.SyncHandOffs)} size={_width}x{_height} " +
                                    $"arm9=0x{LibRecomp.ARM9.Recomp.LastPC:X8} arm7=0x{LibRecomp.ARM7.Recomp.LastPC:X8}");
                    string handoffReport = NTRModern.HostTuning.TakeHandoffReport();
                    if (handoffReport.Length > 0)
                    {
                        AndroidLog.Info($"handoff-causes: {handoffReport}");
                    }
                    AndroidLog.Info($"hot-pc: {LibRecomp.HotPc.TakeReport()}");
                    long swapNow = NTRModern.GeometryDebug.SwapCount;
                    double swapFps = (swapNow - _lastSwapCount) / dt;
                    _lastSwapCount = swapNow;
                    int gc0 = GC.CollectionCount(0);
                    int gc1 = GC.CollectionCount(1);
                    int gc2 = GC.CollectionCount(2);
                    int dGc0 = gc0 - _lastGc0;
                    int dGc1 = gc1 - _lastGc1;
                    int dGc2 = gc2 - _lastGc2;
                    (_lastGc0, _lastGc1, _lastGc2) = (gc0, gc1, gc2);
                    renderer.TakeHw3DDiagStats(
                        out long atlasResets, out long atlasMisses,
                        out long yNegVerts, out long yOverVerts, out long wNonPosVerts,
                        out int mainPolys, out int marginPolys, out int winPasses);
                    string gDt = SummarizeDtRing(_gameDtRing, ref _gameDtCount, ref _gameSpike22, ref _gameSpike33);
                    string pDt = SummarizeDtRing(_presDtRing, ref _presDtCount, ref _presSpike22, ref _presSpike33);
                    int c2dDrop = Interlocked.Exchange(ref _cpu2dDropped, 0);
                    int c2dWait = Interlocked.Exchange(ref _cpu2dSlotWaits, 0);
                    int heldMask = Interlocked.Exchange(ref _heldButtonsMask, 0);
                    var kinds = NTRModern.CpuScanline.LastKinds;
                    var disp = NTRModern.CpuScanline.LastDispControl;
                    long audUr = 0, audDr = 0;
                    int audBuf = 0;
                    _audio?.TakeStats(out audUr, out audDr, out audBuf);
                    long c2dCopyTicks = Interlocked.Exchange(ref _c2dCopyTicks, 0);
                    int c2dCopyN = Interlocked.Exchange(ref _c2dCopyCount, 0);
                    long c2dWaitTicks = Interlocked.Exchange(ref _c2dWaitTicks, 0);
                    int c2dWaitN = Interlocked.Exchange(ref _c2dWaitCount, 0);
                    int c2dSkips = Interlocked.Exchange(ref _presentC2dSkips, 0);
                    double c2dCopyAvgMs = c2dCopyN > 0
                        ? c2dCopyTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / c2dCopyN
                        : 0.0;
                    double c2dWaitAvgMs = c2dWaitN > 0
                        ? c2dWaitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / c2dWaitN
                        : 0.0;
                    AndroidLog.Telemetry(
                        $"flight: gameFps={gameFps:F1} swapFps={swapFps:F1} dispFps={displayFps:F1} presFps={presentFps:F1} " +
                        $"pacerWaitMs={NTRModern.GeometryDebug.LastPacerWaitMs:F1} gDt={gDt} pDt={pDt} " +
                        $"arm9Ms={arm9ExecMs:F1} arm7Ms={arm7ExecMs:F1} evMs={simEventsNetMs:F1} swMs={simSwitchMs:F1} " +
                        $"subMs={submitMs:F1} stL={NDSRenderer.FrameRenderer.SubmitLockWaitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} presMs={NDSRenderer.FrameRenderer.LastPresentMs:F1} " +
                        $"a9Sync={arm9SyncsPerFrame:F0} a9Cyc={arm9CyclesPerFrame:F0} a9Halt={arm9HaltPerFrame:F0} a9Cpu={NTRModern.SystemClock.LastArm9Cpu} " +
                        $"cpu2d={_cpu2dLastAvgMs:F2}ms({_cpu2dLastSecFrames}f,drop={c2dDrop},wait={c2dWait}) " +
                        $"aud(ur={audUr},dr={audDr},buf={audBuf}) " +
                        $"c2dpipe(copyMs={c2dCopyAvgMs:F2},copyN={c2dCopyN},waitMs={c2dWaitAvgMs:F2},waitN={c2dWaitN},skips={c2dSkips}) {AndroidAdpf.Stats()} " +
                        $"polys={mainPolys}+{marginPolys}(wp={winPasses}) lay={NDSRenderer.FrameRenderer.SubmitLayoutsCount} cp={NDSRenderer.FrameRenderer.SubmitCopiesBytes / 1024}KB " +
                        $"hw3dDiag(rst={atlasResets},miss={atlasMisses},yNeg={yNegVerts},yOver={yOverVerts},wBad={wNonPosVerts}) " +
                        $"bg(dA=0x{disp[0]:X2},dB=0x{disp[1]:X2},kA={kinds[0]}{kinds[1]}{kinds[2]}{kinds[3]},kB={kinds[4]}{kinds[5]}{kinds[6]}{kinds[7]}) " +
                        $"gc={dGc0}/{dGc1}/{dGc2} mem={GC.GetTotalMemory(false) / (1024 * 1024)}MB rss={ReadRssMb()}MB " +
                        $"in=0x{heldMask:X4} {ReadCpuFreqs(now)}",
                        flush: true);
                    if ((++_memDiagTick % 15) == 0)
                    {
                        AndroidLog.Telemetry($"mem-diag: {FormatProcMemoryDiag()}", flush: true);
                    }
                }
                else if (_lastPerfMs == 0)
                {
                    (_lastPerfMs, _lastPerfSubmits, _lastPerfPresents) =
                        (now, Interlocked.Read(ref _frameCount), _presentCount);
                }

                // RmlUi updates every presented frame (it drives animations and input repeat).
                AndroidUi.Update(_lastFps, Interlocked.Read(ref _frameCount), _gameStarted);
                // Layout diagnostics run on this (the presenter) thread: they walk the RmlUi element tree, which must
                // not be touched from other threads. No-op unless explicitly enabled.
                AndroidUi.TickLayoutDump();

                // PC-equivalent sub-ms deadline pacing for non-vsync-locked (Mailbox/Immediate) 120Hz presentation.
                bool softPace = inGameInterp && !renderer.PresentIsVsyncLocked;
                if (softPace)
                {
                    nextPresentDeadline += targetFrameTicks;
                    long paceNow = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (paceNow > nextPresentDeadline + targetFrameTicks * 2)
                    {
                        nextPresentDeadline = paceNow;
                    }
                    else
                    {
                        while (true)
                        {
                            long remainTicks = nextPresentDeadline - System.Diagnostics.Stopwatch.GetTimestamp();
                            if (remainTicks <= 0)
                            {
                                break;
                            }

                            if (remainTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency > 1.5)
                            {
                                Thread.Sleep(1);
                            }
                            else
                            {
                                Thread.SpinWait(64);
                            }
                        }
                    }
                }
                else
                {
                    nextPresentDeadline = System.Diagnostics.Stopwatch.GetTimestamp();
                }
            }
            catch (Exception e)
            {
                AndroidLog.Error("Present failed", e);
                Thread.Sleep(100);
            }
        }
    }

    private static void PollInput()
    {
        Buttons buttons = AndroidGamepad.Sample();
        var pad = VirtualPad;
        if (pad is not null && pad.Visibility == ViewStates.Visible)
        {
            buttons |= pad.HeldButtons;
        }

        // Visibility of the on-screen pad is owned by MainActivity's UI-thread poller (a View must not be touched
        // from this thread, and it also has to hide while the RmlUi UI is open).
        if (WanNativeBattleDriver.ShouldBlockUserInput)
        {
            Keypad.Pressed = 0;
            return;
        }

        if (MetalMax3.Ui.GameDialogs.RouteButtons(buttons, suspended: _paused))
        {
            Keypad.Pressed = 0;
            return;
        }

        Keypad.Pressed = buttons | MetalMax3.Roguelike.RoguelikeRuntime.GetSyntheticButtons();
        if (buttons != 0)
        {
            Interlocked.Or(ref _heldButtonsMask, (int)buttons);
        }
    }

    private static void OnSamplesReady(ReadOnlySpan<short> samples, int sampleRate)
    {
        if (_audio is null || _paused)
        {
            return;
        }

        _audio.Write(samples);
    }

    public static void EnsureAudio()
    {
        _audio ??= new AndroidAudioOut(Sound.SampleRate);
        _audio.SetVolume(Settings.Volume, Settings.Muted);
    }

    // ------------------------------------------------------------- config

    private static void PopulateWidescreenBackgroundMargins(VideoFrame frame, FrameMargins margins)
    {
        int engineWords = (VideoFrame.WordsPerLine - 4) / 2;
        var words = frame.Lines.AsSpan(96 * VideoFrame.WordsPerLine, engineWords);
        uint dispcnt = words[0];
        if ((dispcnt & 0x30000u) != 0x10000u) return;
        if ((dispcnt & 0x100u) == 0) return;

        ushort bg0Cnt = (ushort)(words[2] & 0xFFFFu);
        uint bg0Priority = bg0Cnt & 3u;
        uint bgMode = dispcnt & 7u;
        uint screenBaseStep = ((dispcnt >> 27) & 7u) * 0x10000u;

        int cols = Math.Min(margins.ColumnsShown, FrameMargins.ColumnsPerSide);
        for (int bg = 1; bg <= 3; bg++)
        {
            if ((dispcnt & (0x100u << bg)) == 0) continue;
            bool isText = bgMode == 0 || (bgMode == 1 && bg <= 2) || (bgMode == 2 && bg == 1);
            if (!isText) continue;

            uint bgCnt = (bg % 2 == 0) ? (words[2 + (bg / 2)] & 0xFFFFu) : (words[2 + (bg / 2)] >> 16);
            if ((bgCnt & 3u) < bg0Priority) continue;

            uint screenBaseBlock = (bgCnt >> 8) & 0x1Fu;
            uint mapBaseAddr = 0x06000000u + screenBaseStep + (screenBaseBlock * 0x800u);

            uint hv = words[4 + bg];
            int hofs = (int)(hv & 0x3FFu);
            int vofs = (int)((hv >> 16) & 0x3FFu);
            int sizeMode = (int)((bgCnt >> 14) & 3u);
            int wTiles = (sizeMode & 1) != 0 ? 64 : 32;
            int hTiles = (sizeMode & 2) != 0 ? 64 : 32;

            uint TileOffset(int tx, int ty)
            {
                int block = (tx >= 32 ? 1 : 0) + (ty >= 32 ? ((sizeMode & 1) != 0 ? 2 : 1) : 0);
                return (uint)((block * 0x800) + (((ty & 31) * 32 + (tx & 31)) * 2));
            }

            static int WrapMod(int value, int modulus)
            {
                int remainder = value % modulus;
                return remainder < 0 ? remainder + modulus : remainder;
            }

            int firstTile = hofs >> 3;
            for (int c = 0; c < cols; c++)
            {
                int leftTx = WrapMod(firstTile - c, wTiles);
                int rightTx = WrapMod(firstTile + 32 + c, wTiles);
                var leftSpan = margins.Supply(0, bg, -c);
                var rightSpan = margins.Supply(0, bg, 32 + c);
                for (int r = 0; r < leftSpan.Length; r++)
                {
                    int ty = ((vofs >> 3) + r) % hTiles;
                    leftSpan[r] = NTRModern.ARM9.Memory.Read16(mapBaseAddr + TileOffset(leftTx, ty));
                    rightSpan[r] = NTRModern.ARM9.Memory.Read16(mapBaseAddr + TileOffset(rightTx, ty));
                }
            }
        }
    }

    private static ScreenSizing EffectiveSizing() => Settings.Layout switch
    {
        1 => ScreenSizing.TopOnly,
        2 => ScreenSizing.BottomOnly,
        3 => ScreenSizing.Auto,
        4 => Settings.SwapScreens ? ScreenSizing.HorizontalSwapped : ScreenSizing.Horizontal,
        5 => Settings.SwapScreens ? ScreenSizing.CornerOverlaySwapped : ScreenSizing.CornerOverlay,
        6 => Settings.SwapScreens ? ScreenSizing.CustomSwapped : ScreenSizing.Custom,
        _ => ScreenSizing.Even,
    };

    private static void LoadOverlayLayouts()
    {
        try
        {
            using var stream = typeof(AndroidHost).Assembly.GetManifestResourceStream("overlay_layouts.txt");
            if (stream is null)
            {
                s_overlayLayouts = new OverlayLayoutStore();
                AndroidLog.Warn("overlay: embedded overlay_layouts.txt not found");
                return;
            }
            using var reader = new StreamReader(stream);
            string text = reader.ReadToEnd();
            s_overlayLayouts = OverlayLayoutStore.Load(text);
            AndroidLog.Info($"overlay: loaded {s_overlayLayouts.Presets.Count} layout presets from APK");
        }
        catch (Exception ex)
        {
            s_overlayLayouts = new OverlayLayoutStore();
            AndroidLog.Warn($"overlay: failed to load overlay_layouts.txt: {ex.Message}");
        }
    }

    public static void OnPipPreferOutsideChanged(bool oldEnabled, bool newEnabled)
    {
        if (!newEnabled)
        {
            s_overlayActivePreset = -1;
            _renderer?.CancelOverlayScreenshot();
        }
        else if (!oldEnabled)
        {
            // 开启「叠加视口位置优化」后立即清零检测节流并重测，确保不用重启即刻生效。
            s_overlayActivePreset = -1;
            s_overlayNextDetectTicks = 0;
            _renderer?.CancelOverlayScreenshot();
        }
    }

    public static OverlayLayout GetCustomScreenLayout() =>
        string.IsNullOrWhiteSpace(Settings.CustomScreenLayout)
            ? CustomScreenLayoutStore.MakeDefault(_width, _height, Settings.MarginWidth)
            : CustomScreenLayoutStore.Parse(Settings.CustomScreenLayout);

    public static OverlayLayout DefaultCustomScreenLayout() =>
        CustomScreenLayoutStore.MakeDefault(_width, _height, Settings.MarginWidth);

    public static void RequestEditCustomLayout()
    {
        if (Settings.Layout != 6) return;
        s_editingCustomLayout = GetCustomScreenLayout();
        _renderer?.SetDisplayOptions(EffectiveSizing(), ViewOptions());
        EditCustomLayoutRequested?.Invoke();
    }

    public static void UpdateCustomLayoutPreview(OverlayLayout layout)
    {
        s_editingCustomLayout = CustomScreenLayoutStore.Normalize(layout);
        _renderer?.SetDisplayOptions(EffectiveSizing(), ViewOptions());
    }

    public static void SaveCustomLayout(OverlayLayout layout)
    {
        var normalized = CustomScreenLayoutStore.Normalize(layout);
        Settings.CustomScreenLayout = CustomScreenLayoutStore.Serialize(normalized);
        s_editingCustomLayout = null;
        SaveAndApplySettings();
    }

    public static void CancelCustomLayoutEdit()
    {
        s_editingCustomLayout = null;
        _renderer?.SetDisplayOptions(EffectiveSizing(), ViewOptions());
    }

    private static void LogOverlayDiag(string msg)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (now >= s_overlayNextDiagTicks)
        {
            s_overlayNextDiagTicks = now + System.Diagnostics.Stopwatch.Frequency;
            AndroidLog.Telemetry(msg);
        }
    }

    private static void UpdateOverlayLayoutDetection(FrameRenderer renderer)
    {
        if (!Settings.PipPreferOutside)
        {
            if (s_overlayActivePreset != -1)
            {
                s_overlayActivePreset = -1;
                renderer.CancelOverlayScreenshot();
                renderer.SetDisplayOptions(EffectiveSizing(), ViewOptions());
            }
            return;
        }
        bool shouldDetect = OverlayLayoutPolicy.ShouldDetect(
            Settings.PipPreferOutside, AndroidUi.Ready, _gameStarted, _paused, s_editingCustomLayout.HasValue);
        if (!shouldDetect)
        {
            renderer.CancelOverlayScreenshot();
            LogOverlayDiag($"overlay-diag: skip shouldDetect=false presets={s_overlayLayouts.Presets.Count} layout={Settings.Layout} swap={Settings.SwapScreens} ui={AndroidUi.Ready} started={_gameStarted} paused={_paused} edit={s_editingCustomLayout.HasValue}");
            return;
        }
        var sizing = EffectiveSizing();
        if (s_overlayLayouts.Presets.Count == 0 || sizing != ScreenSizing.CornerOverlay)
        {
            renderer.CancelOverlayScreenshot();
            if (s_overlayActivePreset != -1)
            {
                s_overlayActivePreset = -1;
                renderer.SetDisplayOptions(sizing, ViewOptions());
            }
            LogOverlayDiag($"overlay-diag: skip presets={s_overlayLayouts.Presets.Count} sizing={sizing} layout={Settings.Layout} swap={Settings.SwapScreens}");
            return;
        }
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        Screenshot? shot = renderer.ConsumeOverlayScreenshot();
        if (now >= s_overlayNextDetectTicks)
        {
            s_overlayNextDetectTicks = now + OverlayDetectIntervalTicks;
            renderer.RequestOverlayScreenshot();
        }
        if (shot is null)
        {
            LogOverlayDiag($"overlay-diag: wait-shot presets={s_overlayLayouts.Presets.Count} active={s_overlayActivePreset}");
            return;
        }
        // PC 端 16 组叠加视口指纹是在 margin_width=43（16:9）下录制的；安卓若使用更宽边距（如 64），
        // 先裁去左右多余边距使 16x12 网格与录制端像素对齐，避免 err 虚高（如 15.86 > 10.0）导致无法命中。
        const int refMargin = 43;
        int curMargin = Math.Max(0, Settings.MarginWidth);
        int cropMarginX = curMargin > refMargin
            ? (int)Math.Round(shot.Width * ((curMargin - refMargin) / (double)(FrameRenderer.Width + 2 * curMargin)))
            : 0;
        byte[] fingerprint = OverlayFingerprint.Compute(shot, cropMarginX);
        int best = s_overlayLayouts.FindBest(fingerprint, out double error);
        int next = best >= 0 && error <= OverlayLayoutStore.MatchThreshold ? best : -1;
        LogOverlayDiag($"overlay-diag: presets={s_overlayLayouts.Presets.Count} shot={shot.Width}x{shot.Height} m={curMargin} cropX={cropMarginX} best={best} err={error:F2} thr={OverlayLayoutStore.MatchThreshold:F1} next={next} active={s_overlayActivePreset} battleSplit={Settings.BattleHudSplit && Program.IsInBattleNow}");
        if (next == s_overlayActivePreset)
        {
            return;
        }
        int previous = s_overlayActivePreset;
        s_overlayActivePreset = next;
        if (next >= 0)
        {
            AndroidLog.Info(previous >= 0
                ? $"overlay: switch #{previous + 1}->#{next + 1}/{s_overlayLayouts.Presets.Count} error={error:F2}"
                : $"overlay: matched #{next + 1}/{s_overlayLayouts.Presets.Count} error={error:F2}");
        }
        else if (previous >= 0)
        {
            AndroidLog.Info($"overlay: left #{previous + 1}, restoring normal PiP error={error:F2}");
        }
        renderer.SetDisplayOptions(EffectiveSizing(), ViewOptions());
    }

    private static ViewOptions ViewOptions()
    {
        var sizing = EffectiveSizing();
        bool inBattle = Program.IsInBattleNow;
        bool battleHudSplit = Settings.BattleHudSplit && inBattle;
        OverlayLayout? overlay = sizing is ScreenSizing.Custom or ScreenSizing.CustomSwapped
            ? (s_editingCustomLayout ?? GetCustomScreenLayout())
            : (sizing == ScreenSizing.CornerOverlay && !battleHudSplit
                ? OverlayLayoutPolicy.GetActiveLayout(
                    Settings.PipPreferOutside, false, default, s_overlayActivePreset, s_overlayLayouts.Presets)
                : null);
        return new(
            (PipCorner)Settings.PipCorner,
            Settings.PipPercent,
            (GraphicsFilter)Math.Clamp(Settings.Filter, 0, 12),
            Settings.PipPreferOutside,
            inBattle,
            Settings.BattleHudSplit,
            Settings.HorizontalSplit,
            Settings.HorizontalSmallPos,
            Math.Clamp(Settings.FilterStrength, 0, 100),
            (GraphicsFilter)Math.Clamp(Settings.BottomFilter, 0, 12),
            Math.Clamp(Settings.BottomFilterStrength, 0, 100),
            Math.Clamp(Settings.BattleTransitionMode, 0, 9),
            Math.Clamp(Settings.BattleTransitionStrength, 1, 100),
            overlay)
        {
            PipBorderWidth = Math.Clamp(Settings.PipBorderWidth, NDSRenderer.ViewOptions.MinPipBorderWidth, NDSRenderer.ViewOptions.MaxPipBorderWidth),
            NameTint = MetalMax3.Experimental.BattleActorHighlight.NameTint(
                Settings.BattleActorHighlight, Settings.ActorColor, Settings.ActorSpeed,
                Settings.ActorRed, Settings.ActorGreen, Settings.ActorBlue),
            // 安卓手机横屏视距远大于 PC 桌面，放大战斗拆分 HUD 卡片（1.65x ≈ +65% 高度）以提升可读性。
            BattleHudScale = 1.65f,
        };
    }

    /// <summary>Touch on the game surface: map to an NDS stylus position (plan 搂8.4).</summary>
    /// <summary>
    /// Touch on the game surface. The RmlUi layer gets first refusal (so menus, sliders and scrolling work with a
    /// finger); whatever it does not consume becomes NDS stylus input on the bottom screen.
    /// </summary>
    /// <param name="phase">0 = down, 1 = move, 2 = up/cancel.</param>
    private static float s_uiDownX;
    private static float s_uiDownY;
    private static float s_uiLastY;
    private static bool s_uiScrollActive;
    private static bool s_uiTouchOwned;

    public static void HandleGameTouch(float x, float y, int phase)
    {
        if (AndroidUi.Ready && AndroidUi.IsUiOpen)
        {
            float density = Math.Max(1.0f, _context?.Resources?.DisplayMetrics?.Density ?? 1.0f);
            float touchSlop = 14.0f * density;

            if (phase == 0)
            {
                s_uiDownX = x;
                s_uiDownY = y;
                s_uiLastY = y;
                s_uiScrollActive = false;
                s_uiTouchOwned = AndroidUi.Pointer(0, x, y);
                if (s_uiTouchOwned)
                {
                    return;
                }
            }
            else if (phase == 1 && s_uiTouchOwned)
            {
                float dx = x - s_uiDownX;
                float dy = y - s_uiDownY;
                float stepY = y - s_uiLastY;
                s_uiLastY = y;

                if (!s_uiScrollActive && MathF.Abs(dy) > touchSlop && MathF.Abs(dy) > MathF.Abs(dx) * 1.25f)
                {
                    s_uiScrollActive = true;
                    // Cancel the initial press so lifting the finger after scrolling never fires a click.
                    AndroidUi.Pointer(3, -10000f, -10000f);
                }

                if (s_uiScrollActive)
                {
                    if (MathF.Abs(stepY) > 0.5f)
                    {
                        AndroidUi.Scroll(-stepY / (24.0f * density));
                    }
                    return;
                }

                AndroidUi.Pointer(1, x, y);
                return;
            }
            else if (phase == 2 && s_uiTouchOwned)
            {
                bool wasScroll = s_uiScrollActive;
                s_uiScrollActive = false;
                s_uiTouchOwned = false;
                if (wasScroll)
                {
                    AndroidUi.Pointer(3, -10000f, -10000f);
                }
                else
                {
                    AndroidUi.Pointer(2, x, y);
                }
                TouchScreen.Release();
                return;
            }
        }
        else if (AndroidUi.Ready && AndroidUi.Pointer(phase, x, y))
        {
            if (phase == 2)
            {
                TouchScreen.Release();
            }

            return;
        }

        if (phase == 2)
        {
            TouchScreen.Release();
            return;
        }

        var renderer = _renderer;
        if (renderer is null || _width <= 0 || _height <= 0)
        {
            return;
        }

        if (renderer.TryFindPixel(x, y, _width, _height, out int px, out int py) && py is >= 192 and < 384)
        {
            TouchScreen.Touch(px, py - 192);
            AndroidLog.Info($"input: stylus ({px},{py - 192})");
        }
        else
        {
            TouchScreen.Release();
        }
    }

    /// <summary>诊断:璇诲洖鐫€鑹插櫒璁板綍鐨?BG 蹇€熻矾寰?vs 原路径差异?涓嶄竴鑷存牱鏈紙`--ez bgdump true`锛夈€?/summary>
    public static void DumpBgDiag()
    {
        var renderer = _renderer;
        if (renderer is null)
        {
            AndroidLog.Warn("bgdiag: 还没有渲染器");
            return;
        }

        int count = (int)renderer.ReadDiagWord(0);
        var text = new System.Text.StringBuilder($"bgdiag: count={count}");
        for (int i = 0; i < Math.Min(count, 8); i++)
        {
            int b = 1 + (i * 8);
            text.Append($"\n  #{i} w={renderer.ReadDiagWord(b)} line={renderer.ReadDiagWord(b + 1)} " +
                        $"e={renderer.ReadDiagWord(b + 2)} bg={renderer.ReadDiagWord(b + 3)} x={renderer.ReadDiagWord(b + 4)} " +
                        $"fast=0x{renderer.ReadDiagWord(b + 5):X4} slow=0x{renderer.ReadDiagWord(b + 6):X4} " +
                        $"kind={renderer.ReadDiagWord(b + 7)}");
        }

        AndroidLog.Info(text.ToString());
    }

    /// <summary>清空诊断记录。?/summary>
    public static void ClearBgDiag() => _renderer?.ClearDiag();
    /// <summary>
    /// 诊断:把已发布的?BG 骞抽潰涓庨€愬儚绱犵簿纭増閫愮偣瀵规瘮锛堢函 CPU 鑷瘮瀵癸級銆?
    /// `am broadcast -a io.github.mm3recomp.diag --ez cpudump true` 触发。?
    /// </summary>
    public static void DumpBgPlaneComparison()
    {
        VideoFrame? frame = _lastFrame;
        var renderer = _renderer;
        var planes = new uint[NTRModern.CpuScanline.BgPlaneWidth * NTRModern.CpuScanline.BgPlaneHeight];
        if (frame is null || renderer is null || !renderer.TryCopyLatestBgPlanes(planes))
        {
            AndroidLog.Warn("cpu2d: 还没有帧或平面（先开 --ez cpu2d true 并跑到游戏内）");
            return;
        }

        AndroidLog.Info(NTRModern.CpuScanline.ComparePlaneAgainstExact(frame, planes));
    }

    /// <summary>Diagnostics: dump the CPU compositor's per-line BG state (to explain painted=0).</summary>
    public static void DumpCpu2D()
    {
        VideoFrame? frame = _lastFrame;
        if (frame is null)
        {
            AndroidLog.Warn("cpu2d: no frame captured yet");
            return;
        }

        uint[] buffer = new uint[256 * 192];
        for (int engine = 0; engine < 2; engine++)
        {
            int painted = NTRModern.CpuScanline.Compose(frame, engine, buffer);
            AndroidLog.Info($"cpu2d-dump: engine {engine} painted={painted} " +
                            $"bgSlots={NTRModern.CpuScanline.LastEnabledBgs}");
            foreach (int line in new[] { 40, 96, 150 })
            {
                AndroidLog.Info("cpu2d-dump: " + NTRModern.CpuScanline.DumpLine(frame, engine, line));
            }
        }
    }

    /// <summary>Diagnostics: times the CPU scanline 2D compositor on the latest emulated frame.</summary>
    public static void BenchmarkCpu2D(int iterations)
    {
        VideoFrame? frame = _lastFrame;
        if (frame is null)
        {
            AndroidLog.Warn("cpu2d: no frame captured yet");
            return;
        }

        double ms = NTRModern.CpuScanline.Benchmark(frame, iterations);
        AndroidLog.Info($"cpu2d: {iterations} iters -> {ms:F2} ms per composed frame, " +
                        $"bgSlots={NTRModern.CpuScanline.LastEnabledBgs} painted={NTRModern.CpuScanline.LastPainted} checksum={NTRModern.CpuScanline.LastChecksum}");
    }

    /// <summary>
    /// Same probe but with emulation parked first: the emulation thread keeps writing the very arrays the compositor
    /// reads, so a running benchmark measures cache-line contention rather than real cost.
    /// </summary>
    public static void BenchmarkCpu2DPaused(int iterations)
    {
        VideoFrame? frame = _lastFrame;
        if (frame is null)
        {
            AndroidLog.Warn("cpu2d: no frame captured yet");
            return;
        }

        bool wasPaused = _paused;
        _paused = true;
        Thread.Sleep(150);   // let the emulation thread reach its park point

        try
        {
            double ms = NTRModern.CpuScanline.Benchmark(frame, iterations);
            AndroidLog.Info($"cpu2d(paused): {iterations} iters -> {ms:F2} ms per composed frame, " +
                            $"bgSlots={NTRModern.CpuScanline.LastEnabledBgs} painted={NTRModern.CpuScanline.LastPainted} checksum={NTRModern.CpuScanline.LastChecksum}");
        }
        finally
        {
            _paused = wasPaused;
        }
    }

    /// <summary>
    /// Diagnostics (adb broadcast): start a WAN session through WanMultiplayer/dswan.
    /// <c>hostAddress</c> = signalling server URL (blank → current WanServerUrl), <c>port</c> = UDP port (0 → WanUdpPort),
    /// <c>roomCode</c> = 6-char room code for the guest role (ignored for host).
    /// Example: `am broadcast -a io.github.mm3recomp.diag --ez wanhost true --es wanserver http://127.0.0.1:8787 --ei wanudp 8788`.
    /// </summary>
    /// <summary>鎶婃枃鏈斁杩涚郴缁熷壀璐存澘锛堟埧鍙蜂竴閿鍒讹級銆?/summary>
    public static bool CopyToClipboard(string text)
    {
        try
        {
            if (_context is null || string.IsNullOrEmpty(text))
            {
                return false;
            }

            var manager = (global::Android.Content.ClipboardManager?)_context.GetSystemService(global::Android.Content.Context.ClipboardService);
            var clip = global::Android.Content.ClipData.NewPlainText(new Java.Lang.String("MM3"), new Java.Lang.String(text));
            if (manager is not null) { manager.PrimaryClip = clip; }
            return true;
        }
        catch (Exception e)
        {
            AndroidLog.Error("clipboard: copy failed", e);
            return false;
        }
    }

    /// <summary>读系统剪贴板（供将来"从剪贴板加入"浣跨敤锛夈€?/summary>
    public static string ReadClipboard()
    {
        try
        {
            if (_context is null)
            {
                return "";
            }

            var manager = (global::Android.Content.ClipboardManager?)_context.GetSystemService(global::Android.Content.Context.ClipboardService);
            return manager?.HasText == true ? manager.TextFormatted?.ToString() ?? "" : "";
        }
        catch (Exception e)
        {
            AndroidLog.Error("clipboard: read failed", e);
            return "";
        }
    }

    private static void EnsureFileSubscription()
    {
        if (s_fileSubscribed)
        {
            return;
        }

        s_fileSubscribed = true;
        NTRModern.Wireless.WirelessSession.FileReceived += OnPeerFileReceived;
    }
    private static bool s_fileSubscribed;

    public static void StartWireless(bool isHost, string hostAddress, int port, string roomCode)
    {
        string server = string.IsNullOrWhiteSpace(hostAddress) ? WanServerUrl : hostAddress.Trim();
        int udp = port is >= 1 and <= 65535 ? port : WanUdpPort;
        bool ok;
        string? error;
        string? code;
        if (isHost)
        {
            ok = WanMultiplayer.Start(server, (ushort)udp, isHost: true, joinCode: null, forceRelay: Settings.WanForceRelay, out code, out error);
        }
        else
        {
            string joinCode = ExtractRoomCode(roomCode);
            if (joinCode.Length != 6)
            {
                AndroidLog.Warn($"wan: start guest rejected, invalid room code='{roomCode}' (need 6 letters/digits)");
                return;
            }

            ok = WanMultiplayer.Start(server, (ushort)udp, isHost: false, joinCode: joinCode, forceRelay: Settings.WanForceRelay, out code, out error);
        }

        AndroidLog.Info($"wan: start host={isHost} server={server} udp={udp} room={roomCode} ok={ok} code={code} err={error}");
    }

    /// <summary>鎶婃湰鏈哄瓨妗ｅ彂缁欏绔紙鍏变韩瀛樻。锛夈€傚绔彧浼氳惤鐩樻垚鏂版枃浠讹紝涓嶄細瑕嗙洊鑷繁鐨勫瓨妗ｃ€?/summary>
    public static (bool Ok, string Message) SendSaveToPeer()
    {
        try
        {
            string save = Path.Combine(AndroidPaths.SavesDir, "mm3.sav");
            if (!File.Exists(save))
            {
                return (false, "还没有收到过存档");
            }

            byte[] data = File.ReadAllBytes(save);
            bool ok = NTRModern.Wireless.WirelessSession.SendFile(data);
            AndroidLog.Info($"wan: send save bytes={data.Length} ok={ok}");
            return (ok, ok ? $"sent save bytes={data.Length}" : "send save failed");
        }
        catch (Exception e)
        {
            AndroidLog.Error("wan: send save failed", e);
            return (false, "发送失败");
        }
    }

    /// <summary>
    /// 鎶婃敹鍒扮殑瀛樻。瀵煎叆涓哄綋鍓嶅瓨妗ｃ€傚鍏ュ墠鍏堟妸鐜版湁瀛樻。澶囦唤鎴?.bak，任何一步失败都保持原位。?
    /// </summary>
    public static (bool Ok, string Message) ImportReceivedSave()
    {
        try
        {
            string? newest = Directory.EnumerateFiles(AndroidPaths.LogDir, "received_*.sav")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (newest is null)
            {
                return (false, "还没有收到过存档");
            }

            string save = Path.Combine(AndroidPaths.SavesDir, "mm3.sav");
            if (File.Exists(save))
            {
                File.Copy(save, save + ".bak", overwrite: true);
            }

            File.Copy(newest, save, overwrite: true);
            long size = new FileInfo(save).Length;
            AndroidLog.Info($"wan: imported received save {Path.GetFileName(newest)} -> mm3.sav ({size} bytes)");
            return (true, $"imported {Path.GetFileName(newest)} ({size} bytes) as .bak");
        }
        catch (Exception e)
        {
            AndroidLog.Error("wan: import received save failed", e);
            return (false, "导入失败");
        }
    }
    /// <summary>鏀跺埌瀵圭瀛樻。:钀界洏涓哄甫鏃堕棿鎴崇殑鏂版枃浠讹紝缁濅笉瑕嗙洊鏈満瀛樻。銆?/summary>
    private static void OnPeerFileReceived(byte[] data)
    {
        try
        {
            string name = $"received_{DateTime.Now:MMdd-HHmmss}.sav";
            string path = Path.Combine(AndroidPaths.LogDir, name);
            File.WriteAllBytes(path, data);
            AndroidLog.Info($"wan: received file bytes={data.Length} -> {path} " +
                            $"(fnv=0x{NTRModern.Wireless.WirelessFileTransfer.Fnv1a(data, 0, data.Length):X8})");
        }
        catch (Exception e)
        {
            AndroidLog.Error("wan: saving received file failed", e);
        }
    }
    /// <summary>Diagnostics: send a chat line over the current dswan session (same path as the UI chat action).</summary>
    public static (bool Ok, string Message) SendWirelessChat(string text) => WanSendChat(text);
    private static bool s_fifoTapRecording;

    /// <summary>
    /// One-tap capture for the wireless protocol investigation: start recording the IPC FIFO stream, ask the player
    /// to enter the game's link menu, then stop and export. Avoids needing adb for M1.
    /// </summary>
    public static (bool Ok, string Message) ToggleFifoTap()
    {
        if (!s_fifoTapRecording)
        {
            string path = Path.Combine(AndroidPaths.LogDir, "mm3_fifotap.csv");
            if (!NTRModern.FifoWireTap.Start(path))
            {
                return (false, "无法开始录制");
            }

            s_fifoTapRecording = true;
            AndroidLog.Info($"wan: fifo capture started -> {path}");
            return (true, "录制中：请进入游戏的联机/通信菜单停 15 秒，再点一次结束");
        }

        string? result = NTRModern.FifoWireTap.Stop();
        s_fifoTapRecording = false;
        AndroidLog.Info($"wan: fifo capture stopped {result}");
        return (true, $"已停止（{result}；上行 {NTRModern.FifoWireTap.UpstreamWords} / 下行 {NTRModern.FifoWireTap.DownstreamWords}）。日志已随「导出日志」一起导出");
    }

    public static bool FifoTapRecording => s_fifoTapRecording;

    // ---------------------------------------------------------------- WAN 联机 (dswan / WanMultiplayer) ----------
    // RmlUi 联机面板的动作 (WanHost/WanJoin/WanLeave/WanSendChat/WanCopyCode/WanSetServer/WanToggleRelay)
    // 全部落到这里, 与 PC 端 src/host/Program.cs 的 WAN 分支一一对应。传输层是 WanMultiplayer
    // (P/Invoke "dswan" → libdswan.so, 与 PC dswan.dll 同源同 ABI), 不再走旧的纯 C# WirelessSession。

    /// <summary>Extracts the 6-character room code from free-form text (letters/digits only, uppercased; same rule as PC).</summary>
    private static string ExtractRoomCode(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var sb = new System.Text.StringBuilder(6);
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToUpperInvariant(c));
                if (sb.Length == 6)
                {
                    break;
                }
            }
        }

        return sb.ToString();
    }

    private static WanBatterySaveSlot[] s_wanBatterySaves = [];
    private static int s_wanDefaultSaveSlot = 0;
    private static int s_wanSelectedSaveSlot = 0;
    private static int s_wanSelectedCharSlot = 0;
    private static string s_wanRoomName = "";
    private static WanBattleRules s_wanRules = WanBattleRules.Default;
    private static string s_wanHostName = "";
    private static string s_wanHostSave = "";
    private static string s_wanGuestName = "";
    private static string s_wanGuestSave = "";
    private static bool s_wanGuestPresent = false;
    private static bool s_wanMyReady = false;
    private static bool s_wanHostReady = false;
    private static bool s_wanGuestReady = false;
    private static bool s_wanDsLaunchTriggered = false;
    private static int s_wanRandomMapIndex = 0;
    private static int s_lastPublishedLoadingRev = -1;
    private static int s_wanLastPushedBgState = -1;
    private static volatile bool s_wanRoomStateDirty = false;
    private static volatile bool s_wanSavesDirty = false;

    private static unsafe void PublishWanMatchLoadingIfChanged()
    {
        int rev = WanNativeBattleDriver.LoadingRevision;
        if (rev == s_lastPublishedLoadingRev) return;
        s_lastPublishedLoadingRev = rev;

        var (phase, progress, stepIndex, stepText) = WanNativeBattleDriver.GetLoadingSnapshot();
        UiBridge.Mm3WanMatchLoadingState st = default;
        st.Phase = phase;
        st.Progress = progress;
        st.StepIndex = stepIndex;
        st.StepTotal = 6;
        AndroidUi.WriteFixedUtf8Public(st.Title, 64, phase == 2 ? "战场就绪，即将开战！" : "正在连接联机战场...");
        AndroidUi.WriteFixedUtf8Public(st.StepText, 128, stepText);
        AndroidUi.WriteFixedUtf8Public(st.RuleSummary, 128, s_wanRules.Describe());
        string h = string.IsNullOrWhiteSpace(s_wanHostName) ? "房主" : s_wanHostName;
        string g = string.IsNullOrWhiteSpace(s_wanGuestName) ? "对手" : s_wanGuestName;
        AndroidUi.WriteFixedUtf8Public(st.VersusText, 128, $"{h}  VS  {g}");
        AndroidUi.PublishWanMatchLoading(st);
    }

    private static void LaunchWanDirectEmulation()
    {
        _paused = false;
        if (_gameStarted)
        {
            try { Game.FlushSave(); } catch { }
            if (Game.StopForReload())
            {
                _gameStarted = false;
                Program.ResetBattleVisualState();
                Program.RegisterRecompiledSections();
            }
            else
            {
                AndroidLog.Warn("wan: StopForReload returned false, cannot restart emulation for direct battle");
                return;
            }
        }

        StartGameFromUi();
        WanMultiplayer.ResyncMacIfActive();
        s_wanRoomStateDirty = true;
    }

    private static void TryTriggerBothReadyLaunch()
    {
        if (!WanMultiplayer.IsActive || !WanMultiplayer.IsHost || s_wanDsLaunchTriggered)
        {
            return;
        }
        if (!s_wanHostReady || !s_wanGuestReady)
        {
            return;
        }

        s_wanDsLaunchTriggered = true;
        s_wanRandomMapIndex = Random.Shared.Next(0, 1024);
        AndroidUi.CloseWanWindowAndPrelaunch();
        WanNativeBattleDriver.SetDataFolder(AndroidPaths.UserDir);
        WanNativeBattleDriver.SetRandomMapIndex(s_wanRandomMapIndex);
        WanNativeBattleDriver.ArmDirectHost(s_wanSelectedSaveSlot, s_wanRules, s_wanSelectedCharSlot);
        PublishWanMatchLoadingIfChanged();
        LaunchWanDirectEmulation();
    }

    private static string GetSelectedWanSaveSummary()
    {
        if (s_wanSelectedSaveSlot >= 0 && s_wanSelectedSaveSlot < s_wanBatterySaves.Length &&
            s_wanBatterySaves[s_wanSelectedSaveSlot].Valid)
        {
            var s = s_wanBatterySaves[s_wanSelectedSaveSlot];
            return string.IsNullOrWhiteSpace(s.Summary) ? $"存档 {s_wanSelectedSaveSlot + 1}" : s.Summary;
        }
        return $"存档 {s_wanSelectedSaveSlot + 1}";
    }

    public static void WanOpenLobby()
    {
        WanNativeBattleDriver.SetDataFolder(AndroidPaths.UserDir);
        s_wanSavesDirty = true;
        s_wanRoomStateDirty = true;
        WanMultiplayer.ProbeServerHealth(WanServerUrl, force: true);
        WanMultiplayer.FetchLobbyRooms(WanServerUrl, force: true);
    }

    public static void WanRefreshRooms()
    {
        WanMultiplayer.ProbeServerHealth(WanServerUrl, force: true);
        WanMultiplayer.FetchLobbyRooms(WanServerUrl, force: true);
    }

    public static void WanSelectSave(int slot)
    {
        if (s_wanMyReady) return;
        int clamped = Math.Clamp(slot, 0, WanBatterySaveReader.SlotCount - 1);
        if (s_wanBatterySaves.Length > clamped && !s_wanBatterySaves[clamped].Valid) return;
        s_wanSelectedSaveSlot = clamped;
        string summary = GetSelectedWanSaveSummary();
        if (WanMultiplayer.IsActive)
        {
            if (WanMultiplayer.IsHost) s_wanHostSave = summary;
            else s_wanGuestSave = summary;
            WanMultiplayer.PostRoomSignalAsync(WanServerUrl, WanMultiplayer.RoomCode,
                WanMultiplayer.IsHost ? "host_save" : "guest_save", WanNickname, summary);
        }
        s_wanRoomStateDirty = true;
    }

    public static void WanSelectChar(int charIdx)
    {
        if (s_wanMyReady) return;
        s_wanSelectedCharSlot = Math.Clamp(charIdx, 0, 2);
        s_wanRoomStateDirty = true;
    }

    public static (bool Ok, string Message) WanSetReady(bool wantReady)
    {
        if (!WanMultiplayer.IsActive)
        {
            return (false, "请先创建或加入房间。");
        }

        s_wanMyReady = wantReady;
        string saveSummary = GetSelectedWanSaveSummary();
        string nick = WanNickname;
        WanMultiplayer.SetLocalNickname(nick);
        WanMultiplayer.SendControl(nick, $"{(wantReady ? "READY" : "UNREADY")}|{nick}|{(wantReady ? 1 : 0)}");
        if (WanMultiplayer.IsHost)
        {
            s_wanHostReady = wantReady;
            s_wanHostSave = saveSummary;
            WanMultiplayer.PostRoomSignalAsync(WanServerUrl, WanMultiplayer.RoomCode,
                wantReady ? "host_ready" : "host_unready", nick, saveSummary);
            s_wanRoomStateDirty = true;
            return (true, wantReady ? $"房主已准备（{saveSummary}）。" : "房主已取消准备。");
        }
        else
        {
            s_wanGuestReady = wantReady;
            s_wanGuestSave = saveSummary;
            WanMultiplayer.PostRoomSignalAsync(WanServerUrl, WanMultiplayer.RoomCode,
                wantReady ? "guest_ready" : "guest_unready", nick, saveSummary);
            s_wanRoomStateDirty = true;
            return (true, wantReady ? $"已准备就绪（{saveSummary}），等待房主开战。" : "已取消准备。");
        }
    }

    public static void DrainWanControlMessages()
    {
        try
        {
            string myNick = WanNickname;
            while (WanMultiplayer.TryDequeueControlMessage(out string sender, out string payload))
            {
                string[] parts = payload.Split('|', 3);
                string cmd = parts[0];
                if (cmd == "JOIN")
                {
                    string peerNick = parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1].Trim() : sender;
                    s_wanGuestPresent = true;
                    s_wanGuestName = peerNick;
                    s_wanRoomStateDirty = true;
                    AndroidUi.ShowToast("系统", $"{peerNick} 进入了房间！", "wan_sys", 4500);
                    WanMultiplayer.SendControl(myNick, $"WELCOME|{myNick}|{WanModeValidator.ModeFree}");
                    WanMultiplayer.FetchLobbyRooms(WanServerUrl, force: true);
                }
                else if (cmd == "WELCOME")
                {
                    string hostNick = parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1].Trim() : sender;
                    s_wanHostName = hostNick;
                    s_wanRoomStateDirty = true;
                    AndroidUi.ShowToast("系统", $"已连接房主 {hostNick}", "wan_sys", 4000);
                }
                else if (cmd == "LEAVE")
                {
                    string peerNick = parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1].Trim() : sender;
                    s_wanGuestReady = false;
                    s_wanGuestPresent = false;
                    s_wanGuestName = "";
                    s_wanGuestSave = "";
                    s_wanHostReady = false;
                    s_wanMyReady = false;
                    s_wanRoomStateDirty = true;
                    AndroidUi.ShowToast("系统", $"{peerNick} 离开了房间。", "wan_sys", 4000);
                    WanMultiplayer.FetchLobbyRooms(WanServerUrl, force: true);
                }
                else if (cmd == "READY")
                {
                    string peerNick = parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1].Trim() : sender;
                    if (WanMultiplayer.IsHost)
                    {
                        s_wanGuestPresent = true;
                        s_wanGuestName = peerNick;
                        s_wanGuestReady = true;
                    }
                    else
                    {
                        s_wanHostReady = true;
                    }
                    s_wanRoomStateDirty = true;
                    AndroidUi.ShowToast("系统", $"{peerNick} 已准备就绪！", "wan_sys", 4000);
                    TryTriggerBothReadyLaunch();
                }
                else if (cmd == "UNREADY")
                {
                    string peerNick = parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1].Trim() : sender;
                    if (WanMultiplayer.IsHost) s_wanGuestReady = false;
                    else s_wanHostReady = false;
                    s_wanRoomStateDirty = true;
                    AndroidUi.ShowToast("系统", $"{peerNick} 取消了准备。", "wan_sys", 3500);
                }
                else if (cmd == "DS_OPEN")
                {
                    if (WanMultiplayer.IsHost || s_wanDsLaunchTriggered)
                    {
                        continue;
                    }
                    s_wanDsLaunchTriggered = true;
                    if (parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]))
                    {
                        s_wanRules = WanBattleRules.Parse(parts[1]);
                    }
                    if (parts.Length >= 3 && int.TryParse(parts[2].Trim(), out int mapIdx))
                    {
                        s_wanRandomMapIndex = mapIdx;
                        WanNativeBattleDriver.SetRandomMapIndex(mapIdx);
                    }
                    AndroidLog.Info($"wan: received DS_OPEN payload={payload}, arming direct guest battle");
                    AndroidUi.CloseWanWindowAndPrelaunch();
                    WanNativeBattleDriver.SetDataFolder(AndroidPaths.UserDir);
                    WanNativeBattleDriver.ArmDirectGuest(s_wanSelectedSaveSlot, s_wanSelectedCharSlot);
                    PublishWanMatchLoadingIfChanged();
                    LaunchWanDirectEmulation();
                }
            }
        }
        catch (Exception e)
        {
            AndroidLog.Error("wan: drain control messages failed", e);
        }
    }

    public static void WanStartBattle()
    {
        if (!WanMultiplayer.IsActive)
        {
            AndroidUi.ShowToast("联机对战", "请先创建或加入房间。", "warning", 3500);
            return;
        }
        TryTriggerBothReadyLaunch();
    }

    public static unsafe void TickWanLobby()
    {
        WanNativeBattleDriver.DrainNotices();
        WanNativeBattleDriver.DrainEvents(out _, out bool hostChallengeOpened);
        if (hostChallengeOpened && WanMultiplayer.IsActive && WanMultiplayer.IsHost)
        {
            string myNick = WanNickname;
            WanMultiplayer.SendControl(myNick, $"DS_OPEN|{s_wanRules.Encode()}|{s_wanRandomMapIndex}");
            WanMultiplayer.PostRoomSignalAsync(WanServerUrl, WanMultiplayer.RoomCode, "host_ds_state", myNick, "ds_open", s_wanRules.Encode(), s_wanRules.Describe());
            AndroidUi.ShowToast("系统", "DS 房间已开启，已通知客机进入「接受挑战」！", "wan_sys", 5000);
        }
        PublishWanMatchLoadingIfChanged();
        int curBgState = WanNativeBattleDriver.DriverStateCode;
        if (curBgState != s_wanLastPushedBgState)
        {
            s_wanLastPushedBgState = curBgState;
            s_wanRoomStateDirty = true;
        }
        if (s_wanSavesDirty)
        {
            s_wanSavesDirty = false;
            try
            {
                var (slots, defaultSlot) = WanBatterySaveReader.Read(AndroidPaths.UserDir);
                s_wanBatterySaves = slots;
                s_wanDefaultSaveSlot = defaultSlot;
                if (s_wanSelectedSaveSlot < 0 || s_wanSelectedSaveSlot >= slots.Length || !slots[s_wanSelectedSaveSlot].Valid)
                {
                    s_wanSelectedSaveSlot = defaultSlot;
                }
                AndroidUi.PublishWanSaveSlots(slots, defaultSlot);
            }
            catch (Exception e)
            {
                AndroidLog.Warn($"wan: read battery saves failed: {e.Message}");
            }
        }

        if (WanMultiplayer.IsActive && WanMultiplayer.TryGetActiveRoomSnapshot(out var room) && room is not null)
        {
            bool changed = false;
            if (!string.IsNullOrEmpty(room.Name) && s_wanRoomName != room.Name) { s_wanRoomName = room.Name; changed = true; }
            if (!string.IsNullOrEmpty(room.Rules))
            {
                var parsed = WanBattleRules.Parse(room.Rules);
                if (parsed != s_wanRules) { s_wanRules = parsed; changed = true; }
            }
            if (!string.IsNullOrEmpty(room.HostName) && s_wanHostName != room.HostName) { s_wanHostName = room.HostName; changed = true; }
            if (!WanMultiplayer.IsHost)
            {
                if (s_wanHostReady != room.HostReady) { s_wanHostReady = room.HostReady; changed = true; }
                if (!string.IsNullOrEmpty(room.HostSave) && s_wanHostSave != room.HostSave) { s_wanHostSave = room.HostSave; changed = true; }
            }
            else
            {
                bool present = room.Players >= 2 || !string.IsNullOrEmpty(room.GuestName);
                if (s_wanGuestPresent != present) { s_wanGuestPresent = present; changed = true; }
                if (s_wanGuestReady != room.GuestReady) { s_wanGuestReady = room.GuestReady; changed = true; }
                if (!string.IsNullOrEmpty(room.GuestName) && s_wanGuestName != room.GuestName) { s_wanGuestName = room.GuestName; changed = true; }
                if (!string.IsNullOrEmpty(room.GuestSave) && s_wanGuestSave != room.GuestSave) { s_wanGuestSave = room.GuestSave; changed = true; }
            }
            if (changed)
            {
                s_wanRoomStateDirty = true;
                TryTriggerBothReadyLaunch();
            }
        }

        if (s_wanRoomStateDirty)
        {
            s_wanRoomStateDirty = false;
            UiBridge.Mm3WanRoomState st = default;
            st.InRoom = WanMultiplayer.IsActive ? 1 : 0;
            st.IsHost = WanMultiplayer.IsHost ? 1 : 0;
            st.SelectedSlot = s_wanSelectedSaveSlot;
            st.MyReady = s_wanMyReady ? 1 : 0;
            st.HostReady = s_wanHostReady ? 1 : 0;
            st.GuestReady = s_wanGuestReady ? 1 : 0;
            st.BgDriverState = WanNativeBattleDriver.DriverStateCode;
            st.GuestPresent = s_wanGuestPresent ? 1 : 0;
            st.IsSingleBattle = s_wanRules.Format == 1 ? 1 : 0;
            st.SelectedChar = s_wanSelectedCharSlot;
            AndroidUi.WriteFixedUtf8Public(st.Code, 16, WanMultiplayer.RoomCode);
            AndroidUi.WriteFixedUtf8Public(st.RoomName, 64, s_wanRoomName);
            AndroidUi.WriteFixedUtf8Public(st.RuleSummary, 128, s_wanRules.Describe());
            AndroidUi.WriteFixedUtf8Public(st.HostName, 48, s_wanHostName);
            AndroidUi.WriteFixedUtf8Public(st.HostSave, 96, s_wanHostSave);
            AndroidUi.WriteFixedUtf8Public(st.GuestName, 48, s_wanGuestName);
            AndroidUi.WriteFixedUtf8Public(st.GuestSave, 96, s_wanGuestSave);
            string hint = !WanMultiplayer.IsActive ? ""
                : (!s_wanGuestPresent ? "等待对手加入房间..."
                : (s_wanHostReady && s_wanGuestReady ? "双方均已准备，请在游戏内通信联机配对开战！"
                : (s_wanMyReady ? "已准备就绪，等待对方准备..." : "请点选 1~3 号存档，然后点击「准备就绪」")));
            AndroidUi.WriteFixedUtf8Public(st.StatusHint, 128, hint);
            AndroidUi.PublishWanRoomState(st);
        }
    }

    /// <summary>RmlUi 面板「创建房间」: 连信令服务器开房, 成功时把 6 位房间码复制到剪贴板 (同 PC 的 WanHost 分支)。</summary>
    public static (bool Ok, string Message) WanHost(string? spec = null)
    {
        s_wanRoomName = $"{WanNickname}的房间";
        s_wanRules = WanBattleRules.Default;
        if (!string.IsNullOrWhiteSpace(spec))
        {
            string[] parts = spec.Split('|', 4);
            if (parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[2])) s_wanRoomName = parts[2].Trim();
            if (parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[3])) s_wanRules = WanBattleRules.Parse(parts[3]);
        }

        s_wanMyReady = false;
        s_wanHostReady = false;
        s_wanGuestReady = false;
        s_wanGuestPresent = false;
        s_wanDsLaunchTriggered = false;
        s_wanHostName = WanNickname;
        s_wanHostSave = GetSelectedWanSaveSummary();
        s_wanGuestName = "";
        s_wanGuestSave = "";

        bool ok = WanMultiplayer.Start(WanServerUrl, (ushort)WanUdpPort, isHost: true, joinCode: null,
            forceRelay: Settings.WanForceRelay, out string? roomCode, out string? error);
        if (!ok)
        {
            string message = string.IsNullOrWhiteSpace(error) ? "建房失败。" : error!;
            AndroidLog.Warn($"wan: host failed: {message}");
            return (false, message);
        }

        string code = string.IsNullOrEmpty(roomCode) ? WanMultiplayer.RoomCode : roomCode!;
        WanMultiplayer.PostRoomSignalAsync(WanServerUrl, code, "host_save", WanNickname, s_wanHostSave);
        WanMultiplayer.FetchLobbyRooms(WanServerUrl, force: true);
        s_wanRoomStateDirty = true;
        bool copied = CopyToClipboard(code);
        AndroidLog.Info($"wan: room created code={code} server={WanServerUrl} udp={WanUdpPort} relay={Settings.WanForceRelay} copied={copied}");
        // Android 面板没有金手指开关, 但若面板仍送来 CheatFlags 也按 PC 规则提示 "联机时金手指已停用"。
        AndroidUi.ShowToast("金手指", "联机模式下金手指已自动停用", "warning", 5500);
        return (true, copied ? $"房间已开启，房间码 {code}（已复制）" : $"房间已开启，房间码 {code}");
    }

    /// <summary>
    /// RmlUi 面板「加入房间」: 只接受 6 位字母/数字房间码; 空输入时回退系统剪贴板 (Android 面板没有原生粘贴快捷键)。
    /// </summary>
    public static (bool Ok, string Message) WanJoin(string input)
    {
        string raw = (input ?? "").Trim();
        int sep = raw.IndexOf('|');
        if (sep >= 0) raw = raw[..sep].Trim();
        if (raw.Length == 0)
        {
            raw = ReadClipboard().Trim();
            AndroidLog.Info($"wan: join with empty code, clipboard=[{raw}]");
        }

        string code = ExtractRoomCode(raw);
        if (code.Length != 6)
        {
            return (false, "房间码无效（需要 6 位字母/数字）。");
        }

        s_wanMyReady = false;
        s_wanGuestReady = false;
        s_wanGuestPresent = true;
        s_wanDsLaunchTriggered = false;
        s_wanGuestName = WanNickname;
        if (s_wanBatterySaves.Length == 0)
        {
            s_wanSavesDirty = true;
            try
            {
                var (slots, defaultSlot) = WanBatterySaveReader.Read(AndroidPaths.UserDir);
                s_wanBatterySaves = slots;
                s_wanDefaultSaveSlot = defaultSlot;
                if (s_wanSelectedSaveSlot < 0 || s_wanSelectedSaveSlot >= slots.Length || !slots[s_wanSelectedSaveSlot].Valid)
                {
                    s_wanSelectedSaveSlot = defaultSlot;
                }
            }
            catch { }
        }
        s_wanGuestSave = GetSelectedWanSaveSummary();

        bool ok = WanMultiplayer.Start(WanServerUrl, (ushort)WanUdpPort, isHost: false, joinCode: code,
            forceRelay: Settings.WanForceRelay, out _, out string? error);
        if (!ok)
        {
            string message = string.IsNullOrWhiteSpace(error) ? "加入房间失败。" : error!;
            AndroidLog.Warn($"wan: join code={code} failed: {message}");
            return (false, message);
        }

        WanMultiplayer.SetLocalNickname(WanNickname);
        WanMultiplayer.PostRoomSignalAsync(WanServerUrl, code, "guest_join", WanNickname);
        WanMultiplayer.PostRoomSignalAsync(WanServerUrl, code, "guest_save", WanNickname, s_wanGuestSave);
        WanMultiplayer.FetchLobbyRooms(WanServerUrl, force: true);
        s_wanRoomStateDirty = true;
        AndroidLog.Info($"wan: joining code={code} server={WanServerUrl} udp={WanUdpPort} relay={Settings.WanForceRelay}");
        return (true, $"已加入房间 {code}");
    }

    /// <summary>RmlUi 面板「离开房间」: 销毁 dswan 句柄, 摘掉 FIFO 拦截器并恢复固件 MAC。</summary>
    public static void WanLeave()
    {
        s_wanMyReady = false;
        s_wanHostReady = false;
        s_wanGuestReady = false;
        s_wanGuestPresent = false;
        s_wanGuestName = "";
        s_wanGuestSave = "";
        s_wanDsLaunchTriggered = false;
        WanNativeBattleDriver.Cancel();
        PublishWanMatchLoadingIfChanged();
        StopWanQuietly("ui leave");
        WanMultiplayer.FetchLobbyRooms(WanServerUrl, force: true);
        s_wanRoomStateDirty = true;
        AndroidLog.Info("wan: left room (ui)");
    }

    /// <summary>RmlUi 面板「发送聊天」: 昵称取 AndroidSettings.WanNickname, 正文由 WanMultiplayer 校验/截断。</summary>
    public static (bool Ok, string Message) WanSendChat(string text)
    {
        string body = (text ?? "").Trim();
        if (body.Length == 0)
        {
            return (false, "聊天内容为空。");
        }

        bool ok = WanMultiplayer.SendChat(WanNickname, body, out string? error);
        AndroidLog.Info($"wan: chat send ok={ok} text={body} err={error}");
        return ok ? (true, body) : (false, string.IsNullOrWhiteSpace(error) ? "发送失败。" : error!);
    }

    /// <summary>RmlUi 面板「切换服务器」: arg 1 = 局域网预设, 2 = 本机预设, 其它 = 默认服务器 (与 PC 端一致)。</summary>
    public static string WanSetServer(int arg)
    {
        string url = arg switch
        {
            1 => "http://192.168.1.77:8787",
            2 => "http://127.0.0.1:8787",
            _ => WanMultiplayer.DefaultServerUrl,
        };
        Settings.WanServerUrl = url;
        SaveAndApplySettings();
        WanMultiplayer.ProbeServerHealth(url, force: true);
        WanMultiplayer.FetchLobbyRooms(url, force: true);
        AndroidLog.Info($"wan: server set to {url} (arg={arg})");
        return url;
    }

    /// <summary>RmlUi 面板「强制中继」: 运行期开关并持久化到 android.ini, 下次建房/加入生效。</summary>
    public static bool WanToggleRelay()
    {
        Settings.WanForceRelay = !Settings.WanForceRelay;
        SaveAndApplySettings();
        AndroidLog.Info($"wan: force relay = {Settings.WanForceRelay}");
        return Settings.WanForceRelay;
    }

    // ---- WAN 原生输入对话框 (安卓专属) -------------------------------------------------------------------------
    // RmlUi 的 StringButton 在安卓上没有软键盘, 无法直接键入文本; "编辑服务器地址" 与 "手动输入房间码加入"
    // 改为弹出系统 AlertDialog + EditText, 由这里直接写回设置 / 调 WanJoin。PC 端仍走 RmlUi 行内输入, 不受影响。

    /// <summary>在 UI 线程弹出一个带 EditText 的 AlertDialog; onConfirm 收到原始输入文本 (可能为空)。</summary>
    private static void ShowWanInputDialog(string title, string message, string hint, string initial,
        Action<string> onConfirm)
    {
        if (_context is not global::Android.App.Activity activity)
        {
            AndroidLog.Warn("wan-dialog: no Activity context");
            return;
        }

        activity.RunOnUiThread(() =>
        {
            try
            {
                var edit = new global::Android.Widget.EditText(activity);
                edit.SetSingleLine(true);
                edit.Hint = hint;
                edit.Text = initial ?? "";
                edit.SetSelection(edit.Text?.Length ?? 0);
                edit.InputType = global::Android.Text.InputTypes.ClassText |
                                 global::Android.Text.InputTypes.TextVariationUri;

                // AlertDialog.Builder.SetView 默认贴边, 套一层带内边距的容器让输入框在对话框里居中留白。
                float density = activity.Resources?.DisplayMetrics?.Density ?? 1f;
                int pad = (int)(20 * density);
                var container = new global::Android.Widget.FrameLayout(activity);
                container.SetPadding(pad, (int)(8 * density), pad, 0);
                container.AddView(edit);

                var builder = new global::Android.App.AlertDialog.Builder(activity);
                builder.SetTitle(title);
                builder.SetMessage(message);
                builder.SetView(container);
                builder.SetPositiveButton("确定", (_, _) =>
                {
                    try
                    {
                        onConfirm(edit.Text ?? "");
                    }
                    catch (Exception e)
                    {
                        AndroidLog.Error("wan-dialog: confirm failed", e);
                    }
                });
                builder.SetNegativeButton("取消", (_, _) => { });
                var dialog = builder.Create();
                dialog?.Show();
            }
            catch (Exception e)
            {
                AndroidLog.Error("wan-dialog: show failed", e);
            }
        });
    }

    /// <summary>
    /// 通用 RmlUi 输入框原生弹窗：RmlUi 在安卓 SurfaceView 上没有自带软键盘，当任何 NumberButton / StringButton /
    /// TextInput 获得焦点时由 <c>SystemInterface_SDL::ActivateKeyboard</c> 触发此弹窗并自动弹出软键盘。
    /// </summary>
    internal static void ShowRmlTextInputDialog(
        int seq, bool isNumber, int maxLen, string initial, Action<int, bool, string> onResult)
    {
        if (_context is not global::Android.App.Activity activity)
        {
            onResult(seq, false, "");
            return;
        }

        activity.RunOnUiThread(() =>
        {
            bool resolved = false;
            void Finish(bool committed, string value)
            {
                if (resolved)
                {
                    return;
                }
                resolved = true;
                onResult(seq, committed, value);
            }

            try
            {
                var edit = new global::Android.Widget.EditText(activity);
                edit.SetSingleLine(true);
                edit.InputType = isNumber
                    ? (global::Android.Text.InputTypes.ClassNumber |
                       global::Android.Text.InputTypes.NumberFlagSigned)
                    : global::Android.Text.InputTypes.ClassText;
                if (maxLen > 0)
                {
                    edit.SetFilters([new global::Android.Text.InputFilterLengthFilter(maxLen)]);
                }

                edit.Text = initial ?? "";
                edit.SetSelectAllOnFocus(true);
                edit.ImeOptions = global::Android.Views.InputMethods.ImeAction.Done;

                float density = activity.Resources?.DisplayMetrics?.Density ?? 1f;
                int pad = (int)(20 * density);
                var container = new global::Android.Widget.FrameLayout(activity);
                container.SetPadding(pad, (int)(10 * density), pad, 0);
                container.AddView(edit);

                var dialog = new global::Android.App.AlertDialog.Builder(activity)
                    .SetTitle(isNumber ? "输入数值" : "输入文本")
                    .SetView(container)
                    .SetPositiveButton("确定", (_, _) => Finish(true, edit.Text ?? ""))
                    .SetNegativeButton("取消", (_, _) => Finish(false, ""))
                    .SetOnCancelListener(new DialogCancelListener(() => Finish(false, "")))
                    .Create();

                if (dialog is null)
                {
                    Finish(false, "");
                    return;
                }

                edit.EditorAction += (_, args) =>
                {
                    if (args.ActionId == global::Android.Views.InputMethods.ImeAction.Done)
                    {
                        Finish(true, edit.Text ?? "");
                        dialog.Dismiss();
                        args.Handled = true;
                    }
                };

                dialog.Window?.SetSoftInputMode(
                    global::Android.Views.SoftInput.AdjustResize |
                    global::Android.Views.SoftInput.StateVisible);
                dialog.Show();
                edit.RequestFocus();
                edit.Post(() =>
                {
                    edit.SelectAll();
                    if (activity.GetSystemService(global::Android.Content.Context.InputMethodService)
                        is global::Android.Views.InputMethods.InputMethodManager imm)
                    {
                        imm.ShowSoftInput(edit, global::Android.Views.InputMethods.ShowFlags.Implicit);
                    }
                });
            }
            catch (Exception e)
            {
                AndroidLog.Error("rml-text-dialog: show failed", e);
                Finish(false, "");
            }
        });
    }

    private sealed class DialogCancelListener(Action onCancel)
        : Java.Lang.Object, global::Android.Content.IDialogInterfaceOnCancelListener
    {
        public void OnCancel(global::Android.Content.IDialogInterface? dialog) => onCancel();
    }

    /// <summary>在 UI 线程弹一个 Android 原生 Toast (RmlUi 的 ShowToast 只能在 presenter 线程调用)。</summary>
    private static void ShowAndroidToast(string message, bool longDuration)
    {
        if (_context is not global::Android.App.Activity activity)
        {
            return;
        }

        activity.RunOnUiThread(() =>
        {
            try
            {
                global::Android.Widget.Toast.MakeText(activity, message,
                    longDuration ? global::Android.Widget.ToastLength.Long : global::Android.Widget.ToastLength.Short)?.Show();
            }
            catch (Exception e)
            {
                AndroidLog.Warn("wan-dialog: toast failed: " + e.Message);
            }
        });
    }

    /// <summary>
    /// 设置 → 金手指 →「打开自定义金手指文件」的安卓实现：RmlUi 多行输入框没有软键盘，改为系统原生多行 EditText 对话框。
    /// 保存后调用 <see cref="CustomCheats.SaveText"/> 立即落盘并热重载（presenter 线程下一帧自动把新正文/状态同步回 UI）。
    /// </summary>
    public static void ShowCustomCheatsDialog()
    {
        if (_context is not global::Android.App.Activity activity)
        {
            AndroidLog.Warn("cheat-dialog: no Activity context");
            return;
        }

        string path = CustomCheats.EnsureFile();
        if (string.IsNullOrEmpty(path))
        {
            ShowAndroidToast("自定义金手指文件尚未初始化。", longDuration: true);
            return;
        }

        string initial;
        try
        {
            initial = File.Exists(path) ? File.ReadAllText(path, System.Text.Encoding.UTF8) : CustomCheats.CurrentText;
        }
        catch (Exception e)
        {
            AndroidLog.Warn("cheat-dialog: read file failed: " + e.Message);
            initial = CustomCheats.CurrentText;
        }

        activity.RunOnUiThread(() =>
        {
            try
            {
                var metrics = activity.Resources?.DisplayMetrics;
                float density = metrics?.Density ?? 1f;
                int heightPx = metrics?.HeightPixels ?? (int)(720 * density);
                // 横屏手机可用高度仅 ~360dp，限制编辑区高度并配合 AdjustResize，确保底部「保存并应用」按钮始终可见。
                int maxEditPx = Math.Clamp((int)(heightPx * 0.28f), (int)(88 * density), (int)(240 * density));
                int padH = (int)(16 * density);
                int padV = (int)(4 * density);

                var edit = new global::Android.Widget.EditText(activity);
                edit.SetSingleLine(false);
                edit.SetHorizontallyScrolling(false);
                edit.VerticalScrollBarEnabled = true;
                edit.SetMinHeight((int)(72 * density));
                edit.SetMaxHeight(maxEditPx);
                edit.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 12f);
                edit.SetTextIsSelectable(true);
                edit.Gravity = global::Android.Views.GravityFlags.Top | global::Android.Views.GravityFlags.Start;
                edit.InputType = global::Android.Text.InputTypes.ClassText | global::Android.Text.InputTypes.TextFlagMultiLine;
                edit.Text = initial ?? "";
                edit.SetSelection(edit.Text?.Length ?? 0);

                var container = new global::Android.Widget.FrameLayout(activity);
                container.SetPadding(padH, padV, padH, padV);
                container.AddView(edit, new global::Android.Widget.FrameLayout.LayoutParams(
                    global::Android.Views.ViewGroup.LayoutParams.MatchParent,
                    global::Android.Views.ViewGroup.LayoutParams.WrapContent));

                var builder = new global::Android.App.AlertDialog.Builder(activity);
                builder.SetTitle("自定义金手指");
                builder.SetMessage("格式：地址:值[:宽度] 或 Action Replay 码；保存后立即生效。");
                builder.SetView(container);
                builder.SetPositiveButton("保存并应用", (_, _) =>
                {
                    try
                    {
                        bool saved = CustomCheats.SaveText(edit.Text ?? "", out string status);
                        ShowAndroidToast(status, longDuration: !saved);
                    }
                    catch (Exception e)
                    {
                        AndroidLog.Error("cheat-dialog: save failed", e);
                        ShowAndroidToast("保存自定义金手指失败。", longDuration: true);
                    }
                });
                builder.SetNegativeButton("取消", (_, _) => { });
                var dialog = builder.Create();
                if (dialog is not null)
                {
                    dialog.Window?.SetSoftInputMode(
                        global::Android.Views.SoftInput.AdjustResize | global::Android.Views.SoftInput.StateVisible);
                    dialog.ShowEvent += (_, _) =>
                    {
                        edit.RequestFocus();
                        if (activity.GetSystemService(global::Android.Content.Context.InputMethodService)
                            is global::Android.Views.InputMethods.InputMethodManager imm)
                        {
                            imm.ShowSoftInput(edit, global::Android.Views.InputMethods.ShowFlags.Implicit);
                        }
                    };
                    dialog.Show();
                }
            }
            catch (Exception e)
            {
                AndroidLog.Error("cheat-dialog: show failed", e);
                ShowAndroidToast("打开自定义金手指编辑器失败。", longDuration: true);
            }
        });
    }

    /// <summary>规范化用户输入的服务器地址: 去空白; 没有协议头时补 http://; 只接受 http(s):// 且不超过 100 字符。</summary>
    private static bool TryNormalizeWanServerUrl(string? input, out string url, out string error)
    {
        url = (input ?? "").Trim();
        error = "";
        if (url.Length == 0)
        {
            error = "服务器地址不能为空。";
            return false;
        }
        if (url.IndexOf("://", StringComparison.Ordinal) < 0)
        {
            url = "http://" + url;
        }
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            error = "只支持 http:// 或 https:// 开头的服务器地址。";
            return false;
        }
        if (url.Length > 100)
        {
            error = "服务器地址过长（最多 100 个字符）。";
            return false;
        }
        return true;
    }

    /// <summary>联机面板「服务器地址」: 安卓上点击后弹出原生输入框编辑并保存 (下次建房 / 加入生效)。</summary>
    public static void ShowWanServerDialog()
    {
        ShowWanInputDialog(
            title: "服务器地址",
            message: "输入联机信令服务器地址 (默认 https://mm3.ffzsws.top:2053, 也支持 http:// 与局域网地址)。保存后下次建房 / 加入生效。",
            hint: "https://mm3.ffzsws.top:2053",
            initial: WanServerUrl,
            onConfirm: input =>
            {
                if (!TryNormalizeWanServerUrl(input, out string url, out string error))
                {
                    ShowAndroidToast(error, longDuration: true);
                    return;
                }

                Settings.WanServerUrl = url;
                WanMultiplayer.ProbeServerHealth(url, force: true);
                WanMultiplayer.FetchLobbyRooms(url, force: true);
                try
                {
                    // 只改 WAN 地址: 直接落盘 android.ini, 不调用 ApplyDisplayOptions (避免在 UI 线程碰渲染器)。
                    Settings.Save(AndroidPaths.SettingsPath);
                }
                catch (Exception e)
                {
                    AndroidLog.Error("wan: save server url failed", e);
                }
                AndroidUi.MarkWanSettingsDirty();
                AndroidLog.Info($"wan: server url edited -> {url}");
                ShowAndroidToast($"服务器地址已保存: {url}", longDuration: false);
            });
    }

    /// <summary>联机面板「输入房间码加入」: 安卓上弹出原生输入框手动填 6 位房间码 (无需先复制到剪贴板)。</summary>
    public static void ShowWanJoinDialog()
    {
        // 剪贴板里已有 6 位房间码时预填, 方便直接确认; 否则留空让用户手输。
        string clipboardCode = ExtractRoomCode(ReadClipboard());
        ShowWanInputDialog(
            title: "输入房间码加入",
            message: "输入房主提供的 6 位房间码 (字母 / 数字, 不区分大小写)。入房成功后请在游戏内「通信联机」菜单选择「搜索主机」完成配对。",
            hint: "6 位房间码，例如 ABC123",
            initial: clipboardCode.Length == 6 ? clipboardCode : "",
            onConfirm: input =>
            {
                string code = ExtractRoomCode(input);
                if (code.Length != 6)
                {
                    ShowAndroidToast("房间码无效（需要 6 位字母/数字）。", longDuration: true);
                    return;
                }

                AndroidLog.Info($"wan: join dialog code={code}");
                // WanJoin 会同步请求信令服务器 (最长数十秒), 放到线程池执行避免卡住 UI 线程 / 触发 ANR。
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        var (ok, message) = WanJoin(code);
                        ShowAndroidToast(message, longDuration: !ok);
                    }
                    catch (Exception e)
                    {
                        AndroidLog.Error("wan: join dialog failed", e);
                        ShowAndroidToast("加入房间失败。", longDuration: true);
                    }
                });
            });
    }

    // ---- 旧名字的兼容包装 (adb 诊断广播 / 旧调用点仍可用; 全部转到 WanMultiplayer) ----
    public static (bool Ok, string Message) CreateWirelessRoom() => WanHost();
    public static (bool Ok, string Message) JoinWirelessRoom(string code) => WanJoin(code);
    public static void StopWireless() => WanLeave();

    public static void InjectFakeWanWords(int count)
    {
        Func<uint, bool>? interceptor = NTRModern.WanHooks.Arm9FifoSendInterceptor;
        if (interceptor is null)
        {
            AndroidLog.Warn("wan: no interceptor installed (session not started)");
            return;
        }

        int consumed = 0;
        for (int i = 0; i < count; i++)
        {
            if (interceptor(0xC024_0000u | (uint)i))
            {
                consumed++;
            }
        }

        AndroidLog.Info($"wan: injected {count} synthetic words, consumed={consumed}");
    }
    /// <summary>Diagnostics: log the live dswan session state (role / peers / link / rtt / room / server).</summary>
    public static void ReportWireless()
    {
        WanMultiplayer.GetTelemetry(out int active, out int peers, out int rttMs, out string code, out string link);
        AndroidLog.Info($"wan: dswan active={active} host={WanMultiplayer.IsHost} peers={peers} link={link} rtt={rttMs}ms " +
                        $"room={code} server={WanServerUrl} udp={WanUdpPort} relay={Settings.WanForceRelay} " +
                        $"| {WanMultiplayer.GetStatusSummary()}");
    }
    /// <summary>Diagnostics: run the cross-platform wireless transport self-test on loopback (host + guest pair).</summary>
    public static void RunWirelessSelfTest()
    {
        var result = NTRModern.Wireless.WirelessLinkSelfTest.Run();
        AndroidLog.Info($"wantest: ok={result.Ok} {result.Summary}");

        var (wmOk, wmMessage) = NTRModern.Wireless.Mm3WirelessProtocol.SelfTest();
        AndroidLog.Info($"wantest: wm frame ok={wmOk} {wmMessage}");

        var (stressOk, stressMessage) = NTRModern.Wireless.MpBridgeStress.Run();
        AndroidLog.Info($"wantest: mp stress ok={stressOk} {stressMessage}");

        var (bridgeOk, bridgeMessage) = NTRModern.Wireless.Mm3WirelessBridge.SelfTest();
        AndroidLog.Info($"wantest: mp bridge ok={bridgeOk} {bridgeMessage}");

        var (mpOk, mpMessage) = NTRModern.Wireless.MpFrame.SelfTest();
        AndroidLog.Info($"wantest: mp frame ok={mpOk} {mpMessage}");

        var (wmOpsOk, wmOpsMessage) = NTRModern.Wireless.WmCommands.SelfTest();
        AndroidLog.Info($"wantest: wm opcodes ok={wmOpsOk} {wmOpsMessage}");

        var (wmStatusOk, wmStatusMessage) = NTRModern.Wireless.WmStatusView.SelfTest();
        AndroidLog.Info($"wantest: wm status ok={wmStatusOk} {wmStatusMessage}");
    }
    public static void ApplyDisplayOptions()
    {
        try
        {
            if (_renderer is not null)
            {
                int scale3d = Math.Clamp(Settings.RenderScale3D, 1, 4);
                int effectiveRenderScale = Math.Max(Math.Clamp(Settings.RenderScale, 1, 4), scale3d);
                _renderer.MaxRenderScale = (uint)effectiveRenderScale;
                NTRModern.GeometryDebug.RenderScale3D = scale3d;
                _renderer.SetScale3D(scale3d);
                _renderer.SetHighRefreshMode(Settings.Fps120Experimental);
                _renderer.SetDisplayOptions(EffectiveSizing(), ViewOptions());
                HighRefreshModeChanged?.Invoke(Settings.Fps120Experimental);
            }
        }
        catch (Exception e)
        {
            AndroidLog.Error("ApplyDisplayOptions failed", e);
        }
    }

    public static void CycleLayout()
    {
        Settings.Layout = (Settings.Layout + 1) % 6;
        SaveAndApply();
    }

    public static void ToggleSwapScreens()
    {
        Settings.SwapScreens = !Settings.SwapScreens;
        SaveAndApply();
    }

    public static void CycleFilter()
    {
        Settings.Filter = (Settings.Filter + 1) % 3; // 0 auto, 1 nearest, 2 linear
        SaveAndApply();
    }

    public static void CyclePipCorner()
    {
        Settings.PipCorner = (Settings.PipCorner + 1) % 4;
        SaveAndApply();
    }

    public static void CyclePipSize()
    {
        Settings.PipSize = (Settings.PipSize + 1) % 9;
        SaveAndApply();
    }

    public static void TogglePipOutside()
    {
        bool oldEnabled = Settings.PipPreferOutside;
        Settings.PipPreferOutside = !Settings.PipPreferOutside;
        OnPipPreferOutsideChanged(oldEnabled, Settings.PipPreferOutside);
        SaveAndApply();
    }

    public static void CycleMargin()
    {
        Settings.MarginWidth = Settings.MarginWidth >= 64 ? 0 : Settings.MarginWidth + 8;
        SaveAndApply();
    }

    public static void CycleVolume()
    {
        Settings.Volume = Settings.Volume >= 100 ? 0 : Math.Min(100, Settings.Volume + 20);
        Settings.Muted = false;
        SaveAndApply();
    }

    public static void ToggleMute()
    {
        Settings.Muted = !Settings.Muted;
        SaveAndApply();
    }

    // ---- 1.9.2 主分支合并：战斗转场 / HUD 滑入 / 诱敌与战斗强化（与桌面 Program.cs 同步） ----
    private const int BattleTransitionDurationFrames = 170;
    private const int BattleHudRevealDurationFrames = 40;
    private static int s_battleTransitionFrames;
    private static int s_battleHudRevealFrames = -1;
    private static volatile bool s_battleTransitionRequested;
    private static volatile bool s_battleTransitionRunning;
    private static bool s_battleAttackMemorySupported;
    private static bool s_battleTransformControlSupported;

    internal static void RequestBattleTransition()
    {
        Volatile.Write(ref s_battleTransitionRequested, true);
    }

    private static void ResetBattleTransition()
    {
        s_battleTransitionRequested = false;
        s_battleTransitionRunning = false;
        s_battleTransitionFrames = 0;
        s_battleHudRevealFrames = -1;
        _renderer?.SetBattleHudRevealProgress(-1f);
        _renderer?.SetBattleTransitionProgress(-1f);
    }

    /// <summary>每帧 / 设置变更时同步新功能开关；联机中按桌面规则强制关闭战斗强化。</summary>
    private static void ApplyLiveExperimentalSettings()
    {
        bool multiplayer = WanMultiplayer.IsActive;
        MetalMax3.Experimental.SoldierTrial.Multiplayer = multiplayer;
        MetalMax3.Experimental.ScrapTransfer.Multiplayer = multiplayer;
        MetalMax3.Experimental.TankReplaceConfirm.Enabled = Settings.TankReplaceConfirm;
        GuideEncounter.CatalogEnabled = Settings.GuideEncounter;
        GuideEncounter.BountyEnabled = Settings.BountyEncounter;
        GuideEncounter.MixNeighbors = Settings.GuideEncounterMixNeighbors;
        GuideEncounter.MaxCatalogEnemies = Math.Clamp(Settings.GuideEncounterMaxEnemies, 1, GuideEncounterInput.MaxCatalogEnemies);
        EncounterRate.Enabled = Settings.EncounterRateOpt;
        MetalMax3.Experimental.BattleCommandBar.Enabled = !multiplayer && Settings.BattleCommands;
        MetalMax3.Experimental.BattleTempo.ActionGap = multiplayer ? 1 : Math.Clamp(Settings.BattleActionGap, 1, 4);
        MetalMax3.Experimental.BattleTempo.AnimationSpeed = multiplayer ? 1 : (Settings.BattleAnimationSpeed == 2 ? 2 : 1);
        MetalMax3.Experimental.BattleTempo.MessageSpeed = multiplayer ? 1 : (Settings.BattleMessageSpeed == -1 ? -1 : Math.Clamp(Settings.BattleMessageSpeed, 1, 4));
        MetalMax3.Experimental.BattleDebug.EnemyEntryStats.Configure(
            Settings.EnemyHpOverride, Settings.EnemyHpPct, Settings.EnemyAttackPct,
            Settings.EnemyDefensePct, Settings.EnemySpeedPct, Settings.EnemyForceDefaults, multiplayer);
        BattleAttackMemory.Mode = multiplayer ? 0 : Math.Clamp(Settings.BattleAttackMemoryMode, 0, 2);
        if (s_battleAttackMemorySupported && BattleAttackMemory.Mode != 0)
        {
            BattleAttackMemory.Install();
        }
        BattleTransformControl.Enabled = !multiplayer && s_battleTransformControlSupported && Settings.BattleTransformControl;
        BattleTransformControl.AutoRelease = Settings.BattleTransformAutoRelease;
        BattleTransformControl.ReleaseHpPercent = Math.Clamp(Settings.BattleTransformReleaseHpPercent, 0, 99);
        BattleTransformControl.RoarArmorPercent = Math.Clamp(Settings.BattleRoarArmorPercent, 0, 100);
        BattleTransformControl.RoarExtraActionPercent = Math.Clamp(Settings.BattleRoarExtraActionPercent, 0, 100);
        BattleTransformControl.SteelClawDamagePercent = Math.Clamp(Settings.BattleSteelClawDamagePercent, 10, 300);
        BattleTransformControl.AtSlashDamagePercent = Math.Clamp(Settings.BattleAtSlashDamagePercent, 10, 300);
        BattleTransformControl.HunterKillerDamagePercent = Math.Clamp(Settings.BattleHunterKillerDamagePercent, 10, 300);
        BattleTransformControl.Update();
        BattleDebugOptions.ApplyLiveSettings(Settings.EnemyHpOverride, Settings.EnemyDamageMultiplier, multiplayer);
    }

    private static void UpdateBattleTransition(VideoFrame frame, int engineBWordOffset)
    {
        if (_renderer is null) return;
        if (Volatile.Read(ref s_battleTransitionRequested))
        {
            Volatile.Write(ref s_battleTransitionRequested, false);
            if (!s_battleTransitionRunning && Settings.BattleTransitionMode != 0 && Settings.BattleTransitionStrength > 0)
            {
                s_battleTransitionFrames = 0;
                s_battleHudRevealFrames = -1;
                _renderer.SetBattleHudRevealProgress(-1f);
                _renderer.SetBattleTransitionProgress(0f);
                s_battleTransitionRunning = true;
                AndroidLog.Info($"[BATTLEFX] start mode={Settings.BattleTransitionMode} strength={Settings.BattleTransitionStrength}");
            }
        }
        if (!s_battleTransitionRunning) return;

        if (s_battleTransitionFrames < BattleTransitionDurationFrames)
        {
            s_battleTransitionFrames++;
            float progress = (float)s_battleTransitionFrames / BattleTransitionDurationFrames;
            _renderer.SetBattleTransitionProgress(progress);
            if (progress < 1f) return;
        }
        else
        {
            _renderer.SetBattleTransitionProgress(1f);
        }
        if ((frame.Lines[21] & 0xFFFFu) == 0 && (frame.Lines[engineBWordOffset + 27] & 0xFFFFu) == 0)
        {
            s_battleTransitionRunning = false;
            _renderer.SetBattleTransitionProgress(-1f);
            StartBattleHudReveal();
        }
    }

    private static void StartBattleHudReveal()
    {
        if (_renderer is null) return;
        if (!Program.IsInBattleNow || !Settings.BattleHudSplit)
        {
            s_battleHudRevealFrames = -1;
            _renderer.SetBattleHudRevealProgress(-1f);
            return;
        }
        s_battleHudRevealFrames = 0;
        _renderer.SetBattleHudRevealProgress(0f);
    }

    private static void UpdateBattleHudReveal()
    {
        if (_renderer is null || s_battleHudRevealFrames < 0) return;
        if (!Program.IsInBattleNow || !Settings.BattleHudSplit)
        {
            s_battleHudRevealFrames = -1;
            _renderer.SetBattleHudRevealProgress(-1f);
            return;
        }
        s_battleHudRevealFrames++;
        if (s_battleHudRevealFrames >= BattleHudRevealDurationFrames)
        {
            s_battleHudRevealFrames = -1;
            _renderer.SetBattleHudRevealProgress(-1f);
            return;
        }
        _renderer.SetBattleHudRevealProgress((float)s_battleHudRevealFrames / BattleHudRevealDurationFrames);
    }

    private static bool s_prevBattleForHd;
    private static bool s_hashHdDone;
    private static int s_hashHdLoading;
    private static FrameRenderer.HdTexture[]? s_pendingHdTextures;

    // ---- A2-FIELD：大世界（非战斗）远景高清，按内容哈希匹配 texturepack/world_3d/manifest.json ----
    private const int FieldHdPollIntervalFrames = 6;
    private static readonly NDSRenderer.VramTextureDumper.FieldDecodeCache s_fieldDecodeCacheAndroid = new();
    private static int s_fieldHdPollCountdown;
    private static string? s_fieldHdBoundSig;
    private static int s_fieldHdEpoch;
    private static int s_fieldHdLoading;
    private static long s_fieldHdLastErrorLogTs;

    private static void ResetFieldHdAndroid()
    {
        Interlocked.Increment(ref s_fieldHdEpoch);
        Interlocked.Exchange(ref s_pendingHdTextures, null);
        s_fieldHdPollCountdown = 0;
        s_fieldHdBoundSig = null;
    }

    private static string FormatFieldHdSignatureAndroid(
        List<(string Hash, NDSRenderer.VramTextureDumper.DumpedTexture Texture)> keys)
    {
        var sig = new System.Text.StringBuilder(160);
        sig.Append('v').Append(FieldBackdropPack.ManifestVersion).Append('|');
        foreach (var (hash, bg) in keys)
        {
            sig.Append(hash, 0, 16).Append('@').Append(bg.VramOfs.ToString("X")).Append(':')
                .Append(bg.Width).Append('x').Append(bg.Height).Append('f').Append(bg.Format).Append(';');
        }
        return sig.ToString();
    }

    /// <summary>
    /// 轮询当前帧全部远景贴图（主层+宽屏边距），哈希命中 world_3d 清单后由后台线程解码 PNG，
    /// 帧线程只上传一次 HdTexture 表；匹配集合变化或退回无匹配时撤销旧绑定，防止跨地图串图。
    /// </summary>
    private static void FieldHdOnFrameAndroid(VideoFrame frame, FrameRenderer renderer)
    {
        if (s_fieldHdPollCountdown > 0)
        {
            s_fieldHdPollCountdown--;
            return;
        }
        s_fieldHdPollCountdown = FieldHdPollIntervalFrames;

        List<NDSRenderer.VramTextureDumper.DumpedTexture> fieldTextures;
        try
        {
            fieldTextures = NDSRenderer.VramTextureDumper.DecodeFieldTextures(frame, s_fieldDecodeCacheAndroid);
        }
        catch (Exception ex)
        {
            long now = System.Environment.TickCount64;
            if (now - s_fieldHdLastErrorLogTs > 5000)
            {
                s_fieldHdLastErrorLogTs = now;
                AndroidLog.Warn($"[WORLD-HASH] DecodeFieldTextures failed: {ex.Message}");
            }
            return;
        }

        var manifest = FieldBackdropPack.LoadHashManifest();
        var keys = new List<(string Hash, NDSRenderer.VramTextureDumper.DumpedTexture Texture)>();
        foreach (var bg in fieldTextures)
        {
            string hash = ComputeBackgroundHashAndroid(bg.Rgba, bg.Format);
            if (manifest.ContainsKey(hash))
            {
                keys.Add((hash, bg));
            }
        }
        if (keys.Count > 1)
        {
            keys.Sort(static (a, b) =>
            {
                int c = a.Texture.VramOfs.CompareTo(b.Texture.VramOfs);
                if (c != 0) return c;
                c = a.Texture.Width.CompareTo(b.Texture.Width);
                if (c != 0) return c;
                c = a.Texture.Height.CompareTo(b.Texture.Height);
                if (c != 0) return c;
                c = a.Texture.Format.CompareTo(b.Texture.Format);
                if (c != 0) return c;
                return string.CompareOrdinal(a.Hash, b.Hash);
            });
        }
        string sig = FormatFieldHdSignatureAndroid(keys);
        if (string.Equals(sig, s_fieldHdBoundSig, StringComparison.Ordinal))
        {
            return;
        }

        // 场景切换：作废正在进行的旧后台任务，并撤掉上一张地图的绑定。
        Interlocked.Increment(ref s_fieldHdEpoch);
        Interlocked.Exchange(ref s_pendingHdTextures, null);
        if (keys.Count == 0)
        {
            if (s_fieldHdBoundSig is { Length: > 0 })
            {
                renderer.SetHdTextures(Array.Empty<FrameRenderer.HdTexture>());
            }
            s_fieldHdBoundSig = sig;
            return;
        }
        if (s_fieldHdBoundSig is { Length: > 0 })
        {
            renderer.SetHdTextures(Array.Empty<FrameRenderer.HdTexture>());
        }
        if (Interlocked.CompareExchange(ref s_fieldHdLoading, 1, 0) != 0)
        {
            s_fieldHdBoundSig = null;
            s_fieldHdPollCountdown = 0;
            return;
        }

        int epoch = Interlocked.Increment(ref s_fieldHdEpoch);
        s_fieldHdBoundSig = sig;
        int totalFieldTextures = fieldTextures.Count;
        int matchCount = keys.Count;
        var worker = new Thread(() =>
        {
            bool ok = false;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            HdStatusOverlay.Begin(matchCount);
            try
            {
                var currentManifest = FieldBackdropPack.LoadHashManifest();
                var loaded = new List<FrameRenderer.HdTexture>(matchCount);
                foreach (var (hash, bg) in keys)
                {
                    if (!currentManifest.TryGetValue(hash, out var entry))
                    {
                        continue;
                    }
                    if (!TryDecodePngRgbaAndroid(entry.FullPath, out int hdW, out int hdH, out byte[] rgba))
                    {
                        AndroidLog.Warn($"[WORLD-HASH] PNG decode failed: {entry.FullPath}");
                        continue;
                    }
                    loaded.Add(new FrameRenderer.HdTexture(bg.VramOfs, bg.Width, bg.Height, hdW, hdH, rgba));
                }
                if (Volatile.Read(ref s_fieldHdEpoch) != epoch)
                {
                    return;
                }
                Interlocked.Exchange(ref s_pendingHdTextures, [.. loaded]);
                ok = true;
                HdStatusOverlay.Finish(loaded.Count, totalFieldTextures, 0,
                    (long)((System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency));
                HdStatusOverlay.SetCacheBytes(0);
                AndroidLog.Info($"[WORLD-HASH] field textures={totalFieldTextures} matched={loaded.Count}");
            }
            catch (Exception ex)
            {
                AndroidLog.Warn($"[WORLD-HASH] load failed: {ex.Message}");
                HdStatusOverlay.Finish(0, matchCount, 0,
                    (long)((System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency));
            }
            finally
            {
                if (!ok && Volatile.Read(ref s_fieldHdEpoch) == epoch)
                {
                    s_fieldHdBoundSig = null;
                }
                Interlocked.Exchange(ref s_fieldHdLoading, 0);
            }
        })
        {
            IsBackground = true,
            Name = "mm3-world-hd",
        };
        worker.Start();
    }

    private static bool TryDecodePngRgbaAndroid(string path, out int width, out int height, out byte[] rgba)
    {
        width = 0;
        height = 0;
        rgba = [];
        try
        {
            var opts = new global::Android.Graphics.BitmapFactory.Options
            {
                InPreferredConfig = global::Android.Graphics.Bitmap.Config.Argb8888,
                InScaled = false,
            };
            using var bitmap = global::Android.Graphics.BitmapFactory.DecodeFile(path, opts);
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                return false;
            }
            width = bitmap.Width;
            height = bitmap.Height;
            rgba = new byte[width * height * 4];
            using var buffer = Java.Nio.ByteBuffer.Wrap(rgba);
            bitmap.CopyPixelsToBuffer(buffer);
            return true;
        }
        catch (Exception ex)
        {
            AndroidLog.Warn($"[A2] PNG decode failed ({path}): {ex.Message}");
            return false;
        }
    }

    private static void ApplyBattle3DTexturesAndroid(FrameRenderer renderer)
    {
        if (!BattleBackdropPack.Enabled)
        {
            renderer.SetHdTextures(Array.Empty<FrameRenderer.HdTexture>());
            return;
        }

        var files = BattleBackdropPack.ScanTextureFiles();
        if (files.Count == 0)
        {
            return;
        }

        var textures = new List<FrameRenderer.HdTexture>(files.Count);
        foreach (var file in files)
        {
            if (TryDecodePngRgbaAndroid(file.Path, out int hdW, out int hdH, out byte[] rgba))
            {
                textures.Add(new FrameRenderer.HdTexture(file.VramOfs, file.OrigWidth, file.OrigHeight, hdW, hdH, rgba));
            }
        }
        if (textures.Count > 0)
        {
            renderer.SetHdTextures(textures);
            AndroidLog.Info($"[A2] Bound {textures.Count} battle HD texture(s) from {BattleBackdropPack.Battle3DRoot}");
        }
    }

    private static string ComputeBackgroundHashAndroid(byte[] rgba, int format)
    {
        if (format is 2 or 3 or 4)
        {
            int pixels = rgba.Length / 4;
            byte[] rgb = new byte[pixels * 3];
            for (int i = 0, j = 0; i < pixels; i++, j += 3)
            {
                int src = i * 4;
                rgb[j] = rgba[src];
                rgb[j + 1] = rgba[src + 1];
                rgb[j + 2] = rgba[src + 2];
            }
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rgb)).ToLowerInvariant();
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rgba)).ToLowerInvariant();
    }

    private static bool TryBeginBattleHashHdLoadAndroid(VideoFrame frame)
    {
        List<NDSRenderer.VramTextureDumper.DumpedTexture> backgrounds;
        try
        {
            backgrounds = NDSRenderer.VramTextureDumper.DecodeBackgroundTextures(frame);
        }
        catch (Exception ex)
        {
            AndroidLog.Warn($"[A2-HASH] DecodeBackgroundTextures failed: {ex.Message}");
            return false;
        }
        if (backgrounds.Count == 0)
        {
            return false;
        }

        var keys = new List<(string Hash, NDSRenderer.VramTextureDumper.DumpedTexture Texture)>(backgrounds.Count);
        foreach (var bg in backgrounds)
        {
            keys.Add((ComputeBackgroundHashAndroid(bg.Rgba, bg.Format), bg));
        }

        if (Interlocked.CompareExchange(ref s_hashHdLoading, 1, 0) != 0)
        {
            return false;
        }

        var worker = new Thread(() =>
        {
            long hdLoadStart = System.Diagnostics.Stopwatch.GetTimestamp();
            HdStatusOverlay.Begin(keys.Count);
            try
            {
                var manifest = BattleBackdropPack.LoadHashManifest();
                var loaded = new List<FrameRenderer.HdTexture>();
                foreach (var (hash, bg) in keys)
                {
                    if (!manifest.TryGetValue(hash, out var entry))
                    {
                        continue;
                    }
                    if (!TryDecodePngRgbaAndroid(entry.FullPath, out int hdW, out int hdH, out byte[] rgba))
                    {
                        AndroidLog.Warn($"[A2-HASH] PNG decode failed: {entry.FullPath}");
                        continue;
                    }
                    loaded.Add(new FrameRenderer.HdTexture(bg.VramOfs, bg.Width, bg.Height, hdW, hdH, rgba));
                }
                Interlocked.Exchange(ref s_pendingHdTextures, [.. loaded]);
                HdStatusOverlay.Finish(loaded.Count, keys.Count, 0,
                    (long)((System.Diagnostics.Stopwatch.GetTimestamp() - hdLoadStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency));
                HdStatusOverlay.SetCacheBytes(0);
                AndroidLog.Info($"[A2-HASH] backgrounds={backgrounds.Count} matched={loaded.Count}");
            }
            catch (Exception ex)
            {
                HdStatusOverlay.Finish(0, keys.Count, 0,
                    (long)((System.Diagnostics.Stopwatch.GetTimestamp() - hdLoadStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency));
                AndroidLog.Warn($"[A2-HASH] async load failed: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref s_hashHdLoading, 0);
            }
        })
        {
            IsBackground = true,
            Name = "mm3-hd-tex",
        };
        worker.Start();
        return true;
    }

    private static void SaveAndApply()
    {
        Settings.Save(AndroidPaths.SettingsPath);
        ApplyLiveExperimentalSettings();
        ApplyDisplayOptions();
        _audio?.SetVolume(Settings.Volume, Settings.Muted);
        // 侧边抽屉的「游戏速度」切换：帧节拍倍率，立即生效。
        Video.SetSpeedMultiplier(Settings.GameSpeedMultiplier);
    }

    /// <summary>
    /// 侧边抽屉「游戏速度」：循环切换 0.5x / 1x / 1.5x / 2x / 3x / 4x，立即生效并持久化到 android.ini。
    /// 0.5x 为慢放，>1x 为快进（<c>NTRModern.Video.SetSpeedMultiplier</c> → FramePacer）。
    /// </summary>
    public static void CycleGameSpeed()
    {
        Settings.GameSpeed = (Settings.GameSpeed + 1) % AndroidSettings.GameSpeedMultipliers.Length;
        SaveAndApply();
        AndroidLog.Info($"game speed -> {Settings.GameSpeedLabel}");
    }

    /// <summary>
    /// Cycles the internal render scale 1..4. 1 is DS-native (fastest), 2 is the default, higher values
    /// supersample more at a quadratic cost - the compute rasterizer is pixel-bound on a phone GPU.
    /// </summary>
    public static void CycleRenderScale()
    {
        Settings.RenderScale = Settings.RenderScale >= 4 ? 1 : Settings.RenderScale + 1;
        Settings.Save(AndroidPaths.SettingsPath);
        ApplyDisplayOptions();
        AndroidLog.Info($"render scale -> {Settings.RenderScale}x");
    }

    // ---------------------------------------------------------------- 即时存档槽位 (与桌面端 Program.cs 同一套语义)

    private static int _saveSlot = 1;
    private static int s_saveSlotsRevision;
    private static AutoSaveManager? s_autoSaveManager;
    private static int s_autoSaveSlotsRevision;
    private static long s_lastAutoSaveTickMs;
    private static string? s_pendingStatePath;

    /// <summary>把 8 个即时存档槽位的存在/模式/时间/缩略图路径发给原生 UI，并递增版本号。</summary>
    private static void PublishSaveSlots()
    {
        if (!AndroidUi.Ready)
        {
            return;
        }

        int count = SaveSlots.Count;
        var slots = new UiBridge.Mm3SaveSlotInfo[count];
        for (int i = 0; i < count; i++)
        {
            int slot = i + 1;
            string statePath = SaveSlots.StatePathOf(AndroidPaths.UserDir, slot);
            if (!File.Exists(statePath))
            {
                continue;
            }

            var info = new UiBridge.Mm3SaveSlotInfo
            {
                Exists = 1,
                SaveMode = SaveSlots.ReadSaveMode(AndroidPaths.UserDir, slot),
                SavedAtUnix = new DateTimeOffset(File.GetLastWriteTimeUtc(statePath)).ToUnixTimeSeconds(),
            };
            string? screenshot = SaveSlots.FindScreenshotPath(AndroidPaths.UserDir, slot);
            if (!string.IsNullOrEmpty(screenshot))
            {
                byte* path = info.ScreenshotPath;
                WriteFixedUtf8(path, 320, screenshot.Replace('\\', '/'));
            }

            slots[i] = info;
        }

        s_saveSlotsRevision++;
        fixed (UiBridge.Mm3SaveSlotInfo* ptr = slots)
        {
            UiBridge.mm3_ui_set_save_slots(ptr, count, s_saveSlotsRevision, _saveSlot);
        }
        PublishAutoSaveSlots();
    }

    /// <summary>把最多 10 个后台自动存档元数据推送给原生 UI（按时间由近到远）。</summary>
    private static void PublishAutoSaveSlots()
    {
        if (!AndroidUi.Ready || s_autoSaveManager is null)
        {
            return;
        }

        var entries = s_autoSaveManager.GetEntries();
        int count = Math.Min(entries.Count, AutoSaveManager.MaxSlots);
        var slots = new UiBridge.Mm3AutoSaveSlotInfo[AutoSaveManager.MaxSlots];
        for (int i = 0; i < count; i++)
        {
            AutoSaveEntry e = entries[i];
            var info = new UiBridge.Mm3AutoSaveSlotInfo
            {
                Exists = 1,
                Tier = (int)e.Tier,
                SaveMode = e.SaveMode,
                SavedAtUnix = e.SavedAtUnix,
            };
            WriteFixedUtf8(info.Id, 48, e.Id);
            string? screenshot = AutoSaveManager.GetScreenshotPath(AndroidPaths.UserDir, e);
            if (!string.IsNullOrEmpty(screenshot))
            {
                WriteFixedUtf8(info.ScreenshotPath, 320, screenshot.Replace('\\', '/'));
            }
            slots[i] = info;
        }

        s_autoSaveSlotsRevision++;
        fixed (UiBridge.Mm3AutoSaveSlotInfo* ptr = slots)
        {
            UiBridge.mm3_ui_set_auto_save_slots(
                ptr,
                count,
                s_autoSaveSlotsRevision,
                s_autoSaveManager.Enabled ? 1 : 0,
                s_autoSaveManager.IntervalMinutes);
        }
    }

    private static void WritePngRgba(string path, int width, int height, byte[] rgba)
    {
        if (width <= 0 || height <= 0 || rgba.Length < width * height * 4) return;
        var bitmap = global::Android.Graphics.Bitmap.CreateBitmap(
            width, height, global::Android.Graphics.Bitmap.Config.Argb8888!);
        if (bitmap is null) return;
        try
        {
            var pixels = new int[width * height];
            for (int i = 0, p = 0; i < pixels.Length; i++, p += 4)
            {
                pixels[i] = (rgba[p + 3] << 24) | (rgba[p] << 16)
                            | (rgba[p + 1] << 8) | rgba[p + 2];
            }
            bitmap.SetPixels(pixels, 0, width, 0, 0, width, height);
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
            bitmap.Compress(global::Android.Graphics.Bitmap.CompressFormat.Png!, 100, stream);
        }
        finally
        {
            bitmap.Recycle();
        }
    }

    private static void TickAutoSave()
    {
        if (s_autoSaveManager is null) return;
        long nowMs = System.Environment.TickCount64;
        double deltaSec = s_lastAutoSaveTickMs > 0 ? (nowMs - s_lastAutoSaveTickMs) / 1000.0 : 0.0;
        s_lastAutoSaveTickMs = nowMs;
        bool canAdvance = _gameStarted && !_paused && !WanMultiplayer.IsActive && !AndroidUi.IsMenuOpen;
        bool canCapture = canAdvance && MetalMax3.NativeGame.Service.NativeFieldService.CanSave;
        s_autoSaveManager.Tick(deltaSec, canAdvance, canCapture, () => CaptureAutoSavePayload(canCapture));
        if (s_autoSaveManager.ConsumeDirty())
        {
            PublishAutoSaveSlots();
        }
    }

    private static AutoSaveCapturePayload? CaptureAutoSavePayload(bool isSafe)
    {
        if (!LibRecomp.Savestate.Capture(out byte[] snapshot, out string captureMessage))
        {
            AndroidLog.Warn($"[AUTOSAVE] capture failed: {captureMessage}");
            return null;
        }
        if (!MetalMax3.NativeGame.Service.NativeFieldService.CanSave)
        {
            return null;
        }
        byte[] packaged = SaveExtensions.CapturePackage(snapshot);
        int shotW = 0, shotH = 0;
        byte[]? shotRgba = null;
        if (_renderer is not null)
        {
            try
            {
                _renderer.Render(FrameRenderer.Width, FrameRenderer.Height);
                var shot = _renderer.TakeScreenshot();
                if (shot is not null && shot.Width > 0 && shot.Height > 0 && shot.Pixels.Length > 0)
                {
                    shotW = shot.Width;
                    shotH = shot.Height;
                    shotRgba = shot.Pixels;
                }
            }
            catch (Exception ex)
            {
                AndroidLog.Warn($"[AUTOSAVE] screenshot failed: {ex.Message}");
            }
        }
        return new AutoSaveCapturePayload
        {
            PackagedSnapshot = packaged,
            IsSafe = isSafe,
            ShotWidth = shotW,
            ShotHeight = shotH,
            ShotRgba = shotRgba,
        };
    }

    public static void LoadAutoSave(string id)
    {
        if (s_autoSaveManager is null || !s_autoSaveManager.TryGetStatePath(id, out string statePath))
        {
            AndroidUi.ShowToast("自动即时存档", "找不到指定的自动存档。", "warning", 3000);
            return;
        }
        LoadStateFromPath(statePath, "自动即时存档");
    }

    public static void DeleteAutoSave(string id)
    {
        bool ok = s_autoSaveManager is not null && s_autoSaveManager.DeleteEntry(id, out _);
        PublishAutoSaveSlots();
        AndroidUi.ShowToast("自动即时存档", ok ? "已删除该条自动存档。" : "删除自动存档失败。", ok ? "info" : "warning", 2400);
    }

    public static void PromoteAutoSave(string id, int arg)
    {
        int slot = ResolveSlot(arg);
        string msg = "";
        bool ok = s_autoSaveManager is not null && s_autoSaveManager.PromoteToManualSlot(id, slot, out msg);
        PublishSaveSlots();
        AndroidUi.ShowToast("自动即时存档", ok ? $"已转存到手动槽位 {slot}。" : msg, ok ? "info" : "warning", 2800);
    }

    public static void ToggleAutoSave(bool enabled)
    {
        Settings.AutoSaveEnabled = enabled;
        if (s_autoSaveManager is not null) s_autoSaveManager.Enabled = enabled;
        Settings.Save(AndroidPaths.SettingsPath);
        PublishAutoSaveSlots();
        AndroidUi.ShowToast("自动即时存档", enabled ? "已开启后台自动存档。" : "已关闭后台自动存档。", "info", 2200);
    }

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
        int written = Math.Min(utf8.Length, capacity - 1);
        System.Runtime.InteropServices.Marshal.Copy(utf8, 0, (IntPtr)dest, written);
        dest[written] = 0;
    }

    /// <summary>
    /// 给槽位抓一张游戏画面缩略图（与桌面端一致：低分辨率离屏渲染后复制，避免把窗口/UI 一起截进去）。
    /// 在 presenter 线程、AndroidUi.Update 的 action 回调里调用。
    /// </summary>
    private static bool TrySaveSlotScreenshot(int slot)
    {
        // 新快照已写入：先清掉旧缩略图，抓图失败时宁可显示“暂无截图”，也不能显示旧画面。
        SaveSlots.DeleteScreenshots(AndroidPaths.UserDir, slot);
        if (_renderer is null)
        {
            return false;
        }

        try
        {
            _renderer.Render(FrameRenderer.Width, FrameRenderer.Height);
            var shot = _renderer.TakeScreenshot();
            if (shot is null)
            {
                return false;
            }

            Directory.CreateDirectory(SaveSlots.DirectoryOf(AndroidPaths.UserDir));
            string path = SaveSlots.ScreenshotPathOf(AndroidPaths.UserDir, slot, DateTime.UtcNow.Ticks);
            var bitmap = global::Android.Graphics.Bitmap.CreateBitmap(
                shot.Width, shot.Height, global::Android.Graphics.Bitmap.Config.Argb8888!);
            if (bitmap is null)
            {
                return false;
            }

            var pixels = new int[shot.Width * shot.Height];
            for (int i = 0, p = 0; i < pixels.Length; i++, p += 4)
            {
                pixels[i] = (shot.Pixels[p + 3] << 24) | (shot.Pixels[p] << 16)
                            | (shot.Pixels[p + 1] << 8) | shot.Pixels[p + 2];
            }
            bitmap.SetPixels(pixels, 0, shot.Width, 0, 0, shot.Width, shot.Height);
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                bitmap.Compress(global::Android.Graphics.Bitmap.CompressFormat.Png!, 100, stream);
            }
            bitmap.Recycle();
            return true;
        }
        catch (Exception ex)
        {
            AndroidLog.Warn($"[STATE] screenshot slot {slot} failed: {ex.Message}");
            return false;
        }
    }

    private static int ResolveSlot(int arg) => arg is >= 1 and <= SaveSlots.Count ? arg : _saveSlot;

    /// <summary>原生 UI「保存即时存档」：捕获 CPU/内存快照 → 写盘 → 抓缩略图 → 刷新槽位列表。</summary>
    public static void SaveSlot(int arg)
    {
        int slot = ResolveSlot(arg);
        if (!_gameStarted)
        {
            AndroidUi.ShowToast("即时存档槽位", "游戏尚未开始，无法即时存档。", "warning", 3200);
            return;
        }

        // 暂停时游戏线程停在帧尾，VBlank 捕获钩子不会触发；先放行让它走到 VBlank 拿到快照，再恢复暂停。
        bool wasPaused = _paused;
        if (wasPaused)
        {
            SetPausedFromUi(false);
        }

        try
        {
            if (SaveSlots.SaveState(AndroidPaths.UserDir, slot, out string slotInfo, allowUnsafe: Settings.AllowUnsafeSavestate))
            {
                TrySaveSlotScreenshot(slot);
                PublishSaveSlots();
                AndroidLog.Info($"[STATE] saved slot {slot}: {slotInfo}");
                AndroidUi.ShowToast("即时存档槽位", slotInfo, "info", 2600);
            }
            else
            {
                AndroidLog.Error($"[STATE] save slot {slot} failed: {slotInfo}");
                AndroidUi.ShowToast("即时存档槽位", slotInfo, "warning", 3200);
            }
        }
        catch (Exception ex)
        {
            AndroidLog.Error($"[STATE] save slot {slot} threw", ex);
            AndroidUi.ShowToast("即时存档槽位", "保存即时存档失败。", "warning", 3200);
        }
        finally
        {
            if (wasPaused)
            {
                SetPausedFromUi(true);
            }
        }
    }

    /// <summary>原生 UI「读取即时存档」：校验快照 → 进程内停止并重建游戏线程 → 带快照启动（UI/渲染器不重启）。</summary>
    public static void LoadSlot(int arg)
    {
        int slot = ResolveSlot(arg);
        string statePath = SaveSlots.StatePathOf(AndroidPaths.UserDir, slot);
        LoadStateFromPath(statePath, $"槽位 {slot}");
    }

    private static void LoadStateFromPath(string statePath, string label)
    {
        if (!File.Exists(statePath))
        {
            AndroidUi.ShowToast("即时存档槽位", $"{label} 还没有即时存档。", "warning", 3000);
            return;
        }

        byte[] candidate;
        try
        {
            candidate = File.ReadAllBytes(statePath);
            if (!LibRecomp.Savestate.TryRead(candidate, out _, out _, out _, out _, out _, out string stateError))
            {
                AndroidLog.Error($"[STATE] invalid {label}: {stateError}");
                AndroidUi.ShowToast("即时存档槽位", $"{label} 的存档无效或版本不兼容。", "warning", 3600);
                return;
            }
        }
        catch (Exception ex)
        {
            AndroidLog.Error($"[STATE] read {label} failed", ex);
            AndroidUi.ShowToast("即时存档槽位", $"读取 {label} 失败。", "warning", 3600);
            return;
        }

        EnsureAudio();
        if (_gameStarted)
        {
            _paused = false;
            if (!Game.StopForReload())
            {
                AndroidLog.Error($"[STATE] stop for reload timed out ({label})");
                AndroidUi.ShowToast("即时存档槽位", $"读取 {label} 失败：当前游戏无法停止，请稍后重试。", "warning", 3600);
                return;
            }
            _gameStarted = false;
            Program.RegisterRecompiledSections();
        }

        s_pendingStatePath = statePath;
        bool ok = StartGame(message => AndroidLog.Error($"[STATE] load {label} start failed: {message}"), candidate);
        if (ok)
        {
            MetalMax3.Experimental.VehicleDogSeat.Reset();
            MetalMax3.Experimental.VehiclePassengerCombat.ResetTransfers();
            BattleAttackMemory.ResetBattle();
            MetalMax3.Experimental.BattleCommandBar.Reset();
            ResetBattleTransition();
            ResetFieldHdAndroid();
            AndroidLog.Info($"[STATE] loaded {label} in process");
            PublishSaveSlots();
            AndroidUi.ShowToast("即时存档槽位", $"已读取 {label}。", "info", 2600);
        }
        else
        {
            s_pendingStatePath = null;
            _gameStarted = false;
            AndroidUi.ShowToast("即时存档槽位", $"读取 {label} 失败。", "warning", 3200);
        }
    }

    public static void DeleteSlot(int arg)
    {
        int slot = ResolveSlot(arg);
        bool hadState = SaveSlots.HasState(AndroidPaths.UserDir, slot);
        bool deleted = SaveSlots.DeleteState(AndroidPaths.UserDir, slot, out string deleteMessage);
        AndroidLog.Info($"[STATE] delete slot {slot} ok={deleted} msg={deleteMessage}");
        PublishSaveSlots();
        string text = deleted
            ? $"已删除槽位 {slot} 的即时存档。"
            : hadState ? $"删除槽位 {slot} 的即时存档失败。" : $"槽位 {slot} 没有即时存档可删除。";
        AndroidUi.ShowToast("即时存档槽位", text, deleted ? "info" : "warning", deleted ? 2600 : 3000);
    }

    public static void SetSlot(int arg)
    {
        _saveSlot = arg is >= 1 and <= SaveSlots.Count ? arg : _saveSlot;
        AndroidLog.Info($"[STATE] set current slot {_saveSlot}");
        PublishSaveSlots();
        AndroidUi.ShowToast("即时存档槽位", $"当前槽位 {_saveSlot}/{SaveSlots.Count}", "info", 1400);
    }

    public static void NextSlot()
    {
        _saveSlot = _saveSlot % SaveSlots.Count + 1;
        PublishSaveSlots();
        AndroidUi.ShowToast("即时存档槽位", $"当前槽位 {_saveSlot}/{SaveSlots.Count}", "info", 1400);
    }

    public static void PrevSlot()
    {
        _saveSlot = _saveSlot <= 1 ? SaveSlots.Count : _saveSlot - 1;
        PublishSaveSlots();
        AndroidUi.ShowToast("即时存档槽位", $"当前槽位 {_saveSlot}/{SaveSlots.Count}", "info", 1400);
    }

    // -------------------------------------------------------- roguelike

    public static void StartRoguelikeFromUi()
    {
        if (MetalMax3.Roguelike.RoguelikeRuntime.HasRunResumeSave)
        {
            UiBridge.mm3_ui_hide_prelaunch();
            MetalMax3.Roguelike.RoguelikeRuntime.EnterResumePrompt();
            return;
        }
        MetalMax3.Roguelike.RoguelikeRuntime.PrepareDedicatedSave(resetToSeed: true);
        EnsureAudio();
        bool ok = StartGame(message => AndroidLog.Error("ROGUELIKE START ERROR: " + message));
        if (ok)
        {
            MetalMax3.Roguelike.RoguelikeRuntime.ShowBootCover();
        }
        else
        {
            UiBridge.mm3_ui_open_prelaunch();
        }
    }

    public static void HandleRoguelikeCommand(string command)
    {
        var outcome = MetalMax3.Roguelike.RoguelikeRuntime.HandleCommand(command ?? "", _gameStarted, Program.IsInBattleNow);
        if (outcome == MetalMax3.Roguelike.RogueCommandOutcome.SaveRunProgress)
        {
            if (_gameStarted && !Program.IsInBattleNow &&
                SaveSlots.SaveStateToPath(MetalMax3.Roguelike.RoguelikeRuntime.RunResumeStatePath, out string saveMsg))
            {
                MetalMax3.Roguelike.RoguelikeRuntime.WriteRunResumeJson();
                MetalMax3.Roguelike.RoguelikeRuntime.NotifyManualSaveComplete(true, "已保存远征进度（下次进入可继续）。");
                AndroidUi.ShowToast("肉鸽存档", "已保存当前远征进度。", "info", 2500);
                AndroidLog.Info($"[ROGUELIKE] {saveMsg}");
            }
            else
            {
                MetalMax3.Roguelike.RoguelikeRuntime.NotifyManualSaveComplete(false, "当前状态无法保存（请在大世界非战斗状态下保存）。");
            }
        }
        else if (outcome == MetalMax3.Roguelike.RogueCommandOutcome.ResumeSavedRun)
        {
            ReloadRoguelikeState(MetalMax3.Roguelike.RoguelikeRuntime.RunResumeStatePath,
                () => MetalMax3.Roguelike.RoguelikeRuntime.OnRunResumed(),
                "继续远征存档");
        }
        else if (outcome == MetalMax3.Roguelike.RogueCommandOutcome.StartFreshRun)
        {
            EnsureAudio();
            bool ok = StartGame(message => AndroidLog.Error("ROGUELIKE FRESH START ERROR: " + message));
            if (ok) MetalMax3.Roguelike.RoguelikeRuntime.ShowBootCover();
        }
        else if (outcome == MetalMax3.Roguelike.RogueCommandOutcome.LoadPreBattleSave)
        {
            ReloadRoguelikeState(MetalMax3.Roguelike.RoguelikeRuntime.PreBattleSavePath,
                () => MetalMax3.Roguelike.RoguelikeRuntime.OnPreBattleSaveRestored(),
                "读取战前即时存档");
        }
    }

    private static void ReloadRoguelikeState(string statePath, Action onSuccess, string label)
    {
        if (string.IsNullOrWhiteSpace(statePath) || !File.Exists(statePath))
        {
            AndroidUi.ShowToast("肉鸽存档", $"{label}失败：文件不存在。", "warning", 3000);
            return;
        }
        try
        {
            byte[] candidate = File.ReadAllBytes(statePath);
            EnsureAudio();
            if (_gameStarted)
            {
                _paused = false;
                if (!Game.StopForReload())
                {
                    AndroidLog.Error($"[ROGUELIKE] {label}: stop for reload timed out");
                    return;
                }
                _gameStarted = false;
                Program.RegisterRecompiledSections();
            }
            bool ok = StartGame(message => AndroidLog.Error($"[ROGUELIKE] {label} failed: {message}"), candidate);
            if (ok)
            {
                MetalMax3.Experimental.VehicleDogSeat.Reset();
                MetalMax3.Experimental.VehiclePassengerCombat.ResetTransfers();
                BattleAttackMemory.ResetBattle();
        MetalMax3.Experimental.BattleCommandBar.Reset();
                ResetBattleTransition();
                ResetFieldHdAndroid();
                onSuccess();
            }
            else
            {
                _gameStarted = false;
            }
        }
        catch (Exception ex)
        {
            AndroidLog.Error($"[ROGUELIKE] {label} exception", ex);
        }
    }

    public static void TickRoguelike()
    {
        if (!MetalMax3.Roguelike.RoguelikeRuntime.IsInitialized) return;
        bool inBattle = Program.IsInBattleNow;
        MetalMax3.Roguelike.RoguelikeRuntime.Tick(inBattle, _gameStarted);
        if (MetalMax3.Roguelike.RoguelikeRuntime.ConsumeDefeatReloadRequest() &&
            MetalMax3.Roguelike.RoguelikeRuntime.HasPreBattleSave)
        {
            ReloadRoguelikeState(MetalMax3.Roguelike.RoguelikeRuntime.PreBattleSavePath,
                () => MetalMax3.Roguelike.RoguelikeRuntime.OnDefeatAutoReloaded(),
                "战败自动读回整备存档");
        }
        if (MetalMax3.Roguelike.RoguelikeRuntime.ConsumeAutoSaveRequest() && _gameStarted && !inBattle)
        {
            if (SaveSlots.SaveStateToPath(MetalMax3.Roguelike.RoguelikeRuntime.RunResumeStatePath, out _))
            {
                MetalMax3.Roguelike.RoguelikeRuntime.WriteRunResumeJson();
                try
                {
                    if (!string.IsNullOrWhiteSpace(MetalMax3.Roguelike.RoguelikeRuntime.PreBattleSavePath))
                        File.Copy(MetalMax3.Roguelike.RoguelikeRuntime.RunResumeStatePath,
                            MetalMax3.Roguelike.RoguelikeRuntime.PreBattleSavePath, overwrite: true);
                }
                catch { }
            }
        }
        if (AndroidUi.Ready)
        {
            bool open = UiBridge.mm3_ui_is_roguelike_open();
            if (open) MetalMax3.Roguelike.RoguelikeRuntime.NotifyOverlayOpenedExternally();
            else MetalMax3.Roguelike.RoguelikeRuntime.NotifyOverlayClosedExternally();
        }
    }
}
