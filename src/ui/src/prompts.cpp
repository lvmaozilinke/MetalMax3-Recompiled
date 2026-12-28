#include "prompts.hpp"

#include "app.hpp"
#include "ui.hpp"

#include <SDL3/SDL_gamepad.h>

#include <algorithm>
#include <cctype>
#include <cstdio>

namespace ui::prompts {
namespace {

DeviceKind sLastGamepadKind = DeviceKind::Xbox;
bool sLastWasGamepad = false;
bool sHasSeenInput = false;
uint64_t sRevision = 1;
SDL_JoystickID sLastLoggedPad = 0;

bool contains_icase(const char* haystack, const char* needle) noexcept {
    if (!haystack || !needle || !*needle) return false;
    const std::string h(haystack);
    const std::string n(needle);
    auto it = std::search(h.begin(), h.end(), n.begin(), n.end(), [](unsigned char a, unsigned char b) {
        return std::tolower(a) == std::tolower(b);
    });
    return it != h.end();
}

DeviceKind map_sdl_gamepad(SDL_JoystickID id) noexcept {
    const SDL_GamepadType type = SDL_GetGamepadTypeForID(id);
    const Uint16 vendor = SDL_GetGamepadVendorForID(id);
    const char* name = SDL_GetGamepadNameForID(id);
    DeviceKind kind = DeviceKind::Xbox;
    switch (type) {
    case SDL_GAMEPAD_TYPE_NINTENDO_SWITCH_PRO:
    case SDL_GAMEPAD_TYPE_NINTENDO_SWITCH_JOYCON_LEFT:
    case SDL_GAMEPAD_TYPE_NINTENDO_SWITCH_JOYCON_RIGHT:
    case SDL_GAMEPAD_TYPE_NINTENDO_SWITCH_JOYCON_PAIR:
        kind = DeviceKind::Switch;
        break;
    case SDL_GAMEPAD_TYPE_PS3:
    case SDL_GAMEPAD_TYPE_PS4:
    case SDL_GAMEPAD_TYPE_PS5:
        kind = DeviceKind::PlayStation;
        break;
    default:
        break;
    }
    // 兼容 Switch 2 Pro 手柄（Nintendo VID 0x057E）及部分无线/第三方 PS 或 Switch 手柄。
    if (vendor == 0x054C ||
        contains_icase(name, "dualsense") || contains_icase(name, "dualshock") ||
        contains_icase(name, "playstation") || contains_icase(name, "ps5") ||
        contains_icase(name, "ps4") || contains_icase(name, "ps3") ||
        contains_icase(name, "sony")) {
        kind = DeviceKind::PlayStation;
    } else if (vendor == 0x057E ||
               contains_icase(name, "switch 2") || contains_icase(name, "switch") ||
               contains_icase(name, "nintendo") || contains_icase(name, "joy-con") ||
               contains_icase(name, "joycon") || contains_icase(name, "pro controller")) {
        kind = DeviceKind::Switch;
    }
    if (id != sLastLoggedPad) {
        sLastLoggedPad = id;
        const char* kindName = kind == DeviceKind::PlayStation ? "PlayStation" :
                               kind == DeviceKind::Switch ? "Switch" : "Xbox";
        std::fprintf(stderr, "[PROMPTS] gamepad id=%u vendor=0x%04X name=\"%s\" sdl_type=%d -> %s\n",
                     unsigned(id), unsigned(vendor), name ? name : "", int(type), kindName);
    }
    return kind;
}

void set_last_device(bool isGamepad, DeviceKind kind) noexcept {
    if (!sHasSeenInput || sLastWasGamepad != isGamepad || (isGamepad && sLastGamepadKind != kind)) {
        sHasSeenInput = true;
        sLastWasGamepad = isGamepad;
        if (isGamepad) {
            sLastGamepadKind = kind;
        }
        ++sRevision;
    }
}

const char* key_icon_name(SDL_Scancode sc) noexcept {
    switch (sc) {
    case SDL_SCANCODE_A: return "kb_a.png";
    case SDL_SCANCODE_B: return "kb_b.png";
    case SDL_SCANCODE_C: return "kb_c.png";
    case SDL_SCANCODE_D: return "kb_d.png";
    case SDL_SCANCODE_E: return "kb_e.png";
    case SDL_SCANCODE_F: return "kb_f.png";
    case SDL_SCANCODE_G: return "kb_g.png";
    case SDL_SCANCODE_H: return "kb_h.png";
    case SDL_SCANCODE_I: return "kb_i.png";
    case SDL_SCANCODE_J: return "kb_j.png";
    case SDL_SCANCODE_K: return "kb_k.png";
    case SDL_SCANCODE_L: return "kb_l.png";
    case SDL_SCANCODE_M: return "kb_m.png";
    case SDL_SCANCODE_N: return "kb_n.png";
    case SDL_SCANCODE_O: return "kb_o.png";
    case SDL_SCANCODE_P: return "kb_p.png";
    case SDL_SCANCODE_Q: return "kb_q.png";
    case SDL_SCANCODE_R: return "kb_r.png";
    case SDL_SCANCODE_S: return "kb_s.png";
    case SDL_SCANCODE_T: return "kb_t.png";
    case SDL_SCANCODE_U: return "kb_u.png";
    case SDL_SCANCODE_V: return "kb_v.png";
    case SDL_SCANCODE_W: return "kb_w.png";
    case SDL_SCANCODE_X: return "kb_x.png";
    case SDL_SCANCODE_Y: return "kb_y.png";
    case SDL_SCANCODE_Z: return "kb_z.png";
    case SDL_SCANCODE_0: return "kb_0.png";
    case SDL_SCANCODE_1: return "kb_1.png";
    case SDL_SCANCODE_2: return "kb_2.png";
    case SDL_SCANCODE_3: return "kb_3.png";
    case SDL_SCANCODE_4: return "kb_4.png";
    case SDL_SCANCODE_5: return "kb_5.png";
    case SDL_SCANCODE_6: return "kb_6.png";
    case SDL_SCANCODE_7: return "kb_7.png";
    case SDL_SCANCODE_8: return "kb_8.png";
    case SDL_SCANCODE_9: return "kb_9.png";
    case SDL_SCANCODE_F1: return "kb_f1.png";
    case SDL_SCANCODE_F2: return "kb_f2.png";
    case SDL_SCANCODE_F3: return "kb_f3.png";
    case SDL_SCANCODE_F4: return "kb_f4.png";
    case SDL_SCANCODE_F5: return "kb_f5.png";
    case SDL_SCANCODE_F6: return "kb_f6.png";
    case SDL_SCANCODE_F7: return "kb_f7.png";
    case SDL_SCANCODE_F8: return "kb_f8.png";
    case SDL_SCANCODE_F9: return "kb_f9.png";
    case SDL_SCANCODE_F10: return "kb_f10.png";
    case SDL_SCANCODE_F11: return "kb_f11.png";
    case SDL_SCANCODE_F12: return "kb_f12.png";
    case SDL_SCANCODE_RETURN:
    case SDL_SCANCODE_KP_ENTER: return "kb_enter.png";
    case SDL_SCANCODE_ESCAPE: return "kb_escape.png";
    case SDL_SCANCODE_SPACE: return "kb_space.png";
    case SDL_SCANCODE_TAB: return "kb_tab.png";
    case SDL_SCANCODE_LSHIFT:
    case SDL_SCANCODE_RSHIFT: return "kb_shift.png";
    case SDL_SCANCODE_LCTRL:
    case SDL_SCANCODE_RCTRL: return "kb_ctrl.png";
    case SDL_SCANCODE_LALT:
    case SDL_SCANCODE_RALT: return "kb_alt.png";
    case SDL_SCANCODE_BACKSPACE: return "kb_backspace.png";
    case SDL_SCANCODE_DELETE: return "kb_delete.png";
    case SDL_SCANCODE_INSERT: return "kb_insert.png";
    case SDL_SCANCODE_HOME: return "kb_home.png";
    case SDL_SCANCODE_END: return "kb_end.png";
    case SDL_SCANCODE_PAGEUP: return "kb_page_up.png";
    case SDL_SCANCODE_PAGEDOWN: return "kb_page_down.png";
    case SDL_SCANCODE_UP: return "kb_up.png";
    case SDL_SCANCODE_DOWN: return "kb_down.png";
    case SDL_SCANCODE_LEFT: return "kb_left.png";
    case SDL_SCANCODE_RIGHT: return "kb_right.png";
    case SDL_SCANCODE_MINUS: return "kb_minus.png";
    case SDL_SCANCODE_EQUALS: return "kb_equals.png";
    default: return nullptr;
    }
}

}  // namespace

void note_event(const SDL_Event& event) noexcept {
    switch (event.type) {
    case SDL_EVENT_KEY_DOWN:
        if (!event.key.repeat) {
            set_last_device(false, DeviceKind::Keyboard);
        }
        break;
    case SDL_EVENT_GAMEPAD_BUTTON_DOWN: {
        const DeviceKind kind = map_sdl_gamepad(event.gbutton.which);
        set_last_device(true, kind);
        break;
    }
    case SDL_EVENT_GAMEPAD_AXIS_MOTION:
        if (event.gaxis.value > 16384 || event.gaxis.value < -16384) {
            const DeviceKind kind = map_sdl_gamepad(event.gaxis.which);
            set_last_device(true, kind);
        }
        break;
    case SDL_EVENT_GAMEPAD_ADDED: {
        const DeviceKind kind = map_sdl_gamepad(event.gdevice.which);
        if (!sHasSeenInput) {
            set_last_device(true, kind);
        } else if (sLastWasGamepad && sLastGamepadKind != kind) {
            set_last_device(true, kind);
        }
        break;
    }
    case SDL_EVENT_GAMEPAD_REMOVED:
        if (connected_gamepad_kind() == DeviceKind::Keyboard) {
            set_last_device(false, DeviceKind::Keyboard);
        }
        break;
    default:
        break;
    }
}

DeviceKind connected_gamepad_kind() noexcept {
    int count = 0;
    SDL_JoystickID* ids = SDL_GetGamepads(&count);
    if (!ids || count <= 0) {
        if (ids) SDL_free(ids);
        return DeviceKind::Keyboard;
    }
    const DeviceKind kind = map_sdl_gamepad(ids[0]);
    SDL_free(ids);
    return kind;
}

DeviceKind active_device() noexcept {
    if (!sHasSeenInput) {
        return connected_gamepad_kind();
    }
    if (sLastWasGamepad) {
        const DeviceKind connected = connected_gamepad_kind();
        return connected != DeviceKind::Keyboard ? connected : DeviceKind::Keyboard;
    }
    return DeviceKind::Keyboard;
}

uint64_t device_revision() noexcept {
    return sRevision;
}

std::string key_icon_path(SDL_Scancode sc) {
    if (const char* name = key_icon_name(sc)) {
        return std::string("res/prompts/") + name;
    }
    return {};
}

std::string pad_button_icon_path(SDL_GamepadButton button, DeviceKind device) {
    const char* name = nullptr;
    switch (device) {
    case DeviceKind::Switch:
        switch (button) {
        case SDL_GAMEPAD_BUTTON_SOUTH: name = "switch_b.png"; break;
        case SDL_GAMEPAD_BUTTON_EAST: name = "switch_a.png"; break;
        case SDL_GAMEPAD_BUTTON_WEST: name = "switch_y.png"; break;
        case SDL_GAMEPAD_BUTTON_NORTH: name = "switch_x.png"; break;
        case SDL_GAMEPAD_BUTTON_LEFT_SHOULDER: name = "switch_l.png"; break;
        case SDL_GAMEPAD_BUTTON_RIGHT_SHOULDER: name = "switch_r.png"; break;
        case SDL_GAMEPAD_BUTTON_BACK: name = "switch_minus.png"; break;
        case SDL_GAMEPAD_BUTTON_START: name = "switch_plus.png"; break;
        case SDL_GAMEPAD_BUTTON_DPAD_UP: name = "switch_dpad_up.png"; break;
        case SDL_GAMEPAD_BUTTON_DPAD_DOWN: name = "switch_dpad_down.png"; break;
        case SDL_GAMEPAD_BUTTON_DPAD_LEFT: name = "switch_dpad_left.png"; break;
        case SDL_GAMEPAD_BUTTON_DPAD_RIGHT: name = "switch_dpad_right.png"; break;
        default: break;
        }
        break;
    case DeviceKind::PlayStation:
        switch (button) {
        case SDL_GAMEPAD_BUTTON_SOUTH: name = "ps_cross.png"; break;
        case SDL_GAMEPAD_BUTTON_EAST: name = "ps_circle.png"; break;
        case SDL_GAMEPAD_BUTTON_WEST: name = "ps_square.png"; break;
        case SDL_GAMEPAD_BUTTON_NORTH: name = "ps_triangle.png"; break;
        case SDL_GAMEPAD_BUTTON_LEFT_SHOULDER: name = "ps_l1.png"; break;
        case SDL_GAMEPAD_BUTTON_RIGHT_SHOULDER: name = "ps_r1.png"; break;
        case SDL_GAMEPAD_BUTTON_LEFT_STICK: name = "ps_l3.png"; break;
        case SDL_GAMEPAD_BUTTON_RIGHT_STICK: name = "ps_r3.png"; break;
        case SDL_GAMEPAD_BUTTON_BACK: name = "ps_share.png"; break;
        case SDL_GAMEPAD_BUTTON_START: name = "ps_options.png"; break;
        case SDL_GAMEPAD_BUTTON_DPAD_UP: name = "ps_dpad_up.png"; break;
        case SDL_GAMEPAD_BUTTON_DPAD_DOWN: name = "ps_dpad_down.png"; break;
        case SDL_GAMEPAD_BUTTON_DPAD_LEFT: name = "ps_dpad_left.png"; break;
        case SDL_GAMEPAD_BUTTON_DPAD_RIGHT: name = "ps_dpad_right.png"; break;
        default: break;
        }
        break;
    default:
        switch (button) {
        case SDL_GAMEPAD_BUTTON_SOUTH: name = "xbox_a.png"; break;
        case SDL_GAMEPAD_BUTTON_EAST: name = "xbox_b.png"; break;
        case SDL_GAMEPAD_BUTTON_WEST: name = "xbox_x.png"; break;
        case SDL_GAMEPAD_BUTTON_NORTH: name = "xbox_y.png"; break;
        case SDL_GAMEPAD_BUTTON_LEFT_SHOULDER: name = "xbox_lb.png"; break;
        case SDL_GAMEPAD_BUTTON_RIGHT_SHOULDER: name = "xbox_rb.png"; break;
        case SDL_GAMEPAD_BUTTON_LEFT_STICK: name = "xbox_ls.png"; break;
        case SDL_GAMEPAD_BUTTON_RIGHT_STICK: name = "xbox_rs.png"; break;
        case SDL_GAMEPAD_BUTTON_BACK: name = "xbox_back.png"; break;
        case SDL_GAMEPAD_BUTTON_START: name = "xbox_start.png"; break;
        case SDL_GAMEPAD_BUTTON_DPAD_UP: name = "xbox_dpad_up.png"; break;
        case SDL_GAMEPAD_BUTTON_DPAD_DOWN: name = "xbox_dpad_down.png"; break;
        case SDL_GAMEPAD_BUTTON_DPAD_LEFT: name = "xbox_dpad_left.png"; break;
        case SDL_GAMEPAD_BUTTON_DPAD_RIGHT: name = "xbox_dpad_right.png"; break;
        default: break;
        }
        break;
    }
    return name ? std::string("res/prompts/") + name : std::string{};
}

std::string pad_axis_icon_path(SDL_GamepadAxis axis, bool /*positive*/, DeviceKind device) {
    const char* name = nullptr;
    switch (axis) {
    case SDL_GAMEPAD_AXIS_LEFT_TRIGGER:
        name = device == DeviceKind::Switch ? "switch_zl.png" :
               device == DeviceKind::PlayStation ? "ps_l2.png" : "xbox_lt.png";
        break;
    case SDL_GAMEPAD_AXIS_RIGHT_TRIGGER:
        name = device == DeviceKind::Switch ? "switch_zr.png" :
               device == DeviceKind::PlayStation ? "ps_r2.png" : "xbox_rt.png";
        break;
    default:
        break;
    }
    return name ? std::string("res/prompts/") + name : std::string{};
}

std::string pad_input_icon_path(const ::input::PadInput& input, DeviceKind device) {
    if (input.kind == ::input::PadInput::Kind::Button) {
        return pad_button_icon_path(SDL_GamepadButton(input.index), device);
    }
    if (input.kind == ::input::PadInput::Kind::Axis) {
        return pad_axis_icon_path(SDL_GamepadAxis(input.index), input.positive, device);
    }
    return {};
}

std::string action_icon_path(::input::Action action, DeviceKind device) {
    const auto* bindings = app().bindings;
    if (device == DeviceKind::Keyboard) {
        if (bindings != nullptr) {
            return key_icon_path(bindings->key[int(action)]);
        }
        switch (action) {
        case ::input::Action::A: return "res/prompts/kb_enter.png";
        case ::input::Action::B: return "res/prompts/kb_escape.png";
        case ::input::Action::OpenMenu: return "res/prompts/kb_f1.png";
        default: return {};
        }
    }
    if (bindings != nullptr) {
        const auto path = pad_input_icon_path(bindings->pad[int(action)], device);
        if (!path.empty()) return path;
    }
    switch (action) {
    case ::input::Action::A: return pad_button_icon_path(SDL_GAMEPAD_BUTTON_EAST, device);
    case ::input::Action::B: return pad_button_icon_path(SDL_GAMEPAD_BUTTON_SOUTH, device);
    default: return {};
    }
}

std::string vertical_move_icon_path(DeviceKind device) {
    switch (device) {
    case DeviceKind::Switch: return "res/prompts/switch_dpad_vertical.png";
    case DeviceKind::PlayStation: return "res/prompts/ps_dpad_vertical.png";
    case DeviceKind::Xbox: return "res/prompts/xbox_dpad_vertical.png";
    default: return "res/prompts/kb_vertical.png";
    }
}

Rml::Element* append_icon(Rml::Element* parent, const std::string& path, const char* fallbackText) {
    if (!parent) return nullptr;
    if (!path.empty()) {
        auto* img = append(parent, "img");
        img->SetClass("prompt-icon", true);
        img->SetAttribute("src", path);
        return img;
    }
    if (fallbackText && *fallbackText) {
        auto* badge = append(parent, "span");
        badge->SetClass("prompt-key-fallback", true);
        append_text(badge, fallbackText);
        return badge;
    }
    return nullptr;
}

Rml::Element* append_prompt_item(Rml::Element* parent, const std::string& iconPath,
                                 const char* fallbackText, const char* label) {
    if (!parent) return nullptr;
    auto* item = append(parent, "span");
    item->SetClass("prompt-item", true);
    append_icon(item, iconPath, fallbackText);
    if (label && *label) {
        auto* text = append(item, "span");
        text->SetClass("prompt-label", true);
        append_text(text, label);
    }
    return item;
}

}  // namespace ui::prompts
