#include "mm3_ui_api.h"

#include "app.hpp"
#include "host.hpp"
#include "menu_bar.hpp"
#include "overlay.hpp"
#include "prelaunch.hpp"
#include "shop_multi_sell_window.hpp"
#include "ui.hpp"

#include <SDL3/SDL.h>

#include <cstddef>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>

namespace ui {
std::recursive_mutex& api_mutex() {
    // 刻意在堆上构造并不析构，防止进程退出/异常清理期间后台线程仍调用 UI API 时触发 FORTIFY destroyed mutex SIGABRT。
    static auto* m = new std::recursive_mutex();
    return *m;
}
}  // namespace ui

namespace {

bool sUiReady = false;
bool sShopPending = false;
std::string sShopPayload;

// 新增配置项的出厂默认值;宿主传入全 0(旧版 UiBridge / 首次运行)时用来兜底。
constexpr const char* kDefaultWanServerUrl = "https://mm3.ffzsws.top:2053";
constexpr const char* kDefaultWanNickname = "猎人";
constexpr int32_t kDefaultWanUdpPort = 8788;
constexpr uint32_t kCheatFlagHiMask = 0x7FFFFFu;  // bit32..bit54(高 32 位只用低 23 位)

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
    if (settings.hd_status_overlay != 0 && settings.hd_status_overlay != 1) {
        settings.hd_status_overlay = 0;
    }
    // 低 32 位全部有效(bit0..bit31),高 32 位只有 bit32..bit54 生效。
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
    if (!sdlWindow) return false;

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

    if (!ui::host::init(static_cast<SDL_Window*>(sdlWindow))) {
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
    {
        std::scoped_lock lock(ui::api_mutex());
        sShopPending = false;
        sShopPayload.clear();
    }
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
    std::string payload;
    bool showShop = false;
    {
        std::scoped_lock lock(ui::api_mutex());
        if (sShopPending) {
            payload.swap(sShopPayload);
            sShopPending = false;
            showShop = true;
        }
    }
    if (showShop) {
        ui::show_shop_multi_sell(std::move(payload));
    }
    ui::update();
}

MM3_UI_API bool mm3_ui_shop_multi_sell_request(const char* payload) {
    std::scoped_lock lock(ui::api_mutex());
    if (!sUiReady || sShopPending || payload == nullptr) return false;
    sShopPayload = payload;
    sShopPending = true;
    return true;
}

MM3_UI_API void mm3_ui_set_save_slots(const Mm3SaveSlotInfo* slots, int32_t count, int32_t revision, int32_t currentSlot) {
    if (!sUiReady) return;
    auto& a = ui::app();
    int n = count < 0 ? 0 : (count > ui::kSaveSlotCount ? ui::kSaveSlotCount : count);
    for (int i = 0; i < ui::kSaveSlotCount; ++i) {
        a.save_slots[i] = (slots != nullptr && i < n) ? slots[i] : Mm3SaveSlotInfo{};
    }
    a.save_slots_count = n;
    a.save_slots_revision = revision;
    a.save_current_slot = currentSlot;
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

MM3_UI_API void mm3_ui_set_custom_cheats_text(const char* text) {
    ui::app().custom_cheats_text = text != nullptr ? text : "";
    ++ui::app().custom_cheats_revision;
}

MM3_UI_API void mm3_ui_set_custom_cheats_status(const char* status) {
    ui::app().custom_cheats_status = status != nullptr ? status : "";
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
