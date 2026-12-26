#if DEBUG
using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame.Service;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental.DialogRenderProbe;

internal static class Probe
{
    private static bool installed;
    private static int remaining = 20000;
    [ThreadStatic] private static ushort? wrapperCode;

    internal static void Install(Func<long> frame)
    {
        if (installed || Environment.GetEnvironmentVariable("MM3_DIALOG_RENDER_PROBE") != "1") return;
        installed = true;
        GameLogger.Info("DRAW-PROBE", "begin version=4");
        BgCapture.Install(frame);
        var draw = F.Patches.FUN_0205BAA8;
        F.Patches.FUN_0205BAA8 = c =>
        {
            var saved = wrapperCode;
            wrapperCode = Ready() ? (ushort)c.R2 : null;
            try { draw(c); }
            finally { wrapperCode = saved; }
        };
        Watch(ref F.Patches.FUN_0201BAF4, "glyph");
        Watch(ref F.Patches.FUN_0201BD5C, "fill");
        Watch(ref F.Patches.FUN_0201BDF0, "rect");
        Watch(ref F.Patches.FUN_02025414, "scroll");
        Watch(ref F.Patches.FUN_02025390, "offset");
        Watch(ref F.Patches.FUN_0205C15C, "window");
        Watch(ref F.Patches.FUN_02004DA4, "dma");
        Watch(ref F.Patches.FUN_0205CA40, "menu");
        Watch(ref F.Patches.FUN_0206FC38, "body");
        Watch(ref F.Patches.FUN_0205CF14, "story");

        void Watch(ref RecompFunc target, string kind)
        {
            var original = target;
            target = c =>
            {
                if (remaining > 0 && Ready() && (kind != "dma" || c.R1 == 0x02196040))
                {
                    try
                    {
                        string detail = Describe(kind, c);
                        GameLogger.Info("DRAW-PROBE", $"f={frame()} {kind} lr={c.R14:X8} {detail}");
                        if (--remaining == 0) GameLogger.Info("DRAW-PROBE", "limit");
                    }
                    catch (Exception ex)
                    {
                        remaining = 0;
                        GameLogger.Info("DRAW-PROBE", $"disabled {kind}: {ex.Message}");
                    }
                }
                uint destination = kind == "dma" && remaining > 0 && Ready() &&
                    c.R1 == 0x02196040 && c.R3 == 0x6000 ? c.R2 : 0;
                bool observe = BgCapture.Active && remaining > 0 && Ready() && kind is "glyph" or "fill" or "rect";
                if (observe) BgCapture.Before();
                original(c);
                if (observe && Ready()) BgCapture.After(kind == "glyph");
                if (destination is >= 0x06000000 and <= 0x06FFA000 && Ready())
                {
                    try
                    {
                        int diff = CompareTransfer(destination);
                        GameLogger.Info("DRAW-PROBE", $"f={frame()} verify dst={destination:X8} firstDiff={diff} banks={BgCapture.Banks} pages={BgCapture.PageState}");
                        BgCapture.Transfer(destination, diff);
                    }
                    catch (Exception ex)
                    {
                        remaining = 0;
                        GameLogger.Info("DRAW-PROBE", $"disabled verify: {ex.Message}");
                    }
                }
            };
        }
    }

    private static bool Ready() => !Recomp.IsUnwinding && !Recomp.HasPendingResume;
    // 仅比较当前映射页。-1 表示全部一致，-2 表示映射不完整。
    private static int CompareTransfer(uint destination)
    {
        for (int i = 0; i < 0x6000;)
        {
            var page = Memory.PeekVramPage(destination + (uint)i);
            if (page.IsEmpty) return -2;
            int count = Math.Min(page.Length, 0x6000 - i);
            var source = System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(
                in Memory.Peek<byte>(0x02196040u + (uint)i), count);
            if (!page[..count].SequenceEqual(source))
                for (int j = 0; j < count; j++) if (page[j] != source[j]) return i + j;
            i += count;
        }
        return -1;
    }
    private static uint Word(uint p) => p is >= 0x02000000 and <= 0x02FFFFFC ? Memory.Peek<uint>(p) : 0;

    private static string Describe(string kind, RecompContext c)
    {
        uint w = Word(0x02121D18), surface = Word(w + 0x14);
        string state = $"w={w:X8} s={surface:X8}";
        if (kind is not ("glyph" or "fill" or "rect"))
            return $"{state} args={c.R0:X8},{c.R1:X8},{c.R2:X8},{c.R3:X8}";
        uint canvas = c.R0;
        state += $" c={canvas:X8} buf={Word(canvas):X8} vt={Word(canvas+0x14):X8} tiles={Word(canvas+4)}x{Word(canvas+8)}";
        if (kind is "fill" or "rect" && canvas == 0x02195A60) BgCapture.ClearLabels();
        if (kind == "fill") return $"{state} color={c.R1}";
        if (kind == "rect")
            return $"{state} color={c.R1} x={c.R2} y={c.R3} size={Word(c.R13)}x{Word(c.R13+4)}";
        ushort? code = null;
        if (c.R14 is 0x0205BB0F or 0x0205BAF1) code = wrapperCode;
        if (c.R14 is 0x020255B9 or 0x020255D5)
        {
            // 02025576 已把窗口的字码游标推进 2 字节。
            uint next = Word(c.R5 + 0x28);
            if (next is >= 0x02000002 and <= 0x03000000) code = Memory.Peek<ushort>(next - 2);
        }
        if (c.R14 is 0x0205D42B or 0x0205D40F)
        {
            uint ptr = Word(c.R13 + 0x4C);
            if (ptr is >= 0x02000000 and <= 0x02FFFFFE) code = Memory.Peek<ushort>(ptr);
        }
        string label = code is ushort id ? NativeGlyphMap.Decode([id]) : "?";
        if (canvas == 0x02195A60 && c.R14 is 0x0205BB0F or 0x0205D42B or 0x020255D5)
            BgCapture.RecordLabel((int)c.R2, (int)c.R3, label);
        return $"{state} fontData={c.R1:X8} x={(int)c.R2} y={(int)c.R3} color={Word(c.R13)} code={code:X4} text={label}";
    }
}
#endif
