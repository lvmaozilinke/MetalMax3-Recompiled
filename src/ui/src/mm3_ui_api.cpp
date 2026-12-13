#include "mm3_ui_api.h"

#include "app.hpp"
#include "host.hpp"
#include "menu_bar.hpp"
#include "overlay.hpp"
#include "prelaunch.hpp"
#include "ui.hpp"

#include <SDL3/SDL.h>

#include <cstddef>
#include <cstring>

namespace {

bool sUiReady = false;

// 新增配置项的出厂默认值;宿主传入全 0(旧版 UiBridge / 首次运行)时用来兜底。
constexpr const char* kDefaultWanServerUrl = "http://ffzsws.top:8787";
constexpr const char* kDefaultWanNickname = "猎人";
constexpr int32_t kDefaultWanUdpPort = 8788;
constexpr uint32_t kCheatFlagHiMask = 0x1FFu;  // bit32..bit40(高 32 位只用低 9 位)

void write_fixed_string(char* dest, std::size_t capacity, const char* value) noexcept {
    if (dest == nullptr || capacity == 0) {
        return;
    }
    if (value == nullptr) {
        value = "";
    }
    std::size_t len = std::strlen(value);
    if (len >= capacity) {
        len = capacity - 1;
        // 截断点落在多字节 UTF-8 字符中间时回退到字符边界,避免写出非法 UTF-8。
        while (len > 0 && (static_cast<unsigned char>(value[len]) & 0xC0u) == 0x80u) {
            --len;
        }
    }
    std::memcpy(dest, value, len);
    dest[len] = '\0';
}

// 归一化追加字段:掩码裁剪到合法位宽,端口/服务器/昵称留空时回填默认值。
void normalize_extended_settings(Mm3UiSettings& settings) noexcept {
    settings.overlay_flags &= 0x0F;
    // 低 32 位全部有效(bit0..bit31),高 32 位只有 bit32..bit40 生效。
    settings.cheat_flags_hi &= kCheatFlagHiMask;
    if (settings.wan_udp_port < 1 || settings.wan_udp_port > 65535) {
        settings.wan_udp_port = kDefaultWanUdpPort;
    }
    if (settings.wan_server_url[0] == '\0') {
        write_fixed_string(settings.wan_server_url, sizeof(settings.wan_server_url), kDefaultWanServerUrl);
    }
    if (settings.wan_nickname[0] == '\0') {
        write_fixed_string(settings.wan_nickname, sizeof(settings.wan_nickname), kDefaultWanNickname);
    }
}

}  // namespace

MM3_UI_API bool mm3_ui_init(void* sdlWindow, const Mm3UiSettings* initialSettings, Mm3ActionCallback onAction) {
    if (sUiReady) return true;
#if defined(MM3_UI_ANDROID)
    // The managed Android host has no SDL window; host.cpp only needs a non-null token for its bookkeeping.
    extern SDL_Window* mm3_ui_android_window();
    SDL_Window* window = sdlWindow ? static_cast<SDL_Window*>(sdlWindow) : mm3_ui_android_window();
#else
    if (!sdlWindow) return false;
    SDL_Window* window = static_cast<SDL_Window*>(sdlWindow);
#endif

    auto& a = ui::app();
    if (initialSettings) {
        a.settings = *initialSettings;
        normalize_extended_settings(a.settings);
        a.sync_bindings_from_settings();
    } else {
        a.sync_settings_from_bindings();
        normalize_extended_settings(a.settings);
    }
    a.actionCallback = onAction;

    if (!ui::host::init(window)) {
        return false;
    }
    if (!ui::initialize()) {
        ui::host::shutdown();
        return false;
    }

    ui::push_document(std::make_unique<ui::Overlay>(), true, true);
    ui::push_document(std::make_unique<ui::MenuBar>(), false);
    if (!a.settings.skip_launcher) {
        ui::push_document(std::make_unique<ui::Prelaunch>(), true);
    }

    sUiReady = true;
    return true;
}

