using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LibRecomp;
using MetalMax3.Experimental;
using MetalMax3.Experimental.BattleDebug;
using MetalMax3.Ui;
using MetalMax3.NativeGame;
using MetalMax3.NativeGame.Service;
using MetalMax3.Roguelike;
using NDSRenderer;
using NTRModern;

namespace MetalMax3;

internal static unsafe partial class Program
{
    private const string GameId = "mm3";
    private const string Title = "Metal Max 3";

    /// <summary>SDL3 的 F9 scancode(66)。Sdl3Native 未定义它,这里本地声明以免改动该文件。</summary>
    private const int SdlScancodeF9 = 66;
    private const int SdlScancodeF12 = 69;
    private const int SdlScancodeEscape = 41;
    private const int SdlScancodeQ = 20;
    private const int SdlScancodeE = 8;
    private const int SdlScancodeZ = 29;
    private const int SdlScancodeC = 6;
    private const int SdlScancodeV = 25;
    private const int SdlScancodeTab = 43;
    private const int SdlScancodeLeft = 80;
    private const int SdlScancodeRight = 79;
    private const int SdlScancodeUp = 82;
    private const int SdlScancodeDown = 81;
    // 字段偏移按当前随包 SDL3.dll 的实际事件布局校准（已用运行日志逐字节核对）。
    private const int SdlKeyboardScancodeOffset = 24;
    private const int SdlKeyboardModOffset = 32;
    private const int SdlKeyboardRepeatOffset = 37;
    private const int SdlMouseButtonOffset = 24;
    private const int SdlMouseXOffset = 28;
    private const int SdlMouseYOffset = 32;

    private static OverlayLayoutStore s_overlayLayouts = new();
    private static bool s_overlayEditorActive;
    private static OverlayLayout s_overlayEditorLayout;
    private static int s_overlayEditorDragMode;
    private static float s_overlayEditorDragStartX;
    private static float s_overlayEditorDragStartY;
    private static OverlayLayout s_overlayEditorDragStartLayout;
    private static bool s_overlayEditorTopTarget;
    private static int s_overlayActivePreset = -1;
    private static int s_overlayPendingPreset = -1;
    private static int s_overlayPendingCount;
    private static long s_overlayNextDetectTicks;
    private const int OverlayDetectIntervalMs = 40;
    private static readonly long OverlayDetectIntervalTicks = Stopwatch.Frequency * OverlayDetectIntervalMs / 1000;

    private static readonly int[] DefaultCaptureMilestones = [150, 390, 600, 860, 1000, 1150, 1400, 1650];

    private static long s_frames;
    /// <summary>功能3:遇敌率优化开关(宿主侧挂载点,默认关闭)。</summary>
    private static bool s_encounterRateOpt;
    internal static long GameFrame => Interlocked.Read(ref s_frames);
    private static bool s_inBattle;
    private static bool s_suppressBattleHudSplit;
    /// <summary>
    /// 从遇敌音效同帧起算约 170 帧：前约 140 帧用来完成镜头推进、扫描线收束、警戒闪烁或风车旋转，
    /// 后约 30 帧等待战斗画面搭建完成（约第 140 个模拟帧）后再揭示新场景。按模拟帧推进，不依赖墙钟或刷新率。
    /// </summary>
    private const int BattleTransitionDurationFrames = 170;
    private static int s_battleTransitionFrames;
    /// <summary>转场结束后，下屏四张 HUD 卡片从上到下依次滑入的时长。</summary>
    private const int BattleHudRevealDurationFrames = 40;
    private static int s_battleHudRevealFrames = -1;
    /// <summary>遇敌入口只负责发请求；进度与渲染器状态统一在提交帧的线程推进。</summary>
    private static volatile bool s_battleTransitionRequested;
    private static volatile bool s_battleTransitionRunning;
    /// <summary>战斗场景开场函数 <c>FUN_02095720</c> 的代码范围(0x02095720..0x02097110,长度 0x19F0)。</summary>
    private const uint BattleSceneStart = 0x02095720u;
    private const uint BattleSceneEnd = 0x02097110u;
    /// <summary>
    /// 当前是否处于战斗(宽屏边距 / 战斗镜头 / 下屏拆分 / 战斗高清素材都以此为准)。
    /// <para>
    /// 判定策略:纯事件锁存(无任何帧号超时):
    /// 进战斗由 <c>FUN_02092A80</c> / <c>FUN_02095720</c> / <c>FUN_02027280</c>(战斗镜头)置位;
    /// 出战斗由 <c>FUN_020955B4</c>(战斗退场清理,在 <c>FUN_02092A80</c> 终态调用,无需推摇杆)
    /// 或 <c>FUN_02027280</c>(大世界相机接管)精准清位。
    /// </para>
    /// </summary>
    private static bool IsInBattle() => Volatile.Read(ref s_inBattle);

    /// <summary>
    /// 战斗 HUD 拆分当前是否生效。战斗结算进入掉落物获取阶段后，通过公共物品界面
    /// <c>FUN_020856F8</c> 挂起拆分并保持原版下屏显示，直到本场战斗结束；
    /// 普通物品入包、战车装备装载等掉落入库流程都会经过该函数（但调用点不止一个）。
    /// 不能在每次 UI 调用返回时恢复拆分，否则物品逐件显示或等待确认期间会在两种布局间来回切换。
    /// 这里只关掉下屏拆分，不能让整个战斗状态跟着退出，否则战斗背景也会突然变窄。
    /// </summary>
    private static bool IsBattleHudSplitActive()
    {
        return IsInBattle() && _settings.BattleHudSplit && !Volatile.Read(ref s_suppressBattleHudSplit);
    }

    /// <summary>
    /// 真正遇敌的过场调度函数（在播放遇敌音效的同一帧调用）只发一次请求。
    /// 不能用“屏幕变白”推断遇敌：标题和厂商界面也会淡入淡出，会造成误触发。
    /// </summary>
    private static void RequestBattleTransition()
    {
        Volatile.Write(ref s_battleTransitionRequested, true);
    }

