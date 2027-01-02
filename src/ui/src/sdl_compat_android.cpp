// Android implementation of the minimal SDL3 surface declared in android_sdl_stub/.
//
// The managed Android host owns the window and input, so "window" here is just a bag of numbers pushed in through
// mm3_ui_android_set_viewport(). Input events are synthesised from the same API and handed to the existing UI event
// pipeline, which means the UI code itself stays identical to the desktop build.
//
// PNG decoding uses stb_image (public domain) because Android has no SDL_image; the only decoded asset is the
// prelaunch backdrop.
#define STB_IMAGE_IMPLEMENTATION
#include <stb_image.h>

#include "ui.hpp"
#include "host.hpp"

#include "RmlUi_Platform_SDL.h"
#include <RmlUi/Core/Elements/ElementFormControlInput.h>
#include <RmlUi/Core/Elements/ElementFormControlTextArea.h>

#include <SDL3/SDL.h>

#include <android/log.h>

#include <cstdlib>
#include <cstring>
#include <ctime>
#include <mutex>
#include <string>

namespace ui {
std::recursive_mutex& api_mutex();
}  // namespace ui

namespace {

struct WindowState {
    int widthPx = 1280;
    int heightPx = 720;
    float scale = 1.0f;
    SDL_Rect safe{0, 0, 0, 0};
    float mouseX = 0.0f;
    float mouseY = 0.0f;
    bool mouseDown = false;
};

WindowState gWindow;
SDL_Window* gToken = reinterpret_cast<SDL_Window*>(0x1);  // nobody dereferences it; it only has to be non-null

struct MemoryIO {
    const uint8_t* data;
    size_t size;
};

int64_t NowNs() {
    timespec ts{};
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return int64_t(ts.tv_sec) * 1000000000LL + ts.tv_nsec;
}

const char* ScancodeName(SDL_Scancode sc) {
    static char unknown[] = "";
    static const char* letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    static const char* digits = "1234567890";
    static char fbuf[2][4];
    if (sc >= SDL_SCANCODE_A && sc <= SDL_SCANCODE_A + 25) {
        static char table[26][2];
        for (int i = 0; i < 26; ++i) {
            table[i][0] = letters[i];
            table[i][1] = 0;
        }
        return table[sc - SDL_SCANCODE_A];
    }
    if (sc >= SDL_SCANCODE_1 && sc <= SDL_SCANCODE_0) {
        static char table[10][2];
        for (int i = 0; i < 10; ++i) {
            table[i][0] = digits[i];
            table[i][1] = 0;
        }
        return table[sc - SDL_SCANCODE_1];
    }
    if (sc >= SDL_SCANCODE_F1 && sc <= SDL_SCANCODE_F12) {
        static char table[12][4];
        for (int i = 0; i < 12; ++i) {
            table[i][0] = 'F';
            table[i][1] = char('1' + (i < 9 ? i : i + 1 - 10));
            table[i][2] = (i >= 9) ? char('0' + (i - 9)) : 0;
            if (i == 9) {
                table[i][1] = '1';
                table[i][2] = '0';
            }
            table[i][3] = 0;
        }
        return table[sc - SDL_SCANCODE_F1];
    }
    switch (sc) {
    case SDL_SCANCODE_RETURN: return "Return";
    case SDL_SCANCODE_ESCAPE: return "Escape";
    case SDL_SCANCODE_BACKSPACE: return "Backspace";
    case SDL_SCANCODE_TAB: return "Tab";
    case SDL_SCANCODE_SPACE: return "Space";
    case SDL_SCANCODE_DELETE: return "Delete";
    case SDL_SCANCODE_LEFT: return "Left";
    case SDL_SCANCODE_RIGHT: return "Right";
    case SDL_SCANCODE_UP: return "Up";
    case SDL_SCANCODE_DOWN: return "Down";
    default: return unknown;
    }
    (void)fbuf;
}

}  // namespace

struct PendingTextInput {
    bool pending = false;
    bool dialogOpen = false;
    int seq = 0;
    int isNumber = 0;
    int maxLen = 0;
    Rml::String value;
    Rml::ObserverPtr<Rml::Element> target;
};

static PendingTextInput gTextInput{};

