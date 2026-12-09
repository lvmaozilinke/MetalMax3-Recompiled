#include "overlay.hpp"

#include "app.hpp"
#include "host.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"

#include <SDL3/SDL_gamepad.h>

#include <algorithm>
#include <string>

namespace ui {
namespace {

const Rml::String kDocumentSource = R"RML(
<rml>
<head>
    <link type="text/rcss" href="res/rml/theme.rcss" />
    <link type="text/rcss" href="res/rml/global.rcss" />
    <link type="text/rcss" href="res/rml/overlay.rcss" />
</head>
<body>
</body>
</rml>
)RML";

constexpr auto kMenuNotificationDuration = std::chrono::milliseconds(3000);

Rml::Element* create_toast(Rml::Element* parent, const Toast& toast) {
    auto* elem = append(parent, "toast");
    if (!toast.type.empty()) {
        elem->SetClass(toast.type, true);
    }
    {
        auto* heading = append(elem, "heading");
        append_text(append(heading, "toast-title"), toast.title);
        if (toast.type == "warning") {
            auto* icon = append(heading, "icon");
            icon->SetClass("warning", true);
        }
    }
    {
        auto* message = append(elem, "message");
        append_text(append(message, "toast-message-text"), toast.content);
    }
    {
        auto* progress = append(elem, "progress");
        progress->SetAttribute("value", 1.f);
    }
    return elem;
}

Rml::Element* create_menu_notification(Rml::Element* parent) {
    auto* elem = append(parent, "toast");
    elem->SetClass("menu-notification", true);

    std::string keyName = "F1";
    if (app().bindings != nullptr) {
        const auto sc = app().bindings->key[int(::input::Action::OpenMenu)];
        std::string lbl = ::input::key_label(sc);
        if (!lbl.empty()) keyName = lbl;
    }

    auto* message = append(elem, "message");
    auto* row = append(message, "row");
    auto* prefix = append(row, "notification-prefix");
    append_text(prefix, i18n::pick("按 ", "按 ", "Press ", "押す: "));
    append_text(append(prefix, "b"), keyName);
    append_text(prefix, i18n::pick(" 或鼠标移至顶部", " 或滑鼠移至頂部", " or move mouse to top", " / 上端カーソルで"));
    append_text(append(row, "notification-action"),
                i18n::pick(" 打开菜单", " 開啟選單", " to open menu", " メニューを開く"));

    return elem;
}

void remove_element(Rml::Element*& elem) noexcept {
    if (!elem) return;
    if (auto* parent = elem->GetParentNode()) parent->RemoveChild(elem);
    elem = nullptr;
}

}  // namespace

Overlay::Overlay() : Document(kDocumentSource, true, DocumentScope::Overlay) {
    listen(mDocument, Rml::EventId::Transitionend, [this](Rml::Event& event) {
        auto* target = event.GetTargetElement();
        if (!target || target->HasAttribute("open")) return;
        if (target == mMenuNotificationElement) {
            remove_element(mMenuNotificationElement);
            mMenuNotificationShownAt.reset();
            return;
        }
        const auto it = std::find_if(mDisplayedToasts.begin(), mDisplayedToasts.end(),
                                     [target](const auto& d) { return d.element == target; });
        if (it != mDisplayedToasts.end()) {
            remove_element(it->element);
            mDisplayedToasts.erase(it);
        }
    });
}

void Overlay::update() {
    check_toasts();
    check_menu_notification();
    update_menu_notification();
    update_toasts();
    Document::update();
}

void Overlay::check_toasts() {
    auto& queue = get_toasts();
    while (!queue.empty()) {
        Toast toast = std::move(queue.front());
        queue.pop_front();
        Rml::Element* elem = create_toast(mDocument, toast);
        Rml::Element* prog = elem->QuerySelector("progress");
        elem->SetAttribute("open", true);
        mDisplayedToasts.push_back({elem, prog, clock::now(), toast.duration});
    }
}

void Overlay::check_menu_notification() {
    if (!consume_menu_notification_request()) return;
    if (mMenuNotificationElement) {
        remove_element(mMenuNotificationElement);
    }
    mMenuNotificationElement = create_menu_notification(mDocument);
    mMenuNotificationElement->SetAttribute("open", true);
    mMenuNotificationShownAt = clock::now();
}

void Overlay::update_menu_notification() {
    if (!mMenuNotificationElement || !mMenuNotificationShownAt) return;
    if (clock::now() - *mMenuNotificationShownAt >= kMenuNotificationDuration) {
        mMenuNotificationElement->RemoveAttribute("open");
    }
}

void Overlay::update_toasts() {
    const auto now = clock::now();
    for (auto& t : mDisplayedToasts) {
        const auto elapsed = now - t.shownAt;
        if (t.progress && t.duration.count() > 0) {
            float rem = 1.0f - float(elapsed.count()) / float(t.duration.count());
            t.progress->SetAttribute("value", std::clamp(rem, 0.0f, 1.0f));
        }
        if (elapsed >= t.duration && t.element && t.element->HasAttribute("open")) {
            t.element->RemoveAttribute("open");
        }
    }
}

}  // namespace ui
