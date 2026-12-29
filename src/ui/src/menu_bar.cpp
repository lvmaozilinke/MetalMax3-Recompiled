#include "menu_bar.hpp"

#include "app.hpp"
#include "host.hpp"
#include "modal.hpp"
#include "roguelike_window.hpp"
#include "save_slots_window.hpp"
#include "settings_window.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"
#include "wan_window.hpp"
#include "window.hpp"

#include <RmlUi/Core.h>
#include <RmlUi/Core/Elements/ElementFormControlInput.h>
#include <SDL3/SDL_mouse.h>
#include <SDL3/SDL_timer.h>

#include <algorithm>
#include <cmath>
#include <string>
#include <utility>

namespace ui {
namespace {

const Rml::String kDocumentSource = R"RML(
<rml>
<head>
    <link type="text/rcss" href="res/rml/theme.rcss" />
    <link type="text/rcss" href="res/rml/controls.rcss" />
    <link type="text/rcss" href="res/rml/tabbing.rcss" />
    <link type="text/rcss" href="res/rml/popup.rcss" />
</head>
<body>
    <popup id="popup">
        <popup-brand><badge>MM3</badge><span>RECOMP</span></popup-brand>
    </popup>
</body>
</rml>
)RML";

bool sQuitConfirmOpen = false;
bool sResetConfirmOpen = false;
bool sChatInputOpen = false;

// 鼠标离开菜单栏后等待这么久再自动收起,避免一次性划过就闪掉。
constexpr uint64_t kAutoHideDelayMs = 200;
// 鼠标被判定为「已进入菜单栏」时允许的容差(dp)。
constexpr float kBarHoverTolerance = 2.0f;

constexpr int kChatMaxLength = 120;

Rml::String trim_chat_text(const Rml::String& value) {
    constexpr const char* kWs = " \t\r\n";
    const auto first = value.find_first_not_of(kWs);
    if (first == Rml::String::npos) {
        return {};
    }
    const auto last = value.find_last_not_of(kWs);
    return value.substr(first, last - first + 1);
}

// 轻量聊天输入框:复用 modal 外壳,内部只有一个 <input type="text">。
// Enter 发送(emit MM3_ACT_WAN_SEND_CHAT)、Esc 取消,关闭后游戏立即恢复。
class ChatInputDocument final : public WindowSmall {
public:
    ChatInputDocument() : WindowSmall("modal") {
        if (mDialog == nullptr || mDocument == nullptr) {
            return;
        }

        auto* header = append(mDialog, "modal-header");
        append_text(append(header, "modal-title"),
                    i18n::pick("发送消息", "傳送訊息", "Send Message", "メッセージ送信"));

        auto* body = append(mDialog, "modal-body");
        body->SetInnerRML(i18n::pick(
            "输入聊天内容后按 Enter 发送，Esc 取消。",
            "輸入聊天內容後按 Enter 傳送，Esc 取消。",
            "Type a message and press Enter to send, Esc to cancel.",
            "メッセージを入力し Enter で送信、Esc でキャンセルします。"));

        auto* content = append(mDialog, "modal-content");
        content->SetClass("active", true);

        auto elem = mDocument->CreateElement("input");
        elem->SetAttribute("id", "chat-input");
        elem->SetAttribute("type", "text");
        elem->SetAttribute("maxlength", kChatMaxLength);
        mInput = rmlui_dynamic_cast<Rml::ElementFormControlInput*>(elem.get());
        if (mInput != nullptr) {
            mInput->SetProperty("width", "100%");
            mInput->SetProperty("height", "38dp");
            mInput->SetProperty("padding", "6dp 10dp");
            mInput->SetProperty("border-radius", "5dp");
            mInput->SetProperty("border-width", "1dp");
            mInput->SetProperty("border-color", "#88A870");
            mInput->SetProperty("background-color", "rgba(12, 18, 22, 90%)");
            mInput->SetProperty("color", "#FFFDF4");
            mInput->SetProperty("font-size", "18dp");
        }
        content->AppendChild(std::move(elem));

        if (mInput != nullptr) {
            listen(mInput, Rml::EventId::Keydown, [this](Rml::Event& event) {
                const auto key = static_cast<Rml::Input::KeyIdentifier>(
                    event.GetParameter<int>("key_identifier", Rml::Input::KI_UNKNOWN));
                if (key == Rml::Input::KI_RETURN || key == Rml::Input::KI_NUMPADENTER) {
                    event.StopPropagation();
                    submit();
                } else if (key == Rml::Input::KI_ESCAPE) {
                    event.StopPropagation();
                    cancel();
                }
            });
            // 点击输入框不要冒泡成「选中一行」之类的导航动作。
            listen(mInput, Rml::EventId::Click, [](Rml::Event& event) {
                event.StopPropagation();
            });
        }
    }

