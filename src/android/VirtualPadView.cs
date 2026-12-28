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
/// Semi-transparent on-screen controls styled for Metal Max 3: dark smoky glass caps with crisp metallic rims,
/// subtle per-button accent rings, real press-state feedback (highlight + slight scale-down), capsule L/R shoulders
/// and compact bottom-center SELECT/START pills. Respects display cutout / system-bar safe insets and auto-hides
/// when a physical gamepad or native RmlUi overlay is active.
/// </summary>
internal sealed class VirtualPadView : View
{
    private const float UnitDp = 56f;
    private const float StickRadiusDp = 74f;

    private readonly float _density;

    // Base paints (re-tinted whenever _alpha changes)
    private readonly Paint _baseFill = new(PaintFlags.AntiAlias);
    private readonly Paint _wellFill = new(PaintFlags.AntiAlias);
    private readonly Paint _capFill = new(PaintFlags.AntiAlias);
    private readonly Paint _activeFill = new(PaintFlags.AntiAlias);
    private readonly Paint _rimStroke = new(PaintFlags.AntiAlias);
    private readonly Paint _innerHighlight = new(PaintFlags.AntiAlias);
    private readonly Paint _shadowFill = new(PaintFlags.AntiAlias);
    private readonly Paint _accentStroke = new(PaintFlags.AntiAlias);
    private readonly Paint _editOutline = new(PaintFlags.AntiAlias);
    private readonly Paint _editActiveOutline = new(PaintFlags.AntiAlias);
    private readonly Paint _text = new(PaintFlags.AntiAlias) { TextAlign = Paint.Align.Center };
    private readonly Paint _smallText = new(PaintFlags.AntiAlias) { TextAlign = Paint.Align.Center };
    private readonly Paint _arrowText = new(PaintFlags.AntiAlias) { TextAlign = Paint.Align.Center };
    private readonly Paint _arrowActiveText = new(PaintFlags.AntiAlias) { TextAlign = Paint.Align.Center };
    private readonly Paint _gearPaint = new(PaintFlags.AntiAlias);
    private readonly Paint _gearHolePaint = new(PaintFlags.AntiAlias);

    private readonly Dictionary<int, Buttons> _pointerButtons = new();
    private readonly Dictionary<int, PointF> _pointerOrigins = new();
    private float _stickX;
    private float _stickY;
    private bool _stickActive;
    private int _stickPointer = -1;
    private Buttons _stickButtons = Buttons.None;

    private int _menuPointer = -1;
    private bool _menuPressed;
    private bool _menuLongPressed;
    private readonly Java.Lang.Runnable _menuLongPressRunnable;
    private bool _showMenuButton = true;

    private float _scale = 1f;
    private float _alpha = 0.85f;
    private float _verticalBias = 1f;   // 1 = bottom edge (default), 0 = raised
    private PadAnchor _anchor = PadAnchor.Both;

    // Safe-area insets (px) populated by ControlInsetsListener so controls never sit under cutouts / nav bars.
    private int _safeLeft;
    private int _safeTop;
    private int _safeRight;
    private int _safeBottom;

    // Free-drag layout offsets (in dp relative to default anchor position).
    private float _dpadOxDp;
    private float _dpadOyDp;
    private float _faceOxDp;
    private float _faceOyDp;
    private float _lOxDp;
    private float _lOyDp;
    private float _rOxDp;
    private float _rOyDp;
    private float _pillOxDp;
    private float _pillOyDp;
    private float _menuOxDp;
    private float _menuOyDp;

    // Per-group scale & opacity multipliers (applied on top of global _scale / _alpha).
    private int _dpadScalePct = 100;
    private int _faceScalePct = 100;
    private int _lScalePct = 100;
    private int _rScalePct = 100;
    private int _pillScalePct = 100;
    private int _menuScalePct = 100;
    private int _dpadAlphaPct = 100;
    private int _faceAlphaPct = 100;
    private int _lAlphaPct = 100;
    private int _rAlphaPct = 100;
    private int _pillAlphaPct = 100;
    private int _menuAlphaPct = 100;

    internal enum PadGroup { None, Dpad, Face, L, R, Pill, Menu }
    private bool _editMode;
    private PadGroup _dragging = PadGroup.None;
    private PadGroup _selected = PadGroup.None;
    private int _dragPointer = -1;
    private float _dragLastX;
    private float _dragLastY;

    /// <summary>Raised when the selected group changes in edit mode (name, scalePct, alphaPct).</summary>
    public event Action<string?, int, int>? EditSelectionChanged;

    /// <summary>Raised when the virtual gear settings button is tapped.</summary>
    public event Action? MenuTapped;

    /// <summary>Raised when the virtual gear settings button is long-pressed.</summary>
    public event Action? MenuLongPressed;

    public VirtualPadView(Context context) : base(context)
    {
        _density = Resources?.DisplayMetrics?.Density ?? 1f;
        _baseFill.SetStyle(Paint.Style.Fill);
        _wellFill.SetStyle(Paint.Style.Fill);
        _capFill.SetStyle(Paint.Style.Fill);
        _activeFill.SetStyle(Paint.Style.Fill);
        _shadowFill.SetStyle(Paint.Style.Fill);

        _rimStroke.SetStyle(Paint.Style.Stroke);
        _rimStroke.StrokeWidth = 1.6f * _density;
        _innerHighlight.SetStyle(Paint.Style.Stroke);
        _innerHighlight.StrokeWidth = 1.0f * _density;
        _accentStroke.SetStyle(Paint.Style.Stroke);
        _accentStroke.StrokeWidth = 2.0f * _density;

        _editOutline.SetStyle(Paint.Style.Stroke);
        _editOutline.StrokeWidth = 1.6f * _density;
        _editOutline.Color = Color.Argb(200, 120, 210, 255);
        _editOutline.SetPathEffect(new DashPathEffect([6f * _density, 4f * _density], 0f));

        _editActiveOutline.SetStyle(Paint.Style.Stroke);
        _editActiveOutline.StrokeWidth = 2.4f * _density;
        _editActiveOutline.Color = Color.Argb(245, 245, 198, 86);

        _text.FakeBoldText = true;
        _smallText.FakeBoldText = true;
        _arrowText.FakeBoldText = true;
        _arrowActiveText.FakeBoldText = true;
        _gearPaint.SetStyle(Paint.Style.Fill);
        _gearHolePaint.SetStyle(Paint.Style.Fill);

        _menuLongPressRunnable = new Java.Lang.Runnable(() =>
        {
            if (_menuPointer >= 0 && _menuPressed && !_editMode && _showMenuButton)
            {
                _menuLongPressed = true;
                PerformHapticFeedback(FeedbackConstants.LongPress);
                Invalidate();
                MenuLongPressed?.Invoke();
            }
        });

        SetWillNotDraw(false);
        Focusable = false;
        Clickable = true;
        ApplyPaints();
    }

