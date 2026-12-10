#include "menu_bar.hpp"

#include "app.hpp"
#include "controls_window.hpp"
#include "debug_window.hpp"
#include "host.hpp"
#include "modal.hpp"
#include "settings_window.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"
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
        .bodyText = i18n::pick("未保存的进度将会丢失，确定退出吗？", "未儲存的進度將會遺失，確定結束嗎？",
                               "Unsaved progress will be lost.", "未保存の進行状況は失われます。終了しますか？"),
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

    mTabBar->add_tab(i18n::pick("按键", "按鍵", "Controls", "操作設定"), [] {
        play_sound(kSoundWindowOpen);
        pop_to_or_push<ControlsWindow>([](auto&) {});
    });

    mTabBar->add_tab(i18n::pick("调试", "除錯", "Debug", "デバッグ"), [] {
        play_sound(kSoundWindowOpen);
        pop_to_or_push<DebugWindow>([](auto&) {});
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

    mTabBar->add_tab(i18n::pick("重置", "重置", "Reset", "リセット"), [this] {
        play_sound(kSoundClick);
        app().emit(MM3_ACT_RESET_GAME);
        hide(false);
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
