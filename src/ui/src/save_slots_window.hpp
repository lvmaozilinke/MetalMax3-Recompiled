#pragma once

#include <cstdint>

#include "window.hpp"

namespace ui {

class Pane;

/// <summary>F1 菜单直接打开的「即时存档」窗口：8 个内存级存档槽位。</summary>
class SaveSlotsWindow final : public Window {
public:
    SaveSlotsWindow();

    void update() override;

private:
    void build_content(Rml::Element* content);
    uint64_t current_signature() const;

    Pane* mLeftPane = nullptr;
    uint64_t mSignature = 0;
    float mPendingScrollTop = -1.0f;
    int mActivePanel = 0;  // 0=手动存档, 1=自动存档
};

}  // namespace ui
