using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LibRecomp;
using NDSRenderer;
using NTRModern;

namespace MetalMax3;

internal static unsafe class Program
{
    private const string GameId = "mm3";
    private const string RomSha1 = "BAC7455BFDB8F350E3F36E6CC7DAAB0E035847E0";
    private const string Title = "Metal Max 3";

    private static readonly int[] DefaultCaptureMilestones = [150, 390, 600, 860, 1000, 1150, 1400, 1650];

    private static long s_frames;
    private static bool s_inBattle;
    private static bool s_suppressBattleHud;
    private static bool IsInBattle() => Volatile.Read(ref s_inBattle) && !Volatile.Read(ref s_suppressBattleHud);

    private static long s_prevFrameTs;
    private static double s_lastFrameMs;
    private static double s_maxFrameMs;
    private static int s_lastGc0 = GC.CollectionCount(0);
    private static int s_lastGc1 = GC.CollectionCount(1);
    private static int s_lastGc2 = GC.CollectionCount(2);
    private static int s_lastOvLoadInFrame = -1;
    private static readonly string PerfLogPath = Path.Combine(AppContext.BaseDirectory, "perf_spikes.log");
    private static uint s_lastDispA;
    private static uint s_lastDispB;
    private static uint s_lastBrightA;
    private static uint s_lastBrightB;
    private static uint s_lastBldA;
    private static uint s_lastBldB;
    private static uint s_lastDisp3d;
    private static int s_lastVramNz;
    private static int s_lastPalNz;
    private static int s_lastOamNz;

    private static nint _sdlWindow;
    private static int _width = 512;
    private static int _height = 768;
    private static volatile bool _running = true;
    private static volatile bool _emulationStarted;
    private static volatile bool _paused;
    private static int _stepRequests;
    private static bool _mouseDown;
    private static FrameRenderer? _renderer;
    private static SdlAudioOut? _audioOut;
    private static HostSettings _settings = new();
    private static string _settingsPath = "";
    private static string _dataFolder = "";
    private static string? _activeRomPath;
    private static bool _isFullscreen;
    private static bool _hasAppliedFirstScale;
    private static nint _activeGamepad;
    private static bool _prevFullscreenKey;
    private static bool _prevF2Key;
    private static bool _prevF3Key;
    private static bool _prevF4Key;
    private static bool _windowFocused = true;
    private static bool _fastForwarding;

    private static readonly ConcurrentQueue<(Mm3Action Action, int Arg, string? Path)> s_actionQueue = new();

