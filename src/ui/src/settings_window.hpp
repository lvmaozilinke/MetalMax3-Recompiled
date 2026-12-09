#pragma once

#include "window.hpp"

namespace ui {

class Pane;

class SettingsWindow final : public Window {
public:
    SettingsWindow();

    void rebuild_for_language();

private:
    void build_tabs();
    void build_video_tab(Rml::Element* content);
    void build_audio_tab(Rml::Element* content);
    void build_general_tab(Rml::Element* content);
};

}  // namespace ui
