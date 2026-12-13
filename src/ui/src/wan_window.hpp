#pragma once

#include "window.hpp"

namespace ui {

class Pane;
class ControlledSelectButton;

// 广域网联机(Online)面板:纯 UI 视图 + 动作派发,网络实现完全由宿主(C#)负责。
// 所有连接状态均通过 Mm3DebugTelemetry 的 wan_* 字段回读,本窗口不持有任何连接状态;
// 昵称 / 服务器地址 / UDP 端口则回写 Mm3UiSettings 并 emit MM3_ACT_SETTINGS_CHANGED。
class WanWindow final : public Window {
public:
    WanWindow();

    void update() override;

private:
    void build_tab(Rml::Element* content);
    void refresh_status_row();

    // 快捷预设服务器序号(0=公网, 1=局域网, 2=本机),以 settings.wan_server_url / 宿主回报为准。
    int server_index() const;
    void cycle_server();

    void do_host();
    void do_join_from_clipboard();
    void do_copy_code();
    void do_leave();

    Pane* mLeftPane = nullptr;
    ControlledSelectButton* mStatusRow = nullptr;
    ControlledSelectButton* mPresetRow = nullptr;
    ControlledSelectButton* mTransportRow = nullptr;
    // 宿主尚未回报或用户手填了自定义地址时,用本地记录保持点击循环的连续性。
    int mLocalServerIndex = 0;
};

}  // namespace ui
