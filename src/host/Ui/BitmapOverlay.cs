using System.Runtime.InteropServices;

namespace MetalMax3.Ui;

/// <summary>屏幕像素矩形（交换链坐标）。</summary>
internal readonly record struct OverlayRect(uint X0, uint Y0, uint X1, uint Y1)
{
    internal bool IsValid => X1 > X0 && Y1 > Y0;
    internal static OverlayRect From((uint X0, uint Y0, uint X1, uint Y1) t) => new(t.X0, t.Y0, t.X1, t.Y1);
}

/// <summary>最近一次宿主主循环提供的屏幕矩形，供各功能包计算 overlay 槽位置。</summary>
internal static class OverlayViewport
{
    private sealed record Bounds(OverlayRect Main, OverlayRect Sub);
    private static Bounds s_bounds = new(default, default);

    internal static OverlayRect MainScreen => Volatile.Read(ref s_bounds).Main;
    internal static OverlayRect SubScreen => Volatile.Read(ref s_bounds).Sub;
    /// <summary>下屏有效则用下屏，否则退回主屏（DS 上下屏通常都有效）。</summary>
    internal static OverlayRect ListTarget => SubScreen.IsValid ? SubScreen : MainScreen;

    internal static void Update(OverlayRect main, OverlayRect sub) =>
        Volatile.Write(ref s_bounds, new Bounds(main, sub));
}

/// <summary>
/// 通用 RGBA 位图 overlay 槽管理（对应 C++ RmlVkRenderer 的 3 个 overlay slot）：
/// 负责待上传位图、按内容签名跳过重复上传、显隐、偏移与每帧 Flush。与具体功能无关。
/// 功能包通过 <see cref="Show"/> / <see cref="ShowRgba"/> / <see cref="SetOffset"/> 提交画面，
/// 宿主每帧调用 <see cref="Flush"/> 统一上传，新功能无需改 C++/UiBridge。
/// </summary>
internal static unsafe class BitmapOverlay
{
    private sealed class Slot
    {
        internal byte[]? Pending;
        internal string? PendingSig;
        internal string? UploadedSig;
        internal int Width, Height;
        internal OverlayRect Rect;
        internal bool Clear;
        internal bool OffsetDirty;
        internal float OffsetX, OffsetY;
    }

    private static readonly object Gate = new();
    private static readonly Slot[] s_slots = [new(), new(), new()];

    internal static void SetOffset(int slot, float x, float y)
    {
        if ((uint)slot >= 3) return;
        lock (Gate)
        {
            var s = s_slots[slot];
            s.OffsetX = x;
            s.OffsetY = y;
            s.OffsetDirty = true;
        }
    }

    /// <summary>懒渲染显示：内容签名与矩形均未变化时跳过 render 与上传（避免整屏重绘掉帧）。</summary>
    internal static void Show(int slot, string signature, OverlayRect rect, int width, int height, Func<byte[]> render)
    {
        if ((uint)slot >= 3) return;
        lock (Gate)
        {
            var s = s_slots[slot];
            if (s.Pending is null && s.UploadedSig == signature && s.Rect == rect) return;
            if (s.Pending is not null && s.PendingSig == signature && s.Rect == rect) return;
            byte[] data = render();
            s.Pending = data;
            s.PendingSig = signature;
            s.Width = width;
            s.Height = height;
            s.Rect = rect;
            s.Clear = false;
        }
    }

    /// <summary>直接提交已经渲染/缓存好的 RGBA。</summary>
    internal static void ShowRgba(int slot, string signature, byte[] rgba, OverlayRect rect, int width, int height)
    {
        if ((uint)slot >= 3) return;
        lock (Gate)
        {
            var s = s_slots[slot];
            if (s.Pending is null && s.UploadedSig == signature && s.Rect == rect) return;
            if (s.Pending is not null && s.PendingSig == signature && s.Rect == rect) return;
            s.Pending = rgba;
            s.PendingSig = signature;
            s.Width = width;
            s.Height = height;
            s.Rect = rect;
            s.Clear = false;
        }
    }

    internal static void Hide(int slot)
    {
        if ((uint)slot >= 3) return;
        lock (Gate)
        {
            var s = s_slots[slot];
            bool had = s.Pending is not null || s.UploadedSig is not null;
            s.Pending = null;
            s.PendingSig = null;
            if (!had) return;
            s.UploadedSig = null;
            s.Clear = true;
        }
    }

    /// <summary>强制清空全部槽位（读档/退出时兜底，不依赖当前是否正好有功能在显示）。</summary>
    internal static void ResetAll()
    {
        lock (Gate)
        {
            foreach (var s in s_slots)
            {
                s.Pending = null;
                s.PendingSig = null;
                s.UploadedSig = null;
                s.Clear = true;
                s.OffsetDirty = false;
                s.Rect = default;
            }
        }
    }

    /// <summary>SDL 线程每帧调用：把各槽的清除/纹理上传/偏移更新交给原生渲染层。</summary>
    internal static void Flush()
    {
        for (int slot = 0; slot < 3; slot++)
        {
            byte[]? data;
            bool clear, offsetDirty;
            float ox, oy;
            int width, height;
            OverlayRect rect;
            lock (Gate)
            {
                var s = s_slots[slot];
                data = s.Pending;
                s.Pending = null;
                clear = s.Clear;
                s.Clear = false;
                offsetDirty = s.OffsetDirty;
                s.OffsetDirty = false;
                ox = s.OffsetX;
                oy = s.OffsetY;
                width = s.Width;
                height = s.Height;
                rect = s.Rect;
                if (data is not null)
                {
                    if (rect.IsValid)
                    {
                        s.UploadedSig = s.PendingSig;
                        s.PendingSig = null;
                    }
                    else
                    {
                        // 屏幕矩形尚不可用：保留待上传，下一帧继续尝试。
                        s.Pending = data;
                    }
                }
            }

            if (clear)
            {
                try { UiBridge.mm3_ui_overlay_clear(slot); }
                catch (EntryPointNotFoundException) { }
            }
            if (data is not null && rect.IsValid)
            {
                fixed (byte* p = data)
                {
                    try { UiBridge.mm3_ui_overlay_set_bitmap(slot, p, width, height, rect.X0, rect.Y0, rect.X1, rect.Y1); }
                    catch (EntryPointNotFoundException) { }
                }
            }
            if (offsetDirty)
            {
                try { UiBridge.mm3_ui_overlay_set_offset(slot, ox, oy); }
                catch (EntryPointNotFoundException) { }
            }
        }
    }
}
