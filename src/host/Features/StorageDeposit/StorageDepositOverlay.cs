using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.Features.StampShopSell;
using MetalMax3.NativeGame.Service;
using MetalMax3.Ui;
using NTRModern;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Features.StorageDeposit;

/// <summary>寄存 overlay 的私有结果码（通用框架只透传 int 码）。</summary>
internal static class DepositOverlayCode
{
    internal const int MarkOk = 200;
    internal const int ConfirmDeposit = 201;
    internal const int PagePrev = 202;
    internal const int PageNext = 203;
    internal const int SwitchVehicle = 204;
}

/// <summary>
/// 仓库「战车道具批量寄存」列表 overlay 控制器（复用出售功能包的页面模型/渲染器/位图槽）：
/// <list type="bullet">
/// <item>显示当前战车 27 格（18 货舱 + 9 装备，3 页 × 9 行），灰色+红叉表示不可寄存，链条表示未开启；</item>
/// <item>A 标记/取消 OK（每格占用 1 个仓库空格，最多标到仓库剩余空格数）；Y 弹出上屏确认面板后确认寄存；B 取消退出；</item>
/// <item>←/→ 翻页，L/R 在队伍可见战车之间切换（各车 OK 标记独立保存，可一次寄存多辆战车）；X 开关上屏原版物品说明。</item>
/// </list>
/// 寄存写操作在控制器确认后调用 <see cref="NativeStorageService.DepositVehicleSlots"/> 一次性完成。
/// </summary>
internal sealed class StorageDepositOverlay : IOverlayController
{
    private readonly List<int> _vehicleIds;
    private readonly int _freeSlots;

    private int _currentVehicle;
    private IReadOnlyList<NativeShopService.SaleRow> _rows;
    private int _page;
    private int _pageCount;

    // 按车辆 ID 保存各自的 OK 标记（globalRow → 1），切换战车不串数据。
    private readonly Dictionary<int, Dictionary<int, int>> _okByVehicle = [];
    // 当前车 OK 标记（globalRow → 1，固定 1：寄存整格/整堆）。
    private readonly Dictionary<int, int> _okQty = [];

    private bool _confirmDeposit;
    private SellHeaderButtons _pressedButtons;
    private NativeShopService.SaleRow? _describedRow;
    private bool _showDescription = true;

    internal StorageDepositOverlay(int vehicleId, List<int> vehicleIds, IReadOnlyList<NativeShopService.SaleRow> rows, int freeSlots)
    {
        _currentVehicle = vehicleId;
        _vehicleIds = vehicleIds;
        _rows = rows;
        _freeSlots = Math.Max(0, freeSlots);
        _pageCount = PageCountFor(_rows);
    }

    internal bool CanSwitchVehicle => _vehicleIds.Count > 1;
    internal int CurrentVehicle => _currentVehicle;
    internal IReadOnlyList<NativeShopService.SaleRow> Rows => _rows;

    /// <summary>第 1 页的选项（打开会话用）；翻页/切车用 ReplaceOptions 更新。</summary>
    internal GameDialogs.Option[] InitialOptions => BuildOptions(0);

    private static int PageCountFor(IReadOnlyList<NativeShopService.SaleRow> rows) =>
        Math.Max(1, (rows.Count + StampShopSellPage.ItemsPerPage - 1) / StampShopSellPage.ItemsPerPage);

    private GameDialogs.Option[] BuildOptions(int page)
    {
        int perPage = StampShopSellPage.ItemsPerPage;
        int count = Math.Min(perPage, _rows.Count - page * perPage);
        var options = new GameDialogs.Option[Math.Max(0, count)];
        for (int i = 0; i < options.Length; i++)
        {
            var row = _rows[page * perPage + i];
            options[i] = new GameDialogs.Option(
                row.ItemId == 0 ? StampShopSellPage.EmptyRowId : !row.Sellable ? StampShopSellPage.UnsellableRowId : row.SelectionCode,
                row.Name);
        }
        return options;
    }

