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
    case 5: return i18n::pick("画中画叠加 (角落小屏)", "畫中畫疊加 (角落小螢幕)", "Corner Overlay (PiP)", "ピクチャーインピクチャー");
    case 0: return i18n::pick("上下并排", "上下並排", "Stacked (Even)", "上下表示");
    case 1: return i18n::pick("仅上屏", "僅上螢幕", "Top Screen Only", "上画面のみ");
    case 2: return i18n::pick("仅下屏", "僅下螢幕", "Bottom Screen Only", "下画面のみ");
    case 3: return i18n::pick("自动主屏", "自動主螢幕", "Auto", "自動");
    default: return i18n::pick("左右并排（横屏）", "左右並排（橫屏）", "Side-by-Side (Landscape)", "左右並び（横画面）");
    }
}

const char* pip_corner_label(int corner) {
    switch (corner) {
    case 0: return i18n::pick("左上角 (默认)", "左上角 (預設)", "Top-Left", "左上");
    case 1: return i18n::pick("右上角", "右上角", "Top-Right", "右上");
    case 2: return i18n::pick("左下角", "左下角", "Bottom-Left", "左下");
    case 3: return i18n::pick("右下角", "右下角", "Bottom-Right", "右下");
    default: return i18n::pick("左上角 (默认)", "左上角 (預設)", "Top-Left", "左上");
    }
}

const char* pip_size_label(int size) {
    switch (size) {
    case 6: return i18n::pick("极小 (12%)", "極小 (12%)", "Tiny (12%)", "極小 (12%)");
    case 7: return i18n::pick("超小 (16%)", "超小 (16%)", "X-Small (16%)", "超小 (16%)");
    case 8: return i18n::pick("较小 (20%)", "較小 (20%)", "Mini (20%)", "小さめ (20%)");
    case 0: return i18n::pick("小 (25%)", "小 (25%)", "Small (25%)", "小 (25%)");
    case 1: return i18n::pick("中 (33%)", "中 (33%)", "Medium (33%)", "中 (33%)");
    case 2: return i18n::pick("大 (42%)", "大 (42%)", "Large (42%)", "大 (42%)");
    case 3: return i18n::pick("特大 (52%)", "特大 (52%)", "X-Large (52%)", "特大 (52%)");
    case 4: return i18n::pick("超大 (62%)", "超大 (62%)", "2X-Large (62%)", "超大 (62%)");
    case 5: return i18n::pick("极大 (72%)", "極大 (72%)", "Max (72%)", "最大 (72%)");
    default: return i18n::pick("中 (33%)", "中 (33%)", "Medium (33%)", "中 (33%)");
    }
}

const char* aspect_label(int margin_width) {
    switch (margin_width) {
    case 0: return i18n::pick("原版 4:3 (0 px)", "原版 4:3 (0 px)", "Original 4:3 (0 px)", "オリジナル 4:3 (0 px)");
    case 26: return i18n::pick("宽屏 16:10 (26 px)", "寬螢幕 16:10 (26 px)", "Widescreen 16:10 (26 px)", "ワイド 16:10 (26 px)");
    case 43: return i18n::pick("宽屏 16:9 (43 px)", "寬螢幕 16:9 (43 px)", "Widescreen 16:9 (43 px)", "ワイド 16:9 (43 px)");
    case 64: return i18n::pick("超宽扩展 (64 px)", "超寬擴展 (64 px)", "Ultrawide (64 px)", "ウルトラワイド (64 px)");
    default: return i18n::pick("自定义边距", "自訂邊距", "Custom Margin", "カスタム余白");
    }
}

const char* field_cam_label(int mode) {
    switch (mode) {
    case 1: return i18n::pick("较远 (115%)", "較遠 (115%)", "Far (115%)", "遠め (115%)");
    case 2: return i18n::pick("广角 (130%)", "廣角 (130%)", "Wide (130%)", "ワイド (130%)");
    case 3: return i18n::pick("超广 (145%)", "超廣 (145%)", "Ultra-Wide (145%)", "超ワイド (145%)");
    default: return i18n::pick("原版 (100%)", "原版 (100%)", "Original (100%)", "標準 (100%)");
    }
}

