#pragma once

#include "input_defs.hpp"
#include "mm3_ui_api.h"

#include <string>

namespace ui {

constexpr int kSaveSlotCount = 8;

struct App {
    Mm3UiSettings settings{};
    Mm3DebugTelemetry telemetry{};
    Mm3NativeGameData native_game_data{};
    Mm3SaveSlotInfo save_slots[kSaveSlotCount]{};
    int save_slots_count = 0;
    int save_slots_revision = 0;
    int save_current_slot = 1;
    // 宿主推送的自定义金手指文件正文、加载状态与正文版本（设置 → 金手指 页使用）。
    std::string custom_cheats_text;
    std::string custom_cheats_status;
    int custom_cheats_revision = 0;
    ::input::Bindings bindingsData = ::input::Bindings::defaults();
    ::input::Bindings* bindings = &bindingsData;
    Mm3ActionCallback actionCallback = nullptr;

    void emit(Mm3Action action, int32_t arg = 0, const char* path = nullptr) const {
        if (actionCallback) {
            actionCallback(static_cast<int32_t>(action), arg, path);
        }
    }

    void sync_bindings_from_settings() {
        for (int i = 0; i < MM3_CTRL_COUNT; ++i) {
            if (settings.key_bindings[i] != 0) {
                bindingsData.key[i] = static_cast<SDL_Scancode>(settings.key_bindings[i]);
            }
            if (settings.pad_bindings[i] != 0) {
                bindingsData.pad[i] = ::input::PadInput::decode(settings.pad_bindings[i]);
            }
        }
        sync_settings_from_bindings();
    }

    void sync_settings_from_bindings() {
        for (int i = 0; i < MM3_CTRL_COUNT; ++i) {
            settings.key_bindings[i] = static_cast<int32_t>(bindingsData.key[i]);
            settings.pad_bindings[i] = bindingsData.pad[i].encode();
        }
    }
};

App& app();

}  // namespace ui
