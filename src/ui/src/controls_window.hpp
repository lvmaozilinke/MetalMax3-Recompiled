#pragma once

#include "input_defs.hpp"
#include "window.hpp"

#include <optional>

namespace ui {

class Pane;

class ControlsWindow final : public Window {
public:
    ControlsWindow();
    ~ControlsWindow() override;

    void update() override;

protected:
    bool consume_close_request() override;

private:
    enum class Page { Keyboard, Gamepad };

    struct CaptureState {
        Page page;
        ::input::Action action;
        Uint64 deadlineMs = 0;
    };

    void build_tab(Rml::Element* content);
    void render_page(Pane& pane, Page page);
    void begin_capture(Page page, ::input::Action action, const Rml::String& label);
    void cancel_capture();
    bool handle_capture_event(const SDL_Event& event);

    Page mPage = Page::Keyboard;
    std::optional<CaptureState> mCapture;
    Pane* mRightPane = nullptr;
};

}  // namespace ui
