using LibRecomp.ARM9;
using NTRModern;
using RecompiledFuncs.ARM9;
using M = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental;

internal static partial class SoldierTrial
{
    private const uint Actors = 0x021A5EE8, Stride = 0xB0, List = 0x021A4A08;
    private static readonly string[] Names = ["猎人", "机械师", "士兵", "护士", "摔跤手", "艺术家"];
    private sealed class Progression
    {
        internal uint Exp;
        internal readonly byte[] Remaining = new byte[9];
        internal bool Initialized;
    }
    private sealed class Member
    {
        internal int Job = 2;
        internal readonly Progression[] Jobs = Names.Select(_ => new Progression()).ToArray();
    }

    // The menu and skill list are shared. Progress follows the player record, not party order.
    private static readonly Member[] Members = Enumerable.Range(0, 9).Select(_ => new Member()).ToArray();
    private static uint owner;
    private static int job { get => Members[owner].Job; set => Members[owner].Job = value; }
    private static Progression[] Jobs => Members[owner].Jobs;
    private static uint Player(uint id) => 0x021A0BCC + 0x70 * id;
    private static bool Human(uint id) => !Multiplayer && id < Members.Length &&
        M.Peek<byte>(Player(id) + 12) is <= 6 or >= 9 and <= 14;
    private static uint ActorId(uint actor) => M.Peek<ushort>(Actors + actor * Stride + 2);
    private static bool Focus(uint id)
    {
        if (!Human(id)) return false;
        if (owner != id)
        {
            CloseManager();
            fieldPage = battleSubPage = false;
            fieldHeld = Buttons.None;
            owner = id;
        }
        return true;
    }

    private static void ForMember(uint id, Action action)
    {
        uint previous = owner;
        owner = id;
        try { action(); }
        finally { owner = previous; }
    }

    private static Progression Current => Jobs[job];
    private static byte[] Uses => Current.Remaining;

    private static bool installed;
    private static bool dedup;
    internal static bool SameJob(byte primary, int secondary) =>
        (primary == 0 ? 1 : primary >= 9 ? primary - 8 : primary) == secondary + 1;

    private static bool Suppressed(uint id) => dedup && SameJob(M.Peek<byte>(Player(id) + 12), Members[id].Job);

    // Native checks run for arbitrary party members. Never change the menu owner here.
    internal static bool HasPassive(uint player, uint skill)
    {
        uint id = (player - Player(0)) / 0x70;
        if (!installed || !Human(id) || Player(id) != player || Suppressed(id)) return false;
        var member = Members[id];
        int level = Growth ? LevelAt(member.Jobs[member.Job].Exp) : 60;
        uint row = RowFor(member.Job, id);
        for (uint slot = 0; slot < 9; slot++)
            if (SkillAt(row, slot) == skill && M.Peek<byte>(0x020E6D48 + skill * 14 + 8) == 3)
                return level >= M.Peek<byte>(0x020E6D48 + skill * 14 + 4);
        return false;
    }
    private static bool battleSubPage;
    private static Buttons held;
    private sealed record Command(uint PlayerId, uint Slot, uint Id, byte[] Pool, bool Limited);
    private static readonly Command?[] pending = new Command?[4];
    internal static bool Multiplayer;

    // The merged ROM can replace +0x2E with a weapon command after selection.
    // Match the same source the native caller used, before it changes the action again.
    private static bool MatchesAction(uint actor, uint id, uint lr)
    {
        uint address = Actors + actor * Stride;
        return lr switch
        {
            // Armor checks can change +0x2B to -2 before the native debit.
            0x0209094D => M.Peek<byte>(address + 0x32) == id,
            0x0208FBF7 or 0x02090A85 => M.Peek<ushort>(address + 0x2E) == id,
            _ => false
        };
    }

    private static bool Eligible(uint actor) => !Multiplayer && actor < 4 &&
        Human(ActorId(actor)) &&
        M.Peek<byte>(Actors + actor * Stride + 0xAE) == 0 &&
        !BattleTransformHooks.Controls(actor);

    private static uint JobRow => RowFor(job);
    private static uint RowFor(int index) => RowFor(index, owner);
    private static uint RowFor(int index, uint id) => (uint)(index + 1) + (M.Peek<byte>(Player(id) + 12) >= 9 ? 8u : 0u);
    private static uint Skill(uint slot) => SkillAt(JobRow, slot);
    private static uint SkillAt(uint row, uint slot) => M.Peek<byte>(0x020E67F0u + row * 38 + 28 + slot);
    private static uint Record(uint slot) => 0x020E6D48 + Skill(slot) * 14;

