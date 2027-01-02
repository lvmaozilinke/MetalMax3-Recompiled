using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NTRModern;
using Silk.NET.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;
using Semaphore = Silk.NET.Vulkan.Semaphore;

namespace NDSRenderer;

/// <summary>A picture that the renderer drew, as RGBA bytes from the top row down.</summary>
public sealed record Screenshot(int Width, int Height, byte[] Pixels)
{
    /// <summary>True when the renderer only read back the bottom-screen half, starting at the original mid-row.</summary>
    public bool PixelsStartAtBottom { get; init; }
}

/// <summary>Opaque, centered RGBA overlay in top-screen pixels. Pixels must remain immutable after submission.</summary>
public sealed record TopOverlay(int Width, int Y, ReadOnlyMemory<uint> Pixels);

/// <summary>
/// <c>FrameRenderer</c> draws DS frames with Vulkan, with the top screen above the bottom one unless you only show one
/// of them. Please note that <see cref="Submit"/> has to be called from <see cref="Video.FrameFinished"/>, and
/// everything else from one thread of your choice.
/// </summary>
public sealed unsafe partial class FrameRenderer : IDisposable
{
    public const int Width = 256;
    public const int Height = 2 * Video.VisibleLines;

    /// <summary>
    /// Optional sink for renderer diagnostics (swapchain configuration, surface capabilities). A host that has a
    /// real log facility — the Android host writes to logcat — sets this so device-specific WSI problems can be
    /// diagnosed without a debugger. Null by default.
    /// </summary>
    public static Action<string>? LogSink { get; set; }

    internal static void Log(string message) => LogSink?.Invoke(message);

    private const int Engines = 2;
    private const int ObjectCount = 128;
    private const int ObjectGroups = ObjectCount / 32;
    private const int OAMKilobyte = VideoFrame.OAMKilobyte;

    private const int LinesSize = Video.VisibleLines * VideoFrame.WordsPerLine * sizeof(uint);
    private const int LayoutOfLineOffset = LinesSize;
    private const int ObjectLinesOffset = LayoutOfLineOffset + (Video.VisibleLines * sizeof(uint));
    private const int SuppliedColumnsOffset = ObjectLinesOffset + (Video.VisibleLines * Engines * ObjectGroups * sizeof(uint));
    private const int MarginTilesOffset = SuppliedColumnsOffset + (FrameMargins.Engines * FrameMargins.Backgrounds * sizeof(uint));
    private const int MarginWindowsOffset = MarginTilesOffset + (FrameMargins.Engines * FrameMargins.Backgrounds * 2 * FrameMargins.ColumnsPerSide * FrameMargins.Rows * sizeof(ushort));
    private const int InsetsOffset = MarginWindowsOffset + (FrameMargins.Engines * FrameMargins.Windows * Video.VisibleLines * sizeof(uint));
    private const int RenderingOffset = InsetsOffset + (FrameInsets.Words * sizeof(uint));
    private const int RenderingHeaderWords = 5;
    private const int ControlRegistersOffset = RenderingOffset + (RenderingHeaderWords * sizeof(uint));
    private const int CopiesStartOffset = ControlRegistersOffset + RenderingEngine.ControlRegistersSize;
    private const int LayoutsOffset = CopiesStartOffset + sizeof(uint);
    private const int LayoutSize = VideoFrame.VideoMemoryKilobytes * sizeof(ushort);
    private const int SmallestFrameSize = LayoutsOffset + LayoutSize + (VideoFrame.VideoMemoryKilobytes * VideoFrame.KilobyteSize);

    private const int PolygonWords = 55;
    private const int PolygonHeaderWords = 5;
    private const int VertexWords = 5;
    private const uint FacingFlag = 1 << 4;
    private const uint DotFlag = 1 << 5;
    private const uint ShadowMaskFlag = 1 << 6;
    private const uint ShadowFlag = 1 << 7;
    private const uint ShadowMode = 3 << 4;
    private const uint PolygonID = 0x3F << 24;
    private const int FinalColorShift = 4;
    private const uint FinalColorFraction = 0xF;
    private const int RenderingLayers = 7;
    private const uint ScreenWindow = 0;
    private const uint LeftWindow = 1;
    private const uint RightWindow = 2;
    private static readonly uint[] WindowsSingle = [ScreenWindow];
    private static readonly uint[] WindowsAll = [ScreenWindow, LeftWindow, RightWindow];
    private const int RenderingWindows = 3;
    private static int RenderingSize(int scale3D) => RenderingWindows * RenderingLayers * (Width * scale3D) * (Video.VisibleLines * scale3D) * sizeof(uint);

    private int RenderingSizeBytes => RenderingSize(Scale3D);

    private const uint DisplaySwap = 1 << 15;

    private const uint ThreadGroupSize = 8;
    private const uint FinishGroupSize = 8;
    private const uint MaxScale = 16;

    /// <summary>
    /// Diagnostics only: bitmask that disables individual present phases so a host can attribute GPU time without a
    /// profiler. 1 = skip RenderFrame (shader passes), 2 = skip the blit into the swapchain image,
    /// 4 = skip the RmlUi/UI hooks, 8 = skip the swapchain clear, 16 = skip the frame upload,
    /// 32 = skip the Rasterize dispatch, 64 = skip the FinishRendering dispatch, 128 = skip the DrawFrame dispatch.
    /// 0 (the default) is normal operation.
    /// </summary>
    public static int DebugSkipMask;

    /// <summary>
    /// 2D 合成层是否由宿主 CPU 提供（配合 <c>--ez cpu2d true</c> 与 <c>skip=128</c>）。
    /// 与 <see cref="DebugSkipMask"/> 正交:skip 是"关断阶段"，这个是"换实现"。
    /// </summary>
    public static bool UseCpuComposition;

    /// <summary>Diagnostics: how long the polygon sort took in the last Submit, and how many polygons it saw.</summary>
    public static long SubmitSortTicks;

    /// <summary>Diagnostics: Submit stage timings (lines copy / object-line scan / margins+insets).</summary>
    /// <summary>Diagnostics: how long Submit waited for the presenter lock.</summary>
    public static long SubmitLockWaitTicks;
    /// <summary>Diagnostics: Submit tail (layouts/copies/polygon writes) and the copy sizes involved.</summary>
    public static long SubmitTailTicks;
    public static int SubmitCopiesBytes;
    public static int SubmitLayoutsCount;
    public static long SubmitLinesTicks;
    public static long SubmitObjectLinesTicks;
    public static long SubmitRestTicks;
    /// <summary>Diagnostics: packed stage timings (lines copy / object lines / margins+insets).</summary>
    public static long SubmitStageTicks;
    public static int SubmitPolygons;

    /// <summary>
    /// Diagnostics: re-run the shader passes even when no new frame was uploaded. Combined with a frozen emulator this
    /// makes GPU timing comparable between shader variants, which cross-scene measurements are not (the same build
    /// measured 66ms and 140ms in different scenes).
    /// </summary>
    public static bool DebugForceRender;

    /// <summary>Diagnostics: the offscreen composite size the last frame rendered into, and the scale it used.</summary>
    public static string LastRenderTarget = "(none)";
    private uint _lastRenderTargetW;
    private uint _lastRenderTargetH;
    private uint _lastRenderTargetScale;
    private uint _lastRenderTargetScale3D;
    private uint _lastRenderTargetMaxScale;

    /// <summary>
    /// Upper bound for the internal supersampling scale. The renderer rasterizes into an offscreen image at
    /// <c>viewSize * scale</c> and then blits it to the window; on desktop a large window can push that to 16x
    /// (3072x2304 and beyond), which is wasteful for 256x192 DS content and far too heavy for a phone GPU.
    /// Hosts may lower it (the Android host uses 2). Values below 1 are treated as 1.
    /// </summary>
    public uint MaxRenderScale
    {
        get => _maxRenderScale;
        set => _maxRenderScale = Math.Max(1u, value);
    }

    private uint _maxRenderScale = MaxScale;

    /// <summary>-1 = nothing queued; otherwise the 3D scale the render thread should switch to.</summary>
    private int _pendingScale3D = -1;

    private static readonly byte[] ObjectHeights = [8, 16, 32, 64, 8, 8, 16, 32, 16, 32, 32, 64];