// ------------------------------------------------------------------------------------- managed-host entry points
extern "C" {

// Called by AndroidHost whenever the surface size / DPI / safe area changes.
void mm3_ui_android_set_viewport(int width_px, int height_px, float scale, int safe_l, int safe_t, int safe_r,
                                 int safe_b) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    gWindow.widthPx = width_px > 0 ? width_px : gWindow.widthPx;
    gWindow.heightPx = height_px > 0 ? height_px : gWindow.heightPx;
    gWindow.scale = scale > 0.0f ? scale : 1.0f;
    // safe_l/t/r/b are insets; SDL_GetWindowSafeArea expects the usable content rect (x, y, w, h).
    const int safeW = std::max(0, gWindow.widthPx - std::max(0, safe_l) - std::max(0, safe_r));
    const int safeH = std::max(0, gWindow.heightPx - std::max(0, safe_t) - std::max(0, safe_b));
    gWindow.safe = SDL_Rect{std::max(0, safe_l), std::max(0, safe_t), safeW, safeH};
}

// phase: 0 down, 1 move, 2 up, 3 cancel
bool mm3_ui_android_pointer(int phase, float x, float y) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    SDL_Event ev{};
    if (phase == 1) {
        ev.type = SDL_EVENT_MOUSE_MOTION;
        ev.motion.x = x;
        ev.motion.y = y;
        ev.motion.state = gWindow.mouseDown ? 1u : 0u;
        gWindow.mouseX = x;
        gWindow.mouseY = y;
    } else if (phase == 2 || phase == 3) {
        ev.type = SDL_EVENT_MOUSE_BUTTON_UP;
        ev.button.button = 1;
        ev.button.down = false;
        ev.button.x = x;
        ev.button.y = y;
        gWindow.mouseDown = false;
        gWindow.mouseX = x;
        gWindow.mouseY = y;
    } else {
        // RmlUi hit-tests a button press against the last known mouse position, so a press must be preceded by a
        // move to the same point (SDL always delivers motion before a click). Without this the UI sees every tap at
        // (0,0) and nothing is ever clickable.
        SDL_Event move{};
        move.type = SDL_EVENT_MOUSE_MOTION;
        move.motion.x = x;
        move.motion.y = y;
        move.motion.state = 0u;
        gWindow.mouseX = x;
        gWindow.mouseY = y;
        ui::handle_event(move);

        ev.type = SDL_EVENT_MOUSE_BUTTON_DOWN;
        ev.button.button = 1;
        ev.button.down = true;
        ev.button.x = x;
        ev.button.y = y;
        gWindow.mouseDown = true;
    }
    return ui::handle_event(ev);
}

bool mm3_ui_android_scroll(float dy) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    SDL_Event ev{};
    ev.type = SDL_EVENT_MOUSE_WHEEL;
    ev.wheel.y = dy;
    return ui::handle_event(ev);
}

bool mm3_ui_android_key(int scancode, int down) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    SDL_Event ev{};
    ev.type = down ? SDL_EVENT_KEY_DOWN : SDL_EVENT_KEY_UP;
    ev.key.scancode = uint32_t(scancode);
    ev.key.key = uint32_t(scancode);
    ev.key.repeat = false;
    return ui::handle_event(ev);
}

int mm3_ui_android_poll_text_input(int* outSeq, int* outIsNumber, int* outMaxLen, char* outValue, int outValueCap) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    if (!gTextInput.pending) {
        return 0;
    }
    gTextInput.pending = false;
    if (outSeq) *outSeq = gTextInput.seq;
    if (outIsNumber) *outIsNumber = gTextInput.isNumber;
    if (outMaxLen) *outMaxLen = gTextInput.maxLen;
    if (outValue && outValueCap > 0) {
        std::strncpy(outValue, gTextInput.value.c_str(), size_t(outValueCap - 1));
        outValue[outValueCap - 1] = '\0';
    }
    return 1;
}

void mm3_ui_android_commit_text_input(int seq, int committed, const char* utf8Text) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    if (seq != gTextInput.seq) {
        return;
    }
    gTextInput.dialogOpen = false;
    Rml::Element* target = gTextInput.target.get();
    gTextInput.target.reset();
    auto* ctx = ui::host::context();
    if (!target || !ctx) {
        return;
    }

    if (committed) {
        const Rml::String value = utf8Text ? Rml::String(utf8Text) : Rml::String{};
        if (auto* input = rmlui_dynamic_cast<Rml::ElementFormControlInput*>(target)) {
            input->SetValue(value);
        } else if (auto* area = rmlui_dynamic_cast<Rml::ElementFormControlTextArea*>(target)) {
            area->SetValue(value);
        }
        target->DispatchEvent(Rml::EventId::Change, {{"value", Rml::Variant(value)}});
        // Send Return so BaseStringButton commits and closes editing cleanly.
        ctx->ProcessKeyDown(Rml::Input::KI_RETURN, 0);
        ctx->ProcessKeyUp(Rml::Input::KI_RETURN, 0);
    } else {
        ctx->ProcessKeyDown(Rml::Input::KI_ESCAPE, 0);
        ctx->ProcessKeyUp(Rml::Input::KI_ESCAPE, 0);
    }
}

