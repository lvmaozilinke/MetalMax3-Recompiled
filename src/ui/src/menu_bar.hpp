#pragma once

#include "document.hpp"
#include "tab_bar.hpp"

#include <cstdint>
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

    // 鼠标悬停窗口顶部时由 ui.cpp 调用:标记本次弹出由鼠标触发,离开后自动收起。
    void show_from_hover();

    // 用户在菜单栏 popup 区域之外按下鼠标时由 ui.cpp 调用:立即收起菜单栏。
    // 返回 true 表示本次点击已被菜单栏消费(调用方应吞掉该事件,避免误触下层触摸屏)。
    bool hide_on_outside_click(float windowX, float windowY);

    void rebuild_tabs();

protected:
    bool handle_nav_command(Rml::Event& event, NavCommand cmd) override;

private:
    void update_hover_autohide();

    Rml::Element* mRoot = nullptr;
    std::unique_ptr<TabBar> mTabBar;
    bool mHiding = false;
    bool mRebuildPending = false;
    uint64_t mHideStartMs = 0;
    // 自动收起状态机:F1 打开时鼠标没进过菜单栏就永不自动隐藏(纯键盘操作不被打断)。
    bool mOpenedByHover = false;
    bool mMouseEnteredBar = false;
    uint64_t mAutoHideAtMs = 0;
    // 上一次观察到的联机状态,用于动态增删「发消息」页签。
    int32_t mLastWanActive = 0;
};

}  // namespace ui
