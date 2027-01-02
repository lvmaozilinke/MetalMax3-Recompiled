#include "ui.hpp"
namespace ui::developer_tools { bool open(); }
#include "../res/components/hunter-intel/hunter_intel.hpp"

#include "app.hpp"
#include "document.hpp"
#include "host.hpp"
#include "input.hpp"
#include "menu_bar.hpp"
#include "overlay.hpp"
#include "prelaunch.hpp"
#include "prompts.hpp"
#include "settings_window.hpp"
#include "ui_i18n.hpp"

#include <RmlUi/Core.h>
#include <RmlUi/Core/ElementText.h>
#include <SDL3/SDL_events.h>
#include <SDL3/SDL_video.h>

#include <algorithm>
#include <ranges>
#include <utility>

namespace ui {
namespace {

bool sInitialized = false;
bool sCheatsAxisHeld = false;
int sUiStyleInUse = 1;

bool sDevAxisHeld = false;
bool shortcut_pressed(const SDL_Event& event, const ::input::Bindings& bindings, ::input::Action action, bool& axisHeld) noexcept {
    const int slot = int(action);
    const auto& pad = bindings.pad[slot];
    using Kind = ::input::PadInput::Kind;
    switch (event.type) {
    case SDL_EVENT_KEY_DOWN:
        return !event.key.repeat && bindings.key[slot] != SDL_SCANCODE_UNKNOWN &&
               event.key.scancode == bindings.key[slot];
    case SDL_EVENT_GAMEPAD_BUTTON_DOWN:
        return pad.kind == Kind::Button && event.gbutton.button == pad.index;
    case SDL_EVENT_GAMEPAD_AXIS_MOTION:
        if (pad.kind == Kind::Axis && event.gaxis.axis == pad.index) {
            const int value = pad.positive ? event.gaxis.value : -int(event.gaxis.value);
            if (value < 12000) axisHeld = false;
            if (value >= 16384 && !axisHeld) {
                axisHeld = true;
                return true;
            }
        }
        break;
    case SDL_EVENT_GAMEPAD_REMOVED:
        axisHeld = false;
        break;
    }
    return false;
}
std::vector<std::unique_ptr<Document>> sDocumentStack;
std::vector<std::unique_ptr<Document>> sPassiveDocuments;
EventCapture sEventCapture;
std::deque<Toast> sToasts;
bool sMenuNotificationRequested = false;

struct StyleDocumentSnapshot {
    enum class Kind { MenuBar, Prelaunch, Settings, Overlay } kind;
    bool visible = false;
    bool wasVisibleBeforeCover = false;
    int tab = -1;
};

// RmlUi 会把样式表烘焙进文档，所以切换整套外观时要在下一帧重建文档。
// 这里只负责设置窗口与标题菜单互相切换时可能同时存在的文档；若有其它窗口挡住，延迟重试。
bool rebuild_documents_for_style(int desiredStyle) noexcept {
    std::vector<StyleDocumentSnapshot> snapshots;
    snapshots.reserve(sDocumentStack.size());
    for (const auto& entry : sDocumentStack) {
        Document* doc = entry.get();
        StyleDocumentSnapshot snapshot;
        snapshot.visible = doc->visible();
        snapshot.wasVisibleBeforeCover = doc->was_visible_before_cover();
        if (dynamic_cast<MenuBar*>(doc) != nullptr) {
            snapshot.kind = StyleDocumentSnapshot::Kind::MenuBar;
        } else if (dynamic_cast<Prelaunch*>(doc) != nullptr) {
            snapshot.kind = StyleDocumentSnapshot::Kind::Prelaunch;
        } else if (auto* settings = dynamic_cast<SettingsWindow*>(doc)) {
            snapshot.kind = StyleDocumentSnapshot::Kind::Settings;
            snapshot.tab = settings->active_tab_index();
        } else {
            return false;
        }
        snapshots.push_back(snapshot);
    }
    if (sPassiveDocuments.size() > 1) return false;
    for (const auto& entry : sPassiveDocuments) {
        if (dynamic_cast<Overlay*>(entry.get()) == nullptr) return false;
    }

    sUiStyleInUse = desiredStyle;
    std::vector<std::unique_ptr<Document>> rebuilt;
    rebuilt.reserve(snapshots.size());
    for (const auto& snapshot : snapshots) {
        switch (snapshot.kind) {
        case StyleDocumentSnapshot::Kind::MenuBar: {
            auto doc = std::make_unique<MenuBar>();
            doc->restore_cover_state(snapshot.wasVisibleBeforeCover);
            if (snapshot.visible) doc->show();
            rebuilt.push_back(std::move(doc));
            break;
        }
        case StyleDocumentSnapshot::Kind::Prelaunch: {
            auto doc = std::make_unique<Prelaunch>();
            doc->restore_cover_state(snapshot.wasVisibleBeforeCover);
            if (snapshot.visible) doc->show();
            rebuilt.push_back(std::move(doc));
            break;
        }
        case StyleDocumentSnapshot::Kind::Settings: {
            auto doc = std::make_unique<SettingsWindow>();
            doc->restore_cover_state(snapshot.wasVisibleBeforeCover);
            doc->silence_initial_open();
            if (snapshot.visible) doc->show();
            if (snapshot.tab >= 0) doc->set_active_tab(snapshot.tab);
            if (snapshot.visible) doc->focus();
            rebuilt.push_back(std::move(doc));
            break;
        }
        case StyleDocumentSnapshot::Kind::Overlay:
            break;
        }
    }
    std::vector<std::unique_ptr<Document>> rebuiltPassive;
    for (std::size_t i = 0; i < sPassiveDocuments.size(); ++i) {
        auto doc = std::make_unique<Overlay>();
        doc->show();
        rebuiltPassive.push_back(std::move(doc));
    }
    sDocumentStack = std::move(rebuilt);
    sPassiveDocuments = std::move(rebuiltPassive);
    input::sync_input_block();
    return true;
}

}  // namespace

bool initialize() noexcept {
    if (sInitialized) return true;
    if (!host::is_initialized()) return false;
    sUiStyleInUse = app().settings.ui_style == 2 ? 2 : 1;
    apply_scale();
    sInitialized = true;
    return true;
}

void shutdown() noexcept {
    sEventCapture = {};
    sDocumentStack.clear();
    sPassiveDocuments.clear();
    input::reset_input_state();
    input::release_input_block();
    sDevAxisHeld = sCheatsAxisHeld = false;
    sUiStyleInUse = 1;
    sInitialized = false;
}

void set_event_capture(EventCapture capture) noexcept {
    sEventCapture = std::move(capture);
}

bool handle_event(const SDL_Event& event) noexcept {
    if (!host::is_initialized()) return false;

    prompts::note_event(event);

    if (event.type == SDL_EVENT_WINDOW_DISPLAY_SCALE_CHANGED) {
        apply_scale();
    }
    if (sEventCapture && sEventCapture(event)) {
        return true;
    }

    if (app().bindings && shortcut_pressed(event, *app().bindings, ::input::Action::OpenCheats, sCheatsAxisHeld) &&
        app().telemetry.game_running && !is_prelaunch_open() &&
        (!any_document_visible() || dynamic_cast<MenuBar*>(top_document()))) {
        pop_to_or_push<SettingsWindow>([](auto& w) { w.open_cheats_tab(); });
        return true;
    }

    SDL_Event ev = event;
    if ((ev.type == SDL_EVENT_KEY_DOWN || ev.type == SDL_EVENT_KEY_UP) && app().bindings != nullptr) {
        const SDL_Scancode bound = app().bindings->key[int(::input::Action::OpenMenu)];
        if (bound != SDL_SCANCODE_F1) {
            if (ev.key.scancode == SDL_SCANCODE_F1) {
                return false;
            }
            if (bound != SDL_SCANCODE_UNKNOWN && ev.key.scancode == bound) {
                ev.key.scancode = SDL_SCANCODE_F1;
                ev.key.key = SDLK_F1;
            }
        }
    }

    const bool uiWasVisible = any_document_visible();
    if (app().bindings && shortcut_pressed(event, *app().bindings, ::input::Action::DeveloperTools, sDevAxisHeld) &&
        !uiWasVisible && app().telemetry.game_running &&
        !is_prelaunch_open() && developer_tools::open()) return true;
    if (!uiWasVisible && ev.type == SDL_EVENT_KEY_DOWN && !ev.key.repeat &&
        ev.key.scancode == SDL_SCANCODE_I && (ev.key.mod & SDL_KMOD_CTRL) &&
        app().telemetry.game_running && !is_prelaunch_open()) {
        hunter_intel::open();
        return true;
    }
    auto* top = top_document();
    const bool canOpenMenu = !uiWasVisible || (top && top->allows_menu_above());

    // Hotkey for OpenMenu (F1 or F10) when no window captures
    if (ev.type == SDL_EVENT_KEY_DOWN && !ev.key.repeat &&
        (ev.key.scancode == SDL_SCANCODE_F1 || ev.key.scancode == SDL_SCANCODE_F10) &&
        toggle_menu_bar()) {
        return true;
    }

    // Hover top edge of window during gameplay to reveal MenuBar
    if (ev.type == SDL_EVENT_MOUSE_MOTION && canOpenMenu && app().telemetry.game_running) {
        if (ev.motion.y >= 0.0f && ev.motion.y <= 14.0f) {
            if (auto* mb = dynamic_cast<MenuBar*>(find_document(DocumentScope::MenuBar))) {
                bring_document_to_front(*mb);
                mb->raw()->PullToFront();
                // 标记「由鼠标触发」:鼠标移开后菜单栏自动收起,而键盘 F1 打开时不受影响。
                mb->show_from_hover();
            } else {
                auto& doc = push_document(std::make_unique<MenuBar>(), false);
                static_cast<MenuBar&>(doc).show_from_hover();
            }
        }
    }

    // 点击菜单栏以外的空闲区域:立即收起菜单栏,并吞掉该次点击避免误触下层触摸屏
    // (设置窗口 / 弹窗在顶层时 MenuBar 不是 top_document,不会触发)。
    if (ev.type == SDL_EVENT_MOUSE_BUTTON_DOWN) {
        if (auto* mb = dynamic_cast<MenuBar*>(find_document(DocumentScope::MenuBar))) {
            if (mb->hide_on_outside_click(ev.button.x, ev.button.y)) {
                return true;
            }
        }
    }

    bool debugToastClick = false;
    if (ev.type == SDL_EVENT_MOUSE_BUTTON_DOWN || ev.type == SDL_EVENT_MOUSE_BUTTON_UP) {
        if (auto* context = host::context()) {
            for (auto* element = context->GetHoverElement(); element; element = element->GetParentNode()) {
                if (!element->HasAttribute("debug-copy")) continue;
                debugToastClick = true;
                break;
            }
        }
    }
    host::forward_event(ev);
    if (debugToastClick) return true;
    input::handle_event(ev);

    // Tell host whether UI owns this event so gameplay controls don't leak through menus
    if (uiWasVisible || any_document_visible()) {
        if (ev.type == SDL_EVENT_KEY_DOWN || ev.type == SDL_EVENT_KEY_UP ||
            ev.type == SDL_EVENT_TEXT_INPUT || ev.type == SDL_EVENT_MOUSE_BUTTON_DOWN ||
            ev.type == SDL_EVENT_MOUSE_BUTTON_UP || ev.type == SDL_EVENT_MOUSE_WHEEL) {
            return true;
        }
    }
    return false;
}

Document& push_document(std::unique_ptr<Document> doc, bool show, bool passive) noexcept {
    Document& ret = *doc;
    if (passive) {
        sPassiveDocuments.push_back(std::move(doc));
    } else {
        sDocumentStack.push_back(std::move(doc));
    }
    if (show) {
        ret.show();
    }
    input::sync_input_block();
    return ret;
}

Document& detail::pop_to_or_push_document(bool (*matches)(Document&),
    const std::function<std::unique_ptr<Document>()>& create,
    const std::function<void(Document&)>& configure) {
    Document* destination = nullptr;
    size_t destinationIndex = 0;
    for (size_t i = sDocumentStack.size(); i > 0; --i) {
        auto& document = *sDocumentStack[i - 1];
        if (!document.closed() && !document.pending_close() && matches(document)) {
            destination = &document;
            destinationIndex = i - 1;
            break;
        }
    }

    if (destination != nullptr) {
        std::vector<Document*> closing;
        for (size_t i = sDocumentStack.size(); i > destinationIndex + 1; --i) {
            closing.push_back(sDocumentStack[i - 1].get());
        }
        for (auto* document : closing) {
            if (!document->closed() && !document->pending_close()) {
                if (document->visible()) {
                    document->hide(true);
                } else {
                    document->force_hide(true);
                }
            }
        }
        configure(*destination);
    } else {
        auto document = create();
        configure(*document);
        if (auto* current = top_document()) {
            current->cover();
        }
        destination = &push_document(std::move(document), false);
    }

    destination->show();
    destination->focus();
    input::sync_input_block();
    return *destination;
}

void bring_document_to_front(Document& doc) noexcept {
    const auto it = std::ranges::find_if(
        sDocumentStack, [&doc](const auto& entry) { return entry.get() == &doc; });
    if (it == sDocumentStack.end() || std::next(it) == sDocumentStack.end()) {
        return;
    }
    auto entry = std::move(*it);
    sDocumentStack.erase(it);
    sDocumentStack.push_back(std::move(entry));
}

void uncover_top_document() noexcept {
    if (auto* doc = top_document()) {
        doc->uncover();
    }
    input::sync_input_block();
}

Document* find_document(DocumentScope scope) noexcept {
    for (auto& doc : std::views::reverse(sDocumentStack)) {
        if (!doc->closed() && doc->scope() == scope) {
            return doc.get();
        }
    }
    return nullptr;
}

void close_all_documents() noexcept {
    for (auto& doc : sDocumentStack) {
        if (!doc->closed()) {
            doc->force_hide(!doc->permanent());
        }
    }
    input::sync_input_block();
}

void close_document_if(bool (*matches)(Document&)) noexcept {
    if (!matches) return;
    bool closedAny = false;
    for (auto& doc : sDocumentStack) {
        if (doc && !doc->closed() && matches(*doc)) {
            doc->force_hide(!doc->permanent());
            closedAny = true;
        }
    }
    if (closedAny) {
        uncover_top_document();
        input::sync_input_block();
    }
}

bool any_document_visible() noexcept {
    return std::any_of(sDocumentStack.begin(), sDocumentStack.end(),
        [](const auto& doc) { return doc && doc->visible() && !doc->pending_close(); });
}

bool is_prelaunch_open() noexcept {
    return std::any_of(sDocumentStack.begin(), sDocumentStack.end(), [](const auto& doc) {
        const auto* prelaunch = dynamic_cast<const Prelaunch*>(doc.get());
        return prelaunch != nullptr && prelaunch->active();
    });
}

bool toggle_menu_bar() noexcept {
    if (is_prelaunch_open()) return false;
    const bool uiWasVisible = any_document_visible();
    auto* top = top_document();
    const bool canOpenMenu = !uiWasVisible || (top && top->allows_menu_above());
    if (auto* mb = dynamic_cast<MenuBar*>(find_document(DocumentScope::MenuBar))) {
        if (top == mb || canOpenMenu) {
            if (!mb->visible()) {
                bring_document_to_front(*mb);
                mb->raw()->PullToFront();
            }
            mb->toggle();
            return true;
        }
    } else if (canOpenMenu && app().telemetry.game_running) {
        push_document(std::make_unique<MenuBar>(), true);
        return true;
    }
    return false;
}

bool game_obscured_below(const Document& doc) noexcept {
    for (const auto& entry : sDocumentStack) {
        if (entry.get() == &doc) break;
        if (entry->active() && entry->obscures_game()) return true;
    }
    return false;
}

Document* top_document() noexcept {
    for (auto& doc : std::views::reverse(sDocumentStack)) {
        if (doc->active() && (doc->scope() != DocumentScope::MenuBar || doc->visible())) {
            return doc.get();
        }
    }
    return nullptr;
}

void update() noexcept {
    if (!host::is_initialized()) return;

    const int desiredUiStyle = app().settings.ui_style == 2 ? 2 : 1;
    if (desiredUiStyle != sUiStyleInUse) {
        rebuild_documents_for_style(desiredUiStyle);
    }
    input::update_input();
    const auto update_documents = [](auto& documents) {
        const size_t count = documents.size();
        for (size_t i = 0; i < count && i < documents.size(); ++i) {
            Document* doc = documents[i].get();
            if (doc != nullptr && !doc->closed()) {
                doc->update();
            }
        }
    };
    update_documents(sDocumentStack);
    update_documents(sPassiveDocuments);

    {
        const auto [first, last] =
            std::ranges::remove_if(sDocumentStack, [](const auto& doc) { return doc->closed(); });
        sDocumentStack.erase(first, last);
    }
    {
        const auto [first, last] =
            std::ranges::remove_if(sPassiveDocuments, [](const auto& doc) { return doc->closed(); });
        sPassiveDocuments.erase(first, last);
    }

    if (host::context() != nullptr) {
        for (auto& doc : std::views::reverse(sDocumentStack)) {
            if (doc->active() && doc->visible() && (doc->has_focus() || doc->focus())) {
                break;
            }
        }
    }

    input::sync_input_block();
}

std::string escape(std::string_view str) noexcept {
    std::string result;
    result.reserve(str.size());
    for (const char c : str) {
        switch (c) {
        case '&': result += "&amp;"; break;
        case '<': result += "&lt;"; break;
        case '>': result += "&gt;"; break;
        case '"': result += "&quot;"; break;
        default: result += c; break;
        }
    }
    return result;
}

std::string escape_lines(std::string_view str) noexcept {
    std::string result;
    size_t at = 0;
    while (at <= str.size()) {
        const size_t end = std::min(str.find('\n', at), str.size());
        if (at > 0) result += "<br/>";
        result += escape(str.substr(at, end - at));
        at = end + 1;
    }
    return result;
}

Rml::Element* append(Rml::Element* parent, const Rml::String& tag) noexcept {
    if (parent == nullptr) return nullptr;
    auto* doc = parent->GetOwnerDocument();
    if (doc == nullptr) return nullptr;
    return parent->AppendChild(doc->CreateElement(tag));
}

Rml::Element* append_text(Rml::Element* parent, const Rml::String& text) noexcept {
    if (parent == nullptr) return nullptr;
    auto* doc = parent->GetOwnerDocument();
    if (doc == nullptr) return nullptr;
    return parent->AppendChild(doc->CreateTextNode(text));
}

Rml::Element* append_text_element(Rml::Element* parent, const Rml::String& tag, const Rml::String& text) noexcept {
    auto* element = append(parent, tag);
    append_text(element, text);
    return element;
}

void clear_children(Rml::Element* parent) noexcept {
    if (parent == nullptr) return;
    while (parent->GetNumChildren() > 0) {
        parent->RemoveChild(parent->GetFirstChild());
    }
}

void set_text_content(Rml::Element* parent, const Rml::String& text) noexcept {
    if (parent == nullptr) return;
    if (!text.empty() && parent->GetNumChildren() == 1) {
        if (auto* element = dynamic_cast<Rml::ElementText*>(parent->GetFirstChild())) {
            element->SetText(text);
            return;
        }
    }
    clear_children(parent);
    if (!text.empty()) append_text(parent, text);
}

void set_display(Rml::Element* element, Rml::Style::Display display) noexcept {
    const Rml::Property value{display};
    const auto* current = element->GetLocalProperty(Rml::PropertyId::Display);
    if (current == nullptr || *current != value) {
        element->SetProperty(Rml::PropertyId::Display, value);
    }
}

NavCommand map_nav_event(const Rml::Event& event) noexcept {
    const auto key = static_cast<Rml::Input::KeyIdentifier>(
        event.GetParameter<int>("key_identifier", Rml::Input::KI_UNKNOWN));
    switch (key) {
    case Rml::Input::KeyIdentifier::KI_UP: return NavCommand::Up;
    case Rml::Input::KeyIdentifier::KI_DOWN: return NavCommand::Down;
    case Rml::Input::KeyIdentifier::KI_LEFT: return NavCommand::Left;
    case Rml::Input::KeyIdentifier::KI_RIGHT: return NavCommand::Right;
    case Rml::Input::KeyIdentifier::KI_ESCAPE: return NavCommand::Cancel;
    case Rml::Input::KeyIdentifier::KI_RETURN:
    case Rml::Input::KeyIdentifier::KI_NUMPADENTER: return NavCommand::Confirm;
    case Rml::Input::KeyIdentifier::KI_F1:
        return event.GetParameter<int>("shift_key", 0) ? NavCommand::None : NavCommand::Menu;
    case Rml::Input::KeyIdentifier::KI_NEXT: return NavCommand::Next;
    case Rml::Input::KeyIdentifier::KI_PRIOR: return NavCommand::Previous;
    default: return NavCommand::None;
    }
}

Insets safe_area_insets(Rml::Context* context) noexcept {
    if (context == nullptr) return {};
    auto* window = host::window();
    if (window == nullptr) return {};
    const host::WindowSize windowSize = host::window_size();
    if (windowSize.width == 0 || windowSize.height == 0) return {};
    SDL_Rect safeRect{};
    if (!SDL_GetWindowSafeArea(window, &safeRect)) return {};
    if (safeRect.w <= 0 || safeRect.h <= 0) return {};
    const Rml::Vector2i contextSize = context->GetDimensions();
    const float scaleX = static_cast<float>(contextSize.x) / static_cast<float>(windowSize.width);
    const float scaleY = static_cast<float>(contextSize.y) / static_cast<float>(windowSize.height);
    const float safeRight = static_cast<float>(safeRect.x + safeRect.w);
    const float safeBottom = static_cast<float>(safeRect.y + safeRect.h);
    return {
        .top = std::max(0.0f, static_cast<float>(safeRect.y)) * scaleY,
        .right = std::max(0.0f, static_cast<float>(windowSize.width) - safeRight) * scaleX,
        .bottom = std::max(0.0f, static_cast<float>(windowSize.height) - safeBottom) * scaleY,
        .left = std::max(0.0f, static_cast<float>(safeRect.x)) * scaleX,
    };
}

void push_toast(Toast toast) noexcept { sToasts.push_back(std::move(toast)); }
std::deque<Toast>& get_toasts() noexcept { return sToasts; }
void show_menu_notification() noexcept { sMenuNotificationRequested = true; }
bool consume_menu_notification_request() noexcept {
    const bool requested = sMenuNotificationRequested;
    sMenuNotificationRequested = false;
    return requested;
}

void apply_scale() noexcept {
    const float userScale = app().settings.ui_scale;
    float scale = 0.0f;
    if (userScale > 0.0f) {
        const float displayScale = host::window_size().scale;
        scale = userScale * (displayScale > 0.0f ? displayScale : 1.0f);
    }
    host::set_ui_scale(scale);
}

bool is_classic_style() noexcept {
    return sUiStyleInUse == 2;
}

void rebuild_localized_documents() noexcept {
    if (auto* mb = dynamic_cast<MenuBar*>(find_document(DocumentScope::MenuBar))) {
        mb->rebuild_tabs();
    }
    if (auto* pl = dynamic_cast<Prelaunch*>(find_document(DocumentScope::Prelaunch))) {
        pl->rebuild_text();
    }
}

}  // namespace ui
