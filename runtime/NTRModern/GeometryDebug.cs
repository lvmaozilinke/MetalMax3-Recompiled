using System.Text;

namespace NTRModern;

/// <summary>材质包调试:导出最近一次非空的 3D 多边形快照(纹理参数、屏幕范围),用于定位战斗背景多边形。</summary>
public static class GeometryDebug
{
    /// <summary>启用每帧 3D 几何快照；仅调试 Dump 时需要。</summary>
    public static bool EnableSnapshot;

    private static IReadOnlyList<GeometryEngine.Vertex> _sv = [];
    private static IReadOnlyList<GeometryEngine.Polygon> _sp = [];
    private static int _swaps, _nonEmpty;

    /// <summary>隐藏远景 3D 背景多边形（z >= 16000000，如战斗地面/天空）。A2 模式下必须保持 false。</summary>
    public static bool HideFarBackground;

    /// <summary>
    /// A2:战斗 L 型 3D 背景横向拓宽系数。1.0 表示完全关闭(基线行为)。
    /// 由 <c>BattleBackdropPack.OnFrame</c> 在 <c>MM3_HD_BATTLE_BG=1</c> 且战斗中且 MarginWidth &gt; 0 时
    /// 设为 <c>(256 + 2 * MarginWidth) / 256</c>。仅对远景背景多边形生效。
    /// </summary>
    public static float BattleBgWidenScale = 1.0f;

    /// <summary>
    /// A2:3D 内部渲染倍率(1 / 2 / 4 / 8),由 <c>Program.cs</c> 在启动时与 <c>FrameRenderer.SetScale3D</c> 同步。
    /// <para>
    /// &gt;1 时 <c>OnScreen()</c> 把顶点屏幕坐标直接算到高分辨率网格上(而不是先量化到 256x192 再放大),
    /// 消除模型移动时按 2x/4x 大格子跳动的“果冻抖动”。为 1 时公式与原版逐位一致。
    /// </para>
    /// </summary>
    public static int RenderScale3D { get; set; } = 1;

    /// <summary>
    /// 解除 NDS 几何引擎的硬件周期限制。由 <c>MM3_UNLOCK_GE_CYCLES</c> 环境变量控制,默认关闭。
    /// <para>
    /// 开启后几何命令不再按真机硬件周期表扣除 ARM9 周期,也不会把 ARM9 时钟推进到命令执行完毕,
    /// 因此大世界多边形很多时不会出现"掌机慢动作"。默认关闭以保证原版基线逐周期一致。
    /// </para>
    /// </summary>
    public static bool UnlockGeometryCycles { get; set; }

    public static double LastPacerWaitMs;

    // ---- MM3_PERF_TRACE=1 逐帧耗时分解(默认关闭:只多一次 static readonly bool 检查,零分配) ----
    public static readonly bool TraceEnabled = Environment.GetEnvironmentVariable("MM3_PERF_TRACE") == "1";
    public static int TraceHandOffCount;
    public static long TraceHandOffTicks;
    public static int TraceCatchUpCount;
    public static long TraceCatchUpTicks;
    public static int TraceThreadCreateCount;
    public static long TraceThreadCreateTicks;
    public static int TraceThreadSwitchCount;
    public static long TraceThreadSwitchTicks;
    public static long TraceCaptureMemTicks;
    public static int TraceCopyBeforeWriteCount;
    public static long TraceSoundUpdateTicks;
    public static int TraceSoundSamplesReadyCount;
    public static int TraceAudioMinQueuedBytes = int.MaxValue;
    public static int TraceAudioUnderrunCount;
    public static long TraceHostPreDtTicks;
    public static long TraceHostPostDtTicks;
    public static long TracePrevArm9Cycles;
    public static long TracePrevArm7Cycles;
    public static int TraceDmaCount;
    public static long TraceDmaTicks;
    public static int TraceCardWordCount;
    public static int TraceBiosDecompCount;
    public static long TraceBiosDecompTicks;
    public static long TraceArm9ActiveTicks;
    public static long TraceArm7ActiveTicks;
    public static long TraceBatonWakeTicks;
    public static int TraceBatonFallbackCount;

