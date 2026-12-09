using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using LibRecomp;
using NDSRenderer;
using NTRModern;
using Silk.NET.Vulkan;

namespace MetalMax3;

internal static unsafe class Program
{
    private const string GameId = "mm3";
    private const string RomSha1 = "7D3208918257332B6B3C20E0CEB5FC94644DADC6";
    private const string Title = "Metal Max 3";

    private static readonly int[] DefaultCaptureMilestones = [150, 390, 600, 860, 1000, 1150, 1400, 1650];

    private static long s_frames;
    private static uint s_lastDispA;
    private static uint s_lastDispB;
    private static uint s_lastBrightA;
    private static uint s_lastBrightB;
    private static int s_lastVramNz;
    private static int s_lastPalNz;
    private static int s_lastOamNz;

    private static nint _hwnd;
    private static nint _hinstance;
    private static nint _hMenu;
    private static int _width = 512;
    private static int _height = 768;
    private static volatile bool _running = true;
    private static bool _mouseDown;
    private static FrameRenderer? _renderer;
    private static WinMmAudioOut? _audioOut;
    private static HostSettings _settings = new();
    private static string _settingsPath = "";
    private static bool _isFullscreen;
    private static RECT _savedWindowRect;
    private static bool _settingsOpen;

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
        }

        bool headless = hasSeconds && !forceWindow;
        if (!string.IsNullOrEmpty(captureDir))
        {
            Directory.CreateDirectory(captureDir);
        }

        string dataFolder = Path.Combine(AppContext.BaseDirectory, "data");
        Directory.CreateDirectory(dataFolder);
        _settingsPath = Path.Combine(dataFolder, "settings.ini");
        _settings = HostSettings.Load(_settingsPath);
        I18n.Current = _settings.Language;

        Game.RegisterConfigPath(dataFolder);
        Game.Register(new GameEntry(GameId, "METALMAX3", RomSha1, SaveType.EEPROM64K));

        LibRecomp.ARM9.Recomp.RegisterSections(
            RecompiledFuncs.ARM9.Funcs.Sections, RecompiledFuncs.ARM9.Funcs.OverlaySections);
        LibRecomp.ARM7.Recomp.RegisterSections(
            RecompiledFuncs.ARM7.Funcs.Sections, RecompiledFuncs.ARM7.Funcs.OverlaySections);

        InstallCleanPatches();

        if (!Game.IsROMValid(GameId))
        {
            string? romPath = FindRomPath(romOverride, dataFolder);
            if (romPath is null)
            {
                Console.Error.WriteLine("No .nds ROM found. Place your Metal Max 3 ROM in the 'rom' or 'data' folder, or pass --rom <path>.");
                return 1;
            }
            var err = Game.SelectROM(romPath, GameId);
            if (err != ROMValidationError.Good)
            {
                Console.Error.WriteLine($"ROM error ({romPath}): {err}");
                return 1;
            }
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
            if (!CreateWindowClass() || !CreateGameWindow())
            {
                return 1;
            }
            _renderer = new FrameRenderer(["VK_KHR_surface", "VK_KHR_win32_surface"], CreateVulkanSurface);
            _audioOut = new WinMmAudioOut(Sound.SampleRate);
            Sound.SamplesReady += OnSamplesReady;
        }

        var margins = new FrameMargins();
        int engineBWordOffset = (VideoFrame.WordsPerLine - 4) / 2;
        uint prevDispA = uint.MaxValue, prevDispB = uint.MaxValue, prevBrightA = uint.MaxValue, prevBrightB = uint.MaxValue;
        int prevVramNz = -10000, prevPalNz = -10000;
        Video.FrameFinished += frame =>
        {
            if (_renderer is not null)
            {
                margins.Width = _settings.MarginWidth;
                ScreenSizing sizing = GetEffectiveSizing();
                _renderer.Submit(frame, sizing, margins);
            }
            long n = Interlocked.Increment(ref s_frames);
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
        };

        using var errorSignal = new ManualResetEventSlim(false);
        Console.Error.WriteLine($"CLEAN HOST: starting (mode={(headless ? "headless" : "window")}, seconds={seconds})");
        var settings = new UserSettings("PLAYER", "", Language.English, 0, 1, 1);
        bool started = Game.Start(GameId, Model.DS, settings, msg =>
        {
            Console.Error.WriteLine("GAME ERROR: " + msg);
            errorSignal.Set();
        });

        if (!started)
        {
            Console.Error.WriteLine("CLEAN HOST: Game.Start returned false");
            _renderer?.Dispose();
            return 1;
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
            while (PumpMessages() && !errorSignal.IsSet && sw.ElapsedMilliseconds < targetMs)
            {
                _renderer?.Present(_width, _height);
            }
        }

        Console.Error.WriteLine(
            $"FINAL frames={Interlocked.Read(ref s_frames)} dispA=0x{s_lastDispA:X8} dispB=0x{s_lastDispB:X8} " +
            $"brightA=0x{s_lastBrightA & 0xFFFF:X4} brightB=0x{s_lastBrightB & 0xFFFF:X4} " +
            $"vramNZ={s_lastVramNz} palNZ={s_lastPalNz} oamNZ={s_lastOamNz} " +
            $"arm9PC=0x{LibRecomp.ARM9.Recomp.LastPC:X8} arm7PC=0x{LibRecomp.ARM7.Recomp.LastPC:X8}");

        if (!errorSignal.IsSet)
        {
            Game.Quit();
        }
        Sound.SamplesReady -= OnSamplesReady;
        _audioOut?.Dispose();
        _renderer?.Dispose();
        return errorSignal.IsSet ? 1 : 0;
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
    }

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
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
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

    // ---------------------------------------------------------------- Win32 Window & Input
    private const int CS_HREDRAW = 0x0002;
    private const int CS_VREDRAW = 0x0001;
    private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const int SW_SHOW = 5;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_SIZE = 0x0005;
    private const uint WM_KILLFOCUS = 0x0008;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_SYSKEYUP = 0x0105;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const int PM_REMOVE = 0x0001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public nint lpszMenuName;
        public nint lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left, top, right, bottom;
    }

    private delegate nint WndProc(nint hwnd, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW descriptor);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string windowName,
        uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hwnd, int command);

    [DllImport("user32.dll")]
    private static extern bool UpdateWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hwnd, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool PeekMessageW(out MSG message, nint hwnd, uint min, uint max, uint remove);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG message);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref MSG message);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int code);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hwnd, out RECT rect);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? name);

    [DllImport("imm32.dll")]
    private static extern nint ImmAssociateContext(nint hwnd, nint himc);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern nint CreateMenu();

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool SetMenu(nint hWnd, nint hMenu);

    [DllImport("user32.dll")]
    private static extern bool DrawMenuBar(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowTextW(nint hWnd, string lpString);

    [DllImport("user32.dll")]
    private static extern bool AdjustWindowRectEx(ref RECT lpRect, uint dwStyle, bool bMenu, uint dwExStyle);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private const uint MF_STRING = 0x0000;
    private const uint MF_POPUP = 0x0010;
    private const uint MF_SEPARATOR = 0x0800;
    private const uint MF_CHECKED = 0x0008;
    private const uint WM_COMMAND = 0x0111;
    private const int GWL_STYLE = -16;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    private const nuint IDM_SETTINGS = 1001;
    private const nuint IDM_EXIT = 1002;
    private const nuint IDM_LAYOUT_STACKED = 2001;
    private const nuint IDM_LAYOUT_TOP = 2002;
    private const nuint IDM_LAYOUT_BOTTOM = 2003;
    private const nuint IDM_LAYOUT_AUTO = 2004;
    private const nuint IDM_SWAP = 2005;
    private const nuint IDM_FULLSCREEN = 2006;
    private const nuint IDM_MUTE = 3001;
    private const nuint IDM_LANG_ZHCN = 4001;
    private const nuint IDM_LANG_ZHTW = 4002;
    private const nuint IDM_LANG_EN = 4003;
    private const nuint IDM_LANG_JA = 4004;

    private static WndProc? _wndProc;
    private const string ClassName = "MM3CleanHost";

    private static bool CreateWindowClass()
    {
        _hinstance = GetModuleHandleW(null);
        _wndProc = WindowProc;
        var descriptor = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            style = CS_HREDRAW | CS_VREDRAW,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = _hinstance,
            lpszClassName = Marshal.StringToHGlobalUni(ClassName),
        };
        return RegisterClassExW(ref descriptor) != 0;
    }

    private static ScreenSizing GetEffectiveSizing()
    {
        return _settings.Layout switch
        {
            ScreenLayoutMode.TopOnly => _settings.SwapScreens ? ScreenSizing.BottomOnly : ScreenSizing.TopOnly,
            ScreenLayoutMode.BottomOnly => _settings.SwapScreens ? ScreenSizing.TopOnly : ScreenSizing.BottomOnly,
            ScreenLayoutMode.Auto3D => ScreenSizing.Auto,
            _ => ScreenSizing.Even,
        };
    }

    private static void RebuildMenuBar()
    {
        if (_hwnd == 0) return;
        I18n.Current = _settings.Language;
        SetWindowTextW(_hwnd, I18n.T("app.title"));

        if (_isFullscreen)
        {
            SetMenu(_hwnd, 0);
            if (_hMenu != 0) { DestroyMenu(_hMenu); _hMenu = 0; }
            return;
        }

        nint oldMenu = _hMenu;
        nint bar = CreateMenu();

        nint fileMenu = CreatePopupMenu();
        AppendMenuW(fileMenu, MF_STRING, IDM_SETTINGS, I18n.T("menu.file.settings"));
        AppendMenuW(fileMenu, MF_SEPARATOR, 0, null);
        AppendMenuW(fileMenu, MF_STRING, IDM_EXIT, I18n.T("menu.file.exit"));
        AppendMenuW(bar, MF_POPUP, (nuint)fileMenu, I18n.T("menu.file"));

        nint viewMenu = CreatePopupMenu();
        AppendMenuW(viewMenu, MF_STRING | (_settings.Layout == ScreenLayoutMode.Stacked ? MF_CHECKED : 0), IDM_LAYOUT_STACKED, I18n.T("menu.view.stacked"));
        AppendMenuW(viewMenu, MF_STRING | (_settings.Layout == ScreenLayoutMode.TopOnly ? MF_CHECKED : 0), IDM_LAYOUT_TOP, I18n.T("menu.view.top"));
        AppendMenuW(viewMenu, MF_STRING | (_settings.Layout == ScreenLayoutMode.BottomOnly ? MF_CHECKED : 0), IDM_LAYOUT_BOTTOM, I18n.T("menu.view.bottom"));
        AppendMenuW(viewMenu, MF_STRING | (_settings.Layout == ScreenLayoutMode.Auto3D ? MF_CHECKED : 0), IDM_LAYOUT_AUTO, I18n.T("menu.view.auto"));
        AppendMenuW(viewMenu, MF_SEPARATOR, 0, null);
        AppendMenuW(viewMenu, MF_STRING | (_settings.SwapScreens ? MF_CHECKED : 0), IDM_SWAP, I18n.T("menu.view.swap"));
        AppendMenuW(viewMenu, MF_STRING | (_settings.Fullscreen ? MF_CHECKED : 0), IDM_FULLSCREEN, I18n.T("menu.view.fullscreen"));
        AppendMenuW(bar, MF_POPUP, (nuint)viewMenu, I18n.T("menu.view"));

        nint audioMenu = CreatePopupMenu();
        AppendMenuW(audioMenu, MF_STRING | (_settings.Muted ? MF_CHECKED : 0), IDM_MUTE, I18n.T("menu.audio.mute"));
        AppendMenuW(bar, MF_POPUP, (nuint)audioMenu, I18n.T("menu.audio"));

        nint langMenu = CreatePopupMenu();
        AppendMenuW(langMenu, MF_STRING | (_settings.Language == AppLanguage.ZhCn ? MF_CHECKED : 0), IDM_LANG_ZHCN, "简体中文");
        AppendMenuW(langMenu, MF_STRING | (_settings.Language == AppLanguage.ZhTw ? MF_CHECKED : 0), IDM_LANG_ZHTW, "繁體中文");
        AppendMenuW(langMenu, MF_STRING | (_settings.Language == AppLanguage.En ? MF_CHECKED : 0), IDM_LANG_EN, "English");
        AppendMenuW(langMenu, MF_STRING | (_settings.Language == AppLanguage.Ja ? MF_CHECKED : 0), IDM_LANG_JA, "日本語");
        AppendMenuW(bar, MF_POPUP, (nuint)langMenu, I18n.T("menu.lang"));

        _hMenu = bar;
        SetMenu(_hwnd, _hMenu);
        DrawMenuBar(_hwnd);
        if (oldMenu != 0) DestroyMenu(oldMenu);
    }

    private static void ApplySettings(HostSettings next, bool resizeWindow = true)
    {
        bool sizeChanged = _settings.Scale != next.Scale || _settings.Layout != next.Layout || _settings.MarginWidth != next.MarginWidth;
        bool fsChanged = _isFullscreen != next.Fullscreen;
        _settings.CopyFrom(next);
        I18n.Current = _settings.Language;
        if (!string.IsNullOrEmpty(_settingsPath)) _settings.Save(_settingsPath);

        if (_hwnd != 0)
        {
            if (fsChanged) SetFullscreen(_settings.Fullscreen);
            else if (resizeWindow && sizeChanged && !_isFullscreen) ResizeClientToScale();
            RebuildMenuBar();
        }
    }

    private static void ResizeClientToScale()
    {
        if (_hwnd == 0 || _isFullscreen) return;
        int baseW = 256 + 2 * _settings.MarginWidth;
        int baseH = _settings.Layout is ScreenLayoutMode.TopOnly or ScreenLayoutMode.BottomOnly ? 192 : 384;
        var rc = new RECT { left = 0, top = 0, right = baseW * _settings.Scale, bottom = baseH * _settings.Scale };
        AdjustWindowRectEx(ref rc, WS_OVERLAPPEDWINDOW, true, 0);
        SetWindowPos(_hwnd, 0, 0, 0, rc.right - rc.left, rc.bottom - rc.top, SWP_NOMOVE | SWP_NOZORDER);
    }

    private static void SetFullscreen(bool enable)
    {
        if (_hwnd == 0 || _isFullscreen == enable) return;
        _isFullscreen = enable;
        _settings.Fullscreen = enable;
        if (enable)
        {
            GetWindowRect(_hwnd, out _savedWindowRect);
            nint style = GetWindowLongPtrW(_hwnd, GWL_STYLE);
            SetWindowLongPtrW(_hwnd, GWL_STYLE, (nint)((long)style & ~WS_OVERLAPPEDWINDOW));
            var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            GetMonitorInfoW(MonitorFromWindow(_hwnd, MONITOR_DEFAULTTONEAREST), ref mi);
            SetMenu(_hwnd, 0);
            SetWindowPos(_hwnd, 0, mi.rcMonitor.left, mi.rcMonitor.top,
                mi.rcMonitor.right - mi.rcMonitor.left, mi.rcMonitor.bottom - mi.rcMonitor.top,
                SWP_NOZORDER | SWP_FRAMECHANGED);
        }
        else
        {
            nint style = GetWindowLongPtrW(_hwnd, GWL_STYLE);
            SetWindowLongPtrW(_hwnd, GWL_STYLE, (nint)((long)style | WS_OVERLAPPEDWINDOW));
            RebuildMenuBar();
            SetWindowPos(_hwnd, 0, _savedWindowRect.left, _savedWindowRect.top,
                Math.Max(256, _savedWindowRect.right - _savedWindowRect.left),
                Math.Max(192, _savedWindowRect.bottom - _savedWindowRect.top),
                SWP_NOZORDER | SWP_FRAMECHANGED);
        }
    }

    private static void OpenSettingsDialog()
    {
        if (_settingsOpen || _hwnd == 0) return;
        _settingsOpen = true;
        Keypad.Pressed = Buttons.None;
        try
        {
            using var form = new SettingsForm(_settings, s => ApplySettings(s));
            form.ShowDialog(new Win32Owner(_hwnd));
        }
        finally
        {
            _settingsOpen = false;
            I18n.Current = _settings.Language;
            RebuildMenuBar();
        }
    }

    private sealed class Win32Owner(nint handle) : System.Windows.Forms.IWin32Window
    {
        public nint Handle => handle;
    }

    private static bool CreateGameWindow()
    {
        int baseW = 256 + 2 * _settings.MarginWidth;
        int baseH = _settings.Layout is ScreenLayoutMode.TopOnly or ScreenLayoutMode.BottomOnly ? 192 : 384;
        var rc = new RECT { left = 0, top = 0, right = baseW * _settings.Scale, bottom = baseH * _settings.Scale };
        AdjustWindowRectEx(ref rc, WS_OVERLAPPEDWINDOW, true, 0);
        _hwnd = CreateWindowExW(0, ClassName, I18n.T("app.title"), WS_OVERLAPPEDWINDOW,
            60, 40, rc.right - rc.left, rc.bottom - rc.top, 0, 0, _hinstance, 0);
        if (_hwnd == 0)
        {
            Console.Error.WriteLine("CreateWindowExW failed: " + Marshal.GetLastWin32Error());
            return false;
        }
        RebuildMenuBar();
        if (_settings.Fullscreen) SetFullscreen(true);
        ShowWindow(_hwnd, SW_SHOW);
        UpdateWindow(_hwnd);
        ImmAssociateContext(_hwnd, 0);
        return true;
    }

    private static nint WindowProc(nint hwnd, uint message, nint wParam, nint lParam)
    {
        switch (message)
        {
            case WM_SIZE:
                if (GetClientRect(hwnd, out var rect))
                {
                    _width = Math.Max(1, rect.right - rect.left);
                    _height = Math.Max(1, rect.bottom - rect.top);
                }
                return 0;

            case WM_COMMAND:
                switch ((nuint)(wParam.ToInt64() & 0xFFFF))
                {
                    case IDM_SETTINGS: OpenSettingsDialog(); return 0;
                    case IDM_EXIT: _running = false; return 0;
                    case IDM_LAYOUT_STACKED: _settings.Layout = ScreenLayoutMode.Stacked; ApplySettings(_settings); return 0;
                    case IDM_LAYOUT_TOP: _settings.Layout = ScreenLayoutMode.TopOnly; ApplySettings(_settings); return 0;
                    case IDM_LAYOUT_BOTTOM: _settings.Layout = ScreenLayoutMode.BottomOnly; ApplySettings(_settings); return 0;
                    case IDM_LAYOUT_AUTO: _settings.Layout = ScreenLayoutMode.Auto3D; ApplySettings(_settings); return 0;
                    case IDM_SWAP: _settings.SwapScreens = !_settings.SwapScreens; ApplySettings(_settings, false); return 0;
                    case IDM_FULLSCREEN: SetFullscreen(!_isFullscreen); _settings.Save(_settingsPath); RebuildMenuBar(); return 0;
                    case IDM_MUTE: _settings.Muted = !_settings.Muted; _settings.Save(_settingsPath); RebuildMenuBar(); return 0;
                    case IDM_LANG_ZHCN: _settings.Language = AppLanguage.ZhCn; ApplySettings(_settings, false); return 0;
                    case IDM_LANG_ZHTW: _settings.Language = AppLanguage.ZhTw; ApplySettings(_settings, false); return 0;
                    case IDM_LANG_EN: _settings.Language = AppLanguage.En; ApplySettings(_settings, false); return 0;
                    case IDM_LANG_JA: _settings.Language = AppLanguage.Ja; ApplySettings(_settings, false); return 0;
                }
                break;

            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
                if ((lParam.ToInt64() & (1L << 30)) == 0)
                {
                    int vk = (int)wParam;
                    if (vk == 0x79) { OpenSettingsDialog(); return 0; }      // F10
                    if (vk == 0x7A) { SetFullscreen(!_isFullscreen); _settings.Save(_settingsPath); RebuildMenuBar(); return 0; } // F11
                    if (vk == 0x72) { _settings.SwapScreens = !_settings.SwapScreens; ApplySettings(_settings, false); return 0; } // F3
                    if (vk == 0x4D) { _settings.Muted = !_settings.Muted; _settings.Save(_settingsPath); RebuildMenuBar(); return 0; } // M
                }
                Press((int)wParam, true);
                return 0;

            case WM_KEYUP:
            case WM_SYSKEYUP:
                Press((int)wParam, false);
                return 0;

            case WM_LBUTTONDOWN:
                _mouseDown = true;
                UpdateTouch(lParam);
                return 0;

            case WM_MOUSEMOVE:
                if (_mouseDown) UpdateTouch(lParam);
                return 0;

            case WM_LBUTTONUP:
                _mouseDown = false;
                TouchScreen.Release();
                return 0;

            case WM_KILLFOCUS:
                Keypad.Pressed = Buttons.None;
                return 0;

            case WM_CLOSE:
                _running = false;
                return 0;

            case WM_DESTROY:
                PostQuitMessage(0);
                _running = false;
                return 0;
        }

        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    private static void UpdateTouch(nint lParam)
    {
        if (_renderer is null) return;
        short mx = unchecked((short)(lParam.ToInt64() & 0xFFFF));
        short my = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF));
        if (_renderer.TryFindPixel(mx, my, _width, _height, out int px, out int py))
        {
            ScreenSizing sizing = GetEffectiveSizing();
            if (sizing == ScreenSizing.BottomOnly && py >= 0 && py < Video.VisibleLines)
            {
                TouchScreen.Touch(px, py);
                return;
            }
            if (py >= Video.VisibleLines && py < 2 * Video.VisibleLines)
            {
                TouchScreen.Touch(px, py - Video.VisibleLines);
                return;
            }
        }
        TouchScreen.Release();
    }

    private static void Press(int virtualKey, bool down)
    {
        if (_settingsOpen) return;
        Buttons button = Buttons.None;
        foreach (var kv in _settings.KeyBindings)
        {
            if (kv.Value == virtualKey) { button = kv.Key; break; }
        }
        if (button == Buttons.None) return;
        var pressed = Keypad.Pressed;
        Keypad.Pressed = down ? pressed | button : pressed & ~button;
    }

    private static bool PumpMessages()
    {
        while (PeekMessageW(out var message, 0, 0, 0, PM_REMOVE))
        {
            if (message.message == 0x0012) return false;
            TranslateMessage(ref message);
            DispatchMessageW(ref message);
        }
        PollKeyboard();
        return _running;
    }

    private static void PollKeyboard()
    {
        if (_hwnd == 0 || _settingsOpen || GetForegroundWindow() != _hwnd)
        {
            return;
        }

        Buttons state = Buttons.None;
        foreach (var kv in _settings.KeyBindings)
        {
            if ((GetAsyncKeyState(kv.Value) & 0x8000) != 0) state |= kv.Key;
        }
        Keypad.Pressed = state;
    }

    private static void OnSamplesReady(ReadOnlySpan<short> samples, int sampleRate)
    {
        _audioOut?.Write(samples);
    }

    private sealed class WinMmAudioOut : IDisposable
    {
        private const int BufferCount = 12;
        private const int BufferSamples = 512 * 2; // 512 stereo frames
        private const ushort WaveFormatPcm = 1;
        private const uint WhdrDone = 0x00000001;
        private const uint WhdrPrepared = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEHDR
        {
            public nint lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public nint dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public nint lpNext;
            public nint reserved;
        }

        [DllImport("winmm.dll")]
        private static extern int waveOutOpen(out nint phwo, uint uDeviceID, ref WAVEFORMATEX pwfx,
            nint dwCallback, nint dwInstance, uint fdwOpen);

        [DllImport("winmm.dll")]
        private static extern int waveOutPrepareHeader(nint hwo, WAVEHDR* pwh, uint cbwh);

        [DllImport("winmm.dll")]
        private static extern int waveOutUnprepareHeader(nint hwo, WAVEHDR* pwh, uint cbwh);

        [DllImport("winmm.dll")]
        private static extern int waveOutWrite(nint hwo, WAVEHDR* pwh, uint cbwh);

        [DllImport("winmm.dll")]
        private static extern int waveOutReset(nint hwo);

        [DllImport("winmm.dll")]
        private static extern int waveOutClose(nint hwo);

        private readonly nint _hwo;
        private readonly WAVEHDR* _headers;
        private readonly short* _pcm;
        private readonly object _gate = new();
        private int _next;
        private bool _disposed;

        public WinMmAudioOut(int sampleRate)
        {
            var fmt = new WAVEFORMATEX
            {
                wFormatTag = WaveFormatPcm,
                nChannels = 2,
                nSamplesPerSec = (uint)sampleRate,
                wBitsPerSample = 16,
                nBlockAlign = 4,
                nAvgBytesPerSec = (uint)(sampleRate * 4),
                cbSize = 0,
            };

            if (waveOutOpen(out _hwo, 0xFFFFFFFFu, ref fmt, 0, 0, 0) != 0)
            {
                _hwo = 0;
                return;
            }

            _headers = (WAVEHDR*)NativeMemory.AllocZeroed(BufferCount, (nuint)sizeof(WAVEHDR));
            _pcm = (short*)NativeMemory.AllocZeroed(BufferCount * BufferSamples, sizeof(short));
            uint byteLen = BufferSamples * sizeof(short);
            for (int i = 0; i < BufferCount; i++)
            {
                _headers[i].lpData = (nint)(_pcm + i * BufferSamples);
                _headers[i].dwBufferLength = byteLen;
                if (waveOutPrepareHeader(_hwo, &_headers[i], (uint)sizeof(WAVEHDR)) == 0)
                {
                    _headers[i].dwFlags |= WhdrDone;
                }
            }
        }

        public void Write(ReadOnlySpan<short> samples)
        {
            if (_hwo == 0 || _disposed) return;
            int count = Math.Min(samples.Length, BufferSamples);
            lock (_gate)
            {
                if (_disposed) return;
                for (int attempt = 0; attempt < BufferCount; attempt++)
                {
                    int idx = (_next + attempt) % BufferCount;
                    WAVEHDR* hdr = &_headers[idx];
                    if ((hdr->dwFlags & WhdrDone) != 0 || (hdr->dwFlags & WhdrPrepared) != 0 && hdr->dwUser == 0)
                    {
                        hdr->dwUser = 1;
                        var dst = new Span<short>(_pcm + idx * BufferSamples, BufferSamples);
                        if (_settings.Muted || _settings.Volume == 0)
                        {
                            dst[..count].Clear();
                        }
                        else if (_settings.Volume >= 100)
                        {
                            samples[..count].CopyTo(dst);
                        }
                        else
                        {
                            int scale = _settings.Volume;
                            for (int s = 0; s < count; s++)
                            {
                                dst[s] = (short)((samples[s] * scale) / 100);
                            }
                        }
                        hdr->dwBufferLength = (uint)(count * sizeof(short));
                        waveOutWrite(_hwo, hdr, (uint)sizeof(WAVEHDR));
                        _next = (idx + 1) % BufferCount;
                        return;
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                if (_hwo != 0)
                {
                    waveOutReset(_hwo);
                    for (int i = 0; i < BufferCount; i++)
                    {
                        waveOutUnprepareHeader(_hwo, &_headers[i], (uint)sizeof(WAVEHDR));
                    }
                    waveOutClose(_hwo);
                }
                if (_headers != null) NativeMemory.Free(_headers);
                if (_pcm != null) NativeMemory.Free(_pcm);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32SurfaceCreateInfo
    {
        public uint SType;
        public nint PNext;
        public uint Flags;
        public nint Hinstance;
        public nint Hwnd;
    }

    private const uint Win32SurfaceCreateInfoKhr = 1000009000;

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

    private static ulong CreateVulkanSurface(nint instance)
    {
        var vk = Vk.GetApi();
        nint pointer = vk.GetInstanceProcAddr(new Instance(instance), "vkCreateWin32SurfaceKHR");
        if (pointer == 0)
        {
            throw new InvalidOperationException("the Vulkan instance has no vkCreateWin32SurfaceKHR");
        }

        var create = (delegate* unmanaged<nint, Win32SurfaceCreateInfo*, nint, ulong*, int>)pointer;
        var info = new Win32SurfaceCreateInfo
        {
            SType = Win32SurfaceCreateInfoKhr,
            Hinstance = _hinstance,
            Hwnd = _hwnd,
        };
        ulong surface = 0;
        int result = create(instance, &info, 0, &surface);
        if (result != 0)
        {
            throw new InvalidOperationException($"vkCreateWin32SurfaceKHR failed with {result}");
        }
        return surface;
    }
}