    // ---------------- IOverlayController ----------------

    public bool HandleButtons(GameDialogs.Session session, Buttons pressed, Buttons held)
    {
        UpdatePressedButtons(session, held);
        if ((pressed & Buttons.X) != 0)
        {
            // X 键打开/关闭上屏原版物品说明；UpdateNative 下一拍按新开关同步显示/收起。
            _showDescription = !_showDescription;
            GameDialogs.QueueSe(session, NativeSe.Click);
        }

        // Y 确认寄存面板：A 确认寄存，B 返回列表（播取消音）。
        if (_confirmDeposit)
        {
            if ((pressed & Buttons.A) != 0)
            {
                _confirmDeposit = false;
                GameDialogs.QueueSe(session, NativeSe.Click);
                session.Result = new GameDialogs.Result(DepositOverlayCode.ConfirmDeposit);
            }
            else if ((pressed & Buttons.B) != 0)
            {
                _confirmDeposit = false;
                GameDialogs.QueueSe(session, NativeSe.Cancel);
                session.OverlayDirty = true;
            }
            return true;
        }

        int count = session.Options.Length;
        if (count == 0) return true;
        if ((pressed & Buttons.Up) != 0)
        {
            session.Selected = (session.Selected + count - 1) % count;
            session.OverlayDirty = true;
            GameDialogs.QueueSe(session, NativeSe.Click);
        }
        else if ((pressed & Buttons.Down) != 0)
        {
            session.Selected = (session.Selected + 1) % count;
            session.OverlayDirty = true;
            GameDialogs.QueueSe(session, NativeSe.Click);
        }
        if ((pressed & Buttons.A) != 0)
        {
            // A 键标记/取消当前格 OK；空行不标记，不可寄存行播拒绝音，仓库剩余空格已选满也播拒绝音。
            int id = session.Options[session.Selected].Id;
            if (id >= 0)
            {
                int row = _page * StampShopSellPage.ItemsPerPage + session.Selected;
                if (_okQty.ContainsKey(row))
                {
                    GameDialogs.QueueSe(session, NativeSe.Cancel);
                    session.Result = new GameDialogs.Result(DepositOverlayCode.MarkOk, id);
                }
                else if (TotalMarked() >= _freeSlots)
                {
                    GameDialogs.QueueSe(session, NativeSe.Deny);
                }
                else
                {
                    GameDialogs.QueueSe(session, NativeSe.Click);
                    session.Result = new GameDialogs.Result(DepositOverlayCode.MarkOk, id);
                }
            }
            else if (id == StampShopSellPage.UnsellableRowId)
            {
                GameDialogs.QueueSe(session, NativeSe.Deny);
            }
        }
        else if ((pressed & Buttons.B) != 0)
        {
            GameDialogs.QueueSe(session, NativeSe.Cancel);
            session.Result = new GameDialogs.Result(DialogCode.Cancelled);
        }
        else if ((pressed & Buttons.Y) != 0)
        {
            // 至少标记 1 格才弹出确认面板。
            if (TotalMarked() > 0)
            {
                _confirmDeposit = true;
                session.OverlayDirty = true;
                GameDialogs.QueueSe(session, NativeSe.Click);
            }
        }
        else if (CanSwitchVehicle && (pressed & Buttons.L) != 0)
        {
            GameDialogs.QueueSe(session, NativeSe.Click);
            session.Result = new GameDialogs.Result(DepositOverlayCode.SwitchVehicle, -1);
        }
        else if (CanSwitchVehicle && (pressed & Buttons.R) != 0)
        {
            GameDialogs.QueueSe(session, NativeSe.Click);
            session.Result = new GameDialogs.Result(DepositOverlayCode.SwitchVehicle, 1);
        }
        else if ((pressed & (Buttons.Left | Buttons.L)) != 0)
        {
            GameDialogs.QueueSe(session, NativeSe.Click);
            session.Result = new GameDialogs.Result(DepositOverlayCode.PagePrev);
        }
        else if ((pressed & (Buttons.Right | Buttons.R)) != 0)
        {
            GameDialogs.QueueSe(session, NativeSe.Click);
            session.Result = new GameDialogs.Result(DepositOverlayCode.PageNext);
        }
        return true;
    }

