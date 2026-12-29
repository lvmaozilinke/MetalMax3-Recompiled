using System.Diagnostics;
using System.Runtime.InteropServices;
using NTRModern;
using Silk.NET.Vulkan;

namespace NDSRenderer;

/// <summary>
/// 方案 A:GX 命令流矩阵插值(参考 FFCCEOT-Recomp 的 <c>runtime/src/gx_stream.cpp</c> / <c>gl_between.cpp</c>)。
/// <para>
/// 与旧的顶点配对插值不同,这里不碰顶点数据:每帧录制送进几何引擎的
/// GX 命令流(<see cref="GxSceneSnapshot"/>),渲染线程按 <see cref="GxInterpolator"/> 给出的混合系数
/// 只混合<em>矩阵命令参数</em>,再把混合后的命令流交给 <see cref="GxReplayer"/> 独立重放,得到该时刻
/// 应显示的多边形列表。因为顶点/纹理坐标/多边形拓扑始终来自同一帧命令流,不会出现“残影/闪烁”。
/// </para>
/// <para>
/// 线程模型:<see cref="OnGxSubmit"/> 在模拟线程(<c>Video.FrameFinished</c>,与 <see cref="Submit"/> 同一线程)
/// 调用;混合与重放在渲染线程(Present/Render)调用,由 <see cref="_submittedLock"/> 与
/// <see cref="GxInterpolator.SyncRoot"/> 双重保护。
/// </para>
/// </summary>
public sealed unsafe partial class FrameRenderer
{
    /// <summary>
    /// 方案 A:回放校验开关(<c>MM3_GX_VERIFY=1</c>)。开启后在每帧 <see cref="Submit"/> 时把当前帧的
    /// GX 命令流原样重放一遍,与真实几何引擎产物逐字段比对并统计。用于验证 <see cref="GxReplayer"/>
    /// 与 <c>GeometryEngine</c> 逐位一致,不影响正常游玩路径(默认关闭)。
    /// </summary>
    public static bool GxReplayVerifyEnabled { get; set; }

    /// <summary>
    /// 调试专用:强制指定混合系数(NaN = 关闭,按真实时钟计算)。
    /// 仅供无人守探针(<c>MM3_GX_PROBE</c>)使用,用于在同一时刻采集 α=0/0.25/0.5/0.75/1 的画面。
    /// </summary>
    public static float GxDebugForcedAlpha { get; set; } = float.NaN;

    /// <summary>调试:最近一次 <see cref="PrepareInterpolatedFrame"/> 是否真的产生了混合帧。</summary>
    public static bool GxDebugLastBlended { get; private set; }

    /// <summary>调试:最近一次混合使用的 α。</summary>
    public static float GxDebugLastAlpha { get; private set; } = float.NaN;

    /// <summary>调试:最近一次重放出的主多边形数。</summary>
    public static int GxDebugLastPolygonCount { get; private set; }

    /// <summary>调试:最近一次重放的命令流条目数。</summary>
    public static int GxDebugLastEntryCount { get; private set; }

    public static float GxDebugLastBuildMs { get; private set; }
    public static float GxDebugLastReplayMs { get; private set; }
    public static float GxDebugLastWriteMs { get; private set; }

    /// <summary>调试:最近一次重放结果的顶点指纹(用于判断不同 α 是否真的产生了不同几何)。</summary>
    public static ulong GxDebugLastVertexHash { get; private set; }

    /// <summary>调试:最近一次提交帧的 <c>DISP3DCNT</c>。</summary>
    public static ushort GxDebugLastDisp3dCnt { get; private set; }

    // ---- 回放校验统计(模拟线程写,调试面板 / 日志读) ----
    internal static long GxVerifyScenes;
    internal static long GxVerifyPassed;
    internal static long GxVerifyFailed;
    internal static long GxVerifyEntries;
    internal static long GxVerifyPolygons;
    internal static long GxVerifyVertices;
    internal static double GxVerifyReplayMs;
    internal static double GxVerifyTotalMs;
    internal static long GxVerifyLastEntries;
    internal static long GxVerifyLastPolygons;
    internal static long GxVerifyMaxEntries;
    internal static long GxVerifyMaxPolygons;
    private static string? s_gxVerifyFirstFailure;
    private static bool s_gxConfigInitialized;

