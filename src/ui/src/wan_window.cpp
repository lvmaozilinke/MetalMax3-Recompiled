#include "wan_window.hpp"

#include "app.hpp"
#include "host.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"

#include <RmlUi/Core/Elements/ElementFormControlInput.h>
#include <SDL3/SDL.h>

#include <algorithm>
#include <cctype>
#include <cstddef>
#include <cstring>
#include <format>
#include <string>
#include <string_view>

namespace ui {
namespace {

constexpr int kServerCount = 3;
constexpr int kFormatCount = 2;
constexpr int kModeCount = 5;
constexpr int kWeightCount = 5;
constexpr int kLevelCount = 5;
constexpr int kVehicleCount = 3;
constexpr std::size_t kRoomCodeLength = 6;

constexpr const char* kPresetUrls[kServerCount] = {
    "https://mm3.ffzsws.top:2053",
    "http://192.168.1.77:8787",
    "http://127.0.0.1:8787",
};

constexpr const char* kServerHosts[kServerCount] = {
    "mm3.ffzsws.top",
    "192.168.1.77",
    "127.0.0.1",
};

constexpr const char* kFormatLabels[kFormatCount] = {"团队战", "单人战"};
constexpr const char* kWeightLabels[kWeightCount] = {"无限制", "200t", "100t", "50t", "10t"};
constexpr const char* kLevelLabels[kLevelCount] = {"无限制", "LV80", "LV50", "LV20", "LV10"};
constexpr const char* kVehicleLabels[kVehicleCount] = {"无限制", "只是战车", "只是摩托"};

struct ModeOption {
    const char* id;
    const char* chip;
    const char* rule;
};

constexpr ModeOption kModeOptions[kModeCount] = {
    {"free", "无限制决斗", "重量 / 等级 / 车种均无限制，任意队伍可参战。"},
    {"free", "初心者决斗", "原版初心者规则预设，适合新手对决。"},
    {"tank_100t", "100t决斗", "战车总重量不得超过 100.00t。建房/入房自动校验队伍。"},
    {"bike_only", "摩托决斗", "仅允许摩托车类载具参战。建房/入房自动校验载具。"},
    {"free", "自定义决斗", "自由组合战车重量、等级上限与车种限制（1:1 对应原版菜单）。"},
};

Rml::String bounded_string(const char* src, std::size_t capacity) {
    if (src == nullptr) return {};
    std::size_t len = 0;
    while (len < capacity && src[len] != '\0') ++len;
    return Rml::String(src, len);
}

Rml::String trimmed(const Rml::String& value) {
    constexpr const char* kWs = " \t\r\n";
    const auto first = value.find_first_not_of(kWs);
    if (first == Rml::String::npos) return {};
    const auto last = value.find_last_not_of(kWs);
    return value.substr(first, last - first + 1);
}

void copy_fixed(char* dest, std::size_t capacity, const Rml::String& value) {
    if (dest == nullptr || capacity == 0) return;
    std::size_t len = std::min(value.size(), capacity - 1);
    while (len > 0 && (static_cast<unsigned char>(value[len]) & 0xC0u) == 0x80u) --len;
    std::memcpy(dest, value.data(), len);
    dest[len] = '\0';
}

int match_server_index(const char* server) {
    if (server == nullptr || *server == '\0') return -1;
    const std::string_view url{server};
    for (int i = 0; i < kServerCount; ++i) {
        if (url.find(kServerHosts[i]) != std::string_view::npos) return i;
    }
    return -1;
}

Rml::String server_short_label(int index) {
    switch (index) {
    case 1: return "预设: 局域网";
    case 2: return "预设: 本机";
    default: return "预设: 公网";
    }
}

Rml::String server_url_text() {
    const Rml::String url = bounded_string(app().settings.wan_server_url, sizeof(app().settings.wan_server_url));
    return url.empty() ? Rml::String(kPresetUrls[0]) : url;
}

Rml::String nickname_text() {
    return bounded_string(app().settings.wan_nickname, sizeof(app().settings.wan_nickname));
}

Rml::String server_health_text() {
    const auto& t = app().telemetry;
    if (t.wan_server_online == 1) {
        if (t.wan_server_ping_ms >= 0) return Rml::String(std::format("服务器在线 {}ms", t.wan_server_ping_ms));
        return "服务器在线";
    }
    if (t.wan_server_online < 0) return "服务器离线（请尝试关闭 VPN / 代理）";
    return "检测中...";
}

Rml::String transport_text() {
    return app().telemetry.wan_force_relay != 0
        ? "强制中继（全程经服务器转发）"
        : "自动（P2P 优先 + 中继兜底）";
}

Rml::String link_text() {
    const auto& t = app().telemetry;
    const Rml::String link = trimmed(bounded_string(t.wan_link, sizeof(t.wan_link)));
    Rml::String s = (link.empty() || link == "NONE") ? Rml::String("连接中") : link;
    if (t.wan_rtt_ms >= 0) s += std::format(" {}ms", t.wan_rtt_ms);
    return s;
}

Rml::Element* make_el(Rml::Element* parent, const char* tag, const char* className = nullptr,
    const Rml::String& text = {}) {
    if (!parent) return nullptr;
    auto* doc = parent->GetOwnerDocument();
    if (!doc) return nullptr;
    auto elem = doc->CreateElement(tag);
    auto* ptr = parent->AppendChild(std::move(elem));
    if (ptr && className && *className != '\0') ptr->SetAttribute("class", className);
    if (ptr && !text.empty()) set_text_content(ptr, text);
    return ptr;
}

Rml::ElementFormControlInput* make_input(Rml::Element* parent, const char* className,
    int maxLen, const Rml::String& value = {}, const Rml::String& placeholder = {}) {
    auto* el = make_el(parent, "input", className);
    auto* input = rmlui_dynamic_cast<Rml::ElementFormControlInput*>(el);
    if (!input) return nullptr;
    input->SetAttribute("type", "text");
    if (maxLen > 0) input->SetAttribute("maxlength", maxLen);
    if (!placeholder.empty()) input->SetAttribute("placeholder", placeholder);
    input->SetValue(value);
    return input;
}

void set_disabled_attr(Rml::Element* el, bool disabled) {
    if (!el) return;
    if (disabled) el->SetAttribute("disabled", true);
    else el->RemoveAttribute("disabled");
}

}  // namespace

WanWindow::WanWindow()
    : Window(Window::Props{
          .tabBar = false,
          .styleSheets = {"res/rml/wan.rcss"},
      }) {
    set_content([this](Rml::Element* content) { build_ui(content); });
    mLastAutoRefreshMs = SDL_GetTicks();
    // 通知宿主读取 3 槽原版电池存档并在后台预热 DS 到存档选择界面。
    app().emit(MM3_ACT_WAN_OPEN_LOBBY);
    app().emit(MM3_ACT_WAN_REFRESH_ROOMS);
}

bool WanWindow::handle_nav_command(Rml::Event& event, NavCommand cmd) {
    if (dynamic_cast<Rml::ElementFormControlInput*>(event.GetTargetElement()) != nullptr) {
        return false;
    }
    return Window::handle_nav_command(event, cmd);
}

void WanWindow::wire_text_input(Rml::ElementFormControlInput* input, std::function<void()> onCommit) {
    if (!input) return;
    mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
        input, Rml::EventId::Click, [](Rml::Event& event) { event.StopPropagation(); }));
    mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
        input, Rml::EventId::Focus, [](Rml::Event&) { host::set_input_type(host::InputType::Text); }));
    mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
        input, Rml::EventId::Keydown, [input, onCommit](Rml::Event& event) {
            const auto key = static_cast<Rml::Input::KeyIdentifier>(
                event.GetParameter<int>("key_identifier", Rml::Input::KI_UNKNOWN));
            if (key == Rml::Input::KI_ESCAPE) {
                input->Blur();
                event.StopPropagation();
            } else if (key == Rml::Input::KI_RETURN || key == Rml::Input::KI_NUMPADENTER) {
                if (onCommit) onCommit();
                event.StopPropagation();
            }
        }));
}

