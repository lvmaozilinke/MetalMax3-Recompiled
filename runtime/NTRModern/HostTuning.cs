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
}
