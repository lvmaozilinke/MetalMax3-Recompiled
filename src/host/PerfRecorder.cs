using System.Diagnostics;
using System.Text;
using NDSRenderer;
using NTRModern;

namespace MetalMax3;

/// <summary>
/// F9 一键性能录制器:进入大世界时按 F9 开始,离开时再按 F9 停止并落盘 <c>perf_report.txt</c>。
/// <para>
/// 设计要点:
/// <list type="bullet">
/// <item>录制期间内存缓冲:预分配 36000 帧(10 分钟 @ 60fps)的 <see cref="FrameSample"/> 数组,<b>绝不在录制期间写磁盘</b>。</item>
/// <item>零热路径分配:每帧只写一个预分配数组元素的字段;关闭录制时 <see cref="Program"/> 侧连方法调用都省掉,只读一次静态 bool。</item>
/// <item>核心判据:同时采集 <c>VBlank 帧率</c> 与 <c>真实 3D Swap 帧率</c>。
/// VBlank 60Hz 而真实 3D Swap 只有 30/s = 游戏本体(ARM9 逻辑/几何)掉 30fps,与主机渲染无关。</item>
/// </list>
/// </para>
/// </summary>
internal static class PerfRecorder
{
    /// <summary>预分配样本上限:36000 帧 ≈ 10 分钟 @ 60fps(60 字节/帧 ≈ 2.3 MiB)。</summary>
    private const int MaxSamples = 36000;

    /// <summary>固定报告文件名(带时间戳的副本另存一份,方便多次对比)。</summary>
    private const string FixedReportName = "perf_report.txt";

    /// <summary>单帧样本。故意用只含值类型的 struct,整块拷贝进预分配数组,不产生任何托管堆分配。</summary>
    private struct FrameSample
    {
        public long FrameIdx;
        public double DtMs;
        public double PacerWaitMs;
        public double EmulWorkMs;
        public double SubmitMs;
        public double WaitGpuMs;
        public double PresentMs;
        public int SwapsDelta;
        public int Polys;
        public int MarginPolys;
        public int Verts;
        public int Gc0;
        public int Gc1;
        public int Gc2;
        public uint Arm9Pc;
    }

    private static readonly FrameSample[] s_samples = new FrameSample[MaxSamples];

    private static volatile bool s_recording;
    private static volatile bool s_bufferFull;
    private static int s_count;
    private static long s_startTs;
    private static long s_startSwapCount;
    private static long s_lastSwapCount;

    /// <summary>是否正在录制。<see cref="Program"/> 的 FrameFinished 热路径只读这个字段。</summary>
    public static bool IsRecording => s_recording;

    /// <summary>Android: 报告输出目录（外部 files/logs，adb pull 可读）；空时使用程序目录（桌面）。</summary>
    public static string? OutputDirectory { get; set; }

    /// <summary>最近一次成功保存的固定报告路径。</summary>
    public static string? LastReportPath { get; private set; }

    /// <summary>F9 入口:录制中则停止并保存;缓冲区记录满后按 F9 则直接保存;否则开始新的一次录制。</summary>
    public static void Toggle()
    {
        if (s_recording)
        {
            Stop();
            return;
        }

        if (s_bufferFull && s_count > 0)
        {
            // 已因缓冲区写满而自动停止:此时按 F9 就是把现有数据落盘。
            SaveAndReport();
            return;
        }

        Start();
    }

    public static void Start()
    {
        if (s_recording)
        {
            return;
        }

        s_count = 0;
        s_bufferFull = false;
        LastReportPath = null;
        s_startTs = Stopwatch.GetTimestamp();
        s_startSwapCount = GeometryDebug.SwapCount;
        s_lastSwapCount = s_startSwapCount;
        s_recording = true;

        UiBridge.mm3_ui_show_toast("info", "性能录制", "已开始记录 (按 F9 停止并保存)", 2500);
        Console.Error.WriteLine($"[PERF] 开始录制 swap0={s_startSwapCount} scale3d={GeometryDebug.RenderScale3D}");
    }