void WanWindow::build_ui(Rml::Element* content) {
    mRoomListeners.clear();
    mSaveListeners.clear();
    mCharListeners.clear();
    mUiListeners.clear();

#if defined(__ANDROID__) || defined(MM3_UI_ANDROID)
    auto* shell = make_el(content, "div", "wan-shell android");
#else
    auto* shell = make_el(content, "div", "wan-shell");
#endif
    build_header(shell);
    build_settings_drawer(shell);
    build_lobby_view(shell);
    build_room_view(shell);

    mLastRoomsRevision = -1;
    mLastSaveSlotsRevision = -1;
    mLastRoomStateRevision = -1;
    mLastChatRevision = -1;
    mLastInRoom = -1;
    mLastSelectedSlot = -1;
    mLastIsSingleBattle = -1;
    mLastSelectedChar = -1;
    mLastMyReady = -1;
    mLastServerOnline = -99;
    mLastForceRelay = -1;
    mLastBgState = -1;
    mLastRttMs = -99;
    mLastServerPillText.clear();
    mLastLinkText.clear();
    mLastSettingsUrl.clear();
    mLastSettingsNick.clear();
    mLastSettingsPort = -1;

    update_mode_ui();
    update_public_ui();
    update_preset_ui();
    update_transport_ui();
    sync_status_ui();
    sync_room_view_ui();
    rebuild_rooms_list();
    rebuild_save_cards();
    rebuild_single_char_chips();
    rebuild_chat_log();
}

void WanWindow::build_header(Rml::Element* shell) {
    auto* header = make_el(shell, "div", "wan-header");
    auto* left = make_el(header, "div", "wan-header-left");
    make_el(left, "span", "wan-badge-online", "ONLINE");
    mTitleText = make_el(left, "span", "wan-title", "联机大厅");
    mServerPill = make_el(left, "span", "wan-pill srv-checking", "检测中...");
    mBgPill = make_el(left, "span", "wan-pill", "原生直连就绪");

    auto* actions = make_el(header, "div", "wan-header-actions");
    mSettingsToggleBtn = make_el(actions, "button", "wan-btn wan-btn-sm", "网络设置");
    mCopyBtn = make_el(actions, "button", "wan-btn wan-btn-sm hidden", "复制房间码");
    mLeaveBtn = make_el(actions, "button", "wan-btn wan-btn-sm wan-btn-danger hidden", "离开房间");

    if (mSettingsToggleBtn) {
        mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
            mSettingsToggleBtn, Rml::EventId::Click, [this](Rml::Event&) { toggle_settings_drawer(); }));
    }
    if (mCopyBtn) {
        mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
            mCopyBtn, Rml::EventId::Click, [this](Rml::Event&) { do_copy_code(); }));
    }
    if (mLeaveBtn) {
        mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
            mLeaveBtn, Rml::EventId::Click, [this](Rml::Event&) { do_leave(); }));
    }
}

void WanWindow::build_settings_drawer(Rml::Element* shell) {
    mSettingsDrawer = make_el(shell, "div", "wan-settings-drawer hidden");

    auto* row1 = make_el(mSettingsDrawer, "div", "wan-settings-row");
    make_el(row1, "span", "wan-set-label", "昵称");
    mNickInput = make_input(row1, "wan-input wan-nick-input", 10, nickname_text(), "玩家昵称");
    wire_text_input(mNickInput, [this] {
        commit_nickname();
        if (mNickInput) mNickInput->Blur();
    });
    if (mNickInput) {
        mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
            mNickInput, Rml::EventId::Blur, [this](Rml::Event&) { commit_nickname(); }));
    }

    make_el(row1, "span", "wan-set-label-sm", "服务器端口");
    mPortInput = make_input(row1, "wan-input wan-port-input", 5,
        Rml::String(std::format("{}", app().settings.wan_udp_port)), "8788");
    wire_text_input(mPortInput, [this] {
        commit_port();
        if (mPortInput) mPortInput->Blur();
    });
    if (mPortInput) {
        mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
            mPortInput, Rml::EventId::Blur, [this](Rml::Event&) { commit_port(); }));
    }

    mPresetBtn = make_el(row1, "button", "wan-btn wan-btn-sm", "预设: 公网");
    if (mPresetBtn) {
        mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
            mPresetBtn, Rml::EventId::Click, [this](Rml::Event&) { cycle_server(); }));
    }

    auto* row2 = make_el(mSettingsDrawer, "div", "wan-settings-row");
    make_el(row2, "span", "wan-set-label", "服务器");
    mUrlInput = make_input(row2, "wan-input wan-url-input", 100, server_url_text(), kPresetUrls[0]);
