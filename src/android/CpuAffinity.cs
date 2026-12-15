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
    private static extern int setpriority(int which, int who, int prio);

    private const int ProcessPriority = 0;

    /// <summary>要找的线程名（与 <c>/proc/self/task/&lt;tid&gt;/comm</c> 里的一致）。</summary>
    private static readonly string[] EmulationThreadNames = ["Game", "ARM9", "ARM7"];

    /// <summary>是否已经成功绑定过一次（避免反复扫描 /proc）。</summary>
    public static bool Applied { get; private set; }

    /// <summary>大核列表（cpu 编号），供日志/诊断用。</summary>
    public static int[] BigCores { get; private set; } = [];

    /// <summary>把模拟线程钉到大核并提优先级；返回说明文字。</summary>
    public static string Apply(bool raisePriority = true)
    {
        try
        {
            int[] big = BigCores.Length > 0 ? BigCores : FindBigCores();
            if (big.Length == 0)
            {
                return "cpu-affinity: no big cores detected, skipped";
            }

            ulong mask = 0;
            foreach (int cpu in big)
            {
                if (cpu is >= 0 and < 64)
                {
                    mask |= 1UL << cpu;
                }
            }

            if (mask == 0)
            {
                return "cpu-affinity: empty mask, skipped";
            }

            var touched = new List<string>();
            string[] tasks = Directory.GetDirectories("/proc/self/task");
            foreach (string dir in tasks)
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

                if (Array.IndexOf(EmulationThreadNames, name) < 0)
                {
                    continue;
                }

                if (!int.TryParse(Path.GetFileName(dir), out int tid))
                {
                    continue;
                }

                if (sched_setaffinity(tid, (IntPtr)sizeof(ulong), ref mask) != 0)
                {
                    touched.Add($"{name}#{tid}:err{Marshal.GetLastPInvokeError()}");
                    continue;
                }

                if (raisePriority)
                {
                    // -8 ≈ ANDROID_PRIORITY_DISPLAY：让调度器更愿意把它留在大核上。
                    setpriority(ProcessPriority, tid, -8);
                }

                touched.Add($"{name}#{tid}");
            }

            Applied = touched.Count > 0;
            return touched.Count == 0
                ? $"cpu-affinity: big cores [{string.Join(",", big)}] but no emulation thread found yet"
                : $"cpu-affinity: [{string.Join(",", big)}] <- {string.Join(" ", touched)}";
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

        if (capacities.Count == 0)
        {
            // 老内核没有 cpu_capacity：用最大频率代替。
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

                if (name != threadName || !int.TryParse(Path.GetFileName(dir), out int tid))
                {
                    continue;
                }

                if (sched_setaffinity(tid, (IntPtr)sizeof(ulong), ref smallMask) != 0)
                {
                    touched.Add($"{name}#{tid}:err{Marshal.GetLastPInvokeError()}");
                    continue;
                }

                touched.Add($"{name}#{tid}");
            }

            return touched.Count == 0
                ? $"cpu-affinity(cpu2d): no thread named {threadName}"
                : $"cpu-affinity(cpu2d): small <- {string.Join(" ", touched)}";
        }
        catch (Exception e)
        {
            return $"cpu-affinity(cpu2d): failed ({e.GetType().Name}: {e.Message})";
        }
    }
}
