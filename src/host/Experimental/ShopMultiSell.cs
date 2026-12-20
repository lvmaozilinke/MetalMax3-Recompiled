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
/// 原版出售列表由 FUN_0203FC2C(listType = 1, charIdx, 0) 打开，玩家每次只能挑一件。
/// 这里在列表入口处拦截，读取角色背包里真正可出售的物品，交给原生 UI 多选，
/// 确认后在模拟线程里统一加钱、扣库存，再让原调用者按「取消列表」路径回到商店菜单。
/// </summary>
internal static class ShopMultiSell
{
    private const uint SellListType = 1;
    private const int RequestTimeoutMs = 300_000;

    // 单次合成调用使用的 Thumb 返回哨兵。被调函数入口会记住 R14，遇到 BX LR 回到该地址即返回。
    private const uint HelperReturn = 0x02000001u;

    // FUN_0204DB24 在 0x0204DB6E 调用出售列表；只拦截这个调用点，避免误伤其它使用列表类型 1 的界面。
    private const uint SellListReturnAddress = 0x0204DB73u;

    private static bool installed;
    private static readonly object Gate = new();
    private static readonly ManualResetEventSlim Completed = new(false);
    private static string? pendingResult;
    private static int pendingArg;
    // FUN_0204DB24 的第二个参数（R1）是本次商店会话的售出种类计数；普通商店为 0，事件脚本传入非空指针。
    private static uint currentSellCountAddress;

    private readonly record struct SellItem(uint Id, uint Price, int Quantity, string Name);

    public static void Install()
    {
        if (installed) return;
        installed = true;

        var original = F.Patches.FUN_0203FC2C;
        F.Patches.FUN_0203FC2C = ctx =>
        {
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

            string payload = BuildPayload(money, items);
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

            string name = ReadItemName(ctx, info);
            if (Recomp.IsUnwinding) return result;
            result.Add(new SellItem(id, price, qty, name));
            GameLogger.Info("SHOPSELL", $"found id={id} name={name} price={price} qty={qty}");
        }
        return result;
    }

    private static string ReadItemName(RecompContext ctx, uint info)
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
        return ShopMultiSellNames.Decode(sb.ToString()).Trim();
    }

    private static string BuildPayload(uint money, List<SellItem> items)
    {
        var sb = new StringBuilder();
        sb.Append("M\t").Append(money).Append('\n');
        foreach (var item in items)
        {
            string name = item.Name.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
            sb.Append("I\t").Append(item.Id).Append('\t').Append(item.Price).Append('\t')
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
                if (parts.Length < 2 || !uint.TryParse(parts[0], out uint id) ||
                    !uint.TryParse(parts[1], out uint qty) || qty == 0) continue;
                // 只接受本窗口实际展示过的物品，并限制在显示的数量以内。
                foreach (var item in items)
                {
                    if (item.Id != id) continue;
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
        // helper 调用不计入游戏时间，也不在阻塞界面期间推进中断调度器。
        NTRModern.ARM9.Scheduler.RunUntimed(() =>
        {
            ctx.R0 = r0;
            ctx.R1 = r1;
            ctx.R2 = r2;
            ctx.R3 = r3;
            ctx.R14 = HelperReturn;
            func(ctx);
        });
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