#if defined(__ANDROID__) || defined(MM3_UI_ANDROID)
    if (mUrlInput) {
        mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
            mUrlInput, Rml::EventId::Click, [](Rml::Event& event) {
                event.StopPropagation();
                play_sound(kSoundClick);
                app().emit(MM3_ACT_WAN_EDIT_SERVER);
            }));
    }
#else
    wire_text_input(mUrlInput, [this] {
        commit_server_url();
        if (mUrlInput) mUrlInput->Blur();
    });
    if (mUrlInput) {
        mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
            mUrlInput, Rml::EventId::Blur, [this](Rml::Event&) { commit_server_url(); }));
    }
#endif

    mTransportBtn = make_el(row2, "button", "wan-btn wan-btn-sm wan-transport-btn", transport_text());
    if (mTransportBtn) {
        mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
            mTransportBtn, Rml::EventId::Click, [](Rml::Event&) {
                play_sound(kSoundClick);
                app().emit(MM3_ACT_WAN_TOGGLE_RELAY);
            }));
    }
}

void WanWindow::build_lobby_view(Rml::Element* shell) {
    mLobbyView = make_el(shell, "div", "wan-view");
    auto* body = make_el(mLobbyView, "div", "wan-lobby-body");
    auto* left = make_el(body, "div", "wan-lobby-left");
    auto* right = make_el(body, "div", "wan-lobby-right");

    // 左：创建房间卡片
    auto* createCard = make_el(left, "div", "wan-card wan-grow");
    auto* ch = make_el(createCard, "div", "wan-card-head");
    make_el(ch, "span", "wan-card-title", "创建新房间");
    make_el(ch, "span", "wan-card-sub", "与原版三级规则 1:1 同步");

    auto* g1 = make_el(createCard, "div", "wan-field-group");
    make_el(g1, "span", "wan-field-caption", "对战形式");
    auto* fmtRow = make_el(g1, "div", "wan-mode-chips");
    for (int i = 0; i < kFormatCount; ++i) {
        auto* btn = make_el(fmtRow, "button", "wan-format-chip", kFormatLabels[i]);
        mFormatChips[i] = btn;
        if (btn) {
            mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
                btn, Rml::EventId::Click, [this, i](Rml::Event&) { select_format(i); }));
        }
    }

    auto* g2 = make_el(createCard, "div", "wan-field-group");
    make_el(g2, "span", "wan-field-caption", "规则预设");
    auto* modeRow = make_el(g2, "div", "wan-mode-chips");
    for (int i = 0; i < kModeCount; ++i) {
        auto* btn = make_el(modeRow, "button", "wan-mode-chip", kModeOptions[i].chip);
        mModeChips[i] = btn;
        if (btn) {
            mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
                btn, Rml::EventId::Click, [this, i](Rml::Event&) { select_mode(i); }));
        }
    }

    mCustomRow = make_el(createCard, "div", "wan-custom-row hidden");
    mWeightBtn = make_el(mCustomRow, "button", "wan-btn wan-btn-sm", "重量: 无限制");
    mLevelBtn = make_el(mCustomRow, "button", "wan-btn wan-btn-sm", "等级: 无限制");
    mVehicleBtn = make_el(mCustomRow, "button", "wan-btn wan-btn-sm", "车种: 无限制");
    if (mWeightBtn) mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
        mWeightBtn, Rml::EventId::Click, [this](Rml::Event&) { cycle_custom_weight(); }));
    if (mLevelBtn) mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
        mLevelBtn, Rml::EventId::Click, [this](Rml::Event&) { cycle_custom_level(); }));
    if (mVehicleBtn) mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
        mVehicleBtn, Rml::EventId::Click, [this](Rml::Event&) { cycle_custom_vehicle(); }));

    mModeRuleBox = make_el(createCard, "div", "wan-mode-rule");

    auto* g3 = make_el(createCard, "div", "wan-field-group");
    make_el(g3, "span", "wan-field-caption", "房间名称与可见性");
    auto* nameRow = make_el(g3, "div", "wan-create-row");
    mRoomNameInput = make_input(nameRow, "wan-input wan-room-name-input", 24, "", "留空默认「昵称的房间」");
    wire_text_input(mRoomNameInput, [this] {
        if (mRoomNameInput) mRoomNameInput->Blur();
    });
    mPublicBtn = make_el(nameRow, "button", "wan-btn", "公开");
    if (mPublicBtn) mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
        mPublicBtn, Rml::EventId::Click, [this](Rml::Event&) { toggle_public(); }));

    auto* createBtn = make_el(createCard, "button", "wan-btn wan-btn-primary wan-btn-lg", "创建联机房间");
    if (createBtn) mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
        createBtn, Rml::EventId::Click, [this](Rml::Event&) { do_host(); }));

    // 右：在线房间列表
    auto* roomsCard = make_el(right, "div", "wan-card wan-grow");
    auto* rh = make_el(roomsCard, "div", "wan-card-head");
    mRoomsTitle = make_el(rh, "span", "wan-card-title", "在线房间 (0)");
    auto* rActions = make_el(rh, "div", "wan-card-head-actions");
#if defined(__ANDROID__) || defined(MM3_UI_ANDROID)
    auto* inputCodeBtn = make_el(rActions, "button", "wan-btn wan-btn-sm", "输入房间码");
    if (inputCodeBtn) mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
        inputCodeBtn, Rml::EventId::Click, [](Rml::Event&) {
            play_sound(kSoundClick);
            app().emit(MM3_ACT_WAN_JOIN_PROMPT);
        }));
#endif
    auto* pasteBtn = make_el(rActions, "button", "wan-btn wan-btn-sm", "输入/粘贴房间码");
    auto* refreshBtn = make_el(rActions, "button", "wan-btn wan-btn-sm", "刷新");
    if (pasteBtn) mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
        pasteBtn, Rml::EventId::Click, [this](Rml::Event&) { do_join_from_clipboard(); }));
    if (refreshBtn) mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
        refreshBtn, Rml::EventId::Click, [this](Rml::Event&) { do_refresh_rooms(); }));

    mRoomsList = make_el(roomsCard, "div", "wan-rooms-list");
}