    // ---- 插值路径性能计数(渲染线程写,宿主日志读;仅时间戳差值,开销可忽略) ----
    internal static long GxInterpPresents;
    internal static long GxInterpBlendedPresents;
    internal static double GxInterpReplayMsTotal;
    internal static double GxInterpWriteMsTotal;

    private readonly GxInterpolator _gxInterpolator = new();
    private readonly GxReplayer _gxReplayer = new();
    private GxReplayer? _gxVerifyReplayer;

    /// <summary>是否已收到可插值的 GX 场景(有 prev/curr 且不是切镜)。</summary>
    private bool _gxActive;

    /// <summary><see cref="_frame"/> 的多边形区当前是否为“混合结果”(而不是 <see cref="Submit"/> 写入的实帧)。</summary>
    private bool _gxDirty;

    /// <summary>上一次写进 <see cref="_frame"/> 的 alpha;用于跳过重复呈现。</summary>
    private float _gxLastWrittenAlpha = -1f;

    /// <summary>实帧的渲染头(5 个 32 位字),混合帧回退时原样恢复。</summary>
    private readonly uint[] _gxRealHeader = new uint[RenderingHeaderWords];

    /// <summary>实帧多边形区(主 + 边距,连续)的字节快照,混合帧回退时原样恢复。</summary>
    private byte[] _gxRealPolygonBytes = [];

    /// <summary>实帧多边形区的有效字节数。</summary>
    private int _gxRealPolygonLength;

    /// <summary>实帧主多边形数(混合帧合理性检查用)。</summary>
    private int _gxRealMainPolygonCount;

    /// <summary>实帧边距多边形数(混合帧合理性检查用)。</summary>
    private int _gxRealMarginPolygonCount;

    /// <summary>本次 <see cref="PrepareInterpolatedFrame"/> 待补传的“渲染头 + 多边形区”字节数（与 GPU 重叠时延后到 <c>BeginRecording</c> 后上传）。</summary>
    private int _gxPendingUploadLength;

    /// <summary>是否在 WaitForGPU() 之前并行执行 CPU 侧 GX 插值重放。MM3_OVERLAP_GX=0 可回退串行路径。</summary>
    private static readonly bool OverlapGxWithGpu = Environment.GetEnvironmentVariable("MM3_OVERLAP_GX") != "0";

    /// <summary>插值路径性能计数的同步根(调试与性能面板)。</summary>
    private static readonly object _gxInterpPerfLock = new();

    /// <summary>读取一次环境变量里的调试开关(构造函数里调用)。</summary>
    private static void EnsureGxConfiguration()
    {
        if (s_gxConfigInitialized)
        {
            return;
        }

        s_gxConfigInitialized = true;
        if (ReadGxEnvFlag("MM3_GX_VERIFY"))
        {
            GxReplayVerifyEnabled = true;
        }

        s_gxRecordOnly = ReadGxEnvFlag("MM3_GX_RECORD");
    }

    /// <summary>仅录制(不插值、不校验)的调试开关 <c>MM3_GX_RECORD=1</c>,用于单独测量录制开销。</summary>
    private static bool s_gxRecordOnly;

    private static bool ReadGxEnvFlag(string name) => Environment.GetEnvironmentVariable(name) switch
    {
        "1" or "true" or "TRUE" or "on" or "ON" => true,
        _ => false,
    };

    /// <summary>
    /// 把「是否需要录制 GX 命令流」同步到 <see cref="GeometryEngine.GxRecordingEnabled"/>:
    /// 插值模式与校验模式都需要录制,其余情况关闭(关闭时几何引擎热路径只有一次静态 bool 判断)。
    /// </summary>
    public static void ApplyGxRecordingSetting() => GeometryEngine.GxRecordingEnabled = InterpolationEnabled || GxReplayVerifyEnabled || s_gxRecordOnly;

