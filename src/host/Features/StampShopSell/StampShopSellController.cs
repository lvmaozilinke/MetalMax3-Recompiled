using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame.Entity.Item;
using MetalMax3.NativeGame.Service;
using MetalMax3.Ui;
using F = RecompiledFuncs.ARM9.Funcs;
using Memory = NTRModern.ARM9.Memory;

namespace MetalMax3.Features.StampShopSell;

/// <summary>
/// 商店「卖东西」功能的总控（出售功能包内）：
/// <list type="bullet">
/// <item>类别菜单阶段（<c>FUN_02041340</c>）：上屏保留原版类别界面，光标移动时在下屏实时预览对应物品。</item>
/// <item>物品选择阶段（<c>FUN_0203FC2C</c>）：用 1:1 复刻 demo 的下屏 9 行绿色像素窗口接管，
/// 状态机在 <see cref="StampShopSellOverlay"/>，页面在 <see cref="StampShopSellPage"/>。</item>
/// <item>商店类型由 <see cref="s_shops"/> 档案按 caller LR 判断：印章店（计积分、发奖品），
/// 普通店只结算金额。新增商店只需在 <see cref="s_shops"/> 加一条档案。</item>
/// </list>
/// </summary>
internal static class StampShopSellController
{
    /// <summary>类别菜单光标布局：印章店为偶数背包/奇数战车交替；普通店为纯 4 类背包 0..3。</summary>
    private enum CategoryLayout { InterleavedVehicle, FlatBag }

    /// <summary>一家接入自绘卖东西窗口的商店档案（「判断是积分店还是普通店」就在这里）。</summary>
    internal sealed record SellShopProfile(
        string Name,
        uint CategoryMenuReturn,     // FUN_02041340 的调用者 LR（下屏预览）
        uint SelectItemReturn,       // FUN_0203FC2C 的调用者 LR（接管选物）
        uint DoneMessageReturn,      // 结算后 FUN_0203C0D8 的调用者 LR（替换/吞掉结束消息）
        uint DoneMessageId,          // 该结束消息 ID
        bool CountsStamps);          // 是否累计印章并发奖品

    // 通过反编译 + 实机 trace 确认的商店卖东西流程；每店有独立的类别菜单/选物/结束消息 caller。
    private static readonly SellShopProfile[] s_shops =
    [
        new("集换印章店", 0x0204B2F5u, 0x0204B375u, 0x0204B39Fu, 0x68915586u, CountsStamps: true),
        new("人类用品店", 0x0204DB3Fu, 0x0204DB73u, 0x0204DB53u, 0x28239D6Au, CountsStamps: false),
        new("酒吧酒保",   0x02045DB1u, 0x02045DD5u, 0x02045D99u, 0xA80BE660u, CountsStamps: false),
        new("战车用品店", 0u,          0x0204E527u, 0u,          0u,          CountsStamps: false),
    ];

    // 已知非卖东西的 FUN_0203FC2C caller，不参与接管也不打诊断。
    private static readonly HashSet<uint> s_ignoredSelectCallers = [0x0204B665u];

    private const uint SaleUiStateAddress = 0x020FCDECu + 0x20u;
    private const uint MenuCursorAddress = 0x021A4820u;
    private const uint VehicleIndexTable = 0x0219F804u;

    private static bool s_installed;
    private static bool s_trace;
    private static bool s_ui;
    [ThreadStatic] private static bool s_inCategoryMenu;
    [ThreadStatic] private static CategoryLayout s_categoryLayout = CategoryLayout.InterleavedVehicle;
    [ThreadStatic] private static int s_lastCursor = -1;
    [ThreadStatic] private static string? s_saleSummary;
    [ThreadStatic] private static bool s_skipSaleDoneMessage;
    [ThreadStatic] private static bool s_categoryCountsStamps;

    internal static bool Trace => s_trace;