void WanWindow::build_room_view(Rml::Element* shell) {
    mRoomView = make_el(shell, "div", "wan-view hidden");

    // 房间横幅
    auto* banner = make_el(mRoomView, "div", "wan-room-banner");
    auto* bLeft = make_el(banner, "div", "wan-room-banner-left");
    mRoomBannerTitle = make_el(bLeft, "span", "wan-room-banner-title", "备战房间");
    mRoomBannerCode = make_el(bLeft, "span", "wan-room-code", "[------]");
    mRoomBannerRule = make_el(bLeft, "span", "wan-room-banner-rule", "团队战 · 无限制决斗");
    mRoomLinkPill = make_el(banner, "span", "wan-pill connected", "连接中");

    // 上部：VS 双方卡片
    auto* arena = make_el(mRoomView, "div", "wan-vs-arena");

    mHostCard = make_el(arena, "div", "wan-player-card host");
    auto* hTop = make_el(mHostCard, "div", "wan-player-top");
    make_el(hTop, "span", "wan-role-tag", "房主");
    mHostNameEl = make_el(hTop, "span", "wan-player-name", "等待房主...");
    mHostReadyEl = make_el(hTop, "span", "wan-ready-badge", "未准备");
    mHostSaveEl = make_el(mHostCard, "div", "wan-player-save", "参战存档：未选择");

    make_el(arena, "div", "wan-vs-center", "VS");

    mGuestCard = make_el(arena, "div", "wan-player-card");
    auto* gTop = make_el(mGuestCard, "div", "wan-player-top");
    make_el(gTop, "span", "wan-role-tag guest", "客机");
    mGuestNameEl = make_el(gTop, "span", "wan-player-name", "等待对手加入...");
    mGuestReadyEl = make_el(gTop, "span", "wan-ready-badge", "未准备");
    mGuestSaveEl = make_el(mGuestCard, "div", "wan-player-save", "参战存档：等待加入");

    // 下部：左存档选择 + 准备按钮 / 右聊天室
    auto* lower = make_el(mRoomView, "div", "wan-room-lower");

    auto* savesCol = make_el(lower, "div", "wan-saves-col");
    auto* saveCard = make_el(savesCol, "div", "wan-card wan-grow");
    auto* sh = make_el(saveCard, "div", "wan-card-head");
    make_el(sh, "span", "wan-card-title", "选择参战存档");
    make_el(sh, "span", "wan-card-sub", "仅移动光标，点「准备」才锁定");
    mSaveCardsBox = make_el(saveCard, "div", "wan-save-cards");

    mSingleCharSection = make_el(saveCard, "div", "wan-single-char-box hidden");
    make_el(mSingleCharSection, "span", "wan-field-caption", "单人战出战角色");
    mSingleCharRow = make_el(mSingleCharSection, "div", "wan-char-chips");

    auto* footer = make_el(saveCard, "div", "wan-ready-footer");
    mReadyHintEl = make_el(footer, "span", "wan-ready-hint", "双方均准备后自动创建并进入对战！");
    mReadyBtn = make_el(footer, "button", "wan-btn wan-btn-go wan-btn-lg", "准备就绪");
    if (mReadyBtn) mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
        mReadyBtn, Rml::EventId::Click, [this](Rml::Event&) { do_toggle_ready(); }));

    auto* chatCol = make_el(lower, "div", "wan-chat-col");
    auto* chatCard = make_el(chatCol, "div", "wan-card wan-grow");
    auto* chh = make_el(chatCard, "div", "wan-card-head");
    make_el(chh, "span", "wan-card-title", "房间聊天");
    make_el(chh, "span", "wan-card-sub", "系统提示 + 实时对话");
    mChatLog = make_el(chatCard, "div", "wan-chat-log");

    auto* chatRow = make_el(chatCard, "div", "wan-chat-input-row");
    mChatInput = make_input(chatRow, "wan-input wan-chat-input", 120, "", "输入消息，回车发送...");
    wire_text_input(mChatInput, [this] { send_chat(); });
    mChatSendBtn = make_el(chatRow, "button", "wan-btn wan-btn-primary wan-btn-sm", "发送");
    if (mChatSendBtn) mUiListeners.emplace_back(std::make_unique<ScopedEventListener>(
        mChatSendBtn, Rml::EventId::Click, [this](Rml::Event&) { send_chat(); }));
}

void WanWindow::rebuild_rooms_list() {
    if (!mRoomsList) return;
    mRoomListeners.clear();
    clear_children(mRoomsList);

    const auto& a = app();
    mLastRoomsRevision = a.wan_rooms_revision;

    if (mRoomsTitle) {
        set_text_content(mRoomsTitle, Rml::String(std::format("在线房间 ({})", a.wan_rooms_count)));
    }

    if (a.wan_rooms_count <= 0) {
        make_el(mRoomsList, "div", "wan-empty",
            "暂无在线房间。\n请在左侧选择对战形式与规则后点击「创建联机房间」，列表每秒自动刷新。");
        return;
    }

    const Rml::String myCode = a.telemetry.wan_active != 0
        ? trimmed(bounded_string(a.telemetry.wan_code, sizeof(a.telemetry.wan_code)))
        : Rml::String{};

    for (int i = 0; i < a.wan_rooms_count; ++i) {
        const auto& r = a.wan_rooms[i];
        const Rml::String code = bounded_string(r.code, sizeof(r.code));
        const Rml::String name = bounded_string(r.name, sizeof(r.name));
        const Rml::String mode = bounded_string(r.mode, sizeof(r.mode));
        const Rml::String modeLabel = bounded_string(r.mode_label, sizeof(r.mode_label));
        const Rml::String modeRule = bounded_string(r.mode_rule, sizeof(r.mode_rule));
        const Rml::String hostName = bounded_string(r.host_name, sizeof(r.host_name));
        const Rml::String modeClass = mode.empty() ? Rml::String("free") : mode;
        const bool isCurrentRoom = !myCode.empty() && code == myCode;

        auto* card = make_el(mRoomsList, "div", ("wan-room-card mode-" + modeClass).c_str());
        auto* top = make_el(card, "div", "wan-room-top");
        make_el(top, "span", ("wan-mode-badge mode-" + modeClass).c_str(),
            modeLabel.empty() ? Rml::String("无限制") : modeLabel);
        make_el(top, "span", "wan-room-title", name.empty() ? Rml::String("未命名房间") : name);
        make_el(top, "span", "wan-room-code", "[" + code + "]");
        make_el(top, "span", "wan-room-count", Rml::String(std::format("{}/{}", r.players, r.max_players)));

        auto* bottom = make_el(card, "div", "wan-room-bottom");
        Rml::String meta = hostName.empty() ? Rml::String("房主：未知") : ("房主：" + hostName);
        if (!modeRule.empty()) meta += "\n规则：" + modeRule;
        make_el(bottom, "span", "wan-room-meta", meta);

        const char* btnCls = (isCurrentRoom || r.status_full != 0)
            ? "wan-btn wan-btn-sm"
            : "wan-btn wan-btn-sm wan-btn-primary";
        const char* btnLabel = isCurrentRoom
            ? (a.telemetry.wan_active == 1 ? "我的房间" : "已加入")
            : (r.status_full != 0 ? "已满" : "加入房间");
        auto* joinBtn = make_el(bottom, "button", btnCls, btnLabel);
        if (joinBtn) {
            if (isCurrentRoom || r.status_full != 0) {
                set_disabled_attr(joinBtn, true);
            } else {
                mRoomListeners.emplace_back(std::make_unique<ScopedEventListener>(
                    joinBtn, Rml::EventId::Click, [this, code, mode](Rml::Event&) {
                        do_join_room(code.c_str(), mode.c_str());
                    }));
            }
        }
    }
}

