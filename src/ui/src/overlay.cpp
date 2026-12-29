#include "overlay.hpp"

#include "app.hpp"
#include "host.hpp"
#include "prompts.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"

#include <SDL3/SDL_gamepad.h>
#ifndef MM3_UI_ANDROID
#include <SDL3/SDL_clipboard.h>
#endif

#include <algorithm>
#include <chrono>
#include <cstddef>
#include <cstdio>
#include <format>
#include <string>
#include <string_view>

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
    <div id="wan-match-overlay" class="wan-match-overlay">
        <div class="wan-curtain-top"></div>
        <div class="wan-curtain-bottom"></div>
        <div class="wan-load-card">
            <div class="wan-load-kicker">ONLINE VERSUS // 战备同步</div>
            <div id="wan-load-title" class="wan-load-title">正在连接联机战场...</div>
            <div id="wan-load-vs" class="wan-load-vs"></div>
            <div id="wan-load-rule" class="wan-load-rule"></div>
            <div class="wan-load-step-row">
                <span id="wan-load-step" class="wan-load-step">准备进入对战模式...</span>
                <span id="wan-load-pct" class="wan-load-pct">0%</span>
            </div>
            <div class="wan-load-bar-track">
                <div id="wan-load-bar-fill" class="wan-load-bar-fill"></div>
            </div>
            <div class="wan-load-note">全自动接管原生联机流程，即将切入战场...</div>
        </div>
    </div>
    <perf-hud id="enemy-stats" style="left:16dp; right:auto; white-space:nowrap;"></perf-hud>
    <perf-hud id="perf-hud"></perf-hud>
    <menu-notif-wrap id="menu-notif-wrap"></menu-notif-wrap>
    <chat-stack id="chat-stack"></chat-stack>
    <toast-stack id="toast-stack"></toast-stack>
</body>
</rml>
)RML";

constexpr auto kMenuNotificationDuration = std::chrono::milliseconds(4500);

// 聊天小浮窗最多保留最近 3 条,再多就把最旧的一条顶掉。
constexpr std::size_t kMaxChatBubbles = 3;
constexpr auto kChatFallbackDuration = std::chrono::milliseconds(6000);
constexpr auto kChatFadeMs = std::chrono::milliseconds(260);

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

// 聊天气泡:发送者与正文一律走 append_text,避免玩家昵称/消息里的 < > & 破坏 RML 结构。
Rml::Element* create_chat_bubble(Rml::Element* parent, const Toast& toast) {
    auto* elem = append(parent, "chat-bubble");
    append_text(append(elem, "chat-sender"), toast.title);
    append_text(append(elem, "chat-text"), toast.content);
    return elem;
}

