#pragma once

#include "window.hpp"

namespace ui {

class Pane;

class DebugWindow final : public Window {
public:
    DebugWindow();

    void update() override;

private:
    void build_tab(Rml::Element* content);
    void refresh_telemetry();

    Pane* mLeftPane = nullptr;
    Rml::Element* mRightDetail = nullptr;
};

}  // namespace ui
