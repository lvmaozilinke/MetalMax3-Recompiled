using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using NDSRenderer;

namespace MetalMax3.Android;

/// <summary>
/// Full-screen touch overlay for interactively dragging and resizing the top/bottom DS screens
/// when <see cref="ScreenSizing.Custom"/> / <see cref="ScreenSizing.CustomSwapped"/> is selected.
/// Uses the exact same normalized 0..1 coordinates as PC's <see cref="CustomScreenLayoutStore"/>.
/// </summary>
internal sealed class CustomLayoutEditorView : FrameLayout
{
    private enum DragTarget
    {
        None,
        TopMove, BotMove,
        TopTL, TopTR, TopBL, TopBR,
        BotTL, BotTR, BotBL, BotBR,
    }

    private readonly Paint _fillTop = new(PaintFlags.AntiAlias) { Color = Color.Argb(46, 240, 198, 102) };
    private readonly Paint _strokeTop = new(PaintFlags.AntiAlias) { Color = Color.Rgb(240, 198, 102), StrokeWidth = 5f };
    private readonly Paint _fillBot = new(PaintFlags.AntiAlias) { Color = Color.Argb(46, 96, 196, 255) };
    private readonly Paint _strokeBot = new(PaintFlags.AntiAlias) { Color = Color.Rgb(96, 196, 255), StrokeWidth = 5f };
    private readonly Paint _handlePaint = new(PaintFlags.AntiAlias) { Color = Color.White };
    private readonly Paint _textPaint = new(PaintFlags.AntiAlias) { Color = Color.White, TextAlign = Paint.Align.Center };
    private readonly float _density;
    private readonly Action<OverlayLayout> _onPreview;
    private readonly Action<OverlayLayout> _onSave;
    private readonly Action _onCancel;
    private readonly Func<OverlayLayout> _onReset;

    private OverlayLayout _layout;
    private DragTarget _drag = DragTarget.None;
    private float _downX, _downY;
    private OverlayLayout _downLayout;

    public CustomLayoutEditorView(
        Context context,
        OverlayLayout initial,
        Action<OverlayLayout> onPreview,
        Action<OverlayLayout> onSave,
        Action onCancel,
        Func<OverlayLayout> onReset) : base(context)
    {
        _layout = CustomScreenLayoutStore.Normalize(initial);
        _onPreview = onPreview;
        _onSave = onSave;
        _onCancel = onCancel;
        _onReset = onReset;
        _density = context.Resources?.DisplayMetrics?.Density ?? 2.5f;

        SetWillNotDraw(false);
        SetBackgroundColor(Color.Argb(64, 0, 0, 0));

        _strokeTop.SetStyle(Paint.Style.Stroke);
        _strokeBot.SetStyle(Paint.Style.Stroke);
        _textPaint.TextSize = 18f * _density;
        _textPaint.FakeBoldText = true;

        var bar = new LinearLayout(context)
        {
            Orientation = Orientation.Horizontal,
        };
        bar.SetGravity(GravityFlags.Center);
        bar.SetPadding(Dp(12), Dp(8), Dp(12), Dp(8));
        bar.SetBackgroundColor(Color.Argb(215, 18, 22, 20));

        var hint = new TextView(context)
        {
            Text = "拖动移动 · 拖动四角缩放",
            TextSize = 13f,
        };
        hint.SetTextColor(Color.Rgb(220, 228, 220));
        hint.SetPadding(0, 0, Dp(16), 0);
        bar.AddView(hint);

        bar.AddView(MakeBtn(context, "重置", Color.Rgb(72, 82, 76), () =>
        {
            _layout = CustomScreenLayoutStore.Normalize(_onReset());
            _onPreview(_layout);
            Invalidate();
        }), new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = Dp(8) });

