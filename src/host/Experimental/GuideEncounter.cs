using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;
namespace MetalMax3.Experimental;
internal static class GuideEncounter
{
    private const string Prefix = "[GuideEncounter]";
    private const uint GuideInputResume = 0x01F00772u;
    internal static void Install()
    {
        bool probeNativeConfirm = true;
        bool probeGuideExit = true;
        NativeConfirmation.Install();
        uint exitingGuide = 0;
        EncounterParty? confirmedParty = null;
        bool closingMenu = false;
        var guideTick = F.Patches.MOD154_FUN_01F07A60;
        F.Patches.MOD154_FUN_01F07A60 = ctx =>
        {
            bool isGuideInput = ctx.R14 == (GuideInputResume | 1u) && !Recomp.IsUnwinding && !Recomp.HasPendingResume;
            if (isGuideInput && GuideEncounterInput.ReadSelect(ctx.R0) is { } party)
            {
                Console.Error.WriteLine($"{Prefix} GUIDE SELECT monster={party.Groups[0].MonsterId}");
                if (probeNativeConfirm)
                {
                    uint r0 = ctx.R0, r1 = ctx.R1, r2 = ctx.R2, r3 = ctx.R3;
                    uint r12 = ctx.R12, lr = ctx.R14, flags = ctx.CPSR;
                    if (!NativeConfirmation.ShowQuestion(ctx, GuideInputResume)) return;
                    if (!NativeConfirmation.Call(ctx, GuideInputResume)) return;
                    Console.Error.WriteLine($"{Prefix} GUIDE CONFIRM result={ctx.R0}");
                    bool confirmed = NativeConfirmation.WasConfirmed(ctx);
                    ctx.R0 = r0;
                    ctx.R1 = r1;
                    ctx.R2 = r2;
                    ctx.R3 = r3;
                    ctx.R12 = r12;
                    ctx.R14 = lr;
                    ctx.WriteCPSR(flags, 8);
                    // 原版选择框会清理共享窗口，通知图鉴重绘当前条目。
                    Memory.Poke<uint>(r0 + 0x2C) = 1;
                    if (probeGuideExit && confirmed)
                    {
                        exitingGuide = r0;
                        confirmedParty = party;
                        GuideEncounterInput.RequestBack();
                    }
                }
            }
            else if (isGuideInput && exitingGuide != 0 && ctx.R0 == exitingGuide &&
                Memory.Peek<uint>(exitingGuide + 0x20) == 0)
            {
                exitingGuide = 0;
                GuideEncounterInput.RequestBack();
                Console.Error.WriteLine($"{Prefix} GUIDE EXIT requested");
            }
            guideTick(ctx);
        };

        var restoreMenuInput = F.Patches.FUN_020789B8;
        F.Patches.FUN_020789B8 = ctx =>
        {
            bool returningFromGuide = ctx.R14 == 0x0208137Bu;
            restoreMenuInput(ctx);
            if (returningFromGuide && !Recomp.IsUnwinding && confirmedParty is not null)
            {
                closingMenu = true;
                Console.Error.WriteLine($"{Prefix} MAIN MENU closing");
            }
        };

        var menuFrame = F.Patches.FUN_02024C38;
        F.Patches.FUN_02024C38 = ctx =>
        {
            bool menuInputFrame = ctx.R14 == 0x02024B83u;
            menuFrame(ctx);
            if (closingMenu && menuInputFrame && !Recomp.IsUnwinding)
                GuideEncounterInput.RequestBack();
        };

        var restoreMap = F.Patches.FUN_020617E4;
        F.Patches.FUN_020617E4 = ctx =>
        {
            bool returningToMap = ctx.R14 == 0x020678A3u;
            restoreMap(ctx);
            if (returningToMap && !Recomp.IsUnwinding && confirmedParty is { } party)
            {
                closingMenu = false;
                confirmedParty = null;
                if (NativeEncounterLauncher.TryRequest(party))
                    Console.Error.WriteLine($"{Prefix} FIELD launch requested monster={party.Groups[0].MonsterId}");
            }
        };

    }
}
