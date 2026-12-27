using LibRecomp.ARM9;
using NTRModern;
using RecompiledFuncs.ARM9;
using M = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental;

internal static partial class SoldierTrial
{
    private const uint Actors = 0x021A5EE8, Stride = 0xB0, List = 0x021A4A08;
    private const uint Soldier = 0x020E67F0 + 3 * 38 + 28;
    private static bool installed;
    private static readonly byte[] Uses = new byte[9];
    private static bool initialized, soldierPage;
    private static Buttons held;
    private static (uint Actor, uint Slot, uint Id)? pending;
    internal static bool Multiplayer;

    private static bool Hero(uint actor) => !Multiplayer && actor < 4 &&
        M.Peek<short>(Actors + actor * Stride + 2) == 0 &&
        M.Peek<byte>(Actors + actor * Stride + 0xAE) == 0 &&
        !BattleTransformHooks.Controls(actor);

    private static uint Skill(uint slot) => M.Peek<byte>(Soldier + slot);
    private static uint Record(uint slot) => 0x020E6D48 + Skill(slot) * 14;

    private static int Maximum(uint slot)
    {
        uint row = Record(slot);
        int step = M.Peek<byte>(row + 7);
        return step == 0 || Level < M.Peek<byte>(row + 4) ? 0 : Math.Min(99, M.Peek<byte>(row + 6) +
            (Level - M.Peek<byte>(row + 4)) / step);
    }

    private static bool SwitchPage(uint state)
    {
        Buttons keys = Keypad.Pressed & (Buttons.L | Buttons.R);
        bool pressed = (keys & ~held) != 0;
        held = keys;
        uint actor = M.Peek<uint>(0x021A5CB0);
        bool hero = Hero(actor);
        if (state == 0 || !hero)
        {
            soldierPage = false;
            if (hero) pending = null;
            return false;
        }
        if (state != 1 || !pressed) return false;
        if (!soldierPage && !CanOpen(2)) return false;
        soldierPage = !soldierPage;
        M.Poke<uint>(0x021A4820) = 0;
        return true;
    }

    private static uint BuildList(uint character)
    {
        if (!soldierPage || character != 0 || Multiplayer) return 0;
        return WriteSkills(2);
    }

    private static void Refill()
    {
        for (uint slot = 0; slot < 9; slot++) Uses[slot] = (byte)Maximum(slot);
        initialized = true;
    }

    private static uint WriteSkills(uint mask)
    {
        if (!initialized) Refill();
        uint count = 0;
        for (uint slot = 0; slot < 9; ++slot)
        {
            uint kind = M.Peek<byte>(Record(slot) + 8);
            if ((M.Peek<byte>(0x02106058 + kind) & mask) == 0) continue;
            byte required = M.Peek<byte>(Record(slot) + 4);
            if (Level < required && mask != 7) continue;
            uint entry = List + 16 * count++;
            M.Poke<uint>(entry) = Skill(slot);
            M.Poke<uint>(entry + 4) = slot;
            M.Poke<uint>(entry + 8) = Uses[slot];
            M.Poke<uint>(entry + 12) = Level < required ? required : 0u;
        }
        for (uint row = count; row < 9; row++)
            for (uint offset = 0; offset < 16; offset += 4)
                M.Poke<uint>(List + row * 16 + offset) = 0;
        return count;
    }

    internal static void Install()
    {
        if (installed) return;
        installed = true;
        InstallGrowth();
        InstallField();
        // Restore invalidates the selected command even if the actor index was reused.
        BattleTransformHooks.ResetLoadout += () =>
        {
            pending = null;
            held = Buttons.None;
            soldierPage = false;
            initialized = false;
            ResetGrowth();
            fieldPage = false;
            fieldHeld = Buttons.None;
        };
        SoldierTrialHooks.SwitchPage = SwitchPage;
        SoldierTrialHooks.BuildList = BuildList;
        SoldierTrialHooks.Maximum = (player, slot) =>
            soldierPage && player == 0 && slot < 9 ? Maximum(slot) : -1;
        SoldierTrialHooks.Selected = (address, slot) =>
        {
            uint actor = (address - Actors) / Stride;
            if (!Hero(actor)) return;
            uint id = M.Peek<ushort>(address + 0x2E);
            pending = soldierPage && slot < 9 && Skill(slot) == id && Uses[slot] > 0
                ? (actor, slot, id) : null;
        };
        var original = Funcs.Patches.FUN_0208F028;
        Funcs.Patches.FUN_0208F028 = ctx =>
        {
            if (!Recomp.HasPendingResume && !Recomp.IsUnwinding && pending is { } command &&
                ctx.R1 == command.Actor && ctx.R0 == command.Id && Hero(ctx.R1))
            {
                pending = null;
                ref byte left = ref Uses[command.Slot];
                ctx.R0 = left == 0 ? 0u : 1u;
                if (left > 0) --left;
                return;
            }
            original(ctx);
        };
    }
}
