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

    private static ulong OnlineCpuMask()
    {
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

            return mask != 0 ? mask : GetCurrentAffinityMask();
        }
        catch
        {
            return GetCurrentAffinityMask();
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

            // 若 cpuset/温控已把 Prime 核心从当前进程允许掩码中移除，提前标记 s_primeBlocked，
            // 避免先启动的 mm3-cpu2d 抢占 PerfBigCores[^1]（[6]）与随后回退到 [6] 的 ARM9 争抢同一核。
            bool primeAvailable = !s_primeBlocked && primeMask != 0 && (allowed & primeMask) != 0;
            if (!primeAvailable && primeMask != 0)
            {
                s_primeBlocked = true;
            }

            int[]? chosen = null;
            ulong finalMask = 0;
            ulong targetMask = 0;

            if (selfName == "ARM9")
            {
                if (primeAvailable)
                {
                    if (TrySet(PrimeCores, out finalMask, out targetMask))
                    {
                        chosen = PrimeCores;
                    }
                    else
                    {
                        s_primeBlocked = true;
                    }
                }

                if (chosen is null && PerfBigCores.Length > 0)
                {
                    int[] topPerf = [PerfBigCores[^1]];
                    if (TrySet(topPerf, out finalMask, out targetMask))
                    {
                        chosen = topPerf;
                    }
                    else if (TrySet(PerfBigCores, out finalMask, out targetMask))
                    {
                        chosen = PerfBigCores;
                    }
                }
            }
            else if (selfName == "mm3-cpu2d" && primeAvailable && PerfBigCores.Length > 1)
            {
                // Prime 核心 [7] 正常可用时，PerfBigCores[^1]（[6]）处于空闲状态；专供 mm3-cpu2d 使用，避免与 [4,5] 上的 ARM7/mm3-present 抢核。
                int[] dedicated = [PerfBigCores[^1]];
                if (TrySet(dedicated, out finalMask, out targetMask))
                {
                    chosen = dedicated;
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
                return $"cpu-affinity: [{string.Join(",", big)}] {selfName}#{tid} FAILED target=0x{targetMask:X} online=0x{online:X} allowed=0x{allowed:X} errno={Marshal.GetLastPInvokeError()}";
            }

            if (raisePriority)
            {
                // -8 ≈ ANDROID_PRIORITY_DISPLAY：让调度器更愿意把它留在大核上。
                setpriority(ProcessPriority, tid, -8);
            }

            // 只给调用线程自身（tid=0）设置，避免重复重设其他线程 / 覆盖 mm3-cpu2d。
            BigCores = big;
            Applied = true;
            return $"cpu-affinity: [{string.Join(",", chosen)}] <- {selfName}#{tid} tid={tid} target=0x{targetMask:X} online=0x{online:X} allowed=0x{allowed:X} final=0x{finalMask:X}";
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

        // 取"至少达到最强核 80% 容量"的核：SD860 上正好是 4 个 A76（2.96G 与 3×2.42G），排除 4 个 A55。
        int[] big = capacities.Where(c => c.Capacity * 100 >= best * 80).Select(c => c.Cpu).ToArray();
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
