using Android.Content;
using Android.OS;
using Android.Provider;
using Android.Views;
using LibRecomp;
using NDSRenderer;
using NTRModern;

namespace MetalMax3.Android;

/// <summary>
/// Android game host (plan §7.4, §9). Owns the renderer, the frame submission hook, the present loop and the
/// Android lifecycle state machine.
/// <para>
/// The desktop host in <c>src/host/Program.cs</c> keeps its SDL pipeline; this class only reuses the
/// platform-neutral pieces: the recompiled-code patches (<c>Program.Patches.cs</c>), the runtime assemblies and
/// <see cref="NDSRenderer.FrameRenderer"/>.
/// </para>
/// </summary>
internal static unsafe class AndroidHost
{
    private const string GameId = "mm3";
    private const string RomSha1 = "BAC7455BFDB8F350E3F36E6CC7DAAB0E035847E0";
    private const string InternalName = "METALMAX3";

    /// <summary>
    /// 出厂默认的渲染开关：混合 2D(bit3=8，BG 平面由 CPU 线程预合成) + 对应的 CPU 合成线程。
    /// 实测画面与 GPU 原路径差异 0.1~0.2%(噪声)，BG 重的场景 gpuWait 约减半。
    /// 需要对照基线时用广播关掉：`--ei debugflags 0 --ez cpu2d false`。
    /// </summary>
    static AndroidHost()
    {
        NDSRenderer.FrameRenderer.DebugFlags = 8u;
        NDSRenderer.FrameRenderer.UseCpuComposition = true;
        // 硬件 3D 默认开启（阶段 2 已在小米平板 5 通过 97.34% IoU 与 60 秒稳定性验收）；可通过 `--ez hw3d false` 回退 Compute 3D。
        NDSRenderer.FrameRenderer.Hw3DEnabled = true;
        // 解锁几何引擎 FIFO 周期阻塞与 GXSTAT 忙等，避免每帧在 0x0201E51C 处空转自旋。
        NTRModern.GeometryDebug.UnlockGeometryCycles = true;
        // 每个模拟线程(Game/ARM9/ARM7/客体内线程)启动时自动把全部模拟线程钉到大核 4~7，
        // 不再依赖 DiagReceiver 广播触发。
        NTRModern.HostTuning.OnEmulationThreadStarted = () => ApplyCpuAffinity();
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
    private static volatile bool _initCancelled;

    /// <summary>True once the Vulkan renderer and the native UI are up; the progress view hides then.</summary>
    public static bool RendererReady => _surfaceReady && _renderer is not null;

    /// <summary>启动遮罩上展示的实时初始化/热编译进度提示。</summary>
    public static volatile string StartupStatusText = "正在初始化渲染器…\n\n首次启动需要编译着色器与预热引擎\n之后启动会复用缓存，快很多";

    private static Thread? _presentThread;
    private static Context? _context;

    public static AndroidSettings Settings { get; } = new();

    public static VirtualPadView? VirtualPad { get; set; }

    public static bool IsGameStarted => _gameStarted;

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
        SaveNow();
        System.Environment.Exit(0);
    }

