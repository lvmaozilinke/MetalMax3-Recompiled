using LibRecomp.ARM9;
using NTRModern.ARM9;
using RecompiledFuncs.ARM9;

namespace MetalMax3.Experimental;

internal static class BattleIntroWait
{
    internal static void Install(string? romHash)
    {
        if (romHash != RomVersions.ChineseMerged) return;
        uint ticks = Environment.GetEnvironmentVariable("MM3_BATTLE_INTRO_SPEED") switch
        {
            "2" => 16u,
            "4" => 8u,
            _ => 32u
        };
        if (ticks == 32) return;

        const uint timer = 0x021A5C98u + 0x4C;
        var original = Funcs.Patches.FUN_020926E4;
        Funcs.Patches.FUN_020926E4 = ctx =>
        {
            // 只缩短初值，保留原版递减、零值分支和后续负数状态。
            if (ctx.R14 == 0x02092B11u && !Recomp.HasPendingResume &&
                !Recomp.IsUnwinding && Memory.Read32(timer) == 32)
                Memory.Write32(timer, ticks);
            original(ctx);
        };
    }
}
