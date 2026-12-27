using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.Features.StampShopSell;
using MetalMax3.NativeGame.Service;
using MetalMax3.Ui;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Features.StorageDeposit;

/// <summary>
/// 仓库管理员「存东西 → 战车用道具 → 要寄存吗」的批量寄存改造：
/// 原版 <c>FUN_0204C3C8</c> 在「战车用道具」分支（<c>0x0204C45E..0x0204C626</c>）里，
/// 选好战车并回答「要寄存吗(0x585CCCC7)」后会调用 <c>FUN_0203FC2C(r0=0, r1=车ID, r2=&out)</c>
/// 打开原版战车物品选择器（调用返回地址 <c>0x0204C52A</c>）。
/// 本控制器按 caller LR + r0 接管这一次调用，改用 1:1 下屏批量列表（<see cref="StorageDepositOverlay"/>）：
/// 显示该战车货舱 18 格 + 装备 9 格，A 标记、Y 确认后一次性写入仓库并清空战车槽位，
/// 最后回传负数让原版回到仓库主菜单；取消/回退则交给后续挂钩或原版函数。
/// </summary>
internal static class StorageDepositController
{
    /// <summary>
    /// 原版仓库管理员 <c>FUN_0204C3C8</c> 中 <c>bl 0x0203FC2C</c>（0x0204C526）的返回地址。
    /// 该处 r0=0（战车物品列表模式）、r1=已选战车 ID。
    /// </summary>
    private const uint DepositSelectReturn = 0x0204C52Au;

    /// <summary>队伍可见战车表（4 槽 sbyte，-1 表示空位），与出售界面 L/R 切车一致。</summary>
    private const uint VehicleIndexTable = 0x0219F804u;

    private static bool s_installed;
    private static bool s_trace;
    private static bool s_ui;

    internal static bool Trace => s_trace;

    internal static void Install(string? romHash, bool debug, bool uiEnabled, bool traceEnabled)
    {
        // 复用设置界面「优化售出界面 / Debug 日志」开关；环境变量保留作开发/测试覆盖。
        bool envTrace = Environment.GetEnvironmentVariable("MM3_STORAGE_DEPOSIT_TRACE") == "1";
        bool envUi = Environment.GetEnvironmentVariable("MM3_STORAGE_DEPOSIT_UI") == "1";
        s_trace = debug || traceEnabled || envTrace;
        s_ui = uiEnabled || envUi;
        if (s_installed || romHash is not (RomVersions.ChineseMerged or RomVersions.ChineseBase) ||
            (!s_trace && !s_ui)) return;

        var nativeSelect = F.Patches.FUN_0203FC2C;
        F.Patches.FUN_0203FC2C = ctx =>
        {
            if ((ctx.R14 & ~1u) == DepositSelectReturn && !Recomp.HasPendingResume && !Recomp.IsUnwinding)
            {
                if (s_ui && ctx.R0 == 0 && TryDepositVehicleItems(ctx)) return;
                if (s_trace) Log($"未接管/回退 r0={ctx.R0} r1={ctx.R1} r2={ctx.R2} ui={s_ui}");
            }
            nativeSelect(ctx);
        };
        s_installed = true;
        Log($"挂钩已安装（UI={(s_ui ? "批量寄存列表" : "只读")}，trace={s_trace}）");
    }