    /// <summary>Buttons currently held on the overlay.</summary>
    public Buttons HeldButtons { get; private set; } = Buttons.None;

    public void SetVisible(bool visible) => Visibility = visible ? ViewStates.Visible : ViewStates.Invisible;

    public float PadScale => _scale;
    public float PadAlpha => _alpha;
    public PadAnchor Anchor => _anchor;
    public float VerticalBias => _verticalBias;
    public bool EditMode => _editMode;

    public void SetShowMenuButton(bool show)
    {
        if (_showMenuButton == show)
        {
            return;
        }

        _showMenuButton = show;
        if (!show)
        {
            CancelMenuPress();
        }
        Invalidate();
    }

    private void CancelMenuPress()
    {
        RemoveCallbacks(_menuLongPressRunnable);
        _menuPointer = -1;
        _menuPressed = false;
        _menuLongPressed = false;
    }

    protected override void OnDetachedFromWindow()
    {
        CancelMenuPress();
        base.OnDetachedFromWindow();
    }

    /// <summary>Enables or disables free-drag editing of button group positions.</summary>
    public void SetEditMode(bool enabled)
    {
        if (_editMode == enabled)
        {
            return;
        }

        _editMode = enabled;
        CancelMenuPress();
        _dragging = PadGroup.None;
        _selected = enabled ? (_anchor == PadAnchor.RightOnly ? PadGroup.Face : PadGroup.Dpad) : PadGroup.None;
        _dragPointer = -1;
        _stickPointer = -1;
        _stickActive = false;
        _stickX = _stickY = 0;
        _stickButtons = Buttons.None;
        _pointerButtons.Clear();
        _pointerOrigins.Clear();
        HeldButtons = Buttons.None;

        if (enabled)
        {
            Visibility = ViewStates.Visible;
        }
        else
        {
            Visibility = (AndroidUi.IsUiOpen || (!_showMenuButton && (_anchor == PadAnchor.Hidden || AndroidGamepad.LastInputWasPhysical)))
                ? ViewStates.Gone
                : ViewStates.Visible;
        }

        NotifyEditSelection();
        Invalidate();
    }

    private static string GroupDisplayName(PadGroup grp) => grp switch
    {
        PadGroup.Dpad => "方向键",
        PadGroup.Face => "A/B/X/Y",
        PadGroup.L => "L 肩键",
        PadGroup.R => "R 肩键",
        PadGroup.Pill => "SEL/STA",
        PadGroup.Menu => "设置键",
        _ => "",
    };

    private int GetGroupScale(PadGroup grp) => grp switch
    {
        PadGroup.Dpad => _dpadScalePct,
        PadGroup.Face => _faceScalePct,
        PadGroup.L => _lScalePct,
        PadGroup.R => _rScalePct,
        PadGroup.Pill => _pillScalePct,
        PadGroup.Menu => _menuScalePct,
        _ => 100,
    };

    private void SetGroupScale(PadGroup grp, int pct)
    {
        int clamped = Math.Clamp(pct, 60, 180);
        switch (grp)
        {
            case PadGroup.Dpad: _dpadScalePct = clamped; break;
            case PadGroup.Face: _faceScalePct = clamped; break;
            case PadGroup.L: _lScalePct = clamped; break;
            case PadGroup.R: _rScalePct = clamped; break;
            case PadGroup.Pill: _pillScalePct = clamped; break;
            case PadGroup.Menu: _menuScalePct = clamped; break;
        }
    }

    private int GetGroupAlpha(PadGroup grp) => grp switch
    {
        PadGroup.Dpad => _dpadAlphaPct,
        PadGroup.Face => _faceAlphaPct,
        PadGroup.L => _lAlphaPct,
        PadGroup.R => _rAlphaPct,
        PadGroup.Pill => _pillAlphaPct,
        PadGroup.Menu => _menuAlphaPct,
        _ => 100,
    };

    private void SetGroupAlpha(PadGroup grp, int pct)
    {
        int clamped = Math.Clamp(pct, 20, 100);
        switch (grp)
        {
            case PadGroup.Dpad: _dpadAlphaPct = clamped; break;
            case PadGroup.Face: _faceAlphaPct = clamped; break;
            case PadGroup.L: _lAlphaPct = clamped; break;
            case PadGroup.R: _rAlphaPct = clamped; break;
            case PadGroup.Pill: _pillAlphaPct = clamped; break;
            case PadGroup.Menu: _menuAlphaPct = clamped; break;
        }
    }

    private void NotifyEditSelection()
    {
        if (!_editMode || _selected == PadGroup.None)
        {
            EditSelectionChanged?.Invoke(null, 100, 100);
            return;
        }

        EditSelectionChanged?.Invoke(GroupDisplayName(_selected), GetGroupScale(_selected), GetGroupAlpha(_selected));
    }

    /// <summary>Adjusts the currently selected button group's scale by <paramref name="deltaPercent"/>.</summary>
    public void AdjustSelectedScale(int deltaPercent)
    {
        if (!_editMode || _selected == PadGroup.None)
        {
            return;
        }

        SetGroupScale(_selected, GetGroupScale(_selected) + deltaPercent);
        NotifyEditSelection();
        Invalidate();
    }

    /// <summary>Adjusts the currently selected button group's opacity by <paramref name="deltaPercent"/>.</summary>
    public void AdjustSelectedAlpha(int deltaPercent)
    {
        if (!_editMode || _selected == PadGroup.None)
        {
            return;
        }

        SetGroupAlpha(_selected, GetGroupAlpha(_selected) + deltaPercent);
        NotifyEditSelection();
        Invalidate();
    }

