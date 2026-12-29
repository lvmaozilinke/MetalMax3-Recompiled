using MetalMax3.Ui;

namespace MetalMax3.Features.StampShopSell;

/// <summary>
/// 出售窗口的 overlay 视图（属于出售功能包）：
/// 槽 0 = 下屏列表（768×576），槽 1 = 上屏中央数量选择/确认面板（768×216），槽 2 = 手指光标。
/// 负责页面缓存（类别预览、数量横条、确认面板）与光标动画；底层槽上传复用通用
/// <see cref="BitmapOverlay"/>，不需要再改 C++/UiBridge。
/// </summary>
internal static class StampShopSellOverlayView
{
    private static readonly object Gate = new();
    private static SellPreviewFrame? s_frame;

    // 类别菜单预览缓存：类别菜单期间背包/印章不变，同一类别的位图完全相同。
    private static readonly Dictionary<int, byte[]> s_previewCache = [];
    // 槽 0 页面位图缓存（按签名）：翻页/切车/按键状态来回切换时直接复用已渲染 RGBA，跳过整屏 GDI+ 重绘。
    private static readonly Dictionary<string, byte[]> s_pageCache = [];
    private static readonly Queue<string> s_pageOrder = new();
    private const int PageCacheCapacity = 12; // 12 × 768×576×4 ≈ 21MB
    // 槽 1（数量横条/确认面板）位图缓存：来回开关数量选择时避免重复 GDI+ 渲染。
    private static readonly Dictionary<string, byte[]> s_panelCache = [];

    private static readonly byte[] CursorRgba = StampShopSellRenderer.RenderCursor();
    private static bool s_cursorVisible;
    private static int s_cursorRow = -1;

    /// <summary>列表帧内容签名（只包含 Render 实际绘制的字段；光标是独立槽 2，不参与）。</summary>
    private static string ListSignature(SellPreviewFrame f)
    {
        var sb = new System.Text.StringBuilder(128);
        sb.Append("S|").Append(f.CategoryTitle).Append('|').Append(f.CategoryIcon).Append('|')
            .Append(f.IsTank ? '1' : '0').Append('|').Append(f.TankNo).Append('|').Append(f.TankName)
            .Append('|').Append(f.Page).Append('/').Append(f.PageCount)
            .Append('|').Append((int)f.PressedButtons); // 顶部按钮按下状态参与签名，松手后才会重绘回普通图
        for (int i = 0; i < f.Rows.Count; i++)
        {
            var r = f.Rows[i];
            sb.Append('|');
            if (r is null) { sb.Append('-'); continue; }
            sb.Append(r.Name).Append('\u001f').Append(r.RightText).Append('\u001f').Append(r.IconType)
              .Append('\u001f').Append(r.Sellable ? '1' : '0').Append(r.Ok ? '1' : '0');
        }
        return sb.ToString();
    }

    /// <summary>显示下屏列表（选物阶段）：内容签名一致时由 BitmapOverlay 跳过重绘/重传。</summary>
    internal static void Show(SellPreviewFrame frame)
    {
        lock (Gate) s_frame = frame;
        string sig = ListSignature(frame);
        byte[]? cached;
        lock (Gate) s_pageCache.TryGetValue(sig, out cached);
        if (cached is not null)
        {
            // 命中页面位图缓存：只做纹理上传（同签名同矩形时 BitmapOverlay 连上传也跳过）。
            BitmapOverlay.ShowRgba(0, sig, cached, OverlayViewport.ListTarget,
                StampShopSellRenderer.Width, StampShopSellRenderer.Height);
            return;
        }
        byte[] rendered = StampShopSellRenderer.Render(frame);
        lock (Gate)
        {
            while (s_pageOrder.Count >= PageCacheCapacity)
            {
                string oldSig = s_pageOrder.Dequeue();
                s_pageCache.Remove(oldSig);
            }
            s_pageCache[sig] = rendered;
            s_pageOrder.Enqueue(sig);
        }
        BitmapOverlay.ShowRgba(0, sig, rendered, OverlayViewport.ListTarget,
            StampShopSellRenderer.Width, StampShopSellRenderer.Height);
    }