    internal static void Install(string? romHash, bool debug, bool uiEnabled, bool traceEnabled)
    {
        // 设置界面「优化售出界面 / Debug 日志」为主；环境变量保留作开发/测试覆盖。
        bool envTrace = Environment.GetEnvironmentVariable("MM3_STAMP_SHOP_SELL_TRACE") == "1";
        bool envUi = Environment.GetEnvironmentVariable("MM3_STAMP_SHOP_SELL_UI") == "1";
        s_trace = debug || traceEnabled || envTrace;
        s_ui = uiEnabled || envUi;
        if (s_installed || romHash is not (RomVersions.ChineseMerged or RomVersions.ChineseBase) ||
            (!s_trace && !s_ui)) return;

        // 1) 类别菜单：只做光标观测与下屏实时预览，不改变原版按键与返回值。
        var nativeCategoryMenu = F.Patches.FUN_02041340;
        F.Patches.FUN_02041340 = ctx =>
        {
            var shop = FindByCategoryMenu(ctx.R14);
            if (shop is null || !s_ui)
            {
                if (s_trace && shop is null && !Recomp.HasPendingResume && !Recomp.IsUnwinding)
                    Log($"未登记类别菜单 caller=0x{ctx.R14:X8} r0={ctx.R0} r1={ctx.R1} cursor={ReadCursor()}");
                nativeCategoryMenu(ctx);
                return;
            }
            if (s_trace && !Recomp.HasPendingResume && !Recomp.IsUnwinding)
                Log($"[{shop.Name}] 进入类别菜单 caller: r0={ctx.R0} cursor={ReadCursor()} vehicles=[{ReadVehicleTable()}]");
            s_inCategoryMenu = true;
            s_categoryCountsStamps = shop.CountsStamps;
            // FUN_02041340 的 r0 决定是否构造战车项：0=纯背包 4 类(cursor 0..3)，非0=背包/战车交错。
            s_categoryLayout = ctx.R0 == 0 ? CategoryLayout.FlatBag : CategoryLayout.InterleavedVehicle;
            s_lastCursor = -1;
            StampShopSellOverlayView.InvalidatePreviewCache();
            nativeCategoryMenu(ctx);
            if (!Recomp.IsUnwinding && !Recomp.HasPendingResume)
            {
                s_inCategoryMenu = false;
                s_categoryCountsStamps = false;
                StampShopSellOverlayView.Hide();
                StampShopSellOverlayView.HideStampProgress();
            }
        };

        // 2) 帧更新：原版类别菜单循环内每帧调用，用于检测光标移动并刷新下屏预览。
        var nativeFrame = F.Patches.FUN_020249A8;
        F.Patches.FUN_020249A8 = ctx =>
        {
            if (s_ui && s_inCategoryMenu && !Recomp.IsUnwinding)
                UpdateCategoryPreview();
            nativeFrame(ctx);
        };

        // 3) 物品选择：接管为 1:1 下屏 9 行窗口，按原版 ABI 回传选中编码。
        var nativeSelect = F.Patches.FUN_0203FC2C;
        F.Patches.FUN_0203FC2C = ctx =>
        {
            var shop = FindBySelectItem(ctx.R14);
            bool knownSell = shop is not null && !Recomp.HasPendingResume;
            if (knownSell && s_ui && !Recomp.IsUnwinding)
            {
                if (TrySelectSaleItem(ctx, nativeSelect, shop!)) return;
            }
            if (s_trace && shop is null && !s_ignoredSelectCallers.Contains(ctx.R14) &&
                !Recomp.HasPendingResume && !Recomp.IsUnwinding)
                Log($"未登记选物 caller=0x{ctx.R14:X8} r0={ctx.R0} r1={ctx.R1} r2={ctx.R2}");
            uint r0 = ctx.R0, r1 = ctx.R1, r2 = ctx.R2;
            nativeSelect(ctx);
            if (knownSell && s_trace && !Recomp.IsUnwinding)
                Log($"[{shop!.Name}] 原版回退 r0={r0} r1={r1} r2={r2} → 0x{ctx.R0:X8}");
        };

        // 4) 卖出完成消息：吞掉原版日语结束消息，或兜底补弹中文汇总。
        var nativeMessage = F.Patches.FUN_0203C0D8;
        F.Patches.FUN_0203C0D8 = ctx =>
        {
            if (s_ui && FindByDoneMessage(ctx.R14, ctx.R0) is not null &&
                !Recomp.HasPendingResume && !Recomp.IsUnwinding)
            {
                if (s_skipSaleDoneMessage)
                {
                    s_skipSaleDoneMessage = false;
                    return;
                }
                if (s_saleSummary is { } summary)
                {
                    s_saleSummary = null;
                    if (NativeDialogPresentation.TryChoose(ctx, "卖出完成", summary, [new(0, "继续")], out _))
                        return;
                }
            }
            nativeMessage(ctx);
        };
        s_installed = true;
        Log($"挂钩已安装（UI={(s_ui ? "1:1 下屏" : "只读")}，trace={s_trace}）");
    }

