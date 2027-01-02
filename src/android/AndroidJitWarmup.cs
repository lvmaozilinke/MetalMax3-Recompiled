using System.Diagnostics;
using System.Runtime.CompilerServices;
using LibRecomp;

namespace MetalMax3.Android;

/// <summary>
/// Background CoreCLR JIT pre-warmer for recompiled ARM7/ARM9 functions and overlays.
/// <para>
/// With PublishReadyToRun=false and TieredQuickJit=false on Android ARM64, the first call into a
/// newly entered UI/scene/overlay triggers full optimizing RyuJIT synchronously on the emulation
/// thread, causing noticeable stutters and audio underruns. This worker warms those methods
/// gently on little cores (CPU 0-3) so they never compete with ARM9/ARM7/Present.
/// </para>
/// </summary>
internal static class AndroidJitWarmup
{
    private const int MaxRssMb = 550;
    private const int ActiveBatchSize = 12;
    private const int IdleBatchSize = 32;

    private static int s_started;
    private static Thread? s_thread;

    public static void Start()
    {
        if (Interlocked.Exchange(ref s_started, 1) != 0)
        {
            return;
        }

        s_thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "mm3-jit-warm",
            Priority = ThreadPriority.BelowNormal,
        };
        s_thread.Start();
    }

    private static void Run()
    {
        try
        {
            string pinResult = CpuAffinity.PinThreadToSmallCores("mm3-jit-warm");
            AndroidLog.Info(pinResult);
        }
        catch
        {
        }

        try
        {
            var totalSw = Stopwatch.StartNew();

            // 1. ARM7 main & overlay sections first (small, directly removes audio-thread JIT stalls).
            var arm7Sw = Stopwatch.StartNew();
            int arm7Count = WarmSections(
                RecompiledFuncs.ARM7.Funcs.Sections,
                includeOverlays: true,
                RecompiledFuncs.ARM7.Funcs.OverlaySections);
            arm7Sw.Stop();

            // 2. ARM9 main binary sections.
            var arm9Sw = Stopwatch.StartNew();
            int arm9Count = WarmSections(
                RecompiledFuncs.ARM9.Funcs.Sections,
                includeOverlays: false,
                RecompiledFuncs.ARM9.Funcs.OverlaySections);
            arm9Sw.Stop();

            // 3. ARM9 overlay sections (towns, shops, UI menus, dungeons, battle).
            var ovSw = Stopwatch.StartNew();
            int ovCount = 0;
            bool rssStopped = false;
            int rssMb = AndroidHost.ReadRssMbValue();
            if (rssMb < MaxRssMb)
            {
                ovCount = WarmSections(
                    RecompiledFuncs.ARM9.Funcs.Sections,
                    includeOverlays: true,
                    RecompiledFuncs.ARM9.Funcs.OverlaySections,
                    onlyOverlays: true,
                    rssLimitMb: MaxRssMb,
                    stoppedByRss: out rssStopped);
            }
            else
            {
                rssStopped = true;
            }
            ovSw.Stop();
            totalSw.Stop();

            int finalRss = AndroidHost.ReadRssMbValue();
            AndroidLog.Info(
                $"jit-warm: arm7={arm7Count} ({arm7Sw.ElapsedMilliseconds}ms), " +
                $"arm9={arm9Count} ({arm9Sw.ElapsedMilliseconds}ms), " +
                $"overlays={ovCount} ({ovSw.ElapsedMilliseconds}ms, rssStop={rssStopped}), " +
                $"total={totalSw.ElapsedMilliseconds}ms, rss={finalRss}MB");
        }
        catch (Exception e)
        {
            AndroidLog.Error("jit-warm failed", e);
        }
    }

    private static int WarmSections(
        (uint ROMAddress, uint Address, uint Size, (uint Offset, RecompFunc Function)[] Functions)[] sections,
        bool includeOverlays,
        int[] overlaySections,
        bool onlyOverlays = false,
        int rssLimitMb = 0)
    {
        return WarmSections(sections, includeOverlays, overlaySections, onlyOverlays, rssLimitMb, out _);
    }

    private static int WarmSections(
        (uint ROMAddress, uint Address, uint Size, (uint Offset, RecompFunc Function)[] Functions)[] sections,
        bool includeOverlays,
        int[] overlaySections,
        bool onlyOverlays,
        int rssLimitMb,
        out bool stoppedByRss)
    {
        stoppedByRss = false;
        var overlaySet = new HashSet<int>();
        if (overlaySections is not null)
        {
            for (int i = 0; i < overlaySections.Length; i++)
            {
                if (overlaySections[i] >= 0)
                {
                    overlaySet.Add(overlaySections[i]);
                }
            }
        }

        int warmed = 0;
        int batchCount = 0;
        for (int s = 0; s < sections.Length; s++)
        {
            bool isOverlay = overlaySet.Contains(s);
            if (onlyOverlays && !isOverlay)
            {
                continue;
            }
            if (!includeOverlays && isOverlay)
            {
                continue;
            }

            var funcs = sections[s].Functions;
            if (funcs is null || funcs.Length == 0)
            {
                continue;
            }

            for (int i = 0; i < funcs.Length; i++)
            {
                var fn = funcs[i].Function;
                if (fn is null)
                {
                    continue;
                }

                try
                {
                    RuntimeHelpers.PrepareMethod(fn.Method.MethodHandle);
                    warmed++;
                }
                catch
                {
                }

                batchCount++;
                int batchLimit = AndroidHost.IsGameStarted ? ActiveBatchSize : IdleBatchSize;
                if (batchCount >= batchLimit)
                {
                    batchCount = 0;
                    if (rssLimitMb > 0 && (warmed & 255) == 0)
                    {
                        int rss = AndroidHost.ReadRssMbValue();
                        if (rss >= rssLimitMb)
                        {
                            stoppedByRss = true;
                            return warmed;
                        }
                    }

                    Thread.Sleep(AndroidHost.IsGameStarted ? 2 : 1);
                }
            }
        }

        return warmed;
    }
}
