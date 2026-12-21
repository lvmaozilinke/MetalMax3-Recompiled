using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;
namespace MetalMax3.Experimental.EncounterLure;
internal static class GuideEncounter
{
    private const string Prefix = "[GuideEncounter]";
    private const uint GuideInputResume = 0x01F00772u;
    private const uint BountyInputResume = 0x020838DEu;
    internal static volatile bool CatalogEnabled;
    internal static volatile bool BountyEnabled;
    internal static volatile bool MixNeighbors;
    internal static volatile int MaxCatalogEnemies = 1;
    // 要去寻找怪物吗（中文版游戏字库码位）。
    private static ReadOnlySpan<ushort> Question => [0x8981, 0x593E, 0x5CE9, 0x5CEA, 0x4ED8, 0x4ED9, 0x5132];
    internal static void Install()
    {
        NativeDialogTools.Install();
        uint exitingGuide = 0;
        EncounterParty? confirmedParty = null;
        byte confirmedLayout = 0;
        byte confirmedBackground = 0;
        byte? confirmedBgm = null;
        bool closingMenu = false;
        var readMenu = F.Patches.FUN_02085FFC;
        F.Patches.FUN_02085FFC = ctx =>
        {
            if (BountyEnabled && ctx.R14 == (BountyInputResume | 1u) && !Recomp.IsUnwinding && !Recomp.HasPendingResume &&
                GuideEncounterInput.ReadBountySelect(Memory.Peek<uint>(ctx.R4 + 0x28), out byte background, out byte? bgm) is { } party)
            {
                Console.Error.WriteLine($"{Prefix} BOUNTY SELECT monster={party.Groups[0].MonsterId}");
                if (!Confirm(ctx, BountyInputResume, out bool confirmed)) return;
                if (confirmed)
                {
                    confirmedParty = party;
                    confirmedLayout = 0;
                    confirmedBackground = background;
                    confirmedBgm = bgm;
                    closingMenu = true;
                    GuideEncounterInput.RequestBack();
                }
            }
            readMenu(ctx);
        };
        var guideTick = F.Patches.MOD154_FUN_01F07A60;
        F.Patches.MOD154_FUN_01F07A60 = ctx =>
        {
            bool isGuideInput = ctx.R14 == (GuideInputResume | 1u) && !Recomp.IsUnwinding && !Recomp.HasPendingResume;
            uint selected = CatalogEnabled && isGuideInput ? GuideEncounterInput.ReadSelect(ctx.R0) : 0;
            if (selected != 0)
            {
                Console.Error.WriteLine($"{Prefix} GUIDE SELECT monster={GuideEncounterInput.MonsterId(selected)}");
                if (!Confirm(ctx, GuideInputResume, out bool confirmed)) return;
                // 选择框关闭后通知图鉴重绘当前条目。
                Memory.Poke<uint>(ctx.R0 + 0x2C) = 1;
                if (confirmed)
                {
                    exitingGuide = ctx.R0;
                    confirmedParty = GuideEncounterInput.CreateCatalogParty(ctx.R0, selected, MixNeighbors, MaxCatalogEnemies);
                    // 原版布局 1 有六个摆位，默认布局无法呈现五只以上。
                    confirmedLayout = confirmedParty.TotalEnemies > 4 ? (byte)1 : (byte)0;
                    confirmedBackground = (byte)(NativeEncounterCatalog.GetEnemy(GuideEncounterInput.MonsterId(selected))
                        ?.PreferredBackgroundId ?? 0);
                    confirmedBgm = null;
                    GuideEncounterInput.RequestBack();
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
                if (NativeEncounterLauncher.TryRequest(party, confirmedLayout, confirmedBackground, confirmedBgm))
                    Console.Error.WriteLine($"{Prefix} FIELD launch requested monster={party.Groups[0].MonsterId} background={confirmedBackground} bgm={confirmedBgm?.ToString() ?? "native"}");
            }
        };

    }

    private static bool Confirm(RecompContext ctx, uint resumePc, out bool confirmed)
    {
        uint r0 = ctx.R0, r1 = ctx.R1, r2 = ctx.R2, r3 = ctx.R3;
        uint r12 = ctx.R12, lr = ctx.R14, flags = ctx.CPSR;
        confirmed = false;
        if (!NativeDialogTools.ShowMessageAndChoice(ctx, Question, resumePc)) return false;
        Console.Error.WriteLine($"{Prefix} CONFIRM result={ctx.R0}");
        confirmed = NativeDialogTools.WasConfirmed(ctx);
        ctx.R0 = r0;
        ctx.R1 = r1;
        ctx.R2 = r2;
        ctx.R3 = r3;
        ctx.R12 = r12;
        ctx.R14 = lr;
        ctx.WriteCPSR(flags, 8);
        return true;
    }
}