        bar.AddView(MakeBtn(context, "取消", Color.Rgb(110, 62, 62), () => _onCancel()),
            new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = Dp(8) });

        bar.AddView(MakeBtn(context, "保存", Color.Rgb(52, 132, 84), () => _onSave(_layout)),
            new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

        AddView(bar, new LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Top | GravityFlags.CenterHorizontal)
        { TopMargin = Dp(10) });
    }

    private int Dp(int v) => (int)MathF.Round(v * _density);

    private Button MakeBtn(Context ctx, string text, Color bg, Action onClick)
    {
        var btn = new Button(ctx) { Text = text };
        btn.SetAllCaps(false);
        btn.SetTextColor(Color.White);
        btn.SetBackgroundColor(bg);
        btn.SetPadding(Dp(18), Dp(6), Dp(18), Dp(6));
        btn.Click += (_, _) => onClick();
        return btn;
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        int w = Width, h = Height;
        if (w <= 0 || h <= 0) return;

        DrawBox(canvas, _layout.TopX * w, _layout.TopY * h, _layout.TopWidth * w, _layout.TopHeight * h, "上屏", _fillTop, _strokeTop);
        DrawBox(canvas, _layout.X * w, _layout.Y * h, _layout.Width * w, _layout.Height * h, "下屏", _fillBot, _strokeBot);
    }

    private void DrawBox(Canvas canvas, float x, float y, float bw, float bh, string label, Paint fill, Paint stroke)
    {
        var rect = new RectF(x, y, x + bw, y + bh);
        canvas.DrawRect(rect, fill);
        canvas.DrawRect(rect, stroke);
        float hr = 10f * _density;
        canvas.DrawCircle(rect.Left, rect.Top, hr, _handlePaint);
        canvas.DrawCircle(rect.Right, rect.Top, hr, _handlePaint);
        canvas.DrawCircle(rect.Left, rect.Bottom, hr, _handlePaint);
        canvas.DrawCircle(rect.Right, rect.Bottom, hr, _handlePaint);
        canvas.DrawText(label, rect.CenterX(), rect.CenterY() + (_textPaint.TextSize * 0.35f), _textPaint);
    }

    private static DragTarget HitCorner(float px, float py, float x, float y, float bw, float bh, float r, bool top)
    {
        float r2 = r * r;
        static float D2(float ax, float ay, float bx, float by) => (ax - bx) * (ax - bx) + (ay - by) * (ay - by);
        if (D2(px, py, x, y) <= r2) return top ? DragTarget.TopTL : DragTarget.BotTL;
        if (D2(px, py, x + bw, y) <= r2) return top ? DragTarget.TopTR : DragTarget.BotTR;
        if (D2(px, py, x, y + bh) <= r2) return top ? DragTarget.TopBL : DragTarget.BotBL;
        if (D2(px, py, x + bw, y + bh) <= r2) return top ? DragTarget.TopBR : DragTarget.BotBR;
        return DragTarget.None;
    }

    private static (float X, float Y, float W, float H) ResizeFromCorner(
        float x0, float y0, float w0, float h0, float dx, float dy, bool left, bool top)
    {
        float aspect = Math.Max(0.25f, w0 / Math.Max(0.01f, h0));
        float anchorX = left ? x0 + w0 : x0;
        float anchorY = top ? y0 + h0 : y0;
        float maxW = left ? anchorX : 1f - anchorX;
        float maxH = top ? anchorY : 1f - anchorY;
        float rawW = left ? w0 - dx : w0 + dx;
        float nw = Math.Clamp(rawW, CustomScreenLayoutStore.MinSize, Math.Max(CustomScreenLayoutStore.MinSize, maxW));
        float nh = nw / aspect;
        if (nh > maxH)
        {
            nh = maxH;
            nw = nh * aspect;
        }
        if (nh < CustomScreenLayoutStore.MinSize)
        {
            nh = CustomScreenLayoutStore.MinSize;
            nw = Math.Min(maxW, nh * aspect);
        }
        float nx = left ? anchorX - nw : anchorX;
        float ny = top ? anchorY - nh : anchorY;
        return (Math.Clamp(nx, 0f, 1f - nw), Math.Clamp(ny, 0f, 1f - nh), nw, nh);
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null || Width <= 0 || Height <= 0) return base.OnTouchEvent(e);
        float px = e.GetX(), py = e.GetY();
        float w = Width, h = Height;
        float hr = 28f * _density;

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _downX = px;
                _downY = py;
                _downLayout = _layout;
                float bx = _layout.X * w, by = _layout.Y * h, bw = _layout.Width * w, bh = _layout.Height * h;
                float tx = _layout.TopX * w, ty = _layout.TopY * h, tw = _layout.TopWidth * w, th = _layout.TopHeight * h;
                var corner = HitCorner(px, py, bx, by, bw, bh, hr, top: false);
                if (corner == DragTarget.None) corner = HitCorner(px, py, tx, ty, tw, th, hr, top: true);
                if (corner != DragTarget.None) _drag = corner;
                else if (px >= bx && px <= bx + bw && py >= by && py <= by + bh) _drag = DragTarget.BotMove;
                else if (px >= tx && px <= tx + tw && py >= ty && py <= ty + th) _drag = DragTarget.TopMove;
                else _drag = DragTarget.None;
                return true;

            case MotionEventActions.Move:
                if (_drag == DragTarget.None) return true;
                float dx = (px - _downX) / w;
                float dy = (py - _downY) / h;
                if (_drag == DragTarget.TopMove)
                {
                    _layout = CustomScreenLayoutStore.Normalize(_downLayout with
                    {
                        TopX = Math.Clamp(_downLayout.TopX + dx, 0f, 1f - _downLayout.TopWidth),
                        TopY = Math.Clamp(_downLayout.TopY + dy, 0f, 1f - _downLayout.TopHeight),
                    });
                }
                else if (_drag == DragTarget.BotMove)
                {
                    _layout = CustomScreenLayoutStore.Normalize(_downLayout with
                    {
                        X = Math.Clamp(_downLayout.X + dx, 0f, 1f - _downLayout.Width),
                        Y = Math.Clamp(_downLayout.Y + dy, 0f, 1f - _downLayout.Height),
                    });
                }
                else if (_drag is DragTarget.TopTL or DragTarget.TopTR or DragTarget.TopBL or DragTarget.TopBR)
                {
                    bool left = _drag is DragTarget.TopTL or DragTarget.TopBL;
                    bool top = _drag is DragTarget.TopTL or DragTarget.TopTR;
                    var (nx, ny, nw, nh) = ResizeFromCorner(_downLayout.TopX, _downLayout.TopY, _downLayout.TopWidth, _downLayout.TopHeight, dx, dy, left, top);
                    _layout = CustomScreenLayoutStore.Normalize(_downLayout with { TopX = nx, TopY = ny, TopWidth = nw, TopHeight = nh });
                }
                else
                {
                    bool left = _drag is DragTarget.BotTL or DragTarget.BotBL;
                    bool top = _drag is DragTarget.BotTL or DragTarget.BotTR;
                    var (nx, ny, nw, nh) = ResizeFromCorner(_downLayout.X, _downLayout.Y, _downLayout.Width, _downLayout.Height, dx, dy, left, top);
                    _layout = CustomScreenLayoutStore.Normalize(_downLayout with { X = nx, Y = ny, Width = nw, Height = nh });
                }
                _onPreview(_layout);
                Invalidate();
                return true;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                _drag = DragTarget.None;
                return true;
        }
        return true;
    }
}