    /// <summary>类别菜单实时预览：按类别 key 复用已渲染位图，槽 0 内容没变时跳过上传。</summary>
    internal static void ShowPreview(SellPreviewFrame frame, int key)
    {
        byte[] rgba;
        bool hideCursor;
        lock (Gate)
        {
            s_frame = frame;
            hideCursor = s_cursorVisible;
            s_cursorVisible = false;
            s_cursorRow = -1;
            if (!s_previewCache.TryGetValue(key, out rgba!))
            {
                rgba = StampShopSellRenderer.Render(frame);
                s_previewCache[key] = rgba;
            }
        }
        if (hideCursor) BitmapOverlay.Hide(2);
        BitmapOverlay.ShowRgba(0, $"P:{key}", rgba, OverlayViewport.ListTarget,
            StampShopSellRenderer.Width, StampShopSellRenderer.Height);
    }

    internal static void Hide()
    {
        lock (Gate)
        {
            s_frame = null;
            s_cursorVisible = false;
            s_cursorRow = -1;
        }
        BitmapOverlay.Hide(0);
        BitmapOverlay.Hide(2);
    }

    /// <summary>库存可能变化的时机（进入类别菜单、结算完成）清空页面缓存。</summary>
    internal static void InvalidatePreviewCache()
    {
        lock (Gate)
        {
            s_previewCache.Clear();
            s_pageCache.Clear();
            s_pageOrder.Clear();
            s_panelCache.Clear();
        }
    }

    private static OverlayRect TopPanelRect()
    {
        var m = OverlayViewport.MainScreen;
        if (!m.IsValid) return default;
        uint mw = m.X1 - m.X0;
        uint mh = m.Y1 - m.Y0;
        uint qh = (uint)Math.Max(1, (long)mw * StampShopSellRenderer.QtyPickHeight / StampShopSellRenderer.QtyPickWidth);
        uint qy0 = m.Y0 + (mh > qh ? (mh - qh) / 2 : 0);
        return new OverlayRect(m.X0, qy0, m.X1, qy0 + qh);
    }

    private static byte[] PanelBytes(string sig, Func<byte[]> render)
    {
        lock (Gate)
        {
            if (s_panelCache.TryGetValue(sig, out var cached)) return cached;
        }
        byte[] rgba = render();
        lock (Gate)
        {
            if (s_panelCache.Count >= 32) s_panelCache.Clear();
            s_panelCache[sig] = rgba;
        }
        return rgba;
    }

    /// <summary>显示上屏中央的数量选择横条（1:1 复刻 number_switch.html）。</summary>
    internal static void ShowQtyPick(string name, int qty, int maxQty, int unitPrice, bool tens)
    {
        string sig = $"Q|{name}|{qty}|{maxQty}|{unitPrice}|{(tens ? 1 : 0)}";
        BitmapOverlay.Show(1, sig, TopPanelRect(),
            StampShopSellRenderer.QtyPickWidth, StampShopSellRenderer.QtyPickHeight,
            () => PanelBytes(sig, () => StampShopSellRenderer.RenderQtyPick(name, qty, maxQty, unitPrice, tens)));
    }

    /// <summary>显示上屏顶部居中的小型累计积分 HUD（集换印章店选物时常驻；不遮挡数量/确认面板时显示）。</summary>
    internal static void ShowStampProgress(int total)
    {
        string sig = $"T|{total}";
        OverlayRect rect = default;
        var m = OverlayViewport.MainScreen;
        if (m.IsValid)
        {
            float sx = (float)(m.X1 - m.X0) / StampShopSellRenderer.Width; // 以 768×576 设计像素等比映射
            uint w = (uint)Math.Max(1, Math.Round(StampShopSellRenderer.StampHudWidth * sx));
            uint h = (uint)Math.Max(1, Math.Round(StampShopSellRenderer.StampHudHeight * sx));
            // 水平居中后向左偏移约 4 个文字宽度（文字字号 22 设计像素）。
            uint shift = (uint)Math.Round(4 * 22 * sx);
            int centered = (int)(m.X0 + (m.X1 - m.X0) / 2) - (int)w / 2;
            uint x0 = (uint)Math.Max((int)m.X0, centered - (int)shift);
            uint y0 = m.Y0 + (uint)Math.Max(0, Math.Round(6 * sx)); // 距上屏顶部约 6 设计像素
            rect = new OverlayRect(x0, y0, x0 + w, y0 + h);
        }
        BitmapOverlay.Show(1, sig, rect,
            StampShopSellRenderer.StampHudWidth, StampShopSellRenderer.StampHudHeight,
            () => PanelBytes(sig, () => StampShopSellRenderer.RenderStampProgress(total)));
    }

