#include "mm3_ui_api.h"

#include "app.hpp"
#include "host.hpp"
#include "input.hpp"
#include "menu_bar.hpp"
#include "../res/components/game-dialog/game_dialog.hpp"
#include "prompts.hpp"
#include "overlay.hpp"
#include "prelaunch.hpp"
#include "roguelike_window.hpp"
#include "ui.hpp"
#include "wan_window.hpp"

#include <SDL3/SDL.h>

#include <cstddef>
#include <cstring>
#include <memory>
#include <mutex>

namespace ui {
std::recursive_mutex& api_mutex() {
    // 刻意在堆上构造并不析构，防止进程退出/异常清理期间后台线程仍调用 UI API 时触发 FORTIFY destroyed mutex SIGABRT。
    static auto* m = new std::recursive_mutex();
    return *m;
}
}  // namespace ui

#if defined(MM3_UI_ANDROID)
#include <android/log.h>
#include <RmlUi/Core/ElementText.h>
#endif

namespace {

bool sUiReady = false;

// 新增配置项的出厂默认值;宿主传入全 0(旧版 UiBridge / 首次运行)时用来兜底。
// 2026-12 起公网入口改走 HTTPS(443 已被占用, 使用 2053 端口); 旧地址 http://ffzsws.top:8787 已下线。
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
    settings.ui_style = settings.ui_style == 2 ? 2 : 1;
    if (settings.pip_border_width_bias < 1 || settings.pip_border_width_bias > 65) {
        settings.pip_border_width_bias = 62;  // 旧宿主/旧 UI 未写该字段时使用默认 0 像素。
    }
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
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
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
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    if (!sUiReady) return;
    ui::shutdown();
    ui::host::shutdown();
    ui::app().actionCallback = nullptr;
    sUiReady = false;
}

MM3_UI_API bool mm3_ui_handle_event(const void* sdlEvent) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    if (!sUiReady || !sdlEvent) return false;
    return ui::handle_event(*static_cast<const SDL_Event*>(sdlEvent));
}

MM3_UI_API void mm3_ui_update(const Mm3DebugTelemetry* telemetry) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    if (!sUiReady) return;
    if (telemetry) {
        ui::app().telemetry = *telemetry;
    }
    ui::update();
}

MM3_UI_API void mm3_ui_set_native_game_data(const Mm3NativeGameData* data) {
    if (!sUiReady || data == nullptr) return;
    ui::app().native_game_data = *data;
}

MM3_UI_API void mm3_ui_set_save_slots(const Mm3SaveSlotInfo* slots, int32_t count, int32_t revision, int32_t currentSlot) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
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

MM3_UI_API void mm3_ui_set_auto_save_slots(const Mm3AutoSaveSlotInfo* slots, int32_t count, int32_t revision, int32_t enabled, int32_t intervalMinutes) {
    if (!sUiReady) return;
    auto& a = ui::app();
    int n = count < 0 ? 0 : (count > ui::kAutoSaveSlotCount ? ui::kAutoSaveSlotCount : count);
    for (int i = 0; i < ui::kAutoSaveSlotCount; ++i) {
        a.auto_save_slots[i] = (slots != nullptr && i < n) ? slots[i] : Mm3AutoSaveSlotInfo{};
    }
    a.auto_save_slots_count = n;
    a.auto_save_slots_revision = revision;
    a.auto_save_enabled = enabled != 0 ? 1 : 0;
    a.auto_save_interval_minutes = intervalMinutes > 0 ? intervalMinutes : 10;
}

MM3_UI_API void mm3_ui_set_wan_rooms(const Mm3WanRoomInfo* rooms, int32_t count, int32_t revision) {
    if (!sUiReady) return;
    auto& a = ui::app();
    int n = count < 0 ? 0 : (count > ui::kWanMaxRooms ? ui::kWanMaxRooms : count);
    for (int i = 0; i < ui::kWanMaxRooms; ++i) {
        a.wan_rooms[i] = (rooms != nullptr && i < n) ? rooms[i] : Mm3WanRoomInfo{};
    }
    a.wan_rooms_count = n;
    a.wan_rooms_revision = revision;
}

MM3_UI_API void mm3_ui_set_wan_save_slots(const Mm3WanSaveSlotInfo* slots, int32_t count, int32_t defaultSlot) {
    if (!sUiReady) return;
    auto& a = ui::app();
    int n = count < 0 ? 0 : (count > ui::kWanBatterySlots ? ui::kWanBatterySlots : count);
    for (int i = 0; i < ui::kWanBatterySlots; ++i) {
        a.wan_save_slots[i] = (slots != nullptr && i < n) ? slots[i] : Mm3WanSaveSlotInfo{};
    }
    a.wan_default_save_slot = defaultSlot < 0 ? 0 : (defaultSlot >= ui::kWanBatterySlots ? ui::kWanBatterySlots - 1 : defaultSlot);
    ++a.wan_save_slots_revision;
}