bool mm3_ui_android_gamepad_button(int button, int down) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    SDL_Event ev{};
    ev.type = down ? SDL_EVENT_GAMEPAD_BUTTON_DOWN : SDL_EVENT_GAMEPAD_BUTTON_UP;
    ev.gbutton.which = 1;
    ev.gbutton.button = uint8_t(button);
    ev.gbutton.down = down != 0;
    return ui::handle_event(ev);
}

struct AndroidPadInfo {
    bool connected = false;
    int sdlType = SDL_GAMEPAD_TYPE_STANDARD;
    uint16_t vendor = 0;
    char name[96]{};
};

static AndroidPadInfo gPad{};

void mm3_ui_android_set_gamepad_info(int connected, int sdlType, int vendor, const char* name) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    bool prevConnected = gPad.connected;
    int prevType = gPad.sdlType;
    uint16_t prevVendor = gPad.vendor;
    gPad.connected = connected != 0;
    gPad.sdlType = sdlType;
    gPad.vendor = uint16_t(vendor);
    if (name && name[0]) {
        std::strncpy(gPad.name, name, sizeof(gPad.name) - 1);
        gPad.name[sizeof(gPad.name) - 1] = '\0';
    } else {
        gPad.name[0] = '\0';
    }
    if (gPad.connected != prevConnected || (gPad.connected && (gPad.sdlType != prevType || gPad.vendor != prevVendor))) {
        SDL_Event ev{};
        ev.type = gPad.connected
            ? (prevConnected ? SDL_EVENT_GAMEPAD_REMAPPED : SDL_EVENT_GAMEPAD_ADDED)
            : SDL_EVENT_GAMEPAD_REMOVED;
        ev.gdevice.which = 1;
        ui::handle_event(ev);
    }
}

bool mm3_ui_android_gamepad_axis(int axis, int value) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    if (value < -32768) value = -32768;
    if (value > 32767) value = 32767;
    SDL_Event ev{};
    ev.type = SDL_EVENT_GAMEPAD_AXIS_MOTION;
    ev.gaxis.which = 1;
    ev.gaxis.axis = uint8_t(axis);
    ev.gaxis.value = int16_t(value);
    return ui::handle_event(ev);
}

// The UI layer stores a window pointer for size/scale queries; on Android those come from set_viewport() above,
// so a non-null token is all that is required.
SDL_Window* mm3_ui_android_window() {
    return gToken;
}

}  // extern "C"

// ------------------------------------------------------------------------------------------------- SDL functions
uint64_t SDL_GetTicks() {
    return uint64_t(NowNs() / 1000000LL);
}

uint64_t SDL_GetTicksNS() {
    return uint64_t(NowNs());
}

bool SDL_GetWindowSizeInPixels(SDL_Window*, int* w, int* h) {
    if (w) *w = gWindow.widthPx;
    if (h) *h = gWindow.heightPx;
    return true;
}

float SDL_GetWindowDisplayScale(SDL_Window*) {
    return gWindow.scale;
}

bool SDL_GetWindowSafeArea(SDL_Window*, SDL_Rect* rect) {
    if (!rect) return false;
    if (gWindow.safe.w <= 0 || gWindow.safe.h <= 0) {
        *rect = SDL_Rect{0, 0, gWindow.widthPx, gWindow.heightPx};
    } else {
        *rect = gWindow.safe;
    }
    return true;
}

uint32_t SDL_GetMouseState(float* x, float* y) {
    if (x) *x = gWindow.mouseX;
    if (y) *y = gWindow.mouseY;
    return gWindow.mouseDown ? 1u : 0u;
}

SDL_JoystickID* SDL_GetGamepads(int* count) {
    if (!gPad.connected) {
        if (count) *count = 0;
        return nullptr;
    }
    auto* ids = static_cast<SDL_JoystickID*>(std::malloc(sizeof(SDL_JoystickID)));
    if (!ids) {
        if (count) *count = 0;
        return nullptr;
    }
    ids[0] = 1;
    if (count) *count = 1;
    return ids;
}

