#pragma once

#include "document.hpp"
#include "ui.hpp"

#include <chrono>
#include <optional>
#include <vector>

namespace ui {

class Overlay final : public Document {
public:
    Overlay();

    void update() override;

private:
    struct DisplayedToast {
        Rml::Element* element = nullptr;
        Rml::Element* progress = nullptr;
        clock::time_point shownAt{};
        clock::duration duration{};
        bool hiding = false;
        bool pendingRemoval = false;
        clock::time_point hideStartedAt{};
    };

    // 联机聊天小浮窗:与系统 Toast 完全独立,最多同时保留 kMaxChatBubbles 条。
    struct DisplayedChat {
        Rml::Element* element = nullptr;
        clock::time_point shownAt{};
        clock::duration duration{};
        bool hiding = false;
        bool pendingRemoval = false;
        clock::time_point hideStartedAt{};
    };

    void check_toasts();
    void check_menu_notification();
    void update_menu_notification();
    void update_toasts();
    void handle_chat_toast(const Toast& toast);
    void update_chats();
    void update_perf_hud();
    void update_wan_match_loading();

    std::vector<DisplayedToast> mDisplayedToasts;
    std::vector<DisplayedChat> mDisplayedChats;
    Rml::Element* mMenuNotificationElement = nullptr;
    Rml::Element* mEnemyStats = nullptr;
    Rml::String mLastStats;
    Rml::Element* mPerfHudElement = nullptr;
    Rml::Element* mChatStackElement = nullptr;
    Rml::Element* mWanLoadOverlay = nullptr;
    Rml::Element* mWanLoadTitle = nullptr;
    Rml::Element* mWanLoadVs = nullptr;
    Rml::Element* mWanLoadRule = nullptr;
    Rml::Element* mWanLoadStep = nullptr;
    Rml::Element* mWanLoadPct = nullptr;
    Rml::Element* mWanLoadBarFill = nullptr;
    int mLastWanLoadRevision = -1;
    int mLastWanLoadPhase = 0;
    std::optional<clock::time_point> mWanRevealStart;
    std::optional<clock::time_point> mMenuNotificationShownAt;
    std::optional<clock::time_point> mMenuNotificationHideAt;
    bool mMenuNotificationPendingRemoval = false;
};

}  // namespace ui
