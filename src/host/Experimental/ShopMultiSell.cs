using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using LibRecomp;
using LibRecomp.ARM9;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental;

/// <summary>
/// 商店「出售」列表的批量多选出售。
/// 同时接管两类出售列表：
///   - 普通道具店：FUN_0203FC2C(listType = 1, charIdx, 0)，出售角色背包里的道具；
///   - 战车道具店：FUN_0203FC2C(listType = 0, tankIdx, 0)，出售该战车的随车道具与装备。
/// 原版每次只能挑一件；这里在列表入口处拦截，列出真正可出售的条目交给原生 UI 多选，
/// 确认后在模拟线程里统一加钱、扣库存/清槽位，再让原调用者按「取消列表」路径回到商店菜单。
/// </summary>
internal static class ShopMultiSell
{
    private const uint SellListType = 1;
    private const int RequestTimeoutMs = 300_000;

    // 单次合成调用使用的 Thumb 返回哨兵。被调函数入口会记住 R14，遇到 BX LR 回到该地址即返回。
    private const uint HelperReturn = 0x02000001u;

    // FUN_0204DB24 在 0x0204DB6E 调用出售列表；只拦截这个调用点，避免误伤其它使用列表类型 1 的界面。
    private const uint SellListReturnAddress = 0x0204DB73u;

    // FUN_0204DE64 的战车道具店分支：选完战车后，以列表类型 0 调用 0x0204E522，打开该战车的可卖条目列表（随车道具 + 装备）。
    private const uint TankSellListReturnAddress = 0x0204E527u;
    // 战车数据基址与记录步长（FUN_0203E774 里的 DAT_0203e900 / DAT_0203e8fc）。
    private const uint TankDataBase = 0x021A1B8Cu;
    private const int TankStride = 0x256;
    // 战车记录内：+0x14 起 9 格为随车道具（group 0），+0xC8 起为装备槽（group 1），每格 0x14 字节。
    private const int TankPropOffset = 0x14;
    private const int TankEquipmentOffset = 0xC8;
    private const int TankSlotSize = 0x14;
    private const int TankListMaxEntries = 0x1B;
    // 原版战车列表构建器 FUN_0203E774 用来做商店收购类别过滤的全局：*(int*)(0x020FCDEC+0x14)，-1 表示不限。
    private const uint ShopFilterAddress = 0x020FCDECu;

    private static bool installed;
    private static readonly object Gate = new();
    private static readonly ManualResetEventSlim Completed = new(false);
    private static string? pendingResult;
    private static int pendingArg;
    // FUN_0204DB24 的第二个参数（R1）是本次商店会话的售出种类计数；普通商店为 0，事件脚本传入非空指针。
    private static uint currentSellCountAddress;

    // Key 用于 UI 回传时唯一标识一行；战车道具/装备可能同名同 ID（两件「高科技废铁」），不能拿物品 ID 当天键。
    // 战车行：Key = (group << 24) | 槽索引，group 0 = 随车道具、group 1 = 装备槽。
    internal readonly record struct SellItem(uint Id, uint Price, int Quantity, string Name, uint Key = 0,
        int TankSlotIndex = -1, bool TankEquipment = false);