static SDL_Gamepad* const gFakeGamepad = reinterpret_cast<SDL_Gamepad*>(uintptr_t(0x2));

SDL_Gamepad* SDL_OpenGamepad(SDL_JoystickID id) {
    return (gPad.connected && id == 1) ? gFakeGamepad : nullptr;
}

SDL_Gamepad* SDL_GetGamepadFromID(SDL_JoystickID id) {
    return (gPad.connected && id == 1) ? gFakeGamepad : nullptr;
}

const char* SDL_GetGamepadName(SDL_Gamepad*) {
    return gPad.connected ? gPad.name : "";
}

SDL_GamepadType SDL_GetGamepadType(SDL_Gamepad*) {
    return gPad.connected ? SDL_GamepadType(gPad.sdlType) : SDL_GAMEPAD_TYPE_UNKNOWN;
}

const char* SDL_GetGamepadStringForButton(SDL_GamepadButton button) {
    switch (button) {
    case SDL_GAMEPAD_BUTTON_SOUTH: return "South";
    case SDL_GAMEPAD_BUTTON_EAST: return "East";
    case SDL_GAMEPAD_BUTTON_WEST: return "West";
    case SDL_GAMEPAD_BUTTON_NORTH: return "North";
    case SDL_GAMEPAD_BUTTON_BACK: return "Back";
    case SDL_GAMEPAD_BUTTON_START: return "Start";
    case SDL_GAMEPAD_BUTTON_LEFT_SHOULDER: return "L1";
    case SDL_GAMEPAD_BUTTON_RIGHT_SHOULDER: return "R1";
    case SDL_GAMEPAD_BUTTON_DPAD_UP: return "D-Up";
    case SDL_GAMEPAD_BUTTON_DPAD_DOWN: return "D-Down";
    case SDL_GAMEPAD_BUTTON_DPAD_LEFT: return "D-Left";
    case SDL_GAMEPAD_BUTTON_DPAD_RIGHT: return "D-Right";
    default: return "";
    }
}

const char* SDL_GetGamepadStringForAxis(SDL_GamepadAxis axis) {
    switch (axis) {
    case SDL_GAMEPAD_AXIS_LEFTX: return "LX";
    case SDL_GAMEPAD_AXIS_LEFTY: return "LY";
    case SDL_GAMEPAD_AXIS_RIGHTX: return "RX";
    case SDL_GAMEPAD_AXIS_RIGHTY: return "RY";
    case SDL_GAMEPAD_AXIS_LEFT_TRIGGER: return "LT";
    case SDL_GAMEPAD_AXIS_RIGHT_TRIGGER: return "RT";
    default: return "";
    }
}

SDL_Keycode SDL_GetKeyFromScancode(SDL_Scancode scancode, SDL_Keymod, bool) {
    // Our synthetic events use the scancode as the keycode; this is only used for display.
    return SDL_Keycode(scancode);
}

const char* SDL_GetKeyName(SDL_Keycode key) {
    return ScancodeName(SDL_Scancode(key & 0xFFu));
}

const char* SDL_GetScancodeName(SDL_Scancode scancode) {
    return ScancodeName(scancode);
}

SDL_IOStream* SDL_IOFromConstMem(const void* data, size_t size) {
    if (!data || size == 0) return nullptr;
    auto* io = static_cast<MemoryIO*>(std::malloc(sizeof(MemoryIO)));
    if (!io) return nullptr;
    io->data = static_cast<const uint8_t*>(data);
    io->size = size;
    return reinterpret_cast<SDL_IOStream*>(io);
}

SDL_Surface* SDL_LoadPNG_IO(SDL_IOStream* io, bool closeio) {
    auto* mem = reinterpret_cast<MemoryIO*>(io);
    if (!mem) return nullptr;

    int w = 0, h = 0, channels = 0;
    stbi_uc* pixels = stbi_load_from_memory(mem->data, int(mem->size), &w, &h, &channels, 4);
    if (closeio) std::free(mem);
    if (!pixels) {
        __android_log_print(ANDROID_LOG_ERROR, "mm3_ui", "stb_image failed to decode PNG");
        return nullptr;
    }

    auto* surface = static_cast<SDL_Surface*>(std::malloc(sizeof(SDL_Surface)));
    if (!surface) {
        stbi_image_free(pixels);
        return nullptr;
    }
    surface->w = w;
    surface->h = h;
    surface->pitch = w * 4;
    surface->pixels = pixels;
    surface->format = SDL_PIXELFORMAT_RGBA32;
    return surface;
}