Rml::Element* create_menu_notification(Rml::Element* parent) {
    auto* elem = append(parent, "toast");
    elem->SetClass("menu-notification", true);

    std::string keyName = "F1";
    std::string keyIcon;
    if (app().bindings != nullptr) {
        const auto sc = app().bindings->key[int(::input::Action::OpenMenu)];
        std::string lbl = ::input::key_label(sc);
        if (!lbl.empty()) keyName = lbl;
        keyIcon = prompts::key_icon_path(sc);
    }
    if (keyIcon.empty()) {
        keyIcon = "res/prompts/kb_f1.png";
    }

    const prompts::DeviceKind padKind = prompts::connected_gamepad_kind();
    const bool hasPad = padKind != prompts::DeviceKind::Keyboard;

    auto* message = append(elem, "message");
    auto* row = append(message, "row");
    auto* prefix = append(row, "notification-prefix");
    append_text(prefix, i18n::pick("按 ", "按 ", "Press ", "押す: "));

    if (hasPad) {
        bool showedCustomPad = false;
        if (app().bindings != nullptr) {
            const auto& bound = app().bindings->pad[int(::input::Action::OpenMenu)];
            if (bound.kind != ::input::PadInput::Kind::None) {
                const auto icon = prompts::pad_input_icon_path(bound, padKind);
                const std::string fallback = ::input::pad_label(bound, SDL_GAMEPAD_TYPE_STANDARD);
                prompts::append_icon(prefix, icon, fallback.c_str());
                showedCustomPad = true;
            }
        }
        if (!showedCustomPad) {
            const char* zlFallback = padKind == prompts::DeviceKind::Switch ? "ZL" :
                                     padKind == prompts::DeviceKind::PlayStation ? "L2" : "LT";
            const char* zrFallback = padKind == prompts::DeviceKind::Switch ? "ZR" :
                                     padKind == prompts::DeviceKind::PlayStation ? "R2" : "RT";
            prompts::append_icon(prefix, prompts::pad_axis_icon_path(SDL_GAMEPAD_AXIS_LEFT_TRIGGER, true, padKind), zlFallback);
            append_text(prefix, "+");
            prompts::append_icon(prefix, prompts::pad_axis_icon_path(SDL_GAMEPAD_AXIS_RIGHT_TRIGGER, true, padKind), zrFallback);
        }
        append_text(prefix, " / ");
    }

    prompts::append_icon(prefix, keyIcon, keyName.c_str());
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

// 定长 char[] 字段可能被宿主完全写满而不带 '\0',按容量做有界读取。
Rml::String bounded_string(const char* src, std::size_t capacity) {
    if (src == nullptr) {
        return {};
    }
    std::size_t len = 0;
    while (len < capacity && src[len] != '\0') {
        ++len;
    }
    return Rml::String(src, len);
}

Rml::String wan_link_label(const char* link) {
    const std::string_view value{link != nullptr ? link : ""};
    if (value == "LAN_DIRECT") {
        return i18n::pick("LAN直连", "LAN直連", "LAN Direct", "LAN直結");
    }
    if (value == "P2P_DIRECT") {
        return i18n::pick("P2P直连", "P2P直連", "P2P Direct", "P2P直結");
    }
    if (value == "RELAY") {
        return i18n::pick("中继RELAY", "中繼RELAY", "Relay", "リレー");
    }
    return i18n::pick("探测中", "探測中", "Probing", "検出中");
}

Rml::String wan_quality_label(int32_t rttMs) {
    if (rttMs < 0) {
        return i18n::pick("--", "--", "--", "--");
    }
    if (rttMs < 40) {
        return i18n::pick("极佳", "極佳", "Excellent", "最高");
    }
    if (rttMs < 80) {
        return i18n::pick("良好", "良好", "Good", "良好");
    }
    if (rttMs < 150) {
        return i18n::pick("一般", "一般", "Fair", "普通");
    }
    return i18n::pick("较差", "較差", "Poor", "不良");
}

}  // namespace

Overlay::Overlay() : Document(kDocumentSource, true, DocumentScope::Overlay) {
    mEnemyStats = mDocument ? mDocument->GetElementById("enemy-stats") : nullptr;
    mPerfHudElement = mDocument ? mDocument->GetElementById("perf-hud") : nullptr;
    mChatStackElement = mDocument ? mDocument->GetElementById("chat-stack") : nullptr;
    mWanLoadOverlay = mDocument ? mDocument->GetElementById("wan-match-overlay") : nullptr;
    mWanLoadTitle = mDocument ? mDocument->GetElementById("wan-load-title") : nullptr;
    mWanLoadVs = mDocument ? mDocument->GetElementById("wan-load-vs") : nullptr;
    mWanLoadRule = mDocument ? mDocument->GetElementById("wan-load-rule") : nullptr;
    mWanLoadStep = mDocument ? mDocument->GetElementById("wan-load-step") : nullptr;
    mWanLoadPct = mDocument ? mDocument->GetElementById("wan-load-pct") : nullptr;
    mWanLoadBarFill = mDocument ? mDocument->GetElementById("wan-load-bar-fill") : nullptr;
    listen(mDocument, Rml::EventId::Click, [](Rml::Event& event) {
        for (auto* element = event.GetTargetElement(); element; element = element->GetParentNode()) {
            if (!element->HasAttribute("debug-copy")) continue;
#ifndef MM3_UI_ANDROID
            const auto text = element->GetAttribute<Rml::String>("debug-copy", "");
            if (SDL_SetClipboardText(text.c_str())) set_text_content(element->QuerySelector("copy-label"), "已复制");
#endif
            event.StopPropagation();
            break;
        }
    });
    listen(mDocument, Rml::EventId::Transitionend, [this](Rml::Event& event) {
        auto* target = event.GetTargetElement();
        if (!target || target->HasAttribute("open")) return;
        if (target == mMenuNotificationElement) {
            mMenuNotificationPendingRemoval = true;
            return;
        }
        const auto chatIt = std::find_if(
            mDisplayedChats.begin(), mDisplayedChats.end(),
            [target](const auto& d) { return d.element == target; });
        if (chatIt != mDisplayedChats.end()) {
            chatIt->pendingRemoval = true;
            return;
        }
        const auto it = std::find_if(mDisplayedToasts.begin(), mDisplayedToasts.end(),
                                     [target](const auto& d) { return d.element == target; });
        if (it != mDisplayedToasts.end()) {
            it->pendingRemoval = true;
            return;
        }
    });
}