    public static void Install()
    {
        if (installed) return;
        installed = true;

        var original = F.Patches.FUN_0203FC2C;
        F.Patches.FUN_0203FC2C = ctx =>
        {
            // 战车道具店的出售列表：选完战车后列出售卖条目（R0=0 列表类型，R1=战车序号）。
            if (!Recomp.HasPendingResume && ctx.R0 == 0 && ctx.R14 == TankSellListReturnAddress)
            {
                bool handledTank;
                try
                {
                    handledTank = TryBatchSellTank(ctx);
                }
                catch (Exception ex)
                {
                    GameLogger.Error("SHOPSELL", $"tank batch sell failed: {ex}");
                    handledTank = false;
                }

                if (Recomp.IsUnwinding) return;
                if (!handledTank)
                {
                    original(ctx);
                    return;
                }

                // 与原版在战车出售列表按取消一致：返回 -1 结束 while，回到「还要卖什么吗」的外层提示。
                ctx.R0 = 0xFFFFFFFFu;
                return;
            }

            // 仅截获 FUN_0204DB24 的商店出售列表；其它菜单、脚本和存档恢复路径保持原样。
            if (Recomp.HasPendingResume || ctx.R0 != SellListType || ctx.R14 != SellListReturnAddress)
            {
                original(ctx);
                return;
            }

            bool handled;
            try
            {
                handled = TryBatchSell(ctx);
            }
            catch (Exception ex)
            {
                GameLogger.Error("SHOPSELL", $"batch sell failed: {ex}");
                handled = false;
            }

            if (Recomp.IsUnwinding) return;
            if (!handled)
            {
                original(ctx);
                return;
            }

            // 与原版在出售列表按取消一致：返回 -1 让 FUN_0204DB24 结束出售循环回到商店菜单。
            ctx.R0 = 0xFFFFFFFFu;
        };

        // 记录当前商店会话的售出计数指针；事件脚本依赖它统计本店卖出的物品种类数。
        var originalSell = F.Patches.FUN_0204DB24;
        F.Patches.FUN_0204DB24 = ctx =>
        {
            uint previous = currentSellCountAddress;
            currentSellCountAddress = ctx.R1;
            try
            {
                originalSell(ctx);
            }
            finally
            {
                currentSellCountAddress = previous;
            }
        };

        GameLogger.Info("SHOPSELL", "shop multi-select sell enabled");
    }

    /// <summary>UI 线程收到批量出售窗口的确认/取消结果时调用。</summary>
    public static void OnUiResult(int arg, string? path)
    {
        lock (Gate)
        {
            pendingArg = arg;
            pendingResult = path;
        }
        Completed.Set();
    }

    private static bool TryBatchSell(RecompContext ctx)
    {
        var snapshot = ContextSnapshot.Capture(ctx);
        uint sellCountAddress = currentSellCountAddress;
        try
        {
            uint savedSp = snapshot.R13;

            // 借当前栈下方的空间放 helper 的输出参数；调用期间模拟线程独占，退出前恢复 SP。
            uint scratch = savedSp - 0x200;
            ctx.R13 = scratch;

            uint charIdx = ctx.R1;
            var items = CollectSellableItems(ctx, charIdx, scratch);
            uint money = Call(ctx, F.FUN_02075834, 0, 0, 0, 0);
            GameLogger.Info("SHOPSELL", $"char={charIdx} sellable={items.Count} money={money}");
            if (items.Count == 0 || Recomp.IsUnwinding) return false;

            string payload = BuildPayload(money, items, "道具店");
            ResetResult();
            if (!UiBridge.mm3_ui_shop_multi_sell_request(payload))
            {
                GameLogger.Warn("SHOPSELL", "UI not ready, falling back to original sell list");
                return false;
            }

            if (!Completed.Wait(RequestTimeoutMs))
            {
                GameLogger.Warn("SHOPSELL", "UI request timed out, falling back to original sell list");
                return false;
            }

            var selected = ParseSelection(items);
            if (pendingArg == 0 || selected.Count == 0)
            {
                GameLogger.Info("SHOPSELL", "batch sell cancelled");
                return true;
            }

            uint added = 0;
            uint removed = 0;
            foreach (var (item, qty) in selected)
            {
                if (Recomp.IsUnwinding) return false;
                uint value = item.Price * qty;
                Call(ctx, F.FUN_02075840, value, 0, 0, 0);
                added += value;
                Call(ctx, F.FUN_02075C50, item.Id, qty, 0, 0);
                removed += qty;
                GameLogger.Info("SHOPSELL", $"sold id={item.Id} name={item.Name} qty={qty} price={item.Price} total={value}");
            }
            uint moneyAfter = Call(ctx, F.FUN_02075834, 0, 0, 0, 0);
            uint remainingKinds = 0;
            uint remainingQuantity = 0;
            foreach (var item in items)
            {
                bool sold = false;
                foreach (var (selectedItem, _) in selected)
                {
                    if (selectedItem.Id == item.Id) { sold = true; break; }
                }
                if (sold) continue;
                remainingKinds++;
                remainingQuantity += (uint)item.Quantity;
            }
            // 原版每成功卖出一格就 *param_2 += 1；批量结算按选中的物品种类数补记，供事件脚本读取。
            if (sellCountAddress != 0)
            {
                uint soldKinds = Memory.Peek<uint>(sellCountAddress);
                Memory.Poke<uint>(sellCountAddress) = soldKinds + (uint)selected.Count;
            }
            // 出售完成后弹出结算提示，向玩家明确展示本次所得与卖后剩余的可售数量。
            UiBridge.mm3_ui_show_toast("info", "批量出售",
                $"出售完成：{selected.Count} 种 {removed} 件，获得 {added} G；剩余可售 {remainingKinds} 种 {remainingQuantity} 件。",
                6000);
            GameLogger.Info("SHOPSELL", $"batch sell done money+={added} items={removed} kinds={selected.Count} moneyBefore={money} moneyAfter={moneyAfter} remainingKinds={remainingKinds} remainingItems={remainingQuantity}");
            return true;
        }
        finally
        {
            snapshot.Apply(ctx);
        }
    }

