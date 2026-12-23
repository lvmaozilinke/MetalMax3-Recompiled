using LibRecomp.ARM9;
using MetalMax3.Ui;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental;

/// <summary>记录中文版公共对白入口，仅观察调用及寄存器。</summary>
internal static class NativeDialogTrace
{
    private static bool s_installed;

    internal static void Install(string? romHash)
    {
        if (s_installed || romHash is not (RomVersions.ChineseMerged or RomVersions.ChineseBase)) return;
        s_installed = true;

        var advanceText = F.Patches.FUN_0203C0D8;
        F.Patches.FUN_0203C0D8 = ctx =>
        {
            Trace($"对白 ID 0x{ctx.R0:X8} · LR 0x{ctx.R14:X8}");
            advanceText(ctx);
        };

        var promptText = F.Patches.FUN_0203C160;
        F.Patches.FUN_0203C160 = ctx =>
        {
            Trace($"提问 ID 0x{ctx.R0:X8} · LR 0x{ctx.R14:X8}");
            promptText(ctx);
        };

        var choices = F.Patches.FUN_02045898;
        F.Patches.FUN_02045898 = ctx =>
        {
            Trace($"选择框 0x02045898 · LR 0x{ctx.R14:X8}");
            choices(ctx);
        };

        var scriptMessage = F.Patches.FUN_0205CEA8;
        F.Patches.FUN_0205CEA8 = ctx =>
        {
            Trace($"脚本消息 ID 0x{ctx.R1:X8} · bank {ctx.R0} · LR 0x{ctx.R14:X8}");
            scriptMessage(ctx);
        };
    }

    private static void Trace(string message)
    {
        if (Recomp.HasPendingResume || Recomp.IsUnwinding) return;
        GameLogger.Info("NATIVE-DIALOG", message);
        GameDialogs.ShowDebugToast(message);
    }
}
