using LibRecomp.ARM9;
using NTRModern.ARM9;
using RecompiledFuncs.ARM9;

namespace MetalMax3.Experimental;

/// <summary>按实际车辆记录已确认的连射指令，同步快捷攻击和手动展开时的光标。</summary>
internal static class BattleAttackMemory
{
    private const uint Menu = 0x021A47F0;
    private const uint Keys = 0x0212919A;
    private const uint Battle = 0x021A5C98;
    private const uint Actor = Battle + 0x18;
    private const uint Combatants = 0x021A5EE8;
    private const uint Stride = 0xB0;
    private const uint AttackRows = 0x021A4A08;
    // 数组下标是实际战车编号。同一辆车的乘员共用记忆，两辆车互不影响。
    private readonly record struct RememberedAttack(uint Id, uint Equipment);
    private static readonly RememberedAttack[] BattleMemory = new RememberedAttack[15];
    private static readonly RememberedAttack[] SessionMemory = new RememberedAttack[15];
    private static uint s_candidate;
    private static uint s_candidateActor = uint.MaxValue;
    private static int s_installed;
    private static uint s_actor = uint.MaxValue;
    private static uint s_previewWidget;
    private static uint s_previewItemLookup;
    public static int Mode { get; set; }

    public static void ResetBattle()
    {
        Array.Clear(BattleMemory);
        s_candidate = 0;
        s_candidateActor = uint.MaxValue;
        s_actor = uint.MaxValue;
        s_previewWidget = 0;
        s_previewItemLookup = 0;
    }

    public static void Install()
    {
        if (Volatile.Read(ref s_installed) != 0 || Interlocked.Exchange(ref s_installed, 1) != 0) return;
        var choose = Funcs.Patches.FUN_02035AE4;
        Funcs.Patches.FUN_02035AE4 = ctx =>
        {
            if (Mode != 0 && ctx.R14 == 0x02084409 && !Recomp.HasPendingResume)
            {
                uint row = AttackRows + (Get(0x28) * 9 + Get(0x30)) * 16;
                uint id = Memory.Peek<uint>(row);
                s_candidateActor = Memory.Peek<uint>(Actor);
                s_candidate = Memory.Peek<uint>(row + 8) == 3 && id is >= 0x40 and <= 0x43 ? id : 0;
            }
            if (Mode != 0 && ctx.R14 == 0x0206D4A1 && s_previewWidget != 0 && Get(0x50) == 1 &&
                ctx.R1 != 0 && ctx.R1 == Remembered())
                s_previewItemLookup = ctx.R0;
            choose(ctx);
        };

        var update = Funcs.Patches.FUN_02024C38;
        Funcs.Patches.FUN_02024C38 = ctx =>
        {
            bool tick = ctx.R14 == 0x02024B83;
            update(ctx);
            if (!tick || Recomp.IsUnwinding || Mode == 0) return;
            ObserveActor();
            if (s_actor < 3 && Get(0x50) == 1 && Get(0x48) == 1 && Get(0x78) == 4 &&
                Get(0x30) == 0 && (Memory.Peek<ushort>(Keys) & 1) != 0)
            {
                s_candidateActor = s_actor;
                s_candidate = Remembered();
                if (s_candidate != 0)
                {
                    // 把连射指令交给原版 0x83 路径直接选敌，不打开武器列表。
                    Memory.Poke<uint>(AttackRows) = s_candidate;
                    Memory.Poke<uint>(AttackRows + 4) = 0;
                    Memory.Poke<uint>(AttackRows + 8) = 3;
                    Memory.Poke<uint>(Menu + 0x50) = 0x83;
                    Memory.Poke<ushort>(Keys) &= 0xFFFE;
                }
            }
        };

        var preview = Funcs.Patches.FUN_0206A638;
        Funcs.Patches.FUN_0206A638 = ctx =>
        {
            if (ctx.R14 == 0x02083EB1 && !Recomp.HasPendingResume)
            {
                uint id = Mode != 0 ? Remembered() : 0;
                s_previewWidget = id == 0 ? 0 : ctx.R0;
                if (id != 0)
                {
                    // 快捷框 +0x20 是战斗图标表的精灵编号，没有列表里的「战车」徽标。
                    // 图标切换：这里写 0x2D = 绿色炮管，写 0 = 留空白（只显示名称），改这一行即可互换。
                    // +0x24 写指令编号供名称与直接按 A 使用；+0x2C 写负数隐藏弹药，否则 0 会显示 ∞。
                    Memory.Poke<uint>(ctx.R0 + 0x20) = 0;
                    Memory.Poke<uint>(ctx.R0 + 0x24) = id;
                    Memory.Poke<uint>(ctx.R0 + 0x28) = 0;
                    Memory.Poke<uint>(ctx.R0 + 0x2C) = 0xFFFFFFFF;
                }
            }
            preview(ctx);
        };

        var itemName = Funcs.Patches.FUN_020750A0;
        Funcs.Patches.FUN_020750A0 = ctx =>
        {
            uint id = Mode != 0 && ctx.R14 == 0x0206D4A7 && ctx.R0 == s_previewItemLookup &&
                !Recomp.HasPendingResume ? Remembered() : 0;
            s_previewItemLookup = 0;
            if (id == 0)
            {
                itemName(ctx);
                return;
            }

            // 快捷框的位置、底图沿用原版，名称改走原版技能字符串表。
            ctx.R0 = 0x0219EE34;
            ctx.R1 = Memory.Peek<ushort>(0x020E6D48 + id * 14);
            Funcs.FUN_0206DA3C(ctx);
        };

        var draw = Funcs.Patches.FUN_02079FA4;
        Funcs.Patches.FUN_02079FA4 = ctx =>
        {
            // 此时列表已按当前装备重建。用指令编号找行，避免换装后定位到别的武器。
            if (Mode != 0 && ctx.R14 == 0x02084387 && !Recomp.HasPendingResume &&
                Remembered() != 0)
            {
                uint id = Remembered();
                uint count = Math.Min(Memory.Peek<uint>(0x021A4870), 9u);
                for (uint i = 0; i < count; i++)
                {
                    uint row = AttackRows + i * 16;
                    if (Memory.Peek<uint>(row) != id || Memory.Peek<uint>(row + 8) != 3) continue;
                    Memory.Poke<uint>(Menu + 0x30) = i;
                    break;
                }
            }
            draw(ctx);
        };
    }

