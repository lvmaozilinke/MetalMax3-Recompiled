#pragma once

#include "window.hpp"

#include <cstdint>
#include <memory>
#include <string>
#include <vector>

namespace Rml {
class ElementFormControlInput;
}

namespace ui {

// 广域网联机(Online)双视图面板：
//   视图 A「联机大厅」（未进房）：创建房间（完整原版三级规则） + 在线房间列表 + 可折叠网络设置
//   视图 B「备战房间」（已进房）：房主 VS 客机双卡（同步显示双方参战存档与准备状态）
//                               + 外部 1~3 号原版电池存档选择（联动后台 DS 光标）+ 准备就绪 + 房间聊天
class WanWindow final : public Window {
public:
    WanWindow();

    void update() override;

protected:
    bool handle_nav_command(Rml::Event& event, NavCommand cmd) override;

private:
    void build_ui(Rml::Element* content);
    void build_header(Rml::Element* shell);
    void build_settings_drawer(Rml::Element* shell);
    void build_lobby_view(Rml::Element* shell);
    void build_room_view(Rml::Element* shell);

    void rebuild_rooms_list();
    void rebuild_save_cards();
    void rebuild_single_char_chips();
    void rebuild_chat_log();
    void sync_status_ui();
    void sync_room_view_ui();
    void update_mode_ui();
    void update_public_ui();
    void update_preset_ui();
    void update_transport_ui();

    void wire_text_input(Rml::ElementFormControlInput* input, std::function<void()> onCommit);

    int server_index() const;
    void select_format(int index);
    void select_mode(int index);
    void cycle_custom_weight();
    void cycle_custom_level();
    void cycle_custom_vehicle();
    void toggle_public();
    void toggle_settings_drawer();
    void cycle_server();
    void commit_nickname();
    void commit_port();
    void commit_server_url();
    void send_chat();

    void do_host();
    void do_refresh_rooms();
    void do_join_room(const char* code, const char* mode);
    void do_join_from_clipboard();
    void do_copy_code();
    void do_leave();
    void do_select_save(int slot);
    void do_select_char(int charSlot);
    void do_toggle_ready();

    // 顶部栏
    Rml::Element* mTitleText = nullptr;
    Rml::Element* mServerPill = nullptr;
    Rml::Element* mBgPill = nullptr;
    Rml::Element* mSettingsToggleBtn = nullptr;
    Rml::Element* mCopyBtn = nullptr;
    Rml::Element* mLeaveBtn = nullptr;

    // 折叠网络设置
    Rml::Element* mSettingsDrawer = nullptr;
    Rml::Element* mPresetBtn = nullptr;
    Rml::ElementFormControlInput* mNickInput = nullptr;
    Rml::ElementFormControlInput* mPortInput = nullptr;
    Rml::ElementFormControlInput* mUrlInput = nullptr;
    Rml::Element* mTransportBtn = nullptr;

    // 两大视图
    Rml::Element* mLobbyView = nullptr;
    Rml::Element* mRoomView = nullptr;

    // 大厅：创建房间
    Rml::Element* mFormatChips[2]{};
    Rml::Element* mModeChips[5]{};
    Rml::Element* mCustomRow = nullptr;
    Rml::Element* mWeightBtn = nullptr;
    Rml::Element* mLevelBtn = nullptr;
    Rml::Element* mVehicleBtn = nullptr;
    Rml::Element* mModeRuleBox = nullptr;
    Rml::ElementFormControlInput* mRoomNameInput = nullptr;
    Rml::Element* mPublicBtn = nullptr;

    // 大厅：房间列表
    Rml::Element* mRoomsTitle = nullptr;
    Rml::Element* mRoomsList = nullptr;

    // 备战房间：横幅与 VS 双卡
    Rml::Element* mRoomBannerTitle = nullptr;
    Rml::Element* mRoomBannerCode = nullptr;
    Rml::Element* mRoomBannerRule = nullptr;
    Rml::Element* mRoomLinkPill = nullptr;

    Rml::Element* mHostCard = nullptr;
    Rml::Element* mHostNameEl = nullptr;
    Rml::Element* mHostReadyEl = nullptr;
    Rml::Element* mHostSaveEl = nullptr;

    Rml::Element* mGuestCard = nullptr;
    Rml::Element* mGuestNameEl = nullptr;
    Rml::Element* mGuestReadyEl = nullptr;
    Rml::Element* mGuestSaveEl = nullptr;

    // 备战房间：存档选择与准备按钮
    Rml::Element* mSaveCardsBox = nullptr;
    Rml::Element* mSingleCharSection = nullptr;
    Rml::Element* mSingleCharRow = nullptr;
    Rml::Element* mReadyHintEl = nullptr;
    Rml::Element* mReadyBtn = nullptr;

    // 备战房间：聊天
    Rml::Element* mChatLog = nullptr;
    Rml::ElementFormControlInput* mChatInput = nullptr;
    Rml::Element* mChatSendBtn = nullptr;

    // 监听器集合
    std::vector<std::unique_ptr<ScopedEventListener>> mRoomListeners;
    std::vector<std::unique_ptr<ScopedEventListener>> mSaveListeners;
    std::vector<std::unique_ptr<ScopedEventListener>> mCharListeners;
    std::vector<std::unique_ptr<ScopedEventListener>> mUiListeners;

    // 本地状态
    bool mSettingsOpen = false;
    int mLocalServerIndex = 0;
    int mSelectedFormatIndex = 0;
    int mSelectedModeIndex = 0;
    int mCustomWeightIndex = 0;
    int mCustomLevelIndex = 0;
    int mCustomVehicleIndex = 0;
    bool mRoomPublic = true;

    int mLastRoomsRevision = -1;
    int mLastSaveSlotsRevision = -1;
    int mLastRoomStateRevision = -1;
    int mLastChatRevision = -1;
    int mLastInRoom = -1;
    int mLastSelectedSlot = -1;
    int mLastIsSingleBattle = -1;
    int mLastSelectedChar = -1;
    int mLastMyReady = -1;
    int mLastServerOnline = -99;
    int mLastForceRelay = -1;
    int mLastBgState = -1;
    int mLastRttMs = -99;
    std::uint64_t mLastAutoRefreshMs = 0;
    Rml::String mLastServerPillText;
    Rml::String mLastLinkText;
    Rml::String mLastSettingsUrl;
    Rml::String mLastSettingsNick;
    int mLastSettingsPort = -1;
};

}  // namespace ui