void WanWindow::rebuild_save_cards() {
    if (!mSaveCardsBox) return;
    mSaveListeners.clear();
    clear_children(mSaveCardsBox);

    const auto& a = app();
    const auto& rs = a.wan_room_state;
    mLastSaveSlotsRevision = a.wan_save_slots_revision;
    mLastSelectedSlot = rs.selected_slot;
    mLastMyReady = rs.my_ready;

    for (int i = 0; i < kWanBatterySlots; ++i) {
        const auto& s = a.wan_save_slots[i];
        const bool isSelected = (rs.selected_slot == i);
        const bool valid = s.valid != 0;

        Rml::String cls = "wan-save-card";
        if (isSelected) cls += " selected";
        if (!valid) cls += " disabled";

        auto* card = make_el(mSaveCardsBox, "div", cls.c_str());
        auto* top = make_el(card, "div", "wan-save-card-top");
        make_el(top, "span", "wan-save-title", Rml::String(std::format("存档 {}", i + 1)));
        make_el(top, "span", "wan-save-tag",
            !valid ? Rml::String("空存档")
            : (isSelected ? (rs.my_ready != 0 ? Rml::String("已锁定") : Rml::String("光标已选中"))
                          : Rml::String("点击选择")));

        if (valid) {
            const Rml::String name = bounded_string(s.name, sizeof(s.name));
            const Rml::String time = bounded_string(s.playtime, sizeof(s.playtime));
            Rml::String meta = std::format("{}  ·  LV {}  ·  {}\n战车 {} 台  ·  赏金 {} 张",
                name.empty() ? "猎人" : name.c_str(), s.level, time.c_str(), s.tanks, s.wanted);
            make_el(card, "div", "wan-save-meta", meta);
            if (rs.my_ready == 0) {
                mSaveListeners.emplace_back(std::make_unique<ScopedEventListener>(
                    card, Rml::EventId::Click, [this, i](Rml::Event&) { do_select_save(i); }));
            }
        } else {
            make_el(card, "div", "wan-save-meta", "该槽位无原版电池存档记录。");
        }
    }
}

void WanWindow::rebuild_single_char_chips() {
    if (!mSingleCharSection || !mSingleCharRow) return;
    mCharListeners.clear();
    clear_children(mSingleCharRow);

    const auto& a = app();
    const auto& rs = a.wan_room_state;
    mLastIsSingleBattle = rs.is_single_battle;
    mLastSelectedChar = rs.selected_char;

    const bool show = (rs.is_single_battle != 0);
    mSingleCharSection->SetClass("hidden", !show);
    if (!show) return;

    const int slot = std::clamp(rs.selected_slot, 0, kWanBatterySlots - 1);
    const auto& save = a.wan_save_slots[slot];
    const char* labels[3] = {
        save.char_label_0,
        save.char_label_1,
        save.char_label_2,
    };
    const int count = save.char_count > 0 ? std::clamp(save.char_count, 1, 3) : 3;

    for (int i = 0; i < count; ++i) {
        Rml::String lbl = bounded_string(labels[i], 48);
        if (lbl.empty()) {
            lbl = Rml::String(std::format("队员 {} ({}号位)", i + 1, i + 1));
        }
        const bool active = (rs.selected_char == i);
        auto* btn = make_el(mSingleCharRow, "button", active ? "wan-char-chip active" : "wan-char-chip", lbl);
        if (btn) {
            if (rs.my_ready != 0) {
                set_disabled_attr(btn, true);
            } else {
                mCharListeners.emplace_back(std::make_unique<ScopedEventListener>(
                    btn, Rml::EventId::Click, [this, i](Rml::Event&) { do_select_char(i); }));
            }
        }
    }
}

void WanWindow::rebuild_chat_log() {
    if (!mChatLog) return;
    clear_children(mChatLog);

    const auto& a = app();
    mLastChatRevision = a.wan_chat_revision;

    if (a.wan_chat_history.empty()) {
        make_el(mChatLog, "div", "wan-empty", "暂无消息。双方可以在此聊天或查看系统进出/准备提醒。");
        return;
    }

    for (const auto& msg : a.wan_chat_history) {
        const char* cls = msg.is_system ? "wan-chat-msg sys"
            : (msg.is_self ? "wan-chat-msg self" : "wan-chat-msg");
        auto* row = make_el(mChatLog, "div", cls);
        make_el(row, "span", "wan-chat-sender", msg.sender);
        make_el(row, "span", "wan-chat-text", msg.text);
    }

    mChatLog->SetScrollTop(mChatLog->GetScrollHeight());
}

