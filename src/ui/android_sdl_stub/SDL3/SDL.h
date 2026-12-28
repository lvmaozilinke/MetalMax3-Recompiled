// Minimal SDL3 surface for the Android build of mm3_ui.
//
// The UI layer is written against SDL3 (windowing, input events, PNG loading). On Android there is no SDL window:
// the host is a managed .NET Activity that owns the ANativeWindow and feeds input itself. Rather than rewrite the
// ~100 SDL references across eleven C++ files, this header provides exactly the surface they use, implemented by
// sdl_compat_android.cpp (and stb_image for PNG). The values below match real SDL3 so behaviour and any persisted
// scancode settings stay compatible with the desktop build.
//
// This header is only on the include path for the Android NDK build (android/native/CMakeLists.txt).
#pragma once

#include <cstddef>
#include <cstdint>

// ---------------------------------------------------------------------------------------------- basic typedefs
using Uint8 = uint8_t;
using Uint16 = uint16_t;
using Uint32 = uint32_t;
using Uint64 = uint64_t;
using Sint8 = int8_t;
using Sint16 = int16_t;
using Sint32 = int32_t;
using Sint64 = int64_t;

// ---------------------------------------------------------------------------------------------- opaque handles
struct SDL_Window;
struct SDL_Gamepad;
struct SDL_IOStream;
using SDL_JoystickID = uint32_t;
using SDL_WindowID = uint32_t;
using SDL_Scancode = uint32_t;
using SDL_Keycode = uint32_t;
using SDL_Keymod = uint32_t;
using SDL_PixelFormat = uint32_t;

struct SDL_Rect {
    int x, y, w, h;
};

struct SDL_Surface {
    int w, h;
    int pitch;
    void* pixels;
    SDL_PixelFormat format;
};

// ---------------------------------------------------------------------------------------------- event types
enum : uint32_t {
    SDL_EVENT_KEY_DOWN = 0x300,
    SDL_EVENT_KEY_UP = 0x301,
    SDL_EVENT_TEXT_EDITING = 0x302,
    SDL_EVENT_TEXT_INPUT = 0x303,
    SDL_EVENT_MOUSE_MOTION = 0x400,
    SDL_EVENT_MOUSE_BUTTON_DOWN = 0x401,
    SDL_EVENT_MOUSE_BUTTON_UP = 0x402,
    SDL_EVENT_MOUSE_WHEEL = 0x403,
    SDL_EVENT_WINDOW_DISPLAY_SCALE_CHANGED = 0x212,
    SDL_EVENT_WINDOW_FOCUS_LOST = 0x20D,
    SDL_EVENT_WINDOW_MOUSE_LEAVE = 0x20A,
    SDL_EVENT_GAMEPAD_AXIS_MOTION = 0x650,
    SDL_EVENT_GAMEPAD_BUTTON_DOWN = 0x651,
    SDL_EVENT_GAMEPAD_BUTTON_UP = 0x652,
    SDL_EVENT_GAMEPAD_ADDED = 0x653,
    SDL_EVENT_GAMEPAD_REMOVED = 0x654,
    SDL_EVENT_GAMEPAD_REMAPPED = 0x655,
};

