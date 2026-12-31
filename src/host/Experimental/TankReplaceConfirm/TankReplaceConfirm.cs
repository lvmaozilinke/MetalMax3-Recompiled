using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental;

/// <summary>
/// 在战车装载列表按 A 确认替换已有装备时，先弹出中文版原生选择框。
/// 同时把装载列表的初始光标放到当前战车的第一个空装备栏。
/// 只包装 FUN_02025A28 的 0x02085CA2 返回点调用，其他调用原样通过。
/// </summary>
internal static class TankReplaceConfirm
{
    private const string Prefix = "[TankReplaceConfirm]";
    private const uint ReturnAddress = 0x02085CA3u;
    private const uint Menu = 0x021A47F0u;
    private const uint TankBase = 0x021A1B8Cu;
    private const uint VehicleStride = 0x256u;
    private const uint SlotCount = 0x12u;
    private const uint SlotSize = 0x14u;
    private const uint EquipmentOffset = 0xC8u;
    private static bool s_installed;

    internal static volatile bool Enabled = true;

    // 中文版美术字库经过重映射，这些是字形码位，不是普通 Unicode：
    // 是否替换装载 / 是 / 否 / 此物品无法直接替换 / 知道了 / 确定。
    private static ReadOnlySpan<ushort> Question => [0x50ED, 0x57D2, 0x6926, 0x5642, 0x88C5, 0x4E56];
    private static ReadOnlySpan<ushort> No => [0x57D2, 0];
    private static ReadOnlySpan<ushort> CannotReplace => [0x5788, 0x4ED9, 0x52C7, 0x4E99, 0x4EAE, 0x56F3, 0x5C0A, 0x6926, 0x5642];
    private static ReadOnlySpan<ushort> Known => [0x586B, 0x4E15, 0x4FDB, 0];
    private static ReadOnlySpan<ushort> Ok => [0x6293, 0x4EB3, 0];

    /// <summary>
    /// 不可直接替换的任务/神秘货物（来源：vehicle-cargo-catalog.json）：
    /// category=26（699 铅化蘑菇、700 巨大铅化蘑菇、701 鸟粪、702 信件印章）
    /// 与 itemFlags=261（705 迷之油桶、707 信仰铜像、708 破烂、709..715 迷之部件）。
    /// </summary>
    private static bool IsProtectedCargo(ushort itemId) =>
        itemId is 699 or 700 or 701 or 702
            or 705 or 707 or 708
            or 709 or 710 or 711 or 712 or 713 or 714 or 715;

    internal static void Install()
    {
        if (s_installed) return;
        s_installed = true;
        NativeDialogTools.Install();
        AttachInitialCursor();

        var original = F.Patches.FUN_02025A28;
        F.Patches.FUN_02025A28 = ctx =>
        {
            if (ctx.R14 != ReturnAddress || Recomp.IsUnwinding || Recomp.HasPendingResume)
            {
                original(ctx);
                return;
            }

            uint tankBase = ctx.R1;
            uint row = Memory.Read32(ctx.R13 + 8u);
            uint slot = row == 0 ? SlotCount : Memory.Read32(row + 4u);
            ushort oldId = slot < SlotCount
                ? Memory.Read16(tankBase + EquipmentOffset + slot * SlotSize)
                : (ushort)0;
            bool trace = Environment.GetEnvironmentVariable("MM3_TANKCONFIRM_TRACE") == "1";
            if (trace)
                Console.Error.WriteLine($"{Prefix} CALL tank=0x{tankBase:X8} sp=0x{ctx.R13:X8} row=0x{row:X8} slot={slot} old={oldId}");

            // 鸟粪、铅化蘑菇与神秘货物等不可替换物品：无论确认弹窗开关是否开启，一律拦截并提示。
            if (IsProtectedCargo(oldId))
            {
                if (!ShowCannotReplaceNotice(ctx, ctx.R14 & ~1u)) return;
                RejectReplacement(ctx);
                if (trace)
                    Console.Error.WriteLine($"{Prefix} BLOCKED tank=0x{tankBase:X8} slot={slot} old={oldId} protected cargo");
                return;
            }

            if (!Enabled || oldId == 0)
            {
                original(ctx);
                return;
            }

            if (!Confirm(ctx, ctx.R14 & ~1u, out bool confirmed)) return;
            if (confirmed)
            {
                if (trace)
                    Console.Error.WriteLine($"{Prefix} REPLACE tank=0x{tankBase:X8} slot={slot} old={oldId} confirmed");
                original(ctx);
                return;
            }

            RejectReplacement(ctx);
            if (trace)
                Console.Error.WriteLine($"{Prefix} REPLACE tank=0x{tankBase:X8} slot={slot} old={oldId} cancelled");
        };
    }