    /// <summary>
    /// 战车道具店（FUN_0204DE64 的 sVar1==2 分支）的批量出售。
    /// 原版流程：FUN_0203FC2C(6,0,shop) 选战车 → 循环 FUN_0203FC2C(0,tankIdx,0) 逐件选择要卖的条目。
    /// 这里在后者入口拦截：按原版列表构建器 FUN_0203E774 的规则枚举随车道具（group=0）与装备（group=1），
    /// 只保留真正可卖的条目（槽位未锁定、非关键物品、收购类别允许、售价>0），交给多选窗口；
    /// 确认后装备走原版「卸下 + 入账」（FUN_02076540 + FUN_02075840），随车道具直接清空 0x14 槽位并入账，最后返回 -1 收尾。
    /// </summary>
    private static bool TryBatchSellTank(RecompContext ctx)
    {
        var snapshot = ContextSnapshot.Capture(ctx);
        try
        {
            uint savedSp = snapshot.R13;
            uint scratch = savedSp - 0x200;
            ctx.R13 = scratch;

            uint tankIdx = ctx.R1;
            // 不调用原版列表构建器 FUN_0203E774：它会向游戏堆申请一块 0x288 字节的条目缓冲区，内存紧张时
            // 会进入等帧重试循环（RunUntimed 下会卡死）。这里按它的定义直接读取战车记录，得到同样的条目集。
            var items = CollectTankSellableItems(ctx, tankIdx, scratch, out int visibleCount);
            if (Recomp.IsUnwinding) return false;
            GameLogger.Info("SHOPSELL", $"tank={tankIdx} visible={visibleCount} sellable={items.Count}");

            uint tankBase = TankDataBase + tankIdx * (uint)TankStride;
            uint money = Call(ctx, F.FUN_02075834, 0, 0, 0, 0);
            if (items.Count == 0 || Recomp.IsUnwinding) return false;

            string payload = BuildPayload(money, items, "战车道具店");
            ResetResult();
            if (!UiBridge.mm3_ui_shop_multi_sell_request(payload))
            {
                GameLogger.Warn("SHOPSELL", "UI not ready, falling back to original tank sell list");
                return false;
            }
            if (!Completed.Wait(RequestTimeoutMs))
            {
                GameLogger.Warn("SHOPSELL", "UI request timed out, falling back to original tank sell list");
                return false;
            }

            var selected = ParseSelection(items);
            if (pendingArg == 0 || selected.Count == 0)
            {
                GameLogger.Info("SHOPSELL", "tank batch sell cancelled");
                return true;
            }

            uint added = 0;
            foreach (var (item, _) in selected)
            {
                if (Recomp.IsUnwinding) return false;
                uint slot = tankBase + (uint)(item.TankEquipment ? TankEquipmentOffset : TankPropOffset) +
                    (uint)item.TankSlotIndex * (uint)TankSlotSize;
                if (item.TankEquipment)
                {
                    Call(ctx, F.FUN_02076540, slot, 0, 0, 0); // 卸下装备并清空槽位（原版卖装备同款 helper）
                }
                else
                {
                    // 随车道具：整格清空（原版没有卖道具的 helper，按槽位定义直接清掉 0x14 字节）。
                    Zero(slot, TankSlotSize);
                }
                Call(ctx, F.FUN_02075840, item.Price, 0, 0, 0); // 入账
                added += item.Price;
                GameLogger.Info("SHOPSELL", $"tank sold group={(item.TankEquipment ? 1 : 0)} idx={item.TankSlotIndex} id={item.Id} name={item.Name} price={item.Price}");
            }

            uint moneyAfter = Call(ctx, F.FUN_02075834, 0, 0, 0, 0);
            int remaining = items.Count - selected.Count;
            UiBridge.mm3_ui_show_toast("info", "批量出售",
                $"出售完成：{selected.Count} 件战车道具，获得 {added} G；剩余可售 {remaining} 件。", 6000);
            GameLogger.Info("SHOPSELL", $"tank batch sell done money+={added} items={selected.Count} moneyBefore={money} moneyAfter={moneyAfter} remaining={remaining}");
            return true;
        }
        finally
        {
            snapshot.Apply(ctx);
        }
    }