void WanWindow::sync_room_view_ui() {
    const auto& a = app();
    const auto& rs = a.wan_room_state;
    const bool inRoom = rs.in_room != 0;

    if (mLastInRoom != rs.in_room) {
        mLastInRoom = rs.in_room;
        if (mLobbyView) mLobbyView->SetClass("hidden", inRoom);
        if (mRoomView) mRoomView->SetClass("hidden", !inRoom);
        if (mCopyBtn) mCopyBtn->SetClass("hidden", !inRoom);
        if (mLeaveBtn) mLeaveBtn->SetClass("hidden", !inRoom);
        if (mTitleText) set_text_content(mTitleText, inRoom ? "联机备战房间" : "联机大厅");
    }

    // 后台 DS 状态徽章
    if (mBgPill && mLastBgState != rs.bg_driver_state) {
        mLastBgState = rs.bg_driver_state;
        mBgPill->SetClass("bg-ready", rs.bg_driver_state == 2);
        mBgPill->SetClass("bg-boot", rs.bg_driver_state == 1 || rs.bg_driver_state == 3);
        const char* txt = rs.bg_driver_state == 2 ? "原生直连就绪"
            : (rs.bg_driver_state == 3 ? "正在直达对战..." : "原生直连就绪");
        set_text_content(mBgPill, txt);
    }

    if (!inRoom) return;

    const Rml::String code = bounded_string(rs.code, sizeof(rs.code));
    const Rml::String roomName = bounded_string(rs.room_name, sizeof(rs.room_name));
    const Rml::String ruleSummary = bounded_string(rs.rule_summary, sizeof(rs.rule_summary));
    const Rml::String hostName = bounded_string(rs.host_name, sizeof(rs.host_name));
    const Rml::String hostSave = bounded_string(rs.host_save, sizeof(rs.host_save));
    const Rml::String guestName = bounded_string(rs.guest_name, sizeof(rs.guest_name));
    const Rml::String guestSave = bounded_string(rs.guest_save, sizeof(rs.guest_save));
    const Rml::String statusHint = bounded_string(rs.status_hint, sizeof(rs.status_hint));

    if (mRoomBannerTitle) set_text_content(mRoomBannerTitle, roomName.empty() ? "备战房间" : roomName);
    if (mRoomBannerCode) set_text_content(mRoomBannerCode, "[" + code + "]");
    if (mRoomBannerRule) set_text_content(mRoomBannerRule, ruleSummary.empty() ? "团队战 · 无限制决斗" : ruleSummary);

    if (mHostCard) mHostCard->SetClass("ready", rs.host_ready != 0);
    if (mHostNameEl) set_text_content(mHostNameEl, hostName.empty() ? "房主" : hostName);
    if (mHostReadyEl) {
        mHostReadyEl->SetClass("on", rs.host_ready != 0);
        set_text_content(mHostReadyEl, rs.host_ready != 0 ? "已准备" : "未准备");
    }
    if (mHostSaveEl) {
        set_text_content(mHostSaveEl, hostSave.empty() ? "参战存档：未选择" : ("参战存档：" + hostSave));
    }

    if (mGuestCard) mGuestCard->SetClass("ready", rs.guest_present != 0 && rs.guest_ready != 0);
    if (mGuestNameEl) {
        set_text_content(mGuestNameEl,
            rs.guest_present == 0 ? "等待对手加入..."
            : (guestName.empty() ? "客机玩家" : guestName));
    }
    if (mGuestReadyEl) {
        const bool gReady = rs.guest_present != 0 && rs.guest_ready != 0;
        mGuestReadyEl->SetClass("on", gReady);
        set_text_content(mGuestReadyEl, rs.guest_present == 0 ? "待加入" : (gReady ? "已准备" : "未准备"));
    }
    if (mGuestSaveEl) {
        set_text_content(mGuestSaveEl,
            rs.guest_present == 0 ? "参战存档：等待加入"
            : (guestSave.empty() ? "参战存档：未选择" : ("参战存档：" + guestSave)));
    }

    if (mReadyHintEl) {
        set_text_content(mReadyHintEl,
            statusHint.empty() ? "双方均点击「准备就绪」后自动建房并进入对战！" : statusHint);
    }
    if (mReadyBtn) {
        set_text_content(mReadyBtn, rs.my_ready != 0 ? "取消准备" : "准备就绪");
        mReadyBtn->SetClass("wan-btn-go", rs.my_ready == 0);
        mReadyBtn->SetClass("wan-btn-danger", rs.my_ready != 0);
    }
}

void WanWindow::sync_status_ui() {
    const auto& t = app().telemetry;

    const Rml::String sp = server_health_text();
    if (mServerPill && (mLastServerPillText != sp || mLastServerOnline != t.wan_server_online)) {
        mLastServerPillText = sp;
        mLastServerOnline = t.wan_server_online;
        set_text_content(mServerPill, sp);
        mServerPill->SetClass("srv-online", t.wan_server_online == 1);
        mServerPill->SetClass("srv-offline", t.wan_server_online < 0);
        mServerPill->SetClass("srv-checking", t.wan_server_online == 0);
    }

    const Rml::String lk = link_text();
    if (mRoomLinkPill && (mLastLinkText != lk || mLastRttMs != t.wan_rtt_ms)) {
        mLastLinkText = lk;
        mLastRttMs = t.wan_rtt_ms;
        set_text_content(mRoomLinkPill, lk);
    }

    if (mLastForceRelay != t.wan_force_relay) {
        mLastForceRelay = t.wan_force_relay;
        update_transport_ui();
    }

    const Rml::String curUrl = server_url_text();
    if (mUrlInput && mLastSettingsUrl != curUrl) {
        mLastSettingsUrl = curUrl;
        if (mDocument && mDocument->GetContext() && mDocument->GetContext()->GetFocusElement() != mUrlInput) {
            mUrlInput->SetValue(curUrl);
        }
        update_preset_ui();
    }

    const Rml::String curNick = nickname_text();
    if (mNickInput && mLastSettingsNick != curNick) {
        mLastSettingsNick = curNick;
        if (mDocument && mDocument->GetContext() && mDocument->GetContext()->GetFocusElement() != mNickInput) {
            mNickInput->SetValue(curNick);
        }
    }

    if (mPortInput && mLastSettingsPort != app().settings.wan_udp_port) {
        mLastSettingsPort = app().settings.wan_udp_port;
        if (mDocument && mDocument->GetContext() && mDocument->GetContext()->GetFocusElement() != mPortInput) {
            mPortInput->SetValue(Rml::String(std::format("{}", mLastSettingsPort)));
        }
    }
}