    public static void RequestRestart()
    {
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
        AndroidLog.Initialize();
        if (s_initialized)
        {
            AndroidLog.Info("Android host init: already initialised, reusing the process-wide state");
            return;
        }

        s_initialized = true;
        AndroidLog.Info($"Android host init: data={AndroidPaths.DataDir}");

        Settings.Load(Path.Combine(AndroidPaths.DataDir, "android.ini"));

        // Thread handoffs are a futex round trip on Android; the desktop default of one scanline of lead costs tens
        // of thousands of handoffs per emulated second. Four scanlines cuts that several-fold while keeping the two
        // CPUs within ~1/65 of a frame of each other.
        Video.SyncLeadLines = 8;
        NTRModern.HostTuning.HandoffSpin = 1500;
        AndroidLog.Info($"sync lead: {Video.SyncLeadLines} line(s), handoff spin: {NTRModern.HostTuning.HandoffSpin}");

        FrameRenderer.LogSink = AndroidLog.Info;
        // Reuse the driver's compiled pipelines across runs: shader compilation dominates the Android startup wait.
        // Persist into DataDir (filesDir) rather than CacheDir so MIUI does not evict it.
        FrameRenderer.DefaultPipelineCachePath = Path.Combine(AndroidPaths.DataDir, "vk-pipelines.cache");

        Game.RegisterConfigPath(AndroidPaths.DataDir);
        Game.Register(new GameEntry(GameId, InternalName, RomSha1, SaveType.EEPROM64K));

        Program.RegisterRecompiledSections();
        Program.InstallCleanPatches();

        LibRecomp.Game.OnMissingFunction = OnMissingFunction;

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AndroidLog.Error("Unhandled exception", e.ExceptionObject as Exception ?? new Exception("unknown"));

        Video.FrameFinished += OnFrameFinished;
        Sound.SamplesReady += OnSamplesReady;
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
        string temp = Path.Combine(AndroidPaths.RomDir, "incoming.nds");
        try
        {
            Directory.CreateDirectory(AndroidPaths.RomDir);
            using (var output = File.Create(temp))
            {
                input.CopyTo(output);
            }

            var error = Game.SelectROM(temp, GameId);
            if (error != ROMValidationError.Good)
            {
                TryDelete(temp);
                return (false, error switch
                {
                    ROMValidationError.FailedToOpen => "无法读取该文件。",
                    ROMValidationError.NotAROM => "这不是一个 NDS ROM 文件。",
                    ROMValidationError.IncorrectROM => "这不是《重装机兵3》的 ROM。",
                    ROMValidationError.IncorrectVersion => "ROM 版本不匹配（必须是本项目重编译所用的那个版本）。",
                    _ => "ROM 校验失败。",
                });
            }

            // Game.SelectROM already stored the authoritative copy at filesDir/mm3.nds.
            TryDelete(temp);
            AndroidLog.Info($"ROM imported: {displayName} (sha1={RomSha1})");
            return (true, "ROM 导入成功。");
        }
        catch (Exception e)
        {
            AndroidLog.Error("ROM import failed", e);
            TryDelete(temp);
            return (false, $"导入失败：{e.Message}");
        }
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
            return (false, "导出失败：" + e.Message);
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

    /// <summary>Copies the app's log files to the external files dir for <c>adb pull</c>.</summary>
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
            foreach (string file in Directory.EnumerateFiles(AndroidPaths.LogDir))
            {
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
                copied++;
            }

            return copied > 0
                ? (true, $"已导出 {copied} 个日志到\n{target}")
                : (false, "没有日志文件可导出。");
        }
        catch (Exception e)
        {
            AndroidLog.Error("Export logs failed", e);
            return (false, "导出失败：" + e.Message);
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

    public static bool StartGame(Action<string> onError)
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

        bool ok = Game.Start(GameId, model, userSettings, message =>
        {
            AndroidLog.Error("GAME ERROR: " + message);
            onError(message);
        });

        if (ok)
        {
            _gameStarted = true;
            _paused = false;
            // 在 UI 线程预创建（继承主线程宽掩码），随后线程自己钉小核；避免从已钉大核的模拟线程创建后继承大核掩码。
            EnsureCpu2dWorker();
            AndroidLog.Info("Game started.");
        }
        else
        {
            AndroidLog.Error("Game.Start returned false.");
        }

        return ok;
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
        try
        {
            var createSurface = AndroidVulkan.CreateSurfaceFactory(_nativeWindow, (w, h) =>
            {
                if (w > 0) _width = w;
                if (h > 0) _height = h;
            });

            var renderer = new FrameRenderer(AndroidVulkan.InstanceExtensions, createSurface, new UiBridge.VulkanRenderHooks(),
                AndroidVulkan.NativeContext);
            renderer.MaxRenderScale = (uint)Settings.RenderScale;
            int scale3d = Math.Clamp(Settings.RenderScale3D, 1, 4);
            NTRModern.GeometryDebug.RenderScale3D = scale3d;
            renderer.SetScale3D(scale3d);
            renderer.SetHighRefreshMode(Settings.Fps120Experimental);
            renderer.SetDisplayOptions(EffectiveSizing(), ViewOptions());

            if (_initCancelled)
            {
                // The surface went away while we were compiling; throw the half-built renderer away.
                renderer.Dispose();
                AndroidLog.Info("Renderer init cancelled (surface lost)");
                return;
            }

            _renderer = renderer;

            StartupStatusText = "正在预热核心引擎（热编译）…";
            WarmupHotMethods();

            _surfaceReady = true;

            AndroidUi.SetViewport(_width, _height, UiDensity());
            AndroidUi.Initialize();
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

        // If the renderer is still being built (shader compilation), tell it to discard its work and wait for it:
        // disposing a half-initialised renderer from two threads is what aborted the process before.
        _initCancelled = true;
        WaitForInit(20000);

        WaitForParked(500);

        _running = false;
        _presentThread?.Join(1500);
        _presentThread = null;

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
        _paused = true;
        _audio?.Pause();
        SaveNow();
        AndroidLog.Info("Paused.");
    }

    public static void OnResume()
    {
        _audio?.Resume();
        if (_surfaceReady)
        {
            _paused = false;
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
            }
        }
        catch (Exception e)
        {
            AndroidLog.Error("Save failed", e);
        }
    }