    /// <summary>
    /// <see cref="Submit"/> 中的方案 A 钩子:在 <c>_submittedLock</c> 内调用。
    /// <list type="bullet">
    /// <item><description>保存实帧多边形区快照,供混合帧回退时精确还原;</description></item>
    /// <item><description>把本帧的 GX 场景提交给 <see cref="GxInterpolator"/>;</description></item>
    /// <item><description>校验模式下重放本帧命令流并与真实产物比对。</description></item>
    /// </list>
    /// </summary>
    private void OnGxSubmit(in VideoFrame.RenderingInput rendering)
    {
        bool verifying = GxReplayVerifyEnabled;
        GxDebugLastDisp3dCnt = rendering.DISP3DCNT;
        if (InterpolationEnabled || verifying)
        {
            SnapshotRealGxPolygons();
        }

        if (InterpolationEnabled)
        {
            if (rendering.GxScene is { } scene)
            {
                if (!_gxActive)
                {
                    _gxActive = true;
                    _gxInterpolator.Reset();
                    _gxLastWrittenAlpha = -1f;
                    _gxDirty = false;
                }

                _gxInterpolator.OnSubmit(scene, Stopwatch.GetTimestamp());
            }
            else
            {
                // 本帧没有录到 GX 命令流(录制刚开启 / 3D 关闭 / 命令流为空):本帧不插值。
                // 绝不回退到顶点配对插值,否则会把“残影”重新带回来。
                _gxActive = false;
                _gxDirty = false;
                _gxLastWrittenAlpha = -1f;
            }
        }
        else
        {
            _gxActive = false;
            _gxDirty = false;
            _gxLastWrittenAlpha = -1f;
        }

        if (verifying && rendering.GxScene is { } verifyScene)
        {
            VerifyGxReplay(verifyScene, rendering);
        }
    }

    /// <summary>
    /// 把 <see cref="_frame"/> 当前的实帧多边形区(主列表 + 边距列表)与渲染头存进快照。
    /// 只有插值/校验模式才会调用,基线路径零开销。
    /// </summary>
    private void SnapshotRealGxPolygons()
    {
        int length = _polygonBytes + sizeof(uint); // 保留紧跟多边形的正文标记
        if (length <= 0 || _polygonsOffset + length > _frame.Length)
        {
            _gxRealPolygonLength = 0;
            return;
        }

        if (_gxRealPolygonBytes.Length < length)
        {
            _gxRealPolygonBytes = new byte[length];
        }

        _frame.AsSpan(_polygonsOffset, length).CopyTo(_gxRealPolygonBytes);
        _gxRealPolygonLength = length;
        _gxRealMainPolygonCount = _mainPolygonCount;
        _gxRealMarginPolygonCount = _marginPolygonCount;
        var header = MemoryMarshal.Cast<byte, uint>(_frame.AsSpan(RenderingOffset, RenderingHeaderWords * sizeof(uint)));
        for (int i = 0; i < RenderingHeaderWords; i++)
        {
            _gxRealHeader[i] = header[i];
        }
    }

