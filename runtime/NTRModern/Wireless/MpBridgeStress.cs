namespace NTRModern.Wireless;

/// <summary>
/// MP 桥接层的压力自检：连续喂大量帧，验证计数、字段与缓冲复用都不出错。
/// <para>
/// 与 <see cref="Mm3WirelessBridge.SelfTest"/>（2 帧、只验证基本正确性）互补——
/// 这里用几千帧覆盖：所有端口、变化长度（0/1/奇偶/最大）、跨帧边界、以及内部缓冲反复复用。
/// </para>
/// </summary>
public static class MpBridgeStress
{
    /// <summary>跑 <paramref name="frames"/> 帧，全部必须逐字段还原。</summary>
    public static (bool Ok, string Message) Run(int frames = 5000)
    {
        if (frames <= 0)
        {
            return (true, "nothing to do");
        }

        var bridge = new Mm3WirelessBridge();
        var received = new List<MpFrame>();
        bridge.FrameReceived += frame => received.Add(frame);

        var expected = new List<MpFrame>(frames);
        var random = new Random(12345);   // 固定种子：可复现

        for (int i = 0; i < frames; i++)
        {
            byte port = (byte)(i % 8);
            byte kind = (byte)(i % 5 == 0 ? MpFrame.KindAck : MpFrame.KindData);

            // 长度覆盖 0 / 1 / 奇 / 偶 / 上限
            int length = (i % 97) switch
            {
                0 => 0,
                1 => 1,
                2 => MpFrame.MaxPayload,
                3 => 2,
                _ => random.Next(0, 64),
            };

            var payload = new byte[length];
            random.NextBytes(payload);

            var frame = new MpFrame(port, kind, (ushort)(i & 0xFFFF), (ushort)(i * 7 & 0xFFFF),
                                    (ushort)(i * 13 & 0xFFFF), payload);
            expected.Add(frame);

            foreach (uint word in Mm3WirelessBridge.EncodeToWords(frame))
            {
                bridge.FeedWord(word);
            }
        }

        bool countOk = received.Count == frames && bridge.FramesDecoded == frames;
        bool fieldsOk = countOk;
        int firstBad = -1;

        if (countOk)
        {
            for (int i = 0; i < frames; i++)
            {
                MpFrame a = expected[i];
                MpFrame b = received[i];
                if (a.Port != b.Port || a.Kind != b.Kind || a.Seq != b.Seq || a.Para != b.Para
                    || a.Field3 != b.Field3 || a.Payload.Length != b.Payload.Length
                    || !a.Payload.AsSpan().SequenceEqual(b.Payload))
                {
                    fieldsOk = false;
                    firstBad = i;
                    break;
                }
            }
        }

        bool ok = countOk && fieldsOk && bridge.WordsDropped == 0;
        string message = ok
            ? $"mp stress ok: {frames} frames, all fields exact"
            : $"mp stress FAIL: received={received.Count}/{frames} decoded={bridge.FramesDecoded} " +
              $"dropped={bridge.WordsDropped} firstBad={firstBad}";

        return (ok, message);
    }
}