    /// <summary>
    /// 按原版 FUN_0203E774 的规则枚举一辆战车的可卖条目：
    ///   0..8 为随车道具（group 0），9..26 为装备槽（group 1）。
    ///   与原版一样先按当前商店的收购类别过滤（FUN_0203E628），再排除锁定槽位、FUN_0203D284 判定不可卖以及售价为 0 的条目。
    ///   参考 MM2R 的售卖面（存档1），战车道具店的出售列表同时包含随车道具与装备，两者都要可在批量窗口勾选。
    /// </summary>
    internal static List<SellItem> CollectTankSellableItems(RecompContext ctx, uint tankIdx, uint scratch, out int visibleCount)
    {
        var items = new List<SellItem>();
        visibleCount = 0;
        uint tankBase = TankDataBase + tankIdx * (uint)TankStride;
        uint shopFilter = Memory.Peek<uint>(ShopFilterAddress + 0x14);
        for (int i = 0; i < TankListMaxEntries; i++)
        {
            bool equipment = i >= 9;
            int index = equipment ? i - 9 : i;
            uint slot = tankBase + (uint)(equipment ? TankEquipmentOffset : TankPropOffset) + (uint)index * (uint)TankSlotSize;
            // 每个槽位 0x14 字节：+0x00 物品 id，+0x10 锁定/占用标记（FUN_0204DE64 战车出售循环）。
            uint id = Memory.Peek<ushort>(slot);
            if (id == 0) continue;
            if (shopFilter != 0xFFFFFFFFu)
            {
                uint allowed = Call(ctx, F.FUN_0203E628, id, 0, 0, 0);
                if (Recomp.IsUnwinding) return items;
                if (allowed == 0) continue;
            }
            visibleCount++;
            // 原版列表也会列出锁定装备（选中时只弹出不可卖提示），批量窗口只列真正可卖的条目。
            if (Memory.Peek<byte>(slot + 0x10) != 0) continue;
            if (Call(ctx, F.FUN_0203D284, id, 0, 0, 0) == 0) continue;
            if (Recomp.IsUnwinding) return items;

            Zero(scratch, 0x30);
            Call(ctx, F.FUN_0203C8C0, scratch + 0x10, id, 0, 0);
            uint price = Call(ctx, F.FUN_0203E918, scratch + 0x10, 0, 0, 0);
            if (Recomp.IsUnwinding) return items;
            if (price == 0) continue;
            string name = ReadItemName(ctx, scratch + 0x10, (int)id);
            if (Recomp.IsUnwinding) return items;
            uint key = ((equipment ? 1u : 0u) << 24) | (uint)index;
            items.Add(new SellItem(id, price, 1, name, key, index, equipment));
            GameLogger.Info("SHOPSELL", $"tank item group={(equipment ? 1 : 0)} idx={index} slot=0x{slot:X} id={id} name={name} price={price}");
        }
        return items;
    }

