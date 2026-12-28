using LibRecomp;
using LibRecomp.ARM9;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.NativeGame.Service;

/// <summary>观察原版格式化函数输出，捕获当前提问已经替换动态参数后的文字。</summary>
internal static class NativePromptText
{
    [ThreadStatic] private static bool s_capture;
    [ThreadStatic] private static string? s_text;
    [ThreadStatic] private static int s_pages;

    internal static void Install()
    {
        var format = F.Patches.FUN_020258D4;
        F.Patches.FUN_020258D4 = ctx =>
        {
            bool capture = s_capture && ctx.R14 == 0x0206FD07 && !Recomp.IsUnwinding && !Recomp.HasPendingResume;
            uint buffer = ctx.R1;
            format(ctx);
            if (!capture || Recomp.IsUnwinding || Recomp.HasPendingResume) return;
            s_pages++;
            // 原版显示函数最多消费 0x3D 个字形；只采用完整的单页动态提问。
            try
            {
                Span<ushort> glyphs = stackalloc ushort[0x3D];
                for (int i = 0; i < glyphs.Length; i++)
                {
                    glyphs[i] = Memory.Peek<ushort>(buffer + (uint)i * 2);
                    if (glyphs[i] == 0 && i < glyphs.Length - 1)
                    {
                        s_text = NativeGlyphMap.DecodeResolved(glyphs[..(i + 1)]);
                        return;
                    }
                }
            }
            catch (ArgumentOutOfRangeException) { }
            s_text = null;
        };
    }

    internal static string? ResolveSinglePage(RecompContext ctx, uint? messageId = null) =>
        ResolvePages(ctx, 1, messageId)?[0];

    // Follow the same page reader and formatter as FUN_0206FC38 before opening a window.
    internal static string[]? ResolvePages(RecompContext ctx, int maxPages = 64, uint? messageId = null,
        uint? nativeMessage = null, bool traceGlyphs = false, List<string>? pageCodes = null)
    {
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R13, ctx.R14);
        uint scratch = ctx.R13 - 0x940;
        uint cursorAddress = 0;
        uint cursor = 0;
        try
        {
            ctx.R13 = scratch;
            uint message = nativeMessage.GetValueOrDefault();
            if (nativeMessage is null)
            {
                ctx.R0 = messageId ?? saved.R0;
                F.FUN_020624A8(ctx);
                if (Recomp.IsUnwinding) return null;
                message = ctx.R0;
            }

            if (message is < 0x02000000 or > 0x023FFF4C || (message & 3) != 0) return null;
            cursor = Memory.Peek<uint>(message + 0xB0);
            cursorAddress = message + 0xB0;
            uint source = scratch + 0x10;
            uint output = scratch + 0x120;
            var pages = new List<string>();
            const int formatterCapacity = 0x400;
            Span<ushort> glyphs = stackalloc ushort[maxPages == 1 ? 0x3D : formatterCapacity];
            while (true)
            {
                uint pageStart = Memory.Peek<uint>(cursorAddress);
                ctx.R0 = message;
                ctx.R1 = source;
                ctx.R2 = 0x3D;
                F.FUN_0206F4FC(ctx);
                if (Recomp.IsUnwinding) return null;
                if (ctx.R0 == 0) return pages.Count > 0 ? pages.ToArray() : null;
                if (pages.Count == maxPages || Memory.Peek<uint>(cursorAddress) <= pageStart) return null;

                Memory.Write32(scratch, 0);
                ctx.R0 = 0;
                ctx.R1 = output;
                ctx.R2 = source;
                ctx.R3 = formatterCapacity;
                F.FUN_020258D4(ctx);
                if (Recomp.IsUnwinding) return null;

                int length = 0;
                while (length < glyphs.Length - 1)
                {
                    glyphs[length] = Memory.Peek<ushort>(output + (uint)length * 2);
                    if (glyphs[length] == 0) break;
                    length++;
                }
                if (length == 0 || length == glyphs.Length - 1 ||
                    NativeGlyphMap.DecodeResolved(glyphs[..(length + 1)]) is not { } page) return null;
                if (traceGlyphs)
                {
                    string codes = string.Join(" ", glyphs[..length].ToArray());
                    GameLogger.Info("NPC-DIALOG", $"地图对白字形 PTR=0x{message:X8} 页={pages.Count + 1} 正文={page.Replace("\n", "\\n")} 字形码(十进制)=[{codes}]");
                }
                pageCodes?.Add(string.Join(" ", glyphs[..length].ToArray()));
                pages.Add(page);
            }
        }
        finally
        {
            if (!Recomp.IsUnwinding)
            {
                if (cursorAddress != 0) Memory.Poke<uint>(cursorAddress) = cursor;
                (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R13, ctx.R14) = saved;
            }
        }
    }

    internal static void Begin()
    {
        s_capture = true;
        s_text = null;
        s_pages = 0;
    }

    internal static string? End()
    {
        s_capture = false;
        return s_pages == 1 ? s_text : null;
    }
}
