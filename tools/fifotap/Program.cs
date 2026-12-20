using System.Diagnostics;
using System.Globalization;
using NTRModern.Wireless;

namespace FifoTap;

/// <summary>
/// MM3 无线 IPC FIFO 抓包分析器 + 回放器。
/// <para>
/// 分析：输入安卓端 --es fifotap 录出的 CSV（t_ms,direction,word_hex），输出方向分布、唯一 word、
/// 到达间隔直方图、突发、周期性等结构化报告。
/// 回放：把抓包里的 word 按原顺序通过真实的 UdpWirelessLink 发给对端（tools/wanpeer），
/// 校验对端收到的顺序与数量——用真实流量形态验证传输层，而不是只有合成序号包。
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
            Console.WriteLine("       fifotap replay <capture.csv> <hostIp> <port> <room> [--direction 1|2]");
            return 1;
        }

        if (args[0].Equals("replay", StringComparison.OrdinalIgnoreCase))
        {
            return Replay(args);
        }

        return Analyze(args);
    }

    // ------------------------------------------------------------------ analyze

    private static int Analyze(string[] args)
    {
        string path = args[0];
        List<Entry> entries = Load(path, out int skipped);
        if (entries.Count == 0)
        {
            Console.WriteLine($"no entries parsed (skipped {skipped})");
            return 3;
        }

        var report = new System.Text.StringBuilder();
        report.AppendLine($"# capture: {Path.GetFileName(path)}");
        report.AppendLine($"entries      : {entries.Count} (skipped {skipped})");
        long span = entries[^1].T - entries[0].T;
        report.AppendLine($"time span    : {span} ms ({(span > 0 ? entries.Count / (span / 1000.0) : 0):F1} words/s)");
        report.AppendLine();

        var byDirection = entries.GroupBy(e => e.Direction).OrderBy(g => g.Key).ToList();
        report.AppendLine("## direction");
        foreach (var group in byDirection)
        {
            report.AppendLine($"  {(group.Key == 1 ? "ARM9→ARM7" : "ARM7→ARM9")}: {group.Count()}");
        }

        report.AppendLine();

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
        report.AppendLine("## first 12 entries");
        foreach (var entry in entries.Take(12))
        {
            report.AppendLine($"  t={entry.T,6} dir={entry.Direction} 0x{entry.Word:X8}");
        }

        Console.WriteLine(report.ToString());

        int jsonIndex = Array.IndexOf(args, "--json");
        if (jsonIndex > 0 && jsonIndex + 1 < args.Length)
        {
            var json = new System.Text.StringBuilder();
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

    // ------------------------------------------------------------------ replay

    /// <summary>
    /// 把抓包里的 word 按原顺序通过真实 UDP 链路发给对端，校验对端收到的顺序与数量。
    /// 对端用 tools/wanpeer（它会把 0xC02400xx 原样回显），所以回显流也能顺便验证反向链路。
    /// </summary>
    private static int Replay(string[] args)
    {
        if (args.Length < 5)
        {
            Console.WriteLine("usage: fifotap replay <capture.csv> <hostIp> <port> <room> [--direction 1|2]");
            return 1;
        }

        string path = args[1];
        string hostIp = args[2];
        int port = int.Parse(args[3]);
        string room = args[4];
        int direction = 2;
        int directionIndex = Array.IndexOf(args, "--direction");
        if (directionIndex > 0 && directionIndex + 1 < args.Length)
        {
            direction = int.Parse(args[directionIndex + 1]);
        }

        List<Entry> all = Load(path, out _);
        List<uint> stream = [.. all.Where(e => e.Direction == direction).Select(e => e.Word)];
        if (stream.Count == 0)
        {
            Console.WriteLine($"capture has no direction={direction} words");
            return 3;
        }

        using var link = new UdpWirelessLink();
        var received = new List<uint>();
        link.WordReceived += word =>
        {
            lock (received)
            {
                received.Add(word);
            }
        };

        if (!link.Start(hostIp, port, room, isHost: false, out string? error))
        {
            Console.WriteLine($"link start failed: {error}");
            return 2;
        }

        var connectClock = Stopwatch.StartNew();
        while (!link.Connected && connectClock.Elapsed.TotalSeconds < 10)
        {
            Thread.Sleep(20);
        }

        if (!link.Connected)
        {
            Console.WriteLine("handshake timeout (is tools/wanpeer running?)");
            return 4;
        }

        Console.WriteLine($"replaying {stream.Count} words (direction={direction}) to {hostIp}:{port}…");

        // 按抓包里的相对时间回放，保持真实节拍；超过 2 秒的相对间隔压到 50ms，避免拖太久。
        var sendClock = Stopwatch.StartNew();
        long previousT = all.First(e => e.Direction == direction).T;
        foreach (Entry entry in all.Where(e => e.Direction == direction))
        {
            long target = Math.Min(entry.T - previousT, 2000);
            long wait = target - sendClock.ElapsedMilliseconds;
            if (wait > 0)
            {
                Thread.Sleep((int)Math.Min(wait, 50));
            }

            link.SendWord(entry.Word);
        }

        // 给回显与重传留时间。
        Thread.Sleep(1500);

        int matched = 0;
        lock (received)
        {
            // 对端只回显 0xC02400xx，所以只比对这部分。
            var expected = stream.Where(w => w >= 0xC024_0000u && w <= 0xC024_00FFu).ToList();
            for (int i = 0; i < Math.Min(expected.Count, received.Count); i++)
            {
                if (expected[i] == received[i])
                {
                    matched++;
                }
            }

            Console.WriteLine($"sent={stream.Count} echoed={received.Count} matched={matched}/" +
                              $"{expected.Count} rtt={link.RoundTripMs}ms");
            bool ok = matched == expected.Count && expected.Count > 0;
            Console.WriteLine(ok ? "RESULT: PASS" : "RESULT: FAIL");
            return ok ? 0 : 5;
        }
    }

    private static List<Entry> Load(string path, out int skipped)
    {
        var entries = new List<Entry>();
        skipped = 0;
        if (!File.Exists(path))
        {
            return entries;
        }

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
                skipped++;
                continue;
            }

            entries.Add(new Entry(t, dir, word));
        }

        return entries;
    }

    private static long Median(List<long> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[sorted.Count / 2];
    }
}
