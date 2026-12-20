using System.Runtime.InteropServices;

namespace MetalMax3.Android;

/// <summary>
/// 把模拟线程绑到"大核"并提高优先级。
/// <para>
/// 背景：Android 的 schedutil 会把 <c>Game</c> / <c>ARM9</c> / <c>ARM7</c> 这些线程随便放到小核上
/// （实测 8 个线程里有 6 个落在 1.78GHz 的 A55 上，而 2.4~2.96GHz 的 A76 基本闲着）。
/// A76 的 IPC 约是 A55 的 2~3 倍，再叠加 1.66 倍的频率差，**同一份代码在小核上会慢 3~5 倍**。
/// 这是"桌面实现直接搬到安卓"最典型的水土不服，靠改算法是补不回来的。
/// </para>
/// <para>
/// 做法：读 <c>/sys/devices/system/cpu/cpuN/cpu_capacity</c> 判断哪些是性能核，
/// 再用 libc 的 <c>sched_setaffinity</c> 把模拟线程钉上去（同进程内允许改别的线程的亲和性），
/// 顺便用 <c>setpriority</c> 提到 -8（ANDROID_PRIORITY_DISPLAY 档）。
/// </para>
/// </summary>
internal static class CpuAffinity
{
    private const string Libc = "libc";

    [DllImport(Libc, SetLastError = true)]
    private static extern int sched_setaffinity(int pid, IntPtr cpusetsize, ref ulong mask);

    [DllImport(Libc, SetLastError = true)]
    private static extern int sched_getaffinity(int pid, IntPtr cpusetsize, out ulong mask);

    [DllImport(Libc)]
    private static extern int gettid();

    [DllImport(Libc, SetLastError = true)]
    private static extern int setpriority(int which, int who, int prio);

    private const int ProcessPriority = 0;

    private static string ReadComm(int tid)
    {
        try
        {
            return File.ReadAllText($"/proc/self/task/{tid}/comm").Trim();
        }
        catch
        {
            return "?";
        }
    }

    private static ulong GetCurrentAffinityMask()
    {
        return sched_getaffinity(0, (IntPtr)sizeof(ulong), out ulong mask) == 0 ? mask : 0;
    }

    private static ulong s_cachedOnlineMask;
    private static long s_cachedOnlineMaskNextMs;

    private static ulong OnlineCpuMask()
    {
        long nowMs = Environment.TickCount64;
        ulong cached = Volatile.Read(ref s_cachedOnlineMask);
        if (cached != 0 && nowMs < Volatile.Read(ref s_cachedOnlineMaskNextMs))
        {
            return cached;
        }

        try
        {
            string text = File.ReadAllText("/sys/devices/system/cpu/online").Trim();
            ulong mask = 0;
            foreach (string part in text.Split(','))
            {
                string[] range = part.Split('-');
                if (range.Length == 2 && int.TryParse(range[0], out int a) && int.TryParse(range[1], out int b))
                {
                    for (int cpu = a; cpu <= b && cpu < 64; cpu++)
                    {
                        mask |= 1UL << cpu;
                    }
                }
                else if (int.TryParse(part, out int cpu) && cpu >= 0 && cpu < 64)
                {
                    mask |= 1UL << cpu;
                }
            }

            if (mask != 0)
            {
                Volatile.Write(ref s_cachedOnlineMask, mask);
                Volatile.Write(ref s_cachedOnlineMaskNextMs, nowMs + 10_000);
                return mask;
            }

            return GetCurrentAffinityMask();
        }
        catch
        {
            return cached != 0 ? cached : GetCurrentAffinityMask();
        }
    }

    /// <summary>要找的线程名（与 <c>/proc/self/task/&lt;tid&gt;/comm</c> 里的一致）。</summary>
    private static readonly string[] EmulationThreadNames = ["Game", "ARM9", "ARM7", "mm3-present", "mm3-cpu2d"];

    /// <summary>是否已经成功绑定过一次（避免反复扫描 /proc）。</summary>
    public static bool Applied { get; private set; }

    /// <summary>大核列表（cpu 编号），供日志/诊断用。</summary>
    public static int[] BigCores { get; private set; } = [];

    /// <summary>最高频 Prime 核心（如 SD860 cpu7 2.96GHz），专供 ARM9 独占以防跨核与掉频。</summary>
    public static int[] PrimeCores { get; private set; } = [];

    /// <summary>其余性能大核（如 SD860 cpu4..6 2.42GHz），供 ARM7 / Game / mm3-present 使用。</summary>
    public static int[] PerfBigCores { get; private set; } = [];

    private static volatile bool s_primeBlocked;
    private static volatile bool s_presentClaimedPrime;
    private static volatile bool s_arm9ClaimedPrime;
    private static Thread[]? s_boostThreads;
    private static volatile bool s_boostRunning;
    private static volatile int s_boostSink;

    public static bool IsBoostRunning => s_boostRunning;

    /// <summary>R11: true when mm3-present is actually pinned to CPU4 (4X launches can transiently
    /// inherit a narrow mask excluding CPU4, e.g. allowed=0x6A; PresentLoop audits/re-pins 1/s).</summary>
    public static bool PresentPinnedToCpu4 { get; private set; }

    private static readonly object s_arm9TidLock = new();
    private static readonly System.Collections.Generic.List<int> s_arm9Tids = [];
    private static volatile bool s_hasArm9Threads;
    private static volatile bool s_arm9PinnedBest;
    public static bool Arm9PinnedToBestCore => s_arm9PinnedBest;
    private static long s_nextArm9RepinLogMs;

    // R12: ARM7 (and ARM7 guest threads) share ARM9's physical core (CPU6 on this device) to
    // eliminate cross-core HandOff IPIs/L1-L2 bounce (swMs 2.8-14ms/frame, a9Sync 379-920).
    private static readonly object s_arm7TidLock = new();
    private static readonly System.Collections.Generic.List<int> s_arm7Tids = [];
    private static volatile int s_arm9BestCpu = 6;
    private static volatile bool s_arm7PinnedSameCore;
    public static bool Arm7PinnedSameCore => s_arm7PinnedSameCore;
    private static long s_nextArm7RepinLogMs;
    private static volatile int s_cpu2dTid;
    private static volatile bool s_cpu2dPinnedPrime;
    public static bool Cpu2dPinnedPrime => s_cpu2dPinnedPrime;