MM3_UI_API void mm3_ui_shutdown() {
    if (!sUiReady) return;
    ui::shutdown();
    ui::host::shutdown();
    ui::app().actionCallback = nullptr;
    sUiReady = false;
}

MM3_UI_API bool mm3_ui_handle_event(const void* sdlEvent) {
    if (!sUiReady || !sdlEvent) return false;
    return ui::handle_event(*static_cast<const SDL_Event*>(sdlEvent));
}

MM3_UI_API void mm3_ui_update(const Mm3DebugTelemetry* telemetry) {
    if (!sUiReady) return;
    if (telemetry) {
        ui::app().telemetry = *telemetry;
    }
    ui::update();
}

MM3_UI_API void mm3_ui_get_settings(Mm3UiSettings* outSettings) {
    if (!outSettings) return;
    ui::app().sync_settings_from_bindings();
    *outSettings = ui::app().settings;
}

MM3_UI_API void mm3_ui_set_settings(const Mm3UiSettings* settings) {
    if (!settings) return;
    ui::app().settings = *settings;
    normalize_extended_settings(ui::app().settings);
    ui::app().sync_bindings_from_settings();
    ui::apply_scale();
    ui::rebuild_localized_documents();
}

MM3_UI_API void mm3_ui_show_toast(const char* type, const char* title, const char* message, int32_t durationMs) {
    if (!sUiReady) return;
    ui::push_toast({
        type ? type : "info",
        title ? title : "",
        message ? message : "",
        std::chrono::milliseconds(durationMs > 0 ? durationMs : 2500),
    });
}

MM3_UI_API bool mm3_ui_is_menu_open() {
    return sUiReady && ui::any_document_visible();
}

MM3_UI_API bool mm3_ui_is_game_paused() {
    if (!sUiReady) return false;
    return ui::app().telemetry.paused != 0 || ui::is_prelaunch_open();
}

MM3_UI_API void mm3_ui_open_prelaunch() {
    if (!sUiReady) return;
    ui::pop_to_or_push<ui::Prelaunch>([](auto&) {});
}

MM3_UI_API void mm3_ui_open_menu_bar() {
    if (!sUiReady) return;
    if (auto* mb = ui::find_document(ui::DocumentScope::MenuBar)) {
        mb->show();
    } else {
        ui::push_document(std::make_unique<ui::MenuBar>(), true);
    }
}

MM3_UI_API bool mm3_ui_vk_init(void* vkInstance, void* vkPhysicalDevice, void* vkDevice, void* vkQueue, uint32_t queueFamily) {
    return ui::host::vk_init(vkInstance, vkPhysicalDevice, vkDevice, vkQueue, queueFamily);
}

MM3_UI_API void mm3_ui_vk_draw(void* vkCommandBuffer, void* vkImage, void* vkImageView, uint32_t vkFormat,
                               uint32_t width, uint32_t height, uint32_t currentLayout) {
    ui::host::vk_draw(vkCommandBuffer, vkImage, vkImageView, vkFormat, width, height, currentLayout);
}

MM3_UI_API void mm3_ui_vk_deinit() {
    ui::host::vk_deinit();
}

#if defined(MM3_UI_ANDROID)
// Android-only: whether the UI is actually covering the game with a real document (menu bar, window, launcher).
// mm3_ui_is_menu_open() reports any_document_visible(), which is always true because the Overlay document is
// permanently visible, so the managed host needs this narrower query to know when to step out of the way.
MM3_UI_API bool mm3_ui_android_is_ui_open() {
    if (!sUiReady) return false;
    if (auto* menu = ui::find_document(ui::DocumentScope::MenuBar)) {
        if (menu->visible()) return true;
    }
    if (auto* top = ui::top_document()) {
        auto* overlay = ui::find_document(ui::DocumentScope::Overlay);
        if (top != overlay && top->visible()) return true;
    }
    return false;
}
#endif
