#include "prelaunch.hpp"

#include "app.hpp"
#include "host.hpp"
#include "menu_bar.hpp"
#include "settings_window.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"

#include <SDL3/SDL_timer.h>

namespace ui {
namespace {

const Rml::String kDocumentSource = R"RML(
<rml>
<head>
    <link type="text/rcss" href="res/rml/theme.rcss" />
    <link type="text/rcss" href="res/rml/controls.rcss" />
    <link type="text/rcss" href="res/rml/prelaunch.rcss" />
</head>
<body>
    <prelaunch-background />
    <prelaunch-gradient />
    <terminal-top>
        <terminal-chip><badge>MM3</badge><span>RECOMP</span></terminal-chip>
        <terminal-serial>NDS-03 // CARAVAN NET <span class="online-dot">ONLINE</span></terminal-serial>
    </terminal-top>
    <terminal-side>
        <wanted-stamp>
            <wanted-kicker>WANTED // 悬赏通缉</wanted-kicker>
            <wanted-number>03</wanted-number>
            <wanted-caption>BOUNTY HEAD / HUNTER LICENSE</wanted-caption>
        </wanted-stamp>
        <field-data>
            <span>RIG</span><b>ARMORED CARAVAN</b>
            <span>CREW</span><b>HUNTER + WAR DOG</b>
            <span>POWER</span><b>NDS // 03</b>
        </field-data>
    </terminal-side>
    <content id="root" open>
        <menu>
            <hero class="intro-item delay-0">
                <eyebrow id="eyebrow">Metal Max 3 Static Recompilation</eyebrow>
                <title-text id="title-text">METAL MAX 3</title-text>
                <title-meta><span>WAR DOG</span><i></i><span>TANK</span><i></i><span>BOUNTY</span></title-meta>
            </hero>
            <menu-list id="menu-list" />
        </menu>
        <rom-info class="intro-item delay-5">
            <rom-status id="rom-status">
                <icon />
                <rom-status-label id="rom-status-label" />
            </rom-status>
            <rom-version id="rom-version" />
        </rom-info>
        <version-info class="intro-item delay-6">
            <version-label>Build <version-number id="version-text">SDL3 + RmlUi Vulkan</version-number></version-label>
        </version-info>
    </content>
</body>
</rml>
)RML";

void apply_delay(Rml::Element* el, const char* cls) {
    if (!el || !cls) return;
    el->SetClass("intro-item", true);
    el->SetClass(cls, true);
}

}  // namespace

Prelaunch::Prelaunch() : Document(kDocumentSource, false, DocumentScope::Prelaunch) {
    mRoot = mDocument->GetElementById("root");
    mMenuList = mDocument->GetElementById("menu-list");
    mRomStatus = mDocument->GetElementById("rom-status");
    mRomStatusLabel = mDocument->GetElementById("rom-status-label");
    mRomDetail = mDocument->GetElementById("rom-version");
    mEyebrow = mDocument->GetElementById("eyebrow");
    mTitleText = mDocument->GetElementById("title-text");
    mVersion = mDocument->GetElementById("version-text");

    listen(mDocument, Rml::EventId::Transitionend, [this](Rml::Event& event) {
        auto* target = event.GetTargetElement();
        if (!target) return;
        if (target == mDocument && !mDocument->HasAttribute("open")) {
            Document::hide(true);
        } else if (target->GetTagName() == "button" && !target->IsClassSet("anim-done")) {
            target->SetClass("anim-done", true);
        }
    });

    build_menu_buttons();
    rebuild_text();
    update_status();
}

void Prelaunch::build_menu_buttons() {
    clear_children(mMenuList);

    mPlayButton = std::make_unique<Button>(mMenuList, "");
    apply_delay(mPlayButton->root(), "delay-1");
    mPlayButton->on_pressed([this] {
        if (!app().telemetry.rom_ready) {
            play_sound(kSoundWarning);
            app().emit(MM3_ACT_SELECT_ROM);
            return;
        }
        play_sound(kSoundPlay);
        if (app().telemetry.game_running) {
            app().emit(MM3_ACT_RESUME_GAME);
        } else {
            app().emit(MM3_ACT_LAUNCH_GAME);
            ui::show_menu_notification();
        }
        hide(true);
    });

    // 标题界面直接进入肉鸽远征：宿主打开独立 RmlUi 覆盖层并使用自己的存档，
    // 不要求先启动原版旅程，也不会改写原版存档槽。
    mRoguelikeButton = std::make_unique<Button>(mMenuList, "");
    apply_delay(mRoguelikeButton->root(), "delay-2");
    mRoguelikeButton->on_pressed([this] {
        if (!app().telemetry.rom_ready) {
            play_sound(kSoundWarning);
            app().emit(MM3_ACT_SELECT_ROM);
            return;
        }
        play_sound(kSoundWindowOpen);
        if (app().telemetry.game_running) {
            app().emit(MM3_ACT_ROGUELIKE, 0, "open");
        } else {
            // 先让宿主启动原版模拟器并把本次会话绑定到独立肉鸽电池存档，
            // 随后打开基于原版主存的整备台；不再进入废弃的自造数值远征。
            app().emit(MM3_ACT_LAUNCH_GAME, 0, "roguelike");
            app().emit(MM3_ACT_ROGUELIKE, 0, "open");
            ui::show_menu_notification();
        }
        hide(true);
    });

    mSettingsButton = std::make_unique<Button>(mMenuList, "");
    apply_delay(mSettingsButton->root(), "delay-3");
    mSettingsButton->on_pressed([] {
        play_sound(kSoundWindowOpen);
        pop_to_or_push<SettingsWindow>([](auto& w) { w.rebuild_for_language(); });
    });

    mStyleButton = std::make_unique<Button>(mMenuList, "");
    apply_delay(mStyleButton->root(), "delay-3");
    mStyleButton->on_pressed([] {
        play_sound(kSoundClick);
        app().settings.ui_style = app().settings.ui_style == 2 ? 1 : 2;
        app().emit(MM3_ACT_SETTINGS_CHANGED);
    });

    mSelectRomButton = std::make_unique<Button>(mMenuList, "");
    apply_delay(mSelectRomButton->root(), "delay-5");
    mSelectRomButton->on_pressed([] {
        play_sound(kSoundClick);
        app().emit(MM3_ACT_SELECT_ROM);
    });

    mQuitButton = std::make_unique<Button>(mMenuList, "");
    apply_delay(mQuitButton->root(), "delay-6");
    mQuitButton->on_pressed([] {
        play_sound(kSoundWindowOpen);
        request_quit_confirm();
    });
}