void WanWindow::update_mode_ui() {
    for (int i = 0; i < kFormatCount; ++i) {
        if (mFormatChips[i]) mFormatChips[i]->SetClass("active", i == mSelectedFormatIndex);
    }
    for (int i = 0; i < kModeCount; ++i) {
        if (mModeChips[i]) mModeChips[i]->SetClass("active", i == mSelectedModeIndex);
    }
    const bool isCustom = (mSelectedModeIndex == 4);
    if (mCustomRow) mCustomRow->SetClass("hidden", !isCustom);
    if (mWeightBtn) set_text_content(mWeightBtn, Rml::String("重量: ") + kWeightLabels[mCustomWeightIndex]);
    if (mLevelBtn) set_text_content(mLevelBtn, Rml::String("等级: ") + kLevelLabels[mCustomLevelIndex]);
    if (mVehicleBtn) set_text_content(mVehicleBtn, Rml::String("车种: ") + kVehicleLabels[mCustomVehicleIndex]);
    if (mModeRuleBox) {
        Rml::String summary = Rml::String("规则：") + kFormatLabels[mSelectedFormatIndex] + " · " + kModeOptions[mSelectedModeIndex].chip;
        if (isCustom) {
            summary += Rml::String("（重量:") + kWeightLabels[mCustomWeightIndex]
                + " / 等级:" + kLevelLabels[mCustomLevelIndex]
                + " / 车种:" + kVehicleLabels[mCustomVehicleIndex] + "）";
        } else {
            summary += Rml::String(" — ") + kModeOptions[mSelectedModeIndex].rule;
        }
        set_text_content(mModeRuleBox, summary);
    }
}

void WanWindow::update_public_ui() {
    if (mPublicBtn) set_text_content(mPublicBtn, mRoomPublic ? "公开" : "私密");
}

void WanWindow::update_preset_ui() {
    if (mPresetBtn) set_text_content(mPresetBtn, server_short_label(server_index()));
}

void WanWindow::update_transport_ui() {
    if (mTransportBtn) set_text_content(mTransportBtn, transport_text());
}

void WanWindow::update() {
    if (visible()) {
        const std::uint64_t nowMs = SDL_GetTicks();
        if (nowMs - mLastAutoRefreshMs >= 1000) {
            mLastAutoRefreshMs = nowMs;
            app().emit(MM3_ACT_WAN_REFRESH_ROOMS);
        }
    }
    sync_status_ui();
    const auto& a = app();
    if (mLastRoomStateRevision != a.wan_room_state_revision) {
        mLastRoomStateRevision = a.wan_room_state_revision;
        sync_room_view_ui();
        const bool saveOrReadyChanged = mLastSelectedSlot != a.wan_room_state.selected_slot || mLastMyReady != a.wan_room_state.my_ready;
        if (saveOrReadyChanged) {
            rebuild_save_cards();
        }
        if (saveOrReadyChanged || mLastIsSingleBattle != a.wan_room_state.is_single_battle || mLastSelectedChar != a.wan_room_state.selected_char) {
            rebuild_single_char_chips();
        }
    }
    if (mRoomsList != nullptr && mLastRoomsRevision != a.wan_rooms_revision) {
        rebuild_rooms_list();
    }
    if (mSaveCardsBox != nullptr && mLastSaveSlotsRevision != a.wan_save_slots_revision) {
        rebuild_save_cards();
        rebuild_single_char_chips();
    }
    if (mChatLog != nullptr && mLastChatRevision != a.wan_chat_revision) {
        rebuild_chat_log();
    }
    Window::update();
}

int WanWindow::server_index() const {
    const int matched = match_server_index(server_url_text().c_str());
    if (matched >= 0) return matched;
    const int reported = match_server_index(app().telemetry.wan_server);
    if (reported >= 0) return reported;
    return mLocalServerIndex;
}

void WanWindow::toggle_settings_drawer() {
    play_sound(kSoundClick);
    mSettingsOpen = !mSettingsOpen;
    if (mSettingsDrawer) mSettingsDrawer->SetClass("hidden", !mSettingsOpen);
}

void WanWindow::select_format(int index) {
    if (index < 0 || index >= kFormatCount) return;
    play_sound(kSoundClick);
    mSelectedFormatIndex = index;
    update_mode_ui();
}

void WanWindow::select_mode(int index) {
    if (index < 0 || index >= kModeCount) return;
    play_sound(kSoundClick);
    mSelectedModeIndex = index;
    update_mode_ui();
}

void WanWindow::cycle_custom_weight() {
    play_sound(kSoundClick);
    mCustomWeightIndex = (mCustomWeightIndex + 1) % kWeightCount;
    update_mode_ui();
}

void WanWindow::cycle_custom_level() {
    play_sound(kSoundClick);
    mCustomLevelIndex = (mCustomLevelIndex + 1) % kLevelCount;
    update_mode_ui();
}

void WanWindow::cycle_custom_vehicle() {
    play_sound(kSoundClick);
    mCustomVehicleIndex = (mCustomVehicleIndex + 1) % kVehicleCount;
    update_mode_ui();
}

void WanWindow::toggle_public() {
    play_sound(kSoundClick);
    mRoomPublic = !mRoomPublic;
    update_public_ui();
}

void WanWindow::cycle_server() {
    play_sound(kSoundClick);
    const int next = (server_index() + 1) % kServerCount;
    mLocalServerIndex = next;
    copy_fixed(app().settings.wan_server_url, sizeof(app().settings.wan_server_url), Rml::String(kPresetUrls[next]));
    if (mUrlInput) mUrlInput->SetValue(Rml::String(kPresetUrls[next]));
    mLastSettingsUrl = Rml::String(kPresetUrls[next]);
    update_preset_ui();
    app().emit(MM3_ACT_SETTINGS_CHANGED);
}

void WanWindow::commit_nickname() {
    if (!mNickInput) return;
    const Rml::String text = trimmed(mNickInput->GetValue());
    if (text.empty()) { mNickInput->SetValue(nickname_text()); return; }
    if (text == nickname_text()) return;
    copy_fixed(app().settings.wan_nickname, sizeof(app().settings.wan_nickname), text);
    mLastSettingsNick = text;
    app().emit(MM3_ACT_SETTINGS_CHANGED);
}

