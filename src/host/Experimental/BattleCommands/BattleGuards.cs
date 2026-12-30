using NTRModern.ARM9;
using RecompiledFuncs.ARM9;
using Slots = MetalMax3.Experimental.BattleDebug.BattleSlots;
using Recomp = LibRecomp.ARM9.Recomp;

namespace MetalMax3.Experimental;

internal static partial class BattleCommandBar
{
    // 防御参数（整数百分比，0～100）。修改后重新编译宿主即可。上下限都包含在随机范围内。
    private static int DefenseMinPercent = 20;         // 单人每回合最低减伤
    private static int DefenseMaxPercent = 50;         // 单人每回合最高减伤
    private static int VehicleDefenseCapPercent = 60;  // 同车防御减伤总上限
    private static int StatusImmunityPercent = 60;     // 每名防御者本回合免疫敌方异常的概率

    private const uint State = Slots.BattleState;
    // 提交指令时的临时标记。进入行动阶段前还要核对原版写回的指令。
    private const byte Waiting = 0xFE;
    // 正在为谁选择保护目标。-1 表示没有待处理的选择。
    private static int protectActor = -1;
    // 每位队员保留一条指令。Unit 记录提交时的受伤单位，Target 为负表示防御，否则是被保护者的人物槽。
    // Reduction 保存本回合的减伤百分比，Level 保存保护者提交时的战斗等级。
    private readonly record struct Order(int Unit, int Target, int Reduction, int Level, bool Immune);
    private static readonly Order?[] orders = new Order?[4];
    private static bool acting;
    private static uint Unit(int i) => Slots.Entry((uint)i);
    private static uint Id(int i) => Memory.Peek<ushort>(Unit(i)+2);
    // 中文版人物记录按角色 ID 索引，每条 0x70 字节。+0x22 是战斗等级，乘车时也使用该值。
    private static uint Character(int i) => 0x021A0BCCu + Id(i)*0x70;
    private static int Level(int i) => Id(i) <= 8 ? Memory.Peek<ushort>(Character(i)+0x22) : 1;
    // 波奇的座位由多人载具模块维护。负数表示徒步。
    private static int Vehicle(int i) => i == 3 ? VehiclePassengerCombat.DogVehicle() : BattleAttackMemory.GetVehicle((uint)i) ?? -1;
    // 把人物槽映射到实际受伤单位。徒步用人物槽 0～3，乘车用 4 + 车辆 ID。
    // 同一辆车的乘员共享这个标识，用于合并防御和排除同车保护。它不能直接当作战斗槽读写。
    private static int Body(int i)
    {
        int vehicle = Vehicle(i);
        return vehicle >= 0 ? 4 + vehicle : i;
    }
    private static bool Alive(int i) => Memory.Peek<byte>(Unit(i)+6)!=0 && Memory.Peek<ushort>(Unit(i)+0x48)>0;
    // 仅允许选择仍在场且存活的队友，排除自己和同车乘员。
    internal static bool CanProtect(int source, int target)
    {
        if (source == target || !Alive(target) || target == 3 && Vehicle(3) >= 0) return false;
        int body = Body(target);
        if (Body(source) == body) return false;
        // 多名乘员共享一个车体，光标只停在首个在场乘员对应的车体上。
        for (int i = 0; i < target; i++)
            if (Alive(i) && Body(i) == body) return false;
        return true;
    }

    // 有可选队友时才关闭“其他”菜单，目标选择交给原版菜单线程执行。
    private static void OpenTargets()
    {
        for (int i = 0; i < 4; i++)
        {
            if (!CanProtect(Actor, i)) continue;
            protectActor = Actor;
            other = -1;
            return;
        }
    }

    // 复用恢复道具的单体友方选择器，由原版处理移动和取消，避免在按键轮询中嵌套菜单。
    private static void SelectProtectedAlly(LibRecomp.RecompContext ctx)
    {
        uint widgets = Memory.Peek<uint>(0x0219E200);
        ctx.R0 = widgets;
        ctx.R1 = 1;
        ctx.R2 = 0x135;
        Funcs.Patches.FUN_0206BF14(ctx);
        Memory.Poke<uint>(widgets + 0x10) = 1; // 隐藏复用选择器时不需要的道具说明。
        int source = protectActor;
        int first = 0;
        while (first < 4 && !CanProtect(source, first)) first++;
        if (first == 4) { protectActor = -1; other = 2; ctx.R0 = 0; return; }
        int slot = Vehicle(first) >= 0 ? first + 4 : first;

        // 在原版栈上预留两个字，分别存放额外参数和供选择器读写的光标位置。
        ctx.R13 -= 8;
        Memory.Poke<uint>(ctx.R13) = Memory.Peek<byte>(Menu + 2);
        ctx.R2 = ctx.R13 + 4;
        Memory.Poke<uint>(ctx.R2) = Memory.Peek<byte>(Unit(slot));
        ctx.R0 = 0x19;
        ctx.R1 = widgets;
        ctx.R3 = Memory.Peek<byte>(State + 8);
        // 0x19 在 02097388 按对象标签 1..4 枚举，先查 +68 的 bit2，
        // 再决定是否转到对应的车辆对象。仅构造保护列表时屏蔽，挂起前恢复。
        uint pool = Memory.Peek<uint>(0x021A7540);
        int masked = MaskProtectionObjects(source, pool);
        try { Funcs.Patches.FUN_020971F4(ctx); }
        finally { RestoreProtectionObjects(pool, masked); }
        if (Recomp.IsUnwinding) return;
        ctx.R13 += 8;

        int selected = (int)ctx.R0;
        ctx.R0 = 0;
        if (source != protectActor || source != Actor || !Active || selected < 0)
        {
            protectActor = -1;
            other = 2;
            return;
        }

        // 乘车时返回的是战车战斗槽 4～6，减 4 转回驾驶者的人物槽。无效目标继续选择。
        int target = selected >= 4 ? selected - 4 : selected;
        if (selected < 7 && CanProtect(source, target)) CommitGuard(target);
    }