    private static int Maximum(uint slot) => MaximumAt(Record(slot), Level);
    internal static int BattleUseLimit(int skillId, int level)
    {
        if (skillId is < 1 or > 76) return 0;
        uint record = 0x020E6D48u + (uint)skillId * 14;
        return M.Peek<byte>(record + 5) == 0 ? 0 : MaximumAt(record, level);
    }

    private static int MaximumAt(uint row, int level)
    {
        int step = M.Peek<byte>(row + 7);
        return step == 0 || level < M.Peek<byte>(row + 4) ? 0 : Math.Min(99, M.Peek<byte>(row + 6) +
            (level - M.Peek<byte>(row + 4)) / step);
    }

    private static bool SwitchPage(uint state)
    {
        Buttons keys = Keypad.Pressed & (Buttons.L | Buttons.R | Buttons.Left | Buttons.Right);
        bool pressed = (keys & ~held) != 0;
        held = keys;
        uint actor = M.Peek<uint>(0x021A5CB0);
        bool eligible = Eligible(actor) && Focus(ActorId(actor));
        if (state == 0 || !eligible || Suppressed(owner))
        {
            battleSubPage = false;
            if (actor < 4) pending[actor] = null;
            return false;
        }
        if (state != 1 || !pressed) return false;
        if (!battleSubPage && !CanOpen(2)) return false;
        battleSubPage = !battleSubPage;
        M.Poke<uint>(0x021A4820) = 0;
        return true;
    }

    private static uint BuildList(uint character)
    {
        if (!battleSubPage || character != owner || Multiplayer || Suppressed(owner)) return 0;
        return WriteSkills(2);
    }

    private static void Refill()
    {
        for (uint slot = 0; slot < 9; slot++) Uses[slot] = (byte)Maximum(slot);
        Current.Initialized = true;
    }

    private static bool HasLearnedSkill()
    {
        for (uint i = 0; i < 9; i++)
            if (Level >= M.Peek<byte>(Record(i) + 4)) return true;
        return false;
    }

    private static uint WriteSkills(uint mask)
    {
        if (!Current.Initialized) Refill();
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
        if (mask == 7 && !HasLearnedSkill()) count = 0;
        for (uint row = count; row < 9; row++)
            for (uint offset = 0; offset < 16; offset += 4)
                M.Poke<uint>(List + row * 16 + offset) = 0;
        return count;
    }

    internal static void Install(bool enabled = false, bool deduplicate = false)
    {
        if (installed) return;
        installed = true;
        dedup = deduplicate;
        SoldierTrialHooks.HasPassive = HasPassive;
        InstallMotions();
        Growth |= enabled;
        InstallGrowth();
        InstallField();
        InstallManager();
        // Restore invalidates the selected command even if the actor index was reused.
        BattleTransformHooks.ResetLoadout += () =>
        {
            Array.Clear(pending);
            Array.Clear(playing);
            held = Buttons.None;
            battleSubPage = false;
            CloseManager();
            fieldUse = null;
            ResetGrowth();
            ApplySnapshot();
            fieldPage = false;
            fieldHeld = Buttons.None;
        };
        SoldierTrialHooks.SwitchPage = SwitchPage;
        SoldierTrialHooks.BuildList = BuildList;
        SoldierTrialHooks.Maximum = (player, slot) =>
            battleSubPage && !Suppressed(owner) && player == owner && slot < 9 ? Maximum(slot) : -1;
        SoldierTrialHooks.Selected = (address, slot) =>
        {
            uint actor = (address - Actors) / Stride;
            if (actor >= pending.Length || address != Actors + actor * Stride) return;
            pending[actor] = null;
            if (!Eligible(actor) || Suppressed(owner)) return;
            uint id = M.Peek<ushort>(address + 0x2E);
            pending[actor] = battleSubPage && ActorId(actor) == owner && slot < 9 && Skill(slot) == id &&
                Level >= M.Peek<byte>(Record(slot) + 4)
                ? new(owner, slot, id, Uses, Limited(slot)) : null;
        };
        var original = Funcs.Patches.FUN_0208F028;
        Funcs.Patches.FUN_0208F028 = ctx =>
        {
            // A selected skill is charged once, at whichever execution path consumes it.
            if (Fresh && ctx.R1 < 4 && pending[ctx.R1] is { } command &&
                ActorId(ctx.R1) == command.PlayerId && ctx.R0 == command.Id && Eligible(ctx.R1) &&
                MatchesAction(ctx.R1, command.Id, ctx.R14))
            {
                pending[ctx.R1] = null;
                if (!command.Limited) { ctx.R0 = 1; return; }
                ref byte left = ref command.Pool[command.Slot];
                ctx.R0 = left == 0 ? 0u : 1u;
                if (left > 0) --left;
                return;
            }
            original(ctx);
        };
    }
}
