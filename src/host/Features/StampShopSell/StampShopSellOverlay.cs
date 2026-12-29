using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame.Service;
using MetalMax3.Ui;
using NTRModern;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Features.StampShopSell;

/// <summary>出售 overlay 的私有结果码（通用框架只透传 int 码，不关心具体含义）。</summary>
internal static class SellOverlayCode
{
    internal const int MarkOk = 100;
    internal const int ConfirmQty = 101;
    internal const int CancelQty = 102;
    internal const int ConfirmSale = 103;
    internal const int SwitchVehicle = 104;
    internal const int PagePrev = 105;
    internal const int PageNext = 106;
}

/// <summary>
/// 出售列表 overlay 控制器（出售功能包自己的页面交互状态机）：
/// 状态（OK 标记/每车 OK/数量选择/卖出确认/翻页/切车/长按连发）全部在本类，
/// 不污染通用 <see cref="GameDialogs.Session"/>。实现 <see cref="IOverlayController"/> 后由通用
/// <see cref="NativeDialogPresentation.RunOverlay"/> 驱动。
/// </summary>
internal sealed class StampShopSellOverlay : IOverlayController
{
    private const long QtyHoldDelayMs = 320;
    private const long QtyRepeatMs = 70;

    private readonly StampShopSellController.SellShopProfile _shop;
    private readonly List<int> _vehicleIds;
    private readonly bool _vehicleMode;

    private int _currentVehicle;
    private IReadOnlyList<NativeShopService.SaleRow> _rows;
    private int _page;
    private int _pageCount;

    // 按车辆 ID 保存各自的 OK 标记（globalRow → qty），切换战车不串数据。
    private readonly Dictionary<int, Dictionary<int, int>> _okByVehicle = [];
    // 当前车 OK 标记（globalRow → 选定数量）。
    private readonly Dictionary<int, int> _okQty = [];
    // 其它战车已选件数与金额（Y 键判断与二次确认面板用）。
    private int _otherCount, _otherTotal;

    // 单件数量选择子状态（按 A 后若数量 >1 进入）。
    private bool _qtyPick;
    private int _qtyRow, _qtyValue, _qtyMax;
    private bool _qtyTens;
    private int _qtyHoldDir;
    private long _qtyHoldNext;

    // Y 卖出前二次确认面板。
    private bool _confirmSale;

    // 顶部按钮按住状态（L/R 切车、红色左右翻页三角），用于按下视觉反馈。
    private SellHeaderButtons _pressedButtons;
    private NativeShopService.SaleRow? _describedRow;
    // X 键开关：是否让上屏显示当前选中物品的原版详情（默认开）。
    private bool _showDescription = true;

    internal StampShopSellOverlay(StampShopSellController.SellShopProfile shop, bool vehicleMode,
        int currentVehicle, List<int> vehicleIds, IReadOnlyList<NativeShopService.SaleRow> rows)
    {
        _shop = shop;
        _vehicleMode = vehicleMode;
        _currentVehicle = currentVehicle;
        _vehicleIds = vehicleIds;
        _rows = rows;
        _pageCount = Math.Max(1, (rows.Count + StampShopSellPage.ItemsPerPage - 1) / StampShopSellPage.ItemsPerPage);
    }

    internal bool CanSwitchVehicle => _vehicleMode && _vehicleIds.Count > 1;
    internal int CurrentVehicle => _currentVehicle;
    internal IReadOnlyList<NativeShopService.SaleRow> Rows => _rows;

    /// <summary>第 1 页的选项（打开会话用）；后续翻页/切车用 ReplaceOptions 更新。</summary>
    internal GameDialogs.Option[] InitialOptions => BuildOptions(0);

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

        // Y 卖出二次确认：A 确认结算，B 返回列表（播取消音）。
        if (_confirmSale)
        {
            if ((pressed & Buttons.A) != 0)
            {
                _confirmSale = false;
                GameDialogs.QueueSe(session, NativeSe.Click);
                session.Result = new GameDialogs.Result(SellOverlayCode.ConfirmSale);
            }
            else if ((pressed & Buttons.B) != 0)
            {
                _confirmSale = false;
                GameDialogs.QueueSe(session, NativeSe.Cancel);
                session.OverlayDirty = true;
            }
            return true;
        }