MM3_UI_API void mm3_ui_set_wan_room_state(const Mm3WanRoomState* state) {
    if (!sUiReady || state == nullptr) return;
    auto& a = ui::app();
    a.wan_room_state = *state;
    ++a.wan_room_state_revision;
}

MM3_UI_API void mm3_ui_set_wan_match_loading(const Mm3WanMatchLoadingState* state) {
    if (!sUiReady || state == nullptr) return;
    auto& a = ui::app();
    a.wan_match_loading = *state;
    ++a.wan_match_loading_revision;
}

MM3_UI_API void mm3_ui_get_settings(Mm3UiSettings* outSettings) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    if (!outSettings) return;
    ui::app().sync_settings_from_bindings();
    *outSettings = ui::app().settings;
}

MM3_UI_API void mm3_ui_set_settings(const Mm3UiSettings* settings) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    if (!settings) return;
    ui::app().settings = *settings;
    normalize_extended_settings(ui::app().settings);
    ui::app().sync_bindings_from_settings();
    ui::apply_scale();
    ui::rebuild_localized_documents();
}

MM3_UI_API void mm3_ui_show_toast(const char* type, const char* title, const char* message, int32_t durationMs) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    if (!sUiReady) return;
    const char* toastType = type ? type : "info";
    if (type != nullptr && std::strcmp(type, "chat") == 0) {
        auto& a = ui::app();
        const char* sender = title ? title : "";
        const char* text = message ? message : "";
        const bool isSelf = std::strncmp(sender, "我 (", 4) == 0;
        a.wan_chat_history.push_back(ui::WanChatMessage{sender, text, isSelf, false});
        if (static_cast<int>(a.wan_chat_history.size()) > ui::kWanMaxChatHistory) {
            a.wan_chat_history.erase(a.wan_chat_history.begin());
        }
        ++a.wan_chat_revision;
        if (!isSelf) {
            ui::play_sound(ui::kSoundItemFocus);
        }
    } else if (type != nullptr && std::strcmp(type, "wan_sys") == 0) {
        auto& a = ui::app();
        const char* sender = title ? title : "系统";
        const char* text = message ? message : "";
        a.wan_chat_history.push_back(ui::WanChatMessage{sender, text, false, true});
        if (static_cast<int>(a.wan_chat_history.size()) > ui::kWanMaxChatHistory) {
            a.wan_chat_history.erase(a.wan_chat_history.begin());
        }
        ++a.wan_chat_revision;
        toastType = "info";
        if (std::strstr(text, "离开") != nullptr || std::strstr(text, "关闭") != nullptr || std::strstr(text, "断开") != nullptr) {
            ui::play_sound(ui::kSoundWarning);
        } else {
            ui::play_sound(ui::kSoundItemEnable);
        }
    }
    ui::push_toast({
        toastType,
        title ? title : "",
        message ? message : "",
        // durationMs < 0：常驻提示（由下一条普通提示或新的常驻提示替换）；
        // durationMs == 0 对旧调用方仍表示使用默认时长。
        std::chrono::milliseconds(durationMs < 0 ? 0 : (durationMs == 0 ? 2500 : durationMs)),
    });
}

MM3_UI_API bool mm3_ui_open_dialog(uint64_t session, const char* title, const char* body,
    const Mm3DialogOption* options, int32_t count, Mm3DialogCallback onResult) {
    return sUiReady && ui::game_dialog::open(session, title, body, options, count, onResult);
}

MM3_UI_API void mm3_ui_set_dialog_screen(uint32_t x0, uint32_t y0, uint32_t x1, uint32_t y1) {
    ui::game_dialog::set_screen(x0, y0, x1, y1);
}

MM3_UI_API bool mm3_ui_open_centered_dialog(uint64_t session, const char* title, const char* body,
    const Mm3DialogOption* options, int32_t count, Mm3DialogCallback onResult) {
    return sUiReady && ui::game_dialog::open(session, title, body, options, count, onResult, true);
}

MM3_UI_API bool mm3_ui_open_centered_dialog_layout(uint64_t session, const char* title, const char* body,
    const Mm3DialogOption* options, int32_t count, Mm3DialogCallback onResult, int32_t leftAligned) {
    return sUiReady && ui::game_dialog::open(session, title, body, options, count, onResult, true, leftAligned != 0);
}

MM3_UI_API void mm3_ui_close_dialog(uint64_t session) {
    if (sUiReady) ui::game_dialog::close(session);
}