    /// <summary>
    /// 主描述符集(set 0)的全部绑定。这份表是**唯一来源**:布局和描述符池容量都由它推导,
    /// 避免再次出现“布局里加了 binding、池子里忘了加个数”的不一致。
    /// <para>
    /// 1.7.0 曾经踩过这个坑:binding 3(16:9 战斗高清 3D 贴图表)加进布局后,
    /// <see cref="CreateDescriptorPool"/> 仍只申请 2 个 storage buffer,而布局实际需要 3 个。
    /// NVIDIA 驱动对池容量偏宽松,所以开发机毫无异常;Intel / AMD / Mesa 等严格实现的驱动
    /// 会在启动时由 vkAllocateDescriptorSets 返回 VK_ERROR_OUT_OF_POOL_MEMORY,
    /// 表现为双击 mm3.exe 直接闪退、主线程未捕获异常。
    /// </para>
    /// </summary>
    private static readonly DescriptorSetLayoutBinding[] MainSetBindings =
    [
        new() { Binding = 0, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
        new() { Binding = 1, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
        new() { Binding = 2, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
        new() { Binding = 3, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
        new() { Binding = 4, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
        new() { Binding = 5, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
        new() { Binding = 6, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
        new() { Binding = 7, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
    ];

    private const int MaxFramesInFlight = 2;
    private readonly VulkanDevice _vulkan;
    private readonly Swapchain? _swapchain;
    private readonly Semaphore[] _acquiredSemaphores = new Semaphore[MaxFramesInFlight];
    private readonly DescriptorSetLayout _descriptorSetLayout;
    private readonly PipelineLayout _pipelineLayout;
    private readonly Pipeline _rasterize;
    private readonly Pipeline _finishRendering;
    private readonly Pipeline _drawFrame;
    private readonly Pipeline _drawFrameFast;
    private readonly bool _hasFastPipeline;
    private readonly Pipeline _drawObj;
    private readonly bool _hasObjPipeline;
    private readonly Pipeline _captureDisplay;
    private readonly bool _hasCaptureDisplay;
    /// <summary>Optional callback invoked before each compute pipeline is compiled: (stageName, percent).</summary>
    public static Action<string, int>? PipelineProgressSink { get; set; }
    public static bool Fast2DEnabled = true;
    private static long s_fast2dFrames;
    private static long s_drawFrameFrames;
    private bool _submittedFastEligible;
    private bool _bgPlaneUploadedOnce;
    private Buffer _objPlaneBuffer;
    private DeviceMemory _objPlaneMemory;
    private bool _hasObjPlaneBuffer;
    private readonly DescriptorSetLayout _marginDescriptorSetLayout;
    private readonly PipelineLayout _marginPipelineLayout;
    private readonly Pipeline _fillMargins;
    private readonly DescriptorPool _marginDescriptorPool;
    private readonly DescriptorSet _marginDescriptorSet;

    // ---- 画面后处理滤镜：中间纹理 + compute pass，UI 在其后绘制不受影响 ----
    private readonly DescriptorSetLayout _filterDescriptorSetLayout;
    private readonly PipelineLayout _filterPipelineLayout;
    private readonly Pipeline _filterPipeline;
    private readonly DescriptorPool _filterDescriptorPool;
    private readonly DescriptorSet _filterDescriptorSet;
    private Image _filterImage;
    private DeviceMemory _filterMemory;
    private ImageView _filterView;
    private Image _underlayImage;
    private DeviceMemory _underlayMemory;
    private ImageView _underlayView;
    private uint _filterWidth;
    private uint _filterHeight;

    // ---- 战斗进入转场：独立目标纹理 + compute pass，原帧保持不动以便重复采样 ----
    private readonly DescriptorSetLayout _transitionDescriptorSetLayout;
    private readonly PipelineLayout _transitionPipelineLayout;
    private readonly Pipeline _transitionPipeline;
    private readonly DescriptorPool _transitionDescriptorPool;
    private readonly DescriptorSet _transitionDescriptorSet;
    private Image _transitionImage;
    private DeviceMemory _transitionMemory;
    private ImageView _transitionView;
    // 转场起点的大世界快照；让新场景可以等它准备完成后再揭示，而不是只能扭曲当前帧。
    private Image _transitionFromImage;
    private DeviceMemory _transitionFromMemory;
    private ImageView _transitionFromView;
    private uint _transitionWidth;
    private uint _transitionHeight;
    private bool _transitionCapturePending;
    private bool _transitionFromValid;
    private bool _transitionTargetReady;
    private volatile bool _battleTransitionActive;
    private float _battleTransitionProgress = -1f;
    /// <summary>战斗开始时下屏拆分卡的入场进度：负数表示未播放。</summary>
    private volatile float _battleHudRevealProgress = -1f;

    private Buffer _renderingBuffer;
    private DeviceMemory _renderingMemory;
    private DescriptorPool _descriptorPool;
    private readonly DescriptorSet _descriptorSet;
    private readonly CommandPool _commandPool;
    private readonly CommandBuffer[] _commandBuffers = new CommandBuffer[MaxFramesInFlight];
    private readonly Fence[] _fences = new Fence[MaxFramesInFlight];
    private CommandBuffer _commandBuffer;
    private Fence _fence;
    private int _flightIndex;
    private readonly Lock _submittedLock = new();
    private readonly IRenderHooks? _hooks;
    private readonly bool[] _mainScreenPositions = new bool[3];

    private byte[] _frame = new byte[SmallestFrameSize];
    /// <summary>模拟线程打包用的后缓冲；打包完成后在 _submittedLock 内与 _frame 交换。</summary>
    private byte[] _frameBack = new byte[SmallestFrameSize];
    private int _frameSize;
    // 复用多边形排序结果（零每帧分配）：Submit(模拟线程)与 GX 插值(present 线程)各用一套。
    private readonly List<SortedPolygon> _submitPolygons = new();
    private readonly List<SortedPolygon> _submitMarginPolygons = new();
    private readonly object _submitGate = new();
    private int _submitActiveThread;
    private int _submitDiagCount;
    private long _submitRevision;
    private readonly List<SortedPolygon> _gxPolygons = new();
    private readonly List<SortedPolygon> _gxMarginPolygons = new();

    private readonly record struct SortEntry(long Key, int Index);

    private sealed class SortEntryComparer : IComparer<SortEntry>
    {
        public static readonly SortEntryComparer Instance = new();
        public int Compare(SortEntry a, SortEntry b)
        {
            int c = a.Key.CompareTo(b.Key);
            return c != 0 ? c : a.Index.CompareTo(b.Index);
        }
    }

    [ThreadStatic]
    private static List<SortedPolygon>? t_sortOpaqueScratch;
    [ThreadStatic]
    private static List<SortedPolygon>? t_sortTranslucentScratch;
    [ThreadStatic]
    private static SortEntry[]? t_sortEntries;

    private Buffer _frameBuffer;
    private DeviceMemory _frameMemory;
    private Buffer _stagingBuffer;
    private DeviceMemory _stagingMemory;
    private byte* _staging;
    private int _frameCapacity;

    // ---- 混合 2D 方案:CPU 预先合成好的 BG 平面（描述符绑定 4） ----
    // 与 CpuScanline.BgPlaneWidth/BgPlaneHeight 一一对应：x = bg * 256 + 像素，y = engine * 192 + 行。
    private const int BgPlaneWidth = 1024;
    private const int BgPlaneHeight = 384;
    private const int BgPlaneWords = BgPlaneWidth * BgPlaneHeight;
    private const int BgPlaneBytes = BgPlaneWords * sizeof(uint);

    private Buffer _bgPlaneBuffer;
    private DeviceMemory _bgPlaneBufferMemory;
    // 4 个 staging 槽位 = 2 个 GPU in-flight + 1 个最新已发布 + 1 个永远可写，消除 cpu2d 睡等槽位与丢帧。
    private const int BgPlaneStagingCount = 4;
    private Buffer[] _bgPlaneStagingBuffers = new Buffer[BgPlaneStagingCount];
    private DeviceMemory[] _bgPlaneStagingMemories = new DeviceMemory[BgPlaneStagingCount];
    private nint[] _bgPlaneStagingPtrs = new nint[BgPlaneStagingCount];
    private readonly object _bgPlaneLock = new();
    private readonly bool[] _bgPlaneReady = new bool[BgPlaneStagingCount];
    private readonly int[] _bgPlaneReadyVersion = new int[BgPlaneStagingCount];
    private int _bgPlaneVersionCounter;
    private int _bgPlaneLastPublishedSlot = -1;
    private readonly int[] _bgPlaneSlotInFlight = [-1, -1];
    private bool _bgPlaneStagingNeedsFlush;
    private bool _hasBgPlaneBuffer;

    private Image _output;
    private DeviceMemory _outputMemory;
    private ImageView _outputView;
    private uint _outputWidth;
    private uint _outputHeight;
    /// <summary>最近一次 Render/Present 实际交给显示链路的画面（含战斗转场），供截图读取。</summary>
    private Image _lastScreenshotSource;
    private Buffer _finalCaptureBuffer;
    private DeviceMemory _finalCaptureMemory;
    private int _finalCaptureSize;
    private uint _finalCaptureWidth;
    private uint _finalCaptureHeight;
    private bool _finalCapturePending;

    // 硬件 DISPCAPCNT GPU 端捕获缓冲（512 KB，对应 Bank A..D 的原生 RGB555 像素，零 CPU 回读）
    private const int VramCaptureSizeBytes = 4 * 0x20000;
    private Buffer _vramCaptureBuffer;
    private DeviceMemory _vramCaptureMemory;
    private bool _vramCaptureInitialized;
    private uint _captureMask;
    private readonly ulong[] _captureSlotHashes = new ulong[16];
    private int _framesSinceLastCapture;
    private bool _dispCapArmed;
    private uint _dispCapCnt;

    /// <summary>调试:在 UI 叠加层绘制后、提交呈现前把最终交换链画面复制到主机可见缓冲区,供 <see cref="TakeFinalScreenshot"/> 读取。</summary>
    public bool CaptureFinalFrame { get; set; }
    // 叠加布局检测用的异步截图：复制命令搭在正常 Present 提交里，下一次等待 GPU 完成后再读取。
    // 避免每次检测都额外提交命令并等待整条 GPU 队列，否则 5Hz 的指纹轮询会把 120Hz 呈现拖到个位数帧率。
    private Buffer _overlayScreenshotBuffer;
    private DeviceMemory _overlayScreenshotMemory;
    private byte* _overlayScreenshotMapped;
    private int _overlayScreenshotCapacity;
    private int _overlayScreenshotWidth;
    private int _overlayScreenshotHeight;
    private bool _overlayScreenshotRequested;
    private bool _overlayScreenshotInFlight;
    private bool _overlayScreenshotDiscardInFlight;
    private byte[]? _overlayScreenshotPixels;
    private Screenshot? _overlayScreenshotReady;
    private Image _pipBorderImage;
    private DeviceMemory _pipBorderMemory;
    private bool _pipBorderCleared;
    private Image _backdropImage;
    private DeviceMemory _backdropMemory;
    private ImageView _backdropView;
    private byte[]? _pendingBackdropPixels;
    private int _pendingBackdropWidth;
    private int _pendingBackdropHeight;
    private bool _backdropDirty = true;
    private bool _hooksInitialized;

    private volatile bool _hasSubmittedFrame;
    private bool _hasNewFrame;
    private long _submittedFrameVersion;

    // ---- 路线 1 Phase 3:3D 帧间插值状态 ----
    /// <summary>alpha 步进门限:60/120Hz 显示器需要在这两个游戏帧之间呈现新的插值帧。</summary>
    private const float AlphaStep = 0.015f;

    /// <summary>实帧的主多边形数(混合帧合理性检查用)。</summary>
    private int _mainPolygonCount;

    /// <summary>实帧的边距多边形数。</summary>
    private int _marginPolygonCount;

    /// <summary>上一帧实际渲染用的混合系数(-1 = 本帧未混合 / 真帧)。供调试与性能面板读取。</summary>
    public float LastInterpolatedAlpha => _lastRenderedAlpha;

    private float _lastRenderedAlpha = -1f;
    /// <summary>3D 多边形区(主 + 边距,连续)在 <see cref="_frame"/> 中的字节偏移。</summary>
    private int _polygonsOffset;
    /// <summary>3D 多边形区(主 + 边距,连续)的字节长度。</summary>
    private int _polygonBytes;
    /// <summary>TryUpload 在锁内拍下的冻结帧快照（供 Hw3D 与 staging 上传无竞争读取，避免与 Submit 写 _frame 并发撕裂）。</summary>
    private byte[] _renderFrame = [];
    private int _uploadedMainPolygonCount;
    private int _uploadedPolygonsOffset;
    private uint _uploadedInsets;
    private int _uploadedMarginPolygonCount;
    private uint _uploadedMarginPolygonCrc;
    private int _uploadDiagnosticSerial;
    private int _uploadedMarginDiagSerial;
    private ScreenSizing _submittedSizing;
    private ViewMargins _submittedMargins;
    private float _submittedScroll;
    private ViewOptions _submittedOptions;
    private TopOverlay? _submittedOverlay, _overlay;
    private TopOverlay? _submittedOverlay2, _overlay2; // A2:第二层叠加(HD状态),与 EnemyHp 共存
    private int _overlayCapacity;
    private const int OverlayBytes = 256 * 16 * sizeof(uint) * (int)(MaxScale * MaxScale);
    private bool _hasDisplayOverride;
    private ScreenSizing _overrideSizing;
    private ViewOptions _overrideOptions;
    private ScreenSizing _sizing;
    private ViewMargins _margins;
    private float _scroll;
    private ViewOptions _options;

    /// <summary>Creates a renderer that draws into a window.</summary>
    /// <param name="instanceExtensions">The Vulkan instance extensions that the window needs, like the ones <c>SDL_Vulkan_GetInstanceExtensions</c> gives you.</param>
    /// <param name="createSurface">Creates the window's <c>VkSurfaceKHR</c> for the <c>VkInstance</c> that you're given.</param>
    /// <param name="hooks">Your own drawing on top of the game, like a user interface.</param>
    /// <param name="nativeContext">
    /// Optional Vulkan loader context. Pass one on Android, where the loader is <c>libvulkan.so</c> and
    /// Silk.NET's desktop-oriented probing does not locate it. Leave null on desktop.
    /// </param>
    public FrameRenderer(IReadOnlyList<string> instanceExtensions, Func<nint, ulong> createSurface, IRenderHooks? hooks = null,
        Silk.NET.Core.Contexts.INativeContext? nativeContext = null)
        : this(new VulkanDevice(instanceExtensions, createSurface, hooks, nativeContext))
    {
        _hooks = hooks;
        _swapchain = new Swapchain(_vulkan);
        _swapchain.Recreated += () => SwapchainRecreated?.Invoke();
        var info = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo };
        for (int i = 0; i < MaxFramesInFlight; i++)
        {
            VulkanDevice.Check(_vulkan.Api.CreateSemaphore(_vulkan.Device, in info, null, out _acquiredSemaphores[i]), "vkCreateSemaphore");
        }
    }

    /// <summary>Creates a renderer without a window. Keep in mind that you can only use <see cref="Render"/> and <see cref="TakeScreenshot"/> with it.</summary>
    public FrameRenderer()
        : this(new VulkanDevice([], null, null))
    {
    }

    private FrameRenderer(VulkanDevice vulkan)
    {
        _vulkan = vulkan;
        CreatePipelineCache();
        ConfigureHdTextureBudget(vulkan);
        _descriptorSetLayout = CreateDescriptorSetLayout();
        _pipelineLayout = CreatePipelineLayout();
        // Build every pipeline independently and report each one. Some mobile drivers (Adreno in particular) can
        // reject a single compute pipeline with VK_ERROR_UNKNOWN while accepting the others, and without this the
        // first failure hides which shader is actually too demanding for the driver.
        // Mobile Vulkan shader compilers (notably Adreno 850's libllvm-qgl.so) can hang or blow up memory (scudo OOM
        // -> SIGABRT) when compiling the huge desktop-inlined DrawFrame.spv (~1 MB) / Rasterize.spv (~368 KB), even
        // when the GPU advertises shaderInt64. On Android always prefer the compact -O0 no-int64 variants (~86/97 KB),
        // which are bit-exact 32-bit limb arithmetic.
        bool useNoInt64Variant = !vulkan.SupportsShaderInt64 || OperatingSystem.IsAndroid();
        string rasterizeEntry = useNoInt64Variant ? "Rasterize_NoInt64" : "Rasterize";
        string drawFrameEntry = useNoInt64Variant ? "DrawFrame_NoInt64" : "DrawFrame";
        string variantReason = !vulkan.SupportsShaderInt64
            ? "no-int64 / -O0 fallback"
            : useNoInt64Variant
                ? "no-int64 / -O0 (android safe)"
                : "native int64";
        Log($"shader variant: {variantReason}");

        vulkan.Api.GetPhysicalDeviceProperties(vulkan.PhysicalDevice, out var gpuProps);
        string gpuName = System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)gpuProps.DeviceName) ?? "unknown";
        Log($"gpu: {gpuName} vendor=0x{gpuProps.VendorID:X4} device=0x{gpuProps.DeviceID:X4} driver=0x{gpuProps.DriverVersion:X8}");
        bool isArmMali = gpuProps.VendorID == 0x13B5
            || gpuName.Contains("Mali", StringComparison.OrdinalIgnoreCase)
            || gpuName.Contains("Immortalis", StringComparison.OrdinalIgnoreCase);

        var failures = new List<string>();
        PipelineProgressSink?.Invoke(rasterizeEntry, 14);
        _rasterize = TryCreatePipeline(rasterizeEntry, _pipelineLayout, failures);
        PipelineProgressSink?.Invoke("FinishRendering", 20);
        _finishRendering = TryCreatePipeline("FinishRendering", _pipelineLayout, failures);
        PipelineProgressSink?.Invoke(drawFrameEntry, 28);
        _drawFrame = TryCreatePipeline(drawFrameEntry, _pipelineLayout, failures);
        if (OperatingSystem.IsAndroid())
        {
            // Both ARM Mali/Immortalis (libGLES_mali.so OOM crash) and Qualcomm Adreno 850 (libllvm-qgl.so 5+ min hang)
            // fail natively inside vkCreateComputePipelines for CaptureDisplay. Since CaptureDisplay is optional and
            // guarded by _hasCaptureDisplay, skip compiling it on Android altogether.
            Log($"CaptureDisplay skipped on Android GPU '{gpuName}' (avoids native compiler OOM/hang)");
            _captureDisplay = default;
            _hasCaptureDisplay = false;
        }
        else
        {
            var captureFailures = new List<string>();
            PipelineProgressSink?.Invoke("CaptureDisplay", 40);
            _captureDisplay = TryCreatePipeline("CaptureDisplay", _pipelineLayout, captureFailures);
            _hasCaptureDisplay = _captureDisplay.Handle != 0;
            if (!_hasCaptureDisplay)
            {
                Log("CaptureDisplay unavailable (driver rejected shader); continuing without GPU display capture");
            }
        }
        var fastFailures = new List<string>();
        PipelineProgressSink?.Invoke("DrawFrameFast", 46);
        long fastStart = Stopwatch.GetTimestamp();
        _drawFrameFast = TryCreatePipeline("DrawFrameFast", _pipelineLayout, fastFailures);
        Log($"DrawFrameFast pipeline create: {(Stopwatch.GetTimestamp() - fastStart) * 1000.0 / Stopwatch.Frequency:F1} ms");
        PipelineProgressSink?.Invoke("DrawObj", 50);
        long objStart = Stopwatch.GetTimestamp();
        _drawObj = TryCreatePipeline("DrawObj", _pipelineLayout, fastFailures);
        Log($"DrawObj pipeline create: {(Stopwatch.GetTimestamp() - objStart) * 1000.0 / Stopwatch.Frequency:F1} ms");
        _hasFastPipeline = _drawFrameFast.Handle != 0;
        _hasObjPipeline = _drawObj.Handle != 0;
        if (!_hasFastPipeline || !_hasObjPipeline)
        {
            Log("DrawFrameFast/DrawObj unavailable; falling back to DrawFrame");
        }
        _marginDescriptorSetLayout = CreateMarginDescriptorSetLayout();
        _marginPipelineLayout = CreateMarginPipelineLayout();
        PipelineProgressSink?.Invoke("FillMargins", 53);
        _fillMargins = TryCreatePipeline("FillMargins", _marginPipelineLayout, failures);
        if (failures.Count > 0)
        {
            throw new InvalidOperationException(
                $"The GPU driver rejected {failures.Count} compute pipeline(s): {string.Join(", ", failures)}. " +
                "On Adreno this means the shader needs more registers than the driver can allocate " +
                "(\"No spillable register?\").");
        }

        CreateHw3DResources();

        // Persist straight away: a later crash or a surface recreation would otherwise throw away 10+ s of work.
        SavePipelineCache();

        _marginDescriptorPool = CreateMarginDescriptorPool();
        _marginDescriptorSet = AllocateDescriptorSet(_marginDescriptorPool, _marginDescriptorSetLayout);
        _filterDescriptorSetLayout = CreateFilterDescriptorSetLayout();
        _filterPipelineLayout = CreateFilterPipelineLayout();
        _filterPipeline = CreatePipeline("PostFilter", _filterPipelineLayout);
        _filterDescriptorPool = CreateFilterDescriptorPool();
        _filterDescriptorSet = AllocateDescriptorSet(_filterDescriptorPool, _filterDescriptorSetLayout);
        _transitionDescriptorSetLayout = CreateTransitionDescriptorSetLayout();
        _transitionPipelineLayout = CreateTransitionPipelineLayout();
        _transitionPipeline = CreatePipeline("BattleTransition", _transitionPipelineLayout);
        _transitionDescriptorPool = CreateTransitionDescriptorPool();
        _transitionDescriptorSet = AllocateDescriptorSet(_transitionDescriptorPool, _transitionDescriptorSetLayout);
        _descriptorPool = CreateDescriptorPool();
        _descriptorSet = AllocateMainDescriptorSet();
        _commandPool = CreateCommandPool();
        for (int i = 0; i < MaxFramesInFlight; i++)
        {
            _commandBuffers[i] = AllocateCommandBuffer();
            _fences[i] = CreateFence();
        }
        _commandBuffer = _commandBuffers[0];
        _fence = _fences[0];
        _renderingBuffer = CreateBuffer(RenderingSizeBytes, BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferDstBit | BufferUsageFlags.TransferSrcBit, MemoryPropertyFlags.DeviceLocalBit, out _renderingMemory);
        BindStorageBuffer(2, _renderingBuffer);
        _vramCaptureBuffer = CreateBuffer(VramCaptureSizeBytes, BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferDstBit, MemoryPropertyFlags.DeviceLocalBit, out _vramCaptureMemory);
        BindStorageBuffer(6, _vramCaptureBuffer);
        UploadArt(null);
        // 叠加层 staging 区一次性按 2 个槽分配(EnemyHp + HD 状态),约 4KB,开销可忽略。
        // 绝不在进出战斗时销毁重建 buffer——DestroyBuffers 不等待在飞行的 GPU 命令,
        // 反复重建会导致 vkQueueSubmit ErrorDeviceLost(第二次进战斗崩溃)。
        _overlayCapacity = 2 * OverlayBytes;
        CreateBuffers(SmallestFrameSize + 256 * 192 * 4);
        // HD 贴图表先用小 buffer 占位，首次收到真实贴图时按需扩容（见 ApplyPendingHdTextures）。
        // InitialHdTextureBytes 可由宿主按实际场景预设；这样不开高清包的用户零开销，
        // 开高清包时尽量只扩容一次，避免运行中反复重建引发 ErrorDeviceLost。
        CreateHdTextureBuffer(Math.Min(HdTexturesMaxBytes, InitialHdTextureBytes));
        BindStorageBuffer(3, _hdTexturesBuffer);
        // 方案 A:读取 MM3_GX_VERIFY 等调试开关,并同步“是否需要录制 GX 命令流”。
        EnsureGxConfiguration();
        ApplyGxRecordingSetting();
        CreateHwCompositeResources();
    }

    /// <summary>
    /// 路线 1 Phase 3:3D 帧间插值总开关。默认 <c>false</c>,此时 <see cref="Submit"/> / <see cref="Present"/> /
    /// <see cref="Render"/> 完全走原版路径,没有任何额外开销(逐帧只多一次静态 bool 判断)。
    /// 开启后由方案 A(GX 命令流矩阵插值,<see cref="GxInterpolator"/> + <see cref="GxReplayer"/>) 在相邻两个 3D 场景之间做矩阵混合,让 30/60fps 的大世界场景
    /// 在 60/120Hz 显示器上仍然平滑。宿主通过环境变量 <c>MM3_INTERP=1</c> 设置。
    /// </summary>
    public static bool InterpolationEnabled { get; set; } = false;

    /// <summary>
    /// 3D 内部渲染倍率(1 / 2 / 4 / 6)。1 表示与原版 256x192 完全一致的基线行为。
    /// 改动会重建 3D 常驻缓冲(1x 约 3.9 MiB,2x 约 15.8 MiB,4x 约 63 MiB,6x 约 141 MiB),因此只在启动时设置一次。
    /// </summary>
    public int Scale3D { get; private set; } = 1;

    /// <summary>
    /// 实验性高刷新模式:当前交换链实际使用的呈现模式名(例如 <c>MailboxKhr</c> / <c>ImmediateKhr</c> / <c>FifoKhr</c>)。
    /// 没有窗口时返回 <c>"None"</c>。
    /// </summary>
    public string ActivePresentMode => _swapchain?.ActivePresentMode.ToString() ?? "None";

    /// <summary>
    /// 当前呈现模式是否被垂直同步锁定(无窗口或 Fifo)。
    /// 宿主据此决定是否需要自己的高刷新软限帧(避免 vsync + 软限帧叠加导致掉帧)。
    /// </summary>
    public bool PresentIsVsyncLocked => _swapchain is null || _swapchain.IsVsyncLocked;
    public event Action? SwapchainRecreated;

    /// <summary>设置 3D 内部渲染倍率。支持 1 / 2 / 3 / 4(更高值钳到 4)。</summary>
    public void SetScale3D(int scale)
    {
        scale = Math.Clamp(scale, 1, 4);
        lock (_submittedLock)
        {
            _pendingScale3D = scale;
        }
    }

    /// <summary>
    /// Applies a queued <see cref="SetScale3D"/> on the render thread. Recreating the 3D buffer from a UI thread while
    /// the presenter is recording a frame dereferenced a freed storage buffer (SIGSEGV in mm3-present at 0x0).
    /// </summary>
    private void ApplyPendingScale3D()
    {
        int scale;
        lock (_submittedLock)
        {
            scale = _pendingScale3D;
            _pendingScale3D = -1;
        }

        if (scale < 1 || scale == Scale3D)
        {
            return;
        }

        if (_renderingBuffer.Handle != 0)
        {
            // 重建前必须等 GPU 空闲,否则正在使用旧缓冲的那一帧会读到野指针。
            _vulkan.Api.DeviceWaitIdle(_vulkan.Device);
            _vulkan.Api.DestroyBuffer(_vulkan.Device, _renderingBuffer, null);
            _vulkan.Api.FreeMemory(_vulkan.Device, _renderingMemory, null);
            _renderingBuffer = default;
            _renderingMemory = default;
        }

        Scale3D = scale;
        NTRModern.GeometryDebug.RenderScale3D = scale;
        _renderingBuffer = CreateBuffer(RenderingSizeBytes, BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferDstBit | BufferUsageFlags.TransferSrcBit, MemoryPropertyFlags.DeviceLocalBit, out _renderingMemory);
        BindStorageBuffer(2, _renderingBuffer);
        RecreateHw3DTargets(scale);
        _outputValid = false;
        _frameUnchanged = false;
        Log($"3D render scale -> {scale}x ({RenderingSizeBytes / (1024 * 1024)} MB)");
    }

    /// <summary>
    /// 实验性 120FPS 高刷新呈现模式开关,支持运行中实时切换,默认关闭(关闭 = 100% 原版 FifoKhr 60Hz 基线)。
    /// <para>
    /// 开启时同步打开 <see cref="InterpolationEnabled"/> 让 30fps 的 3D 场景在两次游戏帧之间产生插值帧,
    /// 并请求交换链改用 Mailbox/Immediate 呈现模式(不锁 60Hz);关闭时恢复 FifoKhr 并清掉插值 alpha,
    /// 迫使下一帧重新按原版路径输出。
    /// </para>
    /// </summary>
    public void SetHighRefreshMode(bool enabled)
    {
        InterpolationEnabled = enabled;
        ApplyGxRecordingSetting();
        if (_swapchain is not null)
        {
            _swapchain.SetHighRefreshMode(enabled);
        }

        if (!enabled)
        {
            _lastRenderedAlpha = -1f;
        }
    }

    /// <summary>
    /// Gives the renderer the frame that the game just finished, along with which screens to show and what goes past
    /// their edges. Call it from <see cref="Video.FrameFinished"/>.
    /// <para>
    /// <paramref name="scroll"/> is how many lines down <see cref="ScreenSizing.Scrolled"/> and
    /// <see cref="ScreenSizing.Cropped"/> start. It doesn't have to be a whole number, so a slow scroll still moves
    /// smoothly in a big window. <paramref name="insets"/> are drawn on top of the picture.
    /// </para>
    /// </summary>
    public void Submit(VideoFrame frame, ScreenSizing sizing, FrameMargins margins, float scroll = 0, FrameInsets? insets = null, ViewOptions? options = null, TopOverlay? overlay = null, TopOverlay? overlay2 = null, ReadOnlySpan<byte> dialog = default, bool hideHunterPrompt = false, ReadOnlySpan<byte> battleEffect = default, BattleBar battleBar = default)
    {
        // ARM9/ARM7 的共享 VBlank 事件可能竞争；即使事件层已原子认领，这里再串行化整个提交，
        // 保护 _submitPolygons/_submitMarginPolygons/_frameBack，防止 header 与 size/counts 来自不同提交。
        lock (_submitGate)
        {
            SubmitCore(frame, sizing, margins, scroll, insets, options, overlay, overlay2, dialog, hideHunterPrompt, battleEffect, battleBar);
        }
    }

    private void SubmitCore(VideoFrame frame, ScreenSizing sizing, FrameMargins margins, float scroll = 0, FrameInsets? insets = null, ViewOptions? options = null, TopOverlay? overlay = null, TopOverlay? overlay2 = null, ReadOnlySpan<byte> dialog = default, bool hideHunterPrompt = false, ReadOnlySpan<byte> battleEffect = default, BattleBar battleBar = default)
    {
        {
            int submitTid = Environment.CurrentManagedThreadId;
            int activeBefore = Interlocked.Exchange(ref _submitActiveThread, submitTid);
            if (activeBefore != 0)
            {
                Log($"diag: Submit concurrent/reentrant entry: thread={submitTid} activeThread={activeBefore}");
            }

            long sortStart = Stopwatch.GetTimestamp();
            var rendering = frame.Rendering;
            LastFrameHasFarBackground = ContainsFarBackground(rendering.Polygons);
            var polygons = SortPolygons(rendering.Polygons, rendering.Vertices, rendering.SwapParameters, _submitPolygons);
            List<SortedPolygon> marginPolygons;
            if (margins.Width == 0)
            {
                _submitMarginPolygons.Clear();
                marginPolygons = _submitMarginPolygons;
            }
            else
            {
                marginPolygons = SortPolygons(rendering.MarginPolygons, rendering.MarginVertices, rendering.SwapParameters, _submitMarginPolygons);
            }
            var bodies = BattleSprite.Enabled && options?.InBattle == true
                ? CompositeBattleSprites(polygons, marginPolygons, rendering.Vertices) : default;
            _submittedBar = default;
            if (battleBar.Enabled && _hooks != null && polygons.Exists(IsCommandPlate))
            {
                // During a native message the old list may still be underneath the dialog.
                bool message = polygons.Exists(p => p.Polygon.Attributes == 0x301F00C0 && p.Polygon.Depths[0] == 1048064);
                bool panel = battleBar.Rows != null || polygons.Exists(p =>
                    p.Polygon.PaletteBase is 0xF19 or 0xF23 && p.Polygon.Depths[0] is 2555392 or 2620928);
                _submittedBar = message ? battleBar with { Cursor = -1, Rows = null } : battleBar;
                FilterCommandBar(polygons, rendering.Vertices, panel);
                FilterCommandBar(marginPolygons, rendering.MarginVertices, panel);
            }
            if (hideHunterPrompt)
            {
                // 只过滤本帧排序副本，不能清除 ARM9 的正文、名牌或后续菜单需要的显存。
                polygons.RemoveAll(IsHunterPrompt);
                marginPolygons.RemoveAll(IsHunterPrompt);
                dialog = default;
            }
            int sortedMain = polygons.Count;
            int sortedMargin = marginPolygons.Count;
            int copiesOffset = LayoutsOffset + (frame.LayoutCount * LayoutSize);
            SubmitSortTicks = Stopwatch.GetTimestamp() - sortStart;
            SubmitPolygons = polygons.Count;
            int polygonsOffset = copiesOffset + (frame.CopyCount * VideoFrame.KilobyteSize);
            int marginPolygonsOffset = polygonsOffset + (polygons.Count * PolygonWords * sizeof(uint));
            int dialogOffset = marginPolygonsOffset + (marginPolygons.Count * PolygonWords * sizeof(uint));
            // DrawFrame 在多边形区之后读取同帧的正文。多布局帧不能套用帧末像素。
            bool hasDialog = dialog.Length == 768 * 144 && frame.LayoutCount == 1;
            int size = dialogOffset + sizeof(uint) + (hasDialog ? dialog.Length + sizeof(uint) : 0);
            _submittedArt = Characters;
            bool hasArt = _submittedArt?.Locate(frame.VRAM, _artMap) == true;
            int artOffset = size;
            if (hasArt) size += CharacterArt.MapSize * 4;
            const int planeBytes = 256 * 192 * 4;
            int bodyOffset = size;
            if (!bodies.IsEmpty) size += planeBytes + bodies.Length;
            int effectScale = battleEffect.Length switch
            {
                planeBytes => 1, planeBytes * 4 => 2, planeBytes * 16 => 4, _ => 0
            };
            bool hasEffect = effectScale > 0;
            if (hasEffect) size += battleEffect.Length;
            // 打包写后缓冲 _frameBack；写完后在锁内与 _frame 交换引用，模拟线程与 present 线程互不踩踏。
            byte[] back = _frameBack;
            if (back.Length < size)
            {
                int newLen = Math.Max(size, Math.Max(_frame.Length, _frameBack.Length * 2));
                back = new byte[newLen];
                _frameBack = back;
            }

            long t0 = Stopwatch.GetTimestamp();
            var block = back.AsSpan(0, size);
            MemoryMarshal.AsBytes<uint>(frame.Lines).CopyTo(block);
            if (_battleTransitionActive)
            {
                SuppressBattleFlash(MemoryMarshal.Cast<byte, uint>(block[..LinesSize]));
            }
            long t1 = Stopwatch.GetTimestamp();

            var layoutOfLine = MemoryMarshal.Cast<byte, uint>(block.Slice(LayoutOfLineOffset, Video.VisibleLines * sizeof(uint)));
            for (int line = 0; line < Video.VisibleLines; line++)
            {
                layoutOfLine[line] = frame.LayoutOfLine[line];
            }

            var objectLines = MemoryMarshal.Cast<byte, uint>(block[ObjectLinesOffset..SuppliedColumnsOffset]);
            if (frame.LayoutCount == 1)
            {
                FindObjectLinesSingleLayout(frame, objectLines);
            }
            else
            {
                FindObjectLines((line, engine) => frame.OnLine(line, OAMKilobyte + engine), objectLines);
            }
            long t2 = Stopwatch.GetTimestamp();

            MemoryMarshal.AsBytes<uint>(margins.SuppliedColumns).CopyTo(block[SuppliedColumnsOffset..]);
            MemoryMarshal.AsBytes<ushort>(margins.Tiles).CopyTo(block[MarginTilesOffset..]);
            MemoryMarshal.AsBytes<uint>(margins.WindowEdges).CopyTo(block[MarginWindowsOffset..]);
            var insetWords = MemoryMarshal.Cast<byte, uint>(block.Slice(InsetsOffset, FrameInsets.Words * sizeof(uint)));
            if (insets is null)
            {
                insetWords.Clear();
            }
            else
            {
                insets.CopyTo(insetWords);
            }
            long t3 = Stopwatch.GetTimestamp();
            SubmitLinesTicks = t1 - t0;
            SubmitObjectLinesTicks = t2 - t1;
            SubmitRestTicks = t3 - t2;
            bool isEngineAOnTop = (frame.Lines[^1] & DisplaySwap) != 0;
            var submittedSizing = Resolve(sizing, _mainScreenPositions, isEngineAOnTop);
            var submittedMargins = new ViewMargins((uint)margins.Width, (uint)margins.CroppedWidth);
            var submittedOptions = options ?? default;
            float submittedScroll = Math.Clamp(scroll, 0, Height - (int)ViewSize(submittedSizing, submittedMargins).Height);

            var header = MemoryMarshal.Cast<byte, uint>(block.Slice(RenderingOffset, RenderingHeaderWords * sizeof(uint)));
            header[0] = rendering.DISP3DCNT | ((rendering.SwapParameters ?? 0) << 16);
            header[1] = (uint)polygons.Count;
            header[2] = (uint)(polygonsOffset / sizeof(uint));
            header[3] = (uint)marginPolygons.Count;
            header[4] = (uint)(marginPolygonsOffset / sizeof(uint));
            rendering.ControlRegisters.CopyTo(block[ControlRegistersOffset..]);
            int headerMainSeen = polygons.Count;
            int headerMarginSeen = marginPolygons.Count;

            BinaryPrimitives.WriteUInt32LittleEndian(block[CopiesStartOffset..], (uint)(copiesOffset / sizeof(uint)));
            MemoryMarshal.AsBytes(frame.Layouts.AsSpan(0, frame.LayoutCount * VideoFrame.VideoMemoryKilobytes)).CopyTo(block[LayoutsOffset..]);
            frame.Copies.AsSpan(0, frame.CopyCount * VideoFrame.KilobyteSize).CopyTo(block[copiesOffset..]);
            _skillMenu = ReadSkillMenu?.Invoke() ?? default;
            if (!_skillMenu.Battle || !battleBar.Enabled)
                DrawSkillMenu(block[copiesOffset..polygonsOffset], polygons);
            var offset = hasDialog && DialogOffset != default && DialogStart(polygons, rendering.Vertices) >= 0
                ? DialogOffset : default;
            // 办事处的选择框占 y=57..136，保留它的光标和原版输入区域。
            if (offset.Y is > -134 and < 0 && polygons.Exists(p =>
                p.Polygon.Attributes == 0x201F00C0 && p.Polygon.TextureParameters == 0x06107F40 &&
                p.Polygon.PaletteBase == 0xFFC && p.Polygon.Depths[0] == 2096640))
                offset.Y = -135;
            int plate = offset != default ? NameplateStart(polygons, rendering.Vertices) : -1;
            WritePolygons(polygons, rendering.Vertices, MemoryMarshal.Cast<byte, uint>(block[polygonsOffset..]), offset, plate);
            WritePolygons(marginPolygons, rendering.MarginVertices, MemoryMarshal.Cast<byte, uint>(block[marginPolygonsOffset..]));

            SubmitTailTicks = Stopwatch.GetTimestamp() - t3;
            SubmitCopiesBytes = frame.CopyCount * VideoFrame.KilobyteSize;
            SubmitLayoutsCount = frame.LayoutCount;
            bool fastEligible = ComputeFastEligibility(frame);

            // 只在交换引用时短持有锁；present 线程的 TryUpload/插值会读 _frame，必须互斥。
            long lockStart = Stopwatch.GetTimestamp();
            lock (_submittedLock)
            {
                SubmitLockWaitTicks = Stopwatch.GetTimestamp() - lockStart;
                int commitMain = polygons.Count;
                int commitMargin = marginPolygons.Count;
                if (activeBefore != 0 || sortedMain != commitMain || sortedMargin != commitMargin ||
                    sortedMain != headerMainSeen || sortedMargin != headerMarginSeen)
                {
                    Log($"diag: Submit-inconsistency serial={Interlocked.Increment(ref _submitDiagCount)} thread={submitTid} activeBefore={activeBefore} sorted={sortedMain}/{sortedMargin} header={headerMainSeen}/{headerMarginSeen} commit={commitMain}/{commitMargin} size={size} mainOff={polygonsOffset} marginOff={marginPolygonsOffset}");
                }
                _frameBack = _frame;
                _frame = back;
                _hasDialogPlane = hasDialog;
                // GX replay can move the polygon tail and drop appended planes.
                _dialogMoved = _submittedBar.Enabled || offset != default || hideHunterPrompt || hasEffect || hasArt || !bodies.IsEmpty;
                uint placement = (uint)(1 | ((offset.X + 4) << 8) | ((offset.Y + 137) << 16));
                if (plate >= 0) placement |= 2;
                uint planeFlags = hideHunterPrompt ? 4u : hasDialog ? placement : 0u;
                if (hasArt)
                {
                    planeFlags |= 64u;
                    MemoryMarshal.AsBytes<uint>(_artMap).CopyTo(block[artOffset..]);
                }
                if (!bodies.IsEmpty)
                {
                    uint density = bodies.Length == planeBytes ? 1u : bodies.Length == planeBytes * 4 ? 2u : 4u;
                    planeFlags |= 128u | (density << 24);
                    MemoryMarshal.AsBytes<uint>(_spriteDepth).CopyTo(block[bodyOffset..]);
                    bodies.CopyTo(block[(bodyOffset + planeBytes)..]);
                }
                if (hasEffect)
                {
                    planeFlags |= 8u | ((uint)(effectScale - 1) << 4);
                    battleEffect.CopyTo(block[(size - battleEffect.Length)..]);
                }
                BinaryPrimitives.WriteUInt32LittleEndian(block[dialogOffset..], planeFlags);
                if (hasDialog)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(block[(dialogOffset + 4)..], DialogInk);
                    dialog.CopyTo(block[(dialogOffset + 8)..]);
                }
                _frameSize = size;
                _submittedOverlay = overlay;
                _submittedOverlay2 = overlay2;
                _hasSubmittedFrame = true;
                _hasNewFrame = true;
                _submitRevision++;
                _submittedFastEligible = fastEligible;

                var vram = frame.VRAM;
                if (Engine2D.A.ConsumePendingDisplayCapture(out uint capCnt))
                {
                    _framesSinceLastCapture = 0;
                    int bank = (int)((capCnt >> 16) & 3);
                    int midLine = (Video.VisibleLines / 2) * VideoFrame.WordsPerLine;
                    uint vcntWord = frame.Lines[midLine + 66 + (bank / 4)];
                    uint vcnt = (vcntWord >> ((bank & 3) * 8)) & 0xFF;
                    uint mstMask = bank >= 2 ? 7u : 3u;
                    if ((vcnt & 0x80) != 0 && (vcnt & mstMask) == 0)
                    {
                        _dispCapCnt = capCnt;
                        _dispCapArmed = true;
                        uint slotMask = DisplayCaptureSlotMask(capCnt);
                        for (int slot = 0; slot < 16; slot++)
                        {
                            if ((slotMask & (1u << slot)) != 0)
                            {
                                _captureSlotHashes[slot] = SampleVramSlotHash(vram, slot);
                            }
                        }
                    }
                }
                else if (_captureMask != 0)
                {
                    _framesSinceLastCapture++;
                }

                if (_captureMask != 0)
                {
                    int midLine = (Video.VisibleLines / 2) * VideoFrame.WordsPerLine;
                    uint dispA = frame.Lines[midLine];
                    uint dispB = frame.Lines[midLine + Engine2D.WordsPerLine];
                    uint dispModeA = (dispA >> 16) & 3u;
                    uint dispBankA = (dispA >> 18) & 3u;
                    uint bgModeB = dispB & 7u;
                    bool engineBUsesDirectBitmap = bgModeB is 3 or 4 or 5;

                    for (int slot = 0; slot < 16; slot++)
                    {
                        uint bit = 1u << slot;
                        if ((_captureMask & bit) == 0)
                        {
                            continue;
                        }

                        ulong hash = SampleVramSlotHash(vram, slot);
                        if (hash != _captureSlotHashes[slot])
                        {
                            _captureMask &= ~bit;
                            continue;
                        }

                        if (_framesSinceLastCapture >= 6)
                        {
                            int bank = slot >> 2;
                            uint vcntWord = frame.Lines[midLine + 66 + (bank / 4)];
                            uint vcnt = (vcntWord >> ((bank & 3) * 8)) & 0xFF;
                            uint mstMask = bank >= 2 ? 7u : 3u;
                            bool isLcdc = (vcnt & 0x80) != 0 && (vcnt & mstMask) == 0;
                            bool isDirectDisp = dispModeA == 2 && dispBankA == (uint)bank;
                            bool isEngineBBitmap = engineBUsesDirectBitmap && bank == 2 && (vcnt & 0x87) == 0x84;
                            if (!isLcdc && !isDirectDisp && !isEngineBBitmap)
                            {
                                _captureMask &= ~bit;
                            }
                        }
                    }
                }

                // 路线 1 Phase 3:记下 3D 多边形区(主 + 边距,两者连续)的位置。
                _polygonsOffset = polygonsOffset;
                _polygonBytes = (polygons.Count + marginPolygons.Count) * PolygonWords * sizeof(uint);
                _mainPolygonCount = polygons.Count;
                _marginPolygonCount = marginPolygons.Count;
                _submittedSizing = submittedSizing;
                _submittedMargins = submittedMargins;
                _submittedOptions = submittedOptions;
                _submittedScroll = submittedScroll;
                // 方案 A:GX 命令流矩阵插值钩子(内部要求持有 _submittedLock)。
                OnGxSubmit(rendering);
            }
            Volatile.Write(ref _submitActiveThread, 0);
        }
    }

    /// <summary>
    /// 设置战斗进入转场的进度（0..1）；负数表示转场未运行。转场开始时立即调用 0，
    /// 这样 <see cref="Submit"/> 会从第一帧起屏蔽本作的白色闪光增强而保留原始画面供转场扭曲。
    /// </summary>
    public void SetBattleTransitionProgress(float progress)
    {
        bool active = progress >= 0f && progress <= 1f;
        if (active && !_battleTransitionActive)
        {
            _transitionCapturePending = true;
            _transitionFromValid = false;
            _battleHudRevealProgress = -1f;
        }
        else if (!active)
        {
            _transitionCapturePending = false;
            _transitionFromValid = false;
        }
        _battleTransitionProgress = progress;
        _battleTransitionActive = active;
    }

    /// <summary>
    /// 设置战斗开场后下屏四张 HUD 卡片的依次闪入进度（0..1）；负数表示未播放。
    /// </summary>
    public void SetBattleHudRevealProgress(float progress)
    {
        _battleHudRevealProgress = progress;
    }

    /// <summary>
    /// 战斗切换的白闪只靠 A 引擎 BLDCNT/BLDY 与 B 引擎 MASTER_BRIGHT 在整帧上叠加。
    /// 转场期间在已拷贝的 GPU 帧缓冲里剥掉这一层，避免原版的白屏盖住转场。
    /// </summary>
    private static void SuppressBattleFlash(Span<uint> lines)
    {
        const int wordsPerLine = VideoFrame.WordsPerLine;
        const int engineBWords = Engine2D.WordsPerLine;
        const int bldyWord = 21;
        const int masterBrightnessWord = 27;
        const int bldyShift = 0;
        const int masterBrightnessFade = 0x4000;

        if (lines.Length < Video.VisibleLines * wordsPerLine)
        {
            return;
        }

        // 仅识别已经验证过的“全帧白闪”特征，避免误伤普通淡入淡出或战斗内其他亮度设置。
        // A 引擎的 BLDY 与 B 引擎的 MASTER_BRIGHT 在本作里并不是同一帧开始：
        // 白闪初期会先出现 A 引擎 BLDCNT=0x00B7 + BLDY 的白化，过若干帧 B 引擎
        // MASTER_BRIGHT 才切入 (0x4000|factor)。因此两路必须分别判断、分别屏蔽，
        // 不能要求它们一开始就同时成立，否则转场前段仍会露出原版白屏。
        uint bldcnt = lines[20] & 0xFFFF;
        uint factor = (lines[bldyWord] >> bldyShift) & 0x1F;
        uint engineBMaster = lines[engineBWords + masterBrightnessWord] & 0xFFFF;
        bool suppressA = bldcnt == 0x00B7 && factor is >= 1 and <= 16;
        bool suppressB = suppressA && engineBMaster == (masterBrightnessFade | factor);
        if (!suppressA && !suppressB)
        {
            return;
        }

        for (int line = 0; line < Video.VisibleLines; line++)
        {
            int baseOffset = line * wordsPerLine;
            uint lineBldy = lines[baseOffset + bldyWord];
            uint lineMaster = lines[baseOffset + engineBWords + masterBrightnessWord];
            if (suppressA && ((lines[baseOffset + 20] & 0xFFFF) == 0x00B7) && (((lineBldy >> bldyShift) & 0x1F) == factor))
            {
                lines[baseOffset + bldyWord] = lineBldy & 0xFFFF0000u;
            }
            if ((suppressA && (lineMaster & 0xFFFF) == (masterBrightnessFade | factor)) ||
                (suppressB && (lineMaster & 0xFFFF) == engineBMaster))
            {
                lines[baseOffset + engineBWords + masterBrightnessWord] = lineMaster & 0xFFFF0000u;
            }
        }
    }

    /// <summary>
    /// F9 性能录制:<see cref="Present"/> 中 <c>WaitForGPU()</c> 的实测耗时(毫秒)。
    /// 该值大 = CPU 在等 GPU 空闲(典型的 GPU/驱动/垂直同步瓶颈);该值小 = 瓶颈在上游。
    /// </summary>
    public static float LastWaitGpuMs;

    /// <summary>vkQueuePresentKHR 本身的耗时（区分"合成器不收"与"GPU 未完成"）。</summary>
    public static float LastPresentCallMs;

    /// <summary>
    /// F9 性能录制:上一次 <see cref="Present"/> 从开始到 <c>Present(index)</c> 返回的总耗时(毫秒),
    /// 包含等待 GPU、采集交换链图像、录制命令、提交与呈现。
    /// </summary>
    public static float LastPresentMs;

    // Per-present breakdown (diagnostics for interpolation/present pacing on Android).
    public static float LastTryAcquireMs;
    public static float LastRenderFrameMs;
    public static float LastPrepareMs;
    public static float LastUploadMs;
    public static float LastShaderMs;
    public static float LastUploadLockMs;
    public static float LastUploadCopy1Ms;
    public static float LastUploadCopy2Ms;
    public static float LastUploadCrcMs;
    public static float LastUploadCmdMs;
    public static int LastUploadBytes;
    public static float LastRenderWaitFenceMs;

    // ---- 每秒统计：只统计"上一次 Present 实际执行了 RunShader（没有整帧跳过）"的 GPU 等待 ----
    // gpuWaitMs 是单次瞬时值；这里按 present 线程本地采样，避免被大量 0.0ms（去重/未渲染 Present）掩盖。
    private const int GpuSampleCapacity = 1024;
    private readonly double[] _gpuWaitSamples = new double[GpuSampleCapacity];
    private int _gpuWaitSampleCount;
    private int _gpuWaitSampleHead;
    private bool _lastPresentRanShader;
    private bool _thisPresentRanShader;

    private void RecordGpuWaitSample(double waitMs)
    {
        _gpuWaitSamples[_gpuWaitSampleHead] = waitMs;
        _gpuWaitSampleHead = (_gpuWaitSampleHead + 1) % GpuSampleCapacity;
        if (_gpuWaitSampleCount < GpuSampleCapacity)
        {
            _gpuWaitSampleCount++;
        }
    }

    /// <summary>取走并清零上一秒实际运行了 RunShader 的帧的 gpuWait 统计（平均/p95/样本数）。</summary>
    public void TakeGpuWaitStats(out double avgMs, out double p95Ms, out int count)
    {
        count = _gpuWaitSampleCount;
        if (count == 0)
        {
            avgMs = 0;
            p95Ms = 0;
            _gpuWaitSampleHead = 0;
            return;
        }

        var samples = new double[count];
        for (int i = 0; i < count; i++)
        {
            int index = (_gpuWaitSampleHead - count + i + GpuSampleCapacity) % GpuSampleCapacity;
            samples[i] = _gpuWaitSamples[index];
        }

        double sum = 0;
        for (int i = 0; i < count; i++)
        {
            sum += samples[i];
        }

        Array.Sort(samples);
        avgMs = sum / count;
        int p95Index = Math.Clamp((int)Math.Ceiling(count * 0.95) - 1, 0, count - 1);
        p95Ms = samples[p95Index];
        _gpuWaitSampleCount = 0;
        _gpuWaitSampleHead = 0;
    }

    public void TakeFast2DStats(out long fastFrames, out long totalFrames)
    {
        fastFrames = Interlocked.Exchange(ref s_fast2dFrames, 0);
        totalFrames = Interlocked.Exchange(ref s_drawFrameFrames, 0);
    }

    /// <summary>
    /// Shows the latest frame in the window, centered and as big as it fits, with black around it. Keep in mind that
    /// it waits until the display is ready for another picture, so you only need to call it once per refresh.
    /// </summary>
    public void Present(int width, int height)
    {
        if (_swapchain is null)
        {
            throw new InvalidOperationException("This renderer has no window to show frames in.");
        }

        if (width <= 0 || height <= 0)
        {
            return;
        }

        _flightIndex = (_flightIndex + 1) & 1;
        _commandBuffer = _commandBuffers[_flightIndex];
        _fence = _fences[_flightIndex];
        var acquired = _acquiredSemaphores[_flightIndex];
        var otherFence = _fences[1 - _flightIndex];

        long perfStart = Stopwatch.GetTimestamp();
        WaitForFence(_fence);
        CompleteHw3DCheck();
        NotifyGpuIdle();
        HarvestOverlayScreenshot();
        if (_pendingScale3D > 0)
        {
            WaitForFence(otherFence);
            // Scale changes queue on the caller's thread and are applied here, on the thread that owns the command buffer.
            ApplyPendingScale3D();
        }
        long perfWaitEnd = Stopwatch.GetTimestamp();
        if (_lastPresentRanShader)
        {
            RecordGpuWaitSample((perfWaitEnd - perfStart) * 1000.0 / Stopwatch.Frequency);
        }

        _lastPresentRanShader = false;
        _thisPresentRanShader = false;
        LastTryAcquireMs = 0f;
        LastRenderFrameMs = 0f;
        LastPrepareMs = 0f;
        LastUploadMs = 0f;
        LastShaderMs = 0f;
        long acquireStart = Stopwatch.GetTimestamp();
        if (!_swapchain.TryAcquire((uint)width, (uint)height, acquired, out uint index))
        {
            LastTryAcquireMs = (float)((Stopwatch.GetTimestamp() - acquireStart) * 1000.0 / Stopwatch.Frequency);
            return;
        }
        LastTryAcquireMs = (float)((Stopwatch.GetTimestamp() - acquireStart) * 1000.0 / Stopwatch.Frequency);

        var target = _swapchain.ImageAt(index);
        BeginRecording();
        bool usePostFilter = IsPostFilter(_options.Filter) || IsPostFilter(_options.BottomFilter)
            || _options.OverlayLayout is not null;
        Rect2D destination = default;
        Image presentSource = default;
        if (_hasSubmittedFrame && (DebugSkipMask & 1) == 0)
        {
            long renderStart = Stopwatch.GetTimestamp();
            var rendered = RenderFrame(_swapchain.Width, _swapchain.Height, otherFence);
            destination = rendered.Destination;
            presentSource = rendered.Source;
            _lastScreenshotSource = rendered.Source;
            ScheduleOverlayScreenshot(rendered.Source);
            // RenderFrame/TryUpload 会先应用 SetDisplayOptions 的即时覆盖，因此滤镜通道判定必须在它之后。
            // 叠加/画中画布局（CornerOverlay）在存在透明度/黑底裁切/滤镜时才需要后处理合成通道。
            float blackBgScale = Math.Clamp(
                (_options.PipBorderWidth - ViewOptions.MinPipBorderWidth)
                / (float)(ViewOptions.MaxPipBorderWidth - ViewOptions.MinPipBorderWidth),
                0f, 1f);
            bool overlayNeedsFilter = !IsCustom(_sizing) && (_options.OverlayLayout is { } ol
                ? (ol.TopOpacity < 0.999f || ol.BottomOpacity < 0.999f || blackBgScale < 0.999f)
                : (_sizing == ScreenSizing.CornerOverlay && !(_options.InBattle && _options.BattleHudSplit) && blackBgScale < 0.999f));
            usePostFilter = IsPostFilter(_options.Filter) || IsPostFilter(_options.BottomFilter) || overlayNeedsFilter;
            if ((DebugSkipMask & 8) == 0)
            {
                if (usePostFilter)
                {
                    EnsureFilterImage(_swapchain.Width, _swapchain.Height);
                    ClearTarget(_filterImage);
                    if (overlayNeedsFilter)
                    {
                        // 先保留一份只有上屏的画面，后处理用它与下屏做黑底穿透及 alpha 混合。
                        ClearTarget(_underlayImage);
                        Blit(_underlayImage, rendered.Destination, rendered.Source, topOnly: true);
                    }
                }
                else
                {
                    ClearTarget(target);
                }
            }
            LastRenderFrameMs = (float)((Stopwatch.GetTimestamp() - renderStart) * 1000.0 / Stopwatch.Frequency);
        }
        else if ((DebugSkipMask & 8) == 0)
        {
            usePostFilter = IsPostFilter(_options.Filter) || IsPostFilter(_options.BottomFilter)
                || (!IsCustom(_sizing) && _options.OverlayLayout is not null);
            if (usePostFilter)
            {
                EnsureFilterImage(_swapchain.Width, _swapchain.Height);
                ClearTarget(_filterImage);
            }
            else
            {
                ClearTarget(target);
            }
        }

        if (_hasSubmittedFrame && (DebugSkipMask & 2) == 0)
        {
            Blit(usePostFilter ? _filterImage : target, destination, presentSource);
        }

        if (usePostFilter && (DebugSkipMask & 2) == 0)
        {
            ApplyPostFilter(target);
        }

        if (_hooks is null)
        {
            Barrier(target, ImageLayout.TransferDstOptimal, ImageLayout.PresentSrcKhr, AccessFlags.TransferWriteBit, 0, PipelineStageFlags.TransferBit, PipelineStageFlags.BottomOfPipeBit);
        }
        else if ((DebugSkipMask & 4) == 0)
        {
            DrawHooks(_hooks, target, index);
            if (CaptureFinalFrame)
            {
                RecordFinalCapture(target);
            }
        }

        EndRecording();
        SubmitCommands(acquired, _swapchain.RenderedAt(index));
        long presentCallStart = Stopwatch.GetTimestamp();
        _swapchain.Present(index);
        LastPresentCallMs = (float)((Stopwatch.GetTimestamp() - presentCallStart) * 1000.0 / Stopwatch.Frequency);

        // F9 性能录制:两次只读时间戳转换,开销可忽略(单精度毫秒,float 写入天然原子)。
        long perfEnd = Stopwatch.GetTimestamp();
        double perfFreq = Stopwatch.Frequency;
        LastWaitGpuMs = (float)((perfWaitEnd - perfStart) * 1000.0 / perfFreq);
        LastPresentMs = (float)((perfEnd - perfStart) * 1000.0 / perfFreq);
        _lastPresentRanShader = _thisPresentRanShader;
    }

    /// <summary>Draws the latest frame the same way <see cref="Present"/> would for a window of that size, but doesn't show it.</summary>
    public void Render(int width, int height)
    {
        WaitForGPU();
        BeginRecording();
        if (_hasSubmittedFrame)
        {
            var rendered = RenderFrame((uint)width, (uint)height, default);
            _lastScreenshotSource = rendered.Source;
        }

        EndRecording();
        SubmitCommands(default, default);
    }

    /// <summary>Updates layout/filter options on the render thread so changes apply immediately even while paused.</summary>
    public void SetDisplayOptions(ScreenSizing sizing, ViewOptions options)
    {
        lock (_submittedLock)
        {
            _overrideSizing = sizing == ScreenSizing.Auto
                ? (_mainScreenPositions[0] ? ScreenSizing.TopOnly : ScreenSizing.BottomOnly)
                : sizing;
            _overrideOptions = options;
            // 同步更新已提交队列中的选项，防止下一帧 TryUpload() 用旧的 _submittedOptions 覆盖掉刚生效的即时开关。
            _submittedSizing = _overrideSizing;
            _submittedOptions = _overrideOptions;
            _hasDisplayOverride = true;
        }
    }

    /// <summary>
    /// Finds which pixel of the screens is under a point in a window of the given size, going by where
    /// <see cref="Present"/> put them last time. This is how you turn a mouse click into a touch on the touchscreen.
    /// The top screen's pixels are in rows 0 to 191, and the bottom screen's are in rows 192 to 383. Returns
    /// <c>false</c> if the point isn't on either screen.
    /// </summary>
    public bool TryFindPixel(float windowX, float windowY, int windowWidth, int windowHeight, out int x, out int y)
    {
        return FindPixel(windowX, windowY, windowWidth, windowHeight, _sizing, _margins, _scroll, _options, out x, out y);
    }

    internal static bool FindPixel(float windowX, float windowY, int windowWidth, int windowHeight, ScreenSizing sizing, ViewMargins margins, float scroll, out int x, out int y)
    {
        return FindPixel(windowX, windowY, windowWidth, windowHeight, sizing, margins, scroll, default, out x, out y);
    }

    internal static bool FindPixel(float windowX, float windowY, int windowWidth, int windowHeight, ScreenSizing sizing, ViewMargins margins, float scroll, ViewOptions options, out int x, out int y)
    {
        (x, y) = (0, 0);
        var (viewWidth, viewHeight) = ViewSize(sizing, margins, options);
        var picture = Fit((uint)Math.Max(windowWidth, 0), (uint)Math.Max(windowHeight, 0), viewWidth, viewHeight);
        if (picture.Extent.Width == 0 || picture.Extent.Height == 0)
        {
            return false;
        }

        if (IsCustom(sizing))
        {
            bool swapped = sizing == ScreenSizing.CustomSwapped;
            var windowRect = new Rect2D(new Offset2D(0, 0), new Extent2D((uint)Math.Max(windowWidth, 0), (uint)Math.Max(windowHeight, 0)));
            OverlayLayout layout = options.OverlayLayout ?? new OverlayLayout(0.56f, 0.44f, 0.40f, 0.50f, 1f, 1f, 0.04f, 0.06f, 0.52f, 0.65f);
            Rect2D topDst = ComputeNormalizedRect(windowRect, layout.TopX, layout.TopY, layout.TopWidth, layout.TopHeight);
            Rect2D botDst = ComputeNormalizedRect(windowRect, layout.X, layout.Y, layout.Width, layout.Height);
            if (swapped) (topDst, botDst) = (botDst, topDst);

            if (botDst.Extent.Width > 0 && botDst.Extent.Height > 0 &&
                windowX >= botDst.Offset.X && windowX < botDst.Offset.X + botDst.Extent.Width &&
                windowY >= botDst.Offset.Y && windowY < botDst.Offset.Y + botDst.Extent.Height)
            {
                float px = (windowX - botDst.Offset.X) * Width / botDst.Extent.Width;
                float py = (windowY - botDst.Offset.Y) * Video.VisibleLines / botDst.Extent.Height;
                (x, y) = (Math.Clamp((int)px, 0, Width - 1), Math.Clamp((int)py, 0, Video.VisibleLines - 1) + Video.VisibleLines);
                return true;
            }
            if (topDst.Extent.Width > 0 && topDst.Extent.Height > 0 &&
                windowX >= topDst.Offset.X && windowX < topDst.Offset.X + topDst.Extent.Width &&
                windowY >= topDst.Offset.Y && windowY < topDst.Offset.Y + topDst.Extent.Height)
            {
                float topCol = (windowX - topDst.Offset.X) * Width / topDst.Extent.Width;
                float topRow = (windowY - topDst.Offset.Y) * Video.VisibleLines / topDst.Extent.Height;
                (x, y) = (Math.Clamp((int)topCol, 0, Width - 1), Math.Clamp((int)topRow, 0, Video.VisibleLines - 1));
                return true;
            }
            return false;
        }

        if (IsCornerOverlay(sizing))
        {
            bool swapped = sizing == ScreenSizing.CornerOverlaySwapped;
            if (!(options.InBattle && options.BattleHudSplit && !swapped && options.OverlayLayout is null))
            {
                var pip = !swapped && options.OverlayLayout is OverlayLayout layout
                    ? ComputeOverlayRect(picture, layout)
                    : ComputePipRect(picture, (uint)Math.Max(windowWidth, 0), (uint)Math.Max(windowHeight, 0), options);
                if (pip.Extent.Width > 0 && pip.Extent.Height > 0 &&
                    windowX >= pip.Offset.X && windowX < pip.Offset.X + pip.Extent.Width &&
                    windowY >= pip.Offset.Y && windowY < pip.Offset.Y + pip.Extent.Height)
                {
                    float px = (windowX - pip.Offset.X) * Width / pip.Extent.Width;
                    float py = (windowY - pip.Offset.Y) * Video.VisibleLines / pip.Extent.Height;
                    (x, y) = (Math.Clamp((int)px, 0, Width - 1), Math.Clamp((int)py, 0, Video.VisibleLines - 1) + (swapped ? 0 : Video.VisibleLines));
                    return true;
                }
            }

            if (!swapped && options.OverlayLayout is OverlayLayout topLayout)
            {
                Rect2D topArea = ComputeOverlayTopRect(picture, topLayout);
                if (windowX < topArea.Offset.X || windowX >= topArea.Offset.X + topArea.Extent.Width ||
                    windowY < topArea.Offset.Y || windowY >= topArea.Offset.Y + topArea.Extent.Height)
                {
                    return false;
                }
                float topCol = (windowX - topArea.Offset.X) * Width / topArea.Extent.Width;
                float topRow = (windowY - topArea.Offset.Y) * Video.VisibleLines / topArea.Extent.Height;
                (x, y) = (Math.Clamp((int)topCol, 0, Width - 1), Math.Clamp((int)topRow, 0, Video.VisibleLines - 1));
                return true;
            }

            float mCol = ((windowX - picture.Offset.X) * viewWidth / picture.Extent.Width) - margins.Width;
            float mRow = ((windowY - picture.Offset.Y) * viewHeight / picture.Extent.Height);
            if (mCol < 0 || mCol >= Width || mRow < 0 || mRow >= Video.VisibleLines)
            {
                return false;
            }
            (x, y) = ((int)mCol, (int)mRow + (swapped ? Video.VisibleLines : 0));
            return true;
        }

        if (IsHorizontal(sizing))
        {
            uint topW = Width + (2 * margins.Width); // 上屏保留 16:9 扩展;下屏始终用原始 256 像素
            float viewX = (windowX - picture.Offset.X) * viewWidth / picture.Extent.Width;
            float viewY = (windowY - picture.Offset.Y) * viewHeight / picture.Extent.Height;
            if (viewX < 0 || viewX >= viewWidth || viewY < 0 || viewY >= viewHeight)
            {
                return false;
            }

            // 每块屏按自己的比例系数渲染;这里做 Blit 的逆映射,保证触摸点仍落在正确的 NDS 像素上。
            var (topScale, bottomScale) = options.HorizontalScales();
            double topWidth = topW * topScale;
            bool onRight = viewX >= topWidth;
            double scale = onRight ? bottomScale : topScale;
            double localX = onRight ? viewX - topWidth : viewX;
            double screenHeight = Video.VisibleLines * scale;
            double otherScale = onRight ? topScale : bottomScale;
            int smallPos = scale < otherScale ? Math.Clamp(options.HorizontalSmallPos, 0, 2) : 1;
            double screenTop = HorizontalScreenTop(viewHeight, screenHeight, smallPos);
            bool isBottom = sizing == ScreenSizing.Horizontal ? onRight : !onRight;
            // 上屏按含扩展宽度换算并扣掉边距;下屏源区已裁掉扩展像素,直接按原始 256 列换算。
            float col = (float)(localX / scale) - (isBottom ? 0 : margins.Width);
            float screenRow = (float)((viewY - screenTop) / scale);
            if (col < 0 || col >= Width || screenRow < 0 || screenRow >= Video.VisibleLines)
            {
                return false;
            }
            (x, y) = ((int)col, (int)screenRow + (isBottom ? Video.VisibleLines : 0));
            return true;
        }

        float column = ((windowX - picture.Offset.X) * viewWidth / picture.Extent.Width) - ShownMargin(sizing, margins);
        float row = (windowY - picture.Offset.Y) * viewHeight / picture.Extent.Height;
        if (column < 0 || column >= Width || row < 0 || row >= viewHeight)
        {
            return false;
        }

        float firstRow = sizing switch
        {
            ScreenSizing.BottomOnly => Video.VisibleLines,
            ScreenSizing.Scrolled or ScreenSizing.Cropped => scroll,
            _ => 0,
        };

        (x, y) = ((int)column, (int)(row + firstRow));
        return true;
    }

    /// <summary>Returns the last picture that was drawn, before it got scaled to fit the window. Returns null if nothing has been drawn yet.</summary>
    public Screenshot? TakeScreenshot()
    {
        var screenshotSource = _lastScreenshotSource.Handle != 0 ? _lastScreenshotSource : _output;
        if (screenshotSource.Handle == 0)
        {
            return null;
        }

        int size = (int)(_outputWidth * _outputHeight * 4);
        var buffer = CreateBuffer(size, BufferUsageFlags.TransferDstBit, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, out var memory);
        try
        {
            WaitForGPU();
            BeginRecording();
            var region = new BufferImageCopy
            {
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageExtent = new Extent3D(_outputWidth, _outputHeight, 1),
            };
            _vulkan.Api.CmdCopyImageToBuffer(_commandBuffer, screenshotSource, ImageLayout.TransferSrcOptimal, buffer, 1, &region);
            EndRecording();

            SubmitCommands(default, default);
            WaitForGPU();

            void* mapped;
            VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, memory, 0, (ulong)size, 0, &mapped), "vkMapMemory");
            byte[] pixels = new ReadOnlySpan<byte>(mapped, size).ToArray();
            _vulkan.Api.UnmapMemory(_vulkan.Device, memory);
            return new Screenshot((int)_outputWidth, (int)_outputHeight, pixels);
        }
        finally
        {
            _vulkan.Api.DestroyBuffer(_vulkan.Device, buffer, null);
            _vulkan.Api.FreeMemory(_vulkan.Device, memory, null);
        }
    }

    /// <summary>
    /// 读取最近一次 <see cref="Present"/> 在 UI 绘制后捕获的最终画面。仅在 <see cref="CaptureFinalFrame"/> 为真时有效。
    /// </summary>
    public Screenshot? TakeFinalScreenshot()
    {
        if (!_finalCapturePending || _finalCaptureBuffer.Handle == 0)
        {
            return null;
        }

        _finalCapturePending = false;
        WaitForGPU();
        void* mapped;
        VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _finalCaptureMemory, 0, (ulong)_finalCaptureSize, 0, &mapped), "vkMapMemory");
        byte[] pixels = new ReadOnlySpan<byte>(mapped, _finalCaptureSize).ToArray();
        _vulkan.Api.UnmapMemory(_vulkan.Device, _finalCaptureMemory);
        return new Screenshot((int)_finalCaptureWidth, (int)_finalCaptureHeight, pixels);
    }

