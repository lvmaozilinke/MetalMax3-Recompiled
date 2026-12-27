using LibRecomp.ARM9;
using NTRModern;
using RecompiledFuncs.ARM9;
using M = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental;

internal static partial class SoldierTrial
{
    private const uint Menu = 0x021A47F0;
    private static bool fieldPage;
    private static Buttons fieldHeld;
    private static bool Fresh => !Recomp.HasPendingResume && !Recomp.IsUnwinding;

    private static bool ToggleField(uint mask)
    {
        Buttons keys = Keypad.Pressed & (Buttons.Left | Buttons.Right);
        bool edge = (keys & ~fieldHeld) != 0;
        fieldHeld = keys;
        if (!edge || keys == (Buttons.Left | Buttons.Right)) return false;
        if (!fieldPage && !CanOpen(mask)) return false;
        fieldPage = !fieldPage;
        return true;
    }

    private static bool IsHero(uint index) => index < 4 && M.Peek<uint>(Menu + 0x98 + index * 4) == 0;

    private static void InstallField()
    {
        // Strength overview, with the lightning icon selected. R5 is the caller's redraw flag.
        var character = Funcs.Patches.FUN_02079164;
        Funcs.Patches.FUN_02079164 = ctx =>
        {
            bool overview = Fresh && !Multiplayer && ctx.R14 == 0x02082F7B;
            character(ctx);
            if (!overview || !Fresh) return;
            if (ctx.R5 != 0 || !IsHero(ctx.R0) || M.Peek<uint>(Menu + 0x30) != 1)
            {
                fieldPage = false;
                fieldHeld = Buttons.None;
            }
            else if (ToggleField(7)) ctx.R5 = 1;
        };

        // Both skill detail screens use one physical nine-row buffer. Never let the
        // original confirmation path index a second block past it.
        var navigate = Funcs.Patches.FUN_020790E4;
        Funcs.Patches.FUN_020790E4 = ctx =>
        {
            bool active = Fresh && !Multiplayer && ctx.R14 == 0x02082991 &&
                          IsHero(M.Peek<uint>(Menu + 0x20));
            navigate(ctx);
            if (!active || !Fresh || !ToggleField(M.Peek<byte>(Menu) == 0 ? 1u : 7u)) return;
            M.Poke<uint>(Menu + 0x1C) = 1;
            M.Poke<uint>(Menu + 0x30) = 0;
            ctx.R0 = 0;
        };

        var build = Funcs.Patches.FUN_0207C108;
        Funcs.Patches.FUN_0207C108 = ctx =>
        {
            if (Fresh && (ctx.R0 != 0 || Multiplayer || ctx.R14 is 0x02082903 or 0x0207D6FB))
            {
                fieldPage = false;
                fieldHeld = Buttons.None;
            }
            build(ctx);
        };

        // At this call the native list is complete but its rows have not been copied
        // into the window. SP+8 holds the original filter (1 field, 7 strength).
        var name = Funcs.Patches.FUN_0203C1A0;
        Funcs.Patches.FUN_0203C1A0 = ctx =>
        {
            if (Fresh && fieldPage && !Multiplayer && ctx.R14 == 0x0207C1D7 && ctx.R1 == 0x021A0BCC)
            {
                uint mask = M.Peek<uint>(ctx.R13 + 8);
                if (mask is 1 or 7) WriteSkills(mask);
            }
            name(ctx);
        };

        var maximum = Funcs.Patches.FUN_02076AA4;
        Funcs.Patches.FUN_02076AA4 = ctx =>
        {
            if (Fresh && fieldPage && !Multiplayer && ctx.R14 == 0x0207C225 && ctx.R0 == 0 && ctx.R1 < 9)
                ctx.R0 = (uint)Maximum(ctx.R1);
            else maximum(ctx);
        };

        // At 0207C274 R0 is the window command (1), R4 points to the last
        // halfword of the temporary layout. Only change its display fields.
        var show = Funcs.Patches.FUN_020B4C30;
        Funcs.Patches.FUN_020B4C30 = ctx =>
        {
            if (Fresh && !Multiplayer && ctx.R14 == 0x0207C279 && M.Peek<uint>(ctx.R13) == 0)
            {
                uint layout = ctx.R4 - 0x76;
                if (fieldPage) M.Poke<ushort>(layout + 0x0E) = 3;
                M.Poke<ushort>(layout + 0x74) = (ushort)(fieldPage ? 2 : 1);
                M.Poke<ushort>(layout + 0x76) = 2;
            }
            show(ctx);
        };

        var rest = Funcs.Patches.FUN_02076AF8;
        Funcs.Patches.FUN_02076AF8 = ctx =>
        {
            rest(ctx);
            if (!Fresh || Multiplayer || (M.Peek<byte>(0x021A0BDA) & 1) != 0) return;
            for (uint i = 0; i < 4; ++i)
                if (M.Peek<byte>(0x0219F7F4 + i) == 0) { Refill(); break; }
        };
    }
}