    /// <summary>
    /// 方案 A:按当前时刻的混合系数重放一条混合后的 GX 命令流,并把结果写进 <see cref="_frame"/> 的
    /// 多边形区(主 + 边距动态排布),再上传“渲染头 + 多边形区”。返回 <c>true</c> 表示帧内容确有更新。
    /// <para>调用方必须持有 <see cref="_submittedLock"/>。</para>
    /// </summary>
    private bool PrepareGxInterpolatedFrame(float alpha)
    {
        DbgWriteOk = false;
        DbgWriteEnd = -1;
        DbgWriteCap = -1;
        _gxPendingUploadLength = 0;
        lock (_gxInterpolator.SyncRoot)
        {
            long buildStart = Stopwatch.GetTimestamp();
            bool blended = _gxInterpolator.TryBuildBlended(
                alpha,
                out GxStartState? startState,
                out ReadOnlySpan<GxEntry> entries,
                out uint? swapParameters,
                out bool hideFarBackground);
            GxDebugLastBuildMs = (float)((Stopwatch.GetTimestamp() - buildStart) * 1000.0 / Stopwatch.Frequency);
            if (!blended || startState is null || entries.IsEmpty)
            {
                // 没有可混合的命令流(切镜 / 首帧 / 矩阵完全没变):若缓冲区仍是混合结果就恢复实帧。
                GxDebugLastBlended = false;
                GxDebugLastAlpha = alpha;
                GxDebugLastPolygonCount = 0;
                GxDebugLastEntryCount = entries.Length;
                GxDebugLastReplayMs = 0f;
                GxDebugLastWriteMs = 0f;
                if (!_gxDirty)
                {
                    _gxLastWrittenAlpha = -1f;
                    return false;
                }

                bool restored = RestoreRealGxPolygons();
                _gxDirty = false;
                _gxLastWrittenAlpha = -1f;
                return restored;
            }

            bool marginOnly = _submittedMargins.Width > 0 && !_hasDialogPlane && float.IsNaN(GxDebugForcedAlpha);
            long interpStart = Stopwatch.GetTimestamp();
            _gxReplayer.Replay(
                startState,
                entries,
                swapParameters,
                hideFarBackground,
                out IReadOnlyList<GeometryEngine.Vertex> vertices,
                out IReadOnlyList<GeometryEngine.Polygon> polygons,
                out IReadOnlyList<GeometryEngine.Vertex> marginVertices,
                out IReadOnlyList<GeometryEngine.Polygon> marginPolygons,
                marginOnly: marginOnly,
                skipMargin: _gxRealMarginPolygonCount <= 8);
            if (_gxRealMarginPolygonCount <= 8 && marginPolygons.Count > 8)
            {
                // This area's real frames have no margin polygons (rmg=0), but the replayer still
                // synthesises a large margin set (mgb~700) which the plausibility guard rejects,
                // discarding every blend. Mirror the real frame and blend the main list only.
                marginPolygons = Array.Empty<GeometryEngine.Polygon>();
                marginVertices = Array.Empty<GeometryEngine.Vertex>();
            }
            double replayMs = (Stopwatch.GetTimestamp() - interpStart) * 1000.0 / Stopwatch.Frequency;
            GxDebugLastReplayMs = (float)replayMs;
            Interlocked.Increment(ref GxInterpPresents);
            Interlocked.Increment(ref GxInterpBlendedPresents);
            lock (_gxInterpPerfLock)
            {
                GxInterpReplayMsTotal += replayMs;
            }

            GxDebugLastBlended = true;
            GxDebugLastAlpha = alpha;
            GxDebugLastPolygonCount = marginOnly ? marginPolygons.Count : polygons.Count;
            GxDebugLastEntryCount = entries.Length;
            GxDebugLastVertexHash = float.IsNaN(GxDebugForcedAlpha) ? 0ul : HashVertices(vertices);
            long writeStart = Stopwatch.GetTimestamp();
            bool writeOk = WriteGxPolygons(polygons, vertices, marginPolygons, marginVertices, swapParameters, marginOnly);
            DbgWriteOk = writeOk;
            GxDebugLastWriteMs = (float)((Stopwatch.GetTimestamp() - writeStart) * 1000.0 / Stopwatch.Frequency);
            if (!writeOk)
            {
                // 混合结果放不下(极端场景):恢复实帧,保持画面正确。
                if (_gxDirty && RestoreRealGxPolygons())
                {
                    _gxDirty = false;
                    _gxLastWrittenAlpha = -1f;
                    return true;
                }

                return false;
            }
        }

        _gxDirty = true;
        _gxLastWrittenAlpha = alpha;
        return true;
    }

    /// <summary>
    /// 把重放出的多边形列表排序后写进 <see cref="_frame"/>:主列表固定在 <see cref="_polygonsOffset"/>,
    /// 边距列表紧随其后,并同步改写渲染头里的数量与偏移(着色器从渲染头读取布局)。
    /// </summary>
    private bool WriteGxPolygons(
        IReadOnlyList<GeometryEngine.Polygon> polygons,
        IReadOnlyList<GeometryEngine.Vertex> vertices,
        IReadOnlyList<GeometryEngine.Polygon> marginPolygons,
        IReadOnlyList<GeometryEngine.Vertex> marginVertices,
        uint? swapParameters,
        bool marginOnly = false)
    {
        List<SortedPolygon> sortedMain;
        if (marginOnly)
        {
            _sortMainResult.Clear();
            sortedMain = _sortMainResult;
        }
        else
        {
            sortedMain = SortPolygons(polygons, vertices, swapParameters, _sortMainResult);
        }

        List<SortedPolygon> sortedMargin;
        if (marginPolygons.Count == 0)
        {
            _sortMarginResult.Clear();
            sortedMargin = _sortMarginResult;
        }
        else
        {
            sortedMargin = SortPolygons(marginPolygons, marginVertices, swapParameters, _sortMarginResult);
        }

        return WriteSortedGxPolygons(sortedMain, vertices, sortedMargin, marginVertices, marginOnly);
    }

