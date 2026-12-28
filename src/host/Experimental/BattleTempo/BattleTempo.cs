using LibRecomp;
using LibRecomp.ARM9;
using NTRModern.ARM9;
using RecompiledFuncs.ARM9;

namespace MetalMax3.Experimental;

internal static class BattleTempo
{
    internal static volatile int AnimationSpeed = 1;
    internal static volatile int ActionGap = 1;
    internal static volatile int MessageSpeed = 1;

    private const uint Battle = 0x021A5C98;
    private const uint Order = 0x021A5D80;
    private const uint ActorArray = 0x021A7540;
    private const uint EffectCount = 0x021A7550;
    private const uint FirstTaskHead = 0x021218B0;

    // 只放宽行动队列等待下一位的判定。回合收尾、场景退出、命中和析构仍用原版结果。
    private static bool CanChain(int mode)
    {
        uint slot = Memory.Read32(Battle + 0x44);
        if (slot is 0 or >= 17 || Memory.Read32(Battle + 0x40) != 0 ||
            Memory.Read32(Battle + 0x28) != 4 || Memory.Read32(Battle + 0x74) != 0 ||
            Memory.Read32(0x021A5D30) != 0) return false;

        uint next = Memory.Read32(Order + 4 * slot);
        uint current = Memory.Read32(Battle + 0x18);
        if (next >= 17 || current >= 17 || next == current) return false;

        // 角色命令仍在执行时不抢跑。+84 是命令指针，不能作为计时器修改。
        uint count = Memory.Read32(EffectCount);
        if (count is 0 or > 40) return false;
        uint actors = Memory.Read32(ActorArray);
        if (actors is < 0x02000000 or > 0x023FE000) return false;
        for (uint i = 0; i < 19; i++)
            if (Memory.Read32(actors + i * 0x120 + 0x84) != 0) return false;

        // 与 020248B4 相同的三条任务链。所有计入忙碌状态的对象必须能由
        // 命中数字和伴随模型解释，弹道、连射或未知效果存在时继续等待。
        uint longest = 0;
        uint found = 0;
        for (uint i = 0; i < 3; i++)
        {
            uint task = Memory.Read32(FirstTaskHead + i * 16);
            for (int n = 0; task != 0; n++, task = Memory.Read32(task + 12))
            {
                if (n >= 128 || task is < 0x02000000 or > 0x023FFFF0) return false;
                uint table = Memory.Read32(task);
                if (table is < 0x02000000 or > 0x023FFFF0) return false;
                switch (Memory.Read32(table + 8))
                {
                    case 0x020C7A7D:
                    case 0x020C7F99:
                        return false;
                    case 0x020C4229:
                        found++;
                        break;
                    case 0x020A3EA9:
                        if (task > 0x023FFA20) return false;
                        found++;
                        longest = Math.Max(longest, Memory.Read16(task + 0x5DC));
                        break;
                }
            }
        }
        uint limit = mode switch { 2 => 30u, 3 => 45u, 4 => 60u, _ => 0u };
        return found == count && longest > 0 && longest <= limit;
    }

    // 020907A0 将 +6C / +58 与下一位在 021A5DC8 的时间点比较。
    // 步行普攻可以在前一位出招期间排入队列；只推进到下一位，不直接调用攻击函数。
    private static bool AdvancePartyTurn(int mode)
    {
        uint slot = Memory.Read32(Battle + 0x44);
        if (slot is 0 or >= 17 || Memory.Read32(Battle + 0x28) != 4 ||
            Memory.Read32(Battle + 0x40) != 0 || Memory.Read32(Battle + 0x74) != 0 ||
            Memory.Read32(0x021A5D30) != 0) return false;

        uint current = Memory.Read32(Battle + 0x18);
        uint next = Memory.Read32(Order + slot * 4);
        if (current >= 4 || next >= 4 || current == next ||
            Memory.Read32(Order + (slot - 1) * 4) != current) return false;

        uint actors = Memory.Read32(ActorArray);
        if (actors is < 0x02000000 or > 0x023FE000) return false;
        uint command = Memory.Read32(actors + (current + 1) * 0x120 + 0x84);
        if (command is < 0x02000000 or >= 0x02400000 || Memory.Read8(command) != 0) return false;

        uint scale = Memory.Read32(Battle + 0x58);
        uint time = Memory.Read32(0x021A5DC8 + slot * 4);
        if (scale is not (1 or 2 or 4 or 6 or 8) || time > 0xFFFF) return false;
        uint deadline = time * scale;
        uint elapsed = Memory.Read32(Battle + 0x6C);
        uint delay = Memory.Read32(Battle + 0x14);
        uint step = mode switch { 2 => 1u, 3 => 3u, 4 => uint.MaxValue, _ => 0u };
        if (elapsed < deadline)
            Memory.Write32(Battle + 0x6C, elapsed + Math.Min(step, deadline - elapsed));
        if (delay is > 0 and <= 60)
            Memory.Write32(Battle + 0x14, delay - Math.Min(step, delay));
        return true;
    }


