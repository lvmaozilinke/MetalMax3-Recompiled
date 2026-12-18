using LibRecomp;
using NTRModern;
using NTRModern.ARM9;
using RecompiledFuncs.ARM9;

namespace MetalMax3.Experimental;

internal static class VehiclePassengerField
{
    public static void Install(Func<bool> isInBattle)
    {
        bool HiddenEntity(uint entity) =>
            !isInBattle() && IsHiddenEntity(entity);

        // The party refresh still updates movement, seats and the map queue
        // for every member.  Only the visual pieces of a duplicate rider are
        // switched off through the same setters the original inactive-row
        // branch uses, so status/buff/effect attachments cannot stay behind.
        var setSprite = Funcs.Original.FUN_0205DBB0;
        Funcs.Patches.FUN_0205DBB0 = ctx =>
        {
            if (HiddenEntity(ctx.R0 - 0x44))
            {
                ctx.R1 = 0;
                ctx.R2 = 0;
            }
            setSprite(ctx);
        };

        var setVisible = Funcs.Original.FUN_020BEF78;
        Funcs.Patches.FUN_020BEF78 = ctx =>
        {
            if (HiddenEntity(ctx.R0))
                ctx.R1 = 0;
            setVisible(ctx);
        };

        var attach = Funcs.Original.FUN_020BF094;
        Funcs.Patches.FUN_020BF094 = ctx =>
        {
            if (HiddenEntity(ctx.R0))
            {
                DetachAttached(ctx.R0);
                return;
            }
            attach(ctx);
        };

        var setEntityVisible = Funcs.Original.FUN_020C368C;
        Funcs.Patches.FUN_020C368C = ctx =>
        {
            if (HiddenEntity(ctx.R0))
                ctx.R1 = 0;
            setEntityVisible(ctx);
        };

        // The field renderer receives the sprite component, not the whole party object.
        Funcs.Patches.FUN_0202CDB0 = ctx =>
        {
            const uint firstPartySprite = 0x0219C9AC + 0x44;
            const uint partyObjectSize = 0x140;
            uint offset = ctx.R0 - firstPartySprite;
            if (!isInBattle() && offset < 3 * partyObjectSize &&
                offset % partyObjectSize == 0 && IsSharedMapSprite((int)(offset / partyObjectSize)))
                return;

            Funcs.Original.FUN_0202CDB0(ctx);
        };
    }

    private static void DetachAttached(uint entity)
    {
        if (Memory.Peek<uint>(entity + 0xDC) == 0) return;
        var ctx = new RecompContext(Processor.ARM9) { R0 = entity, R1 = 0, R14 = 0x02000000u };
        Funcs.FUN_0205D8C8(ctx);
    }

    private static bool IsHiddenEntity(uint entity)
    {
        const uint firstPartyEntity = 0x0219C9AC;
        const uint entitySize = 0x140;
        if (entity < firstPartyEntity || entity >= firstPartyEntity + 4 * entitySize)
            return false;
        uint offset = entity - firstPartyEntity;
        return offset % entitySize == 0 && IsSharedMapSprite((int)(offset / entitySize));
    }

    private static bool IsSharedMapSprite(int row)
    {
        const uint mapPartyOrder = 0x0219C12C;
        const uint mapVehicleAssignments = 0x0219F804;
        uint member = Memory.Peek<byte>(mapPartyOrder + (uint)row);
        if (member >= 3)
            return false;

        byte vehicle = Memory.Peek<byte>(mapVehicleAssignments + member);
        if (!VehiclePassengerHooks.CanShareNumberedVehicle(vehicle))
            return false;

        for (uint earlierRow = 0; earlierRow < row; earlierRow++)
        {
            uint earlierMember = Memory.Peek<byte>(mapPartyOrder + earlierRow);
            if (earlierMember < 3 && Memory.Peek<byte>(mapVehicleAssignments + earlierMember) == vehicle)
                return true;
        }
        return false;
    }
}
