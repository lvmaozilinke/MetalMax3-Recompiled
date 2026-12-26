#pragma once

#include "mm3_ui_api.h"
#include <SDL3/SDL.h>

#include <cstdint>
#include <string>

namespace input {

enum class Action {
    Up = MM3_CTRL_UP,
    Down = MM3_CTRL_DOWN,
    Left = MM3_CTRL_LEFT,
    Right = MM3_CTRL_RIGHT,
    A = MM3_CTRL_A,
    B = MM3_CTRL_B,
    X = MM3_CTRL_X,
    Y = MM3_CTRL_Y,
    L = MM3_CTRL_L,
    R = MM3_CTRL_R,
    Select = MM3_CTRL_SELECT,
    Start = MM3_CTRL_START,
    OpenMenu = MM3_CTRL_OPEN_MENU,
    Fullscreen = MM3_CTRL_FULLSCREEN,
    FastForward = MM3_CTRL_FAST_FORWARD,
    SlotSave = MM3_CTRL_SLOT_SAVE,
    SlotLoad = MM3_CTRL_SLOT_LOAD,
    SlotPrev = MM3_CTRL_SLOT_PREV,
    SlotNext = MM3_CTRL_SLOT_NEXT,
    OpenCheats = MM3_CTRL_OPEN_CHEATS,
    DeveloperTools = MM3_CTRL_DEV_TOOLS,
    Count = MM3_CTRL_COUNT
};
constexpr int kActionCount = int(Action::Count);

struct PadInput {
    enum class Kind : uint8_t { None = 0, Button = 1, Axis = 2 } kind = Kind::None;
    uint8_t index = 0;
    bool positive = true;
    bool operator==(const PadInput&) const = default;

    static PadInput button(SDL_GamepadButton b) { return {Kind::Button, uint8_t(b), true}; }
    static PadInput axis(SDL_GamepadAxis a, bool pos) { return {Kind::Axis, uint8_t(a), pos}; }

    int32_t encode() const noexcept {
        if (kind == Kind::None) return 0;
        return (int32_t(kind) << 16) | ((positive ? 1 : 0) << 8) | int32_t(index);
    }
    static PadInput decode(int32_t v) noexcept {
        if (v == 0) return {};
        Kind k = Kind((v >> 16) & 0xFF);
        bool pos = ((v >> 8) & 0xFF) != 0;
        uint8_t idx = uint8_t(v & 0xFF);
        if (k != Kind::Button && k != Kind::Axis) return {};
        return {k, idx, pos};
    }
};

struct Bindings {
    SDL_Scancode key[kActionCount]{};
    PadInput pad[kActionCount]{};