    /// <summary>
    /// 在提交当前帧前按模拟帧推进画面转场。转场完成后再等原版白闪寄存器归零才恢复，
    /// 避免较慢/较快的模拟节奏下在白闪尚未结束时露出白屏；全程只在提交帧线程改渲染器状态。
    /// </summary>
    private static void UpdateBattleTransition(VideoFrame frame, int engineBWordOffset)
    {
        if (_renderer is null) return;

        if (Volatile.Read(ref s_battleTransitionRequested))
        {
            Volatile.Write(ref s_battleTransitionRequested, false);
            if (!s_battleTransitionRunning && _settings.BattleTransitionMode != 0 && _settings.BattleTransitionStrength > 0)
            {
                s_battleTransitionFrames = 0;
                s_battleHudRevealFrames = -1;
                _renderer.SetBattleHudRevealProgress(-1f);
                _renderer.SetBattleTransitionProgress(0f);
                s_battleTransitionRunning = true;
                Console.Error.WriteLine($"[BATTLEFX] start via encounter transition frame={Interlocked.Read(ref s_frames)} mode={_settings.BattleTransitionMode} strength={_settings.BattleTransitionStrength}");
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

        // 屏蔽只作用在 Submit 的副本里，frame.Lines 仍是原版寄存器值。这里检查原版淡出是否真正结束；
        // 若结束时还有残留，就保持 p=1 的原样画面（但仍屏蔽白闪）直到归零。
        if ((frame.Lines[21] & 0xFFFFu) == 0 && (frame.Lines[engineBWordOffset + 27] & 0xFFFFu) == 0)
        {
            s_battleTransitionRunning = false;
            _renderer.SetBattleTransitionProgress(-1f);
            Console.Error.WriteLine($"[BATTLEFX] end frame={Interlocked.Read(ref s_frames)}");
            StartBattleHudReveal();
        }
    }

    /// <summary>
    /// 转场已经结束、正式进入战斗时，仅当启用战斗玩家信息布局优化才播放下屏四卡依次闪入。
    /// </summary>
    private static void StartBattleHudReveal()
    {
        if (_renderer is null) return;
        if (!IsBattleHudSplitActive())
        {
            s_battleHudRevealFrames = -1;
            _renderer.SetBattleHudRevealProgress(-1f);
            Console.Error.WriteLine($"[BATTLEFX] hud reveal skipped frame={Interlocked.Read(ref s_frames)} inBattle={IsInBattle()} split={_settings.BattleHudSplit} suppressed={Volatile.Read(ref s_suppressBattleHudSplit)}");
            return;
        }
        s_battleHudRevealFrames = 0;
        _renderer.SetBattleHudRevealProgress(0f);
        Console.Error.WriteLine($"[BATTLEFX] hud reveal start frame={Interlocked.Read(ref s_frames)} duration={BattleHudRevealDurationFrames}");
    }

    private static void UpdateBattleHudReveal()
    {
        if (_renderer is null || s_battleHudRevealFrames < 0) return;
        if (!IsBattleHudSplitActive())
        {
            Console.Error.WriteLine($"[BATTLEFX] hud reveal cancel frame={Interlocked.Read(ref s_frames)} revealFrame={s_battleHudRevealFrames} inBattle={IsInBattle()} split={_settings.BattleHudSplit} suppressed={Volatile.Read(ref s_suppressBattleHudSplit)}");
            s_battleHudRevealFrames = -1;
            _renderer.SetBattleHudRevealProgress(-1f);
            return;
        }
        s_battleHudRevealFrames++;
        if (s_battleHudRevealFrames >= BattleHudRevealDurationFrames)
        {
            s_battleHudRevealFrames = -1;
            _renderer.SetBattleHudRevealProgress(-1f);
            Console.Error.WriteLine($"[BATTLEFX] hud reveal end frame={Interlocked.Read(ref s_frames)}");
            return;
        }
        _renderer.SetBattleHudRevealProgress((float)s_battleHudRevealFrames / BattleHudRevealDurationFrames);
    }

    /// <summary>
    /// 调试用脚本式按键序列(MM3_AUTOPRESS),仅用于无人守测试。
    /// 格式:<c>起始帧:周期帧:按键1,按键2*重复次数,...</c>,
    /// 例如 <c>1500:40:start,wait,down,wait,a,a,right*4,up*2</c>。
    /// </summary>
    private static Buttons[]? s_autopressSequence;
    private static bool[]? s_autopressHolds;
    private static long s_autopressStartFrame = 1060;
    private static int s_autopressPeriodFrames = 40;
    private static bool s_autopressScriptLoaded;

    /// <summary>无人守调试:每 N 帧连续截图(<c>MM3_CAPTURE_EVERY</c>)。</summary>
    private static int s_captureEvery;
    private static long s_nextCaptureEveryFrame = 1;
    private static string? s_captureEveryDir;
    /// <summary>无人守调试:在指定帧采集 α=0/0.25/0.5/0.75/1 的一组插值画面(<c>MM3_GX_PROBE</c>)。</summary>
    private static string? s_gxProbeDir;
    private static long s_gxProbeFrame = -1;
    private static bool s_gxProbeDone;
    /// <summary>调试:从指定帧开始自动寻找“真正有运动”的场景再采集 α 序列(<c>MM3_GX_PROBE_MOTION</c>)。</summary>
    private static string? s_gxMotionProbeDir;
    private static long s_gxMotionProbeStart = -1;
    private static bool s_gxMotionProbeDone;
    /// <summary>探针触发阈值:对齐区间内真正变化的矩阵参数条目数(默认 12)。</summary>
    private static int s_gxMotionMinParams = 12;
    private static bool s_debugCaptureLoaded;

    /// <summary>调试:按现实呈现顺序连续保存已呈现帧(<c>MM3_GX_DUMP_PRESENTS="dir,start,count"</c>)。</summary>
    private static string? s_presentDumpDir;
    private static long s_presentDumpStart;
    private static long s_presentDumpStartFrame = -1;
    private static int s_presentDumpCount;
    private static bool s_presentDumpMotionTrigger;
    private static bool s_presentDumpStarted;
    private static int s_presentDumpSaved;
    private static bool s_presentDumpLoaded;
    private static bool s_presentDumpHotkeyRequested;

    private static long s_prevFrameTs;
    private static double s_lastFrameMs;
    private static double s_maxFrameMs;
    /// <summary>最近一帧 <c>_renderer.Submit</c> 的耗时(毫秒),供窗口标题实时显示。</summary>
    private static double s_lastSubmitMs;
    private static int s_lastGc0 = GC.CollectionCount(0);
    private static int s_lastGc1 = GC.CollectionCount(1);
    private static int s_lastGc2 = GC.CollectionCount(2);
    private static int s_lastOvLoadInFrame = -1;
    private static readonly string PerfLogPath = Path.Combine(AppContext.BaseDirectory, "log", "perf_spikes.log");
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
    private static bool s_developerTools;
    private static volatile bool _paused;
    private static int _stepRequests;
    private static bool _mouseDown;
    private static FrameRenderer? _renderer;

    /// <summary>调试:在指定帧抓一次机器状态快照(MM3_SAVESTATE_PROBE=帧号),用于验证真实状态下的快照大小/耗时。</summary>
    private static readonly int s_saveStateProbeFrame =
        int.TryParse(Environment.GetEnvironmentVariable("MM3_SAVESTATE_PROBE"), out int saveStateProbeFrame)
            ? saveStateProbeFrame
            : 0;

    /// <summary>调试:在指定帧做一次完整的即时存档捕获(MM3_SAVESTATE_CAPTURE=帧号)。</summary>
    private static readonly int s_savestateCaptureFrame =
        int.TryParse(Environment.GetEnvironmentVariable("MM3_SAVESTATE_CAPTURE"), out int savestateCaptureFrame)
            ? savestateCaptureFrame
            : 0;

    /// <summary>调试/自动化:启动后第 200 帧把内存快照写进指定槽位(--state-save N)。</summary>
    private static int s_stateSaveSlot;

    /// <summary>调试/自动化:启动时从指定槽位读档(--state-load N)。</summary>
    private static int s_stateLoadSlot;

    private static bool s_stateSaveDone;
    private static bool s_savestateCaptured;
    /// <summary>进程内读档/启动时需要传给 Game.Start 的即时存档数据。成功启动后清空。</summary>
    private static string? s_pendingStatePath;
    private static byte[]? s_pendingLoadState;
    /// <summary>即时存档槽位元数据的递增版本号；每次保存/删除/切换槽位后通知 UI 重建卡片。</summary>
    private static int s_saveSlotsRevision;

    /// <summary>原生 UI（mm3_ui.dll）是否已经初始化成功；无 UI 的无人守模式保持 false。</summary>
    private static bool _uiReady;

    /// <summary>最近一次推送给 UI 的自定义金手指文本/状态版本，避免每帧重复拷贝。</summary>
    private static long s_customCheatsUiVersion = -1;

    /// <summary>自动回归输入:为 true 时 PollSdlInputs 不再覆盖脚本设置的按键。</summary>
    private static bool s_autoNewGame;

    private static Buttons s_autoPressed;

    /// <summary>调试/回归:强制或上的金手指位掩码(MM3_CHEATS=十进制),绕过 UI 设置同步。</summary>
    private static readonly ulong s_forcedCheats =
        ulong.TryParse(Environment.GetEnvironmentVariable("MM3_CHEATS"), out ulong forcedCheats) ? forcedCheats : 0UL;

    private static bool s_autoReleaseDialog;
    private static void SetAutoPressed(Buttons buttons)
    {
        // 自动按键和实体按键一样，在菜单关闭后等确认/取消键松开再交给地图。
        bool consumed=GameDialogs.RouteButtons(buttons);
        s_autoReleaseDialog=(consumed || s_autoReleaseDialog) && (buttons & (Buttons.A | Buttons.B))!=0;
        Keypad.Pressed = consumed || s_autoReleaseDialog ? Buttons.None : buttons;
        s_autoPressed = buttons;
    }

    /// <summary>调试写入(MM3_POKE=地址:宽度:值,...),每帧覆盖主存,用于除错地图等实验。</summary>
    private static readonly (uint Address, int Width, uint Value)[] s_debugPokes = ParseDebugPokes();

    private static (uint Address, int Width, uint Value)[] ParseDebugPokes()
    {
        string? spec = Environment.GetEnvironmentVariable("MM3_POKE");
        if (string.IsNullOrWhiteSpace(spec))
        {
            return [];
        }

        var result = new List<(uint, int, uint)>();
        foreach (string part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pieces = part.Split(':');
            if (pieces.Length == 3
                && uint.TryParse(pieces[0], System.Globalization.NumberStyles.HexNumber, null, out uint addr)
                && int.TryParse(pieces[1], out int width)
                && uint.TryParse(pieces[2], System.Globalization.NumberStyles.HexNumber, null, out uint value))
            {
                result.Add((addr, Math.Clamp(width, 1, 4), value));
            }
        }

        return result.ToArray();
    }

    private static void ApplyDebugPokes()
    {
        if (s_debugPokes.Length == 0 || WanMultiplayer.IsActive)
        {
            return;
        }

        byte[] ram = NTRModern.WanHooks.MainRam;
        foreach (var (address, width, value) in s_debugPokes)
        {
            uint offset = address - 0x02000000;
            if (offset >= ram.Length)
            {
                continue;
            }

            for (int i = 0; i < width && offset + i < ram.Length; i++)
            {
                ram[offset + i] = (byte)(value >> (8 * i));
            }
        }
    }

    // A2:高清 3D 贴图的加载/导出都走后台线程,这几个字段负责防重入与结果交接。
    private static readonly object s_hdTextureLoadLock = new();
    private static bool s_hdTextureLoadRunning;
    private static List<FrameRenderer.HdTexture>? s_pendingHdTextures;
    // 后台线程已打包好的 words:帧线程只做一次 MapMemory 拷贝,不再逐像素转换。
    private static uint[]? s_pendingHdWords;
    private static bool s_hashHdDone;
    private static bool s_hashHdBattleActive;
    // A2-FIELD:每次切换场景/重新发起加载时递增;后台任务只有携带当前 epoch 才能提交结果,
    // 防止离开战斗/切地图后旧任务把过期的高清贴图绑定到新场景上。
    private static int s_hdLoadEpoch;
    // A2-FIELD:大世界(非战斗)高清绑定状态,见 FieldHdOnFrame。
    private const int FieldHdPollIntervalFrames = 15;
    // A2-FIELD:远景贴图解码缓存(按原始 VRAM 快照指纹 + 贴图参数复用已解码 RGBA8,消除轮询重解与分配)。
    private static readonly VramTextureDumper.FieldDecodeCache s_fieldDecodeCache = new();
    private static int s_fieldHdPollCountdown;
    private static string? s_fieldHdBoundSig;
    private static readonly Dictionary<(uint VramOfs, int Width, int Height), string> s_fieldHdBoundSlots = new();
    private static int s_fieldHdEmptyPolls;
    private static long s_fieldHdLastErrorLogTs;

    // 临时性能诊断(MM3_FIELD_DIAG=1):逐帧记录 dt / 轮询 / 上传 / GC,输出到 baseDir/perf_diag.log。
    private static readonly bool s_diagOn = Environment.GetEnvironmentVariable("MM3_FIELD_DIAG") == "1";
    private static StreamWriter? s_diagWriter;
    private static bool s_diagInit;
    private static string s_diagPollDetail = "";

    private static void DiagLine(string line)
    {
        if (!s_diagInit)
        {
            s_diagInit = true;
            if (s_diagOn)
            {
                try
                {
                    string logDir = Path.Combine(AppContext.BaseDirectory, "log");
                    Directory.CreateDirectory(logDir);
                    s_diagWriter = new StreamWriter(Path.Combine(logDir, "perf_diag.log"), false, Encoding.UTF8) { AutoFlush = false };
                }
                catch
                {
                    s_diagWriter = null;
                }
            }
        }
        s_diagWriter?.WriteLine(line);
        s_diagWriter?.Flush();
    }

    // A2:PNG 解码缓存(LRU)。反复进出同一战斗时不再重复解码 2048x2048 PNG,
    // 消除"先原图、几秒后跳高清"的闪烁。按文件内容 hash 作 key,按字节数限制容量。
    private static readonly long HdDecodeCacheMaxBytes = ReadHdDecodeCacheLimit();
    private static readonly object s_hdDecodeCacheLock = new();
    private static readonly Dictionary<string, HdDecodedPng> s_hdDecodeCache = new();
    private static long s_hdDecodeCacheBytes;
    private static long s_hdDecodeCacheSeq;
    private static long s_hdEvictedBytes;

    private sealed class HdDecodedPng
    {
        public required int Width;
        public required int Height;
        public required byte[] Rgba;
        public required long FileStamp;  // 用于判断文件是否变化
        public required long LastUsedSeq; // LRU 淘汰序
    }

    private static readonly object s_perfLogLock = new();

    private static long ReadHdDecodeCacheLimit()
    {
        const int defaultMb = 256; // 默认 256 MiB（可容纳完整城镇远景，避免进出战斗反复重解 PNG），MM3_HD_CACHE_MB 可调
        int mb = defaultMb;
        if (int.TryParse(Environment.GetEnvironmentVariable("MM3_HD_CACHE_MB"), out int envMb) && envMb > 0)
        {
            mb = envMb;
        }
        return (long)mb * 1024 * 1024;
    }
    private static SdlAudioOut? _audioOut;
    private static HostSettings _settings = new();
    private static string _settingsPath = "";
    private static string _defaultsSettingsPath = "";
    private static HostSettings _defaultSettings = new();
    private static string _dataFolder = "";
    private static string _userFolder = "";
    private static string? _activeRomPath;
    private static bool _romReady;
    private static bool _isFullscreen;
    private static bool _hasAppliedFirstScale;
    private static nint _activeGamepad;
    private static bool _prevFullscreenKey;
    private static bool _prevF2Key;
    private static bool _prevF3Key;
    private static bool _prevF4Key;
    private static bool _saveHeld, _loadHeld, _prevSlotHeld, _nextSlotHeld;

    /// <summary>当前即时存档槽位(1..<see cref="SaveSlots.Count"/>)。</summary>
    private static int _saveSlot = 1;
    private static AutoSaveManager? s_autoSaveManager;
    private static int s_autoSaveSlotsRevision;
    private static long s_lastAutoSaveTickMs;

    /// <summary>调试/自动化:启动后第 30 帧执行一次槽位存/读(<c>--slot-save/--slot-load</c>)。</summary>
    private static int s_pendingSlotSave;
    private static int s_pendingSlotLoad;
    private static bool _windowFocused = true;
    private static bool _prevFfKey;
    private static bool _prevRogueToggleHeld;
    private static int _prevRogueNavCode = 4;
    private static bool _prevRogueConfirmHeld;
    private static bool _prevRogueCancelHeld;
    private static bool _prevRogueMenuHeld;
    private static bool _prevRogueLHeld;
    private static bool _prevRogueRHeld;
    private static bool _prevRogueYHeld;
    private static bool _fastForwarding;

    /// <summary>实验性 120FPS 模式的上一状态:仅在真正切换的那一刻打一行日志,避免每帧刷屏。</summary>
    private static bool s_lastHighRefreshEnabled;

    /// <summary>调试:<c>MM3_GX_STATS=1</c> 时每 2 秒输出一行 120FPS 插值与呈现性能。</summary>
    private static bool s_gxStatsEnabled;

    // 广域网联机(dswan)参数与一次性启动标记。
    private static string s_wanServerUrl = WanMultiplayer.DefaultServerUrl;
    private static ushort s_wanUdpPort = WanMultiplayer.DefaultUdpPort;
    private static string s_wanCurrentMode = WanModeValidator.ModeFree;
    private static WanBattleRules s_wanRules = WanBattleRules.Default;
    private static WanBatterySaveSlot[] s_wanBatterySaves = [];
    private static int s_wanDefaultSaveSlot;
    private static int s_wanSelectedSaveSlot;
    private static bool s_wanMyReady;
    private static bool s_wanHostReady;
    private static bool s_wanGuestReady;
    private static bool s_wanGuestPresent;
    private static string s_wanRoomName = "";
    private static string s_wanHostName = "";
    private static string s_wanGuestName = "";
    private static string s_wanHostSave = "";
    private static string s_wanGuestSave = "";
    private static bool s_wanDsLaunchTriggered;
    private static long s_wanGuestLeftSuppressUntilMs;
    private static int s_wanSelectedCharSlot;
    private static int s_wanRandomMapIndex = -1;
    private static int s_lastPublishedLoadingRev = -1;
    private static int s_wanLastPushedBgState = -1;
    private static bool s_wanRoomStateDirty;
    private static bool s_wanForceRelay;
    private static bool s_wanStartAttempted;

    private static readonly ConcurrentQueue<(Mm3Action Action, int Arg, string? Path)> s_actionQueue = new();

    /// <summary>UI 线程每帧从 <see cref="WanMultiplayer.DrainChatMessages"/> 取出的聊天消息临时缓冲(复用,避免每帧分配)。</summary>
    private static readonly List<(string Sender, string Text)> s_chatMessages = new(16);

    private static int CountNonZero(ReadOnlySpan<byte> span)
    {
        int nz = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] != 0) nz++;
        }
        return nz;
    }

    /// <summary>
    /// 进程入口:最开头初始化后台文件日志(<c>log/mm3_*.log</c>),再用 try/catch/finally 包裹主流程 ——
    /// 主线程任何未捕获异常都会以 <c>Fatal</c> 同步落盘,退出时一定关闭日志系统。
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        GameLogger.Init(args);
        try
        {
            return RunMain(args);
        }
        catch (Exception ex)
        {
            GameLogger.Fatal("MAIN", "主线程未捕获异常", ex);
            // 交互式运行(玩家双击)时,失败不能只留一行日志就静默退出:
            // 先落盘,再弹一个带错误摘要与日志路径的对话框,最后以退出码 1 结束。
            // 无人守 / 自动化运行(--seconds、MM3_NO_DIALOG=1、非 Windows)不弹框,同样以退出码 1 结束:
            // 这里不能再 throw —— 未处理异常会拉起 Windows 错误报告(WerFault),把自动化进程挂住。
            if (!NativeDialog.IsEnabled)
            {
                GameLogger.Info("MAIN", "已跳过交互式错误提示框(无人守模式 / MM3_NO_DIALOG=1),以退出码 1 结束");
                return 1;
            }

            ShowFatalDialog(ex);
            return 1;
        }
        finally
        {
            GameLogger.Shutdown();
        }
    }

    /// <summary>启动阶段失败的归类,只用来挑选 <see cref="ShowFatalDialog"/> 的文案。</summary>
    private enum StartupStage
    {
        /// <summary>不是启动阶段,而是运行中崩溃。</summary>
        None,

        /// <summary>SDL 初始化 / 创建窗口失败。</summary>
        Window,

        /// <summary>Vulkan 实例 / 设备 / 交换链 / 描述符池 / 渲染管线初始化失败。</summary>
        Graphics,
    }

    private static StartupStage s_startupStage;

    /// <summary>启动失败的补充细节(例如 <c>SDL_GetError()</c> 的文本),没有则为 <c>null</c>。</summary>
    private static string? s_startupDetail;

    /// <summary>
    /// 致命错误的模态提示框:把“双击没反应”变成玩家看得懂、能反馈的界面。
    /// <para>
    /// 启动阶段按 <see cref="s_startupStage"/> 给出针对性建议(显卡驱动 / Vulkan / SDL 运行库),
    /// 运行中崩溃则给出通用提示;两种情况都附带日志文件绝对路径,方便直接回报。
    /// </para>
    /// </summary>
    private static void ShowFatalDialog(Exception? ex)
    {
        string? logPath = GameLogger.LogFilePath;
        if (string.IsNullOrWhiteSpace(logPath))
        {
            logPath = null;
        }
        else
        {
            // 先确保日志已经落盘:玩家点“确定”之后可能直接截图/附文件给开发者。
            GameLogger.Flush(2000);
        }

        string message = DescribeException(ex);
        (string caption, string body) = BuildFatalDialogText(s_startupStage, message, logPath);
        NativeDialog.ShowError(caption, body);
    }

    /// <summary>
    /// 组装致命错误对话框的标题与正文(纯字符串,不触碰 UI,便于单独核对文案)。
    /// 启动阶段给出针对性建议(显卡驱动 / Vulkan / SDL 运行库),运行中崩溃给通用提示;
    /// 两者都附带日志文件绝对路径,方便玩家直接回报。
    /// </summary>
    private static (string Caption, string Body) BuildFatalDialogText(StartupStage stage, string message, string? logPath)
    {
        // SDL 的失败信息里带 "Vulkan" 时,说明根子仍在图形接口上,而不是窗口/桌面会话。
        bool vulkanRelated = stage == StartupStage.Graphics
            || message.Contains("Vulkan", StringComparison.OrdinalIgnoreCase);

        var body = new StringBuilder();
        string caption;
        switch (stage)
        {
            case StartupStage.Graphics:
                caption = "Metal Max 3 - 图形初始化失败";
                body.Append("游戏无法启动:Vulkan 图形渲染器初始化失败。\n\n");
                body.Append($"错误信息:\n{message}\n\n");
                body.Append("常见原因与处理:\n");
                body.Append("1. 显卡驱动过旧或安装不完整 —— 请到 NVIDIA / AMD / Intel 官网更新到最新驱动;\n");
                body.Append("2. 当前环境没有可用的 Vulkan 设备 —— 远程桌面、云电脑、部分虚拟机与精简系统常见;\n");
                body.Append("3. 系统缺少 Vulkan 运行库(vulkan-1.dll)。\n");
                break;
            case StartupStage.Window:
                caption = "Metal Max 3 - 窗口初始化失败";
                body.Append("游戏无法创建窗口。\n\n");
                body.Append($"错误信息:\n{message}\n\n");
                body.Append(vulkanRelated
                    ? "该错误与 Vulkan 图形接口有关:请更新显卡驱动,并确认当前环境(远程桌面 / 云电脑 / 虚拟机)提供 Vulkan 支持。\n"
                    : "可能原因:显卡驱动异常、远程桌面会话限制,或系统缺少 SDL3 运行库。\n");
                break;
            default:
                caption = "Metal Max 3 - 运行出错";
                body.Append("游戏遇到未处理的错误,即将退出。\n\n");
                body.Append($"错误信息:\n{message}\n");
                break;
        }

        body.Append(logPath is null
            ? "\n日志系统未能初始化,无法提供日志文件。"
            : $"\n日志文件:\n{logPath}\n\n如果问题反复出现,请把上面这个日志文件发给开发者。");

        return (caption, body.ToString());
    }

    /// <summary>
    /// 把异常链压成简短摘要(类型 + 消息),避免 MessageBox 被完整堆栈撑爆。
    /// 总长度限制在 900 字符内,超出部分以省略号截断。
    /// </summary>
    private static string DescribeException(Exception? ex)
    {
        var text = new StringBuilder();
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            string part = $"{e.GetType().Name}: {e.Message}";
            if (part.Length > 400)
            {
                part = part[..400] + "…";
            }

            if (text.Length > 0)
            {
                text.Append("\n→ ");
            }

            text.Append(part);
            if (text.Length > 700)
            {
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(s_startupDetail))
        {
            // 只有补充细节、没有异常时不要多出一个孤零零的箭头。
            text.Append(text.Length > 0 ? "\n→ " : "").Append(s_startupDetail);
        }

        string result = text.Length == 0 ? "（没有可用的异常信息）" : text.ToString();
        return result.Length > 900 ? result[..900] + "…" : result;
    }

    /// <summary>原 <c>Main</c> 主体(逻辑零变化),仅拆出来便于统一的日志 / 异常外壳包裹。</summary>
    private static int RunMain(string[] args)
    {
        int seconds = 0;
        bool hasSeconds = false;
        bool forceWindow = false;
        int slotSave = 0; // 调试/自动化:启动后直接写指定槽位
        int slotLoad = 0; // 调试/自动化:启动后直接读指定槽位
        byte[]? loadState = null; // --load-state <path>:启动时直接恢复即时存档
        bool autoNewGame = false;
        bool autoStart = false;
        bool roguelike = false;
        bool roguelikeReset = false;
        int roguelikeTestBattle = 0;
        string? captureDir = null;
        string? romOverride = null;
        string? dumpNativePath = null; // --dump-native <path>:离线打印背包/战车后直接退出
        bool dumpNativeLive = false;   // --dump-native-live:运行中定时把背包/战车快照写入日志
        bool dumpNamesLive = false;    // --dump-names-live:运行中定时转储名字缓存（调查用）
        bool wanHostRequested = false;
        string? wanJoinCode = null;
        bool wanServerOverride = false;
        bool wanUdpOverride = false;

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
            else if (args[i] == "--dump-native" && i + 1 < args.Length)
            {
                dumpNativePath = args[++i];
            }
            else if (args[i] == "--dump-native-live")
            {
                dumpNativeLive = true;
            }
            else if (args[i] == "--dump-names-live")
            {
                dumpNamesLive = true;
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
            else if (args[i] == "--roguelike")
            {
                roguelike = true;
            }
            else if (args[i] == "--roguelike-reset")
            {
                roguelike = true;
                roguelikeReset = true;
            }
            else if (args[i] == "--roguelike-test-battle" && i + 1 < args.Length && int.TryParse(args[i + 1], out int rlBattleId))
            {
                roguelike = true;
                roguelikeTestBattle = rlBattleId;
                i++;
            }
            else if (args[i] == "--slot-save" && i + 1 < args.Length && int.TryParse(args[i + 1], out int slotSaveArg))
            {
                slotSave = slotSaveArg;
                i++;
            }
            else if (args[i] == "--slot-load" && i + 1 < args.Length && int.TryParse(args[i + 1], out int slotLoadArg))
            {
                slotLoad = slotLoadArg;
                i++;
            }
            else if (args[i] == "--load-state" && i + 1 < args.Length)
            {
                try
                {
                    byte[] candidate = File.ReadAllBytes(args[++i]);
                    if (LibRecomp.Savestate.TryValidate(candidate, out string stateError))
                    {
                        loadState = candidate;
                        s_pendingStatePath = Path.GetFullPath(args[i]);
                    }
                    else
                    {
                        Console.Error.WriteLine("[SAVESTATE] 快照无效，改为正常启动: " + stateError);
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("[SAVESTATE] 读取存档失败: " + ex.Message);
                }
            }
            else if (args[i] == "--state-save" && i + 1 < args.Length && int.TryParse(args[i + 1], out int stateSaveSlot))
            {
                s_stateSaveSlot = stateSaveSlot;
                i++;
            }
            else if (args[i] == "--state-load" && i + 1 < args.Length && int.TryParse(args[i + 1], out int stateLoadSlot))
            {
                s_stateLoadSlot = stateLoadSlot;
                i++;
            }
            else if (args[i] == "--wan-server" && i + 1 < args.Length)
            {
                s_wanServerUrl = args[++i];
                wanServerOverride = true;
            }
            else if (args[i] == "--wan-udp-port" && i + 1 < args.Length && ushort.TryParse(args[i + 1], out ushort wanPort))
            {
                s_wanUdpPort = wanPort;
                wanUdpOverride = true;
                i++;
            }
            else if (args[i] == "--wan-host")
            {
                wanHostRequested = true;
            }
            else if (args[i] == "--wan-join" && i + 1 < args.Length)
            {
                wanJoinCode = args[++i];
            }
            else if (args[i] == "--wan-force-relay")
            {
                s_wanForceRelay = true;
            }
        }

        // --dump-native <path>:不启动游戏，离线读取 .mm3state 并打印背包/战车后退出。
        if (dumpNativePath is not null)
        {
            try
            {
                Console.Out.WriteLine(NativeGameDebug.DumpStateFile(dumpNativePath));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[NativeGame] 读取失败: " + ex.Message);
                return 1;
            }
        }

        bool headless = hasSeconds && !forceWindow;
        if (headless && autoNewGame && Environment.GetEnvironmentVariable("MM3_DIALOG_INPUT_TEST") == "1")
            GameDialogs.EnableHeadlessTest();
        s_autoNewGame = autoNewGame;
        s_pendingSlotSave = slotSave;
        s_pendingSlotLoad = slotLoad;
        if (!string.IsNullOrEmpty(captureDir))
        {
            Directory.CreateDirectory(captureDir);
        }

        _dataFolder = Path.Combine(AppContext.BaseDirectory, "data");
        _userFolder = Path.Combine(AppContext.BaseDirectory, "user");
        Directory.CreateDirectory(_dataFolder);
        Directory.CreateDirectory(_userFolder);
        MigrateLegacyUserData(_dataFolder, _userFolder);
        if (s_stateLoadSlot > 0)
        {
            string statePath = SaveSlots.StatePathOf(_userFolder, s_stateLoadSlot);
            try
            {
                byte[] candidate = File.ReadAllBytes(statePath);
                if (LibRecomp.Savestate.TryValidate(candidate, out string stateError))
                {
                    loadState = candidate;
                    s_pendingStatePath = statePath;
                    Console.Error.WriteLine($"[STATE] load slot {s_stateLoadSlot}: {loadState.Length} bytes <- {statePath}");
                }
                else
                {
                    Console.Error.WriteLine($"[STATE] slot {s_stateLoadSlot} invalid, normal boot: {stateError}");
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[STATE] load slot {s_stateLoadSlot} failed: {ex.Message}");
            }
        }
        // 必须在 --state-load 的槽位文件读入之后再登记，否则命令行读档会被当成普通启动。
        s_pendingLoadState = loadState;
        _defaultsSettingsPath = Path.Combine(_dataFolder, "defaults.ini");
        string legacySettingsPath = Path.Combine(_dataFolder, "settings.ini");
        _settingsPath = Path.Combine(_userFolder, "settings.ini");
        (_settings, _defaultSettings) = HostSettings.LoadLayered(_defaultsSettingsPath, _settingsPath, legacySettingsPath);
        s_overlayLayouts = OverlayLayoutStore.Load(ReadDefaultOverlayLayouts());
        // 玩家自己的录制/修改优先于随包默认值，但默认预设不能在读取 settings.ini 时被丢掉。
        foreach (var preset in OverlayLayoutStore.Load(_settings.OverlayLayouts).Presets)
        {
            s_overlayLayouts.Upsert(preset.Fingerprint, preset.Layout);
        }
        // 在启动器显示前锁定本次设置，选择“稍后重启”不会中途切换补丁。
        bool tankMenuY = _settings.TankMenuYSwitch;
        bool hdDialog = _settings.HdDialogText && !_settings.RmiWindowed;
        int dialogFont = _settings.HdDialogFont, dialogSize = _settings.HdDialogSize, dialogTint = _settings.HdDialogTint;
        // 自定义金手指：文件位于 user/cheats/custom.txt，不存在时自动生成模板。
        // 必须在 UI 初始化前加载，这样「设置 → 金手指」页打开即可看到状态与分组列表。
        CustomCheats.Initialize(_userFolder);
        // 肉鸽远征：独立存档位于 user/saves/roguelike，不占用原版存档槽。
        RoguelikeRuntime.Initialize(_userFolder);
        if (roguelike)
        {
            RoguelikeRuntime.PrepareDedicatedSave(resetToSeed: roguelikeReset);
            if (roguelikeTestBattle > 0)
            {
                RoguelikeRuntime.ConfigureHeadlessBattleTest(roguelikeTestBattle);
            }
            autoStart = true;
        }
        // 广域网服务器 / UDP 端口:命令行显式传入时同步覆盖 _settings(本次运行生效),
        // 否则反过来以 mm3.ini 里持久化的配置为准,保证 UI 面板与实际连接参数始终一致。
        if (wanServerOverride)
        {
            _settings.WanServerUrl = string.IsNullOrWhiteSpace(s_wanServerUrl) ? WanMultiplayer.DefaultServerUrl : s_wanServerUrl.Trim();
        }

        s_wanServerUrl = string.IsNullOrWhiteSpace(_settings.WanServerUrl) ? WanMultiplayer.DefaultServerUrl : _settings.WanServerUrl.Trim();
        if (wanUdpOverride)
        {
            _settings.WanUdpPort = s_wanUdpPort;
        }

        _settings.WanUdpPort = Math.Clamp(_settings.WanUdpPort, 1, 65535);
        s_wanUdpPort = (ushort)_settings.WanUdpPort;
        // 画质 / 性能设置以环境变量默认值的形式注入:必须早于任何读取环境变量的初始化
        // （BattleBackdropPack.Init / FrameRenderer 创建 / NTRModern 静态初始化）。
        // 仅当外部未显式设置对应变量时才注入,从而保留 .bat 里环境变量的覆盖能力。
        InjectSettingsEnvDefaults();
        // A2:高清启用且存在大世界清单时,渲染器初始化即按一张 2048² 贴图的稳态容量(26 MiB)预建
        // HD 贴图表,避免首次进入场景绑定时在运行中 DeviceWaitIdle + 销毁重建 buffer(约 10ms 卡顿)。
        FrameRenderer.InitialHdTextureBytes =
            ReadEnvFlag("MM3_HD_BATTLE_BG") && FieldBackdropPack.HasHashManifest ? 26 * 1024 * 1024 : 64 * 1024;
        if (uint.TryParse(Environment.GetEnvironmentVariable("MM3_MEMWATCH"),
                System.Globalization.NumberStyles.HexNumber, null, out uint watchAddress))
        {
            NTRModern.ARM7.Memory.WatchAddress = watchAddress;
            NTRModern.ARM7.Memory.WatchPcProvider = () => LibRecomp.ARM7.Recomp.LastPC;
            Console.Error.WriteLine($"[MEMWATCH] watching ARM7 0x{watchAddress:X8}");
        }
        if (!string.IsNullOrWhiteSpace(romOverride))
        {
            _settings.CustomRomPath = Path.GetFullPath(romOverride);
        }

        Game.RegisterConfigPath(_dataFolder);
        Game.RegisterUserPath(_userFolder);
        Game.Register(new GameEntry(GameId, "METALMAX3", RomVersions.ChineseMerged, SaveType.EEPROM64K, RomVersions.ChineseBase));

        LibRecomp.ARM9.Recomp.RegisterSections(
            RecompiledFuncs.ARM9.Funcs.Sections, RecompiledFuncs.ARM9.Funcs.OverlaySections);
        LibRecomp.ARM7.Recomp.RegisterSections(
            RecompiledFuncs.ARM7.Funcs.Sections, RecompiledFuncs.ARM7.Funcs.OverlaySections);

        // 即时存档的基础:登记「函数中间可恢复点」。恢复 guest 线程时,保存的是线程当前 PC
        // (通常在函数中间),运行时要能把它精确映射回所属函数并 goto 到对应基本块。
        LibRecomp.ARM9.Recomp.RegisterResumeTargets(RecompiledFuncs.ARM9.Funcs.ResumeTargets);
        LibRecomp.ARM7.Recomp.RegisterResumeTargets(RecompiledFuncs.ARM7.Funcs.ResumeTargets);
        NTRModern.Video.VBlank += LibRecomp.Savestate.OnVBlank;

        InstallCleanPatches();
        var experiments = new ExperimentalFeatures(_settings);

        // 方案 A 回放校验:MM3_GX_VERIFY=1 为调试开关(默认关闭),
        // 开启后每帧把 GX 命令流重放一遍与真实几何引擎产物逐字段比对。必须在
        // FrameRenderer 创建之前生效,否则录制开关晚一帧。
        if (ReadEnvFlag("MM3_GX_VERIFY"))
        {
            FrameRenderer.GxReplayVerifyEnabled = true;
        }

        bool romReady = EnsureRomStored(romOverride);
        _romReady = romReady;
        // 配置 / ROM 状态落日志:玩家环境复现的第一手资料(先于任何可能失败的初始化)。
        GameLogger.WriteSettingsSnapshot(_settings, _settingsPath, _activeRomPath);
        if (headless && !romReady)
        {
            Console.Error.WriteLine("No .nds ROM found. Place your Metal Max 3 ROM in the 'rom' or 'data' folder, or pass --rom <path>.");
            return 1;
        }

        if (headless)
        {
            // 无人守模式:任何失败都必须静默返回非 0 退出码,不能弹模态框把自动化卡死。
            NativeDialog.IsEnabled = false;

            // 回放校验与截图都需要渲染器(无窗口模式下只跑 Render/TakeScreenshot)。
            if (!string.IsNullOrEmpty(captureDir) || FrameRenderer.GxReplayVerifyEnabled
                || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MM3_GX_PROBE"))
                || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MM3_GX_PROBE_MOTION"))
                || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MM3_CAPTURE_EVERY")))
            {
                _renderer = new FrameRenderer();
            }
        }
        else
        {
            if (GameLogger.PendingPreviousCrash is { } prevCrash)
            {
                NativeDialog.ShowPreviousCrashDialog(prevCrash);
            }

            if (!InitSdlWindow())
            {
                s_startupStage = StartupStage.Window;
                s_startupDetail = Sdl3Native.GetErrorString();
                GameLogger.Fatal("RENDER", $"SDL 窗口初始化失败: {s_startupDetail}");
                ShowFatalDialog(null);
                return 1;
            }

            try
            {
                string[] vkExts = GetSdlVulkanExtensions();
                _renderer = new FrameRenderer(vkExts, CreateVulkanSurface, new UiBridge.VulkanRenderHooks(() => _renderer));
            }
            catch (Exception ex)
            {
                // Vulkan 实例 / 物理设备 / 交换链 / 描述符池 / 管线初始化失败,几乎都是显卡驱动或
                // Vulkan 环境问题(远程桌面、虚拟机缺 Vulkan 设备,老驱动不支持所需特性等)。
                // 标记启动阶段后交给 Main 的统一错误框,给出可操作的建议而不是只写一行日志。
                s_startupStage = StartupStage.Graphics;
                GameLogger.Error("RENDER", "Vulkan 渲染器初始化失败", ex);
                throw;
            }

            BattleBackdropPack.Init(); // A2:在首帧前读取 MM3_HD_BATTLE_BG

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
                _uiReady = true;
                var synced = _settings.ToNative();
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
                s_autoSaveManager = new AutoSaveManager(
                    _userFolder,
                    _settings.AutoSaveEnabled,
                    _settings.AutoSaveIntervalMinutes,
                    WritePngRgba);
                s_lastAutoSaveTickMs = Environment.TickCount64;
                PublishSaveSlots();
                PublishAutoSaveSlots();
                SyncCustomCheatsUi(force: true);
                RoguelikeRuntime.BindUi();
            }

            _audioOut = new SdlAudioOut(Sound.SampleRate);
            Sound.SamplesReady += OnSamplesReady;
        }

        // A2:3D 内部渲染倍率必须在首帧之前定下来(设置它会重建 3D 常驻缓冲)。
        int irScale = ReadIrScale();
        _renderer?.SetScale3D(irScale);
        // 顶点屏幕坐标必须与 3D 内部缓冲同倍率,否则会双重放大或出现移动“果冻抖动”。
        GeometryDebug.RenderScale3D = _renderer?.Scale3D ?? irScale;

        // 路线 1 Phase 3:3D 帧间插值 + 实验性 120FPS 模式(默认关闭 = 100% 原版基线)。
        // 开关来源:设置界面的 video.fps_120_experimental(默认 false)或环境变量 MM3_INTERP=1。
        // 统一走 ApplyHighRefreshSettings(),保证插值开关与高刷新呈现模式永远同步。
        ApplyHighRefreshSettings();
        if (FrameRenderer.InterpolationEnabled)
        {
            Console.Error.WriteLine("[INTERP] 3D 帧间插值已开启(实验性 120FPS:插值 + 高刷呈现 + 120Hz 软限帧)");
        }

        // A2:解除几何引擎硬件周期限制(默认关闭 = 原版基线)。大世界多边形多时消除掌机慢动作。
        GeometryDebug.UnlockGeometryCycles = ReadEnvFlag("MM3_UNLOCK_GE_CYCLES");
        if (GeometryDebug.UnlockGeometryCycles)
        {
            Console.Error.WriteLine("[A2] MM3_UNLOCK_GE_CYCLES=1:几何引擎周期限制已解除");
        }

        // 零热路径开销的每帧周期预算放大(MM3_CPU_BUDGET_SCALE,默认 1.0 = 原版基线)。
        // 解析发生在 NTRModern.SystemClock 的静态初始化(进程内只读一次),这里只汇报生效值。
        ReportCpuBudgetScale();

        var margins = new FrameMargins();
        int engineBWordOffset = (VideoFrame.WordsPerLine - 4) / 2;
        uint prevDispA = uint.MaxValue, prevDispB = uint.MaxValue, prevBrightA = uint.MaxValue, prevBrightB = uint.MaxValue;
        int prevVramNz = -10000, prevPalNz = -10000;
        long prevPostDtTicks = 0;
        bool pcSampleEnabled = Environment.GetEnvironmentVariable("MM3_PC_SAMPLE") == "1";
        var loadPc9 = pcSampleEnabled ? new Dictionary<uint, int>(4096) : null;
        var loadPc7 = pcSampleEnabled ? new Dictionary<uint, int>(1024) : null;
        var worldPc9 = pcSampleEnabled ? new Dictionary<uint, int>(4096) : null;
        int loadSampleTotal = 0, worldSampleTotal = 0;
        Thread? pcSampleThread = null;
        if (pcSampleEnabled)
        {
            pcSampleThread = new Thread(() =>
            {
                while (_running)
                {
                    long f = Interlocked.Read(ref s_frames);
                    uint pc9 = LibRecomp.ARM9.Recomp.LastPC;
                    uint pc7 = LibRecomp.ARM7.Recomp.LastPC;
                    if (f >= 340 && f <= 690)
                    {
                        loadSampleTotal++;
                        loadPc9![pc9] = loadPc9.GetValueOrDefault(pc9) + 1;
                        loadPc7![pc7] = loadPc7.GetValueOrDefault(pc7) + 1;
                    }
                    else if (f > 700)
                    {
                        worldSampleTotal++;
                        worldPc9![pc9] = worldPc9.GetValueOrDefault(pc9) + 1;
                    }
                    Thread.Sleep(1);
                }
            }) { IsBackground = true, Name = "PcSampler" };
            pcSampleThread.Start();
        }
        Video.FrameFinished += frame =>
        {
            long frameEntryTs = GeometryDebug.TraceEnabled ? Stopwatch.GetTimestamp() : 0;
            // 在模拟线程 VBlank 边界驱动 WAN 联机收发与 FIFO 注入，避免从 SDL 主线程跨线程改写 Interrupts.IF / MainRam 导致竞态丢中断或卡死。
            WanMultiplayer.Poll();
            // 金手指每帧即时生效:联机激活时 IsActive=true,Cheats.ApplyFrame 内部直接 return(联机零执行)。
            Cheats.ApplyFrame((CheatFlags)(_settings.CheatFlags | s_forcedCheats), WanMultiplayer.IsActive);
            // 入场属性与结算倍率每帧同步，联机时关闭，
            // 避免两端数值不一致导致状态不同步。
            ExperimentalFeatures.ApplyLiveSettings(_settings, WanMultiplayer.IsActive);
            // 自定义金手指（文件驱动 / AR 码）同样每帧执行；内部会按半秒节流检查文件热重载，
            // 联机激活时整体跳过，不影响内置金手指的联机零执行保证。
            CustomCheats.Apply();
            ApplyDebugPokes();
            // 狗座位每帧复核：车上没人（或只剩摩托）时狗自动回到步行。
            VehicleDogSeat.Update();
            if (Experimental.SubscreenPromptDump.TryCapture(frame, engineBWordOffset, out string? dumpDir) && dumpDir is not null)
            {
                if (!headless && _sdlWindow != 0)
                    MetalMax3.Ui.GameDialogs.ShowDebugToast($"已导出下屏图块至 {dumpDir}");
            }
            Experimental.SubscreenPromptPatcher.Apply(frame, _settings);
            long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
            if (GeometryDebug.TraceEnabled)
            {
                GeometryDebug.TraceHostPreDtTicks = nowTs - frameEntryTs;
            }
            long prevTs = Interlocked.Exchange(ref s_prevFrameTs, nowTs);
            double dtMs = prevTs > 0 ? (nowTs - prevTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency : 16.67;
            double submitMs = 0.0;
            double diagFieldMs = 0.0;
            double diagApplyMs = 0.0;
            bool diagApplyResized = false;
            int diagApplyBytes = 0;
            if (_renderer is not null && !Experimental.DialogueEvents.CustomNpcRegistry.HoldRestoredFrame())
            {
                long subStart = System.Diagnostics.Stopwatch.GetTimestamp();
                margins.Clear();
                margins.Width = _settings.MarginWidth;
                if (margins.Width > 0)
                {
                    PopulateWidescreenBackgroundMargins(frame, margins);
                }
                // A2:战斗 3D 背景横向拓宽 + 外部高清 3D 贴图。开关关闭时下面几行都不改变基线行为。
                bool reloadBattle3D = BattleBackdropPack.OnFrame(IsInBattle(), margins.Width, FrameRenderer.LastFrameHasFarBackground);
                FrameRenderer.MarginBackdropEnabled = !BattleBackdropPack.Enabled;
                NTRModern.GeometryDebug.HideFarBackground = false;
                bool inBattleNow = IsInBattle();
                // A2-FIELD:战斗/大世界共用开关 MM3_HD_BATTLE_BG,任一哈希清单存在就走"按内容哈希绑定"路径。
                bool hashHdAvailable = BattleBackdropPack.Enabled
                    && (BattleBackdropPack.HasHashManifest || FieldBackdropPack.HasHashManifest);
                if (inBattleNow != s_hashHdBattleActive)
                {
                    s_hashHdBattleActive = inBattleNow;
                    s_hashHdDone = false;
                    ResetFieldHdState();
                    if (!inBattleNow)
                    {
                        HdStatusOverlay.Clear();
                    }
                    if (hashHdAvailable)
                    {
                        // 进出战斗时清掉上一场绑定，避免新战斗/新地图前几帧误用旧场景高清图。
                        InvalidateHdLoads();
                        _renderer.SetHdTextures(Array.Empty<FrameRenderer.HdTexture>());
                    }
                }
                if (reloadBattle3D)
                {
                    s_hashHdDone = false;
                    if (BattleBackdropPack.Enabled && BattleBackdropPack.HasHashManifest)
                    {
                        // 哈希模式：先清掉上一场残留，等当前场景的远景贴图出现后按内容匹配。
                        InvalidateHdLoads();
                        _renderer.SetHdTextures(Array.Empty<FrameRenderer.HdTexture>());
                    }
                    else
                    {
                        ApplyBattle3DTextures();
                    }
                }

                // 后台解码+打包已完成的高清贴图只在帧线程上绑定;words 已在后台线程打包,
                // 帧线程只做一次 GPU 上传拷贝,不再逐像素转换(消除进战斗卡顿)。
                var pendingHdWords = Interlocked.Exchange(ref s_pendingHdWords, null);
                if (pendingHdWords is not null && _renderer is not null)
                {
                    _renderer.SetHdWords(pendingHdWords);
                }
                var pendingHdTextures = Interlocked.Exchange(ref s_pendingHdTextures, null);
                if (pendingHdTextures is not null && _renderer is not null)
                {
                    _renderer.SetHdTextures(pendingHdTextures);
                }
                long diagFieldT0 = s_diagOn ? Stopwatch.GetTimestamp() : 0;
                bool diagFieldCalled = false;
                if (BattleBackdropPack.Enabled && BattleBackdropPack.HasHashManifest
                    && IsInBattle() && !s_hashHdDone && FrameRenderer.LastFrameHasFarBackground)
                {
                    if (TryBeginBattleHashHdLoad(frame))
                    {
                        s_hashHdDone = true;
                    }
                }
                else if (FieldBackdropPack.Enabled && !IsInBattle() && FieldBackdropPack.HasHashManifest)
                {
                    // A2-FIELD:大世界(非战斗)按当前帧远景贴图内容匹配 world_3d 清单。
                    diagFieldCalled = true;
                    FieldHdOnFrame(frame);
                }
                if (diagFieldCalled && s_diagOn)
                {
                    diagFieldMs = (Stopwatch.GetTimestamp() - diagFieldT0) * 1000.0 / Stopwatch.Frequency;
                }
                ScreenSizing sizing = GetEffectiveSizing();
                UpdateBattleHudReveal();
                UpdateBattleTransition(frame, engineBWordOffset);
                _renderer.Submit(frame, sizing, margins, 0, null, GetViewOptions() with
                    {
                        NameTint = BattleActorHighlight.NameTint(_settings)
                    },
                    EnemyHp.TakeOverlay(IsInBattle(), _settings.EnemyHpScope, _settings.EnemyHpStyle),
                    dialog: Experimental.HdDialogText.HdText.Prepare(frame),
                    hideHunterPrompt: Experimental.DialogueEvents.CommonEvents.ReplacesPrompt,
                    battleEffect: Experimental.BattleEffects.NextFrame(IsInBattle()),
                    battleBar: BattleCommandBar.Snapshot());
                submitMs = (System.Diagnostics.Stopwatch.GetTimestamp() - subStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                diagApplyMs = FrameRenderer.LastHdApplyMs;
                diagApplyResized = FrameRenderer.LastHdApplyResized;
                diagApplyBytes = FrameRenderer.LastHdApplyBytes;
            }
            long n = Interlocked.Increment(ref s_frames);

            if (s_saveStateProbeFrame > 0 && n == s_saveStateProbeFrame)
            {
                var captureWatch = System.Diagnostics.Stopwatch.StartNew();
                byte[] snapshot = NTRModern.MachineState.Capture();
                captureWatch.Stop();
                string probeDir = Path.Combine(_userFolder, "saves");
                Directory.CreateDirectory(probeDir);
                string probePath = Path.Combine(probeDir, "probe.mm3state");
                try
                {
                    File.WriteAllBytes(probePath, snapshot);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("[SAVESTATE] write failed: " + ex.Message);
                }

                Console.Error.WriteLine(
                    $"[SAVESTATE] frame={n} bytes={snapshot.Length} captureMs={captureWatch.Elapsed.TotalMilliseconds:F1} path={probePath}");
            }

            if (n == 30 && (s_pendingSlotSave > 0 || s_pendingSlotLoad > 0))
            {
                bool isSlotSave = s_pendingSlotSave > 0;
                int slot = isSlotSave ? s_pendingSlotSave : s_pendingSlotLoad;
                s_pendingSlotSave = 0;
                s_pendingSlotLoad = 0;
                string slotMessage;
                bool ok = isSlotSave
                    ? SaveSlots.Save(_userFolder, GameId, slot, out slotMessage)
                    : SaveSlots.Load(_userFolder, GameId, slot, out slotMessage);
                if (ok && !isSlotSave)
                {
                    VehicleDogSeat.Reset();
                    VehiclePassengerCombat.ResetTransfers();
                    BattleAttackMemory.ResetBattle();
                    BattleCommandBar.Reset();
                }
                Console.Error.WriteLine($"[SLOT] {(isSlotSave ? "save" : "load")} slot={slot} ok={ok} msg={slotMessage}");
            }
            // 低频 16:9 寄存器诊断:每 300 帧(约 5 秒)只打 1 行,便于定位任何残留色差。
            if (n % 300 == 0 && _settings.MarginWidth > 0)
            {
                LogWidescreenDiag(frame);
            }
            s_lastFrameMs = dtMs;
            Volatile.Write(ref s_lastSubmitMs, submitMs);
            if (dtMs > s_maxFrameMs) s_maxFrameMs = dtMs;

            int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
            int dGc0 = gc0 - s_lastGc0, dGc1 = gc1 - s_lastGc1, dGc2 = gc2 - s_lastGc2;
            s_lastGc0 = gc0; s_lastGc1 = gc1; s_lastGc2 = gc2;
            int ovLoaded = Interlocked.Exchange(ref s_lastOvLoadInFrame, -1);
            if (s_diagOn)
            {
                DiagLine($"{n} dt={dtMs:F2} sub={submitMs:F2} fld={diagFieldMs:F2} apply={(diagApplyMs > 0.002 ? diagApplyMs.ToString("F2") : "-")} {(diagApplyResized ? "RSZ" + (diagApplyBytes / 1048576) + "MB" : "")} gc={dGc0},{dGc1},{dGc2} bound={(s_fieldHdBoundSig is { Length: > 0 } ? 1 : 0)} {s_diagPollDetail}");
                s_diagPollDetail = "";
            }

            // F9 性能录制:未录制时每帧只多一次静态 bool 读取,零分配、零磁盘 IO。
            if (PerfRecorder.IsRecording)
            {
                PerfRecorder.OnFrame(n, dtMs, submitMs, dGc0, dGc1, dGc2);
            }

            if (n > 120 && dtMs >= 40.0)
            {
                string msg = $"[{DateTime.Now:HH:mm:ss.fff}] frame={n} dt={dtMs:F1}ms submit={submitMs:F1}ms gc=({dGc0},{dGc1},{dGc2}) ov={ovLoaded} battle={(IsInBattle() ? 1 : 0)} arm9PC=0x{LibRecomp.ARM9.Recomp.LastPC:X8}";
                Console.Error.WriteLine($"[PERF_SPIKE] {msg}");
                string logLine = msg + Environment.NewLine;
                ThreadPool.UnsafeQueueUserWorkItem(static line =>
                {
                    lock (s_perfLogLock)
                    {
                        try
                        {
                            if (Path.GetDirectoryName(PerfLogPath) is string d) Directory.CreateDirectory(d);
                            File.AppendAllText(PerfLogPath, line);
                        }
                        catch { }
                    }
                }, logLine, preferLocal: false);
            }
            long postDtStart = GeometryDebug.TraceEnabled ? Stopwatch.GetTimestamp() : 0;
            if (GeometryDebug.TraceEnabled && n > 60 && dtMs >= 25.0)
            {
                double invFreqMs = 1000.0 / Stopwatch.Frequency;
                double pacerMs = GeometryDebug.LastPacerWaitMs;
                double emulMs = Math.Max(0.0, dtMs - pacerMs);
                double preMs = GeometryDebug.TraceHostPreDtTicks * invFreqMs;
                double prevPostMs = prevPostDtTicks * invFreqMs;
                double hoMs = Volatile.Read(ref GeometryDebug.TraceHandOffTicks) * invFreqMs;
                int hoCnt = Volatile.Read(ref GeometryDebug.TraceHandOffCount);
                double cuMs = Volatile.Read(ref GeometryDebug.TraceCatchUpTicks) * invFreqMs;
                int cuCnt = Volatile.Read(ref GeometryDebug.TraceCatchUpCount);
                double tcMs = Volatile.Read(ref GeometryDebug.TraceThreadCreateTicks) * invFreqMs;
                int tcCnt = Volatile.Read(ref GeometryDebug.TraceThreadCreateCount);
                double tsMs = Volatile.Read(ref GeometryDebug.TraceThreadSwitchTicks) * invFreqMs;
                int tsCnt = Volatile.Read(ref GeometryDebug.TraceThreadSwitchCount);
                double capMs = GeometryDebug.TraceCaptureMemTicks * invFreqMs;
                int cbwCnt = GeometryDebug.TraceCopyBeforeWriteCount;
                double sndMs = Volatile.Read(ref GeometryDebug.TraceSoundUpdateTicks) * invFreqMs;
                int sndCb = Volatile.Read(ref GeometryDebug.TraceSoundSamplesReadyCount);
                int audMinQ = Volatile.Read(ref GeometryDebug.TraceAudioMinQueuedBytes);
                int audUnd = Volatile.Read(ref GeometryDebug.TraceAudioUnderrunCount);
                int dmaCnt = Volatile.Read(ref GeometryDebug.TraceDmaCount);
                double dmaMs = Volatile.Read(ref GeometryDebug.TraceDmaTicks) * invFreqMs;
                int cardCnt = Volatile.Read(ref GeometryDebug.TraceCardWordCount);
                int biosCnt = Volatile.Read(ref GeometryDebug.TraceBiosDecompCount);
                double biosMs = Volatile.Read(ref GeometryDebug.TraceBiosDecompTicks) * invFreqMs;
                double a9Ms = Volatile.Read(ref GeometryDebug.TraceArm9ActiveTicks) * invFreqMs;
                double a7Ms = Volatile.Read(ref GeometryDebug.TraceArm7ActiveTicks) * invFreqMs;
                double wakeMs = Volatile.Read(ref GeometryDebug.TraceBatonWakeTicks) * invFreqMs;
                int fbCnt = Volatile.Read(ref GeometryDebug.TraceBatonFallbackCount);
                long dA9 = NTRModern.ARM9.Scheduler.Cycles - GeometryDebug.TracePrevArm9Cycles;
                long dA7 = NTRModern.ARM7.Scheduler.Cycles - GeometryDebug.TracePrevArm7Cycles;
                string audStr = audMinQ == int.MaxValue ? "n/a" : audMinQ.ToString();
                Console.Error.WriteLine(
                    $"[PERF_TRACE] f={n} dt={dtMs:F1} pacer={pacerMs:F1} emul={emulMs:F1} sub={submitMs:F1} a9={a9Ms:F1} a7={a7Ms:F1} wake={wakeMs:F1} fb={fbCnt} " +
                    $"pre={preMs:F1} post={prevPostMs:F1} ho={hoCnt}/{hoMs:F1} cu={cuCnt}/{cuMs:F1} tc={tcCnt}/{tcMs:F1} ts={tsCnt}/{tsMs:F1} " +
                    $"dma={dmaCnt}/{dmaMs:F1} card={cardCnt} bios={biosCnt}/{biosMs:F1} " +
                    $"cap={capMs:F1} cbw={cbwCnt} snd={sndMs:F1}({sndCb}) audQ={audStr}/u={audUnd} " +
                    $"gc=({dGc0},{dGc1},{dGc2}) ov={ovLoaded} dA9={dA9} dA7={dA7} polys={GeometryDebug.LastPolyCount} pc=0x{LibRecomp.ARM9.Recomp.LastPC:X8}");
            }
            if (autoNewGame)
            {
                ApplyAutoPressScript(n);
            }
            s_lastDispA = frame.Lines[0];
            s_lastDispB = frame.Lines[engineBWordOffset];
            s_lastBldA = frame.Lines[20] & 0xFFFFu;
            s_lastBldB = frame.Lines[engineBWordOffset + 20] & 0xFFFFu;
            s_lastDisp3d = frame.Lines[24];
            s_lastBrightA = frame.Lines[27] & 0xFFFFu;
            s_lastBrightB = frame.Lines[engineBWordOffset + 27] & 0xFFFFu;
            bool regSignificant =
                s_lastDispA != prevDispA || s_lastDispB != prevDispB ||
                ((s_lastBrightA == 0) != (prevBrightA == 0)) ||
                ((s_lastBrightB == 0) != (prevBrightB == 0));
            if (n == 1 || (n % 30) == 0 || regSignificant)
            {
                s_lastVramNz = CountNonZero(frame.VRAM);
                s_lastPalNz = CountNonZero(frame.Palettes);
                s_lastOamNz = CountNonZero(frame.OAM);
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

            if (GeometryDebug.TraceEnabled)
            {
                prevPostDtTicks = Stopwatch.GetTimestamp() - postDtStart;
                GeometryDebug.ResetFrameTrace();
            }
            while ((_paused || (_settings.PauseUnfocused && !_windowFocused && !WanMultiplayer.IsActive)) && _running)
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
            Model model = File.Exists(Path.Combine(_userFolder, "saves", $"{GameId}.ds.firmware")) ? Model.DS : Model.DSLite;
            // Start 后 ROM 缓存会被释放，启动前固定本次会话的工具开关。
            s_developerTools = DeveloperTools.Enabled && Game.GetValidatedRomHash(GameId) == RomVersions.ChineseMerged;
            if (s_developerTools) GameLogger.Info("DEV", "开发者工具已启用，快捷键见按键设置");
            experiments.Install(Game.GetValidatedRomHash(GameId), IsInBattle);
            // 战斗桥仅在肉鸽专属会话下安装，绝不干扰普通单机游戏。
            if (RoguelikeRuntime.IsDedicatedSaveSession)
                RoguelikeBattleBridge.Install();
            else
                RoguelikeBattleBridge.ResetActive();
            if (Game.GetValidatedRomHash(GameId) == RomVersions.ChineseMerged)
                NativeFieldService.Install(() => Interlocked.Read(ref s_frames), () => IsInBattle() || GameDialogs.CapturesInput);
            if (!RoguelikeRuntime.IsDedicatedSaveSession)
                WanNativeBattleDriver.SetDataFolder(_dataFolder);
            WanNativeBattleDriver.InstallHooks();
            if (hdDialog && Game.GetValidatedRomHash(GameId) == RomVersions.ChineseMerged)
            {
                Experimental.HdDialogText.DialogSkin.Install(_dataFolder, _renderer, dialogFont, dialogSize, dialogTint);
            }
#if DEBUG
            if (headless && !_settings.RmiWindowed && Game.GetValidatedRomHash(GameId) == RomVersions.ChineseMerged)
                Experimental.DialogRenderProbe.Probe.Install(() => Interlocked.Read(ref s_frames));
#endif
            BattleAttackMemory.ResetBattle();
            BattleCommandBar.Reset();
            // 只有启动器的肉鸽入口可以切换电池存档；普通入口始终使用原版 mm3.sav。
            Game.SavePathOverride = RoguelikeRuntime.DedicatedSavePathForStartup;
            byte[]? startState = s_pendingLoadState;
            SaveExtensions.Begin(Game.GetValidatedRomHash(GameId));
            RecordExtensions.Begin();
            if (Game.GetValidatedRomHash(GameId) == RomVersions.ChineseMerged)
            {
                Experimental.SoldierTrial.RegisterSaveData();
                // 修复 1.5.4 共享货架归还缺陷：
                // 1) build.ps1 在 0x02082862 换装后以 mode=1 调用 FUN_020F91C0，原函数只归还 ID 已变化的槽位，
                //    未选中的借用装备（ID 仍等于 origId）会被遗忘在当前战车货舱里并从原车消失。
                // 2) 部分退出路径（如按 B 逐级退出）不经过 FUN_020F91C0，也会把借用装备留在当前战车货舱。
                // 这里统一归还所有非空借用槽，并在离开借用视图时自动兜底归还。
                s_shelfInstalled = true;
                var origShelfOpen = RecompiledFuncs.ARM9.Funcs.Original.static_0_020E2250;
                RecompiledFuncs.ARM9.Funcs.Patches.static_0_020E2250 = ctx =>
                {
                    origShelfOpen(ctx);
                    uint view = NTRModern.ARM9.Memory.Peek<uint>(0x021A47F0u + 0x48u);
                    uint screen = NTRModern.ARM9.Memory.Peek<uint>(0x021A47F0u + 0x50u);
                    s_shelfActiveView = view;
                    s_shelfActiveScreen = screen;
                    s_shelfFrame = s_frames;
                };
                RecompiledFuncs.ARM9.Funcs.Patches.FUN_020F91C0 = _ => ReturnSharedShelfItems();
            }
            NgDifficulty.RegisterSaveData();
            if(s_developerTools)
            {
                DeveloperTools.RegisterSaveData();
                Experimental.DialogueEvents.CustomNpcRegistry.RegisterSaveData();
            }
            SaveExtensions.Restore(s_pendingStatePath,startState);
            if(SaveExtensions.Warning is string warning && !headless && _sdlWindow!=0)
                UiBridge.mm3_ui_show_toast("warning","扩展存档",warning,6500);
            Experimental.DialogueEvents.CustomNpcRegistry.BeginRestore(startState!=null);
            if (Game.GetValidatedRomHash(GameId) == RomVersions.ChineseMerged) SoldierTrial.PreparePackage();
            FrameRenderer.Characters = null;
            string? validatedRomHash = Game.GetValidatedRomHash(GameId);
            bool ok = Game.Start(GameId, model, userSettings, msg =>
            {
                Console.Error.WriteLine("GAME ERROR: " + msg);
                errorSignal.Set();
            }, startState, rom => BattleArt.Prepare(validatedRomHash == RomVersions.ChineseMerged
                ? Experimental.SubmenuZhPackPatcher.Apply(Experimental.CharacterPacks.Appearance.Apply(rom, _dataFolder), _dataFolder)
                : rom));
            GameLogger.Info("EMU", $"StartEmulation: result={(ok ? "ok" : "failed")} model={model} " +
                                   $"rom={_activeRomPath ?? "(stored)"} headless={(headless ? 1 : 0)} args-driven");
            if (ok)
            {
                s_pendingLoadState = null;
                _emulationStarted = true;
                if (!s_wanStartAttempted && (wanHostRequested || wanJoinCode is not null))
                {
                    s_wanStartAttempted = true;
                    TryStartWan(wanHostRequested, wanJoinCode);
                }
            }
            return ok;
        }

        if (headless || hasSeconds || autoNewGame || autoStart || loadState is not null || (_settings.SkipLauncher && romReady))
        {
            string? wanDirectTest = Environment.GetEnvironmentVariable("MM3_WAN_DIRECT_TEST");
            if (!string.IsNullOrWhiteSpace(wanDirectTest))
            {
                string[] parts = wanDirectTest.Trim().Split(':', 3);
                string role = parts[0].ToLowerInvariant();
                int slot = parts.Length >= 2 && int.TryParse(parts[1], out int parsedSlot) ? Math.Clamp(parsedSlot, 0, 2) : 0;
                WanNativeBattleDriver.SetDataFolder(_dataFolder);
                if (role == "host")
                {
                    WanBattleRules rules = parts.Length >= 3 ? WanBattleRules.Parse(parts[2]) : WanBattleRules.Default;
                    WanNativeBattleDriver.ArmDirectHost(slot, rules);
                }
                else if (role == "guest")
                {
                    WanNativeBattleDriver.ArmDirectGuest(slot);
                }
            }
            if (!StartEmulation())
            {
                Console.Error.WriteLine("CLEAN HOST: Game.Start returned false");
                CleanupAll();
                return 1;
            }
            if (autoStart && !headless)
            {
                UiBridge.mm3_ui_show_toast("info", Tr("存档", "存檔", "Save", "セーブ"),
                    Tr("已加载所选 .sav 存档并启动游戏。", "已載入所選 .sav 存檔並啟動遊戲。",
                       "Loaded the selected .sav save and started the game.",
                        "選択した .sav を読み込み、ゲームを起動しました。"), 2500);
            }
            // --auto-newgame / --autostart 绕过原生启动器按钮直接启动；若仍留着启动器，
            // 其不透明覆盖层会遮住真实模拟画面，也会截走窗口定向输入。
            if ((autoNewGame || autoStart) && !headless)
            {
                UiBridge.mm3_ui_hide_prelaunch();
            }
        }

        int nextMilestoneIdx = 0;
        var sw = Stopwatch.StartNew();
        long nextTickMs = 2000;

        if (headless)
        {
            InitDebugCapture(captureDir);
            long targetMs = seconds * 1000L;
            while (sw.ElapsedMilliseconds < targetMs && !errorSignal.IsSet)
            {
                // 无头模式也由宿主状态机驱动自动进图与原生菜单脉冲；此处每次循环视为一个输入帧。
                Keypad.Pressed = RoguelikeRuntime.GetSyntheticButtons();
                RoguelikeRuntime.Tick(IsInBattle(), _emulationStarted);
                MaybeCaptureSavestate();
                CheckHangWatchdog();
                errorSignal.Wait(40);
                // 无窗口模式下也要消费双端断开事件:房主离开时仍要自动 Shutdown,只是不弹 Toast。
                DrainWanEvents();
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

                // 调试:每 N 帧连续截图 / 指定帧插值探针(仅环境变量驱动,默认关闭)。
                if (s_captureEvery > 0 && curFrame >= s_nextCaptureEveryFrame && s_captureEveryDir is not null)
                {
                    CaptureAndSaveFrame(s_captureEveryDir, curFrame);
                    while (curFrame >= s_nextCaptureEveryFrame)
                    {
                        s_nextCaptureEveryFrame += s_captureEvery;
                    }
                }

                if (!s_gxProbeDone && s_gxProbeDir is not null && curFrame >= s_gxProbeFrame)
                {
                    RunGxProbe(curFrame);
                }

                if (!s_gxMotionProbeDone && s_gxMotionProbeDir is not null && curFrame >= s_gxMotionProbeStart)
                {
                    RunGxMotionProbe(curFrame);
                }

                if (sw.ElapsedMilliseconds >= nextTickMs)
                {
                    Console.Error.WriteLine(
                        $"TICK t={sw.ElapsedMilliseconds / 1000}s frames={curFrame} " +
                        $"arm9PC=0x{LibRecomp.ARM9.Recomp.LastPC:X8} arm7PC=0x{LibRecomp.ARM7.Recomp.LastPC:X8} " +
                        $"audioSamples={Interlocked.Read(ref s_audioSamples)} audioEnergy={Interlocked.Read(ref s_audioEnergy)}");
                    if (FrameRenderer.GxReplayVerifyEnabled)
                    {
                        Console.Error.WriteLine("[GXVERIFY] " + FrameRenderer.GxDiagnosticsReport());
                    }
                    if (dumpNativeLive)
                    {
                        NativeGameDebug.TryLogLiveRam();
                    }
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
            InitPresentDump();
            s_gxStatsEnabled = ReadEnvFlag("MM3_GX_STATS");
            long targetMs = hasSeconds ? seconds * 1000L : long.MaxValue;
            long lastFpsTimeMs = sw.ElapsedMilliseconds;
            long lastFpsFrames = 0;
            float measuredFps = 0.0f;
            long nextNativeDumpMs = 2000;
            long nextNameDumpMs = 2000;

            // 实验性 120FPS:120Hz 软限帧节拍。presentFrames 统计真实提交给交换链的帧数,
            // 叠加层用它的 500ms 窗口均值报告玩家真正看到的帧率(插值模式下 60 -> 120)。
            long nextPresentDeadline = Stopwatch.GetTimestamp();
            long presentFrames = 0;
            long lastPresentFrames = 0;
            float measuredPresentFps = 0.0f;
            // 目标呈现频率:显示器 < 120Hz 时取显示器刷新率(避免 60Hz 屏上以 120Hz 推送导致抽帧)、否则 120Hz。
            int targetPresentHz = ResolveTargetPresentHz();
            long frameTicks = (long)(Stopwatch.Frequency / targetPresentHz);
            if (FrameRenderer.InterpolationEnabled)
            {
                Console.Error.WriteLine($"[INTERP] 目标呈现 {targetPresentHz}Hz (vsync锁定={(_renderer?.PresentIsVsyncLocked ?? true)})");
            }

            while (_running && !errorSignal.IsSet && sw.ElapsedMilliseconds < targetMs)
            {
                MaybeCaptureSavestate();
                CheckHangWatchdog();
                PumpSdlEvents();
                ProcessActionQueue(StartEmulation);
                // 聊天消息只能由 UI 线程派发到 RmlUi:dswan 回调线程只入队,这里每帧安全取出。
                DrainWanChat();
                DrainWanLobbyRooms();
                // 联机期间后台每 1.2s 拉取一次房间信令事件（即使大厅窗口关闭，也能收到 READY/DS_OPEN）。
                if (WanMultiplayer.IsActive)
                {
                    WanMultiplayer.FetchLobbyRooms(s_wanServerUrl, force: false);
                }
                // 双端断开事件同样只在这里(UI 线程)消费:房主离开 -> 自动断线 + Toast,客机离开/加入 -> Toast。
                DrainWanEvents();
                DrainWanControlMessages(StartEmulation);
                SyncWanActiveRoomStateFromServer(StartEmulation);
                WanNativeBattleDriver.DrainNotices();
                PublishWanMatchLoadingIfChanged();
                WanNativeBattleDriver.DrainEvents(out _, out bool hostChallengeOpened);
                if (hostChallengeOpened && WanMultiplayer.IsActive && WanMultiplayer.IsHost)
                {
                    string myNick = string.IsNullOrWhiteSpace(_settings.WanNickname) ? WanMultiplayer.DefaultNickname : _settings.WanNickname.Trim();
                    WanMultiplayer.SendControl(myNick, $"DS_OPEN|{s_wanRules.Encode()}|{s_wanRandomMapIndex}");
                    WanMultiplayer.PostRoomSignalAsync(s_wanServerUrl, WanMultiplayer.RoomCode, "host_ds_state", myNick, "ds_open", s_wanRules.Encode(), s_wanRules.Describe());
                    UiBridge.mm3_ui_show_toast("wan_sys", "系统", "DS 房间已开启，已通知客机进入「接受挑战」！", 5000);
                }
                int curBgState = WanNativeBattleDriver.DriverStateCode;
                if (s_wanRoomStateDirty || curBgState != s_wanLastPushedBgState)
                {
                    s_wanRoomStateDirty = false;
                    s_wanLastPushedBgState = curBgState;
                    PublishWanRoomState();
                }
                PollSdlInputs();
                // 模拟器运行期间由模拟线程(Video.FrameFinished)单线程驱动 Poll；仅在未启动或暂停时由 UI 线程维持大厅心跳与打洞。
                if (!_emulationStarted || _paused)
                {
                    WanMultiplayer.Poll();
                }

                long nowMs = sw.ElapsedMilliseconds;
                if (dumpNativeLive && _emulationStarted && nowMs >= nextNativeDumpMs)
                {
                    NativeGameDebug.TryLogLiveRam();
                    nextNativeDumpMs = nowMs + 5000;
                }
                if (dumpNamesLive && _emulationStarted && nowMs >= nextNameDumpMs)
                {
                    try { GameLogger.Info("NativeGame", "\n" + NativeGameDebug.DumpNameCache()); }
                    catch (Exception ex) { GameLogger.Warn("NativeGame", "名字缓存读取失败: " + ex.Message); }
                    nextNameDumpMs = nowMs + 2000;
                }
                if (nowMs - lastFpsTimeMs >= 500)
                {
                    long windowMs = nowMs - lastFpsTimeMs;
                    long cur = Interlocked.Read(ref s_frames);
                    measuredFps = (float)((cur - lastFpsFrames) * 1000.0 / windowMs);
                    // 真实呈现帧率 = 同一统计窗口内 Present 的调用次数(插值模式下应稳定在 ~120)。
                    measuredPresentFps = windowMs > 0
                        ? (float)((presentFrames - lastPresentFrames) * 1000.0 / windowMs)
                        : 0.0f;
                    lastFpsFrames = cur;
                    lastPresentFrames = presentFrames;
                    lastFpsTimeMs = nowMs;
                    if (s_gxStatsEnabled || FrameRenderer.InterpolationEnabled)
                    {
                        Console.Error.WriteLine($"[GXSTATS] simFps={measuredFps:F1} presentFps={measuredPresentFps:F1} " +
                                                $"alpha={(_renderer?.LastInterpolatedAlpha ?? -1f):F2} " +
                                                $"changedParams={_renderer?.GxDebugChangedMatrixParams ?? -1} " +
                                                $"gc={GC.CollectionCount(0)} {FrameRenderer.GxPerfReport()}");
                    }

                    if (FrameRenderer.GxReplayVerifyEnabled && nowMs % 5000 < 600)
                    {
                        Console.Error.WriteLine("[GXVERIFY] " + FrameRenderer.GxDiagnosticsReport());
                    }
                }

                var telemetry = BuildTelemetry(measuredFps, measuredPresentFps);
                SyncCustomCheatsUi(force: false);

                if (s_autoSaveManager is not null)
                {
                    long autoNowMs = Environment.TickCount64;
                    double autoDeltaSec = s_lastAutoSaveTickMs > 0 ? (autoNowMs - s_lastAutoSaveTickMs) / 1000.0 : 0.0;
                    s_lastAutoSaveTickMs = autoNowMs;
                    bool canAdvanceAuto = _emulationStarted && !_paused && !WanMultiplayer.IsActive && !UiBridge.mm3_ui_is_menu_open();
                    bool canCaptureAuto = canAdvanceAuto && NativeFieldService.CanSave;
                    s_autoSaveManager.Tick(autoDeltaSec, canAdvanceAuto, canCaptureAuto, CaptureAutoSavePayload);
                    if (s_autoSaveManager.ConsumeDirty())
                    {
                        PublishAutoSaveSlots();
                    }
                }

                NativeGameUiData.Update(_emulationStarted);
                FlushSharedShelfIfLeftMenu();
                GameDialogs.UpdateUi(_renderer?.MainScreenBounds ?? default, _renderer?.SubScreenBounds ?? default);
                MetalMax3.Experimental.SoldierTrial.PresentNotice();
                MetalMax3.Experimental.ScrapTransfer.Draw();
                if (CustomScreenLayoutEditor.IsActive)
                {
                    CustomScreenLayoutEditor.RenderOverlay(_width, _height);
                }
                BitmapOverlay.Flush();
                // 先消费本帧 UI 命令与肉鸽状态机（出击/结算/自动重开），再刷新 RmlUi 画面。
                RoguelikeRuntime.Tick(IsInBattle(), _emulationStarted);
                if (RoguelikeRuntime.ConsumeDefeatReloadRequest() && RoguelikeRuntime.HasPreBattleSave)
                {
                    try
                    {
                        byte[] candidate = File.ReadAllBytes(RoguelikeRuntime.PreBattleSavePath);
                        _paused = false;
                        if (!_emulationStarted || Game.StopForReload())
                        {
                            _emulationStarted = false;
                            ResetRecompiledFunctionTables();
                            MetalMax3.NativeGame.NativeEncounterLauncher.Reset();
                            s_pendingLoadState = candidate;
                            bool ok = StartEmulation();
                            if (ok) RoguelikeRuntime.OnDefeatAutoReloaded();
                            else s_pendingLoadState = null;
                        }
                    }
                    catch (Exception ex)
                    {
                        GameLogger.Error("ROGUELIKE", "战败自动读回整备存档失败：" + ex.Message, ex);
                    }
                }
                if (RoguelikeRuntime.ConsumeAutoSaveRequest() && _emulationStarted && !IsInBattle())
                {
                    if (SaveSlots.SaveStateToPath(RoguelikeRuntime.RunResumeStatePath, out _))
                    {
                        RoguelikeRuntime.WriteRunResumeJson();
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(RoguelikeRuntime.PreBattleSavePath))
                                File.Copy(RoguelikeRuntime.RunResumeStatePath, RoguelikeRuntime.PreBattleSavePath, overwrite: true);
                        }
                        catch { }
                    }
                }
                if (s_developerTools && _emulationStarted)
                    DeveloperTools.Pump(!_paused);
                UiBridge.mm3_ui_update(&telemetry);
                // 菜单栏可直接创建/关闭肉鸽覆盖层而不发 MM3_ACT_ROGUELIKE，这里轮询可见性同步宿主状态。
                if (RoguelikeRuntime.IsInitialized)
                {
                    bool roguelikeOpen = UiBridge.mm3_ui_is_roguelike_open();
                    if (roguelikeOpen) RoguelikeRuntime.NotifyOverlayOpenedExternally();
                    else RoguelikeRuntime.NotifyOverlayClosedExternally();
                }
                Sdl3Native.SDL_GetWindowSizeInPixels(_sdlWindow, out _width, out _height);
                _renderer?.Present(_width, _height);
                presentFrames++;
                DumpPresentedFrame(presentFrames);
                UpdateOverlayLayoutDetection();

                // 120Hz 精准软限帧:仅在插值(120FPS)模式生效;无限制快进只放开模拟速度,
                // 不能同时放开呈现速度——Mailbox/Immediate 下 Present 会无上限连发,4x/HD 插值
                // 曾把呈现推到每秒近两千次并触发 vkQueueSubmit ErrorDeviceLost。
                // 关闭软限帧时把节拍对齐到当前时刻,走原版 Fifo VSync、零额外等待。
                // 仅在“插值模式 + 非 vsync 锁定呈现模式”时才自己馝高刷新节拍;
                // Fifo(vsync)时由 vsync 控速,再加软限帧会变成两重等待、直接掉帧。
                bool softPace = FrameRenderer.InterpolationEnabled
                                && _renderer is { PresentIsVsyncLocked: false };
                if (softPace)
                {
                    nextPresentDeadline += frameTicks;
                    long nowTs = Stopwatch.GetTimestamp();
                    if (nowTs > nextPresentDeadline + frameTicks * 2)
                    {
                        // 拖拽窗口 / 暂停恢复后已经落后太多:直接对齐当前时刻,不追帧,避免瞬间背靠背连发。
                        nextPresentDeadline = nowTs;
                    }
                    else
                    {
                        while (true)
                        {
                            long remainTicks = nextPresentDeadline - Stopwatch.GetTimestamp();
                            if (remainTicks <= 0)
                            {
                                break;
                            }

                            // 剩余 > 1.5ms 时让出 CPU(Thread.Sleep(1)),最后阶段用自旋保证节拍精度。
                            if (remainTicks * 1000.0 / Stopwatch.Frequency > 1.5)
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
                    nextPresentDeadline = Stopwatch.GetTimestamp();
                }
            }
        }

        Console.Error.WriteLine(
            $"FINAL frames={Interlocked.Read(ref s_frames)} dispA=0x{s_lastDispA:X8} dispB=0x{s_lastDispB:X8} " +
            $"brightA=0x{s_lastBrightA & 0xFFFF:X4} brightB=0x{s_lastBrightB & 0xFFFF:X4} " +
            $"vramNZ={s_lastVramNz} palNZ={s_lastPalNz} oamNZ={s_lastOamNz} " +
            $"audioSamples={Interlocked.Read(ref s_audioSamples)} audioEnergy={Interlocked.Read(ref s_audioEnergy)} " +
            $"arm9PC=0x{LibRecomp.ARM9.Recomp.LastPC:X8} arm7PC=0x{LibRecomp.ARM7.Recomp.LastPC:X8}");

        if (pcSampleThread is not null)
        {
            _running = false;
            pcSampleThread.Join(500);
            static void DumpTop(string label, Dictionary<uint, int> map, int total, int count)
            {
                if (total <= 0) { Console.Error.WriteLine($"[PC_SAMPLE] {label} total=0"); return; }
                var top = map.OrderByDescending(static kv => kv.Value).Take(count).ToList();
                var parts = top.Select(kv => $"0x{kv.Key:X8}={kv.Value}({kv.Value * 100.0 / total:F1}%)");
                Console.Error.WriteLine($"[PC_SAMPLE] {label} total={total} unique={map.Count}: {string.Join(" ", parts)}");
            }
            DumpTop("LOAD(f=340..690) ARM9", loadPc9!, loadSampleTotal, 20);
            DumpTop("LOAD(f=340..690) ARM7", loadPc7!, loadSampleTotal, 10);
            DumpTop("WORLD(f>700) ARM9", worldPc9!, worldSampleTotal, 15);
        }

        if (FrameRenderer.GxReplayVerifyEnabled)
        {
            Console.Error.WriteLine("[GXVERIFY] " + FrameRenderer.GxDiagnosticsReport());
        }

        if (!errorSignal.IsSet && _emulationStarted)
        {
            _paused = false;
            Game.Quit();
        }
        CleanupAll();
        return errorSignal.IsSet ? 1 : 0;
    }

    /// <summary>把 UTF-8 文本写入定长 <c>fixed byte[]</c> 缓冲,并保证末尾有 <c>\0</c>。</summary>
    /// <summary>宿主提示文案随 UI 语言设置切换。</summary>
    private static string Tr(string zhCn, string zhTw, string en, string ja) => _settings.Language switch
    {
        AppLanguage.ZhTw => zhTw,
        AppLanguage.En => en,
        AppLanguage.Ja => ja,
        _ => zhCn,
    };

    private static void WriteFixedUtf8(byte* dest, int capacity, string? value)
    {
        if (dest is null || capacity <= 0)
        {
            return;
        }

        int written = 0;
        if (!string.IsNullOrEmpty(value))
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            written = Math.Min(utf8.Length, capacity - 1);
            for (int i = 0; i < written; i++)
            {
                dest[i] = utf8[i];
            }
        }

        dest[written] = 0;
    }

    /// <summary>从 UI 传入的字符串里提取 6 位房间码(忽略空格/分隔符,统一大写)。</summary>
    private static string ExtractRoomCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        var sb = new StringBuilder(8);
        foreach (char c in raw.Trim())
        {
            if (sb.Length == 6)
            {
                break;
            }

            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToUpperInvariant(c));
            }
        }

        return sb.Length == 6 ? sb.ToString() : "";
    }

    /// <summary>复制文本到系统剪贴板(失败只记日志,不影响联机状态)。</summary>
    private static void CopyToClipboard(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            Sdl3Native.SDL_SetClipboardText(text);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[WAN] 复制房间码失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 按 CLI 参数启动广域网联机(dswan)。失败只打日志 + 弹 warning Toast,不影响本地单机运行。
    /// </summary>
    private static void TryStartWan(bool isHost, string? joinCode)
    {
        bool ok = WanMultiplayer.Start(
            string.IsNullOrWhiteSpace(_settings.WanServerUrl) ? WanMultiplayer.DefaultServerUrl : _settings.WanServerUrl.Trim(),
            (ushort)Math.Clamp(_settings.WanUdpPort, 1, 65535),
            isHost,
            joinCode,
            s_wanForceRelay,
            out string? roomCode,
            out string? error);

        if (!ok)
        {
            string message = string.IsNullOrWhiteSpace(error) ? "WAN 联机启动失败。" : error!;
            Console.Error.WriteLine($"[WAN] 启动失败: {message}");
            if (_sdlWindow != 0)
            {
                UiBridge.mm3_ui_show_toast("warning", "WAN 联机", message, 5000);
            }
            return;
        }

        string detail = isHost
            ? $"房间已开启,房间码: {roomCode}"
            : $"已加入房间: {(string.IsNullOrWhiteSpace(joinCode) ? WanMultiplayer.RoomCode : joinCode)}";
        Console.Error.WriteLine(
            $"[WAN] {detail} (server={s_wanServerUrl}, udp={s_wanUdpPort}, relay={(s_wanForceRelay ? 1 : 0)}) " +
            WanMultiplayer.GetStatusSummary());
        if (_sdlWindow != 0)
        {
            UiBridge.mm3_ui_show_toast("info", "WAN 联机", detail, 5000);
        }

        NotifyWanCheatAutoDisabled();
    }

    /// <summary>
    /// 联机成功后提示金手指已被强制停用:Cheats.ApplyFrame 每帧收到 <c>WanMultiplayer.IsActive=true</c>
    /// 会直接 return,因此这里只做一次可见提示(用户位掩码本身不清空,断开联机后自动恢复)。
    /// </summary>
    private static void NotifyWanCheatAutoDisabled()
    {
        if (_settings.CheatFlags == 0)
        {
            return;
        }

        if (_sdlWindow != 0)
        {
            UiBridge.mm3_ui_show_toast("warning", "金手指", "联机模式下金手指已自动停用", 5500);
        }
    }

    private static bool EnsureRomStored(string? romOverride)
    {
        if (Game.IsROMValid(GameId))
        {
            _activeRomPath ??= FindRomPath(romOverride, _dataFolder);
            _romReady = true;
            return true;
        }
        string? romPath = FindRomPath(romOverride, _dataFolder);
        if (romPath is null) { _romReady = false; return false; }
        if (Game.SelectROM(romPath, GameId) == ROMValidationError.Good)
        {
            _activeRomPath = romPath;
            _romReady = true;
            return true;
        }
        _romReady = false;
        return false;
    }

    private static void CleanupAll()
    {
        GameLogger.Info("HOST", $"CleanupAll: frames={Interlocked.Read(ref s_frames)}, emuStarted={_emulationStarted}, wanActive={WanMultiplayer.IsActive}");
        if (RoguelikeRuntime.IsDedicatedSaveSession && _emulationStarted && !IsInBattle())
        {
            try
            {
                if (SaveSlots.SaveStateToPath(RoguelikeRuntime.RunResumeStatePath, out _))
                    RoguelikeRuntime.WriteRunResumeJson();
            }
            catch { }
        }
        WanMultiplayer.Shutdown();
        Sound.SamplesReady -= OnSamplesReady;
        _audioOut?.Dispose();
        _renderer?.Dispose();
        if (_sdlWindow != 0)
        {
            GameDialogs.Shutdown();
            UiBridge.mm3_ui_shutdown();
            Sdl3Native.SDL_DestroyWindow(_sdlWindow);
            Sdl3Native.SDL_Quit();
            _sdlWindow = 0;
        }
    }

    /// <summary>
    /// 功能3:遇敌率优化(低遇敌)开关的宿主侧挂载点。
    /// <para>
    /// 仓库检索结论:当前<b>没有</b>宿主侧的遇敌率 patch 代码。已知的低遇敌曲线只存在于
    /// 离线 ROM 补丁链里(<c>tools/MergeRom/merge_rom.py</c> 的 <c>EXT_FUN_01F20400</c>,
    /// 对应原始 ARM9 <c>0x0200AFE0</c> 处注入的 32 字节低遇敌例程;曲线为
    /// <c>r &lt;= 4</c> 不变、<c>r &gt; 4</c> 时收敛到 <c>4 + (r - 4) / 8</c>)。
    /// </para>
    /// <para>
    /// 因此这里先完整打通 UI 开关 → settings.ini → 宿主设置 → 本挂载点。
    /// 后续把 <c>Settings.EncounterRateOpt</c> 接到对应的 ARM9 遇敌判定函数
    /// (候选:重编译侧 <c>FUN_0200AFD8</c> 附近的 <c>0x0200AFE0</c> 段)时,只需在此处
    /// 安装/卸载 patch,无需再改 UI 与持久化层。
    /// </para>
    /// </summary>
    private static void ApplyEncounterRateOpt(bool enabled)
    {
        s_encounterRateOpt = enabled;
        Console.Error.WriteLine($"[ENCOUNTER] EncounterRateOpt={(s_encounterRateOpt ? 1 : 0)} (ARM9 curve patch not wired yet)");
    }

    private static void InstallPatches()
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
            if (NTRModern.ARM9.Memory.TryFastFillMainRam(dst, val, len))
            {
                ctx.R0 = end;
                ctx.R2 = 0;
                return;
            }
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
            if (NTRModern.ARM9.Memory.TryFastCopyMainRam(src, dst, len))
            {
                ctx.R0 = srcEnd;
                ctx.R1 = dstEnd;
                ctx.R2 = 0;
                return;
            }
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
                else if (ovId == 2)
                {
                    // OV2 以下 9 个地址实测均为 2 字节空桩 70 47（bx lr），被 xmap 并入相邻函数末尾导致虚表调用崩溃。
                    foreach (uint addr in (uint[])[
                        0x02283498u, 0x0228349Cu, 0x022834C8u, 0x022834CCu,
                        0x022834F8u, 0x02283564u, 0x02283590u, 0x022835BCu, 0x022836F8u])
                    {
                        LibRecomp.ARM9.Recomp.RegisterOverlayFunc(addr, static _ => { });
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

        // ★ 已删除 FUN_020272A4(大世界/城镇相机透视)上的"清位"hook:
        // 战斗背景的相机在战斗中也会走这条路径,同样会在战斗期间把战斗标记清掉。

        // Camera perspective setup (FUN_02027280): battle detection + optional 16:9 battle zoom
        var origCameraPersp = RecompiledFuncs.ARM9.Funcs.Original.FUN_02027280;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02027280 = ctx =>
        {
            if (!LibRecomp.ARM9.Recomp.IsUnwinding)
            {
                // ★ 战斗镜头置位:战斗场景主函数 FUN_02095720 内部会调用本相机透视函数
                // (已知的战斗镜头调用点返回地址 0x020958C1,位于 FUN_02095720 体内)。
                // 这里同时保留"返回地址落在战斗场景函数区间内"的判定,覆盖换镜头/切目标/演出等其它调用点。
                uint caller = ctx.R14 & ~1u;
                bool fromBattleScene = ctx.R14 == 0x020958C1u ||
                                       (caller >= BattleSceneStart && caller < BattleSceneEnd);
                if (fromBattleScene)
                {
                    if (!Volatile.Read(ref s_inBattle))
                        Volatile.Write(ref s_suppressBattleHudSplit, false);
                    Volatile.Write(ref s_inBattle, true);
                }
                // ★ 大世界相机重新接管 = 战斗结束:只认这几个精确返回地址(战斗背景不会走它们)。
                // 仅在真正发生 true -> false 时打一行日志,避免每帧刷屏。
                else if (ctx.R14 is 0x02039E43u or 0x02039F0Bu or 0x020455B9u)
                {
                    if (Volatile.Read(ref s_inBattle))
                    {
                        NTRModern.ARM9.EnemyHealth.Clear();
                        Volatile.Write(ref s_inBattle, false);
                        Volatile.Write(ref s_suppressBattleHudSplit, false);
                        Console.Error.WriteLine($"[BATTLE] exit via FUN_02027280 R14=0x{ctx.R14:X8}");
                    }
                }

                // 16:9 战斗镜头缩放:仍然只作用于已知的战斗镜头调用点,避免影响其它透视计算。
                if (ctx.R14 == 0x020958C1u && _settings.MarginWidth > 0 && _settings.BattleCameraZoom > 0)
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
            origCameraPersp(ctx);
        };

        // 战斗状态机调度器 (FUN_02092A80): 进入战斗时置位锁存(无超时)。
        var origBattleMachine = RecompiledFuncs.ARM9.Funcs.Original.FUN_02092A80;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02092A80 = ctx =>
        {
            if (!LibRecomp.ARM9.Recomp.IsUnwinding && !Volatile.Read(ref s_inBattle))
            {
                Volatile.Write(ref s_suppressBattleHudSplit, false);
                Volatile.Write(ref s_inBattle, true);
                Console.Error.WriteLine("[BATTLE] enter via FUN_02092A80");
            }
            // 战斗调试诊断:定期转储战斗对象表,核对槽位布局与敌人 HP。
            BattleDebugOptions.TickBattleDump();
            origBattleMachine(ctx);
        };

        // 真正的遇敌转场入口：此处进入时同帧就会启动遇敌音效，而标题/厂商界面的普通淡变不会经过这里。
        // 只投递请求，不直接在 ARM 回调里操作渲染器；进度由帧循环在全屏提交前推进。
        var origEncounterTransition = RecompiledFuncs.ARM9.Funcs.Patches.FUN_02062678;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02062678 = ctx =>
        {
            if (!LibRecomp.ARM9.Recomp.IsUnwinding)
            {
                RequestBattleTransition();
            }
            origEncounterTransition(ctx);
        };

        // 战斗开场/场景建立 (FUN_02095720): 仅在入口置位,绝不在返回时清位。
        var origBattleScene = RecompiledFuncs.ARM9.Funcs.Original.FUN_02095720;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02095720 = ctx =>
        {
            if (!LibRecomp.ARM9.Recomp.IsUnwinding && !Volatile.Read(ref s_inBattle))
            {
                Volatile.Write(ref s_suppressBattleHudSplit, false);
                Volatile.Write(ref s_inBattle, true);
                Console.Error.WriteLine("[BATTLE] enter via FUN_02095720");
            }
            origBattleScene(ctx);
        };

        // 战斗退场清理 (FUN_020955B4, 由 FUN_02092A80 退场态调用): 战斗彻底结束时立刻清位,无需推摇杆。
        var origBattleCleanup = RecompiledFuncs.ARM9.Funcs.Original.FUN_020955B4;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_020955B4 = ctx =>
        {
            origBattleCleanup(ctx);
            if (!LibRecomp.ARM9.Recomp.IsUnwinding && Volatile.Read(ref s_inBattle))
            {
                NTRModern.ARM9.EnemyHealth.Clear();
                Volatile.Write(ref s_inBattle, false);
                Volatile.Write(ref s_suppressBattleHudSplit, false);
                VehiclePassengerCombat.ResetTransfers();
                BattleAttackMemory.ResetBattle();
                BattleCommandBar.Reset();
                Console.Error.WriteLine("[BATTLE] exit via FUN_020955B4");
            }
        };

        // ★ 已删除 FUN_02039C94 / FUN_02039E74 的"大世界地图绘制即清位"hook:
        // 这两个函数不只是大世界在用 —— 战斗背景/战斗地面在战斗期间同样会走到这条绘制路径,
        // 在 FUN_02095720 内部调用它们时会把刚置位的战斗标记立刻清掉,导致战斗中 IsInBattle() 恒为 false
        // (表现就是:下屏拆分消失、战斗高清素材不替换)。战斗结束改由上面的精准信号判定。


        var origDropShelfUi = RecompiledFuncs.ARM9.Funcs.Original.FUN_020856F8;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_020856F8 = ctx =>
        {
            // FUN_020856F8 是战斗结算物品入包、战车装备装载等界面共用的物品 UI 入口。
            // 不能只匹配普通物品的 0x02091EDF 返回地址，否则战车装备装载会漏掉，
            // 优化布局仍把下屏拆成四块，装载界面就会变得零碎。
            // 战斗中一进入物品界面就恢复原版下屏；保持到真正退场或下一场开始才复位，
            // 切忌在本次函数返回时立刻恢复，否则掉落物逐件/等待确认期间会反复横跳。
            if (Volatile.Read(ref s_inBattle))
            {
                if (!Volatile.Read(ref s_suppressBattleHudSplit))
                {
                    Console.Error.WriteLine($"[BATTLE] item UI R14=0x{ctx.R14:X8}: switch bottom screen to original layout");
                }
                Volatile.Write(ref s_suppressBattleHudSplit, true);
            }
            origDropShelfUi(ctx);
        };

        // 大世界 ARM9 热路径原生化(纯性能补丁,语义等价)。默认开启;
        // MM3_DISABLE_FAST_PATCHES=1 可整体回退到原版重编译函数做 A/B 对比。
        NativeFastPatches.Install();
    }

    /// <summary>
    /// 低频 16:9 诊断(每 300 帧 1 行):打印 Engine A 第 96 行的 DISPCNT / BLDCNT / BLDALPHA / BLDY /
    /// WIN0H / WIN1H / WININ / WINOUT。两侧残留色差时可直接看窗口与混色寄存器的实际取值。
    /// </summary>
    private static void LogWidescreenDiag(VideoFrame frame)
    {
        int engineWords = (VideoFrame.WordsPerLine - 4) / 2;
        var words = frame.Lines.AsSpan(96 * VideoFrame.WordsPerLine, engineWords);
        static ushort Reg(ReadOnlySpan<uint> w, int offset) => (ushort)((w[offset >> 2] >> ((offset & 2) * 8)) & 0xFFFFu);
        Console.Error.WriteLine(
            $"[WIDESCREEN_DIAG] inBattle={(IsInBattle() ? 1 : 0)} dispcnt=0x{words[0]:X8} " +
            $"bldcnt=0x{Reg(words, 0x50):X4} bldalpha=0x{Reg(words, 0x52):X4} bldy=0x{Reg(words, 0x54):X4} " +
            $"win0h=0x{Reg(words, 0x40):X4} win1h=0x{Reg(words, 0x42):X4} winin=0x{Reg(words, 0x48):X4} winout=0x{Reg(words, 0x4A):X4}");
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

            // Bug 2 残留根因(其三):以前这里对左右两侧都用同一个图块列(leftTx / rightTx 与 c 无关),
            // 等于把"屏幕最左/最右那一列图块"横向复制满整个边距 —— 两侧显示的根本不是中心内容的横向延续,
            // 而是一条重复错位的条纹,看起来就是"两侧和中心有色差"。右侧还多偏了一列(+31 应为 +32)。
            // Supply(0,bg,-c) 的约定是:0 = 屏幕最左列所在图块列,-c = 它左边第 c 列;右侧 32+c 同理。
            // 现在按列真实取图块,边距因此成为中心 BG 的严格横向延续(超出地图宽度时按图块地图回绕)。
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

    // ---------------------------------------------------------------- Headless Capture
    /// <summary>
    /// 计算高刷新模式的目标呈现频率:优先读当前显示器的刷新率,
    /// ≥ 120Hz 时取 120(120 FPS 模式),低于 120Hz 时用它本身(避免抽帧),读不到时回退 60。
    /// </summary>
    private static int ResolveTargetPresentHz()
    {
        float hz = 0.0f;
        if (_sdlWindow != 0)
        {
            try
            {
                uint display = Sdl3Native.SDL_GetDisplayForWindow(_sdlWindow);
                nint modePtr = Sdl3Native.SDL_GetCurrentDisplayMode(display);
                if (modePtr != 0)
                {
                    var mode = Marshal.PtrToStructure<Sdl3Native.SDL_DisplayMode>(modePtr);
                    hz = mode.RefreshRate;
                    if (hz <= 0.0f && mode.RefreshRateDenominator > 0)
                    {
                        hz = (float)mode.RefreshRateNumerator / mode.RefreshRateDenominator;
                    }
                }
            }
            catch (Exception)
            {
                hz = 0.0f;
            }
        }

        if (hz <= 0.0f)
        {
            hz = 60.0f;
        }

        if (hz >= 120.0f)
        {
            return 120;
        }

        return hz >= 50.0f ? (int)MathF.Round(hz) : 60;
    }

    /// <summary>
    /// 无人守测试用的按键序列引擎。未设置 <c>MM3_AUTOPRESS</c> 时回退到原来的
    /// <c>--auto-newgame</c> 固定序列(A/Start 交替),保证旧测试脚本行为不变。
    /// </summary>
    /// <summary>解析 <c>MM3_GX_DUMP_PRESENTS</c>:<c>目录,起始呈现帧序号,帧数</c>。</summary>
    private static void InitPresentDump()
    {
        if (s_presentDumpLoaded)
        {
            return;
        }

        s_presentDumpLoaded = true;
        string? spec = Environment.GetEnvironmentVariable("MM3_GX_DUMP_PRESENTS");
        if (string.IsNullOrWhiteSpace(spec))
        {
            return;
        }

        string[] pieces = spec.Split(',');
        if (pieces.Length >= 3 && int.TryParse(pieces[2], out int count))
        {
            s_presentDumpDir = pieces[0];
            s_presentDumpCount = Math.Clamp(count, 1, 4000);
            // 第二个参数:"f<frame>" 表示按模拟帧号触发(推荐,与渲染快慢无关),否则按呈现帧序号。
            if (pieces[1].StartsWith('m'))
            {
                // "m": 等待真正有运动的场景(矩阵参数变化 ≥ 阈值)再开始连续截图。
                s_presentDumpMotionTrigger = true;
            }
            else if (pieces[1].StartsWith('f') && long.TryParse(pieces[1][1..], out long startFrame))
            {
                s_presentDumpStartFrame = startFrame;
            }
            else if (long.TryParse(pieces[1], out long start))
            {
                s_presentDumpStart = start;
            }

            Directory.CreateDirectory(s_presentDumpDir);
            if (_renderer is not null)
            {
                _renderer.CaptureFinalFrame = true;
            }
            Console.Error.WriteLine($"[PRESENTDUMP] dir={s_presentDumpDir} startPresent={s_presentDumpStart} startFrame={s_presentDumpStartFrame} count={s_presentDumpCount}");
        }
    }

    /// <summary>把当前已呈现帧保存成 PNG(调试用:引入额外 GPU 同步,仅测试脚本使用)。</summary>
    private static void DumpPresentedFrame(long presentIndex)
    {
        if (s_presentDumpDir is null || s_presentDumpSaved >= s_presentDumpCount || _renderer is null)
        {
            return;
        }

        // 调试热键(F9):按需把当前已呈现帧(含 RmlUi 叠加层)保存为 PNG,便于交互测试。
        if (s_presentDumpHotkeyRequested)
        {
            s_presentDumpHotkeyRequested = false;
            var hotShot = _renderer.TakeFinalScreenshot();
            if (hotShot is not null)
            {
                string hotPath = Path.Combine(s_presentDumpDir, $"hot_{DateTime.Now:HHmmss_fff}.png");
                WritePngRgba(hotPath, hotShot.Width, hotShot.Height, hotShot.Pixels);
                Console.Error.WriteLine($"[PRESENTDUMP] hotkey saved {hotPath} frame={Interlocked.Read(ref s_frames)}");
            }
            return;
        }

        if (s_presentDumpMotionTrigger && !s_presentDumpStarted)
        {
            if (_renderer.GxDebugChangedMatrixParams < s_gxMotionMinParams)
            {
                return;
            }

            s_presentDumpStarted = true;
            Console.Error.WriteLine($"[PRESENTDUMP] motion trigger at frame={Interlocked.Read(ref s_frames)} changedParams={_renderer.GxDebugChangedMatrixParams}");
        }

        // 触发条件:按模拟帧号(f前缀)或按呈现帧序号。
        if (s_presentDumpStartFrame >= 0)
        {
            if (Interlocked.Read(ref s_frames) < s_presentDumpStartFrame)
            {
                return;
            }
        }
        else if (presentIndex < s_presentDumpStart)
        {
            return;
        }

        Console.Error.WriteLine($"[PRESENT] idx={s_presentDumpSaved} frame={Interlocked.Read(ref s_frames)} " +
                                $"blended={FrameRenderer.GxDebugLastBlended} alpha={FrameRenderer.GxDebugLastAlpha:0.00} " +
                                $"replayPolys={FrameRenderer.GxDebugLastPolygonCount} " + _renderer.DescribeGxState());
        var shot = _renderer.TakeFinalScreenshot();
        if (shot is null)
        {
            return;
        }

        string path = Path.Combine(s_presentDumpDir, $"present_{s_presentDumpSaved:D4}.png");
        WritePngRgba(path, shot.Width, shot.Height, shot.Pixels);
        s_presentDumpSaved++;
        if (s_presentDumpSaved >= s_presentDumpCount)
        {
            Console.Error.WriteLine($"[PRESENTDUMP] done {s_presentDumpSaved} frames");
        }
    }

    private static void ApplyAutoPressScript(long frame)
    {
        if (!s_autopressScriptLoaded)
        {
            s_autopressScriptLoaded = true;
            ParseAutoPressScript(Environment.GetEnvironmentVariable("MM3_AUTOPRESS"));
        }

        if (s_autopressSequence is null)
        {
            // 兼容旧行为:1060 帧后每 40 帧按一次 A,1480 帧前每 4 步插一次 Start。
            if (frame >= 1060)
            {
                long phase = (frame - 1060) % 40;
                if (phase == 0)
                {
                    long step = (frame - 1060) / 40;
                    Buttons btn = (frame < 1480 && step % 4 == 2) ? Buttons.Start : Buttons.A;
                    SetAutoPressed(btn);
                    Console.Error.WriteLine($"AUTOPRESS frame={frame} down={btn}");
                }
                else if (phase == 5)
                {
                    SetAutoPressed(Buttons.None);
                }
            }

            return;
        }

        if (frame < s_autopressStartFrame)
        {
            return;
        }

        int slot = (int)(((frame - s_autopressStartFrame) / s_autopressPeriodFrames) % s_autopressSequence.Length);
        Buttons token = s_autopressSequence[slot];
        bool hold = s_autopressHolds?[slot] ?? false;
        long phaseInToken = (frame - s_autopressStartFrame) % s_autopressPeriodFrames;
        // 普通 token:前 6 帧按下(模拟真实按键事件),之后抬起;
        // <c>+</c> 前缀的长按 token:整个周期保持按下(用来走路 / 转向)。
        SetAutoPressed(hold || phaseInToken < 6 ? token : Buttons.None);
        if (phaseInToken == 0)
        {
            Console.Error.WriteLine($"AUTOPRESS frame={frame} token={token}{(hold ? "(hold)" : "")}");
        }
    }

    /// <summary>解析 <c>MM3_AUTOPRESS</c> 脚本;格式不合法时安静地回退到兼容序列。</summary>
    private static void ParseAutoPressScript(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return;
        }

        try
        {
            string[] sections = spec.Split(':');
            int tokenStart = 0;
            if (sections.Length >= 3)
            {
                if (long.TryParse(sections[0], out long startFrame) && startFrame >= 0)
                {
                    s_autopressStartFrame = startFrame;
                }

                if (int.TryParse(sections[1], out int period) && period > 0)
                {
                    s_autopressPeriodFrames = period;
                }

                tokenStart = 2;
            }

            var tokens = new List<Buttons>();
            var holds = new List<bool>();
            for (int i = tokenStart; i < sections.Length; i++)
            {
                string[] pieces = sections[i].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string rawPiece in pieces)
                {
                    string piece = rawPiece.Trim();
                    bool hold = piece.StartsWith('+');
                    if (hold)
                    {
                        piece = piece[1..];
                    }

                    int repeat = 1;
                    int star = piece.IndexOf('*');
                    if (star > 0 && int.TryParse(piece[(star + 1)..], out int count) && count > 0)
                    {
                        repeat = Math.Min(count, 600);
                        piece = piece[..star];
                    }

                    Buttons button = Buttons.None;
                    bool badToken = false;
                    foreach (string part in piece.Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        Buttons single = part.Trim().ToLowerInvariant() switch
                        {
                            "a" => Buttons.A,
                            "b" => Buttons.B,
                            "start" => Buttons.Start,
                            "select" => Buttons.Select,
                            "up" => Buttons.Up,
                            "down" => Buttons.Down,
                            "left" => Buttons.Left,
                            "right" => Buttons.Right,
                            "l" => Buttons.L,
                            "r" => Buttons.R,
                            "x" => Buttons.X,
                            "y" => Buttons.Y,
                            "wait" or "none" or "" => Buttons.None,
                            _ => (Buttons)ushort.MaxValue,
                        };
                        if ((ushort)single == ushort.MaxValue)
                        {
                            badToken = true;
                            break;
                        }

                        button |= single;
                    }

                    if (badToken || piece.Length == 0)
                    {
                        Console.Error.WriteLine($"[AUTOPRESS] 未知按键 token '{piece}',已忽略脚本。");
                        return;
                    }

                    for (int r = 0; r < repeat; r++)
                    {
                        tokens.Add(button);
                        holds.Add(hold);
                    }
                }
            }

            if (tokens.Count == 0)
            {
                return;
            }

            s_autopressSequence = tokens.ToArray();
            s_autopressHolds = holds.ToArray();
            Console.Error.WriteLine($"[AUTOPRESS] script start={s_autopressStartFrame} period={s_autopressPeriodFrames} tokens={s_autopressSequence.Length}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[AUTOPRESS] 脚本解析失败:{ex.Message}");
        }
    }

    /// <summary>读取无人守调试相关环境变量(建议只在测试脚本里使用)。</summary>
    private static long s_watchdogFrames = -1;
    private static long s_watchdogAt;
    private static bool s_hangLogged;

    /// <summary>5 秒没有新帧就打印一次卡死现场:两个 CPU 的最后 PC、NextEvent、音频计数。</summary>
    private static void CheckHangWatchdog()
    {
        long frames = Interlocked.Read(ref s_frames);
        if (frames != s_watchdogFrames)
        {
            s_watchdogFrames = frames;
            s_watchdogAt = System.Diagnostics.Stopwatch.GetTimestamp();
            s_hangLogged = false;
            return;
        }

        if (s_hangLogged || frames == 0)
        {
            return;
        }

        if (System.Diagnostics.Stopwatch.GetElapsedTime(s_watchdogAt).TotalSeconds < 5)
        {
            return;
        }

        s_hangLogged = true;
        long next9 = NTRModern.MachineState.NextEventOf(NTRModern.Processor.ARM9);
        long next7 = NTRModern.MachineState.NextEventOf(NTRModern.Processor.ARM7);
        Console.Error.WriteLine(
            $"[HANG] no frame for >=5s: frames={frames} " +
            $"arm9PC=0x{LibRecomp.ARM9.Recomp.LastPC:X8} arm7PC=0x{LibRecomp.ARM7.Recomp.LastPC:X8} " +
            $"next9={next9} next7={next7} audioSamples={Interlocked.Read(ref s_audioSamples)} " +
            $"audioEnergy={Interlocked.Read(ref s_audioEnergy)}");
    }

    private static void MaybeCaptureSavestate()
    {
        MaybeDumpMemory();
        if (s_stateSaveSlot > 0 && !s_stateSaveDone && Interlocked.Read(ref s_frames) >= 100)
        {
            s_stateSaveDone = true;
            bool stateSaved = SaveSlots.SaveState(_userFolder, s_stateSaveSlot, out string stateMessage, _settings.AllowUnsafeSavestate);
            Console.Error.WriteLine($"[STATE] save slot {s_stateSaveSlot} ok={stateSaved} msg={stateMessage}");
            if (stateSaved)
            {
                TrySaveSlotScreenshot(s_stateSaveSlot);
                if (_sdlWindow != 0)
                {
                    PublishSaveSlots();
                }
            }
        }

        if (s_savestateCaptureFrame <= 0 || s_savestateCaptured)
        {
            return;
        }

        if (Interlocked.Read(ref s_frames) < s_savestateCaptureFrame)
        {
            return;
        }

        s_savestateCaptured = true;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        bool ok = LibRecomp.Savestate.Capture(out byte[] snapshot, out string message);
        watch.Stop();
        string path = Path.Combine(_userFolder, "saves", "test.mm3state");
        if (ok)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, snapshot);
        }

        Console.Error.WriteLine(
            $"[SAVESTATE-CAP] frame={Interlocked.Read(ref s_frames)} ok={ok} bytes={(ok ? snapshot.Length : 0)} " +
            $"ms={watch.Elapsed.TotalMilliseconds:F1} msg={message} path={path}");
    }

    private static long[]? s_memDumpFrames;
    private static readonly bool[] s_memDumpDone = new bool[16];
    private static string? s_memDumpDir;

    /// <summary>临时诊断：MM3_MEM_DUMP_FRAMES="f1,f2" + MM3_MEM_DUMP_DIR=目录，导出 0x02000000 起 4MB 主内存。</summary>
    private static void MaybeDumpMemory()
    {
        if (s_memDumpFrames is null)
        {
            s_memDumpDir = Environment.GetEnvironmentVariable("MM3_MEM_DUMP_DIR");
            string? spec = Environment.GetEnvironmentVariable("MM3_MEM_DUMP_FRAMES");
            s_memDumpFrames = string.IsNullOrWhiteSpace(spec) || string.IsNullOrWhiteSpace(s_memDumpDir)
                ? []
                : spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(x => long.TryParse(x, out long v) ? v : -1).Where(v => v >= 0).ToArray();
            if (s_memDumpFrames.Length > 0)
                Directory.CreateDirectory(s_memDumpDir!);
        }
        if (s_memDumpFrames.Length == 0) return;
        long frame = Interlocked.Read(ref s_frames);
        for (int i = 0; i < s_memDumpFrames.Length && i < s_memDumpDone.Length; i++)
        {
            if (s_memDumpDone[i] || frame < s_memDumpFrames[i]) continue;
            s_memDumpDone[i] = true;
            byte[] ram = new byte[0x400000];
            for (uint a = 0; a < 0x400000; a++)
                ram[a] = NTRModern.ARM9.Memory.Peek<byte>(0x02000000u + a);
            string path = Path.Combine(s_memDumpDir!, $"mem_{frame}.bin");
            File.WriteAllBytes(path, ram);
            Console.Error.WriteLine($"[MEMDUMP] frame={frame} path={path}");
        }
    }

    /// <summary>
    /// 给槽位抓一张游戏画面缩略图。主线程调用；渲染器用低分辨率离屏渲染后复制，避免把窗口/UI 一起截进去。
    /// </summary>
    private static bool TrySaveSlotScreenshot(int slot)
    {
        // 新快照已写入：先清掉旧缩略图，抓图失败时宁可显示“暂无截图”，也不能显示旧画面。
        SaveSlots.DeleteScreenshots(_userFolder, slot);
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

            Directory.CreateDirectory(SaveSlots.DirectoryOf(_userFolder));
            string path = SaveSlots.ScreenshotPathOf(_userFolder, slot, DateTime.UtcNow.Ticks);
            WritePngRgba(path, shot.Width, shot.Height, shot.Pixels);
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[STATE] screenshot slot {slot} failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>把 8 个即时存档槽位的存在/时间/缩略图路径发给 UI，并递增版本号。</summary>
    private static void PublishSaveSlots()
    {
        if (_sdlWindow == 0)
        {
            return;
        }

        int count = SaveSlots.Count;
        var slots = new UiBridge.Mm3SaveSlotInfo[count];
        for (int i = 0; i < count; i++)
        {
            int slot = i + 1;
            string statePath = SaveSlots.StatePathOf(_userFolder, slot);
            if (!File.Exists(statePath))
            {
                continue;
            }

            var info = new UiBridge.Mm3SaveSlotInfo
            {
                Exists = 1,
                SaveMode = SaveSlots.ReadSaveMode(_userFolder, slot),
                SavedAtUnix = new DateTimeOffset(File.GetLastWriteTimeUtc(statePath)).ToUnixTimeSeconds(),
            };
            string? screenshot = SaveSlots.FindScreenshotPath(_userFolder, slot);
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
    }

    private static AutoSaveCapturePayload? CaptureAutoSavePayload()
    {
        bool isSafe = NativeFieldService.CanSave;
        if (!isSafe)
        {
            return null;
        }
        if (!LibRecomp.Savestate.Capture(out byte[] snapshot, out string captureMessage))
        {
            Console.Error.WriteLine($"[AUTOSAVE] capture failed: {captureMessage}");
            return null;
        }
        // 再次确认仍在安全自由行动状态，与 SaveSlots.SaveState 一致。
        if (!NativeFieldService.CanSave)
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
                Console.Error.WriteLine($"[AUTOSAVE] screenshot capture failed: {ex.Message}");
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

    /// <summary>把最多 10 个后台自动存档元数据推送给 UI（按时间由近到远）。</summary>
    private static void PublishAutoSaveSlots()
    {
        if (_sdlWindow == 0 || s_autoSaveManager is null)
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
            string? screenshot = AutoSaveManager.GetScreenshotPath(_userFolder, e);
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

    /// <summary>
    /// 把自定义金手指的正文/状态同步给原生 UI（只在版本变化或强制时拷贝，避免每帧分配）。
    /// 必须在 UI 线程调用；<see cref="CustomCheats.Version"/> 在文件热重载、保存、开关分组后自增。
    /// </summary>
    private static bool s_shelfInstalled;
    private static uint s_shelfActiveView;
    private static uint s_shelfActiveScreen;
    private static long s_shelfFrame;

    private static void ReturnSharedShelfItems()
    {
        const uint tableAddr = 0x020FA7E8u;
        const uint minVehicleAddr = 0x021A1B8Cu;
        for (uint i = 0; i < 6; i++)
        {
            uint entry = tableAddr + i * 8u;
            uint dst = NTRModern.ARM9.Memory.Read32(entry);
            if (dst == 0u) continue;
            if (dst >= minVehicleAddr)
            {
                uint src = NTRModern.ARM9.Memory.Read32(entry + 4u);
                ushort curId = NTRModern.ARM9.Memory.Read16(dst);
                if (curId != 0 && src >= minVehicleAddr)
                {
                    for (uint off = 0; off < 20u; off += 2u)
                        NTRModern.ARM9.Memory.Write16(src + off, NTRModern.ARM9.Memory.Read16(dst + off));
                    NTRModern.ARM9.Memory.Write16(dst, 0);
                }
            }
            NTRModern.ARM9.Memory.Write32(entry, 0u);
        }
    }

    private static void FlushSharedShelfIfLeftMenu()
    {
        if (!s_shelfInstalled || !_emulationStarted || s_frames <= s_shelfFrame + 2) return;
        const uint tableAddr = 0x020FA7E8u;
        bool hasAny = false;
        for (uint i = 0; i < 6; i++)
        {
            if (NTRModern.ARM9.Memory.Peek<uint>(tableAddr + i * 8u) != 0u) { hasAny = true; break; }
        }
        if (!hasAny) return;
        uint curView = NTRModern.ARM9.Memory.Peek<uint>(0x021A47F0u + 0x48u);
        uint curScreen = NTRModern.ARM9.Memory.Peek<uint>(0x021A47F0u + 0x50u);
        if (curView != s_shelfActiveView)
        {
            GameLogger.Info("SHELF", $"AUTO-RETURN view 0x{s_shelfActiveView:X}->0x{curView:X} screen 0x{s_shelfActiveScreen:X}->0x{curScreen:X}");
            ReturnSharedShelfItems();
        }
    }

    private static void SyncCustomCheatsUi(bool force)
    {
        if (!_uiReady)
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

    private static void InitDebugCapture(string? captureDir)
    {
        if (s_debugCaptureLoaded)
        {
            return;
        }

        s_debugCaptureLoaded = true;
        s_captureEveryDir = captureDir;
        string? every = Environment.GetEnvironmentVariable("MM3_CAPTURE_EVERY");
        if (int.TryParse(every, out int everyFrames) && everyFrames > 0)
        {
            s_captureEvery = everyFrames;
        }

        string? motionProbe = Environment.GetEnvironmentVariable("MM3_GX_PROBE_MOTION");
        if (!string.IsNullOrWhiteSpace(motionProbe))
        {
            string[] pieces = motionProbe.Split(',');
            if (pieces.Length >= 2 && long.TryParse(pieces[1], out long motionFrame))
            {
                s_gxMotionProbeDir = pieces[0];
                s_gxMotionProbeStart = motionFrame;
                if (int.TryParse(Environment.GetEnvironmentVariable("MM3_GX_MOTION_MIN_PARAMS"), out int minParams) && minParams > 0)
                {
                    s_gxMotionMinParams = minParams;
                }

                Console.Error.WriteLine($"[GXPROBE] motion dir={s_gxMotionProbeDir} start={s_gxMotionProbeStart} minParams={s_gxMotionMinParams}");
            }
        }

        string? probe = Environment.GetEnvironmentVariable("MM3_GX_PROBE");
        if (!string.IsNullOrWhiteSpace(probe))
        {
            string[] pieces = probe.Split(',');
            if (pieces.Length >= 2 && long.TryParse(pieces[1], out long probeFrame))
            {
                s_gxProbeDir = pieces[0];
                s_gxProbeFrame = probeFrame;
                Console.Error.WriteLine($"[GXPROBE] dir={s_gxProbeDir} frame={s_gxProbeFrame}");
            }
        }
    }

    /// <summary>
    /// 自动寻找“真正有运动”的帧:每帧暂停后分别按 α=0 / 0.5 重放,比较顶点指纹;
    /// 不同说明该帧的矩阵确实在动,这时才采集完整的 α 序列图。
    /// </summary>
    private static void RunGxMotionProbe(long frame)
    {
        if (_renderer is null || s_gxMotionProbeDir is null)
        {
            s_gxMotionProbeDone = true;
            return;
        }

        if (!FrameRenderer.InterpolationEnabled)
        {
            // 探针必须在插值模式下运行。
            s_gxMotionProbeDone = true;
            Console.Error.WriteLine("[GXPROBE] motion probe 需要 MM3_INTERP=1");
            return;
        }

        // 先用廉价的“参数变化计数”判断这对场景是否在“真正运动”;
        // 阈值默认 12(>10 说明相机 / 多个物体同时在动,而不是静止过场里一个参数在跳),可用 MM3_GX_MOTION_MIN_PARAMS 覆盖。
        // 不动就立即返回,不暂停、不渲染,不会拖慢模拟。
        if (_renderer.GxDebugChangedMatrixParams < s_gxMotionMinParams)
        {
            return;
        }

        _paused = true;
        ulong hash0;
        ulong hash5;
        try
        {
            Thread.Sleep(120);
            FrameRenderer.GxDebugForcedAlpha = 0f;
            _renderer.Render(FrameRenderer.Width, FrameRenderer.Height);
            hash0 = FrameRenderer.GxDebugLastVertexHash;
            FrameRenderer.GxDebugForcedAlpha = 0.5f;
            _renderer.Render(FrameRenderer.Width, FrameRenderer.Height);
            hash5 = FrameRenderer.GxDebugLastVertexHash;
        }
        finally
        {
            FrameRenderer.GxDebugForcedAlpha = float.NaN;
            _paused = false;
        }

        if (hash0 == hash5)
        {
            return;
        }

        s_gxMotionProbeDone = true;
        Console.Error.WriteLine($"[GXPROBE] motion found at frame={frame} h0=0x{hash0:X16} h5=0x{hash5:X16}");
        _paused = true;
        try
        {
            Directory.CreateDirectory(s_gxMotionProbeDir);
            foreach (float alpha in new[] { 0f, 0.25f, 0.5f, 0.75f, 1f })
            {
                FrameRenderer.GxDebugForcedAlpha = alpha;
                _renderer.Render(FrameRenderer.Width, FrameRenderer.Height);
                var shot = _renderer.TakeScreenshot();
                if (shot is null)
                {
                    continue;
                }

                string path = Path.Combine(s_gxMotionProbeDir, $"motion_{frame:D5}_a{alpha:0.00}.png");
                WritePngRgba(path, shot.Width, shot.Height, shot.Pixels);
                Console.Error.WriteLine($"GXPROBE {Path.GetFileName(path)} blended={FrameRenderer.GxDebugLastBlended} " +
                                        $"alpha={FrameRenderer.GxDebugLastAlpha:0.00} polys={FrameRenderer.GxDebugLastPolygonCount} " +
                                        $"vhash=0x{FrameRenderer.GxDebugLastVertexHash:X16} " + _renderer.DescribeGxState());
            }
        }
        finally
        {
            FrameRenderer.GxDebugForcedAlpha = float.NaN;
            _paused = false;
        }
    }

    /// <summary>
    /// 方案 A 插值探针:在同一时刻把同一对 prev/curr 场景分别按
    /// α = 0 / 0.25 / 0.5 / 0.75 / 1 混合重放并截图,离线用像素差异判断插值是否连续、
    /// 是否出现旧顶点插值那种残影/闪烁。
    /// </summary>
    private static void RunGxProbe(long frame)
    {
        s_gxProbeDone = true;
        if (_renderer is null || s_gxProbeDir is null)
        {
            return;
        }

        Directory.CreateDirectory(s_gxProbeDir);
        float[] alphas = [0f, 0.25f, 0.5f, 0.75f, 1f];
        _paused = true;
        try
        {
            // 等模拟线程在下一帧末尾停住,保证 5 张探针图看的是同一对 prev/curr 场景。
            Thread.Sleep(120);
            foreach (float alpha in alphas)
            {
                FrameRenderer.GxDebugForcedAlpha = alpha;
                _renderer.Render(FrameRenderer.Width, FrameRenderer.Height);
                var shot = _renderer.TakeScreenshot();
                if (shot is null)
                {
                    continue;
                }

                string path = Path.Combine(s_gxProbeDir, $"probe_{frame:D5}_a{alpha:0.00}.png");
                WritePngRgba(path, shot.Width, shot.Height, shot.Pixels);
                Console.Error.WriteLine($"GXPROBE {Path.GetFileName(path)} blended={FrameRenderer.GxDebugLastBlended} " +
                                        $"alpha={FrameRenderer.GxDebugLastAlpha:0.00} polys={FrameRenderer.GxDebugLastPolygonCount} entries={FrameRenderer.GxDebugLastEntryCount} " +
                                        $"vhash=0x{FrameRenderer.GxDebugLastVertexHash:X16} disp3d=0x{FrameRenderer.GxDebugLastDisp3dCnt:X4} " +
                                        _renderer.DescribeGxState());
            }
        }
        finally
        {
            FrameRenderer.GxDebugForcedAlpha = float.NaN;
            _paused = false;
        }
    }

    private static void CaptureAndSaveFrame(string captureDir, long frameNumber, bool isFinal = false)
    {
        if (_renderer is null) return;
        int captureScale = int.TryParse(Environment.GetEnvironmentVariable("MM3_CAPTURE_SCALE"), out int requested)
            ? Math.Clamp(requested, 1, 4) : 1;
        _renderer.Render(FrameRenderer.Width * captureScale, FrameRenderer.Height * captureScale);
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

    private static UiBridge.Mm3DebugTelemetry BuildTelemetry(float measuredFps, float measuredPresentFps = 0.0f)
    {
        int scale3D = _renderer?.Scale3D ?? 1;
        long memMb = Environment.WorkingSet / (1024L * 1024L);
        // 真实可见帧率 = min(模拟器 VBlank FPS, 实际 GPU Present FPS)，避免 GPU 卡顿时仍误报 60 FPS。
        float presentMs = FrameRenderer.LastPresentMs;
        float waitGpuMs = FrameRenderer.LastWaitGpuMs;
        // 实验性 120FPS:插值模式下 Present 次数(measuredPresentFps)才是玩家真正看到的帧率,
        // 因此叠加层显示它(≈120);CpuSpeedPct 仍按模拟 VBlank 帧率计算,保证游戏原速 100% 不被翻倍。
        float displayFps = FrameRenderer.InterpolationEnabled && measuredPresentFps > 0.5f
            ? measuredPresentFps
            : (presentMs > 1.0f ? MathF.Min(measuredFps, 1000.0f / presentMs) : measuredFps);
        float displayFrameMs = MathF.Max((float)s_lastFrameMs, presentMs);
        var telemetry = new UiBridge.Mm3DebugTelemetry
        {
            Fps = displayFps,
            CpuSpeedPct = measuredFps * (100.0f / 60.0f),
            FrameMs = displayFrameMs,
            MaxFrameMs = MathF.Max((float)s_maxFrameMs, presentMs),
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
            RomReady = _romReady ? 1 : 0,
            FastForwarding = _fastForwarding ? 1 : 0,
            WinWidth = _width,
            WinHeight = _height,
            RenderWidth3D = 256 * scale3D,
            RenderHeight3D = 192 * scale3D,
            Scale3D = scale3D,
            SubmitMs = waitGpuMs,
            MemMb = (int)memMb,
        };

        string lbl = !string.IsNullOrEmpty(_activeRomPath)
            ? Path.GetFileName(_activeRomPath)
            : (_romReady ? "mm3.nds (stored)" : "");
        byte[] utf8 = Encoding.UTF8.GetBytes(lbl);
        int copyLen = Math.Min(utf8.Length, 259);
        for (int i = 0; i < copyLen; i++) telemetry.RomLabel[i] = utf8[i];
        telemetry.RomLabel[copyLen] = 0;

        // WAN 联机状态(结构化,供 UI 的联机面板读取)。
        WanMultiplayer.GetTelemetry(out int wanActive, out int wanPeers, out int wanRttMs, out string wanCode, out string wanLink);
        telemetry.WanActive = wanActive;
        telemetry.WanForceRelay = s_wanForceRelay ? 1 : 0;
        telemetry.WanPeerCount = wanPeers;
        telemetry.WanRttMs = wanRttMs;
        WriteFixedUtf8(telemetry.WanCode, 16, wanCode);
        WriteFixedUtf8(telemetry.WanLink, 24, wanLink);
        WriteFixedUtf8(telemetry.WanServer, 128, s_wanServerUrl);
        WanMultiplayer.ProbeServerHealth(s_wanServerUrl);
        WanMultiplayer.GetServerHealth(out int srvOnline, out int srvPingMs);
        telemetry.WanServerOnline = srvOnline;
        telemetry.WanServerPingMs = srvPingMs;

        // A2:战斗高清资产加载状态 -> 原生 UI 性能叠加小窗统一显示。
        HdStatusOverlay.Snapshot(_settings.HdStatusOverlay,
                                 out int hdStatus, out int hdMatched, out int hdTotal,
                                 out int hdHits, out int hdMs, out int hdCacheMb);
        telemetry.HdStatus = hdStatus;
        telemetry.HdMatched = hdMatched;
        telemetry.HdTotal = hdTotal;
        telemetry.HdCacheHits = hdHits;
        telemetry.HdMs = hdMs;
        telemetry.HdCacheMb = hdCacheMb;

        if (_emulationStarted && _settings.EnemyStatsHud && !WanMultiplayer.IsActive && IsInBattle())
            EnemyEntryStats.ReadHud(telemetry.EnemyStats);
        return telemetry;
    }

    private static (int Width, int Height) ComputeWindowSize(float dpiScale)
    {
        int scale = Math.Clamp(_settings.Scale, 1, 6);
        int singleW = 256 + 2 * _settings.MarginWidth;
        int rawW = (_settings.Layout == ScreenLayoutMode.Horizontal ? singleW * 2 : singleW) * scale;
        int rawH = (_settings.Layout == ScreenLayoutMode.Stacked ? 384 : 192) * scale;
        if (_settings.Layout == ScreenLayoutMode.Horizontal)
        {
            // 上屏保留 16:9 扩展视野、下屏为原版 256 列;初始窗口宽高匹配新的视图比例。
            double topScale = 1.0 - Math.Clamp(_settings.HorizontalSplit, -150, 150) / 300.0;
            double bottomScale = 2.0 - topScale;
            rawW = (int)Math.Round((512 + 2.0 * _settings.MarginWidth * topScale) * scale);
            rawH = (int)Math.Round(rawH * Math.Max(topScale, bottomScale));
        }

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
                ScreenLayoutMode.Custom => ScreenSizing.CustomSwapped,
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
            ScreenLayoutMode.Custom => ScreenSizing.Custom,
            ScreenLayoutMode.TopOnly => ScreenSizing.TopOnly,
            ScreenLayoutMode.BottomOnly => ScreenSizing.BottomOnly,
            ScreenLayoutMode.Auto3D => ScreenSizing.Auto,
            _ => ScreenSizing.Even,
        };
    }

    /// <summary>
    /// 背景贴图内容哈希：alpha 类格式用 RGBA8；索引格式 2/4/8bpp 用 RGB，
    /// 因为运行时 index0 的 alpha0 取决于 TEXIMAGE_PARAM，可能为全透明或不透明。
    /// </summary>
    private static string ComputeBackgroundHash(byte[] rgba, int format)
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

    /// <summary>
    /// A2-HASH:当前场战斗的远景背景贴图按内容哈希匹配 battle_3d/manifest.json，
    /// 并把高清文件绑定到这些贴图在本场运行时的真实 (vramOfs,w,h) 上。
    /// 不依赖 VRAM 地址，因此 117 个场景可以同时共存，无需逐个进入场景 dump。
    /// </summary>
    private static bool TryBeginBattleHashHdLoad(VideoFrame frame)
    {
        if (_renderer is null)
        {
            return false;
        }

        List<VramTextureDumper.DumpedTexture> backgrounds;
        try
        {
            // 必须在帧线程读取本帧 VRAM 快照；随后只把哈希值交给后台线程。
            backgrounds = VramTextureDumper.DecodeBackgroundTextures(frame);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[A2-HASH] 读取当前背景贴图失败: {ex.Message}");
            return false;
        }

        if (backgrounds.Count == 0)
        {
            return false;
        }

        var keys = new List<(string Hash, VramTextureDumper.DumpedTexture Texture)>(backgrounds.Count);
        foreach (var bg in backgrounds)
        {
            string hash = ComputeBackgroundHash(bg.Rgba, bg.Format);
            keys.Add((hash, bg));
        }

        int epoch;
        lock (s_hdTextureLoadLock)
        {
            if (s_hdTextureLoadRunning)
            {
                return false;
            }
            s_hdTextureLoadRunning = true;
            epoch = Interlocked.Increment(ref s_hdLoadEpoch);
        }

        Task.Run(() =>
        {
            var prevPriority = Thread.CurrentThread.Priority;
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var manifest = BattleBackdropPack.LoadHashManifest();
                var textures = new List<FrameRenderer.HdTexture>();
                int cacheHits = 0;
                HdStatusOverlay.Begin(keys.Count);
                foreach (var (hash, bg) in keys)
                {
                    if (!manifest.TryGetValue(hash, out var entry))
                    {
                        continue;
                    }
                    if (!TryGetDecodedPng(entry.FullPath, out int hdW, out int hdH, out byte[] rgba, out bool hit))
                    {
                        Console.Error.WriteLine($"[A2-HASH] 跳过无法解码的 HD 文件: {entry.FullPath}");
                        continue;
                    }
                    if (hit)
                    {
                        cacheHits++;
                    }
                    // 战斗背景 HD 在着色器中仅允许远景背景多边形采样,避免敌人/前景复用同一 VRAM 地址/尺寸时串图。
                    textures.Add(new FrameRenderer.HdTexture(bg.VramOfs, bg.Width, bg.Height, hdW, hdH, rgba, (uint)bg.Format, bg.PaletteBase));
                    Console.Error.WriteLine(
                        $"[A2-HASH] 匹配 {entry.Tex}: 当前 vramOfs=0x{bg.VramOfs:X} {bg.Width}x{bg.Height} " +
                        $"<- HD {hdW}x{hdH} ({Path.GetFileName(entry.FullPath)}){(hit ? " [缓存]" : "")}");
                }
                // 后台线程完成逐像素打包,帧线程只做一次 GPU 上传;这是消除进战斗卡顿的关键。
                uint[] words = FrameRenderer.PackHdTextures(textures);
                if (!CommitPendingHdWords(epoch, words))
                {
                    Console.Error.WriteLine("[A2-HASH] 场景已切换，丢弃过期的 HD 绑定结果");
                    return;
                }
                HdStatusOverlay.Finish(textures.Count, backgrounds.Count, cacheHits, sw.ElapsedMilliseconds);
                HdStatusOverlay.SetCacheBytes(Interlocked.Read(ref s_hdDecodeCacheBytes));
                Console.Error.WriteLine(
                    $"[A2-HASH] 当前背景 {backgrounds.Count} 张，匹配到 {textures.Count} 张 HD" +
                    $"（缓存命中 {cacheHits}），后台解码+打包 {sw.ElapsedMilliseconds} ms；其余走原 VRAM");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[A2-HASH] 加载 HD 失败: {ex.Message}");
                CommitPendingHdWords(epoch, Array.Empty<uint>());
            }
            finally
            {
                Thread.CurrentThread.Priority = prevPriority;
                lock (s_hdTextureLoadLock)
                {
                    s_hdTextureLoadRunning = false;
                }
            }
        });

        return true;
    }

    // A2-FIELD:作废所有仍在后台进行的 HD 加载,并丢弃尚未被帧线程消费的结果。
    // 在进出战斗/切换场景/撤掉绑定时调用;旧任务即使随后完成,也会因 epoch 不匹配被丢弃。
    private static void InvalidateHdLoads()
    {
        Interlocked.Increment(ref s_hdLoadEpoch);
        Interlocked.Exchange(ref s_pendingHdWords, null);
    }

    // A2-FIELD:只有仍属于当前场景(epoch 未变)的后台任务才能把结果交给帧线程。
    private static bool CommitPendingHdWords(int epoch, uint[] words)
    {
        lock (s_hdTextureLoadLock)
        {
            if (Volatile.Read(ref s_hdLoadEpoch) != epoch)
            {
                return false;
            }
            s_pendingHdWords = words;
            return true;
        }
    }

    private static void ResetFieldHdState()
    {
        s_fieldHdPollCountdown = 0;
        s_fieldHdBoundSig = null;
        s_fieldHdBoundSlots.Clear();
        s_fieldHdEmptyPolls = 0;
        s_fieldDecodeCache.Clear();
    }

    private static string FormatHdSignature(StringBuilder sig, IEnumerable<(string Hash, VramTextureDumper.DumpedTexture Texture)> keys)
    {
        sig.Append('v').Append(FieldBackdropPack.ManifestVersion).Append('|');
        foreach (var (hash, bg) in keys)
        {
            sig.Append(hash, 0, 16).Append('@').Append(bg.VramOfs.ToString("X")).Append(':')
                .Append(bg.Width).Append('x').Append(bg.Height).Append('f').Append(bg.Format).Append(';');
        }
        return sig.ToString();
    }

    /// <summary>
    /// A2-FIELD:大世界(非战斗)高清远景背景的匹配与绑定。
    /// <para>
    /// 每 <see cref="FieldHdPollIntervalFrames"/> 帧(约 8.5Hz)读取当前帧所有远景背景贴图(主层+宽屏边距),
    /// 按内容哈希在 <c>world_3d/manifest.json</c> 中查表。贴图解码走 <see cref="VramTextureDumper.FieldDecodeCache"/>:
    /// VRAM 未变时直接复用已解码 RGBA8(零解码、零大数组分配),只有 VRAM 变化才按需重解。
    /// 只有匹配集合(及 manifest 版本)变化时才重新加载;集合为空立即撤掉旧绑定并回落原 VRAM。
    /// 真正解码/打包在后台线程完成,帧线程只做一次 GPU 上传。
    /// </para>
    /// </summary>
    private static void FieldHdOnFrame(VideoFrame frame)
    {
        if (_renderer is null)
        {
            return;
        }
        if (s_fieldHdPollCountdown > 0)
        {
            s_fieldHdPollCountdown--;
            return;
        }
        s_fieldHdPollCountdown = FieldHdPollIntervalFrames;

        if (s_fieldHdBoundSig is null)
        {
            s_fieldHdBoundSlots.Clear();
            s_fieldHdEmptyPolls = 0;
        }

        long diagT0 = s_diagOn ? Stopwatch.GetTimestamp() : 0;
        VramTextureDumper.FieldDecodeCache decodeCache = s_fieldDecodeCache;
        List<VramTextureDumper.DumpedTexture> fieldTextures;
        try
        {
            fieldTextures = VramTextureDumper.DecodeFieldTextures(frame, decodeCache);
        }
        catch (Exception ex)
        {
            long now = Environment.TickCount64;
            if (now - s_fieldHdLastErrorLogTs > 5000)
            {
                s_fieldHdLastErrorLogTs = now;
                Console.Error.WriteLine($"[WORLD-HASH] 读取当前远景贴图失败: {ex.Message}");
            }
            return;
        }
        long diagT1 = s_diagOn ? Stopwatch.GetTimestamp() : 0;

        var manifest = FieldBackdropPack.LoadHashManifest();
        long diagT2 = s_diagOn ? Stopwatch.GetTimestamp() : 0;
        var keys = new List<(string Hash, VramTextureDumper.DumpedTexture Texture)>();
        bool hasCollision = false;
        foreach (var bg in fieldTextures)
        {
            string hash = ComputeBackgroundHash(bg.Rgba, bg.Format);
            if (s_fieldHdBoundSlots.TryGetValue((bg.VramOfs, bg.Width, bg.Height), out var boundHash)
                && !string.Equals(boundHash, hash, StringComparison.Ordinal))
            {
                hasCollision = true;
            }
            if (manifest.ContainsKey(hash))
            {
                keys.Add((hash, bg));
            }
        }
        long diagT3 = s_diagOn ? Stopwatch.GetTimestamp() : 0;
        if (s_diagOn)
        {
            double pollMs = (diagT3 - diagT0) * 1000.0 / Stopwatch.Frequency;
            double decodeMs = (diagT1 - diagT0) * 1000.0 / Stopwatch.Frequency;
            double manifestMs = (diagT2 - diagT1) * 1000.0 / Stopwatch.Frequency;
            double hashMs = (diagT3 - diagT2) * 1000.0 / Stopwatch.Frequency;
            int texBytes = 0;
            foreach (var bg in fieldTextures) texBytes += bg.Rgba.Length;
            s_diagPollDetail = $"poll={pollMs:F2} dec={decodeMs:F2} man={manifestMs:F2} hash={hashMs:F2} tex={fieldTextures.Count} kb={texBytes / 1024} keys={keys.Count} nw={decodeCache.LastDecoded} ru={decodeCache.LastReused} ic={decodeCache.LastInvalidatedConfig} iv={decodeCache.LastInvalidatedContent} inew={decodeCache.LastNewKey} cfg={VramTextureDumper.DescribeVramConfig(frame)}";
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
        string sig = FormatHdSignature(new StringBuilder(160), keys);

        // 与当前绑定相同(匹配集合 + manifest 版本都没变):保持现有绑定,不做任何重活。
        if (!hasCollision && string.Equals(sig, s_fieldHdBoundSig, StringComparison.Ordinal))
        {
            s_fieldHdEmptyPolls = 0;
            return;
        }

        if (keys.Count == 0)
        {
            // 远景深度门槛边缘抖动时，允许短暂保留当前绑定，避免大世界移动中高清地面闪烁。
            if (s_fieldHdBoundSlots.Count > 0 && !hasCollision && ++s_fieldHdEmptyPolls < 4)
            {
                return;
            }
            s_fieldHdEmptyPolls = 0;
            s_fieldHdBoundSlots.Clear();
            // 新场景没有任何可匹配的 HD 贴图:立即撤掉上一张地图的绑定,全部回落原 VRAM。
            InvalidateHdLoads();
            if (s_fieldHdBoundSig is { Length: > 0 })
            {
                _renderer.SetHdTextures(Array.Empty<FrameRenderer.HdTexture>());
                Console.Error.WriteLine("[WORLD-HASH] 当前场景无匹配 HD，已回落原 VRAM");
            }
            s_fieldHdBoundSig = sig;
            return;
        }

        s_fieldHdEmptyPolls = 0;
        int overlapCount = 0;
        foreach (var (hash, bg) in keys)
        {
            if (s_fieldHdBoundSlots.TryGetValue((bg.VramOfs, bg.Width, bg.Height), out var boundHash)
                && string.Equals(boundHash, hash, StringComparison.Ordinal))
            {
                overlapCount++;
            }
        }
        // 所有可见 HD 贴图都已以相同哈希绑定且没有 VRAM 槽位被覆写:零闪烁、零重载。
        if (!hasCollision && overlapCount == keys.Count)
        {
            return;
        }

        // 新匹配集合与当前绑定不同:立即作废旧任务(它完成后 epoch 不匹配会被丢弃)。
        // 仅在真正切图或 VRAM 槽位被覆写(overlapCount == 0 || hasCollision)时才立即清空旧 HD 表;
        // 同一张地图内有新贴图滑入时保留现有绑定，待后台 Pack 完成后原子替换，消除移动中闪烁。
        InvalidateHdLoads();
        if (s_fieldHdBoundSig is { Length: > 0 } && (hasCollision || overlapCount == 0))
        {
            _renderer.SetHdTextures(Array.Empty<FrameRenderer.HdTexture>());
            s_fieldHdBoundSlots.Clear();
        }

        int epoch;
        lock (s_hdTextureLoadLock)
        {
            if (s_hdTextureLoadRunning)
            {
                // 上一个后台加载尚未收尾:先清掉占位,下一帧立即重试(缓存命中时加载只需约 10ms)。
                s_fieldHdBoundSig = null;
                s_fieldHdPollCountdown = 0;
                return;
            }
            s_hdTextureLoadRunning = true;
            epoch = Interlocked.Increment(ref s_hdLoadEpoch);
        }
        // 先占位:后台加载期间重复轮询不会重复发起;若加载失败会在 Task 内把绑定清空重试。
        s_fieldHdBoundSig = sig;
        s_fieldHdBoundSlots.Clear();
        foreach (var (hash, bg) in keys)
        {
            s_fieldHdBoundSlots[(bg.VramOfs, bg.Width, bg.Height)] = hash;
        }

        int totalFieldTextures = fieldTextures.Count;
        int matchCount = keys.Count;
        Task.Run(() =>
        {
            var prevPriority = Thread.CurrentThread.Priority;
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            bool ok = false;
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var manifest = FieldBackdropPack.LoadHashManifest();
                var textures = new List<FrameRenderer.HdTexture>();
                int cacheHits = 0;
                HdStatusOverlay.Begin(matchCount);
                foreach (var (hash, bg) in keys)
                {
                    if (!manifest.TryGetValue(hash, out var entry))
                    {
                        continue;
                    }
                    if (!TryGetDecodedPng(entry.FullPath, out int hdW, out int hdH, out byte[] rgba, out bool hit))
                    {
                        Console.Error.WriteLine($"[WORLD-HASH] 跳过无法解码的 HD 文件: {entry.FullPath}");
                        continue;
                    }
                    if (hit)
                    {
                        cacheHits++;
                    }
                    // 与战斗共用 HdTexture 绑定表;着色器端仍以 isFarBackground 限定,前景/敌人贴图不会命中。
                    textures.Add(new FrameRenderer.HdTexture(bg.VramOfs, bg.Width, bg.Height, hdW, hdH, rgba, (uint)bg.Format, bg.PaletteBase));
                    Console.Error.WriteLine(
                        $"[WORLD-HASH] 匹配 {entry.Tex}: 当前 vramOfs=0x{bg.VramOfs:X} {bg.Width}x{bg.Height} " +
                        $"<- HD {hdW}x{hdH} ({Path.GetFileName(entry.FullPath)}){(hit ? " [缓存]" : "")}");
                }
                // 后台线程完成逐像素打包,帧线程只做一次 GPU 上传,避免行进中换图卡顿。
                uint[] words = FrameRenderer.PackHdTextures(textures);
                if (!CommitPendingHdWords(epoch, words))
                {
                    Console.Error.WriteLine("[WORLD-HASH] 场景已切换，丢弃过期的 HD 绑定结果");
                    return;
                }
                ok = true;
                HdStatusOverlay.Finish(textures.Count, totalFieldTextures, cacheHits, sw.ElapsedMilliseconds);
                HdStatusOverlay.SetCacheBytes(Interlocked.Read(ref s_hdDecodeCacheBytes));
                Console.Error.WriteLine(
                    $"[WORLD-HASH] 当前远景贴图 {totalFieldTextures} 张，匹配到 {textures.Count} 张 HD" +
                    $"（缓存命中 {cacheHits}），后台解码+打包 {sw.ElapsedMilliseconds} ms；其余走原 VRAM");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[WORLD-HASH] 加载 HD 失败: {ex.Message}");
                CommitPendingHdWords(epoch, Array.Empty<uint>());
            }
            finally
            {
                Thread.CurrentThread.Priority = prevPriority;
                lock (s_hdTextureLoadLock)
                {
                    s_hdTextureLoadRunning = false;
                }
                if (!ok)
                {
                    // 失败/过期:清掉占位,让下一次轮询重试(或由场景切换重置)。
                    if (Volatile.Read(ref s_hdLoadEpoch) == epoch)
                    {
                        s_fieldHdBoundSig = null;
                    }
                }
            }
        });
    }

    /// <summary>
    /// A2:加载 battle_3d 外部贴图并交给渲染器。目录为空时生成一张测试网格贴图
    /// (同时尝试落盘到 battle_3d/,便于下次直接使用)。仅在进出战斗/目录变化时调用。
    /// </summary>
    private static void ApplyBattle3DTextures()
    {
        if (_renderer is null) return;
        if (!BattleBackdropPack.Enabled)
        {
            _renderer.SetHdTextures(null);
            return;
        }

        // 防重入:后台还在解码就跳过,等它完成后由帧循环取走结果。
        lock (s_hdTextureLoadLock)
        {
            if (s_hdTextureLoadRunning)
            {
                return;
            }

            s_hdTextureLoadRunning = true;
        }

        // 磁盘读取 + PNG 解码(单张 2048x2048 可达 ~200ms)全部挪到后台线程,
        // 主线程不再为进战斗停顿;绑定在下一帧由 FrameFinished 完成。
        Task.Run(() =>
        {
            try
            {
                s_pendingHdTextures = LoadBattle3DTextures();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[A2] 贴图后台加载失败: {ex.Message}");
            }
            finally
            {
                lock (s_hdTextureLoadLock)
                {
                    s_hdTextureLoadRunning = false;
                }
            }
        });
    }

    /// <summary>纯 CPU/IO 部分:扫描目录并解码全部高清贴图。可在任意线程调用。</summary>
    private static List<FrameRenderer.HdTexture> LoadBattle3DTextures()
    {
        var files = BattleBackdropPack.ScanTextureFiles();
        var textures = new List<FrameRenderer.HdTexture>(files.Count);
        foreach (var file in files)
        {
            // 文件名里的 origW x origH 是原版尺寸(匹配键);PNG 自身分辨率任意,作为 HD 尺寸。
            if (TryDecodePngRgba(file.Path, out int hdWidth, out int hdHeight, out byte[] rgba) && hdWidth > 0 && hdHeight > 0)
            {
                textures.Add(new FrameRenderer.HdTexture(file.VramOfs, file.OrigWidth, file.OrigHeight, hdWidth, hdHeight, rgba));
                Console.Error.WriteLine($"[A2] 绑定 {Path.GetFileName(file.Path)}: vramOfs=0x{file.VramOfs:X} (TEXIMAGE_PARAM 字段=0x{file.VramOfs >> 3:X}) 原版 {file.OrigWidth}x{file.OrigHeight} <- HD {hdWidth}x{hdHeight}");
            }
            else
            {
                Console.Error.WriteLine($"[A2] 跳过贴图 {Path.GetFileName(file.Path)}:PNG 解码失败");
            }
        }

        if (textures.Count == 0)
        {
            // 只装了 world_3d 大世界高清包、没有任何旧式战斗贴图时，不要把测试网格塞进战斗场景：
            // 直接返回空表，让战斗画面保持原 VRAM（与未开启 HD 时一致）。
            if (FieldBackdropPack.HasHashManifest)
            {
                Console.Error.WriteLine("[A2] 未找到旧式 tex_*.png 战斗贴图且存在 world_3d 清单：战斗保持原 VRAM（不生成测试网格）");
                return textures;
            }
            // 没有任何外部贴图:生成 0x800 / 256x256 测试网格,验证 UV 方向与 16:9 接缝。
            const int testWidth = 256;
            const int testHeight = 256;
            byte[] rgba = BattleBackdropPack.BuildTestTexture(testWidth, testHeight);
            textures.Add(new FrameRenderer.HdTexture(0x800u, testWidth, testHeight, testWidth, testHeight, rgba));
            try
            {
                Directory.CreateDirectory(BattleBackdropPack.Battle3DRoot);
                string testPath = Path.Combine(BattleBackdropPack.Battle3DRoot, "tex_800_256x256.png");
                WritePngRgba(testPath, testWidth, testHeight, rgba);
                Console.Error.WriteLine($"[A2] 已生成测试网格贴图: {testPath}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[A2] 测试贴图落盘失败(仅内存使用): {ex.Message}");
            }
        }

        Console.Error.WriteLine($"[A2] 已绑定 {textures.Count} 张外部 3D 贴图");
        return textures;
    }

    /// <summary>A2:读取布尔型环境变量,<c>1</c> 或 <c>true</c> 视为开启。</summary>
    private static bool ReadEnvFlag(string name)
    {
        string? raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        raw = raw.Trim();
        return raw == "1" || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 汇报每帧周期预算放大（<c>MM3_CPU_BUDGET_SCALE</c>）的生效值。
    /// <para>
    /// 解析只在 <c>NTRModern.SystemClock</c> 的静态初始化里做一次（进程内只读一次,任何启动顺序都无法绕过）,
    /// 这里只是把生效值打出来,方便确认三处补偿同时在线:
    /// <c>Video</c> 每行周期 ×scale、<c>FramePacer</c> 真实帧节拍按 scale 归一（真实帧率仍 59.83Hz）、
    /// <c>Sound</c>/<c>Timers</c> 采样时钟与通道 tick、硬件定时器 tick 成本 ×scale（音高与节奏原速）。
    /// 默认 <c>1.0</c> 时什么都不打印,行为与改动前逐位一致。
    /// </para>
    /// </summary>
    private static void ReportCpuBudgetScale()
    {
        double scale = Video.CpuBudgetScale;
        if (scale == 1.0)
        {
            return;
        }

        Console.Error.WriteLine(
            $"[BUDGET] MM3_CPU_BUDGET_SCALE={scale:0.####}:每帧模拟周期 {Video.FrameCycleBudget}(原版 1120380);"
            + $"真实帧率不变(pacer 已按 {scale:0.####}× 归一);"
            + $"音频 {Sound.SampleRate}Hz 原速(采样时钟/通道 tick/硬件定时器 tick 均按 {scale:0.####}× 反向补偿)");
    }

    /// <summary>
    /// A2:3D 内部渲染倍率。支持 1 / 2 / 3 / 4(旧配置里的 6×/8× 自动归一化为 4×),
    /// 非法或未设置时回落到 1(原版基线)。
    /// </summary>
    private static int ReadIrScale()
    {
        string? raw = Environment.GetEnvironmentVariable("MM3_IR_SCALE");
        if (int.TryParse(raw, out int scale))
        {
            return Math.Clamp(scale, 1, 4);
        }

        return 1;
    }

    /// <summary>
    /// 将 settings.ini 中的画质 / 性能设置作为环境变量默认值注入。
    /// 仅在对应环境变量尚未被外部显式设置时注入,因此 .bat 中的覆盖仍然优先。
    /// </summary>
    private static void InjectSettingsEnvDefaults()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MM3_IR_SCALE")))
        {
            int irScale = _settings.RenderScale3D;
            if (HostSettings.IsValidRenderScale3D(irScale))
            {
                Environment.SetEnvironmentVariable("MM3_IR_SCALE", irScale.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        // 性能联动:不再需要用户在菜单里配“60 帧性能模式”。只要外部没有显式覆盖,
        // 一律按满速 2.0x 周期预算 + 解除几何引擎周期限制注入,任何渲染分辨率都默认满速 60 帧流畅大世界。
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MM3_CPU_BUDGET_SCALE")))
        {
            Environment.SetEnvironmentVariable("MM3_CPU_BUDGET_SCALE", "2.0");
        }

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MM3_UNLOCK_GE_CYCLES")))
        {
            Environment.SetEnvironmentVariable("MM3_UNLOCK_GE_CYCLES", "1");
        }

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MM3_HD_BATTLE_BG")))
        {
            Environment.SetEnvironmentVariable("MM3_HD_BATTLE_BG", _settings.HdBattleBg ? "1" : "0");
        }
    }

    /// <summary>
    /// A2:带 LRU 缓存的 PNG 解码。反复进出同一战斗时不重复解码大图,消除"先原图后跳高清"的闪烁。
    /// hit=true 表示命中缓存(未重新解码)。
    /// </summary>
    private static bool TryGetDecodedPng(string path, out int width, out int height, out byte[] rgba, out bool hit)
    {
        width = 0;
        height = 0;
        rgba = [];
        hit = false;
        string key = path;
        long stamp;
        try
        {
            stamp = File.GetLastWriteTimeUtc(path).Ticks;
        }
        catch
        {
            stamp = 0;
        }

        lock (s_hdDecodeCacheLock)
        {
            if (s_hdDecodeCache.TryGetValue(key, out var cached) && cached.FileStamp == stamp)
            {
                width = cached.Width;
                height = cached.Height;
                rgba = cached.Rgba;
                cached.LastUsedSeq = ++s_hdDecodeCacheSeq;
                hit = true;
                return true;
            }
        }

        if (!TryDecodePngRgba(path, out width, out height, out rgba))
        {
            return false;
        }

        long bytes = (long)width * height * 4;
        // 单张超过缓存总容量的就不缓存(避免一张超大图把缓存撑爆后反复淘汰)。
        if (bytes <= HdDecodeCacheMaxBytes)
        {
            lock (s_hdDecodeCacheLock)
            {
                // 淘汰最久未用的条目直到放得下。
                while (s_hdDecodeCache.Count > 0 && s_hdDecodeCacheBytes + bytes > HdDecodeCacheMaxBytes)
                {
                    string? oldestKey = null;
                    long oldestSeq = long.MaxValue;
                    foreach (var kv in s_hdDecodeCache)
                    {
                        if (kv.Value.LastUsedSeq < oldestSeq)
                        {
                            oldestSeq = kv.Value.LastUsedSeq;
                            oldestKey = kv.Key;
                        }
                    }
                    if (oldestKey is null)
                    {
                        break;
                    }
                    var old = s_hdDecodeCache[oldestKey];
                    long evicted = (long)old.Width * old.Height * 4;
                    s_hdDecodeCacheBytes -= evicted;
                    s_hdEvictedBytes += evicted;
                    s_hdDecodeCache.Remove(oldestKey);
                }

                if (s_hdEvictedBytes >= 128L * 1024 * 1024)
                {
                    s_hdEvictedBytes = 0;
                    System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                }

                s_hdDecodeCache[key] = new HdDecodedPng
                {
                    Width = width,
                    Height = height,
                    Rgba = rgba,
                    FileStamp = stamp,
                    LastUsedSeq = ++s_hdDecodeCacheSeq,
                };
                s_hdDecodeCacheBytes += bytes;
            }
        }

        return true;
    }

    private static bool TryDecodePngRgba(string path, out int width, out int height, out byte[] rgba)
    {
        width = 0; height = 0; rgba = [];
        byte[]? rentedFile = null;
        byte[]? rentedPrev = null;
        byte[]? rentedCurr = null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 33 || fs.Length > int.MaxValue) return false;
            int fileLen = (int)fs.Length;
            rentedFile = System.Buffers.ArrayPool<byte>.Shared.Rent(fileLen);
            fs.ReadExactly(rentedFile, 0, fileLen);
            var file = rentedFile.AsSpan(0, fileLen);
            if (file[0] != 0x89 || file[1] != 0x50 || file[2] != 0x4E || file[3] != 0x47) return false;
            int pos = 8;
            byte bitDepth = 0, colorType = 0, interlace = 0;
            using var idat = new MemoryStream(fileLen);
            while (pos + 12 <= fileLen)
            {
                int len = BinaryPrimitives.ReadInt32BigEndian(file.Slice(pos, 4));
                var type = file.Slice(pos + 4, 4);
                int dataPos = pos + 8;
                if (len < 0 || dataPos + len + 4 > fileLen) break;
                if (type.SequenceEqual("IHDR"u8) && len >= 13)
                {
                    width = BinaryPrimitives.ReadInt32BigEndian(file.Slice(dataPos, 4));
                    height = BinaryPrimitives.ReadInt32BigEndian(file.Slice(dataPos + 4, 4));
                    bitDepth = file[dataPos + 8];
                    colorType = file[dataPos + 9];
                    interlace = file[dataPos + 12];
                }
                else if (type.SequenceEqual("IDAT"u8))
                {
                    idat.Write(rentedFile, dataPos, len);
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
            rentedPrev = System.Buffers.ArrayPool<byte>.Shared.Rent(stride);
            rentedCurr = System.Buffers.ArrayPool<byte>.Shared.Rent(stride);
            Array.Clear(rentedPrev, 0, stride);
            byte[] prev = rentedPrev;
            byte[] curr = rentedCurr;
            rgba = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                int filter = z.ReadByte();
                if (filter < 0) return false;
                z.ReadExactly(curr, 0, stride);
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
        finally
        {
            if (rentedCurr is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rentedCurr);
            if (rentedPrev is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rentedPrev);
            if (rentedFile is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rentedFile);
        }

        static byte Paeth(byte a, byte b, byte c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : (pb <= pc ? b : c);
        }
    }

    private static ViewOptions GetViewOptions()
    {
        // 战斗 HUD 拆分是战斗内的专用布局，优先级高于普通下屏聚焦布局；编辑时仍允许临时预览。
        bool battleHudSplit = IsBattleHudSplitActive();
        ScreenSizing sizing = GetEffectiveSizing();
        OverlayLayout? overlay = sizing is ScreenSizing.Custom or ScreenSizing.CustomSwapped
            ? (CustomScreenLayoutEditor.IsActive
                ? CustomScreenLayoutEditor.CurrentLayout
                : (string.IsNullOrWhiteSpace(_settings.CustomScreenLayout)
                    ? CustomScreenLayoutStore.MakeDefault(_width, _height, _settings.MarginWidth)
                    : CustomScreenLayoutStore.Parse(_settings.CustomScreenLayout)))
            : sizing == ScreenSizing.CornerOverlay
                && (!battleHudSplit || s_overlayEditorActive)
                ? GetActiveOverlayLayout()
                : null;
        return new(_settings.PipCorner, _settings.GetPipPercent(), _settings.Filter, _settings.PipPreferOutside,
            IsInBattle(), battleHudSplit, _settings.HorizontalSplit, _settings.HorizontalSmallPos,
            _settings.FilterStrength, _settings.BottomFilter, _settings.BottomFilterStrength,
            _settings.BattleTransitionMode, _settings.BattleTransitionStrength, overlay,
            _settings.PipBorderWidth);
    }

    private static OverlayLayout? GetActiveOverlayLayout()
    {
        return OverlayLayoutPolicy.GetActiveLayout(
            _settings.PipPreferOutside, s_overlayEditorActive, s_overlayEditorLayout,
            s_overlayActivePreset, s_overlayLayouts.Presets);
    }

    private static void ResetOverlayOptimizationState()
    {
        s_overlayActivePreset = -1;
        s_overlayPendingPreset = -1;
        s_overlayPendingCount = 0;
        s_overlayEditorActive = false;
        s_overlayEditorTopTarget = false;
        s_overlayEditorDragMode = 0;
        _renderer?.CancelOverlayScreenshot();
    }

    /// <summary>
    /// 实验性 120FPS 模式的统一落地点:把「设置开关 / <c>MM3_INTERP</c> 环境变量」同步到
    /// 3D 帧间插值与高刷新呈现模式上,并只在状态真正变化时打一行日志。
    /// <para>
    /// 启动初始化与 <see cref="ApplyWindowSettings"/> 都会调用它,因此设置界面里切换开关可以<b>即时热生效</b>
    /// (交换链重建由渲染器内部下一次呈现安全完成)。
    /// </para>
    /// </summary>
    private static void ApplyHighRefreshSettings()
    {
        bool enable120 = _settings.Fps120Experimental || ReadEnvFlag("MM3_INTERP");
        FrameRenderer.InterpolationEnabled = enable120;
        _renderer?.SetHighRefreshMode(enable120);
        if (enable120 != s_lastHighRefreshEnabled)
        {
            s_lastHighRefreshEnabled = enable120;
            GameLogger.Info("VIDEO", $"120FPS(实验性)={(enable120 ? "ON" : "OFF")} presentMode={_renderer?.ActivePresentMode ?? "-"}");
        }
    }

    private static void ApplyWindowSettings(bool forceResize = false)
    {
        // 设置界面切换「实验性 120FPS」后即时热生效:窗口设置每次重新应用时同步一次高刷状态。
        ApplyHighRefreshSettings();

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

    private static void RestartProcess(bool autoStart, string? loadStatePath = null)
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
            if (!string.IsNullOrWhiteSpace(loadStatePath))
            {
                psi.ArgumentList.Add("--load-state");
                psi.ArgumentList.Add(loadStatePath);
                if(s_developerTools) psi.ArgumentList.Add("--dev-tools");
            }

            if (autoStart) psi.ArgumentList.Add("--autostart");
            Process.Start(psi);
        }
        _running = false;
    }

    private static void SyncAndApplyDisplay(bool resizeWindow)
    {
        var native = _settings.ToNative();
        UiBridge.mm3_ui_set_settings(&native);
        _settings.Save(_settingsPath, _defaultSettings);
        ApplyWindowSettings(forceResize: resizeWindow);
        _renderer?.SetDisplayOptions(GetEffectiveSizing(), GetViewOptions());
    }

    internal static void ResetBattleVisualState()
    {
        Volatile.Write(ref s_inBattle, false);
        Volatile.Write(ref s_suppressBattleHudSplit, false);
        Interlocked.Exchange(ref s_battleHudRevealFrames, -1);
        NTRModern.ARM9.EnemyHealth.Clear();
        VehiclePassengerCombat.ResetTransfers();
        VehiclePassengerCombat.ResetPvpOpponentSeats();
        BattleAttackMemory.ResetBattle();
        BattleCommandBar.Reset();
    }

    /// <summary>
    /// 进程内重载前把重编译函数表恢复成初始状态（清掉上一局动态加载/卸载过的 overlay 函数），
    /// 再登记续点表；否则旧 session 的 overlay 映射会残留在静态 Functions 里。
    /// </summary>
    private static void ResetRecompiledFunctionTables()
    {
        ResetBattleVisualState();
        LibRecomp.ARM9.Recomp.RegisterSections(
            RecompiledFuncs.ARM9.Funcs.Sections, RecompiledFuncs.ARM9.Funcs.OverlaySections);
        LibRecomp.ARM7.Recomp.RegisterSections(
            RecompiledFuncs.ARM7.Funcs.Sections, RecompiledFuncs.ARM7.Funcs.OverlaySections);
        LibRecomp.ARM9.Recomp.RegisterResumeTargets(RecompiledFuncs.ARM9.Funcs.ResumeTargets);
        LibRecomp.ARM7.Recomp.RegisterResumeTargets(RecompiledFuncs.ARM7.Funcs.ResumeTargets);
    }

    private static void ProcessActionQueue(Func<bool> startEmulation)
    {
        while (s_actionQueue.TryDequeue(out var item))
        {
            switch (item.Action)
            {
                case Mm3Action.LaunchGame:
                {
                    if (string.Equals(item.Path, "roguelike", StringComparison.OrdinalIgnoreCase))
                    {
                        if (RoguelikeRuntime.HasRunResumeSave)
                        {
                            UiBridge.mm3_ui_hide_prelaunch();
                            RoguelikeRuntime.EnterResumePrompt();
                            break;
                        }
                        RoguelikeRuntime.PrepareDedicatedSave(resetToSeed: true);
                    }
                    bool ok = startEmulation();
                    Console.Error.WriteLine($"UI: LaunchGame -> StartEmulation={ok}");
                    if (ok && RoguelikeRuntime.IsDedicatedSaveSession)
                        RoguelikeRuntime.ShowBootCover();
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
                case Mm3Action.Roguelike:
                {
                    var outcome = RoguelikeRuntime.HandleCommand(item.Path ?? "", _emulationStarted, IsInBattle());
                    if (outcome == MetalMax3.Roguelike.RogueCommandOutcome.EngageBattle)
                    {
                        // 战前存档已在整备阶段自动保存，不在入战队列激活后重复快照（避免读回直接进战斗）。
                    }
                    else if (outcome == MetalMax3.Roguelike.RogueCommandOutcome.SaveRunProgress)
                    {
                        if (_emulationStarted && !IsInBattle() &&
                            SaveSlots.SaveStateToPath(RoguelikeRuntime.RunResumeStatePath, out string saveMsg))
                        {
                            RoguelikeRuntime.WriteRunResumeJson();
                            RoguelikeRuntime.NotifyManualSaveComplete(true, "已保存远征进度（下次进入可继续）。");
                            UiBridge.mm3_ui_show_toast("info", "肉鸽存档", "已保存当前远征进度。", 2500);
                            GameLogger.Info("ROGUELIKE", saveMsg);
                        }
                        else
                        {
                            RoguelikeRuntime.NotifyManualSaveComplete(false, "当前状态无法保存（请在大世界非战斗状态下保存）。");
                        }
                    }
                    else if (outcome == MetalMax3.Roguelike.RogueCommandOutcome.ResumeSavedRun)
                    {
                        string resumePath = RoguelikeRuntime.RunResumeStatePath;
                        if (File.Exists(resumePath))
                        {
                            try
                            {
                                byte[] candidate = File.ReadAllBytes(resumePath);
                                _paused = false;
                                if (!_emulationStarted || Game.StopForReload())
                                {
                                    _emulationStarted = false;
                                    ResetRecompiledFunctionTables();
                                    s_pendingLoadState = candidate;
                                    bool ok = startEmulation();
                                    if (ok) RoguelikeRuntime.OnRunResumed();
                                    else s_pendingLoadState = null;
                                }
                            }
                            catch (Exception ex)
                            {
                                GameLogger.Error("ROGUELIKE", "继续远征存档失败：" + ex.Message, ex);
                                RoguelikeRuntime.NotifyManualSaveComplete(false, "继续存档失败：" + ex.Message);
                            }
                        }
                    }
                    else if (outcome == MetalMax3.Roguelike.RogueCommandOutcome.StartFreshRun)
                    {
                        bool ok = startEmulation();
                        if (ok) RoguelikeRuntime.ShowBootCover();
                    }
                    else if (outcome == MetalMax3.Roguelike.RogueCommandOutcome.LoadPreBattleSave)
                    {
                        string prePath = RoguelikeRuntime.PreBattleSavePath;
                        if (File.Exists(prePath))
                        {
                            try
                            {
                                byte[] candidate = File.ReadAllBytes(prePath);
                                _paused = false;
                                if (!_emulationStarted || Game.StopForReload())
                                {
                                    _emulationStarted = false;
                                    ResetRecompiledFunctionTables();
                                    s_pendingLoadState = candidate;
                                    bool ok = startEmulation();
                                    if (ok) RoguelikeRuntime.OnPreBattleSaveRestored();
                                    else s_pendingLoadState = null;
                                }
                            }
                            catch (Exception ex)
                            {
                                GameLogger.Error("ROGUELIKE", "读取战前即时存档失败：" + ex.Message, ex);
                            }
                        }
                    }
                    break;
                }
                case Mm3Action.StepFrame:
                    _paused = true;
                    Interlocked.Increment(ref _stepRequests);
                    break;
                case Mm3Action.SaveBattery:
                {
                    if (_emulationStarted && Game.FlushSave())
                    {
                        if (RoguelikeRuntime.IsDedicatedSaveSession && !IsInBattle() &&
                            SaveSlots.SaveStateToPath(RoguelikeRuntime.RunResumeStatePath, out _))
                        {
                            RoguelikeRuntime.WriteRunResumeJson();
                        }
                        UiBridge.mm3_ui_show_toast("info", Tr("存档", "存檔", "Save", "セーブ"),
                            Tr("已将内存 EEPROM 写入 data/saves/mm3.sav（自动保留 .bak 备份）。",
                               "已將記憶體 EEPROM 寫入 data/saves/mm3.sav（自動保留 .bak 備份）。",
                               "Wrote the in-memory EEPROM to data/saves/mm3.sav (a .bak backup is kept automatically).",
                               "メモリ EEPROM を data/saves/mm3.sav に書き込みました（.bak バックアップを自動作成）。"), 2400);
                    }
                    else
                    {
                        UiBridge.mm3_ui_show_toast("warning", Tr("存档", "存檔", "Save", "セーブ"),
                            Tr("游戏未运行或当前无激活的电池存档缓冲（注意：需先在游戏内记忆中心存档，或通过调试工具导入 .sav）。",
                               "遊戲未執行或目前沒有啟用的電池存檔緩衝（注意：需先在遊戲內記憶中心存檔，或透過除錯工具匯入 .sav）。",
                               "The game is not running or has no active battery-save buffer (save in an in-game save point first, or import a .sav via the debug tools).",
                               "ゲームが実行されていないか、有効なバッテリーセーブバッファがありません（ゲーム内セーブポイントで保存するか、デバッグツールから .sav を読み込んでください）。"), 3200);
                    }
                    break;
                }
                case Mm3Action.ImportSave:
                    if (item.Arg == 1 && !string.IsNullOrWhiteSpace(item.Path))
                    {
                        if (SoldierTrial.ImportSave(item.Path, out string info))
                        {
                            if (_emulationStarted)
                            {
                                RestartProcess(autoStart: true);
                            }
                            else
                            {
                                string saveName = Path.GetFileName(item.Path);
                                UiBridge.mm3_ui_show_toast("info", Tr("导入存档", "匯入存檔", "Import Save", "セーブデータ読込"),
                                    Tr($"已导入 {saveName} -> data/saves/mm3.sav", $"已匯入 {saveName} -> data/saves/mm3.sav",
                                       $"Imported {saveName} -> data/saves/mm3.sav", $"{saveName} を data/saves/mm3.sav に読み込みました"), 2600);
                            }
                        }
                        else
                        {
                            UiBridge.mm3_ui_show_toast("warning", Tr("导入存档", "匯入存檔", "Import Save", "セーブデータ読込"),
                                Tr("导入失败: ", "匯入失敗: ", "Import failed: ", "読み込み失敗: ") + info, 3200);
                        }
                    }
                    else
                    {
                        nint ud = AllocFilter("MM3 (.mm3save, .sav)"u8, "mm3save;sav"u8, out var filter);
                        string savesDir = Path.Combine(_userFolder, "saves");
                        Directory.CreateDirectory(savesDir);
                        Sdl3Native.SDL_ShowOpenFileDialog(&OnImportSaveDialogCallback, ud, _sdlWindow, filter, 1, savesDir, false);
                    }
                    break;
                case Mm3Action.SaveSlot:
                {
                    if (WanMultiplayer.IsActive)
                    {
                        UiBridge.mm3_ui_show_toast("warning", "联机对战", "联机对战期间已禁用即时存档/读档，防止双方掉线或不同步。", 3500);
                        break;
                    }
                    int slot = item.Arg is >= 1 and <= SaveSlots.Count ? item.Arg : _saveSlot;
                    if (!_emulationStarted)
                    {
                        UiBridge.mm3_ui_show_toast("warning",
                            Tr("即时存档槽位", "即時存檔槽位", "Save State Slot", "セーブステート"),
                            Tr("游戏尚未开始，无法即时存档。", "遊戲尚未開始，無法即時存檔。",
                               "The game has not started yet; cannot save a state.",
                               "ゲームがまだ開始されていないため、ステートを保存できません。"), 3200);
                        break;
                    }

                    if (!_settings.AllowUnsafeSavestate && !NativeFieldService.CanSave)
                    {
                        UiBridge.mm3_ui_show_toast("warning", Tr("即时存档", "即時存檔", "Save State", "ステート保存"),
                            Tr("请在地图上可以自由行动时存档。", "請在地圖上可以自由行動時存檔。", "Save while moving freely on the map.", "マップ上で自由に行動できる時に保存してください。"), 3200);
                        break;
                    }
                    if (SaveSlots.SaveState(_userFolder, slot, out string slotInfo, _settings.AllowUnsafeSavestate))
                    {
                        if (RoguelikeRuntime.IsDedicatedSaveSession && !IsInBattle() &&
                            SaveSlots.SaveStateToPath(RoguelikeRuntime.RunResumeStatePath, out _))
                        {
                            RoguelikeRuntime.WriteRunResumeJson();
                        }
                        TrySaveSlotScreenshot(slot);
                        PublishSaveSlots();
                        UiBridge.mm3_ui_show_toast("info", Tr("即时存档槽位", "即時存檔槽位", "Save State Slot", "セーブステート"),
                            Tr($"已保存到槽位 {slot}。", $"已儲存至槽位 {slot}。", $"Saved to slot {slot}.", $"スロット {slot} に保存しました。"), 2600);
                    }
                    else
                    {
                        Console.Error.WriteLine($"[STATE] save slot {slot} failed: {slotInfo}");
                        UiBridge.mm3_ui_show_toast("warning", Tr("即时存档槽位", "即時存檔槽位", "Save State Slot", "セーブステート"),
                            Tr("保存即时存档失败。", "儲存即時存檔失敗。", "Failed to save the save state.", "ステートの保存に失敗しました。"), 3200);
                    }

                    break;
                }
                case Mm3Action.LoadSlot:
                {
                    if (WanMultiplayer.IsActive)
                    {
                        UiBridge.mm3_ui_show_toast("warning", "联机对战", "联机对战期间已禁用即时存档/读档，防止双方掉线或不同步。", 3500);
                        break;
                    }
                    int slot = item.Arg is >= 1 and <= SaveSlots.Count ? item.Arg : _saveSlot;
                    string statePath = SaveSlots.StatePathOf(_userFolder, slot);
                    var loadClock = Stopwatch.StartNew();
                    Console.Error.WriteLine($"[STATE] load slot {slot}: {statePath}");
                    if (!File.Exists(statePath))
                    {
                        UiBridge.mm3_ui_show_toast("warning", Tr("即时存档槽位", "即時存檔槽位", "Save State Slot", "セーブステート"),
                            Tr($"槽位 {slot} 还没有即时存档。", $"槽位 {slot} 還沒有即時存檔。",
                               $"Slot {slot} has no save state yet.", $"スロット {slot} にはまだステートがありません。"), 3000);
                        break;
                    }

                    byte[] candidate;
                    try
                    {
                        candidate = File.ReadAllBytes(statePath);
                        if (!LibRecomp.Savestate.TryValidate(candidate, out string stateError))
                        {
                            Console.Error.WriteLine($"[STATE] invalid slot {slot}: {stateError}");
                            UiBridge.mm3_ui_show_toast("warning", Tr("即时存档槽位", "即時存檔槽位", "Save State Slot", "セーブステート"),
                                Tr($"槽位 {slot} 的存档无效或版本不兼容。", $"槽位 {slot} 的存檔無效或版本不相容。",
                                   $"Slot {slot} contains an invalid or incompatible save state.",
                                   $"スロット {slot} のステートは無効か、バージョンが互換性ありません。"), 3600);
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[STATE] read slot {slot} failed: {ex.Message}");
                        UiBridge.mm3_ui_show_toast("warning", Tr("即时存档槽位", "即時存檔槽位", "Save State Slot", "セーブステート"),
                            Tr($"读取槽位 {slot} 失败。", $"讀取槽位 {slot} 失敗。", $"Failed to read slot {slot}.", $"スロット {slot} の読み込みに失敗しました。"), 3600);
                        break;
                    }

                    // 优先走进程内恢复：只停止并重建游戏线程，UI/窗口/渲染器不重启。
                    // 旧线程无法在超时内停下时才回退到原来的「重启进程 + --load-state」。
                    s_pendingStatePath = statePath;
                    double readMs = loadClock.Elapsed.TotalMilliseconds;
                    bool loadedInProcess = false;
                    if (_emulationStarted)
                    {
                        _paused = false;
                        NativeFieldService.Reset();
                        GameDialogs.CancelActive();
                        if (Game.StopForReload())
                        {
                            _emulationStarted = false;
                            double stopMs = loadClock.Elapsed.TotalMilliseconds;
                            ResetRecompiledFunctionTables();
                            double tablesMs = loadClock.Elapsed.TotalMilliseconds;
                            s_pendingLoadState = candidate;
                            loadedInProcess = startEmulation();
                            Console.Error.WriteLine($"[STATE] in-process load slot {slot}: start={loadedInProcess} readMs={readMs:F1} stopMs={stopMs-readMs:F1} tablesMs={tablesMs-stopMs:F1} startMs={loadClock.Elapsed.TotalMilliseconds-tablesMs:F1}");
                            if (!loadedInProcess)
                            {
                                s_pendingLoadState = null;
                            }
                        }
                        else
                        {
                            Console.Error.WriteLine($"[STATE] stop for reload timed out, falling back to process restart");
                        }
                    }
                    else
                    {
                        s_pendingLoadState = candidate;
                        loadedInProcess = startEmulation();
                        Console.Error.WriteLine($"[STATE] cold in-process load slot {slot}: start={loadedInProcess}");
                        if (!loadedInProcess)
                        {
                            s_pendingLoadState = null;
                        }
                    }

                    if (loadedInProcess)
                    {
                        break;
                    }

                    RestartProcess(autoStart: true, loadStatePath: statePath);
                    break;
                }
                case Mm3Action.DeleteSlot:
                {
                    int slot = item.Arg is >= 1 and <= SaveSlots.Count ? item.Arg : _saveSlot;
                    bool hadState = SaveSlots.HasState(_userFolder, slot);
                    bool deleted = SaveSlots.DeleteState(_userFolder, slot, out string deleteMessage);
                    Console.Error.WriteLine($"[STATE] delete slot {slot} ok={deleted} msg={deleteMessage}");
                    PublishSaveSlots();
                    string deleteText = deleted
                        ? Tr($"已删除槽位 {slot} 的即时存档。", $"已刪除槽位 {slot} 的即時存檔。",
                             $"Deleted the save state in slot {slot}.", $"スロット {slot} のステートを削除しました。")
                        : hadState
                            ? Tr($"删除槽位 {slot} 的即时存档失败。", $"刪除槽位 {slot} 的即時存檔失敗。",
                                 $"Failed to delete the save state in slot {slot}.", $"スロット {slot} のステート削除に失敗しました。")
                            : Tr($"槽位 {slot} 没有即时存档可删除。", $"槽位 {slot} 沒有即時存檔可刪除。",
                                 $"Slot {slot} has no save state to delete.", $"スロット {slot} に削除できるステートがありません。");
                    UiBridge.mm3_ui_show_toast(deleted ? "info" : "warning",
                        Tr("即时存档槽位", "即時存檔槽位", "Save State Slot", "セーブステート"), deleteText,
                        deleted ? 2600 : 3000);
                    break;
                }
                case Mm3Action.SetSlot:
                {
                    _saveSlot = item.Arg is >= 1 and <= SaveSlots.Count ? item.Arg : _saveSlot;
                    Console.Error.WriteLine($"[STATE] set current slot {_saveSlot}");
                    PublishSaveSlots();
                    UiBridge.mm3_ui_show_toast("info", Tr("即时存档槽位", "即時存檔槽位", "Save State Slot", "セーブステート"),
                        Tr($"当前槽位 {_saveSlot}/{SaveSlots.Count}", $"目前槽位 {_saveSlot}/{SaveSlots.Count}",
                           $"Current slot {_saveSlot}/{SaveSlots.Count}", $"現在のスロット {_saveSlot}/{SaveSlots.Count}"), 1400);
                    break;
                }
                case Mm3Action.LoadAutoSave:
                {
                    if (WanMultiplayer.IsActive)
                    {
                        UiBridge.mm3_ui_show_toast("warning", "联机对战", "联机对战期间已禁用即时存档/读档，防止双方掉线或不同步。", 3500);
                        break;
                    }
                    string autoId = item.Path ?? string.Empty;
                    if (s_autoSaveManager is null || !s_autoSaveManager.TryGetStatePath(autoId, out string statePath))
                    {
                        UiBridge.mm3_ui_show_toast("warning",
                            Tr("自动即时存档", "自動即時存檔", "Auto Save State", "自動セーブステート"),
                            Tr("找不到该自动存档文件。", "找不到該自動存檔檔案。", "Auto save state file not found.", "自動ステートが見つかりません。"), 3000);
                        PublishAutoSaveSlots();
                        break;
                    }

                    byte[] candidate;
                    try
                    {
                        candidate = File.ReadAllBytes(statePath);
                        if (!LibRecomp.Savestate.TryValidate(candidate, out string stateError))
                        {
                            Console.Error.WriteLine($"[AUTOSAVE] invalid id={autoId}: {stateError}");
                            UiBridge.mm3_ui_show_toast("warning",
                                Tr("自动即时存档", "自動即時存檔", "Auto Save State", "自動セーブステート"),
                                Tr("该自动存档无效或版本不兼容。", "該自動存檔無效或版本不相容。",
                                   "This auto save state is invalid or incompatible.", "この自動ステートは無効か互換性がありません。"), 3600);
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[AUTOSAVE] read id={autoId} failed: {ex.Message}");
                        UiBridge.mm3_ui_show_toast("warning",
                            Tr("自动即时存档", "自動即時存檔", "Auto Save State", "自動セーブステート"),
                            Tr("读取自动存档失败。", "讀取自動存檔失敗。", "Failed to read the auto save state.", "自動ステートの読み込みに失敗しました。"), 3600);
                        break;
                    }

                    s_pendingStatePath = statePath;
                    bool loadedInProcess = false;
                    if (_emulationStarted)
                    {
                        _paused = false;
                        NativeFieldService.Reset();
                        GameDialogs.CancelActive();
                        if (Game.StopForReload())
                        {
                            _emulationStarted = false;
                            ResetRecompiledFunctionTables();
                            s_pendingLoadState = candidate;
                            loadedInProcess = startEmulation();
                            if (!loadedInProcess) s_pendingLoadState = null;
                        }
                    }
                    else
                    {
                        s_pendingLoadState = candidate;
                        loadedInProcess = startEmulation();
                        if (!loadedInProcess) s_pendingLoadState = null;
                    }

                    if (!loadedInProcess)
                    {
                        RestartProcess(autoStart: true, loadStatePath: statePath);
                    }
                    break;
                }
                case Mm3Action.DeleteAutoSave:
                {
                    string autoId = item.Path ?? string.Empty;
                    bool deleted = s_autoSaveManager is not null && s_autoSaveManager.DeleteEntry(autoId, out _);
                    PublishAutoSaveSlots();
                    UiBridge.mm3_ui_show_toast(deleted ? "info" : "warning",
                        Tr("自动即时存档", "自動即時存檔", "Auto Save State", "自動セーブステート"),
                        deleted
                            ? Tr("已删除该自动存档。", "已刪除該自動存檔。", "Deleted the auto save state.", "自動ステートを削除しました。")
                            : Tr("删除自动存档失败。", "刪除自動存檔失敗。", "Failed to delete the auto save state.", "自動ステートの削除に失敗しました。"),
                        deleted ? 2600 : 3000);
                    break;
                }
                case Mm3Action.PromoteAutoSave:
                {
                    int slot = item.Arg is >= 1 and <= SaveSlots.Count ? item.Arg : _saveSlot;
                    string autoId = item.Path ?? string.Empty;
                    string promoteMsg = Tr("转存失败。", "轉存失敗。", "Copy failed.", "コピーに失敗しました。");
                    bool ok = s_autoSaveManager is not null && s_autoSaveManager.PromoteToManualSlot(autoId, slot, out promoteMsg);
                    if (ok)
                    {
                        PublishSaveSlots();
                    }
                    UiBridge.mm3_ui_show_toast(ok ? "info" : "warning",
                        Tr("自动即时存档", "自動即時存檔", "Auto Save State", "自動セーブステート"),
                        ok
                            ? Tr($"已转存到手动槽位 {slot}。", $"已轉存至手動槽位 {slot}。", $"Copied to manual slot {slot}.", $"手動スロット {slot} にコピーしました。")
                            : promoteMsg,
                        ok ? 2800 : 3200);
                    break;
                }
                case Mm3Action.EditCustomLayout:
                {
                    _settings.Layout = ScreenLayoutMode.Custom;
                    ApplyWindowSettings(forceResize: false);
                    var initial = string.IsNullOrWhiteSpace(_settings.CustomScreenLayout)
                        ? CustomScreenLayoutStore.MakeDefault(_width, _height, _settings.MarginWidth)
                        : CustomScreenLayoutStore.Parse(_settings.CustomScreenLayout);
                    CustomScreenLayoutEditor.Begin(
                        initial,
                        _settings.MarginWidth,
                        _width,
                        _height,
                        saved =>
                        {
                            _settings.CustomScreenLayout = CustomScreenLayoutStore.Serialize(saved);
                            _settings.Layout = ScreenLayoutMode.Custom;
                            _settings.Save(_settingsPath, _defaultSettings);
                            UiBridge.mm3_ui_show_toast("info",
                                Tr("自定义上下屏", "自訂上下螢幕", "Custom Layout", "カスタム配置"),
                                Tr("已保存自定义上下屏布局。", "已儲存自訂上下螢幕配置。", "Custom screen layout saved.", "カスタム画面配置を保存しました。"),
                                2400);
                        },
                        () => _renderer?.SetDisplayOptions(GetEffectiveSizing(), GetViewOptions()),
                        () => { });
                    break;
                }
                case Mm3Action.ToggleAutoSave:
                {
                    bool enabled = item.Arg != 0;
                    _settings.AutoSaveEnabled = enabled;
                    if (s_autoSaveManager is not null)
                    {
                        s_autoSaveManager.Enabled = enabled;
                    }
                    _settings.Save(_settingsPath, _defaultSettings);
                    PublishAutoSaveSlots();
                    UiBridge.mm3_ui_show_toast("info",
                        Tr("自动即时存档", "自動即時存檔", "Auto Save State", "自動セーブステート"),
                        enabled
                            ? Tr("已开启后台自动存档。", "已開啟背景自動存檔。", "Auto save enabled.", "自動セーブを有効にしました。")
                            : Tr("已关闭后台自动存档。", "已關閉背景自動存檔。", "Auto save disabled.", "自動セーブを無効にしました。"),
                        2200);
                    break;
                }
                case Mm3Action.CustomCheatsSave:
                {
                    // 菜单内编辑器点击保存：path 为整段 UTF-8 文本，由宿主落盘并立即重载生效。
                    bool saved = CustomCheats.SaveText(item.Path ?? "", out string saveSummary);
                    SyncCustomCheatsUi(force: true);
                    UiBridge.mm3_ui_show_toast(saved ? "info" : "warning", "自定义金手指", saveSummary, 4500);
                    break;
                }
                case Mm3Action.CustomCheatsReload:
                {
                    CustomCheats.ReloadNow(out string reloadSummary);
                    SyncCustomCheatsUi(force: true);
                    UiBridge.mm3_ui_show_toast("info", "自定义金手指", reloadSummary, 4500);
                    break;
                }
                case Mm3Action.CustomCheatsOpen:
                {
                    string openPath = CustomCheats.EnsureFile();
                    if (string.IsNullOrEmpty(openPath))
                    {
                        UiBridge.mm3_ui_show_toast("warning", "自定义金手指", "自定义金手指文件尚未初始化。", 3500);
                        break;
                    }

                    try
                    {
                        Process.Start(new ProcessStartInfo(openPath) { UseShellExecute = true });
                    }
                    catch (Exception ex)
                    {
                        UiBridge.mm3_ui_show_toast("warning", "自定义金手指", "打开文件失败：" + ex.Message, 4500);
                    }
                    break;
                }
                case Mm3Action.CustomCheatsToggle:
                {
                    int sectionIndex = item.Arg >> 1;
                    bool enabled = (item.Arg & 1) != 0;
                    bool toggled = CustomCheats.SetSectionEnabled(
                        sectionIndex, item.Path ?? "", enabled, out string toggleSummary);
                    SyncCustomCheatsUi(force: true);
                    if (!toggled)
                    {
                        UiBridge.mm3_ui_show_toast("warning", "自定义金手指", toggleSummary, 4500);
                    }
                    break;
                }
                case Mm3Action.CustomCheatsDisableAll:
                {
                    bool disabled = CustomCheats.DisableAllSections(out string disableSummary);
                    SyncCustomCheatsUi(force: true);
                    UiBridge.mm3_ui_show_toast(disabled ? "info" : "warning", "自定义金手指", disableSummary, 4500);
                    break;
                }
                case Mm3Action.NativeGameSetVehicleItem:
                {
                    string result = "游戏尚未运行";
                    if (_emulationStarted)
                    {
                        try
                        {
                            string[] parts = item.Path?.Split(':') ?? [];
                            if (parts.Length == 3 && parts[0].Length == 1 &&
                                int.TryParse(parts[1], out int slot) && int.TryParse(parts[2], out int newId))
                            {
                                uint? address = NativeVehicleService.SetItemId(item.Arg, parts[0][0], slot, newId);
                                result = address is null
                                    ? "参数无效（车辆/槽位/ID 超出范围）"
                                    : $"已把槽位 {slot} 改为 ID {newId}（地址 0x{address.Value:X}，原版可能需要重新载入装备才生效）";
                                NativeGameUiData.ForceRefresh();
                            }
                            else result = "参数格式错误";
                        }
                        catch (Exception ex) { result = "写入失败: " + ex.Message; }
                    }
                    UiBridge.mm3_ui_show_toast("info", "战车道具 ID", result, 3200);
                    break;
                }
                case Mm3Action.NativeGameSetItemQuantity:
                {
                    string result = "游戏尚未运行";
                    if (_emulationStarted)
                    {
                        try
                        {
                            string[] parts = item.Path?.Split(':') ?? [];
                            if (parts.Length == 2 && int.TryParse(parts[0], out int slot) &&
                                int.TryParse(parts[1], out int quantity))
                            {
                                uint? address = NativeInventoryService.SetQuantity(item.Arg, slot, quantity);
                                result = address is null
                                    ? "参数无效（分类/槽位/数量超出范围）"
                                    : $"已把槽位 {slot} 数量改为 {quantity}（地址 0x{address.Value:X}）";
                                NativeGameUiData.ForceRefresh();
                            }
                            else result = "参数格式错误";
                        }
                        catch (Exception ex) { result = "写入失败: " + ex.Message; }
                    }
                    UiBridge.mm3_ui_show_toast("info", "道具数量", result, 3200);
                    break;
                }
                case Mm3Action.NativeGameSetVehicleByte:
                {
                    string result = "游戏尚未运行";
                    if (_emulationStarted)
                    {
                        try
                        {
                            string[] parts = item.Path?.Split(':') ?? [];
                            if (parts.Length == 3 && int.TryParse(parts[0], out int slot) &&
                                int.TryParse(parts[1], out int off) && int.TryParse(parts[2], out int value))
                            {
                                uint? address = NativeVehicleService.SetByte(item.Arg, slot, off, value);
                                result = address is null ? "参数无效"
                                    : $"已把槽 {slot} 的 +{off:X} 字节改为 {value}（0x{address.Value:X}）";
                                NativeGameUiData.ForceRefresh();
                            }
                            else result = "参数格式错误";
                        }
                        catch (Exception ex) { result = "写入失败: " + ex.Message; }
                    }
                    UiBridge.mm3_ui_show_toast("info", "装备字节", result, 3200);
                    break;
                }
                case Mm3Action.NativeGameSetVehicleRaw:
                {
                    string result = "游戏尚未运行";
                    if (_emulationStarted)
                    {
                        try
                        {
                            string[] parts = item.Path?.Split(':') ?? [];
                            if (parts.Length == 3 && int.TryParse(parts[0], out int slot) &&
                                int.TryParse(parts[1], out int word) && int.TryParse(parts[2], out int value))
                            {
                                uint? address = NativeVehicleService.SetRawField(item.Arg, slot, word, value);
                                result = address is null
                                    ? "参数无效（槽/偏移/值超出范围）"
                                    : $"已把槽 {slot} 的 +{word * 2:X} 改为 {value}（地址 0x{address.Value:X}）";
                                NativeGameUiData.ForceRefresh();
                            }
                            else result = "参数格式错误";
                        }
                        catch (Exception ex) { result = "写入失败: " + ex.Message; }
                    }
                    UiBridge.mm3_ui_show_toast("info", "装备字段", result, 3200);
                    break;
                }
                case Mm3Action.NativeGameRefresh:
                    NativeGameUiData.ForceRefresh();
                    UiBridge.mm3_ui_show_toast("info", "游戏数据",
                        _emulationStarted ? "已刷新背包与战车数据" : "游戏尚未运行", 1500);
                    break;
                case Mm3Action.NextSlot:
                    _saveSlot = _saveSlot % SaveSlots.Count + 1;
                    PublishSaveSlots();
                    UiBridge.mm3_ui_show_toast("info", Tr("即时存档槽位", "即時存檔槽位", "Save State Slot", "セーブステート"),
                        Tr($"当前槽位 {_saveSlot}/{SaveSlots.Count}", $"目前槽位 {_saveSlot}/{SaveSlots.Count}",
                           $"Current slot {_saveSlot}/{SaveSlots.Count}", $"現在のスロット {_saveSlot}/{SaveSlots.Count}"), 1400);
                    break;
                case Mm3Action.PrevSlot:
                    _saveSlot = _saveSlot <= 1 ? SaveSlots.Count : _saveSlot - 1;
                    PublishSaveSlots();
                    UiBridge.mm3_ui_show_toast("info", Tr("即时存档槽位", "即時存檔槽位", "Save State Slot", "セーブステート"),
                        Tr($"当前槽位 {_saveSlot}/{SaveSlots.Count}", $"目前槽位 {_saveSlot}/{SaveSlots.Count}",
                           $"Current slot {_saveSlot}/{SaveSlots.Count}", $"現在のスロット {_saveSlot}/{SaveSlots.Count}"), 1400);
                    break;
                case Mm3Action.ExportSave:
                    if (item.Arg == 1 && !string.IsNullOrWhiteSpace(item.Path))
                    {
                        if (SoldierTrial.ExportSave(item.Path, out string info))
                        {
                            string exportName = Path.GetFileName(info);
                            UiBridge.mm3_ui_show_toast("info", Tr("导出存档", "匯出存檔", "Export Save", "セーブデータ書出"),
                                Tr($"已备份至: {exportName}", $"已備份至: {exportName}",
                                   $"Backed up to: {exportName}", $"{exportName} にバックアップしました"), 2600);
                        }
                        else
                        {
                            UiBridge.mm3_ui_show_toast("warning", Tr("导出存档", "匯出存檔", "Export Save", "セーブデータ書出"),
                                Tr("导出失败: ", "匯出失敗: ", "Export failed: ", "書き出し失敗: ") + info, 3200);
                        }
                    }
                    else
                    {
                        nint ud = AllocFilter("MM3 (.mm3save, .sav)"u8, "mm3save;sav"u8, out var filter);
                        string defPath = Path.Combine(_userFolder, "saves", Game.GetValidatedRomHash(GameId) == RomVersions.ChineseMerged
                            ? "mm3_backup.mm3save" : "mm3_backup.sav");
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
                    bool oldPipPreferOutside = _settings.PipPreferOutside;
                    var native = _settings.ToNative();
                    UiBridge.mm3_ui_get_settings(&native);
                    _settings.FromNative(in native);
                    _settings.Save(_settingsPath, _defaultSettings);
                    if (!_settings.PipPreferOutside)
                    {
                        ResetOverlayOptimizationState();
                    }
                    else if (!oldPipPreferOutside)
                    {
                        // 开启「叠加视口位置优化」后立即清零检测节流并重测，确保不用等待或重启即刻生效。
                        s_overlayActivePreset = -1;
                        s_overlayNextDetectTicks = 0;
                        _renderer?.CancelOverlayScreenshot();
                    }
                    // 新增配置项同步:UI 可能改了服务器地址 / UDP 端口 / 昵称 / 叠加层 / 金手指位掩码,
                    // 这里把联机参数同步成设置值,下次建房 / 加入即生效。
                    string prevWanUrl = s_wanServerUrl;
                    s_wanServerUrl = string.IsNullOrWhiteSpace(_settings.WanServerUrl)
                        ? WanMultiplayer.DefaultServerUrl
                        : _settings.WanServerUrl.Trim();
                    if (!string.Equals(prevWanUrl, s_wanServerUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        WanMultiplayer.ProbeServerHealth(s_wanServerUrl, force: true);
                    }
                    _settings.WanUdpPort = Math.Clamp(_settings.WanUdpPort, 1, 65535);
                    s_wanUdpPort = (ushort)_settings.WanUdpPort;
                    ExperimentalFeatures.ApplyLiveSettings(_settings, WanMultiplayer.IsActive);
                    if (oldMargin != _settings.MarginWidth && _settings.Layout == ScreenLayoutMode.Custom)
                    {
                        var baseLayout = string.IsNullOrWhiteSpace(_settings.CustomScreenLayout)
                            ? CustomScreenLayoutStore.MakeDefault(_width, _height, _settings.MarginWidth)
                            : CustomScreenLayoutStore.FitTopAspect(
                                CustomScreenLayoutStore.Parse(_settings.CustomScreenLayout),
                                _width, _height, _settings.MarginWidth);
                        _settings.CustomScreenLayout = CustomScreenLayoutStore.Serialize(baseLayout);
                        _settings.Save(_settingsPath, _defaultSettings);
                    }
                    ApplyWindowSettings(forceResize: oldScale != _settings.Scale || oldLayout != _settings.Layout || oldMargin != _settings.MarginWidth);
                    _renderer?.SetDisplayOptions(GetEffectiveSizing(), GetViewOptions());
                    // 需要重启才生效的项(渲染分辨率 / 高清材质包)不再弹 Toast:
                    // 设置窗口关闭时由 UI 统一弹出“需要重启生效”确认框,用户确认后走 MM3_ACT_RESTART_APP。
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
                        ScreenLayoutMode.CornerOverlay => ScreenLayoutMode.Custom,
                        ScreenLayoutMode.Custom => ScreenLayoutMode.Stacked,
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
                        ScreenLayoutMode.Custom => "自定义上下屏",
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
                    _settings.Filter = (GraphicsFilter)(((int)_settings.Filter + 1) % 13);
                    SyncAndApplyDisplay(resizeWindow: false);
                    string flt = _settings.Filter switch
                    {
                        GraphicsFilter.Pixel => "像素点对点 (Nearest)",
                        GraphicsFilter.Smooth => "平滑过滤 (Linear)",
                        GraphicsFilter.Sharp => "锐化 (Sharp)",
                        GraphicsFilter.Scanline => "扫描线 (CRT)",
                        GraphicsFilter.Lcd => "LCD 子像素",
                        GraphicsFilter.NdsColor => "NDS 色彩校正",
                        GraphicsFilter.Brightness => "亮度/对比度",
                        GraphicsFilter.Saturation => "饱和度",
                        GraphicsFilter.Ntsc => "NTSC 渗色",
                        GraphicsFilter.UltraSharp => "强锐化",
                        GraphicsFilter.Dmg => "DMG 绿屏",
                        GraphicsFilter.HdEnhance => "高清增强",
                        _ => "默认",
                    };
                    UiBridge.mm3_ui_show_toast("info", "滤镜", flt, 1400);
                    break;
                }
                case Mm3Action.SelectRom:
                    if (item.Arg == 1 && !string.IsNullOrWhiteSpace(item.Path))
                    {
                        var err = Game.SelectROM(item.Path, GameId);
                        if (err == ROMValidationError.Good)
                        {
                            _romReady = true;
                            _activeRomPath = item.Path;
                            _settings.CustomRomPath = item.Path;
                            _settings.Save(_settingsPath, _defaultSettings);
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
                case Mm3Action.RestartApp:
                {
                    // 设置窗口关闭时用户点了「立即重启」:先落盘设置与电池存档,再拉起新实例并退出主循环。
                    var native = _settings.ToNative();
                    UiBridge.mm3_ui_get_settings(&native);
                    _settings.FromNative(in native);
                    _settings.Save(_settingsPath, _defaultSettings);
                    if (_emulationStarted && Game.FlushSave())
                    {
                        Console.Error.WriteLine("[RESTART] 电池存档已刷新到 data/saves/mm3.sav");
                    }

                    string? exePath = Environment.ProcessPath;
                    if (!string.IsNullOrEmpty(exePath))
                    {
                        try
                        {
                            var psi = new ProcessStartInfo(exePath)
                            {
                                WorkingDirectory = Environment.CurrentDirectory,
                                UseShellExecute = false,
                            };
                            // 关键:本进程启动时 InjectSettingsEnvDefaults() 已把「旧」画质/性能值写进了自己的
                            // 环境变量(MM3_IR_SCALE / MM3_HD_BATTLE_BG / MM3_CPU_BUDGET_SCALE / MM3_UNLOCK_GE_CYCLES),
                            // 子进程默认会完整继承这些变量,导致它跳过刚保存的 settings.ini,新分辨率/材质包开关不生效。
                            // 这里显式移除,确保新进程 100% 从 settings.ini 重新读取设置。
                            psi.Environment.Remove("MM3_IR_SCALE");
                            psi.Environment.Remove("MM3_HD_BATTLE_BG");
                            psi.Environment.Remove("MM3_CPU_BUDGET_SCALE");
                            psi.Environment.Remove("MM3_UNLOCK_GE_CYCLES");
                            psi.Environment.Remove("MM3_SOLDIER_TRIAL");
                            psi.Environment.Remove("MM3_SOLDIER_GROWTH");
                            psi.Environment.Remove("MM3_SOLDIER_SLOTS");
                            Process.Start(psi);
                            Console.Error.WriteLine($"[RESTART] 已启动新实例: {exePath}");
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"[RESTART] 启动新实例失败: {ex.Message}");
                        }
                    }
                    else
                    {
                        Console.Error.WriteLine("[RESTART] 无法获取当前进程路径,跳过重启");
                    }

                    _running = false; // 与 MM3_ACT_QUIT 完全一致:退出主循环
                    break;
                }
                case Mm3Action.Quit:
                    _running = false;
                    break;
                case Mm3Action.WanOpenLobby:
                {
                    WanNativeBattleDriver.SetDataFolder(_dataFolder);
                    RefreshAndPublishWanSaves();
                    PublishWanRoomState();
                    break;
                }
                case Mm3Action.WanSelectChar:
                {
                    if (s_wanMyReady) break;
                    s_wanSelectedCharSlot = Math.Clamp(item.Arg, 0, 2);
                    s_wanRoomStateDirty = true;
                    break;
                }
                case Mm3Action.WanSelectSave:
                {
                    if (s_wanMyReady) break;
                    int slot = Math.Clamp(item.Arg, 0, WanBatterySaveReader.SlotCount - 1);
                    if (s_wanBatterySaves.Length > slot && !s_wanBatterySaves[slot].Valid) break;
                    s_wanSelectedSaveSlot = slot;
                    string saveSummary = GetSelectedWanSaveSummary();
                    string nick = string.IsNullOrWhiteSpace(_settings.WanNickname) ? WanMultiplayer.DefaultNickname : _settings.WanNickname.Trim();
                    if (WanMultiplayer.IsActive)
                    {
                        if (WanMultiplayer.IsHost) s_wanHostSave = saveSummary;
                        else s_wanGuestSave = saveSummary;
                        WanMultiplayer.PostRoomSignalAsync(s_wanServerUrl, WanMultiplayer.RoomCode,
                            WanMultiplayer.IsHost ? "host_save" : "guest_save", nick, saveSummary);
                    }
                    s_wanRoomStateDirty = true;
                    break;
                }
                case Mm3Action.WanSetReady:
                {
                    if (!WanMultiplayer.IsActive)
                    {
                        UiBridge.mm3_ui_show_toast("warning", "联机对战", "请先创建或加入房间。", 3000);
                        break;
                    }
                    bool wantReady = item.Arg != 0;
                    s_wanMyReady = wantReady;
                    string saveSummary = GetSelectedWanSaveSummary();
                    string nick = string.IsNullOrWhiteSpace(_settings.WanNickname) ? WanMultiplayer.DefaultNickname : _settings.WanNickname.Trim();
                    WanMultiplayer.SetLocalNickname(nick);
                    if (WanMultiplayer.IsHost)
                    {
                        s_wanHostReady = wantReady;
                        s_wanHostSave = saveSummary;
                        WanMultiplayer.PostRoomSignalAsync(s_wanServerUrl, WanMultiplayer.RoomCode,
                            wantReady ? "host_ready" : "host_unready", nick, saveSummary);
                        UiBridge.mm3_ui_show_toast("wan_sys", "系统",
                            wantReady ? $"房主已准备（{saveSummary}）。" : "房主已取消准备。", 3500);
                    }
                    else
                    {
                        s_wanGuestReady = wantReady;
                        s_wanGuestSave = saveSummary;
                        WanMultiplayer.PostRoomSignalAsync(s_wanServerUrl, WanMultiplayer.RoomCode,
                            wantReady ? "guest_ready" : "guest_unready", nick, saveSummary);
                        UiBridge.mm3_ui_show_toast("wan_sys", "系统",
                            wantReady ? $"已准备就绪（{saveSummary}），等待房主准备后自动开房！" : "已取消准备。", 3500);
                    }
                    s_wanRoomStateDirty = true;
                    TryTriggerBothReadyLaunch(startEmulation);
                    break;
                }
                case Mm3Action.WanRefreshRooms:
                    WanMultiplayer.FetchLobbyRooms(s_wanServerUrl, force: true);
                    break;
                case Mm3Action.WanHost:
                {
                    string mode = WanModeValidator.ModeFree;
                    bool isPublic = true;
                    string roomName = $"{(string.IsNullOrWhiteSpace(_settings.WanNickname) ? WanMultiplayer.DefaultNickname : _settings.WanNickname.Trim())}的房间";
                    if (!string.IsNullOrWhiteSpace(item.Path))
                    {
                        string[] parts = item.Path.Split('|', 4);
                        if (parts.Length >= 1 && !string.IsNullOrWhiteSpace(parts[0])) mode = WanModeValidator.NormalizeMode(parts[0]);
                        if (parts.Length >= 2 && (parts[1] == "0" || parts[1] == "false")) isPublic = false;
                        if (parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[2])) roomName = parts[2].Trim();
                        if (parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[3])) s_wanRules = WanBattleRules.Parse(parts[3]);
                        else s_wanRules = WanBattleRules.Default;
                    }
                    s_wanGuestReady = false;

                    if (!WanModeValidator.ValidateLiveParty(mode, _emulationStarted, out string ruleMsg))
                    {
                        UiBridge.mm3_ui_show_toast("warning", "不符合模式规则", ruleMsg, 5500);
                        break;
                    }

                    string activeUrl = string.IsNullOrWhiteSpace(_settings.WanServerUrl) ? WanMultiplayer.DefaultServerUrl : _settings.WanServerUrl.Trim();
                    bool ok = WanMultiplayer.Start(
                        activeUrl,
                        (ushort)Math.Clamp(_settings.WanUdpPort, 1, 65535),
                        true, null, s_wanForceRelay,
                        out string? code, out string? err);
                    if (ok)
                    {
                        s_wanCurrentMode = mode;
                        s_wanRoomName = roomName;
                        string roomCode = string.IsNullOrEmpty(code) ? WanMultiplayer.RoomCode : code!;
                        string nick = string.IsNullOrWhiteSpace(_settings.WanNickname) ? WanMultiplayer.DefaultNickname : _settings.WanNickname.Trim();
                        s_wanHostName = nick;
                        s_wanGuestName = "";
                        s_wanGuestPresent = false;
                        s_wanMyReady = false;
                        s_wanHostReady = false;
                        s_wanGuestReady = false;
                        s_wanDsLaunchTriggered = false;
                        RefreshAndPublishWanSaves();
                        s_wanHostSave = GetSelectedWanSaveSummary();
                        s_wanGuestSave = "";
                        WanMultiplayer.SetLocalNickname(nick);
                        WanMultiplayer.UpdateRoomMetaAsync(activeUrl, roomCode, mode, nick, roomName, isPublic, s_wanRules.Describe(), s_wanRules.Encode());
                        WanMultiplayer.PostRoomSignalAsync(activeUrl, roomCode, "host_save", nick, s_wanHostSave);
                        WanMultiplayer.FetchLobbyRooms(activeUrl, force: true);
                        CopyToClipboard(roomCode);
                        s_wanRoomStateDirty = true;
                        string extra = string.IsNullOrEmpty(ruleMsg) ? "" : $"（{ruleMsg}）";
                        UiBridge.mm3_ui_show_toast("wan_sys", "系统",
                            $"已创建房间 [{roomCode}]（{s_wanRules.Describe()}）。请选择存档并点击「准备就绪」，双方均准备后自动开启 DS 房间！{extra}", 5500);
                        NotifyWanCheatAutoDisabled();
                    }
                    else
                    {
                        UiBridge.mm3_ui_show_toast("warning", "WAN 联机", string.IsNullOrWhiteSpace(err) ? "建房失败。" : err!, 5000);
                    }
                    break;
                }
                case Mm3Action.WanJoin:
                {
                    string rawPath = item.Path ?? "";
                    string joinCodePart = rawPath;
                    string? modeHint = null;
                    int pipeIdx = rawPath.IndexOf('|');
                    if (pipeIdx >= 0)
                    {
                        joinCodePart = rawPath[..pipeIdx];
                        modeHint = rawPath[(pipeIdx + 1)..];
                    }

                    string joinCode = ExtractRoomCode(joinCodePart);
                    if (joinCode.Length != 6)
                    {
                        UiBridge.mm3_ui_show_toast("warning", "WAN 联机", "房间码无效（需要 6 位字母/数字）。", 4000);
                        break;
                    }

                    if (WanMultiplayer.IsActive && string.Equals(WanMultiplayer.RoomCode, joinCode, StringComparison.OrdinalIgnoreCase))
                    {
                        UiBridge.mm3_ui_show_toast("warning", "WAN 联机", "你已在当前房间中，不能重复加入。", 3500);
                        break;
                    }

                    string ruleMsg = "";
                    if (!string.IsNullOrWhiteSpace(modeHint) && !WanModeValidator.ValidateLiveParty(modeHint, _emulationStarted, out ruleMsg))
                    {
                        UiBridge.mm3_ui_show_toast("warning", "不符合房间模式", ruleMsg, 5500);
                        break;
                    }

                    string activeUrl = string.IsNullOrWhiteSpace(_settings.WanServerUrl) ? WanMultiplayer.DefaultServerUrl : _settings.WanServerUrl.Trim();
                    bool ok = WanMultiplayer.Start(
                        activeUrl,
                        (ushort)Math.Clamp(_settings.WanUdpPort, 1, 65535),
                        false, joinCode, s_wanForceRelay,
                        out _, out string? err);
                    if (ok)
                    {
                        s_wanCurrentMode = string.IsNullOrWhiteSpace(modeHint) ? WanModeValidator.ModeFree : WanModeValidator.NormalizeMode(modeHint);
                        string nick = string.IsNullOrWhiteSpace(_settings.WanNickname) ? WanMultiplayer.DefaultNickname : _settings.WanNickname.Trim();
                        s_wanGuestName = nick;
                        s_wanGuestPresent = true;
                        s_wanMyReady = false;
                        s_wanGuestReady = false;
                        s_wanDsLaunchTriggered = false;
                        RefreshAndPublishWanSaves();
                        s_wanGuestSave = GetSelectedWanSaveSummary();
                        WanMultiplayer.SetLocalNickname(nick);
                        WanMultiplayer.PostRoomSignalAsync(activeUrl, joinCode, "guest_join", nick);
                        WanMultiplayer.PostRoomSignalAsync(activeUrl, joinCode, "guest_save", nick, s_wanGuestSave);
                        WanMultiplayer.FetchLobbyRooms(activeUrl, force: true);
                        s_wanRoomStateDirty = true;
                        string extra = string.IsNullOrEmpty(ruleMsg) ? "" : $"（{ruleMsg}）";
                        UiBridge.mm3_ui_show_toast("wan_sys", "系统", $"已加入房间 [{joinCode}]，请选择参战存档并点击「准备就绪」。{extra}", 5000);
                        NotifyWanCheatAutoDisabled();
                    }
                    else
                    {
                        UiBridge.mm3_ui_show_toast("warning", "WAN 联机", string.IsNullOrWhiteSpace(err) ? "加入房间失败。" : err!, 5000);
                    }
                    break;
                }
                case Mm3Action.WanLeave:
                {
                    string nick = string.IsNullOrWhiteSpace(_settings.WanNickname) ? WanMultiplayer.DefaultNickname : _settings.WanNickname.Trim();
                    if (WanMultiplayer.IsActive)
                    {
                        WanMultiplayer.SendControl(nick, $"LEAVE|{nick}");
                        WanMultiplayer.PostRoomSignalAsync(s_wanServerUrl, WanMultiplayer.RoomCode,
                            WanMultiplayer.IsHost ? "host_leave" : "guest_leave", nick);
                    }
                    s_wanMyReady = false;
                    s_wanHostReady = false;
                    s_wanGuestReady = false;
                    s_wanGuestPresent = false;
                    s_wanDsLaunchTriggered = false;
                    WanNativeBattleDriver.Cancel();
                    WanMultiplayer.Shutdown();
                    WanMultiplayer.FetchLobbyRooms(s_wanServerUrl, force: true);
                    s_wanRoomStateDirty = true;
                    UiBridge.mm3_ui_show_toast("wan_sys", "系统", "已离开房间。", 3000);
                    break;
                }
                case Mm3Action.WanGuestReady:
                {
                    if (!WanMultiplayer.IsActive)
                    {
                        UiBridge.mm3_ui_show_toast("warning", "联机对战", "请先加入房间。", 3000);
                        break;
                    }
                    string nick = string.IsNullOrWhiteSpace(_settings.WanNickname) ? WanMultiplayer.DefaultNickname : _settings.WanNickname.Trim();
                    WanMultiplayer.SetLocalNickname(nick);
                    WanMultiplayer.SendControl(nick, $"READY|{nick}|1");
                    WanMultiplayer.PostRoomSignalAsync(s_wanServerUrl, WanMultiplayer.RoomCode, "guest_ready", nick);
                    UiBridge.mm3_ui_show_toast("wan_sys", "系统", "已发送准备就绪消息，等待房主开启 DS 房间...", 4500);
                    break;
                }
                case Mm3Action.WanStartBattle:
                {
                    if (!WanMultiplayer.IsActive)
                    {
                        UiBridge.mm3_ui_show_toast("warning", "联机对战", "请先创建或加入房间。", 3500);
                        break;
                    }
                    TryTriggerBothReadyLaunch(startEmulation);
                    break;
                }
                case Mm3Action.WanCopyCode:
                {
                    string roomCode = WanMultiplayer.RoomCode;
                    if (WanMultiplayer.IsActive && !string.IsNullOrEmpty(roomCode))
                    {
                        CopyToClipboard(roomCode);
                        UiBridge.mm3_ui_show_toast("info", "WAN 联机", $"已复制房间码: {roomCode}", 3000);
                    }
                    else
                    {
                        UiBridge.mm3_ui_show_toast("warning", "WAN 联机", "当前没有可复制的房间码。", 3000);
                    }
                    break;
                }
                case Mm3Action.WanSetServer:
                    s_wanServerUrl = item.Arg switch
                    {
                        1 => "http://192.168.1.77:8787",
                        2 => "http://127.0.0.1:8787",
                        _ => WanMultiplayer.DefaultServerUrl,
                    };
                    // 旧快捷切换动作兼容:同步进设置并落盘,UI 设置面板下次打开显示的就是新地址。
                    _settings.WanServerUrl = s_wanServerUrl;
                    _settings.Save(_settingsPath, _defaultSettings);
                    WanMultiplayer.ProbeServerHealth(s_wanServerUrl, force: true);
                    UiBridge.mm3_ui_show_toast("info", "WAN 服务器", s_wanServerUrl, 3000);
                    break;
                case Mm3Action.WanToggleRelay:
                    s_wanForceRelay = !s_wanForceRelay;
                    UiBridge.mm3_ui_show_toast("info", "WAN 中继", s_wanForceRelay ? "强制中继: 开启" : "强制中继: 关闭", 3000);
                    break;
                case Mm3Action.WanSendChat:
                {
                    // 聊天正文由 UI 通过 path 传入(UTF-8),昵称取宿主设置。
                    string chatText = (item.Path ?? "").Trim();
                    if (chatText.Length == 0)
                    {
                        break;
                    }

                    string nickname = string.IsNullOrWhiteSpace(_settings.WanNickname)
                        ? WanMultiplayer.DefaultNickname
                        : _settings.WanNickname.Trim();
                    WanMultiplayer.SetLocalNickname(nickname);
                    if (WanMultiplayer.SendChat(nickname, chatText, out string? chatError))
                    {
                        // 本地也回显一条,方便确认消息已经发出。
                        UiBridge.mm3_ui_show_toast("chat", $"我 ({nickname})", chatText, 5500);
                    }
                    else if (WanMultiplayer.IsActive && !string.IsNullOrEmpty(WanMultiplayer.RoomCode))
                    {
                        // 大厅阶段 DS WM 尚未握手成功时，通过 HTTP 房间信令兜底转发聊天消息。
                        WanMultiplayer.PostRoomSignalAsync(s_wanServerUrl, WanMultiplayer.RoomCode, "chat", nickname, chatText);
                        UiBridge.mm3_ui_show_toast("chat", $"我 ({nickname})", chatText, 5500);
                    }
                    else
                    {
                        UiBridge.mm3_ui_show_toast("warning", "聊天", string.IsNullOrWhiteSpace(chatError) ? "发送失败。" : chatError!, 4000);
                    }
                    break;
                }
            }
        }
    }

    /// <summary>
    /// UI 线程每帧把 dswan 网络线程排队的聊天消息派发到聊天小浮窗。
    /// <para>RmlUi 不是线程安全的,因此这里(而不是 <see cref="WanMultiplayer"/> 的聊天回调)才调用 UI 接口。</para>
    /// </summary>
    private static void DrainWanChat()
    {
        if (_sdlWindow == 0)
        {
            return;
        }

        int count = WanMultiplayer.DrainChatMessages(s_chatMessages);
        for (int i = 0; i < count; i++)
        {
            var (sender, text) = s_chatMessages[i];
            UiBridge.mm3_ui_show_toast("chat", sender, text, 5500);
        }
    }

    private static unsafe void DrainWanLobbyRooms()
    {
        if (_sdlWindow == 0 || !WanMultiplayer.TryConsumeLobbyRooms(out var rooms, out int revision))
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

    /// <summary>
    /// UI 线程每帧消费 dswan 的双端断开事件(事件回调 / 心跳兜底入队,这里才碰 RmlUi)。
    /// <list type="bullet">
    /// <item><see cref="WanMultiplayer.EvHostLeft"/>:房主已关闭房间 —— 先自动 <see cref="WanMultiplayer.Shutdown"/>,
    /// 再弹 warning Toast「房主已关闭房间，联机已断开」。</item>
    /// <item><see cref="WanMultiplayer.EvGuestLeft"/>:客机已离开 —— 弹 info Toast「客机已离开房间」,
    /// 联机状态面板读数来自每帧遥测(<c>GetTelemetry</c> 的 live peer 数),下一帧即反映对端数变化。</item>
    /// <item><see cref="WanMultiplayer.EvGuestJoined"/>:客机已加入 —— 弹 info Toast「客机已加入房间」。</item>
    /// </list>
    /// </summary>
    private static bool IsInActiveWanMatch() =>
        s_wanDsLaunchTriggered ||
        WanNativeBattleDriver.IsActive ||
        WanNativeBattleDriver.IsInNativeVersusMode;

    private static void ExitWanMatchToTitle(string toastMessage)
    {
        s_wanMyReady = false;
        s_wanHostReady = false;
        s_wanGuestReady = false;
        s_wanGuestPresent = false;
        s_wanGuestName = "";
        s_wanGuestSave = "";
        s_wanDsLaunchTriggered = false;
        s_wanGuestLeftSuppressUntilMs = Environment.TickCount64 + 4000;
        WanNativeBattleDriver.Cancel();
        PublishWanMatchLoadingIfChanged();
        WanMultiplayer.Shutdown();
        WanMultiplayer.FetchLobbyRooms(s_wanServerUrl, force: true);
        s_wanRoomStateDirty = true;
        ResetBattleVisualState();

        if (_emulationStarted)
        {
            _paused = false;
            try { Game.FlushSave(); } catch { }
            if (Game.StopForReload())
            {
                _emulationStarted = false;
                ResetRecompiledFunctionTables();
            }
        }

        Console.Error.WriteLine($"[WAN] {toastMessage}");
        GameLogger.Info("WAN", toastMessage);
        if (_sdlWindow != 0)
        {
            UiBridge.mm3_ui_close_wan_window();
            UiBridge.mm3_ui_open_prelaunch();
            UiBridge.mm3_ui_show_toast("warning", "联机断开", toastMessage, 6500);
        }
    }

    private static void DrainWanEvents()
    {
        while (WanMultiplayer.TryDequeueEvent(out int eventType, out _))
        {
            switch (eventType)
            {
                case WanMultiplayer.EvHostLeft:
                    // 客机侧:房主已销毁房间或掉线,若正在对战则直接退回标题界面并弹窗提示。
                    if (IsInActiveWanMatch())
                    {
                        ExitWanMatchToTitle("房主已退出游戏或掉线，已自动返回标题界面。");
                        break;
                    }
                    s_wanMyReady = false;
                    s_wanHostReady = false;
                    s_wanGuestReady = false;
                    s_wanGuestPresent = false;
                    s_wanDsLaunchTriggered = false;
                    WanNativeBattleDriver.Cancel();
                    WanMultiplayer.Shutdown();
                    WanMultiplayer.FetchLobbyRooms(s_wanServerUrl, force: true);
                    s_wanRoomStateDirty = true;
                    Console.Error.WriteLine("[WAN] 房主已关闭房间,客机自动断开联机。");
                    if (_sdlWindow != 0)
                    {
                        UiBridge.mm3_ui_show_toast("wan_sys", "系统", "房主已关闭房间，联机已断开。", 6000);
                    }
                    break;

                case WanMultiplayer.EvGuestLeft:
                    if (!WanMultiplayer.IsActive && !IsInActiveWanMatch())
                    {
                        break;
                    }
                    if (IsInActiveWanMatch())
                    {
                        ExitWanMatchToTitle("对手已退出游戏或掉线，已自动返回标题界面。");
                        break;
                    }
                    s_wanGuestReady = false;
                    s_wanGuestPresent = false;
                    s_wanGuestName = "";
                    s_wanGuestSave = "";
                    s_wanDsLaunchTriggered = false;
                    s_wanHostReady = false;
                    s_wanMyReady = false;
                    s_wanGuestLeftSuppressUntilMs = Environment.TickCount64 + 4000;
                    WanMultiplayer.FetchLobbyRooms(s_wanServerUrl, force: true);
                    s_wanRoomStateDirty = true;
                    Console.Error.WriteLine("[WAN] 客机已离开房间。");
                    if (_sdlWindow != 0)
                    {
                        UiBridge.mm3_ui_show_toast("wan_sys", "系统", "有玩家离开了房间。", 4000);
                    }
                    break;

                case WanMultiplayer.EvGuestJoined:
                    s_wanGuestLeftSuppressUntilMs = 0;
                    WanMultiplayer.FetchLobbyRooms(s_wanServerUrl, force: true);
                    Console.Error.WriteLine("[WAN] 客机已加入房间。");
                    if (_sdlWindow != 0)
                    {
                        UiBridge.mm3_ui_show_toast("wan_sys", "系统", "有玩家进入了房间！", 4000);
                    }
                    break;

                case WanMultiplayer.EvConnectedToHost:
                {
                    string nick = string.IsNullOrWhiteSpace(_settings.WanNickname) ? WanMultiplayer.DefaultNickname : _settings.WanNickname.Trim();
                    WanMultiplayer.SendControl(nick, $"JOIN|{nick}");
                    Console.Error.WriteLine("[WAN] 客机已连通房主，已发送 JOIN 控制帧。");
                    break;
                }
            }
        }
    }

    private static void DrainWanControlMessages(Func<bool> startEmulation)
    {
        if (_sdlWindow == 0)
        {
            return;
        }

        string myNick = string.IsNullOrWhiteSpace(_settings.WanNickname) ? WanMultiplayer.DefaultNickname : _settings.WanNickname.Trim();
        while (WanMultiplayer.TryDequeueControlMessage(out string sender, out string payload))
        {
            string[] parts = payload.Split('|', 3);
            string cmd = parts[0];
            if (cmd == "JOIN")
            {
                string peerNick = parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1].Trim() : sender;
                s_wanGuestLeftSuppressUntilMs = 0;
                s_wanGuestPresent = true;
                s_wanGuestName = peerNick;
                s_wanRoomStateDirty = true;
                UiBridge.mm3_ui_show_toast("wan_sys", "系统", $"{peerNick} 进入了房间！", 4500);
                WanMultiplayer.SendControl(myNick, $"WELCOME|{myNick}|{s_wanCurrentMode}");
                WanMultiplayer.FetchLobbyRooms(s_wanServerUrl, force: true);
            }
            else if (cmd == "WELCOME")
            {
                string hostNick = parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1].Trim() : sender;
                s_wanHostName = hostNick;
                if (parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[2]))
                {
                    s_wanCurrentMode = WanModeValidator.NormalizeMode(parts[2]);
                }
                s_wanRoomStateDirty = true;
                UiBridge.mm3_ui_show_toast("wan_sys", "系统",
                    $"已连接房主 {hostNick}（模式：{WanModeValidator.GetModeLabel(s_wanCurrentMode)}）", 4500);
            }
            else if (cmd == "LEAVE")
            {
                string peerNick = parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1].Trim() : sender;
                if (IsInActiveWanMatch())
                {
                    ExitWanMatchToTitle($"{peerNick} 已退出游戏或掉线，已自动返回标题界面。");
                    break;
                }
                s_wanGuestReady = false;
                s_wanGuestPresent = false;
                s_wanGuestName = "";
                s_wanGuestSave = "";
                s_wanDsLaunchTriggered = false;
                s_wanHostReady = false;
                s_wanMyReady = false;
                s_wanGuestLeftSuppressUntilMs = Environment.TickCount64 + 4000;
                s_wanRoomStateDirty = true;
                UiBridge.mm3_ui_show_toast("wan_sys", "系统", $"{peerNick} 离开了房间。", 4500);
                WanMultiplayer.FetchLobbyRooms(s_wanServerUrl, force: true);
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
                UiBridge.mm3_ui_show_toast("wan_sys", "系统", $"{peerNick} 已准备就绪！", 4500);
                TryTriggerBothReadyLaunch(startEmulation);
            }
            else if (cmd == "UNREADY")
            {
                string peerNick = parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1].Trim() : sender;
                if (WanMultiplayer.IsHost) s_wanGuestReady = false;
                else s_wanHostReady = false;
                s_wanRoomStateDirty = true;
                UiBridge.mm3_ui_show_toast("wan_sys", "系统", $"{peerNick} 取消了准备。", 3500);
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
                if (_sdlWindow != 0)
                {
                    UiBridge.mm3_ui_close_wan_window();
                    UiBridge.mm3_ui_hide_prelaunch();
                }
                WanNativeBattleDriver.SetDataFolder(_dataFolder);
                WanNativeBattleDriver.ArmDirectGuest(s_wanSelectedSaveSlot, s_wanSelectedCharSlot);
                PublishWanMatchLoadingIfChanged();
                LaunchWanDirectEmulation(startEmulation);
            }
        }
    }

    private static string GetSelectedWanSaveSummary()
    {
        if (s_wanBatterySaves.Length > s_wanSelectedSaveSlot && s_wanBatterySaves[s_wanSelectedSaveSlot].Valid)
        {
            var s = s_wanBatterySaves[s_wanSelectedSaveSlot];
            if (s_wanRules.Format == 1 && s.CharLabels is { Length: 3 })
            {
                string c = s.CharLabels[Math.Clamp(s_wanSelectedCharSlot, 0, 2)];
                return $"{s.Summary} · 出战:{c}";
            }
            return s.Summary;
        }
        return $"存档{s_wanSelectedSaveSlot + 1}";
    }

    private static unsafe void RefreshAndPublishWanSaves()
    {
        var (slots, defaultSlot) = WanBatterySaveReader.Read(_userFolder);
        s_wanBatterySaves = slots;
        s_wanDefaultSaveSlot = defaultSlot;
        if (s_wanSelectedSaveSlot < 0 || s_wanSelectedSaveSlot >= slots.Length || !slots[s_wanSelectedSaveSlot].Valid)
        {
            s_wanSelectedSaveSlot = defaultSlot;
        }

        if (_sdlWindow == 0) return;
        var native = new UiBridge.Mm3WanSaveSlotInfo[WanBatterySaveReader.SlotCount];
        fixed (UiBridge.Mm3WanSaveSlotInfo* ptr = native)
        {
            for (int i = 0; i < WanBatterySaveReader.SlotCount; i++)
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

    private static void LaunchWanDirectEmulation(Func<bool> startEmulation)
    {
        _paused = false;
        if (_emulationStarted)
        {
            try { Game.FlushSave(); } catch { }
            if (Game.StopForReload())
            {
                _emulationStarted = false;
                ResetRecompiledFunctionTables();
            }
            else
            {
                return;
            }
        }

        s_pendingLoadState = null;
        Interlocked.Exchange(ref s_frames, 0);
        if (startEmulation())
        {
            WanMultiplayer.ResyncMacIfActive();
            s_wanRoomStateDirty = true;
        }
    }

    private static void SyncWanActiveRoomStateFromServer(Func<bool> startEmulation)
    {
        if (!WanMultiplayer.TryGetActiveRoomSnapshot(out var room) || room is null)
        {
            return;
        }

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
            if (Environment.TickCount64 < s_wanGuestLeftSuppressUntilMs)
            {
                return;
            }
            bool present = room.Players >= 2 || !string.IsNullOrEmpty(room.GuestName);
            if (s_wanGuestPresent != present) { s_wanGuestPresent = present; changed = true; }
            if (s_wanGuestReady != room.GuestReady) { s_wanGuestReady = room.GuestReady; changed = true; }
            if (!string.IsNullOrEmpty(room.GuestName) && s_wanGuestName != room.GuestName) { s_wanGuestName = room.GuestName; changed = true; }
            if (!string.IsNullOrEmpty(room.GuestSave) && s_wanGuestSave != room.GuestSave) { s_wanGuestSave = room.GuestSave; changed = true; }
        }

        if (changed)
        {
            s_wanRoomStateDirty = true;
            TryTriggerBothReadyLaunch(startEmulation);
        }
    }

    private static void TryTriggerBothReadyLaunch(Func<bool> startEmulation)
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
        if (_sdlWindow != 0)
        {
            UiBridge.mm3_ui_close_wan_window();
            UiBridge.mm3_ui_hide_prelaunch();
        }
        WanNativeBattleDriver.SetDataFolder(_dataFolder);
        WanNativeBattleDriver.SetRandomMapIndex(s_wanRandomMapIndex);
        WanNativeBattleDriver.ArmDirectHost(s_wanSelectedSaveSlot, s_wanRules, s_wanSelectedCharSlot);
        PublishWanMatchLoadingIfChanged();
        LaunchWanDirectEmulation(startEmulation);
    }

    private static unsafe void PublishWanMatchLoadingIfChanged()
    {
        if (_sdlWindow == 0) return;
        int rev = WanNativeBattleDriver.LoadingRevision;
        if (rev == s_lastPublishedLoadingRev) return;
        s_lastPublishedLoadingRev = rev;

        var (phase, progress, stepIndex, stepText) = WanNativeBattleDriver.GetLoadingSnapshot();
        UiBridge.Mm3WanMatchLoadingState st = default;
        st.Phase = phase;
        st.Progress = progress;
        st.StepIndex = stepIndex;
        st.StepTotal = 6;
        WriteFixedUtf8(st.Title, 64, phase == 2 ? "战场就绪，即将开战！" : "正在连接联机战场...");
        WriteFixedUtf8(st.StepText, 128, stepText);
        WriteFixedUtf8(st.RuleSummary, 128, s_wanRules.Describe());
        string h = string.IsNullOrWhiteSpace(s_wanHostName) ? "房主" : s_wanHostName;
        string g = string.IsNullOrWhiteSpace(s_wanGuestName) ? "对手" : s_wanGuestName;
        WriteFixedUtf8(st.VersusText, 128, $"{h}  VS  {g}");
        UiBridge.mm3_ui_set_wan_match_loading(&st);
    }

    private static unsafe void PublishWanRoomState()
    {
        if (_sdlWindow == 0) return;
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
        WriteFixedUtf8(st.Code, 16, WanMultiplayer.RoomCode);
        WriteFixedUtf8(st.RoomName, 64, s_wanRoomName);
        WriteFixedUtf8(st.RuleSummary, 128, s_wanRules.Describe());
        WriteFixedUtf8(st.HostName, 48, s_wanHostName);
        WriteFixedUtf8(st.HostSave, 96, s_wanHostSave);
        WriteFixedUtf8(st.GuestName, 48, s_wanGuestName);
        WriteFixedUtf8(st.GuestSave, 96, s_wanGuestSave);

        string hint = !WanMultiplayer.IsActive ? ""
            : (!s_wanGuestPresent ? "等待对手加入房间..."
            : (s_wanHostReady && s_wanGuestReady ? "双方均已准备，正在自动进入对战！"
            : (s_wanMyReady ? "已准备就绪，等待对方准备..." : "请点选 1~3 号存档，然后点击「准备就绪」")));
        WriteFixedUtf8(st.StatusHint, 128, hint);
        UiBridge.mm3_ui_set_wan_room_state(&st);
    }

    private static void ShowOverlayToast(string type, string message, int durationMs = 3600)
    {
        if (_uiReady)
        {
            UiBridge.mm3_ui_show_toast(type, "叠加窗口布局", message, durationMs);
        }
    }

    private static void ShowOverlayEditorHint(string note = "")
    {
        if (!s_overlayEditorActive)
        {
            return;
        }
        var l = s_overlayEditorLayout;
        string target = s_overlayEditorTopTarget ? "上屏" : "下屏";
        float x = s_overlayEditorTopTarget ? l.TopX : l.X;
        float y = s_overlayEditorTopTarget ? l.TopY : l.Y;
        float w = s_overlayEditorTopTarget ? l.TopWidth : l.Width;
        float h = s_overlayEditorTopTarget ? l.TopHeight : l.Height;
        string prefix = string.IsNullOrWhiteSpace(note) ? "" : note + " ";
        ShowOverlayToast("info", $"{prefix}正在编辑{target}：位置 {x * 100f:F0}%, {y * 100f:F0}%；尺寸 {w * 100f:F0}% × {h * 100f:F0}%。左键拖动移动，右键拖动等比缩放，方向键微调。Tab 切换编辑目标；Q/E 下屏不透明度 {l.BottomOpacity * 100f:F0}%；Z/C 上屏不透明度 {l.TopOpacity * 100f:F0}%。Ctrl+C 复制布局，Ctrl+V 粘贴布局；再按 F12 保存绑定，Esc 取消。", -1);
    }

    private static void RefreshOverlayDisplayOptions()
    {
        _renderer?.SetDisplayOptions(GetEffectiveSizing(), GetViewOptions());
    }

    private static void MigrateLegacyUserData(string dataFolder, string userFolder)
    {
        try
        {
            CopyDirectoryIfMissing(Path.Combine(dataFolder, "saves"), Path.Combine(userFolder, "saves"));
            CopyFileIfMissing(Path.Combine(dataFolder, "cheats", "custom.txt"), Path.Combine(userFolder, "cheats", "custom.txt"));
            CopyFileIfMissing(Path.Combine(dataFolder, "overlay_layouts.txt"), Path.Combine(userFolder, "overlay_layouts.txt"));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[USER] legacy data migration skipped: {ex.Message}");
        }
    }

    private static void CopyFileIfMissing(string src, string dst)
    {
        if (!File.Exists(src) || File.Exists(dst)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Copy(src, dst, overwrite: false);
    }

    private static void CopyDirectoryIfMissing(string srcDir, string dstDir)
    {
        if (!Directory.Exists(srcDir) || Directory.Exists(dstDir)) return;
        Directory.CreateDirectory(dstDir);
        foreach (string dir in Directory.GetDirectories(srcDir, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(dstDir, Path.GetRelativePath(srcDir, dir)));
        }
        foreach (string file in Directory.GetFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            string dstFile = Path.Combine(dstDir, Path.GetRelativePath(srcDir, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
            File.Copy(file, dstFile, overwrite: false);
        }
    }

    private static string ReadDefaultOverlayLayouts()
    {
        try
        {
            string userPath = Path.Combine(_userFolder, "overlay_layouts.txt");
            if (File.Exists(userPath)) return File.ReadAllText(userPath);
            string path = Path.Combine(_dataFolder, "overlay_layouts.txt");
            return File.Exists(path) ? File.ReadAllText(path) : "";
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[OVERLAY] read default overlay layouts failed: {ex.Message}");
            return "";
        }
    }

    private static void BeginOverlayLayoutEditor()
    {
        if (_renderer is null || !_emulationStarted)
        {
            return;
        }
        if (!_settings.PipPreferOutside)
        {
            ShowOverlayToast("warning", "请先开启「叠加视口位置优化」，再使用 F12 编辑叠加布局。");
            return;
        }
        if (GetEffectiveSizing() != ScreenSizing.CornerOverlay)
        {
            ShowOverlayToast("warning", "下屏聚焦布局仅在「画中画叠加」且未交换主副屏时可用。");
            return;
        }
        if (!_renderer.TryGetOverlayEditorLayout(out OverlayLayout layout))
        {
            ShowOverlayToast("warning", "当前窗口还没有可编辑的画面。");
            return;
        }
        s_overlayEditorLayout = OverlayLayoutStore.Normalize(layout);
        _renderer.CancelOverlayScreenshot();
        s_overlayEditorActive = true;
        s_overlayEditorTopTarget = false;
        s_overlayEditorDragMode = 0;
        RefreshOverlayDisplayOptions();
        ShowOverlayEditorHint();
        GameLogger.Info("OVERLAY", $"开始编辑叠加窗口布局 x={s_overlayEditorLayout.X:F3} y={s_overlayEditorLayout.Y:F3} w={s_overlayEditorLayout.Width:F3} h={s_overlayEditorLayout.Height:F3} bottomOpacity={s_overlayEditorLayout.BottomOpacity:F2} topOpacity={s_overlayEditorLayout.TopOpacity:F2} topX={s_overlayEditorLayout.TopX:F3} topY={s_overlayEditorLayout.TopY:F3} topW={s_overlayEditorLayout.TopWidth:F3} topH={s_overlayEditorLayout.TopHeight:F3}");
    }

    private static void CommitOverlayLayoutEditor()
    {
        if (!s_overlayEditorActive)
        {
            return;
        }
        _renderer?.CancelOverlayScreenshot();
        Screenshot? shot = _renderer?.TakeScreenshot();
        byte[] fingerprint = shot is null ? [] : OverlayFingerprint.Compute(shot);
        if (fingerprint.Length == 0)
        {
            ShowOverlayEditorHint("暂时无法读取当前画面（修改仍保留），请稍后再按 F12。");
            return;
        }
        bool added = s_overlayLayouts.Upsert(fingerprint, s_overlayEditorLayout);
        _settings.OverlayLayouts = s_overlayLayouts.Serialize();
        string? saveError = null;
        try
        {
            _settings.Save(_settingsPath, _defaultSettings);
        }
        catch (Exception ex)
        {
            saveError = ex.Message;
            GameLogger.Error("OVERLAY", "保存下屏布局失败", ex);
        }
        s_overlayActivePreset = s_overlayLayouts.FindBest(fingerprint, out double error);
        s_overlayEditorActive = false;
        s_overlayEditorTopTarget = false;
        s_overlayEditorDragMode = 0;
        RefreshOverlayDisplayOptions();
        string message = added
            ? $"已绑定当前下屏画面（共 {s_overlayLayouts.Presets.Count} 个布局）。游戏画面匹配时自动应用，离开该画面后自动还原。"
            : $"已更新当前下屏画面的布局（共 {s_overlayLayouts.Presets.Count} 个布局）。";
        if (saveError is null)
        {
            ShowOverlayToast("info", message);
        }
        else
        {
            ShowOverlayToast("warning", $"{message} 但保存 settings.ini 失败：{saveError}", -1);
        }
        GameLogger.Info("OVERLAY", $"保存下屏布局: {(added ? "新增" : "更新")} count={s_overlayLayouts.Presets.Count} matchError={error:F2}");
    }

    private static void CancelOverlayLayoutEditor()
    {
        if (!s_overlayEditorActive)
        {
            return;
        }
        s_overlayEditorActive = false;
        s_overlayEditorTopTarget = false;
        s_overlayEditorDragMode = 0;
        RefreshOverlayDisplayOptions();
        ShowOverlayToast("info", "已取消下屏聚焦布局编辑。");
        GameLogger.Info("OVERLAY", "取消编辑下屏布局");
    }

    private static bool AdjustOverlayEditor(float dx, float dy, float dw, float dh, float dBottomOpacity, float dTopOpacity)
    {
        if (!s_overlayEditorActive)
        {
            return false;
        }
        var l = s_overlayEditorLayout;
        var updated = l with
        {
            BottomOpacity = l.BottomOpacity + dBottomOpacity,
            TopOpacity = l.TopOpacity + dTopOpacity,
        };
        updated = s_overlayEditorTopTarget
            ? updated with
            {
                TopX = l.TopX + dx,
                TopY = l.TopY + dy,
                TopWidth = l.TopWidth + dw,
                TopHeight = l.TopHeight + dh,
            }
            : updated with
            {
                X = l.X + dx,
                Y = l.Y + dy,
                Width = l.Width + dw,
                Height = l.Height + dh,
            };
        updated = OverlayLayoutStore.Normalize(updated);
        if (updated == l)
        {
            return false;
        }
        s_overlayEditorLayout = updated;
        RefreshOverlayDisplayOptions();
        return true;
    }

    private static bool TryGetOverlayNormalizedPoint(float windowX, float windowY, out float nx, out float ny, bool clamp = false)
    {
        (nx, ny) = (0f, 0f);
        if (_renderer is null || _sdlWindow == 0 || _width <= 0 || _height <= 0)
        {
            return false;
        }
        Sdl3Native.SDL_GetWindowSize(_sdlWindow, out int logicalW, out int logicalH);
        if (logicalW <= 0 || logicalH <= 0)
        {
            return false;
        }
        float px = windowX * _width / logicalW;
        float py = windowY * _height / logicalH;
        return _renderer.TryMapOverlayWindowPoint(px, py, out nx, out ny, clamp);
    }

    private static void CopyOverlayEditorLayout()
    {
        if (!s_overlayEditorActive)
        {
            return;
        }
        try
        {
            string text = OverlayLayoutStore.SerializeClipboard(s_overlayEditorLayout);
            if (Sdl3Native.SDL_SetClipboardText(text))
            {
                ShowOverlayEditorHint("已复制当前叠加布局（尚未保存）。");
                GameLogger.Info("OVERLAY", "复制叠加布局到剪贴板");
            }
            else
            {
                ShowOverlayEditorHint($"复制布局失败：{Sdl3Native.GetErrorString()}");
            }
        }
        catch (Exception ex)
        {
            GameLogger.Error("OVERLAY", "复制叠加布局失败", ex);
            ShowOverlayEditorHint("复制布局失败，请查看日志。");
        }
    }

    private static void PasteOverlayEditorLayout()
    {
        if (!s_overlayEditorActive)
        {
            return;
        }
        try
        {
            string text = Sdl3Native.GetClipboardText();
            if (!OverlayLayoutStore.TryParseClipboard(text, out OverlayLayout layout))
            {
                ShowOverlayEditorHint("剪贴板为空或不是有效的 MM3 叠加布局。");
                return;
            }
            if (layout == s_overlayEditorLayout)
            {
                ShowOverlayEditorHint("剪贴板中的叠加布局与当前布局相同。");
                return;
            }
            s_overlayEditorLayout = layout;
            s_overlayEditorDragMode = 0;
            RefreshOverlayDisplayOptions();
            ShowOverlayEditorHint("已从剪贴板粘贴布局（尚未保存，按 F12 绑定当前画面）。");
            GameLogger.Info("OVERLAY", $"粘贴叠加布局 x={layout.X:F3} y={layout.Y:F3} w={layout.Width:F3} h={layout.Height:F3} bottomOpacity={layout.BottomOpacity:F2} topOpacity={layout.TopOpacity:F2} topX={layout.TopX:F3} topY={layout.TopY:F3} topW={layout.TopWidth:F3} topH={layout.TopHeight:F3}");
        }
        catch (Exception ex)
        {
            GameLogger.Error("OVERLAY", "粘贴叠加布局失败", ex);
            ShowOverlayEditorHint("粘贴布局失败，请查看日志。");
        }
    }

    private static bool TryHandleOverlayEditorEvent(uint type, byte* ev)
    {
        if (type == Sdl3Native.SDL_EVENT_KEY_DOWN && _emulationStarted)
        {
            int scancode = *(int*)(ev + SdlKeyboardScancodeOffset);
            bool isRepeat = ev[SdlKeyboardRepeatOffset] != 0;
            if (!s_overlayEditorActive)
            {
                bool ctrlEarly = (*(ushort*)(ev + SdlKeyboardModOffset) & Sdl3Native.SDL_KMOD_CTRL) != 0;
                if (!isRepeat && ctrlEarly && scancode == SdlScancodeF9)
                {
                    Experimental.SubscreenPromptDump.Request();
                    return true;
                }
                // F12 必须能在游戏内菜单打开时进入编辑器：这样保存的才是该菜单画面的指纹。
                if (!isRepeat && scancode == SdlScancodeF12)
                {
                    BeginOverlayLayoutEditor();
                    return true;
                }
                return false;
            }
            bool ctrl = (*(ushort*)(ev + SdlKeyboardModOffset) & Sdl3Native.SDL_KMOD_CTRL) != 0;
            if (!isRepeat && ctrl && scancode == SdlScancodeC)
            {
                CopyOverlayEditorLayout();
                return true;
            }
            if (!isRepeat && ctrl && scancode == SdlScancodeV)
            {
                PasteOverlayEditorLayout();
                return true;
            }
            if (!isRepeat && scancode == SdlScancodeF12)
            {
                CommitOverlayLayoutEditor();
                return true;
            }
            if (!isRepeat && scancode == SdlScancodeEscape)
            {
                CancelOverlayLayoutEditor();
                return true;
            }
            if (!isRepeat && scancode == SdlScancodeTab)
            {
                s_overlayEditorTopTarget = !s_overlayEditorTopTarget;
                ShowOverlayEditorHint();
                return true;
            }
            bool adjusted = false;
            switch (scancode)
            {
                case SdlScancodeQ: adjusted = AdjustOverlayEditor(0, 0, 0, 0, -0.05f, 0); break;
                case SdlScancodeE: adjusted = AdjustOverlayEditor(0, 0, 0, 0, 0.05f, 0); break;
                case SdlScancodeZ: adjusted = AdjustOverlayEditor(0, 0, 0, 0, 0, -0.05f); break;
                case SdlScancodeC: adjusted = AdjustOverlayEditor(0, 0, 0, 0, 0, 0.05f); break;
                case SdlScancodeLeft: adjusted = AdjustOverlayEditor(-0.005f, 0, 0, 0, 0, 0); break;
                case SdlScancodeRight: adjusted = AdjustOverlayEditor(0.005f, 0, 0, 0, 0, 0); break;
                case SdlScancodeUp: adjusted = AdjustOverlayEditor(0, -0.005f, 0, 0, 0, 0); break;
                case SdlScancodeDown: adjusted = AdjustOverlayEditor(0, 0.005f, 0, 0, 0, 0); break;
            }
            if (adjusted)
            {
                ShowOverlayEditorHint();
            }
            return true;
        }
        if (!s_overlayEditorActive)
        {
            return false;
        }
        if (type == Sdl3Native.SDL_EVENT_MOUSE_BUTTON_DOWN)
        {
            byte button = ev[SdlMouseButtonOffset];
            float mx = *(float*)(ev + SdlMouseXOffset);
            float my = *(float*)(ev + SdlMouseYOffset);
            if ((button == 1 || button == 3) && TryGetOverlayNormalizedPoint(mx, my, out float nx, out float ny))
            {
                s_overlayEditorDragMode = button == 3 ? 2 : 1;
                s_overlayEditorDragStartX = nx;
                s_overlayEditorDragStartY = ny;
                s_overlayEditorDragStartLayout = s_overlayEditorLayout;
            }
            return true;
        }
        if (type == Sdl3Native.SDL_EVENT_MOUSE_MOTION && s_overlayEditorDragMode != 0)
        {
            float mx = *(float*)(ev + SdlMouseXOffset);
            float my = *(float*)(ev + SdlMouseYOffset);
            // 拖出游戏画面时按边界钳制，避免指针越界后坐标突然跳回 0 造成下屏瞬移或缩成最小尺寸。
            TryGetOverlayNormalizedPoint(mx, my, out float nx, out float ny, clamp: true);
            float dx = nx - s_overlayEditorDragStartX;
            float dy = ny - s_overlayEditorDragStartY;
            var start = s_overlayEditorDragStartLayout;
            if (s_overlayEditorDragMode == 1)
            {
                s_overlayEditorLayout = OverlayLayoutStore.Normalize(s_overlayEditorTopTarget
                    ? start with { TopX = start.TopX + dx, TopY = start.TopY + dy }
                    : start with { X = start.X + dx, Y = start.Y + dy });
            }
            else
            {
                // 等比缩放：以左上角为锚点，取相对变化更大的轴作为统一缩放系数，
                // 再按画面边界和最小尺寸限制比例，避免归一化各自截断后把宽高比拉歪。
                float baseW = s_overlayEditorTopTarget ? start.TopWidth : start.Width;
                float baseH = s_overlayEditorTopTarget ? start.TopHeight : start.Height;
                float startX = s_overlayEditorTopTarget ? start.TopX : start.X;
                float startY = s_overlayEditorTopTarget ? start.TopY : start.Y;
                float scaleX = (baseW + dx) / baseW;
                float scaleY = (baseH + dy) / baseH;
                float scale = MathF.Abs(scaleX - 1f) >= MathF.Abs(scaleY - 1f) ? scaleX : scaleY;
                float minScale = MathF.Max(0.03f / baseW, 0.03f / baseH);
                float maxScale = MathF.Min((1f - startX) / baseW, (1f - startY) / baseH);
                scale = Math.Clamp(scale, minScale, MathF.Max(minScale, maxScale));
                s_overlayEditorLayout = OverlayLayoutStore.Normalize(s_overlayEditorTopTarget
                    ? start with
                    {
                        TopWidth = start.TopWidth * scale,
                        TopHeight = start.TopHeight * scale,
                    }
                    : start with
                    {
                        Width = start.Width * scale,
                        Height = start.Height * scale,
                    });
            }
            RefreshOverlayDisplayOptions();
            return true;
        }
        if (type == Sdl3Native.SDL_EVENT_MOUSE_BUTTON_UP)
        {
            byte button = ev[SdlMouseButtonOffset];
            if ((s_overlayEditorDragMode == 1 && button == 1) || (s_overlayEditorDragMode == 2 && button == 3))
            {
                s_overlayEditorDragMode = 0;
                ShowOverlayEditorHint();
            }
            return true;
        }
        // 编辑期间吞掉滚轮等鼠标事件，避免误触下屏触摸。
        return type >= 0x400u && type < 0x500u;
    }

    /// <summary>检查下屏指纹；命中已录制的布局时立即应用，离开该画面后恢复普通 PiP。</summary>
    private static void UpdateOverlayLayoutDetection()
    {
        if (_renderer is null)
        {
            return;
        }
        if (!_settings.PipPreferOutside)
        {
            if (s_overlayActivePreset != -1 || s_overlayEditorActive || s_overlayEditorTopTarget || s_overlayEditorDragMode != 0)
            {
                ResetOverlayOptimizationState();
            }
            return;
        }
        if (!OverlayLayoutPolicy.ShouldDetect(
                _settings.PipPreferOutside, _uiReady, _emulationStarted, _paused, s_overlayEditorActive))
        {
            _renderer.CancelOverlayScreenshot();
            return;
        }
        if (s_overlayLayouts.Presets.Count == 0)
        {
            _renderer.CancelOverlayScreenshot();
            s_overlayActivePreset = -1;
            return;
        }
        if (GetEffectiveSizing() != ScreenSizing.CornerOverlay)
        {
            _renderer.CancelOverlayScreenshot();
            s_overlayActivePreset = -1;
            return;
        }
        long now = Stopwatch.GetTimestamp();
        Screenshot? shot = _renderer.ConsumeOverlayScreenshot();
        if (now >= s_overlayNextDetectTicks)
        {
            // 截图请求仍按较短的固定间隔节流：持续每帧回读缓存内存会让 120Hz 呈现掉帧。
            // 截好即在新结果到达的下一轮循环立即比对，不再累计命中/丢失次数，也不需要等下一次采样。
            s_overlayNextDetectTicks = now + OverlayDetectIntervalTicks;
            _renderer.RequestOverlayScreenshot();
        }
        if (shot is null)
        {
            return;
        }
        byte[] fingerprint = OverlayFingerprint.Compute(shot);
        int best = s_overlayLayouts.FindBest(fingerprint, out double error);
        int next = best >= 0 && error <= OverlayLayoutStore.MatchThreshold ? best : -1;
        if (next == s_overlayActivePreset)
        {
            s_overlayPendingPreset = -1;
            s_overlayPendingCount = 0;
            return;
        }
        // 连续 2 次采样一致才真正切换布局，避免过场/渐变帧瞬时误匹配或短暂掉回普通 PiP 导致下屏抖动。
        if (next != s_overlayPendingPreset)
        {
            s_overlayPendingPreset = next;
            s_overlayPendingCount = 1;
            return;
        }
        s_overlayPendingCount++;
        if (s_overlayPendingCount < 2)
        {
            return;
        }
        s_overlayPendingPreset = -1;
        s_overlayPendingCount = 0;
        int previous = s_overlayActivePreset;
        s_overlayActivePreset = next;
        if (next >= 0)
        {
            GameLogger.Info("OVERLAY", previous >= 0
                ? $"布局切换 #{previous + 1}→#{next + 1}/{s_overlayLayouts.Presets.Count} error={error:F2}"
                : $"命中布局 #{next + 1}/{s_overlayLayouts.Presets.Count} error={error:F2}");
        }
        else if (previous >= 0)
        {
            GameLogger.Info("OVERLAY", $"离开布局 #{previous + 1}，恢复普通 PiP error={error:F2}");
        }
        RefreshOverlayDisplayOptions();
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

                // F9:一键性能录制开关。SDL_KeyboardEvent 布局:type@0, timestamp@8, windowID@16,
                // which@20, scancode@24(int32), key@28, mod@32, raw@34, down@36, repeat@37。
                // 只处理非 repeat 的 KEY_DOWN(长按不会反复切换),菜单打开时不抢键。
                if (type == Sdl3Native.SDL_EVENT_KEY_DOWN && _emulationStarted && !UiBridge.mm3_ui_is_menu_open())
                {
                    int scancode = *(int*)(ev + SdlKeyboardScancodeOffset);
                    bool isRepeat = ev[SdlKeyboardRepeatOffset] != 0;
                    if (!isRepeat && scancode == SdlScancodeF9)
                    {
                        PerfRecorder.Toggle();
                    }
                }

                // F9: 调试用按需导出当前最终帧(仅当设置了 MM3_GX_DUMP_PRESENTS 时启用)。
                // 注意：F8 已被 UI 的 SlotLoad 占用，调试截图改用 F9 避免触发读档。
                if (type == Sdl3Native.SDL_EVENT_KEY_DOWN && s_presentDumpDir is not null)
                {
                    int scancode = *(int*)(ev + 24);
                    bool isRepeat = ev[37] != 0;
                    if (!isRepeat && scancode == 66)
                    {
                        s_presentDumpHotkeyRequested = true;
                        continue;
                    }
                }

                // 叠加视口下屏布局编辑器（F12）优先于原生 UI 与游戏触摸。
                if (CustomScreenLayoutEditor.IsActive)
                {
                    Sdl3Native.SDL_GetWindowSize(_sdlWindow, out int cslLogW, out int cslLogH);
                    if (CustomScreenLayoutEditor.TryHandleEvent(type, ev, _width, _height, cslLogW, cslLogH))
                        continue;
                }
                if (TryHandleOverlayEditorEvent(type, ev))
                {
                    continue;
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
                    byte button = ev[SdlMouseButtonOffset];
                    float mx = *(float*)(ev + SdlMouseXOffset);
                    float my = *(float*)(ev + SdlMouseYOffset);
                    if (button == 1)
                    {
                        _mouseDown = true;
                        HandleTouchAtWindowPoint(mx, my, true);
                    }
                }
                else if (type == Sdl3Native.SDL_EVENT_MOUSE_MOTION && _mouseDown)
                {
                    float mx = *(float*)(ev + SdlMouseXOffset);
                    float my = *(float*)(ev + SdlMouseYOffset);
                    HandleTouchAtWindowPoint(mx, my);
                }
                else if (type == Sdl3Native.SDL_EVENT_MOUSE_BUTTON_UP)
                {
                    byte button = ev[SdlMouseButtonOffset];
                    if (button == 1)
                    {
                        _mouseDown = false;
                        TouchScreen.Release();
                    }
                }
            }
        }
    }

    private static nint FirstGamepad()
    {
        uint* pads = Sdl3Native.SDL_GetGamepads(out int count);
        if (pads == null) return 0;
        uint id = count > 0 ? pads[0] : 0;
        Sdl3Native.SDL_free(pads);
        if (id == 0) return 0;
        nint pad = Sdl3Native.SDL_GetGamepadFromID(id);
        return pad != 0 ? pad : Sdl3Native.SDL_OpenGamepad(id);
    }

    private static bool PadDown(int binding, bool held = false)
    {
        if (_activeGamepad == 0 || binding == 0) return false;
        int kind = (binding >> 16) & 0xFF;
        int index = binding & 0xFF;
        if (kind == 1) return Sdl3Native.SDL_GetGamepadButton(_activeGamepad, index);
        if (kind != 2) return false;
        int value = Sdl3Native.SDL_GetGamepadAxis(_activeGamepad, index);
        if ((binding & 0x100) == 0) value = -value;
        // 摇杆回落到较低阈值后才允许再次触发，防止临界值抖动造成重复读写。
        return value >= (held ? 12000 : 16384);
    }

    private static void PollSlot(ControlSlot slot, Mm3Action action, ref bool held,
        byte* keys, int numKeys, bool enabled)
    {
        int sc = _settings.KeyScancodes[(int)slot];
        int pad = _settings.PadBindings[(int)slot];
        // 开发模式默认与读档共用 F8。键盘和手柄分开判断，避免一次输入同时读档。
        int dev = (int)ControlSlot.DeveloperTools;
        bool down = (sc > 0 && sc < numKeys && keys[sc] != 0 && (!s_developerTools || sc != _settings.KeyScancodes[dev]))
            || ((!s_developerTools || pad != _settings.PadBindings[dev]) && PadDown(pad, held));
        if (enabled && down && !held)
            s_actionQueue.Enqueue((action, 0, null));
        held = down;
    }

    private static bool s_releaseDialogButtons;

    private static void PollSdlInputs()
    {
        byte* keys = Sdl3Native.SDL_GetKeyboardState(out int numKeys);
        if (keys == null) return;
        if (s_overlayEditorActive)
        {
            _fastForwarding = false;
            _prevFfKey = false;
            Video.SetSpeedMultiplier(1.0f);
            Keypad.Pressed = Buttons.None;
            return;
        }

        int fsScancode = _settings.KeyScancodes[(int)ControlSlot.Fullscreen];
        bool fsDown = fsScancode > 0 && fsScancode < numKeys && keys[fsScancode] != 0;
        if (fsDown && !_prevFullscreenKey && !UiBridge.mm3_ui_is_menu_open())
        {
            s_actionQueue.Enqueue((Mm3Action.ToggleFullscreen, 0, null));
        }
        _prevFullscreenKey = fsDown;

        bool gameDialogOpen = GameDialogs.CapturesInput;
        s_releaseDialogButtons |= gameDialogOpen;
        bool menuOpen = gameDialogOpen || UiBridge.mm3_ui_is_menu_open();
        bool f2Down = Sdl3Native.SDL_SCANCODE_F2 < numKeys && keys[Sdl3Native.SDL_SCANCODE_F2] != 0;
        if (f2Down && !_prevF2Key && !menuOpen && !RoguelikeRuntime.IsDedicatedSaveSession)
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

        _activeGamepad = FirstGamepad();
        // 肉鸽模式下：手柄 Select / 键盘 F2 快速切换外部 UI 与原生游戏；UI 打开且处于主视图时支持手柄方向键/A/B/X 与键盘方向键/Enter/Esc 导航。
        if (RoguelikeRuntime.IsDedicatedSaveSession && !IsInBattle() && !RoguelikeRuntime.IsAutoBootActive)
        {
            const int scRight = 79;
            const int scLeft = 80;
            const int scDown = 81;
            const int scUp = 82;
            const int scReturn = 40;
            const int scEscape = 41;
            bool SlotKeyDown(ControlSlot slot)
            {
                int sc = _settings.KeyScancodes[(int)slot];
                return sc > 0 && sc < numKeys && keys[sc] != 0;
            }
            short rogueLx = _activeGamepad != 0 ? Sdl3Native.SDL_GetGamepadAxis(_activeGamepad, 0) : (short)0;
            short rogueLy = _activeGamepad != 0 ? Sdl3Native.SDL_GetGamepadAxis(_activeGamepad, 1) : (short)0;
            bool selectPad = _activeGamepad != 0 && PadDown(_settings.PadBindings[(int)ControlSlot.Select]);
            bool toggleDown = f2Down || selectPad;
            if (toggleDown && !_prevRogueToggleHeld && _emulationStarted &&
                RoguelikeRuntime.CurrentPhase is not (MetalMax3.Roguelike.RogueRunPhase.ResumePrompt or MetalMax3.Roguelike.RogueRunPhase.StarterSelect))
            {
                RoguelikeRuntime.HandleCommand(
                    RoguelikeRuntime.IsOverlayOpen ? "orig_close" : "orig_open",
                    _emulationStarted, IsInBattle());
            }
            _prevRogueToggleHeld = toggleDown;

            if (RoguelikeRuntime.IsOverlayOpen && RoguelikeRuntime.IsMainGameViewActive)
            {
                int navDx = 0, navDy = 0;
                bool navLeft = (_activeGamepad != 0 && PadDown(_settings.PadBindings[(int)ControlSlot.Left])) ||
                    SlotKeyDown(ControlSlot.Left) || (scLeft < numKeys && keys[scLeft] != 0) ||
                    (_activeGamepad != 0 && rogueLx <= -16384);
                bool navRight = (_activeGamepad != 0 && PadDown(_settings.PadBindings[(int)ControlSlot.Right])) ||
                    SlotKeyDown(ControlSlot.Right) || (scRight < numKeys && keys[scRight] != 0) ||
                    (_activeGamepad != 0 && rogueLx >= 16384);
                bool navUp = (_activeGamepad != 0 && PadDown(_settings.PadBindings[(int)ControlSlot.Up])) ||
                    SlotKeyDown(ControlSlot.Up) || (scUp < numKeys && keys[scUp] != 0) ||
                    (_activeGamepad != 0 && rogueLy <= -16384);
                bool navDown = (_activeGamepad != 0 && PadDown(_settings.PadBindings[(int)ControlSlot.Down])) ||
                    SlotKeyDown(ControlSlot.Down) || (scDown < numKeys && keys[scDown] != 0) ||
                    (_activeGamepad != 0 && rogueLy >= 16384);
                if (navLeft) navDx = -1;
                else if (navRight) navDx = 1;
                if (navUp) navDy = -1;
                else if (navDown) navDy = 1;
                int navCode = (navDx + 1) * 3 + (navDy + 1);
                if (navCode != _prevRogueNavCode && navCode != 4)
                    RoguelikeRuntime.NavigateGrid(navDx, navDy);
                _prevRogueNavCode = navCode;

                bool confirmDown = (_activeGamepad != 0 && PadDown(_settings.PadBindings[(int)ControlSlot.A])) ||
                                   SlotKeyDown(ControlSlot.A) ||
                                   (scReturn < numKeys && keys[scReturn] != 0);
                if (confirmDown && !_prevRogueConfirmHeld)
                {
                    string? cmd = RoguelikeRuntime.GetFocusedCommand();
                    if (!string.IsNullOrEmpty(cmd))
                        s_actionQueue.Enqueue((Mm3Action.Roguelike, 0, cmd));
                }
                _prevRogueConfirmHeld = confirmDown;

                bool cancelDown = (_activeGamepad != 0 && PadDown(_settings.PadBindings[(int)ControlSlot.B])) ||
                                  SlotKeyDown(ControlSlot.B) ||
                                  (scEscape < numKeys && keys[scEscape] != 0);
                if (cancelDown && !_prevRogueCancelHeld && _emulationStarted &&
                    RoguelikeRuntime.CurrentPhase is not (MetalMax3.Roguelike.RogueRunPhase.ResumePrompt or MetalMax3.Roguelike.RogueRunPhase.StarterSelect))
                {
                    RoguelikeRuntime.HandleCommand("orig_close", _emulationStarted, IsInBattle());
                }
                _prevRogueCancelHeld = cancelDown;

                bool menuBtnDown = (_activeGamepad != 0 && PadDown(_settings.PadBindings[(int)ControlSlot.X])) ||
                                   SlotKeyDown(ControlSlot.X);
                if (menuBtnDown && !_prevRogueMenuHeld && _emulationStarted)
                    s_actionQueue.Enqueue((Mm3Action.Roguelike, 0, "orig_native_menu"));
                _prevRogueMenuHeld = menuBtnDown;

                bool shopView = RoguelikeRuntime.IsShopView;
                bool starterView = !RoguelikeRuntime.StarterApplied &&
                    RoguelikeRuntime.CurrentPhase is MetalMax3.Roguelike.RogueRunPhase.StarterSelect or MetalMax3.Roguelike.RogueRunPhase.Hub;
                bool hubMapView = RoguelikeRuntime.StarterApplied &&
                    RoguelikeRuntime.CurrentPhase == MetalMax3.Roguelike.RogueRunPhase.Hub && !shopView;
                bool lrLDown = (shopView || starterView || hubMapView) && (SlotKeyDown(ControlSlot.L) ||
                    (_activeGamepad != 0 && PadDown(_settings.PadBindings[(int)ControlSlot.L])));
                bool lrRDown = (shopView || starterView || hubMapView) && (SlotKeyDown(ControlSlot.R) ||
                    (_activeGamepad != 0 && PadDown(_settings.PadBindings[(int)ControlSlot.R])));
                if (lrLDown && !_prevRogueLHeld && _emulationStarted)
                    s_actionQueue.Enqueue((Mm3Action.Roguelike, 0,
                        shopView ? "orig_shop_tab_step:-1" : starterView ? "orig_diff_step:-1" : "orig_map_pan:-1"));
                if (lrRDown && !_prevRogueRHeld && _emulationStarted)
                    s_actionQueue.Enqueue((Mm3Action.Roguelike, 0,
                        shopView ? "orig_shop_tab_step:1" : starterView ? "orig_diff_step:1" : "orig_map_pan:1"));
                _prevRogueLHeld = lrLDown;
                _prevRogueRHeld = lrRDown;

                bool townShop = RoguelikeRuntime.CurrentPhase == MetalMax3.Roguelike.RogueRunPhase.TownShop;
                bool yDown = townShop && (SlotKeyDown(ControlSlot.Y) ||
                    (_activeGamepad != 0 && PadDown(_settings.PadBindings[(int)ControlSlot.Y])));
                if (yDown && !_prevRogueYHeld && _emulationStarted)
                    s_actionQueue.Enqueue((Mm3Action.Roguelike, 0, "orig_leave_town"));
                _prevRogueYHeld = yDown;
            }
            else
            {
                _prevRogueNavCode = 4;
                _prevRogueConfirmHeld = false;
                _prevRogueCancelHeld = false;
                _prevRogueMenuHeld = false;
                _prevRogueLHeld = false;
                _prevRogueRHeld = false;
                _prevRogueYHeld = false;
            }
        }
        else
        {
            _prevRogueToggleHeld = false;
            _prevRogueNavCode = 4;
            _prevRogueConfirmHeld = false;
            _prevRogueCancelHeld = false;
            _prevRogueMenuHeld = false;
            _prevRogueLHeld = false;
            _prevRogueRHeld = false;
            _prevRogueYHeld = false;
        }
        // 菜单内仍跟踪按住状态，避免关菜单时误存档或读档；联机期间全面禁用即时存档热键。
        bool allowSlots = _emulationStarted && !menuOpen && !WanMultiplayer.IsActive;
        PollSlot(ControlSlot.SlotSave, Mm3Action.SaveSlot, ref _saveHeld, keys, numKeys, allowSlots);
        PollSlot(ControlSlot.SlotPrev, Mm3Action.PrevSlot, ref _prevSlotHeld, keys, numKeys, allowSlots);
        PollSlot(ControlSlot.SlotNext, Mm3Action.NextSlot, ref _nextSlotHeld, keys, numKeys, allowSlots);
        PollSlot(ControlSlot.SlotLoad, Mm3Action.LoadSlot, ref _loadHeld, keys, numKeys, allowSlots || (_emulationStarted && gameDialogOpen && !WanMultiplayer.IsActive));

        if (WanNativeBattleDriver.ConsumeJustDisarmed())
        {
            s_releaseDialogButtons = true;
        }
        if (WanNativeBattleDriver.ShouldBlockUserInput)
        {
            _fastForwarding = false;
            _prevFfKey = false;
            Video.SetSpeedMultiplier(1.0f);
            Keypad.Pressed = Buttons.None;
            TouchScreen.Release();
            return;
        }

        if (!_emulationStarted || (menuOpen && !gameDialogOpen && UiBridge.mm3_ui_is_system_menu_open()))
        {
            _fastForwarding = false;
            _prevFfKey = false;
            Video.SetSpeedMultiplier(1.0f);
            Keypad.Pressed = _emulationStarted && RoguelikeRuntime.IsAutoBootActive
                ? RoguelikeRuntime.GetSyntheticButtons()
                : Buttons.None;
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

        if (_activeGamepad != 0)
        {
            for (int i = 0; i < 12; i++)
            {
                if (RoguelikeRuntime.IsDedicatedSaveSession && i == (int)ControlSlot.Select)
                    continue;
                if (PadDown(_settings.PadBindings[i]))
                    state |= HostSettings.ButtonForSlot(i);
            }
            // Left thumbstick convenience fallback for D-pad
            short lx = Sdl3Native.SDL_GetGamepadAxis(_activeGamepad, 0);
            short ly = Sdl3Native.SDL_GetGamepadAxis(_activeGamepad, 1);
            if (lx < -16384) state |= Buttons.Left;
            if (lx > 16384) state |= Buttons.Right;
            if (ly < -16384) state |= Buttons.Up;
            if (ly > 16384) state |= Buttons.Down;

            ffActive |= PadDown(_settings.PadBindings[(int)ControlSlot.FastForward]);
        }

        if (s_autopressSequence is null && GameDialogs.RouteButtons(state,
                suspended: gameDialogOpen && UiBridge.mm3_ui_is_system_menu_open()))
        {
            Keypad.Pressed = Buttons.None;
            return;
        }
        if (WanMultiplayer.IsActive)
        {
            _fastForwarding = false;
            _prevFfKey = false;
            Video.SetSpeedMultiplier(1.0f);
        }
        else
        {
            if (ffActive && !_prevFfKey)
            {
                _fastForwarding = !_fastForwarding;
            }
            _prevFfKey = ffActive;
            Video.SetSpeedMultiplier(_fastForwarding ? _settings.GetFastForwardMultiplier() : 1.0f);
        }
        if (s_autopressSequence is not null)
        {
            // 无人守测试:MM3_AUTOPRESS 脚本接管按键,不要被真实键盘的“全松开”覆盖。
            return;
        }

        if (s_releaseDialogButtons)
        {
            const Buttons dialogButtons = Buttons.A | Buttons.B | Buttons.X | Buttons.Y | Buttons.Up | Buttons.Down | Buttons.Left | Buttons.Right | Buttons.L | Buttons.R;
            s_releaseDialogButtons = (state & dialogButtons) != 0;
            state &= ~dialogButtons;
        }
        Keypad.Pressed = (s_autoNewGame ? s_autoPressed : state)
            | RoguelikeRuntime.GetSyntheticButtons();
    }

    private static void HandleTouchAtWindowPoint(float windowX, float windowY, bool initial = false)
    {
        if (_renderer is null || !_emulationStarted) return;
        if (WanNativeBattleDriver.ShouldBlockUserInput)
        {
            _mouseDown = false;
            TouchScreen.Release();
            return;
        }
        if (!Sdl3Native.SDL_GetWindowSize(_sdlWindow, out int logW, out int logH) || logW <= 0 || logH <= 0)
        {
            logW = _width;
            logH = _height;
        }
        float px = windowX * (_width / (float)logW);
        float py = windowY * (_height / (float)logH);
        if (_renderer.TryFindPixel(px, py, _width, _height, out int x, out int y))
        {
            if (initial && (MetalMax3.Experimental.ScrapTransfer.Click(x, y) || MetalMax3.Experimental.SoldierTrial.Click(x, y)))
            {
                _mouseDown = false;
                TouchScreen.Release();
                return;
            }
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
        Interlocked.Add(ref s_audioSamples, samples.Length);
        long energy = 0;
        foreach (short sample in samples)
        {
            energy += Math.Abs((int)sample);
        }

        Interlocked.Add(ref s_audioEnergy, energy);
        _audioOut?.Write(samples);
    }

    private static long s_audioSamples;
    private static long s_audioEnergy;

    private sealed class SdlAudioOut : IDisposable
    {
        private static readonly bool PrebufferEnabled = Environment.GetEnvironmentVariable("MM3_AUDIO_PREBUFFER") != "0";
        private const int PrebufferBytes = 8192;
        private const int RecoverySilenceBytes = 6144;
        private const int MaxQueuedBytes = 32768;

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
                if (PrebufferEnabled)
                {
                    byte* silence = stackalloc byte[PrebufferBytes];
                    new Span<byte>(silence, PrebufferBytes).Clear();
                    Sdl3Native.SDL_PutAudioStreamData(_stream, silence, PrebufferBytes);
                }
            }
            else
            {
                Console.Error.WriteLine($"SDL_OpenAudioDeviceStream failed: {Sdl3Native.GetErrorString()}");
            }
        }

        public void Write(ReadOnlySpan<short> samples)
        {
            if (_stream == 0 || samples.IsEmpty) return;
            int queued = Sdl3Native.SDL_GetAudioStreamQueued(_stream);
            if (GeometryDebug.TraceEnabled)
            {
                int prevMin = Volatile.Read(ref GeometryDebug.TraceAudioMinQueuedBytes);
                if (queued < prevMin)
                {
                    Volatile.Write(ref GeometryDebug.TraceAudioMinQueuedBytes, queued);
                }
                if (queued == 0)
                {
                    Interlocked.Increment(ref GeometryDebug.TraceAudioUnderrunCount);
                }
            }
            if (queued > MaxQueuedBytes) return;
            if (PrebufferEnabled && queued < 512)
            {
                byte* silence = stackalloc byte[RecoverySilenceBytes];
                new Span<byte>(silence, RecoverySilenceBytes).Clear();
                Sdl3Native.SDL_PutAudioStreamData(_stream, silence, RecoverySilenceBytes);
            }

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
