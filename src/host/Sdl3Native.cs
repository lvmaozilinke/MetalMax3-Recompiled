using System.Runtime.InteropServices;

namespace MetalMax3;

internal static unsafe class Sdl3Native
{
    public const ushort SDL_KMOD_CTRL = 0x00C0;
    public const uint SDL_INIT_AUDIO = 0x00000010u;
    public const uint SDL_INIT_VIDEO = 0x00000020u;
    public const uint SDL_INIT_GAMEPAD = 0x00002000u;

    public const ulong SDL_WINDOW_FULLSCREEN = 0x0000000000000001UL;
    public const ulong SDL_WINDOW_RESIZABLE = 0x0000000000000020UL;
    public const ulong SDL_WINDOW_HIGH_PIXEL_DENSITY = 0x0000000000002000UL;
    public const ulong SDL_WINDOW_VULKAN = 0x0000000010000000UL;

    public const uint SDL_EVENT_QUIT = 0x100u;
    public const uint SDL_EVENT_WINDOW_FOCUS_GAINED = 0x20Cu;
    public const uint SDL_EVENT_WINDOW_FOCUS_LOST = 0x20Du;
    public const uint SDL_EVENT_WINDOW_PIXEL_SIZE_CHANGED = 0x206u;
    public const uint SDL_EVENT_KEY_DOWN = 0x300u;
    public const uint SDL_EVENT_KEY_UP = 0x301u;
    public const uint SDL_EVENT_MOUSE_MOTION = 0x400u;
    public const uint SDL_EVENT_MOUSE_BUTTON_DOWN = 0x401u;
    public const uint SDL_EVENT_MOUSE_BUTTON_UP = 0x402u;
    public const uint SDL_EVENT_DROP_FILE = 0x1000u;

    public const uint SDL_AUDIO_S16 = 0x8010u;
    public const uint SDL_AUDIO_DEVICE_DEFAULT_PLAYBACK = 0xFFFFFFFFu;

    // Key Scancodes
    public const int SDL_SCANCODE_A = 4;
    public const int SDL_SCANCODE_D = 7;
    public const int SDL_SCANCODE_E = 8;
    public const int SDL_SCANCODE_I = 12;
    public const int SDL_SCANCODE_J = 13;
    public const int SDL_SCANCODE_K = 14;
    public const int SDL_SCANCODE_Q = 20;
    public const int SDL_SCANCODE_S = 22;
    public const int SDL_SCANCODE_U = 24;
    public const int SDL_SCANCODE_W = 26;
    public const int SDL_SCANCODE_1 = 30;
    public const int SDL_SCANCODE_2 = 31;
    public const int SDL_SCANCODE_F1 = 58;
    public const int SDL_SCANCODE_F2 = 59;
    public const int SDL_SCANCODE_F3 = 60;
    public const int SDL_SCANCODE_F4 = 61;
    public const int SDL_SCANCODE_F5 = 62;
    public const int SDL_SCANCODE_F6 = 63;
    public const int SDL_SCANCODE_F7 = 64;
    public const int SDL_SCANCODE_F8 = 65;
    public const int SDL_SCANCODE_F11 = 68;
    public const int SDL_SCANCODE_TAB = 43;

    public const int SDL_WINDOWPOS_CENTERED = 0x2FFF0000;

    [StructLayout(LayoutKind.Sequential)]
    public struct SDL_Rect
    {
        public int X;
        public int Y;
        public int W;
        public int H;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SDL_AudioSpec
    {
        public uint Format;
        public int Channels;
        public int Freq;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SDL_DialogFileFilter
    {
        public byte* Name;
        public byte* Pattern;
    }

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_SetHint([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_Init(uint flags);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern void SDL_Quit();

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern byte* SDL_GetError();

    public static string GetErrorString() => Marshal.PtrToStringUTF8((nint)SDL_GetError()) ?? "SDL error";

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern nint SDL_CreateWindow([MarshalAs(UnmanagedType.LPUTF8Str)] string title, int w, int h, ulong flags);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_SetClipboardText([MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern nint SDL_GetClipboardText();

    public static string GetClipboardText()
    {
        nint text = SDL_GetClipboardText();
        if (text == 0)
        {
            return "";
        }
        try
        {
            return Marshal.PtrToStringUTF8(text) ?? "";
        }
        finally
        {
            SDL_free((void*)text);
        }
    }

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern void SDL_DestroyWindow(nint window);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_SetWindowTitle(nint window, [MarshalAs(UnmanagedType.LPUTF8Str)] string title);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_SetWindowSize(nint window, int w, int h);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_SetWindowPosition(nint window, int x, int y);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern uint SDL_GetPrimaryDisplay();

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern float SDL_GetDisplayContentScale(uint displayID);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_GetDisplayUsableBounds(uint displayID, out SDL_Rect rect);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern float SDL_GetWindowDisplayScale(nint window);

    /// <summary>SDL3 的 <c>SDL_DisplayMode</c>(仅用于读取刷新率,字段布局必须与 SDL3.2 头文件一致)。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SDL_DisplayMode
    {
        public uint DisplayID;
        public uint Format;
        public int W;
        public int H;
        public float PixelDensity;
        public float RefreshRate;
        public int RefreshRateNumerator;
        public int RefreshRateDenominator;
        public nint Internal;
    }

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern uint SDL_GetDisplayForWindow(nint window);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern nint SDL_GetCurrentDisplayMode(uint displayID);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_SetWindowFullscreen(nint window, [MarshalAs(UnmanagedType.U1)] bool fullscreen);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_GetWindowSizeInPixels(nint window, out int w, out int h);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_GetWindowSize(nint window, out int w, out int h);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern byte** SDL_Vulkan_GetInstanceExtensions(out uint count);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_Vulkan_CreateSurface(nint window, nint instance, nint allocator, out ulong surface);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_PollEvent(byte* ev);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern byte* SDL_GetKeyboardState(out int numkeys);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern uint* SDL_GetGamepads(out int count);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern nint SDL_GetGamepadFromID(uint instanceId);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern nint SDL_OpenGamepad(uint instanceId);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_GetGamepadButton(nint gamepad, int button);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern short SDL_GetGamepadAxis(nint gamepad, int axis);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern void SDL_free(void* mem);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern nint SDL_OpenAudioDeviceStream(uint devid, SDL_AudioSpec* spec, nint callback, nint userdata);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_ResumeAudioStreamDevice(nint stream);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_PutAudioStreamData(nint stream, void* buf, int len);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SDL_GetAudioStreamQueued(nint stream);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern void SDL_DestroyAudioStream(nint stream);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern void SDL_ShowOpenFileDialog(
        delegate* unmanaged[Cdecl]<nint, byte**, int, void> callback,
        nint userdata,
        nint window,
        SDL_DialogFileFilter* filters,
        int nfilters,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? defaultLocation,
        [MarshalAs(UnmanagedType.U1)] bool allowMany);

    [DllImport("SDL3", CallingConvention = CallingConvention.Cdecl)]
    public static extern void SDL_ShowSaveFileDialog(
        delegate* unmanaged[Cdecl]<nint, byte**, int, void> callback,
        nint userdata,
        nint window,
        SDL_DialogFileFilter* filters,
        int nfilters,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? defaultLocation);
}