    public void ApplyOffsets(AndroidSettings s)
    {
        _dpadOxDp = s.PadDpadOffsetX;
        _dpadOyDp = s.PadDpadOffsetY;
        _faceOxDp = s.PadFaceOffsetX;
        _faceOyDp = s.PadFaceOffsetY;
        _lOxDp = s.PadLOffsetX;
        _lOyDp = s.PadLOffsetY;
        _rOxDp = s.PadROffsetX;
        _rOyDp = s.PadROffsetY;
        _pillOxDp = s.PadPillOffsetX;
        _pillOyDp = s.PadPillOffsetY;
        _menuOxDp = s.PadMenuOffsetX;
        _menuOyDp = s.PadMenuOffsetY;
        _dpadScalePct = Math.Clamp(s.PadDpadScalePercent, 60, 180);
        _faceScalePct = Math.Clamp(s.PadFaceScalePercent, 60, 180);
        _lScalePct = Math.Clamp(s.PadLScalePercent, 60, 180);
        _rScalePct = Math.Clamp(s.PadRScalePercent, 60, 180);
        _pillScalePct = Math.Clamp(s.PadPillScalePercent, 60, 180);
        _menuScalePct = Math.Clamp(s.PadMenuScalePercent, 60, 180);
        _dpadAlphaPct = Math.Clamp(s.PadDpadAlphaPercent, 20, 100);
        _faceAlphaPct = Math.Clamp(s.PadFaceAlphaPercent, 20, 100);
        _lAlphaPct = Math.Clamp(s.PadLAlphaPercent, 20, 100);
        _rAlphaPct = Math.Clamp(s.PadRAlphaPercent, 20, 100);
        _pillAlphaPct = Math.Clamp(s.PadPillAlphaPercent, 20, 100);
        _menuAlphaPct = Math.Clamp(s.PadMenuAlphaPercent, 20, 100);
        if (_editMode)
        {
            NotifyEditSelection();
        }
        Invalidate();
    }

    public void SaveOffsetsTo(AndroidSettings s)
    {
        s.PadDpadOffsetX = (int)MathF.Round(_dpadOxDp);
        s.PadDpadOffsetY = (int)MathF.Round(_dpadOyDp);
        s.PadFaceOffsetX = (int)MathF.Round(_faceOxDp);
        s.PadFaceOffsetY = (int)MathF.Round(_faceOyDp);
        s.PadLOffsetX = (int)MathF.Round(_lOxDp);
        s.PadLOffsetY = (int)MathF.Round(_lOyDp);
        s.PadROffsetX = (int)MathF.Round(_rOxDp);
        s.PadROffsetY = (int)MathF.Round(_rOyDp);
        s.PadPillOffsetX = (int)MathF.Round(_pillOxDp);
        s.PadPillOffsetY = (int)MathF.Round(_pillOyDp);
        s.PadMenuOffsetX = (int)MathF.Round(_menuOxDp);
        s.PadMenuOffsetY = (int)MathF.Round(_menuOyDp);
        s.PadDpadScalePercent = _dpadScalePct;
        s.PadFaceScalePercent = _faceScalePct;
        s.PadLScalePercent = _lScalePct;
        s.PadRScalePercent = _rScalePct;
        s.PadPillScalePercent = _pillScalePct;
        s.PadMenuScalePercent = _menuScalePct;
        s.PadDpadAlphaPercent = _dpadAlphaPct;
        s.PadFaceAlphaPercent = _faceAlphaPct;
        s.PadLAlphaPercent = _lAlphaPct;
        s.PadRAlphaPercent = _rAlphaPct;
        s.PadPillAlphaPercent = _pillAlphaPct;
        s.PadMenuAlphaPercent = _menuAlphaPct;
    }

    /// <summary>Updates safe-area insets (in px) so the virtual pad stays clear of cutouts and gesture bars.</summary>
    public void SetSafeInsets(int left, int top, int right, int bottom)
    {
        if (_safeLeft == left && _safeTop == top && _safeRight == right && _safeBottom == bottom)
        {
            return;
        }

        _safeLeft = left;
        _safeTop = top;
        _safeRight = right;
        _safeBottom = bottom;
        Invalidate();
    }

    /// <summary>Applies the user's pad preferences (percent values come straight from settings).</summary>
    public void ApplyPreferences(int scalePercent, int alphaPercent, int anchor, int verticalPercent)
    {
        _scale = Math.Clamp(scalePercent, 60, 180) / 100f;
        _alpha = Math.Clamp(alphaPercent, 20, 100) / 100f;
        _anchor = (PadAnchor)Math.Clamp(anchor, 0, 3);
        _verticalBias = Math.Clamp(verticalPercent, 0, 100) / 100f;
        ApplyPaints();
        Visibility = (AndroidUi.IsUiOpen || (!_editMode && !_showMenuButton && (_anchor == PadAnchor.Hidden || AndroidGamepad.LastInputWasPhysical)))
            ? ViewStates.Gone
            : ViewStates.Visible;
        Invalidate();
    }

    private void ApplyPaints() => ApplyGroupStyle(_scale, _alpha);

    private void ApplyGroupStyle(float effScale, float effAlpha)
    {
        int A(int value) => Math.Clamp((int)Math.Round(value * effAlpha), 0, 255);

        // Dark tactical glass palette with metallic rim highlights (high contrast on bright desert & dark caves).
        _shadowFill.Color = Color.Argb(A(78), 0, 0, 0);
        _wellFill.Color = Color.Argb(A(70), 10, 14, 18);
        _baseFill.Color = Color.Argb(A(108), 22, 28, 34);
        _capFill.Color = Color.Argb(A(128), 36, 44, 52);
        _activeFill.Color = Color.Argb(A(195), 232, 178, 72);
        _rimStroke.Color = Color.Argb(A(155), 210, 222, 232);
        _innerHighlight.Color = Color.Argb(A(72), 255, 255, 255);
        _accentStroke.Color = Color.Argb(A(190), 240, 188, 86);

        _text.Color = Color.Argb(A(238), 244, 247, 250);
        _text.TextSize = 15f * _density * Math.Max(0.60f, effScale);

        _smallText.Color = Color.Argb(A(225), 230, 236, 242);
        _smallText.TextSize = 11f * _density * Math.Max(0.60f, effScale);

        _arrowText.Color = Color.Argb(A(210), 225, 233, 240);
        _arrowText.TextSize = 13f * _density * Math.Max(0.60f, effScale);

        _arrowActiveText.Color = Color.Argb(A(250), 28, 22, 10);
        _arrowActiveText.TextSize = 13f * _density * Math.Max(0.60f, effScale);
    }

