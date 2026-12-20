using LibRecomp.ARM9;
using NTRModern;
using NTRModern.ARM9;
using RecompiledFuncs.ARM9;

namespace MetalMax3.Experimental;

internal static class VehiclePassengerField
{
    private const uint FirstPartyObject = 0x0219C9AC;
    private const uint FirstVehicleObject = 0x0219CEAC;
    private const uint ObjectSize = 0x140;
    private const uint SpriteOffset = 0x44;
    private const uint SpriteResource = 0x68;
    private const uint PartySize = 4;
    private const uint VehicleAssignments = 0x0219F804;
    private const uint DogSeat = 0x0219F808;
    private const uint FollowMode = 0x12C;
    private const uint FollowDelay = 0x130;

    public static void Install(Func<bool> isInBattle)
    {
        var animateSprite = Funcs.Original.FUN_0202CC0C;
        Funcs.Patches.FUN_0202CC0C = ctx =>
        {
            uint offset = ctx.R0 - (FirstPartyObject + SpriteOffset);
            if (!Recomp.HasPendingResume && !isInBattle() && offset < PartySize * ObjectSize &&
                offset % ObjectSize == 0)
            {
                uint row = offset / ObjectSize;
                uint visibleRow = FindVisibleRow(row);
                if (visibleRow != row)
                {
                    uint visibleSprite = FirstPartyObject + visibleRow * ObjectSize + SpriteOffset;
                    // Identical vehicles share mutable animation data. Only the visible
                    // rider can update it, while every rider still follows the path.
                    if (Memory.Peek<uint>(ctx.R0 + SpriteResource) ==
                        Memory.Peek<uint>(visibleSprite + SpriteResource))
                        return;
                }
            }

            animateSprite(ctx);
        };

        // Re-evaluate the render group from native seating and party order on every draw.
        // Native transitions still initialize every entity and its attachments.
        Funcs.Patches.FUN_0202CDB0 = ctx =>
        {
            uint offset = ctx.R0 - (FirstPartyObject + SpriteOffset);
            if (!isInBattle() && offset < PartySize * ObjectSize &&
                offset % ObjectSize == 0 && IsSharedMapSprite(offset / ObjectSize))
                return;

            Funcs.Original.FUN_0202CDB0(ctx);
        };

        var followPath = Funcs.Original.FUN_020C2718;
        Funcs.Patches.FUN_020C2718 = ctx =>
        {
            uint entity = ctx.R0;
            if (isInBattle() || !TryGetFollowRow(entity, out uint row) ||
                (Memory.Peek<ushort>(entity + FollowMode) & ~0x08) != 0 ||
                Memory.Peek<uint>(entity + 0xE0) != 0)
            {
                followPath(ctx);
                return;
            }

            uint hiddenRows = 0;
            for (uint earlierRow = 1; earlierRow < row; earlierRow++)
            {
                if (IsSharedMapSprite(earlierRow))
                    hiddenRows++;
            }
            if (hiddenRows == 0)
            {
                followPath(ctx);
                return;
            }

            // Keep the stock distance for the formation slot, including the
            // distance from the last party member to a towed vehicle.
            uint lastPartyRow = Math.Min(row, PartySize - 1);
            int skippedDelay = ReadFollowDelay(lastPartyRow) - ReadFollowDelay(lastPartyRow - hiddenRows);
            ref ushort target = ref Memory.Poke<ushort>(entity + FollowDelay);
            ushort originalTarget = target;
            target = (ushort)Math.Clamp(originalTarget - skippedDelay, 0, originalTarget);
            try
            {
                followPath(ctx);
            }
            finally
            {
                // The current delay continues to advance through the native path history.
                // Only the goal is projected for this update.
                target = originalTarget;
            }
        };
    }

    private static ushort ReadFollowDelay(uint row) =>
        Memory.Peek<ushort>(FirstPartyObject + row * ObjectSize + FollowDelay);

    private static bool TryGetFollowRow(uint entity, out uint row)
    {
        uint offset = entity - FirstPartyObject;
        if (offset >= ObjectSize && offset < PartySize * ObjectSize && offset % ObjectSize == 0)
        {
            row = offset / ObjectSize;
            return true;
        }

        uint towedVehicle = Memory.Peek<byte>(VehicleAssignments + 3);
        row = PartySize;
        return towedVehicle < VehiclePassengerHooks.MaxVehicleSlots &&
            entity == FirstVehicleObject + towedVehicle * ObjectSize;
    }

    private static bool IsSharedMapSprite(uint row) => FindVisibleRow(row) != row;

    private static uint FindVisibleRow(uint row)
    {
        const uint mapPartyOrder = 0x0219C12C;
        uint member = Memory.Peek<byte>(mapPartyOrder + row);
        if (member == VehicleDogRowHooks.DogPartyIndex)
        {
            // 狗（队伍第 4 位）骑在别人的车上时跟着那辆车走：隐藏自己的地图实体，
            // 由同车人类的实体绘制车辆。狗的座位在独立的 0x0219F808 字节。
            int dogVehicle = Memory.Peek<sbyte>(DogSeat);
            if (!VehiclePassengerHooks.CanShareNumberedVehicle(dogVehicle))
                return row;

            for (uint earlierRow = 0; earlierRow < row; earlierRow++)
            {
                uint earlierMember = Memory.Peek<byte>(mapPartyOrder + earlierRow);
                if (earlierMember < 3 && Memory.Peek<byte>(VehicleAssignments + earlierMember) == dogVehicle)
                    return earlierRow;
            }
            return row;
        }
        if (member >= 3)
            return row;

        byte vehicle = Memory.Peek<byte>(VehicleAssignments + member);
        if (!VehiclePassengerHooks.CanShareNumberedVehicle(vehicle))
            return row;

        for (uint earlierRow = 0; earlierRow < row; earlierRow++)
        {
            uint earlierMember = Memory.Peek<byte>(mapPartyOrder + earlierRow);
            if (earlierMember < 3 && Memory.Peek<byte>(VehicleAssignments + earlierMember) == vehicle)
                return earlierRow;
        }
        return row;
    }
}