    public bool ApplyResult(GameDialogs.Session session, int code, int optionId)
    {
        switch (code)
        {
            case DepositOverlayCode.PagePrev:
                ChangePage(session, -1);
                return true;
            case DepositOverlayCode.PageNext:
                ChangePage(session, 1);
                return true;
            case DepositOverlayCode.SwitchVehicle:
                SwitchVehicle(session, optionId);
                return true;
            case DepositOverlayCode.MarkOk:
                MarkOk(session);
                return true;
            default:
                return false; // ConfirmDeposit / Cancelled / Aborted：结束会话
        }
    }

    public void Paint(GameDialogs.Session session)
    {
        if (_confirmDeposit)
            StampShopSellOverlayView.ShowConfirmDeposit(TotalMarked(), _freeSlots);
        else
            StampShopSellOverlayView.HideQtyPick();

        int pick = Math.Clamp(session.Selected, 0, StampShopSellPage.ItemsPerPage - 1);
        var frame = StampShopSellPage.BuildFrameFromRows(_rows, vehicleMode: true, _currentVehicle, _page, pick,
            _okQty, showCursor: true, pressedButtons: _pressedButtons);
        StampShopSellOverlayView.Show(frame);
    }

    public void Tick(GameDialogs.Session session) => StampShopSellOverlayView.Tick();

    public void UpdateNative(RecompContext ctx, GameDialogs.Session session)
    {
        int index = _page * StampShopSellPage.ItemsPerPage + Volatile.Read(ref session.Selected);
        var row = _showDescription && !_confirmDeposit &&
                  (uint)index < (uint)_rows.Count && _rows[index].ItemId > 0
            ? _rows[index]
            : null;
        if (row == _describedRow) return;

        SetNativeDescription(ctx, row);
        if (!Recomp.IsUnwinding) _describedRow = row;
    }

    public void CloseNative(RecompContext ctx)
    {
        if (_describedRow is null) return;
        SetNativeDescription(ctx, null);
        _describedRow = null;
    }

