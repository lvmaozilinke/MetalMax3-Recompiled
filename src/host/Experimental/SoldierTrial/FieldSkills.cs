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

    private static uint MenuId(uint index) => index < 12 ? M.Peek<uint>(Menu + 0x98 + index * 4) : uint.MaxValue;
    // Strength also lists vehicles, which have their own overlapping ID space.
    private static uint StrengthId(uint index) =>
        index < 12 && M.Peek<uint>(Menu + 0xC8 + index * 4) == 1 ? MenuId(index) : uint.MaxValue;

    private static Command? fieldUse;
    private static bool Limited(uint slot) => M.Peek<byte>(Record(slot) + 5) != 0;
    private static bool IsFieldUse(LibRecomp.RecompContext ctx) =>
        Fresh && !Multiplayer && fieldUse is { } use && ctx.R0 == use.PlayerId && ctx.R2 == use.Slot && ctx.R1 == use.Id;

    private static void InstallField()
    {
        // Strength overview, with the lightning icon selected. R5 is the caller's redraw flag.
        var character = Funcs.Patches.FUN_02079164;
        Funcs.Patches.FUN_02079164 = ctx =>
        {
            bool overview = Fresh && !Multiplayer && ctx.R14 == 0x02082F7B;
            if (!overview) { character(ctx); return; }
            uint count = ctx.R1, start = ctx.R0;
            ushort original = M.Peek<ushort>(Keys);
            Buttons direction = memberClick != Buttons.None ? memberClick : (Buttons)original & (Buttons.L | Buttons.R);
            if (memberClick != Buttons.None) M.Poke<ushort>(Keys) = (ushort)memberClick;
            try { character(ctx); }
            finally
            {
                if (memberClick != Buttons.None && Fresh) M.Poke<ushort>(Keys) = original;
                memberClick = Buttons.None;
            }
            if (!Fresh) return;
            // Native navigation groups dogs with people. Only people have this page.
            if (managing && direction != Buttons.None && count is > 0 and <= 12 && ctx.R0 != start)
            {
                uint step = direction == Buttons.L ? count - 1 : 1;
                for (int i = 0; i < count && !Human(StrengthId(ctx.R0)); i++)
                    ctx.R0 = (ctx.R0 + step) % count;
            }
            bool keepManager = managing, keepChoice = choice >= 0;
            uint previousOwner = owner;
            bool human = Focus(StrengthId(ctx.R0));
            if (keepManager && human)
            {
                managing = true;
                if (previousOwner != owner)
                {
                    choice = keepChoice ? job : -1;
                    Publish();
                }
                return;
            }
            if (ctx.R5 != 0 || !human || M.Peek<uint>(Menu + 0x30) != 1)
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
                          Focus(MenuId(M.Peek<uint>(Menu + 0x20)));
            if (ctx.R14 == 0x02082991) detailMenu = active ? M.Peek<uint>(Menu + 0x50) : uint.MaxValue;
            if (active && fieldPage && M.Peek<byte>(Menu) != 0 && !HasLearnedSkill())
            {
                // No row on the empty strength page can be highlighted or inspected.
                ushort keys = M.Peek<ushort>(Keys), heldKeys = M.Peek<ushort>(Keys + 2);
                const ushort blocked = (ushort)(Buttons.Up | Buttons.Down | Buttons.A);
                M.Poke<ushort>(Keys) = (ushort)(keys & ~blocked);
                M.Poke<ushort>(Keys + 2) = (ushort)(heldKeys & ~blocked);
                try { navigate(ctx); }
                finally { if (Fresh) M.Poke<ushort>(Keys + 2) = heldKeys; }
            }
            else navigate(ctx);
            if (!active || !Fresh || !ToggleField(M.Peek<byte>(Menu) == 0 ? 1u : 7u)) return;
            M.Poke<uint>(Menu + 0x1C) = 1;
            M.Poke<uint>(Menu + 0x30) = 0;
            ctx.R0 = 0;
        };

        var build = Funcs.Patches.FUN_0207C108;
        Funcs.Patches.FUN_0207C108 = ctx =>
        {
            if (Fresh && (!Focus(ctx.R0) || ctx.R14 is 0x02082903 or 0x0207D6FB))
            {
                fieldPage = false;
                fieldHeld = Buttons.None;
            }
            if (Fresh) fieldUse = null;
            build(ctx);
        };

        // At this call the native list is complete but its rows have not been copied
        // into the window. SP+8 holds the original filter (1 field, 7 strength).
        var name = Funcs.Patches.FUN_0203C1A0;
        Funcs.Patches.FUN_0203C1A0 = ctx =>
        {
            if (Fresh && fieldPage && !Suppressed(owner) && !Multiplayer && ctx.R14 == 0x0207C1D7 && ctx.R1 == Player(owner))
            {
                uint mask = M.Peek<uint>(ctx.R13 + 8);
                if (mask is 1 or 7) WriteSkills(mask);
            }
            name(ctx);
        };

        var maximum = Funcs.Patches.FUN_02076AA4;
        Funcs.Patches.FUN_02076AA4 = ctx =>
        {
            if (Fresh && fieldPage && !Suppressed(owner) && !Multiplayer && ctx.R14 == 0x0207C225 && ctx.R0 == owner && ctx.R1 < 9)
                ctx.R0 = (uint)Maximum(ctx.R1);
            else maximum(ctx);
        };

        // At 0207C274 R0 is the window command (1), R4 points to the last
        // halfword of the temporary layout. Only change its display fields.
        var show = Funcs.Patches.FUN_020B4C30;
        Funcs.Patches.FUN_020B4C30 = ctx =>
        {
            if (Fresh && !Multiplayer && ctx.R14 == 0x0207C279 && M.Peek<uint>(ctx.R13) == owner && Human(owner))
            {
                uint layout = ctx.R4 - 0x76;
                if (fieldPage) M.Poke<ushort>(layout + 0x0E) = (ushort)JobRow;
                M.Poke<ushort>(layout + 0x74) = (ushort)(fieldPage ? 2 : 1);
                M.Poke<ushort>(layout + 0x76) = (ushort)(Suppressed(owner) ? 1 : 2);
            }
            show(ctx);
        };

        var use = Funcs.Patches.FUN_0208083C;
        Funcs.Patches.FUN_0208083C = ctx =>
        {
            if (Fresh) fieldUse = fieldPage && !Suppressed(owner) && !Multiplayer && ctx.R0 == owner && ctx.R2 < 9 &&
                Skill(ctx.R2) == ctx.R1 ? new(owner, ctx.R2, ctx.R1, Uses, Limited(ctx.R2)) : null;
            use(ctx);
        };
        var read = Funcs.Patches.FUN_0207C2C0;
        Funcs.Patches.FUN_0207C2C0 = ctx =>
        {
            if (IsFieldUse(ctx)) ctx.R0 = fieldUse!.Limited ? fieldUse.Pool[ctx.R2] : 1u;
            else read(ctx);
        };
        var spend = Funcs.Patches.FUN_0207C294;
        Funcs.Patches.FUN_0207C294 = ctx =>
        {
            if (!IsFieldUse(ctx)) { spend(ctx); return; }
            if (fieldUse!.Limited && fieldUse.Pool[ctx.R2] != 0) fieldUse.Pool[ctx.R2]--;
        };

        var rest = Funcs.Patches.FUN_02076AF8;
        Funcs.Patches.FUN_02076AF8 = ctx =>
        {
            rest(ctx);
            if (!Fresh || Multiplayer) return;
            for (uint i = 0; i < 4; ++i)
            {
                uint id = M.Peek<byte>(0x0219F7F4 + i);
                if (Human(id) && (M.Peek<byte>(Player(id) + 14) & 1) == 0)
                    ForMember(id, Refill);
            }
        };
    }
}
