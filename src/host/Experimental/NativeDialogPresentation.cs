using LibRecomp;
using LibRecomp.ARM9;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental;

internal static class NativeDialogPresentation
{
    // FUN_0205BFBC locates the dialogue frame at this slot. The money panel uses another slot.
    private const uint PanelTable = 0x0219E1EC;
    private const uint DialoguePanelOffset = 0x30;
    private const uint SpeakerPanelOffset = 0x90;
    internal static bool TryChoose(RecompContext ctx, string title, string body, ReadOnlySpan<GameDialogs.Option> options, out int choice, bool keepNativeHiddenOnSuccess = false)
    {
        choice = -1;
        var session = GameDialogs.Open(title, body, options);

        if (session is null) return false;
        // 等待期间会调用 ARM9 原生函数。先保存调用方寄存器，正常返回时恢复。
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        uint returnAddress = ctx.R14;
        uint panel = Memory.Peek<uint>(PanelTable);
        bool hidden = false;
        bool completed = false;
        try
        {
            GameDialogs.Result result;
            while (!GameDialogs.TryTakeResult(session, out result))
            {
                // SDL 已创建框架窗口后再隐藏原版，以便创建失败时保留原版画面。
                if (!hidden && panel is >= 0x02000000 and <= 0x023FFF40 && GameDialogs.IsPresented(session))
                {
                    hidden = true;
                    SetFrameVisibility(ctx, panel, false, returnAddress);
                    if (Recomp.IsUnwinding) return true;
                }
                // 原版选项循环同样调用这一帧入口，SDL 线程继续更新与提交画面。
                ctx.R14 = returnAddress;
                F.FUN_020249A8(ctx);
                if (Recomp.IsUnwinding) return true;
            }
            if (result.Outcome == GameDialogs.Outcome.Aborted) return false;
            completed = true;
            if (result.Outcome == GameDialogs.Outcome.Selected) choice = result.OptionId;
            return true;
        }
        finally
        {
            // 卸栈时由重编译运行时接管寄存器与续点，不能再调用原生显隐函数。
            // 告别对白之后直接离开，保持原版底板隐藏。框架失败回退时仍恢复原版。
            if (hidden && !Recomp.IsUnwinding && !(completed && keepNativeHiddenOnSuccess))
                SetFrameVisibility(ctx, panel, true, returnAddress);
            if (!Recomp.IsUnwinding)
                (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
            GameDialogs.Close(session);
        }
    }

    private static void SetFrameVisibility(RecompContext ctx, uint panel, bool visible, uint returnAddress)
    {
        ctx.R0 = panel + DialoguePanelOffset;
        ctx.R1 = visible ? 1u : 0u;
        ctx.R14 = returnAddress;
        F.FUN_0206A638(ctx);
        if (Recomp.IsUnwinding) return;
        // The native speaker manager owns both the nameplate slot and its redraw state.
        // Hiding only the slot lets the manager repaint the name during the choice page.
        ctx.R0 = visible ? 1u : 0u;
        ctx.R14 = returnAddress;
        F.FUN_0205C7B4(ctx);
    }
}