    public static void ResetFrameTrace()
    {
        TraceHandOffCount = 0;
        TraceHandOffTicks = 0;
        TraceCatchUpCount = 0;
        TraceCatchUpTicks = 0;
        TraceThreadCreateCount = 0;
        TraceThreadCreateTicks = 0;
        TraceThreadSwitchCount = 0;
        TraceThreadSwitchTicks = 0;
        TraceCaptureMemTicks = 0;
        TraceCopyBeforeWriteCount = 0;
        TraceSoundUpdateTicks = 0;
        TraceSoundSamplesReadyCount = 0;
        TraceAudioMinQueuedBytes = int.MaxValue;
        TraceAudioUnderrunCount = 0;
        TraceHostPreDtTicks = 0;
        TraceHostPostDtTicks = 0;
        TraceDmaCount = 0;
        TraceDmaTicks = 0;
        TraceCardWordCount = 0;
        TraceBiosDecompCount = 0;
        TraceBiosDecompTicks = 0;
        TraceArm9ActiveTicks = 0;
        TraceArm7ActiveTicks = 0;
        TraceBatonWakeTicks = 0;
        TraceBatonFallbackCount = 0;
        TracePrevArm9Cycles = ARM9.Scheduler.Cycles;
        TracePrevArm7Cycles = ARM7.Scheduler.Cycles;
    }

    // ---- F9 性能录制用的轻量计数器(全部是裸字段写入,零分配、无锁) ----

    /// <summary>
    /// 累计完成的 3D SWAP_BUFFERS 次数(每次 <c>CompleteSwap</c> 递增 1)。
    /// <para>
    /// 这是骨感的"游戏真实 3D 逻辑刷新率"证据:VBlank 稳定 60Hz 而该计数只有约 30/s 时,
    /// 说明掉帧发生在游戏本体(ARM9 逻辑/几何引擎),而不是主机侧渲染管线。
    /// </para>
    /// </summary>
    public static long SwapCount;

    /// <summary>最近一次 Swap 提交的多边形数(已应用 <see cref="HideFarBackground"/> 过滤后的实际提交量)。</summary>
    public static int LastPolyCount;

    /// <summary>最近一次 Swap 提交的顶点数。</summary>
    public static int LastVertCount;

    /// <summary>最近一次 Swap 的 Margin 多边形数(宽屏左右补边专用几何)。</summary>
    public static int LastMarginPolyCount;

    /// <summary>
    /// 在 <c>GeometryEngine.CompleteSwap</c> 末尾调用:更新性能录制所需计数器。
    /// 只有 4 次字段写入,关闭录制时同样执行,开销可忽略。
    /// </summary>
    public static void RecordSwap(int polyCount, int vertCount, int marginPolyCount)
    {
        SwapCount++;
        LastPolyCount = polyCount;
        LastVertCount = vertCount;
        LastMarginPolyCount = marginPolyCount;
    }

    internal static void Snapshot(IReadOnlyList<GeometryEngine.Vertex> v, IReadOnlyList<GeometryEngine.Polygon> p)
    {
        if (!EnableSnapshot) return;
        _swaps++;
        // 必须拷贝:调用方传入的是 VertexRAM / PolygonRAM 活列表,随后会被 Clear() 清空。
        if (p.Count > 0) { _sv = [.. v]; _sp = [.. p]; _nonEmpty++; }
    }

    public static void Dump(string path)
    {
        var sb = new StringBuilder();
        var verts = _sv;
        var polys = _sp;
        sb.AppendLine($"# swaps={_swaps} nonEmptySwaps={_nonEmpty}");
        sb.AppendLine($"# polygons={polys.Count} vertices={verts.Count}");
        sb.AppendLine("# idx\tfmt\tw\th\tvramOfs\tpalBase\tattr\tnVerts\tscreenX\tscreenY\tz");
        for (int i = 0; i < polys.Count; i++)
        {
            var p = polys[i];
            uint tp = p.TextureParameters;
            int fmt = (int)((tp >> 26) & 7);
            int w = 8 << (int)((tp >> 20) & 7), h = 8 << (int)((tp >> 23) & 7);
            int x0 = int.MaxValue, x1 = int.MinValue, y0 = int.MaxValue, y1 = int.MinValue;
            foreach (int vi in p.Vertices)
            {
                var v = verts[vi];
                x0 = Math.Min(x0, v.ScreenX); x1 = Math.Max(x1, v.ScreenX);
                y0 = Math.Min(y0, v.ScreenY); y1 = Math.Max(y1, v.ScreenY);
            }
            sb.AppendLine($"{i}\t{fmt}\t{w}\t{h}\t0x{(tp & 0xFFFF) * 8:X}\t0x{p.PaletteBase:X}\t0x{p.Attributes:X8}\t{p.Vertices.Length}\t{x0}..{x1}\t{y0}..{y1}\t{(p.Depths.Length > 0 ? p.Depths[0] : 0)}");
        }
        File.WriteAllText(path, sb.ToString());
    }
}