MM3_UI_API void mm3_ui_focus_dialog(uint64_t session, int32_t option) {
    if (sUiReady) ui::game_dialog::focus(session, option);
}

MM3_UI_API void mm3_ui_set_dialog_body(uint64_t session, const char* body) {
    ui::game_dialog::set_body(session, body);
}

MM3_UI_API bool mm3_ui_is_menu_open() {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    return sUiReady && ui::any_document_visible();
}

MM3_UI_API bool mm3_ui_is_system_menu_open() {
    if (!sUiReady) return false;
    const auto* top = ui::top_document();
    return top && top->visible() && !top->allows_menu_above();
}

MM3_UI_API bool mm3_ui_is_game_paused() {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    if (!sUiReady) return false;
    return ui::app().telemetry.paused != 0 || ui::is_prelaunch_open();
}

MM3_UI_API void mm3_ui_open_prelaunch() {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    if (!sUiReady) return;
    ui::pop_to_or_push<ui::Prelaunch>([](auto&) {});
}

MM3_UI_API void mm3_ui_hide_prelaunch() {
    if (!sUiReady) return;
    if (auto* doc = ui::find_document(ui::DocumentScope::Prelaunch)) {
        static_cast<ui::Prelaunch*>(doc)->hide(true);
    }
}

MM3_UI_API void mm3_ui_close_wan_window() {
    if (!sUiReady) return;
    ui::close_document_if([](ui::Document& doc) {
        return dynamic_cast<ui::WanWindow*>(&doc) != nullptr;
    });
}

MM3_UI_API void mm3_ui_open_wan_window() {
    if (!sUiReady) return;
    ui::pop_to_or_push<ui::WanWindow>([](auto&) {});
}

MM3_UI_API void mm3_ui_open_menu_bar() {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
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

MM3_UI_API bool mm3_ui_overlay_set_bitmap(int32_t slot, const uint8_t* rgba, int32_t width, int32_t height,
                                        uint32_t x0, uint32_t y0, uint32_t x1, uint32_t y1) {
    return ui::host::set_overlay_bitmap(slot, rgba, width, height, x0, y0, x1, y1);
}

MM3_UI_API void mm3_ui_overlay_set_offset(int32_t slot, float offsetX, float offsetY) {
    ui::host::set_overlay_offset(slot, offsetX, offsetY);
}

MM3_UI_API void mm3_ui_overlay_clear(int32_t slot) {
    ui::host::clear_overlay(slot);
}

MM3_UI_API void mm3_ui_open_roguelike(void) {
    ui::roguelike_open();
}

MM3_UI_API void mm3_ui_set_roguelike_markup(const char* markup) {
    ui::roguelike_set_markup(markup != nullptr ? markup : "");
}

MM3_UI_API void mm3_ui_set_roguelike_visible(bool visible) {
    ui::roguelike_set_visible(visible);
}

MM3_UI_API bool mm3_ui_is_roguelike_open(void) {
    return ui::roguelike_is_open();
}

MM3_UI_API int32_t mm3_ui_get_active_prompt_device(void) {
    return static_cast<int32_t>(ui::prompts::active_device());
}

MM3_UI_API void mm3_ui_set_roguelike_focus(const char* command) {
    ui::roguelike_set_focus(command != nullptr ? command : "");
}

MM3_UI_API void mm3_ui_roguelike_play_sound(int32_t soundKind) {
    ui::roguelike_play_sound(soundKind);
}

MM3_UI_API bool mm3_ui_vk_init(void* vkInstance, void* vkPhysicalDevice, void* vkDevice, void* vkQueue, uint32_t queueFamily) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    return ui::host::vk_init(vkInstance, vkPhysicalDevice, vkDevice, vkQueue, queueFamily);
}

MM3_UI_API void mm3_ui_vk_draw(void* vkCommandBuffer, void* vkImage, void* vkImageView, uint32_t vkFormat,
                               uint32_t width, uint32_t height, uint32_t currentLayout) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    ui::host::vk_draw(vkCommandBuffer, vkImage, vkImageView, vkFormat, width, height, currentLayout);
}

MM3_UI_API void mm3_ui_vk_deinit() {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    ui::host::vk_deinit();
}

MM3_UI_API void mm3_ui_vk_invalidate_framebuffers() {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    ui::host::vk_invalidate_framebuffers();
}

