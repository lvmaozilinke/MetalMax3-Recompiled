using LibRecomp;
using NTRModern.ARM9;

namespace MetalMax3.Experimental;

internal static partial class VehiclePassengerCombat
{
    private static int VehicleSlot(int id)
    {
        for (int i = 0; i < VehicleSlots; i++)
            if (AllocatedVehicle(i) == id) return i + FirstVehicle;
        return -1;
    }

    internal static bool DrawDogOnlyTank(RecompContext ctx, Action<RecompContext> draw)
    {
        int id = DogVehicle();
        if (id < 0 || ctx.R0 == 0 || FindRider(id) >= 0 || Transfers[id].HasValue) return false;
        int slot = VehicleSlot(id);
        if (slot < 0) return false;
        uint skin = ReadModel(slot);
        if (skin == 0 || skin == ctx.R0) return false;
        DrawTankAt(ctx, draw, skin);
        return true;
    }

    private static void DrawTankAt(RecompContext ctx, Action<RecompContext> draw, uint skin)
    {
        uint anchor = ctx.R0;
        // 只借用站位，保留车体自己的方向和缩放。狗和人类的变换矩阵不能整块覆盖车体。
        Span<uint> xyz = stackalloc uint[3];
        for (int i = 0; i < xyz.Length; i++)
        {
            uint offset = 0x54 + (uint)i * 4;
            xyz[i] = Memory.Peek<uint>(skin + offset);
            Memory.Poke<uint>(skin + offset) = Memory.Peek<uint>(anchor + offset);
        }
        ctx.R0 = skin;
        try
        {
            draw(ctx);
        }
        finally
        {
            ctx.R0 = anchor;
            for (int i = 0; i < xyz.Length; i++)
                Memory.Poke<uint>(skin + 0x54 + (uint)i * 4) = xyz[i];
        }
    }
}
