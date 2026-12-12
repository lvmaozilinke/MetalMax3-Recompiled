#include "menu_bar.hpp"

#include "app.hpp"
#include "host.hpp"
#include "modal.hpp"
#include "settings_window.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"
#include "wan_window.hpp"
#include "window.hpp"

#include <RmlUi/Core.h>
#include <SDL3/SDL_timer.h>
#include <cmath>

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
    <popup id="popup" />
</body>
</rml>
)RML";

bool sQuitConfirmOpen = false;
bool sResetConfirmOpen = false;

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

    mTabBar->add_tab(i18n::pick("设置", "設定", "Settings", "設定"), [] {
        play_sound(kSoundWindowOpen);
        pop_to_or_push<SettingsWindow>([](auto& w) { w.rebuild_for_language(); });
    });

    // 广域网联机:独立的满屏窗口,复用同一份文档栈(再次点击会回到已有实例)。
    mTabBar->add_tab(i18n::pick("联机", "連線", "Online", "オンライン"), [] {
        play_sound(kSoundWindowOpen);
        pop_to_or_push<WanWindow>([](auto&) {});
    });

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

    mTabBar->add_tab(i18n::pick("导入存档", "匯入存檔", "Load .sav", "読込 .sav"), [this] {
        play_sound(kSoundClick);
        app().emit(MM3_ACT_IMPORT_SAVE);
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
    if (mTabBar) {
        mTabBar->set_active_tab(-1);
    }
    Document::show();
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

void MenuBar::hide(bool close) {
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
    if (mRoot && visible() && active() && host::window()) {
        const auto pos = mRoot->GetAbsoluteOffset();
        const float bottom = pos.y + mRoot->GetBox().GetSize(Rml::BoxArea::Border).y;
        float mx = 0.0f, my = 0.0f;
        SDL_GetMouseState(&mx, &my);
        const float scale = host::context() ? host::context()->GetDensityIndependentPixelRatio() : 1.0f;
        if (my * scale > bottom + 48.0f && SDL_GetMouseState(nullptr, nullptr) == 0) {
            // Keep open on keyboard nav; user closes via Resume/Esc/F1
        }
    }
    Document::update();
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