SDL_Surface* SDL_ConvertSurface(SDL_Surface* surface, SDL_PixelFormat format) {
    if (!surface) return nullptr;
    if (surface->format == format) {
        // Hand back an independent copy: callers destroy the source surface first.
        auto* copy = static_cast<SDL_Surface*>(std::malloc(sizeof(SDL_Surface)));
        if (!copy) return nullptr;
        size_t bytes = size_t(surface->pitch) * size_t(surface->h);
        auto* pixels = static_cast<uint8_t*>(std::malloc(bytes));
        if (!pixels) {
            std::free(copy);
            return nullptr;
        }
        std::memcpy(pixels, surface->pixels, bytes);
        copy->w = surface->w;
        copy->h = surface->h;
        copy->pitch = surface->pitch;
        copy->pixels = pixels;
        copy->format = surface->format;
        return copy;
    }
    return nullptr;
}

void SDL_DestroySurface(SDL_Surface* surface) {
    if (!surface) return;
    stbi_image_free(surface->pixels);
    std::free(surface);
}

void SDL_free(void* mem) {
    std::free(mem);
}

char* SDL_GetClipboardText() {
    // No clipboard bridge on Android in this port (the WAN window's "join from clipboard" therefore finds nothing).
    // Returning nullptr is the documented SDL "no text" result and keeps the shared call site a no-op.
    return nullptr;
}

SDL_GamepadType SDL_GetGamepadTypeForID(SDL_JoystickID) {
    return gPad.connected ? SDL_GamepadType(gPad.sdlType) : SDL_GAMEPAD_TYPE_UNKNOWN;
}

Uint16 SDL_GetGamepadVendorForID(SDL_JoystickID) {
    return gPad.connected ? gPad.vendor : 0;
}

const char* SDL_GetGamepadNameForID(SDL_JoystickID) {
    return gPad.connected ? gPad.name : "";
}

const char* SDL_GetError() {
    return "";
}

const char* SDL_GetBasePath() {
    return nullptr;
}

const char* SDL_getenv(const char* name) {
    return name ? std::getenv(name) : nullptr;
}

SDL_Window* SDL_GetKeyboardFocus() { return nullptr; }
SDL_Window* SDL_GetWindowFromID(SDL_WindowID) { return nullptr; }
SDL_WindowID SDL_GetWindowID(SDL_Window*) { return 0; }
bool SDL_TextInputActive(SDL_Window*) { return false; }
bool SDL_StartTextInput(SDL_Window*) { return false; }
bool SDL_StopTextInput(SDL_Window*) { return false; }
void SDL_Log(const char*, ...) {}

// ------------------------------------------------------------------------------------------------- system interface
SystemInterface_SDL::SystemInterface_SDL(SDL_Window* window_) : window(window_) {}

SystemInterface_SDL::~SystemInterface_SDL() = default;

double SystemInterface_SDL::GetElapsedTime() {
    return double(NowNs()) / 1e9;
}

void SystemInterface_SDL::SetMouseCursor(const Rml::String&) {}

void SystemInterface_SDL::SetClipboardText(const Rml::String&) {}

void SystemInterface_SDL::GetClipboardText(Rml::String& text) {
    text.clear();
}

void SystemInterface_SDL::ActivateKeyboard(Rml::Vector2f, float) {
    auto* ctx = ui::host::context();
    if (!ctx) {
        return;
    }
    Rml::Element* focused = ctx->GetFocusElement();
    if (!focused) {
        return;
    }
    auto* input = rmlui_dynamic_cast<Rml::ElementFormControlInput*>(focused);
    auto* area = input ? nullptr : rmlui_dynamic_cast<Rml::ElementFormControlTextArea*>(focused);
    if (!input && !area) {
        return;
    }
    // Avoid spawning duplicate dialogs while one is already open for the same element.
    if (gTextInput.dialogOpen && gTextInput.target.get() == focused) {
        return;
    }

    gTextInput.seq++;
    gTextInput.pending = true;
    gTextInput.dialogOpen = true;
    gTextInput.target = focused->GetObserverPtr();
    if (input) {
        const Rml::String type = input->GetAttribute("type", Rml::String{});
        gTextInput.isNumber = (type == "number") ? 1 : 0;
        gTextInput.maxLen = input->GetAttribute("maxlength", 0);
        gTextInput.value = input->GetValue();
    } else {
        gTextInput.isNumber = 0;
        gTextInput.maxLen = area->GetAttribute("maxlength", 0);
        gTextInput.value = area->GetValue();
    }
}