    /// <summary>All control positions for the current size/settings. Shared by drawing and hit-testing.</summary>
    private readonly struct PadGeometry
    {
        public PadGeometry(
            float width, float height, float unit, float stickR,
            float stickCx, float stickCy,
            float faceCx, float faceCy, float faceSpread, float faceBtnR,
            float shoulderLW, float shoulderLH, float shoulderLcx, float shoulderLcy,
            float shoulderRW, float shoulderRH, float shoulderRcx, float shoulderRcy,
            float pillW, float pillH, float selectCx, float startCx, float pillCy,
            float menuCx, float menuCy, float menuR,
            bool showStick, bool showFace, bool showShoulders)
        {
            Width = width;
            Height = height;
            Unit = unit;
            StickR = stickR;
            StickCx = stickCx;
            StickCy = stickCy;
            FaceCx = faceCx;
            FaceCy = faceCy;
            FaceSpread = faceSpread;
            FaceBtnR = faceBtnR;
            ShoulderLW = shoulderLW;
            ShoulderLH = shoulderLH;
            ShoulderLcx = shoulderLcx;
            ShoulderLcy = shoulderLcy;
            ShoulderRW = shoulderRW;
            ShoulderRH = shoulderRH;
            ShoulderRcx = shoulderRcx;
            ShoulderRcy = shoulderRcy;
            PillW = pillW;
            PillH = pillH;
            SelectCx = selectCx;
            StartCx = startCx;
            PillCy = pillCy;
            MenuCx = menuCx;
            MenuCy = menuCy;
            MenuR = menuR;
            ShowStick = showStick;
            ShowFace = showFace;
            ShowShoulders = showShoulders;
        }

        public float Width { get; }
        public float Height { get; }
        public float Unit { get; }
        public float StickR { get; }
        public float StickCx { get; }
        public float StickCy { get; }
        public float FaceCx { get; }
        public float FaceCy { get; }
        public float FaceSpread { get; }
        public float FaceBtnR { get; }
        public float ShoulderLW { get; }
        public float ShoulderLH { get; }
        public float ShoulderLcx { get; }
        public float ShoulderLcy { get; }
        public float ShoulderRW { get; }
        public float ShoulderRH { get; }
        public float ShoulderRcx { get; }
        public float ShoulderRcy { get; }
        public float PillW { get; }
        public float PillH { get; }
        public float SelectCx { get; }
        public float StartCx { get; }
        public float PillCy { get; }
        public float MenuCx { get; }
        public float MenuCy { get; }
        public float MenuR { get; }
        public bool ShowStick { get; }
        public bool ShowFace { get; }
        public bool ShowShoulders { get; }
    }

    public string DescribeGeometry()
    {
        var g = Geometry();
        return $"pad view={Width}x{Height} vis={Visibility} lastPhys={AndroidGamepad.LastInputWasPhysical} uiOpen={AndroidUi.IsUiOpen} " +
               $"unit={g.Unit:F0} anchor={_anchor} stickShown={g.ShowStick} faceShown={g.ShowFace} " +
               $"stick=({g.StickCx:F0},{g.StickCy:F0}) r={g.StickR:F0} " +
               $"face=({g.FaceCx:F0},{g.FaceCy:F0}) " +
               $"A=({g.FaceCx + g.FaceSpread:F0},{g.FaceCy:F0}) " +
               $"B=({g.FaceCx:F0},{g.FaceCy + g.FaceSpread:F0}) " +
               $"select=({g.SelectCx:F0},{g.PillCy:F0}) " +
               $"start=({g.StartCx:F0},{g.PillCy:F0})";
    }