// ---------------------------------------------------------------------------------------------- scancodes
enum : uint32_t {
    SDL_SCANCODE_UNKNOWN = 0,
    SDL_SCANCODE_A = 4, SDL_SCANCODE_B = 5, SDL_SCANCODE_C = 6, SDL_SCANCODE_D = 7, SDL_SCANCODE_E = 8,
    SDL_SCANCODE_F = 9, SDL_SCANCODE_G = 10, SDL_SCANCODE_H = 11, SDL_SCANCODE_I = 12, SDL_SCANCODE_J = 13,
    SDL_SCANCODE_K = 14, SDL_SCANCODE_L = 15, SDL_SCANCODE_M = 16, SDL_SCANCODE_N = 17, SDL_SCANCODE_O = 18,
    SDL_SCANCODE_P = 19, SDL_SCANCODE_Q = 20, SDL_SCANCODE_R = 21, SDL_SCANCODE_S = 22, SDL_SCANCODE_T = 23,
    SDL_SCANCODE_U = 24, SDL_SCANCODE_V = 25, SDL_SCANCODE_W = 26, SDL_SCANCODE_X = 27, SDL_SCANCODE_Y = 28,
    SDL_SCANCODE_Z = 29,
    SDL_SCANCODE_1 = 30, SDL_SCANCODE_2 = 31, SDL_SCANCODE_3 = 32, SDL_SCANCODE_4 = 33, SDL_SCANCODE_5 = 34,
    SDL_SCANCODE_6 = 35, SDL_SCANCODE_7 = 36, SDL_SCANCODE_8 = 37, SDL_SCANCODE_9 = 38, SDL_SCANCODE_0 = 39,
    SDL_SCANCODE_RETURN = 40, SDL_SCANCODE_ESCAPE = 41, SDL_SCANCODE_BACKSPACE = 42, SDL_SCANCODE_TAB = 43,
    SDL_SCANCODE_SPACE = 44, SDL_SCANCODE_MINUS = 45, SDL_SCANCODE_EQUALS = 46,
    SDL_SCANCODE_LEFTBRACKET = 47, SDL_SCANCODE_RIGHTBRACKET = 48,
    SDL_SCANCODE_F1 = 58, SDL_SCANCODE_F2 = 59, SDL_SCANCODE_F3 = 60, SDL_SCANCODE_F4 = 61, SDL_SCANCODE_F5 = 62,
    SDL_SCANCODE_F6 = 63, SDL_SCANCODE_F7 = 64, SDL_SCANCODE_F8 = 65, SDL_SCANCODE_F9 = 66, SDL_SCANCODE_F10 = 67,
    SDL_SCANCODE_F11 = 68, SDL_SCANCODE_F12 = 69,
    SDL_SCANCODE_DELETE = 76,
    SDL_SCANCODE_INSERT = 73,
    SDL_SCANCODE_RIGHT = 79, SDL_SCANCODE_LEFT = 80, SDL_SCANCODE_DOWN = 81, SDL_SCANCODE_UP = 82,
    SDL_SCANCODE_HOME = 74, SDL_SCANCODE_END = 77, SDL_SCANCODE_PAGEUP = 75, SDL_SCANCODE_PAGEDOWN = 78,
    SDL_SCANCODE_KP_ENTER = 88,
    SDL_SCANCODE_LCTRL = 224, SDL_SCANCODE_LSHIFT = 225, SDL_SCANCODE_LALT = 226,
    SDL_SCANCODE_RCTRL = 228, SDL_SCANCODE_RSHIFT = 229, SDL_SCANCODE_RALT = 230,
};

enum : uint32_t {
    SDLK_UNKNOWN = 0,
    SDLK_F1 = 0x4000003A, SDLK_F2 = 0x4000003B, SDLK_F3 = 0x4000003C, SDLK_F4 = 0x4000003D,
    SDLK_F5 = 0x4000003E, SDLK_F6 = 0x4000003F, SDLK_F7 = 0x40000040, SDLK_F8 = 0x40000041,
    SDLK_F9 = 0x40000042, SDLK_F10 = 0x40000043, SDLK_F11 = 0x40000044, SDLK_F12 = 0x40000045,
};

enum : uint32_t {
    SDL_KMOD_NONE = 0,
    SDL_KMOD_LCTRL = 0x0040u,
    SDL_KMOD_RCTRL = 0x0080u,
    SDL_KMOD_CTRL = SDL_KMOD_LCTRL | SDL_KMOD_RCTRL,
};