    private static List<SellItem> CollectSellableItems(RecompContext ctx, uint charIdx, uint scratch)
    {
        var result = new List<SellItem>();
        var seen = new HashSet<uint>();
        uint slotCount = Call(ctx, F.FUN_02075C00, charIdx, 0, 0, 0);
        if (Recomp.IsUnwinding) return result;

        // 原版列表预构建就是 0..FUN_02075C00(char) 逐格读取，这里沿用同一枚举范围。
        for (uint index = 0; index < slotCount; index++)
        {
            Zero(scratch, 0x30);
            Call(ctx, F.FUN_02075BC4, charIdx, index, scratch, scratch + 4);
            if (Recomp.IsUnwinding) return result;
            uint id = Memory.Peek<uint>(scratch);
            if (id == 0 || !seen.Add(id)) continue;

            uint info = scratch + 0x10;
            Call(ctx, F.FUN_0203C8C0, info, id, 0, 0);
            if (Recomp.IsUnwinding) return result;

            // 与 FUN_0203D284 的可出售判定保持一致：买价 >= 3、种类不是 0x0B、关键物品标记不为 2。
            uint buyPrice = Memory.Peek<uint>(info + 4);
            byte category = Memory.Peek<byte>(info + 2);
            byte flag = Memory.Peek<byte>(info + 9);
            if (buyPrice < 3 || category == 0x0B || flag == 2) continue;

            uint price = Call(ctx, F.FUN_0203E918, info, 0, 0, 0);
            if (Recomp.IsUnwinding) return result;
            if (price == 0) continue;

            Zero(scratch + 8, 8);
            Call(ctx, F.FUN_02075CCC, id, scratch + 8, scratch + 0xC, 0);
            if (Recomp.IsUnwinding) return result;
            int qty = Memory.Peek<byte>(scratch + 8);
            if (qty <= 0) continue;

            string name = ReadItemName(ctx, info, (int)id);
            if (Recomp.IsUnwinding) return result;
            result.Add(new SellItem(id, price, qty, name, id));
            GameLogger.Info("SHOPSELL", $"found id={id} name={name} price={price} qty={qty}");
        }
        return result;
    }

    private static string ReadItemName(RecompContext ctx, uint info, int id)
    {
        uint ptr = Call(ctx, F.FUN_020750A0, info, 0, 0, 0);
        if (ptr == 0) return "";
        var sb = new StringBuilder(24);
        for (uint i = 0; i < 64; i++)
        {
            ushort ch = Memory.Peek<ushort>(ptr + i * 2);
            if (ch == 0) break;
            sb.Append((char)ch);
        }
        return ShopMultiSellNames.Decode(sb.ToString(), id).Trim();
    }

    private static string BuildPayload(uint money, List<SellItem> items, string shopTitle)
    {
        var sb = new StringBuilder();
        sb.Append("M\t").Append(money).Append('\n');
        sb.Append("S\t").Append(shopTitle).Append('\n');
        foreach (var item in items)
        {
            string name = item.Name.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
            sb.Append("I\t").Append(item.Key).Append('\t').Append(item.Price).Append('\t')
                .Append(item.Quantity).Append('\t').Append(name).Append('\n');
        }
        return sb.ToString();
    }