    private PadGeometry Geometry()
    {
        float unit = UnitDp * _density * _scale;
        float marginX = Math.Max(14f * _density, unit * 0.28f);
        float marginBottom = Math.Max(16f * _density, unit * 0.30f);
        float safeL = _safeLeft + marginX;
        float safeR = _safeRight + marginX;
        float safeT = _safeTop + Math.Max(12f * _density, unit * 0.22f);
        float safeB = _safeBottom + marginBottom;

        // Vertical placement: 100% = ergonomic bottom resting position, 0% = raised up to 22% of screen height.
        float span = Math.Max(0f, Height - safeT - safeB) * 0.26f;
        float shift = (1f - _verticalBias) * span;

        // Slight inward padding on ultra-wide phones/tablets keeps thumbs relaxed without crowding the center screen.
        float extraInward = Math.Clamp((Width - Height * 1.6f) * 0.06f, 0f, unit * 0.65f);

        float ClampX(float x, float halfW) =>
            Width > 0 ? Math.Clamp(x, _safeLeft + halfW, Math.Max(_safeLeft + halfW, Width - _safeRight - halfW)) : x;
        float ClampY(float y, float halfH) =>
            Height > 0 ? Math.Clamp(y, _safeTop + halfH, Math.Max(_safeTop + halfH, Height - _safeBottom - halfH)) : y;

        float dpadScale = _dpadScalePct / 100f;
        float faceScale = _faceScalePct / 100f;
        float lScale = _lScalePct / 100f;
        float rScale = _rScalePct / 100f;
        float pillScale = _pillScalePct / 100f;

        float stickR = StickRadiusDp * _density * _scale * dpadScale;
        float stickCx = ClampX(safeL + extraInward + stickR * 1.05f + _dpadOxDp * _density, stickR * 1.06f);
        float stickCy = ClampY(Height - safeB - stickR * 1.05f - shift + _dpadOyDp * _density, stickR * 1.06f);

        float faceUnit = unit * faceScale;
        float faceSpread = faceUnit * 1.06f;
        float faceBtnR = faceUnit * 0.50f;
        float faceHalf = faceSpread + faceBtnR;
        float faceCx = ClampX(Width - safeR - extraInward - faceHalf + _faceOxDp * _density, faceHalf);
        float faceCy = ClampY(Height - safeB - faceHalf - shift + _faceOyDp * _density, faceHalf);

        // Shoulder pills sit comfortably above the thumb zones, clear of camera cutouts.
        float baseStickR = StickRadiusDp * _density * _scale;
        float shoulderLW = unit * 1.38f * lScale;
        float shoulderLH = unit * 0.58f * lScale;
        float shoulderRW = unit * 1.38f * rScale;
        float shoulderRH = unit * 0.58f * rScale;
        float baseShoulderH = unit * 0.58f;
        float baseShoulderCy = Math.Max(safeT + baseShoulderH * 0.5f, Math.Min(Height - safeB - baseStickR * 2.1f - shift - baseShoulderH * 0.95f, safeT + unit * 1.15f));
        float shoulderLcx = ClampX(safeL + extraInward + shoulderLW * 0.5f + _lOxDp * _density, shoulderLW * 0.5f);
        float shoulderLcy = ClampY(baseShoulderCy + _lOyDp * _density, shoulderLH * 0.5f);
        float shoulderRcx = ClampX(Width - safeR - extraInward - shoulderRW * 0.5f + _rOxDp * _density, shoulderRW * 0.5f);
        float shoulderRcy = ClampY(baseShoulderCy + _rOyDp * _density, shoulderRH * 0.5f);

        // Compact SELECT / START pills centered along the bottom edge.
        float pillW = unit * 0.98f * pillScale;
        float pillH = unit * 0.42f * pillScale;
        float pillGap = unit * 0.28f * pillScale;
        float pillGroupHalfW = pillW + pillGap * 0.5f;
        float centerX = ClampX(Width * 0.5f + _pillOxDp * _density, pillGroupHalfW);
        float selectCx = centerX - (pillW * 0.5f + pillGap * 0.5f);
        float startCx = centerX + (pillW * 0.5f + pillGap * 0.5f);
        float pillCy = ClampY(Height - safeB - pillH * 0.55f - shift * 0.25f + _pillOyDp * _density, pillH * 0.5f);

        float menuScale = _menuScalePct / 100f;
        float menuR = Math.Max(18f * _density, unit * 0.38f * menuScale);
        float menuCx = ClampX(Width - _safeRight - 10f * _density - menuR + _menuOxDp * _density, menuR);
        float menuCy = ClampY(_safeTop + 8f * _density + menuR + _menuOyDp * _density, menuR);

        bool showGamepadControls = _editMode || (!AndroidGamepad.LastInputWasPhysical && _anchor != PadAnchor.Hidden);
        bool showStick = showGamepadControls && _anchor is PadAnchor.Both or PadAnchor.LeftOnly;
        bool showFace = showGamepadControls && _anchor is PadAnchor.Both or PadAnchor.RightOnly;
        return new PadGeometry(
            Width, Height, unit, stickR,
            stickCx, stickCy,
            faceCx, faceCy, faceSpread, faceBtnR,
            shoulderLW, shoulderLH, shoulderLcx, shoulderLcy,
            shoulderRW, shoulderRH, shoulderRcx, shoulderRcy,
            pillW, pillH, selectCx, startCx, pillCy,
            menuCx, menuCy, menuR,
            showStick, showFace, showGamepadControls);
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (Visibility != ViewStates.Visible || Width <= 0 || Height <= 0)
        {
            return;
        }

        var g = Geometry();

        if (g.ShowStick)
        {
            ApplyGroupStyle(_scale * (_dpadScalePct / 100f), _alpha * (_dpadAlphaPct / 100f));
            DrawDpad(canvas, g);
        }

        if (g.ShowFace)
        {
            float faceEffAlpha = _alpha * (_faceAlphaPct / 100f);
            ApplyGroupStyle(_scale * (_faceScalePct / 100f), faceEffAlpha);
            DrawFaceButton(canvas, g.FaceCx, g.FaceCy - g.FaceSpread, g.FaceBtnR, "X", Buttons.X, Color.Rgb(96, 178, 245), faceEffAlpha);
            DrawFaceButton(canvas, g.FaceCx, g.FaceCy + g.FaceSpread, g.FaceBtnR, "B", Buttons.B, Color.Rgb(242, 198, 72), faceEffAlpha);
            DrawFaceButton(canvas, g.FaceCx - g.FaceSpread, g.FaceCy, g.FaceBtnR, "Y", Buttons.Y, Color.Rgb(108, 210, 148), faceEffAlpha);
            DrawFaceButton(canvas, g.FaceCx + g.FaceSpread, g.FaceCy, g.FaceBtnR, "A", Buttons.A, Color.Rgb(236, 108, 92), faceEffAlpha);
        }

        if (g.ShowShoulders)
        {
            float lEffAlpha = _alpha * (_lAlphaPct / 100f);
            ApplyGroupStyle(_scale * (_lScalePct / 100f), lEffAlpha);
            DrawPillButton(canvas, g.ShoulderLcx, g.ShoulderLcy, g.ShoulderLW, g.ShoulderLH, "L", Buttons.L, _text, lEffAlpha);

            float rEffAlpha = _alpha * (_rAlphaPct / 100f);
            ApplyGroupStyle(_scale * (_rScalePct / 100f), rEffAlpha);
            DrawPillButton(canvas, g.ShoulderRcx, g.ShoulderRcy, g.ShoulderRW, g.ShoulderRH, "R", Buttons.R, _text, rEffAlpha);

            float pillEffAlpha = _alpha * (_pillAlphaPct / 100f);
            ApplyGroupStyle(_scale * (_pillScalePct / 100f), pillEffAlpha);
            DrawPillButton(canvas, g.SelectCx, g.PillCy, g.PillW, g.PillH, "SEL", Buttons.Select, _smallText, pillEffAlpha);
            DrawPillButton(canvas, g.StartCx, g.PillCy, g.PillW, g.PillH, "STA", Buttons.Start, _smallText, pillEffAlpha);
        }

        if (_showMenuButton || _editMode)
        {
            float menuEffAlpha = _alpha * (_menuAlphaPct / 100f);
            ApplyGroupStyle(_scale * (_menuScalePct / 100f), menuEffAlpha);
            DrawGearButton(canvas, g.MenuCx, g.MenuCy, g.MenuR, menuEffAlpha);
        }

        if (_editMode)
        {
            DrawEditHandles(canvas, g);
        }
    }

