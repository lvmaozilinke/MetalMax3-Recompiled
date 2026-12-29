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

    // SDL_GamepadButton values (must match src/ui/android_sdl_stub/SDL3/SDL.h).
    private const int SdlBtnSouth = 0;
    private const int SdlBtnEast = 1;
    private const int SdlBtnWest = 2;
    private const int SdlBtnNorth = 3;
    private const int SdlBtnBack = 4;
    private const int SdlBtnGuide = 5;
    private const int SdlBtnStart = 6;
    private const int SdlBtnLeftStick = 7;
    private const int SdlBtnRightStick = 8;
    private const int SdlBtnLeftShoulder = 9;
    private const int SdlBtnRightShoulder = 10;
    private const int SdlBtnDpadUp = 11;
    private const int SdlBtnDpadDown = 12;
    private const int SdlBtnDpadLeft = 13;
    private const int SdlBtnDpadRight = 14;

    // SDL_GamepadAxis values (must match src/ui/android_sdl_stub/SDL3/SDL.h).
    private const int SdlAxisLeftX = 0;
    private const int SdlAxisLeftY = 1;
    private const int SdlAxisRightX = 2;
    private const int SdlAxisRightY = 3;
    private const int SdlAxisLeftTrigger = 4;
    private const int SdlAxisRightTrigger = 5;

    private static readonly object Gate = new();
    private static int _buttonsDown;      // Android Keycode bitmask (low 5 bits; 96..110 and 19..22 do not collide)
    private static float _leftX;
    private static float _leftY;
    private static float _rightX;
    private static float _rightY;
    private static float _rightTrigger;
    private static float _leftTrigger;
    private static bool _l2KeyDown;
    private static bool _r2KeyDown;
    private static int _hatX;
    private static int _hatY;
    private static bool _chordHeld;
    private static int _lastDeviceId = -1;

    /// <summary>True while a gamepad/keyboard has produced input recently; used to hide the virtual pad.</summary>
    public static volatile bool LastInputWasPhysical;

    /// <summary>True while the sidebar drawer, RmlUi overlay, or pad editor owns input so buttons do not leak into the game.</summary>
    public static volatile bool SuppressGameInput;

    private static long _suppressUntilMs;

    /// <summary>Clears any held gamepad state and suppresses game input for <paramref name="ms"/> milliseconds.</summary>
    public static void ClearStateAndSuppress(int ms = 250)
    {
        lock (Gate)
        {
            _buttonsDown = 0;
            _leftX = 0f;
            _leftY = 0f;
            _rightX = 0f;
            _rightY = 0f;
            _hatX = 0;
            _hatY = 0;
            _leftTrigger = 0f;
            _rightTrigger = 0f;
            _l2KeyDown = false;
            _r2KeyDown = false;
        }
        Volatile.Write(ref _suppressUntilMs, Environment.TickCount64 + ms);
    }

    /// <summary>
    /// When false (default), uses PC/NDS positional layout (East=A confirm, South=B cancel, North=X, West=Y).
    /// When true, swaps A/B and X/Y so South=A confirm, East=B cancel, West=X, North=Y.
    /// </summary>
    public static volatile bool SwapAbXy;

    public static bool HasGamepad { get; private set; }

    // SDL_GamepadType values (must match src/ui/android_sdl_stub/SDL3/SDL.h).
    private const int SdlTypeStandard = 0;
    private const int SdlTypeXboxOne = 2;
    private const int SdlTypePs4 = 4;
    private const int SdlTypePs5 = 5;
    private const int SdlTypeSwitchPro = 6;

    /// <summary>Human-readable trigger chord label matching the active controller style (LT+RT / ZL+ZR / L2+R2).</summary>
    public static string TriggerChordLabel { get; private set; } = "L2+R2";

    private static int _sdlPadType = SdlTypeStandard;
    private static int _padVendor;
    private static string _padName = "";

    public static void SyncGamepadInfoToUi()
    {
        if (HasGamepad)
        {
            AndroidUi.SetGamepadInfo(true, _sdlPadType, _padVendor, _padName);
        }
    }

    private static void UpdateControllerLabel(int deviceId)
    {
        if (deviceId <= 0 || deviceId == _lastDeviceId)
        {
            return;
        }

        _lastDeviceId = deviceId;
        try
        {
            var dev = InputDevice.GetDevice(deviceId);
            if (dev is null)
            {
                return;
            }

            int vid = dev.VendorId;
            string rawName = dev.Name ?? "";
            string name = rawName.ToLowerInvariant();
            if (vid == 0x045E || name.Contains("xbox"))
            {
                TriggerChordLabel = "LT+RT";
                _sdlPadType = SdlTypeXboxOne;
            }
            else if (vid == 0x057E || name.Contains("nintendo") || name.Contains("switch") || name.Contains("joy-con"))
            {
                TriggerChordLabel = "ZL+ZR";
                _sdlPadType = SdlTypeSwitchPro;
            }
            else if (vid == 0x054C || name.Contains("dualsense") || name.Contains("dualshock") || name.Contains("playstation"))
            {
                TriggerChordLabel = "L2+R2";
                _sdlPadType = name.Contains("dualsense") || name.Contains("ps5") ? SdlTypePs5 : SdlTypePs4;
            }
            else
            {
                TriggerChordLabel = "L2+R2";
                _sdlPadType = SdlTypeStandard;
            }

            _padVendor = vid;
            _padName = rawName;
            AndroidUi.SetGamepadInfo(true, _sdlPadType, _padVendor, _padName);
            AndroidLog.Info($"gamepad: device='{rawName}' vid=0x{vid:X4} type={_sdlPadType} chord={TriggerChordLabel}");
        }
        catch
        {
        }
    }

    /// <summary>Raised when L2+R2 (ZL+ZR) transitions from released to held.</summary>
    public static event Action? SettingsChordDown;

    /// <summary>Raised when L2+R2 (ZL+ZR) transitions from held to released.</summary>
    public static event Action? SettingsChordUp;

    /// <summary>Raised when physical gamepad input becomes active (transitioning from touch/idle).</summary>
    public static event Action? GamepadActivated;

    /// <summary>
    /// Handles a physical gamepad key event. Returns true if it was a gamepad key.
    /// When <paramref name="forwardToUi"/> is true, the event is also forwarded to RmlUi.
    /// </summary>
    public static bool OnKeyEvent(KeyEvent e, bool down, bool forwardToUi = false)
    {
        int code = (int)e.KeyCode;
        if (!IsGamepadKey(code))
        {
            return false;
        }

        bool wasPhysical = LastInputWasPhysical;
        HasGamepad = true;
        LastInputWasPhysical = true;
        UpdateControllerLabel(e.DeviceId);
        if (!wasPhysical)
        {
            GamepadActivated?.Invoke();
        }

        bool chordDown = false;
        bool chordUp = false;
        lock (Gate)
        {
            if (down) _buttonsDown |= 1 << (code & 31);
            else _buttonsDown &= ~(1 << (code & 31));

            if (e.KeyCode == Keycode.ButtonL2) _l2KeyDown = down;
            if (e.KeyCode == Keycode.ButtonR2) _r2KeyDown = down;

            UpdateChordLocked(out chordDown, out chordUp);
        }

        if (chordDown) SettingsChordDown?.Invoke();
        if (chordUp) SettingsChordUp?.Invoke();

        if (forwardToUi && e.RepeatCount == 0 && !chordDown && !chordUp)
        {
            ForwardKeyToUi(e.KeyCode, down);
        }

        return true;
    }

    public static void OnMotionEvent(MotionEvent e, bool forwardToUi = false)
    {
        var source = e.Source;
        if ((source & InputSourceType.Joystick) != InputSourceType.Joystick &&
            (source & InputSourceType.Gamepad) != InputSourceType.Gamepad)
        {
            return;
        }

        float lx = e.GetAxisValue(Axis.X);
        float ly = e.GetAxisValue(Axis.Y);
        float rx = e.GetAxisValue(Axis.Z);
        float ry = e.GetAxisValue(Axis.Rz);
        int hatX = (int)MathF.Round(e.GetAxisValue(Axis.HatX));
        int hatY = (int)MathF.Round(e.GetAxisValue(Axis.HatY));
        float rt = MathF.Max(e.GetAxisValue(Axis.Rtrigger), e.GetAxisValue(Axis.Gas));
        float lt = MathF.Max(e.GetAxisValue(Axis.Ltrigger), e.GetAxisValue(Axis.Brake));

        int prevHatX, prevHatY;
        bool chordDown = false;
        bool chordUp = false;
        lock (Gate)
        {
            prevHatX = _hatX;
            prevHatY = _hatY;
            _leftX = lx;
            _leftY = ly;
            _rightX = rx;
            _rightY = ry;
            _hatX = hatX;
            _hatY = hatY;
            _rightTrigger = rt;
            _leftTrigger = lt;
            UpdateChordLocked(out chordDown, out chordUp);
        }

        if (MathF.Abs(lx) > StickDeadzone || MathF.Abs(ly) > StickDeadzone ||
            MathF.Abs(rx) > StickDeadzone || MathF.Abs(ry) > StickDeadzone ||
            hatX != 0 || hatY != 0 || rt > 0.5f || lt > 0.5f)
        {
            bool wasPhysical = LastInputWasPhysical;
            HasGamepad = true;
            LastInputWasPhysical = true;
            UpdateControllerLabel(e.DeviceId);
            if (!wasPhysical)
            {
                GamepadActivated?.Invoke();
            }
        }

        if (chordDown) SettingsChordDown?.Invoke();
        if (chordUp) SettingsChordUp?.Invoke();

        if (forwardToUi)
        {
            AndroidUi.GamepadAxis(SdlAxisLeftX, AxisToS16(lx));
            AndroidUi.GamepadAxis(SdlAxisLeftY, AxisToS16(ly));
            AndroidUi.GamepadAxis(SdlAxisRightX, AxisToS16(rx));
            AndroidUi.GamepadAxis(SdlAxisRightY, AxisToS16(ry));
            if (!chordDown && !chordUp)
            {
                AndroidUi.GamepadAxis(SdlAxisLeftTrigger, TriggerToS16(lt));
                AndroidUi.GamepadAxis(SdlAxisRightTrigger, TriggerToS16(rt));
            }
            if (hatX != prevHatX)
            {
                if (prevHatX < 0) AndroidUi.GamepadButton(SdlBtnDpadLeft, false);
                if (prevHatX > 0) AndroidUi.GamepadButton(SdlBtnDpadRight, false);
                if (hatX < 0) AndroidUi.GamepadButton(SdlBtnDpadLeft, true);
                if (hatX > 0) AndroidUi.GamepadButton(SdlBtnDpadRight, true);
            }
            if (hatY != prevHatY)
            {
                if (prevHatY < 0) AndroidUi.GamepadButton(SdlBtnDpadUp, false);
                if (prevHatY > 0) AndroidUi.GamepadButton(SdlBtnDpadDown, false);
                if (hatY < 0) AndroidUi.GamepadButton(SdlBtnDpadUp, true);
                if (hatY > 0) AndroidUi.GamepadButton(SdlBtnDpadDown, true);
            }
        }
    }

    private static void UpdateChordLocked(out bool chordDown, out bool chordUp)
    {
        bool l2 = _l2KeyDown || _leftTrigger > 0.5f;
        bool r2 = _r2KeyDown || _rightTrigger > 0.5f;
        bool now = l2 && r2;
        chordDown = now && !_chordHeld;
        chordUp = !now && _chordHeld;
        _chordHeld = now;
    }

    private static int AxisToS16(float value) => (int)Math.Clamp(MathF.Round(value * 32767f), -32768f, 32767f);
    private static int TriggerToS16(float value) => (int)Math.Clamp(MathF.Round(value * 32767f), 0f, 32767f);

    private static void ForwardKeyToUi(Keycode code, bool down)
    {
        bool swap = SwapAbXy;
        switch (code)
        {
            case Keycode.ButtonA: AndroidUi.GamepadButton(swap ? SdlBtnEast : SdlBtnSouth, down); break;
            case Keycode.ButtonB: AndroidUi.GamepadButton(swap ? SdlBtnSouth : SdlBtnEast, down); break;
            case Keycode.ButtonX: AndroidUi.GamepadButton(swap ? SdlBtnNorth : SdlBtnWest, down); break;
            case Keycode.ButtonY: AndroidUi.GamepadButton(swap ? SdlBtnWest : SdlBtnNorth, down); break;
            case Keycode.ButtonSelect: AndroidUi.GamepadButton(SdlBtnBack, down); break;
            case Keycode.ButtonStart: AndroidUi.GamepadButton(SdlBtnStart, down); break;
            case Keycode.ButtonMode: AndroidUi.GamepadButton(SdlBtnGuide, down); break;
            case Keycode.ButtonThumbl: AndroidUi.GamepadButton(SdlBtnLeftStick, down); break;
            case Keycode.ButtonThumbr: AndroidUi.GamepadButton(SdlBtnRightStick, down); break;
            case Keycode.ButtonL1: AndroidUi.GamepadButton(SdlBtnLeftShoulder, down); break;
            case Keycode.ButtonR1: AndroidUi.GamepadButton(SdlBtnRightShoulder, down); break;
            case Keycode.ButtonL2: AndroidUi.GamepadAxis(SdlAxisLeftTrigger, down ? 32767 : 0); break;
            case Keycode.ButtonR2: AndroidUi.GamepadAxis(SdlAxisRightTrigger, down ? 32767 : 0); break;
            case Keycode.DpadUp: AndroidUi.GamepadButton(SdlBtnDpadUp, down); break;
            case Keycode.DpadDown: AndroidUi.GamepadButton(SdlBtnDpadDown, down); break;
            case Keycode.DpadLeft: AndroidUi.GamepadButton(SdlBtnDpadLeft, down); break;
            case Keycode.DpadRight: AndroidUi.GamepadButton(SdlBtnDpadRight, down); break;
        }
    }

    /// <summary>Called once per frame from the render loop.</summary>
    public static Buttons Sample()
    {
        if (SuppressGameInput || Environment.TickCount64 < Volatile.Read(ref _suppressUntilMs))
        {
            return Buttons.None;
        }

        Buttons buttons = Buttons.None;
        float lx, ly, rt, lt;
        int hatX, hatY, down;
        bool l2Key, r2Key, chord;
        lock (Gate)
        {
            (lx, ly, rt, lt, hatX, hatY, down, l2Key, r2Key, chord) =
                (_leftX, _leftY, _rightTrigger, _leftTrigger, _hatX, _hatY, _buttonsDown, _l2KeyDown, _r2KeyDown, _chordHeld);
        }

        if (lx < -StickDeadzone || hatX < 0) buttons |= Buttons.Left;
        if (lx > StickDeadzone || hatX > 0) buttons |= Buttons.Right;
        if (ly < -StickDeadzone || hatY < 0) buttons |= Buttons.Up;
        if (ly > StickDeadzone || hatY > 0) buttons |= Buttons.Down;

        if (SwapAbXy)
        {
            buttons |= Map(down, Keycode.ButtonA, Buttons.A);
            buttons |= Map(down, Keycode.ButtonB, Buttons.B);
            buttons |= Map(down, Keycode.ButtonX, Buttons.X);
            buttons |= Map(down, Keycode.ButtonY, Buttons.Y);
        }
        else
        {
            // Align positional layout with PC input_defs.hpp & RmlUi prompts:
            // East (Android ButtonB / right) = NDS A (Confirm), South (Android ButtonA / bottom) = NDS B (Cancel),
            // North (Android ButtonY / top) = NDS X, West (Android ButtonX / left) = NDS Y.
            buttons |= Map(down, Keycode.ButtonB, Buttons.A);
            buttons |= Map(down, Keycode.ButtonA, Buttons.B);
            buttons |= Map(down, Keycode.ButtonY, Buttons.X);
            buttons |= Map(down, Keycode.ButtonX, Buttons.Y);
        }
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

        // Do not leak L/R into the game when the user is holding the L2+R2 (ZL+ZR) settings chord.
        if (!chord)
        {
            if (lt > 0.5f || l2Key) buttons |= Buttons.L;
            if (rt > 0.5f || r2Key) buttons |= Buttons.R;
        }
        return buttons;
    }

    private static Buttons Map(int down, Keycode code, Buttons target) =>
        (down & (1 << ((int)code & 31))) != 0 ? target : Buttons.None;

    private static bool IsGamepadKey(int code) => code is (>= 96 and <= 110) or (>= 19 and <= 22);
}