#if defined(MM3_UI_ANDROID)
// Android-only: whether the UI is actually covering the game with a real document (menu bar, window, launcher).
// mm3_ui_is_menu_open() reports any_document_visible(), which is always true because the Overlay document is
// permanently visible, so the managed host needs this narrower query to know when to step out of the way.
MM3_UI_API bool mm3_ui_android_is_ui_open() {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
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

// Android has no keyboard, so "menu" is a native button. Toggle the in-game menu bar exactly like the F1 hotkey does:
// the synthesized-Escape/Key path could not close it (Escape is only handled by the key-binding capture).
MM3_UI_API bool mm3_ui_android_toggle_menu() {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    if (!sUiReady) return false;
    if (auto* menu = dynamic_cast<ui::MenuBar*>(ui::find_document(ui::DocumentScope::MenuBar))) {
        menu->toggle();
        return menu->visible();
    }
    if (!ui::app().telemetry.game_running) return false;
    auto& doc = ui::push_document(std::make_unique<ui::MenuBar>(), true);
    return doc.visible();
}

// Back gesture: close whatever actually covers the game. `ui::handle_event` does not close documents on Escape, so the
// old "synthesize Escape" path silently did nothing and left the player trapped inside the settings window.
MM3_UI_API bool mm3_ui_android_back() {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    if (!sUiReady) return false;
    auto* overlay = ui::find_document(ui::DocumentScope::Overlay);
    if (auto* top = ui::top_document()) {
        if (top != overlay && top->visible() &&
            top->scope() != ui::DocumentScope::MenuBar &&
            top->scope() != ui::DocumentScope::Prelaunch) {
            top->hide(true);
            return true;
        }
    }
    if (auto* menu = ui::find_document(ui::DocumentScope::MenuBar)) {
        if (menu->visible()) {
            menu->hide(true);
            return true;
        }
    }
    return false;
}

// Performance HUD toggle (settings.show_perf_overlay). Android has no hotkey for it.
MM3_UI_API void mm3_ui_android_set_perf_overlay(int32_t on) {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    if (!sUiReady) return;
    ui::app().settings.show_perf_overlay = on != 0 ? 1 : 0;
}

namespace {

void dump_element(Rml::Element* element, int depth) {
    if (element == nullptr || depth > 12) return;
    const Rml::Vector2f offset = element->GetAbsoluteOffset(Rml::BoxArea::Border);
    const Rml::Vector2f size = element->GetBox().GetSize(Rml::BoxArea::Border);
    const Rml::String& tag = element->GetTagName();
    const Rml::String& id = element->GetId();
    const int disp = static_cast<int>(element->GetComputedValues().display());
    __android_log_print(ANDROID_LOG_INFO, "mm3ui", "%*s<%s%s%s> off=%.0f,%.0f size=%.0fx%.0f disp=%d", depth * 2, "",
        tag.c_str(), id.empty() ? "" : " #", id.c_str(), offset.x, offset.y, size.x, size.y, disp);
    // Text content lets the layout be verified from logcat alone (no screenshot/vision path on this host).
    if (tag == "#text") {
        if (auto* text = dynamic_cast<Rml::ElementText*>(element)) {
            Rml::String value = text->GetText();
            for (char& c : value) {
                if (c == '\n' || c == '\r') c = ' ';
            }
            if (value.size() > 80) value = value.substr(0, 80) + "...";
            __android_log_print(ANDROID_LOG_INFO, "mm3ui", "%*s  text=\"%s\"", depth * 2, "", value.c_str());
        }
    }
    for (int i = 0; i < element->GetNumChildren(); ++i) {
        dump_element(element->GetChild(i), depth + 1);
    }
}

void dump_document(const char* label, ui::Document* document) {
    if (document == nullptr) {
        __android_log_print(ANDROID_LOG_INFO, "mm3ui", "layout: %s = (none)", label);
        return;
    }
    __android_log_print(ANDROID_LOG_INFO, "mm3ui", "layout: %s visible=%d scope=%d", label,
        document->visible() ? 1 : 0, int(document->scope()));
    dump_element(document->raw(), 1);
}

}  // namespace

// Layout diagnostics: element tree with absolute dp offsets/sizes, so the layout can be inspected without a screenshot.
MM3_UI_API void mm3_ui_android_dump_layout() {
    std::scoped_lock<std::recursive_mutex> lock(ui::api_mutex());
    if (!sUiReady) {
        __android_log_print(ANDROID_LOG_INFO, "mm3ui", "layout: UI not ready");
        return;
    }
    __android_log_print(ANDROID_LOG_INFO, "mm3ui", "layout: --- begin (ui_open=%d) ---",
        mm3_ui_android_is_ui_open() ? 1 : 0);
    dump_document("menu_bar", ui::find_document(ui::DocumentScope::MenuBar));
    dump_document("top", ui::top_document());
    dump_document("overlay", ui::find_document(ui::DocumentScope::Overlay));
    __android_log_print(ANDROID_LOG_INFO, "mm3ui", "layout: --- end ---");
}
#endif