    private static void ObserveActor()
    {
        uint actor = Memory.Peek<uint>(Battle + 0x28) == 3 ? Memory.Peek<uint>(Actor) : uint.MaxValue;
        if (actor == s_actor)
        {
            // 从选敌退回攻击列表时，丢掉尚未确认的连射选择。
            if (Get(0x50) == 0x6E) s_candidate = 0;
            return;
        }

        if (GetVehicle(s_actor) is int vehicle)
        {
            // 指令轮询离开该人物时，已登记的攻击才写入记忆。
            // 即时存档可能从指令菜单内部恢复，因此按行动者切换判断，而非依赖函数入口。
            byte action = Memory.Peek<byte>(Combatants + s_actor * Stride + 0x2B);
            if (s_actor == s_candidateActor && (action == 0 || action == 5 && s_candidate != 0))
            {
                // 刚轮到同车的另一人时保留主指令栏，便于直接按 B 返回上一人。
                uint remembered = action == 5 ? s_candidate : 0;
                BattleMemory[vehicle] = new(remembered, Equipment(vehicle));
                if (Mode == 2) SessionMemory[vehicle] = BattleMemory[vehicle];
            }
        }

        s_actor = actor;
        s_candidate = 0;
        s_candidateActor = uint.MaxValue;
        s_previewWidget = 0;
        s_previewItemLookup = 0;
    }

    private static uint Get(uint offset) => Memory.Peek<uint>(Menu + offset);

    private static uint Remembered()
    {
        if (GetVehicle(Memory.Peek<uint>(Actor)) is not int vehicle) return 0;
        var memory = (Mode == 2 ? SessionMemory : BattleMemory)[vehicle];
        return memory.Id != 0 && memory.Equipment == Equipment(vehicle) ? memory.Id : 0;
    }

    private static uint Equipment(int vehicle)
    {
        // 底盘和 C 装置都可能提供连射。损坏或更换时让快捷操作恢复原版行为。
        uint record = 0x021A1B8Cu + (uint)vehicle * 0x256u;
        uint chassis = Memory.Peek<byte>(record + 0x1A) < 100 ? Memory.Peek<ushort>(record + 0x14) : 0u;
        uint control = Memory.Peek<byte>(record + 0x2E) < 100 ? Memory.Peek<ushort>(record + 0x28) : 0u;
        return chassis | control << 16;
    }
    internal static int? GetVehicle(uint actor)
    {
        if (actor >= 3 || Memory.Peek<byte>(Combatants + actor * Stride + 0xC) == 0)
            return null;
        // 人物槽与战车战斗槽一一对应，槽内 +2 才是实际车辆编号。
        int vehicle = Memory.Peek<short>(Combatants + (actor + 4) * Stride + 2);
        return vehicle is >= 0 and < 15 ? vehicle : null;
    }
}
