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
    };

    void check_toasts();
    void check_menu_notification();
    void update_menu_notification();
    void update_toasts();

    std::vector<DisplayedToast> mDisplayedToasts;
    Rml::Element* mMenuNotificationElement = nullptr;
    std::optional<clock::time_point> mMenuNotificationShownAt;
};

}  // namespace ui