void Prelaunch::rebuild_text() {
    set_text_content(mEyebrow, i18n::pick("《重装机兵3》NDS 静态重编译 PC",
                                          "《重裝機兵3》NDS 靜態重編譯 PC",
                                          "Metal Max 3 — Static Recompilation",
                                          "メタルマックス3 静的再コンパイル版"));
    set_text_content(mTitleText, i18n::pick("重装机兵3", "重裝機兵3", "METAL MAX 3", "METAL MAX 3"));
    if (mPlayButton) {
        const char* playLbl = app().telemetry.game_running
            ? i18n::pick("继续游戏", "繼續遊戲", "Resume Game", "ゲームを再開")
            : i18n::pick("开始游戏", "開始遊戲", "Launch Game", "ゲーム開始");
        mPlayButton->set_text(playLbl);
    }
    if (mSettingsButton) mSettingsButton->set_text(i18n::pick("系统设置", "系統設定", "Settings", "システム設定"));
    if (mStyleButton) {
        mStyleButton->set_text(app().settings.ui_style == 2
            ? i18n::pick("界面风格：经典版", "介面風格：經典版", "Interface style: Classic", "UIスタイル：クラシック")
            : i18n::pick("界面风格：荒原终端", "介面風格：荒原終端", "Interface style: Terminal", "UIスタイル：ターミナル"));
    }
    if (mRoguelikeButton) mRoguelikeButton->set_text(i18n::pick("肉鸽远征", "肉鴿遠征", "Roguelike Expedition", "ローグライク遠征"));
    if (mSelectRomButton) mSelectRomButton->set_text(i18n::pick("选择 ROM...", "選擇 ROM...", "Select ROM...", "ROMを選択..."));
    if (mQuitButton) mQuitButton->set_text(i18n::pick("退出", "結束", "Quit", "終了"));
    mLastLang = app().settings.language;
}

void Prelaunch::update_status() {
    const bool ready = app().telemetry.rom_ready != 0;
    const bool running = app().telemetry.game_running != 0;
    const std::string lbl = app().telemetry.rom_label;

    if (mLastRomReady == int(ready) && mLastRunning == int(running) && mLastRomLabel == lbl) {
        return;
    }
    mLastRomReady = int(ready);
    mLastRunning = int(running);
    mLastRomLabel = lbl;

    mDocument->SetClass("rom-ready", ready);
    mDocument->SetClass("game-running", running);
    if (mRomStatus) {
        mRomStatus->SetClass("ready", ready);
        mRomStatus->SetClass("error", !ready);
    }
    set_text_content(mRomStatusLabel,
                     ready ? i18n::pick("ROM 已就绪", "ROM 已就緒", "ROM Ready", "ROM準備完了")
                           : i18n::pick("未找到 ROM", "未找到 ROM", "ROM Missing", "ROM未検出"));
    set_text_content(mRomDetail, lbl.empty() ? i18n::pick("请点击“选择 ROM”指定 .nds 文件",
                                                          "請點擊「選擇 ROM」指定 .nds 檔案",
                                                          "Click Select ROM to pick a .nds file",
                                                          "「ROMを選択」から.ndsファイルを指定してください")
                                             : lbl);
    rebuild_text();
}

void Prelaunch::show() {
    mHiding = false;
    Document::show();
    if (mDocument) {
        mDocument->SetAttribute("open", true);
        mDocument->SetClass("animate-in", true);
        mDocument->SetClass("game-running", app().telemetry.game_running != 0);
    }
    if (mRoot) {
        mRoot->SetAttribute("open", true);
    }
    focus();
}

void Prelaunch::hide(bool close) {
    mPendingClose = close;
    mHiding = true;
    mHideStartMs = SDL_GetTicks();
    if (mDocument && host::animations_enabled()) {
        mDocument->RemoveAttribute("open");
    } else {
        mHiding = false;
        Document::hide(close);
    }
}

void Prelaunch::update() {
    if (mHiding && SDL_GetTicks() - mHideStartMs >= 260) {
        mHiding = false;
        Document::hide(mPendingClose);
        return;
    }
    if (mLastLang != app().settings.language) {
        rebuild_text();
    }
    update_status();
    Document::update();
}

bool Prelaunch::focus() {
    return mPlayButton ? mPlayButton->focus() : Document::focus();
}

bool Prelaunch::visible() const {
    return Document::visible();
}

bool Prelaunch::handle_nav_command(Rml::Event& event, NavCommand cmd) {
    if (cmd == NavCommand::Cancel && app().telemetry.game_running) {
        play_sound(kSoundWindowClose);
        hide(true);
        return true;
    }
    return Document::handle_nav_command(event, cmd);
}

}  // namespace ui
