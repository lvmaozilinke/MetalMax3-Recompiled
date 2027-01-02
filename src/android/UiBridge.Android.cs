using System.Runtime.InteropServices;
using MetalMax3;

namespace MetalMax3.Android;

/// <summary>
/// Android-only entry points of the native UI layer (see src/ui/src/sdl_compat_android.cpp).
/// <para>
/// The RmlUi UI runs unchanged on Android: the native library is built with a minimal SDL3 surface whose "window" is
/// just the viewport numbers pushed through <see cref="SetViewport"/>, and whose input is synthesised here from the
/// managed Activity's touch events. Desktop keeps using the SDL window/event path in UiBridge.cs.
/// </para>
/// </summary>
internal static class UiBridgeAndroid
{
    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_android_set_viewport(
        int widthPx, int heightPx, float scale, int safeL, int safeT, int safeR, int safeB);

    /// <summary>phase: 0 = down, 1 = move, 2 = up, 3 = cancel. Returns true when the UI consumed the event.</summary>
    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_android_pointer(int phase, float x, float y);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_android_scroll(float dy);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_android_key(int scancode, [MarshalAs(UnmanagedType.U1)] bool down);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_android_gamepad_button(int button, int down);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_android_gamepad_axis(int axis, int value);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_android_set_gamepad_info(
        int connected, int sdlType, int vendor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern nint mm3_ui_android_window();

    /// <summary>
    /// True when a real UI document (menu bar / window / launcher) covers the game. Narrower than
    /// <c>mm3_ui_is_menu_open()</c>, which is always true because the Overlay document never hides.
    /// </summary>
    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_android_is_ui_open();

    /// <summary>Toggles the in-game menu bar (the desktop F1 behaviour). Returns true when the menu is now visible.</summary>
    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_android_toggle_menu();

    /// <summary>
    /// Closes whatever document currently covers the game (settings window, modal, menu bar). Returns true when
    /// something was closed. Synthesizing Escape does NOT work: the documents never listen for it.
    /// </summary>
    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_android_back();

    /// <summary>Shows/hides the RmlUi performance HUD (FPS + frame time).</summary>
    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_android_set_perf_overlay(int on);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_vk_invalidate_framebuffers();

    /// <summary>Dumps the element tree with absolute offsets/sizes (dp) to logcat for layout debugging.</summary>
    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_android_dump_layout();

    /// <summary>Returns 1 when RmlUi focused a text/number input and fills out buffers for a native EditText dialog.</summary>
    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern int mm3_ui_android_poll_text_input(
        out int seq, out int isNumber, out int maxLen, byte[] valueBuf, int valueBufLen);

    /// <summary>Commits or cancels the pending RmlUi text input session on the presenter thread.</summary>
    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_android_commit_text_input(
        int seq, int committed, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);
}