    public static void Stop()
    {
        if (!s_recording)
        {
            if (s_bufferFull && s_count > 0)
            {
                SaveAndReport();
            }
            return;
        }

        // 先关闸:模拟线程随后不会再进入 OnFrame 的写入分支。
        s_recording = false;
        // 让可能正在写最后一条样本(60 字节结构体拷贝)的模拟线程落定,避免报告读到半条样本。
        Thread.Sleep(2);
        SaveAndReport();
    }

    /// <summary>
    /// 每帧记录一次(<see cref="Program"/> 在 <c>Video.FrameFinished</c> 中调用,且仅在 <see cref="IsRecording"/> 为 true 时)。
    /// </summary>
    /// <param name="frameIdx">游戏帧序号(Program 的 s_frames 计数)。</param>
    /// <param name="dtMs">与上一帧的间隔毫秒(VBlank 节拍实测)。</param>
    /// <param name="submitMs">本帧 <c>FrameRenderer.Submit</c> 耗时。</param>
    /// <param name="dGc0">本帧 Gen0 GC 次数增量。</param>
    /// <param name="dGc1">本帧 Gen1 GC 次数增量。</param>
    /// <param name="dGc2">本帧 Gen2 GC 次数增量。</param>
    public static void OnFrame(long frameIdx, double dtMs, double submitMs, int dGc0, int dGc1, int dGc2)
    {
        if (!s_recording)
        {
            return;
        }

        int i = s_count;
        if (i >= MaxSamples)
        {
            // 缓冲写满:自动停止录制(不在此处落盘,避免阻塞模拟线程);再按一次 F9 即保存。
            s_recording = false;
            s_bufferFull = true;
            return;
        }

        long swaps = GeometryDebug.SwapCount;
        int swapsDelta = swaps >= s_lastSwapCount ? (int)(swaps - s_lastSwapCount) : 0;
        s_lastSwapCount = swaps;

        ref FrameSample s = ref s_samples[i];
        s.FrameIdx = frameIdx;
        s.DtMs = dtMs;
        s.PacerWaitMs = GeometryDebug.LastPacerWaitMs;
        s.EmulWorkMs = Math.Max(0.0, dtMs - s.PacerWaitMs);
        s.SubmitMs = submitMs;
        s.WaitGpuMs = FrameRenderer.LastWaitGpuMs;
        s.PresentMs = FrameRenderer.LastPresentMs;
        s.SwapsDelta = swapsDelta;
        s.Polys = GeometryDebug.LastPolyCount;
        s.MarginPolys = GeometryDebug.LastMarginPolyCount;
        s.Verts = GeometryDebug.LastVertCount;
        s.Gc0 = dGc0;
        s.Gc1 = dGc1;
        s.Gc2 = dGc2;
        s.Arm9Pc = (uint)LibRecomp.ARM9.Recomp.LastPC;

        s_count = i + 1;
    }

    // ---------------------------------------------------------------- 报告生成

