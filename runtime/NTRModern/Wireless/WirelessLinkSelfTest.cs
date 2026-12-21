using System.Diagnostics;

namespace NTRModern.Wireless;

/// <summary>
/// 传输层自测：在本机回环上起一对 link（host + guest），双向各灌 N 个 word，验证
/// 握手、按序交付、不丢包、RTT 可测。它不依赖游戏，所以可以在桌面或 Android 上随时跑，
/// 也是"跨平台 PVP 传输层"这条线的回归测试。
/// </summary>
public static class WirelessLinkSelfTest
{
    public sealed record Result(
        bool Ok,
        string Summary,
        int SentA,
        int ReceivedA,
        int SentB,
        int ReceivedB,
        bool OrderedA,
        bool OrderedB,
        int RoundTripMs);

    public static Result Run(int wordsPerDirection = 200, int port = 0)
    {
        var receivedByHost = new List<uint>();
        var receivedByGuest = new List<uint>();
        Exception? failure = null;

        UdpWirelessLink? host = null;
        UdpWirelessLink? guest = null;
        try
        {
            // Inside the try: on Android without the INTERNET permission even probing for a free port throws.
            int listenPort = port == 0 ? FreePort() : port;
            host = new UdpWirelessLink();
            host.WordReceived += word =>
            {
                lock (receivedByHost)
                {
                    receivedByHost.Add(word);
                }
            };

            if (!host.Start("127.0.0.1", listenPort, "TESTROOM", isHost: true, out string? hostError))
            {
                return new Result(false, $"host start failed: {hostError}", 0, 0, 0, 0, false, false, 0);
            }

            guest = new UdpWirelessLink();
            guest.WordReceived += word =>
            {
                lock (receivedByGuest)
                {
                    receivedByGuest.Add(word);
                }
            };

            if (!guest.Start("127.0.0.1", listenPort, "TESTROOM", isHost: false, out string? guestError))
            {
                return new Result(false, $"guest start failed: {guestError}", 0, 0, 0, 0, false, false, 0);
            }

            var handshake = Stopwatch.StartNew();
            while (!(host.Connected && guest.Connected) && handshake.ElapsedMilliseconds < 5000)
            {
                Thread.Sleep(10);
            }

            if (!host.Connected || !guest.Connected)
            {
                return new Result(false, "handshake timeout", 0, 0, 0, 0, false, false, 0);
            }

            for (uint i = 0; i < wordsPerDirection; i++)
            {
                host.SendWord(0xA5A5_0000u | i);
                guest.SendWord(0x5A5A_0000u | i);
            }

            var transfer = Stopwatch.StartNew();
            while (transfer.ElapsedMilliseconds < 8000)
            {
                int a;
                int b;
                lock (receivedByHost)
                {
                    a = receivedByHost.Count;
                }

                lock (receivedByGuest)
                {
                    b = receivedByGuest.Count;
                }

                if (a >= wordsPerDirection && b >= wordsPerDirection)
                {
                    break;
                }

                Thread.Sleep(10);
            }

            Thread.Sleep(120);   // 让最后几个包与 ping 落定

            bool orderedA = IsOrdered(receivedByHost, 0x5A5A_0000u, wordsPerDirection);
            bool orderedB = IsOrdered(receivedByGuest, 0xA5A5_0000u, wordsPerDirection);
            int rtt = Math.Max(host.RoundTripMs, guest.RoundTripMs);
            bool ok = orderedA && orderedB && receivedByHost.Count >= wordsPerDirection && receivedByGuest.Count >= wordsPerDirection;

            return new Result(
                ok,
                ok
                    ? $"link ok: {wordsPerDirection}+{wordsPerDirection} words, rtt={rtt}ms"
                    : $"link FAILED: host got {receivedByHost.Count}/{wordsPerDirection} (ordered={orderedA}), " +
                      $"guest got {receivedByGuest.Count}/{wordsPerDirection} (ordered={orderedB})",
                wordsPerDirection,
                receivedByHost.Count,
                wordsPerDirection,
                receivedByGuest.Count,
                orderedA,
                orderedB,
                rtt);
        }
        catch (Exception e)
        {
            failure = e;
            return new Result(false, $"exception: {e.Message}", 0, 0, 0, 0, false, false, 0);
        }
        finally
        {
            guest?.Dispose();
            host?.Dispose();
            _ = failure;
        }
    }

    private static bool IsOrdered(List<uint> received, uint baseValue, int expected)
    {
        lock (received)
        {
            if (received.Count < expected)
            {
                return false;
            }

            for (int i = 0; i < expected; i++)
            {
                if ((received[i] & 0xFFFF_0000u) != baseValue || (received[i] & 0xFFFF) != (uint)i)
                {
                    return false;
                }
            }

            return true;
        }
    }

    private static int FreePort()
    {
        using var probe = new System.Net.Sockets.UdpClient(0);
        return ((System.Net.IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }
}