    internal static int MaskProtectionObjects(int source, uint pool)
    {
        if (pool is < 0x02000000 or > 0x023FF000) return 0;
        int masked = 0;
        for (int tag = 1; tag <= 4; tag++)
        {
            uint obj = pool + (uint)tag * 0x120;
            int slot = Memory.Peek<byte>(obj + 0x6D);
            ref byte flags = ref Memory.Poke<byte>(obj + 0x68);
            if ((flags & 5) != 1 || slot > 6 || CanProtect(source, slot >= 4 ? slot - 4 : slot)) continue;
            flags |= 4;
            masked |= 1 << tag;
        }
        return masked;
    }

    internal static void RestoreProtectionObjects(uint pool, int masked)
    {
        for (int tag = 1; tag <= 4; tag++)
            if ((masked & (1 << tag)) != 0)
                Memory.Poke<byte>(pool + (uint)tag * 0x120 + 0x68) &= 0xFB;
    }

    // 每次符合条件的命中独立判定。战斗等级 1～99 对应 30%～75%，整数除法向下取整，超出范围按端点计算。
    private static int Chance(int level) => 30 + Math.Clamp(level-1,0,98)*45/98;
    // 触发后比较保护者和被保护队友的战斗等级。持平或较低时承担 40%，每高一级增加 2 个百分点，高 30 级封顶。
    private static int Share(int source,int target) => 40 + Math.Clamp(source-target,0,30)*2;

    // 确认防御时分别抽一次减伤和免疫，本回合所有命中复用结果。保护指令不参与抽取。
    private static void CommitGuard(int target)
    {
        int i = Actor;
        int min = Math.Clamp(DefenseMinPercent, 0, 100);
        int max = Math.Clamp(DefenseMaxPercent, min, 100);
        int reduction = target < 0 ? Random.Shared.Next(min, max + 1) : 0;
        bool immune = target < 0 && Random.Shared.Next(100) < StatusImmunityPercent;
        orders[i] = new Order(Body(i), target, reduction, Level(i), immune);
        UpdateDefense(i);
        Consume();
        protectActor = -1;
        other = -1;
        // 标记本次行动已提交，并让原版菜单进入收尾阶段，继续处理下一位队员。
        Memory.Poke<byte>(Unit(i)+0x2B) = Waiting;
        Memory.Poke<uint>(Menu+0x50) = 0xBE;
    }

    // 下一轮选指令或战斗重置时，同时清除指令、防御显示和未完成的目标选择。
    // 原版 0x0208AB7A 检查目标已有状态时调用。只拒绝敌方本次附加，不改已有状态。
    internal static bool BlocksEnemyStatus(uint target)
    {
        if (!acting || !Active || !Slots.IsPartySlot(target) ||
            !Slots.IsEnemySlot(Memory.Peek<uint>(State + Slots.AttackerSlotOffset)))
            return false;

        // 直接附加给人物的异常只看本人。对战车附加时，同车任一防御者免疫即可。
        bool vehicle = target >= 4;
        int body = vehicle ? 4 + (int)Id((int)target) : Body((int)target);
        for (int i = 0; i < orders.Length; i++)
        {
            if (!vehicle && i != target) continue;
            if (orders[i] is { Immune: true } order && order.Unit == body && Body(i) == body)
                return true;
        }
        return false;
    }

    private static void ResetGuards()
    {
        acting = false;
        Array.Clear(orders);
        Array.Clear(defenders);
        protectActor = -1;
    }


