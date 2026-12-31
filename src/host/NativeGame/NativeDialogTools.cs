using LibRecomp;
using LibRecomp.ARM9;
using NTRModern.ARM9;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.NativeGame;

/// <summary>原生消息和选择框，在 ARM9 游戏线程调用。</summary>
internal static class NativeDialogTools
{
    private const uint ChoiceEntry = 0x0203C2F8u;
    private const uint ChoiceWindowEntry = 0x0205CA40u;
    private const uint MessageEntry = 0x02079510u;
    private const uint CursorY = 0x0219E250u;
    // 中文版字库里的「是」和「不是」，沿用原版选择框的用词。
    private static ReadOnlySpan<ushort> Yes => [0x50ED, 0];
    private static ReadOnlySpan<ushort> No => [0x4E5F, 0x50ED, 0];
    [ThreadStatic]
    private static bool s_combined;
    private static bool s_installed;

    internal static void Install()
    {
        if (s_installed) return;
        s_installed = true;
        var readChoice = F.Patches.FUN_0205C97C;
        F.Patches.FUN_0205C97C = ctx =>
        {
            if (s_combined && ctx.R14 == 0x0205CBA1u && Memory.Read32(ctx.R0) == 3)
            {
                // CA40 的 R6 是行高，R7 是光标第一行的 Y。输入只遍历两个选项。
                Memory.Write32(ctx.R0, 2);
                ctx.R7 += ctx.R6;
                Memory.Write32(CursorY, Memory.Read32(CursorY) + ctx.R6);
            }
            readChoice(ctx);
        };
    }

    internal static bool ShowMessage(RecompContext ctx, uint messageId, uint resumePc)
    {
        ctx.R0 = messageId;
        return Call(ctx, resumePc, MessageEntry, F.FUN_02079510);
    }

    internal static bool ShowChoice(RecompContext ctx, uint resumePc) =>
        Call(ctx, resumePc, ChoiceEntry, F.FUN_0203C2F8);

    /// <summary>将单行游戏字库文本与可操作的原版「是／不是」同时显示。</summary>
    internal static bool ShowMessageAndChoice(RecompContext ctx, ReadOnlySpan<ushort> question, uint resumePc)
        => ShowMessageAndChoice(ctx, question, resumePc, No, noFirst: false);

    /// <summary>
    /// 使用调用者指定的否选项文案显示原生消息和两选项窗口。
    /// 否放在第一项并默认选中，避免连按 A 直接确认；确认结果仍以 R0=1 表示。
    /// </summary>
    internal static bool ShowMessageAndChoice(RecompContext ctx, ReadOnlySpan<ushort> question, uint resumePc,
        ReadOnlySpan<ushort> no)
        => ShowMessageAndChoice(ctx, question, resumePc, Yes, no, noFirst: true);

    /// <summary>显示单行提示并等待玩家按 A/B 确认返回（复用已验证的双选项窗口）。</summary>
    internal static bool ShowNotice(RecompContext ctx, ReadOnlySpan<ushort> message, uint resumePc,
        ReadOnlySpan<ushort> okLabel, ReadOnlySpan<ushort> backLabel)
        => ShowMessageAndChoice(ctx, message, resumePc, backLabel, okLabel, noFirst: true);

    private static bool ShowMessageAndChoice(RecompContext ctx, ReadOnlySpan<ushort> question, uint resumePc,
        ReadOnlySpan<ushort> no, bool noFirst)
        => ShowMessageAndChoice(ctx, question, resumePc, Yes, no, noFirst);

    private static bool ShowMessageAndChoice(RecompContext ctx, ReadOnlySpan<ushort> question, uint resumePc,
        ReadOnlySpan<ushort> yes, ReadOnlySpan<ushort> no, bool noFirst)
    {
        if (question.IsEmpty || question.Length > 16 || question.Contains((ushort)0) || question.Contains((ushort)10))
            throw new ArgumentException("Expected a single line of 1–16 native glyphs.", nameof(question));

        // 三行文字都由组合框持有，避免读取当前地图对话资源里的选项。
        uint stack = ctx.R13;
        int bufferBytes = 16 + (question.Length + 1 + yes.Length + no.Length) * 2;
        uint rows = stack - (uint)((bufferBytes + 7) & ~7);
        uint text = rows + 16;
        uint firstText = text + (uint)(question.Length + 1) * 2;
        uint secondText = firstText + (uint)yes.Length * 2;
        WriteGlyphs(text, question);
        Memory.Write16(firstText - 2, 0);
        WriteGlyphs(firstText, noFirst ? no : yes);
        WriteGlyphs(secondText, noFirst ? yes : no);
        Memory.Write32(rows, text);
        Memory.Write32(rows + 4, firstText);
        Memory.Write32(rows + 8, secondText);
        Memory.Write32(rows + 12, 0);

        bool previousCombined = s_combined;
        s_combined = true;
        ctx.R13 = rows;
        ctx.R0 = rows;
        ctx.R1 = 1; // 允许按 B 取消。
        ctx.R2 = 0; // 默认选中第一项。
        try
        {
            bool completed = Call(ctx, resumePc, ChoiceWindowEntry, F.FUN_0205CA40);
            if (ctx.R13 == rows)
            {
                ctx.R13 = stack;
                // 窗口返回从零起算的选项，转换成 ShowChoice 的返回值。
                // 默认顺序是「是」在前；防误触重载把「否」放在第一项，
                // 所以只有原版顺序才把索引 0 当作确认。
                if (completed) ctx.R0 = ctx.R0 == (noFirst ? 1u : 0u) ? 1u : 2u;
            }
            return completed;
        }
        finally
        {
            s_combined = previousCombined;
        }
    }

    internal static bool WasConfirmed(RecompContext ctx) => ctx.R0 == 1;

    private static void WriteGlyphs(uint address, ReadOnlySpan<ushort> glyphs)
    {
        foreach (ushort glyph in glyphs)
        {
            Memory.Write16(address, glyph);
            address += 2;
        }
    }

    private static bool Call(RecompContext ctx, uint resumePc, uint entry, RecompFunc function)
    {
        Scheduler.Cycles += CPUTiming.JumpCycles(entry, true);
        ctx.R14 = resumePc | 1u;
        Recomp.PushActiveCall(resumePc);
        try
        {
            function(ctx);
        }
        finally
        {
            Recomp.PopActiveCall();
        }
        return !Recomp.IsUnwinding || Recomp.TryResumeAt(resumePc);
    }
}