    /// <summary>接管仓库「战车用道具 → 要寄存吗」的选物调用；返回 true 表示已处理（含取消）。</summary>
    private static bool TryDepositVehicleItems(RecompContext ctx)
    {
        int vehicleId = (int)ctx.R1;
        if (vehicleId is < 0 or >= 12) return false;
        byte[] ram = NativeGameMemory.ReadLiveRam();
        var layout = NativeStorageService.ReadLayout(ram);
        if (layout is null) return false;
        int freeSlots = Math.Max(0, layout.Capacity - NativeStorageService.CountOccupied(ram, layout));
        if (freeSlots <= 0)
        {
            // 仓库没有空格：交给原版弹「仓库装满」提示。
            if (s_trace) Log("仓库没有空格，交回原版处理");
            return false;
        }

        var vehicleIds = new List<int>();
        for (int k = 0; k < 4; k++)
        {
            int vid = (sbyte)NativeGameMemory.ReadU8(ram, VehicleIndexTable + (uint)k);
            if (vid >= 0 && vid < 12 && !vehicleIds.Contains(vid)) vehicleIds.Add(vid);
        }
        if (!vehicleIds.Contains(vehicleId)) vehicleIds.Insert(0, vehicleId);

        IReadOnlyList<NativeShopService.SaleRow> rows = NativeStorageService.BuildVehicleDepositRows(ram, vehicleId);
        StampShopSellOverlayView.InvalidatePreviewCache();
        var overlay = new StorageDepositOverlay(vehicleId, vehicleIds, rows, freeSlots);
        uint returnAddress = ctx.R14 & ~1u;
        if (s_trace) Log($"进入批量寄存 车辆={vehicleId} [{NativeShopService.ReadVehicleTitle(vehicleId).Name}] 行数={rows.Count} 仓库空格={freeSlots}");
        var end = NativeDialogPresentation.RunOverlay(ctx, "寄存", overlay.InitialOptions, overlay);
        if (Recomp.IsUnwinding) return true;
        // 会话结束后先隐藏列表/确认面板/光标位图，再弹后续确认与汇总对话。
        overlay.Close();

        if (end.Code != DepositOverlayCode.ConfirmDeposit)
        {
            ctx.R0 = 0xFFFFFFFFu;
            if (s_trace) Log($"取消寄存 车辆={vehicleId} outcome={end.Code} dialog=[{GameDialogs.Diagnose()}]");
            return true;
        }

        List<NativeShopService.SaleRow> picked = overlay.BuildPicked();
        if (picked.Count == 0)
        {
            ctx.R0 = 0xFFFFFFFFu;
            if (s_trace) Log("确认寄存但未标记任何物品");
            return true;
        }

        // 原版寄存引擎(12)/C装置(13)前会二次确认（0x0204C592..0x0204C5BE）：拆下后战车无法行驶。
        if (picked.Any(NativeStorageService.IsDriveEquipment))
        {
            bool confirmed = NativeDialogPresentation.TryChoose(ctx, "寄存确认",
                "寄存引擎或C装置后，这辆战车将无法行驶。\n确定要寄存吗？",
                [new(0, "确定寄存"), new(1, "取消")], out int choice);
            if (Recomp.IsUnwinding) return true;
            if (!confirmed || choice != 0)
            {
                ctx.R0 = 0xFFFFFFFFu;
                if (s_trace) Log("引擎/C装置寄存确认被取消");
                return true;
            }
        }

        NativeStorageService.DepositResult result = NativeStorageService.DepositVehicleSlots(picked);
        StampShopSellOverlayView.InvalidatePreviewCache();
        // 原版确认音（0x27）。
        if (!NativeSe.Play(ctx, returnAddress, NativeSe.Click)) return true;

        string summary = $"已将 {result.DepositedSlots} 格（共 {result.DepositedUnits} 件）物品寄存到仓库，仓库剩余 {result.RemainingFreeSlots} 格。";
        IReadOnlyList<string> pages = StampShopSellController.PaginateDialogText(summary, maxUnitsPerLine: 34, maxLinesPerPage: 3);
        foreach (string page in pages)
        {
            if (!NativeDialogPresentation.TryChoose(ctx, "寄存完成", page, [new(0, "继续")], out _))
                break;
            if (Recomp.IsUnwinding) return true;
        }
        if (s_trace) Log($"批量寄存 车辆={vehicleId} 格数={result.DepositedSlots} 件数={result.DepositedUnits} " +
            $"剩余={result.RemainingFreeSlots} [{string.Join("、", result.Names)}]");

        // 回传负数（非 -99）让原版 0x0204C52A 走 0x0204C626 → 0x0204CCB6 回到仓库主菜单。
        ctx.R0 = 0xFFFFFFFFu;
        return true;
    }

    internal static void Log(string message)
    {
        GameLogger.Info("STORAGE-DEPOSIT", message);
        Console.Error.WriteLine($"[STORAGE-DEPOSIT] {message}");
    }
}
