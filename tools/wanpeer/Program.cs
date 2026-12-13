using NTRModern.Wireless;

namespace WanPeer;

/// <summary>
/// 跨平台联机传输层的"对端测试器":在 PC 上跑一个纯 C# peer,和安卓端建立真实局域网会话。
/// <para>
/// 用途：验证 ANDROID ↔ WINDOWS 的真实网络通路（不是回环自测）。它会把收到的每个 word 原样回显，
/// 这样安卓端 `--ei wanfake N` 注入的合成 word 应该能来回一趟，`--ez wanreport` 里
/// sent/received 双向都能对上。
/// </para>
/// 用法：wanpeer host 7777 ROOM / wanpeer guest 192.168.1.8 7777 ROOM
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("usage: wanpeer host <port> <room> | wanpeer guest <hostIp> <port> <room>");
            return 1;
        }

        bool isHost = args[0].Equals("host", StringComparison.OrdinalIgnoreCase);
        string hostIp = isHost ? "0.0.0.0" : (args.Length > 1 ? args[1] : "127.0.0.1");
        int port = int.Parse(isHost ? args[1] : args[2]);
        string room = args.Length > (isHost ? 2 : 3) ? args[isHost ? 2 : 3] : "MM3";

        using var link = new UdpWirelessLink();
        long received = 0;
        long echoed = 0;
        link.WordReceived += word =>
        {
            received++;
            Console.WriteLine($"rx 0x{word:X8} (total {received})");

            // 回显：安卓端注入 0xC02400xx 后应当收到同样的字。
            if (word >= 0xC0240000u && word <= 0xC02400FFu)
            {
                link.SendWord(word);
                echoed++;
            }
        };

        if (!link.Start(hostIp, port, room, isHost, out string? error))
        {
            Console.WriteLine($"start failed: {error}");
            return 2;
        }

        Console.WriteLine($"{(isHost ? "host" : "guest")} on {hostIp}:{port} room={room} - Ctrl+C to quit");
        var last = Environment.TickCount64;
        while (true)
        {
            Thread.Sleep(500);
            long now = Environment.TickCount64;
            if (now - last >= 3000)
            {
                last = now;
                Console.WriteLine($"state={link.Connected} rtt={link.RoundTripMs}ms received={received} echoed={echoed}");
            }
        }
    }
}