    private void DrawGearButton(Canvas canvas, float cx, float cy, float r, float effAlpha)
    {
        bool pressed = _menuPressed;
        float drawR = pressed ? r * 0.93f : r;
        float shadowOff = pressed ? 0.8f * _density : 2.0f * _density;

        canvas.DrawCircle(cx, cy + shadowOff, drawR * 1.02f, _shadowFill);
        if (pressed)
        {
            _activeFill.Color = Color.Argb(Math.Clamp((int)Math.Round(195 * effAlpha), 0, 255), 232, 178, 72);
            canvas.DrawCircle(cx, cy, drawR, _activeFill);
            canvas.DrawCircle(cx, cy, drawR, _accentStroke);
        }
        else
        {
            canvas.DrawCircle(cx, cy, drawR, _capFill);
            canvas.DrawCircle(cx, cy, drawR, _rimStroke);
            canvas.DrawCircle(cx, cy, drawR * 0.88f, _innerHighlight);
        }

        // Vector gear icon (8 rounded teeth + body ring + center hole).
        int A(int value) => Math.Clamp((int)Math.Round(value * effAlpha), 0, 255);
        _gearPaint.Color = pressed
            ? Color.Argb(A(250), 28, 22, 10)
            : Color.Argb(A(238), 240, 244, 248);
        _gearHolePaint.Color = pressed
            ? Color.Argb(A(230), 232, 178, 72)
            : Color.Argb(A(235), 30, 38, 46);

        float outerR = drawR * 0.56f;
        float bodyR = drawR * 0.42f;
        float holeR = drawR * 0.19f;
        float toothHalfW = drawR * 0.115f;
        float toothCr = toothHalfW * 0.45f;

        canvas.Save();
        canvas.Translate(cx, cy);
        for (int i = 0; i < 8; i++)
        {
            canvas.Save();
            canvas.Rotate(i * 45f);
            canvas.DrawRoundRect(-toothHalfW, -outerR, toothHalfW, -bodyR * 0.7f, toothCr, toothCr, _gearPaint);
            canvas.Restore();
        }
        canvas.DrawCircle(0f, 0f, bodyR, _gearPaint);
        canvas.DrawCircle(0f, 0f, holeR, _gearHolePaint);
        canvas.Restore();
    }

    private void DrawEditHandles(Canvas canvas, PadGeometry g)
    {
        float pad = 6f * _density;
        float cr = 10f * _density;
        Paint P(PadGroup grp) => (_dragging == grp || _selected == grp) ? _editActiveOutline : _editOutline;

        if (g.ShowStick)
        {
            canvas.DrawCircle(g.StickCx, g.StickCy, g.StickR * 1.10f, P(PadGroup.Dpad));
        }

        if (g.ShowFace)
        {
            float faceHalf = g.FaceSpread + g.FaceBtnR + pad;
            canvas.DrawRoundRect(g.FaceCx - faceHalf, g.FaceCy - faceHalf, g.FaceCx + faceHalf, g.FaceCy + faceHalf, cr * 2, cr * 2, P(PadGroup.Face));
        }

        canvas.DrawRoundRect(g.ShoulderLcx - g.ShoulderLW * 0.5f - pad, g.ShoulderLcy - g.ShoulderLH * 0.5f - pad,
            g.ShoulderLcx + g.ShoulderLW * 0.5f + pad, g.ShoulderLcy + g.ShoulderLH * 0.5f + pad, cr, cr, P(PadGroup.L));
        canvas.DrawRoundRect(g.ShoulderRcx - g.ShoulderRW * 0.5f - pad, g.ShoulderRcy - g.ShoulderRH * 0.5f - pad,
            g.ShoulderRcx + g.ShoulderRW * 0.5f + pad, g.ShoulderRcy + g.ShoulderRH * 0.5f + pad, cr, cr, P(PadGroup.R));

        float pillLeft = g.SelectCx - g.PillW * 0.5f - pad;
        float pillRight = g.StartCx + g.PillW * 0.5f + pad;
        canvas.DrawRoundRect(pillLeft, g.PillCy - g.PillH * 0.5f - pad,
            pillRight, g.PillCy + g.PillH * 0.5f + pad, cr, cr, P(PadGroup.Pill));

        canvas.DrawCircle(g.MenuCx, g.MenuCy, g.MenuR + pad, P(PadGroup.Menu));
    }

    private void DrawDpad(Canvas canvas, PadGeometry g)
    {
        float cx = g.StickCx;
        float cy = g.StickCy;
        float r = g.StickR;
        float shadowOff = 2.5f * _density;
        float armHalfW = r * 0.33f;
        float armCr = armHalfW * 0.34f;

        // Soft circular housing well
        canvas.DrawCircle(cx, cy + shadowOff, r * 1.06f, _shadowFill);
        canvas.DrawCircle(cx, cy, r * 1.04f, _wellFill);
        canvas.DrawCircle(cx, cy, r * 1.04f, _innerHighlight);

        // Cross arms (filled then stroked cleanly)
        canvas.DrawRoundRect(cx - r, cy - armHalfW, cx + r, cy + armHalfW, armCr, armCr, _baseFill);
        canvas.DrawRoundRect(cx - armHalfW, cy - r, cx + armHalfW, cy + r, armCr, armCr, _baseFill);
        canvas.DrawRoundRect(cx - r, cy - armHalfW, cx + r, cy + armHalfW, armCr, armCr, _rimStroke);
        canvas.DrawRoundRect(cx - armHalfW, cy - r, cx + armHalfW, cy + r, armCr, armCr, _rimStroke);

        // Inner mask covers seam lines at center intersection
        float core = armHalfW * 0.96f;
        canvas.DrawRect(cx - core, cy - core, cx + core, cy + core, _baseFill);

        // Active directional highlight
        bool up = (_stickButtons & Buttons.Up) != 0;
        bool down = (_stickButtons & Buttons.Down) != 0;
        bool left = (_stickButtons & Buttons.Left) != 0;
        bool right = (_stickButtons & Buttons.Right) != 0;

        float inset = armHalfW * 0.56f;
        float padEdge = 2.5f * _density;
        if (up)
            canvas.DrawRoundRect(cx - armHalfW + padEdge, cy - r + padEdge, cx + armHalfW - padEdge, cy - inset, armCr * 0.7f, armCr * 0.7f, _activeFill);
        if (down)
            canvas.DrawRoundRect(cx - armHalfW + padEdge, cy + inset, cx + armHalfW - padEdge, cy + r - padEdge, armCr * 0.7f, armCr * 0.7f, _activeFill);
        if (left)
            canvas.DrawRoundRect(cx - r + padEdge, cy - armHalfW + padEdge, cx - inset, cy + armHalfW - padEdge, armCr * 0.7f, armCr * 0.7f, _activeFill);
        if (right)
            canvas.DrawRoundRect(cx + inset, cy - armHalfW + padEdge, cx + r - padEdge, cy + armHalfW - padEdge, armCr * 0.7f, armCr * 0.7f, _activeFill);

        // Center thumb pivot dimple (shifts slightly toward stick direction for tactile feedback)
        float knobShiftX = _stickX * 0.18f;
        float knobShiftY = _stickY * 0.18f;
        canvas.DrawCircle(cx + knobShiftX, cy + knobShiftY, armHalfW * 0.42f, _wellFill);
        canvas.DrawCircle(cx + knobShiftX, cy + knobShiftY, armHalfW * 0.42f, _innerHighlight);

        // Directional glyphs
        float textOff = _arrowText.TextSize * 0.36f;
        float armMid = (r + inset) * 0.5f;
        canvas.DrawText("▲", cx, cy - armMid + textOff, up ? _arrowActiveText : _arrowText);
        canvas.DrawText("▼", cx, cy + armMid + textOff, down ? _arrowActiveText : _arrowText);
        canvas.DrawText("◀", cx - armMid, cy + textOff, left ? _arrowActiveText : _arrowText);
        canvas.DrawText("▶", cx + armMid, cy + textOff, right ? _arrowActiveText : _arrowText);
    }