    private void RecordFinalCapture(Image target)
    {
        uint width = _swapchain!.Width;
        uint height = _swapchain.Height;
        int size = (int)(width * height * 4);
        if (_finalCaptureBuffer.Handle == 0 || _finalCaptureSize != size)
        {
            if (_finalCaptureBuffer.Handle != 0)
            {
                _vulkan.Api.DestroyBuffer(_vulkan.Device, _finalCaptureBuffer, null);
                _vulkan.Api.FreeMemory(_vulkan.Device, _finalCaptureMemory, null);
                _finalCaptureBuffer = default;
                _finalCaptureMemory = default;
            }
            _finalCaptureBuffer = CreateBuffer(size, BufferUsageFlags.TransferDstBit, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, out _finalCaptureMemory);
            _finalCaptureSize = size;
        }

        Barrier(target, ImageLayout.ColorAttachmentOptimal, ImageLayout.TransferSrcOptimal, AccessFlags.ColorAttachmentWriteBit, AccessFlags.TransferReadBit, PipelineStageFlags.ColorAttachmentOutputBit, PipelineStageFlags.TransferBit);
        var region = new BufferImageCopy
        {
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageExtent = new Extent3D(width, height, 1),
        };
        _vulkan.Api.CmdCopyImageToBuffer(_commandBuffer, target, ImageLayout.TransferSrcOptimal, _finalCaptureBuffer, 1, &region);
        Barrier(target, ImageLayout.TransferSrcOptimal, ImageLayout.PresentSrcKhr, AccessFlags.TransferReadBit, 0, PipelineStageFlags.TransferBit, PipelineStageFlags.BottomOfPipeBit);
        _finalCaptureWidth = width;
        _finalCaptureHeight = height;
        _finalCapturePending = true;
    }

    private static ulong SampleVramSlotHash(ReadOnlySpan<byte> vram, int slot)
    {
        int baseOffset = slot * 0x8000;
        if (baseOffset + 0x8000 > vram.Length)
        {
            return 0;
        }

        // 完整 32KB 64-bit FNV-1a 哈希（仅在 _captureMask != 0 或捕获触发时运行，平时零开销）
        ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(vram.Slice(baseOffset, 0x8000));
        ulong hash = 14695981039346656037ul;
        for (int i = 0; i < words.Length; i++)
        {
            hash ^= words[i];
            hash *= 1099511628211ul;
        }

        return hash;
    }

    private static uint DisplayCaptureSlotMask(uint capCnt)
    {
        int bank = (int)((capCnt >> 16) & 3);
        int writeOffset = (int)((capCnt >> 18) & 3) * 0x8000;
        int sizeMode = (int)((capCnt >> 20) & 3);
        int sizeBytes = sizeMode switch
        {
            0 => 128 * 128 * 2,
            1 => 256 * 64 * 2,
            2 => 256 * 128 * 2,
            _ => 256 * 192 * 2,
        };

        uint mask = 0;
        int slots = (sizeBytes + 0x7FFF) / 0x8000;
        int firstSlot = writeOffset / 0x8000;
        for (int i = 0; i < slots; i++)
        {
            int slotInBank = (firstSlot + i) & 3;
            mask |= 1u << (bank * 4 + slotInBank);
        }

        return mask;
    }

    /// <summary>
    /// 请求在正常呈现流程里顺带抓取一张供叠加布局指纹使用的截图。
    /// 不额外提交命令、不阻塞等待 GPU；下一次 Present 完成后用 <see cref="ConsumeOverlayScreenshot"/> 取走结果。
    /// </summary>
    public bool RequestOverlayScreenshot()
    {
        if (_overlayScreenshotReady is not null || _overlayScreenshotRequested || _overlayScreenshotInFlight)
        {
            return false;
        }
        _overlayScreenshotRequested = true;
        return true;
    }

    /// <summary>取走已完成的异步指纹截图；没有新结果时返回 null。</summary>
    public Screenshot? ConsumeOverlayScreenshot()
    {
        var result = _overlayScreenshotReady;
        _overlayScreenshotReady = null;
        return result;
    }

    /// <summary>丢弃尚未完成或已完成但未取走的异步指纹截图（编辑布局、暂停或离开叠加视口时使用）。</summary>
    public void CancelOverlayScreenshot()
    {
        _overlayScreenshotRequested = false;
        _overlayScreenshotReady = null;
        if (_overlayScreenshotInFlight)
        {
            _overlayScreenshotDiscardInFlight = true;
        }
    }

    private void ScheduleOverlayScreenshot(Image source)
    {
        if (!_overlayScreenshotRequested || _overlayScreenshotInFlight || _overlayScreenshotReady is not null)
        {
            return;
        }
        if (source.Handle == 0 || _outputWidth == 0 || _outputHeight == 0)
        {
            return;
        }
        long byteCount = (long)_outputWidth * _outputHeight * 4;
        if (byteCount <= 0 || byteCount > int.MaxValue)
        {
            return;
        }
        int size = (int)byteCount;
        EnsureOverlayScreenshotBuffer(size);
        var region = new BufferImageCopy
        {
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageExtent = new Extent3D(_outputWidth, _outputHeight, 1),
        };
        _vulkan.Api.CmdCopyImageToBuffer(_commandBuffer, source, ImageLayout.TransferSrcOptimal, _overlayScreenshotBuffer, 1, &region);
        _overlayScreenshotWidth = (int)_outputWidth;
        _overlayScreenshotHeight = (int)_outputHeight;
        _overlayScreenshotRequested = false;
        _overlayScreenshotInFlight = true;
        _overlayScreenshotDiscardInFlight = false;
    }