    private static SellShopProfile? FindByCategoryMenu(uint lr) =>
        lr != 0 ? Array.Find(s_shops, s => s.CategoryMenuReturn == lr) : null;

    private static SellShopProfile? FindBySelectItem(uint lr) =>
        Array.Find(s_shops, s => s.SelectItemReturn == lr);

    private static SellShopProfile? FindByDoneMessage(uint lr, uint id) =>
        lr != 0 ? Array.Find(s_shops, s => s.DoneMessageReturn == lr && s.DoneMessageId == id) : null;

    private static int ReadCursor() => (int)NativeGameMemory.ReadU32(NativeGameMemory.ReadLiveRam(), MenuCursorAddress);

    private static string ReadVehicleTable()
    {
        byte[] ram = NativeGameMemory.ReadLiveRam();
        var parts = new List<string>();
        for (int i = 0; i < 4; i++)
            parts.Add(((sbyte)NativeGameMemory.ReadU8(ram, VehicleIndexTable + (uint)i)).ToString());
        return string.Join(",", parts);
    }

    /// <summary>
    /// 类别菜单光标 → 实际进入 <c>FUN_0203FC2C</c> 的 (r0 模式, r1 编码)。
    /// 印章店交错（偶数=背包类别，奇数=战车 0x0219F804[k]）；普通店纯背包 0..3。
    /// </summary>
    private static (bool Vehicle, int Code, bool Valid) ResolveCategory(int cursor, CategoryLayout layout)
    {
        if (layout == CategoryLayout.FlatBag)
            return (false, cursor, cursor is >= 0 and <= 3);
        int k = cursor / 2;
        if ((cursor & 1) == 0)
            return (false, k, k is >= 0 and <= 3);
        int vehicleIndex = (sbyte)NativeGameMemory.ReadU8(NativeGameMemory.ReadLiveRam(), VehicleIndexTable + (uint)k);
        return (true, vehicleIndex, vehicleIndex >= 0);
    }

    /// <summary>类别光标变化时按当前光标类别刷新下屏预览。</summary>
    private static void UpdateCategoryPreview()
    {
        // 集换印章店类别选择阶段：上屏顶部显示「当前积分 xxxx」小横条；
        // 进入无限/有界选物会话（GameDialogs.CapturesInput）后自动隐藏，退回类别菜单自动再显示。
        if (s_categoryCountsStamps && !GameDialogs.CapturesInput)
            StampShopSellOverlayView.ShowStampProgress(NativeShopService.GetStampProgress().Total);
        int cursor = ReadCursor();
        if (cursor == s_lastCursor) return;
        s_lastCursor = cursor;
        var (vehicle, code, valid) = ResolveCategory(cursor, s_categoryLayout);
        if (s_trace) Log($"类别光标变化 cursor={cursor} → {(vehicle ? "车辆" : "背包")} code={code} valid={valid} vehicles=[{ReadVehicleTable()}]");
        if (!valid)
        {
            StampShopSellOverlayView.Hide();
            return;
        }
        // 类别菜单期间库存不变，用 (vehicle,code) 作缓存键，快速来回切换只重绘一次。
        int previewKey = (vehicle ? 0x10000 : 0) | (code & 0xFFFF);
        StampShopSellOverlayView.ShowPreview(
            StampShopSellPage.BuildFrame(vehicle, code, 0, 0, null, showCursor: false), previewKey);
    }

