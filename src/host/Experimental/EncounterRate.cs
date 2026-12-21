using LibRecomp;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental;

internal static class EncounterRate
{
    // UI 线程写入，ARM9 线程读取。
    internal static volatile bool Enabled;

    internal static void Install() => F.Patches.EXT_FUN_01F20400 = ApplyCurve;

    private static void ApplyCurve(RecompContext ctx)
    {
        if (Enabled)
        {
            F.Original.EXT_FUN_01F20400(ctx);
            return;
        }

        // 合并版已内置优化曲线。关闭时模拟原指令，将未压缩的步数传给 R4。
        ctx.R4 = ctx.R0;
        ctx.R0 = 0xFFu;
        ctx.C = ctx.V = ctx.N = ctx.Z = false;
    }
}
