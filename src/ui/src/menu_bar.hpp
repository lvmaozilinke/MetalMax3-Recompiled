#pragma once

#include "document.hpp"
#include "tab_bar.hpp"

#include <memory>

namespace ui {

class MenuBar final : public Document {
public:
    MenuBar();

    void show() override;
    void hide(bool close) override;
    void update() override;
    bool focus() override;
    bool visible() const override;
    bool permanent() const override { return true; }

    void rebuild_tabs();

protected:
    bool handle_nav_command(Rml::Event& event, NavCommand cmd) override;

private:
    Rml::Element* mRoot = nullptr;
    std::unique_ptr<TabBar> mTabBar;
    bool mHiding = false;
    bool mRebuildPending = false;
    uint64_t mHideStartMs = 0;
};

}  // namespace ui