        // 数量选择子状态（1:1 复刻 number_switch.html）：
        // ←/→ 切换十位/个位，↑/↓ 步进（个位 ±1，十位 ±10，钳制 0..max），
        // 按住 ↑/↓ 首次延迟后自动连发；A 确认，B 取消。
        if (_qtyPick)
        {
            long now = Environment.TickCount64;
            bool upHeld = (held & Buttons.Up) != 0;
            bool downHeld = (held & Buttons.Down) != 0;
            if ((pressed & Buttons.Left) != 0)
            {
                _qtyTens = true;
                session.OverlayDirty = true;
                GameDialogs.QueueSe(session, NativeSe.Click);
            }
            else if ((pressed & Buttons.Right) != 0)
            {
                _qtyTens = false;
                session.OverlayDirty = true;
                GameDialogs.QueueSe(session, NativeSe.Click);
            }
            else if ((pressed & Buttons.Up) != 0)
            {
                StepQty(1);
                session.OverlayDirty = true;
                _qtyHoldDir = 1;
                _qtyHoldNext = now + QtyHoldDelayMs;
                GameDialogs.QueueSe(session, NativeSe.Click);
            }
            else if ((pressed & Buttons.Down) != 0)
            {
                StepQty(-1);
                session.OverlayDirty = true;
                _qtyHoldDir = -1;
                _qtyHoldNext = now + QtyHoldDelayMs;
                GameDialogs.QueueSe(session, NativeSe.Click);
            }
            else if (_qtyHoldDir != 0)
            {
                bool stillHeld = _qtyHoldDir > 0 ? upHeld : downHeld;
                if (!stillHeld)
                {
                    _qtyHoldDir = 0;
                }
                else if (now >= _qtyHoldNext)
                {
                    int before = _qtyValue;
                    StepQty(_qtyHoldDir);
                    _qtyHoldNext = now + QtyRepeatMs;
                    if (_qtyValue != before)
                    {
                        session.OverlayDirty = true;
                        GameDialogs.QueueSe(session, NativeSe.Click);
                    }
                }
            }
            if ((pressed & Buttons.A) != 0)
            {
                _qtyHoldDir = 0;
                GameDialogs.QueueSe(session, NativeSe.Click);
                session.Result = new GameDialogs.Result(SellOverlayCode.ConfirmQty, _qtyValue);
            }
            else if ((pressed & Buttons.B) != 0)
            {
                _qtyHoldDir = 0;
                GameDialogs.QueueSe(session, NativeSe.Cancel);
                session.Result = new GameDialogs.Result(SellOverlayCode.CancelQty);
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
            // A 键请求对当前物品选数量/标 OK，不结束会话；空行不标记，不可售行播拒绝音。
            int id = session.Options[session.Selected].Id;
            if (id >= 0)
            {
                int row = _page * StampShopSellPage.ItemsPerPage + session.Selected;
                GameDialogs.QueueSe(session, _okQty.ContainsKey(row) ? NativeSe.Cancel : NativeSe.Click);
                session.Result = new GameDialogs.Result(SellOverlayCode.MarkOk, id);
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
            // 有 OK 物品（含其它战车已选）才弹出卖出二次确认；没有则忽略。
            if (_okQty.Count + _otherCount > 0)
            {
                _qtyHoldDir = 0;
                _confirmSale = true;
                session.OverlayDirty = true;
                GameDialogs.QueueSe(session, NativeSe.Click);
            }
        }
        else if (CanSwitchVehicle && (pressed & Buttons.L) != 0)
        {
            GameDialogs.QueueSe(session, NativeSe.Click);
            session.Result = new GameDialogs.Result(SellOverlayCode.SwitchVehicle, -1);
        }
        else if (CanSwitchVehicle && (pressed & Buttons.R) != 0)
        {
            GameDialogs.QueueSe(session, NativeSe.Click);
            session.Result = new GameDialogs.Result(SellOverlayCode.SwitchVehicle, 1);
        }
        else if ((pressed & (Buttons.Left | Buttons.L)) != 0)
        {
            GameDialogs.QueueSe(session, NativeSe.Click);
            session.Result = new GameDialogs.Result(SellOverlayCode.PagePrev);
        }
        else if ((pressed & (Buttons.Right | Buttons.R)) != 0)
        {
            GameDialogs.QueueSe(session, NativeSe.Click);
            session.Result = new GameDialogs.Result(SellOverlayCode.PageNext);
        }
        return true;
    }

    public bool ApplyResult(GameDialogs.Session session, int code, int optionId)
    {
        switch (code)
        {
            case SellOverlayCode.PagePrev:
                ChangePage(session, -1);
                return true;
            case SellOverlayCode.PageNext:
                ChangePage(session, 1);
                return true;
            case SellOverlayCode.SwitchVehicle:
                SwitchVehicle(session, optionId);
                return true;
            case SellOverlayCode.MarkOk:
                MarkOk(session);
                return true;
            case SellOverlayCode.ConfirmQty:
                ConfirmQty(session, optionId);
                return true;
            case SellOverlayCode.CancelQty:
                _qtyPick = false;
                _qtyHoldDir = 0;
                session.OverlayDirty = true;
                return true;
            default:
                return false; // ConfirmSale / Cancelled / Aborted：结束会话
        }
    }

    public void Paint(GameDialogs.Session session)
    {
        int perPage = StampShopSellPage.ItemsPerPage;
        if (_confirmSale)
        {
            // Y 卖出二次确认：汇总所有 OK 行（每行按选定数量）计算件数与总价，显示在上屏中央。
            int count = 0, total = 0;
            foreach (var (globalIndex, q) in _okQty)
            {
                if (globalIndex < 0 || globalIndex >= _rows.Count || q <= 0) continue;
                var row = _rows[globalIndex];
                if (row.ItemId == 0 || !row.Sellable) continue;
                int qty = Math.Min(q, row.SourceKind == NativeShopService.SaleSourceKind.Bag ? row.Quantity : 1);
                if (qty <= 0) continue;
                count++;
                total += row.UnitPrice * qty;
            }
            count += _otherCount;
            total += _otherTotal;
            StampShopSellOverlayView.ShowConfirm(count, total, _shop.CountsStamps);
        }
        else if (_qtyPick)
        {
            if (_qtyRow >= 0 && _qtyRow < _rows.Count)
                StampShopSellOverlayView.ShowQtyPick(_rows[_qtyRow].Name, _qtyValue, _qtyMax,
                    _rows[_qtyRow].UnitPrice, _qtyTens);
        }
        else
        {
            // 进入出售列表后隐藏顶部面板（累计积分 HUD 只在类别选择阶段显示）。
            StampShopSellOverlayView.HideQtyPick();
        }

        int pick = Math.Clamp(session.Selected, 0, perPage - 1);
        var frame = StampShopSellPage.BuildFrame(_vehicleMode, _currentVehicle, _page, pick, _okQty,
            showCursor: true, pressedButtons: _pressedButtons);
        StampShopSellOverlayView.Show(frame);
    }

    public void Tick(GameDialogs.Session session) => StampShopSellOverlayView.Tick();

    public void UpdateNative(RecompContext ctx, GameDialogs.Session session)
    {
        int index = _page * StampShopSellPage.ItemsPerPage + Volatile.Read(ref session.Selected);
        var row = _showDescription && !_qtyPick && !_confirmSale &&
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

    private static void SetNativeDescription(RecompContext ctx, NativeShopService.SaleRow? row)
    {
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        ctx.R0 = 0; // 原版背包走上屏详情。
        ctx.R2 = 0;
        if (row is { SourceKind: NativeShopService.SaleSourceKind.Vehicle })
        {
            ctx.R1 = NativeShopService.GetVehicleSaleRecordAddress(row);
            ctx.R2 = (uint)row.SourceId;
            F.FUN_020744D0(ctx); // FUN_02079578 使用的战车物品详情。
        }
        else
        {
            ctx.R1 = (uint)(row?.ItemId ?? 0);
            F.FUN_020739E0(ctx); // FUN_02079550 使用的背包物品详情，0 收起。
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

    /// <summary>按当前按住状态更新顶部按钮的按下标记；状态变化时请求重绘一次。</summary>
    private void UpdatePressedButtons(GameDialogs.Session session, Buttons held)
    {
        var flags = SellHeaderButtons.None;
        if (_vehicleMode)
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

    private void StepQty(int dir)
    {
        int step = _qtyTens ? 10 : 1;
        _qtyValue = Math.Clamp(_qtyValue + dir * step, 0, _qtyMax);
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
        _rows = StampShopSellPage.BuildRows(true, _currentVehicle);
        if (_rows.Count == 0) return;
        _pageCount = Math.Max(1, (_rows.Count + StampShopSellPage.ItemsPerPage - 1) / StampShopSellPage.ItemsPerPage);
        _page = 0;
        _okQty.Clear();
        if (_okByVehicle.TryGetValue(_currentVehicle, out var saved))
            foreach (var kv in saved) _okQty[kv.Key] = kv.Value;

        // 其它战车已选件数与金额（当前车由 _okQty 统计，用于 Y 键和二次确认面板）。
        int otherCount = 0, otherTotal = 0;
        foreach (var (vid, okMap) in _okByVehicle)
        {
            if (vid == _currentVehicle) continue;
            var vRows = StampShopSellPage.BuildRows(true, vid);
            foreach (var (gi, qty) in okMap)
            {
                if (gi < 0 || gi >= vRows.Count || qty <= 0) continue;
                var r = vRows[gi];
                if (r.ItemId != 0 && r.Sellable) { otherCount++; otherTotal += r.UnitPrice * Math.Min(qty, 1); }
            }
        }
        _otherCount = otherCount;
        _otherTotal = otherTotal;
        _qtyPick = false;
        _qtyHoldDir = 0;
        _confirmSale = false;
        GameDialogs.ReplaceOptions(session, BuildOptions(0));
        if (StampShopSellController.Trace)
            StampShopSellController.Log($"[{_shop.Name}] 切车 delta={delta} → 车辆 {_currentVehicle} " +
                $"[{NativeShopService.ReadVehicleTitle(_currentVehicle).Name}] 已选OK={_okQty.Count}");
    }

    private void MarkOk(GameDialogs.Session session)
    {
        int globalRow = _page * StampShopSellPage.ItemsPerPage + session.Selected;
        int max = globalRow >= 0 && globalRow < _rows.Count ? _rows[globalRow].Quantity : 0;
        if (_okQty.ContainsKey(globalRow))
        {
            // 已标 OK：再按 A 取消该物品的 OK 标记。
            _okQty.Remove(globalRow);
            QtyChanged();
        }
        else if (max <= 1)
        {
            // 数量为 1：直接打 OK，数量记为 1。
            _okQty[globalRow] = 1;
            QtyChanged();
        }
        else
        {
            // 数量 >1：进入数量选择子状态，默认 1，默认选中个位。
            _qtyPick = true;
            _qtyRow = globalRow;
            _qtyMax = max;
            _qtyValue = 1;
            _qtyTens = false;
            _qtyHoldDir = 0;
        }
        session.OverlayDirty = true;
    }

    private void ConfirmQty(GameDialogs.Session session, int optionId)
    {
        int qty = Math.Clamp(optionId, 0, Math.Max(0, _qtyMax));
        // 范围 0..max：选 0 等于不标记该物品（并移除已有 OK 标记）。
        if (qty <= 0) _okQty.Remove(_qtyRow);
        else _okQty[_qtyRow] = qty;
        _qtyPick = false;
        _qtyHoldDir = 0;
        QtyChanged();
        session.OverlayDirty = true;
    }

    private void QtyChanged()
    {
        if (StampShopSellController.Trace) StampShopSellController.Log("OK 标记/数量已更新");
    }

    /// <summary>汇总所有标记 OK 的行及其选定数量（含 L/R 切过的其它战车），供控制器结算。</summary>
    internal List<(NativeShopService.SaleRow Row, int Qty)> BuildPicked()
    {
        var picked = new List<(NativeShopService.SaleRow Row, int Qty)>();
        _okByVehicle[_currentVehicle] = new Dictionary<int, int>(_okQty);
        foreach (var (vehicleId, okMap) in _okByVehicle)
        {
            var vehicleRows = vehicleId == _currentVehicle ? _rows : StampShopSellPage.BuildRows(true, vehicleId);
            foreach (var (globalIndex, qty) in okMap.OrderBy(kv => kv.Key))
            {
                if (globalIndex < 0 || globalIndex >= vehicleRows.Count) continue;
                var row = vehicleRows[globalIndex];
                if (row.ItemId != 0 && row.Sellable && qty > 0) picked.Add((row, qty));
            }
        }
        return picked;
    }
}
