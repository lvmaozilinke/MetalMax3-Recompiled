namespace NTRModern;

/// <summary>
/// 暴露给宿主（桌面/安卓）的性能调参入口。<see cref="SystemClock"/> 是 internal 的，
/// 所以这里只做一层薄转发——故意保持极简，避免变成第二个配置中心。
/// </summary>
public static class HostTuning
{
    /// <summary>
    /// 双 CPU 交接的自旋预算（次）。0 = 纯阻塞（每次都进内核）；数值越大越偏向忙等。
    /// <para>
    /// 权衡:忙等能省掉 futex 往返（实测吞吐可提升 1.8 倍），但会从渲染线程手里抢核
    /// （实测 4000 次时 GPU 等待从 89ms 涨到 158ms）。默认 300。
    /// </para>
    /// </summary>
    public static int HandoffSpin
    {
        get => SystemClock.HandoffSpin;
        set => SystemClock.HandoffSpin = value;
    }

    /// <summary>取走并清零自上次调用以来的 HandOff 原因分布（Top 5）。</summary>
    public static string TakeHandoffReport() => SystemClock.TakeHandoffReport();

    /// <summary>取走并清零自上次调用以来的 HandOff / RunDueEvents 耗时（Stopwatch ticks）。</summary>
    public static void TakeSchedulerTicks(out long handoffTicks, out long eventTicks) =>
        SystemClock.TakeSchedulerTicks(out handoffTicks, out eventTicks);

    /// <summary>取走并清零 ARM9 / ARM7 线程各自真正运行态的累计耗时（Stopwatch ticks）。</summary>
    public static void TakeExecTicks(out long arm9Ticks, out long arm7Ticks) =>
        SystemClock.TakeExecTicks(out arm9Ticks, out arm7Ticks);

    public static void TakeSyncStats(out long arm9Syncs, out long arm7Syncs, out long arm9HaltCycles, out long arm7HaltCycles) =>
        SystemClock.TakeSyncStats(out arm9Syncs, out arm7Syncs, out arm9HaltCycles, out arm7HaltCycles);

    public static void ReadCycles(out long arm9Cycles, out long arm7Cycles) =>
        SystemClock.ReadCycles(out arm9Cycles, out arm7Cycles);

    /// <summary>取走并清零自上次调用以来的 Frame.CaptureMemory 耗时（Stopwatch ticks）。</summary>
    public static long TakeCaptureTicks() => Video.TakeCaptureTicks();

    /// <summary>新模拟线程(ARM9/ARM7/客体内线程/Game)开始运行时的宿主回调（用于设置 CPU 亲和性）。</summary>
    public static Action? OnEmulationThreadStarted;

    /// <summary>由 SystemClock / Game 线程启动路径调用。</summary>
    public static void NotifyEmulationThreadStarted() => OnEmulationThreadStarted?.Invoke();
}