    private void DrawFaceButton(Canvas canvas, float cx, float cy, float r, string label, Buttons btn, Color accentRgb, float effAlpha)
    {
        bool pressed = (HeldButtons & btn) != 0;
        float drawR = pressed ? r * 0.93f : r;
        float shadowOff = pressed ? 1f * _density : 2.5f * _density;

        int accentAlpha = Math.Clamp((int)Math.Round((pressed ? 235 : 165) * effAlpha), 0, 255);
        _accentStroke.Color = Color.Argb(accentAlpha, accentRgb.R, accentRgb.G, accentRgb.B);

        canvas.DrawCircle(cx, cy + shadowOff, drawR * 1.02f, _shadowFill);
        if (pressed)
        {
            _activeFill.Color = Color.Argb(Math.Clamp((int)Math.Round(195 * effAlpha), 0, 255), accentRgb.R, accentRgb.G, accentRgb.B);
            canvas.DrawCircle(cx, cy, drawR, _activeFill);
            canvas.DrawCircle(cx, cy, drawR, _accentStroke);
        }
        else
        {
            canvas.DrawCircle(cx, cy, drawR, _capFill);
            canvas.DrawCircle(cx, cy, drawR, _rimStroke);
            canvas.DrawCircle(cx, cy, drawR * 0.84f, _accentStroke);
        }

        // Keep label crisp on both idle and pressed states
        Color prevColor = _text.Color;
        if (pressed)
        {
            _text.Color = Color.Argb(Math.Clamp((int)Math.Round(250 * effAlpha), 0, 255), 18, 22, 26);
        }
        canvas.DrawText(label, cx, cy + _text.TextSize * 0.35f, _text);
        _text.Color = prevColor;
    }