void SystemInterface_SDL::DeactivateKeyboard() {}

// ------------------------------------------------------------------------------------------------- event plumbing
namespace RmlSDL {

Rml::Input::KeyIdentifier ConvertKey(int sdl_key) {
    // Accept either a raw scancode or an SDLK_ value (SDLK_Fn == 0x40000000 | scancode).
    int sc = (sdl_key & 0x40000000) ? (sdl_key & 0xFF) : sdl_key;
    if (sc >= SDL_SCANCODE_A && sc <= SDL_SCANCODE_A + 25) {
        return Rml::Input::KeyIdentifier(int(Rml::Input::KI_A) + (sc - SDL_SCANCODE_A));
    }
    if (sc >= SDL_SCANCODE_1 && sc <= SDL_SCANCODE_9) {
        return Rml::Input::KeyIdentifier(int(Rml::Input::KI_1) + (sc - SDL_SCANCODE_1));
    }
    if (sc == SDL_SCANCODE_0) return Rml::Input::KI_0;
    if (sc >= SDL_SCANCODE_F1 && sc <= SDL_SCANCODE_F12) {
        return Rml::Input::KeyIdentifier(int(Rml::Input::KI_F1) + (sc - SDL_SCANCODE_F1));
    }
    switch (sc) {
    case SDL_SCANCODE_RETURN: return Rml::Input::KI_RETURN;
    case SDL_SCANCODE_ESCAPE: return Rml::Input::KI_ESCAPE;
    case SDL_SCANCODE_BACKSPACE: return Rml::Input::KI_BACK;
    case SDL_SCANCODE_TAB: return Rml::Input::KI_TAB;
    case SDL_SCANCODE_SPACE: return Rml::Input::KI_SPACE;
    case SDL_SCANCODE_DELETE: return Rml::Input::KI_DELETE;
    case SDL_SCANCODE_LEFT: return Rml::Input::KI_LEFT;
    case SDL_SCANCODE_RIGHT: return Rml::Input::KI_RIGHT;
    case SDL_SCANCODE_UP: return Rml::Input::KI_UP;
    case SDL_SCANCODE_DOWN: return Rml::Input::KI_DOWN;
    case SDL_SCANCODE_HOME: return Rml::Input::KI_HOME;
    case SDL_SCANCODE_END: return Rml::Input::KI_END;
    case SDL_SCANCODE_PAGEUP: return Rml::Input::KI_PRIOR;
    case SDL_SCANCODE_PAGEDOWN: return Rml::Input::KI_NEXT;
    default: return Rml::Input::KI_UNKNOWN;
    }
}

int ConvertMouseButton(int sdl_mouse_button) {
    // SDL button 1 = left; RmlUi expects 0-based button indices with 0 = left.
    return sdl_mouse_button > 0 ? sdl_mouse_button - 1 : 0;
}

int GetKeyModifierState() {
    return 0;
}

bool InputEventHandler(Rml::Context* context, SDL_Window*, SDL_Event& ev) {
    if (!context) return true;
    switch (ev.type) {
    case SDL_EVENT_MOUSE_MOTION:
        return context->ProcessMouseMove(int(ev.motion.x), int(ev.motion.y), GetKeyModifierState());
    case SDL_EVENT_MOUSE_BUTTON_DOWN:
        return context->ProcessMouseButtonDown(ConvertMouseButton(ev.button.button), GetKeyModifierState());
    case SDL_EVENT_MOUSE_BUTTON_UP:
        return context->ProcessMouseButtonUp(ConvertMouseButton(ev.button.button), GetKeyModifierState());
    case SDL_EVENT_MOUSE_WHEEL:
        return context->ProcessMouseWheel(ev.wheel.y, GetKeyModifierState());
    case SDL_EVENT_KEY_DOWN:
        return context->ProcessKeyDown(ConvertKey(int(ev.key.scancode)), GetKeyModifierState());
    case SDL_EVENT_KEY_UP:
        return context->ProcessKeyUp(ConvertKey(int(ev.key.scancode)), GetKeyModifierState());
    default:
        return true;
    }
}

}  // namespace RmlSDL
