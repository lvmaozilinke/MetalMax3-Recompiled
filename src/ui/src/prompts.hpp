#pragma once

#include "input_defs.hpp"

#include <RmlUi/Core.h>
#include <SDL3/SDL_events.h>
#include <SDL3/SDL_gamepad.h>

#include <string>

namespace ui::prompts {

enum class DeviceKind : uint8_t {
    Keyboard,
    Xbox,
    PlayStation,
    Switch,
};

// Track which input device the user last interacted with so prompts switch dynamically.
void note_event(const SDL_Event& event) noexcept;

// Returns the active device (respecting last input; defaults to connected gamepad if any).
DeviceKind active_device() noexcept;

// Returns the connected gamepad's family, or DeviceKind::Keyboard if no gamepad is connected.
DeviceKind connected_gamepad_kind() noexcept;

// Monotonic revision bumped whenever active device changes (for lightweight UI refreshes).
uint64_t device_revision() noexcept;

// Icon resource paths (embedded via CMake under res/prompts/*.png). Empty string if unavailable.
std::string key_icon_path(SDL_Scancode sc);
std::string pad_button_icon_path(SDL_GamepadButton button, DeviceKind device);
std::string pad_axis_icon_path(SDL_GamepadAxis axis, bool positive, DeviceKind device);
std::string pad_input_icon_path(const ::input::PadInput& input, DeviceKind device);
std::string action_icon_path(::input::Action action, DeviceKind device);
std::string vertical_move_icon_path(DeviceKind device);

// Append an <img> icon (or styled text badge fallback) into parent.
Rml::Element* append_icon(Rml::Element* parent, const std::string& path, const char* fallbackText);

// Append a prompt item: [icon] [label] inside parent.
Rml::Element* append_prompt_item(Rml::Element* parent, const std::string& iconPath,
                                 const char* fallbackText, const char* label);

}  // namespace ui::prompts