    public static void Shutdown()
    {
        _paused = true;
        _running = false;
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

    private static volatile bool _frozen;

    /// <summary>
    /// Diagnostics: park emulation while keeping the presenter alive, and force the shader passes to re-run on every
    /// present. That yields a frozen, repeatable GPU benchmark scene - cross-scene numbers are not comparable (the
    /// same build measured 66 ms and 140 ms in different scenes).
    /// </summary>
    /// <summary>
    /// 把本轮调试期间可能打开的开关全部复位（渲染阶段关断 / 渲染调试位 / 强制重绘 / 模拟丢包 / FIFO 录制）。
    /// 方便在"调过参之后"一键回到出厂状态，避免把调试状态当成 bug。
    /// </summary>
    public static void ResetDebugSwitches()
    {
        NDSRenderer.FrameRenderer.DebugSkipMask = 0;
        // bit3(8) = 混合 2D 平面快速路径，现在是默认开启的优化，复位时保留它。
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
    /// 诊断:把一帧合成 WM 命令从 ARM9 侧塞进 IPC FIFO，用来验证"IPC 钩子 → WM 解码器"整条链路。
    /// 只写 FIFO，不碰游戏逻辑（配合 --ez wanwm 使用）。
    /// </summary>
    /// <summary>解除模拟线程的核绑定（A/B 对照用）。</summary>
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
    /// 模拟吞吐基准：关掉渲染，测量"每真实秒模拟了多少 ARM9 周期"。
    /// <para>
    /// 这个指标直接反映模拟器核心的速度，不受帧 pacing、场景复杂度、渲染负载影响，
    /// 是做性能优化时唯一可靠的对照组（fps 在本机会因降频抖动 2 倍以上）。
    /// </para>
    /// </summary>
    public static void StartEmulationBenchmark(int seconds)
    {
        if (seconds <= 0)
        {
            return;
        }

        NDSRenderer.FrameRenderer.DebugSkipMask |= 15;   // 关掉 2D 扫描/Blit/hooks/clear
        _benchSeconds = seconds;
        _benchStartCycles = NTRModern.ARM9.Scheduler.Cycles;
        _benchStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        AndroidLog.Info($"emubench: start ({seconds}s, rendering skipped)");
    }

    /// <summary>在帧回调里检查是否到点；到点打印吞吐并结束。</summary>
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
        double realTime = perSecond / 67027964.0;   // DS 的 67.03MHz

        AndroidLog.Info($"emubench: {cycles} cycles in {elapsed:F2}s = {perSecond / 1e6:F1}M cycles/s " +
                        $"({realTime:F2}x real-time)");
        _benchSeconds = 0;
    }
    /// <summary>把模拟线程钉到大核（由 MainActivity 在游戏启动后调用，可重复调用）。</summary>
    public static string ApplyCpuAffinity()
    {
        string report = CpuAffinity.Apply();
        AndroidLog.Info(report);
        return report;
    }
    /// <summary>诊断:扫主存找疑似 WMStatus。</summary>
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
    /// <summary>诊断/UI:调整音量与静音（立即应用到音频输出）。</summary>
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
    private static readonly object _cpu2dLock = new();
    private static readonly System.Threading.AutoResetEvent _cpu2dSignal = new(false);
    private static VideoFrame? _cpu2dPending;
    private static Thread? _cpu2dWorker;
    // 合成线程先写普通托管数组（完全命中 L1/L2），整帧完成后一次性连续拷到 staging 槽位。
    private static readonly uint[] _cpu2dScratch =
        new uint[NTRModern.CpuScanline.BgPlaneWidth * NTRModern.CpuScanline.BgPlaneHeight];

    /// <summary>按需启动 CPU 2D 合成线程（§7.8）。</summary>
    private static void EnsureCpu2dWorker()
    {
        if (_cpu2dWorker is not null)
        {
            return;
        }
        _cpu2dWorker = new Thread(Cpu2dWorkerLoop) { IsBackground = true, Name = "mm3-cpu2d" };
        _cpu2dWorker.Start();
    }

    /// <summary>独立合成线程:取最新发布的帧、单线程顺序合成双引擎（避免 CpuScanline 静态缓存竞态）、统计耗时。</summary>
    private static void Cpu2dWorkerLoop()
    {
        // 钉到大核 [4,5]（与 ARM9 的独享核心隔离），避免小核 20ms+ 拖慢 2D 合成。
        AndroidLog.Info(CpuAffinity.Apply(raisePriority: false));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (_running)
        {
            _cpu2dSignal.WaitOne(100);
            VideoFrame? frame;
            lock (_cpu2dLock)
            {
                frame = _cpu2dPending;
                _cpu2dPending = null;
            }
            if (frame is null)
            {
                continue;
            }
            var renderer = _renderer;
            if (renderer is null)
            {
                Thread.Sleep(1);
                continue;
            }

            int slot = -1;
            while (_running && !renderer.TryAcquireBgPlaneSlot(out slot))
            {
                Thread.Sleep(1);
            }
            if (!_running)
            {
                break;
            }

            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            // 顺序合成双引擎到托管数组（完全命中 L1/L2 且无静态缓存竞态），整帧完成后一次性连续拷入空闲 staging 槽位。
            NTRModern.CpuScanline.ComposeBgPlanes(frame, _cpu2dScratch);
            Span<uint> target = renderer.GetBgPlaneSlotSpan(slot);
            if (target.Length < _cpu2dScratch.Length)
            {
                Thread.Sleep(1);
                continue;
            }

            _cpu2dScratch.AsSpan().CopyTo(target);
            renderer.PublishBgPlaneSlot(slot);

            _cpu2dTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            _cpu2dFrames++;
            long now = System.Environment.TickCount64;
            if (now - _cpu2dLastLog >= 1000 && _cpu2dFrames > 0)
            {
                double ms = _cpu2dTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / _cpu2dFrames;
                var kinds = NTRModern.CpuScanline.LastKinds;
                var disp = NTRModern.CpuScanline.LastDispControl;
                AndroidLog.Info($"cpu2d(thread): {ms:F2} ms/frame ({_cpu2dFrames} frames, both engines) " +
                                $"dispA=0x{disp[0]:X2} dispB=0x{disp[1]:X2} " +
                                $"kindsA={kinds[0]}/{kinds[1]}/{kinds[2]}/{kinds[3]} " +
                                $"kindsB={kinds[4]}/{kinds[5]}/{kinds[6]}/{kinds[7]} (1=text 2=affine 3=ext 4=large 5=3D)");
                if (NTRModern.CpuScanline.LastLineFallbacks > 0)
                {
                    AndroidLog.Warn($"cpu2d: {NTRModern.CpuScanline.LastLineFallbacks} 行/层没有 CPU 结果，已回落 VRAM");
                }
                _cpu2dTicks = 0;
                _cpu2dFrames = 0;
                _cpu2dLastLog = now;
            }
        }
    }

    private static void OnFrameFinished(VideoFrame frame)
    {
        // Kept for the CPU-scanline 2D experiment (needs the same per-line register/VRAM snapshot the shader reads).
        _lastFrame = frame;

        PollEmulationBenchmark();

        // Drive the wireless protocol adapter per-frame tick (no-op unless a session is active).
        NTRModern.Wireless.WirelessSession.OnFrame();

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

        // §7.3 第 2 步（仅测时）:开关打开时在模拟线程上跑一次 CPU 合成，量它和模拟并行时的真实成本。
        // 不接渲染路径（画面仍由 GPU 出），只统计耗时。
        // 只有 debugFlags bit3 真正用平面时才需要 CPU 合成，避免白烧一个线程。
        if (NDSRenderer.FrameRenderer.UseCpuComposition && (NDSRenderer.FrameRenderer.DebugFlags & 8u) != 0)
        {
            // §7.8 第 1 步:模拟线程只"发布最新帧"（几乎零成本），合成放到独立线程。
            // 这样 CPU 2D 的成本与模拟重叠，而不是叠加（§7.7 的测量结论）。
            EnsureCpu2dWorker();
            lock (_cpu2dLock)
            {
                _cpu2dPending = frame;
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
            renderer.Submit(frame, EffectiveSizing(), Margins, 0, null, ViewOptions());
            RecordSubmitTiming(submitStart);
            Interlocked.Increment(ref _frameCount);
            _frameAvailable.Set();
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
        ApplyCpuAffinity();
        long lastIdlePresentMs = 0;
        while (_running && _surfaceReady)
        {
            PollInput();

            if (_paused)
            {
                Thread.Sleep(16);
                continue;
            }

            var renderer = _renderer;
            if (renderer is null)
            {
                Thread.Sleep(16);
                continue;
            }

            // 无新游戏帧时：若 UI 打开或尚未进游戏，将纯 UI 呈现限频到 ~60Hz（避免 700+ FPS 空转引发发热降频与核7屏蔽）；
            // 若 UI 也未打开，则等待新帧信号（100ms 兜底刷新）。
            long submittedNow = Interlocked.Read(ref _frameCount);
            long tickNow = System.Environment.TickCount64;
            bool hasNewGameFrame = submittedNow != _lastPresentedFrame;
            bool uiActive = !_gameStarted || AndroidUi.IsUiOpen;
            long sinceLastPresent = tickNow - lastIdlePresentMs;
            bool needPresent = hasNewGameFrame ||
                               _screenshotPending ||
                               NDSRenderer.FrameRenderer.DebugForceRender ||
                               (uiActive ? sinceLastPresent >= 16 : sinceLastPresent >= 100);
            if (!needPresent)
            {
                int waitMs = uiActive ? (int)Math.Clamp(16 - sinceLastPresent, 1, 16) : 16;
                _frameAvailable.WaitOne(waitMs);
                continue;
            }

            try
            {
                _lastPresentedFrame = submittedNow;
                lastIdlePresentMs = tickNow;
                renderer.Present(_width, _height);

                if (_screenshotPending)
                {
                    _screenshotPending = false;
                    SaveRendererScreenshot(renderer);
                }
                // Telemetry once per second (time based, not present based: a stalled loop must still report).
                // gameFps = 模拟器逻辑帧率；displayFps = GPU 实际新帧渲染率；presentFps = swapchain 提交率。
                ++_presentCount;
                long now = System.Environment.TickCount64;
                if (_lastPerfMs != 0 && now - _lastPerfMs >= 1000)
                {
                    long submits = Interlocked.Read(ref _frameCount);
                    long presents = _presentCount;
                    double dt = (now - _lastPerfMs) / 1000.0;
                    double gameFps = (submits - _lastPerfSubmits) / dt;
                    double presentFps = (presents - _lastPerfPresents) / dt;
                    double frameMs = gameFps > 0.01 ? 1000.0 / gameFps : 0.0;
                    (double submitMs, double intervalMs, long measured) = TakeSubmitTiming();
                    double bgCopyMs = TakeBgCopyTiming();
                    renderer.TakeGpuWaitStats(out double gpuAvg, out double gpuP95, out int gpuFrames);
                    double displayFps = gpuFrames / dt;
                    renderer.TakeFast2DStats(out long fast2dFrames, out long drawFrameFrames);
                    double fast2dPercent = drawFrameFrames > 0 ? fast2dFrames * 100.0 / drawFrameFrames : 0;
                    renderer.TakeHw3DStats(out long hw3dFrames, out long hw3dDrawFrames, out double hw3dPackMs);
                    double hw3dPercent = drawFrameFrames > 0 ? hw3dFrames * 100.0 / drawFrameFrames : 0;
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
                    // 对齐 AGENTS.md §4 口径：叠加层 FPS 取 min(VBlank FPS, GPU Present FPS)，避免 SkipUnchangedFrame 导致显示虚低。
                    _lastFps = (float)(_gameStarted
                        ? Math.Min(gameFps, presentFps)
                        : presentFps);
                    AndroidLog.Info($"perf: gameFps={gameFps:F1} displayFps={displayFps:F1} presentFps={presentFps:F1} frameMs={frameMs:F1} " +
                                    $"gpuWaitMs={NDSRenderer.FrameRenderer.LastWaitGpuMs:F1} " +
                    $"presentCallMs={NDSRenderer.FrameRenderer.LastPresentCallMs:F1} " +
                                    $"presentMs={NDSRenderer.FrameRenderer.LastPresentMs:F1} " +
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
                                    $"hw3d={hw3dPercent:F0}% hw3dPackMs={hw3dPackMs:F2} " +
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
        Keypad.Pressed = buttons;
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
                for (int r = 0; r < 24 && r < leftSpan.Length; r++)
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
        _ => ScreenSizing.Even,
    };

    private static ViewOptions ViewOptions() => new(
        (PipCorner)Settings.PipCorner,
        Settings.PipPercent,
        (GraphicsFilter)Settings.Filter,
        Settings.PipPreferOutside,
        Program.IsInBattleNow,
        Settings.BattleHudSplit);

    /// <summary>Touch on the game surface: map to an NDS stylus position (plan §8.4).</summary>
    /// <summary>
    /// Touch on the game surface. The RmlUi layer gets first refusal (so menus, sliders and scrolling work with a
    /// finger); whatever it does not consume becomes NDS stylus input on the bottom screen.
    /// </summary>
    /// <param name="phase">0 = down, 1 = move, 2 = up/cancel.</param>
    public static void HandleGameTouch(float x, float y, int phase)
    {
        if (AndroidUi.Ready && AndroidUi.Pointer(phase, x, y))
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

    /// <summary>诊断:读回着色器记录的"BG 快速路径 vs 原路径"不一致样本（`--ez bgdump true`）。</summary>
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

    /// <summary>清空诊断记录。</summary>
    public static void ClearBgDiag() => _renderer?.ClearDiag();
    /// <summary>
    /// 诊断:把已发布的 BG 平面与逐像素精确版逐点对比（纯 CPU 自比对）。
    /// `am broadcast -a io.github.mm3recomp.diag --ez cpudump true` 触发。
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
    /// Diagnostics: start/stop a cross-platform wireless session. `host` listens, `guest` dials.
    /// Example: `--ez wanhost true --ei wanport 7777 --es wanroom ABC123`.
    /// </summary>
    /// <summary>把文本放进系统剪贴板（房号一键复制）。</summary>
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

    /// <summary>读系统剪贴板（供将来"从剪贴板加入"使用）。</summary>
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
        EnsureFileSubscription();
        if (!s_fileSubscribed)
        {
            s_fileSubscribed = true;
            NTRModern.Wireless.WirelessSession.FileReceived += OnPeerFileReceived;
        }

        bool ok = NTRModern.Wireless.WirelessSession.Start(hostAddress, port, roomCode, isHost, out string? error);
        AndroidLog.Info($"wan: start host={isHost} addr={hostAddress}:{port} room={roomCode} ok={ok} err={error}");
    }

    /// <summary>把本机存档发给对端（共享存档）。对端只会落盘成新文件，不会覆盖自己的存档。</summary>
    public static (bool Ok, string Message) SendSaveToPeer()
    {
        try
        {
            string save = Path.Combine(AndroidPaths.SavesDir, "mm3.sav");
            if (!File.Exists(save))
            {
                return (false, "本机还没有存档文件");
            }

            byte[] data = File.ReadAllBytes(save);
            bool ok = NTRModern.Wireless.WirelessSession.SendFile(data);
            AndroidLog.Info($"wan: send save bytes={data.Length} ok={ok}");
            return (ok, ok ? $"已发送存档（{data.Length} 字节）" : "未连接，无法发送");
        }
        catch (Exception e)
        {
            AndroidLog.Error("wan: send save failed", e);
            return (false, "发送失败");
        }
    }

    /// <summary>
    /// 把收到的存档导入为当前存档。导入前先把现有存档备份成 .bak，任何一步失败都保持原位。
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
            return (true, $"已导入 {Path.GetFileName(newest)}（{size} 字节），重启游戏生效；原存档已备份为 .bak");
        }
        catch (Exception e)
        {
            AndroidLog.Error("wan: import received save failed", e);
            return (false, "导入失败");
        }
    }
    /// <summary>收到对端存档:落盘为带时间戳的新文件，绝不覆盖本机存档。</summary>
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
    /// <summary>Diagnostics/UI: send a chat line over the current session.</summary>
    public static (bool Ok, string Message) SendWirelessChat(string text)
    {
        bool ok = NTRModern.Wireless.WirelessSession.SendChat(text);
        AndroidLog.Info($"wan: chat send ok={ok} text={text}");
        return (ok, ok ? "已发送" : "未连接，无法发送");
    }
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
    /// <summary>Creates a room: listens on the LAN and shows the generated 6-character code.</summary>
    public static (bool Ok, string Message) CreateWirelessRoom()
    {
        if (NTRModern.Wireless.WirelessSession.Active)
        {
            return (false, "已经在房间里");
        }

        string code = Random.Shared.Next(0, 1_000_000).ToString("D6");
        bool ok = NTRModern.Wireless.WirelessSession.Start("0.0.0.0", WirelessPort, code, isHost: true, out string? error);
        if (!ok)
        {
            return (false, error ?? "创建失败");
        }

        AndroidLog.Info($"wan: room created code={code} port={WirelessPort}");
        return (true, $"房间号 {code}（同一局域网）");
    }

    /// <summary>Joins a room by code: LAN broadcast discovery, no IP entry needed.</summary>
    /// <summary>
    /// Joins a room. Two input forms are accepted in the same field, so no extra UI is needed:
    /// <list type="bullet">
    /// <item><c>123456</c> - a 6-character room code: LAN broadcast + subnet sweep discovery.</item>
    /// <item><c>192.168.1.6:7777</c> or <c>100.101.102.103</c> - an explicit host address, which is what you use over
    /// an overlay network (Tailscale/ZeroTier), where broadcast discovery cannot work.</item>
    /// </list>
    /// </summary>
    public static (bool Ok, string Message) JoinWirelessRoom(string code)
    {
        EnsureFileSubscription();
        if (NTRModern.Wireless.WirelessSession.Active)
        {
            return (false, "已经在房间里");
        }

        string input = (code ?? "").Trim();
        if (input.Length == 0)
        {
            // 面板的"从剪贴板加入"在安卓上没有原生剪贴板桥，会传空串进来——这里直接读系统剪贴板。
            input = ReadClipboard().Trim();
            AndroidLog.Info($"wan: join with empty code, clipboard=[{input}]");
        }

        if (input.Length == 0)
        {
            return (false, "请输入房间号或对方地址（剪贴板也是空的）");
        }

        // Explicit address wins: "1.2.3.4", "1.2.3.4:7777", or "[::1]:7777".
        string address = input;
        int port = WirelessPort;
        int colon = input.LastIndexOf(':');
        if (colon > 0 && input.IndexOf(':') == colon)
        {
            address = input[..colon];
            if (int.TryParse(input[(colon + 1)..], out int parsedPort) && parsedPort > 0 && parsedPort < 65536)
            {
                port = parsedPort;
            }
        }

        bool looksLikeAddress = System.Net.IPAddress.TryParse(address.Trim('[', ']'), out _);
        string room = looksLikeAddress ? "" : input;
        string connectTo = looksLikeAddress ? address.Trim('[', ']') : "auto";

        bool ok = NTRModern.Wireless.WirelessSession.Start(connectTo, port, room, isHost: false, out string? error);
        if (!ok)
        {
            return (false, error ?? "加入失败");
        }

        AndroidLog.Info($"wan: joining address={connectTo}:{port} room='{room}' " +
                        $"({(looksLikeAddress ? "explicit address" : "LAN discovery")})");
        return (true, looksLikeAddress
            ? $"正在连接 {connectTo}:{port}…"
            : $"正在加入 {room}（同一局域网）…");
    }


    private const int WirelessPort = 7777;
    public static void StopWireless()
    {
        NTRModern.Wireless.WirelessSession.Stop();
        AndroidLog.Info("wan: stopped");
    }

    /// <summary>
    /// Diagnostics: push synthetic words through the same interceptor the emulator uses, so the outbound half of the
    /// FIFO wiring can be verified without the game being in wireless mode (single player emits no ARM9 words at all).
    /// </summary>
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
    /// <summary>Diagnostics: log the live session counters (words forwarded both ways).</summary>
    public static void ReportWireless()
    {
        var session = NTRModern.Wireless.WirelessSession.Active;
        AndroidLog.Info($"wan: packets={NTRModern.Wireless.WirelessSession.DebugPacketsSent} " +
                        $"hello={NTRModern.Wireless.WirelessSession.DebugHelloSent} " +
                        $"link={NTRModern.Wireless.WirelessSession.LinkKind} " +
                        $"active={session} state={NTRModern.Wireless.WirelessSession.State} " +
                        $"room={NTRModern.Wireless.WirelessSession.RoomCode} rtt={NTRModern.Wireless.WirelessSession.RoundTripMs}ms " +
                        $"sent={NTRModern.Wireless.WirelessSession.WordsSent} received={NTRModern.Wireless.WirelessSession.WordsReceived}");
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
                _renderer.MaxRenderScale = (uint)Settings.RenderScale;
                // Android never used to call this, so the 3D layer was always rasterised at DS-native 256x192 no
                // matter what "内部画质" said. Wire it to its own setting so "4x / 1024x768" is actually reachable.
                int scale3d = Math.Clamp(Settings.RenderScale3D, 1, 4);
                NTRModern.GeometryDebug.RenderScale3D = scale3d;
                _renderer.SetScale3D(scale3d);
                _renderer.SetHighRefreshMode(Settings.Fps120Experimental);
                _renderer.SetDisplayOptions(EffectiveSizing(), ViewOptions());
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
        Settings.PipPreferOutside = !Settings.PipPreferOutside;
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

    private static void SaveAndApply()
    {
        Settings.Save(Path.Combine(AndroidPaths.DataDir, "android.ini"));
        ApplyDisplayOptions();
        _audio?.SetVolume(Settings.Volume, Settings.Muted);
    }

    /// <summary>
    /// Cycles the internal render scale 1..4. 1 is DS-native (fastest), 2 is the default, higher values
    /// supersample more at a quadratic cost - the compute rasterizer is pixel-bound on a phone GPU.
    /// </summary>
    public static void CycleRenderScale()
    {
        Settings.RenderScale = Settings.RenderScale >= 4 ? 1 : Settings.RenderScale + 1;
        Settings.Save(Path.Combine(AndroidPaths.DataDir, "android.ini"));
        ApplyDisplayOptions();
        AndroidLog.Info($"render scale -> {Settings.RenderScale}x");
    }
}
