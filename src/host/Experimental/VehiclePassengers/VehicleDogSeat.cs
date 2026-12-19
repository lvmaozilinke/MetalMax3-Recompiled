using LibRecomp.ARM9;
using NDSRenderer;
using NTRModern;
using NTRModern.ARM9;
using RecompiledFuncs.ARM9;

namespace MetalMax3.Experimental;

internal static class VehicleDogSeat
{
    private const int OnFoot = VehicleBattleTargets.OnFoot;
    private const uint PendingSeats = 0x021A4830;
    private const uint CommittedSeats = 0x0219F804;
    private static bool s_menuOpen;
    private static bool s_xWasDown;
    private static int s_previewVehicle = OnFoot;
    private static int s_vehicle = OnFoot;
    private static TopOverlay? s_overlay;
    private static int s_overlayVehicle = int.MinValue;

    public static int Vehicle => s_vehicle;

    public static void Reset()
    {
        s_vehicle = OnFoot;
        s_previewVehicle = OnFoot;
        s_menuOpen = false;
    }

    public static void Install()
    {
        Reset();
        var openMenu = Funcs.Original.FUN_02080DE0;
        Funcs.Patches.FUN_02080DE0 = ctx =>
        {
            bool partyRideMenu = VehiclePassengerHooks.Enabled && ctx.R14 == 0x0206789F;
            if (partyRideMenu && !Recomp.HasPendingResume)
            {
                s_previewVehicle = s_vehicle;
                s_xWasDown = false;
            }
            s_menuOpen = partyRideMenu;
            try { openMenu(ctx); }
            finally { s_menuOpen = false; }
        };

        var commitSeats = Funcs.Original.FUN_020611D4;
        Funcs.Patches.FUN_020611D4 = ctx =>
        {
            if (s_menuOpen && ctx.R14 == 0x02081673 && !Recomp.HasPendingResume)
            {
                // The original confirmation has already copied the accepted seats.
                // Hide the extra row while the map's boarding animation runs.
                Span<sbyte> humanSeats = stackalloc sbyte[3];
                ReadSeats(CommittedSeats, CommittedSeats, humanSeats);
                s_vehicle = Validate(s_previewVehicle, humanSeats);
                s_menuOpen = false;
            }
            commitSeats(ctx);
        };
    }

    public static TopOverlay? UpdateMenu()
    {
        if (!s_menuOpen || Memory.Peek<uint>(0x021A4838) != 0xF ||
            !PartyHasDog())
            return null;

        bool xDown = (Memory.Peek<ushort>(0x0212919A) & 0x400) != 0;
        Span<sbyte> humanSeats = stackalloc sbyte[3];
        ReadSeats(PendingSeats, CommittedSeats, humanSeats);
        int pending = Validate(s_previewVehicle, humanSeats);
        if (xDown && !s_xWasDown)
            s_previewVehicle = pending = Next(pending, humanSeats);
        s_xWasDown = xDown;

        if (s_overlayVehicle != pending)
        {
            s_overlayVehicle = pending;
            s_overlay = DrawChoice(pending);
        }
        return s_overlay;
    }

    private static bool PartyHasDog()
    {
        int character = Memory.Peek<sbyte>(0x0219F7F7);
        return character is >= 0 and < 10 &&
            Memory.Peek<byte>(0x021A0BD8 + (uint)character * 0x70) == 0xF;
    }

    private static void ReadSeats(uint pending, uint current, Span<sbyte> destination)
    {
        for (uint i = 0; i < destination.Length; i++)
        {
            sbyte seat = Memory.Peek<sbyte>(pending + i);
            destination[(int)i] = seat == -2 ? Memory.Peek<sbyte>(current + i) : seat;
        }
    }

    internal static int Validate(int vehicle, ReadOnlySpan<sbyte> humans) =>
        VehiclePassengerHooks.CanShareNumberedVehicle(vehicle) && humans.Contains((sbyte)vehicle)
            ? vehicle
            : OnFoot;

    internal static int Next(int vehicle, ReadOnlySpan<sbyte> humans)
    {
        for (int candidate = vehicle + 1; candidate < VehiclePassengerHooks.MaxVehicleSlots; candidate++)
            if (Validate(candidate, humans) == candidate) return candidate;
        return OnFoot;
    }

    // Compact standalone glyphs keep this extension on the DS screen in any layout.
    private static readonly byte[][] Digits =
    [
        [7,5,5,5,7], [2,6,2,2,7], [7,1,7,4,7], [7,1,7,1,7], [5,5,7,1,1],
        [7,4,7,1,7], [7,4,7,5,7], [7,1,1,1,1], [7,5,7,5,7], [7,5,7,1,7]
    ];

    private static TopOverlay DrawChoice(int vehicle)
    {
        const int width = 96;
        uint[] pixels = new uint[width * 13];
        Array.Fill(pixels, 0xFFCCD5AF);
        for (int y = 1; y < 12; y++)
            pixels.AsSpan(y * width + 1, width - 2).Fill(0xFF2A391E);

        void Draw(int x, int y, int columns, ReadOnlySpan<byte> rows)
        {
            for (int row = 0; row < rows.Length; row++)
                for (int column = 0; column < columns; column++)
                    if ((rows[row] & (1 << (columns - 1 - column))) != 0)
                        pixels[(y + row) * width + x + column] = 0xFFFFFFFF;
        }

        Draw(27, 4, 3, [5, 5, 2, 5, 5]); // X
        Draw(36, 2, 8, [0x28,0xD8,0x2F,0xAA,0x6A,0xAA,0x2E,0x28,0x78]); // 狗
        if (vehicle == OnFoot)
        {
            Draw(54, 4, 3, [0, 0, 7, 0, 0]);
            Draw(60, 4, 3, [0, 0, 7, 0, 0]);
        }
        else
        {
            int number = vehicle + 1;
            Draw(54, 4, 3, Digits[number / 10]);
            Draw(60, 4, 3, Digits[number % 10]);
        }
        return new TopOverlay(width, 158, pixels);
    }
}