    internal static void HideStampProgress() => BitmapOverlay.Hide(1);

    /// <summary>显示上屏中央的卖出二次确认面板（件数 / 总价；仅印章店显示可得印章）。</summary>
    internal static void ShowConfirm(int count, int total, bool countsStamps)
    {
        string sig = $"C|{count}|{total}|{countsStamps}";
        BitmapOverlay.Show(1, sig, TopPanelRect(),
            StampShopSellRenderer.QtyPickWidth, StampShopSellRenderer.QtyPickHeight,
            () => PanelBytes(sig, () => StampShopSellRenderer.RenderConfirm(count, total, countsStamps)));
    }

    /// <summary>显示上屏中央的仓库寄存二次确认面板（选中格数 / 仓库剩余格数）。</summary>
    internal static void ShowConfirmDeposit(int count, int remainingSlots)
    {
        string sig = $"CD|{count}|{remainingSlots}";
        BitmapOverlay.Show(1, sig, TopPanelRect(),
            StampShopSellRenderer.QtyPickWidth, StampShopSellRenderer.QtyPickHeight,
            () => PanelBytes(sig, () => StampShopSellRenderer.RenderConfirmDeposit(count, remainingSlots)));
    }

    internal static void HideQtyPick() => BitmapOverlay.Hide(1);

    /// <summary>每帧（SDL 线程）调用：槽 2 手指光标位置与悬浮动画（只改偏移，不重传纹理）。</summary>
    internal static void Tick()
    {
        var target = OverlayViewport.ListTarget;
        SellPreviewFrame? frame;
        bool cursorVisible;
        int cursorRow;
        lock (Gate)
        {
            frame = s_frame;
            cursorVisible = s_cursorVisible;
            cursorRow = s_cursorRow;
        }
        if (frame is { ShowCursor: true } && target.IsValid)
        {
            float sx = (float)(target.X1 - target.X0) / StampShopSellRenderer.Width;
            float sy = (float)(target.Y1 - target.Y0) / StampShopSellRenderer.Height;
            int row = Math.Clamp(frame.Cursor, 0, 8);
            uint cx0 = target.X0 + (uint)Math.Round(StampShopSellRenderer.CursorBaseX * sx);
            uint cy0 = target.Y0 + (uint)Math.Round((StampShopSellRenderer.CursorBaseY + row * StampShopSellRenderer.CursorRowStep) * sy);
            uint cx1 = cx0 + (uint)Math.Max(1, Math.Round(StampShopSellRenderer.CursorWidth * sx));
            uint cy1 = cy0 + (uint)Math.Max(1, Math.Round(StampShopSellRenderer.CursorHeight * sy));

            if (!cursorVisible || cursorRow != row)
            {
                BitmapOverlay.ShowRgba(2, $"cursor:{row}", CursorRgba, new OverlayRect(cx0, cy0, cx1, cy1),
                    StampShopSellRenderer.CursorWidth, StampShopSellRenderer.CursorHeight);
                lock (Gate)
                {
                    s_cursorVisible = true;
                    s_cursorRow = row;
                }
            }
            double phase = (Environment.TickCount64 % 900) / 900.0;
            BitmapOverlay.SetOffset(2, WiggleOffset(phase) * sx, 0f);
        }
        else if (cursorVisible)
        {
            BitmapOverlay.Hide(2);
            lock (Gate)
            {
                s_cursorVisible = false;
                s_cursorRow = -1;
            }
        }
    }

    private static int WiggleOffset(double phase)
    {
        if (phase < 0.25)
            return (int)Math.Round(-3.0 * (phase / 0.25));
        if (phase < 0.75)
            return (int)Math.Round(-3.0 + 7.0 * ((phase - 0.25) / 0.5));
        return (int)Math.Round(4.0 * (1.0 - (phase - 0.75) / 0.25));
    }
}
