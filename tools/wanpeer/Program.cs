using System.Diagnostics;
using NTRModern.Wireless;

namespace WanPeer;

/// <summary>
/// 跨平台联机传输层的"对端测试器 / 质量压测工具"。
/// <para>
/// 用途一（联调）：PC 上跑一个纯 C# peer，和安卓端建立真实会话，收到 0xC02400xx 的 word 原样回显。
/// 用途二（压测）：<c>--burst N</c> 在连上后一次性灌 N 个带序号的合成 word，等收齐后统计
/// 丢包/乱序/RTT 分位/抖动——这才是 DS 无线的真实形态（每帧几百个 word 的突发，而不是均匀小流量）。
/// </para>
/// 用法：
///   wanpeer host  &lt;port&gt; &lt;room&gt; [--burst N] [--seconds S]
///   wanpeer guest &lt;hostIp&gt; &lt;port&gt; &lt;room&gt; [--burst N] [--seconds S]
/// 退出码 0 = 无乱序且丢包在容差内。
/// </summary>
internal static class Program
{
    private const uint SeqTag = 0x4D4D_0000;   // 合成序号包
    private const uint StampTag = 0x5A5A_0000; // 时间戳包（对端原样回显）

    private static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("usage: wanpeer host <port> <room> [--burst N] [--seconds S]");
            Console.WriteLine("       wanpeer guest <hostIp> <port> <room> [--burst N] [--seconds S]");
            return 1;
        }

        bool isHost = args[0].Equals("host", StringComparison.OrdinalIgnoreCase);
        string hostIp = isHost ? "0.0.0.0" : args[1];
        int port = int.Parse(isHost ? args[1] : args[2]);
        string room = args.Length > (isHost ? 2 : 3) ? args[isHost ? 2 : 3] : "MM3";
        int burst = Option(args, "--burst", 0);
        int seconds = Option(args, "--seconds", burst > 0 ? 20 : 0);
        int loss = Option(args, "--loss", 0);   // 模拟丢包百分比，用来验证重传
        string chat = StringOption(args, "--chat") ?? "";
        int rate = Option(args, "--rate", 0);   // >0: 持续按该速率发送（长时间压测）
        string sendFile = StringOption(args, "--send-file") ?? "";
        if (loss > 0)
        {
            UdpWirelessLink.SimulatedLossPercent = loss;
        }

        var fileReceiver = new WirelessFileTransfer();
        using var link = new UdpWirelessLink();
        var stats = new Stats();
        var pendingStamps = new Dictionary<ushort, long>();

        link.ChatReceived += text =>
        {
            Console.WriteLine($"CHAT: {text}");
        };

        link.WordReceived += word =>
        {
            stats.Received++;
            if (fileReceiver.Feed(word) is { } file)
            {
                string outPath = Path.Combine(Path.GetTempPath(), $"wanpeer_received_{DateTime.Now:HHmmss}.bin");
                File.WriteAllBytes(outPath, file);
                Console.WriteLine($"FILE received bytes={file.Length} " +
                                  $"fnv=0x{WirelessFileTransfer.Fnv1a(file, 0, file.Length):X8} -> {outPath}");
                return;
            }


            if (word >= 0xC024_0000u && word <= 0xC024_00FFu)
            {
                link.SendWord(word);   // 手动联调：原样回显
                stats.Echoed++;
                return;
            }

            if ((word & 0xFFFF_0000u) == SeqTag)
            {
                ushort seq = (ushort)(word & 0xFFFF);
                if (seq == stats.ExpectedSeq)
                {
                    stats.ExpectedSeq++;
                    stats.InOrder++;
                }
                else
                {
                    stats.OutOfOrder++;
                    stats.ExpectedSeq = (ushort)(seq + 1);
                }

                stats.LastSeq = seq;
                return;
            }

            if ((word & 0xFFFF_0000u) == StampTag)
            {
                ushort stampSeq = (ushort)(word & 0xFFFF);
                if (pendingStamps.Remove(stampSeq, out long sentAt))
                {
                    stats.AddRtt(Stopwatch.GetTimestamp() - sentAt);
                }
                else
                {
                    link.SendWord(word);   // 对端发来的时间戳：原样回去
                }
            }
        };

        if (!link.Start(hostIp, port, room, isHost, out string? error))
        {
            Console.WriteLine($"start failed: {error}");
            return 2;
        }

        Console.WriteLine($"{(isHost ? "host" : "guest")} on {hostIp}:{port} room='{room}' " +
                          $"burst={(burst > 0 ? burst.ToString() : "none")} loss={loss}% timeout={seconds}s");

        var clock = Stopwatch.StartNew();
        var waitConnect = Stopwatch.StartNew();
        while (!link.Connected && waitConnect.Elapsed.TotalSeconds < 15)
        {
            Thread.Sleep(20);
        }

        if (!link.Connected)
        {
            Console.WriteLine("handshake timeout");
            return 4;
        }

        Console.WriteLine($"connected after {waitConnect.ElapsedMilliseconds}ms");

        if (chat.Length > 0)
        {
            link.SendChat(chat);
            Console.WriteLine($"CHAT sent: {chat}");
        }

        if (sendFile.Length > 0)
        {
            if (File.Exists(sendFile))
            {
                byte[] bytes = File.ReadAllBytes(sendFile);
                WirelessFileTransfer.Send(bytes, link.SendWord);
                Console.WriteLine($"FILE sent bytes={bytes.Length} " +
                                  $"fnv=0x{WirelessFileTransfer.Fnv1a(bytes, 0, bytes.Length):X8}");
            }
            else
            {
                Console.WriteLine($"send-file not found: {sendFile}");
            }
        }

        if (burst > 0)
        {
            var sendClock = Stopwatch.StartNew();
            for (int i = 0; i < burst; i++)
            {
                ushort seq = (ushort)i;
                link.SendWord(SeqTag | seq);
                if (i % 32 == 0)
                {
                    pendingStamps[seq] = Stopwatch.GetTimestamp();
                    link.SendWord(StampTag | seq);
                }

                stats.Sent++;

                // 让发送线程有机会把包发出去，但不要按时间节流（Sleep(0) 只让出时间片）。
                if ((i & 0x3F) == 0)
                {
                    Thread.Sleep(0);
                }
            }

            sendClock.Stop();
            Console.WriteLine($"burst sent: {burst} words in {sendClock.ElapsedMilliseconds}ms " +
                              $"({burst * 1000.0 / Math.Max(1, sendClock.ElapsedMilliseconds):F0} words/s enqueue)");
        }

        long lastReport = 0;
        while (true)
        {
            Thread.Sleep(100);
            long now = clock.ElapsedTicks;

            // 只在超时后退出:先收齐的一侧如果提前退出，会把还在等重传的对端直接掐断
            // （之前 15% 丢包测试的"丢 87%"就是这么来的，是测量假象而不是链路问题）。
            bool timedOut = seconds > 0 && clock.Elapsed.TotalSeconds >= seconds;
            if (timedOut)
            {
                break;
            }

            // 持续发送模式：按目标速率补齐（用于长时间高丢包压测）。
            if (rate > 0 && link.Connected)
            {
                long want = (long)(clock.Elapsed.TotalSeconds * rate);
                while (stats.Sent < want)
                {
                    ushort seq = (ushort)(stats.Sent & 0xFFFF);
                    link.SendWord(SeqTag | seq);
                    if (stats.Sent % 32 == 0)
                    {
                        pendingStamps[seq] = Stopwatch.GetTimestamp();
                        link.SendWord(StampTag | seq);
                    }

                    stats.Sent++;
                }
            }

            if (now - lastReport >= Stopwatch.Frequency * 2)
            {
                lastReport = now;
                Console.WriteLine($"t={clock.Elapsed.TotalSeconds:F0}s connected={link.Connected} " +
                                  $"expect={link.ExpectedFromPeer} unacked={link.UnackedCount} pending={link.PendingCount} resends={link.Resends} " +
                                  $"sent={stats.Sent} delivered={stats.InOrder} outOfOrder={stats.OutOfOrder} " +
                                  $"rtt={stats.RttSummary()}");
            }
        }
        // 收尾排空:到点时仍在路上的重传包需要时间落地，否则会把"在途"误判成"丢失"。
        Console.WriteLine();
        Console.WriteLine("draining in-flight retransmissions (3s)…");
        long drainUntil = clock.ElapsedMilliseconds + 3000;
        while (clock.ElapsedMilliseconds < drainUntil)
        {
            Thread.Sleep(100);
        }


        Console.WriteLine();
        Console.WriteLine(stats.Summary(link, (int)clock.Elapsed.TotalSeconds));
        long lost = Math.Max(0, stats.Sent - stats.InOrder);
        bool ok = stats.OutOfOrder == 0 && lost <= Math.Max(2, stats.Sent / 100);
        Console.WriteLine(ok ? "RESULT: PASS" : "RESULT: FAIL");
        return ok ? 0 : 3;
    }

    private static string? StringOption(string[] args, string name)
    {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static int Option(string[] args, string name, int fallback)
    {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out int value)
            ? value
            : fallback;
    }

    private sealed class Stats
    {
        private readonly List<double> _rtts = [];

        public long Sent;
        public long Received;
        public long InOrder;
        public long OutOfOrder;
        public long Echoed;
        public ushort ExpectedSeq;
        public ushort LastSeq;

        public double JitterMs
        {
            get
            {
                if (_rtts.Count < 2)
                {
                    return 0;
                }

                double mean = _rtts.Average();
                return Math.Sqrt(_rtts.Sum(v => (v - mean) * (v - mean)) / _rtts.Count);
            }
        }

        public void AddRtt(long ticks) => _rtts.Add(ticks * 1000.0 / Stopwatch.Frequency);

        public string RttSummary()
        {
            if (_rtts.Count == 0)
            {
                return "--";
            }

            var sorted = _rtts.OrderBy(v => v).ToList();
            return $"{sorted[0]:F1}/{sorted[sorted.Count / 2]:F1}/" +
                   $"{sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * 0.95))]:F1}/{sorted[^1]:F1}";
        }

        public string Summary(UdpWirelessLink link, int seconds)
        {
            long lost = Math.Max(0, Sent - InOrder);
            return $"summary: {seconds}s connected={link.Connected} sent={Sent} delivered={InOrder} " +
                   $"lost={lost} ({(Sent > 0 ? lost * 100.0 / Sent : 0):F2}%) outOfOrder={OutOfOrder} " +
                   $"rawRecv={Received} echoed={Echoed} rtt(min/p50/p95/max)={RttSummary()}ms " +
                   $"jitter={JitterMs:F1}ms";
        }
    }
}