    private static bool s_menuCursorHandled;

    private static void AttachInitialCursor()
    {
        // 菜单由函数表派发，不会经过 FUN_020856F8 的补丁槽。这里在每轮输入轮询后、
        // 菜单处理本轮按键前，等初始化把 f3c 从 0 推到 2，再设置当前战车的首个空栏。
        var poll = F.Patches.FUN_02024C38;
        F.Patches.FUN_02024C38 = ctx =>
        {
            bool menuPoll = ctx.R14 == 0x02024B83u;
            poll(ctx);
            if (!menuPoll || Recomp.IsUnwinding) return;
            if (!Enabled || Memory.Peek<uint>(Menu + 0x50u) != 0xC8u)
            {
                s_menuCursorHandled = false;
                return;
            }
            uint state = Memory.Peek<uint>(Menu + 0x3Cu);
            if (state == 0u)
            {
                // 这一屏每次重新初始化时都重新应用默认空栏；取消确认后回到同一屏
                // （状态不再经过 0）则保留原光标。
                s_menuCursorHandled = false;
                return;
            }
            if (state != 2u || s_menuCursorHandled) return;
            s_menuCursorHandled = true;
            SelectFirstEmptySlot();
        };
    }

    private static void SelectFirstEmptySlot()
    {
        uint row = Memory.Peek<uint>(Menu + 0x20u);
        if (row >= 12u) return;
        uint vehicleId = Memory.Peek<uint>(Menu + 0x98u + row * 4u);
        if (vehicleId >= 0x20u) return;
        uint tank = TankBase + vehicleId * VehicleStride;
        for (uint slot = 0; slot < SlotCount; slot++)
        {
            if (Memory.Read16(tank + EquipmentOffset + slot * SlotSize) != 0) continue;
            Memory.Write32(Menu + 0x30u, slot);
            Memory.Write32(Menu + 0x2Cu, slot);
            return;
        }
    }

    private static void RejectReplacement(RecompContext ctx)
    {
        // 原版 02085CA2 会从 [sp+8] 取当前行并检查槽号是否越界。临时把该局部指向
        // 栈上的一次性行记录（槽号 0x12），让原代码走已有的拒绝分支，不执行写入。
        uint scratch = ctx.R13 - 0x18u;
        Memory.Write32(scratch, 0);
        Memory.Write32(scratch + 4u, SlotCount);
        Memory.Write32(ctx.R13 + 8u, scratch);
        ctx.R0 = 0;
    }

    private static bool ShowCannotReplaceNotice(RecompContext ctx, uint resumePc)
    {
        uint r0 = ctx.R0, r1 = ctx.R1, r2 = ctx.R2, r3 = ctx.R3;
        uint r12 = ctx.R12, lr = ctx.R14, flags = ctx.CPSR;
        if (!NativeDialogTools.ShowNotice(ctx, CannotReplace, resumePc, Known, Ok)) return false;
        ctx.R0 = r0;
        ctx.R1 = r1;
        ctx.R2 = r2;
        ctx.R3 = r3;
        ctx.R12 = r12;
        ctx.R14 = lr;
        ctx.WriteCPSR(flags, 8);
        return true;
    }

    private static bool Confirm(RecompContext ctx, uint resumePc, out bool confirmed)
    {
        uint r0 = ctx.R0, r1 = ctx.R1, r2 = ctx.R2, r3 = ctx.R3;
        uint r12 = ctx.R12, lr = ctx.R14, flags = ctx.CPSR;
        confirmed = false;
        if (!NativeDialogTools.ShowMessageAndChoice(ctx, Question, resumePc, No)) return false;
        confirmed = NativeDialogTools.WasConfirmed(ctx);
        ctx.R0 = r0;
        ctx.R1 = r1;
        ctx.R2 = r2;
        ctx.R3 = r3;
        ctx.R12 = r12;
        ctx.R14 = lr;
        ctx.WriteCPSR(flags, 8);
        return true;
    }
}
