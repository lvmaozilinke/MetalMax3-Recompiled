#pragma once

#include "input_defs.hpp"
#include "window.hpp"

#include <array>
#include <optional>
#include <string>
#include <vector>

namespace ui {

class Pane;

class SettingsWindow final : public Window {
public:
    SettingsWindow();

    void rebuild_for_language();
    void open_cheats_tab();
    int active_tab_index() const noexcept;

    void show() override;
    void hide(bool close) override;
    void update() override;

private:
    // 「按键设置」页签内嵌的映射页面(键盘 / 手柄)。
    enum class ControlsPage { Keyboard, Gamepad };

    struct CaptureState {
        ControlsPage page;
        ::input::Action action;
        Uint64 deadlineMs = 0;
    };

    void build_tabs();
    void build_display_tab(Rml::Element* content);
    void build_quality_tab(Rml::Element* content);
    void build_experimental_tab(Rml::Element* content);
    void build_audio_tab(Rml::Element* content);
    void build_controls_tab(Rml::Element* content);
    void build_debug_tab(Rml::Element* content);
    void build_game_data_tab(Rml::Element* content);
    void build_general_tab(Rml::Element* content);
    void build_cheats_tab(Rml::Element* content);

    // 按键映射(内嵌,不再弹出独立 ControlsWindow)。
    void render_controls_page(Pane& pane, ControlsPage page);
    void refresh_controls_pane();
    void begin_capture(ControlsPage page, ::input::Action action, const Rml::String& label);
    void cancel_capture();
    bool handle_capture_event(const SDL_Event& event);

    // 调试遥测(内嵌,不再弹出独立 DebugWindow)。
    void render_debug_telemetry(Pane& pane);
    void refresh_debug_telemetry();

    // 「游戏数据」页签:实时显示背包与战车（宿主推送的 Mm3NativeGameData）。
    void render_game_data_detail(Pane& pane);
    void select_game_data(int selection);

    // 打开设置窗口那一刻的「需重启」项快照;关闭时若有变化就弹重启确认框。
    void snapshot_restart_settings();
    void show_restart_prompt();

    int32_t mInitialRenderScale3D = 0;
    int32_t mInitialHdBattleBg = 0;
    int32_t mInitialTankMenuY = 0;
    int32_t mInitialRmiWindowed = 0;
    int32_t mInitialDifficulty = 0;
    int32_t mInitialScrap = 0;
    int32_t mInitialSubjobs = 0;
    int32_t mInitialSubjobDedup = 0;
    int32_t mInitialHdDialogText = 0;
    int32_t mInitialDialogFont = 0, mInitialDialogSize = 0, mInitialDialogTint = 0;
    int32_t mInitialRmiWindowedDebug = 0;
    int32_t mInitialNpcDialogueGlyphDebug = 0;
    int32_t mInitialDisabledNpcDialogueModes = 0;
    int32_t mInitialStampShopSellUi = 0;
    int32_t mInitialStampShopSellUiDebug = 0;
    int32_t mInitialVehiclePassengers = 0;
    int32_t mInitialAllowDogVehicle = 0;
    std::array<int32_t, 15> mInitialVehicleSeatLimits{};

    ControlsPage mControlsPage = ControlsPage::Keyboard;
    std::optional<CaptureState> mCapture;
    Pane* mControlsPane = nullptr;
    Rml::Element* mDebugText = nullptr;
    Pane* mCheatLeftPane = nullptr;
    Pane* mCheatRightPane = nullptr;
    float mPendingCheatLeftScroll = -1.0f;
    float mPendingCheatRightScroll = -1.0f;
    int32_t mCheatWanState = -1;
    int mCustomCheatsRevision = -1;
    // 当前金手指页上自定义分组行的本地状态：用于开关时原地更新，避免重建整页导致滚动条跳动。
    std::vector<std::string> mCustomCheatTitles;
    std::vector<unsigned char> mCustomCheatEnabled;
    Uint64 mLastTelemetryRefreshMs = 0;
    // 游戏数据页:左栏指针、已渲染的数据版本与可见战车签名,以及当前选中项(0..3 分类,4+ 战车下标)。
    Pane* mGameDataLeftPane = nullptr;
    Pane* mGameDataRightPane = nullptr;
    int mGameDataRevision = -1;
    int mGameDataVehicleSig = -1;
    int mGameDataSelection = 0;
    // 游戏数据页筛选条件：名字/ID/介绍关键字，以及「只看带 ? 的缺字条目」开关。
    Rml::String mGameDataFilter;
    bool mGameDataOnlyMissing = false;
    // 语言切换回调里不能立刻销毁正在派发事件的按钮，推迟到下一次 update 重建。
    bool mLanguageRebuildPending = false;
};

}  // namespace ui
