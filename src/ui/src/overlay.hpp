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
        clock::time_point hideStartedAt{};
    };

    void check_toasts();
    void check_menu_notification();
    void update_menu_notification();
    void update_toasts();
    void update_perf_hud();

    std::vector<DisplayedToast> mDisplayedToasts;
    Rml::Element* mMenuNotificationElement = nullptr;
    Rml::Element* mPerfHudElement = nullptr;
    std::optional<clock::time_point> mMenuNotificationShownAt;
    std::optional<clock::time_point> mMenuNotificationHideAt;
};

}  // namespace ui