// ---------------------------------------------------------------------------------------------- gamepad enums
enum SDL_GamepadType : int {
    SDL_GAMEPAD_TYPE_UNKNOWN = -1,
    SDL_GAMEPAD_TYPE_STANDARD = 0,
    SDL_GAMEPAD_TYPE_XBOX360 = 1,
    SDL_GAMEPAD_TYPE_XBOXONE = 2,
    SDL_GAMEPAD_TYPE_PS3 = 3,
    SDL_GAMEPAD_TYPE_PS4 = 4,
    SDL_GAMEPAD_TYPE_PS5 = 5,
    SDL_GAMEPAD_TYPE_NINTENDO_SWITCH_PRO = 6,
    SDL_GAMEPAD_TYPE_NINTENDO_SWITCH_JOYCON_LEFT = 7,
    SDL_GAMEPAD_TYPE_NINTENDO_SWITCH_JOYCON_RIGHT = 8,
    SDL_GAMEPAD_TYPE_NINTENDO_SWITCH_JOYCON_PAIR = 9,
};

enum SDL_GamepadButton : int {
    SDL_GAMEPAD_BUTTON_INVALID = -1,
    SDL_GAMEPAD_BUTTON_SOUTH = 0,
    SDL_GAMEPAD_BUTTON_EAST = 1,
    SDL_GAMEPAD_BUTTON_WEST = 2,
    SDL_GAMEPAD_BUTTON_NORTH = 3,
    SDL_GAMEPAD_BUTTON_BACK = 4,
    SDL_GAMEPAD_BUTTON_GUIDE = 5,
    SDL_GAMEPAD_BUTTON_START = 6,
    SDL_GAMEPAD_BUTTON_LEFT_STICK = 7,
    SDL_GAMEPAD_BUTTON_RIGHT_STICK = 8,
    SDL_GAMEPAD_BUTTON_LEFT_SHOULDER = 9,
    SDL_GAMEPAD_BUTTON_RIGHT_SHOULDER = 10,
    SDL_GAMEPAD_BUTTON_DPAD_UP = 11,
    SDL_GAMEPAD_BUTTON_DPAD_DOWN = 12,
    SDL_GAMEPAD_BUTTON_DPAD_LEFT = 13,
    SDL_GAMEPAD_BUTTON_DPAD_RIGHT = 14,
    SDL_GAMEPAD_BUTTON_COUNT = 21,
};

enum SDL_GamepadAxis : int {
    SDL_GAMEPAD_AXIS_INVALID = -1,
    SDL_GAMEPAD_AXIS_LEFTX = 0,
    SDL_GAMEPAD_AXIS_LEFTY = 1,
    SDL_GAMEPAD_AXIS_RIGHTX = 2,
    SDL_GAMEPAD_AXIS_RIGHTY = 3,
    SDL_GAMEPAD_AXIS_LEFT_TRIGGER = 4,
    SDL_GAMEPAD_AXIS_RIGHT_TRIGGER = 5,
    SDL_GAMEPAD_AXIS_COUNT = 6,
};

enum : uint32_t {
    SDL_PIXELFORMAT_RGBA32 = 0x16462004u,
};

// ---------------------------------------------------------------------------------------------- event structures
struct SDL_Keysym {
    SDL_Scancode scancode;
    SDL_Keycode sym;
    SDL_Keymod mod;
};

struct SDL_KeyboardEvent {
    uint32_t type;
    uint32_t reserved;
    int32_t windowID;
    bool repeat;
    SDL_Keysym keysym;
    SDL_Keycode key;
    SDL_Scancode scancode;
    SDL_Keymod mod;
};

struct SDL_MouseMotionEvent {
    uint32_t type;
    uint32_t reserved;
    int32_t windowID;
    uint32_t which;
    uint32_t state;
    float x, y;
    float xrel, yrel;
};

struct SDL_MouseButtonEvent {
    uint32_t type;
    uint32_t reserved;
    int32_t windowID;
    uint32_t which;
    uint8_t button;
    bool down;
    uint8_t clicks;
    float x, y;
};

