using Android.Content;
using Android.Graphics;
using Android.Views;
using NTRModern;

namespace MetalMax3.Android;

/// <summary>Which side(s) of the screen the on-screen pad occupies.</summary>
internal enum PadAnchor
{
    Both = 0,
    LeftOnly = 1,
    RightOnly = 2,
    Hidden = 3,
}

/// <summary>
/// Semi-transparent on-screen controls (plan §8.4): a floating d-pad stick on the left, A/B/X/Y on the right,
/// plus L/R/SELECT/START. Sizes are in dp so they feel the same across densities, and the whole overlay is
/// hidden once a physical gamepad/keyboard is used.
/// <para>
/// Geometry is configurable (scale / opacity / which side / vertical position) because the fixed layout was
/// uncomfortable on a 11" tablet: one layout function feeds both drawing and hit-testing, so a resized pad always
/// stays tappable.
/// </para>
/// </summary>
internal sealed class VirtualPadView : View
{
    private const float UnitDp = 58f;          // ~9 mm; same ballpark as the reference ports
    private const float StickRadiusDp = 78f;

    private readonly float _density;
    private readonly Paint _fill = new(PaintFlags.AntiAlias) { Color = Color.Argb(90, 255, 255, 255) };
    private readonly Paint _activeFill = new(PaintFlags.AntiAlias);
    private readonly Paint _stroke = new(PaintFlags.AntiAlias) { StrokeWidth = 3f };
    private readonly Paint _text = new(PaintFlags.AntiAlias)
    {
        TextAlign = Paint.Align.Center,
    };

    private readonly Dictionary<int, Buttons> _pointerButtons = new();
    private readonly Dictionary<int, PointF> _pointerOrigins = new();
    private float _stickX;
    private float _stickY;
    private bool _stickActive;
    private int _stickPointer = -1;

    private float _scale = 1f;
    private float _alpha = 1f;
    private float _verticalBias = 1f;   // 1 = bottom of the screen (default), 0 = top
    private PadAnchor _anchor = PadAnchor.Both;

    public VirtualPadView(Context context) : base(context)
    {
        _density = Resources?.DisplayMetrics?.Density ?? 1f;
        _fill.SetStyle(Paint.Style.Fill);
        _activeFill.SetStyle(Paint.Style.Fill);
        _stroke.SetStyle(Paint.Style.Stroke);
        _stroke.StrokeWidth = 2f * _density;
        SetWillNotDraw(false);
        Focusable = false;
        Clickable = true;
        ApplyPaints();
    }

    /// <summary>Buttons currently held on the overlay.</summary>
    public Buttons HeldButtons { get; private set; } = Buttons.None;

    public void SetVisible(bool visible) => Visibility = visible ? ViewStates.Visible : ViewStates.Invisible;

    /// <summary>0.6x … 1.8x multiplier applied to every control.</summary>
    public float PadScale => _scale;

    /// <summary>0.2 … 1.0 opacity of the pad artwork.</summary>
    public float PadAlpha => _alpha;

    public PadAnchor Anchor => _anchor;

    /// <summary>1 = bottom edge, 0 = top edge.</summary>
    public float VerticalBias => _verticalBias;

    /// <summary>Applies the user's pad preferences (percent values come straight from the settings file).</summary>
    public void ApplyPreferences(int scalePercent, int alphaPercent, int anchor, int verticalPercent)
    {
        _scale = Math.Clamp(scalePercent, 60, 180) / 100f;
        _alpha = Math.Clamp(alphaPercent, 20, 100) / 100f;
        _anchor = (PadAnchor)Math.Clamp(anchor, 0, 3);
        _verticalBias = Math.Clamp(verticalPercent, 0, 100) / 100f;
        ApplyPaints();
        Visibility = (_anchor == PadAnchor.Hidden || AndroidUi.IsUiOpen || AndroidGamepad.LastInputWasPhysical)
            ? ViewStates.Gone
            : ViewStates.Visible;
        Invalidate();
    }