    private bool WriteSortedGxPolygons(
        List<SortedPolygon> sortedMain,
        IReadOnlyList<GeometryEngine.Vertex> vertices,
        List<SortedPolygon> sortedMargin,
        IReadOnlyList<GeometryEngine.Vertex> marginVertices,
        bool marginOnly = false)
    {
        DbgWriteEnd = -1;
        DbgWriteCap = -1;

        // 合理性保护:混合重放出的多边形数应与实帧残留数相当(裁剪/背面剔除会有少量差异)。
        // 若数量相差过大(例如场景切换时错误对齐导致 3D 层整形消失),直接放弃本帧混合,回退到真帧,
        // 宁可少一帧插值也不能闪烁。
        DbgMainBlend = sortedMain.Count;
        DbgMarginBlend = sortedMargin.Count;
        DbgRealMain = _gxRealMainPolygonCount;
        DbgRealMargin = _gxRealMarginPolygonCount;
        if ((!marginOnly && !GxPolygonCountPlausible(sortedMain.Count, _gxRealMainPolygonCount))
            || !GxPolygonCountPlausible(sortedMargin.Count, _gxRealMarginPolygonCount))
        {
            return false;
        }

        int mainWords = sortedMain.Count * PolygonWords;
        int marginWords = sortedMargin.Count * PolygonWords;
        long mainBytes = (long)mainWords * sizeof(uint);
        long marginBytes = (long)marginWords * sizeof(uint);
        long end = _polygonsOffset + mainBytes + marginBytes;
        // 插帧不能把正文平面的头部移入多边形数据，或把多边形误读成皮肤参数。
        if (_hasDialogPlane && end != _polygonsOffset + _polygonBytes) return false;
        int capacity = Math.Min(_frame.Length, _frameCapacity);
        DbgWriteEnd = (int)Math.Min(end, int.MaxValue);
        DbgWriteCap = capacity;
        if (end + sizeof(uint) > capacity)
        {
            return false;
        }

        var span = _frame.AsSpan();
        if (mainWords > 0)
        {
            WritePolygons(sortedMain, vertices, MemoryMarshal.Cast<byte, uint>(span.Slice(_polygonsOffset, (int)mainBytes)));
        }
        int marginOffset = _polygonsOffset + (int)mainBytes;
        if (marginWords > 0 && marginVertices.Count > 0)
        {
            WritePolygons(sortedMargin, marginVertices, MemoryMarshal.Cast<byte, uint>(span.Slice(marginOffset, (int)marginBytes)));
        }

        var header = MemoryMarshal.Cast<byte, uint>(span.Slice(RenderingOffset, RenderingHeaderWords * sizeof(uint)));
        header[1] = (uint)sortedMain.Count;
        header[2] = (uint)(_polygonsOffset / sizeof(uint));
        header[3] = (uint)sortedMargin.Count;
        header[4] = (uint)(marginOffset / sizeof(uint));

        if (!_hasDialogPlane) span.Slice((int)end,sizeof(uint)).Clear();
        _gxPendingUploadLength = (int)(mainBytes + marginBytes) + sizeof(uint);
        return true;
    }

    /// <summary>
    /// 混合重放的多边形数是否与实帧相当:允许 <c>max(8, 20%)</c> 的差异
    /// (裁剪、背面剔除、一两个物体进出画面)。超出则判定为对齐异常。
    /// </summary>
    private static bool GxPolygonCountPlausible(int blended, int real)
    {
        if (real <= 0)
        {
            return blended <= 8;
        }

        int tolerance = Math.Max(8, real / 5);
        return Math.Abs(blended - real) <= tolerance;
    }

    /// <summary>用 <see cref="_gxRealPolygonBytes"/> / <see cref="_gxRealHeader"/> 精确恢复 <see cref="Submit"/> 写入的实帧。</summary>
    private bool RestoreRealGxPolygons()
    {
        int length = _gxRealPolygonLength;
        if (length <= 0 || _gxRealPolygonBytes.Length < length)
        {
            return false;
        }

        if (_polygonsOffset + length > Math.Min(_frame.Length, _frameCapacity))
        {
            return false;
        }

        _gxRealPolygonBytes.AsSpan(0, length).CopyTo(_frame.AsSpan(_polygonsOffset, length));
        var header = MemoryMarshal.Cast<byte, uint>(_frame.AsSpan(RenderingOffset, RenderingHeaderWords * sizeof(uint)));
        for (int i = 0; i < RenderingHeaderWords; i++)
        {
            header[i] = _gxRealHeader[i];
        }

        _gxPendingUploadLength = length;
        return true;
    }