    private static int CountNonZero(ReadOnlySpan<byte> span)
    {
        int nz = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] != 0) nz++;
        }
        return nz;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        int seconds = 0;
        bool hasSeconds = false;
        bool forceWindow = false;
        bool autoNewGame = false;
        bool autoStart = false;
        string? captureDir = null;
        string? romOverride = null;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--seconds" && i + 1 < args.Length && int.TryParse(args[i + 1], out int s))
            {
                seconds = s;
                hasSeconds = true;
                i++;
            }
            else if (args[i] == "--capture-dir" && i + 1 < args.Length)
            {
                captureDir = args[++i];
            }
            else if (args[i] == "--rom" && i + 1 < args.Length)
            {
                romOverride = args[++i];
            }
            else if (args[i] == "--window")
            {
                forceWindow = true;
            }
            else if (args[i] == "--auto-newgame")
            {
                autoNewGame = true;
            }
            else if (args[i] == "--autostart")
            {
                autoStart = true;
            }
        }

        bool headless = hasSeconds && !forceWindow;
        if (!string.IsNullOrEmpty(captureDir))
        {
            Directory.CreateDirectory(captureDir);
        }

        _dataFolder = Path.Combine(AppContext.BaseDirectory, "data");
        Directory.CreateDirectory(_dataFolder);
        _settingsPath = Path.Combine(_dataFolder, "settings.ini");
        _settings = HostSettings.Load(_settingsPath);
        if (!string.IsNullOrWhiteSpace(romOverride))
        {
            _settings.CustomRomPath = Path.GetFullPath(romOverride);
        }

        Game.RegisterConfigPath(_dataFolder);
        Game.Register(new GameEntry(GameId, "METALMAX3", RomSha1, SaveType.EEPROM64K));

        LibRecomp.ARM9.Recomp.RegisterSections(
            RecompiledFuncs.ARM9.Funcs.Sections, RecompiledFuncs.ARM9.Funcs.OverlaySections);
        LibRecomp.ARM7.Recomp.RegisterSections(
            RecompiledFuncs.ARM7.Funcs.Sections, RecompiledFuncs.ARM7.Funcs.OverlaySections);

        InstallCleanPatches();

        bool romReady = EnsureRomStored(romOverride);
        if (headless && !romReady)
        {
            Console.Error.WriteLine("No .nds ROM found. Place your Metal Max 3 ROM in the 'rom' or 'data' folder, or pass --rom <path>.");
            return 1;
        }

        if (headless)
        {
            if (!string.IsNullOrEmpty(captureDir))
            {
                _renderer = new FrameRenderer();
            }
        }
        else
        {
            if (!InitSdlWindow())
            {
                return 1;
            }

            string[] vkExts = GetSdlVulkanExtensions();
            _renderer = new FrameRenderer(vkExts, CreateVulkanSurface, new UiBridge.VulkanRenderHooks());
            TryLoadBattleBackdrop();

            var nativeSettings = _settings.ToNative();
            bool savedSkip = _settings.SkipLauncher;
            if (autoStart)
            {
                nativeSettings.SkipLauncher = 1;
            }
            if (!UiBridge.mm3_ui_init(_sdlWindow, &nativeSettings, &OnUiAction))
            {
                Console.Error.WriteLine("UI: mm3_ui_init failed.");
            }
            else
            {
                var synced = new UiBridge.Mm3UiSettings();
                UiBridge.mm3_ui_get_settings(&synced);
                _settings.FromNative(in synced);
                if (autoStart)
                {
                    _settings.SkipLauncher = savedSkip;
                    var restored = _settings.ToNative();
                    UiBridge.mm3_ui_set_settings(&restored);
                }
                ApplyWindowSettings();
                _renderer.SetDisplayOptions(GetEffectiveSizing(), GetViewOptions());
                var initTelemetry = BuildTelemetry(0.0f);
                UiBridge.mm3_ui_update(&initTelemetry);
            }

            _audioOut = new SdlAudioOut(Sound.SampleRate);
            Sound.SamplesReady += OnSamplesReady;
        }

        var margins = new FrameMargins();
        int engineBWordOffset = (VideoFrame.WordsPerLine - 4) / 2;
        uint prevDispA = uint.MaxValue, prevDispB = uint.MaxValue, prevBrightA = uint.MaxValue, prevBrightB = uint.MaxValue;
        int prevVramNz = -10000, prevPalNz = -10000;
        Video.FrameFinished += frame =>
        {
            long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
            long prevTs = Interlocked.Exchange(ref s_prevFrameTs, nowTs);
            double dtMs = prevTs > 0 ? (nowTs - prevTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency : 16.67;
            double submitMs = 0.0;
            if (_renderer is not null)
            {
                long subStart = System.Diagnostics.Stopwatch.GetTimestamp();
                margins.Clear();
                margins.Width = _settings.MarginWidth;
                if (margins.Width > 0)
                {
                    PopulateWidescreenBackgroundMargins(frame, margins);
                }
                ScreenSizing sizing = GetEffectiveSizing();
                _renderer.Submit(frame, sizing, margins, 0, null, GetViewOptions());
                submitMs = (System.Diagnostics.Stopwatch.GetTimestamp() - subStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
            long n = Interlocked.Increment(ref s_frames);
            s_lastFrameMs = dtMs;
            if (dtMs > s_maxFrameMs) s_maxFrameMs = dtMs;

            int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
            int dGc0 = gc0 - s_lastGc0, dGc1 = gc1 - s_lastGc1, dGc2 = gc2 - s_lastGc2;
            s_lastGc0 = gc0; s_lastGc1 = gc1; s_lastGc2 = gc2;
            int ovLoaded = Interlocked.Exchange(ref s_lastOvLoadInFrame, -1);

            if (n > 120 && dtMs >= 40.0)
            {
                string msg = $"[{DateTime.Now:HH:mm:ss.fff}] frame={n} dt={dtMs:F1}ms submit={submitMs:F1}ms gc=({dGc0},{dGc1},{dGc2}) ov={ovLoaded} battle={(IsInBattle() ? 1 : 0)} arm9PC=0x{LibRecomp.ARM9.Recomp.LastPC:X8}";
                Console.Error.WriteLine($"[PERF_SPIKE] {msg}");
                try { File.AppendAllText(PerfLogPath, msg + Environment.NewLine); } catch { }
            }
            if (autoNewGame && n >= 1060)
            {
                long phase = (n - 1060) % 40;
                if (phase == 0)
                {
                    long step = (n - 1060) / 40;
                    Buttons btn = (n < 1480 && step % 4 == 2) ? Buttons.Start : Buttons.A;
                    Keypad.Pressed = btn;
                    Console.Error.WriteLine($"AUTOPRESS frame={n} down={btn}");
                }
                else if (phase == 5)
                {
                    Keypad.Pressed = Buttons.None;
                }
            }
            s_lastDispA = frame.Lines[0];
            s_lastDispB = frame.Lines[engineBWordOffset];
            s_lastBldA = frame.Lines[20] & 0xFFFFu;
            s_lastBldB = frame.Lines[engineBWordOffset + 20] & 0xFFFFu;
            s_lastDisp3d = frame.Lines[24];
            s_lastBrightA = frame.Lines[27] & 0xFFFFu;
            s_lastBrightB = frame.Lines[engineBWordOffset + 27] & 0xFFFFu;
            s_lastVramNz = CountNonZero(frame.VRAM);
            s_lastPalNz = CountNonZero(frame.Palettes);
            s_lastOamNz = CountNonZero(frame.OAM);
            bool significant =
                s_lastDispA != prevDispA || s_lastDispB != prevDispB ||
                ((s_lastBrightA == 0) != (prevBrightA == 0)) ||
                ((s_lastBrightB == 0) != (prevBrightB == 0)) ||
                Math.Abs(s_lastVramNz - prevVramNz) >= 4096 ||
                Math.Abs(s_lastPalNz - prevPalNz) >= 32;
            if (n == 1 || (n % 30) == 0 || significant)
            {
                prevDispA = s_lastDispA;
                prevDispB = s_lastDispB;
                prevBrightA = s_lastBrightA;
                prevBrightB = s_lastBrightB;
                prevVramNz = s_lastVramNz;
                prevPalNz = s_lastPalNz;
                Console.Error.WriteLine(
                    $"FRAME n={n} dispA=0x{s_lastDispA:X8} dispB=0x{s_lastDispB:X8} " +
                    $"brightA=0x{s_lastBrightA:X4} brightB=0x{s_lastBrightB:X4} " +
                    $"vramNZ={s_lastVramNz} palNZ={s_lastPalNz} oamNZ={s_lastOamNz}");
            }

            while ((_paused || (_settings.PauseUnfocused && !_windowFocused)) && _running)
            {
                if (Interlocked.Exchange(ref _stepRequests, 0) > 0)
                {
                    break;
                }
                Thread.Sleep(10);
            }
        };

        using var errorSignal = new ManualResetEventSlim(false);
        Console.Error.WriteLine($"CLEAN HOST: starting (mode={(headless ? "headless" : "window")}, seconds={seconds})");

        bool StartEmulation()
        {
            if (_emulationStarted) return true;
            if (!Game.IsROMValid(GameId))
            {
                if (!EnsureRomStored(_settings.CustomRomPath))
                {
                    return false;
                }
            }
            var userSettings = new UserSettings("PLAYER", "", Language.English, 0, 1, 1);
            Model model = File.Exists(Path.Combine(_dataFolder, "saves", $"{GameId}.ds.firmware")) ? Model.DS : Model.DSLite;
            bool ok = Game.Start(GameId, model, userSettings, msg =>
            {
                Console.Error.WriteLine("GAME ERROR: " + msg);
                errorSignal.Set();
            });
            if (ok)
            {
                _emulationStarted = true;
            }
            return ok;
        }

        if (headless || hasSeconds || autoNewGame || autoStart || (_settings.SkipLauncher && romReady))
        {
            if (!StartEmulation())
            {
                Console.Error.WriteLine("CLEAN HOST: Game.Start returned false");
                CleanupAll();
                return 1;
            }
            if (autoStart && !headless)
            {
                UiBridge.mm3_ui_show_toast("info", "存档", "已加载所选 .sav 存档并启动游戏。", 2500);
            }
        }

        int nextMilestoneIdx = 0;
        var sw = Stopwatch.StartNew();
        long nextTickMs = 2000;

        if (headless)
        {
            long targetMs = seconds * 1000L;
            while (sw.ElapsedMilliseconds < targetMs && !errorSignal.IsSet)
            {
                errorSignal.Wait(40);
                long curFrame = Interlocked.Read(ref s_frames);

                if (!string.IsNullOrEmpty(captureDir) &&
                    nextMilestoneIdx < DefaultCaptureMilestones.Length &&
                    curFrame >= DefaultCaptureMilestones[nextMilestoneIdx])
                {
                    CaptureAndSaveFrame(captureDir, curFrame);
                    while (nextMilestoneIdx < DefaultCaptureMilestones.Length &&
                           curFrame >= DefaultCaptureMilestones[nextMilestoneIdx])
                    {
                        nextMilestoneIdx++;
                    }
                }

                if (sw.ElapsedMilliseconds >= nextTickMs)
                {
                    Console.Error.WriteLine(
                        $"TICK t={sw.ElapsedMilliseconds / 1000}s frames={curFrame} " +
                        $"arm9PC=0x{LibRecomp.ARM9.Recomp.LastPC:X8} arm7PC=0x{LibRecomp.ARM7.Recomp.LastPC:X8}");
                    nextTickMs += 2000;
                }
            }

            if (!string.IsNullOrEmpty(captureDir) && Interlocked.Read(ref s_frames) > 0)
            {
                CaptureAndSaveFrame(captureDir, Interlocked.Read(ref s_frames), isFinal: true);
            }
        }
        else
        {
            long targetMs = hasSeconds ? seconds * 1000L : long.MaxValue;
            long lastFpsTimeMs = sw.ElapsedMilliseconds;
            long lastFpsFrames = 0;
            float measuredFps = 0.0f;

            while (_running && !errorSignal.IsSet && sw.ElapsedMilliseconds < targetMs)
            {
                PumpSdlEvents();
                ProcessActionQueue(StartEmulation);
                PollSdlInputs();

                long nowMs = sw.ElapsedMilliseconds;
                if (nowMs - lastFpsTimeMs >= 500)
                {
                    long cur = Interlocked.Read(ref s_frames);
                    measuredFps = (float)((cur - lastFpsFrames) * 1000.0 / (nowMs - lastFpsTimeMs));
                    lastFpsFrames = cur;
                    lastFpsTimeMs = nowMs;
                }

                var telemetry = BuildTelemetry(measuredFps);
                UiBridge.mm3_ui_update(&telemetry);
                Sdl3Native.SDL_GetWindowSizeInPixels(_sdlWindow, out _width, out _height);
                _renderer?.Present(_width, _height);
            }
        }

        Console.Error.WriteLine(
            $"FINAL frames={Interlocked.Read(ref s_frames)} dispA=0x{s_lastDispA:X8} dispB=0x{s_lastDispB:X8} " +
            $"brightA=0x{s_lastBrightA & 0xFFFF:X4} brightB=0x{s_lastBrightB & 0xFFFF:X4} " +
            $"vramNZ={s_lastVramNz} palNZ={s_lastPalNz} oamNZ={s_lastOamNz} " +
            $"arm9PC=0x{LibRecomp.ARM9.Recomp.LastPC:X8} arm7PC=0x{LibRecomp.ARM7.Recomp.LastPC:X8}");

        if (!errorSignal.IsSet && _emulationStarted)
        {
            _paused = false;
            Game.Quit();
        }
        CleanupAll();
        return errorSignal.IsSet ? 1 : 0;
    }

    private static bool EnsureRomStored(string? romOverride)
    {
        if (Game.IsROMValid(GameId))
        {
            _activeRomPath ??= FindRomPath(romOverride, _dataFolder);
            return true;
        }
        string? romPath = FindRomPath(romOverride, _dataFolder);
        if (romPath is null) return false;
        if (Game.SelectROM(romPath, GameId) == ROMValidationError.Good)
        {
            _activeRomPath = romPath;
            return true;
        }
        return false;
    }

    private static void CleanupAll()
    {
        Sound.SamplesReady -= OnSamplesReady;
        _audioOut?.Dispose();
        _renderer?.Dispose();
        if (_sdlWindow != 0)
        {
            UiBridge.mm3_ui_shutdown();
            Sdl3Native.SDL_DestroyWindow(_sdlWindow);
            Sdl3Native.SDL_Quit();
            _sdlWindow = 0;
        }
    }

    private static void InstallCleanPatches()
    {
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_020036F8 =
            ctx => LibRecomp.ARM9.Recomp.SaveContext(ctx, RecompiledFuncs.ARM9.Funcs.Original.FUN_020036F8);
        RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FCC18 =
            ctx => LibRecomp.ARM7.Recomp.SaveContext(ctx, RecompiledFuncs.ARM7.Funcs.Original.FUN_037FCC18);

        // ITCM __fill_mem (r0 = dst, r1 = byteVal, r2 = len)
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_01FF997C = ctx =>
        {
            uint dst = ctx.R0;
            byte val = (byte)(ctx.R1 & 0xFFu);
            uint len = ctx.R2;
            uint end = dst + len;
            while (len > 0 && (dst & 3u) != 0)
            {
                NTRModern.ARM9.Memory.Write8(dst++, val);
                len--;
            }
            if (len >= 4)
            {
                uint word = val * 0x01010101u;
                while (len >= 4)
                {
                    NTRModern.ARM9.Memory.Write32(dst, word);
                    dst += 4;
                    len -= 4;
                }
            }
            while (len > 0)
            {
                NTRModern.ARM9.Memory.Write8(dst++, val);
                len--;
            }
            ctx.R0 = end;
            ctx.R2 = 0;
        };

        // ITCM __copy_mem (r0 = src, r1 = dst, r2 = len) - NitroSDK argument order
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_01FF9B90 = ctx =>
        {
            uint src = ctx.R0;
            uint dst = ctx.R1;
            uint len = ctx.R2;
            uint srcEnd = src + len;
            uint dstEnd = dst + len;
            if (((src | dst) & 3u) == 0)
            {
                while (len >= 4)
                {
                    NTRModern.ARM9.Memory.Write32(dst, NTRModern.ARM9.Memory.Read32(src));
                    src += 4;
                    dst += 4;
                    len -= 4;
                }
            }
            while (len > 0)
            {
                NTRModern.ARM9.Memory.Write8(dst++, NTRModern.ARM9.Memory.Read8(src++));
                len--;
            }
            ctx.R0 = srcEnd;
            ctx.R1 = dstEnd;
            ctx.R2 = 0;
        };

        // Dynamic ARM9 overlay loading on FS_StartOverlay (FUN_02007110)
        static void DsProtectPass(RecompContext ctx)
        {
            uint callback = ctx.R0;
            uint passArg = ctx.R2;
            if (callback != 0)
            {
                uint savedLr = ctx.R14;
                ctx.R0 = passArg;
                LibRecomp.ARM9.Recomp.LookupFunc(callback)(ctx);
                if (LibRecomp.ARM9.Recomp.IsUnwinding) return;
                ctx.R14 = savedLr;
            }
            else
            {
                ctx.R0 = 0;
            }
        }

        var origStartOverlay = RecompiledFuncs.ARM9.Funcs.Original.FUN_02007110;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02007110 = ctx =>
        {
            if (!LibRecomp.ARM9.Recomp.IsUnwinding)
            {
                uint ovId = NTRModern.ARM9.Memory.Read32(ctx.R0);
                uint ram = NTRModern.ARM9.Memory.Read32(ctx.R0 + 4u);
                uint size = NTRModern.ARM9.Memory.Read32(ctx.R0 + 8u);
                Console.Error.WriteLine($"OVLOAD frame={Interlocked.Read(ref s_frames)} id={ovId} ram=0x{ram:X8} size=0x{size:X}");
                Volatile.Write(ref s_lastOvLoadInFrame, (int)ovId);
                LibRecomp.ARM9.Recomp.LoadOverlayById(ovId);
                if (ovId == 0)
                {
                    foreach (uint addr in (uint[])[0x02280828u, 0x02280864u, 0x022808A0u, 0x022808DCu, 0x02280918u, 0x02280954u])
                    {
                        LibRecomp.ARM9.Recomp.RegisterOverlayFunc(addr, DsProtectPass);
                    }
                }
            }
            origStartOverlay(ctx);
        };

        // ov0 C++ static initializer wrappers (12B stubs: r0 = table, tail-jump to OV0_FUN_02280FD0)
        RecompiledFuncs.ARM9.Funcs.Patches.OV0_FUN_02280990 = ctx =>
        {
            ctx.R0 = 0x0228099Cu;
            RecompiledFuncs.ARM9.Funcs.OV0_FUN_02280FD0(ctx);
        };
        RecompiledFuncs.ARM9.Funcs.Patches.OV0_FUN_02280F38 = ctx =>
        {
            ctx.R0 = 0x02280F44u;
            RecompiledFuncs.ARM9.Funcs.OV0_FUN_02280FD0(ctx);
        };
        RecompiledFuncs.ARM9.Funcs.Patches.OV0_FUN_02281238 = ctx =>
        {
            ctx.R0 = 0x02281244u;
            RecompiledFuncs.ARM9.Funcs.OV0_FUN_02280FD0(ctx);
        };
        RecompiledFuncs.ARM9.Funcs.Patches.OV0_FUN_02281A48 = ctx =>
        {
            ctx.R0 = 0x02281A54u;
            RecompiledFuncs.ARM9.Funcs.OV0_FUN_02280FD0(ctx);
        };
        RecompiledFuncs.ARM9.Funcs.Patches.OV0_FUN_02281F08 = ctx =>
        {
            ctx.R0 = 0x02281F14u;
            RecompiledFuncs.ARM9.Funcs.OV0_FUN_02280FD0(ctx);
        };

        // Script/event record size calculator (halfword jump table at 0x02030C98..0x02030CE4)
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02030C80 = ctx =>
        {
            uint r2 = NTRModern.ARM9.Memory.Read32(ctx.R0 + 0x10u);
            uint r0 = 0x14u;
            uint tag = (r2 << 1) >> 29;
            if (tag <= 6u)
            {
                uint low20 = (r2 << 12) >> 12;
                r0 = tag switch
                {
                    0u or 1u or 2u => r0,
                    3u => low20 * r0 + r0,
                    4u => low20 * 0xCu + r0,
                    5u => r0 + 0xCu,
                    6u => r0 + 0x20u,
                    _ => r0,
                };
            }
            ctx.R0 = r0;
        };

        // 2D AABB bounding-box calculator (halfword jump table at 0x020313EC..0x020315C0)
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_020313C8 = ctx =>
        {
            uint shape = ctx.R0;
            uint outRect = ctx.R1;
            uint r3 = NTRModern.ARM9.Memory.Read32(shape + 0x10u);
            uint tag = (r3 << 1) >> 29;
            switch (tag)
            {
                case 2u:
                {
                    uint x = NTRModern.ARM9.Memory.Read32(shape + 4u);
                    uint ext = (r3 << 12) >> 12;
                    uint z = NTRModern.ARM9.Memory.Read32(shape + 0xCu);
                    NTRModern.ARM9.Memory.Write32(outRect, x - ext);
                    NTRModern.ARM9.Memory.Write32(outRect + 4u, x + ext);
                    NTRModern.ARM9.Memory.Write32(outRect + 8u, z - ext);
                    NTRModern.ARM9.Memory.Write32(outRect + 0xCu, z + ext);
                    ctx.R0 = 1u;
                    return;
                }
                case 3u:
                {
                    uint p = shape + 0x14u;
                    uint cx = NTRModern.ARM9.Memory.Read32(p);
                    uint dx = NTRModern.ARM9.Memory.Read32(p + 0xCu);
                    uint cz = NTRModern.ARM9.Memory.Read32(p + 8u);
                    uint dz = NTRModern.ARM9.Memory.Read32(p + 0x10u);
                    NTRModern.ARM9.Memory.Write32(outRect, cx - dx);
                    NTRModern.ARM9.Memory.Write32(outRect + 4u, cx + dx);
                    NTRModern.ARM9.Memory.Write32(outRect + 8u, cz - dz);
                    NTRModern.ARM9.Memory.Write32(outRect + 0xCu, cz + dz);
                    uint count = (NTRModern.ARM9.Memory.Read32(shape + 0x10u) << 12) >> 12;
                    for (uint idx = 1u; idx < count; idx++)
                    {
                        p += 0x14u;
                        cx = NTRModern.ARM9.Memory.Read32(p);
                        dx = NTRModern.ARM9.Memory.Read32(p + 0xCu);
                        cz = NTRModern.ARM9.Memory.Read32(p + 8u);
                        dz = NTRModern.ARM9.Memory.Read32(p + 0x10u);
                        int minX = (int)NTRModern.ARM9.Memory.Read32(outRect);
                        int candMinX = (int)(cx - dx);
                        if (minX >= candMinX) minX = candMinX;
                        NTRModern.ARM9.Memory.Write32(outRect, (uint)minX);

                        int maxX = (int)NTRModern.ARM9.Memory.Read32(outRect + 4u);
                        int candMaxX = (int)(cx + dx);
                        if (maxX <= candMaxX) maxX = candMaxX;
                        NTRModern.ARM9.Memory.Write32(outRect + 4u, (uint)maxX);

                        int minZ = (int)NTRModern.ARM9.Memory.Read32(outRect + 8u);
                        int candMinZ = (int)(cz - dz);
                        if (minZ >= candMinZ) minZ = candMinZ;
                        NTRModern.ARM9.Memory.Write32(outRect + 8u, (uint)minZ);

                        int maxZ = (int)NTRModern.ARM9.Memory.Read32(outRect + 0xCu);
                        int candMaxZ = (int)(cz + dz);
                        if (maxZ <= candMaxZ) maxZ = candMaxZ;
                        NTRModern.ARM9.Memory.Write32(outRect + 0xCu, (uint)maxZ);
                    }
                    ctx.R0 = 1u;
                    return;
                }
                case 5u:
                {
                    int ip = (int)NTRModern.ARM9.Memory.Read32(shape + 0x18u);
                    uint x = NTRModern.ARM9.Memory.Read32(shape + 4u);
                    uint ext = NTRModern.ARM9.Memory.Read32(shape + 0x14u);
                    uint z = NTRModern.ARM9.Memory.Read32(shape + 0xCu);
                    uint dz = ext;
                    if (ip != 0)
                    {
                        int g = (int)NTRModern.ARM9.Memory.Read32(0x020FB0A0u);
                        dz = g <= ip ? (uint)ip : (uint)g;
                    }
                    NTRModern.ARM9.Memory.Write32(outRect, x - ext);
                    NTRModern.ARM9.Memory.Write32(outRect + 4u, x + ext);
                    NTRModern.ARM9.Memory.Write32(outRect + 8u, z - dz);
                    NTRModern.ARM9.Memory.Write32(outRect + 0xCu, z + dz);
                    ctx.R0 = 1u;
                    return;
                }
                case 6u:
                {
                    uint cx = NTRModern.ARM9.Memory.Read32(shape + 4u) + NTRModern.ARM9.Memory.Read32(shape + 0x14u);
                    uint cz = NTRModern.ARM9.Memory.Read32(shape + 0xCu) + NTRModern.ARM9.Memory.Read32(shape + 0x1Cu);
                    uint dx = NTRModern.ARM9.Memory.Read32(shape + 0x20u);
                    uint dz = NTRModern.ARM9.Memory.Read32(shape + 0x28u);
                    NTRModern.ARM9.Memory.Write32(outRect, cx - dx);
                    NTRModern.ARM9.Memory.Write32(outRect + 4u, cx + dx);
                    NTRModern.ARM9.Memory.Write32(outRect + 8u, cz - dz);
                    NTRModern.ARM9.Memory.Write32(outRect + 0xCu, cz + dz);
                    ctx.R0 = 1u;
                    return;
                }
                default:
                    ctx.R0 = 0u;
                    return;
            }
        };

        // 3D point-in-shape collision test (halfword jump table at 0x02030D64..0x0203105C)
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02030D38 = ctx =>
        {
            if (Volatile.Read(ref s_inBattle)) Volatile.Write(ref s_inBattle, false);
            uint shape = ctx.R0;
            uint pos = ctx.R1;
            uint heightPtr = ctx.R2;
            uint r4 = NTRModern.ARM9.Memory.Read32(shape + 0x10u);
            uint tag = (r4 << 1) >> 29;
            switch (tag)
            {
                case 2u:
                {
                    int py = (int)NTRModern.ARM9.Memory.Read32(pos + 4u);
                    int sy = (int)NTRModern.ARM9.Memory.Read32(shape + 8u);
                    int h = (int)NTRModern.ARM9.Memory.Read32(heightPtr);
                    int dy = py - sy;
                    if (dy < 0) dy = -dy;
                    if (dy >= h) { ctx.R0 = 0u; return; }

                    int rad = (int)((r4 << 12) >> 12);
                    long dz = (int)NTRModern.ARM9.Memory.Read32(pos + 8u) - (int)NTRModern.ARM9.Memory.Read32(shape + 0xCu);
                    long dx = (int)NTRModern.ARM9.Memory.Read32(pos) - (int)NTRModern.ARM9.Memory.Read32(shape + 4u);
                    int distSq = (int)(((dx * dx + 0x800L) >> 12) + ((dz * dz + 0x800L) >> 12));
                    int radSq = (int)(((long)rad * rad + 0x800L) >> 12);
                    ctx.R0 = distSq < radSq ? 1u : 0u;
                    return;
                }
                case 3u:
                {
                    uint count = (r4 << 12) >> 12;
                    int h = (int)NTRModern.ARM9.Memory.Read32(heightPtr);
                    int px = (int)NTRModern.ARM9.Memory.Read32(pos);
                    int py = (int)NTRModern.ARM9.Memory.Read32(pos + 4u);
                    int pz = (int)NTRModern.ARM9.Memory.Read32(pos + 8u);
                    uint p = shape + 0x14u;
                    for (uint i = 0; i < count; i++, p += 0x14u)
                    {
                        int dy = py - (int)NTRModern.ARM9.Memory.Read32(p + 4u);
                        if (dy < 0) dy = -dy;
                        if (dy >= h) continue;
                        int dx = px - (int)NTRModern.ARM9.Memory.Read32(p);
                        if (dx < 0) dx = -dx;
                        if (dx >= (int)NTRModern.ARM9.Memory.Read32(p + 0xCu)) continue;
                        int dz = pz - (int)NTRModern.ARM9.Memory.Read32(p + 8u);
                        if (dz < 0) dz = -dz;
                        if (dz < (int)NTRModern.ARM9.Memory.Read32(p + 0x10u)) { ctx.R0 = 1u; return; }
                    }
                    ctx.R0 = 0u;
                    return;
                }
                case 5u:
                {
                    int r3 = (int)NTRModern.ARM9.Memory.Read32(shape + 0x18u);
                    int h = (int)NTRModern.ARM9.Memory.Read32(heightPtr);
                    int sy = (int)NTRModern.ARM9.Memory.Read32(shape + 8u);
                    int py = (int)NTRModern.ARM9.Memory.Read32(pos + 4u);
                    int top = (int)NTRModern.ARM9.Memory.Read32(shape + 0x1Cu);
                    if (sy - h >= py || sy + top + h <= py) { ctx.R0 = 0u; return; }

                    int dx = (int)NTRModern.ARM9.Memory.Read32(pos) - (int)NTRModern.ARM9.Memory.Read32(shape + 4u);
                    if (dx < 0) dx = -dx;
                    if (dx >= (int)NTRModern.ARM9.Memory.Read32(shape + 0x14u)) { ctx.R0 = 0u; return; }

                    int dz = (int)NTRModern.ARM9.Memory.Read32(pos + 8u) - (int)NTRModern.ARM9.Memory.Read32(shape + 0xCu);
                    if (dz < 0) dz = -dz;
                    int lim = r3 == 0 ? (int)NTRModern.ARM9.Memory.Read32(shape + 0x14u) : (r3 < 0x4CD ? 0x4CD : r3);
                    ctx.R0 = (dz >= 0 && dz < lim) ? 1u : 0u;
                    return;
                }
                case 6u:
                {
                    int dx = (int)NTRModern.ARM9.Memory.Read32(pos) -
                             ((int)NTRModern.ARM9.Memory.Read32(shape + 4u) + (int)NTRModern.ARM9.Memory.Read32(shape + 0x14u));
                    if (dx < 0) dx = -dx;
                    if (dx >= (int)NTRModern.ARM9.Memory.Read32(shape + 0x20u)) { ctx.R0 = 0u; return; }

                    int dy = (int)NTRModern.ARM9.Memory.Read32(pos + 4u) -
                             ((int)NTRModern.ARM9.Memory.Read32(shape + 8u) + (int)NTRModern.ARM9.Memory.Read32(shape + 0x18u));
                    if (dy < 0) dy = -dy;
                    int ey = (int)NTRModern.ARM9.Memory.Read32(shape + 0x24u) + (int)NTRModern.ARM9.Memory.Read32(heightPtr);
                    if (dy >= ey) { ctx.R0 = 0u; return; }

                    int dz = (int)NTRModern.ARM9.Memory.Read32(pos + 8u) -
                             ((int)NTRModern.ARM9.Memory.Read32(shape + 0xCu) + (int)NTRModern.ARM9.Memory.Read32(shape + 0x1Cu));
                    if (dz < 0) dz = -dz;
                    ctx.R0 = dz < (int)NTRModern.ARM9.Memory.Read32(shape + 0x28u) ? 1u : 0u;
                    return;
                }
                default:
                    ctx.R0 = 0u;
                    return;
            }
        };

        // Overworld/town camera perspective setup (FUN_020272A4): clears battle flag when returning to field
        var origFieldCamPersp = RecompiledFuncs.ARM9.Funcs.Original.FUN_020272A4;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_020272A4 = ctx =>
        {
            if (!LibRecomp.ARM9.Recomp.IsUnwinding)
            {
                Volatile.Write(ref s_inBattle, false);
            }
            origFieldCamPersp(ctx);
        };

        // Camera perspective setup (FUN_02027280): battle detection + optional 16:9 battle zoom
        var origCameraPersp = RecompiledFuncs.ARM9.Funcs.Original.FUN_02027280;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02027280 = ctx =>
        {
            if (!LibRecomp.ARM9.Recomp.IsUnwinding)
            {
                if (ctx.R14 == 0x020958C1u)
                {
                    Volatile.Write(ref s_inBattle, true);
                    if (_settings.MarginWidth > 0 && _settings.BattleCameraZoom > 0)
                    {
                        double zoom = _settings.GetBattleCameraZoom();
                        double sinVal = (int)ctx.R1 / 4096.0;
                        if (sinVal > 0.05 && sinVal < 0.99)
                        {
                            double newSin = Math.Clamp(sinVal / zoom, 0.04, 0.98);
                            double newCos = Math.Sqrt(1.0 - newSin * newSin);
                            ctx.R1 = (uint)Math.Round(newSin * 4096.0);
                            ctx.R2 = (uint)Math.Round(newCos * 4096.0);
                        }
                    }
                }
                else if (ctx.R14 is 0x02039E43u or 0x02039F0Bu or 0x020455B9u)
                {
                    Volatile.Write(ref s_inBattle, false);
                }
            }
            origCameraPersp(ctx);
        };

        var origDropShelfUi = RecompiledFuncs.ARM9.Funcs.Original.FUN_020856F8;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_020856F8 = ctx =>
        {
            Volatile.Write(ref s_suppressBattleHud, true);
            try { origDropShelfUi(ctx); }
            finally { Volatile.Write(ref s_suppressBattleHud, false); }
        };
    }

    private static void PopulateWidescreenBackgroundMargins(VideoFrame frame, FrameMargins margins)
    {
        int engineWords = (VideoFrame.WordsPerLine - 4) / 2;
        var words = frame.Lines.AsSpan(96 * VideoFrame.WordsPerLine, engineWords);
        uint dispcnt = words[0];
        if ((dispcnt & 0x30000u) != 0x10000u) return; // Display Mode must be Normal (1)
        if ((dispcnt & 0x100u) == 0) return; // BG0 must be enabled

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
            if ((bgCnt & 3u) < bg0Priority) continue; // Only extend layers behind 3D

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

            int leftTx = (hofs >> 3) % wTiles;
            int rightTx = ((hofs >> 3) + 31) % wTiles;

            for (int c = 0; c < cols; c++)
            {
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

    // ---------------------------------------------------------------- Headless Capture
    private static void CaptureAndSaveFrame(string captureDir, long frameNumber, bool isFinal = false)
    {
        if (_renderer is null) return;
        _renderer.Render(FrameRenderer.Width, FrameRenderer.Height);
        var shot = _renderer.TakeScreenshot();
        if (shot is null)
        {
            Console.Error.WriteLine($"SHOT frame={frameNumber} -> null");
            return;
        }

        string name = isFinal ? $"frame_{frameNumber:D5}_final.png" : $"frame_{frameNumber:D5}.png";
        string path = Path.Combine(captureDir, name);
        WritePngRgba(path, shot.Width, shot.Height, shot.Pixels);

        var uniq = new HashSet<uint>();
        int nonBlackNonWhite = 0;
        var words = MemoryMarshal.Cast<byte, uint>(shot.Pixels.AsSpan());
        for (int i = 0; i < words.Length; i++)
        {
            uint px = words[i];
            uniq.Add(px);
            uint rgb = px & 0x00FFFFFFu;
            if (rgb != 0u && rgb != 0x00FFFFFFu) nonBlackNonWhite++;
        }

        Console.Error.WriteLine(
            $"SHOT {name} ({shot.Width}x{shot.Height}) uniqueColors={uniq.Count} nonBW={nonBlackNonWhite}/{words.Length}");
    }

    private static void WritePngRgba(string path, int width, int height, byte[] rgba)
    {
        using var fs = File.Create(path);
        fs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WritePngChunk(fs, "IHDR"u8, ihdr);
        using var idatMs = new MemoryStream();
        using (var zlib = new ZLibStream(idatMs, CompressionLevel.Fastest, leaveOpen: true))
        {
            int stride = width * 4;
            Span<byte> zero = [0];
            for (int y = 0; y < height; y++)
            {
                zlib.Write(zero);
                zlib.Write(rgba, y * stride, stride);
            }
        }
        WritePngChunk(fs, "IDAT"u8, idatMs.ToArray());
        WritePngChunk(fs, "IEND"u8, []);
    }

    private static void WritePngChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        s.Write(lenBuf);
        s.Write(type);
        s.Write(data);
        uint crc = Crc32(type, data);
        Span<byte> crcBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, crc);
        s.Write(crcBuf);
    }

    private static uint Crc32(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte x in a)
        {
            c ^= x;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        }
        foreach (byte x in b)
        {
            c ^= x;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        }
        return c ^ 0xFFFFFFFFu;
    }

    private static UiBridge.Mm3DebugTelemetry BuildTelemetry(float measuredFps)
    {
        var telemetry = new UiBridge.Mm3DebugTelemetry
        {
            Fps = measuredFps,
            CpuSpeedPct = measuredFps * (100.0f / 60.0f),
            FrameMs = (float)s_lastFrameMs,
            MaxFrameMs = (float)s_maxFrameMs,
            Arm9Pc = LibRecomp.ARM9.Recomp.LastPC,
            Arm7Pc = LibRecomp.ARM7.Recomp.LastPC,
            DispA = s_lastDispA,
            DispB = s_lastDispB,
            BrightA = (ushort)s_lastBrightA,
            BrightB = (ushort)s_lastBrightB,
            BldCntA = (ushort)s_lastBldA,
            BldCntB = (ushort)s_lastBldB,
            Disp3dCnt = s_lastDisp3d,
            PolygonCount = 0,
            VramNz = s_lastVramNz,
            PalNz = s_lastPalNz,
            OamNz = s_lastOamNz,
            FrameCount = (ulong)Interlocked.Read(ref s_frames),
            Paused = _paused ? 1 : 0,
            GameRunning = _emulationStarted ? 1 : 0,
            RomReady = Game.IsROMValid(GameId) ? 1 : 0,
            FastForwarding = _fastForwarding ? 1 : 0,
        };

        string lbl = !string.IsNullOrEmpty(_activeRomPath)
            ? Path.GetFileName(_activeRomPath)
            : (Game.IsROMValid(GameId) ? "mm3.nds (stored)" : "");
        byte[] utf8 = Encoding.UTF8.GetBytes(lbl);
        int copyLen = Math.Min(utf8.Length, 259);
        for (int i = 0; i < copyLen; i++) telemetry.RomLabel[i] = utf8[i];
        telemetry.RomLabel[copyLen] = 0;
        return telemetry;
    }

    private static (int Width, int Height) ComputeWindowSize(float dpiScale)
    {
        int scale = Math.Clamp(_settings.Scale, 1, 6);
        int singleW = 256 + 2 * _settings.MarginWidth;
        int rawW = (_settings.Layout == ScreenLayoutMode.Horizontal ? singleW * 2 : singleW) * scale;
        int rawH = (_settings.Layout == ScreenLayoutMode.Stacked ? 384 : 192) * scale;

        int dpW = Math.Max(rawW, 1024);
        int dpH = Math.Max(rawH, 576);
        float clampedScale = Math.Clamp(dpiScale, 1.0f, 2.0f);
        int pxW = (int)MathF.Round(dpW * clampedScale);
        int pxH = (int)MathF.Round(dpH * clampedScale);

        uint disp = _sdlWindow != 0 ? Sdl3Native.SDL_GetPrimaryDisplay() : Sdl3Native.SDL_GetPrimaryDisplay();
        if (disp != 0 && Sdl3Native.SDL_GetDisplayUsableBounds(disp, out var bounds) && bounds.W > 0 && bounds.H > 0)
        {
            pxW = Math.Min(pxW, (int)(bounds.W * 0.92f));
            pxH = Math.Min(pxH, (int)(bounds.H * 0.90f));
        }
        return (Math.Max(640, pxW), Math.Max(420, pxH));
    }

    // ---------------------------------------------------------------- SDL3 Window, UI & Input
    private static bool InitSdlWindow()
    {
        Sdl3Native.SDL_SetHint("SDL_IME_IMPLEMENTED_UI", "composition");
        Sdl3Native.SDL_SetHint("SDL_MOUSE_FOCUS_CLICKTHROUGH", "1");
        if (!Sdl3Native.SDL_Init(Sdl3Native.SDL_INIT_VIDEO | Sdl3Native.SDL_INIT_AUDIO | Sdl3Native.SDL_INIT_GAMEPAD))
        {
            Console.Error.WriteLine($"SDL_Init failed: {Sdl3Native.GetErrorString()}");
            return false;
        }

        uint primary = Sdl3Native.SDL_GetPrimaryDisplay();
        float contentScale = primary != 0 ? Sdl3Native.SDL_GetDisplayContentScale(primary) : 1.0f;
        if (contentScale <= 0.0f) contentScale = 1.0f;
        var (initW, initH) = ComputeWindowSize(contentScale);
        ulong flags = Sdl3Native.SDL_WINDOW_VULKAN | Sdl3Native.SDL_WINDOW_RESIZABLE | Sdl3Native.SDL_WINDOW_HIGH_PIXEL_DENSITY;
        _sdlWindow = Sdl3Native.SDL_CreateWindow(Title, initW, initH, flags);
        if (_sdlWindow == 0)
        {
            Console.Error.WriteLine($"SDL_CreateWindow failed: {Sdl3Native.GetErrorString()}");
            return false;
        }

        Sdl3Native.SDL_SetWindowPosition(_sdlWindow, Sdl3Native.SDL_WINDOWPOS_CENTERED, Sdl3Native.SDL_WINDOWPOS_CENTERED);
        Sdl3Native.SDL_GetWindowSizeInPixels(_sdlWindow, out _width, out _height);
        return true;
    }

    private static string[] GetSdlVulkanExtensions()
    {
        byte** exts = Sdl3Native.SDL_Vulkan_GetInstanceExtensions(out uint count);
        if (exts == null || count == 0)
        {
            throw new InvalidOperationException($"SDL_Vulkan_GetInstanceExtensions failed: {Sdl3Native.GetErrorString()}");
        }
        var result = new string[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = Marshal.PtrToStringUTF8((nint)exts[i])!;
        }
        return result;
    }

    private static ulong CreateVulkanSurface(nint instance)
    {
        if (!Sdl3Native.SDL_Vulkan_CreateSurface(_sdlWindow, instance, 0, out ulong surface))
        {
            throw new InvalidOperationException($"SDL_Vulkan_CreateSurface failed: {Sdl3Native.GetErrorString()}");
        }
        return surface;
    }

    private static ScreenSizing GetEffectiveSizing()
    {
        if (_settings.SwapScreens)
        {
            return _settings.Layout switch
            {
                ScreenLayoutMode.Horizontal => ScreenSizing.HorizontalSwapped,
                ScreenLayoutMode.CornerOverlay => ScreenSizing.CornerOverlaySwapped,
                ScreenLayoutMode.TopOnly => ScreenSizing.BottomOnly,
                ScreenLayoutMode.BottomOnly => ScreenSizing.TopOnly,
                ScreenLayoutMode.Auto3D => ScreenSizing.Auto,
                _ => ScreenSizing.Even,
            };
        }
        return _settings.Layout switch
        {
            ScreenLayoutMode.Horizontal => ScreenSizing.Horizontal,
            ScreenLayoutMode.CornerOverlay => ScreenSizing.CornerOverlay,
            ScreenLayoutMode.TopOnly => ScreenSizing.TopOnly,
            ScreenLayoutMode.BottomOnly => ScreenSizing.BottomOnly,
            ScreenLayoutMode.Auto3D => ScreenSizing.Auto,
            _ => ScreenSizing.Even,
        };
    }

    private static void TryLoadBattleBackdrop()
    {
        if (_renderer is null) return;
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "data", "battle_bg.png"),
            Path.Combine(AppContext.BaseDirectory, "battle_bg.png"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "src", "ui", "res", "images", "prelaunch-bg.png")),
        ];
        foreach (string path in candidates)
        {
            if (File.Exists(path) && TryDecodePngRgba(path, out int w, out int h, out byte[] rgba))
            {
                _renderer.SetBackdropImage(w, h, rgba);
                return;
            }
        }
    }

    private static bool TryDecodePngRgba(string path, out int width, out int height, out byte[] rgba)
    {
        width = 0; height = 0; rgba = [];
        try
        {
            byte[] file = File.ReadAllBytes(path);
            if (file.Length < 33 || file[0] != 0x89 || file[1] != 0x50 || file[2] != 0x4E || file[3] != 0x47) return false;
            int pos = 8;
            byte bitDepth = 0, colorType = 0, interlace = 0;
            using var idat = new MemoryStream();
            while (pos + 12 <= file.Length)
            {
                int len = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(pos, 4));
                var type = file.AsSpan(pos + 4, 4);
                int dataPos = pos + 8;
                if (len < 0 || dataPos + len + 4 > file.Length) break;
                if (type.SequenceEqual("IHDR"u8) && len >= 13)
                {
                    width = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(dataPos, 4));
                    height = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(dataPos + 4, 4));
                    bitDepth = file[dataPos + 8];
                    colorType = file[dataPos + 9];
                    interlace = file[dataPos + 12];
                }
                else if (type.SequenceEqual("IDAT"u8))
                {
                    idat.Write(file, dataPos, len);
                }
                else if (type.SequenceEqual("IEND"u8))
                {
                    break;
                }
                pos = dataPos + len + 4;
            }
            if (width <= 0 || height <= 0 || bitDepth != 8 || interlace != 0) return false;
            int bpp = colorType switch { 2 => 3, 6 => 4, _ => 0 };
            if (bpp == 0) return false;

            idat.Position = 0;
            using var z = new ZLibStream(idat, CompressionMode.Decompress);
            int stride = width * bpp;
            byte[] prev = new byte[stride];
            byte[] curr = new byte[stride];
            rgba = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                int filter = z.ReadByte();
                if (filter < 0) return false;
                z.ReadExactly(curr);
                for (int i = 0; i < stride; i++)
                {
                    byte a = i >= bpp ? curr[i - bpp] : (byte)0;
                    byte b = prev[i];
                    byte c = i >= bpp ? prev[i - bpp] : (byte)0;
                    curr[i] = filter switch
                    {
                        1 => (byte)(curr[i] + a),
                        2 => (byte)(curr[i] + b),
                        3 => (byte)(curr[i] + ((a + b) >> 1)),
                        4 => (byte)(curr[i] + Paeth(a, b, c)),
                        _ => curr[i],
                    };
                }
                int dstRow = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int s = x * bpp;
                    int d = dstRow + x * 4;
                    rgba[d] = curr[s];
                    rgba[d + 1] = curr[s + 1];
                    rgba[d + 2] = curr[s + 2];
                    rgba[d + 3] = bpp == 4 ? curr[s + 3] : (byte)255;
                }
                (prev, curr) = (curr, prev);
            }
            return true;
        }
        catch { return false; }

        static byte Paeth(byte a, byte b, byte c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : (pb <= pc ? b : c);
        }
    }

    private static ViewOptions GetViewOptions() =>
        new(_settings.PipCorner, _settings.GetPipPercent(), _settings.Filter, _settings.PipPreferOutside, IsInBattle(), _settings.BattleHudSplit);

    private static void ApplyWindowSettings(bool forceResize = false)
    {
        if (_sdlWindow == 0) return;

        if (_settings.Fullscreen != _isFullscreen)
        {
            _isFullscreen = _settings.Fullscreen;
            Sdl3Native.SDL_SetWindowFullscreen(_sdlWindow, _isFullscreen);
        }

        if (!_isFullscreen && (!_hasAppliedFirstScale || forceResize))
        {
            _hasAppliedFirstScale = true;
            float dispScale = Sdl3Native.SDL_GetWindowDisplayScale(_sdlWindow);
            if (dispScale <= 0.0f) dispScale = 1.0f;
            var (w, h) = ComputeWindowSize(dispScale);
            Sdl3Native.SDL_SetWindowSize(_sdlWindow, w, h);
            Sdl3Native.SDL_SetWindowPosition(_sdlWindow, Sdl3Native.SDL_WINDOWPOS_CENTERED, Sdl3Native.SDL_WINDOWPOS_CENTERED);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnUiAction(int action, int arg, byte* pathPtr)
    {
        string? path = pathPtr != null ? Marshal.PtrToStringUTF8((nint)pathPtr) : null;
        s_actionQueue.Enqueue(((Mm3Action)action, arg, path));
    }

    private sealed class DialogAlloc(byte* name, byte* pat, Sdl3Native.SDL_DialogFileFilter* filter)
    {
        public void Free()
        {
            NativeMemory.Free(name);
            NativeMemory.Free(pat);
            NativeMemory.Free(filter);
        }
    }

    private static nint AllocFilter(ReadOnlySpan<byte> nameUtf8, ReadOnlySpan<byte> patUtf8, out Sdl3Native.SDL_DialogFileFilter* filterPtr)
    {
        byte* name = (byte*)NativeMemory.Alloc((nuint)(nameUtf8.Length + 1));
        nameUtf8.CopyTo(new Span<byte>(name, nameUtf8.Length));
        name[nameUtf8.Length] = 0;

        byte* pat = (byte*)NativeMemory.Alloc((nuint)(patUtf8.Length + 1));
        patUtf8.CopyTo(new Span<byte>(pat, patUtf8.Length));
        pat[patUtf8.Length] = 0;

        filterPtr = (Sdl3Native.SDL_DialogFileFilter*)NativeMemory.Alloc((nuint)sizeof(Sdl3Native.SDL_DialogFileFilter));
        *filterPtr = new Sdl3Native.SDL_DialogFileFilter { Name = name, Pattern = pat };
        return GCHandle.ToIntPtr(GCHandle.Alloc(new DialogAlloc(name, pat, filterPtr)));
    }

    private static void FreeFilter(nint userdata)
    {
        if (userdata == 0) return;
        var h = GCHandle.FromIntPtr(userdata);
        (h.Target as DialogAlloc)?.Free();
        h.Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRomDialogCallback(nint userdata, byte** filelist, int filter)
    {
        FreeFilter(userdata);
        if (filelist == null || filelist[0] == null) return;
        string? picked = Marshal.PtrToStringUTF8((nint)filelist[0]);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            s_actionQueue.Enqueue((Mm3Action.SelectRom, 1, picked));
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnImportSaveDialogCallback(nint userdata, byte** filelist, int filter)
    {
        FreeFilter(userdata);
        if (filelist == null || filelist[0] == null) return;
        string? picked = Marshal.PtrToStringUTF8((nint)filelist[0]);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            s_actionQueue.Enqueue((Mm3Action.ImportSave, 1, picked));
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnExportSaveDialogCallback(nint userdata, byte** filelist, int filter)
    {
        FreeFilter(userdata);
        if (filelist == null || filelist[0] == null) return;
        string? picked = Marshal.PtrToStringUTF8((nint)filelist[0]);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            s_actionQueue.Enqueue((Mm3Action.ExportSave, 1, picked));
        }
    }

    private static void RestartProcess(bool autoStart)
    {
        if (_emulationStarted)
        {
            _paused = false;
            Game.Quit();
        }
        string? exe = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exe))
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
            if (autoStart) psi.ArgumentList.Add("--autostart");
            Process.Start(psi);
        }
        _running = false;
    }

    private static void SyncAndApplyDisplay(bool resizeWindow)
    {
        var native = _settings.ToNative();
        UiBridge.mm3_ui_set_settings(&native);
        _settings.Save(_settingsPath);
        ApplyWindowSettings(forceResize: resizeWindow);
        _renderer?.SetDisplayOptions(GetEffectiveSizing(), GetViewOptions());
    }

    private static void ProcessActionQueue(Func<bool> startEmulation)
    {
        while (s_actionQueue.TryDequeue(out var item))
        {
            switch (item.Action)
            {
                case Mm3Action.LaunchGame:
                {
                    bool ok = startEmulation();
                    Console.Error.WriteLine($"UI: LaunchGame -> StartEmulation={ok}");
                    if (!ok)
                    {
                        UiBridge.mm3_ui_show_toast("warning", "ROM", "Failed to start game: select a valid Metal Max 3 .nds ROM.", 3500);
                        UiBridge.mm3_ui_open_prelaunch();
                    }
                    break;
                }
                case Mm3Action.ResumeGame:
                    _paused = false;
                    break;
                case Mm3Action.PauseGame:
                    _paused = !_paused;
                    break;
                case Mm3Action.StepFrame:
                    _paused = true;
                    Interlocked.Increment(ref _stepRequests);
                    break;
                case Mm3Action.SaveBattery:
                {
                    if (_emulationStarted && Game.FlushSave())
                    {
                        UiBridge.mm3_ui_show_toast("info", "存档", "已将内存 EEPROM 写入 data/saves/mm3.sav（自动保留 .bak 备份）。", 2400);
                    }
                    else
                    {
                        UiBridge.mm3_ui_show_toast("warning", "存档", "游戏未运行或当前无激活的电池存档缓冲（注意：需先在游戏内记忆中心存档，或通过调试工具导入 .sav）。", 3200);
                    }
                    break;
                }
                case Mm3Action.ImportSave:
                    if (item.Arg == 1 && !string.IsNullOrWhiteSpace(item.Path))
                    {
                        if (Game.ImportSave(item.Path, GameId, out string info))
                        {
                            if (_emulationStarted)
                            {
                                RestartProcess(autoStart: true);
                            }
                            else
                            {
                                UiBridge.mm3_ui_show_toast("info", "导入存档", $"已导入 {Path.GetFileName(item.Path)} -> data/saves/mm3.sav", 2600);
                            }
                        }
                        else
                        {
                            UiBridge.mm3_ui_show_toast("warning", "导入存档", $"导入失败: {info}", 3200);
                        }
                    }
                    else
                    {
                        nint ud = AllocFilter("NDS Save (.sav)"u8, "sav"u8, out var filter);
                        string savesDir = Path.Combine(_dataFolder, "saves");
                        Directory.CreateDirectory(savesDir);
                        Sdl3Native.SDL_ShowOpenFileDialog(&OnImportSaveDialogCallback, ud, _sdlWindow, filter, 1, savesDir, false);
                    }
                    break;
                case Mm3Action.ExportSave:
                    if (item.Arg == 1 && !string.IsNullOrWhiteSpace(item.Path))
                    {
                        if (Game.ExportSave(item.Path, GameId, out string info))
                        {
                            UiBridge.mm3_ui_show_toast("info", "导出存档", $"已备份至: {Path.GetFileName(info)}", 2600);
                        }
                        else
                        {
                            UiBridge.mm3_ui_show_toast("warning", "导出存档", info, 3200);
                        }
                    }
                    else
                    {
                        nint ud = AllocFilter("NDS Save (.sav)"u8, "sav"u8, out var filter);
                        string defPath = Path.Combine(_dataFolder, "saves", "mm3_backup.sav");
                        Sdl3Native.SDL_ShowSaveFileDialog(&OnExportSaveDialogCallback, ud, _sdlWindow, filter, 1, defPath);
                    }
                    break;
                case Mm3Action.ForceBrightClear:
                    if (_emulationStarted)
                    {
                        NTRModern.ARM9.Memory.Write16(0x0400006Cu, 0);
                        NTRModern.ARM9.Memory.Write16(0x0400106Cu, 0);
                    }
                    break;
                case Mm3Action.SettingsChanged:
                {
                    int oldScale = _settings.Scale;
                    var oldLayout = _settings.Layout;
                    int oldMargin = _settings.MarginWidth;
                    var native = new UiBridge.Mm3UiSettings();
                    UiBridge.mm3_ui_get_settings(&native);
                    _settings.FromNative(in native);
                    _settings.Save(_settingsPath);
                    ApplyWindowSettings(forceResize: oldScale != _settings.Scale || oldLayout != _settings.Layout || oldMargin != _settings.MarginWidth);
                    _renderer?.SetDisplayOptions(GetEffectiveSizing(), GetViewOptions());
                    break;
                }
                case Mm3Action.ToggleFullscreen:
                    _settings.Fullscreen = !_settings.Fullscreen;
                    SyncAndApplyDisplay(resizeWindow: false);
                    break;
                case Mm3Action.CycleLayout:
                {
                    _settings.Layout = _settings.Layout switch
                    {
                        ScreenLayoutMode.Horizontal => ScreenLayoutMode.CornerOverlay,
                        ScreenLayoutMode.CornerOverlay => ScreenLayoutMode.Stacked,
                        ScreenLayoutMode.Stacked => ScreenLayoutMode.TopOnly,
                        ScreenLayoutMode.TopOnly => ScreenLayoutMode.BottomOnly,
                        ScreenLayoutMode.BottomOnly => ScreenLayoutMode.Auto3D,
                        _ => ScreenLayoutMode.Horizontal,
                    };
                    SyncAndApplyDisplay(resizeWindow: true);
                    string lbl = _settings.Layout switch
                    {
                        ScreenLayoutMode.Horizontal => "左右并排（横屏）",
                        ScreenLayoutMode.CornerOverlay => "画中画叠加（角落小屏）",
                        ScreenLayoutMode.Stacked => "上下并排",
                        ScreenLayoutMode.TopOnly => "仅上屏",
                        ScreenLayoutMode.BottomOnly => "仅下屏",
                        _ => "自动主屏",
                    };
                    UiBridge.mm3_ui_show_toast("info", "屏幕布局", lbl, 1400);
                    break;
                }
                case Mm3Action.ToggleSwap:
                    _settings.SwapScreens = !_settings.SwapScreens;
                    SyncAndApplyDisplay(resizeWindow: false);
                    UiBridge.mm3_ui_show_toast("info", "双屏位置", _settings.SwapScreens ? "已交换主副屏" : "默认主副屏顺序", 1400);
                    break;
                case Mm3Action.CycleFilter:
                {
                    _settings.Filter = (GraphicsFilter)(((int)_settings.Filter + 1) % 3);
                    SyncAndApplyDisplay(resizeWindow: false);
                    string flt = _settings.Filter switch
                    {
                        GraphicsFilter.Pixel => "像素点对点 (Nearest)",
                        GraphicsFilter.Smooth => "平滑过滤 (Linear)",
                        _ => "自动",
                    };
                    UiBridge.mm3_ui_show_toast("info", "画面过滤", flt, 1400);
                    break;
                }
                case Mm3Action.SelectRom:
                    if (item.Arg == 1 && !string.IsNullOrWhiteSpace(item.Path))
                    {
                        var err = Game.SelectROM(item.Path, GameId);
                        if (err == ROMValidationError.Good)
                        {
                            _activeRomPath = item.Path;
                            _settings.CustomRomPath = item.Path;
                            _settings.Save(_settingsPath);
                            UiBridge.mm3_ui_show_toast("info", "ROM", $"Loaded: {Path.GetFileName(item.Path)}", 2500);
                        }
                        else
                        {
                            UiBridge.mm3_ui_show_toast("warning", "ROM", $"Invalid ROM: {err}", 3500);
                        }
                    }
                    else
                    {
                        nint ud = AllocFilter("NDS ROM (.nds)"u8, "nds"u8, out var filter);
                        Sdl3Native.SDL_ShowOpenFileDialog(&OnRomDialogCallback, ud, _sdlWindow, filter, 1, null, false);
                    }
                    break;
                case Mm3Action.ResetGame:
                    RestartProcess(autoStart: false);
                    break;
                case Mm3Action.Quit:
                    _running = false;
                    break;
            }
        }
    }

    private static void PumpSdlEvents()
    {
        Span<byte> evBuf = stackalloc byte[128];
        fixed (byte* ev = evBuf)
        {
            while (Sdl3Native.SDL_PollEvent(ev))
            {
                uint type = *(uint*)ev;
                if (type == Sdl3Native.SDL_EVENT_QUIT)
                {
                    _running = false;
                    return;
                }
                if (type == Sdl3Native.SDL_EVENT_WINDOW_FOCUS_LOST)
                {
                    _windowFocused = false;
                }
                else if (type == Sdl3Native.SDL_EVENT_WINDOW_FOCUS_GAINED)
                {
                    _windowFocused = true;
                }

                if (UiBridge.mm3_ui_handle_event(ev))
                {
                    if (type == Sdl3Native.SDL_EVENT_MOUSE_BUTTON_UP)
                    {
                        _mouseDown = false;
                        TouchScreen.Release();
                    }
                    continue;
                }

                if (type == Sdl3Native.SDL_EVENT_MOUSE_BUTTON_DOWN)
                {
                    byte button = ev[24];
                    float mx = *(float*)(ev + 28);
                    float my = *(float*)(ev + 32);
                    if (button == 1)
                    {
                        _mouseDown = true;
                        HandleTouchAtWindowPoint(mx, my);
                    }
                }
                else if (type == Sdl3Native.SDL_EVENT_MOUSE_MOTION && _mouseDown)
                {
                    float mx = *(float*)(ev + 24);
                    float my = *(float*)(ev + 28);
                    HandleTouchAtWindowPoint(mx, my);
                }
                else if (type == Sdl3Native.SDL_EVENT_MOUSE_BUTTON_UP)
                {
                    byte button = ev[24];
                    if (button == 1)
                    {
                        _mouseDown = false;
                        TouchScreen.Release();
                    }
                }
            }
        }
    }

    private static void PollSdlInputs()
    {
        byte* keys = Sdl3Native.SDL_GetKeyboardState(out int numKeys);
        if (keys == null) return;

        int fsScancode = _settings.KeyScancodes[(int)ControlSlot.Fullscreen];
        bool fsDown = fsScancode > 0 && fsScancode < numKeys && keys[fsScancode] != 0;
        if (fsDown && !_prevFullscreenKey && !UiBridge.mm3_ui_is_menu_open())
        {
            s_actionQueue.Enqueue((Mm3Action.ToggleFullscreen, 0, null));
        }
        _prevFullscreenKey = fsDown;

        bool menuOpen = UiBridge.mm3_ui_is_menu_open();
        bool f2Down = Sdl3Native.SDL_SCANCODE_F2 < numKeys && keys[Sdl3Native.SDL_SCANCODE_F2] != 0;
        if (f2Down && !_prevF2Key && !menuOpen)
        {
            s_actionQueue.Enqueue((Mm3Action.CycleLayout, 0, null));
        }
        _prevF2Key = f2Down;

        bool f3Down = Sdl3Native.SDL_SCANCODE_F3 < numKeys && keys[Sdl3Native.SDL_SCANCODE_F3] != 0;
        if (f3Down && !_prevF3Key && !menuOpen)
        {
            s_actionQueue.Enqueue((Mm3Action.ToggleSwap, 0, null));
        }
        _prevF3Key = f3Down;

        bool f4Down = Sdl3Native.SDL_SCANCODE_F4 < numKeys && keys[Sdl3Native.SDL_SCANCODE_F4] != 0;
        if (f4Down && !_prevF4Key && !menuOpen)
        {
            s_actionQueue.Enqueue((Mm3Action.CycleFilter, 0, null));
        }
        _prevF4Key = f4Down;

        if (!_emulationStarted || menuOpen)
        {
            _fastForwarding = false;
            Video.SetSpeedMultiplier(1.0f);
            Keypad.Pressed = Buttons.None;
            return;
        }

        int ffScancode = _settings.KeyScancodes[(int)ControlSlot.FastForward];
        bool ffActive = ffScancode > 0 && ffScancode < numKeys && keys[ffScancode] != 0;

        Buttons state = Buttons.None;
        for (int i = 0; i < 12; i++)
        {
            int sc = _settings.KeyScancodes[i];
            if (sc > 0 && sc < numKeys && keys[sc] != 0)
            {
                state |= HostSettings.ButtonForSlot(i);
            }
        }

        // Open/poll first connected SDL3 gamepad
        uint* pads = Sdl3Native.SDL_GetGamepads(out int padCount);
        if (pads != null)
        {
            if (padCount > 0)
            {
                nint pad = Sdl3Native.SDL_GetGamepadFromID(pads[0]);
                if (pad == 0) pad = Sdl3Native.SDL_OpenGamepad(pads[0]);
                _activeGamepad = pad;
            }
            else
            {
                _activeGamepad = 0;
            }
            Sdl3Native.SDL_free(pads);
        }

        if (_activeGamepad != 0)
        {
            for (int i = 0; i < 12; i++)
            {
                int encoded = _settings.PadBindings[i];
                if (encoded == 0) continue;
                int kind = (encoded >> 16) & 0xFF;
                bool pos = ((encoded >> 8) & 0xFF) != 0;
                int idx = encoded & 0xFF;
                if (kind == 1 && Sdl3Native.SDL_GetGamepadButton(_activeGamepad, idx))
                {
                    state |= HostSettings.ButtonForSlot(i);
                }
                else if (kind == 2)
                {
                    short val = Sdl3Native.SDL_GetGamepadAxis(_activeGamepad, idx);
                    if ((pos && val >= 16384) || (!pos && val <= -16384))
                    {
                        state |= HostSettings.ButtonForSlot(i);
                    }
                }
            }
            // Left thumbstick convenience fallback for D-pad
            short lx = Sdl3Native.SDL_GetGamepadAxis(_activeGamepad, 0);
            short ly = Sdl3Native.SDL_GetGamepadAxis(_activeGamepad, 1);
            if (lx < -16384) state |= Buttons.Left;
            if (lx > 16384) state |= Buttons.Right;
            if (ly < -16384) state |= Buttons.Up;
            if (ly > 16384) state |= Buttons.Down;

            int ffPad = _settings.PadBindings[(int)ControlSlot.FastForward];
            if (ffPad != 0)
            {
                int kind = (ffPad >> 16) & 0xFF;
                bool pos = ((ffPad >> 8) & 0xFF) != 0;
                int idx = ffPad & 0xFF;
                if (kind == 1 && Sdl3Native.SDL_GetGamepadButton(_activeGamepad, idx))
                {
                    ffActive = true;
                }
                else if (kind == 2)
                {
                    short val = Sdl3Native.SDL_GetGamepadAxis(_activeGamepad, idx);
                    if ((pos && val >= 16384) || (!pos && val <= -16384))
                    {
                        ffActive = true;
                    }
                }
            }
        }

        _fastForwarding = ffActive;
        Video.SetSpeedMultiplier(_fastForwarding ? _settings.GetFastForwardMultiplier() : 1.0f);
        Keypad.Pressed = state;
    }

    private static void HandleTouchAtWindowPoint(float windowX, float windowY)
    {
        if (_renderer is null || !_emulationStarted) return;
        if (!Sdl3Native.SDL_GetWindowSize(_sdlWindow, out int logW, out int logH) || logW <= 0 || logH <= 0)
        {
            logW = _width;
            logH = _height;
        }
        float px = windowX * (_width / (float)logW);
        float py = windowY * (_height / (float)logH);
        if (_renderer.TryFindPixel(px, py, _width, _height, out int x, out int y))
        {
            if (y >= Video.VisibleLines && y < Video.VisibleLines * 2)
            {
                TouchScreen.Touch(x, y - Video.VisibleLines);
                return;
            }
        }
        TouchScreen.Release();
    }

    private static void OnSamplesReady(ReadOnlySpan<short> samples, int sampleRate)
    {
        _audioOut?.Write(samples);
    }

    private sealed class SdlAudioOut : IDisposable
    {
        private nint _stream;
        private short[] _tempBuf = new short[4096];

        public SdlAudioOut(int sampleRate)
        {
            var spec = new Sdl3Native.SDL_AudioSpec
            {
                Format = Sdl3Native.SDL_AUDIO_S16,
                Channels = 2,
                Freq = sampleRate,
            };
            _stream = Sdl3Native.SDL_OpenAudioDeviceStream(
                Sdl3Native.SDL_AUDIO_DEVICE_DEFAULT_PLAYBACK, &spec, 0, 0);
            if (_stream != 0)
            {
                Sdl3Native.SDL_ResumeAudioStreamDevice(_stream);
            }
            else
            {
                Console.Error.WriteLine($"SDL_OpenAudioDeviceStream failed: {Sdl3Native.GetErrorString()}");
            }
        }

        public void Write(ReadOnlySpan<short> samples)
        {
            if (_stream == 0 || samples.IsEmpty) return;
            if (Sdl3Native.SDL_GetAudioStreamQueued(_stream) > 16384) return;

            if (_tempBuf.Length < samples.Length)
            {
                _tempBuf = new short[samples.Length];
            }

            if (_settings.Muted || _settings.Volume <= 0)
            {
                Array.Clear(_tempBuf, 0, samples.Length);
            }
            else if (_settings.Volume >= 100)
            {
                samples.CopyTo(_tempBuf);
            }
            else
            {
                int vol = _settings.Volume;
                for (int i = 0; i < samples.Length; i++)
                {
                    _tempBuf[i] = (short)((samples[i] * vol) / 100);
                }
            }

            fixed (short* p = _tempBuf)
            {
                Sdl3Native.SDL_PutAudioStreamData(_stream, p, samples.Length * sizeof(short));
            }
        }

        public void Dispose()
        {
            if (_stream != 0)
            {
                Sdl3Native.SDL_DestroyAudioStream(_stream);
                _stream = 0;
            }
        }
    }

    private static string? FindRomPath(string? romOverride, string dataFolder)
    {
        if (!string.IsNullOrWhiteSpace(romOverride) && File.Exists(romOverride))
        {
            return Path.GetFullPath(romOverride);
        }

        string[] searchDirs =
        [
            dataFolder,
            Path.Combine(AppContext.BaseDirectory, "rom"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "rom")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "rom")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "rom")),
        ];

        foreach (string dir in searchDirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (string file in Directory.EnumerateFiles(dir, "*.nds"))
            {
                if (!file.EndsWith("_for_recomp.nds", StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }
        }
        return null;
    }
}