    private static List<(SellItem Item, uint Quantity)> ParseSelection(List<SellItem> items)
    {
        var selected = new List<(SellItem, uint)>();
        lock (Gate)
        {
            if (pendingArg == 0 || string.IsNullOrEmpty(pendingResult)) return selected;
            foreach (string line in pendingResult.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = line.Trim().Split('\t');
                if (parts.Length < 2 || !uint.TryParse(parts[0], out uint key) ||
                    !uint.TryParse(parts[1], out uint qty) || qty == 0) continue;
                // 只接受本窗口实际展示过的物品，并限制在显示的数量以内。
                foreach (var item in items)
                {
                    if (item.Key != key) continue;
                    selected.Add((item, Math.Min(qty, (uint)item.Quantity)));
                    break;
                }
            }
        }
        return selected;
    }

    private static void ResetResult()
    {
        lock (Gate)
        {
            pendingArg = 0;
            pendingResult = null;
        }
        Completed.Reset();
    }

    /// <summary>调用一个 ARM9 helper；每次调用都用独立返回哨兵，避免前一个 helper 污染 R14。</summary>
    private static uint Call(RecompContext ctx, RecompFunc func, uint r0, uint r1, uint r2, uint r3)
    {
        // 注意：这里不能在 Scheduler.RunUntimed 里调用。物品信息/价格等 helper 内部会走文件/卡带访问，
        // 需要调度器事件推进（RunUntimed 会把 NextEvent 置为 MaxValue，导致卡带等待循环永不结束）。
        ctx.R0 = r0;
        ctx.R1 = r1;
        ctx.R2 = r2;
        ctx.R3 = r3;
        ctx.R14 = HelperReturn;
        func(ctx);
        return ctx.R0;
    }

    private static void Zero(uint address, int bytes)
    {
        for (int i = 0; i < bytes; i++) Memory.Poke<byte>(address + (uint)i) = 0;
    }

    /// <summary>保存/恢复调用者的完整现场，包括被调用者必须保留的 R4-R11。</summary>
    private struct ContextSnapshot
    {
        public uint R0, R1, R2, R3, R4, R5, R6, R7, R8, R9, R10, R11, R12, R13, R14;
        public bool N, Z, C, V, Q;
        public uint Cpsr;

        public static ContextSnapshot Capture(RecompContext ctx) => new()
        {
            R0 = ctx.R0, R1 = ctx.R1, R2 = ctx.R2, R3 = ctx.R3,
            R4 = ctx.R4, R5 = ctx.R5, R6 = ctx.R6, R7 = ctx.R7,
            R8 = ctx.R8, R9 = ctx.R9, R10 = ctx.R10, R11 = ctx.R11,
            R12 = ctx.R12, R13 = ctx.R13, R14 = ctx.R14,
            N = ctx.N, Z = ctx.Z, C = ctx.C, V = ctx.V, Q = ctx.Q,
            Cpsr = ctx.CPSR,
        };

        public readonly void Apply(RecompContext ctx)
        {
            // 先恢复模式和标志位，再写回通用寄存器（切换模式可能重绑 SP/LR）。
            ctx.WriteCPSR(Cpsr, 0x9);
            ctx.R0 = R0; ctx.R1 = R1; ctx.R2 = R2; ctx.R3 = R3;
            ctx.R4 = R4; ctx.R5 = R5; ctx.R6 = R6; ctx.R7 = R7;
            ctx.R8 = R8; ctx.R9 = R9; ctx.R10 = R10; ctx.R11 = R11;
            ctx.R12 = R12; ctx.R13 = R13; ctx.R14 = R14;
            ctx.N = N; ctx.Z = Z; ctx.C = C; ctx.V = V; ctx.Q = Q;
        }
    }
}
