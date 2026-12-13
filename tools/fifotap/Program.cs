using System.Globalization;
using System.Text;

namespace FifoTap;

/// <summary>
/// MM3 无线 IPC FIFO 抓包分析器。
/// <para>
/// 输入是安卓端 <c>--es fifotap start</c> 录出来的 CSV（<c>t_ms,direction,word_hex</c>，方向 1=ARM9→ARM7、
/// 2=ARM7→ARM9）。输出一份结构化报告：方向分布、唯一 word、高频字、到达间隔直方图、突发分组、周期性，
/// 以及"看起来像握手/心跳/帧同步"的候选序列。
/// </para>
/// <para>
/// 有了它，M1 抓回真实联机流量后不需要人工盯几千行 CSV：先看方向分布判断有没有双向交互，
/// 再看唯一 word 数判断协议面宽度，再看间隔直方图判断有没有固定节拍（无线帧同步的特征）。
/// </para>
/// </summary>
internal static class Program
{
    private sealed record Entry(long T, int Direction, uint Word);

    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine("usage: fifotap <capture.csv> [--json out.json]");
            return 1;
        }

        string path = args[0];
        if (!File.Exists(path))
        {
            Console.WriteLine($"no such file: {path}");
            return 2;
        }

        var entries = new List<Entry>();
        foreach (string line in File.ReadLines(path))
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            string[] parts = line.Split(',');
            if (parts.Length < 3 ||
                !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long t) ||
                !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int dir) ||
                !uint.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint word))
            {
                continue;
            }

            entries.Add(new Entry(t, dir, word));
        }

        if (entries.Count == 0)
        {
            Console.WriteLine("no entries parsed");
            return 3;
        }

        var report = new StringBuilder();
        report.AppendLine($"# capture: {Path.GetFileName(path)}");
        report.AppendLine($"entries      : {entries.Count}");
        long span = entries[^1].T - entries[0].T;
        report.AppendLine($"time span    : {span} ms ({(span > 0 ? entries.Count / (span / 1000.0) : 0):F1} words/s)");
        report.AppendLine();

        // 方向分布：单向 = 只有固件在自言自语；双向才可能是真正的对战握手。
        var byDirection = entries.GroupBy(e => e.Direction).OrderBy(g => g.Key).ToList();
        report.AppendLine("## direction");
        foreach (var group in byDirection)
        {
            report.AppendLine($"  {(group.Key == 1 ? "ARM9→ARM7" : "ARM7→ARM9")}: {group.Count()}");
        }

        report.AppendLine();

        // 唯一字与高频字：协议面宽度。
        var wordCounts = entries.GroupBy(e => e.Word).OrderByDescending(g => g.Count()).ToList();
        report.AppendLine($"## words ({wordCounts.Count} unique)");
        foreach (var group in wordCounts.Take(16))
        {
            report.AppendLine($"  0x{group.Key:X8} x{group.Count()}");
        }

        if (wordCounts.Count > 16)
        {
            report.AppendLine($"  … {wordCounts.Count - 16} more");
        }

        report.AppendLine();

        // 到达间隔直方图：固定节拍 = 无线帧/心跳；随机 = 事件驱动。
        var gaps = new List<long>();
        for (int i = 1; i < entries.Count; i++)
        {
            long gap = entries[i].T - entries[i - 1].T;
            if (gap >= 0)
            {
                gaps.Add(gap);
            }
        }

        if (gaps.Count > 0)
        {
            var buckets = gaps.GroupBy(g => g switch
            {
                <= 1 => "0-1ms",
                <= 4 => "2-4ms",
                <= 8 => "5-8ms",
                <= 16 => "9-16ms",
                <= 33 => "17-33ms",
                <= 100 => "34-100ms",
                _ => ">100ms",
            }).ToDictionary(g => g.Key, g => g.Count());

            report.AppendLine("## inter-word gap");
            foreach (string bucket in new[] { "0-1ms", "2-4ms", "5-8ms", "9-16ms", "17-33ms", "34-100ms", ">100ms" })
            {
                if (buckets.TryGetValue(bucket, out int count))
                {
                    report.AppendLine($"  {bucket,-10} {count}");
                }
            }

            report.AppendLine($"  median {Median(gaps)} ms");
            report.AppendLine();
        }

        // 连续重复同一 word 的"突发"：固件轮询/状态刷新的典型形态。
        report.AppendLine("## bursts (runs of the same word)");
        int runs = 0;
        int longest = 0;
        for (int i = 0; i < entries.Count;)
        {
            int j = i;
            while (j + 1 < entries.Count && entries[j + 1].Word == entries[i].Word)
            {
                j++;
            }

            int length = j - i + 1;
            if (length >= 3)
            {
                runs++;
                longest = Math.Max(longest, length);
                if (runs <= 8)
                {
                    report.AppendLine($"  0x{entries[i].Word:X8} x{length} (t={entries[i].T}ms, dir={entries[i].Direction})");
                }
            }

            i = j + 1;
        }

        report.AppendLine($"  total runs>=3: {runs}, longest: {longest}");
        report.AppendLine();

        // 周期检测：对高频 word 求相邻出现间隔的众数，判断是否固定节拍。
        report.AppendLine("## periodicity (top words)");
        foreach (var group in wordCounts.Take(6))
        {
            var times = group.Select(e => e.T).ToList();
            if (times.Count < 4)
            {
                continue;
            }

            var deltas = new List<long>();
            for (int i = 1; i < times.Count; i++)
            {
                deltas.Add(times[i] - times[i - 1]);
            }

            long mode = deltas.GroupBy(d => d).OrderByDescending(g => g.Count()).First().Key;
            double consistency = deltas.Count(d => d == mode) * 100.0 / deltas.Count;
            report.AppendLine($"  0x{group.Key:X8}: every ~{mode}ms ({consistency:F0}% of {deltas.Count} gaps), n={times.Count}");
        }

        report.AppendLine();

        // 首尾样本：人工核对协议头用。
        report.AppendLine("## first 12 entries");
        foreach (var entry in entries.Take(12))
        {
            report.AppendLine($"  t={entry.T,6} dir={entry.Direction} 0x{entry.Word:X8}");
        }

        report.AppendLine();
        report.AppendLine("## last 6 entries");
        foreach (var entry in entries.Skip(Math.Max(0, entries.Count - 6)))
        {
            report.AppendLine($"  t={entry.T,6} dir={entry.Direction} 0x{entry.Word:X8}");
        }

        Console.WriteLine(report.ToString());

        int jsonIndex = Array.IndexOf(args, "--json");
        if (jsonIndex > 0 && jsonIndex + 1 < args.Length)
        {
            var json = new StringBuilder();
            json.Append("{\"entries\":[");
            for (int i = 0; i < entries.Count; i++)
            {
                if (i > 0)
                {
                    json.Append(',');
                }

                json.Append($"{{\"t\":{entries[i].T},\"dir\":{entries[i].Direction},\"w\":{entries[i].Word}}}");
            }

            json.Append("]}\n");
            File.WriteAllText(args[jsonIndex + 1], json.ToString());
            Console.WriteLine($"json written: {args[jsonIndex + 1]} ({entries.Count} entries)");
        }

        return 0;
    }

    private static long Median(List<long> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[sorted.Count / 2];
    }
}