    /// <summary>弹出 1:1 下屏多选窗口并处理结果：A 标 OK、Y 确认卖出、B 取消、←/→ 翻页、战车 L/R 切车。</summary>
    private static bool TrySelectSaleItem(RecompContext ctx, LibRecomp.RecompFunc nativeSelect, SellShopProfile shop)
    {
        uint returnAddress = ctx.R14 & ~1u;
        // 原版 FUN_0204B34C (r0=0) 为车辆列表；FUN_0204B36A (r0=1) 为背包四类。
        bool vehicleMode = ctx.R0 == 0;
        int currentVehicle = (int)ctx.R1;
        Memory.Write32(SaleUiStateAddress, 0xFFFFFFFFu);
        s_skipSaleDoneMessage = false;
        s_saleSummary = null;
        if (s_trace) Log($"[{shop.Name}] 进入自绘分支 mode={(vehicleMode ? "车辆" : "背包")} code={currentVehicle} 积分={shop.CountsStamps}");

        // 战车列表：从队伍战车表 0x0219F804 前 4 个槽读出当前可见车辆 ID（原版循环都只读 4 槽）。
        var vehicleIds = new List<int>();
        if (vehicleMode)
        {
            byte[] ram = NativeGameMemory.ReadLiveRam();
            for (int k = 0; k < 4; k++)
            {
                int vid = (sbyte)NativeGameMemory.ReadU8(ram, VehicleIndexTable + (uint)k);
                if (vid >= 0 && !vehicleIds.Contains(vid)) vehicleIds.Add(vid);
            }
            if (!vehicleIds.Contains(currentVehicle)) vehicleIds.Insert(0, currentVehicle);
        }

        IReadOnlyList<NativeShopService.SaleRow> rows = StampShopSellPage.BuildRows(vehicleMode, currentVehicle);
        if (rows.Count == 0)
        {
            nativeSelect(ctx);
            return true;
        }

        var overlay = new StampShopSellOverlay(shop, vehicleMode, currentVehicle, vehicleIds, rows);
        var end = NativeDialogPresentation.RunOverlay(ctx, "出售", overlay.InitialOptions, overlay);
        if (Recomp.IsUnwinding) return true;

        if (end.Code != SellOverlayCode.ConfirmSale)
        {
            overlay.Close();
            ctx.R0 = 0xFFFFFFFFu;
            if (s_trace) Log($"取消 mode={(vehicleMode ? "车辆" : "背包")} code={overlay.CurrentVehicle} rows={overlay.Rows.Count} " +
                $"outcome={end.Code} dialog=[{GameDialogs.Diagnose()}]");
            return true;
        }

        // 汇总所有标记 OK 的行及其选定数量（含 L/R 切过的其它战车），一次性自绘结算。
        var picked = overlay.BuildPicked();
        if (picked.Count == 0)
        {
            overlay.Close();
            ctx.R0 = 0xFFFFFFFFu;
            if (s_trace) Log("Y键卖出：未标记任何可卖物品");
            return true;
        }
        StampShopSellOverlayView.InvalidatePreviewCache();
        var result = NativeShopService.SettleBatchSale(picked, shop.CountsStamps);
        // 原版确认/点击音（0x27）。
        if (!NativeSe.Play(ctx, returnAddress, NativeSe.Click)) return true;

        // 1) 先弹中文结算汇总（玩家按 A 逐页确认后，才走原版逐档发奖）。
        string summary;
        if (shop.CountsStamps)
        {
            var expected = NativeShopService.GetClaimableRewards(result.StampTotal);
            string rewardLine = expected.Count > 0
                ? $"将获得 {expected.Count} 档印章奖品：{string.Join("、", expected.Select(g => NativeItemInfoService.Get(g.ItemId).Name))}"
                : "本次未达到下一档印章奖品门槛。";
            summary = $"共卖出 {result.ItemCount} 件物品，合计 {result.TotalPrice} G。\n" +
                $"本次获得印章 +{result.EarnedStamps}（累计 {result.StampTotal}）\n" + rewardLine;
        }
        else
        {
            summary = $"共卖出 {result.ItemCount} 件物品，合计 {result.TotalPrice} G。";
        }
        StampShopSellOverlayView.Hide();
        StampShopSellOverlayView.HideQtyPick();
        // .game-dialog modal-body 为 nowrap + 固定约 3 行高，长文本必须折行并分页，否则冲出屏幕。
        IReadOnlyList<string> pages = PaginateDialogText(summary, maxUnitsPerLine: 34, maxLinesPerPage: 3);
        bool summaryShown = true;
        foreach (string summaryPage in pages)
        {
            if (!NativeDialogPresentation.TryChoose(ctx, "卖出完成", summaryPage, [new(0, "继续")], out _))
            {
                summaryShown = false;
                break;
            }
            if (Recomp.IsUnwinding) return true;
        }

        // 2) 汇总确认后，仅印章店逐档调原版 FUN_0204B01C(itemId) 发奖。
        int granted = 0;
        List<string> rewardNames = [];
        bool grantedOk = true;
        if (shop.CountsStamps)
            grantedOk = GrantRewards(ctx, returnAddress, result.StampTotal, out granted, rewardNames);
        if (s_trace) Log($"[{shop.Name}] 批量卖出 {result.ItemCount} 项 总金额={result.TotalPrice}G 印章+{result.EarnedStamps} " +
            $"累计印章={result.StampTotal} 发放奖品={granted} 档 [{string.Join("、", rewardNames)}]");
        if (!grantedOk) return true;

        // 3) 汇总已先行弹出：吞掉原版结束消息或兜底补弹；回传 -99 走原版结算分支。
        s_skipSaleDoneMessage = summaryShown;
        s_saleSummary = summaryShown ? null : (pages.Count > 0 ? pages[0] : summary);
        ctx.R0 = unchecked((uint)(-99));
        return true;
    }