    private static void SaveAndReport()
    {
        int count = s_count;
        if (count <= 0)
        {
            UiBridge.mm3_ui_show_toast("warning", "性能录制", "未采集到任何帧(游戏可能未运行)", 3000);
            ResetState();
            return;
        }

        long endTs = Stopwatch.GetTimestamp();
        double durationMs = (endTs - s_startTs) * 1000.0 / Stopwatch.Frequency;
        if (durationMs <= 0.0)
        {
            durationMs = 0.001;
        }

        double durationSec = durationMs / 1000.0;
        long totalSwaps = GeometryDebug.SwapCount - s_startSwapCount;
        if (totalSwaps < 0)
        {
            totalSwaps = 0;
        }

        // ---- 一次线性汇总 + 分位数样本 ----
        var dts = new double[count];
        var waits = new double[count];
        var presents = new double[count];
        double dtSum = 0, submitSum = 0, submitMax = 0, waitSum = 0, presentSum = 0;
        long polySum = 0, marginSum = 0;
        int polyMax = 0, vertMax = 0, noSwapFrames = 0;
        long gc0Total = 0, gc1Total = 0, gc2Total = 0;

        for (int i = 0; i < count; i++)
        {
            var s = s_samples[i];
            dts[i] = s.DtMs;
            waits[i] = s.WaitGpuMs;
            presents[i] = s.PresentMs;
            dtSum += s.DtMs;
            submitSum += s.SubmitMs;
            if (s.SubmitMs > submitMax) submitMax = s.SubmitMs;
            waitSum += s.WaitGpuMs;
            presentSum += s.PresentMs;
            polySum += s.Polys;
            marginSum += s.MarginPolys;
            if (s.Polys > polyMax) polyMax = s.Polys;
            if (s.Verts > vertMax) vertMax = s.Verts;
            gc0Total += s.Gc0;
            gc1Total += s.Gc1;
            gc2Total += s.Gc2;
            if (s.SwapsDelta <= 0) noSwapFrames++;
        }

        double vblankFps = count / durationSec;
        double swapFps = totalSwaps / durationSec;
        double noSwapPct = noSwapFrames * 100.0 / count;

        Array.Sort(dts);
        Array.Sort(waits);
        Array.Sort(presents);
        double dtP95 = Percentile(dts, 0.95);
        double waitP95 = Percentile(waits, 0.95);
        double presentP95 = Percentile(presents, 0.95);

        var sb = new StringBuilder(96 * 1024);

        sb.AppendLine("================================================================");
        sb.AppendLine(" MM3 性能录制报告 (F9 录制器)");
        sb.AppendLine("================================================================");
        sb.AppendLine($"生成时间            : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"录制时长            : {durationSec:F2} s");
        sb.AppendLine($"总帧数(VBlank)     : {count}");
        sb.AppendLine($"平均 VBlank FPS     : {vblankFps:F2}");
        sb.AppendLine($"真实 3D Swap 总数   : {totalSwaps}");
        sb.AppendLine($"真实 3D FPS         : {swapFps:F2}   <- 游戏本体实际的 3D 逻辑刷新率");
        sb.AppendLine($"无 Swap 帧占比      : {noSwapPct:F2}%  ({noSwapFrames}/{count} 帧完全没有新的 3D Swap)");
        sb.AppendLine($"3D 帧覆盖率         : {(count > 0 ? totalSwaps * 100.0 / count : 0.0):F2}%  (Swap / VBlank)");
        sb.AppendLine();
        sb.AppendLine($"dtMs       : Avg={dtSum / count:F2}  P95={dtP95:F2}  Max={MaxOf(dts):F2}");
        sb.AppendLine($"submitMs   : Avg={submitSum / count:F2}  Max={submitMax:F2}");
        sb.AppendLine($"waitGpuMs  : Avg={waitSum / count:F2}  P95={waitP95:F2}  Max={MaxOf(waits):F2}");
        sb.AppendLine($"presentMs  : Avg={presentSum / count:F2}  P95={presentP95:F2}  Max={MaxOf(presents):F2}");
        sb.AppendLine($"polys      : Avg={polySum / (double)count:F1}  Max={polyMax}  (marginPolys Avg={marginSum / (double)count:F1})");
        sb.AppendLine($"verts      : Max={vertMax}");
        sb.AppendLine($"GC 次数    : G0={gc0Total}  G1={gc1Total}  G2={gc2Total}  (录制期间增量总和)");
        sb.AppendLine();
        sb.AppendLine("---- 渲染/几何开关状态 ----");
        sb.AppendLine($"Scale3D(内部倍率)   : {GeometryDebug.RenderScale3D}");
        sb.AppendLine($"HideFarBackground   : {GeometryDebug.HideFarBackground}");
        sb.AppendLine($"UnlockGeometryCycles: {GeometryDebug.UnlockGeometryCycles}");
        sb.AppendLine($"InterpolationEnabled: {FrameRenderer.InterpolationEnabled}");
        sb.AppendLine($"MarginBackdrop      : {FrameRenderer.MarginBackdropEnabled}");
        sb.AppendLine($"BattleBgWidenScale  : {GeometryDebug.BattleBgWidenScale:F3}");
        sb.AppendLine();
        sb.AppendLine("---- 诊断建议 ----");
        foreach (string line in Diagnose(vblankFps, swapFps, noSwapPct, dtSum / count, waitSum / count, presentSum / count))
        {
            sb.AppendLine(line);
        }
        sb.AppendLine();
        sb.AppendLine("说明: dtMs = VBlank 节拍间隔;waitGpuMs/presentMs 为上一帧 Present 的实测值(跨线程采样);");
        sb.AppendLine("      swapsDelta = 本帧新增的 3D Swap 次数(0 表示该帧没有提交新几何)。");
        sb.AppendLine();

        // ---- 按 1 秒分桶的趋势表 ----
        int buckets = (int)(durationSec) + 1;
        if (buckets < 1) buckets = 1;
        var bFrames = new int[buckets];
        var bSwaps = new int[buckets];
        var bDtSum = new double[buckets];
        var bDtMax = new double[buckets];
        var bWaitSum = new double[buckets];
        var bPolySum = new long[buckets];
        var bPolyMax = new int[buckets];
        var bGc = new int[buckets];

        double acc = 0.0;
        for (int i = 0; i < count; i++)
        {
            var s = s_samples[i];
            int b = (int)(acc / 1000.0);
            if (b < 0) b = 0;
            if (b >= buckets) b = buckets - 1;
            acc += s.DtMs;

            bFrames[b]++;
            bSwaps[b] += s.SwapsDelta;
            bDtSum[b] += s.DtMs;
            if (s.DtMs > bDtMax[b]) bDtMax[b] = s.DtMs;
            bWaitSum[b] += s.WaitGpuMs;
            bPolySum[b] += s.Polys;
            if (s.Polys > bPolyMax[b]) bPolyMax[b] = s.Polys;
            bGc[b] += s.Gc0 + s.Gc1 + s.Gc2;
        }

        sb.AppendLine("---- 每秒趋势 (sec | vblankFPS | swap3dFPS | avgDt | maxDt | avgWaitGpu | avgPolys | maxPolys | gc) ----");
        sb.AppendLine("sec\tvblankFPS\tswap3dFPS\tavgDt\tmaxDt\tavgWaitGpu\tavgPolys\tmaxPolys\tgc");
        for (int b = 0; b < buckets; b++)
        {
            int f = bFrames[b];
            if (f == 0)
            {
                continue;
            }

            double spanSec = bDtSum[b] / 1000.0;
            if (spanSec < 0.001) spanSec = 0.001;
            sb.AppendLine(string.Join('\t',
                b.ToString(),
                (f / spanSec).ToString("F1"),
                (bSwaps[b] / spanSec).ToString("F1"),
                (bDtSum[b] / f).ToString("F2"),
                bDtMax[b].ToString("F2"),
                (bWaitSum[b] / f).ToString("F2"),
                (bPolySum[b] / (double)f).ToString("F1"),
                bPolyMax[b].ToString(),
                bGc[b].ToString()));
        }
        sb.AppendLine();

        // ---- 最慢 Top 20 帧 ----
        var order = new int[count];
        for (int i = 0; i < count; i++)
        {
            order[i] = i;
        }

        Array.Sort(order, (a, b) => s_samples[b].DtMs.CompareTo(s_samples[a].DtMs));
        int top = Math.Min(20, count);
        sb.AppendLine($"---- 最慢 Top {top} 帧 ----");
        sb.AppendLine("rank\tframeIdx\tdtMs\tpacerWait\temulWork\tsubmitMs\twaitGpuMs\tswaps\tpolys\tgc(0/1/2)\tarm9PC");
        for (int k = 0; k < top; k++)
        {
            var s = s_samples[order[k]];
            sb.AppendLine(string.Join('\t',
                (k + 1).ToString(),
                s.FrameIdx.ToString(),
                s.DtMs.ToString("F2"),
                s.PacerWaitMs.ToString("F2"),
                s.EmulWorkMs.ToString("F2"),
                s.SubmitMs.ToString("F2"),
                s.WaitGpuMs.ToString("F2"),
                s.SwapsDelta.ToString(),
                s.Polys.ToString(),
                $"{s.Gc0}/{s.Gc1}/{s.Gc2}",
                $"0x{s.Arm9Pc:X8}"));
        }

        sb.AppendLine();
        sb.AppendLine("================================================================");

        string text = sb.ToString();
        string dir = string.IsNullOrWhiteSpace(OutputDirectory) ? Path.Combine(AppContext.BaseDirectory, "log") : OutputDirectory!;
        Directory.CreateDirectory(dir);
        string fixedPath = Path.Combine(dir, FixedReportName);
        string stampedPath = Path.Combine(dir, $"perf_report_{DateTime.Now:yyyyMMdd_HHmmss}.txt");

        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(fixedPath, text, Encoding.UTF8);
            LastReportPath = fixedPath;
            try
            {
                File.WriteAllText(stampedPath, text, Encoding.UTF8);
            }
            catch
            {
                // 副本写失败不影响固定名报告。
            }

            UiBridge.mm3_ui_show_toast("info", "性能录制", $"已保存 {count} 帧 / {durationSec:F1}s -> {Path.GetFileName(fixedPath)}", 4000);
            Console.Error.WriteLine(
                $"[PERF] 已保存 {fixedPath} frames={count} dur={durationSec:F2}s vblankFPS={vblankFps:F2} " +
                $"swap3d={totalSwaps} swapFPS={swapFps:F2} noSwap={noSwapPct:F1}% dtAvg={dtSum / count:F2} dtMax={MaxOf(dts):F2}");
        }
        catch (Exception ex)
        {
            UiBridge.mm3_ui_show_toast("warning", "性能录制", $"保存失败: {ex.Message}", 4000);
            Console.Error.WriteLine($"[PERF] 保存失败 {fixedPath}: {ex.Message}");
        }

        ResetState();
    }

