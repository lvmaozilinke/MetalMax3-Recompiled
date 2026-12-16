using Android.Views;
using NTRModern;

namespace MetalMax3.Android;

/// <summary>
/// Physical gamepad tracking (plan §8.4). Android has no axis polling API, so state is accumulated from the
/// Activity's <c>DispatchKeyEvent</c> / <c>DispatchGenericMotionEvent</c> callbacks and mapped to DS buttons
/// once per frame.
/// </summary>
internal static class AndroidGamepad
{
    private const float StickDeadzone = 0.45f;

    private static readonly object Gate = new();
    private static int _buttonsDown;      // Android Keycode bitmask
    private static float _leftX;
    private static float _leftY;
    private static float _rightTrigger;
    private static float _leftTrigger;
    private static int _hatX;
    private static int _hatY;

    /// <summary>True while a gamepad/keyboard has produced input recently; used to hide the virtual pad.</summary>
    public static volatile bool LastInputWasPhysical;

    public static bool HasGamepad { get; private set; }

    public static void OnKeyEvent(KeyEvent e, bool down)
    {
        int code = (int)e.KeyCode;
        if (!IsGamepadKey(code))
        {
            return;
        }

        HasGamepad = true;
        LastInputWasPhysical = true;
        lock (Gate)
        {
            if (down) _buttonsDown |= 1 << (code & 31);
            else _buttonsDown &= ~(1 << (code & 31));
        }
    }

    public static void OnMotionEvent(MotionEvent e)
    {
        var source = e.Source;
        if ((source & InputSourceType.Joystick) != InputSourceType.Joystick &&
            (source & InputSourceType.Gamepad) != InputSourceType.Gamepad)
        {
            return;
        }

        float lx = e.GetAxisValue(Axis.X);
        float ly = e.GetAxisValue(Axis.Y);
        int hatX = (int)MathF.Round(e.GetAxisValue(Axis.HatX));
        int hatY = (int)MathF.Round(e.GetAxisValue(Axis.HatY));
        float rt = e.GetAxisValue(Axis.Gas);
        float lt = e.GetAxisValue(Axis.Brake);

        lock (Gate)
        {
            _leftX = lx;
            _leftY = ly;
            _hatX = hatX;
            _hatY = hatY;
            _rightTrigger = rt;
            _leftTrigger = lt;
        }

        if (MathF.Abs(lx) > StickDeadzone || MathF.Abs(ly) > StickDeadzone ||
            hatX != 0 || hatY != 0 || rt > 0.5f || lt > 0.5f)
        {
            HasGamepad = true;
            LastInputWasPhysical = true;
        }
    }

    /// <summary>Called once per frame from the render loop.</summary>
    public static Buttons Sample()
    {
        Buttons buttons = Buttons.None;
        float lx, ly, rt, lt;
        int hatX, hatY, down;
        lock (Gate)
        {
            (lx, ly, rt, lt, hatX, hatY, down) = (_leftX, _leftY, _rightTrigger, _leftTrigger, _hatX, _hatY, _buttonsDown);
        }

        if (lx < -StickDeadzone || hatX < 0) buttons |= Buttons.Left;
        if (lx > StickDeadzone || hatX > 0) buttons |= Buttons.Right;
        if (ly < -StickDeadzone || hatY < 0) buttons |= Buttons.Up;
        if (ly > StickDeadzone || hatY > 0) buttons |= Buttons.Down;

        buttons |= Map(down, Keycode.ButtonA, Buttons.A);
        buttons |= Map(down, Keycode.ButtonB, Buttons.B);
        buttons |= Map(down, Keycode.ButtonX, Buttons.X);
        buttons |= Map(down, Keycode.ButtonY, Buttons.Y);
        buttons |= Map(down, Keycode.ButtonL1, Buttons.L);
        buttons |= Map(down, Keycode.ButtonR1, Buttons.R);
        buttons |= Map(down, Keycode.ButtonSelect, Buttons.Select);
        buttons |= Map(down, Keycode.ButtonStart, Buttons.Start);
        buttons |= Map(down, Keycode.ButtonThumbl, Buttons.L);
        buttons |= Map(down, Keycode.ButtonThumbr, Buttons.R);
        buttons |= Map(down, Keycode.DpadLeft, Buttons.Left);
        buttons |= Map(down, Keycode.DpadRight, Buttons.Right);
        buttons |= Map(down, Keycode.DpadUp, Buttons.Up);
        buttons |= Map(down, Keycode.DpadDown, Buttons.Down);

        if (lt > 0.5f) buttons |= Buttons.L;
        if (rt > 0.5f) buttons |= Buttons.R;
        return buttons;
    }

    private static Buttons Map(int down, Keycode code, Buttons target) =>
        (down & (1 << ((int)code & 31))) != 0 ? target : Buttons.None;

    private static bool IsGamepadKey(int code) => code is >= 96 and <= 110;
}
