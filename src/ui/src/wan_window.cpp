#include "wan_window.hpp"

#include "app.hpp"
#include "button.hpp"
#include "component.hpp"
#include "pane.hpp"
#include "select_button.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"

#include <SDL3/SDL.h>

#include <cctype>
#include <cstddef>
#include <format>
#include <functional>
#include <string_view>
#include <utility>

namespace ui {
namespace {

constexpr int kServerCount = 3;
constexpr std::size_t kRoomCodeLength = 6;

// 与宿主约定的三种中继服务器主机名,用于把回传的 wan_server 规范化回序号 0/1/2。
constexpr const char* kServerHosts[kServerCount] = {
    "ffzsws.top",
    "192.168.1.77",
    "127.0.0.1",
};

// 定长 char[] 字段可能被宿主完全写满而不带 '\0',这里按容量做有界读取。
Rml::String bounded_string(const char* src, std::size_t capacity) {
    if (src == nullptr) {
        return {};
    }
    std::size_t len = 0;
    while (len < capacity && src[len] != '\0') {
        ++len;
    }
    return Rml::String(src, len);
}

Rml::String trimmed(const Rml::String& value) {
    constexpr const char* kWs = " \t\r\n";
    const auto first = value.find_first_not_of(kWs);
    if (first == Rml::String::npos) {
        return {};
    }
    const auto last = value.find_last_not_of(kWs);
    return value.substr(first, last - first + 1);
}

int match_server_index(const char* server) {
    if (server == nullptr || *server == '\0') {
        return -1;
    }
    const std::string_view url{server};
    for (int i = 0; i < kServerCount; ++i) {
        if (url.find(kServerHosts[i]) != std::string_view::npos) {
            return i;
        }
    }
    return -1;
}

Rml::String server_label(int index) {
    switch (index) {
    case 1:
        return i18n::pick("局域网 192.168.1.77", "區域網路 192.168.1.77", "LAN 192.168.1.77",
            "LAN 192.168.1.77");
    case 2:
        return i18n::pick("本机 127.0.0.1", "本機 127.0.0.1", "Local 127.0.0.1",
            "ローカル 127.0.0.1");
    default:
        break;
    }
    return i18n::pick("公网 ffzsws.top", "公網 ffzsws.top", "Public ffzsws.top",
        "公開 ffzsws.top");
}

// "未连接" 或 "房主 [ABC123] · RELAY (12ms)" / "客机 [ABC123] · P2P_DIRECT (4ms)"
Rml::String status_text() {
    const auto& t = app().telemetry;
    if (t.wan_active == 0) {
        return i18n::pick("未连接", "未連線", "Disconnected", "未接続");
    }

    Rml::String text = (t.wan_active == 1) ? Rml::String(i18n::pick("房主", "房主", "Host", "ホスト"))
                                           : Rml::String(i18n::pick("客机", "客機", "Guest", "ゲスト"));

    const Rml::String code = trimmed(bounded_string(t.wan_code, sizeof(t.wan_code)));
    if (!code.empty()) {
        text += " [";
        text += code;
        text += "]";
    }

    const Rml::String link = trimmed(bounded_string(t.wan_link, sizeof(t.wan_link)));
    if (!link.empty() && link != "NONE") {
        text += " · ";
        text += link;
    }

    if (t.wan_rtt_ms >= 0) {
        text += std::format(" ({}ms)", t.wan_rtt_ms);
    }
    return text;
}

Rml::String transport_text() {
    const auto& t = app().telemetry;
    if (t.wan_force_relay != 0) {
        return i18n::pick("强制中继", "強制中繼", "Force Relay", "リレー強制");
    }
    return i18n::pick("自动 (P2P优先+中继兜底)", "自動 (P2P優先+中繼兜底)",
        "Auto (P2P first, relay fallback)", "自動 (P2P優先+リレー)");
}

}  // namespace

WanWindow::WanWindow() {
    add_tab(i18n::pick("广域网联机", "廣域網路連線", "Online", "オンライン"),
            [this](Rml::Element* content) { build_tab(content); });
}

void WanWindow::build_tab(Rml::Element* content) {
    auto& left = add_child<Pane>(content, Pane::Type::Controlled);
    auto& right = add_child<Pane>(content, Pane::Type::Uncontrolled);
    mLeftPane = &left;

    auto set_help = [&right](const Rml::String& text) {
        clear_children(right.root());
        auto* div = append(right.root(), "pane-description");
        if (div) div->SetInnerRML(text);
    };

    // 悬停/聚焦时在右栏显示该条目的中文操作说明(与调试面板一致)。
    auto bind_help = [set_help](Component& component, Rml::String help) {
        component.listen(component.root(), Rml::EventId::Focus,
            [set_help, help](Rml::Event&) { set_help(help); });
        component.listen(component.root(), Rml::EventId::Mouseover,
            [set_help, help](Rml::Event&) { set_help(help); });
    };

    // 1. 联机状态:只读,每帧由 update() / ControlledSelectButton 刷新。
    mStatusRow = &left.add_select_button({
        .key = i18n::pick("联机状态", "連線狀態", "Connection", "接続状態"),
        .getValue = [] { return status_text(); },
        .submit = false,
    });
    bind_help(*mStatusRow,
        i18n::pick("当前广域网会话状态:未连接 / 房主 / 客机,并显示 6 位房间码、链路类型(LAN_DIRECT / P2P_DIRECT / RELAY)与实测往返延迟。",
            "目前廣域網路工作階段狀態:未連線 / 房主 / 客機,並顯示 6 位房間碼、連線類型(LAN_DIRECT / P2P_DIRECT / RELAY)與實測往返延遲。",
            "Current session state (idle / host / guest) with the 6-digit room code, link type (LAN_DIRECT / P2P_DIRECT / RELAY) and measured round-trip latency.",
            "現在のセッション状態(未接続／ホスト／ゲスト)、6桁ルームコード、リンク種別(LAN_DIRECT / P2P_DIRECT / RELAY)、往復遅延を表示します。"));

    // 2. 服务器地址:点击循环切换 公网 → 局域网 → 本机。
    mServerRow = &left.add_select_button({
        .key = i18n::pick("服务器地址", "伺服器位址", "Server", "サーバー"),
        .getValue = [this] { return server_label(server_index()); },
    });
    mServerRow->on_pressed([this] { cycle_server(); });
    bind_help(*mServerRow,
        i18n::pick("点击循环切换联机服务器:公网 ffzsws.top:8787(跨网络可用)、局域网 192.168.1.77:8787(同一路由器下延迟最低)、本机 127.0.0.1:8787(单机双开调试)。切换服务器会断开当前房间。",
            "點擊循環切換連線伺服器:公網 ffzsws.top:8787(跨網路可用)、區域網路 192.168.1.77:8787(同一路由器下延遲最低)、本機 127.0.0.1:8787(單機雙開除錯)。切換伺服器會斷開目前房間。",
            "Click to cycle the relay server: public ffzsws.top:8787 (works across networks), LAN 192.168.1.77:8787 (lowest latency on one router), local 127.0.0.1:8787 (dual-instance testing). Switching drops the current room.",
            "クリックでサーバーを切り替えます:公開 ffzsws.top:8787、LAN 192.168.1.77:8787(同一ルーター内で最低遅延)、ローカル 127.0.0.1:8787(二重起動テスト)。切り替えると現在のルームは切断されます。"));

    // 3. 传输模式:自动打洞优先 / 强制中继。
    mTransportRow = &left.add_select_button({
        .key = i18n::pick("传输模式", "傳輸模式", "Transport", "転送モード"),
        .getValue = [] { return transport_text(); },
    });
    mTransportRow->on_pressed([this] {
        play_sound(kSoundClick);
        app().emit(MM3_ACT_WAN_TOGGLE_RELAY);
    });
    bind_help(*mTransportRow,
        i18n::pick("自动模式:优先尝试 NAT 打洞建立 P2P 直连(P2P_DIRECT),失败时自动回落到中继(RELAY)。强制中继:全程由服务器转发,最稳定但延迟略高,适合打洞失败的对称 NAT。",
            "自動模式:優先嘗試 NAT 打洞建立 P2P 直連(P2P_DIRECT),失敗時自動回落到中繼(RELAY)。強制中繼:全程由伺服器轉發,最穩定但延遲略高。",
            "Auto: tries NAT hole punching for a direct P2P link (P2P_DIRECT) and falls back to the relay (RELAY). Force relay: everything is forwarded by the server - most reliable, slightly higher latency.",
            "自動:まず NAT 穴あけで P2P 直結(P2P_DIRECT)を試し、失敗時はリレー(RELAY)へ自動フォールバックします。強制リレー:常にサーバー経由で中継します。"));

    left.add_section(i18n::pick("房间操作", "房間操作", "Room", "ルーム"));

    auto add_btn = [&](const Rml::String& text, Rml::String help, std::function<void()> action) {
        auto& btn = left.add_button(text);
        btn.on_pressed(std::move(action));
        bind_help(btn, std::move(help));
    };

    // 4. 创建房间(做房主)。
    add_btn(i18n::pick("创建房间 (做房主)", "建立房間 (當房主)", "Create Room (Host)",
                  "ルーム作成 (ホスト)"),
        i18n::pick("成为房主并生成 6 位房间码。建房完成后请进入 MM3 原生「通信联机」菜单选择「主机」开始等待,再把房间码发给队友。",
            "成為房主並產生 6 位房間碼。建房完成後請進入 MM3 原生「通訊連線」選單選擇「主機」開始等待,再把房間碼傳給隊友。",
            "Become the host and generate a 6-digit room code. After hosting, open the game's own Communication menu and choose Host to start waiting, then share the code.",
            "ホストになり 6 桁のルームコードを生成します。作成後はゲーム内の「通信」メニューで「ホスト」を選んで待機し、コードを仲間に伝えてください。"),
        [this] { do_host(); });

    // 5. 粘贴剪贴板房间码加入。
    add_btn(i18n::pick("粘贴剪贴板房间码加入", "貼上剪貼簿房間碼加入",
                  "Paste Room Code & Join", "クリップボードのコードで参加"),
        i18n::pick("从剪贴板读取 6 位房间码并加入房间。入房成功后请在 MM3 原生「通信联机」菜单中选择「搜索主机」完成配对。若剪贴板中没有 6 位房间码会提示先复制。",
            "從剪貼簿讀取 6 位房間碼並加入房間。入房成功後請在 MM3 原生「通訊連線」選單選擇「搜尋主機」完成配對。",
            "Read the 6-character room code from the clipboard and join. Once joined, choose Search Host in the game's own Communication menu to finish pairing.",
            "クリップボードの 6 桁ルームコードで参加します。参加後はゲーム内の「通信」メニューで「ホストを探す」を選んでください。"),
        [this] { do_join_from_clipboard(); });

    // 6. 复制当前房间码。
    add_btn(i18n::pick("复制当前房间码", "複製目前房間碼", "Copy Room Code", "ルームコードをコピー"),
        i18n::pick("把当前 6 位房间码复制到系统剪贴板,方便发给队友。",
            "將目前 6 位房間碼複製到系統剪貼簿,方便傳給隊友。",
            "Copy the current 6-digit room code to the system clipboard to share with friends.",
            "現在の 6 桁ルームコードをクリップボードへコピーします。"),
        [this] { do_copy_code(); });

    // 7. 断开 / 离开房间。
    add_btn(i18n::pick("断开 / 离开房间", "斷開 / 離開房間", "Disconnect / Leave Room",
                  "切断 / ルーム退出"),
        i18n::pick("断开当前连接或解散房间。房主离开后该房间立即失效,客机会被断开。",
            "斷開目前連線或解散房間。房主離開後該房間立即失效,客機會被斷開。",
            "Disconnect or close the current room. A room disappears as soon as its host leaves, and guests are dropped.",
            "現在の接続を切断し、ルームを解散します。ホストが退出するとルームは即座に無効になります。"),
        [this] { do_leave(); });

    set_help(i18n::pick("选择左侧项目查看说明。建房/入房只负责打通网络,游戏内的「通信联机」菜单仍需按上述步骤操作后才能真正联机。",
        "選擇左側項目檢視說明。建房/入房只負責打通網路,遊戲內的「通訊連線」選單仍需按上述步驟操作。",
        "Select an item on the left for details. Hosting or joining only establishes the network link; the in-game Communication menu still needs the steps described above.",
        "左側の項目を選ぶと説明が表示されます。作成／参加はネットワーク接続のみを確立します。ゲーム内の通信メニューの操作は別途必要です。"));
}

void WanWindow::update() {
    refresh_status_row();
    Window::update();
}

void WanWindow::refresh_status_row() {
    // ControlledSelectButton::update() 也会在 Window::update() 内按帧取值;
    // 这里提前刷一次,保证窗口刚打开或刚切页签的第一帧就是正确状态。
    if (mStatusRow != nullptr) {
        mStatusRow->set_value_label(status_text());
    }
}

int WanWindow::server_index() const {
    const int matched = match_server_index(app().telemetry.wan_server);
    if (matched >= 0) {
        return matched;
    }
    return mLocalServerIndex;
}

void WanWindow::cycle_server() {
    play_sound(kSoundClick);
    const int next = (server_index() + 1) % kServerCount;
    mLocalServerIndex = next;
    app().emit(MM3_ACT_WAN_SET_SERVER, next);
}

void WanWindow::do_host() {
    play_sound(kSoundClick);
    app().emit(MM3_ACT_WAN_HOST, app().telemetry.wan_force_relay != 0 ? 1 : 0);
}

void WanWindow::do_join_from_clipboard() {
    play_sound(kSoundClick);

    // 清理空白并提取前 6 位字母数字,统一转为大写。
    Rml::String code;
    if (char* raw = SDL_GetClipboardText()) {
        for (const char* p = raw; *p != '\0' && code.size() < kRoomCodeLength; ++p) {
            const auto ch = static_cast<unsigned char>(*p);
            if (std::isspace(ch) != 0) {
                continue;
            }
            if (ch >= '0' && ch <= '9') {
                code.push_back(static_cast<char>(ch));
            } else if (ch >= 'a' && ch <= 'z') {
                code.push_back(static_cast<char>(ch - 'a' + 'A'));
            } else if (ch >= 'A' && ch <= 'Z') {
                code.push_back(static_cast<char>(ch));
            }
            // 其余字符(标点/中文/不可打印)直接丢弃。
        }
        SDL_free(raw);
    }

    if (code.size() != kRoomCodeLength) {
        play_sound(kSoundWarning);
        mm3_ui_show_toast("warning",
            i18n::pick("无法加入房间", "無法加入房間", "Cannot Join", "参加できません"),
            i18n::pick("请先复制 6 位房间码:让房主点「复制当前房间码」,把码发给你后复制到剪贴板再试。",
                "請先複製 6 位房間碼:請房主點「複製目前房間碼」,把碼傳給你後複製到剪貼簿再試。",
                "Copy a 6-character room code first: have the host use Copy Room Code, then put it on your clipboard and retry.",
                "先に 6 桁のルームコードをコピーしてください。ホストが「ルームコードをコピー」したコードをクリップボードへ入れてから再試行してください。"),
            2800);
        return;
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

}  // namespace ui