    /// <summary>
    /// 把 <see cref="_frame"/> 里的「渲染头 + 多边形区」补传到帧缓冲(没有整帧上传时使用)。
    /// 混合帧的边距列表偏移会随主列表长度变化,所以渲染头必须一起上传。
    /// </summary>
    private void UploadGxRegions(int polygonLength)
    {
        int headerLength = RenderingHeaderWords * sizeof(uint);
        if (polygonLength <= 0 || _polygonsOffset + polygonLength > _frameCapacity)
        {
            return;
        }

        _frame.AsSpan(RenderingOffset, headerLength).CopyTo(new Span<byte>(_staging + RenderingOffset, headerLength));
        _frame.AsSpan(_polygonsOffset, polygonLength).CopyTo(new Span<byte>(_staging + _polygonsOffset, polygonLength));

        var headerCopy = new BufferCopy((ulong)RenderingOffset, (ulong)RenderingOffset, (ulong)headerLength);
        _vulkan.Api.CmdCopyBuffer(_commandBuffer, _stagingBuffer, _frameBuffer, 1, &headerCopy);
        var polygonCopy = new BufferCopy((ulong)_polygonsOffset, (ulong)_polygonsOffset, (ulong)polygonLength);
        _vulkan.Api.CmdCopyBuffer(_commandBuffer, _stagingBuffer, _frameBuffer, 1, &polygonCopy);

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

    /// <summary>调试:当前 prev/curr 对在对齐区间内真实变化的矩阵参数条目数(&gt;0 = 3D 场景在动)。</summary>
    public int GxDebugChangedMatrixParams => _gxInterpolator.LastChangedMatrixParams;

    /// <summary>
    /// Cheap prediction used by the Android present loop: would a present right now run an
    /// interpolated (blended) frame if InterpolationEnabled is on? Used to avoid presenting stale
    /// frames (clear+blit+present) when the GX scene has no changed matrix params to blend.
    /// </summary>
    public bool WouldInterpolateNow()
    {
        if (!InterpolationEnabled || !_gxActive || !_hasSubmittedFrame)
        {
            return false;
        }

        if (!_gxInterpolator.CanInterpolate || _gxInterpolator.LastChangedMatrixParams <= 0)
        {
            return false;
        }

        double duration = _gxInterpolator.SceneDurationTicks;
        if (duration < 1.0)
        {
            return false;
        }

        float alpha = float.IsNaN(GxDebugForcedAlpha)
            ? (float)Math.Clamp((Stopwatch.GetTimestamp() - _gxInterpolator.CurrTimestamp) / duration, 0.0, 1.0)
            : Math.Clamp(GxDebugForcedAlpha, 0.0f, 1.0f);
        if (alpha >= 1.0f)
        {
            return false;
        }

        if (!_hasNewFrame && _gxDirty && Math.Abs(alpha - _gxLastWrittenAlpha) < AlphaStep)
        {
            return false;
        }

        return true;
    }

    /// <summary>调试:一行描述当前 GX 插值会话状态(探针 / 日志用)。</summary>
    public string DescribeGxState()
    {
        double durationMs = _gxInterpolator.SceneDurationTicks * 1000.0 / Stopwatch.Frequency;
        return $"interp={InterpolationEnabled} verify={GxReplayVerifyEnabled} active={_gxActive} " +
               $"submitted={_hasSubmittedFrame} dirty={_gxDirty} can={_gxInterpolator.CanInterpolate} " +
               $"cut={_gxInterpolator.LastPlanCameraCut} ranges={_gxInterpolator.LastMatchedRangeCount} " +
               $"entries={_gxInterpolator.LastPrevEntries}/{_gxInterpolator.LastCurrEntries} " +
               $"intervalMs={_gxInterpolator.LastIntervalMs:F2} plausible={_gxInterpolator.LastIntervalPlausible} " +
               $"changedParams={_gxInterpolator.LastChangedMatrixParams} " +
               $"realPolys={_gxRealMainPolygonCount}/{_gxRealMarginPolygonCount} " +
               $"durationMs={durationMs:F2}";
    }

    // ------------------------------------------------------------------
    // 回放校验(MM3_GX_VERIFY=1)
    // ------------------------------------------------------------------

    /// <summary>
    /// 把本帧的 GX 命令流交给 <see cref="GxReplayer"/> 原样重放,与真实几何引擎写入
    /// <see cref="VideoFrame.RenderingInput"/> 的顶点/多边形逐字段比对。任何差异都记进统计与日志,
    /// 用来证明“重放结果 == 实帧”,这是方案 A 在运行时不出现任何画面偏差的前提。
    /// </summary>
    private void VerifyGxReplay(GxSceneSnapshot scene, VideoFrame.RenderingInput rendering)
    {
        long verifyStart = Stopwatch.GetTimestamp();
        long start = verifyStart;
        (_gxVerifyReplayer ??= new GxReplayer()).Replay(
            scene,
            out IReadOnlyList<GeometryEngine.Vertex> vertices,
            out IReadOnlyList<GeometryEngine.Polygon> polygons,
            out IReadOnlyList<GeometryEngine.Vertex> marginVertices,
            out IReadOnlyList<GeometryEngine.Polygon> marginPolygons);
        double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;

        GxVerifyScenes++;
        GxVerifyEntries += scene.Count;
        GxVerifyReplayMs += ms;
        GxVerifyVertices += vertices.Count;
        GxVerifyPolygons += polygons.Count;
        GxVerifyLastEntries = scene.Count;
        GxVerifyLastPolygons = polygons.Count;
        GxVerifyMaxEntries = Math.Max(GxVerifyMaxEntries, scene.Count);
        GxVerifyMaxPolygons = Math.Max(GxVerifyMaxPolygons, polygons.Count);

        string? failure = CompareGxResult(rendering, vertices, polygons, marginVertices, marginPolygons);
        GxVerifyTotalMs += (Stopwatch.GetTimestamp() - verifyStart) * 1000.0 / Stopwatch.Frequency;
        if (failure is null)
        {
            GxVerifyPassed++;
            return;
        }

        GxVerifyFailed++;
        if (s_gxVerifyFirstFailure is null)
        {
            s_gxVerifyFirstFailure = failure;
        }

        if (GxVerifyFailed <= 8)
        {
            Console.Error.WriteLine($"[GXVERIFY] 第 {GxVerifyFailed} 次不匹配(entry={scene.Count} replay={ms:F2}ms):{failure}");
        }
    }

    /// <summary>对重放出的顶点表算一个 FNV-1a 指纹(调试用,开销小)。</summary>
    internal static ulong HashVertices(IReadOnlyList<GeometryEngine.Vertex> vertices)
    {
        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < vertices.Count; i++)
        {
            GeometryEngine.Vertex v = vertices[i];
            hash = MixHash(hash, (ulong)(uint)v.X);
            hash = MixHash(hash, (ulong)(uint)v.Y);
            hash = MixHash(hash, (ulong)(uint)v.Z);
            hash = MixHash(hash, (ulong)(uint)v.W);
            hash = MixHash(hash, (ulong)(uint)v.ScreenX);
            hash = MixHash(hash, (ulong)(uint)v.ScreenY);
        }

        return hash;
    }

