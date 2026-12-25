using LibRecomp.ARM9;
using MetalMax3.Ui;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Features.NpcDialog;

internal static class NativeIndexedChoices
{
    private sealed record Invocation(uint Caller, uint Ids, uint Mask, uint Cancel, uint Sources);
    [ThreadStatic] private static Invocation? s_invocation;

    internal static void Install(bool enabled, bool debug)
    {
        var indexed = F.Patches.FUN_020457E0;
        F.Patches.FUN_020457E0 = ctx =>
        {
            var previous = s_invocation;
            s_invocation = CanRun() && ctx.R14 is not (0x020458D3 or 0x02045917 or 0x02045969)
                ? new Invocation(ctx.R14, ctx.R0, ctx.R1, ctx.R2, ctx.R3) : null;
            try { indexed(ctx); }
            finally { s_invocation = previous; }
        };

        var native = F.Patches.FUN_0205CC94;
        F.Patches.FUN_0205CC94 = ctx =>
        {
            if (s_invocation is not { } call || ctx.R14 != 0x02045881 || !CanRun())
            {
                native(ctx);
                return;
            }

            uint busy = Memory.Peek<uint>(0x02132508);
            var options = enabled && busy == 0 ? NativeScriptDialogue.ReadOptions(ctx.R0) : null;
            string? reason = !enabled ? "类别关闭" : busy != 0 ? "原版菜单忙碌" :
                options is not { Length: > 0 } ? "选项文本无法解析或数量未覆盖" :
                ctx.R2 >= options.Length ? "初始光标未覆盖" : null;
            string parameters = $"入口=020457E0 LR=0x{call.Caller:X8} ID表=0x{call.Ids:X8} 显示掩码=0x{call.Mask:X8} 取消={call.Cancel} 来源掩码=0x{call.Sources:X8} 渲染入口=0205CC94 表=0x{ctx.R0:X8} 光标={ctx.R2}";
            if (reason is null)
            {
                string? retainedBody = GameDialogs.RetainedBodyText;
                // 交回压缩后的索引，020457E0 负责映射到遮罩前的编号。
                if (NativeDialogPresentation.TryChoose(ctx, "", retainedBody ?? "", options!, out int selected,
                    initialOption: (int)ctx.R2, allowCancel: ctx.R1 != 0, preserveNativeBody: true,
                    nativeDismissed: () => Memory.Peek<uint>(0x02132508) != 0))
                {
                    uint lr = ctx.R14;
                    // 原版 0205CE1A 在返回选择结果前推进四帧。
                    for (int frame = 0; frame < 4 && CanRun(); frame++)
                    {
                        ctx.R14 = lr;
                        F.FUN_020249A8(ctx);
                    }
                    if (!CanRun()) return;
                    ctx.R14 = lr;
                    ctx.R0 = unchecked((uint)selected);
                    if (debug) GameLogger.Info("NPC-DIALOG", $"编号选项自绘完成 {parameters} 渲染编号={selected}");
                    return;
                }
                reason = "窗口创建或会话失败";
                if (retainedBody is not null && CanRun())
                    NativeDialogPresentation.RetainBody(ctx, "", retainedBody, openNativeFrame: false);
            }
            if (debug && CanRun()) GameLogger.Info("NPC-DIALOG", $"原版回退 {parameters} 原因={reason}");
            native(ctx);
        };
    }

    private static bool CanRun() => !Recomp.IsUnwinding && !Recomp.HasPendingResume;
}