const char* battle_zoom_label(int mode) {
    switch (mode) {
    case 1: return i18n::pick("轻度推近 (115%)", "輕度推近 (115%)", "Mild (115%)", "少し拡大 (115%)");
    case 2: return i18n::pick("中度推近 (125%)", "中度推近 (125%)", "Medium (125%)", "中拡大 (125%)");
    case 3: return i18n::pick("高度推近 (135%)", "高度推近 (135%)", "Strong (135%)", "強拡大 (135%)");
    default: return i18n::pick("关闭 (100%)", "關閉 (100%)", "Off (100%)", "オフ (100%)");
    }
}

const char* filter_label(int filter) {
    switch (filter) {
    case 0: return i18n::pick("自动", "自動", "Auto", "自動");
    case 1: return i18n::pick("像素点对点 (最近邻)", "像素點對點 (最近鄰)", "Pixel (Nearest)", "ドット絵 (ニアレスト)");
    case 2: return i18n::pick("平滑过滤 (线性)", "平滑過濾 (線性)", "Smooth (Linear)", "スムース (リニア)");
    default: return i18n::pick("自动", "自動", "Auto", "自動");
    }
}

const char* ff_speed_label(int speed) {
    switch (speed) {
    case 0: return "2x";
    case 1: return "4x";
    case 2: return i18n::pick("不限速 (Max)", "不限速 (Max)", "Unlimited", "無制限");
    default: return "2x";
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
    const int prevTab = (mTabBar && mTabBar->active_tab_index() >= 0) ? mTabBar->active_tab_index() : 0;
    if (mTabBar) {
        mTabBar->clear_tabs();
    }
    clear_content();
    build_tabs();
    if (mTabBar) {
        mTabBar->set_active_tab(prevTab);
    }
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
            "选择双屏排列方式（快捷键 F2）：左右横屏、画中画角落叠加、上下并排、单屏或自动切换。",
            "選擇雙螢幕排列方式（快捷鍵 F2）：左右橫屏、畫中畫角落疊加、上下並排、單螢幕或自動切換。",
            "Choose how the DS top and bottom screens are arranged (F2 cycles modes).",
            "上下2画面のレイアウトを選択します（F2で切替）。"));

        auto& btn = left.add_select_button({
            .key = i18n::pick("屏幕布局", "螢幕佈局", "Screen Layout", "画面レイアウト"),
            .getValue = [] { return Rml::String(layout_label(cfg().screen_layout)); },
        });
        left.register_control(btn, right, [help](Pane& pane) {
            for (int mode : {4, 5, 0, 1, 2, 3}) {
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

    // PiP Corner (Corner Overlay)
    {
        auto help = Rml::String(i18n::pick(
            "当屏幕布局为“画中画叠加”时，设置下屏（或主副切换后的小屏）叠放在主屏幕的哪个角落（参考 Egg of Time 方案）。",
            "當螢幕佈局為「畫中畫疊加」時，設定小螢幕疊放在主螢幕的哪個角落。",
            "Corner where the secondary screen is overlaid in Corner Overlay (PiP) mode.",
            "ピクチャーインピクチャー時の小画面の配置位置を設定します。"));

        auto& btn = left.add_select_button({
            .key = i18n::pick("小屏叠加位置", "小螢幕疊加位置", "PiP Corner", "小画面位置"),
            .getValue = [] { return Rml::String(pip_corner_label(cfg().pip_corner)); },
        });
        left.register_control(btn, right, [help](Pane& pane) {
            for (int corner : {0, 1, 2, 3}) {
                auto& opt = pane.add_button({
                    .text = pip_corner_label(corner),
                    .isSelected = [corner] { return cfg().pip_corner == corner; },
                });
                opt.on_pressed([corner] {
                    play_sound(kSoundClick);
                    cfg().pip_corner = corner;
                    commit();
                });
            }
            pane.add_text(help);
        });
    }

    // PiP Size (Corner Overlay)
    {
        auto help = Rml::String(i18n::pick(
            "调整画中画叠加小屏的尺寸比例（12% ~ 72%）；开启外置黑边时，超出黑边宽度的较大档位会自然延伸覆盖到主屏边缘。点击小屏区域仍可直接触发下屏触摸。",
            "調整畫中畫疊加小螢幕的尺寸比例（12% ~ 72%）；開啟外置黑邊時，超出黑邊寬度的較大檔位會自然延伸覆蓋到主螢幕邊緣。",
            "Size ratio of the overlaid screen in Corner Overlay mode (12%–72%). Larger sizes extend from the sidebar onto the main screen edge. Clicking inside it still maps to DS touch.",
            "小画面のサイズ倍率（12%〜72%）を設定します。大きいサイズは黒帯からメイン画面端へ重なります。"));

        auto& btn = left.add_select_button({
            .key = i18n::pick("小屏叠加大小", "小螢幕疊加大小", "PiP Size", "小画面サイズ"),
            .getValue = [] { return Rml::String(pip_size_label(cfg().pip_size)); },
        });
        left.register_control(btn, right, [help](Pane& pane) {
            for (int sz : {6, 7, 8, 0, 1, 2, 3, 4, 5}) {
                auto& opt = pane.add_button({
                    .text = pip_size_label(sz),
                    .isSelected = [sz] { return cfg().pip_size == sz; },
                });
                opt.on_pressed([sz] {
                    play_sound(kSoundClick);
                    cfg().pip_size = sz;
                    commit();
                });
            }
            pane.add_text(help);
        });
    }

    bool_row(left, right,
        i18n::pick("小屏优先外置黑边", "小螢幕優先外置黑邊", "Place PiP in Sidebars", "小画面を黒帯へ外出し"),
        [](auto& s) -> int32_t& { return s.pip_prefer_outside; },
        i18n::pick("全屏或宽屏存在左右黑边且空间足够时，自动将画中画小屏放到外侧黑边中，避免遮挡上屏；空间不足时自动回退到角落叠加。",
                   "全螢幕或寬螢幕存在左右黑邊且空間足夠時，自動將畫中畫小螢幕放到外側黑邊中，避免遮擋上螢幕。",
                   "In Corner Overlay (PiP) mode, place the secondary screen in the outer black sidebars when wide enough instead of covering the main screen.",
                   "ワイド画面やフルスクリーン時に左右の余白（黒帯）へ小画面を自動配置し、メイン画面の重なりを防ぎます。"));

    bool_row(left, right,
        i18n::pick("交换双屏位置 (F3)", "交換雙螢幕位置 (F3)", "Swap Screens (F3)", "上下画面入替 (F3)"),
        [](auto& s) -> int32_t& { return s.swap_screens; },
        i18n::pick("对调主屏幕与副屏幕的位置（左右并排为左右对调，画中画为大小屏互换）。",
                   "對調主螢幕與副螢幕的位置。",
                   "Swap top and bottom screens across Horizontal, Stacked, Single, and PiP modes (shortcut F3).",
                   "上画面と下画面の表示位置を入れ替えます (F3)。"));

    // Graphics Filter
    {
        auto help = Rml::String(i18n::pick(
            "选择图像缩放过滤方式（快捷键 F4）：自动、像素最近邻（锐利像素网格）或平滑线性过滤。",
            "選擇圖像縮放過濾方式（快捷鍵 F4）：自動、像素最近鄰或平滑線性過濾。",
            "Scaling filter for Vulkan presentation (shortcut F4): Auto, Pixel (Nearest), or Smooth (Linear).",
            "画面のスケーリングフィルタを選択します (F4)。"));

        auto& btn = left.add_select_button({
            .key = i18n::pick("画面过滤 (F4)", "畫面過濾 (F4)", "Graphics Filter (F4)", "画面フィルタ (F4)"),
            .getValue = [] { return Rml::String(filter_label(cfg().graphics_filter)); },
        });
        left.register_control(btn, right, [help](Pane& pane) {
            for (int flt : {0, 1, 2}) {
                auto& opt = pane.add_button({
                    .text = filter_label(flt),
                    .isSelected = [flt] { return cfg().graphics_filter == flt; },
                });
                opt.on_pressed([flt] {
                    play_sound(kSoundClick);
                    cfg().graphics_filter = flt;
                    commit();
                });
            }
            pane.add_text(help);
        });
    }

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

    // Aspect Ratio Preset (sets margin_width)
    {
        auto help = Rml::String(i18n::pick(
            "一键切换主屏画面比例（通过扩展两侧 3D 视野而非拉伸画面）：原版 4:3 (0px)、16:10 (26px)、16:9 (43px) 或 64px 超宽。",
            "一鍵切換主螢幕畫面比例（透過擴展兩側 3D 視野而非拉伸畫面）：原版 4:3 (0px)、16:10 (26px)、16:9 (43px) 或 64px 超寬。",
            "Quickly switch main screen aspect ratio by expanding 3D side margins without stretching: 4:3 (0px), 16:10 (26px), 16:9 (43px), or 64px.",
            "3D描画の左右視野を拡張してアスペクト比を切り替えます（4:3 / 16:10 / 16:9 / 64px）。"));
        auto& btn = left.add_select_button({
            .key = i18n::pick("画面比例 (16:9扩展)", "畫面比例 (16:9擴展)", "Aspect Ratio", "アスペクト比"),
            .getValue = [] { return Rml::String(aspect_label(cfg().margin_width)); },
        });
        left.register_control(btn, right, [help](Pane& pane) {
            for (int mw : {0, 43, 26, 64}) {
                auto& opt = pane.add_button({
                    .text = aspect_label(mw),
                    .isSelected = [mw] { return cfg().margin_width == mw; },
                });
                opt.on_pressed([mw] {
                    play_sound(kSoundClick);
                    cfg().margin_width = mw;
                    commit();
                });
            }
            pane.add_text(help);
        });
    }

    // Side margin width
    {
        auto help = Rml::String(i18n::pick(
            "微调扩展 3D/2D 两侧视野边距像素 (0 = 标准 4:3，43 = 16:9，最多 64 像素)。",
            "微調擴展 3D/2D 兩側視野邊距像素 (0 = 標準 4:3，43 = 16:9，最多 64 像素)。",
            "Fine-tune extra 3D side margin width rendered outside standard 256px (0 = 4:3, 43 = 16:9, up to 64px).",
            "標準256pxの左右に追加描画するワイド余白幅を微調整します (0〜64px、43=16:9)。"));
        auto& btn = left.add_child<NumberButton>(NumberButton::Props{
            .key = i18n::pick("宽屏侧边距", "寬螢幕側邊距", "Side Margin Width", "ワイド余白幅"),
            .getValue = [] { return cfg().margin_width; },
            .setValue = [](int v) {
                cfg().margin_width = std::clamp(v, 0, 64);
                commit();
            },
            .min = 0,
            .max = 64,
            .step = 1,
            .suffix = " px",
        });
        auto onFocus = [&right, help](Rml::Event&) { show_help(right, help); };
        btn.listen(Rml::EventId::Focus, onFocus);
        btn.listen(Rml::EventId::Mouseover, onFocus);
    }

    // Field Camera Distance (non-battle spring arm)
    {
        auto help = Rml::String(i18n::pick(
            "调整非战斗探索模式下相机弹簧臂长度（100% ~ 145%），拉远相机可看到更广的地图范围。",
            "調整非戰鬥探索模式下相機彈簧臂長度（100% ~ 145%），拉遠相機可看到更廣的地圖範圍。",
            "Adjusts the non-battle field camera distance (100%–145%) to pull the camera back for a wider view.",
            "探索時のカメラ距離（100%〜145%）を調整し、より広いフィールドを見渡せます。"));
        auto& btn = left.add_select_button({
            .key = i18n::pick("探索相机视距", "探索相機視距", "Field Camera Distance", "探索カメラ距離"),
            .getValue = [] { return Rml::String(field_cam_label(cfg().field_camera_dist)); },
        });
        left.register_control(btn, right, [help](Pane& pane) {
            for (int m : {0, 1, 2, 3}) {
                auto& opt = pane.add_button({
                    .text = field_cam_label(m),
                    .isSelected = [m] { return cfg().field_camera_dist == m; },
                });
                opt.on_pressed([m] {
                    play_sound(kSoundClick);
                    cfg().field_camera_dist = m;
                    commit();
                });
            }
            pane.add_text(help);
        });
    }

    // Battle Camera Zoom (16:9 side black-bar mitigation)
    {
        auto help = Rml::String(i18n::pick(
            "在 16:9 宽屏战斗中略微推近 3D 战斗镜头（115% ~ 135%），让 3D 地面与场景铺满两侧，减少战斗左右黑边。",
            "在 16:9 寬螢幕戰鬥中略微推近 3D 戰鬥鏡頭（115% ~ 135%），讓 3D 地面與場景鋪滿兩側，減少戰鬥左右黑邊。",
            "Slightly zooms the 3D battle camera in 16:9 widescreen (115%–135%) so the 3D arena fills the side margins.",
            "16:9戦闘時に3Dカメラを少しズームし、左右の黒帯を減らします。"));
        auto& btn = left.add_select_button({
            .key = i18n::pick("宽屏战斗镜头缩放", "寬螢幕戰鬥鏡頭縮放", "Widescreen Battle Zoom", "ワイド戦闘ズーム"),
            .getValue = [] { return Rml::String(battle_zoom_label(cfg().battle_camera_zoom)); },
        });
        left.register_control(btn, right, [help](Pane& pane) {
            for (int m : {0, 1, 2, 3}) {
                auto& opt = pane.add_button({
                    .text = battle_zoom_label(m),
                    .isSelected = [m] { return cfg().battle_camera_zoom == m; },
                });
                opt.on_pressed([m] {
                    play_sound(kSoundClick);
                    cfg().battle_camera_zoom = m;
                    commit();
                });
            }
            pane.add_text(help);
        });
    }

    bool_row(left, right,
        i18n::pick("战斗下屏血条右移 (实验)", "戰鬥下螢幕血條右移 (實驗)", "Battle HUD Split (Exp.)", "戦闘HUD右端分割 (実験)"),
        [](auto& s) -> int32_t& { return s.battle_hud_split; },
        i18n::pick("进入战斗时，将下屏中队伍角色的血条/状态栏裁剪拆分并贴靠到主屏最右侧对应精灵旁（需在“画中画叠加”布局下生效）。",
                   "進入戰鬥時，將下螢幕中隊伍角色的血條/狀態欄裁剪拆分並貼靠到主螢幕最右側對應精靈旁。",
                   "In battle (Corner Overlay mode), crops party status bars from the bottom screen and places them along the right edge beside the sprites.",
                   "戦闘中、下画面のパーティステータス欄を切り出して右端のスプライト横に配置します。"));

    bool_row(left, right,
        i18n::pick("性能叠加层 (FPS/卡顿监测)", "效能疊加層 (FPS/卡頓監測)", "Performance Overlay", "パフォーマンス表示"),
        [](auto& s) -> int32_t& { return s.show_perf_overlay; },
        i18n::pick("在画面左上角显示实时 FPS、帧耗时 (ms)、峰值卡顿耗时与 ARM9 PC；同时自动将 >40ms 的卡顿帧写入 perf_spikes.log。",
                   "在畫面左上角顯示即時 FPS、幀耗時 (ms)、峰值卡頓耗時與 ARM9 PC；同時自動將 >40ms 的卡頓幀寫入 perf_spikes.log。",
                   "Shows live FPS, frame time (ms), spike peak, and ARM9 PC in the top-left corner, and logs >40ms spikes to perf_spikes.log.",
                   "左上にFPS・フレーム時間・スパイク最大値・ARM9 PCを表示します。"));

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
        i18n::pick("小屏优先外置黑边", "小螢幕優先外置黑邊", "Place PiP in Sidebars", "小画面を黒帯へ外出し"),
        [](auto& s) -> int32_t& { return s.pip_prefer_outside; },
        i18n::pick("全屏或宽屏存在左右黑边且空间足够时，自动将画中画小屏放到外侧黑边中，避免遮挡上屏；空间不足时自动回退到角落叠加。",
                   "全螢幕或寬螢幕存在左右黑邊且空間足夠時，自動將畫中畫小螢幕放到外側黑邊中，避免遮擋上螢幕。",
                   "In Corner Overlay (PiP) mode, place the secondary screen in the outer black sidebars when wide enough instead of covering the main screen.",
                   "ワイド画面やフルスクリーン時に左右の余白（黒帯）へ小画面を自動配置し、メイン画面の重なりを防ぎます。"));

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

    // Fast-Forward Speed
    {
        auto help = Rml::String(i18n::pick(
            "设置按住加速键（默认 Tab，可在按键设置中更改）时的游戏运行倍率。",
            "設定按住加速鍵（預設 Tab）時的遊戲運行倍率。",
            "Target speed when holding the Fast-Forward key (default: Tab).",
            "早送りキー（初期設定 Tab）押下時の動作速度を設定します。"));

        auto& btn = left.add_select_button({
            .key = i18n::pick("快进倍率", "快進倍率", "Fast-Forward Speed", "早送り速度"),
            .getValue = [] { return Rml::String(ff_speed_label(cfg().fast_forward_speed)); },
        });
        left.register_control(btn, right, [help](Pane& pane) {
            for (int spd : {0, 1, 2}) {
                auto& opt = pane.add_button({
                    .text = ff_speed_label(spd),
                    .isSelected = [spd] { return cfg().fast_forward_speed == spd; },
                });
                opt.on_pressed([spd] {
                    play_sound(kSoundClick);
                    cfg().fast_forward_speed = spd;
                    commit();
                });
            }
            pane.add_text(help);
        });
    }

    bool_row(left, right,
        i18n::pick("小屏优先外置黑边", "小螢幕優先外置黑邊", "Place PiP in Sidebars", "小画面を黒帯へ外出し"),
        [](auto& s) -> int32_t& { return s.pip_prefer_outside; },
        i18n::pick("全屏或宽屏存在左右黑边且空间足够时，自动将画中画小屏放到外侧黑边中，避免遮挡上屏；空间不足时自动回退到角落叠加。",
                   "全螢幕或寬螢幕存在左右黑邊且空間足夠時，自動將畫中畫小螢幕放到外側黑邊中，避免遮擋上螢幕。",
                   "In Corner Overlay (PiP) mode, place the secondary screen in the outer black sidebars when wide enough instead of covering the main screen.",
                   "ワイド画面やフルスクリーン時に左右の余白（黒帯）へ小画面を自動配置し、メイン画面の重なりを防ぎます。"));

    bool_row(left, right,
        i18n::pick("窗口失焦时暂停", "視窗失焦時暫停", "Pause When Unfocused", "非アクティブ時に一時停止"),
        [](auto& s) -> int32_t& { return s.pause_unfocused; },
        i18n::pick("切换到其他窗口时自动暂停游戏，切回窗口后自动恢复。",
                   "切換到其他視窗時自動暫停遊戲，切回視窗後自動恢復。",
                   "Automatically pause emulation while the window loses focus.",
                   "ウィンドウが非アクティブになった時に一時停止します。"));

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