void Overlay::update() {
    check_toasts();
    check_menu_notification();
    update_menu_notification();
    update_toasts();
    update_chats();
    update_perf_hud();
    update_wan_match_loading();
    if (mEnemyStats) {
        Rml::String rows;
        if (app().settings.enemy_stats_hud && app().telemetry.game_running) {
            int slot = 6;
            for (const auto& e : app().telemetry.enemy_stats) {
                ++slot;
                if (!e[0]) continue;
                if (rows.empty()) {
                    rows = "<div class='stat-title'><span>#</span><span>ID</span><span>HP / MAX</span>"
                           "<span>ATK</span><span>DEF</span><span>SPD</span></div>";
                }
                rows += std::format("<div><span>{}</span><span>{}</span><span>{}/{}</span>"
                                    "<span>{}</span><span>{}</span><span>{}</span></div>",
                                    slot, e[0] - 1, e[1], e[2], e[3], e[4], e[5]);
            }
        }
        if (rows != mLastStats) {
            mEnemyStats->SetClass("visible", !rows.empty());
            mEnemyStats->SetInnerRML(rows);
            mLastStats = std::move(rows);
        }
    }
    Document::update();
}

void Overlay::update_wan_match_loading() {
    if (!mWanLoadOverlay) return;
    const auto& a = app();
    const auto& st = a.wan_match_loading;

    if (mLastWanLoadRevision != a.wan_match_loading_revision) {
        mLastWanLoadRevision = a.wan_match_loading_revision;
        mLastWanLoadPhase = st.phase;
        if (st.phase == 0) {
            mWanLoadOverlay->SetClass("visible", false);
            mWanLoadOverlay->SetClass("revealing", false);
            mWanRevealStart.reset();
        } else {
            const int pct = std::clamp(st.progress, 0, 100);
            if (mWanLoadTitle) {
                const Rml::String t = bounded_string(st.title, sizeof(st.title));
                set_text_content(mWanLoadTitle, t.empty() ? Rml::String("正在连接联机战场...") : t);
            }
            if (mWanLoadVs) set_text_content(mWanLoadVs, bounded_string(st.versus_text, sizeof(st.versus_text)));
            if (mWanLoadRule) set_text_content(mWanLoadRule, bounded_string(st.rule_summary, sizeof(st.rule_summary)));
            if (mWanLoadStep) set_text_content(mWanLoadStep, bounded_string(st.step_text, sizeof(st.step_text)));
            if (mWanLoadPct) set_text_content(mWanLoadPct, Rml::String(std::format("{}%", st.phase == 2 ? 100 : pct)));
            if (mWanLoadBarFill) {
                mWanLoadBarFill->SetProperty("width", Rml::String(std::format("{}%", st.phase == 2 ? 100 : pct)));
            }
            mWanLoadOverlay->SetClass("visible", true);
            if (st.phase == 2) {
                mWanLoadOverlay->SetClass("revealing", true);
                mWanRevealStart = clock::now();
            } else {
                mWanLoadOverlay->SetClass("revealing", false);
                mWanRevealStart.reset();
            }
        }
    }

    if (mLastWanLoadPhase == 2 && mWanRevealStart.has_value()) {
        if (clock::now() - *mWanRevealStart >= std::chrono::milliseconds(650)) {
            mWanLoadOverlay->SetClass("visible", false);
            mWanLoadOverlay->SetClass("revealing", false);
            mWanRevealStart.reset();
            mLastWanLoadPhase = 0;
        }
    }
}