    /// <summary>上屏原版战车物品详情（与出售 overlay 相同调用：FUN_020744D0 显示、FUN_020739E0 收起）。</summary>
    private static void SetNativeDescription(RecompContext ctx, NativeShopService.SaleRow? row)
    {
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        ctx.R0 = 0;
        if (row is not null)
        {
            ctx.R1 = NativeShopService.GetVehicleSaleRecordAddress(row);
            ctx.R2 = (uint)row.SourceId;
            F.FUN_020744D0(ctx);
        }
        else
        {
            ctx.R1 = 0;
            ctx.R2 = 0;
            F.FUN_020739E0(ctx);
        }
        if (!Recomp.IsUnwinding)
            (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
    }

    public void Close()
    {
        StampShopSellOverlayView.Hide();
        StampShopSellOverlayView.HideQtyPick();
    }

    // ---------------- 本功能自己的状态迁移 ----------------

    /// <summary>已标记格数（含通过 L/R 切过的其它战车）。</summary>
    private int TotalMarked()
    {
        int total = _okQty.Count;
        foreach (var (vehicleId, okMap) in _okByVehicle)
        {
            if (vehicleId != _currentVehicle) total += okMap.Count;
        }
        return total;
    }

    /// <summary>按当前按住状态更新顶部按钮的按下标记；状态变化时请求重绘一次。</summary>
    private void UpdatePressedButtons(GameDialogs.Session session, Buttons held)
    {
        var flags = SellHeaderButtons.None;
        if (CanSwitchVehicle)
        {
            if ((held & Buttons.L) != 0) flags |= SellHeaderButtons.PrevVehicle;
            if ((held & Buttons.R) != 0) flags |= SellHeaderButtons.NextVehicle;
            if ((held & Buttons.Left) != 0) flags |= SellHeaderButtons.PagePrev;
            if ((held & Buttons.Right) != 0) flags |= SellHeaderButtons.PageNext;
        }
        else
        {
            if ((held & (Buttons.Left | Buttons.L)) != 0) flags |= SellHeaderButtons.PagePrev;
            if ((held & (Buttons.Right | Buttons.R)) != 0) flags |= SellHeaderButtons.PageNext;
        }
        if (flags == _pressedButtons) return;
        _pressedButtons = flags;
        session.OverlayDirty = true;
    }

    private void ChangePage(GameDialogs.Session session, int delta)
    {
        int next = (_page + delta + _pageCount) % _pageCount;
        if (next == _page) return;
        _page = next;
        GameDialogs.ReplaceOptions(session, BuildOptions(_page));
    }

    private void SwitchVehicle(GameDialogs.Session session, int delta)
    {
        // 先保存当前车 OK，再切到上一辆/下一辆并恢复目标车 OK。
        _okByVehicle[_currentVehicle] = new Dictionary<int, int>(_okQty);
        int idx = _vehicleIds.IndexOf(_currentVehicle);
        int nextIdx = (idx + delta + _vehicleIds.Count) % _vehicleIds.Count;
        _currentVehicle = _vehicleIds[nextIdx];
        _rows = NativeStorageService.BuildVehicleDepositRows(NativeGameMemory.ReadLiveRam(), _currentVehicle);
        _pageCount = PageCountFor(_rows);
        _page = 0;
        _okQty.Clear();
        if (_okByVehicle.TryGetValue(_currentVehicle, out var saved))
            foreach (var kv in saved) _okQty[kv.Key] = kv.Value;
        _confirmDeposit = false;
        GameDialogs.ReplaceOptions(session, BuildOptions(0));
        if (StorageDepositController.Trace)
            StorageDepositController.Log($"切车 delta={delta} → 车辆 {_currentVehicle} " +
                $"[{NativeShopService.ReadVehicleTitle(_currentVehicle).Name}] 已选OK={_okQty.Count} 总标记={TotalMarked()}");
    }

    private void MarkOk(GameDialogs.Session session)
    {
        int globalRow = _page * StampShopSellPage.ItemsPerPage + session.Selected;
        if (!_okQty.Remove(globalRow))
        {
            if (globalRow >= 0 && globalRow < _rows.Count && _rows[globalRow].ItemId != 0 && _rows[globalRow].Sellable)
                _okQty[globalRow] = 1;
        }
        session.OverlayDirty = true;
    }

    /// <summary>汇总所有标记 OK 的战车格位（含 L/R 切过的其它战车），供控制器一次性寄存。</summary>
    internal List<NativeShopService.SaleRow> BuildPicked()
    {
        var picked = new List<NativeShopService.SaleRow>();
        _okByVehicle[_currentVehicle] = new Dictionary<int, int>(_okQty);
        byte[] ram = NativeGameMemory.ReadLiveRam();
        foreach (var (vehicleId, okMap) in _okByVehicle.OrderBy(kv => kv.Key))
        {
            var vehicleRows = vehicleId == _currentVehicle
                ? _rows
                : NativeStorageService.BuildVehicleDepositRows(ram, vehicleId);
            foreach (int globalIndex in okMap.Keys.OrderBy(i => i))
            {
                if (globalIndex < 0 || globalIndex >= vehicleRows.Count) continue;
                var row = vehicleRows[globalIndex];
                if (row.ItemId != 0 && row.Sellable) picked.Add(row);
            }
        }
        return picked;
    }
}