    void update() override {
        if (mInput != nullptr && mFocusCountdown > 0) {
            --mFocusCountdown;
            if (mFocusCountdown == 0) {
                host::set_input_type(host::InputType::Text);
                if (mInput->Focus(true)) {
                    const int end =
                        static_cast<int>(Rml::StringUtilities::LengthUTF8(mInput->GetValue()));
                    mInput->SetSelectionRange(0, end);
                }
            }
        }
        WindowSmall::update();
    }

    ~ChatInputDocument() override { sChatInputOpen = false; }

private:
    void submit() {
        if (mDone) {
            return;
        }
        mDone = true;
        const Rml::String text = trim_chat_text(mInput != nullptr ? mInput->GetValue() : Rml::String{});
        if (!text.empty()) {
            app().emit(MM3_ACT_WAN_SEND_CHAT, 0, text.c_str());
            play_sound(kSoundClick);
        }
        close();
    }

    void cancel() {
        if (mDone) {
            return;
        }
        mDone = true;
        play_sound(kSoundWindowClose);
        close();
    }

    void close() {
        sChatInputOpen = false;
        pop();
    }

    Rml::ElementFormControlInput* mInput = nullptr;
    // 等一帧完成布局后再聚焦输入框,保证移动端软键盘能拿到正确的光标矩形。
    int mFocusCountdown = 2;
    bool mDone = false;
};

void open_chat_input() {
    if (sChatInputOpen) {
        return;
    }
    sChatInputOpen = true;
    play_sound(kSoundWindowOpen);
    push_document(std::make_unique<ChatInputDocument>(), true);
}

}  // namespace

void request_quit_confirm() {
    if (sQuitConfirmOpen) return;
    sQuitConfirmOpen = true;
    const auto dismiss = [](Modal& modal) {
        sQuitConfirmOpen = false;
        modal.pop();
    };
    push_document(std::make_unique<Modal>(Modal::Props{
        .title = i18n::pick("退出游戏", "結束遊戲", "Quit", "終了"),
        .bodyText = i18n::pick("未保存的进度将会丢失，\n确定退出吗？", "未儲存的進度將會遺失，\n確定結束嗎？",
                               "Unsaved progress will be lost.\nQuit anyway?", "未保存の進行状況は失われます。\n終了しますか？"),
        .actions = {
            ModalAction{
                .label = i18n::pick("取消", "取消", "Cancel", "キャンセル"),
                .onPressed = [dismiss](Modal& modal) {
                    play_sound(kSoundWindowClose);
                    dismiss(modal);
                },
            },
            ModalAction{
                .label = i18n::pick("退出", "結束", "Quit", "終了"),
                .onPressed = [dismiss](Modal& modal) {
                    play_sound(kSoundClick);
                    dismiss(modal);
                    app().emit(MM3_ACT_QUIT);
                },
            },
        },
        .onDismiss = dismiss,
        .icon = "question-mark",
    }));
}