void Overlay::update_perf_hud() {
    if (!mPerfHudElement) return;

    static std::chrono::steady_clock::time_point s_lastHudUpdate{};
    static bool s_hudWasShown = false;
    const int32_t flags = app().settings.overlay_flags & 0x0F;
    // 叠加层总开关关掉、游戏没在跑、或 4 个显示项全部取消勾选时,连空框都不留。
    const bool show =
        app().settings.show_perf_overlay && app().telemetry.game_running &&
        (flags != 0 || app().telemetry.hd_status != 0);
    mPerfHudElement->SetClass("visible", show);
    if (!show)
    {
        s_hudWasShown = false;
        s_lastHudUpdate = {};
        return;
    }

    // Android: rebuild the HUD text at ~5 Hz instead of every present. The HUD element stays
    // visible every frame; only the numeric readout lags by <=200 ms. Calling SetInnerRML every
    // frame forced RmlUi to re-layout and re-rasterize the text on every present (the UI draw was
    // measured at ~7 ms/present; skipping it entirely would hide the HUD, this keeps the HUD).
    const auto now = std::chrono::steady_clock::now();
    if (s_hudWasShown && s_lastHudUpdate.time_since_epoch().count() != 0 &&
        now - s_lastHudUpdate < std::chrono::milliseconds(200))
    {
        return;
    }
    s_hudWasShown = true;
    s_lastHudUpdate = now;

    const auto& t = app().telemetry;
    std::string hud;

    if ((flags & 0x01) != 0) {
        hud += std::format("Win: {}x{} | 3D: {}x ({}x{})",
                           t.win_width, t.win_height,
                           t.scale_3d, t.render_width_3d, t.render_height_3d);
    }
    if ((flags & 0x02) != 0) {
        if (!hud.empty()) hud += "<br/>";
        hud += std::format("FPS: {:.1f} | Frame: {:.1f}ms (Max {:.1f}ms)",
                           t.fps, t.frame_ms, t.max_frame_ms);
    }
    if ((flags & 0x04) != 0) {
        if (!hud.empty()) hud += "<br/>";
        hud += std::format("GPU: {:.1f}ms | Mem: {}MB", t.submit_ms, t.mem_mb);
    }
    if ((flags & 0x08) != 0 && t.wan_active != 0) {
        const Rml::String link =
            wan_link_label(bounded_string(t.wan_link, sizeof(t.wan_link)).c_str());
        const std::string delay =
            t.wan_rtt_ms >= 0 ? std::format("{}ms", t.wan_rtt_ms) : std::string("--ms");
        if (!hud.empty()) hud += "<br/>";
        hud += std::format("{}: {} | {} | {}{}", i18n::pick("联机", "連線", "Online", "通信"),
                           link, delay,
                           i18n::pick("质量 ", "品質 ", "Quality ", "品質 "),
                           wan_quality_label(t.wan_rtt_ms));
    }
    // 战斗高清场景资产加载进度(宿主按开关决定是否上报;hd_status=0 时不显示)。
    if (t.hd_status != 0) {
        if (!hud.empty()) hud += "<br/>";
        const char* state = t.hd_status == 1
            ? i18n::pick("HD载入", "HD載入", "HD Loading", "HD読込")
            : i18n::pick("HD就绪", "HD就緒", "HD Ready", "HD準備完了");
        hud += std::format("{}: {}/{} | {} {} | {}ms | Cache {}MB",
                           state, t.hd_matched, t.hd_total,
                           i18n::pick("命中", "命中", "Hit", "命中"), t.hd_cache_hits,
                           i18n::pick("耗时", "耗時", "Time", "時間"), t.hd_ms,
                           t.hd_cache_mb);
    }

    if (hud.empty()) {
        // 例如只勾选了联机行但当前未联机:宁可不显示,也不留一个空框遮挡画面。
        mPerfHudElement->SetClass("visible", false);
        return;
    }
    mPerfHudElement->SetInnerRML(hud);
}

