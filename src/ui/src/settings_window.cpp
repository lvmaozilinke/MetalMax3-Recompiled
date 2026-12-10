#include "settings_window.hpp"

#include "app.hpp"
#include "bool_button.hpp"
#include "button.hpp"
#include "controls_window.hpp"
#include "number_button.hpp"
#include "pane.hpp"
#include "slider.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"

#include <SDL3/SDL.h>
#include <algorithm>
#include <cmath>
#include <format>

namespace ui {
namespace {

Mm3UiSettings& cfg() { return app().settings; }

void apply_live() {
    apply_scale();
    app().emit(MM3_ACT_SETTINGS_CHANGED);
}

void commit() {
    apply_live();
}

const char* layout_label(int layout) {
    switch (layout) {
    case 4: return i18n::pick("左右并排（横屏）", "左右並排（橫屏）", "Side-by-Side (Landscape)", "左右並び（横画面）");
    case 0: return i18n::pick("上下并排", "上下並排", "Stacked (Even)", "上下表示");
    case 1: return i18n::pick("仅上屏", "僅上螢幕", "Top Screen Only", "上画面のみ");
    case 2: return i18n::pick("仅下屏", "僅下螢幕", "Bottom Screen Only", "下画面のみ");
    case 3: return i18n::pick("自动主屏", "自動主螢幕", "Auto", "自動");
    default: return i18n::pick("左右并排（横屏）", "左右並排（橫屏）", "Side-by-Side (Landscape)", "左右並び（横画面）");
    }
}

void show_help(Pane& rightPane, const Rml::String& text) {
    rightPane.clear();
    rightPane.add_text(text);
}

template <typename Ref>
void bool_row(Pane& left, Pane& right, Rml::String key, Ref getRef, Rml::String help) {
    auto& row = left.add_child<BoolButton>(BoolButton::Props{
        .key = std::move(key),
        .getValue = [getRef] { return getRef(cfg()) != 0; },
        .setValue = [getRef](bool v) {
            getRef(cfg()) = v ? 1 : 0;
            commit();
        },
        .isModified = [] { return false; },
    });
    auto onFocus = [&right, help](Rml::Event&) { show_help(right, help); };
    row.listen(Rml::EventId::Focus, onFocus);
    row.listen(Rml::EventId::Mouseover, onFocus);
}

}  // namespace

SettingsWindow::SettingsWindow() {
    build_tabs();
}

void SettingsWindow::rebuild_for_language() {
    if (mTabBar) {
        mTabBar->clear_tabs();
    }
    clear_content();
    build_tabs();
}

void SettingsWindow::build_tabs() {
    add_tab(i18n::pick("画面", "畫面", "Video", "ビデオ"), [this](Rml::Element* c) { build_video_tab(c); });
    add_tab(i18n::pick("音频", "音訊", "Audio", "オーディオ"), [this](Rml::Element* c) { build_audio_tab(c); });
    add_tab(i18n::pick("通用 / 语言", "通用 / 語言", "General / Language", "一般・言語"),
            [this](Rml::Element* c) { build_general_tab(c); });
}

void SettingsWindow::build_video_tab(Rml::Element* content) {
    auto& left = add_child<Pane>(content, Pane::Type::Controlled);
    auto& right = add_child<Pane>(content, Pane::Type::Uncontrolled);

    // Screen Layout
    {
        auto help = Rml::String(i18n::pick(
            "选择双屏排列方式：左右横屏并排、上下并排、仅显示主屏幕或自动切换。",
            "選擇雙螢幕排列方式：左右橫屏並排、上下並排、僅顯示主螢幕或自動切換。",
            "Choose how the DS top and bottom screens are arranged (Landscape side-by-side by default).",
            "上下2画面のレイアウトを選択します（初期設定は横並び）。"));

        auto& btn = left.add_select_button({
            .key = i18n::pick("屏幕布局", "螢幕佈局", "Screen Layout", "画面レイアウト"),
            .getValue = [] { return Rml::String(layout_label(cfg().screen_layout)); },
        });
        left.register_control(btn, right, [help](Pane& pane) {
            for (int mode : {4, 0, 1, 2, 3}) {
                auto& opt = pane.add_button({
                    .text = layout_label(mode),
                    .isSelected = [mode] { return cfg().screen_layout == mode; },
                });
                opt.on_pressed([mode] {
                    play_sound(kSoundClick);
                    cfg().screen_layout = mode;
                    commit();
                });
            }
            pane.add_text(help);
        });
    }

    bool_row(left, right,
        i18n::pick("交换双屏位置", "交換雙螢幕位置", "Swap Screens", "上下画面入替"),
        [](auto& s) -> int32_t& { return s.swap_screens; },
        i18n::pick("对调主屏幕与副屏幕的位置（左右并排时为左右对调）。",
                   "對調主螢幕與副螢幕的位置（左右並排時為左右對調）。",
                   "Swap top/left and bottom/right screen positions.",
                   "上画面（左）と下画面（右）の表示位置を入れ替えます。"));

    // Window Scale
    {
        auto help = Rml::String(i18n::pick(
            "设置窗口缩放倍数 (1x - 6x)。全屏模式下会自动铺满适配。",
            "設定視窗縮放倍數 (1x - 6x)。全螢幕模式下會自動填滿適配。",
            "Sets the window integer scale multiplier (1x - 6x).",
            "ウィンドウの表示倍率を設定します (1x - 6x)。"));
        auto& btn = left.add_child<NumberButton>(NumberButton::Props{
            .key = i18n::pick("窗口缩放", "視窗縮放", "Window Scale", "ウィンドウ倍率"),
            .getValue = [] { return cfg().window_scale; },
            .setValue = [](int v) {
                cfg().window_scale = std::clamp(v, 1, 6);
                commit();
            },
            .min = 1,
            .max = 6,
            .step = 1,
            .suffix = "x",
        });
        auto onFocus = [&right, help](Rml::Event&) { show_help(right, help); };
        btn.listen(Rml::EventId::Focus, onFocus);
        btn.listen(Rml::EventId::Mouseover, onFocus);
    }

    bool_row(left, right,
        i18n::pick("全屏显示", "全螢幕顯示", "Fullscreen", "フルスクリーン"),
        [](auto& s) -> int32_t& { return s.fullscreen; },
        i18n::pick("切换全屏 / 窗口模式（快捷键 F11）。",
                   "切換全螢幕 / 視窗模式（快捷鍵 F11）。",
                   "Toggle borderless fullscreen mode (shortcut: F11).",
                   "フルスクリーンとウィンドウ表示を切り替えます (F11)。"));

    // Side margin width
    {
        auto help = Rml::String(i18n::pick(
            "扩展 3D/2D 两侧视野边距像素 (0 = 标准 4:3，最多 64 像素宽屏扩展)。",
            "擴展 3D/2D 兩側視野邊距像素 (0 = 標準 4:3，最多 64 像素寬螢幕擴展)。",
            "Extra 3D side margin width rendered outside standard 256px (0 = 4:3, up to 64px).",
            "標準256pxの左右に追加描画するワイド余白幅 (0〜64px)。"));
        auto& btn = left.add_child<NumberButton>(NumberButton::Props{
            .key = i18n::pick("宽屏侧边距", "寬螢幕側邊距", "Side Margin Width", "ワイド余白幅"),
            .getValue = [] { return cfg().margin_width; },
            .setValue = [](int v) {
                cfg().margin_width = std::clamp(v, 0, 64);
                commit();
            },
            .min = 0,
            .max = 64,
            .step = 8,
            .suffix = " px",
        });
        auto onFocus = [&right, help](Rml::Event&) { show_help(right, help); };
        btn.listen(Rml::EventId::Focus, onFocus);
        btn.listen(Rml::EventId::Mouseover, onFocus);
    }

    show_help(right, i18n::pick("调整显示布局、全屏与宽屏边距设置。",
                                "調整顯示佈局、全螢幕與寬螢幕邊距設定。",
                                "Configure DS screen layout, window scale, fullscreen, and margins.",
                                "画面レイアウト・フルスクリーン・ワイド余白を設定します。"));
}

void SettingsWindow::build_audio_tab(Rml::Element* content) {
    auto& left = add_child<Pane>(content, Pane::Type::Controlled);
    auto& right = add_child<Pane>(content, Pane::Type::Uncontrolled);

    {
        auto help = Rml::String(i18n::pick(
            "主输出音量百分比 (0% - 100%)。",
            "主輸出音量百分比 (0% - 100%)。",
            "Master SDL3 audio output volume (0% - 100%).",
            "マスター音量 (0% - 100%)。"));

        auto& volRow = left.add_child<NumberButton>(NumberButton::Props{
            .key = i18n::pick("主音量", "主音量", "Volume", "音量"),
            .getValue = [] { return cfg().volume; },
            .setValue = [](int v) {
                cfg().volume = std::clamp(v, 0, 100);
                commit();
            },
            .min = 0,
            .max = 100,
            .step = 5,
            .suffix = "%",
        });
        left.register_control(volRow, right, [help](Pane& pane) {
            pane.add_child<Slider>(Slider::Props{
                .min = 0,
                .max = 100,
                .step = 1,
                .suffix = "%",
                .getValue = [] { return cfg().volume; },
                .setValue = [](int v) {
                    cfg().volume = std::clamp(v, 0, 100);
                    apply_live();
                },
                .commit = [] { commit(); },
            });
            pane.add_text(help);
        });
    }

    bool_row(left, right,
        i18n::pick("静音", "靜音", "Mute Audio", "ミュート"),
        [](auto& s) -> int32_t& { return s.muted; },
        i18n::pick("静音所有游戏声音输出。",
                   "靜音所有遊戲聲音輸出。",
                   "Mute all SDL3 game audio output.",
                   "ゲームの音声出力をすべて消音します。"));

    show_help(right, i18n::pick("配置音频音量与静音状态。",
                                "配置音訊音量與靜音狀態。",
                                "Configure SDL3 audio output volume and mute toggle.",
                                "音量とミュート設定を行います。"));
}

void SettingsWindow::build_general_tab(Rml::Element* content) {
    auto& left = add_child<Pane>(content, Pane::Type::Controlled);
    auto& right = add_child<Pane>(content, Pane::Type::Uncontrolled);

    // Language
    {
        auto help = Rml::String(i18n::pick(
            "切换界面显示语言，选择后立即生效并保存到 settings.ini。",
            "切換介面顯示語言，選擇後立即生效並儲存到 settings.ini。",
            "Select interface display language. Applied immediately and saved to settings.ini.",
            "UIの表示言語を切り替えます。選択後すぐに反映されます。"));

        auto& btn = left.add_select_button({
            .key = i18n::pick("界面语言", "介面語言", "Language", "表示言語"),
            .getValue = [] { return Rml::String(i18n::lang_display(cfg().language)); },
        });
        left.register_control(btn, right, [this, help](Pane& pane) {
            for (int lang = 0; lang <= 3; ++lang) {
                auto& opt = pane.add_button({
                    .text = i18n::lang_display(lang),
                    .isSelected = [lang] { return cfg().language == lang; },
                });
                opt.on_pressed([this, lang] {
                    play_sound(kSoundClick);
                    if (cfg().language != lang) {
                        cfg().language = lang;
                        commit();
                        ui::rebuild_localized_documents();
                        rebuild_for_language();
                        set_active_tab(2);
                    }
                });
            }
            pane.add_text(help);
        });
    }

    // UI Scale
    {
        static const float kScales[] = {0.0f, 0.75f, 1.0f, 1.25f, 1.5f, 2.0f};
        auto help = Rml::String(i18n::pick(
            "调整菜单字体与控件的界面缩放比例（自动或 75%-200%）。",
            "調整選單字體與控制項的介面縮放比例（自動或 75%-200%）。",
            "Scale factor for UI text and panels (Auto or 75%-200%).",
            "メニューUIの文字・パネル表示倍率を設定します。"));

        auto& btn = left.add_select_button({
            .key = i18n::pick("界面缩放", "介面縮放", "UI Scale", "UIスケール"),
            .getValue = [] {
                if (cfg().ui_scale <= 0.01f) {
                    return Rml::String(i18n::pick("自动", "自動", "Auto", "自動"));
                }
                return Rml::String(std::format("{}%", int(cfg().ui_scale * 100.0f + 0.5f)));
            },
        });
        left.register_control(btn, right, [help](Pane& pane) {
            for (float sc : kScales) {
                Rml::String lbl = sc <= 0.01f
                    ? Rml::String(i18n::pick("自动", "自動", "Auto", "自動"))
                    : Rml::String(std::format("{}%", int(sc * 100.0f + 0.5f)));
                auto& opt = pane.add_button({
                    .text = lbl,
                    .isSelected = [sc] {
                        if (sc <= 0.01f) return cfg().ui_scale <= 0.01f;
                        return std::abs(cfg().ui_scale - sc) < 0.05f;
                    },
                });
                opt.on_pressed([sc] {
                    play_sound(kSoundClick);
                    cfg().ui_scale = sc;
                    commit();
                });
            }
            pane.add_text(help);
        });
    }

    bool_row(left, right,
        i18n::pick("跳过启动画面直进游戏", "跳過啟動畫面直進遊戲", "Skip Launcher", "ランチャーをスキップ"),
        [](auto& s) -> int32_t& { return s.skip_launcher; },
        i18n::pick("下次启动时直接进入游戏（仍可按 F1 打开菜单）。",
                   "下次啟動時直接進入遊戲（仍可按 F1 開啟選單）。",
                   "Start directly into the game on launch (F1 still opens the menu).",
                   "起動時にランチャーをスキップして直接ゲームを開始します (F1でメニュー表示)。"));

    show_help(right, i18n::pick("设置多语言、界面缩放与启动行为。",
                                "設定多語言、介面縮放與啟動行為。",
                                "Configure language, UI scaling, and startup preferences.",
                                "言語・UIスケール・起動動作を設定します。"));
}

}  // namespace ui
