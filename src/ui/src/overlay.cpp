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
    <perf-hud id="perf-hud"></perf-hud>
    <menu-notif-wrap id="menu-notif-wrap"></menu-notif-wrap>
    <toast-stack id="toast-stack"></toast-stack>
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
    mPerfHudElement = mDocument ? mDocument->GetElementById("perf-hud") : nullptr;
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
    update_perf_hud();
    Document::update();
}

void Overlay::update_perf_hud() {
    if (!mPerfHudElement) return;
    const bool show = app().settings.show_perf_overlay && app().telemetry.game_running;
    mPerfHudElement->SetClass("visible", show);
    if (!show) return;
    const auto& t = app().telemetry;
    char buf[320];
    std::snprintf(buf, sizeof(buf),
                  "Win: %dx%d | 3D: %dx (%dx%d)<br/>"
                  "FPS: %.1f | Frame: %.1fms (Max %.1fms)<br/>"
                  "Submit: %.1fms | Mem: %dMB",
                  t.win_width,
                  t.win_height,
                  t.scale_3d,
                  t.render_width_3d,
                  t.render_height_3d,
                  t.fps,
                  t.frame_ms,
                  t.max_frame_ms,
                  t.submit_ms,
                  t.mem_mb);
    mPerfHudElement->SetInnerRML(buf);
}

void Overlay::check_toasts() {
    auto& queue = get_toasts();
    Rml::Element* stack = mDocument ? mDocument->GetElementById("toast-stack") : nullptr;
    if (!stack) stack = mDocument;
    while (!queue.empty()) {
        Toast toast = std::move(queue.front());
        queue.pop_front();
        if (mMenuNotificationElement) {
            remove_element(mMenuNotificationElement);
            mMenuNotificationShownAt.reset();
            mMenuNotificationHideAt.reset();
        }
        // Replace existing non-menu toasts cleanly so multiple toasts never overlap on top of each other
        for (auto& existing : mDisplayedToasts) {
            remove_element(existing.element);
        }
        mDisplayedToasts.clear();
        Rml::Element* elem = create_toast(stack, toast);
        Rml::Element* prog = elem->QuerySelector("progress");
        elem->SetAttribute("open", true);
        mDisplayedToasts.push_back({elem, prog, clock::now(), toast.duration, false, {}});
    }
}

void Overlay::check_menu_notification() {
    if (!consume_menu_notification_request()) return;
    if (mMenuNotificationElement) {
        remove_element(mMenuNotificationElement);
    }
    Rml::Element* wrap = mDocument ? mDocument->GetElementById("menu-notif-wrap") : nullptr;
    if (!wrap) wrap = mDocument;
    mMenuNotificationElement = create_menu_notification(wrap);
    mMenuNotificationElement->SetAttribute("open", true);
    mMenuNotificationShownAt = clock::now();
    mMenuNotificationHideAt.reset();
}

void Overlay::update_menu_notification() {
    if (!mMenuNotificationElement || !mMenuNotificationShownAt) return;
    const auto now = clock::now();
    if (!mMenuNotificationHideAt && now - *mMenuNotificationShownAt >= kMenuNotificationDuration) {
        mMenuNotificationElement->RemoveAttribute("open");
        mMenuNotificationHideAt = now;
        if (!host::animations_enabled()) {
            remove_element(mMenuNotificationElement);
            mMenuNotificationShownAt.reset();
            mMenuNotificationHideAt.reset();
        }
    } else if (mMenuNotificationHideAt && now - *mMenuNotificationHideAt >= std::chrono::milliseconds(260)) {
        remove_element(mMenuNotificationElement);
        mMenuNotificationShownAt.reset();
        mMenuNotificationHideAt.reset();
    }
}

void Overlay::update_toasts() {
    const auto now = clock::now();
    for (auto it = mDisplayedToasts.begin(); it != mDisplayedToasts.end();) {
        auto& t = *it;
        const auto elapsed = now - t.shownAt;
        if (!t.hiding && t.progress && t.duration.count() > 0) {
            float rem = 1.0f - float(elapsed.count()) / float(t.duration.count());
            t.progress->SetAttribute("value", std::clamp(rem, 0.0f, 1.0f));
        }
        if (!t.hiding && elapsed >= t.duration && t.element && t.element->HasAttribute("open")) {
            t.element->RemoveAttribute("open");
            t.hiding = true;
            t.hideStartedAt = now;
            if (!host::animations_enabled()) {
                remove_element(t.element);
                it = mDisplayedToasts.erase(it);
                continue;
            }
        } else if (t.hiding && now - t.hideStartedAt >= std::chrono::milliseconds(260)) {
            remove_element(t.element);
            it = mDisplayedToasts.erase(it);
            continue;
        }
        ++it;
    }
}

}  // namespace ui