    internal static void Install(string? romHash, Func<bool>? inBattle)
    {
        if (romHash != RomVersions.ChineseMerged || inBattle == null) return;
        bool trace = Environment.GetEnvironmentVariable("MM3_BATTLE_TEMPO_TRACE") == "1";

        var ready = Funcs.Patches.FUN_02098B7C;
        Funcs.Patches.FUN_02098B7C = ctx =>
        {
            int mode = ActionGap;
            bool check = mode is >= 2 and <= 4 && ctx.R14 is (0x02090F19 or 0x02090F35)
                && !Recomp.HasPendingResume && !Recomp.IsUnwinding;
            ready(ctx);
            if (!check || Recomp.IsUnwinding || ctx.R0 != 0 || !inBattle()) return;
            if (AdvancePartyTurn(mode) || !CanChain(mode)) return;
            // 原函数 02090F1C 自行推进至下一行动阈值，仍经过角色有效性和消息队列检查。
            ctx.R0 = 1;
            if (trace) Console.Error.WriteLine($"[Chain] frame={Memory.Read16(0x02121800)} gap={mode}");
        };

        var enqueue = Funcs.Patches.FUN_020934E4;
        Funcs.Patches.FUN_020934E4 = ctx =>
        {
            int speed = MessageSpeed;
            if (speed is (-1 or 2 or 3 or 4) && ctx.R14 is (0x020871DF or 0x020871ED or 0x020871F5) &&
                ctx.R0 is > 0 and <= 0x7FFF && !Recomp.HasPendingResume && !Recomp.IsUnwinding && inBattle())
                ctx.R0 = speed == -1 ? ctx.R0 * 2 : (ctx.R0 + (uint)speed - 1) / (uint)speed;
            enqueue(ctx);
        };

        // 动画时钟不改行动队列。实验性选项只提供原速和 2 倍，避免多套任务叠乘。
        int Steps()
        {
            if (AnimationSpeed != 2 || Recomp.HasPendingResume || Recomp.IsUnwinding ||
                !inBattle() || Memory.Read32(Battle + 0x28) != 4) return 1;
            return 2;
        }

        // 场景更新和绘制分离，只缩放 02024B58 的更新调用。
        var scene = Funcs.Patches.FUN_02027008;
        Funcs.Patches.FUN_02027008 = ctx =>
        {
            int ticks = ctx.R14 == 0x02024B5D ? Steps() : 1;
            if (ticks == 0) return;
            scene(ctx);
            if (ticks == 2 && !Recomp.IsUnwinding)
            {
                ctx.R14 = 0x02024B5D;
                scene(ctx);
            }
        };

        // 仅调度器直接调用的任务可加步。返回 0 由原版析构，跳帧时返回 1 保持存活。
        RecompFunc Animate(RecompFunc original, uint callback) => ctx =>
        {
            int ticks = ctx.R14 == 0x02024923 ? Steps() : 1;
            if (ticks == 0)
            {
                ctx.R0 = 1;
                return;
            }
            uint obj = ctx.R0;
            original(ctx);
            if (ticks != 2 || Recomp.IsUnwinding || ctx.R0 == 0 ||
                Memory.Read32(obj + 4) == 0 || Memory.Read32(Memory.Read32(obj) + 8) != callback + 1) return;
            ctx.R0 = obj;
            ctx.R14 = 0x02024923;
            original(ctx);
        };
        Funcs.Patches.FUN_0209C100 = Animate(Funcs.Patches.FUN_0209C100, 0x0209C100);
        Funcs.Patches.FUN_020C7F98 = Animate(Funcs.Patches.FUN_020C7F98, 0x020C7F98);
        Funcs.Patches.FUN_020C7A7C = Animate(Funcs.Patches.FUN_020C7A7C, 0x020C7A7C);
        Funcs.Patches.FUN_020C4228 = Animate(Funcs.Patches.FUN_020C4228, 0x020C4228);
        Funcs.Patches.FUN_020A3EA8 = Animate(Funcs.Patches.FUN_020A3EA8, 0x020A3EA8);
        Funcs.Patches.FUN_0206C414 = Animate(Funcs.Patches.FUN_0206C414, 0x0206C414);

        if (!trace) return;
        var action = Funcs.Patches.FUN_020905F0;
        Funcs.Patches.FUN_020905F0 = ctx =>
        {
            action(ctx);
            if (!Recomp.IsUnwinding)
                Console.Error.WriteLine($"[Order] frame={Memory.Read16(0x02121800)} actor={Memory.Read32(Battle + 0x18)} slot={Memory.Read32(Battle + 0x44)} effects={Memory.Read32(EffectCount)} mode={Memory.Read32(Battle + 0x70)}");
        };
    }
}