    /// <summary>R14/R25: keep mm3-cpu2d off ARM7's core (CPU5) and off ARM9's core.</summary>
    public static bool RetryPinCpu2dToCpu7()
    {
        try
        {
            int tid = s_cpu2dTid;
            if (tid <= 0)
            {
                return false;
            }

            ulong online = OnlineCpuMask();
            if (online == 0)
            {
                online = GetCurrentAffinityMask();
            }

            int primary = PreferredCpu2dCpu();
            int fallback = PreferredPresentCpu();
            int[] candidates = primary != fallback ? [primary, fallback] : [primary];
            ulong primaryMask = 1UL << primary;
            if (sched_getaffinity(tid, (IntPtr)sizeof(ulong), out ulong curMask) == 0 && curMask == primaryMask)
            {
                bool wasAlready = s_cpu2dPinnedPrime;
                s_cpu2dPinnedPrime = true;
                if (!wasAlready)
                {
                    AndroidLog.Info($"cpu2d-repin: mm3-cpu2d tid={tid} pinned to CPU{primary} (prime audit)");
                }
                return true;
            }

            ulong wide = online;
            if (wide != 0)
            {
                sched_setaffinity(tid, (IntPtr)sizeof(ulong), ref wide);
            }

            int pinnedCpu = -1;
            foreach (int cpu in candidates)
            {
                ulong mask = 1UL << cpu;
                if ((mask & online) != 0 && sched_setaffinity(tid, (IntPtr)sizeof(ulong), ref mask) == 0)
                {
                    pinnedCpu = cpu;
                    break;
                }
            }

            bool was = s_cpu2dPinnedPrime;
            s_cpu2dPinnedPrime = pinnedCpu == primary;
            if (pinnedCpu >= 0 && !was && pinnedCpu == primary)
            {
                AndroidLog.Info($"cpu2d-repin: mm3-cpu2d tid={tid} pinned to CPU{pinnedCpu} (prime audit)");
            }

            return s_cpu2dPinnedPrime;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>R13: re-assert every known ARM7 tid (and ARM7 guest threads) on the otherwise-idle
    /// prime core CPU7 (2.96GHz) once per second; ARM9 stays on CPU6, cpu2d CPU5, present/Game CPU4.</summary>
    public static bool RetryPinArm7SameCore()
    {
        try
        {
            int[] tids;
            lock (s_arm7TidLock)
            {
                tids = [.. s_arm7Tids];
            }

            if (tids.Length == 0)
            {
                return false;
            }

            ulong online = OnlineCpuMask();
            if (online == 0)
            {
                online = GetCurrentAffinityMask();
            }

            int cpu = PreferredArm7Cpu();
            ulong mask = 1UL << cpu;
            if ((mask & online) == 0)
            {
                cpu = PreferredPresentCpu();
                mask = 1UL << cpu;
            }

            bool any = false;
            bool all = true;
            var deadTids = new List<int>();
            foreach (int tid in tids)
            {
                if (sched_getaffinity(tid, (IntPtr)sizeof(ulong), out ulong curMask) == 0)
                {
                    if (curMask == mask)
                    {
                        any = true;
                        continue;
                    }
                }
                else if (Marshal.GetLastPInvokeError() == 3) // ESRCH
                {
                    deadTids.Add(tid);
                    continue;
                }

                ulong wide = online;
                if (wide != 0)
                {
                    sched_setaffinity(tid, (IntPtr)sizeof(ulong), ref wide);
                }

                if (sched_setaffinity(tid, (IntPtr)sizeof(ulong), ref mask) == 0)
                {
                    any = true;
                }
                else
                {
                    if (Marshal.GetLastPInvokeError() == 3) // ESRCH
                    {
                        deadTids.Add(tid);
                    }
                    else
                    {
                        all = false;
                    }
                }
            }

            if (deadTids.Count > 0)
            {
                lock (s_arm7TidLock)
                {
                    foreach (int dead in deadTids)
                    {
                        s_arm7Tids.Remove(dead);
                    }
                }
            }

            bool was = s_arm7PinnedSameCore;
            s_arm7PinnedSameCore = any && all;
            if (any && !was)
            {
                long nowMs = Environment.TickCount64;
                if (nowMs >= s_nextArm7RepinLogMs)
                {
                    s_nextArm7RepinLogMs = nowMs + 5000;
                    AndroidLog.Info($"arm7-repin: ARM7 tids=[{string.Join(",", tids)}] pinned to CPU{cpu} (cpu5 audit)");
                }
            }

            return s_arm7PinnedSameCore;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>R11: re-assert every known ARM9 tid on the fastest allowed core (CPU7 then CPU6).
    /// R11's first launch inherited allowed=0x3F (no CPU6/7), so ARM9 fell back to [4,5,6]; a
    /// once-per-second re-pin restores ARM9 exclusivity on CPU6 when the transient mask clears.</summary>
    public static bool RetryPinArm9ToBestCore()
    {
        try
        {
            int[] tids;
            lock (s_arm9TidLock)
            {
                tids = [.. s_arm9Tids];
            }

            if (tids.Length == 0)
            {
                return false;
            }

            ulong online = OnlineCpuMask();
            if (online == 0)
            {
                online = GetCurrentAffinityMask();
            }

            int primaryArm9 = PreferredArm9Cpu();
            int fallbackArm9 = (PrimeCores.Length >= 1 && primaryArm9 != PrimeCores[^1])
                ? PrimeCores[^1]
                : (PerfBigCores.Length > 0 ? PerfBigCores[^1] : 6);
            int[] candidates = primaryArm9 != fallbackArm9 ? [primaryArm9, fallbackArm9] : [primaryArm9];
            ulong primaryMask = 1UL << primaryArm9;
            bool any = false;
            bool all = true;
            int lastBest = 0;
            var deadTids = new List<int>();
            foreach (int tid in tids)
            {
                if (sched_getaffinity(tid, (IntPtr)sizeof(ulong), out ulong curMask) == 0)
                {
                    if (curMask == primaryMask)
                    {
                        any = true;
                        lastBest = primaryArm9;
                        continue;
                    }
                }
                else if (Marshal.GetLastPInvokeError() == 3) // ESRCH
                {
                    deadTids.Add(tid);
                    continue;
                }

                ulong wide = online;
                if (wide != 0)
                {
                    sched_setaffinity(tid, (IntPtr)sizeof(ulong), ref wide);
                }

                bool ok = false;
                int best = 0;
                bool isDead = false;
                foreach (int cpu in candidates)
                {
                    ulong mask = 1UL << cpu;
                    if ((mask & online) == 0)
                    {
                        continue;
                    }

                    if (sched_setaffinity(tid, (IntPtr)sizeof(ulong), ref mask) == 0)
                    {
                        ok = true;
                        best = cpu;
                        break;
                    }

                    if (Marshal.GetLastPInvokeError() == 3) // ESRCH
                    {
                        isDead = true;
                        break;
                    }
                }

                if (isDead)
                {
                    deadTids.Add(tid);
                }
                else if (ok)
                {
                    any = true;
                    lastBest = best;
                }
                else
                {
                    all = false;
                }
            }

            if (deadTids.Count > 0)
            {
                lock (s_arm9TidLock)
                {
                    foreach (int dead in deadTids)
                    {
                        s_arm9Tids.Remove(dead);
                    }
                }
            }

            if (any)
            {
                s_arm9BestCpu = lastBest;
            }

            bool was = s_arm9PinnedBest;
            s_arm9PinnedBest = any && all;
            if (any && !was)
            {
                long nowMs = Environment.TickCount64;
                if (nowMs >= s_nextArm9RepinLogMs)
                {
                    s_nextArm9RepinLogMs = nowMs + 5000;
                    AndroidLog.Info($"arm9-repin: ARM9 tids=[{string.Join(",", tids)}] pinned to CPU{lastBest} (affinity audit)");
                }
            }

            return s_arm9PinnedBest;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>R11: re-widen this (present) thread's mask and pin it to CPU4; fall back to CPU1
    /// if the kernel/cpuset still refuses CPU4. Called once per second by PresentLoop.</summary>
    public static bool RetryPinPresentToCpu4()
    {
        try
        {
            ulong online = OnlineCpuMask();
            if (online == 0)
            {
                online = GetCurrentAffinityMask();
            }

            ulong all = online;
            if (all != 0)
            {
                sched_setaffinity(0, (IntPtr)sizeof(ulong), ref all);
            }

            int presentCpu = PreferredPresentCpu();
            ulong target = 1UL << presentCpu;
            if ((target & online) != 0 && sched_setaffinity(0, (IntPtr)sizeof(ulong), ref target) == 0)
            {
                PresentPinnedToCpu4 = true;
                return true;
            }

            ulong p1 = 1UL << 1;
            if (sched_setaffinity(0, (IntPtr)sizeof(ulong), ref p1) == 0)
            {
                PresentPinnedToCpu4 = false;
            }

            return false;
        }
        catch
        {
            PresentPinnedToCpu4 = false;
            return false;
        }
    }

    /// <summary>
    /// Starts one lowest-priority (nice 19) busy-wait thread per big core. schedutil otherwise leaves
    /// the big cluster at ~800MHz because the latency-bound emulation threads are only ~50% utilized.
    /// The spinner only runs in the idle time of the emulation threads (they have priority -8..-10),
    /// but its utilization is enough to raise the whole CPU4-6 policy to its 2.42GHz ceiling.
    /// </summary>
    public static string StartDvfsBoost()
    {
        if (s_boostRunning)
        {
            return "cpu-boost: already running";
        }

        int[] cores = BigCores.Length > 0 ? BigCores : FindBigCores();
        if (cores.Length == 0)
        {
            return "cpu-boost: no big cores";
        }

        string? overrideSpec = System.Environment.GetEnvironmentVariable("MM3_CPU_BOOST_CPUS");
        if (!string.IsNullOrWhiteSpace(overrideSpec))
        {
            var picked = new List<int>();
            foreach (string part in overrideSpec.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(part.Trim(), out int cpu) && cpu is >= 0 and < 64)
                {
                    picked.Add(cpu);
                }
            }

            if (picked.Count > 0)
            {
                cores = picked.ToArray();
            }
        }

        s_boostRunning = true;
        // Child threads inherit the calling thread's sched affinity. The UI thread often has a narrow
        // inherited mask (e.g. without CPU7), which made a boost thread's pin to CPU7 fail with EINVAL.
        // Temporarily widen this thread's affinity while spawning so children inherit all online CPUs,
        // then restore the caller's original mask.
        ulong originalMask = GetCurrentAffinityMask();
        ulong spawnMask = OnlineCpuMask();
        bool widened = originalMask != 0 && spawnMask != 0 && spawnMask != originalMask &&
                       sched_setaffinity(0, (IntPtr)sizeof(ulong), ref spawnMask) == 0;
        var threads = new List<Thread>();
        string? startError = null;
        foreach (int cpu in cores)
        {
            int targetCpu = cpu;
            bool started = false;
            for (int attempt = 0; attempt < 4 && !started; attempt++)
            {
                var thread = new Thread(() => BoostLoop(targetCpu), 256 * 1024)
                {
                    IsBackground = true,
                    Name = $"mm3-boost{targetCpu}",
                };
                try
                {
                    thread.Start();
                    threads.Add(thread);
                    started = true;
                }
                catch (OutOfMemoryException)
                {
                    try { Thread.Sleep(30 * (attempt + 1)); } catch { }
                }
            }
            if (!started)
            {
                startError = $"cpu-boost: failed to start boost thread for cpu{targetCpu} (transient Thread.Start OOM)";
                break;
            }
        }
        if (widened)
        {
            sched_setaffinity(0, (IntPtr)sizeof(ulong), ref originalMask);
        }

        s_boostThreads = threads.ToArray();
        if (startError is not null)
        {
            s_boostRunning = false;
            return startError;
        }
        return $"cpu-boost: started {threads.Count} thread(s) on [{string.Join(",", cores)}] widened={widened}";
    }

    private static void BoostLoop(int cpu)
    {
        int tid = gettid();
        ulong targetMask = 1UL << cpu;
        int affinityResult = sched_setaffinity(0, (IntPtr)sizeof(ulong), ref targetMask);
        int affinityErrno = Marshal.GetLastPInvokeError();
        sched_getaffinity(0, (IntPtr)sizeof(ulong), out ulong gotMask);
        // Do NOT return when the initial pin fails: MIUI Auto CpuSet may have moved this new thread
        // into g-top1 (CPU7-only) before we ran. Keep running and retry the target pin periodically;
        // a thread in g-top2..4 (allowed 0-7) can still be recovered onto CPU4-6.
        AndroidLog.Info($"cpu-boost: cpu{cpu} initial tid={tid} pin_rc={affinityResult} errno={affinityErrno} got=0x{gotMask:X}");
        // nice 19 is the lowest CFS priority (weight 15 vs 1024/6067), so it only burns idle
        // time when emulation/render threads are blocked, keeping the CPU4-6 cluster at 2.42GHz
        // without stealing CPU from active ARM9/ARM7/present work.
        int nice = 19;
        int priorityResult = setpriority(ProcessPriority, 0, nice);
        AndroidLog.Info($"cpu-boost: cpu{cpu} running tid={tid} setpriority={priorityResult} errno={Marshal.GetLastPInvokeError()} got=0x{gotMask:X}");
        long acc = 1 + cpu;
        int rounds = 0;
        long nextFreqCheckMs = 0;
        long nextRepinLogMs = 0;
        bool needSpin = true;
        int watchCpu = cpu;
        long targetFreqKhz = 2300000;
        try
        {
            string maxRaw = File.ReadAllText($"/sys/devices/system/cpu/cpu{watchCpu}/cpufreq/cpuinfo_max_freq").Trim();
            if (long.TryParse(maxRaw, out long maxKhz) && maxKhz > 0)
            {
                targetFreqKhz = maxKhz * 98 / 100;
            }
        }
        catch
        {
        }

        Microsoft.Win32.SafeHandles.SafeFileHandle? freqHandle = null;
        try
        {
            freqHandle = File.OpenHandle(
                $"/sys/devices/system/cpu/cpu{watchCpu}/cpufreq/scaling_cur_freq",
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite);
        }
        catch
        {
        }

        byte[] freqBuf = new byte[32];
        try
        {
            while (s_boostRunning)
            {
                if (AndroidAdpf.IsArm9SessionActive || !s_hasArm9Threads)
                {
                    Thread.Sleep(50);
                    continue;
                }

                long nowMs = Environment.TickCount64;
                if (nowMs >= nextFreqCheckMs)
                {
                    nextFreqCheckMs = nowMs + 5;
                    bool forcedPrimeSpin = false;
                    if (sched_getaffinity(0, (IntPtr)sizeof(ulong), out ulong curMask) == 0 && (curMask & targetMask) == 0)
                    {
                        if (sched_setaffinity(0, (IntPtr)sizeof(ulong), ref targetMask) != 0)
                        {
                            bool pinnedFallback = false;
                            int arm9Cpu = NTRModern.SystemClock.LastArm9Cpu;
                            foreach (int pCpu in PerfBigCores)
                            {
                                if (pCpu == arm9Cpu)
                                {
                                    continue;
                                }
                                ulong pMask = 1UL << pCpu;
                                if ((curMask & pMask) != 0 && sched_setaffinity(0, (IntPtr)sizeof(ulong), ref pMask) == 0)
                                {
                                    pinnedFallback = true;
                                    break;
                                }
                            }

                            if (!pinnedFallback)
                            {
                                bool arm9OnPrime = PrimeCores.Length > 0
                                                   && Array.IndexOf(PrimeCores, arm9Cpu) >= 0
                                                   && (curMask & (1UL << arm9Cpu)) != 0;
                                if (arm9OnPrime)
                                {
                                    // MIUI Auto CpuSet forced both ARM9 and boost onto the Prime core;
                                    // keep spinning there so the Prime core doesn't sit at 825MHz.
                                    needSpin = true;
                                    forcedPrimeSpin = true;
                                }
                                else
                                {
                                    if (nowMs >= nextRepinLogMs)
                                    {
                                        nextRepinLogMs = nowMs + 5000;
                                        AndroidLog.Info($"cpu-boost: cpu{cpu} evicted off target (got=0x{curMask:X}); sleeping 50ms");
                                    }
                                    needSpin = false;
                                    Thread.Sleep(50);
                                    continue;
                                }
                            }
                        }
                    }

                    if (!forcedPrimeSpin && freqHandle is not null)
                    {
                        try
                        {
                            int n = RandomAccess.Read(freqHandle, freqBuf, 0);
                            long freqKhz = 0;
                            bool anyDigit = false;
                            for (int i = 0; i < n; i++)
                            {
                                byte b = freqBuf[i];
                                if (b >= (byte)'0' && b <= (byte)'9')
                                {
                                    freqKhz = freqKhz * 10 + (b - (byte)'0');
                                    anyDigit = true;
                                }
                                else if (anyDigit)
                                {
                                    break;
                                }
                            }

                            if (anyDigit)
                            {
                                needSpin = freqKhz < targetFreqKhz;
                            }
                        }
                        catch
                        {
                            needSpin = true;
                        }
                    }
                }

                if (!needSpin)
                {
                    Thread.Sleep(2);
                    continue;
                }

                for (int i = 0; i < 1024; i++)
                {
                    acc = acc * 1664525L + 1013904223L;
                }

                s_boostSink = (int)acc;
                if ((++rounds & 0x3F) == 0)
                {
                    int repinRc = sched_setaffinity(0, (IntPtr)sizeof(ulong), ref targetMask);
                    setpriority(ProcessPriority, 0, nice);
                    if (repinRc != 0)
                    {
                        sched_getaffinity(0, (IntPtr)sizeof(ulong), out ulong repinGot);
                        bool keepSpinningOnFallback = false;
                        int arm9Cpu = NTRModern.SystemClock.LastArm9Cpu;
                        if (PrimeCores.Length > 0)
                        {
                            ulong primeMask = 1UL << arm9Cpu;
                            if (Array.IndexOf(PrimeCores, arm9Cpu) >= 0 && (repinGot & primeMask) != 0)
                            {
                                // Only spin on a non-target core if MIUI forced both ARM9 and boost
                                // onto the Prime core (prevents 825MHz Prime stalls).
                                keepSpinningOnFallback = true;
                            }
                        }

                        long errNowMs = Environment.TickCount64;
                        if (errNowMs >= nextRepinLogMs)
                        {
                            nextRepinLogMs = errNowMs + 5000;
                            AndroidLog.Info($"cpu-boost: cpu{cpu} repin tid={tid} pin_rc={repinRc} got=0x{repinGot:X} fb={keepSpinningOnFallback}");
                        }

                        if (!keepSpinningOnFallback)
                        {
                            needSpin = false;
                            Thread.Sleep(50);
                            continue;
                        }
                    }
                    else if (rounds == 64 || (rounds & 0x3FFFF) == 0)
                    {
                        sched_getaffinity(0, (IntPtr)sizeof(ulong), out ulong repinGot);
                        AndroidLog.Info($"cpu-boost: cpu{cpu} repin tid={tid} pin_rc={repinRc} got=0x{repinGot:X}");
                    }
                }
            }
        }
        finally
        {
            freqHandle?.Dispose();
        }
    }

    public static string StopDvfsBoost()
    {
        if (!s_boostRunning)
        {
            return "cpu-boost: not running";
        }

        s_boostRunning = false;
        Thread[]? threads = s_boostThreads;
        s_boostThreads = null;
        if (threads is not null)
        {
            foreach (var thread in threads)
            {
                thread.Join(500);
            }
        }

        return "cpu-boost: stopped";
    }

    /// <summary>把模拟线程钉到大核并提优先级；返回说明文字。</summary>
    public static string Apply(bool raisePriority = true)
    {
        try
        {
            int tid = gettid();
            string selfName = Thread.CurrentThread.Name ?? ReadComm(tid);
            if (Array.IndexOf(EmulationThreadNames, selfName) < 0)
            {
                return $"cpu-affinity: current thread {selfName}#{tid} is not an emulation thread, skipped";
            }

            int[] big = BigCores.Length > 0 ? BigCores : FindBigCores();
            if (big.Length == 0)
            {
                return "cpu-affinity: no big cores detected, skipped";
            }

            ulong online = OnlineCpuMask();
            ulong allowed = GetCurrentAffinityMask();

            bool TrySet(int[] cores, out ulong mask, out ulong target)
            {
                target = 0;
                foreach (int cpu in cores)
                {
                    if (cpu is >= 0 and < 64)
                    {
                        target |= 1UL << cpu;
                    }
                }

                mask = target & online;
                return mask != 0 && sched_setaffinity(0, (IntPtr)sizeof(ulong), ref mask) == 0;
            }

            ulong primeMask = 0;
            foreach (int cpu in PrimeCores)
            {
                if (cpu is >= 0 and < 64)
                {
                    primeMask |= 1UL << cpu;
                }
            }

            if ((selfName == "ARM9" || selfName == "mm3-present" || selfName == "ARM7")
                && System.Environment.GetEnvironmentVariable("MM3_ARM9_CPU6") != "1")
            {
                // The inherited sched mask is often narrow (e.g. 0x3F/0x6F); try widening to all online
                // CPUs before pinning Prime CPU7. The cgroup cpuset, if any, still has the final say.
                // R8: mm3-present previously inherited 0x6F (no CPU7/CPU4) and fell back to a wide
                // mask that competed with ARM9(CPU5)/cpu2d(CPU6); widen first and re-read allowed.
                ulong allOnline = online;
                if (allOnline != 0)
                {
                    sched_setaffinity(0, (IntPtr)sizeof(ulong), ref allOnline);
                    allowed = GetCurrentAffinityMask();
                }
            }

            // allowed 是线程从父线程继承来的临时掩码，可能比进程实际 cpuset 窄（例如 Game 线程
            // 只继承到 0x7F，不含 Prime CPU7）。只有 ARM9 自己无法使用 Prime 时才全局标记 blocked，
            // 避免其它线程的继承掩码把 ARM9 错误降级到 CPU6（2.42GHz）而让 CPU7（2.96GHz）空闲。
            bool primeOnline = primeMask != 0 && (primeMask & online) != 0;
            bool primeAllowedForThisThread = primeMask != 0 && (allowed & primeMask) != 0;
            bool primeAvailable = !s_primeBlocked && primeAllowedForThisThread;
            // A/B/diagnostic knob: keep ARM9 on the Perf big cluster (CPU6) so a low-priority
            // spinner on CPU6 can raise the shared cluster frequency to 2.42GHz.
            bool preferCpu6ForArm9 = Environment.GetEnvironmentVariable("MM3_ARM9_CPU6") == "1";
            // ARM9 是独占模拟核心：只要 Prime 在线就直接尝试扩展 sched affinity 到 CPU7
            // （继承掩码 allowed 常被父线程 pin 窄化，但它不是 cgroup cpuset 限制；
            // 若真的禁止，sched_setaffinity 会失败并走 CPU6 回退 + s_primeBlocked）。
            bool arm9PrimeAvailable = !preferCpu6ForArm9 && !s_primeBlocked && primeOnline;
            if (selfName == "ARM9" && !arm9PrimeAvailable && primeMask != 0)
            {
                s_primeBlocked = true;
            }

            int[]? chosen = null;
            ulong finalMask = 0;
            ulong targetMask = 0;

            if (selfName == "ARM9")
            {
                bool preferPrimeForArm9 = arm9PrimeAvailable && (PrimeCores.Length >= 2 || AndroidAdpf.IsArm9SessionActive);
                if (preferPrimeForArm9)
                {
                    int[] primePreferred = [PreferredArm9Cpu()];
                    if (TrySet(primePreferred, out finalMask, out targetMask))
                    {
                        chosen = primePreferred;
                        s_arm9ClaimedPrime = true;
                    }
                    else if (PrimeCores.Length > 1 && TrySet(PrimeCores, out finalMask, out targetMask))
                    {
                        chosen = PrimeCores;
                        s_arm9ClaimedPrime = true;
                    }
                    else
                    {
                        s_primeBlocked = true;
                    }
                }

                if (chosen is null && PerfBigCores.Length > 0)
                {
                    // R9: ARM9 has top priority for the fastest core. If CPU7 is not usable
                    // (commonly allowed=0x7F), it takes CPU6 (2.42GHz) -- NOT CPU5 while present
                    // or cpu2d hold CPU7/CPU6. cpu2d moves to CPU5, present/ARM7/Game to CPU4.
                    int[] preferred = [PerfBigCores[^1]];
                    if (TrySet(preferred, out finalMask, out targetMask))
                    {
                        chosen = preferred;
                    }
                    else if (arm9PrimeAvailable && TrySet(PrimeCores, out finalMask, out targetMask))
                    {
                        chosen = PrimeCores;
                        s_arm9ClaimedPrime = true;
                    }
                    else
                    {
                        // R11: if CPU7/CPU6 are transiently excluded (allowed=0x3F), at least get
                        // CPU5 exclusively instead of sharing [4,5,6]; the 1s audit moves it to
                        // CPU6 as soon as the mask clears.
                        int[] second = PerfBigCores.Length > 1 ? [PerfBigCores[^2]] : [PerfBigCores[^1]];
                        if (TrySet(second, out finalMask, out targetMask))
                        {
                            chosen = second;
                        }
                        else if (TrySet(PerfBigCores, out finalMask, out targetMask))
                        {
                            chosen = PerfBigCores;
                        }
                    }
                }
            }
            else if (System.Environment.GetEnvironmentVariable("MM3_SIDE_CPU6") == "1"
                     && (selfName is "ARM7" or "mm3-cpu2d")
                     && PerfBigCores.Length > 0)
            {
                // Side threads (ARM7 / CPU2D) on the mostly-idle PerfBigCores[^1] (CPU6),
                // leaving the shared [4,5] pair for mm3-present + Game only.
                int[] side = [PerfBigCores[^1]];
                if (TrySet(side, out finalMask, out targetMask))
                {
                    chosen = side;
                }
            }
            else if (selfName == "mm3-cpu2d" && PerfBigCores.Length > 1)
            {
                s_cpu2dTid = tid;
                int primary = PreferredCpu2dCpu();
                int fallback = PreferredPresentCpu();
                int[] candidates = primary != fallback ? [primary, fallback] : [primary];
                foreach (int cpu in candidates)
                {
                    int[] single = [cpu];
                    if (TrySet(single, out finalMask, out targetMask))
                    {
                        chosen = single;
                        s_cpu2dPinnedPrime = cpu == primary;
                        break;
                    }
                }
            }
            else if (System.Environment.GetEnvironmentVariable("MM3_SPLIT_PRESENT_GAME") == "1"
                     && PerfBigCores.Length > 1
                     && (selfName is "Game" or "mm3-present"))
            {
                int presentCpu = PreferredPresentCpu();
                if (selfName == "mm3-present")
                {
                    int[] p4 = [presentCpu];
                    if (TrySet(p4, out finalMask, out targetMask))
                    {
                        chosen = p4;
                        PresentPinnedToCpu4 = true;
                    }
                    else
                    {
                        for (int attempt = 0; attempt < 5 && chosen is null; attempt++)
                        {
                            ulong wide = OnlineCpuMask();
                            if (wide != 0)
                            {
                                sched_setaffinity(0, (IntPtr)sizeof(ulong), ref wide);
                            }
                            System.Threading.Thread.Sleep(2);
                            if (TrySet(p4, out finalMask, out targetMask))
                            {
                                chosen = p4;
                                PresentPinnedToCpu4 = true;
                            }
                        }

                        if (chosen is null)
                        {
                            int[] p1 = [1];
                            if (TrySet(p1, out finalMask, out targetMask))
                            {
                                chosen = p1;
                            }
                            PresentPinnedToCpu4 = false;
                        }
                    }
                }
                else
                {
                    int[] g4 = [presentCpu];
                    if (TrySet(g4, out finalMask, out targetMask))
                    {
                        chosen = g4;
                    }
                }
            }
            else if (selfName == "ARM7" && PerfBigCores.Length > 0)
            {
                int[] a5 = [PreferredArm7Cpu()];
                if (TrySet(a5, out finalMask, out targetMask))
                {
                    chosen = a5;
                }
                else
                {
                    int[] a4 = [PreferredPresentCpu()];
                    if (TrySet(a4, out finalMask, out targetMask))
                    {
                        chosen = a4;
                    }
                }
            }
            else
            {
                if (PerfBigCores.Length > 1)
                {
                    int[] isolated = PerfBigCores[..^1];
                    if (TrySet(isolated, out finalMask, out targetMask))
                    {
                        chosen = isolated;
                    }
                }

                if (chosen is null && PerfBigCores.Length > 0 && TrySet(PerfBigCores, out finalMask, out targetMask))
                {
                    chosen = PerfBigCores;
                }
            }

            if (chosen is null && TrySet(big, out finalMask, out targetMask))
            {
                chosen = big;
            }

            if (chosen is null)
            {
                if (selfName == "ARM9")
                {
                    // R11: even a failed ARM9 (e.g. transient inherited allowed=0xF little-only)
                    // must be registered so the 1s audit can move it to CPU7/CPU6 once possible.
                    lock (s_arm9TidLock)
                    {
                        if (!s_arm9Tids.Contains(tid))
                        {
                            s_arm9Tids.Add(tid);
                            if (s_arm9Tids.Count > 8)
                            {
                                s_arm9Tids.RemoveAt(0);
                            }
                        }
                    }

                    s_hasArm9Threads = true;
                    s_arm9PinnedBest = false;
                }
                else if (selfName == "ARM7")
                {
                    // R12: register failed ARM7 tids too so the same-core audit can move them
                    // onto ARM9's core (CPU6) as soon as the transient mask allows.
                    lock (s_arm7TidLock)
                    {
                        if (!s_arm7Tids.Contains(tid))
                        {
                            s_arm7Tids.Add(tid);
                            if (s_arm7Tids.Count > 16)
                            {
                                s_arm7Tids.RemoveAt(0);
                            }
                        }
                    }

                    s_arm7PinnedSameCore = false;
                }

                return $"cpu-affinity: [{string.Join(",", big)}] {selfName}#{tid} FAILED target=0x{targetMask:X} online=0x{online:X} allowed=0x{allowed:X} errno={Marshal.GetLastPInvokeError()}";
            }

            if (selfName == "ARM9")
            {
                lock (s_arm9TidLock)
                {
                    if (!s_arm9Tids.Contains(tid))
                    {
                        s_arm9Tids.Add(tid);
                        if (s_arm9Tids.Count > 8)
                        {
                            s_arm9Tids.RemoveAt(0);
                        }
                    }
                }

                s_hasArm9Threads = true;
                s_arm9PinnedBest = chosen is { Length: 1 } && (chosen[0] == 6 || chosen[0] == 7);
                if (s_arm9PinnedBest)
                {
                    s_arm9BestCpu = chosen![0];
                }
            }
            else if (selfName == "ARM7")
            {
                lock (s_arm7TidLock)
                {
                    if (!s_arm7Tids.Contains(tid))
                    {
                        s_arm7Tids.Add(tid);
                        if (s_arm7Tids.Count > 16)
                        {
                            s_arm7Tids.RemoveAt(0);
                        }
                    }
                }

                s_arm7PinnedSameCore = chosen is { Length: 1 } && chosen[0] == (PerfBigCores.Length > 1 ? PerfBigCores[1] : 4);
            }

            int prioRc = raisePriority ? setpriority(ProcessPriority, tid, -8) : 0;

            // 只给调用线程自身（tid=0）设置，避免重复重设其他线程 / 覆盖 mm3-cpu2d。
            BigCores = big;
            Applied = true;
            return $"cpu-affinity: [{string.Join(",", chosen)}] <- {selfName}#{tid} tid={tid} prio={prioRc} target=0x{targetMask:X} online=0x{online:X} allowed=0x{allowed:X} final=0x{finalMask:X}";
        }
        catch (Exception e)
        {
            return $"cpu-affinity: failed ({e.GetType().Name}: {e.Message})";
        }
    }

    /// <summary>解除绑定（把所有核都允许），用于 A/B 对照。</summary>
    public static string Clear()
    {
        try
        {
            ulong mask = 0;
            for (int cpu = 0; cpu < 32; cpu++)
            {
                if (File.Exists($"/sys/devices/system/cpu/cpu{cpu}"))
                {
                    mask |= 1UL << cpu;
                }
            }

            var touched = new List<string>();
            foreach (string dir in Directory.GetDirectories("/proc/self/task"))
            {
                string name;
                try
                {
                    name = File.ReadAllText(Path.Combine(dir, "comm")).Trim();
                }
                catch
                {
                    continue;
                }

                if (Array.IndexOf(EmulationThreadNames, name) < 0 || !int.TryParse(Path.GetFileName(dir), out int tid))
                {
                    continue;
                }

                if (sched_setaffinity(tid, (IntPtr)sizeof(ulong), ref mask) == 0)
                {
                    setpriority(ProcessPriority, tid, 0);
                    touched.Add($"{name}#{tid}");
                }
            }

            return touched.Count == 0 ? "cpu-affinity: cleared (no thread touched)" : $"cpu-affinity: cleared {string.Join(" ", touched)}";
        }
        catch (Exception e)
        {
            return $"cpu-affinity: clear failed ({e.Message})";
        }
    }
    /// <summary>Populates <see cref="PrimeCores"/> / <see cref="PerfBigCores"/> if not yet detected and returns the Prime core count.</summary>
    public static int EnsureTopology()
    {
        if (PrimeCores.Length == 0 && PerfBigCores.Length == 0)
        {
            _ = FindBigCores();
        }
        return PrimeCores.Length;
    }

    /// <summary>按 <c>cpu_capacity</c> 找性能核；读不到就退回"最大频率 ≥ 85% 最高频"的判断。</summary>
    private static int[] FindBigCores()
    {
        var capacities = new List<(int Cpu, long Capacity)>();
        for (int cpu = 0; cpu < 32; cpu++)
        {
            string path = $"/sys/devices/system/cpu/cpu{cpu}/cpu_capacity";
            if (!File.Exists(path))
            {
                break;
            }

            if (long.TryParse(File.ReadAllText(path).Trim(), out long capacity))
            {
                capacities.Add((cpu, capacity));
            }
        }

        if (capacities.Count == 0 || capacities.Max(c => c.Capacity) == capacities.Min(c => c.Capacity))
        {
            capacities.Clear();
            // 老内核或无区分的 cpu_capacity：用最大频率代替。
            for (int cpu = 0; cpu < 32; cpu++)
            {
                string path = $"/sys/devices/system/cpu/cpu{cpu}/cpufreq/cpuinfo_max_freq";
                if (!File.Exists(path))
                {
                    break;
                }

                if (long.TryParse(File.ReadAllText(path).Trim(), out long freq))
                {
                    capacities.Add((cpu, freq));
                }
            }
        }

        if (capacities.Count == 0)
        {
            return [];
        }

        long best = capacities.Max(c => c.Capacity);
        if (best <= 0)
        {
            return [];
        }

        // 取"至少达到最强核 80% 容量"的核：SD860 上正好是 4 个 A76（2.96G 与 3×2.42G），排除 4 个 A55；
        // 若是 2+6 架构（如 8 Elite，Prime=6,7），80% 阈值只匹配 2 个 Prime，此时放宽到 60%（或取前 6 核）以纳入 Perf 核。
        int[] big = capacities.Where(c => c.Capacity * 100 >= best * 80).Select(c => c.Cpu).ToArray();
        if (big.Length < 4 && capacities.Count >= 6)
        {
            big = capacities.Where(c => c.Capacity * 100 >= best * 60).Select(c => c.Cpu).ToArray();
            if (big.Length < 4)
            {
                big = capacities.OrderByDescending(c => c.Capacity).Take(6).Select(c => c.Cpu).OrderBy(c => c).ToArray();
            }
        }
        BigCores = big;

        long maxFreq = 0;
        var bigFreqs = new List<(int Cpu, long Freq)>(big.Length);
        foreach (int cpu in big)
        {
            long freq = 0;
            string freqPath = $"/sys/devices/system/cpu/cpu{cpu}/cpufreq/cpuinfo_max_freq";
            if (File.Exists(freqPath))
            {
                long.TryParse(File.ReadAllText(freqPath).Trim(), out freq);
            }

            bigFreqs.Add((cpu, freq));
            if (freq > maxFreq)
            {
                maxFreq = freq;
            }
        }

        if (maxFreq > 0)
        {
            int[] prime = bigFreqs.Where(c => c.Freq == maxFreq).Select(c => c.Cpu).ToArray();
            int[] perf = bigFreqs.Where(c => c.Freq < maxFreq).Select(c => c.Cpu).ToArray();
            if (prime.Length > 0 && perf.Length > 0)
            {
                PrimeCores = prime;
                PerfBigCores = perf;
            }
        }

        return big;
    }

    private static int PreferredArm9Cpu()
    {
        if (Environment.GetEnvironmentVariable("MM3_ARM9_CPU6") == "1" && PerfBigCores.Length > 0)
        {
            return PerfBigCores[^1];
        }
        if (PrimeCores.Length >= 2 || (PrimeCores.Length == 1 && AndroidAdpf.IsArm9SessionActive))
        {
            return PrimeCores[^1];
        }
        if (PerfBigCores.Length > 0)
        {
            return PerfBigCores[^1];
        }
        return 6;
    }

    private static int PreferredArm7Cpu()
    {
        if (PrimeCores.Length >= 2 && PerfBigCores.Length >= 2)
        {
            return PerfBigCores[^1];
        }
        if (PerfBigCores.Length >= 2)
        {
            return PerfBigCores[1];
        }
        return 4;
    }

    private static int PreferredPresentCpu()
    {
        if (PrimeCores.Length >= 2 && PerfBigCores.Length >= 2)
        {
            return PerfBigCores[^2];
        }
        if (PerfBigCores.Length >= 1)
        {
            return PerfBigCores[0];
        }
        return 4;
    }

    private static int PreferredCpu2dCpu()
    {
        if (PrimeCores.Length >= 2)
        {
            return PrimeCores[0];
        }
        if (PerfBigCores.Length >= 2)
        {
            return PerfBigCores[1];
        }
        if (PerfBigCores.Length > 0)
        {
            return PerfBigCores[0];
        }
        if (PrimeCores.Length >= 1)
        {
            return PrimeCores[0];
        }
        return 4;
    }

    /// <summary>
    /// 把指定名字的线程(这里是 CPU 2D 合成线程 "mm3-cpu2d")钉到小核(非大核)。
    /// 模拟线程已经钉在大核 4~7；合成线程默认亲和性包含大核，会和模拟抢核。
    /// 小核 1.78GHz 慢一些，但合成是"有富余才算"的后台活，让出大核给模拟更划算。
    /// </summary>
    public static string PinThreadToSmallCores(string threadName)
    {
        try
        {
            // 按最大频率直接认小核：SD860 是 1.78GHz x4 + 2.42/2.96GHz x4。
            // (不用 BigCores/FindBigCores：它的 cpu_capacity 分支在本机拿不到值，可能把 8 核都判成"大核"。)
            var freqs = new List<(int Cpu, long Freq)>();
            for (int cpu = 0; cpu < 8; cpu++)
            {
                string path = $"/sys/devices/system/cpu/cpu{cpu}/cpufreq/cpuinfo_max_freq";
                if (File.Exists(path) && long.TryParse(File.ReadAllText(path).Trim(), out long freq))
                {
                    freqs.Add((cpu, freq));
                }
            }

            long bestFreq = freqs.Count > 0 ? freqs.Max(f => f.Freq) : 0;
            ulong smallMask = 0;
            foreach (var (cpu, freq) in freqs)
            {
                if (bestFreq > 0 && freq * 100 < bestFreq * 80)
                {
                    smallMask |= 1UL << cpu;
                }
            }

            if (smallMask == 0)
            {
                return "cpu-affinity(cpu2d): no small cores, skipped";
            }

            int tid = gettid();
            string selfName = Thread.CurrentThread.Name ?? ReadComm(tid);
            if (selfName != threadName)
            {
                return $"cpu-affinity(cpu2d): current thread {selfName}#{tid} != {threadName}, skipped";
            }

            ulong online = OnlineCpuMask();
            ulong allowed = GetCurrentAffinityMask();
            // 同上：allowed 可能是父线程继承来的临时掩码，不能用来收窄目标；只用在线核求交。
            ulong mask = smallMask & online;

            string diag = $"tid={tid} target=0x{smallMask:X} online=0x{online:X} allowed=0x{allowed:X} final=0x{mask:X}";
            if (mask == 0)
            {
                return $"cpu-affinity(cpu2d): {threadName}#{tid} empty small mask {diag}";
            }

            if (sched_setaffinity(0, (IntPtr)sizeof(ulong), ref mask) != 0)
            {
                return $"cpu-affinity(cpu2d): small <- {threadName}#{tid} FAILED {diag} errno={Marshal.GetLastPInvokeError()}";
            }

            return $"cpu-affinity(cpu2d): small <- {threadName}#{tid} {diag}";
        }
        catch (Exception e)
        {
            return $"cpu-affinity(cpu2d): failed ({e.GetType().Name}: {e.Message})";
        }
    }
}