    private void DrawPillButton(Canvas canvas, float cx, float cy, float w, float h, string label, Buttons btn, Paint textPaint, float effAlpha)
    {
        bool pressed = (HeldButtons & btn) != 0;
        float scale = pressed ? 0.94f : 1f;
        float hw = w * 0.5f * scale;
        float hh = h * 0.5f * scale;
        float cr = hh;
        float shadowOff = pressed ? 0.8f * _density : 2.0f * _density;

        canvas.DrawRoundRect(cx - hw, cy - hh + shadowOff, cx + hw, cy + hh + shadowOff, cr, cr, _shadowFill);
        if (pressed)
        {
            _activeFill.Color = Color.Argb(Math.Clamp((int)Math.Round(195 * effAlpha), 0, 255), 232, 178, 72);
            canvas.DrawRoundRect(cx - hw, cy - hh, cx + hw, cy + hh, cr, cr, _activeFill);
            canvas.DrawRoundRect(cx - hw, cy - hh, cx + hw, cy + hh, cr, cr, _accentStroke);
        }
        else
        {
            canvas.DrawRoundRect(cx - hw, cy - hh, cx + hw, cy + hh, cr, cr, _baseFill);
            canvas.DrawRoundRect(cx - hw, cy - hh, cx + hw, cy + hh, cr, cr, _rimStroke);
        }

        Color prevColor = textPaint.Color;
        if (pressed)
        {
            textPaint.Color = Color.Argb(Math.Clamp((int)Math.Round(250 * effAlpha), 0, 255), 24, 20, 10);
        }
        canvas.DrawText(label, cx, cy + textPaint.TextSize * 0.35f, textPaint);
        textPaint.Color = prevColor;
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

        if (_editMode)
        {
            return HandleEditTouch(e, index, pointerId, g);
        }

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
            case MotionEventActions.PointerDown:
            {
                float x = e.GetX(index);
                float y = e.GetY(index);
                if (_showMenuButton && Near(x, y, g.MenuCx, g.MenuCy, g.MenuR * 1.25f))
                {
                    _menuPointer = pointerId;
                    _menuPressed = true;
                    _menuLongPressed = false;
                    RemoveCallbacks(_menuLongPressRunnable);
                    PostDelayed(_menuLongPressRunnable, ViewConfiguration.LongPressTimeout);
                    Invalidate();
                    return true;
                }
                if (g.ShowStick && Near(x, y, g.StickCx, g.StickCy, g.StickR * 1.25f))
                {
                    _stickPointer = pointerId;
                    _pointerOrigins[pointerId] = new PointF(x, y);
                    _stickActive = true;
                    UpdateStick(x - g.StickCx, y - g.StickCy, g.StickR);
                }
                else
                {
                    var button = HitButton(x, y, g);
                    if (button == Buttons.None)
                    {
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
                if (_menuPointer >= 0)
                {
                    int menuIdx = e.FindPointerIndex(_menuPointer);
                    if (menuIdx >= 0 && !Near(e.GetX(menuIdx), e.GetY(menuIdx), g.MenuCx, g.MenuCy, g.MenuR * 1.45f))
                    {
                        CancelMenuPress();
                        Invalidate();
                    }
                }
                if (_stickPointer < 0 && _pointerButtons.Count == 0 && _menuPointer < 0)
                {
                    return false;
                }

                for (int i = 0; i < e.PointerCount; i++)
                {
                    int id = e.GetPointerId(i);
                    if (id == _stickPointer)
                    {
                        UpdateStick(e.GetX(i) - g.StickCx, e.GetY(i) - g.StickCy, g.StickR);
                    }
                }
                Invalidate();
                return true;
            }
            case MotionEventActions.Up:
            case MotionEventActions.PointerUp:
            {
                if (pointerId == _menuPointer)
                {
                    bool triggerTap = _menuPressed && !_menuLongPressed;
                    CancelMenuPress();
                    Invalidate();
                    if (triggerTap)
                    {
                        MenuTapped?.Invoke();
                    }
                    return true;
                }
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
                bool tracked = _stickPointer >= 0 || _pointerButtons.Count > 0 || _menuPointer >= 0;
                CancelMenuPress();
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

    private void UpdateStick(float dx, float dy, float stickR)
    {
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

    private bool HandleEditTouch(MotionEvent e, int index, int pointerId, PadGeometry g)
    {
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
            case MotionEventActions.PointerDown:
            {
                if (_dragPointer >= 0)
                {
                    return true;
                }

                float x = e.GetX(index);
                float y = e.GetY(index);
                var hit = HitDragGroup(x, y, g);
                _dragging = hit;
                if (hit != PadGroup.None)
                {
                    _selected = hit;
                    _dragPointer = pointerId;
                    _dragLastX = x;
                    _dragLastY = y;
                    NotifyEditSelection();
                    Invalidate();
                }
                return true;
            }
            case MotionEventActions.Move:
            {
                if (_dragPointer < 0 || _dragging == PadGroup.None)
                {
                    return true;
                }

                int ptrIdx = e.FindPointerIndex(_dragPointer);
                if (ptrIdx < 0)
                {
                    return true;
                }

                float x = e.GetX(ptrIdx);
                float y = e.GetY(ptrIdx);
                float dxDp = (x - _dragLastX) / _density;
                float dyDp = (y - _dragLastY) / _density;
                _dragLastX = x;
                _dragLastY = y;

                switch (_dragging)
                {
                    case PadGroup.Dpad:
                        _dpadOxDp = Math.Clamp(_dpadOxDp + dxDp, -360f, 360f);
                        _dpadOyDp = Math.Clamp(_dpadOyDp + dyDp, -360f, 220f);
                        break;
                    case PadGroup.Face:
                        _faceOxDp = Math.Clamp(_faceOxDp + dxDp, -360f, 360f);
                        _faceOyDp = Math.Clamp(_faceOyDp + dyDp, -360f, 220f);
                        break;
                    case PadGroup.L:
                        _lOxDp = Math.Clamp(_lOxDp + dxDp, -360f, 360f);
                        _lOyDp = Math.Clamp(_lOyDp + dyDp, -240f, 360f);
                        break;
                    case PadGroup.R:
                        _rOxDp = Math.Clamp(_rOxDp + dxDp, -360f, 360f);
                        _rOyDp = Math.Clamp(_rOyDp + dyDp, -240f, 360f);
                        break;
                    case PadGroup.Pill:
                        _pillOxDp = Math.Clamp(_pillOxDp + dxDp, -320f, 320f);
                        _pillOyDp = Math.Clamp(_pillOyDp + dyDp, -360f, 220f);
                        break;
                    case PadGroup.Menu:
                        _menuOxDp = Math.Clamp(_menuOxDp + dxDp, -420f, 420f);
                        _menuOyDp = Math.Clamp(_menuOyDp + dyDp, -240f, 420f);
                        break;
                }

                Invalidate();
                return true;
            }
            case MotionEventActions.Up:
            case MotionEventActions.PointerUp:
            case MotionEventActions.Cancel:
            {
                if (pointerId == _dragPointer || e.ActionMasked == MotionEventActions.Cancel)
                {
                    _dragPointer = -1;
                    _dragging = PadGroup.None;
                    Invalidate();
                }
                return true;
            }
        }

        return true;
    }

    private PadGroup HitDragGroup(float x, float y, PadGeometry g)
    {
        float pad = 12f * _density;
        if (Near(x, y, g.MenuCx, g.MenuCy, g.MenuR + pad))
            return PadGroup.Menu;
        if (g.ShowStick && Near(x, y, g.StickCx, g.StickCy, g.StickR * 1.18f))
            return PadGroup.Dpad;
        if (g.ShowFace && InRect(x, y, g.FaceCx, g.FaceCy, (g.FaceSpread + g.FaceBtnR) * 2f + pad, (g.FaceSpread + g.FaceBtnR) * 2f + pad))
            return PadGroup.Face;
        if (InRect(x, y, g.ShoulderLcx, g.ShoulderLcy, g.ShoulderLW + pad * 2f, g.ShoulderLH + pad * 2f))
            return PadGroup.L;
        if (InRect(x, y, g.ShoulderRcx, g.ShoulderRcy, g.ShoulderRW + pad * 2f, g.ShoulderRH + pad * 2f))
            return PadGroup.R;
        float pillCx = (g.SelectCx + g.StartCx) * 0.5f;
        float pillTotalW = (g.StartCx - g.SelectCx) + g.PillW + pad * 2f;
        if (InRect(x, y, pillCx, g.PillCy, pillTotalW, g.PillH + pad * 2f))
            return PadGroup.Pill;
        return PadGroup.None;
    }

    private Buttons HitButton(float x, float y, PadGeometry g)
    {
        if (!g.ShowShoulders)
        {
            return Buttons.None;
        }

        if (g.ShowFace)
        {
            // Slightly generous hit radii (1.12x) reduce missed taps during combat.
            float hitR = g.FaceBtnR * 1.12f;
            if (Near(x, y, g.FaceCx + g.FaceSpread, g.FaceCy, hitR)) return Buttons.A;
            if (Near(x, y, g.FaceCx, g.FaceCy + g.FaceSpread, hitR)) return Buttons.B;
            if (Near(x, y, g.FaceCx - g.FaceSpread, g.FaceCy, hitR)) return Buttons.Y;
            if (Near(x, y, g.FaceCx, g.FaceCy - g.FaceSpread, hitR)) return Buttons.X;
        }

        float pad = 8f * _density;
        if (InRect(x, y, g.ShoulderLcx, g.ShoulderLcy, g.ShoulderLW + pad, g.ShoulderLH + pad)) return Buttons.L;
        if (InRect(x, y, g.ShoulderRcx, g.ShoulderRcy, g.ShoulderRW + pad, g.ShoulderRH + pad)) return Buttons.R;
        if (InRect(x, y, g.SelectCx, g.PillCy, g.PillW + pad, g.PillH + pad)) return Buttons.Select;
        if (InRect(x, y, g.StartCx, g.PillCy, g.PillW + pad, g.PillH + pad)) return Buttons.Start;
        return Buttons.None;
    }

    private static bool Near(float x, float y, float cx, float cy, float r)
    {
        float dx = x - cx;
        float dy = y - cy;
        return dx * dx + dy * dy <= r * r;
    }

    private static bool InRect(float x, float y, float cx, float cy, float w, float h)
    {
        return MathF.Abs(x - cx) <= w * 0.5f && MathF.Abs(y - cy) <= h * 0.5f;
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