struct SDL_MouseWheelEvent {
    uint32_t type;
    uint32_t reserved;
    int32_t windowID;
    uint32_t which;
    float x, y;
};

struct SDL_GamepadButtonEvent {
    uint32_t type;
    uint32_t reserved;
    SDL_JoystickID which;
    uint8_t button;
    bool down;
};

struct SDL_GamepadAxisEvent {
    uint32_t type;
    uint32_t reserved;
    SDL_JoystickID which;
    uint8_t axis;
    int16_t value;
};

struct SDL_GamepadDeviceEvent {
    uint32_t type;
    uint32_t reserved;
    SDL_JoystickID which;
};

union SDL_Event {
    uint32_t type;
    SDL_KeyboardEvent key;
    SDL_MouseMotionEvent motion;
    SDL_MouseButtonEvent button;
    SDL_MouseWheelEvent wheel;
    SDL_GamepadButtonEvent gbutton;
    SDL_GamepadAxisEvent gaxis;
    SDL_GamepadDeviceEvent gdevice;
};

// ---------------------------------------------------------------------------------------------- functions
// Provided by sdl_compat_android.cpp. Signatures follow SDL3 so the shared UI sources compile unchanged.
uint64_t SDL_GetTicks();
uint64_t SDL_GetTicksNS();
bool SDL_GetWindowSizeInPixels(SDL_Window* window, int* w, int* h);
float SDL_GetWindowDisplayScale(SDL_Window* window);
bool SDL_GetWindowSafeArea(SDL_Window* window, SDL_Rect* rect);
uint32_t SDL_GetMouseState(float* x, float* y);
// Android has no clipboard bridge in this port yet: the implementation returns nullptr, which the shared UI
// code already treats as "nothing to paste" (see WanWindow::do_join_from_clipboard).
char* SDL_GetClipboardText();

SDL_JoystickID* SDL_GetGamepads(int* count);
SDL_Gamepad* SDL_OpenGamepad(SDL_JoystickID instance_id);
SDL_Gamepad* SDL_GetGamepadFromID(SDL_JoystickID instance_id);
const char* SDL_GetGamepadName(SDL_Gamepad* gamepad);
SDL_GamepadType SDL_GetGamepadType(SDL_Gamepad* gamepad);
SDL_GamepadType SDL_GetGamepadTypeForID(SDL_JoystickID instance_id);
Uint16 SDL_GetGamepadVendorForID(SDL_JoystickID instance_id);
const char* SDL_GetGamepadNameForID(SDL_JoystickID instance_id);
const char* SDL_GetError();
const char* SDL_GetBasePath();
const char* SDL_getenv(const char* name);
SDL_Window* SDL_GetKeyboardFocus();
SDL_Window* SDL_GetWindowFromID(SDL_WindowID id);
SDL_WindowID SDL_GetWindowID(SDL_Window* window);
bool SDL_TextInputActive(SDL_Window* window);
bool SDL_StartTextInput(SDL_Window* window);
bool SDL_StopTextInput(SDL_Window* window);
void SDL_Log(const char* fmt, ...);
const char* SDL_GetGamepadStringForButton(SDL_GamepadButton button);
const char* SDL_GetGamepadStringForAxis(SDL_GamepadAxis axis);
SDL_Keycode SDL_GetKeyFromScancode(SDL_Scancode scancode, SDL_Keymod modstate, bool key_event);
const char* SDL_GetKeyName(SDL_Keycode key);
const char* SDL_GetScancodeName(SDL_Scancode scancode);

SDL_IOStream* SDL_IOFromConstMem(const void* data, size_t size);
SDL_Surface* SDL_LoadPNG_IO(SDL_IOStream* io, bool closeio);
SDL_Surface* SDL_ConvertSurface(SDL_Surface* surface, SDL_PixelFormat format);
void SDL_DestroySurface(SDL_Surface* surface);
void SDL_free(void* mem);