    static Bindings defaults() {
        Bindings b;
        b.key[int(Action::Up)] = SDL_SCANCODE_W;
        b.key[int(Action::Down)] = SDL_SCANCODE_S;
        b.key[int(Action::Left)] = SDL_SCANCODE_A;
        b.key[int(Action::Right)] = SDL_SCANCODE_D;
        b.key[int(Action::A)] = SDL_SCANCODE_K;
        b.key[int(Action::B)] = SDL_SCANCODE_J;
        b.key[int(Action::X)] = SDL_SCANCODE_U;
        b.key[int(Action::Y)] = SDL_SCANCODE_I;
        b.key[int(Action::L)] = SDL_SCANCODE_Q;
        b.key[int(Action::R)] = SDL_SCANCODE_E;
        b.key[int(Action::Select)] = SDL_SCANCODE_1;
        b.key[int(Action::Start)] = SDL_SCANCODE_2;
        b.key[int(Action::OpenMenu)] = SDL_SCANCODE_F1;
        b.key[int(Action::Fullscreen)] = SDL_SCANCODE_F11;
        b.key[int(Action::FastForward)] = SDL_SCANCODE_TAB;
        b.key[int(Action::SlotSave)] = SDL_SCANCODE_F5;
        b.key[int(Action::DeveloperTools)] = SDL_SCANCODE_F8;
        b.key[int(Action::SlotLoad)] = SDL_SCANCODE_F8;
        b.key[int(Action::SlotPrev)] = SDL_SCANCODE_F6;
        b.key[int(Action::SlotNext)] = SDL_SCANCODE_F7;

        b.pad[int(Action::Up)] = PadInput::button(SDL_GAMEPAD_BUTTON_DPAD_UP);
        b.pad[int(Action::Down)] = PadInput::button(SDL_GAMEPAD_BUTTON_DPAD_DOWN);
        b.pad[int(Action::Left)] = PadInput::button(SDL_GAMEPAD_BUTTON_DPAD_LEFT);
        b.pad[int(Action::Right)] = PadInput::button(SDL_GAMEPAD_BUTTON_DPAD_RIGHT);
        b.pad[int(Action::A)] = PadInput::button(SDL_GAMEPAD_BUTTON_EAST);
        b.pad[int(Action::B)] = PadInput::button(SDL_GAMEPAD_BUTTON_SOUTH);
        b.pad[int(Action::X)] = PadInput::button(SDL_GAMEPAD_BUTTON_NORTH);
        b.pad[int(Action::Y)] = PadInput::button(SDL_GAMEPAD_BUTTON_WEST);
        b.pad[int(Action::L)] = PadInput::button(SDL_GAMEPAD_BUTTON_LEFT_SHOULDER);
        b.pad[int(Action::R)] = PadInput::button(SDL_GAMEPAD_BUTTON_RIGHT_SHOULDER);
        b.pad[int(Action::Select)] = PadInput::button(SDL_GAMEPAD_BUTTON_BACK);
        b.pad[int(Action::Start)] = PadInput::button(SDL_GAMEPAD_BUTTON_START);
        return b;
    }
};

inline std::string key_label(SDL_Scancode sc) {
    if (sc == SDL_SCANCODE_UNKNOWN) return "";
    SDL_Keycode kc = SDL_GetKeyFromScancode(sc, SDL_KMOD_NONE, false);
    const char* name = SDL_GetKeyName(kc);
    if (!name || !*name) name = SDL_GetScancodeName(sc);
    return name ? std::string(name) : "";
}

inline std::string pad_label(const PadInput& p, SDL_GamepadType type) {
    if (p.kind == PadInput::Kind::None) return "";
    if (p.kind == PadInput::Kind::Button) {
        const auto b = SDL_GamepadButton(p.index);
        if (type == SDL_GAMEPAD_TYPE_PS4 || type == SDL_GAMEPAD_TYPE_PS5) {
            switch (b) {
            case SDL_GAMEPAD_BUTTON_SOUTH: return "Cross";
            case SDL_GAMEPAD_BUTTON_EAST: return "Circle";
            case SDL_GAMEPAD_BUTTON_WEST: return "Square";
            case SDL_GAMEPAD_BUTTON_NORTH: return "Triangle";
            case SDL_GAMEPAD_BUTTON_LEFT_SHOULDER: return "L1";
            case SDL_GAMEPAD_BUTTON_RIGHT_SHOULDER: return "R1";
            default: break;
            }
        }
        const char* name = SDL_GetGamepadStringForButton(b);
        return name ? std::string(name) : "Button";
    }
    const auto a = SDL_GamepadAxis(p.index);
    const char* name = SDL_GetGamepadStringForAxis(a);
    std::string base = name ? std::string(name) : "Axis";
    if (a == SDL_GAMEPAD_AXIS_LEFT_TRIGGER || a == SDL_GAMEPAD_AXIS_RIGHT_TRIGGER) return base;
    return (p.positive ? "+" : "-") + base;
}

inline void bind_key(Bindings& b, Action a, SDL_Scancode sc) {
    const int target = int(a);
    const SDL_Scancode prev = b.key[target];
    if (sc != SDL_SCANCODE_UNKNOWN) {
        for (int i = 0; i < kActionCount; ++i) {
            if (i != target && b.key[i] == sc) {
                b.key[i] = prev;
                break;
            }
        }
    }
    b.key[target] = sc;
}

inline void bind_pad(Bindings& b, Action a, const PadInput& p) {
    const int target = int(a);
    const PadInput prev = b.pad[target];
    if (p.kind != PadInput::Kind::None) {
        for (int i = 0; i < kActionCount; ++i) {
            if (i != target && b.pad[i] == p) {
                b.pad[i] = prev;
                break;
            }
        }
    }
    b.pad[target] = p;
}

}  // namespace input