    private static ulong MixHash(ulong hash, ulong value)
    {
        hash ^= value;
        return hash * 1099511628211UL;
    }

    private static string? CompareGxResult(
        VideoFrame.RenderingInput rendering,
        IReadOnlyList<GeometryEngine.Vertex> vertices,
        IReadOnlyList<GeometryEngine.Polygon> polygons,
        IReadOnlyList<GeometryEngine.Vertex> marginVertices,
        IReadOnlyList<GeometryEngine.Polygon> marginPolygons)
    {
        string? result = CompareGxVertices("vertices", rendering.Vertices, vertices);
        if (result is not null)
        {
            return result;
        }

        result = CompareGxPolygons("polygons", rendering.Polygons, polygons);
        if (result is not null)
        {
            return result;
        }

        result = CompareGxVertices("marginVertices", rendering.MarginVertices, marginVertices);
        if (result is not null)
        {
            return result;
        }

        return CompareGxPolygons("marginPolygons", rendering.MarginPolygons, marginPolygons);
    }

    private static string? CompareGxVertices(string name, IReadOnlyList<GeometryEngine.Vertex> expected, IReadOnlyList<GeometryEngine.Vertex> actual)
    {
        if (expected.Count != actual.Count)
        {
            return $"{name} 数量 {(actual.Count)} != 实帧 {(expected.Count)}";
        }

        for (int i = 0; i < expected.Count; i++)
        {
            if (!expected[i].Equals(actual[i]))
            {
                return $"{name}[{i}] {actual[i]} != 实帧 {expected[i]}";
            }
        }

        return null;
    }

