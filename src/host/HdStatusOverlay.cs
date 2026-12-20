namespace MetalMax3;

/// <summary>
/// A2:战斗高清贴图加载状态。不再绘制独立叠加层,而是把状态放进 telemetry,
/// 由原生 UI 的性能叠加小窗(perf-hud)统一显示。
/// 后台线程写入,帧线程经 BuildTelemetry 读取快照,用 volatile 保证可见性。
/// </summary>
internal static class HdStatusOverlay
{
    // 0=无/非战斗, 1=加载中, 2=已就绪
    private static volatile int s_status;
    private static volatile int s_matched;
    private static volatile int s_total;
    private static volatile int s_cacheHits;
    private static volatile int s_ms;
    private static volatile int s_cacheMb;

    public static void Begin(int total)
    {
        s_status = 1;
        s_total = total;
        s_matched = 0;
        s_cacheHits = 0;
        s_ms = 0;
    }

    public static void Finish(int matched, int total, int cacheHits, long elapsedMs)
    {
        s_matched = matched;
        s_total = total;
        s_cacheHits = cacheHits;
        s_ms = (int)elapsedMs;
        s_status = 2; // 必须最后写:发布 ready 状态
    }

    public static void SetCacheBytes(long bytes)
    {
        s_cacheMb = (int)(bytes / 1048576);
    }

    /// <summary>离开战斗时清零,避免小窗显示上一场的状态。</summary>
    public static void Clear()
    {
        s_status = 0;
        s_matched = 0;
        s_total = 0;
        s_cacheHits = 0;
        s_ms = 0;
    }

    /// <summary>供 BuildTelemetry 读取;enabled 来自当前设置(每帧读取,UI 改开关立即生效)。</summary>
    public static void Snapshot(bool enabled, out int status, out int matched, out int total,
                                out int cacheHits, out int ms, out int cacheMb)
    {
        if (!enabled)
        {
            status = 0; matched = 0; total = 0; cacheHits = 0; ms = 0; cacheMb = 0;
            return;
        }
        status = s_status;
        matched = s_matched;
        total = s_total;
        cacheHits = s_cacheHits;
        ms = s_ms;
        cacheMb = s_cacheMb;
    }
}