    /// <summary>按累计印章逐档调原版 FUN_0204B01C(r0=奖品物品ID) 发奖（r0=0 成功、1 失败）。</summary>
    private static bool GrantRewards(RecompContext ctx, uint returnAddress, int stamps,
        out int granted, List<string> rewardNames)
    {
        granted = 0;
        foreach (var grant in NativeShopService.GetClaimableRewards(stamps))
        {
            var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
            ctx.R0 = (uint)grant.ItemId;
            ctx.R1 = 0;
            ctx.R2 = 0;
            ctx.R3 = 0;
            ctx.R14 = returnAddress;
            F.FUN_0204B01C(ctx);
            int result = (int)ctx.R0;
            if (Recomp.IsUnwinding) return false;
            (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
            if (result != 0) break;
            granted++;
            rewardNames.Add(NativeItemInfoService.Get(grant.ItemId).Name);
        }
        return true;
    }

    /// <summary>估算字符显示宽度：全角/中文记 2，半角/ASCII 记 1。</summary>
    private static int CharUnits(char c) => c < 0x80 ? 1 : 2;

    /// <summary>把对话正文按显示宽度折行并分页，避免 nowrap 对话框里长文本冲出屏幕。</summary>
    internal static IReadOnlyList<string> PaginateDialogText(string text, int maxUnitsPerLine, int maxLinesPerPage)
    {
        var lines = new List<string>();
        foreach (string rawLine in text.Split('\n'))
        {
            var current = new System.Text.StringBuilder();
            int units = 0;
            foreach (char c in rawLine)
            {
                int w = CharUnits(c);
                if (units + w > maxUnitsPerLine && current.Length > 0)
                {
                    lines.Add(current.ToString());
                    current.Clear();
                    units = 0;
                }
                current.Append(c);
                units += w;
            }
            if (current.Length > 0) lines.Add(current.ToString());
        }

        var pages = new List<string>();
        for (int i = 0; i < lines.Count; i += maxLinesPerPage)
            pages.Add(string.Join("\n", lines.GetRange(i, Math.Min(maxLinesPerPage, lines.Count - i))));
        return pages.Count > 0 ? pages : [""];
    }

    internal static void Log(string message)
    {
        GameLogger.Info("STAMP-SELL", message);
        Console.Error.WriteLine($"[STAMP-SELL] {message}");
    }
}