    private static string? CompareGxPolygons(string name, IReadOnlyList<GeometryEngine.Polygon> expected, IReadOnlyList<GeometryEngine.Polygon> actual)
    {
        if (expected.Count != actual.Count)
        {
            return $"{name} 数量 {actual.Count} != 实帧 {expected.Count}";
        }

        for (int i = 0; i < expected.Count; i++)
        {
            GeometryEngine.Polygon e = expected[i];
            GeometryEngine.Polygon a = actual[i];
            if (a.Attributes != e.Attributes || a.TextureParameters != e.TextureParameters || a.PaletteBase != e.PaletteBase || a.IsFrontFacing != e.IsFrontFacing)
            {
                return $"{name}[{i}] 头部不一致:attr={a.Attributes:X8}/{e.Attributes:X8} tex={a.TextureParameters:X8}/{e.TextureParameters:X8} pal={a.PaletteBase:X8}/{e.PaletteBase:X8} front={a.IsFrontFacing}/{e.IsFrontFacing}";
            }

            string? diff = CompareGxInts($"{name}[{i}].Vertices", e.Vertices, a.Vertices);
            diff ??= CompareGxInts($"{name}[{i}].Depths", e.Depths, a.Depths);
            diff ??= CompareGxInts($"{name}[{i}].NormalizedWs", e.NormalizedWs, a.NormalizedWs);
            if (diff is not null)
            {
                return diff;
            }
        }

        return null;
    }

    private static string? CompareGxInts(string name, int[] expected, int[] actual)
    {
        if (expected.Length != actual.Length)
        {
            return $"{name} 长度 {actual.Length} != {expected.Length}";
        }

        for (int i = 0; i < expected.Length; i++)
        {
            if (expected[i] != actual[i])
            {
                return $"{name}[{i}] {actual[i]} != {expected[i]}";
            }
        }

        return null;
    }

    /// <summary>插值路径性能的一行摘要(重放平均耗时等)。</summary>
    public static string GxPerfReport()
    {
        long presents = Interlocked.Read(ref GxInterpPresents);
        double avgReplayMs;
        lock (_gxInterpPerfLock)
        {
            avgReplayMs = presents > 0 ? GxInterpReplayMsTotal / presents : 0.0;
        }

        return $"GXPERF presents={presents} blended={Interlocked.Read(ref GxInterpBlendedPresents)} " +
               $"replayMs(avg)={avgReplayMs:F3}";
    }

    /// <summary>回放校验统计的一行摘要(宿主定期写日志 / 控制台)。</summary>
    public static string GxDiagnosticsReport()
    {
        if (!GxReplayVerifyEnabled)
        {
            return "GXVERIFY off";
        }

        double avgMs = GxVerifyScenes > 0 ? GxVerifyReplayMs / GxVerifyScenes : 0.0;
        double avgTotalMs = GxVerifyScenes > 0 ? GxVerifyTotalMs / GxVerifyScenes : 0.0;
        string report = $"GXVERIFY scenes={GxVerifyScenes} ok={GxVerifyPassed} fail={GxVerifyFailed} " +
                        $"entries={GxVerifyEntries} polys={GxVerifyPolygons} verts={GxVerifyVertices} " +
                        $"replayMs(avg)={avgMs:F3} verifyMs(avg)={avgTotalMs:F3} " +
                        $"last(entries={GxVerifyLastEntries},polys={GxVerifyLastPolygons}) max(entries={GxVerifyMaxEntries},polys={GxVerifyMaxPolygons})";
        return s_gxVerifyFirstFailure is null ? report : $"{report} firstFail={s_gxVerifyFirstFailure}";
    }
}