    private void EnsureOverlayScreenshotBuffer(int size)
    {
        if (_overlayScreenshotBuffer.Handle != 0 && _overlayScreenshotCapacity >= size)
        {
            return;
        }
        DestroyOverlayScreenshotBuffer();
        _overlayScreenshotBuffer = CreateBuffer(size, BufferUsageFlags.TransferDstBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit | MemoryPropertyFlags.HostCachedBit, out _overlayScreenshotMemory);
        void* mapped;
        VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _overlayScreenshotMemory, 0, (ulong)size, 0, &mapped), "vkMapMemory");
        _overlayScreenshotMapped = (byte*)mapped;
        _overlayScreenshotCapacity = size;
    }

    private void HarvestOverlayScreenshot()
    {
        if (!_overlayScreenshotInFlight)
        {
            return;
        }
        _overlayScreenshotInFlight = false;
        if (_overlayScreenshotDiscardInFlight)
        {
            _overlayScreenshotDiscardInFlight = false;
            return;
        }
        int width = _overlayScreenshotWidth;
        int height = _overlayScreenshotHeight;
        int size = width * height * 4;
        if (size <= 0 || _overlayScreenshotMapped is null || size > _overlayScreenshotCapacity)
        {
            return;
        }
        // Overlay fingerprints only use the bottom-screen half. Copy just that half so
        // cached-memory readback stays well below a frame budget.
        int bottomTop = height / 2;
        int bottomHeight = height - bottomTop;
        int bottomOffset = bottomTop * width * 4;
        int bottomSize = bottomHeight * width * 4;
        if (bottomSize <= 0 || bottomOffset + bottomSize > size)
        {
            return;
        }
        if (_overlayScreenshotPixels is null || _overlayScreenshotPixels.Length != bottomSize)
        {
            _overlayScreenshotPixels = new byte[bottomSize];
        }
        new ReadOnlySpan<byte>(_overlayScreenshotMapped + bottomOffset, bottomSize).CopyTo(_overlayScreenshotPixels);
        _overlayScreenshotReady = new Screenshot(width, bottomHeight, _overlayScreenshotPixels) { PixelsStartAtBottom = true };
    }

    private void DestroyOverlayScreenshotBuffer()
    {
        if (_overlayScreenshotMapped is not null)
        {
            _vulkan.Api.UnmapMemory(_vulkan.Device, _overlayScreenshotMemory);
            _overlayScreenshotMapped = null;
        }
        if (_overlayScreenshotBuffer.Handle != 0)
        {
            _vulkan.Api.DestroyBuffer(_vulkan.Device, _overlayScreenshotBuffer, null);
            _overlayScreenshotBuffer = default;
        }
        if (_overlayScreenshotMemory.Handle != 0)
        {
            _vulkan.Api.FreeMemory(_vulkan.Device, _overlayScreenshotMemory, null);
            _overlayScreenshotMemory = default;
        }
        _overlayScreenshotCapacity = 0;
    }

    /// <summary>
    /// 取得叠加视口编辑器的起始布局：已有自定义布局时沿用，否则取当前普通 PiP 的位置并转成归一化坐标。
    /// </summary>
    public bool TryGetOverlayEditorLayout(out OverlayLayout layout)
    {
        layout = default;
        if (_swapchain is null || _sizing != ScreenSizing.CornerOverlay)
        {
            return false;
        }
        if (_options.OverlayLayout is OverlayLayout existing)
        {
            layout = existing;
            return true;
        }
        var (viewWidth, viewHeight) = ViewSize(_sizing, _margins, _options);
        var picture = Fit(_swapchain.Width, _swapchain.Height, viewWidth, viewHeight);
        if (picture.Extent.Width == 0 || picture.Extent.Height == 0)
        {
            return false;
        }
        var pip = ComputePipRect(picture, _swapchain.Width, _swapchain.Height, _options);
        layout = new OverlayLayout(
            (pip.Offset.X - picture.Offset.X) / (float)picture.Extent.Width,
            (pip.Offset.Y - picture.Offset.Y) / (float)picture.Extent.Height,
            pip.Extent.Width / (float)picture.Extent.Width,
            pip.Extent.Height / (float)picture.Extent.Height);
        return true;
    }

    /// <summary>把窗口像素坐标映射到完整游戏画面的归一化坐标（含黑边时为 false）。</summary>
    public bool TryMapOverlayWindowPoint(float windowPixelX, float windowPixelY, out float normalizedX, out float normalizedY, bool clamp = false)
    {
        (normalizedX, normalizedY) = (0f, 0f);
        if (_swapchain is null || _sizing != ScreenSizing.CornerOverlay)
        {
            return false;
        }
        var (viewWidth, viewHeight) = ViewSize(_sizing, _margins, _options);
        var picture = Fit(_swapchain.Width, _swapchain.Height, viewWidth, viewHeight);
        if (picture.Extent.Width == 0 || picture.Extent.Height == 0)
        {
            return false;
        }
        normalizedX = (windowPixelX - picture.Offset.X) / picture.Extent.Width;
        normalizedY = (windowPixelY - picture.Offset.Y) / picture.Extent.Height;
        if (clamp)
        {
            normalizedX = Math.Clamp(normalizedX, 0f, 1f);
            normalizedY = Math.Clamp(normalizedY, 0f, 1f);
            return true;
        }
        return normalizedX >= 0f && normalizedX <= 1f && normalizedY >= 0f && normalizedY <= 1f;
    }

    public void Dispose()
    {
        _vulkan.Api.DeviceWaitIdle(_vulkan.Device);
        SavePipelineCache();
        if (_pipelineCache.Handle != 0)
        {
            _vulkan.Api.DestroyPipelineCache(_vulkan.Device, _pipelineCache, null);
            _pipelineCache = default;
        }
        if (_hooksInitialized)
        {
            _hooks!.Deinit();
        }

        _swapchain?.Dispose();
        for (int i = 0; i < MaxFramesInFlight; i++)
        {
            if (_acquiredSemaphores[i].Handle != 0)
            {
                _vulkan.Api.DestroySemaphore(_vulkan.Device, _acquiredSemaphores[i], null);
            }
        }
        DestroyPipBorder();
        DestroyBackdrop();
        DestroyOutput();
        DestroyHw3DResources();
        DestroyOverlayScreenshotBuffer();
        DestroyFilterImage();
        DestroyTransitionImage();
        DestroyBuffers();
        if (_finalCaptureBuffer.Handle != 0)
        {
            _vulkan.Api.DestroyBuffer(_vulkan.Device, _finalCaptureBuffer, null);
            _vulkan.Api.FreeMemory(_vulkan.Device, _finalCaptureMemory, null);
            _finalCaptureBuffer = default;
            _finalCaptureMemory = default;
        }
        for (int i = 0; i < MaxFramesInFlight; i++)
        {
            if (_fences[i].Handle != 0)
            {
                _vulkan.Api.DestroyFence(_vulkan.Device, _fences[i], null);
            }
        }
        ReleaseArt();
        if (_vramCaptureBuffer.Handle != 0)
        {
            _vulkan.Api.DestroyBuffer(_vulkan.Device, _vramCaptureBuffer, null);
            _vulkan.Api.FreeMemory(_vulkan.Device, _vramCaptureMemory, null);
            _vramCaptureBuffer = default;
            _vramCaptureMemory = default;
        }
        DestroyHwCompositeResources();
        _vulkan.Api.DestroyCommandPool(_vulkan.Device, _commandPool, null);
        _vulkan.Api.DestroyDescriptorPool(_vulkan.Device, _marginDescriptorPool, null);
        _vulkan.Api.DestroyDescriptorPool(_vulkan.Device, _filterDescriptorPool, null);
        _vulkan.Api.DestroyDescriptorPool(_vulkan.Device, _transitionDescriptorPool, null);
        _vulkan.Api.DestroyDescriptorPool(_vulkan.Device, _descriptorPool, null);
        _vulkan.Api.DestroyBuffer(_vulkan.Device, _renderingBuffer, null);
        _vulkan.Api.FreeMemory(_vulkan.Device, _renderingMemory, null);
        _vulkan.Api.DestroyPipeline(_vulkan.Device, _fillMargins, null);
        _vulkan.Api.DestroyPipeline(_vulkan.Device, _filterPipeline, null);
        _vulkan.Api.DestroyPipeline(_vulkan.Device, _transitionPipeline, null);
        _vulkan.Api.DestroyPipeline(_vulkan.Device, _rasterize, null);
        _vulkan.Api.DestroyPipeline(_vulkan.Device, _finishRendering, null);
        _vulkan.Api.DestroyPipeline(_vulkan.Device, _drawFrame, null);
        if (_hasFastPipeline)
        {
            _vulkan.Api.DestroyPipeline(_vulkan.Device, _drawFrameFast, null);
        }
        if (_hasObjPipeline)
        {
            _vulkan.Api.DestroyPipeline(_vulkan.Device, _drawObj, null);
        }
        if (_hasCaptureDisplay)
        {
            _vulkan.Api.DestroyPipeline(_vulkan.Device, _captureDisplay, null);
        }
        _vulkan.Api.DestroyPipelineLayout(_vulkan.Device, _marginPipelineLayout, null);
        _vulkan.Api.DestroyPipelineLayout(_vulkan.Device, _filterPipelineLayout, null);
        _vulkan.Api.DestroyPipelineLayout(_vulkan.Device, _transitionPipelineLayout, null);
        _vulkan.Api.DestroyPipelineLayout(_vulkan.Device, _pipelineLayout, null);
        _vulkan.Api.DestroyDescriptorSetLayout(_vulkan.Device, _marginDescriptorSetLayout, null);
        _vulkan.Api.DestroyDescriptorSetLayout(_vulkan.Device, _filterDescriptorSetLayout, null);
        _vulkan.Api.DestroyDescriptorSetLayout(_vulkan.Device, _transitionDescriptorSetLayout, null);
        _vulkan.Api.DestroyDescriptorSetLayout(_vulkan.Device, _descriptorSetLayout, null);
        _vulkan.Dispose();
    }

    internal delegate ReadOnlySpan<byte> OAMOfLine(int line, int engine);

    private static void FindObjectLinesSingleLayout(VideoFrame frame, Span<uint> objectLines)
    {
        objectLines.Clear();
        for (int engine = 0; engine < Engines; engine++)
        {
            ReadOnlySpan<ushort> oam = MemoryMarshal.Cast<byte, ushort>(frame.OnLine(0, OAMKilobyte + engine));
            for (int n = 0; n < ObjectCount; n++)
            {
                ushort attribute0 = oam[n * 4];
                ushort attribute1 = oam[(n * 4) + 1];
                bool isAffine = (attribute0 & 0x100) != 0;
                bool isDisabledOrDoubleSize = (attribute0 & 0x200) != 0;
                int shape = attribute0 >> 14;
                if ((!isAffine && isDisabledOrDoubleSize) || shape == 3)
                {
                    continue;
                }

                int height = ObjectHeights[(shape * 4) + (attribute1 >> 14)] * (isAffine && isDisabledOrDoubleSize ? 2 : 1);
                int yStart = attribute0 & 0xFF;
                uint bit = 1u << (n & 31);
                int group = n >> 5;
                for (int dy = 0; dy < height; dy++)
                {
                    int line = (yStart + dy) & 0xFF;
                    if (line < Video.VisibleLines)
                    {
                        objectLines[(((line * Engines) + engine) * ObjectGroups) + group] |= bit;
                    }
                }
            }
        }
    }

    internal static void FindObjectLines(OAMOfLine oamOfLine, Span<uint> objectLines)
    {
        objectLines.Clear();
        for (int line = 0; line < Video.VisibleLines; line++)
        {
            for (int engine = 0; engine < Engines; engine++)
            {
                // 每行每引擎只做一次 span → ushort 转换，之后按下标读，避免每个对象都切一次 span。
                // 原来 192 行 × 2 引擎 × 128 个对象要切约 98k 次子 span，是 Submit 里最贵的一段。
                ReadOnlySpan<ushort> oam = MemoryMarshal.Cast<byte, ushort>(oamOfLine(line, engine));
                for (int n = 0; n < ObjectCount; n++)
                {
                    ushort attribute0 = oam[n * 4];
                    ushort attribute1 = oam[(n * 4) + 1];
                    bool isAffine = (attribute0 & 0x100) != 0;
                    bool isDisabledOrDoubleSize = (attribute0 & 0x200) != 0;
                    int shape = attribute0 >> 14;
                    if ((!isAffine && isDisabledOrDoubleSize) || shape == 3)
                    {
                        continue;
                    }

                    int height = ObjectHeights[(shape * 4) + (attribute1 >> 14)] * (isAffine && isDisabledOrDoubleSize ? 2 : 1);
                    if (((line - (attribute0 & 0xFF)) & 0xFF) < height)
                    {
                        objectLines[(((line * Engines) + engine) * ObjectGroups) + (n / 32)] |= 1u << (n % 32);
                    }
                }
            }
        }
    }

    /// <summary>
    /// A2:排序 + 包围盒。3D 内部渲染倍率 &gt; 1 时顶点屏幕坐标已是高分辨率行号(最大 192*8=1536),
    /// 而 <see cref="SortedPolygon.SortKey"/> 是 <c>(Bottom &lt;&lt; 8) | Top</c>,只装得下 8 位的 Top,
    /// 会溢出并污染 Bottom 字段;另外 <c>YSorting.From</c> 用 192 作 top 初值哨兵,高分辨率下会把 top
    /// 错误钳制到 192。因此 scale3D &gt; 1 时在这里按顶点重算包围盒并用 16 位字段排序;
    /// scale3D == 1 时完全走 <see cref="YSorting.Sort"/>,与原版逐位一致。
    /// </summary>
    private readonly List<SortedPolygon> _sortMainResult = new(2048);
    private readonly List<SortedPolygon> _sortMarginResult = new(4096);

    /// <summary>帧级快速 2D 路由条件：mode 0/1、无马赛克、所有启用 BG 都是文字/3D（无 affine/bitmap 回落层）。</summary>
    private static bool ComputeFastEligibility(VideoFrame frame)
    {
        const int wordsPerLine = VideoFrame.WordsPerLine;
        const int engineWords = 33;
        for (int line = 0; line < Video.VisibleLines; line++)
        {
            for (int engine = 0; engine < 2; engine++)
            {
                int baseIndex = (line * wordsPerLine) + (engine * engineWords);
                uint dispcnt = frame.Lines[baseIndex];
                uint mode = dispcnt & 7u;
                if (mode > 1u)
                {
                    return false;
                }

                for (int bg = 0; bg < 4; bg++)
                {
                    if ((dispcnt & (0x100u << bg)) == 0)
                    {
                        continue;
                    }

                    uint control = (frame.Lines[baseIndex + 2 + (bg >> 1)] >> ((bg & 1) * 16)) & 0xFFFFu;
                    if ((control & 0x40u) != 0)
                    {
                        return false;
                    }

                    bool is3d = engine == 0 && bg == 0 && (dispcnt & 0x08u) != 0;
                    if (!is3d && mode == 1u && bg == 3)
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private List<SortedPolygon> SortPolygons(
        IReadOnlyList<GeometryEngine.Polygon> input,
        IReadOnlyList<GeometryEngine.Vertex> vertices,
        uint? swapParameters,
        List<SortedPolygon> destination)
    {
        if (Scale3D <= 1)
        {
            YSorting.SortInto(input, vertices, swapParameters, destination);
            return destination;
        }

        // YSorting.ManualSort 是 private const,这里按同值展开(1u << 0)。
        const uint manualSort = 1u;
        bool isManual = ((swapParameters ?? 0) & manualSort) != 0;
        var opaque = t_sortOpaqueScratch ??= new List<SortedPolygon>(1024);
        var translucent = t_sortTranslucentScratch ??= new List<SortedPolygon>(512);
        opaque.Clear();
        translucent.Clear();

        for (int i = 0; i < input.Count; i++)
        {
            var polygon = FixBounds(SortedPolygon.From(input[i], vertices), vertices);
            if (polygon.HasZeroW)
            {
                continue;
            }

            if (polygon.IsTranslucent)
            {
                translucent.Add(polygon);
            }
            else
            {
                opaque.Add(polygon);
            }
        }

        destination.Clear();
        if (destination.Capacity < opaque.Count + translucent.Count)
        {
            destination.Capacity = opaque.Count + translucent.Count;
        }

        SortByHighResKeyInto(opaque, destination);
        if (isManual)
        {
            for (int i = 0; i < translucent.Count; i++)
            {
                destination.Add(translucent[i]);
            }
        }
        else
        {
            SortByHighResKeyInto(translucent, destination);
        }

        return destination;
    }

    private static void SortByHighResKeyInto(List<SortedPolygon> source, List<SortedPolygon> destination)
    {
        int count = source.Count;
        if (count == 0)
        {
            return;
        }

        if (count == 1)
        {
            destination.Add(source[0]);
            return;
        }

        var entries = t_sortEntries;
        if (entries is null || entries.Length < count)
        {
            entries = new SortEntry[Math.Max(count, 2048)];
            t_sortEntries = entries;
        }

        for (int i = 0; i < count; i++)
        {
            entries[i] = new SortEntry(HighResSortKey(source[i]), i);
        }

        Array.Sort(entries, 0, count, SortEntryComparer.Instance);
        for (int i = 0; i < count; i++)
        {
            destination.Add(source[entries[i].Index]);
        }
    }

    /// <summary>用真实顶点重算 top/bottom 与上下顶点索引,修掉 192 哨兵在高分辨率下的钳制。</summary>
    private static SortedPolygon FixBounds(SortedPolygon polygon, IReadOnlyList<GeometryEngine.Vertex> vertices)
    {
        int top = int.MaxValue;
        int bottom = int.MinValue;
        int topVertex = 0;
        int bottomVertex = 0;
        int bottomX = 0;
        var indices = polygon.Polygon.Vertices;
        for (int i = 0; i < indices.Length; i++)
        {
            var vertex = vertices[indices[i]];
            if (vertex.ScreenY < top)
            {
                top = vertex.ScreenY;
                topVertex = i;
            }

            if (vertex.ScreenY > bottom || (vertex.ScreenY == bottom && vertex.ScreenX > bottomX))
            {
                bottom = vertex.ScreenY;
                bottomX = vertex.ScreenX;
                bottomVertex = i;
            }
        }

        if (top > bottom)
        {
            return polygon with { Top = 0, Bottom = 0 };
        }

        return polygon with { Top = top, Bottom = bottom, TopVertex = topVertex, BottomVertex = bottomVertex };
    }

    /// <summary>16 位 Top / 16 位 Bottom 的排序键,高分辨率下不会互相污染。</summary>
    private static long HighResSortKey(SortedPolygon polygon) => ((long)polygon.Bottom << 16) | (uint)polygon.Top;

    private static bool IsHunterPrompt(SortedPolygon item)
    {
        var p = item.Polygon;
        return p.Vertices.Length == 4 && (p.Attributes,p.TextureParameters,p.PaletteBase,p.Depths[0]) is
            (0x301F00C0,0x061060C6,0xF0C,1048064) or // 正文框
            (0x201F00C0,0x06106212,0xF15,2096640) or // 名牌
            (0x311F00C0,0x2C907FF6,0xFFF,982528);   // 翻页箭头
    }

    public int DialogTint { get; set; }
    public int? DialogColor { get; set; }
    public int DialogInk { get; set; } = 0xFFFFFF;
    public (int X,int Y) DialogOffset { get; set; }
    private bool _hasDialogPlane;
    private bool _dialogMoved;

    // 仅验证过猎人办事处的三片名牌。不能把同层菜单或其他 BG1 内容一起移走。
    private int NameplateStart(List<SortedPolygon> polygons, IReadOnlyList<GeometryEngine.Vertex> vertices)
    {
        ReadOnlySpan<int> xs = [4,20,76,92];
        for (int i=polygons.Count-3; i>=0; i--)
        {
            int j=0;
            for (;j<3;j++)
            {
                var p = polygons[i+j].Polygon;
                if (p.TextureParameters != 0x06106212 || p.Attributes != 0x201F00C0 ||
                    p.PaletteBase != 0xF15 || p.Vertices.Length != 4 || p.Depths[0] != 2096640) break;
                var a = vertices[p.Vertices[0]];
                var b = vertices[p.Vertices[2]];
                if (a.ScreenX != xs[j]*Scale3D || b.ScreenX != xs[j+1]*Scale3D ||
                    a.ScreenY/Scale3D is <114 or >115 || b.ScreenY/Scale3D != 139) break;
            }
            if (j==3) return i;
        }
        return -1;
    }

    // 只识别合并中文版底部正文框。完整九块通过后才改提交副本，不碰原顶点。
    private int DialogStart(List<SortedPolygon> polygons, IReadOnlyList<GeometryEngine.Vertex> vertices)
    {
        ReadOnlySpan<int> xs = [4,20,236,252];
        ReadOnlySpan<int> ys = [137,153,175,191];
        for (int i=polygons.Count-9; i>=0; i--)
        {
            if (polygons[i].Polygon.TextureParameters != 0x061060C6) continue;
            int occupied = 0;
            for (int j=0; j<9; j++)
            {
                var p = polygons[i+j].Polygon;
                if (p.Attributes != 0x301F00C0 || p.TextureParameters != 0x061060C6 ||
                    p.PaletteBase != 0xF0C || p.Vertices.Length != 4 || p.Depths[0] != 1048064) break;
                var first = vertices[p.Vertices[0]];
                int col = xs.IndexOf((int)first.ScreenX / Scale3D);
                int row = ys.IndexOf((int)first.ScreenY / Scale3D);
                if (col is < 0 or > 2 || row is < 0 or > 2) break;
                int k = 0;
                for (; k<4; k++)
                {
                    var v = vertices[p.Vertices[k]];
                    if (v.ScreenX != xs[col+(k>=2 ? 1 : 0)]*Scale3D ||
                        v.ScreenY/Scale3D != ys[row+(k is 1 or 2 ? 1 : 0)]) break;
                }
                if (k != 4) break;
                occupied |= 1 << (row*3+col);
            }
            if (occupied == 0x1FF) return i;
        }
        return -1;
    }

    private void WritePolygons(List<SortedPolygon> polygons, IReadOnlyList<GeometryEngine.Vertex> vertices, Span<uint> destination,
        (int X,int Y) offset = default, int plate = -1)
    {
        static uint Color(byte r, byte g, byte b) => FinalColor(r) | (FinalColor(g)<<10) | (FinalColor(b)<<20);
        uint tint = DialogTint switch
        {
            1 => Color(63,12,62), 2 => Color(18,36,63),
            3 => Color(63,32,14), 4 => Color(16,42,32), _ => 0u
        };
        if (DialogColor is int rgb) tint = Color((byte)(rgb >> 18), (byte)((rgb >> 10)&63), (byte)((rgb >> 2)&63));
        bool moveHand = _skillMenu.Strength && _skillMenu.Selected &&
            polygons.Exists(p => p.Polygon.TextureParameters == 0x3220BEAC);
        bool recolor = tint != 0 || DialogColor.HasValue;
        int start = !recolor && offset == default ? -1 : DialogStart(polygons, vertices);
        for (int i = 0; i < polygons.Count; i++)
        {
            var ordered = polygons[i];
            var polygon = ordered.Polygon;
            var words = destination.Slice(i * PolygonWords, PolygonWords);
            bool panel = start >= 0 && i >= start && i < start+9;
            bool move = offset != default && (panel || (polygon.Attributes == 0x311F00C0 &&
                polygon.TextureParameters == 0x2C907FF6 && polygon.PaletteBase == 0xFFF &&
                polygon.Vertices.Length == 4 && polygon.Depths[0] == 982528 && ordered.Top >= 137*Scale3D));
            int dx = move ? offset.X * Scale3D : 0, dy = move ? offset.Y * Scale3D : 0;
            if (moveHand && (polygon.TextureParameters & 0xFFFF0000u) == 0x2D900000u &&
                polygon.Vertices.Length == 4 && vertices[polygon.Vertices[0]].ScreenX <= 4 * Scale3D &&
                vertices[polygon.Vertices[2]].ScreenX - vertices[polygon.Vertices[0]].ScreenX == 16 * Scale3D &&
                vertices[polygon.Vertices[1]].ScreenY - vertices[polygon.Vertices[0]].ScreenY == 16 * Scale3D &&
                Math.Abs(ordered.Top - 44 * Scale3D) < Scale3D) dy += 20 * Scale3D;
            if (plate >= 0 && i >= plate && i < plate+3)
            {
                dx = offset.X * Scale3D;
                dy = (offset.Y < -114 ? offset.Y+76 : offset.Y) * Scale3D;
            }
            words.Clear();

            bool isShadowMask = (polygon.Attributes & (PolygonID | ShadowMode)) == ShadowMode;
            bool isShadow = (polygon.Attributes & ShadowMode) == ShadowMode && !isShadowMask;

            // 包围盒与上下顶点索引已由 SortPolygons 修正好(高分辨率下不会被 192 哨兵钳制)。
            words[0] = polygon.Attributes;
            words[1] = polygon.TextureParameters;
            words[2] = polygon.PaletteBase;
            words[3] = (uint)polygon.Vertices.Length | (polygon.IsFrontFacing ? FacingFlag : 0) | (ordered.IsDot ? DotFlag : 0) | (isShadowMask ? ShadowMaskFlag : 0) | (isShadow ? ShadowFlag : 0)
                | ((uint)ordered.TopVertex << 8) | ((uint)ordered.BottomVertex << 12);
            words[4] = (uint)(ordered.Top+dy) | ((uint)(ordered.Bottom+dy) << 16);

            int minX = int.MaxValue;
            int maxX = int.MinValue;
            for (int v = 0; v < polygon.Vertices.Length; v++)
            {
                var vertex = vertices[polygon.Vertices[v]];
                var vertexWords = words.Slice(PolygonHeaderWords + (v * VertexWords), VertexWords);
                int sx = vertex.ScreenX + dx;
                if (sx < minX) minX = sx;
                if (sx > maxX) maxX = sx;
                // 位宽:X 走有符号 16 位(着色器 SignExtend(...,16)),Y 走无符号 16 位。
                // 8x 时边距窗口 X 范围约 -2048..4096、Y <= 192*8=1536,均在 16 位内,打包安全。
                vertexWords[0] = (ushort)sx | (((uint)(vertex.ScreenY+dy) & 0xFFFF) << 16);
                vertexWords[1] = (uint)polygon.Depths[v];
                vertexWords[2] = (uint)polygon.NormalizedWs[v];
                vertexWords[3] = FinalColor(vertex.Red) | (FinalColor(vertex.Green) << 10) | (FinalColor(vertex.Blue) << 20);
                if (panel && recolor) vertexWords[3] = tint;
                vertexWords[4] = (ushort)vertex.S | ((uint)(ushort)vertex.T << 16);
            }

            // 将 X-AABB 按 32px 量化为有符号 8 位写入 flags(words[3]) 高 16 位，供 Rasterize.slang Stage A 预剔除。
            int qMin = polygon.Vertices.Length == 0 ? -128 : Math.Clamp(minX >> 5, -128, 127);
            int qMax = polygon.Vertices.Length == 0 ? 127 : Math.Clamp(maxX >> 5, -128, 127);
            words[3] |= ((uint)(byte)(sbyte)qMin << 16) | ((uint)(byte)(sbyte)qMax << 24);
        }
    }

    private static uint FinalColor(byte color)
    {
        uint color5 = (uint)color >> 1;
        return color5 == 0 ? 0 : (color5 << FinalColorShift) + FinalColorFraction;
    }

    private (Rect2D Destination, Image Source) RenderFrame(uint targetWidth, uint targetHeight, Fence otherFence)
    {
        // 在拿 _submittedLock 之前先等待上一帧 Fence，避免持锁等 GPU 期间阻塞 ARM9 线程的 Submit（stL 抖动）。
        // 仅 present 线程会提交/重置 otherFence，因此在锁外等待完成后，整个 RenderFrame 期间 otherFence 均保持 signaled。
        bool waitedOtherFence;
        double waitFenceMs = 0;
        lock (_submittedLock)
        {
            waitedOtherFence = _hasNewFrame || !_outputValid || _hasDisplayOverride || DebugForceRender || InterpolationEnabled;
        }

        // Overlap CPU GX replay with the previous frame's GPU fence wait: prepare the blended
        // frame first (under the submit lock, CPU-only), release the lock, then wait for
        // otherFence. If no new Submit arrives during the wait, the prepared _frame can be
        // uploaded directly below; if one does, we re-prepare on the new frame (original path).
        bool earlyPrepared = false;
        long earlyRevision = 0;
        if (waitedOtherFence && InterpolationEnabled && !s_earlyPrepareDisabled
            && (!s_earlyPrepareMovingOnly || WouldInterpolateNow()))
        {
            lock (_submittedLock)
            {
                earlyPrepared = PrepareInterpolatedFrame(out _);
                earlyRevision = _submitRevision;
            }
        }
        if (waitedOtherFence)
        {
            long waitFenceStart = Stopwatch.GetTimestamp();
            WaitForFence(otherFence);
            waitFenceMs += (Stopwatch.GetTimestamp() - waitFenceStart) * 1000.0 / Stopwatch.Frequency;
        }

        // 整个渲染线程的 _frame 读取/插值/Hw3D打包都在锁内，Submit 只在交换引用的一瞬间拿锁。
        // 在写入 _staging 或调度着色器前等待上一帧 Fence，避免双缓冲重叠写坏 _staging/_output 导致闪烁。
        lock (_submittedLock)
        {
            if (!waitedOtherFence && (_hasNewFrame || !_outputValid || _hasDisplayOverride || DebugForceRender || InterpolationEnabled))
            {
                long waitFenceStart = Stopwatch.GetTimestamp();
                WaitForFence(otherFence);
                waitFenceMs += (Stopwatch.GetTimestamp() - waitFenceStart) * 1000.0 / Stopwatch.Frequency;
                waitedOtherFence = true;
            }

            // 方案 A:先按当前时刻的混合系数重放 GX 命令流并把结果写回 _frame,
            // 这样有新帧时 TryUpload 的整帧上传就已经包含混合结果;没有新帧时新路径已在 Prepare 里补传渲染头 + 多边形区。
            LastPrepareMs = 0f;
            LastUploadMs = 0f;
            LastShaderMs = 0f;
            long prepareStart = Stopwatch.GetTimestamp();
            bool interpolated;
            if (earlyPrepared && _submitRevision == earlyRevision)
            {
                // _frame already holds the blended frame prepared before the GPU fence wait.
                interpolated = true;
            }
            else
            {
                interpolated = PrepareInterpolatedFrame(out _);
            }
            LastPrepareMs = (float)((Stopwatch.GetTimestamp() - prepareStart) * 1000.0 / Stopwatch.Frequency);
            int gxPendingLen = _gxPendingUploadLength;
            bool gxUploaded = gxPendingLen > 0;
            _gxPendingUploadLength = 0;
            long uploadStart = Stopwatch.GetTimestamp();
            bool uploaded = (DebugSkipMask & 16) == 0 && TryUpload(interpolated);
            bool dbgTryUpload = uploaded;
            LastUploadMs = (float)((Stopwatch.GetTimestamp() - uploadStart) * 1000.0 / Stopwatch.Frequency);
            if (interpolated && !uploaded)
            {
                if (gxUploaded)
                {
                    UploadGxRegions(gxPendingLen);
                }
                else
                {
                    UploadPolygonRegions();
                }

                uploaded = true;
            }
            DbgInterp = interpolated;
            DbgEarlyReused = earlyPrepared && _submitRevision == earlyRevision;
            DbgTryUpload = dbgTryUpload;
            DbgGxUploadedPath = interpolated && !dbgTryUpload;

            var shaderSizing = (IsHorizontal(_sizing) || IsCornerOverlay(_sizing) || IsCustom(_sizing)) ? ScreenSizing.Even : _sizing;
            var (shaderViewW, shaderViewH) = ViewSize(shaderSizing, _margins);
            var (presentViewW, presentViewH) = ViewSize(_sizing, _margins, _options);
            var destination = Fit(targetWidth, targetHeight, presentViewW, presentViewH);
            uint scaleRefH = IsHorizontal(_sizing) ? Video.VisibleLines : presentViewH;
            uint scale = Math.Clamp(destination.Extent.Height / scaleRefH, 1, _maxRenderScale);
            uint targetOutW = shaderViewW * scale;
            uint targetOutH = shaderViewH * scale;
            if (!waitedOtherFence && (targetOutW != _outputWidth || targetOutH != _outputHeight))
            {
                // DestroyOutput() / UpdateDescriptorSets() must never run while the previous
                // frame's command buffer is still executing on the GPU.
                long waitFenceStart = Stopwatch.GetTimestamp();
                WaitForFence(otherFence);
                waitFenceMs += (Stopwatch.GetTimestamp() - waitFenceStart) * 1000.0 / Stopwatch.Frequency;
                waitedOtherFence = true;
            }
            bool outputChanged = EnsureOutput(targetOutW, targetOutH);
            uint scale3DValue = (uint)Scale3D;
            if (_lastRenderTargetW != _outputWidth ||
                _lastRenderTargetH != _outputHeight ||
                _lastRenderTargetScale != scale ||
                _lastRenderTargetScale3D != scale3DValue ||
                _lastRenderTargetMaxScale != _maxRenderScale)
            {
                LastRenderTarget = $"{_outputWidth}x{_outputHeight}@x{scale}(cap{_maxRenderScale},scale3D={Scale3D})";
                _lastRenderTargetW = _outputWidth;
                _lastRenderTargetH = _outputHeight;
                _lastRenderTargetScale = scale;
                _lastRenderTargetScale3D = scale3DValue;
                _lastRenderTargetMaxScale = _maxRenderScale;
            }

            // 每帧都必须消费 cpu2d 已发布的 BG 平面槽位。即使本帧 upload 被去重、无需重跑 shader，
            // 也不能让 _bgPlaneReady 累积：4 个槽位耗尽后 cpu2d 会卡在 TryAcquireBgPlaneSlot，
            // _cpu2dDone 不再置位，ARM9 下一帧卡在 _cpu2dDone.Wait()，整条帧循环死锁。
            UploadBgPlanes();

            if (uploaded || outputChanged || DebugForceRender || ForceRedrawPresent)
            {
                if (!waitedOtherFence)
                {
                    WaitForFence(otherFence);
                }
                uint scale3D = (uint)Scale3D;
                uint capMask;
                bool doCapture;
                uint capCnt;
                lock (_submittedLock)
                {
                    capMask = _captureMask;
                    doCapture = _dispCapArmed;
                    capCnt = _dispCapCnt;
                    _dispCapArmed = false;
                }
                long shaderStart = Stopwatch.GetTimestamp();
                RunShader(new DrawParameters { Scale = scale, Margin = ShownMargin(shaderSizing, _margins), Sizing = (uint)shaderSizing, Scroll = (uint)MathF.Round(_scroll * scale), Scale3D = scale3D, CaptureMask = capMask, CaptureCnt = capCnt }, outputChanged, doCapture);
                if (doCapture)
                {
                    lock (_submittedLock)
                    {
                        _captureMask |= DisplayCaptureSlotMask(capCnt);
                    }
                }
                LastShaderMs = (float)((Stopwatch.GetTimestamp() - shaderStart) * 1000.0 / Stopwatch.Frequency);
            }

            LastRenderWaitFenceMs = (float)waitFenceMs;
            return (destination, ApplyBattleTransition());
        }
    }

    /// <summary>
    /// 方案 A:按当前时刻的混合系数 α 重放混合后的 GX 命令流,并把结果写回 <see cref="_frame"/>
    /// 的多边形区(主列表 + 边距列表动态排布)。返回 <c>true</c> 表示内容确有更新,需要重跑着色器。
    /// <para>
    /// 触发条件:有新帧上传,或 α 相对上次呈现变化 ≥ <see cref="AlphaStep"/>。
    /// 重放结束后统一走 <see cref="SortPolygons"/>,因此 2x/4x 下的 <see cref="FixBounds"/> 与
    /// <see cref="HighResSortKey"/> 都会按混合后的顶点同步刷新每个多边形的 Top / Bottom。
    /// </para>
    /// </summary>
    private bool PrepareInterpolatedFrame(out long frameVersion)
    {
        if (!InterpolationEnabled)
        {
            _lastRenderedAlpha = -1f;
            frameVersion = 0;
            return false;
        }

        lock (_submittedLock)
        {
            frameVersion = _submittedFrameVersion;
            return PrepareInterpolatedFrameLocked();
        }
    }

    private bool PrepareInterpolatedFrameLocked()
    {
        if (!InterpolationEnabled)
        {
            _lastRenderedAlpha = -1f;
            return false;
        }

        if (!_gxActive || !_hasSubmittedFrame || _dialogMoved)
        {
            _lastRenderedAlpha = -1f;
            return false;
        }

        double duration = _gxInterpolator.SceneDurationTicks;
        if (duration < 1.0)
        {
            return false;
        }

        // α = 距当前场景提交时刻过去的时间 / 场景间隔:0 表示上一帧,1 表示当前帧。
        // 调试钩子:探针模式下直接用强制值,便于在同一时刻采集一组 α 的画面。
        float alpha = float.IsNaN(GxDebugForcedAlpha)
            ? (float)Math.Clamp((Stopwatch.GetTimestamp() - _gxInterpolator.CurrTimestamp) / duration, 0.0, 1.0)
            : Math.Clamp(GxDebugForcedAlpha, 0.0f, 1.0f);
        if (!_hasNewFrame && _gxDirty && Math.Abs(alpha - _gxLastWrittenAlpha) < AlphaStep)
        {
            return false;
        }

        if (!PrepareGxInterpolatedFrame(alpha))
        {
            return false;
        }

        _lastRenderedAlpha = alpha;
        return true;
    }

    /// <summary>把 <see cref="_frame"/> 里已就地更新的 3D 多边形段补传到帧缓冲(没有新帧时使用)。</summary>
    private void UploadPolygonRegions()
    {
        int length = _polygonBytes;
        if (length <= 0 || _polygonsOffset + length > _frameCapacity)
        {
            return;
        }

        _frame.AsSpan(_polygonsOffset, length).CopyTo(new Span<byte>(_staging + _polygonsOffset, length));
        var copy = new BufferCopy((ulong)_polygonsOffset, (ulong)_polygonsOffset, (ulong)length);
        _vulkan.Api.CmdCopyBuffer(_commandBuffer, _stagingBuffer, _frameBuffer, 1, &copy);

        var barrier = new BufferMemoryBarrier
        {
            SType = StructureType.BufferMemoryBarrier,
            SrcAccessMask = AccessFlags.TransferWriteBit,
            DstAccessMask = AccessFlags.ShaderReadBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _frameBuffer,
            Size = Vk.WholeSize,
        };
        _vulkan.Api.CmdPipelineBarrier(_commandBuffer, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit, 0, 0, null, 1, &barrier, 0, null);
    }

    internal static ScreenSizing Resolve(ScreenSizing sizing, bool[] mainScreenPositions, bool isEngineAOnTop)
    {
        (mainScreenPositions[2], mainScreenPositions[1], mainScreenPositions[0]) = (mainScreenPositions[1], mainScreenPositions[0], isEngineAOnTop);
        if (sizing != ScreenSizing.Auto)
        {
            return sizing;
        }

        if (mainScreenPositions[0] == mainScreenPositions[2] && mainScreenPositions[0] != mainScreenPositions[1])
        {
            return ScreenSizing.Even;
        }

        return mainScreenPositions[0] ? ScreenSizing.TopOnly : ScreenSizing.BottomOnly;
    }

    private static bool IsHorizontal(ScreenSizing sizing) => sizing is ScreenSizing.Horizontal or ScreenSizing.HorizontalSwapped;

    private static bool IsCornerOverlay(ScreenSizing sizing) => sizing is ScreenSizing.CornerOverlay or ScreenSizing.CornerOverlaySwapped;

    private static bool IsCustom(ScreenSizing sizing) => sizing is ScreenSizing.Custom or ScreenSizing.CustomSwapped;

    internal static Rect2D ComputePipRect(Rect2D destination, ViewOptions options) =>
        ComputePipRect(destination, (uint)(destination.Offset.X + destination.Extent.Width), (uint)(destination.Offset.Y + destination.Extent.Height), options);

    internal static Rect2D ComputePipRect(Rect2D destination, uint targetWidth, uint targetHeight, ViewOptions options)
    {
        bool isRight = options.PipCorner is PipCorner.TopRight or PipCorner.BottomRight;
        bool isBottom = options.PipCorner is PipCorner.BottomLeft or PipCorner.BottomRight;

        double pct = Math.Clamp(options.PipScalePercent, 10, 75) / 100.0;
        int pipW = Math.Clamp((int)Math.Round(destination.Extent.Width * pct), 48, Math.Max(48, (int)(destination.Extent.Width * 0.75)));
        int pipH = (int)Math.Round(pipW * (double)Video.VisibleLines / Width);
        int maxH = Math.Max(36, (int)(destination.Extent.Height * 0.75));
        if (pipH > maxH)
        {
            pipH = maxH;
            pipW = (int)Math.Round(pipH * (double)Width / Video.VisibleLines);
        }

        if (options.PipPreferOutside && targetWidth > destination.Extent.Width)
        {
            int leftBar = Math.Max(0, destination.Offset.X);
            int rightBar = Math.Max(0, (int)targetWidth - (destination.Offset.X + (int)destination.Extent.Width));
            int barW = isRight ? rightBar : leftBar;
            if (barW >= 64)
            {
                int outerPad = 0;
                int maxWinW = Math.Max(48, (int)targetWidth - 2 * outerPad);
                int maxWinH = Math.Max(36, (int)targetHeight - 2 * outerPad);
                int outerW = Math.Clamp(pipW, 48, maxWinW);
                int outerH = (int)Math.Round(outerW * (double)Video.VisibleLines / Width);
                if (outerH > maxWinH)
                {
                    outerH = maxWinH;
                    outerW = (int)Math.Round(outerH * (double)Width / Video.VisibleLines);
                }

                int barStart = isRight ? destination.Offset.X + (int)destination.Extent.Width : 0;
                int outerX = outerW <= barW - (2 * outerPad)
                    ? barStart + (barW - outerW) / 2
                    : (isRight ? (int)targetWidth - outerW - outerPad : outerPad);

                int yTop = Math.Max(outerPad, destination.Offset.Y + outerPad);
                int yBot = Math.Min((int)targetHeight - outerH - outerPad, destination.Offset.Y + (int)destination.Extent.Height - outerH - outerPad);
                int outerY = isBottom
                    ? Math.Max(outerPad, yBot)
                    : Math.Min(yTop, Math.Max(outerPad, (int)targetHeight - outerH - outerPad));
                return new Rect2D(new Offset2D(outerX, outerY), new Extent2D((uint)outerW, (uint)outerH));
            }
        }

        // 开启「叠加视口位置优化」且无外侧黑边可借用时，默认 PiP 贴紧角落（pad=0），
        // 避免与 (0,0) 的已保存布局之间切换时出现几十像素的右下偏移抖动。
        int pad = options.PipPreferOutside
            ? 0
            : Math.Clamp((int)Math.Round(Math.Min(destination.Extent.Width, destination.Extent.Height) / 48.0), 6, 20);
        int x = isRight
            ? destination.Offset.X + (int)destination.Extent.Width - pipW - pad
            : destination.Offset.X + pad;
        int y = isBottom
            ? destination.Offset.Y + (int)destination.Extent.Height - pipH - pad
            : destination.Offset.Y + pad;
        return new Rect2D(new Offset2D(x, y), new Extent2D((uint)pipW, (uint)pipH));
    }

    /// <summary>
    /// 把归一化下屏布局映射到当前呈现区域（已扣除黑边）。归一化坐标保存的是相对完整游戏画面的比例，
    /// 因此窗口缩放或全屏后仍然落在相同的相对位置。
    /// </summary>
    internal static Rect2D ComputeOverlayRect(Rect2D destination, OverlayLayout layout) =>
        ComputeNormalizedRect(destination, layout.X, layout.Y, layout.Width, layout.Height);

    internal static Rect2D ComputeOverlayTopRect(Rect2D destination, OverlayLayout layout) =>
        ComputeNormalizedRect(destination, layout.TopX, layout.TopY, layout.TopWidth, layout.TopHeight);

    private static Rect2D ComputeNormalizedRect(Rect2D destination, float nx, float ny, float nw, float nh)
    {
        int dstX0 = destination.Offset.X;
        int dstY0 = destination.Offset.Y;
        int dstW = (int)destination.Extent.Width;
        int dstH = (int)destination.Extent.Height;
        int x = dstX0 + (int)MathF.Round(Math.Clamp(nx, 0f, 1f) * dstW);
        int y = dstY0 + (int)MathF.Round(Math.Clamp(ny, 0f, 1f) * dstH);
        int w = Math.Max(1, (int)MathF.Round(Math.Clamp(nw, 0.01f, 1f) * dstW));
        int h = Math.Max(1, (int)MathF.Round(Math.Clamp(nh, 0.01f, 1f) * dstH));
        x = Math.Clamp(x, dstX0, Math.Max(dstX0, dstX0 + dstW - 1));
        y = Math.Clamp(y, dstY0, Math.Max(dstY0, dstY0 + dstH - 1));
        w = Math.Min(w, dstX0 + dstW - x);
        h = Math.Min(h, dstY0 + dstH - y);
        return new Rect2D(new Offset2D(x, y), new Extent2D((uint)Math.Max(1, w), (uint)Math.Max(1, h)));
    }

    /// <summary>
    /// 负黑边不是缩小 PiP 的绘制矩形，而是向内裁剪源画面：
    /// 按目标像素换算回源纹理像素，裁掉源图四周后仍铺满原来的 PiP 矩形。
    /// </summary>
    internal static (int X0, int Y0, int X1, int Y1) ComputePipSourceCrop(
        int srcX0, int srcY0, int srcX1, int srcY1, int dstWidth, int dstHeight, int border)
    {
        if (border >= 0 || srcX1 <= srcX0 || srcY1 <= srcY0 || dstWidth <= 0 || dstHeight <= 0)
        {
            return (srcX0, srcY0, srcX1, srcY1);
        }

        int srcWidth = srcX1 - srcX0;
        int srcHeight = srcY1 - srcY0;
        int trimX = Math.Min(-border, (dstWidth - 1) / 2);
        int trimY = Math.Min(-border, (dstHeight - 1) / 2);
        if (trimX <= 0 || trimY <= 0)
        {
            return (srcX0, srcY0, srcX1, srcY1);
        }

        int cropX = Math.Min((srcWidth - 1) / 2, (int)Math.Round((double)trimX * srcWidth / dstWidth));
        int cropY = Math.Min((srcHeight - 1) / 2, (int)Math.Round((double)trimY * srcHeight / dstHeight));
        return (srcX0 + cropX, srcY0 + cropY, srcX1 - cropX, srcY1 - cropY);
    }

    /// <summary>横屏时较小屏幕在自身列中的垂直起点：0=居上，1=居中，2=居下。大屏满高，位置无影响。</summary>
    private static double HorizontalScreenTop(double viewHeight, double screenHeight, int pos) => pos switch
    {
        0 => 0.0,
        2 => viewHeight - screenHeight,
        _ => (viewHeight - screenHeight) / 2.0,
    };

    /// <summary>
    /// 生成一个严格落在目标渲染区域内的 blit。横屏双屏的缩放取整会让大屏矩形
    /// 偶尔比目标区域高 1~2 像素（居中后目标 y 为负，或底部多出目标区域）；
    /// vkCmdBlitImage 要求目标矩形完全位于目标子资源内，越界会触发未定义行为，
    /// 部分驱动因此直接返回 VK_ERROR_DEVICE_LOST。裁剪目标矩形时按比例同步裁剪源矩形。
    /// </summary>
    private static bool TryBuildClippedBlit(
        int srcX0, int srcY0, int srcX1, int srcY1,
        int dstX0, int dstY0, int dstX1, int dstY1,
        Rect2D clip, int sourceWidth, int sourceHeight,
        out ImageBlit blit,
        out int clippedX0, out int clippedY0, out int clippedX1, out int clippedY1)
    {
        blit = default;
        clippedX0 = clippedY0 = clippedX1 = clippedY1 = 0;
        if (sourceWidth <= 0 || sourceHeight <= 0 || dstX1 <= dstX0 || dstY1 <= dstY0)
        {
            return false;
        }

        srcX0 = Math.Clamp(srcX0, 0, sourceWidth - 1);
        srcY0 = Math.Clamp(srcY0, 0, sourceHeight - 1);
        srcX1 = Math.Clamp(srcX1, srcX0 + 1, sourceWidth);
        srcY1 = Math.Clamp(srcY1, srcY0 + 1, sourceHeight);

        int clipX0 = clip.Offset.X;
        int clipY0 = clip.Offset.Y;
        int clipX1 = clipX0 + (int)clip.Extent.Width;
        int clipY1 = clipY0 + (int)clip.Extent.Height;
        clippedX0 = Math.Max(dstX0, clipX0);
        clippedY0 = Math.Max(dstY0, clipY0);
        clippedX1 = Math.Min(dstX1, clipX1);
        clippedY1 = Math.Min(dstY1, clipY1);
        if (clippedX1 <= clippedX0 || clippedY1 <= clippedY0)
        {
            clippedX0 = clippedY0 = clippedX1 = clippedY1 = 0;
            return false;
        }

        if (clippedX0 != dstX0 || clippedX1 != dstX1 || clippedY0 != dstY0 || clippedY1 != dstY1)
        {
            double scaleX = (double)(srcX1 - srcX0) / (dstX1 - dstX0);
            double scaleY = (double)(srcY1 - srcY0) / (dstY1 - dstY0);
            srcX0 += (int)Math.Floor((clippedX0 - dstX0) * scaleX);
            srcX1 -= (int)Math.Ceiling((dstX1 - clippedX1) * scaleX);
            srcY0 += (int)Math.Floor((clippedY0 - dstY0) * scaleY);
            srcY1 -= (int)Math.Ceiling((dstY1 - clippedY1) * scaleY);
            srcX0 = Math.Clamp(srcX0, 0, sourceWidth - 1);
            srcY0 = Math.Clamp(srcY0, 0, sourceHeight - 1);
            srcX1 = Math.Clamp(srcX1, srcX0 + 1, sourceWidth);
            srcY1 = Math.Clamp(srcY1, srcY0 + 1, sourceHeight);
        }

        blit = new ImageBlit
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
        };
        blit.SrcOffsets[0] = new Offset3D(srcX0, srcY0, 0);
        blit.SrcOffsets[1] = new Offset3D(srcX1, srcY1, 1);
        blit.DstOffsets[0] = new Offset3D(clippedX0, clippedY0, 0);
        blit.DstOffsets[1] = new Offset3D(clippedX1, clippedY1, 1);
        return true;
    }

    private static (uint Width, uint Height) ViewSize(ScreenSizing sizing, ViewMargins margins) => ViewSize(sizing, margins, default);

    private static (uint Width, uint Height) HorizontalViewSize(ViewMargins margins, ViewOptions options)
    {
        var (topScale, bottomScale) = options.HorizontalScales();
        return ((uint)Math.Round(2.0 * Width + 2.0 * margins.Width * topScale),
                (uint)Math.Round(Video.VisibleLines * Math.Max(topScale, bottomScale)));
    }

    private static (uint Width, uint Height) ViewSize(ScreenSizing sizing, ViewMargins margins, ViewOptions options)
    {
        return sizing switch
        {
            ScreenSizing.Even => (Width + (2 * margins.Width), Height),
            // 左右并排:上屏保留 16:9 扩展视野,下屏始终用原版 256 列;总宽 = 2*256 + 2*margin*上屏缩放。
            ScreenSizing.Horizontal or ScreenSizing.HorizontalSwapped => HorizontalViewSize(margins, options),
            ScreenSizing.Cropped => (Width + (2 * margins.Cropped), (uint)FrameMargins.LinesCroppedFor((int)margins.Width, (int)margins.Cropped)),
            // 仅下屏:下屏不应用 16:9 扩展,回到原始 256:192。
            ScreenSizing.BottomOnly => (Width, Video.VisibleLines),
            _ => (Width + (2 * margins.Width), Video.VisibleLines),
        };
    }

    private static uint ShownMargin(ScreenSizing sizing, ViewMargins margins) => sizing switch
    {
        ScreenSizing.Cropped => margins.Cropped,
        ScreenSizing.BottomOnly => 0, // 仅下屏时不应用 16:9 扩展
        _ => margins.Width,
    };

    private static Rect2D Fit(uint targetWidth, uint targetHeight, uint viewWidth, uint viewHeight)
    {
        uint width = Math.Min(targetWidth, targetHeight * viewWidth / viewHeight);
        uint height = width * viewHeight / viewWidth;
        return new Rect2D(new Offset2D((int)(targetWidth - width) / 2, (int)(targetHeight - height) / 2), new Extent2D(width, height));
    }

    private Filter ResolveFilter(uint dstHeight, uint srcHeight) => _options.Filter switch
    {
        GraphicsFilter.Pixel => Filter.Nearest,
        GraphicsFilter.Smooth => Filter.Linear,
        _ => dstHeight == srcHeight ? Filter.Nearest : Filter.Linear,
    };

    private void Blit(Image target, Rect2D destination, Image presentSource, bool topOnly = false)
    {
        if (IsCustom(_sizing))
        {
            int srcHalfH = (int)_outputHeight / 2;
            bool swapped = _sizing == ScreenSizing.CustomSwapped;
            var windowRect = new Rect2D(new Offset2D(0, 0), new Extent2D(_swapchain!.Width, _swapchain.Height));
            OverlayLayout layout = _options.OverlayLayout ?? new OverlayLayout(0.56f, 0.44f, 0.40f, 0.50f, 1f, 1f, 0.04f, 0.06f, 0.52f, 0.65f);
            Rect2D topDst = ComputeNormalizedRect(windowRect, layout.TopX, layout.TopY, layout.TopWidth, layout.TopHeight);
            Rect2D botDst = ComputeNormalizedRect(windowRect, layout.X, layout.Y, layout.Width, layout.Height);
            if (swapped) (topDst, botDst) = (botDst, topDst);

            uint totalUnits = Width + (2 * _margins.Width);
            int marginPx = totalUnits > 0 ? (int)((ulong)_margins.Width * _outputWidth / totalUnits) : 0;

            // 上屏（保留 16:9 扩展视野）
            var topBlit = new ImageBlit
            {
                SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            };
            topBlit.SrcOffsets[0] = new Offset3D(0, 0, 0);
            topBlit.SrcOffsets[1] = new Offset3D((int)_outputWidth, srcHalfH, 1);
            topBlit.DstOffsets[0] = new Offset3D(topDst.Offset.X, topDst.Offset.Y, 0);
            topBlit.DstOffsets[1] = new Offset3D(topDst.Offset.X + (int)topDst.Extent.Width, topDst.Offset.Y + (int)topDst.Extent.Height, 1);
            _vulkan.Api.CmdBlitImage(_commandBuffer, presentSource, ImageLayout.TransferSrcOptimal, target, ImageLayout.TransferDstOptimal, 1, &topBlit, ResolveFilter(topDst.Extent.Height, (uint)srcHalfH));

            // 下屏（裁掉 16:9 扩展边距，保持原始 256×192）
            int botSrcX0 = Math.Clamp(marginPx, 0, (int)_outputWidth - 1);
            int botSrcX1 = Math.Max(botSrcX0 + 1, (int)_outputWidth - marginPx);
            var botBlit = new ImageBlit
            {
                SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            };
            botBlit.SrcOffsets[0] = new Offset3D(botSrcX0, srcHalfH, 0);
            botBlit.SrcOffsets[1] = new Offset3D(botSrcX1, (int)_outputHeight, 1);
            botBlit.DstOffsets[0] = new Offset3D(botDst.Offset.X, botDst.Offset.Y, 0);
            botBlit.DstOffsets[1] = new Offset3D(botDst.Offset.X + (int)botDst.Extent.Width, botDst.Offset.Y + (int)botDst.Extent.Height, 1);
            _vulkan.Api.CmdBlitImage(_commandBuffer, presentSource, ImageLayout.TransferSrcOptimal, target, ImageLayout.TransferDstOptimal, 1, &botBlit, ResolveFilter(botDst.Extent.Height, (uint)srcHalfH));

            SetScreenRects(
                topDst.Offset.X, topDst.Offset.Y, topDst.Offset.X + (int)topDst.Extent.Width, topDst.Offset.Y + (int)topDst.Extent.Height,
                botDst.Offset.X, botDst.Offset.Y, botDst.Offset.X + (int)botDst.Extent.Width, botDst.Offset.Y + (int)botDst.Extent.Height);
            return;
        }

        if (IsCornerOverlay(_sizing))
        {
            int srcHalfH = (int)_outputHeight / 2;
            bool swapped = _sizing == ScreenSizing.CornerOverlaySwapped;
            int mainSrcY0 = swapped ? srcHalfH : 0;
            int mainSrcY1 = swapped ? (int)_outputHeight : srcHalfH;
            int pipSrcY0 = swapped ? 0 : srcHalfH;
            int pipSrcY1 = swapped ? srcHalfH : (int)_outputHeight;
            Rect2D topRect = !swapped && _options.OverlayLayout is OverlayLayout topLayout
                ? ComputeOverlayTopRect(destination, topLayout)
                : destination;

            var mainBlit = new ImageBlit
            {
                SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            };
            mainBlit.SrcOffsets[0] = new Offset3D(0, mainSrcY0, 0);
            mainBlit.SrcOffsets[1] = new Offset3D((int)_outputWidth, mainSrcY1, 1);
            mainBlit.DstOffsets[0] = new Offset3D(topRect.Offset.X, topRect.Offset.Y, 0);
            mainBlit.DstOffsets[1] = new Offset3D(topRect.Offset.X + (int)topRect.Extent.Width, topRect.Offset.Y + (int)topRect.Extent.Height, 1);
            _vulkan.Api.CmdBlitImage(_commandBuffer, presentSource, ImageLayout.TransferSrcOptimal, target, ImageLayout.TransferDstOptimal, 1, &mainBlit, ResolveFilter(topRect.Extent.Height, (uint)srcHalfH));

            if (topOnly)
            {
                SetScreenRects(topRect.Offset.X, topRect.Offset.Y,
                    topRect.Offset.X + (int)topRect.Extent.Width, topRect.Offset.Y + (int)topRect.Extent.Height,
                    0, 0, 0, 0);
                return;
            }

            if (_battleTransitionActive && !swapped)
            {
                // 转场期间下屏由 compute shader 压黑；非交换布局里原本会重绘的 PiP / 战斗卡片也必须跳过。
                SetScreenRects(topRect.Offset.X, topRect.Offset.Y,
                    topRect.Offset.X + (int)topRect.Extent.Width, topRect.Offset.Y + (int)topRect.Extent.Height,
                    0, 0, 0, 0);
                return;
            }

            EnsurePipBorder();
            uint totalUnits = Width + (2 * _margins.Width);
            int pipMarginPx = totalUnits > 0 ? (int)((ulong)_margins.Width * _outputWidth / totalUnits) : 0;

            if (_options.InBattle && _options.BattleHudSplit && !swapped && _options.OverlayLayout is null)
            {
                int dsW = Math.Max(1, (int)_outputWidth - 2 * pipMarginPx);
                int dsH = Math.Max(1, pipSrcY1 - pipSrcY0);
                float hudScale = Math.Clamp(_options.BattleHudScale, 0.5f, 2.5f);
                int pad = Math.Clamp((int)Math.Round(destination.Extent.Width / 120.0), 4, (int)Math.Round(12 * hudScale));
                int gap = Math.Clamp((int)Math.Round(destination.Extent.Height / 120.0 * hudScale), 2, (int)Math.Round(7 * hudScale));
                int maxFitCardH = Math.Max(24, ((int)destination.Extent.Height - (2 * pad) - (3 * gap)) / 4);
                int cardH = Math.Clamp((int)Math.Round(destination.Extent.Height * 0.095 * hudScale), 24, Math.Min((int)Math.Round(104 * hudScale), maxFitCardH));
                int portW = (int)Math.Round(cardH * (88.0 / 72.0));
                int infoW = (int)Math.Round(cardH * (74.0 / 60.0));
                int cardW = portW + infoW;
                int nameH = Math.Max(7, (int)Math.Round(cardH * 0.27));
                int cardX = destination.Offset.X + (int)destination.Extent.Width - cardW - pad;
                int totalH = (4 * cardH) + (3 * gap);
                int startY = destination.Offset.Y + Math.Max(pad, ((int)destination.Extent.Height - totalH) / 2);
                float reveal = _battleHudRevealProgress;

                // Rearrange each character's portrait + name + HP/LV from 256x192 into a clean compact rectangle:
                // (avX0, avY0, avX1, avY1, nmX0, nmY0, nmX1, nmY1, stX0, stY0, stX1, stY1)
                (int avX0, int avY0, int avX1, int avY1, int nmX0, int nmY0, int nmX1, int nmY1, int stX0, int stY0, int stX1, int stY1)[] slots =
                [
                    (4,   20,  92,  92,   4,   2,  92,  18,  96,   2, 158,  46), // 宸︿笂1
                    (164,  4, 252,  76, 164,  76, 252,  94,  96,  50, 158,  94), // 鍙充笂2
                    (4,  116,  92, 188,   4,  98,  92, 114,  96,  98, 158, 142), // 宸︿笅1
                    (164,100, 252, 172, 164, 172, 252, 190,  96, 146, 158, 190), // 鍙充笅2
                ];

                void BlitCrop(int sx0, int sy0, int sx1, int sy1, int dx0, int dy0, int dx1, int dy1)
                {
                    int srcX0 = pipMarginPx + (int)Math.Round(dsW * (sx0 / (double)Width));
                    int srcX1 = pipMarginPx + (int)Math.Round(dsW * (sx1 / (double)Width));
                    int srcY0 = pipSrcY0 + (int)Math.Round(dsH * (sy0 / (double)Video.VisibleLines));
                    int srcY1 = pipSrcY0 + (int)Math.Round(dsH * (sy1 / (double)Video.VisibleLines));
                    if (srcX1 <= srcX0 || srcY1 <= srcY0 || dx1 <= dx0 || dy1 <= dy0) return;
                    if (!TryBuildClippedBlit(srcX0, srcY0, srcX1, srcY1, dx0, dy0, dx1, dy1,
                            destination, (int)_outputWidth, (int)_outputHeight, out var blit, out _, out _, out _, out _))
                        return;
                    _vulkan.Api.CmdBlitImage(_commandBuffer, presentSource, ImageLayout.TransferSrcOptimal, target, ImageLayout.TransferDstOptimal, 1, &blit, ResolveFilter((uint)(dy1 - dy0), (uint)(srcY1 - srcY0)));
                }

                for (int i = 0; i < slots.Length; i++)
                {
                    var s = slots[i];
                    int cy = startY + i * (cardH + gap);
                    int drawX = cardX;
                    if (reveal >= 0f)
                    {
                        // 四张卡从上到下错峰，从右侧画外滑入并用欠阻尼弹簧回位。
                        float t = Math.Clamp((reveal - (i * 0.16f)) / 0.52f, 0f, 1f);
                        float remain = 1f - t;
                        float eased = 1f - remain * MathF.Exp(-5.5f * t) * MathF.Cos(7.0f * t);
                        drawX += (int)MathF.Round((1f - eased) * (cardW + pad + 12));
                    }

                    int destX1 = destination.Offset.X + (int)destination.Extent.Width;
                    int destY1 = destination.Offset.Y + (int)destination.Extent.Height;
                    int bbx0 = Math.Max(destination.Offset.X, drawX - 2);
                    int bby0 = Math.Max(destination.Offset.Y, cy - 2);
                    int bbx1 = Math.Min(destX1, drawX + cardW + 2);
                    int bby1 = Math.Min(destY1, cy + cardH + 2);
                    if (bbx1 > bbx0 && bby1 > bby0)
                    {
                        Barrier(target, ImageLayout.TransferDstOptimal, ImageLayout.TransferDstOptimal, AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit);
                        var sb = new ImageBlit
                        {
                            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                        };
                        sb.SrcOffsets[1] = new Offset3D(1, 1, 1);
                        sb.DstOffsets[0] = new Offset3D(bbx0, bby0, 0);
                        sb.DstOffsets[1] = new Offset3D(bbx1, bby1, 1);
                        _vulkan.Api.CmdBlitImage(_commandBuffer, _pipBorderImage, ImageLayout.TransferSrcOptimal, target, ImageLayout.TransferDstOptimal, 1, &sb, Filter.Nearest);
                        Barrier(target, ImageLayout.TransferDstOptimal, ImageLayout.TransferDstOptimal, AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit);
                    }

                    // Left: square portrait; Right top: name; Right bottom: HP/LV/EXP
                    BlitCrop(s.avX0, s.avY0, s.avX1, s.avY1, drawX, cy, drawX + portW, cy + cardH);
                    BlitCrop(s.nmX0, s.nmY0, s.nmX1, s.nmY1, drawX + portW, cy, drawX + cardW, cy + nameH);
                    BlitCrop(s.stX0, s.stY0, s.stX1, s.stY1, drawX + portW, cy + nameH, drawX + cardW, cy + cardH);
                }
                // 主屏为主区域，下屏 HUD 卡片分布在右侧，滤镜矩形按主屏覆盖整块画面处理。
                SetScreenRects(topRect.Offset.X, topRect.Offset.Y,
                    topRect.Offset.X + (int)topRect.Extent.Width, topRect.Offset.Y + (int)topRect.Extent.Height,
                    0, 0, 0, 0);
                return;
            }

            var pip = !swapped && _options.OverlayLayout is OverlayLayout overlayLayout
                ? ComputeOverlayRect(destination, overlayLayout)
                : ComputePipRect(destination, _swapchain!.Width, _swapchain!.Height, _options);
            int pipX = (int)pip.Offset.X;
            int pipY = (int)pip.Offset.Y;
            int pipW = (int)pip.Extent.Width;
            int pipH = (int)pip.Extent.Height;
            // 该滑条现已改为控制下屏纯黑底色保留大小（BlackBgScale），不再在副屏外围绘制实心黑边或向内裁剪。
            int border = 0;
            int srcX1 = Math.Max(pipMarginPx + 1, (int)_outputWidth - pipMarginPx);
            var pipSource = ComputePipSourceCrop(
                pipMarginPx, pipSrcY0, srcX1, pipSrcY1, pipW, pipH, border);
            // 主屏矩形 = 整个画面；副屏矩形 = PiP 小块（swapped 时二者对调）。
            if (!swapped)
            {
                SetScreenRects(topRect.Offset.X, topRect.Offset.Y,
                    topRect.Offset.X + (int)topRect.Extent.Width, topRect.Offset.Y + (int)topRect.Extent.Height,
                    pipX, pipY, pipX + pipW, pipY + pipH);
            }
            else
            {
                SetScreenRects(pipX, pipY, pipX + pipW, pipY + pipH,
                    destination.Offset.X, destination.Offset.Y,
                    destination.Offset.X + (int)destination.Extent.Width, destination.Offset.Y + (int)destination.Extent.Height);
            }

            Barrier(target, ImageLayout.TransferDstOptimal, ImageLayout.TransferDstOptimal, AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit);

            if (border > 0)
            {
                int bx0 = Math.Max(0, pipX - border);
                int by0 = Math.Max(0, pipY - border);
                int bx1 = Math.Min((int)_swapchain!.Width, pipX + pipW + border);
                int by1 = Math.Min((int)_swapchain!.Height, pipY + pipH + border);
                var borderBlit = new ImageBlit
                {
                    SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                };
                borderBlit.SrcOffsets[1] = new Offset3D(1, 1, 1);
                borderBlit.DstOffsets[0] = new Offset3D(bx0, by0, 0);
                borderBlit.DstOffsets[1] = new Offset3D(bx1, by1, 1);
                _vulkan.Api.CmdBlitImage(_commandBuffer, _pipBorderImage, ImageLayout.TransferSrcOptimal, target, ImageLayout.TransferDstOptimal, 1, &borderBlit, Filter.Nearest);
            }

            Barrier(target, ImageLayout.TransferDstOptimal, ImageLayout.TransferDstOptimal, AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit);

            var pipBlit = new ImageBlit
            {
                SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            };
            pipBlit.SrcOffsets[0] = new Offset3D(pipSource.X0, pipSource.Y0, 0);
            pipBlit.SrcOffsets[1] = new Offset3D(pipSource.X1, pipSource.Y1, 1);
            pipBlit.DstOffsets[0] = new Offset3D(pipX, pipY, 0);
            pipBlit.DstOffsets[1] = new Offset3D(pipX + pipW, pipY + pipH, 1);
            _vulkan.Api.CmdBlitImage(_commandBuffer, presentSource, ImageLayout.TransferSrcOptimal, target, ImageLayout.TransferDstOptimal, 1, &pipBlit, ResolveFilter(pip.Extent.Height, (uint)(pipSource.Y1 - pipSource.Y0)));
            return;
        }

        if (_sizing == ScreenSizing.Even)
        {
            // 上下并排:上屏保留扩展视野;下屏裁掉两侧扩展像素,按原版 256:192 居中显示。
            int srcHalfH = (int)_outputHeight / 2;
            uint topW = Width + (2 * _margins.Width);
            int marginPx = _margins.Width > 0 ? (int)((ulong)_margins.Width * _outputWidth / topW) : 0;
            int bottomW = Math.Clamp((int)Math.Round(destination.Extent.Width * Width / (double)topW), 1, (int)destination.Extent.Width);
            int bottomX = destination.Offset.X + ((int)destination.Extent.Width - bottomW) / 2;
            int topHalfH = (int)destination.Extent.Height / 2;
            int bottomH = (int)destination.Extent.Height - topHalfH;

            var blits = stackalloc ImageBlit[2];
            for (int i = 0; i < 2; i++)
            {
                blits[i] = new ImageBlit
                {
                    SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                };
            }
            blits[0].SrcOffsets[0] = new Offset3D(0, 0, 0);
            blits[0].SrcOffsets[1] = new Offset3D((int)_outputWidth, srcHalfH, 1);
            blits[0].DstOffsets[0] = new Offset3D(destination.Offset.X, destination.Offset.Y, 0);
            blits[0].DstOffsets[1] = new Offset3D(destination.Offset.X + (int)destination.Extent.Width, destination.Offset.Y + topHalfH, 1);
            blits[1].SrcOffsets[0] = new Offset3D(marginPx, srcHalfH, 0);
            blits[1].SrcOffsets[1] = new Offset3D(Math.Max(marginPx + 1, (int)_outputWidth - marginPx), (int)_outputHeight, 1);
            blits[1].DstOffsets[0] = new Offset3D(bottomX, destination.Offset.Y + topHalfH, 0);
            blits[1].DstOffsets[1] = new Offset3D(bottomX + bottomW, destination.Offset.Y + topHalfH + bottomH, 1);
            SetScreenRects(destination.Offset.X, destination.Offset.Y, destination.Offset.X + (int)destination.Extent.Width, destination.Offset.Y + topHalfH,
                bottomX, destination.Offset.Y + topHalfH, bottomX + bottomW, destination.Offset.Y + topHalfH + bottomH);
            _vulkan.Api.CmdBlitImage(_commandBuffer, presentSource, ImageLayout.TransferSrcOptimal, target, ImageLayout.TransferDstOptimal, 2, blits, ResolveFilter(destination.Extent.Height, (uint)srcHalfH));
            return;
        }

        if (IsHorizontal(_sizing))
        {
            int srcHalfH = (int)_outputHeight / 2;
            bool swapped = _sizing == ScreenSizing.HorizontalSwapped;
            var (topScale, bottomScale) = _options.HorizontalScales();
            uint topW = Width + (2 * _margins.Width);
            double viewWidth = (2.0 * Width) + (2.0 * _margins.Width * topScale);
            double pixelsPerUnit = destination.Extent.Width / viewWidth;

            // 上屏保留扩展视野、下屏裁成原版 256:192;大屏占满视图高度,小屏按设置贴紧上/中/下。
            int dstTopW = Math.Max(1, (int)Math.Round(topW * topScale * pixelsPerUnit));
            int dstBottomW = Math.Max(1, (int)destination.Extent.Width - dstTopW);
            int dstTopH = Math.Max(1, (int)Math.Round(Video.VisibleLines * topScale * pixelsPerUnit));
            int dstBottomH = Math.Max(1, (int)Math.Round(Video.VisibleLines * bottomScale * pixelsPerUnit));
            int dstX = destination.Offset.X;
            int dstY = destination.Offset.Y;
            int topX = swapped ? dstX + dstBottomW : dstX;
            int bottomX = swapped ? dstX : dstX + dstTopW;
            int smallPos = Math.Clamp(_options.HorizontalSmallPos, 0, 2);
            int topY = dstY + (int)Math.Round(HorizontalScreenTop(destination.Extent.Height, dstTopH, topScale < bottomScale ? smallPos : 1));
            int bottomY = dstY + (int)Math.Round(HorizontalScreenTop(destination.Extent.Height, dstBottomH, bottomScale < topScale ? smallPos : 1));

            // Screen 0 (top half of _output) -> left (or right if swapped)
            int marginPx = _margins.Width > 0 ? (int)((ulong)_margins.Width * _outputWidth / topW) : 0;
            // Screen 1 (bottom half of _output) -> right (or left if swapped);裁掉两侧扩展列,只取原版 256 像素。
            var blits = stackalloc ImageBlit[2];
            int blitCount = 0;
            int topRectX0 = 0, topRectY0 = 0, topRectX1 = 0, topRectY1 = 0;
            int bottomRectX0 = 0, bottomRectY0 = 0, bottomRectX1 = 0, bottomRectY1 = 0;
            if (TryBuildClippedBlit(0, 0, (int)_outputWidth, srcHalfH,
                    topX, topY, topX + dstTopW, topY + dstTopH,
                    destination, (int)_outputWidth, (int)_outputHeight,
                    out ImageBlit topBlit, out topRectX0, out topRectY0, out topRectX1, out topRectY1))
            {
                blits[blitCount++] = topBlit;
            }
            if (TryBuildClippedBlit(marginPx, srcHalfH, Math.Max(marginPx + 1, (int)_outputWidth - marginPx), (int)_outputHeight,
                    bottomX, bottomY, bottomX + dstBottomW, bottomY + dstBottomH,
                    destination, (int)_outputWidth, (int)_outputHeight,
                    out ImageBlit bottomBlit, out bottomRectX0, out bottomRectY0, out bottomRectX1, out bottomRectY1))
            {
                blits[blitCount++] = bottomBlit;
            }

            SetScreenRects(topRectX0, topRectY0, topRectX1, topRectY1,
                bottomRectX0, bottomRectY0, bottomRectX1, bottomRectY1);
            if (blitCount > 0)
            {
                _vulkan.Api.CmdBlitImage(_commandBuffer, presentSource, ImageLayout.TransferSrcOptimal, target, ImageLayout.TransferDstOptimal, (uint)blitCount, blits, ResolveFilter(destination.Extent.Height, (uint)srcHalfH));
            }
            return;
        }

        var blit = new ImageBlit
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
        };
        blit.SrcOffsets[1] = new Offset3D((int)_outputWidth, (int)_outputHeight, 1);
        blit.DstOffsets[0] = new Offset3D(destination.Offset.X, destination.Offset.Y, 0);
        blit.DstOffsets[1] = new Offset3D(destination.Offset.X + (int)destination.Extent.Width, destination.Offset.Y + (int)destination.Extent.Height, 1);

        // 单屏模式：整块画面归属上屏或下屏（BottomOnly 显示下屏），另一块矩形置空。
        if (_sizing == ScreenSizing.BottomOnly)
        {
            SetScreenRects(0, 0, 0, 0,
                destination.Offset.X, destination.Offset.Y,
                destination.Offset.X + (int)destination.Extent.Width, destination.Offset.Y + (int)destination.Extent.Height);
        }
        else
        {
            SetScreenRects(destination.Offset.X, destination.Offset.Y,
                destination.Offset.X + (int)destination.Extent.Width, destination.Offset.Y + (int)destination.Extent.Height,
                0, 0, 0, 0);
        }
        _vulkan.Api.CmdBlitImage(_commandBuffer, presentSource, ImageLayout.TransferSrcOptimal, target, ImageLayout.TransferDstOptimal, 1, &blit, ResolveFilter(destination.Extent.Height, _outputHeight));
    }

    public void SetBackdropImage(int width, int height, ReadOnlySpan<byte> rgba)
    {
        if (width <= 0 || height <= 0 || rgba.Length < width * height * 4) return;
        lock (_submittedLock)
        {
            _pendingBackdropWidth = width;
            _pendingBackdropHeight = height;
            _pendingBackdropPixels = rgba[..(width * height * 4)].ToArray();
            _backdropDirty = true;
        }
    }

    private void DestroyBackdrop()
    {
        if (_backdropView.Handle != 0) _vulkan.Api.DestroyImageView(_vulkan.Device, _backdropView, null);
        if (_backdropImage.Handle != 0) _vulkan.Api.DestroyImage(_vulkan.Device, _backdropImage, null);
        if (_backdropMemory.Handle != 0) _vulkan.Api.FreeMemory(_vulkan.Device, _backdropMemory, null);
        (_backdropView, _backdropImage, _backdropMemory) = (default, default, default);
    }

    private void EnsureBackdropUploaded()
    {
        bool dirty;
        byte[]? pixels;
        int w, h;
        lock (_submittedLock)
        {
            dirty = _backdropDirty || _backdropImage.Handle == 0;
            pixels = _pendingBackdropPixels;
            w = _pendingBackdropWidth;
            h = _pendingBackdropHeight;
            _backdropDirty = false;
        }
        if (!dirty) return;

        if (pixels is null || w <= 0 || h <= 0)
        {
            w = 342;
            h = 192;
            pixels = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                double vy = y / (double)(h - 1);
                for (int x = 0; x < w; x++)
                {
                    bool grid = (x % 16 == 0) || (y % 16 == 0);
                    // Bug 2 残留根因(其四):这里原来还乘了一个以屏幕中心为 1.0、两侧降到 0.65 的径向
                    // "shade" —— 背板自己就带一层左右渐暗。FillMargins 只用它填两侧的黑边,
                    // 于是两侧无论如何都会比中心暗一档,就是那条去不掉的"暗边滤镜"。
                    // 背板必须亮度均匀,不再对 x 做任何衰减。
                    byte r = (byte)Math.Clamp(48 - 18 * vy + (grid ? 12 : 0), 12, 255);
                    byte g = (byte)Math.Clamp(66 - 24 * vy + (grid ? 16 : 0), 18, 255);
                    byte b = (byte)Math.Clamp(44 - 16 * vy + (grid ? 10 : 0), 12, 255);
                    int idx = (y * w + x) * 4;
                    pixels[idx] = r;
                    pixels[idx + 1] = g;
                    pixels[idx + 2] = b;
                    pixels[idx + 3] = 255;
                }
            }
        }

        DestroyBackdrop();
        var imgInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            Extent = new Extent3D((uint)w, (uint)h, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.TransferDstBit | ImageUsageFlags.StorageBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined,
        };
        VulkanDevice.Check(_vulkan.Api.CreateImage(_vulkan.Device, in imgInfo, null, out _backdropImage), "vkCreateImage(backdrop)");
        _vulkan.Api.GetImageMemoryRequirements(_vulkan.Device, _backdropImage, out var req);
        var memAlloc = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = req.Size,
            MemoryTypeIndex = _vulkan.FindMemoryType(req.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
        };
        VulkanDevice.Check(_vulkan.Api.AllocateMemory(_vulkan.Device, in memAlloc, null, out _backdropMemory), "vkAllocateMemory(backdrop)");
        VulkanDevice.Check(_vulkan.Api.BindImageMemory(_vulkan.Device, _backdropImage, _backdropMemory, 0), "vkBindImageMemory(backdrop)");

        var viewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _backdropImage,
            ViewType = ImageViewType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
        };
        VulkanDevice.Check(_vulkan.Api.CreateImageView(_vulkan.Device, in viewInfo, null, out _backdropView), "vkCreateImageView(backdrop)");

        var staging = CreateBuffer(pixels.Length, BufferUsageFlags.TransferSrcBit, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, out var stagingMem);
        try
        {
            void* mapped;
            VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, stagingMem, 0, (ulong)pixels.Length, 0, &mapped), "vkMapMemory(backdrop)");
            pixels.AsSpan().CopyTo(new Span<byte>(mapped, pixels.Length));
            _vulkan.Api.UnmapMemory(_vulkan.Device, stagingMem);

            Barrier(_backdropImage, ImageLayout.Undefined, ImageLayout.TransferDstOptimal, 0, AccessFlags.TransferWriteBit, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit);
            var copy = new BufferImageCopy
            {
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageExtent = new Extent3D((uint)w, (uint)h, 1),
            };
            _vulkan.Api.CmdCopyBufferToImage(_commandBuffer, staging, _backdropImage, ImageLayout.TransferDstOptimal, 1, &copy);
            Barrier(_backdropImage, ImageLayout.TransferDstOptimal, ImageLayout.General, AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit);
        }
        finally
        {
            // Keep staging alive until WaitForGPU? We already WaitForGPU before next frame, or better: submit a quick fence?
            //Wait: RunShader is inside BeginRecording..EndRecording..SubmitCommands..WaitForGPU! So WaitForGPU happens right after SubmitCommands; destroying staging after WaitForGPU or keeping it?
            //Wait: we cannot destroy staging before QueueSubmit finishes! Let's store _pendingStagingToFree or copy synchronously via WaitForGPU? Even simpler: keep _backdropStaging / _backdropStagingMem on FrameRenderer and destroy old one on next EnsureBackdropUploaded / Dispose!
            _backdropStagingCleanup.Add((staging, stagingMem));
        }

        var outInfo = new DescriptorImageInfo { ImageView = _outputView, ImageLayout = ImageLayout.General };
        var bgInfo = new DescriptorImageInfo { ImageView = _backdropView, ImageLayout = ImageLayout.General };
        var writes = stackalloc WriteDescriptorSet[]
        {
            new() { SType = StructureType.WriteDescriptorSet, DstSet = _marginDescriptorSet, DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &outInfo },
            new() { SType = StructureType.WriteDescriptorSet, DstSet = _marginDescriptorSet, DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &bgInfo },
        };
        _vulkan.Api.UpdateDescriptorSets(_vulkan.Device, 2, writes, 0, null);
    }

    private readonly List<(Buffer Buf, DeviceMemory Mem)> _backdropStagingCleanup = [];

    private void FlushBackdropStagingCleanup()
    {
        foreach (var (buf, mem) in _backdropStagingCleanup)
        {
            _vulkan.Api.DestroyBuffer(_vulkan.Device, buf, null);
            _vulkan.Api.FreeMemory(_vulkan.Device, mem, null);
        }
        _backdropStagingCleanup.Clear();
    }

    private void EnsurePipBorder()
    {
        if (_pipBorderImage.Handle == 0)
        {
            var info = new ImageCreateInfo
            {
                SType = StructureType.ImageCreateInfo,
                ImageType = ImageType.Type2D,
                Format = Format.R8G8B8A8Unorm,
                Extent = new Extent3D(1, 1, 1),
                MipLevels = 1,
                ArrayLayers = 1,
                Samples = SampleCountFlags.Count1Bit,
                Tiling = ImageTiling.Optimal,
                Usage = ImageUsageFlags.TransferDstBit | ImageUsageFlags.TransferSrcBit,
                SharingMode = SharingMode.Exclusive,
                InitialLayout = ImageLayout.Undefined,
            };
            VulkanDevice.Check(_vulkan.Api.CreateImage(_vulkan.Device, in info, null, out _pipBorderImage), "vkCreateImage(pipBorder)");
            _vulkan.Api.GetImageMemoryRequirements(_vulkan.Device, _pipBorderImage, out var requirements);
            var alloc = new MemoryAllocateInfo
            {
                SType = StructureType.MemoryAllocateInfo,
                AllocationSize = requirements.Size,
                MemoryTypeIndex = _vulkan.FindMemoryType(requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
            };
            VulkanDevice.Check(_vulkan.Api.AllocateMemory(_vulkan.Device, in alloc, null, out _pipBorderMemory), "vkAllocateMemory(pipBorder)");
            VulkanDevice.Check(_vulkan.Api.BindImageMemory(_vulkan.Device, _pipBorderImage, _pipBorderMemory, 0), "vkBindImageMemory(pipBorder)");
            _pipBorderCleared = false;
        }

        if (!_pipBorderCleared)
        {
            Barrier(_pipBorderImage, ImageLayout.Undefined, ImageLayout.TransferDstOptimal, 0, AccessFlags.TransferWriteBit, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit);
            var borderColor = new ClearColorValue { Float32_0 = 0.05f, Float32_1 = 0.07f, Float32_2 = 0.10f, Float32_3 = 1.0f };
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            _vulkan.Api.CmdClearColorImage(_commandBuffer, _pipBorderImage, ImageLayout.TransferDstOptimal, &borderColor, 1, &range);
            Barrier(_pipBorderImage, ImageLayout.TransferDstOptimal, ImageLayout.TransferSrcOptimal, AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit);
            _pipBorderCleared = true;
        }
    }

    private void DestroyPipBorder()
    {
        if (_pipBorderImage.Handle != 0)
        {
            _vulkan.Api.DestroyImage(_vulkan.Device, _pipBorderImage, null);
            _vulkan.Api.FreeMemory(_vulkan.Device, _pipBorderMemory, null);
            (_pipBorderImage, _pipBorderMemory, _pipBorderCleared) = (default, default, false);
        }
    }

    private void DrawHooks(IRenderHooks hooks, Image target, uint index)
    {
        if (!_hooksInitialized)
        {
            hooks.Init(new RenderDevice(_vulkan.Api, _vulkan.PhysicalDevice, _vulkan.Device, _vulkan.Queue, _vulkan.QueueFamily));
            _hooksInitialized = true;
        }

        var extent = new Extent2D(_swapchain!.Width, _swapchain.Height);
        hooks.Draw(_commandBuffer, new RenderTarget(target, _swapchain.ViewAt(index), _swapchain.Format, extent, ImageLayout.TransferDstOptimal));
    }

    private void ClearTarget(Image target)
    {
        Barrier(target, ImageLayout.Undefined, ImageLayout.TransferDstOptimal, 0, AccessFlags.TransferWriteBit, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit);
        var black = new ClearColorValue { Float32_0 = 0, Float32_1 = 0, Float32_2 = 0, Float32_3 = 1 };
        var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
        _vulkan.Api.CmdClearColorImage(_commandBuffer, target, ImageLayout.TransferDstOptimal, &black, 1, &range);
        Barrier(target, ImageLayout.TransferDstOptimal, ImageLayout.TransferDstOptimal, AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit);
    }

    /// <summary>
    /// 试验开关:整帧输入（VRAM 快照 + 寄存器 + 多边形）与上一帧完全一致时，跳过 3D 的
    /// <c>Rasterize</c> 与 <c>FinishRendering</c> —— 它们的全部输入都在这个帧缓冲里，
    /// 输入没变则输出没变，上一帧的结果还留在 <c>rendering</c> 里可以直接复用。
    /// 3D 光栅化实测约占帧时间 50ms，MM3 的一部分场景（3D 背景静止）可以整段省掉。
    /// 默认关：先量收益、并由人来确认画面无冻结，再决定是否默认开。
    /// </summary>
    public static bool SkipUnchanged3D;
    /// <summary>实验:整帧去重(输入与绘制参数都没变时连 DrawFrame 一起跳过)。默认关（避免漏掉异步 cpu2d 平面更新导致掉帧）。</summary>
    public static bool SkipUnchangedFrame = false;
    // ---- present/GX diagnostics (read by the Android perf logger; approximate across threads) ----
    public static bool DbgInterp, DbgTryUpload, DbgGxUploadedPath, DbgWriteOk, DbgSkipEverything;
    public static bool ForceRedrawPresent;
    public static int DbgWriteEnd = -1, DbgWriteCap = -1;
    public static int DbgMainBlend = -1, DbgMarginBlend = -1, DbgRealMain = -1, DbgRealMargin = -1;
    public bool DbgLastRanShader => _lastPresentRanShader;
    public bool DbgEarlyReused;
    private static readonly bool s_earlyPrepareDisabled =
        System.Environment.GetEnvironmentVariable("MM3_NO_EARLY_PREPARE") == "1";
    private static readonly bool s_earlyPrepareMovingOnly =
        System.Environment.GetEnvironmentVariable("MM3_EARLY_MOVING_ONLY") == "1";
    private bool _outputValid;
    private DrawParameters _lastDrawParameters;

    private ulong _lastFrameHash;
    private bool _frameUnchanged;

    /// <summary>对整帧缓冲做一次 FNV-1a（660KB 约 0.3ms），判断 3D 的输入有没有变。</summary>
    /// <summary>实验:整帧哈希跳过每帧抖动但不影响画面的两个寄存器槽位(见 §14.15)。默认关。</summary>
    public static bool SkipJitterWords;

    private void Update3DChangeState(int size)
    {
        ulong hash = 14695981039346656037UL;
        var words = MemoryMarshal.Cast<byte, uint>(_frame.AsSpan(0, size));
        int lineWords = Video.VisibleLines * VideoFrame.WordsPerLine;
        for (int i = 0; i < words.Length; i++)
        {
            // 实验(SkipJitterWords):`--ez framediff true` 实测每行只有字下标 21、60 在抖动
            // (值形如 0xF↔0x0 / 0x400F↔0x0)，把它们排除后整帧哈希才可能真正命中。
            if (SkipJitterWords && i < lineWords)
            {
                int offset = i % VideoFrame.WordsPerLine;
                if (offset == 21 || offset == 60)
                {
                    continue;
                }
            }

            hash = (hash ^ words[i]) * 1099511628211UL;
        }

        _frameUnchanged = hash == _lastFrameHash && !_hdTexturesDirty;
        _lastFrameHash = hash;
    }

    /// <summary>
    /// 诊断:抓两帧连续的帧快照逐字 diff，打印"每帧都在变"的字下标（用来判断整帧去重为什么命中率低）。
    /// 用法:广播 `--ez framediff true`，下一帧打印一次。
    /// </summary>
    public static bool DumpFrameDiffOnce;

    private uint[]? _diffPrev;

    private void ReportFrameDiff(int size)
    {
        int words = size / sizeof(uint);
        var current = new uint[words];
        MemoryMarshal.Cast<byte, uint>(_frame.AsSpan(0, size)).CopyTo(current);
        if (_diffPrev is not null && _diffPrev.Length == words)
        {
            int changed = 0;
            var list = new System.Text.StringBuilder();
            for (int i = 0; i < words; i++)
            {
                if (_diffPrev[i] != current[i])
                {
                    changed++;
                    if (changed <= 24)
                    {
                        list.Append($" {i}(0x{_diffPrev[i]:X}->0x{current[i]:X})");
                    }
                }
            }

            Log($"framediff: {changed}/{words} words changed:{list}");
        }

        _diffPrev = current;
    }
    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1u));
            }
        }
        return ~crc;
    }

    private bool TryUpload(bool frameReadyForUpload = false)
    {
        int size;
        int uploadedMainCount = 0;
        int uploadedMainOffset = 0;
        int uploadedMarginCount = 0;
        int uploadedMarginOffset = 0;
        int fieldMainCount = 0;
        int fieldMarginCount = 0;
        bool uploadMarginInRange = false;
        LastUploadLockMs = 0f;
        LastUploadCopy1Ms = 0f;
        LastUploadCopy2Ms = 0f;
        LastUploadCrcMs = 0f;
        LastUploadCmdMs = 0f;
        LastUploadBytes = 0;
        long uploadEntry = Stopwatch.GetTimestamp();
        lock (_submittedLock)
        {
            LastUploadLockMs = (float)((Stopwatch.GetTimestamp() - uploadEntry) * 1000.0 / Stopwatch.Frequency);
            if (!_hasNewFrame && !frameReadyForUpload)
            {
                if (_hasDisplayOverride)
                {
                    _sizing = _overrideSizing;
                    _options = _overrideOptions;
                    _animRawTarget = _options.OverlayLayout;
                    _hasDisplayOverride = false;
                }
                SmoothOverlayLayout();
                return false;
            }

            size = _frameSize;
            _nextArt = _submittedArt;
            // 叠加层容量已在初始化时固定为 2 槽,不再随进出战斗变化——避免 DestroyBuffers
            // 在 GPU 仍引用旧 buffer 时重建,导致 vkQueueSubmit ErrorDeviceLost。
            // 仅当帧本身变大时才重建(沿用原有逻辑)。
            if (size > _frameCapacity)
            {
                // 只重建帧/中转缓冲；BG 平面 staging 归 mm3-cpu2d 直接写，绝不能在运行中释放重映射。
                DestroyFrameBuffers();
                if (_submittedOverlay != null) _overlayCapacity = OverlayBytes;
                CreateBuffers(size > _frameCapacity ? size * 2 : _frameCapacity);
            }

            // GX 插值帧在 Submit 之后改写了 _frame 的 header/Polygon 区（数量与实帧略有差异）；
            // header 才是 Compute 与 Hw3D 共同消费的布局，必须按 header 推导上传长度，而不是只用 _frameSize。
            fieldMainCount = _mainPolygonCount;
            fieldMarginCount = _marginPolygonCount;
            uploadedMainCount = (int)MemoryMarshal.Read<uint>(_frame.AsSpan(RenderingOffset + sizeof(uint)));
            uploadedMainOffset = (int)MemoryMarshal.Read<uint>(_frame.AsSpan(RenderingOffset + 2 * sizeof(uint))) * sizeof(uint);
            uploadedMarginCount = (int)MemoryMarshal.Read<uint>(_frame.AsSpan(RenderingOffset + 3 * sizeof(uint)));
            uploadedMarginOffset = (int)MemoryMarshal.Read<uint>(_frame.AsSpan(RenderingOffset + 4 * sizeof(uint))) * sizeof(uint);
            long mainEnd = (long)uploadedMainOffset + (long)uploadedMainCount * PolygonWords * sizeof(uint);
            int uploadedMarginBytesInLock = uploadedMarginCount * PolygonWords * sizeof(uint);
            long declaredEnd = (long)uploadedMarginOffset + uploadedMarginBytesInLock;
            bool headerShapeOk = uploadedMainCount >= 0 && uploadedMarginCount >= 0 &&
                uploadedMainOffset >= 0 && uploadedMarginOffset >= 0 &&
                mainEnd <= declaredEnd && uploadedMarginOffset == mainEnd;
            bool countsMatchFields = uploadedMainCount == fieldMainCount && uploadedMarginCount == fieldMarginCount;
            bool marginOnlyInterp = _submittedMargins.Width > 0 && uploadedMainCount == 0 && uploadedMarginCount > 0;
            bool interpolatedCountsOk = InterpolationEnabled && _gxActive &&
                (marginOnlyInterp || GxPolygonCountPlausible(uploadedMainCount, fieldMainCount)) &&
                GxPolygonCountPlausible(uploadedMarginCount, fieldMarginCount);
            bool rangesOk = declaredEnd <= _frame.Length && declaredEnd <= _frameCapacity && declaredEnd <= int.MaxValue;
            int uploadSize = rangesOk ? Math.Max(_frameSize, (int)declaredEnd) : 0;
            uploadMarginInRange = rangesOk && declaredEnd <= uploadSize;
            if (!headerShapeOk || !rangesOk || uploadSize > _frameCapacity || uploadSize > _frame.Length ||
                (!countsMatchFields && !interpolatedCountsOk))
            {
                _hasNewFrame = false;
                Log($"diag: TryUpload rejected corrupted frame: thread={Environment.CurrentManagedThreadId} size={size} headerMain={uploadedMainCount} fieldMain={fieldMainCount} headerMargin={uploadedMarginCount} fieldMargin={fieldMarginCount} mainOffset={uploadedMainOffset} marginOffset={uploadedMarginOffset} marginBytes={uploadedMarginBytesInLock} marginEnd={declaredEnd} inRange={(uploadMarginInRange ? 1 : 0)} interp={(InterpolationEnabled ? 1 : 0)} gxActive={(_gxActive ? 1 : 0)}");
                return false;
            }

            size = uploadSize;
            if (_renderFrame.Length < size)
            {
                _renderFrame = new byte[Math.Max(size, _frame.Length)];
            }
            LastUploadBytes = size;
            long copy1Start = Stopwatch.GetTimestamp();
            _frame.AsSpan(0, size).CopyTo(_renderFrame);
            _bar = _submittedBar;
            _overlay = _submittedOverlay;
            _overlay2 = _submittedOverlay2;
            LastUploadCopy1Ms = (float)((Stopwatch.GetTimestamp() - copy1Start) * 1000.0 / Stopwatch.Frequency);
            // 计数与偏移全部取自同一份 header，确保 Hw3D 和 Compute 的帧视图一致。
            _uploadedMainPolygonCount = uploadedMainCount;
            _uploadedPolygonsOffset = uploadedMainOffset;
            _uploadedInsets = MemoryMarshal.Read<uint>(_renderFrame.AsSpan(InsetsOffset));
            _hasNewFrame = false;
            Update3DChangeState(size);
            if (DumpFrameDiffOnce)
            {
                DumpFrameDiffOnce = false;
                ReportFrameDiff(size);
            }
            (_sizing, _margins, _scroll, _options) = (_submittedSizing, _submittedMargins, _submittedScroll, _submittedOptions);
            if (_hasDisplayOverride)
            {
                _sizing = _overrideSizing;
                _options = _overrideOptions;
                _hasDisplayOverride = false;
            }
            _animRawTarget = _options.OverlayLayout;
            SmoothOverlayLayout();
        }

        long copy2Start = Stopwatch.GetTimestamp();
        _renderFrame.AsSpan(0, size).CopyTo(new Span<byte>(_staging, _frameCapacity));
        LastUploadCopy2Ms = (float)((Stopwatch.GetTimestamp() - copy2Start) * 1000.0 / Stopwatch.Frequency);
        _uploadedMarginPolygonCount = uploadedMarginCount;
        int uploadedMarginBytes = uploadedMarginCount * PolygonWords * sizeof(uint);
        bool needMarginCrc = uploadMarginInRange && (Hw3DCheckRemaining > 0 || Hw3DCheckRequested);
        long crcStart = Stopwatch.GetTimestamp();
        _uploadedMarginPolygonCrc = needMarginCrc
            ? ComputeCrc32(new ReadOnlySpan<byte>(_staging + uploadedMarginOffset, uploadedMarginBytes))
            : 0u;
        LastUploadCrcMs = (float)((Stopwatch.GetTimestamp() - crcStart) * 1000.0 / Stopwatch.Frequency);
        _uploadedMarginDiagSerial = ++_uploadDiagnosticSerial;
        if (Hw3DCheckRemaining > 0 || Hw3DCheckRequested)
        {
            Log($"hw3dcheck-up: serial={_uploadedMarginDiagSerial} size={size} cap={_frameCapacity} headerMain={uploadedMainCount} fieldMain={fieldMainCount} headerMargin={uploadedMarginCount} fieldMargin={fieldMarginCount} marginOffset={uploadedMarginOffset} marginBytes={uploadedMarginBytes} marginEnd={(long)uploadedMarginOffset + uploadedMarginBytes} inRange={(uploadMarginInRange ? 1 : 0)} uploadCrc=0x{_uploadedMarginPolygonCrc:X8} interp={(InterpolationEnabled ? 1 : 0)} gxActive={(_gxActive ? 1 : 0)}");
        }

        long cmdStart = Stopwatch.GetTimestamp();
        var copy = new BufferCopy(0, 0, (ulong)size);
        _vulkan.Api.CmdCopyBuffer(_commandBuffer, _stagingBuffer, _frameBuffer, 1, &copy);
        var barrier = new BufferMemoryBarrier
        {
            SType = StructureType.BufferMemoryBarrier,
            SrcAccessMask = AccessFlags.TransferWriteBit,
            DstAccessMask = AccessFlags.ShaderReadBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _frameBuffer,
            Size = Vk.WholeSize,
        };
        _vulkan.Api.CmdPipelineBarrier(_commandBuffer, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit, 0, 0, null, 1, &barrier, 0, null);
        LastUploadCmdMs = (float)((Stopwatch.GetTimestamp() - cmdStart) * 1000.0 / Stopwatch.Frequency);
        return true;
    }

    private void RunShader(DrawParameters parameters, bool isNewOutput, bool doCapture)
    {
        if (!_vramCaptureInitialized)
        {
            _vulkan.Api.CmdFillBuffer(_commandBuffer, _vramCaptureBuffer, 0, VramCaptureSizeBytes, 0);
            var initBarrier = new BufferMemoryBarrier
            {
                SType = StructureType.BufferMemoryBarrier,
                SrcAccessMask = AccessFlags.TransferWriteBit,
                DstAccessMask = AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Buffer = _vramCaptureBuffer,
                Size = Vk.WholeSize,
            };
            _vulkan.Api.CmdPipelineBarrier(_commandBuffer, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit, 0, 0, null, 1, &initBarrier, 0, null);
            _vramCaptureInitialized = true;
        }

        UploadArt(_nextArt);
        ApplyPendingHdTextures();

        // 3D 输入整帧没变 → Rasterize/FinishRendering 全部跳过(rendering 缓冲里还是上一帧的结果)。
        bool skip3D = SkipUnchanged3D && _frameUnchanged;
        // 整帧级去重(实验开关 SkipUnchangedFrame):输入没变 **且** 绘制参数没变，
        // 连 DrawFrame 也一起跳过 —— output 图像里还是上一次合成的结果，后面照常 blit 到 swapchain。
        // 此时 _output 已处于 TransferSrcOptimal，直接返回避免无谓 barrier。
        bool skipEverything = SkipUnchangedFrame && _frameUnchanged && _outputValid && _lastDrawParameters.Equals(parameters);
        DbgSkipEverything = skipEverything;
        if (skipEverything)
        {
            return;
        }

        var oldLayout = isNewOutput ? ImageLayout.Undefined : ImageLayout.TransferSrcOptimal;
        var descriptorSet = _descriptorSet;
        _vulkan.Api.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Compute, _pipelineLayout, 0, 1, &descriptorSet, 0, null);
        uint[] windows = parameters.Margin == 0 ? WindowsSingle : WindowsAll;

        // 3D 内部渲染网格:宽 256*scale3D、高 192*scale3D。
        // Rasterize 用 numthreads(256,1,1),所以每行按 256 列切一组,共 scale3D 组 x 192*scale3D 行。
        uint scale3D = parameters.Scale3D < 1u ? 1u : parameters.Scale3D;

        _lastDrawParameters = parameters;
        _thisPresentRanShader = true;
        if (Hw3DCheckRequested)
        {
            Hw3DCheckRequested = false;
            Hw3DCheckRemaining = Math.Max(Hw3DCheckRemaining, 5);
        }

        bool useFast2D = Fast2DEnabled && _hasFastPipeline && _hasObjPipeline && _submittedFastEligible &&
                         (DebugFlags & 8u) != 0 && (DebugFlags & 2u) == 0 &&
                         parameters.Scale >= 1 && parameters.Scale <= 4 && _hasBgPlaneBuffer && _bgPlaneUploadedOnce && _hasObjPlaneBuffer && _uploadedInsets == 0;
        if (useFast2D)
        {
            // 先跑 Compute DrawObj，避免 Hw3D -> DrawObj -> HwResolve2D 的帧中管线域切换。
            PushParameters(parameters);
            _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Compute, _drawObj);
            _vulkan.Api.CmdDispatch(_commandBuffer, 256 / 8, 384 / 8, 1);
            var objBarrier = new BufferMemoryBarrier
            {
                SType = StructureType.BufferMemoryBarrier,
                SrcAccessMask = AccessFlags.ShaderWriteBit,
                DstAccessMask = AccessFlags.ShaderReadBit,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Buffer = _objPlaneBuffer,
                Size = Vk.WholeSize,
            };
            _vulkan.Api.CmdPipelineBarrier(_commandBuffer, PipelineStageFlags.ComputeShaderBit,
                PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.FragmentShaderBit, 0, 0, null, 1, &objBarrier, 0, null);
        }

        bool hw3dCheck = Hw3DCheckRemaining > 0 && !skip3D && Scale3D <= 2 && CanUseHw3D(parameters, true);
        bool canTryHwComposite = HwCompositeEnabled && _hwCompAvailable && useFast2D && !doCapture && !hw3dCheck;
        uint hasMarginBgMask = 0u;
        bool wantDirectHwComposite = canTryHwComposite && PrepareHwCompositeInputs(parameters, out hasMarginBgMask);
        bool useHwComposite = false;
        bool hw3dRan = false;
        if (skip3D)
        {
            useHwComposite = wantDirectHwComposite && Hw3DEnabled && CanUseHw3D(parameters) &&
                             _hw3dDirectColorValid && _hw3dScale == (int)scale3D && _hw3dDirectMargin == parameters.Margin;
            if (!useHwComposite && _hw3dDirectColorValid)
            {
                skip3D = false;
            }
        }
        else if (!hw3dCheck && Hw3DEnabled && CanUseHw3D(parameters))
        {
            long hwStart = Stopwatch.GetTimestamp();
            hw3dRan = TryRunHw3D(parameters, force: false, directComposite: wantDirectHwComposite);
            if (hw3dRan)
            {
                _hw3dPackTicks = Stopwatch.GetTimestamp() - hwStart;
                useHwComposite = wantDirectHwComposite;
            }
        }

        if (useHwComposite)
        {
            if ((DebugSkipMask & 128) == 0)
            {
                Interlocked.Increment(ref s_drawFrameFrames);
                Interlocked.Increment(ref s_fast2dFrames);
                Interlocked.Increment(ref s_hwCompFrames);
                RecordHwCompositePasses(parameters, hasMarginBgMask);
            }
            else if (isNewOutput)
            {
                Barrier(_output, ImageLayout.Undefined, ImageLayout.TransferSrcOptimal,
                    0, AccessFlags.TransferReadBit, PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit);
            }

            _outputValid = true;
            if (MarginBackdropEnabled && _options.InBattle && parameters.Margin > 0)
            {
                EnsureBackdropUploaded();
                Barrier(_output, ImageLayout.TransferSrcOptimal, ImageLayout.General, AccessFlags.TransferReadBit, AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit);
                var marginSet = _marginDescriptorSet;
                _vulkan.Api.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Compute, _marginPipelineLayout, 0, 1, &marginSet, 0, null);
                _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Compute, _fillMargins);
                uint totalUnits = Width + (2 * parameters.Margin);
                int marginPx = totalUnits > 0 ? (int)((ulong)parameters.Margin * _outputWidth / totalUnits) : 0;
                var mp = stackalloc int[] { BackdropCoverAll ? (int)_outputWidth : marginPx, (int)_outputWidth, (int)_outputHeight, BackdropNoDim ? 2 : 1 };
                _vulkan.Api.CmdPushConstants(_commandBuffer, _marginPipelineLayout, ShaderStageFlags.ComputeBit, 0, 16, mp);
                _vulkan.Api.CmdDispatch(_commandBuffer, (_outputWidth + 15) / 16, (_outputHeight + 15) / 16, 1);
                if (!DrawTopOverlay(parameters, ImageLayout.General))
                    Barrier(_output, ImageLayout.General, ImageLayout.TransferSrcOptimal, AccessFlags.ShaderWriteBit, AccessFlags.TransferReadBit, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit);
            }
            else
            {
                DrawTopOverlay(parameters, ImageLayout.TransferSrcOptimal);
            }
            return;
        }

        Barrier(_output, oldLayout, ImageLayout.General, AccessFlags.TransferReadBit, AccessFlags.ShaderWriteBit, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit);

        if (!hw3dRan)
        {
            if (!skip3D)
            {
                _hw3dDirectColorValid = false;
            }
            _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Compute, _rasterize);
            foreach (uint window in skip3D ? [] : windows)
            {
                PushParameters(parameters with { Window = window });
                if ((DebugSkipMask & 32) == 0)
                {
                    _vulkan.Api.CmdDispatch(_commandBuffer, scale3D, (uint)Video.VisibleLines * scale3D, 1);
                }
            }

            RenderingBarrier();

            _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Compute, _finishRendering);
            foreach (uint window in skip3D ? [] : windows)
            {
                PushParameters(parameters with { Window = window });
                if ((DebugSkipMask & 64) == 0)
                {
                    _vulkan.Api.CmdDispatch(_commandBuffer, (uint)Width * scale3D / FinishGroupSize, (uint)Video.VisibleLines * scale3D / FinishGroupSize, 1);
                }
            }

            RenderingBarrier();
        }

        if (hw3dCheck)
        {
            var computeToTransfer = new BufferMemoryBarrier
            {
                SType = StructureType.BufferMemoryBarrier,
                SrcAccessMask = AccessFlags.ShaderWriteBit,
                DstAccessMask = AccessFlags.TransferReadBit,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Buffer = _renderingBuffer,
                Size = Vk.WholeSize,
            };
            _vulkan.Api.CmdPipelineBarrier(_commandBuffer, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit, 0, 0, null, 1, &computeToTransfer, 0, null);
            CopyOutput3DToStaging(_hw3dCheckComputeBuffer);
            var transferToTransfer = new BufferMemoryBarrier
            {
                SType = StructureType.BufferMemoryBarrier,
                SrcAccessMask = AccessFlags.TransferReadBit,
                DstAccessMask = AccessFlags.TransferWriteBit,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Buffer = _renderingBuffer,
                Size = Vk.WholeSize,
            };
            _vulkan.Api.CmdPipelineBarrier(_commandBuffer, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, 0, 0, null, 1, &transferToTransfer, 0, null);
            bool hwCheckRan = TryRunHw3D(parameters, true);
            if (hwCheckRan)
            {
                var hwToTransfer = new BufferMemoryBarrier
                {
                    SType = StructureType.BufferMemoryBarrier,
                    SrcAccessMask = AccessFlags.TransferWriteBit,
                    DstAccessMask = AccessFlags.TransferReadBit,
                    SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    Buffer = _renderingBuffer,
                    Size = Vk.WholeSize,
                };
                _vulkan.Api.CmdPipelineBarrier(_commandBuffer, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, 0, 0, null, 1, &hwToTransfer, 0, null);
                CopyOutput3DToStaging(_hw3dCheckHwBuffer);
                _hw3dCheckAwaitingReadback = true;
            }

            Hw3DCheckRemaining--;
        }

        PushParameters(parameters);
        _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Compute, useFast2D ? _drawFrameFast : _drawFrame);
        if ((DebugSkipMask & 128) == 0)
        {
            Interlocked.Increment(ref s_drawFrameFrames);
            if (useFast2D)
            {
                Interlocked.Increment(ref s_fast2dFrames);
            }
            if (useFast2D)
            {
                uint scale = Math.Max(parameters.Scale, 1u);
                uint nativeW = (_outputWidth + scale - 1) / scale;
                uint nativeH = (_outputHeight + scale - 1) / scale;
                _vulkan.Api.CmdDispatch(
                    _commandBuffer,
                    (nativeW + ThreadGroupSize - 1) / ThreadGroupSize,
                    (nativeH + ThreadGroupSize - 1) / ThreadGroupSize,
                    1);
            }
            else
            {
                // debugFlags bit8 = 256 时, 一个线程负责一整块 8x8 像素(见 Frame.slang DrawFrame), 所以 /64。
                uint drawTile = (parameters.DebugFlags & 256u) != 0 ? 8u : 1u;
                uint drawGroup = ThreadGroupSize * drawTile;
                _vulkan.Api.CmdDispatch(
                    _commandBuffer,
                    (_outputWidth + drawGroup - 1) / drawGroup,
                    (_outputHeight + drawGroup - 1) / drawGroup,
                    1);
            }

        }
        if (doCapture)
        {
            var preCapBarrier = new BufferMemoryBarrier
            {
                SType = StructureType.BufferMemoryBarrier,
                SrcAccessMask = AccessFlags.ShaderReadBit,
                DstAccessMask = AccessFlags.ShaderWriteBit | AccessFlags.ShaderReadBit,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Buffer = _vramCaptureBuffer,
                Size = Vk.WholeSize,
            };
            _vulkan.Api.CmdPipelineBarrier(_commandBuffer, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.ComputeShaderBit, 0, 0, null, 1, &preCapBarrier, 0, null);

            uint sizeMode = (parameters.CaptureCnt >> 20) & 3u;
            uint capW = sizeMode == 0u ? 128u : 256u;
            uint capH = sizeMode == 0u ? 128u : sizeMode == 1u ? 64u : sizeMode == 2u ? 128u : 192u;
            if (_hasCaptureDisplay)
            {
                PushParameters(parameters);
                _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Compute, _captureDisplay);
                _vulkan.Api.CmdDispatch(_commandBuffer, (capW / 2 + 7) / 8, (capH + 7) / 8, 1);
            }

            var postCapBarrier = new BufferMemoryBarrier
            {
                SType = StructureType.BufferMemoryBarrier,
                SrcAccessMask = AccessFlags.ShaderWriteBit,
                DstAccessMask = AccessFlags.ShaderReadBit,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Buffer = _vramCaptureBuffer,
                Size = Vk.WholeSize,
            };
            _vulkan.Api.CmdPipelineBarrier(_commandBuffer, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.ComputeShaderBit, 0, 0, null, 1, &postCapBarrier, 0, null);
        }
        _outputValid = true;
        if (MarginBackdropEnabled && _options.InBattle && parameters.Margin > 0)
        {
            EnsureBackdropUploaded();
            Barrier(_output, ImageLayout.General, ImageLayout.General, AccessFlags.ShaderWriteBit, AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.ComputeShaderBit);
            var marginSet = _marginDescriptorSet;
            _vulkan.Api.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Compute, _marginPipelineLayout, 0, 1, &marginSet, 0, null);
            _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Compute, _fillMargins);
            uint totalUnits = Width + (2 * parameters.Margin);
            int marginPx = totalUnits > 0 ? (int)((ulong)parameters.Margin * _outputWidth / totalUnits) : 0;
            var mp = stackalloc int[] { BackdropCoverAll ? (int)_outputWidth : marginPx, (int)_outputWidth, (int)_outputHeight, BackdropNoDim ? 2 : 1 };
            _vulkan.Api.CmdPushConstants(_commandBuffer, _marginPipelineLayout, ShaderStageFlags.ComputeBit, 0, 16, mp);
            _vulkan.Api.CmdDispatch(_commandBuffer, (_outputWidth + 15) / 16, (_outputHeight + 15) / 16, 1);
        }

        if (!DrawTopOverlay(parameters))
            Barrier(_output, ImageLayout.General, ImageLayout.TransferSrcOptimal, AccessFlags.ShaderWriteBit, AccessFlags.TransferReadBit, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit);
    }

    // Composite before layout blits so screenshots, PiP and horizontal layouts use the same pixels.
    // 支持两层叠加:slot0 = EnemyHp HUD,slot1 = A2 HD 加载状态。各自用独立的 staging 区段。
    private bool DrawTopOverlay(DrawParameters parameters, ImageLayout currentLayout = ImageLayout.General)
    {
        if (parameters.Sizing == (uint)ScreenSizing.BottomOnly)
            return false;

        int scale = (int)parameters.Scale;
        bool any = false;
        for (int slot = 0; slot < 2; slot++)
        {
            var hud = slot == 0 ? _overlay : _overlay2;
            if (hud is not { } overlay || overlay.Width is < 1 or > 256 || overlay.Pixels.Length % overlay.Width != 0)
                continue;

            int height = overlay.Pixels.Length / overlay.Width;
            int y = overlay.Y * scale;
            if (parameters.Sizing is (uint)ScreenSizing.Scrolled or (uint)ScreenSizing.Cropped)
                y -= (int)parameters.Scroll;
            if (height is < 1 or > 16 || overlay.Y is < 0 or > 191 || y < 0 || y + height * scale > _outputHeight)
                continue;

            int width = overlay.Width * scale;
            int bufferOffset = _frameCapacity + (slot * OverlayBytes);
            var pixels = new Span<uint>(_staging + bufferOffset, width * height * scale);
            for (int row = 0; row < height; row++)
            {
                var line = pixels.Slice(row * scale * width, width);
                var source = overlay.Pixels.Span.Slice(row * overlay.Width, overlay.Width);
                for (int x = 0; x < source.Length; x++)
                    line.Slice(x * scale, scale).Fill(source[x]);
                for (int repeat = 1; repeat < scale; repeat++)
                    line.CopyTo(pixels.Slice((row * scale + repeat) * width, width));
            }

            var region = new BufferImageCopy
            {
                BufferOffset = (ulong)bufferOffset,
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageOffset = new Offset3D(((int)_outputWidth - width) / 2, y, 0),
                ImageExtent = new Extent3D((uint)width, (uint)(height * scale), 1),
            };
            if (!any)
            {
                var srcAccess = currentLayout == ImageLayout.TransferSrcOptimal ? AccessFlags.TransferReadBit : AccessFlags.ShaderWriteBit;
                var srcStage = currentLayout == ImageLayout.TransferSrcOptimal ? PipelineStageFlags.TransferBit : PipelineStageFlags.ComputeShaderBit;
                Barrier(_output, currentLayout, ImageLayout.TransferDstOptimal, srcAccess, AccessFlags.TransferWriteBit, srcStage, PipelineStageFlags.TransferBit);
            }
            _vulkan.Api.CmdCopyBufferToImage(_commandBuffer, _stagingBuffer, _output, ImageLayout.TransferDstOptimal, 1, &region);
            any = true;
        }
        if (any)
            Barrier(_output, ImageLayout.TransferDstOptimal, ImageLayout.TransferSrcOptimal, AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit);
        return any;
    }

    /// <summary>材质包调试:背板覆盖整个窗口的纯黑像素(而不仅是两侧边缘)。</summary>
    public static bool BackdropCoverAll;
    /// <summary>材质包:背板不降亮度。</summary>
    public static bool BackdropNoDim;

    /// <summary>
    /// A2:是否保留旧的 2D 背板覆盖 + 压暗通道。A2 外部 3D 贴图模式下由宿主置 false,
    /// 避免 2D 背板盖住拓宽后的真 3D 背景。默认 true,保持基线行为。
    /// </summary>
    public static bool MarginBackdropEnabled = true;

    // ---- A2:外部 3D 高清贴图表(binding 3) ----
    // 布局(uint 字数):[0]=条目数 n;随后 n 个条目各 HdTextureEntryWords 字
    // (vramOfs, w, h, 像素基址字偏移, hdW, hdH, format, paletteBase)；像素区每像素 1 字: R | G<<8 | B<<16 | A<<24。
    // format/paletteBase 传 uint.MaxValue 表示通配（兼容旧按文件名加载的战斗贴图）。
    // 所有条目只允许远景背景多边形采样(见 Rasterize.slang HdTextureLookup)。
    private const int HdTextureEntryWords = 8;
    private const int HdTextureHeaderWords = 1;

    private Buffer _hdTexturesBuffer;
    private DeviceMemory _hdTexturesMemory;
    private int _hdTexturesBytes;
    private int _hdEmptyFrames;
    private uint[]? _pendingHdWords;
    private bool _hdTexturesDirty;

    /// <summary>A2:一条外部高清贴图。按 (vramOfs 字节地址, 原版宽, 原版高) 匹配 3D 多边形。</summary>
    /// <param name="VramOfs">TEXIMAGE_PARAM 低 16 位 &lt;&lt; 3 的字节地址,与 battle_polys.txt 的 vramOfs 列一致。</param>
    /// <param name="OrigWidth">原版贴图宽(匹配键)。</param>
    /// <param name="OrigHeight">原版贴图高(匹配键)。</param>
    /// <param name="HdWidth">外部高清贴图实际宽,可与 <paramref name="OrigWidth"/> 不同。</param>
    /// <param name="HdHeight">外部高清贴图实际高,可与 <paramref name="OrigHeight"/> 不同。</param>
    public readonly record struct HdTexture(
        uint VramOfs, int OrigWidth, int OrigHeight, int HdWidth, int HdHeight, byte[] Rgba,
        uint Format = uint.MaxValue, uint PaletteBase = uint.MaxValue);

    /// <summary>
    /// A2:贴图表总字节上限。默认 512 MiB（按需分配：只有当前场景实际用到的 HD 图才会占用）。
    /// 可用环境变量 <c>MM3_HD_BUDGET_MB</c> 调整（如 1024），并在启动时自动夹到 Vulkan
    /// <c>maxStorageBufferRange</c> 以内，避免超出设备单缓冲上限。
    /// </summary>
    public static int HdTexturesMaxBytes { get; private set; } = 512 * 1024 * 1024;

    /// <summary>
    /// A2:HD 贴图表初始化容量(字节,默认 64 KiB)。宿主在创建渲染器前、当高清启用且存在
    /// 大世界清单时可提前设为约一张 2048² 贴图的稳态容量(如 26 MiB),这样首次绑定高清贴图
    /// 只需写入映射内存,不再在运行中 DeviceWaitIdle + 销毁重建 buffer(约 10ms 卡顿)。
    /// 该内存只在高清开启时预占;稳态与首次绑定后实际所需容量一致,不额外增加峰值显存。
    /// </summary>
    public static int InitialHdTextureBytes = 64 * 1024;

    private static void ConfigureHdTextureBudget(VulkanDevice vulkan)
    {
        const int defaultMb = 512;
        const long minBytes = 16L * 1024 * 1024;
        int requestedMb = defaultMb;
        string? raw = Environment.GetEnvironmentVariable("MM3_HD_BUDGET_MB");
        if (int.TryParse(raw, out int envMb) && envMb > 0)
        {
            requestedMb = envMb;
        }
        long requested = (long)requestedMb * 1024 * 1024;

        long deviceMax = long.MaxValue;
        try
        {
            vulkan.Api.GetPhysicalDeviceProperties(vulkan.PhysicalDevice, out var properties);
            deviceMax = properties.Limits.MaxStorageBufferRange;
        }
        catch
        {
            // 查询失败时按调用方请求值；后续分配失败会按原逻辑抛错。
        }

        long cappedByDevice = deviceMax == long.MaxValue ? requested : Math.Max(0, deviceMax - 1024 * 1024);
        long effective = Math.Min(Math.Max(requested, minBytes), cappedByDevice);
        if (effective < 1024 * 1024)
        {
            effective = requested;
        }
        HdTexturesMaxBytes = (int)Math.Min(effective, int.MaxValue - 16);
        Console.Error.WriteLine(
            $"[A2] HD 贴图表预算: request={requestedMb} MiB (env MM3_HD_BUDGET_MB) " +
            $"deviceMaxStorageRange={(deviceMax == long.MaxValue ? -1 : deviceMax / 1048576)} MiB " +
            $"effective={HdTexturesMaxBytes / 1048576} MiB");
    }

    /// <summary>
    /// A2:把 HdTexture 集合打包成可直接上传的 uint[] words。纯 CPU 计算,
    /// 可在后台线程调用,避免逐像素转换占用帧线程(原先在 SetHdTextures 里同步执行,
    /// 每张 2048x2048 约 400 万像素循环,是进战斗卡顿的主因)。
    /// 尺寸/像素不匹配的条目会被静默丢弃;总量超过预算的条目也会被丢弃。
    /// </summary>
    public static uint[] PackHdTextures(IReadOnlyList<HdTexture>? textures)
    {
        var valid = new List<HdTexture>();
        if (textures is not null)
        {
            foreach (var texture in textures)
            {
                if (texture.OrigWidth <= 0 || texture.OrigHeight <= 0 || texture.HdWidth <= 0 || texture.HdHeight <= 0)
                {
                    continue;
                }

                if (texture.Rgba is null || texture.Rgba.Length < texture.HdWidth * texture.HdHeight * 4)
                {
                    continue;
                }

                valid.Add(texture);
            }
        }

        uint[] words;
        if (valid.Count == 0)
        {
            words = new uint[HdTextureHeaderWords];
        }
        else
        {
            // 先按上限裁剪,避免超大贴图把显存打爆。
            int budget = HdTexturesMaxBytes / sizeof(uint) - HdTextureHeaderWords;
            var accepted = new List<HdTexture>(valid.Count);
            foreach (var texture in valid)
            {
                int cost = (HdTextureEntryWords + (texture.HdWidth * texture.HdHeight));
                if (cost > budget)
                {
                    continue;
                }

                budget -= cost;
                accepted.Add(texture);
            }

            int pixelBase = HdTextureHeaderWords + (accepted.Count * HdTextureEntryWords);
            int totalPixels = 0;
            foreach (var texture in accepted)
            {
                totalPixels += texture.HdWidth * texture.HdHeight;
            }

            words = new uint[pixelBase + totalPixels];
            words[0] = (uint)accepted.Count;
            int pixelCursor = pixelBase;
            for (int i = 0; i < accepted.Count; i++)
            {
                var texture = accepted[i];
                int entry = HdTextureHeaderWords + (i * HdTextureEntryWords);
                words[entry] = texture.VramOfs;
                words[entry + 1] = (uint)texture.OrigWidth;
                words[entry + 2] = (uint)texture.OrigHeight;
                words[entry + 3] = (uint)pixelCursor;
                words[entry + 4] = (uint)texture.HdWidth;
                words[entry + 5] = (uint)texture.HdHeight;
                words[entry + 6] = texture.Format;
                words[entry + 7] = texture.PaletteBase;
                var rgba = texture.Rgba;
                int pixels = texture.HdWidth * texture.HdHeight;
                MemoryMarshal.Cast<byte, uint>(rgba.AsSpan(0, pixels * 4)).CopyTo(words.AsSpan(pixelCursor, pixels));

                pixelCursor += pixels;
            }
        }

        return words;
    }

    /// <summary>
    /// A2:提交已打包好的贴图表 words(帧线程只做一次 MapMemory 拷贝)。
    /// </summary>
    public void SetHdWords(uint[] words)
    {
        lock (_submittedLock)
        {
            _pendingHdWords = words;
            _hdTexturesDirty = true;
        }
    }

    /// <summary>
    /// A2:提交外部 3D 贴图集合(下一帧渲染前上传)。传 null 或空集合表示全部回落原 VRAM 采样路径。
    /// 兼容旧调用方:内部改为"后台可调用的 PackHdTextures + 帧线程 SetHdWords"。
    /// </summary>
    public void SetHdTextures(IReadOnlyList<HdTexture>? textures)
        => SetHdWords(PackHdTextures(textures));

    private void ApplyPendingHdTextures()
    {
        // 性能诊断:上一次 Submit 内高清表上传耗时(仅 MM3_FIELD_DIAG 读取)。
        LastHdApplyMs = 0.0;
        LastHdApplyResized = false;
        LastHdApplyBytes = 0;
        uint[]? words;
        lock (_submittedLock)
        {
            if (!_hdTexturesDirty)
            {
                if (_hdEmptyFrames > 0 && _hdTexturesBytes > 32 * 1024 * 1024)
                {
                    _hdEmptyFrames++;
                    if (_hdEmptyFrames >= 300)
                    {
                        _hdEmptyFrames = 0;
                        // 连续约 5 秒未再使用高清表时才收缩缓冲，避免进出战斗瞬间反复 DeviceWaitIdle 重建。
                        VulkanDevice.Check(_vulkan.Api.DeviceWaitIdle(_vulkan.Device), "vkDeviceWaitIdle(hdTextures shrink)");
                        DestroyHdTextureBuffer();
                        int shrinkTo = Math.Min(HdTexturesMaxBytes, InitialHdTextureBytes);
                        CreateHdTextureBuffer(shrinkTo);
                        BindStorageBuffer(3, _hdTexturesBuffer);
                        LastHdApplyResized = true;
                    }
                }
                return;
            }

            words = _pendingHdWords;
            _pendingHdWords = null;
            _hdTexturesDirty = false;
        }

        if (words is null)
        {
            return;
        }

        long applyT0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int bytes = words.Length * sizeof(uint);
        LastHdApplyBytes = bytes;
        if (bytes <= HdTextureHeaderWords * sizeof(uint))
        {
            _hdEmptyFrames = _hdTexturesBytes > 32 * 1024 * 1024 ? 1 : 0;
        }
        else
        {
            _hdEmptyFrames = 0;
            if (_hdTexturesBuffer.Handle == 0 || bytes > _hdTexturesBytes)
            {
                // 首次收到真实贴图（或超出当前容量）时重建 buffer。销毁 + 更新描述符会改变 GPU 正在
                // 引用的资源，120FPS 下上一帧命令可能仍在执行，直接销毁会导致 vkQueueSubmit
                // ErrorDeviceLost。此处在命令录制中途调用，不能用 WaitForGPU（它等的 fence 要到
                // SubmitCommands 才 signal，会死锁），只能用 DeviceWaitIdle 等待所有在飞行的命令完成。
                VulkanDevice.Check(_vulkan.Api.DeviceWaitIdle(_vulkan.Device), "vkDeviceWaitIdle(hdTextures resize)");
                DestroyHdTextureBuffer();
                // 按需分配：按当前实际需要 + 有限增长余量（最多 16 MiB），避免一次性吃满 512 MiB 预算。
                long headroom = Math.Min(bytes / 4L, 16L * 1024 * 1024);
                int alloc = (int)Math.Min(HdTexturesMaxBytes, (long)bytes + headroom);
                CreateHdTextureBuffer(alloc);
                BindStorageBuffer(3, _hdTexturesBuffer);
                LastHdApplyResized = true;
            }
        }

        void* mapped;
        VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _hdTexturesMemory, 0, (ulong)bytes, 0, &mapped), "vkMapMemory(hdTextures)");
        words.AsSpan().CopyTo(new Span<uint>(mapped, words.Length));
        _vulkan.Api.UnmapMemory(_vulkan.Device, _hdTexturesMemory);
        LastHdApplyMs = (System.Diagnostics.Stopwatch.GetTimestamp() - applyT0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }

    /// <summary>性能诊断:最近一次 <see cref="Submit"/> 内高清表上传的耗时/字节数/是否重建缓冲。</summary>
    public static double LastHdApplyMs;
    public static bool LastHdApplyResized;
    public static int LastHdApplyBytes;

    private void CreateHdTextureBuffer(int size)
    {
        _hdTexturesBuffer = CreateBuffer(size, BufferUsageFlags.StorageBufferBit, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, out _hdTexturesMemory);
        _hdTexturesBytes = size;

        // 只需清零头部条目计数（4 字节），避免对数百 MiB 的 HostVisible PCIe 内存做同步 Clear() 引发长卡顿。
        void* mapped;
        VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _hdTexturesMemory, 0, (ulong)(HdTextureHeaderWords * sizeof(uint)), 0, &mapped), "vkMapMemory(hdTextures init)");
        *(uint*)mapped = 0u;
        _vulkan.Api.UnmapMemory(_vulkan.Device, _hdTexturesMemory);
    }

    private void DestroyHdTextureBuffer()
    {
        if (_hdTexturesBuffer.Handle != 0)
        {
            _vulkan.Api.DestroyBuffer(_vulkan.Device, _hdTexturesBuffer, null);
            _hdTexturesBuffer = default;
        }

        if (_hdTexturesMemory.Handle != 0)
        {
            _vulkan.Api.FreeMemory(_vulkan.Device, _hdTexturesMemory, null);
            _hdTexturesMemory = default;
        }

        _hdTexturesBytes = 0;
    }

    /// <summary>
    /// 上一次 <see cref="Submit"/> 的多边形里是否存在远景背景(深度 &gt;= 16000000)。
    /// 宿主用它决定何时导出 battle_polys.txt,避免在进战斗初期导出空数据。
    /// </summary>
    public static bool LastFrameHasFarBackground;

    private const long FarBackgroundDepth = 16_000_000;

    private static bool ContainsFarBackground(IReadOnlyList<GeometryEngine.Polygon> polygons)
    {
        for (int i = 0; i < polygons.Count; i++)
        {
            var polygon = polygons[i];
            if (polygon.Depths.Length > 0 && polygon.Depths[0] >= FarBackgroundDepth)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>运行期诊断位(bit0 = 关掉 VRAM 读)。每次提交 push constant 时写入。</summary>
    public static uint DebugFlags;

    private void PushParameters(DrawParameters parameters)
    {
        parameters.DebugFlags = DebugFlags;
        _vulkan.Api.CmdPushConstants(_commandBuffer, _pipelineLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(DrawParameters), &parameters);
    }

    private void RenderingBarrier()
    {
        var barrier = new BufferMemoryBarrier
        {
            SType = StructureType.BufferMemoryBarrier,
            SrcAccessMask = AccessFlags.ShaderWriteBit,
            DstAccessMask = AccessFlags.ShaderReadBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _renderingBuffer,
            Size = Vk.WholeSize,
        };
        _vulkan.Api.CmdPipelineBarrier(_commandBuffer, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.ComputeShaderBit, 0, 0, null, 1, &barrier, 0, null);
    }

    private bool EnsureOutput(uint width, uint height)
    {
        if (width == _outputWidth && height == _outputHeight)
        {
            return false;
        }

        DestroyOutput();

        var info = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            Extent = new Extent3D(width, height, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.StorageBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.ColorAttachmentBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined,
        };
        VulkanDevice.Check(_vulkan.Api.CreateImage(_vulkan.Device, in info, null, out _output), "vkCreateImage");

        _vulkan.Api.GetImageMemoryRequirements(_vulkan.Device, _output, out var requirements);
        var allocation = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = requirements.Size,
            MemoryTypeIndex = _vulkan.FindMemoryType(requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
        };
        VulkanDevice.Check(_vulkan.Api.AllocateMemory(_vulkan.Device, in allocation, null, out _outputMemory), "vkAllocateMemory");
        VulkanDevice.Check(_vulkan.Api.BindImageMemory(_vulkan.Device, _output, _outputMemory, 0), "vkBindImageMemory");

        var viewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _output,
            ViewType = ImageViewType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
        };
        VulkanDevice.Check(_vulkan.Api.CreateImageView(_vulkan.Device, in viewInfo, null, out _outputView), "vkCreateImageView");

        var imageInfo = new DescriptorImageInfo { ImageView = _outputView, ImageLayout = ImageLayout.General };
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _descriptorSet,
            DstBinding = 1,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageImage,
            PImageInfo = &imageInfo,
        };
        _vulkan.Api.UpdateDescriptorSets(_vulkan.Device, 1, &write, 0, null);

        var transitionImageInfo = new DescriptorImageInfo { ImageView = _outputView, ImageLayout = ImageLayout.General };
        var transitionWrite = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _transitionDescriptorSet,
            DstBinding = 0,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageImage,
            PImageInfo = &transitionImageInfo,
        };
        _vulkan.Api.UpdateDescriptorSets(_vulkan.Device, 1, &transitionWrite, 0, null);

        if (_backdropView.Handle != 0)
        {
            var mWrite = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _marginDescriptorSet,
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageImage,
                PImageInfo = &imageInfo,
            };
            _vulkan.Api.UpdateDescriptorSets(_vulkan.Device, 1, &mWrite, 0, null);
        }

        _outputWidth = width;
        _outputValid = false;
        _outputHeight = height;
        RecreateHwCompositeOutputFramebuffer();
        Log($"output target resized -> {width}x{height} (scale3D={Scale3D})");
        return true;
    }

    private void DestroyOutput()
    {
        DestroyHwCompositeOutputFramebuffer();
        _vulkan.Api.DestroyImageView(_vulkan.Device, _outputView, null);
        _vulkan.Api.DestroyImage(_vulkan.Device, _output, null);
        _vulkan.Api.FreeMemory(_vulkan.Device, _outputMemory, null);
        (_output, _outputMemory, _outputView) = (default, default, default);
        _outputValid = false;
    }

    private void CreateBuffers(int frameCapacity)
    {
        _frameBuffer = CreateBuffer(frameCapacity, BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferDstBit, MemoryPropertyFlags.DeviceLocalBit, out _frameMemory);
        _stagingBuffer = CreateBuffer(frameCapacity + _overlayCapacity, BufferUsageFlags.TransferSrcBit, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, out _stagingMemory);

        void* staging;
        VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _stagingMemory, 0, (ulong)(frameCapacity + _overlayCapacity), 0, &staging), "vkMapMemory");
        _staging = (byte*)staging;
        _frameCapacity = frameCapacity;
        BindStorageBuffer(0, _frameBuffer);
        if (!_hasBgPlaneBuffer)
        {
            CreateBgPlaneBuffer();
        }

        if (!_hasDiagBuffer)
        {
            CreateDiagBuffer();
        }

        if (!_hasObjPlaneBuffer)
        {
            CreateObjPlaneBuffer();
        }
        // 新建/重建帧缓冲后必须让 SkipUnchanged3D 重新认为"这一帧是新的":
        // rendering 缓冲和这里的 _lastFrameHash 都可能来自上一块缓冲,
        // 若内容哈希恰好相同就会跳过 3D,而新缓冲里的 rendering 还是空的 —— 表现为 3D 背景整块不见。
        _lastFrameHash = 0;
        _frameUnchanged = false;
    }

    /// <summary>
    /// 建立 BG 平面的**存储缓冲**（1024x384 个 uint，绑定 4）+ host-visible 中转缓冲。
    /// 数据由 <see cref="SubmitCpuBgPlanes"/> 逐帧写入；着色器在 <c>BackgroundPixel()</c> 里读一个字
    /// 取代整条 VRAM 取址链（打包格式见 <c>CpuScanline.ComposeBgPlanes</c>）。
    /// <para>
    /// 为什么是 buffer 而不是 storage image：相邻片元读的是相邻的 x，buffer 读天然是合并访问；
    /// 早先那版用 <c>R32_UINT</c> 存储图像 + <c>imageLoad</c>，实测只省下 ~12ms（2D 合成仍 ~110ms），
    /// 说明图像通道的随机/半随机读取在 Adreno 上并不比 buffer 快。改成 buffer 让同一 warp 的
    /// 32 个 lane 落在同一条 cache line 上，成本应该接近"一次合并读"。
    /// </para>
    /// </summary>
    private void CreateBgPlaneBuffer()
    {
        _bgPlaneBuffer = CreateBuffer(BgPlaneBytes, BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferDstBit, MemoryPropertyFlags.DeviceLocalBit, out _bgPlaneBufferMemory);
        _bgPlaneStagingNeedsFlush = false;
        lock (_bgPlaneLock)
        {
            for (int slot = 0; slot < BgPlaneStagingCount; slot++)
            {
                _bgPlaneReady[slot] = false;
                _bgPlaneReadyVersion[slot] = 0;
                Buffer stagingBuffer = CreateHostStagingBuffer(
                    BgPlaneBytes,
                    BufferUsageFlags.TransferSrcBit,
                    out DeviceMemory stagingMemory,
                    out bool needsFlush);
                _bgPlaneStagingBuffers[slot] = stagingBuffer;
                _bgPlaneStagingMemories[slot] = stagingMemory;
                _bgPlaneStagingNeedsFlush |= needsFlush;
                void* mapped;
                VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, stagingMemory, 0, BgPlaneBytes, 0, &mapped), "vkMapMemory(bgPlanes)");
                _bgPlaneStagingPtrs[slot] = (nint)mapped;
            }

            _bgPlaneVersionCounter = 0;
            _bgPlaneLastPublishedSlot = -1;
            Array.Fill(_bgPlaneSlotInFlight, -1);
        }

        BindStorageBuffer(4, _bgPlaneBuffer);
        _hasBgPlaneBuffer = true;
    }

    /// <summary>
    /// 创建 host-visible staging 缓冲并优先选 HOST_CACHED（CPU 写入更快）；
    /// 若选到的内存类型不是 COHERENT 则返回 needsFlush=true，上传前必须 vkFlushMappedMemoryRanges。
    /// </summary>
    private Buffer CreateHostStagingBuffer(int size, BufferUsageFlags usage, out DeviceMemory memory, out bool needsFlush)
    {
        var info = new BufferCreateInfo { SType = StructureType.BufferCreateInfo, Size = (ulong)size, Usage = usage, SharingMode = SharingMode.Exclusive };
        VulkanDevice.Check(_vulkan.Api.CreateBuffer(_vulkan.Device, in info, null, out var buffer), "vkCreateBuffer(staging)");
        _vulkan.Api.GetBufferMemoryRequirements(_vulkan.Device, buffer, out var requirements);

        uint typeIndex;
        needsFlush = false;
        try
        {
            typeIndex = _vulkan.FindMemoryType(
                requirements.MemoryTypeBits,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCachedBit | MemoryPropertyFlags.HostCoherentBit);
        }
        catch (InvalidOperationException)
        {
            try
            {
                typeIndex = _vulkan.FindMemoryType(
                    requirements.MemoryTypeBits,
                    MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCachedBit);
                needsFlush = true;
            }
            catch (InvalidOperationException)
            {
                typeIndex = _vulkan.FindMemoryType(
                    requirements.MemoryTypeBits,
                    MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
            }
        }

        _vulkan.Api.GetPhysicalDeviceMemoryProperties(_vulkan.PhysicalDevice, out var memoryProperties);
        Log($"bgPlanes staging memory: type={typeIndex} flags={memoryProperties.MemoryTypes[(int)typeIndex].PropertyFlags} needsFlush={needsFlush}");

        var allocation = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = requirements.Size,
            MemoryTypeIndex = typeIndex,
        };
        VulkanDevice.Check(_vulkan.Api.AllocateMemory(_vulkan.Device, in allocation, null, out memory), "vkAllocateMemory(staging)");
        VulkanDevice.Check(_vulkan.Api.BindBufferMemory(_vulkan.Device, buffer, memory, 0), "vkBindBufferMemory(staging)");
        return buffer;
    }

    // ---- 诊断:着色器侧"BG 快速路径 vs 原路径"不一致记录区（绑定点 5） ----
    private const int DiagWords = 256;

    private Buffer _diagBuffer;
    private DeviceMemory _diagMemory;
    private uint* _diagMapped;
    private bool _hasDiagBuffer;

    private void CreateDiagBuffer()
    {
        _diagBuffer = CreateBuffer(DiagWords * sizeof(uint), BufferUsageFlags.StorageBufferBit,
                                   MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, out _diagMemory);
        void* mapped;
        VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _diagMemory, 0, DiagWords * sizeof(uint), 0, &mapped), "vkMapMemory(diag)");
        _diagMapped = (uint*)mapped;
        for (int i = 0; i < DiagWords; i++)
        {
            _diagMapped[i] = 0;
        }

        BindStorageBuffer(5, _diagBuffer);
        _hasDiagBuffer = true;
    }

    private void CreateObjPlaneBuffer()
    {
        _objPlaneBuffer = CreateBuffer(256 * 384 * sizeof(uint), BufferUsageFlags.StorageBufferBit,
                                       MemoryPropertyFlags.DeviceLocalBit, out _objPlaneMemory);
        BindStorageBuffer(5, _objPlaneBuffer);
        _hasObjPlaneBuffer = true;
    }

    private void DestroyObjPlaneBuffer()
    {
        if (!_hasObjPlaneBuffer)
        {
            return;
        }

        _vulkan.Api.DestroyBuffer(_vulkan.Device, _objPlaneBuffer, null);
        _vulkan.Api.FreeMemory(_vulkan.Device, _objPlaneMemory, null);
        _hasObjPlaneBuffer = false;
    }

    private void DestroyDiagBuffer()
    {
        if (!_hasDiagBuffer)
        {
            return;
        }

        _vulkan.Api.UnmapMemory(_vulkan.Device, _diagMemory);
        _diagMapped = null;
        _vulkan.Api.DestroyBuffer(_vulkan.Device, _diagBuffer, null);
        _vulkan.Api.FreeMemory(_vulkan.Device, _diagMemory, null);
        _hasDiagBuffer = false;
    }

    /// <summary>读诊断记录区的一个字（host-coherent，直接读映射内存）。index 0 = 记录条数。</summary>
    public uint ReadDiagWord(int index)
    {
        if (!_hasDiagBuffer || _diagMapped is null || index < 0 || index >= DiagWords)
        {
            return 0;
        }

        return _diagMapped[index];
    }

    /// <summary>清空诊断记录（下一次不一致从 #0 重新记）。</summary>
    public void ClearDiag()
    {
        if (!_hasDiagBuffer || _diagMapped is null)
        {
            return;
        }

        for (int i = 0; i < DiagWords; i++)
        {
            _diagMapped[i] = 0;
        }
    }

    private void DestroyBgPlaneBuffer()
    {
        if (!_hasBgPlaneBuffer)
        {
            return;
        }

        lock (_bgPlaneLock)
        {
            for (int slot = 0; slot < BgPlaneStagingCount; slot++)
            {
                if (_bgPlaneStagingPtrs[slot] != 0)
                {
                    _vulkan.Api.UnmapMemory(_vulkan.Device, _bgPlaneStagingMemories[slot]);
                    _bgPlaneStagingPtrs[slot] = 0;
                }

                _vulkan.Api.DestroyBuffer(_vulkan.Device, _bgPlaneStagingBuffers[slot], null);
                _vulkan.Api.FreeMemory(_vulkan.Device, _bgPlaneStagingMemories[slot], null);
                _bgPlaneStagingBuffers[slot] = default;
                _bgPlaneStagingMemories[slot] = default;
                _bgPlaneReady[slot] = false;
                _bgPlaneReadyVersion[slot] = 0;
            }

            _bgPlaneLastPublishedSlot = -1;
            Array.Fill(_bgPlaneSlotInFlight, -1);
        }

        _vulkan.Api.DestroyBuffer(_vulkan.Device, _bgPlaneBuffer, null);
        _vulkan.Api.FreeMemory(_vulkan.Device, _bgPlaneBufferMemory, null);
        _hasBgPlaneBuffer = false;
    }

    /// <summary>
    /// 取一个可写的 BG 平面槽位（未被发布、也不是 GPU 正在读的槽位）。
    /// 返回 false 表示两块都在用（调用方稍后重试）。
    /// </summary>
    public bool TryAcquireBgPlaneSlot(out int slot)
    {
        slot = -1;
        if (!_hasBgPlaneBuffer)
        {
            return false;
        }

        lock (_bgPlaneLock)
        {
            for (int s = 0; s < BgPlaneStagingCount; s++)
            {
                if (_bgPlaneReady[s] || _bgPlaneSlotInFlight[0] == s || _bgPlaneSlotInFlight[1] == s)
                {
                    continue;
                }

                slot = s;
                return true;
            }

            // 四个槽位全在 ready/in-flight 时，复用最旧的 ready 槽位。UploadBgPlanes 只上传最新版本，
            // 旧 ready 本来就会被丢弃；否则 cpu2d 会永远等不到空闲槽位，导致 _cpu2dDone 永不置位。
            int oldestReady = -1;
            int oldestVersion = int.MaxValue;
            for (int s = 0; s < BgPlaneStagingCount; s++)
            {
                if (_bgPlaneReady[s] && _bgPlaneSlotInFlight[0] != s && _bgPlaneSlotInFlight[1] != s &&
                    _bgPlaneReadyVersion[s] < oldestVersion)
                {
                    oldestVersion = _bgPlaneReadyVersion[s];
                    oldestReady = s;
                }
            }

            if (oldestReady >= 0)
            {
                _bgPlaneReady[oldestReady] = false;
                slot = oldestReady;
                return true;
            }
        }

        return false;
    }

    /// <summary>取槽位对应的映射内存 span，供 mm3-cpu2d 直接写入（1.5MB，零额外拷贝）。</summary>
    public Span<uint> GetBgPlaneSlotSpan(int slot)
    {
        if (slot < 0 || slot >= BgPlaneStagingCount || _bgPlaneStagingPtrs[slot] == 0)
        {
            return Span<uint>.Empty;
        }

        return new Span<uint>((void*)_bgPlaneStagingPtrs[slot], BgPlaneWords);
    }

    /// <summary>合成线程写完槽位后发布；模拟线程不再搬 1.5MB。</summary>
    public void PublishBgPlaneSlot(int slot)
    {
        if (slot < 0 || slot >= BgPlaneStagingCount || !_hasBgPlaneBuffer)
        {
            return;
        }

        lock (_bgPlaneLock)
        {
            _bgPlaneReady[slot] = true;
            _bgPlaneReadyVersion[slot] = ++_bgPlaneVersionCounter;
            _bgPlaneLastPublishedSlot = slot;
        }
    }

    /// <summary>诊断用：把最近发布/上传槽位的平面拷贝到托管数组（cpudump 自比对）。</summary>
    public bool TryCopyLatestBgPlanes(Span<uint> destination)
    {
        if (!_hasBgPlaneBuffer || destination.Length < BgPlaneWords)
        {
            return false;
        }

        lock (_bgPlaneLock)
        {
            int inFlight = _bgPlaneSlotInFlight[_flightIndex];
            int slot = _bgPlaneLastPublishedSlot >= 0 ? _bgPlaneLastPublishedSlot : (inFlight >= 0 ? inFlight : _bgPlaneSlotInFlight[1 - _flightIndex]);
            if (slot < 0 || _bgPlaneStagingPtrs[slot] == 0)
            {
                return false;
            }

            new ReadOnlySpan<uint>((void*)_bgPlaneStagingPtrs[slot], BgPlaneWords).CopyTo(destination[..BgPlaneWords]);
            return true;
        }
    }

    /// <summary>GPU 空闲（fence 已等完）时释放“上传中”槽位。</summary>
    private void NotifyGpuIdle()
    {
        if (!_hasBgPlaneBuffer)
        {
            return;
        }

        lock (_bgPlaneLock)
        {
            _bgPlaneSlotInFlight[_flightIndex] = -1;
        }
    }

    /// <summary>把最新发布的 BG 平面槽位送到显存（每帧最多一次）。</summary>
    private void UploadBgPlanes()
    {
        if (!_hasBgPlaneBuffer)
        {
            return;
        }

        int slot = -1;
        int bestVersion = -1;
        lock (_bgPlaneLock)
        {
            for (int s = 0; s < BgPlaneStagingCount; s++)
            {
                if (_bgPlaneReady[s] && _bgPlaneReadyVersion[s] > bestVersion)
                {
                    bestVersion = _bgPlaneReadyVersion[s];
                    slot = s;
                }
            }

            if (slot < 0)
            {
                return;
            }

            // 旧版本直接丢弃：只送最新一帧。
            for (int s = 0; s < BgPlaneStagingCount; s++)
            {
                _bgPlaneReady[s] = false;
            }

            _bgPlaneSlotInFlight[_flightIndex] = slot;
            _bgPlaneUploadedOnce = true;
            if (_bgPlaneStagingNeedsFlush)
            {
                var range = new MappedMemoryRange
                {
                    SType = StructureType.MappedMemoryRange,
                    Memory = _bgPlaneStagingMemories[slot],
                    Offset = 0,
                    Size = Vk.WholeSize,
                };
                VulkanDevice.Check(_vulkan.Api.FlushMappedMemoryRanges(_vulkan.Device, 1, &range), "vkFlushMappedMemoryRanges(bgPlanes)");
            }

            var copy = new BufferCopy(0, 0, BgPlaneBytes);
            _vulkan.Api.CmdCopyBuffer(_commandBuffer, _bgPlaneStagingBuffers[slot], _bgPlaneBuffer, 1, &copy);
        }

        var barrier = new BufferMemoryBarrier
        {
            SType = StructureType.BufferMemoryBarrier,
            SrcAccessMask = AccessFlags.TransferWriteBit,
            DstAccessMask = AccessFlags.ShaderReadBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _bgPlaneBuffer,
            Size = Vk.WholeSize,
        };
        _vulkan.Api.CmdPipelineBarrier(_commandBuffer, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.FragmentShaderBit, 0, 0, null, 1, &barrier, 0, null);
    }

    private void BindStorageBuffer(uint binding, Buffer buffer)
    {
        var bufferInfo = new DescriptorBufferInfo { Buffer = buffer, Range = Vk.WholeSize };
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _descriptorSet,
            DstBinding = binding,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageBuffer,
            PBufferInfo = &bufferInfo,
        };
        _vulkan.Api.UpdateDescriptorSets(_vulkan.Device, 1, &write, 0, null);
    }

    private void DestroyBuffers()
    {
        DestroyObjPlaneBuffer();
        DestroyBgPlaneBuffer();
        DestroyDiagBuffer();
        DestroyFrameBuffers();
    }

    private void DestroyFrameBuffers()
    {
        _vulkan.Api.DestroyBuffer(_vulkan.Device, _stagingBuffer, null);
        _vulkan.Api.FreeMemory(_vulkan.Device, _stagingMemory, null);
        _vulkan.Api.DestroyBuffer(_vulkan.Device, _frameBuffer, null);
        _vulkan.Api.FreeMemory(_vulkan.Device, _frameMemory, null);
    }

    private Buffer CreateBuffer(int size, BufferUsageFlags usage, MemoryPropertyFlags properties, out DeviceMemory memory)
    {
        var info = new BufferCreateInfo { SType = StructureType.BufferCreateInfo, Size = (ulong)size, Usage = usage, SharingMode = SharingMode.Exclusive };
        VulkanDevice.Check(_vulkan.Api.CreateBuffer(_vulkan.Device, in info, null, out var buffer), "vkCreateBuffer");

        _vulkan.Api.GetBufferMemoryRequirements(_vulkan.Device, buffer, out var requirements);
        var allocation = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = requirements.Size,
            MemoryTypeIndex = _vulkan.FindMemoryType(requirements.MemoryTypeBits, properties),
        };
        VulkanDevice.Check(_vulkan.Api.AllocateMemory(_vulkan.Device, in allocation, null, out memory), "vkAllocateMemory");
        VulkanDevice.Check(_vulkan.Api.BindBufferMemory(_vulkan.Device, buffer, memory, 0), "vkBindBufferMemory");
        return buffer;
    }

    private void Barrier(Image image, ImageLayout oldLayout, ImageLayout newLayout, AccessFlags srcAccess, AccessFlags dstAccess, PipelineStageFlags srcStage, PipelineStageFlags dstStage)
    {
        var barrier = new ImageMemoryBarrier
        {
            SType = StructureType.ImageMemoryBarrier,
            SrcAccessMask = srcAccess,
            DstAccessMask = dstAccess,
            OldLayout = oldLayout,
            NewLayout = newLayout,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = image,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
        };
        _vulkan.Api.CmdPipelineBarrier(_commandBuffer, srcStage, dstStage, 0, 0, null, 0, null, 1, &barrier);
    }

    private void WaitForFence(Fence fence)
    {
        if (fence.Handle != 0)
        {
            VulkanDevice.Check(_vulkan.Api.WaitForFences(_vulkan.Device, 1, &fence, true, ulong.MaxValue), "vkWaitForFences");
        }
        FlushBackdropStagingCleanup();
    }

    private void WaitForGPU()
    {
        for (int i = 0; i < MaxFramesInFlight; i++)
        {
            WaitForFence(_fences[i]);
        }
    }

    private void BeginRecording()
    {
        VulkanDevice.Check(_vulkan.Api.ResetCommandBuffer(_commandBuffer, 0), "vkResetCommandBuffer");
        var info = new CommandBufferBeginInfo { SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit };
        VulkanDevice.Check(_vulkan.Api.BeginCommandBuffer(_commandBuffer, in info), "vkBeginCommandBuffer");
    }

    private void SubmitCommands(Semaphore wait, Semaphore signal)
    {
        var fence = _fence;
        VulkanDevice.Check(_vulkan.Api.ResetFences(_vulkan.Device, 1, &fence), "vkResetFences");
        var commandBuffer = _commandBuffer;
        var waitStage = PipelineStageFlags.TransferBit;
        var info = new SubmitInfo
        {
            SType = StructureType.SubmitInfo,
            WaitSemaphoreCount = wait.Handle == 0 ? 0u : 1,
            PWaitSemaphores = &wait,
            PWaitDstStageMask = &waitStage,
            CommandBufferCount = 1,
            PCommandBuffers = &commandBuffer,
            SignalSemaphoreCount = signal.Handle == 0 ? 0u : 1,
            PSignalSemaphores = &signal,
        };
        VulkanDevice.Check(_vulkan.Api.QueueSubmit(_vulkan.Queue, 1, &info, _fence), "vkQueueSubmit");
    }

    private void EndRecording()
    {
        VulkanDevice.Check(_vulkan.Api.EndCommandBuffer(_commandBuffer), "vkEndCommandBuffer");
    }

    private DescriptorSetLayout CreateDescriptorSetLayout()
    {
        fixed (DescriptorSetLayoutBinding* bindings = MainSetBindings)
        {
            var info = new DescriptorSetLayoutCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                BindingCount = (uint)MainSetBindings.Length,
                PBindings = bindings,
            };
            VulkanDevice.Check(_vulkan.Api.CreateDescriptorSetLayout(_vulkan.Device, in info, null, out var layout), "vkCreateDescriptorSetLayout");
            return layout;
        }
    }

    private PipelineLayout CreatePipelineLayout()
    {
        var descriptorSetLayout = _descriptorSetLayout;
        var pushConstants = new PushConstantRange(ShaderStageFlags.ComputeBit, 0, (uint)sizeof(DrawParameters));
        var info = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &descriptorSetLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &pushConstants,
        };
        VulkanDevice.Check(_vulkan.Api.CreatePipelineLayout(_vulkan.Device, in info, null, out var layout), "vkCreatePipelineLayout");
        return layout;
    }

    /// <summary>
    /// Optional path to a <c>VkPipelineCache</c> blob. When set, the SPIR-V is only translated to ISA once: later
    /// runs load the driver's compiled pipelines instead of recompiling them (on an Adreno 640 the two fallback
    /// shaders alone take ~17 s to compile, which is most of the Android startup black screen).
    /// </summary>
    public string? PipelineCachePath { get; set; }

    /// <summary>
    /// Process-wide default for <see cref="PipelineCachePath"/>. A host sets this once (the path can only be known
    /// before the renderer is constructed, because the cache is created together with the Vulkan device).
    /// </summary>
    public static string? DefaultPipelineCachePath { get; set; }

    private PipelineCache _pipelineCache;

    private void CreatePipelineCache()
    {
        PipelineCachePath ??= DefaultPipelineCachePath;
        byte[]? initial = null;
        if (!string.IsNullOrEmpty(PipelineCachePath))
        {
            try
            {
                if (File.Exists(PipelineCachePath))
                {
                    initial = File.ReadAllBytes(PipelineCachePath);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        fixed (byte* initialData = initial)
        {
            var info = new PipelineCacheCreateInfo
            {
                SType = StructureType.PipelineCacheCreateInfo,
                InitialDataSize = initial is null ? 0 : (nuint)initial.Length,
                PInitialData = initial is null ? null : initialData,
            };
            if (_vulkan.Api.CreatePipelineCache(_vulkan.Device, in info, null, out _pipelineCache) != Result.Success)
            {
                _pipelineCache = default;
            }
        }

        Log($"pipeline cache: {(initial is null ? "cold start" : $"{initial.Length} bytes from disk")}");
    }

    private void SavePipelineCache()
    {
        if (_pipelineCache.Handle == 0 || string.IsNullOrEmpty(PipelineCachePath))
        {
            return;
        }

        try
        {
            nuint size = 0;
            if (_vulkan.Api.GetPipelineCacheData(_vulkan.Device, _pipelineCache, ref size, null) != Result.Success || size == 0)
            {
                return;
            }

            var buffer = new byte[(int)size];
            fixed (byte* pointer = buffer)
            {
                if (_vulkan.Api.GetPipelineCacheData(_vulkan.Device, _pipelineCache, ref size, pointer) != Result.Success)
                {
                    return;
                }
            }

            File.WriteAllBytes(PipelineCachePath, buffer);
            Log($"pipeline cache: saved {buffer.Length} bytes");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"pipeline cache: save failed ({e.Message})");
        }
    }

    private Pipeline CreatePipeline(string entryPoint) => CreatePipeline(entryPoint, _pipelineLayout);

    private Pipeline TryCreatePipeline(string entryPoint, PipelineLayout layout, List<string> failures)
    {
        try
        {
            long startTicks = Stopwatch.GetTimestamp();
            Log($"pipeline start: {entryPoint}");
            var pipeline = CreatePipeline(entryPoint, layout);
            double elapsedMs = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
            Log($"pipeline ok: {entryPoint} ({elapsedMs:F1} ms)");
            if (OperatingSystem.IsAndroid())
            {
                // Persist incrementally on Android so a driver hang/abort in a later pipeline never drops earlier work.
                SavePipelineCache();
            }
            return pipeline;
        }
        catch (Exception e)
        {
            Log($"pipeline FAILED: {entryPoint}: {e.Message}");
            failures.Add(entryPoint);
            return default;
        }
    }

    private Pipeline CreatePipeline(string entryPoint, PipelineLayout pipelineLayout)
    {
        using var stream = typeof(FrameRenderer).Assembly.GetManifestResourceStream($"{entryPoint}.spv")!;
        byte[] code = new byte[stream.Length];
        stream.ReadExactly(code);
        Log($"pipeline spv: {entryPoint} ({code.Length} bytes)");

        fixed (byte* codePointer = code)
        fixed (byte* main = "main\0"u8)
        {
            var moduleInfo = new ShaderModuleCreateInfo { SType = StructureType.ShaderModuleCreateInfo, CodeSize = (nuint)code.Length, PCode = (uint*)codePointer };
            VulkanDevice.Check(_vulkan.Api.CreateShaderModule(_vulkan.Device, in moduleInfo, null, out var module), "vkCreateShaderModule");
            try
            {
                var info = new ComputePipelineCreateInfo
                {
                    SType = StructureType.ComputePipelineCreateInfo,
                    Stage = new PipelineShaderStageCreateInfo
                    {
                        SType = StructureType.PipelineShaderStageCreateInfo,
                        Stage = ShaderStageFlags.ComputeBit,
                        Module = module,
                        PName = main,
                    },
                    Layout = pipelineLayout,
                };
                Result pipelineResult = _vulkan.Api.CreateComputePipelines(_vulkan.Device, _pipelineCache, 1, in info, null, out var pipeline);
                if (pipelineResult != Result.Success)
                {
                    // Name the shader: a driver that rejects one variant (e.g. the no-int64 emulation) is otherwise
                    // indistinguishable from a generic pipeline failure.
                    throw new InvalidOperationException(
                        $"vkCreateComputePipelines failed for '{entryPoint}' with {pipelineResult}.");
                }
                return pipeline;
            }
            finally
            {
                _vulkan.Api.DestroyShaderModule(_vulkan.Device, module, null);
            }
        }
    }

    /// <summary>
    /// 按 <see cref="MainSetBindings"/> 里每种描述符类型的实际个数来建池。
    /// <paramref name="extraPerType"/> 是每种描述符的额外余量,只有驱动在首次分配报
    /// <c>VK_ERROR_OUT_OF_POOL_MEMORY</c> 的回退路径才会用到。
    /// </summary>
    private DescriptorPool CreateDescriptorPool(uint extraPerType = 0)
    {
        DescriptorPoolSize* sizes = stackalloc DescriptorPoolSize[MainSetBindings.Length];
        uint count = 0;
        foreach (var binding in MainSetBindings)
        {
            uint slot = uint.MaxValue;
            for (uint i = 0; i < count; i++)
            {
                if (sizes[i].Type == binding.DescriptorType)
                {
                    slot = i;
                    break;
                }
            }

            if (slot == uint.MaxValue)
            {
                slot = count++;
                sizes[slot] = new DescriptorPoolSize(binding.DescriptorType, 0);
            }

            sizes[slot] = new DescriptorPoolSize(binding.DescriptorType, sizes[slot].DescriptorCount + binding.DescriptorCount + extraPerType);
        }

        var info = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = 1,
            PoolSizeCount = count,
            PPoolSizes = sizes,
        };
        VulkanDevice.Check(_vulkan.Api.CreateDescriptorPool(_vulkan.Device, in info, null, out var pool), "vkCreateDescriptorPool");
        return pool;
    }

    // ---- 画面后处理滤镜 ----
    private struct FilterParameters
    {
        public uint TopMode;
        public uint BottomMode;
        public uint Width;
        public uint Height;
        public uint TopStrength;
        public uint BottomStrength;
        public uint PixelScale;
        public uint TopX0;
        public uint TopY0;
        public uint TopX1;
        public uint TopY1;
        public uint BottomX0;
        public uint BottomY0;
        public uint BottomX1;
        public uint BottomY1;
        public float TopOpacity;
        public float BottomOpacity;
        public uint OverlayActive;
        public float BlackBgScale;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BattleTransitionParameters
    {
        public uint Mode;
        public uint Width;
        public uint Height;
        public uint TopHeight;
        public float Progress;
        public float Amount;
        public float Aspect;
        public float Reserved1;
    }

    // Blit 各分支记录的上/下屏目标矩形（中间纹理像素坐标），供滤镜按像素位置区分两块屏。
    // 最近一次合成使用的主屏范围，单位为交换链像素。
    public (uint X0, uint Y0, uint X1, uint Y1) MainScreenBounds =>
        (_topRectX0, _topRectY0, _topRectX1, _topRectY1);

    // 最近一次合成使用的下屏范围，单位为交换链像素（供自绘下屏窗口定位）。
    public (uint X0, uint Y0, uint X1, uint Y1) SubScreenBounds =>
        (_bottomRectX0, _bottomRectY0, _bottomRectX1, _bottomRectY1);

    private uint _topRectX0, _topRectY0, _topRectX1, _topRectY1;
    private uint _bottomRectX0, _bottomRectY0, _bottomRectX1, _bottomRectY1;

    private void SetScreenRects(int topX0, int topY0, int topX1, int topY1, int bottomX0, int bottomY0, int bottomX1, int bottomY1)
    {
        (_topRectX0, _topRectY0, _topRectX1, _topRectY1) = ((uint)Math.Max(0, topX0), (uint)Math.Max(0, topY0), (uint)Math.Max(0, topX1), (uint)Math.Max(0, topY1));
        (_bottomRectX0, _bottomRectY0, _bottomRectX1, _bottomRectY1) = ((uint)Math.Max(0, bottomX0), (uint)Math.Max(0, bottomY0), (uint)Math.Max(0, bottomX1), (uint)Math.Max(0, bottomY1));
    }

    private static bool IsPostFilter(GraphicsFilter filter) => filter >= GraphicsFilter.Sharp;

    private static uint FilterMode(GraphicsFilter filter) => filter switch
    {
        GraphicsFilter.Sharp => 1,
        GraphicsFilter.Scanline => 2,
        GraphicsFilter.Lcd => 3,
        GraphicsFilter.NdsColor => 4,
        GraphicsFilter.Brightness => 5,
        GraphicsFilter.Saturation => 6,
        GraphicsFilter.Ntsc => 7,
        GraphicsFilter.UltraSharp => 8,
        GraphicsFilter.Dmg => 9,
        GraphicsFilter.HdEnhance => 10,
        _ => 0,
    };

    private DescriptorSetLayout CreateFilterDescriptorSetLayout()
    {
        var bindings = stackalloc DescriptorSetLayoutBinding[2];
        bindings[0] = new DescriptorSetLayoutBinding
        {
            Binding = 0,
            DescriptorType = DescriptorType.StorageImage,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.ComputeBit,
        };
        bindings[1] = new DescriptorSetLayoutBinding
        {
            Binding = 1,
            DescriptorType = DescriptorType.StorageImage,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.ComputeBit,
        };
        var info = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 2,
            PBindings = bindings,
        };
        VulkanDevice.Check(_vulkan.Api.CreateDescriptorSetLayout(_vulkan.Device, in info, null, out var layout), "vkCreateDescriptorSetLayout(filter)");
        return layout;
    }

    private PipelineLayout CreateFilterPipelineLayout()
    {
        var descriptorSetLayout = _filterDescriptorSetLayout;
        var pushConstants = new PushConstantRange(ShaderStageFlags.ComputeBit, 0, (uint)sizeof(FilterParameters));
        var info = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &descriptorSetLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &pushConstants,
        };
        VulkanDevice.Check(_vulkan.Api.CreatePipelineLayout(_vulkan.Device, in info, null, out var layout), "vkCreatePipelineLayout(filter)");
        return layout;
    }

    private DescriptorPool CreateFilterDescriptorPool()
    {
        var size = new DescriptorPoolSize(DescriptorType.StorageImage, 2);
        var info = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = 1,
            PoolSizeCount = 1,
            PPoolSizes = &size,
        };
        VulkanDevice.Check(_vulkan.Api.CreateDescriptorPool(_vulkan.Device, in info, null, out var pool), "vkCreateDescriptorPool(filter)");
        return pool;
    }

    private void EnsureFilterImage(uint width, uint height)
    {
        if (_filterImage.Handle != 0 && _filterWidth == width && _filterHeight == height)
        {
            return;
        }

        DestroyFilterImage();
        var info = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            Extent = new Extent3D(width, height, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.StorageBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined,
        };
        VulkanDevice.Check(_vulkan.Api.CreateImage(_vulkan.Device, in info, null, out _filterImage), "vkCreateImage(filter)");
        _vulkan.Api.GetImageMemoryRequirements(_vulkan.Device, _filterImage, out var requirements);
        var allocation = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = requirements.Size,
            MemoryTypeIndex = _vulkan.FindMemoryType(requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
        };
        VulkanDevice.Check(_vulkan.Api.AllocateMemory(_vulkan.Device, in allocation, null, out _filterMemory), "vkAllocateMemory(filter)");
        VulkanDevice.Check(_vulkan.Api.BindImageMemory(_vulkan.Device, _filterImage, _filterMemory, 0), "vkBindImageMemory(filter)");

        var viewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _filterImage,
            ViewType = ImageViewType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
        };
        VulkanDevice.Check(_vulkan.Api.CreateImageView(_vulkan.Device, in viewInfo, null, out _filterView), "vkCreateImageView(filter)");

        // 只绘制上屏的底图，用于下屏半透明时做真正的 alpha 混合。
        VulkanDevice.Check(_vulkan.Api.CreateImage(_vulkan.Device, in info, null, out _underlayImage), "vkCreateImage(underlay)");
        _vulkan.Api.GetImageMemoryRequirements(_vulkan.Device, _underlayImage, out requirements);
        var underlayAllocation = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = requirements.Size,
            MemoryTypeIndex = _vulkan.FindMemoryType(requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
        };
        VulkanDevice.Check(_vulkan.Api.AllocateMemory(_vulkan.Device, in underlayAllocation, null, out _underlayMemory), "vkAllocateMemory(underlay)");
        VulkanDevice.Check(_vulkan.Api.BindImageMemory(_vulkan.Device, _underlayImage, _underlayMemory, 0), "vkBindImageMemory(underlay)");

        var underlayViewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _underlayImage,
            ViewType = ImageViewType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
        };
        VulkanDevice.Check(_vulkan.Api.CreateImageView(_vulkan.Device, in underlayViewInfo, null, out _underlayView), "vkCreateImageView(underlay)");

        var imageInfo0 = new DescriptorImageInfo { ImageView = _filterView, ImageLayout = ImageLayout.General };
        var write0 = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _filterDescriptorSet,
            DstBinding = 0,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageImage,
            PImageInfo = &imageInfo0,
        };
        _vulkan.Api.UpdateDescriptorSets(_vulkan.Device, 1, &write0, 0, null);
        var imageInfo1 = new DescriptorImageInfo { ImageView = _underlayView, ImageLayout = ImageLayout.General };
        var write1 = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _filterDescriptorSet,
            DstBinding = 1,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageImage,
            PImageInfo = &imageInfo1,
        };
        _vulkan.Api.UpdateDescriptorSets(_vulkan.Device, 1, &write1, 0, null);
        (_filterWidth, _filterHeight) = (width, height);
    }

    private void DestroyFilterImage()
    {
        if (_underlayView.Handle != 0) _vulkan.Api.DestroyImageView(_vulkan.Device, _underlayView, null);
        if (_underlayImage.Handle != 0) _vulkan.Api.DestroyImage(_vulkan.Device, _underlayImage, null);
        if (_underlayMemory.Handle != 0) _vulkan.Api.FreeMemory(_vulkan.Device, _underlayMemory, null);
        (_underlayView, _underlayImage, _underlayMemory) = (default, default, default);
        if (_filterView.Handle != 0) _vulkan.Api.DestroyImageView(_vulkan.Device, _filterView, null);
        if (_filterImage.Handle != 0) _vulkan.Api.DestroyImage(_vulkan.Device, _filterImage, null);
        if (_filterMemory.Handle != 0) _vulkan.Api.FreeMemory(_vulkan.Device, _filterMemory, null);
        (_filterView, _filterImage, _filterMemory) = (default, default, default);
        (_filterWidth, _filterHeight) = (0, 0);
    }

    // ---- 叠加视口布局过渡：仅在开启「叠加视口位置优化」时对位置/大小/不透明度做短时缓动 ----
    private OverlayLayout? _animRawTarget;
    private OverlayLayout? _animCur;
    private OverlayLayout? _animTarget;
    private OverlayLayout _animStart;
    private long _animStartTicks;
    private const double OverlayTransitionSeconds = 0.16;

    private static float LerpF(float a, float b, float t) => a + ((b - a) * t);

    private void SmoothOverlayLayout()
    {
        if (!_options.PipPreferOutside || _animRawTarget is not OverlayLayout target)
        {
            _animCur = null;
            _animTarget = null;
            return;
        }

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_animCur is null)
        {
            // 首次进入叠加布局：从当前位置/不透明度平滑过渡，不再把已显示的下屏闪回透明。
            _animCur = target with { TopX = 0f, TopY = 0f, TopWidth = 1f, TopHeight = 1f };
            _animTarget = null;
        }

        if (_animTarget is not OverlayLayout known || known != target)
        {
            _animStart = _animCur.Value;
            _animTarget = target;
            _animStartTicks = now;
        }

        double elapsed = (now - _animStartTicks) / (double)System.Diagnostics.Stopwatch.Frequency;
        float p = (float)Math.Clamp(elapsed / OverlayTransitionSeconds, 0.0, 1.0);
        float e = 1f - ((1f - p) * (1f - p));
        var s = _animStart;
        var cur = p >= 1f ? target : new OverlayLayout(
            LerpF(s.X, target.X, e), LerpF(s.Y, target.Y, e),
            LerpF(s.Width, target.Width, e), LerpF(s.Height, target.Height, e),
            LerpF(s.BottomOpacity, target.BottomOpacity, e), LerpF(s.TopOpacity, target.TopOpacity, e),
            LerpF(s.TopX, target.TopX, e), LerpF(s.TopY, target.TopY, e),
            LerpF(s.TopWidth, target.TopWidth, e), LerpF(s.TopHeight, target.TopHeight, e));
        _animCur = cur;
        _options = _options with { OverlayLayout = cur };
    }

    private void ApplyPostFilter(Image target)
    {
        bool overlayActive = _hasSubmittedFrame && (_options.OverlayLayout is not null
            || (_sizing == ScreenSizing.CornerOverlay && !(_options.InBattle && _options.BattleHudSplit)));
        Barrier(_filterImage, ImageLayout.TransferDstOptimal, ImageLayout.General, AccessFlags.TransferWriteBit, AccessFlags.ShaderWriteBit, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit);
        if (overlayActive)
        {
            Barrier(_underlayImage, ImageLayout.TransferDstOptimal, ImageLayout.General, AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit);
        }

        uint pixelScale = Math.Max(1, (uint)Math.Round((double)_filterWidth / Math.Max(1.0, 2.0 * Width)));
        float blackBgScale = Math.Clamp(
            (_options.PipBorderWidth - ViewOptions.MinPipBorderWidth)
            / (float)(ViewOptions.MaxPipBorderWidth - ViewOptions.MinPipBorderWidth),
            0f, 1f);
        var parameters = new FilterParameters
        {
            TopMode = FilterMode(_options.Filter),
            BottomMode = FilterMode(_options.BottomFilter),
            Width = _filterWidth,
            Height = _filterHeight,
            TopStrength = (uint)Math.Clamp(_options.FilterStrength, 0, 100),
            BottomStrength = (uint)Math.Clamp(_options.BottomFilterStrength, 0, 100),
            PixelScale = pixelScale,
            TopX0 = _topRectX0,
            TopY0 = _topRectY0,
            TopX1 = _topRectX1,
            TopY1 = _topRectY1,
            BottomX0 = _bottomRectX0,
            BottomY0 = _bottomRectY0,
            BottomX1 = _bottomRectX1,
            BottomY1 = _bottomRectY1,
            TopOpacity = Math.Clamp(_options.OverlayLayout?.TopOpacity ?? 1f, 0f, 1f),
            BottomOpacity = Math.Clamp(_options.OverlayLayout?.BottomOpacity ?? 1f, 0f, 1f),
            OverlayActive = overlayActive ? 1u : 0u,
            BlackBgScale = blackBgScale,
        };

        var descriptorSet = _filterDescriptorSet;
        _vulkan.Api.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Compute, _filterPipelineLayout, 0, 1, &descriptorSet, 0, null);
        _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Compute, _filterPipeline);
        _vulkan.Api.CmdPushConstants(_commandBuffer, _filterPipelineLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(FilterParameters), &parameters);
        _vulkan.Api.CmdDispatch(_commandBuffer, (_filterWidth + 7) / 8, (_filterHeight + 7) / 8, 1);

        // 滤镜处理完拷贝回交换链目标（1:1 DMA copy，不做二次缩放或无意义的 ClearTarget）。
        Barrier(_filterImage, ImageLayout.General, ImageLayout.TransferSrcOptimal, AccessFlags.ShaderWriteBit, AccessFlags.TransferReadBit, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit);
        Barrier(target, ImageLayout.Undefined, ImageLayout.TransferDstOptimal, 0, AccessFlags.TransferWriteBit, PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit);
        var copyRegion = new ImageCopy
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            SrcOffset = new Offset3D(0, 0, 0),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            DstOffset = new Offset3D(0, 0, 0),
            Extent = new Extent3D(_filterWidth, _filterHeight, 1),
        };
        _vulkan.Api.CmdCopyImage(_commandBuffer, _filterImage, ImageLayout.TransferSrcOptimal, target, ImageLayout.TransferDstOptimal, 1, &copyRegion);
    }

    private bool EnsureTransitionImage(uint width, uint height)
    {
        if (_transitionImage.Handle != 0 && _transitionWidth == width && _transitionHeight == height)
        {
            return false;
        }

        DestroyTransitionImage();
        var info = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            Extent = new Extent3D(width, height, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.StorageBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined,
        };
        VulkanDevice.Check(_vulkan.Api.CreateImage(_vulkan.Device, in info, null, out _transitionImage), "vkCreateImage(transition)");
        _vulkan.Api.GetImageMemoryRequirements(_vulkan.Device, _transitionImage, out var requirements);
        var allocation = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = requirements.Size,
            MemoryTypeIndex = _vulkan.FindMemoryType(requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
        };
        VulkanDevice.Check(_vulkan.Api.AllocateMemory(_vulkan.Device, in allocation, null, out _transitionMemory), "vkAllocateMemory(transition)");
        VulkanDevice.Check(_vulkan.Api.BindImageMemory(_vulkan.Device, _transitionImage, _transitionMemory, 0), "vkBindImageMemory(transition)");

        var viewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _transitionImage,
            ViewType = ImageViewType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
        };
        VulkanDevice.Check(_vulkan.Api.CreateImageView(_vulkan.Device, in viewInfo, null, out _transitionView), "vkCreateImageView(transition)");

        var fromInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            Extent = new Extent3D(width, height, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.StorageBit | ImageUsageFlags.TransferDstBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined,
        };
        VulkanDevice.Check(_vulkan.Api.CreateImage(_vulkan.Device, in fromInfo, null, out _transitionFromImage), "vkCreateImage(transitionFrom)");
        _vulkan.Api.GetImageMemoryRequirements(_vulkan.Device, _transitionFromImage, out var fromRequirements);
        var fromAllocation = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = fromRequirements.Size,
            MemoryTypeIndex = _vulkan.FindMemoryType(fromRequirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
        };
        VulkanDevice.Check(_vulkan.Api.AllocateMemory(_vulkan.Device, in fromAllocation, null, out _transitionFromMemory), "vkAllocateMemory(transitionFrom)");
        VulkanDevice.Check(_vulkan.Api.BindImageMemory(_vulkan.Device, _transitionFromImage, _transitionFromMemory, 0), "vkBindImageMemory(transitionFrom)");

        var fromViewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _transitionFromImage,
            ViewType = ImageViewType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
        };
        VulkanDevice.Check(_vulkan.Api.CreateImageView(_vulkan.Device, in fromViewInfo, null, out _transitionFromView), "vkCreateImageView(transitionFrom)");

        var writes = stackalloc WriteDescriptorSet[2];
        var imageInfo = new DescriptorImageInfo { ImageView = _transitionView, ImageLayout = ImageLayout.General };
        writes[0] = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _transitionDescriptorSet,
            DstBinding = 1,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageImage,
            PImageInfo = &imageInfo,
        };
        var fromImageInfo = new DescriptorImageInfo { ImageView = _transitionFromView, ImageLayout = ImageLayout.General };
        writes[1] = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _transitionDescriptorSet,
            DstBinding = 2,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageImage,
            PImageInfo = &fromImageInfo,
        };
        _vulkan.Api.UpdateDescriptorSets(_vulkan.Device, 2, writes, 0, null);
        (_transitionWidth, _transitionHeight) = (width, height);
        _transitionFromValid = false;
        _transitionTargetReady = false;
        return true;
    }

    private void DestroyTransitionImage()
    {
        if (_transitionFromView.Handle != 0) _vulkan.Api.DestroyImageView(_vulkan.Device, _transitionFromView, null);
        if (_transitionFromImage.Handle != 0) _vulkan.Api.DestroyImage(_vulkan.Device, _transitionFromImage, null);
        if (_transitionFromMemory.Handle != 0) _vulkan.Api.FreeMemory(_vulkan.Device, _transitionFromMemory, null);
        if (_transitionView.Handle != 0) _vulkan.Api.DestroyImageView(_vulkan.Device, _transitionView, null);
        if (_transitionImage.Handle != 0) _vulkan.Api.DestroyImage(_vulkan.Device, _transitionImage, null);
        if (_transitionMemory.Handle != 0) _vulkan.Api.FreeMemory(_vulkan.Device, _transitionMemory, null);
        (_transitionFromView, _transitionFromImage, _transitionFromMemory) = (default, default, default);
        (_transitionView, _transitionImage, _transitionMemory) = (default, default, default);
        (_transitionWidth, _transitionHeight) = (0, 0);
        _transitionFromValid = false;
        _transitionTargetReady = false;
    }

    private Image ApplyBattleTransition()
    {
        if (!_battleTransitionActive)
        {
            return _output;
        }

        int mode = _options.BattleTransitionMode;
        int strength = Math.Clamp(_options.BattleTransitionStrength, 0, 100);
        float progress = _battleTransitionProgress;
        if (mode < 1 || mode > 9 || strength <= 0 || _outputWidth == 0 || _outputHeight == 0)
        {
            return _output;
        }

        bool created = EnsureTransitionImage(_outputWidth, _outputHeight);
        if (created)
        {
            _transitionCapturePending = true;
        }
        if (_transitionCapturePending)
        {
            CaptureTransitionSnapshot(created);
            _transitionCapturePending = false;
            _transitionFromValid = true;
        }
        if (!_transitionFromValid)
        {
            return _output;
        }

        uint topHeight = BattleTransitionTopHeight();
        if (topHeight == 0)
        {
            return _output;
        }

        var parameters = new BattleTransitionParameters
        {
            Mode = (uint)mode,
            Width = _outputWidth,
            Height = _outputHeight,
            TopHeight = topHeight,
            Progress = progress,
            Amount = strength / 100f,
            Aspect = (float)_outputWidth / topHeight,
        };

        Barrier(_output, ImageLayout.TransferSrcOptimal, ImageLayout.General,
            AccessFlags.TransferReadBit, AccessFlags.ShaderReadBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit);
        Barrier(_transitionImage, _transitionTargetReady ? ImageLayout.TransferSrcOptimal : ImageLayout.Undefined, ImageLayout.General,
            _transitionTargetReady ? AccessFlags.TransferReadBit : (AccessFlags)0, AccessFlags.ShaderWriteBit,
            _transitionTargetReady ? PipelineStageFlags.TransferBit : PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.ComputeShaderBit);

        var descriptorSet = _transitionDescriptorSet;
        _vulkan.Api.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Compute, _transitionPipelineLayout, 0, 1, &descriptorSet, 0, null);
        _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Compute, _transitionPipeline);
        _vulkan.Api.CmdPushConstants(_commandBuffer, _transitionPipelineLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(BattleTransitionParameters), &parameters);
        _vulkan.Api.CmdDispatch(_commandBuffer, (_transitionWidth + 7) / 8, (_transitionHeight + 7) / 8, 1);

        Barrier(_output, ImageLayout.General, ImageLayout.TransferSrcOptimal,
            AccessFlags.ShaderReadBit, AccessFlags.TransferReadBit,
            PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit);
        Barrier(_transitionImage, ImageLayout.General, ImageLayout.TransferSrcOptimal,
            AccessFlags.ShaderWriteBit, AccessFlags.TransferReadBit,
            PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit);
        _transitionTargetReady = true;
        return _transitionImage;
    }

    /// <summary>把当前原始画面（尚未叠加任何转场）冻结为转场起点的大世界快照。</summary>
    private void CaptureTransitionSnapshot(bool imageCreated)
    {
        Barrier(_output, ImageLayout.TransferSrcOptimal, ImageLayout.TransferSrcOptimal,
            AccessFlags.TransferReadBit, AccessFlags.TransferReadBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit);
        Barrier(_transitionFromImage, imageCreated ? ImageLayout.Undefined : ImageLayout.General, ImageLayout.TransferDstOptimal,
            imageCreated ? (AccessFlags)0 : AccessFlags.ShaderReadBit, AccessFlags.TransferWriteBit,
            imageCreated ? PipelineStageFlags.TopOfPipeBit : PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit);

        var region = new ImageCopy
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            Extent = new Extent3D(_transitionWidth, _transitionHeight, 1),
        };
        _vulkan.Api.CmdCopyImage(_commandBuffer, _output, ImageLayout.TransferSrcOptimal,
            _transitionFromImage, ImageLayout.TransferDstOptimal, 1, &region);

        Barrier(_transitionFromImage, ImageLayout.TransferDstOptimal, ImageLayout.General,
            AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit);
    }

    /// <summary>转场着色器实际拿到的画面里，上屏所在的像素范围 [0, TopHeight)。其余部分原样复制。</summary>
    private uint BattleTransitionTopHeight()
    {
        var sizing = (IsHorizontal(_sizing) || IsCornerOverlay(_sizing) || IsCustom(_sizing)) ? ScreenSizing.Even : _sizing;
        if (sizing == ScreenSizing.BottomOnly) return 0;
        if (sizing == ScreenSizing.TopOnly) return _outputHeight;
        if (sizing is ScreenSizing.Scrolled or ScreenSizing.Cropped)
        {
            uint scale = Math.Max(1u, _outputHeight / ViewSize(sizing, _margins).Height);
            int top = ((int)Video.VisibleLines * (int)scale) - (int)MathF.Round(_scroll * scale);
            return (uint)Math.Clamp(top, 0, (int)_outputHeight);
        }
        return _outputHeight / 2;
    }

    private DescriptorSetLayout CreateTransitionDescriptorSetLayout()
    {
        var bindings = stackalloc DescriptorSetLayoutBinding[]
        {
            new() { Binding = 0, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 1, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 2, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
        };
        var info = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 3,
            PBindings = bindings,
        };
        VulkanDevice.Check(_vulkan.Api.CreateDescriptorSetLayout(_vulkan.Device, in info, null, out var layout), "vkCreateDescriptorSetLayout(transition)");
        return layout;
    }

    private PipelineLayout CreateTransitionPipelineLayout()
    {
        var descriptorSetLayout = _transitionDescriptorSetLayout;
        var pushConstants = new PushConstantRange(ShaderStageFlags.ComputeBit, 0, (uint)sizeof(BattleTransitionParameters));
        var info = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &descriptorSetLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &pushConstants,
        };
        VulkanDevice.Check(_vulkan.Api.CreatePipelineLayout(_vulkan.Device, in info, null, out var layout), "vkCreatePipelineLayout(transition)");
        return layout;
    }

    private DescriptorPool CreateTransitionDescriptorPool()
    {
        var size = new DescriptorPoolSize(DescriptorType.StorageImage, 3);
        var info = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = 1,
            PoolSizeCount = 1,
            PPoolSizes = &size,
        };
        VulkanDevice.Check(_vulkan.Api.CreateDescriptorPool(_vulkan.Device, in info, null, out var pool), "vkCreateDescriptorPool(transition)");
        return pool;
    }

    private DescriptorSetLayout CreateMarginDescriptorSetLayout()
    {
        var bindings = stackalloc DescriptorSetLayoutBinding[]
        {
            new() { Binding = 0, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 1, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
        };
        var info = new DescriptorSetLayoutCreateInfo { SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = 2, PBindings = bindings };
        VulkanDevice.Check(_vulkan.Api.CreateDescriptorSetLayout(_vulkan.Device, in info, null, out var layout), "vkCreateDescriptorSetLayout(margin)");
        return layout;
    }

    private PipelineLayout CreateMarginPipelineLayout()
    {
        var descriptorSetLayout = _marginDescriptorSetLayout;
        var pushConstants = new PushConstantRange(ShaderStageFlags.ComputeBit, 0, 16);
        var info = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &descriptorSetLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &pushConstants,
        };
        VulkanDevice.Check(_vulkan.Api.CreatePipelineLayout(_vulkan.Device, in info, null, out var layout), "vkCreatePipelineLayout(margin)");
        return layout;
    }

    private DescriptorPool CreateMarginDescriptorPool()
    {
        var size = new DescriptorPoolSize(DescriptorType.StorageImage, 2);
        var info = new DescriptorPoolCreateInfo { SType = StructureType.DescriptorPoolCreateInfo, MaxSets = 1, PoolSizeCount = 1, PPoolSizes = &size };
        VulkanDevice.Check(_vulkan.Api.CreateDescriptorPool(_vulkan.Device, in info, null, out var pool), "vkCreateDescriptorPool(margin)");
        return pool;
    }

    private DescriptorSet AllocateDescriptorSet() => AllocateDescriptorSet(_descriptorPool, _descriptorSetLayout);

    private DescriptorSet AllocateDescriptorSet(DescriptorPool pool, DescriptorSetLayout layout)
    {
        var set = TryAllocateDescriptorSet(pool, layout, out var result);
        VulkanDevice.Check(result, "vkAllocateDescriptorSets");
        return set;
    }

    private DescriptorSet TryAllocateDescriptorSet(DescriptorPool pool, DescriptorSetLayout layout, out Result result)
    {
        var l = layout;
        var info = new DescriptorSetAllocateInfo { SType = StructureType.DescriptorSetAllocateInfo, DescriptorPool = pool, DescriptorSetCount = 1, PSetLayouts = &l };
        result = _vulkan.Api.AllocateDescriptorSets(_vulkan.Device, in info, out var set);
        return set;
    }

    /// <summary>
    /// 分配主描述符集。正常情况下一次成功;万一驱动仍认为池容量不够
    /// (例如把布局里未使用的 binding 也算进池预算),就按每种描述符再加一档余量重建池重试一次,
    /// 而不是让玩家在启动阶段直接收到 vkAllocateDescriptorSets 闪退。
    /// </summary>
    private DescriptorSet AllocateMainDescriptorSet()
    {
        var set = TryAllocateDescriptorSet(_descriptorPool, _descriptorSetLayout, out var result);
        if (result == Result.Success)
        {
            return set;
        }

        if (result != Result.ErrorOutOfPoolMemory)
        {
            VulkanDevice.Check(result, "vkAllocateDescriptorSets");
        }

        _vulkan.Api.DestroyDescriptorPool(_vulkan.Device, _descriptorPool, null);
        _descriptorPool = CreateDescriptorPool(extraPerType: 4);
        Console.Error.WriteLine("[VULKAN] 描述符池容量不足(vkAllocateDescriptorSets: ErrorOutOfPoolMemory),已扩容重建后重试。");
        return AllocateDescriptorSet(_descriptorPool, _descriptorSetLayout);
    }

    private CommandPool CreateCommandPool()
    {
        var info = new CommandPoolCreateInfo
        {
            SType = StructureType.CommandPoolCreateInfo,
            Flags = CommandPoolCreateFlags.ResetCommandBufferBit,
            QueueFamilyIndex = _vulkan.QueueFamily,
        };
        VulkanDevice.Check(_vulkan.Api.CreateCommandPool(_vulkan.Device, in info, null, out var pool), "vkCreateCommandPool");
        return pool;
    }

    private CommandBuffer AllocateCommandBuffer()
    {
        var info = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = _commandPool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1,
        };
        VulkanDevice.Check(_vulkan.Api.AllocateCommandBuffers(_vulkan.Device, in info, out var commandBuffer), "vkAllocateCommandBuffers");
        return commandBuffer;
    }

    private Fence CreateFence()
    {
        var info = new FenceCreateInfo { SType = StructureType.FenceCreateInfo, Flags = FenceCreateFlags.SignaledBit };
        VulkanDevice.Check(_vulkan.Api.CreateFence(_vulkan.Device, in info, null, out var fence), "vkCreateFence");
        return fence;
    }

    internal readonly record struct ViewMargins(uint Width, uint Cropped);

    [StructLayout(LayoutKind.Sequential)]
    private struct DrawParameters
    {
        public uint Scale;
        public uint Margin;
        public uint Sizing;
        public uint Window;
        public uint Scroll;
        /// <summary>3D 内部渲染倍率,必须与 Common.slang 的 DrawParameters 布局一致。</summary>
        public uint Scale3D;
        public uint DebugFlags;
        /// <summary>DISPCAPCNT GPU 捕获槽位掩码,bit (bank * 4 + (offset >> 15)) 为 1 时从 vramCapture 读取。</summary>
        public uint CaptureMask;
        /// <summary>当前帧触发的 DISPCAPCNT 寄存器值(仅 CaptureDisplay pass 使用)。</summary>
        public uint CaptureCnt;
        public uint NameTint;
    }
}