void request_reset_confirm() {
    if (sResetConfirmOpen) return;
    sResetConfirmOpen = true;
    const auto dismiss = [](Modal& modal) {
        sResetConfirmOpen = false;
        modal.pop();
    };
    push_document(std::make_unique<Modal>(Modal::Props{
        .title = i18n::pick("重置游戏", "重置遊戲", "Reset Game", "ゲームをリセット"),
        .bodyText = i18n::pick(
            "重置将会重启游戏，\n未保存的进度将会丢失，\n确定要重置吗？",
            "重置將會重啟遊戲，\n未儲存的進度將會遺失，\n確定要重置嗎？",
            "Resetting restarts the game, and any\nunsaved progress will be lost.\nContinue?",
            "リセットするとゲームが再起動し、\n未保存の進行状況は失われます。\nよろしいですか？"),
        .actions = {
            ModalAction{
                .label = i18n::pick("取消", "取消", "Cancel", "キャンセル"),
                .onPressed = [dismiss](Modal& modal) {
                    play_sound(kSoundWindowClose);
                    dismiss(modal);
                },
            },
            ModalAction{
                .label = i18n::pick("确认重置", "確認重置", "Confirm Reset", "リセット実行"),
                .onPressed = [dismiss](Modal& modal) {
                    play_sound(kSoundClick);
                    dismiss(modal);
                    app().emit(MM3_ACT_RESET_GAME);
                    if (auto* doc = find_document(DocumentScope::MenuBar)) {
                        static_cast<MenuBar&>(*doc).hide(false);
                    }
                },
            },
        },
        .onDismiss = dismiss,
        .icon = "question-mark",
    }));
}

MenuBar::MenuBar()
    : Document(kDocumentSource, false, DocumentScope::MenuBar),
      mRoot(mDocument->GetElementById("popup")) {
    // 经典主题不显示荒原终端品牌块，避免在切换主题重建文档时与 tab-bar 在左上角重叠。
    if (is_classic_style() && mRoot != nullptr) {
        for (int i = mRoot->GetNumChildren() - 1; i >= 0; --i) {
            if (auto* child = mRoot->GetChild(i); child != nullptr && child->GetTagName() == "popup-brand") {
                mRoot->RemoveChild(child);
            }
        }
    }
    mTabBar = std::make_unique<TabBar>(mRoot, TabBar::Props{
        .onClose = [this] {
            play_sound(kSoundMenuClose);
            hide(false);
        },
        .autoSelect = false,
    });

    listen(mRoot, Rml::EventId::Transitionend, [this](Rml::Event& event) {
        if (event.GetTargetElement() == mRoot && !mRoot->HasAttribute("open") && Document::visible()) {
            Document::hide(mPendingClose);
        }
    });

    rebuild_tabs();
}