void Overlay::check_toasts() {
    auto& queue = get_toasts();
    Rml::Element* stack = mDocument ? mDocument->GetElementById("toast-stack") : nullptr;
    if (!stack) stack = mDocument;
    while (!queue.empty()) {
        Toast toast = std::move(queue.front());
        queue.pop_front();
        // 联机聊天走独立的小浮窗,不参与系统 Toast 的互相顶替。
        if (toast.type == "chat") {
            handle_chat_toast(toast);
            continue;
        }
        if (mMenuNotificationElement) {
            remove_element(mMenuNotificationElement);
            mMenuNotificationShownAt.reset();
            mMenuNotificationHideAt.reset();
            mMenuNotificationPendingRemoval = false;
        }
        // Replace existing non-menu toasts cleanly so multiple toasts never overlap on top of each other
        for (auto& existing : mDisplayedToasts) {
            remove_element(existing.element);
        }
        mDisplayedToasts.clear();
        Rml::Element* elem = create_toast(stack, toast);
        if (toast.type == "rmi-debug") {
            auto* label = append(elem, "copy-label");
            append_text(label, "复制调试信息");
            elem->SetAttribute("debug-copy", toast.content);
        }
        Rml::Element* prog = elem->QuerySelector("progress");
        elem->SetAttribute("open", true);
        mDisplayedToasts.push_back({elem, prog, clock::now(), toast.duration, false, {}});
    }
}

void Overlay::handle_chat_toast(const Toast& toast) {
    Rml::Element* stack = mChatStackElement;
    if (stack == nullptr) stack = mDocument;
    if (stack == nullptr) return;

    // 超过上限时先移除最旧的一条(连同它的淡出计时一起丢掉)。
    while (mDisplayedChats.size() >= kMaxChatBubbles) {
        remove_element(mDisplayedChats.front().element);
        mDisplayedChats.erase(mDisplayedChats.begin());
    }

    auto* elem = create_chat_bubble(stack, toast);
    elem->SetAttribute("open", true);
    const auto duration = toast.duration.count() > 0 ? toast.duration : kChatFallbackDuration;
    mDisplayedChats.push_back({elem, clock::now(), duration, false, {}});
}

void Overlay::update_chats() {
    const auto now = clock::now();
    for (auto it = mDisplayedChats.begin(); it != mDisplayedChats.end();) {
        auto& chat = *it;
        if (!chat.hiding && now - chat.shownAt >= chat.duration) {
            if (chat.element != nullptr) chat.element->RemoveAttribute("open");
            chat.hiding = true;
            chat.hideStartedAt = now;
            if (!host::animations_enabled()) {
                remove_element(chat.element);
                it = mDisplayedChats.erase(it);
                continue;
            }
        } else if (chat.pendingRemoval || (chat.hiding && now - chat.hideStartedAt >= kChatFadeMs)) {
            remove_element(chat.element);
            it = mDisplayedChats.erase(it);
            continue;
        }
        ++it;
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
    mMenuNotificationPendingRemoval = false;
}

void Overlay::update_menu_notification() {
    if (!mMenuNotificationElement || !mMenuNotificationShownAt) return;
    if (mMenuNotificationPendingRemoval) {
        remove_element(mMenuNotificationElement);
        mMenuNotificationShownAt.reset();
        mMenuNotificationHideAt.reset();
        mMenuNotificationPendingRemoval = false;
        return;
    }
    const auto now = clock::now();
    if (!mMenuNotificationHideAt && now - *mMenuNotificationShownAt >= kMenuNotificationDuration) {
        mMenuNotificationElement->RemoveAttribute("open");
        mMenuNotificationHideAt = now;
        if (!host::animations_enabled()) {
            remove_element(mMenuNotificationElement);
            mMenuNotificationShownAt.reset();
            mMenuNotificationHideAt.reset();
            mMenuNotificationPendingRemoval = false;
        }
    } else if (mMenuNotificationHideAt && now - *mMenuNotificationHideAt >= std::chrono::milliseconds(260)) {
        remove_element(mMenuNotificationElement);
        mMenuNotificationShownAt.reset();
        mMenuNotificationHideAt.reset();
        mMenuNotificationPendingRemoval = false;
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
        if (!t.hiding && t.duration.count() > 0 && elapsed >= t.duration && t.element && t.element->HasAttribute("open")) {
            t.element->RemoveAttribute("open");
            t.hiding = true;
            t.hideStartedAt = now;
            if (!host::animations_enabled()) {
                remove_element(t.element);
                it = mDisplayedToasts.erase(it);
                continue;
            }
        } else if (t.pendingRemoval || (t.hiding && now - t.hideStartedAt >= std::chrono::milliseconds(260))) {
            remove_element(t.element);
            it = mDisplayedToasts.erase(it);
            continue;
        }
        ++it;
    }
}

}  // namespace ui
