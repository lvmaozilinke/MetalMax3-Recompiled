using LibRecomp;
using LibRecomp.ARM9;
using NTRModern.ARM9;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.NativeGame;

/// <summary>原生消息和选择框，在 ARM9 游戏线程调用。</summary>
internal static class NativeDialogTools
{
    private const uint ChoiceEntry = 0x0203C2F8u;
    private const uint MessageEntry = 0x02079510u;
    private const uint CursorY = 0x0219E250u;
    [ThreadStatic]
    private static uint s_rows;

    internal static void Install()
    {
        var drawChoices = F.Patches.FUN_0205CA40;
        F.Patches.FUN_0205CA40 = ctx =>
        {
            if (s_rows != 0 && ctx.R14 == 0x0203C337u)
            {
                Memory.Poke<uint>(s_rows + 4) = Memory.Peek<uint>(ctx.R0);
                Memory.Poke<uint>(s_rows + 8) = Memory.Peek<uint>(ctx.R0 + 4);
                ctx.R0 = s_rows;
            }
            drawChoices(ctx);
        };

        var readChoice = F.Patches.FUN_0205C97C;
        F.Patches.FUN_0205C97C = ctx =>
        {
            if (s_rows != 0 && ctx.R14 == 0x0205CBA1u && Memory.Peek<uint>(ctx.R0) == 3)
            {
                // CA40 的 R6 是行高，R7 是光标第一行的 Y。输入只遍历两个选项。
                Memory.Poke<uint>(ctx.R0) = 2;
                ctx.R7 += ctx.R6;
                Memory.Poke<uint>(CursorY) += ctx.R6;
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
    {
        if (question.IsEmpty || question.Length > 16 || question.Contains((ushort)0) || question.Contains((ushort)10))
            throw new ArgumentException("Expected a single line of 1–16 native glyphs.", nameof(question));

        // 组合框自有正文与行指针表，原版资源读取器可完整使用两个选项缓冲区。
        uint stack = ctx.R13;
        uint rows = stack - (uint)((16 + (question.Length + 1) * 2 + 7) & ~7);
        uint text = rows + 16;
        for (int index = 0; index < question.Length; index++)
            Memory.Poke<ushort>(text + (uint)index * 2) = question[index];
        Memory.Poke<ushort>(text + (uint)question.Length * 2) = 0;
        Memory.Poke<uint>(rows) = text;
        Memory.Poke<uint>(rows + 12) = 0;

        uint previousRows = s_rows;
        s_rows = rows;
        ctx.R13 = rows;
        try
        {
            return Call(ctx, resumePc, ChoiceEntry, choiceContext =>
            {
                F.FUN_0203C2F8(choiceContext);
                if (choiceContext.R13 == rows)
                    choiceContext.R13 = stack;
            });
        }
        finally
        {
            s_rows = previousRows;
        }
    }

    internal static bool WasConfirmed(RecompContext ctx) => ctx.R0 == 1;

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
