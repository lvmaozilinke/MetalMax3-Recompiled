using Android.Content;
using Android.Graphics;
using Android.Views;
using NTRModern;

namespace MetalMax3.Android;

/// <summary>
/// Semi-transparent on-screen controls (plan §8.4): a floating d-pad stick on the left, A/B/X/Y on the right,
/// plus L/R/SELECT/START. Sizes are in dp so they feel the same across densities, and the whole overlay is
/// hidden once a physical gamepad/keyboard is used.
/// </summary>
internal sealed class VirtualPadView : View
{
    private const float UnitDp = 58f;          // ~9 mm; same ballpark as the reference ports
    private const float StickRadiusDp = 78f;

    private readonly float _density;
    private readonly Paint _fill = new(PaintFlags.AntiAlias) { Color = Color.Argb(90, 255, 255, 255) };
    private readonly Paint _stroke = new(PaintFlags.AntiAlias)
    {
        Color = Color.Argb(150, 255, 255, 255),
        StrokeWidth = 3f,
    };
    private readonly Paint _text = new(PaintFlags.AntiAlias)
    {
        Color = Color.Argb(220, 255, 255, 255),
        TextSize = 34f,
        TextAlign = Paint.Align.Center,
    };

    private readonly Dictionary<int, Buttons> _pointerButtons = new();
    private readonly Dictionary<int, PointF> _pointerOrigins = new();
    private float _stickX;
    private float _stickY;
    private bool _stickActive;
    private int _stickPointer = -1;

    public VirtualPadView(Context context) : base(context)
    {
        _density = Resources?.DisplayMetrics?.Density ?? 1f;
        _text.TextSize = 14f * _density;
        SetWillNotDraw(false);
        Focusable = false;
        Clickable = true;
    }

    /// <summary>Buttons currently held on the overlay.</summary>
    public Buttons HeldButtons { get; private set; } = Buttons.None;

    public void SetVisible(bool visible) => Visibility = visible ? ViewStates.Visible : ViewStates.Invisible;

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (Visibility != ViewStates.Visible)
        {
            return;
        }

        float unit = UnitDp * _density;
        float stickR = StickRadiusDp * _density;
        float leftCx = stickR + unit * 0.4f;
        float leftCy = Height - stickR - unit * 0.4f;

        // D-pad stick.
        canvas.DrawCircle(leftCx, leftCy, stickR, _fill);
        canvas.DrawCircle(leftCx, leftCy, stickR, _stroke);
        canvas.DrawCircle(leftCx + _stickX, leftCy + _stickY, stickR * 0.42f, _stroke);

        // Face buttons.
        float faceCx = Width - unit * 2.1f;
        float faceCy = Height - unit * 2.1f;
        DrawButton(canvas, faceCx, faceCy - unit * 1.05f, unit * 0.52f, "X");
        DrawButton(canvas, faceCx, faceCy + unit * 1.05f, unit * 0.52f, "B");
        DrawButton(canvas, faceCx - unit * 1.05f, faceCy, unit * 0.52f, "Y");
        DrawButton(canvas, faceCx + unit * 1.05f, faceCy, unit * 0.52f, "A");

        // Shoulders and menu.
        DrawButton(canvas, unit * 0.9f, unit * 0.9f, unit * 0.45f, "L");
        DrawButton(canvas, Width - unit * 0.9f, unit * 0.9f, unit * 0.45f, "R");
        DrawButton(canvas, Width * 0.5f - unit * 0.7f, Height - unit * 0.75f, unit * 0.38f, "SEL");
        DrawButton(canvas, Width * 0.5f + unit * 0.7f, Height - unit * 0.75f, unit * 0.38f, "STA");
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
        float unit = UnitDp * _density;
        float stickR = StickRadiusDp * _density;
        float leftCx = stickR + unit * 0.4f;
        float leftCy = Height - stickR - unit * 0.4f;
        float faceCx = Width - unit * 2.1f;
        float faceCy = Height - unit * 2.1f;

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
            case MotionEventActions.PointerDown:
            {
                float x = e.GetX(index);
                float y = e.GetY(index);
                if (MathF.Sqrt((x - leftCx) * (x - leftCx) + (y - leftCy) * (y - leftCy)) <= stickR * 1.25f)
                {
                    _stickPointer = pointerId;
                    _pointerOrigins[pointerId] = new PointF(x, y);
                    _stickActive = true;
                    UpdateStick(x - leftCx, y - leftCy);
                }
                else
                {
                    var button = HitButton(x, y, faceCx, faceCy, unit);
                    if (button == Buttons.None)
                    {
                        // Not one of our controls: pass the gesture through so the game surface underneath (which
                        // also hosts the RmlUi UI) receives it.
                        return false;
                    }

                    _pointerButtons[pointerId] = button;
                    RebuildPressed();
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
                        UpdateStick(e.GetX(i) - leftCx, e.GetY(i) - leftCy);
                    }
                }
                Invalidate();
                return true;
            }
            case MotionEventActions.Up:
            case MotionEventActions.PointerUp:
            case MotionEventActions.Cancel:
            {
                bool tracked = pointerId == _stickPointer || _pointerButtons.ContainsKey(pointerId);
                _pointerOrigins.Remove(pointerId);
                if (pointerId == _stickPointer)
                {
                    _stickPointer = -1;
                    _stickActive = false;
                    _stickX = _stickY = 0;
                }
                _pointerButtons.Remove(pointerId);
                RebuildPressed();
                Invalidate();
                return tracked;
            }
        }

        return base.OnTouchEvent(e);
    }

    private void UpdateStick(float dx, float dy)
    {
        float limit = StickRadiusDp * _density * 0.55f;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len > limit && len > 0.001f)
        {
            dx = dx / len * limit;
            dy = dy / len * limit;
            len = limit;
        }

        _stickX = dx;
        _stickY = dy;

        float nx = len > limit * 0.35f ? dx / len : 0;
        float ny = len > limit * 0.35f ? dy / len : 0;
        Buttons pressed = Buttons.None;
        if (nx < -0.38f) pressed |= Buttons.Left;
        if (nx > 0.38f) pressed |= Buttons.Right;
        if (ny < -0.38f) pressed |= Buttons.Up;
        if (ny > 0.38f) pressed |= Buttons.Down;
        _stickButtons = pressed;
        RebuildPressed();
    }

    private Buttons _stickButtons = Buttons.None;

    private Buttons HitButton(float x, float y, float faceCx, float faceCy, float unit)
    {
        if (Near(x, y, faceCx + unit * 1.05f, faceCy, unit * 0.52f)) return Buttons.A;
        if (Near(x, y, faceCx, faceCy + unit * 1.05f, unit * 0.52f)) return Buttons.B;
        if (Near(x, y, faceCx - unit * 1.05f, faceCy, unit * 0.52f)) return Buttons.Y;
        if (Near(x, y, faceCx, faceCy - unit * 1.05f, unit * 0.52f)) return Buttons.X;
        if (Near(x, y, unit * 0.9f, unit * 0.9f, unit * 0.45f)) return Buttons.L;
        if (Near(x, y, Width - unit * 0.9f, unit * 0.9f, unit * 0.45f)) return Buttons.R;
        if (Near(x, y, Width * 0.5f - unit * 0.7f, Height - unit * 0.75f, unit * 0.38f)) return Buttons.Select;
        if (Near(x, y, Width * 0.5f + unit * 0.7f, Height - unit * 0.75f, unit * 0.38f)) return Buttons.Start;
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