void MenuBar::rebuild_tabs() {
    if (!mTabBar) return;
    mTabBar->clear_tabs();

    mTabBar->add_tab(i18n::pick("继续游戏", "繼續遊戲", "Resume", "再開"), [this] {
        play_sound(kSoundMenuClose);
        hide(false);
    });

    // 肉鸽模式：独立界面由宿主推送标记，点击后先打开窗口再让宿主刷新当前画面。
    mTabBar->add_tab(i18n::pick("肉鸽远征", "肉鴿遠征", "Roguelike", "ローグライク"), [] {
        play_sound(kSoundWindowOpen);
        pop_to_or_push<RoguelikeWindow>([](auto&) {});
        app().emit(MM3_ACT_ROGUELIKE, 0, "open");
    });

    mTabBar->add_tab(i18n::pick("即时存档", "即時存檔", "Save States", "ステート"), [] {
        play_sound(kSoundWindowOpen);
        pop_to_or_push<SaveSlotsWindow>([](auto&) {});
    });

    mTabBar->add_tab(i18n::pick("设置", "設定", "Settings", "設定"), [] {
        play_sound(kSoundWindowOpen);
        pop_to_or_push<SettingsWindow>([](auto& w) { w.rebuild_for_language(); });
    });

    // 广域网联机:独立的满屏窗口,复用同一份文档栈(再次点击会回到已有实例)。
    mTabBar->add_tab(i18n::pick("联机", "連線", "Online", "オンライン"), [] {
        play_sound(kSoundWindowOpen);
        pop_to_or_push<WanWindow>([](auto&) {});
    });

    // 联机中额外提供「发消息」入口:点开一个极简输入框,按 Enter 直接发出去。
    if (app().telemetry.wan_active != 0) {
        mTabBar->add_tab(i18n::pick("发消息", "傳訊息", "Send", "送信"), [this] {
            hide(false);
            open_chat_input();
        });
    }

    // 叠加层一键开关:文案随当前状态切换,点击后立即生效并刷新菜单栏文案。
    const bool overlayOn = app().settings.show_perf_overlay != 0;
    mTabBar->add_tab(overlayOn
            ? i18n::pick("叠加层: 开", "疊加層: 開", "Overlay: On", "オーバーレイ: オン")
            : i18n::pick("叠加层: 关", "疊加層: 關", "Overlay: Off", "オーバーレイ: オフ"),
        [this] {
            play_sound(kSoundClick);
            app().settings.show_perf_overlay = app().settings.show_perf_overlay ? 0 : 1;
            app().emit(MM3_ACT_SETTINGS_CHANGED);
            // 不能在页签自身的点击回调里重建页签(会销毁正在派发事件的元素),推迟到下一次 update()。
            mRebuildPending = true;
        });

    mTabBar->add_tab(i18n::pick("写入存档", "寫入存檔", "Flush Save", "セーブ書込"), [this] {
        play_sound(kSoundClick);
        app().emit(MM3_ACT_SAVE_BATTERY);
        hide(false);
    });

    mTabBar->add_tab(i18n::pick("导入存档", "匯入存檔", "Import Save", "セーブ読込"), [this] {
        play_sound(kSoundClick);
        app().emit(MM3_ACT_IMPORT_SAVE);
        hide(false);
    });

    mTabBar->add_tab(i18n::pick("导出存档", "匯出存檔", "Export Save", "セーブ書出"), [this] {
        play_sound(kSoundClick);
        app().emit(MM3_ACT_EXPORT_SAVE);
        hide(false);
    });

    mTabBar->add_tab(i18n::pick("重置", "重置", "Reset", "リセット"), [] {
        play_sound(kSoundWindowOpen);
        request_reset_confirm();
    });

    mTabBar->add_tab(i18n::pick("退出", "結束", "Quit", "終了"), [] {
        play_sound(kSoundWindowOpen);
        request_quit_confirm();
    });
}

void MenuBar::show() {
    mHiding = false;
    mOpenedByHover = false;
    mMouseEnteredBar = false;
    mAutoHideAtMs = 0;
    if (mTabBar) {
        mTabBar->set_active_tab(-1);
    }
    Document::show();
    focus();
    if (mRoot) {
        if (host::animations_enabled()) {
            mRoot->SetAttribute("open", true);
        } else {
            mRoot->SetProperty("transition", "none");
            mRoot->SetAttribute("open", true);
        }
    }
    play_sound(kSoundMenuOpen);
}

void MenuBar::show_from_hover() {
    show();
    // show() 会清掉标记,这里再登记「本次由鼠标悬停触发」。
    mOpenedByHover = true;
    mMouseEnteredBar = false;
    mAutoHideAtMs = 0;
}

void MenuBar::hide(bool close) {
    mAutoHideAtMs = 0;
    mOpenedByHover = false;
    mMouseEnteredBar = false;
    if (mTabBar) {
        mTabBar->set_active_tab(-1);
    }
    mPendingClose = close;
    mHiding = true;
    mHideStartMs = SDL_GetTicks();
    if (mRoot && mRoot->HasAttribute("open") && host::animations_enabled()) {
        mRoot->RemoveAttribute("open");
    } else {
        mHiding = false;
        Document::hide(close);
    }
}

void MenuBar::update() {
    // 联机状态(上线 / 下线)变化时重建页签,动态增删「发消息」入口。
    if (app().telemetry.wan_active != mLastWanActive) {
        mLastWanActive = app().telemetry.wan_active;
        mRebuildPending = true;
    }
    if (mRebuildPending) {
        mRebuildPending = false;
        rebuild_tabs();
    }
    if (mHiding && SDL_GetTicks() - mHideStartMs >= 260) {
        mHiding = false;
        Document::hide(mPendingClose);
        return;
    }
    if (mTabBar) mTabBar->update();
    update_hover_autohide();
    Document::update();
}