    // 分别挂接原版指令阶段和伤害结算。恢复挂起的调用时不能提前清除本轮指令。
    private static void InstallGuards()
    {
        InstallDefenseArt();
        var command = Funcs.Patches.FUN_02088AD0;
        Funcs.Patches.FUN_02088AD0 = ctx =>
        {
            if (!Recomp.HasPendingResume && acting) ResetGuards();
            command(ctx);
            if (Recomp.IsUnwinding) return;
            // 阶段 4 表示开始行动。原版菜单收尾可能用第五格“逃走”的编号 4 覆盖 Waiting。
            // 只把已登记且指令仍匹配的防御或保护改为 0xFF 空行动，避免额外攻击或误逃走。
            if (Memory.Peek<uint>(State+0x28) == 4 && !acting)
            {
                defenseStartFrame = Program.GameFrame;
                for (int i=0;i<4;i++)
                {
                    if (orders[i] == null) continue;
                    if (Memory.Peek<byte>(Unit(i)+0x2B) is not (Waiting or 4)) { orders[i] = null; UpdateDefense(i); continue; }
                    Memory.Poke<byte>(Unit(i)+0x2B) = 0xFF;
                    acting = true;
                }
            }
        };
        var damage = Funcs.Patches.FUN_0208A268;
        Funcs.Patches.FUN_0208A268 = ctx =>
        {
            int victim = Memory.Peek<int>(State + Slots.VictimSlotOffset);
            // 只处理本轮有防御或保护指令时敌方对我方的攻击。其余情况保持原版结算。
            if (!acting || !Active || !Slots.IsPartySlot((uint)victim) ||
                !Slots.IsEnemySlot(Memory.Peek<uint>(State + Slots.AttackerSlotOffset)))
            {
                damage(ctx);
                return;
            }

            // 调用原版前保存结果包指针、受击前 HP 或装甲及攻击属性。原版返回后没有实际损失就跳过。
            uint result = ctx.R0;
            int before = Hp(victim);
            int kind = Memory.Peek<int>(State + 0x2C);
            damage(ctx);
            if (Recomp.IsUnwinding || before <= Hp(victim)) return;

            // 先让原版处理护甲和吸收。初始伤害为零时，原版仍可能通过兜底分支扣血。
            // 取实际损失和原版结算值中较大者，避免剩余 HP 不足时仅按扣到零的差值分摊。
            int loss = before - Hp(victim);
            int amount = Math.Max(loss, Memory.Peek<int>(State + Slots.DamageOffset));
            int remaining = ResolveHit(victim, kind, amount);
            if (remaining == amount) return;
            // 原版已经扣过一次，从受击前的数值重算余额，并同步战斗状态和结果包中的伤害跳字。
            Memory.Write16(Unit(victim) + 0x48, (ushort)Math.Max(0, before - remaining));
            Memory.Poke<int>(State + Slots.DamageOffset) = remaining;
            if (result != 0)
                Memory.Poke<ushort>(result + 0x10) = (ushort)Math.Min(remaining, ushort.MaxValue);
        };
    }

    // 人物槽 +0x48 存 HP，战车槽相同偏移存装甲。Read16 和 Write16 会处理共乘装甲地址映射。
    private static int Hp(int slot) => Memory.Read16(Unit(slot) + 0x48);

    // 结算单次命中。直接扣除保护者承担的部分，返回原目标最终应扣的伤害。
    private static int ResolveHit(int victim, int kind, int amount)
    {
        // victim 是原版受击槽。战车槽需要读取实际车辆 ID，才能与提交时的 Unit 对应。
        int body = victim < 4 ? victim : 4 + (int)Id(victim);
        int reduction = 0;
        int transferred = 0;
        for (int i = 0; i < orders.Length; i++)
        {
            // 按队伍槽位顺序检查，跳过未下令或乘降、换车后受伤单位已经改变的队员。
            if (orders[i] is not Order order || Body(i) != order.Unit) continue;
            // 同一战车的防御比例相加，遍历结束后统一封顶。防御不筛选攻击属性。
            if (order.Target < 0)
            {
                if (order.Unit == body) reduction += order.Reduction;
                continue;
            }
            // 保护只处理物理、火焰、冰冻和激光（0、1、2、6），不转移异常状态。
            // 队友当前所在单位必须是受击方。首位实际承担伤害的保护者生效，后续仍要统计防御。
            if (transferred > 0 || kind is not (0 or 1 or 2 or 6) ||
                Body(order.Target) != body || order.Unit == body || !Alive(i) ||
                (order.Target == 3 && Vehicle(3) >= 0) ||
                Random.Shared.Next(100) >= Chance(order.Level)) continue;
            // 乘车时用人物槽 + 4 找到对应战车战斗槽，徒步时直接扣人物 HP。
            int slot = order.Unit >= 4 ? i + 4 : i;
            int available = Hp(slot);
            // 代伤按百分比四舍五入。原版死亡和强制下车流程只处理原目标，因此保护者至少保留 1 点，超出部分由原目标承担。
            int share = Share(order.Level, Level(order.Target));
            transferred = (int)Math.Min(Math.Max(0, available - 1), (amount * (long)share + 50) / 100);
            // 直接写入余额，不再调用伤害结算，避免连锁保护。代伤不会再次套用保护者的护甲或防御。
            if (transferred > 0)
                Memory.Write16(Unit(slot) + 0x48, (ushort)(available - transferred));
        }
        // 先扣代伤，再对剩余部分应用原目标的防御。用 long 做乘法，加 50 后除以 100 实现四舍五入。
        // 例如 80 点伤害代伤 60% 后剩 32 点，再减伤 21%，原目标最终扣 25 点。
        int cap = victim >= 4 ? Math.Clamp(VehicleDefenseCapPercent, 0, 100) : 100;
        return (int)(((amount - transferred) * (100L - Math.Min(cap, reduction)) + 50) / 100);
    }
}
