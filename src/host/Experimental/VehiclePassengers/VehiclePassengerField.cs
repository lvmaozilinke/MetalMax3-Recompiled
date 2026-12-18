using NTRModern;
using NTRModern.ARM9;
using RecompiledFuncs.ARM9;

namespace MetalMax3.Experimental;

internal static class VehiclePassengerField
{
    public static void Install(Func<bool> isInBattle)
    {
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