    private void ApplyPaints()
    {
        int fillAlpha = (int)Math.Round(90 * _alpha);
        int activeAlpha = (int)Math.Round(175 * _alpha);
        int strokeAlpha = (int)Math.Round(150 * _alpha);
        int textAlpha = (int)Math.Round(230 * _alpha);
        _fill.Color = Color.Argb(fillAlpha, 255, 255, 255);
        _activeFill.Color = Color.Argb(activeAlpha, 255, 255, 255);
        _stroke.Color = Color.Argb(strokeAlpha, 255, 255, 255);
        _text.Color = Color.Argb(textAlpha, 240, 246, 235);
        // Glyphs shrink with the pad instead of staying at a fixed dp size.
        _text.TextSize = 14f * _density * Math.Max(0.75f, _scale);
    }

    /// <summary>All control positions for the current size/settings. Shared by drawing and hit-testing.</summary>
    private readonly struct PadGeometry
    {
        public PadGeometry(float width, float height, float unit, float stickR, float stickCx, float stickCy,
            float faceCx, float faceCy, float shoulderY, float selectX, float selectY, bool showStick, bool showFace)
        {
            Width = width;
            Height = height;
            Unit = unit;
            StickR = stickR;
            StickCx = stickCx;
            StickCy = stickCy;
            FaceCx = faceCx;
            FaceCy = faceCy;
            ShoulderY = shoulderY;
            SelectX = selectX;
            SelectY = selectY;
            ShowStick = showStick;
            ShowFace = showFace;
        }

        public float Width { get; }
        public float Height { get; }
        public float Unit { get; }
        public float StickR { get; }
        public float StickCx { get; }
        public float StickCy { get; }
        public float FaceCx { get; }
        public float FaceCy { get; }
        public float ShoulderY { get; }
        public float SelectX { get; }
        public float SelectY { get; }
        public bool ShowStick { get; }
        public bool ShowFace { get; }

        public bool ShowShoulders => ShowStick || ShowFace;
    }

    /// <summary>
    /// 诊断:把计算出来的按键中心点吐成一行文本，便于外部脚本精确点击（盲操作/自动化测试用）。
    /// </summary>
    public string DescribeGeometry()
    {
        var g = Geometry();
        float u = g.Unit;
        return $"pad view={Width}x{Height} vis={Visibility} lastPhys={AndroidGamepad.LastInputWasPhysical} uiOpen={AndroidUi.IsUiOpen} unit={u:F0} anchor={_anchor} stickShown={g.ShowStick} faceShown={g.ShowFace} " +
               $"stick=({g.StickCx:F0},{g.StickCy:F0}) r={g.StickR:F0} " +
               $"face=({g.FaceCx:F0},{g.FaceCy:F0}) " +
               $"A=({g.FaceCx + (u * 1.05f):F0},{g.FaceCy:F0}) " +
               $"B=({g.FaceCx:F0},{g.FaceCy + (u * 1.05f):F0}) " +
               $"select=({g.SelectX - (u * 0.7f):F0},{g.SelectY:F0}) " +
               $"start=({g.SelectX + (u * 0.7f):F0},{g.SelectY:F0})";
    }
    private PadGeometry Geometry()
    {
        float unit = UnitDp * _density * _scale;
        float stickR = StickRadiusDp * _density * _scale;

        // Vertical placement: the pad sits at the bottom by default and moves up as the bias approaches 0.
        float span = Height * 0.20f;
        float shift = (1f - _verticalBias) * span;

        float stickCx = stickR + unit * 0.4f;
        float stickCy = Height - stickR - unit * 0.4f - shift;
        float faceCx = Width - unit * 2.1f;
        float faceCy = Height - unit * 2.1f - shift;
        float shoulderY = unit * 0.9f + shift * 0.35f;
        float selectX = Width * 0.5f;
        float selectY = Height - unit * 0.75f - shift;

        bool showStick = _anchor is PadAnchor.Both or PadAnchor.LeftOnly;
        bool showFace = _anchor is PadAnchor.Both or PadAnchor.RightOnly;
        return new PadGeometry(Width, Height, unit, stickR, stickCx, stickCy, faceCx, faceCy, shoulderY,
            selectX, selectY, showStick, showFace);
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (Visibility != ViewStates.Visible)
        {
            return;
        }

        var g = Geometry();
        float unit = g.Unit;

        if (g.ShowStick)
        {
            // 8-way D-pad cross (supports simultaneous diagonals such as Up+Left).
            float cx = g.StickCx;
            float cy = g.StickCy;
            float r = g.StickR;
            float w = r * 0.34f;
            float cr = w * 0.28f;

            canvas.DrawRoundRect(cx - r, cy - w, cx + r, cy + w, cr, cr, _fill);
            canvas.DrawRoundRect(cx - w, cy - r, cx + w, cy + r, cr, cr, _fill);
            canvas.DrawRoundRect(cx - r, cy - w, cx + r, cy + w, cr, cr, _stroke);
            canvas.DrawRoundRect(cx - w, cy - r, cx + w, cy + r, cr, cr, _stroke);

            if ((_stickButtons & Buttons.Up) != 0)
                canvas.DrawRoundRect(cx - w, cy - r, cx + w, cy - w * 0.55f, cr, cr, _activeFill);
            if ((_stickButtons & Buttons.Down) != 0)
                canvas.DrawRoundRect(cx - w, cy + w * 0.55f, cx + w, cy + r, cr, cr, _activeFill);
            if ((_stickButtons & Buttons.Left) != 0)
                canvas.DrawRoundRect(cx - r, cy - w, cx - w * 0.55f, cy + w, cr, cr, _activeFill);
            if ((_stickButtons & Buttons.Right) != 0)
                canvas.DrawRoundRect(cx + w * 0.55f, cy - w, cx + r, cy + w, cr, cr, _activeFill);

            float textOff = _text.TextSize * 0.35f;
            float armMid = (r + w * 0.55f) * 0.5f;
            canvas.DrawText("▲", cx, cy - armMid + textOff, _text);
            canvas.DrawText("▼", cx, cy + armMid + textOff, _text);
            canvas.DrawText("◀", cx - armMid, cy + textOff, _text);
            canvas.DrawText("▶", cx + armMid, cy + textOff, _text);
        }

        if (g.ShowFace)
        {
            // Face buttons.
            DrawButton(canvas, g.FaceCx, g.FaceCy - unit * 1.05f, unit * 0.52f, "X");
            DrawButton(canvas, g.FaceCx, g.FaceCy + unit * 1.05f, unit * 0.52f, "B");
            DrawButton(canvas, g.FaceCx - unit * 1.05f, g.FaceCy, unit * 0.52f, "Y");
            DrawButton(canvas, g.FaceCx + unit * 1.05f, g.FaceCy, unit * 0.52f, "A");
        }

        // Shoulders and menu stay available on both layouts.
        DrawButton(canvas, unit * 0.9f, g.ShoulderY, unit * 0.45f, "L");
        DrawButton(canvas, Width - unit * 0.9f, g.ShoulderY, unit * 0.45f, "R");
        DrawButton(canvas, g.SelectX - unit * 0.7f, g.SelectY, unit * 0.38f, "SEL");
        DrawButton(canvas, g.SelectX + unit * 0.7f, g.SelectY, unit * 0.38f, "STA");
    }