    /// <summary>根据 VBlank / Swap 比例给出根因判据文案。</summary>
    private static IEnumerable<string> Diagnose(double vblankFps, double swapFps, double noSwapPct, double avgDt, double avgWait, double avgPresent)
    {
        if (vblankFps < 50.0)
        {
            yield return $"  * VBlank 只有 {vblankFps:F1} fps(<50):主机侧受限 —— 帧没有按时完成,优先看 waitGpuMs/presentMs/submitMs。";
            if (avgWait > 8.0)
            {
                yield return $"  * waitGpuMs 均值 {avgWait:F1}ms 偏高:CPU 在等 GPU 空闲 → 渲染/驱动/垂直同步瓶颈。";
            }
            else if (avgPresent > 20.0)
            {
                yield return $"  * presentMs 均值 {avgPresent:F1}ms 偏高(但等 GPU 不多):采集/提交/呈现路径或窗口合成受限。";
            }
        }
        else if (swapFps < vblankFps * 0.85)
        {
            yield return $"  * VBlank 正常({vblankFps:F1} fps)但真实 3D Swap 仅 {swapFps:F1} fps(覆盖 {swapFps * 100.0 / vblankFps:F1}%):";
            yield return "    游戏本体(ARM9 67MHz 逻辑/几何引擎)没有每帧提交新 3D → 典型 30fps 逻辑掉帧,与主机 CPU/GPU 无关。";
            if (noSwapPct > 40.0)
            {
                yield return $"    无 Swap 帧占比 {noSwapPct:F1}% 进一步印证:大量 VBlank 帧根本没有新几何。";
            }
        }
        else
        {
            yield return $"  * VBlank({vblankFps:F1}) 与 3D Swap({swapFps:F1}) 基本同步:3D 逻辑跟得上 VBlank,无系统性 30fps 掉帧。";
        }

        if (avgDt > 20.0)
        {
            yield return $"  * dtMs 均值 {avgDt:F1}ms 已超过 16.7ms,存在真实丢帧;对照趋势表看是哪一秒(进入大世界?)开始恶化。";
        }
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0)
        {
            return 0.0;
        }

        double idx = (sorted.Length - 1) * p;
        int lo = (int)Math.Floor(idx);
        int hi = (int)Math.Ceiling(idx);
        if (lo < 0) lo = 0;
        if (hi >= sorted.Length) hi = sorted.Length - 1;
        return lo == hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
    }

    private static double MaxOf(double[] sorted) => sorted.Length == 0 ? 0.0 : sorted[sorted.Length - 1];

    private static void ResetState()
    {
        s_count = 0;
        s_bufferFull = false;
        s_startSwapCount = GeometryDebug.SwapCount;
        s_lastSwapCount = s_startSwapCount;
    }
}