void MenuBar::update_hover_autohide() {
    if (!mRoot || !visible() || !active() || mHiding || !host::window()) {
        return;
    }
    // 只有「鼠标悬停打开」或「鼠标已经移进过菜单栏」才允许自动收起;
    // 纯键盘 F1 打开且鼠标始终停在画面里时不会误隐藏。
    if (!mOpenedByHover && !mMouseEnteredBar) {
        return;
    }

    const auto pos = mRoot->GetAbsoluteOffset();
    const auto size = mRoot->GetBox().GetSize(Rml::BoxArea::Border);
    const float bottom = pos.y + size.y;

    float mx = 0.0f;
    float my = 0.0f;
    const Uint32 buttons = SDL_GetMouseState(&mx, &my);
#ifdef __ANDROID__
    // Android 端 mm3_ui_android_pointer 传入的已是物理像素坐标，无需再乘 DPR。
    constexpr float scale = 1.0f;
#else
    const float scale = host::context() ? host::context()->GetDensityIndependentPixelRatio() : 1.0f;
#endif
    const float mxDp = mx * scale;
    const float myDp = my * scale;

    const bool insideBar = myDp >= pos.y - kBarHoverTolerance &&
                           myDp <= bottom + kBarHoverTolerance &&
                           mxDp >= pos.x - kBarHoverTolerance &&
                           mxDp <= pos.x + size.x + kBarHoverTolerance;

    if (insideBar) {
        mMouseEnteredBar = true;
        mAutoHideAtMs = 0;
        return;
    }

    // 鼠标已离开菜单栏下方 48dp,且没有任何键按下(避免拖动时误收),延迟 200ms 再收起。
    if (myDp <= bottom + 48.0f || buttons != 0) {
        mAutoHideAtMs = 0;
        return;
    }

    const uint64_t now = SDL_GetTicks();
    if (mAutoHideAtMs == 0) {
        mAutoHideAtMs = now + kAutoHideDelayMs;
        return;
    }
    if (now < mAutoHideAtMs) {
        return;
    }
    mAutoHideAtMs = 0;
    mOpenedByHover = false;
    mMouseEnteredBar = false;
    hide(false);
}

bool MenuBar::hide_on_outside_click(float window_x, float window_y) {
    if (!mRoot || !visible() || !active() || mHiding) {
        return false;
    }
    // 只有当菜单栏确实在顶层(上方没有设置窗口 / 弹窗遮挡)时才响应「点击外部收起」。
    if (top_document() != this) {
        return false;
    }
    const auto pos = mRoot->GetAbsoluteOffset();
    const auto size = mRoot->GetBox().GetSize(Rml::BoxArea::Border);
    if (size.x <= 0.0f || size.y <= 0.0f) {
        return false;  // 布局尚未完成,本轮不做判定,避免误判成「点在外部」。
    }
#ifdef __ANDROID__
    // Android 端 ev.button.x/y 已是物理像素坐标，乘 DPR 会导致点击菜单栏下半部分被误判为「点在外部」而收起。
    constexpr float scale = 1.0f;
#else
    const float scale =
        host::context() ? host::context()->GetDensityIndependentPixelRatio() : 1.0f;
#endif
    const float mxDp = window_x * scale;
    const float myDp = window_y * scale;
    const bool inside = mxDp >= pos.x && mxDp <= pos.x + size.x &&
                        myDp >= pos.y && myDp <= pos.y + size.y;
    if (inside) {
        return false;
    }
    mAutoHideAtMs = 0;
    mOpenedByHover = false;
    mMouseEnteredBar = false;
    play_sound(kSoundMenuClose);
    hide(false);
    return true;
}

bool MenuBar::focus() {
    return mTabBar ? mTabBar->focus() : Document::focus();
}

bool MenuBar::visible() const {
    return Document::visible();
}

bool MenuBar::handle_nav_command(Rml::Event& event, NavCommand cmd) {
    if (cmd == NavCommand::Menu || cmd == NavCommand::Cancel) {
        play_sound(kSoundMenuClose);
        hide(false);
        return true;
    }
    return Document::handle_nav_command(event, cmd);
}

}  // namespace ui