    private void DrawButton(Canvas canvas, float cx, float cy, float r, string label)
    {
        canvas.DrawCircle(cx, cy, r, _fill);
        canvas.DrawCircle(cx, cy, r, _stroke);
        canvas.DrawText(label, cx, cy + _text.TextSize * 0.35f, _text);
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null)
        {
            return false;
        }

        int index = e.ActionIndex;
        int pointerId = e.GetPointerId(index);
        var g = Geometry();
        float unit = g.Unit;

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
            case MotionEventActions.PointerDown:
            {
                float x = e.GetX(index);
                float y = e.GetY(index);
                if (g.ShowStick &&
                    MathF.Sqrt((x - g.StickCx) * (x - g.StickCx) + (y - g.StickCy) * (y - g.StickCy)) <= g.StickR * 1.25f)
                {
                    _stickPointer = pointerId;
                    _pointerOrigins[pointerId] = new PointF(x, y);
                    _stickActive = true;
                    UpdateStick(x - g.StickCx, y - g.StickCy);
                }
                else
                {
                    var button = HitButton(x, y, g);
                    if (button == Buttons.None)
                    {
                        // Not one of our controls: pass the gesture through so the game surface underneath (which
                        // also hosts the RmlUi UI) receives it.
                        return false;
                    }

                    _pointerButtons[pointerId] = button;
                    RebuildPressed();
                    AndroidLog.Info($"input: pad button {button} down");
                }
                AndroidGamepad.LastInputWasPhysical = false;
                Invalidate();
                return true;
            }
            case MotionEventActions.Move:
            {
                if (_stickPointer < 0 && _pointerButtons.Count == 0)
                {
                    return false;
                }

                for (int i = 0; i < e.PointerCount; i++)
                {
                    int id = e.GetPointerId(i);
                    if (id == _stickPointer)
                    {
                        UpdateStick(e.GetX(i) - g.StickCx, e.GetY(i) - g.StickCy);
                    }
                }
                Invalidate();
                return true;
            }
            case MotionEventActions.Up:
            case MotionEventActions.PointerUp:
            {
                bool tracked = pointerId == _stickPointer || _pointerButtons.ContainsKey(pointerId);
                _pointerOrigins.Remove(pointerId);
                if (pointerId == _stickPointer)
                {
                    _stickPointer = -1;
                    _stickActive = false;
                    _stickX = _stickY = 0;
                    if (_stickButtons != Buttons.None)
                    {
                        _stickButtons = Buttons.None;
                        AndroidLog.Info("input: dpad None");
                    }
                }
                _pointerButtons.Remove(pointerId);
                RebuildPressed();
                Invalidate();
                return tracked;
            }
            case MotionEventActions.Cancel:
            {
                bool tracked = _stickPointer >= 0 || _pointerButtons.Count > 0;
                _stickPointer = -1;
                _stickActive = false;
                _stickX = _stickY = 0;
                if (_stickButtons != Buttons.None)
                {
                    _stickButtons = Buttons.None;
                    AndroidLog.Info("input: dpad None");
                }
                _pointerButtons.Clear();
                _pointerOrigins.Clear();
                RebuildPressed();
                Invalidate();
                return tracked;
            }
        }

        return base.OnTouchEvent(e);
    }

    private void UpdateStick(float dx, float dy)
    {
        float stickR = StickRadiusDp * _density * _scale;
        float limit = stickR * 0.55f;
        float dead = stickR * 0.18f;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len > limit && len > 0.001f)
        {
            dx = dx / len * limit;
            dy = dy / len * limit;
            len = limit;
        }

        _stickX = dx;
        _stickY = dy;

        Buttons pressed = Buttons.None;
        if (len > dead)
        {
            float nx = dx / len;
            float ny = dy / len;
            if (nx < -0.38f) pressed |= Buttons.Left;
            if (nx > 0.38f) pressed |= Buttons.Right;
            if (ny < -0.38f) pressed |= Buttons.Up;
            if (ny > 0.38f) pressed |= Buttons.Down;
        }

        if (pressed != _stickButtons)
        {
            AndroidLog.Info($"input: dpad {pressed}");
            _stickButtons = pressed;
        }
        RebuildPressed();
    }

    private Buttons _stickButtons = Buttons.None;

    private Buttons HitButton(float x, float y, PadGeometry g)
    {
        float unit = g.Unit;
        if (g.ShowFace)
        {
            if (Near(x, y, g.FaceCx + unit * 1.05f, g.FaceCy, unit * 0.52f)) return Buttons.A;
            if (Near(x, y, g.FaceCx, g.FaceCy + unit * 1.05f, unit * 0.52f)) return Buttons.B;
            if (Near(x, y, g.FaceCx - unit * 1.05f, g.FaceCy, unit * 0.52f)) return Buttons.Y;
            if (Near(x, y, g.FaceCx, g.FaceCy - unit * 1.05f, unit * 0.52f)) return Buttons.X;
        }

        if (Near(x, y, unit * 0.9f, g.ShoulderY, unit * 0.45f)) return Buttons.L;
        if (Near(x, y, Width - unit * 0.9f, g.ShoulderY, unit * 0.45f)) return Buttons.R;
        if (Near(x, y, g.SelectX - unit * 0.7f, g.SelectY, unit * 0.38f)) return Buttons.Select;
        if (Near(x, y, g.SelectX + unit * 0.7f, g.SelectY, unit * 0.38f)) return Buttons.Start;
        return Buttons.None;
    }

    private static bool Near(float x, float y, float cx, float cy, float r)
    {
        float dx = x - cx;
        float dy = y - cy;
        return dx * dx + dy * dy <= r * r;
    }

    private void RebuildPressed()
    {
        Buttons pressed = _stickButtons;
        foreach (var button in _pointerButtons.Values)
        {
            pressed |= button;
        }

        HeldButtons = pressed;
    }

    private sealed class PointF(float x, float y)
    {
        public float X { get; } = x;
        public float Y { get; } = y;
    }
}