void WanWindow::commit_port() {
    if (!mPortInput) return;
    const Rml::String value = mPortInput->GetValue();
    int port = 0;
    bool digits = false;
    for (const char c : value) {
        if (c < '0' || c > '9') continue;
        digits = true;
        port = std::min(port * 10 + (c - '0'), 999999);
    }
    if (!digits || port < 1 || port > 65535) {
        play_sound(kSoundWarning);
        mPortInput->SetValue(Rml::String(std::format("{}", app().settings.wan_udp_port)));
        return;
    }
    if (port == app().settings.wan_udp_port) return;
    app().settings.wan_udp_port = port;
    mLastSettingsPort = port;
    app().emit(MM3_ACT_SETTINGS_CHANGED);
}

void WanWindow::commit_server_url() {
    if (!mUrlInput) return;
    const Rml::String text = trimmed(mUrlInput->GetValue());
    if (text.empty()) { mUrlInput->SetValue(server_url_text()); return; }
    if (text == server_url_text()) return;
    copy_fixed(app().settings.wan_server_url, sizeof(app().settings.wan_server_url), text);
    mLastSettingsUrl = text;
    update_preset_ui();
    app().emit(MM3_ACT_SETTINGS_CHANGED);
}

void WanWindow::send_chat() {
    if (!mChatInput) return;
    if (app().wan_room_state.in_room == 0) return;
    const Rml::String text = trimmed(mChatInput->GetValue());
    if (text.empty()) return;
    play_sound(kSoundClick);
    app().emit(MM3_ACT_WAN_SEND_CHAT, 0, text.c_str());
    mChatInput->SetValue("");
}

void WanWindow::do_host() {
    play_sound(kSoundClick);
    const Rml::String roomName = mRoomNameInput ? trimmed(mRoomNameInput->GetValue()) : Rml::String{};
    Rml::String serverMode = kModeOptions[mSelectedModeIndex].id;
    if (mSelectedModeIndex == 4) {
        if (mCustomVehicleIndex == 2) serverMode = "bike_only";
        else if (mCustomWeightIndex == 2) serverMode = "tank_100t";
        else serverMode = "free";
    }
    const Rml::String rules = Rml::String(std::format("{},{},{},{},{}",
        mSelectedFormatIndex, mSelectedModeIndex, mCustomWeightIndex, mCustomLevelIndex, mCustomVehicleIndex));
    const Rml::String payload = serverMode
        + "|" + (mRoomPublic ? "1" : "0")
        + "|" + roomName
        + "|" + rules;
    app().emit(MM3_ACT_WAN_HOST, app().telemetry.wan_force_relay != 0 ? 1 : 0, payload.c_str());
}

void WanWindow::do_refresh_rooms() {
    play_sound(kSoundClick);
    mLastAutoRefreshMs = SDL_GetTicks();
    app().emit(MM3_ACT_WAN_REFRESH_ROOMS);
}

void WanWindow::do_join_room(const char* code, const char* mode) {
    play_sound(kSoundClick);
    if (!code || *code == '\0') return;
    Rml::String payload(code);
    if (mode && *mode != '\0') {
        payload += "|";
        payload += mode;
    }
    app().emit(MM3_ACT_WAN_JOIN, app().telemetry.wan_force_relay != 0 ? 1 : 0, payload.c_str());
}

void WanWindow::do_join_from_clipboard() {
    play_sound(kSoundClick);
    Rml::String code;
    if (char* raw = SDL_GetClipboardText()) {
        for (const char* p = raw; *p != '\0' && code.size() < kRoomCodeLength; ++p) {
            const auto ch = static_cast<unsigned char>(*p);
            if (std::isspace(ch) != 0) continue;
            if ((ch >= '0' && ch <= '9') || (ch >= 'A' && ch <= 'Z')) code.push_back(static_cast<char>(ch));
            else if (ch >= 'a' && ch <= 'z') code.push_back(static_cast<char>(ch - 'a' + 'A'));
        }
        SDL_free(raw);
    }
    if (code.size() != kRoomCodeLength) {
#if defined(__ANDROID__) || defined(MM3_UI_ANDROID)
        // Android 端 SDL_GetClipboardText 是 stub (sdl_compat_android.cpp 返回 nullptr, 没有 JNI 剪贴板桥),
        // 这里不能自己判定"剪贴板里没有房间码"。把空房间码交给宿主: AndroidUi.OnAction(WanJoin) →
        // AndroidHost.WanJoin("") 会用 Android ClipboardManager 再读一次系统剪贴板, 校验 6 位码后加入房间,
        // 成功/失败提示由宿主统一弹出 (文案与 PC 端一致)。
        app().emit(MM3_ACT_WAN_JOIN, app().telemetry.wan_force_relay != 0 ? 1 : 0, "");
        return;
#else
        play_sound(kSoundWarning);
        mm3_ui_show_toast("warning", "无法加入房间", "请先复制 6 位房间码后再试。", 2800);
        return;
#endif
    }
    app().emit(MM3_ACT_WAN_JOIN, app().telemetry.wan_force_relay != 0 ? 1 : 0, code.c_str());
}

void WanWindow::do_copy_code() {
    play_sound(kSoundClick);
    app().emit(MM3_ACT_WAN_COPY_CODE);
}

void WanWindow::do_leave() {
    play_sound(kSoundClick);
    app().emit(MM3_ACT_WAN_LEAVE);
}

void WanWindow::do_select_save(int slot) {
    if (slot < 0 || slot >= kWanBatterySlots) return;
    if (app().wan_room_state.my_ready != 0) return;
    play_sound(kSoundClick);
    app().emit(MM3_ACT_WAN_SELECT_SAVE, slot);
}

void WanWindow::do_select_char(int charSlot) {
    if (charSlot < 0 || charSlot >= 3) return;
    if (app().wan_room_state.my_ready != 0) return;
    play_sound(kSoundClick);
    app().emit(MM3_ACT_WAN_SELECT_CHAR, charSlot);
}

void WanWindow::do_toggle_ready() {
    play_sound(kSoundClick);
    const int next = app().wan_room_state.my_ready != 0 ? 0 : 1;
    app().emit(MM3_ACT_WAN_SET_READY, next);
}

}  // namespace ui
