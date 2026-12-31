#include "settings_window.hpp"

#include "app.hpp"
#include "bool_button.hpp"
#include "button.hpp"
#include "custom_cheats_window.hpp"
#include "modal.hpp"
#include "number_button.hpp"
#include "pane.hpp"
#include "slider.hpp"
#include "string_button.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"

#include <SDL3/SDL.h>
#include <SDL3/SDL_gamepad.h>
#include <SDL3/SDL_keyboard.h>
#include <SDL3/SDL_timer.h>
#include <algorithm>
#include <cctype>
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <cstdlib>
#include <format>
#include <functional>
#include <iterator>
#include <string>
#include <vector>

namespace ui {
namespace {

// 设置窗口内的页签序号(0 起)。
constexpr int kControlsTabIndex = 4;
constexpr int kDebugTabIndex = 5;
constexpr int kGameDataTabIndex = 6;
constexpr int kGeneralTabIndex = 7;
constexpr int kCheatsTabIndex = 8;

// 抓键超时与手柄轴触发阈值(与独立 ControlsWindow 完全一致)。
constexpr Uint64 kCaptureTimeoutMs = 8000;
constexpr int kAxisCaptureThreshold = 22000;
// 调试遥测文本的刷新间隔(毫秒)。
constexpr Uint64 kTelemetryRefreshMs = 200;

// 「战斗调试」敌人入场 HP 覆盖的上限。超过 65535 由宿主保存。
constexpr int kMaxEnemyHpOverride = 9999999;

Mm3UiSettings& cfg() { return app().settings; }

bool sRestartPromptOpen = false;

void apply_live() {
    apply_scale();
    app().emit(MM3_ACT_SETTINGS_CHANGED);
}

void commit() {
    apply_live();
}

// 按键绑定提交:先把绑定回写到 settings,再通知宿主。
void commit_bindings() {
    app().sync_settings_from_bindings();
    app().emit(MM3_ACT_SETTINGS_CHANGED);
}

SDL_Gamepad* first_gamepad() {
    int count = 0;
    SDL_JoystickID* ids = SDL_GetGamepads(&count);
    SDL_Gamepad* res = nullptr;
    if (ids && count > 0) {
        res = SDL_GetGamepadFromID(ids[0]);
        if (!res) res = SDL_OpenGamepad(ids[0]);
    }
    SDL_free(ids);
    return res;
}

SDL_GamepadType gamepad_type() {
    SDL_Gamepad* pad = first_gamepad();
    return pad ? SDL_GetGamepadType(pad) : SDL_GAMEPAD_TYPE_STANDARD;
}

Rml::String gamepad_name() {
    SDL_Gamepad* pad = first_gamepad();
    const char* n = pad ? SDL_GetGamepadName(pad) : nullptr;
    return n ? Rml::String(n) : Rml::String(i18n::pick("未检测到手柄", "未偵測到手把", "No gamepad detected", "コントローラー未接続"));
}

Rml::String key_text(SDL_Scancode sc) {
    std::string t = ::input::key_label(sc);
    if (t == "Return") t = "Enter";
    return t.empty() ? Rml::String(i18n::pick("未绑定", "未綁定", "Unbound", "未設定")) : Rml::String(t);
}

Rml::String pad_text(const ::input::PadInput& p) {
    std::string t = ::input::pad_label(p, gamepad_type());
    return t.empty() ? Rml::String(i18n::pick("未绑定", "未綁定", "Unbound", "未設定")) : Rml::String(t);
}

const char* control_action_name(::input::Action a) {
    using A = ::input::Action;
    switch (a) {
    case A::Up: return i18n::pick("方向 上", "方向 上", "D-Pad Up", "十字キー 上");
    case A::Down: return i18n::pick("方向 下", "方向 下", "D-Pad Down", "十字キー 下");
    case A::Left: return i18n::pick("方向 左", "方向 左", "D-Pad Left", "十字キー 左");
    case A::Right: return i18n::pick("方向 右", "方向 右", "D-Pad Right", "十字キー 右");
    case A::A: return "A";
    case A::B: return "B";
    case A::X: return "X";
    case A::Y: return "Y";
    case A::L: return "L";
    case A::R: return "R";
    case A::Select: return "SELECT";
    case A::Start: return "START";
    case A::OpenMenu: return i18n::pick("打开菜单", "開啟選單", "Open Menu", "メニューを開く");
    case A::Fullscreen: return i18n::pick("切换全屏", "切換全螢幕", "Fullscreen", "フルスクリーン");
    case A::DeveloperTools: return i18n::pick("开发者工具（需 --dev-tools）", "開發者工具（需 --dev-tools）", "Developer tools (--dev-tools)", "開発ツール (--dev-tools)");
    case A::OpenCheats: return i18n::pick("打开金手指面板", "開啟金手指面板", "Open Cheats", "チート画面を開く");
    case A::FastForward: return i18n::pick("快进 / 加速", "快進 / 加速", "Fast Forward", "早送り");
    case A::SlotSave: return i18n::pick("即时存档：保存", "即時存檔：保存", "Save State: Save", "ステート保存");
    case A::SlotLoad: return i18n::pick("即时存档：读取", "即時存檔：讀取", "Save State: Load", "ステート読込");
    case A::SlotPrev: return i18n::pick("即时存档：上一槽位", "即時存檔：上一槽位", "Save State: Prev Slot", "ステート：前のスロット");
    case A::SlotNext: return i18n::pick("即时存档：下一槽位", "即時存檔：下一槽位", "Save State: Next Slot", "ステート：次のスロット");
    default: return "";
    }
}

const char* layout_label(int layout) {
    switch (layout) {
    case 4: return i18n::pick("左右并排（横屏）", "左右並排（橫屏）", "Side-by-Side (Landscape)", "左右並び（横画面）");
    case 5: return i18n::pick("画中画叠加 (角落叠加)", "畫中畫疊加 (角落疊加)", "Corner Overlay (PiP)", "ピクチャーインピクチャー");
    case 0: return i18n::pick("上下并排", "上下並排", "Stacked (Even)", "上下表示");
    case 1: return i18n::pick("仅上屏", "僅上螢幕", "Top Screen Only", "上画面のみ");
    case 2: return i18n::pick("仅下屏", "僅下螢幕", "Bottom Screen Only", "下画面のみ");
    case 3: return i18n::pick("自动主屏", "自動主螢幕", "Auto", "自動");
    default: return i18n::pick("左右并排（横屏）", "左右並排（橫屏）", "Side-by-Side (Landscape)", "左右並び（横画面）");
    }
}

const char* small_pos_label(int pos) {
    switch (pos) {
    case 0: return i18n::pick("居上", "居上", "Top", "上側");
    case 1: return i18n::pick("居中", "居中", "Center", "中央");
    case 2: return i18n::pick("居下", "居下", "Bottom", "下側");
    default: return i18n::pick("居中", "居中", "Center", "中央");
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
    case 3: return i18n::pick("锐化 (Sharp)", "銳化 (Sharp)", "Sharp", "シャープ");
    case 4: return i18n::pick("扫描线 (CRT)", "掃描線 (CRT)", "Scanline (CRT)", "スキャンライン");
    case 5: return i18n::pick("LCD 子像素", "LCD 子畫素", "LCD Subpixel", "LCD サブピクセル");
    case 6: return i18n::pick("NDS 色彩校正", "NDS 色彩校正", "NDS Color", "NDS 色補正");
    case 7: return i18n::pick("亮度/对比度", "亮度/對比", "Brightness/Contrast", "明るさ/コントラスト");
    case 8: return i18n::pick("饱和度", "飽和度", "Saturation", "彩度");
    case 9: return i18n::pick("NTSC 渗色", "NTSC 滲色", "NTSC Bleed", "NTSC にじみ");
    case 10: return i18n::pick("强锐化", "強銳化", "Ultra Sharp", "強シャープ");
    case 11: return i18n::pick("DMG 绿屏", "DMG 綠屏", "DMG Green", "DMG グリーン");
    case 12: return i18n::pick("高清增强", "高清增強", "HD Enhance", "HD エンハンス");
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

const char* render_scale_label(int scale) {
    switch (scale) {
    case 1: return i18n::pick("1× (256×192 原版)", "1× (256×192 原版)", "1× (256×192 Original)", "1× (256×192 オリジナル)");
    case 2: return i18n::pick("2× (512×384)", "2× (512×384)", "2× (512×384)", "2× (512×384)");
    case 3: return i18n::pick("3× (768×576)", "3× (768×576)", "3× (768×576)", "3× (768×576)");
    case 4:
    default: return i18n::pick("4× (1024×768 推荐)", "4× (1024×768 推薦)", "4× (1024×768 Recommended)", "4× (1024×768 推奨)");
    }
}

void show_help(Pane& rightPane, const Rml::String& text) {
    rightPane.clear();
    rightPane.add_text(text);
}

// ---- 游戏数据页:实时背包 / 战车（数据由宿主通过 mm3_ui_set_native_game_data 推送） ----

const char* item_category_label(int category) {
    switch (category) {
    case 0: return i18n::pick("恢复道具", "恢復道具", "Recovery Items", "回復アイテム");
    case 1: return i18n::pick("战斗道具", "戰鬥道具", "Battle Items", "戦闘アイテム");
    case 2: return i18n::pick("特殊/任务道具", "特殊/任務道具", "Special / Quest Items", "特殊・クエスト");
    case 3: return i18n::pick("装备", "裝備", "Equipment", "装備");
    default: return "";
    }
}

const char* equipment_slot_label(int slot) {
    switch (slot) {
    case 0: return i18n::pick("底盘", "底盤", "Chassis", "シャーシ");
    case 1: return i18n::pick("C装置", "C裝置", "Control Device", "Cユニット");
    case 2: return i18n::pick("引擎1", "引擎1", "Engine 1", "エンジン1");
    case 3: return i18n::pick("引擎2", "引擎2", "Engine 2", "エンジン2");
    case 4: return i18n::pick("装备1", "裝備1", "Weapon 1", "装備1");
    case 5: return i18n::pick("装备2", "裝備2", "Weapon 2", "装備2");
    case 6: return i18n::pick("装备3", "裝備3", "Weapon 3", "装備3");
    case 7: return i18n::pick("装备4", "裝備4", "Weapon 4", "装備4");
    case 8: return i18n::pick("装备5", "裝備5", "Weapon 5", "装備5");
    default: return "";
    }
}

std::string game_data_vehicle_name(const Mm3NativeGameData& d, int index) {
    const char* raw = d.vehicle_name[index];
    std::size_t len = 0;
    while (len < MM3_NATIVE_VEHICLE_NAME_BYTES && raw[len] != '\0') {
        ++len;
    }
    return std::string(raw, len);
}

// 可见战车集合（运行状态 / 数量 / ID / 名称 / 容量）的签名：变化时重建左栏列表。
int game_data_vehicle_signature(const Mm3NativeGameData& d) {
    uint32_t h = 2166136261u;
    auto mix = [&h](uint32_t value) { h = (h ^ value) * 16777619u; };
    mix(static_cast<uint32_t>(d.running));
    mix(static_cast<uint32_t>(d.vehicle_count));
    const int count = std::clamp(d.vehicle_count, 0, MM3_NATIVE_MAX_VEHICLES);
    for (int v = 0; v < count; ++v) {
        mix(static_cast<uint32_t>(d.vehicle_id[v]));
        mix(static_cast<uint32_t>(d.vehicle_capacity[v]));
        for (int i = 0; i < MM3_NATIVE_VEHICLE_NAME_BYTES; ++i) {
            mix(static_cast<unsigned char>(d.vehicle_name[v][i]));
        }
    }
    return static_cast<int>(h & 0x7FFFFFFFu);
}

template <typename Ref>
void bool_row(Pane& left, Pane& right, Rml::String key, Ref getRef, Rml::String help,
              std::function<bool()> isDisabled = {}) {
    auto disabled = isDisabled;
    auto& row = left.add_child<BoolButton>(BoolButton::Props{
        .key = std::move(key),
        .getValue = [getRef] { return getRef(cfg()) != 0; },
        .setValue = [getRef](bool v) {
            getRef(cfg()) = v ? 1 : 0;
            commit();
        },
        .isDisabled = std::move(isDisabled),
        .isModified = [] { return false; },
    });
    auto onFocus = [&right, help, disabled = std::move(disabled)](Rml::Event&) {
        if (!disabled || !disabled()) {
            show_help(right, help);
        }
    };
    row.listen(Rml::EventId::Focus, onFocus);
    row.listen(Rml::EventId::Mouseover, onFocus);
}

// 叠加层显示项:直接读写 overlay_flags 的单个 bit,改完立即生效。
void overlay_flag_row(Pane& left, Pane& right, Rml::String key, int32_t bit, Rml::String help) {
    auto& row = left.add_child<BoolButton>(BoolButton::Props{
        .key = std::move(key),
        .getValue = [bit] { return (cfg().overlay_flags & bit) != 0; },
        .setValue = [bit](bool v) {
            if (v) {
                cfg().overlay_flags |= bit;
            } else {
                cfg().overlay_flags &= ~bit;
            }
            cfg().overlay_flags &= 0x0F;
            commit();
        },
        .isModified = [] { return false; },
    });
    auto onFocus = [&right, help](Rml::Event&) { show_help(right, help); };
    row.listen(Rml::EventId::Focus, onFocus);
    row.listen(Rml::EventId::Mouseover, onFocus);
}

// ---- 金手指(共 48 项,bit0..bit41 与 bit50..bit54 开关 + bit42..bit49 多档倍率) ----
// bit0..bit31 存放在 Mm3UiSettings::cheat_flags,bit32..bit54 存放在 cheat_flags_hi 的低 23 位:
//   hi bit0..bit8  <=> 全局 bit32..bit40(既有布尔开关)
//   hi bit9        <=> 全局 bit41(按住 B 键行走立刻遇敌)
//   hi bit10..bit12<=> 全局 bit42..bit44(战斗结算经验倍率,0..7)
//   hi bit13..bit15<=> 全局 bit45..bit47(战斗结算金钱倍率,0..5)
//   hi bit16..bit17<=> 全局 bit48..bit49(移动速度倍率,0..3)
//   hi bit18       <=> 全局 bit50(战后敌人全物品掉落)
//   hi bit19..bit22<=> 全局 bit51..bit54(恢复/战斗/特殊道具/装备首格数量锁定 99)
constexpr uint32_t kCheatFlagHiMask = 0x7FFFFFu;

// 多档倍率位字段(全部复用既有 cheat_flags / cheat_flags_hi,不新增结构体字段)。
constexpr int kCheatExpShift = 10;
constexpr uint32_t kCheatExpMask = 0x7u;
constexpr int kCheatMoneyShift = 13;
constexpr uint32_t kCheatMoneyMask = 0x7u;
constexpr int kCheatMoveShift = 16;
constexpr uint32_t kCheatMoveMask = 0x3u;

bool cheats_disabled() { return app().telemetry.wan_active != 0; }

bool cheat_bit(int bit) {
    if (bit < 32) {
        return (cfg().cheat_flags & (uint32_t{1} << bit)) != 0;
    }
    return (cfg().cheat_flags_hi & (uint32_t{1} << (bit - 32))) != 0;
}

// 写单个 bit 后立即通知宿主;高 32 位始终保持只有 bit32..bit54 有效。
void set_cheat_bit(int bit, bool on) {
    if (bit < 32) {
        const uint32_t mask = uint32_t{1} << bit;
        cfg().cheat_flags = on ? (cfg().cheat_flags | mask) : (cfg().cheat_flags & ~mask);
    } else {
        const uint32_t mask = uint32_t{1} << (bit - 32);
        cfg().cheat_flags_hi =
            on ? (cfg().cheat_flags_hi | mask) : (cfg().cheat_flags_hi & ~mask);
        cfg().cheat_flags_hi &= kCheatFlagHiMask;
    }
    app().emit(MM3_ACT_SETTINGS_CHANGED);
}

// 读取一个多档位字段(已带范围裁剪)。
uint32_t cheat_field_get(int shift, uint32_t mask) {
    return (cfg().cheat_flags_hi >> shift) & mask;
}

// 写入一个多档位字段:只替换该字段所在的位,其余位保持不变。
void cheat_field_set(int shift, uint32_t mask, uint32_t value) {
    const uint32_t bits = mask << shift;
    cfg().cheat_flags_hi = (cfg().cheat_flags_hi & ~bits) | ((value & mask) << shift);
    cfg().cheat_flags_hi &= kCheatFlagHiMask;
}

// 战斗结算经验倍率:0=关闭(1x), 1=2x, 2=4x, 3=8x, 4=16x, 5=32x, 6=64x, 7=128x。
int cheat_exp_rate() {
    const uint32_t v = cheat_field_get(kCheatExpShift, kCheatExpMask);
    return v > 7 ? 0 : int(v);
}

void set_cheat_exp_rate(int v) {
    if (v < 0) v = 0;
    if (v > 7) v = 7;
    cheat_field_set(kCheatExpShift, kCheatExpMask, uint32_t(v));
}

// 战斗结算金钱倍率:0=关闭(1x), 1=2x, 2=3x, 3=5x, 4=10x, 5=100x。
// 兼容读取旧的 cheat_flags bit8「战斗金钱获得 100 倍」开关。
int cheat_money_rate() {
    const uint32_t v = cheat_field_get(kCheatMoneyShift, kCheatMoneyMask);
    if (v == 0 && (cfg().cheat_flags & (uint32_t{1} << 8)) != 0) {
        return 5;  // 旧开关 => 100x
    }
    return v > 5 ? 0 : int(v);
}

void set_cheat_money_rate(int v) {
    if (v < 0) v = 0;
    if (v > 5) v = 5;
    cheat_field_set(kCheatMoneyShift, kCheatMoneyMask, uint32_t(v));
    cfg().cheat_flags &= ~(uint32_t{1} << 8);  // 迁移到多档位后清掉旧 100 倍开关
}

// 移动速度倍率:0=关闭(1x), 1=1.5x, 2=2x, 3=2.5x。
// 兼容读取旧的 cheat_flags bit10「移动速度 2 倍」开关。
int cheat_move_rate() {
    const uint32_t v = cheat_field_get(kCheatMoveShift, kCheatMoveMask);
    if (v == 0 && (cfg().cheat_flags & (uint32_t{1} << 10)) != 0) {
        return 2;  // 旧开关 => 2x
    }
    return v > 3 ? 0 : int(v);
}

void set_cheat_move_rate(int v) {
    if (v < 0) v = 0;
    if (v > 3) v = 3;
    cheat_field_set(kCheatMoveShift, kCheatMoveMask, uint32_t(v));
    cfg().cheat_flags &= ~(uint32_t{1} << 10);  // 迁移到多档位后清掉旧 2 倍开关
}

// 金手指条目:label 为左侧开关标题,help 为右侧详细中文说明(含快捷键提示)。
struct CheatEntry {
    int bit;
    const char* label;
    const char* help;
};

// 分类 1:战斗辅助(bit 0..9 与 bit50;bit8 已迁移为「战斗结算金钱倍率」多档位,不再作为布尔开关)。
const CheatEntry kCheatCombat[] = {
    {0, "战斗中 HP/SP 不减", "战斗中我方全员 HP 与 SP 都不会减少，可放心连续使用高消耗特技。"},
    {1, "战斗中全员无异常状态", "战斗中我方全员免疫中毒、麻痹、睡眠等一切异常状态。"},
    {2, "常会心一击", "我方物理攻击恒定触发会心一击，伤害按会心倍率结算。"},
    {3, "特技无限 / 战车弹药不减", "特技消耗不再扣减，战车炮弹与弹药数量保持满值。"},
    {4, "无限制使用特殊炮弹（发射选第1武器）",
     "特殊炮弹不受携带数量限制；发射时请在武器栏选择第 1 个武器槽。"},
    {5, "乘坐战车也可用人的武器", "乘车状态下仍可选择并使用角色的人类武器进行攻击。"},
    {6, "敌人 HP 为 1", "所有敌人进入战斗时 HP 按 1 结算，一击即可击破。"},
    {7, "敌人道具必掉（战车装备必3星）", "敌人必定掉落携带道具，且战车装备掉落必为 3 星品质。"},
    {9, "闪光敌人必出", "野外随机遇敌时必定出现闪光（稀有）敌人。"},
    {50, "战后敌人全物品掉落", "战斗胜利后，每个敌人会掉落其掉落表中的全部物品（原版每只敌人通常只掉其中 1 件，不要跟敌人道具必掉（战车三星）一起开）。"},
};

// 分类 2:探索与遇敌(bit 11..18、41;bit10 已迁移为「移动速度倍率」多档位)。
const CheatEntry kCheatExplore[] = {
    {11, "无视障碍物（按住 R 键穿墙）", "按住 R 键移动即可穿过墙壁、岩石等地形障碍。"},
    {12, "迷彩盾 / 驱敌常开", "迷彩盾效果常驻，无需使用驱敌道具即可持续生效。"},
    {13, "完全不遇敌", "野外移动完全不触发随机遇敌。"},
    {14, "必定遇敌", "野外每一步都会触发随机遇敌。"},
    {15, "低遇敌（判定间隔 64 步）", "遇敌判定间隔放宽到 64 步，长途移动几乎不会被打断。"},
    {16, "转送装置至除错地图（按住 R+B）", "同时按住 R 与 B 触发转送装置，直接进入除错（Debug）地图。"},
    {17, "再挑战通缉犯", "已击败的通缉犯可以重复再战，方便刷取掉落与赏金。"},
    {18, "通缉 BOSS 全开 / 逃走中（可能影响剧情）",
     "通缉 BOSS 全部解锁并标记为逃走中；可能影响剧情推进，请谨慎开启。"},
    {41, "按住 B 键行走立刻遇敌",
     "开启后平时行走不遇敌，按住 B 键移动即可立刻触发遇敌，适合定向刷怪。"},
};

// 分类 3:战车与改造(bit 19..26)。
const CheatEntry kCheatTank[] = {
    {19, "战车装甲以外重量为 0", "战车除装甲外所有部件重量归零，机动性与载重大幅提升。"},
    {20, "全战车可载 18 个道具", "所有战车的道具携带上限提升到 18 个。"},
    {21, "全战车双重引擎", "所有战车自动支持双重引擎，可同时安装两台引擎。"},
    {22, "战车超重也可改造", "战车超出载重上限时仍可进入改造界面。"},
    {23, "守备力 / 特殊弹仓 0~127 自由改", "改造时守备力与特殊弹仓容量可在 0~127 之间任意设定。"},
    {24, "解除人 / 车全装备限制", "解除角色与战车的全部装备（武器 / 防具 / 饰品）限制。"},
    {25, "制造无需素材 / 改造无需稀有金属", "制造战车部件不再消耗素材，改造不再消耗稀有金属。"},
    {26, "改造可改到最大（满级后循环重来）", "改造等级可直接拉到上限，满级后继续改造会循环重新计算。"},
};

// 分类 4:商店、道具与角色(bit 27..40、51..54)。
const CheatEntry kCheatShop[] = {
    {27, "金钱与印章最大", "金钱与印章数量直接拉满到上限。"},
    {28, "道具使用后不减", "消耗类道具使用后数量不会减少。"},
    {29, "仓库道具全 3 星", "仓库中的所有道具品质变为 3 星。"},
    {30, "店内购入车用品必 3 星", "在商店购买战车用品时必定获得 3 星品质。"},
    {31, "贩卖机必中奖", "自动贩卖机抽奖必定中奖。"},
    {32, "可购入非卖车用品", "商店中可以买到原本属于非卖的车辆用品。"},
    {33, "店内商品无款式限制", "商店不再限制可选款式，任意款式都可以购买。"},
    {34, "商店卖全物品（START+↑人/←车/→弹）",
     "商店出售全部物品；进入商店后按住 START，再按 ↑（人物）/ ←（战车）/ →（炮弹）切换分类。"},
    {35, "特斯拉铁桶 120%", "特斯拉铁桶效果提升到 120%。"},
    {36, "全员经验值 99999999", "我方全员经验值直接设为 99999999。"},
    {37, "全员能力 9999", "我方全员各项能力值设为 9999。"},
    {38, "背包全物品 x95", "背包内全部物品数量变为 95。"},
    {39, "背包全装备 x95", "背包内全部装备数量变为 95。"},
    {40, "背包全道具 x95（含特殊/任务道具）",
     "背包内全部道具（含特殊道具与任务道具）数量变为 95。"},
    {51, "恢复道具首格数量锁定 99", "恢复道具页第一个格子有物品时，其数量每帧固定为 99；空槽不处理。"},
    {52, "战斗道具首格数量锁定 99", "战斗道具页第一个格子有物品时，其数量每帧固定为 99；空槽不处理。"},
    {53, "特殊道具首格数量锁定 99", "特殊道具页第一个格子有物品时，其数量每帧固定为 99；空槽不处理。"},
    {54, "装备首格数量锁定 99", "装备页第一个格子有物品时，其数量每帧固定为 99；空槽不处理。"},
};

// 金手指单项:左侧 BoolButton(标题即中文金手指名),右栏显示该项详细说明。
void cheat_row(Pane& left, Pane& right, const CheatEntry& entry) {
    const int bit = entry.bit;
    const Rml::String help = Rml::String(entry.label) + " — " + entry.help;
    auto& row = left.add_child<BoolButton>(BoolButton::Props{
        .key = entry.label,
        .getValue = [bit] { return cheat_bit(bit); },
        .setValue = [bit](bool v) { set_cheat_bit(bit, v); },
        .isDisabled = [] { return cheats_disabled(); },
        .isModified = [] { return false; },
    });
    auto onFocus = [&right, help](Rml::Event&) { show_help(right, help); };
    row.listen(Rml::EventId::Focus, onFocus);
    row.listen(Rml::EventId::Mouseover, onFocus);
}

// 按分类批量添加:先加分类标题,再按表内顺序(严格 bit 升序)添加布尔开关。
template <std::size_t N>
void add_cheat_section(
    Pane& left, Pane& right, const Rml::String& title, const CheatEntry (&entries)[N]) {
    left.add_section(title);
    for (const auto& entry : entries) {
        cheat_row(left, right, entry);
    }
}

struct CustomCheatGroupView {
    std::string title;
    bool enabled = true;
};

std::string trim_space(const std::string& text) {
    std::size_t begin = 0;
    while (begin < text.size() && std::isspace(static_cast<unsigned char>(text[begin])) != 0) {
        ++begin;
    }
    std::size_t end = text.size();
    while (end > begin && std::isspace(static_cast<unsigned char>(text[end - 1])) != 0) {
        --end;
    }
    return text.substr(begin, end - begin);
}

// 只把 ASCII 字母转小写（UTF-8 多字节保持不变，用于不区分大小写的筛选）。
std::string lower_utf8_ascii(std::string text) {
    for (char& c : text) {
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    }
    return text;
}

bool starts_with_off_marker(const std::string& text) {
    if (text.size() < 4) {
        return false;
    }
    const auto lower = [](unsigned char c) {
        return static_cast<char>(std::tolower(c));
    };
    return lower(static_cast<unsigned char>(text[0])) == 'o'
        && lower(static_cast<unsigned char>(text[1])) == 'f'
        && lower(static_cast<unsigned char>(text[2])) == 'f'
        && text[3] == ' ';
}

// 只解析界面需要的分组标题/开关状态；执行引擎在宿主侧解析同一份文本。
// 规则必须与 CustomCheats.cs 的 ParseSectionTitles 保持一致。
std::vector<CustomCheatGroupView> parse_custom_cheat_groups(const std::string& text) {
    std::vector<CustomCheatGroupView> groups;
    std::size_t position = 0;
    while (position <= text.size()) {
        std::size_t end = text.find('\n', position);
        std::string raw = text.substr(position, end == std::string::npos ? std::string::npos : end - position);
        if (!raw.empty() && raw.back() == '\r') {
            raw.pop_back();
        }
        if (position == 0 && raw.size() >= 3
            && static_cast<unsigned char>(raw[0]) == 0xEF
            && static_cast<unsigned char>(raw[1]) == 0xBB
            && static_cast<unsigned char>(raw[2]) == 0xBF) {
            raw.erase(0, 3);
        }

        const std::string line = trim_space(raw);
        if (!line.empty() && line[0] != '#' && line[0] != ';'
            && !(line.size() >= 2 && line[0] == '/' && line[1] == '/')) {
            std::string name;
            if (line[0] == ':') {
                std::string rest = line;
                while (!rest.empty() && rest[0] == ':') {
                    rest.erase(0, 1);
                }
                name = trim_space(rest);
            } else if (line.front() == '[' && line.back() == ']') {
                name = trim_space(line.substr(1, line.size() - 2));
            }

            if (!name.empty()) {
                bool enabled = true;
                if (starts_with_off_marker(name)) {
                    enabled = false;
                    name = trim_space(name.substr(4));
                }
                if (!name.empty()) {
                    groups.push_back(CustomCheatGroupView{name, enabled});
                }
            }
        }

        if (end == std::string::npos) {
            break;
        }
        position = end + 1;
    }
    return groups;
}

// 多档倍率的档位文字(顺序即写入 cheat_flags_hi 位字段的数值 0..N-1)。
const char* const kCheatExpRateLabels[] = {
    "关闭 (1×)", "2×", "4×", "8×", "16×", "32×", "64×", "128×"};
const char* const kCheatMoneyRateLabels[] = {"关闭 (1×)", "2×", "3×", "5×", "10×", "100×"};
const char* const kCheatMoveRateLabels[] = {"关闭 (1×)", "1.5×", "2×", "2.5×"};

// 金手指多档位控件:左侧一行为「标题 + 当前档位」,右侧列出全部档位按钮与说明。
// 与 render_scale_3d 的写法一致,并额外加上联机禁用保护。
void cheat_select_row(Pane& left, Pane& right, const Rml::String& title,
                      const char* const* labels, std::size_t count,
                      std::function<int()> getValue, std::function<void(int)> setValue,
                      const Rml::String& help) {
    auto& btn = left.add_select_button({
        .key = title,
        .getValue = [getValue, labels, count] {
            const int idx = getValue();
            return Rml::String((idx >= 0 && std::size_t(idx) < count) ? labels[idx] : labels[0]);
        },
        .isDisabled = [] { return cheats_disabled(); },
        .isModified = [] { return false; },
    });
    left.register_control(
        btn, right, [help, labels, count, getValue, setValue](Pane& pane) {
            for (std::size_t i = 0; i < count; ++i) {
                const int idx = int(i);
                auto& opt = pane.add_button({
                    .text = Rml::String(labels[i]),
                    .isSelected = [getValue, idx] { return getValue() == idx; },
                    .isDisabled = [] { return cheats_disabled(); },
                });
                opt.on_pressed([setValue, idx] {
                    if (cheats_disabled()) {
                        return;  // 联机模式下不响应
                    }
                    play_sound(kSoundClick);
                    setValue(idx);
                    commit();
                });
            }
            pane.add_text(help);
        });
}

// 「金手指」右栏说明:联机中额外显示「已自动禁用」的提示。
Rml::String cheats_help_text() {
    if (cheats_disabled()) {
        return i18n::pick(
            "当前处于联机模式，金手指已自动禁用。断开联机后即可重新开关。",
            "目前處於連線模式，金手指已自動停用。斷開連線後即可重新開關。",
            "You are online, so every cheat is disabled automatically. Disconnect to edit them again.",
            "オンライン中のため全てのチートが自動的に無効です。切断すると再び操作できます。");
    }
    return i18n::pick(
        "单人金手指:共 48 项功能（含经验 / 金钱 / 移速多档倍率），按「战斗辅助 / 探索与遇敌 / 战车与改造 / "
        "商店、道具与角色」四类分组。"
        "每项切换后立即写入 cheat_flags（低 32 位）与 cheat_flags_hi（bit32..bit54）并通知宿主生效。"
        "联机模式会自动禁用这里的所有开关。",
        "單人金手指:共 48 項功能（含經驗 / 金錢 / 移速多檔倍率），依「戰鬥輔助 / 探索與遇敵 / 戰車與改造 / "
        "商店、道具與角色」四類分組。"
        "每項切換後立即寫入 cheat_flags（低 32 位）與 cheat_flags_hi（bit32..bit54）並通知宿主生效。"
        "連線模式會自動停用這裡的所有開關。",
        "Single-player cheats: 48 features (including multi-step EXP / money / movement-speed multipliers), "
        "grouped into Combat, Exploration & Encounters, Tanks & Upgrades, and Shops/Items/Party. "
        "Each change is written to cheat_flags (bits 0-31) and cheat_flags_hi (bits 32-54) and applied immediately. "
        "Everything here is disabled while online.",
        "シングルのチートです。全48項目（経験値 / 所持金 / 移動速度の多段倍率を含む）を"
        "「戦闘補助 / 探索・エンカウント / 戦車・改造 / ショップ・アイテム・仲間」の4分類で表示します。"
        "切り替えると即座に cheat_flags（下位32ビット）と cheat_flags_hi（bit32〜54）へ"
        "書き込まれます。オンライン中はすべて無効になります。");
}

}  // namespace

SettingsWindow::SettingsWindow() {
    snapshot_restart_settings();
    build_tabs();
}

void SettingsWindow::snapshot_restart_settings() {
    mInitialRenderScale3D = cfg().render_scale_3d;
    mInitialHdBattleBg = cfg().hd_battle_bg;
    mInitialTankMenuY = cfg().tank_menu_y_switch;
    mInitialRmiWindowed = cfg().rmi_windowed;
    mInitialDifficulty = cfg().ng_difficulty;
    mInitialScrap = cfg().scrap_transfer;
    mInitialSubjobs = cfg().subjobs;
    mInitialSubjobDedup = cfg().subjob_dedup;
    mInitialHdDialogText = cfg().hd_dialog_text;
    mInitialDialogFont = cfg().hd_dialog_font;
    mInitialDialogSize = cfg().hd_dialog_size;
    mInitialDialogTint = cfg().hd_dialog_tint;
    mInitialRmiWindowedDebug = cfg().rmi_windowed_debug;
    mInitialNpcDialogueGlyphDebug = cfg().npc_dialogue_glyph_debug;
    mInitialDisabledNpcDialogueModes = cfg().disabled_npc_dialogue_modes;
    mInitialStampShopSellUi = cfg().stamp_shop_sell_ui;
    mInitialStampShopSellUiDebug = cfg().stamp_shop_sell_ui_debug;
    mInitialVehiclePassengers = cfg().vehicle_passengers;
    mInitialAllowDogVehicle = cfg().allow_dog_vehicle;
    for (size_t i = 0; i < mInitialVehicleSeatLimits.size(); ++i) {
        mInitialVehicleSeatLimits[i] = cfg().vehicle_seat_limits[i];
    }
}

void SettingsWindow::show() {
    Window::show();
    // 每次打开设置窗口都重新记录「需重启」项初值,关闭时据此判断是否需要询问重启。
    snapshot_restart_settings();
}

void SettingsWindow::hide(bool close) {
    // 关闭设置窗口时自动取消抓键,避免事件捕获状态泄漏到游戏输入。
    cancel_capture();
    mControlsPane = nullptr;
    mDebugText = nullptr;
    mCheatLeftPane = nullptr;
    mCheatRightPane = nullptr;
    mGameDataLeftPane = nullptr;
    mGameDataRightPane = nullptr;

    bool vehicleLimitsChanged = false;
    for (size_t i = 0; i < mInitialVehicleSeatLimits.size(); ++i) {
        if (cfg().vehicle_seat_limits[i] != mInitialVehicleSeatLimits[i]) {
            vehicleLimitsChanged = true;
            break;
        }
    }
    const bool needsRestart = close &&
        (cfg().render_scale_3d != mInitialRenderScale3D || cfg().hd_battle_bg != mInitialHdBattleBg ||
         cfg().tank_menu_y_switch != mInitialTankMenuY ||
         cfg().rmi_windowed != mInitialRmiWindowed ||
         cfg().ng_difficulty != mInitialDifficulty ||
         cfg().scrap_transfer != mInitialScrap || cfg().subjobs != mInitialSubjobs ||
         cfg().subjob_dedup != mInitialSubjobDedup ||
         cfg().hd_dialog_text != mInitialHdDialogText ||
         cfg().hd_dialog_font != mInitialDialogFont ||
         cfg().hd_dialog_size != mInitialDialogSize ||
         cfg().hd_dialog_tint != mInitialDialogTint ||
         cfg().rmi_windowed_debug != mInitialRmiWindowedDebug ||
         cfg().npc_dialogue_glyph_debug != mInitialNpcDialogueGlyphDebug ||
         cfg().disabled_npc_dialogue_modes != mInitialDisabledNpcDialogueModes ||
         cfg().stamp_shop_sell_ui != mInitialStampShopSellUi ||
         cfg().stamp_shop_sell_ui_debug != mInitialStampShopSellUiDebug ||
         cfg().vehicle_passengers != mInitialVehiclePassengers ||
         cfg().allow_dog_vehicle != mInitialAllowDogVehicle || vehicleLimitsChanged);
    if (needsRestart) {
        // 先更新初值,避免同一批改动重复弹窗。
        snapshot_restart_settings();
    }

    Window::hide(close);

    if (needsRestart) {
        show_restart_prompt();
    }
}

void SettingsWindow::update() {
    const int activeTab = mTabBar ? mTabBar->active_tab_index() : -1;

    if (mCapture) {
        const bool onControlsTab = activeTab == kControlsTabIndex;
        // 离开「按键设置」页签、或抓键超时,立即取消抓键并把该行显示恢复原状。
        if (!onControlsTab || SDL_GetTicks() >= mCapture->deadlineMs) {
            cancel_capture();
            if (onControlsTab) {
                refresh_controls_pane();
            }
        }
    }

    // 页签切走后对应的 DOM 已被 clear_content() 释放,指针必须立刻失效,防止悬垂访问。
    if (activeTab != kControlsTabIndex) {
        mControlsPane = nullptr;
    }
    if (activeTab != kDebugTabIndex) {
        mDebugText = nullptr;
    }
    if (activeTab != kCheatsTabIndex) {
        mCheatLeftPane = nullptr;
        mCheatRightPane = nullptr;
    }
    if (activeTab != kGameDataTabIndex) {
        mGameDataLeftPane = nullptr;
        mGameDataRightPane = nullptr;
    }
    if (activeTab == kGameDataTabIndex && mGameDataLeftPane != nullptr) {
        const auto& gd = app().native_game_data;
        const int sig = game_data_vehicle_signature(gd);
        if (sig != mGameDataVehicleSig) {
            // 运行状态或可见战车集合变化:整页重建左栏(右栏滚动位置在详情渲染里保留)。
            refresh_active_tab();
        } else if (gd.revision != mGameDataRevision) {
            // 数据变化:左栏数值由 ControlledSelectButton 自动刷新,这里只重绘右侧详情。
            // 有输入框正在编辑时暂停重绘,否则每 200ms 重建 DOM 会销毁输入框导致闪烁/无法输入。
            if (BaseStringButton::any_editing()) {
                // 延后到编辑结束后再同步版本号；期间保持右栏不变。
            } else {
                mGameDataRevision = gd.revision;
                if (mGameDataRightPane != nullptr) {
                    render_game_data_detail(*mGameDataRightPane);
                }
            }
        }
    }
    if (activeTab == kCheatsTabIndex) {
        bool refreshPage = false;
        if (app().telemetry.wan_active != mCheatWanState) {
            // 联机/单人状态变化:整页重建,刷新禁用状态与右侧帮助。
            mCheatWanState = app().telemetry.wan_active;
            refreshPage = true;
        }

        if (app().custom_cheats_revision != mCustomCheatsRevision) {
            mCustomCheatsRevision = app().custom_cheats_revision;
            const std::vector<CustomCheatGroupView> groups =
                parse_custom_cheat_groups(app().custom_cheats_text);
            bool sameLayout = groups.size() == mCustomCheatTitles.size();
            if (sameLayout) {
                for (std::size_t i = 0; i < groups.size(); ++i) {
                    if (groups[i].title != mCustomCheatTitles[i]) {
                        sameLayout = false;
                        break;
                    }
                }
            }

            if (sameLayout) {
                // 只有分组开关状态变化(例如点了列表里的开关)时原地更新,不重建整页,
                // 这样左侧滚动位置和当前焦点都不会被重置。
                for (std::size_t i = 0; i < groups.size(); ++i) {
                    mCustomCheatEnabled[i] = groups[i].enabled ? 1 : 0;
                }
            } else {
                refreshPage = true;
            }
        }

        if (refreshPage) {
            // 记录当前滚动位置，重建后恢复，避免联机状态/分组结构变化时列表跳回顶部。
            const float leftScroll = mCheatLeftPane != nullptr ? mCheatLeftPane->root()->GetScrollTop() : 0.0f;
            const float rightScroll = mCheatRightPane != nullptr ? mCheatRightPane->root()->GetScrollTop() : 0.0f;
            refresh_active_tab();
            mPendingCheatLeftScroll = leftScroll;
            mPendingCheatRightScroll = rightScroll;
        }
    }

    // 「调试」页签:定时刷新实时遥测文本(FPS / 帧耗时 / PC / DISPCNT / 多边形 / VRAM ...)。
    if (mDebugText != nullptr && SDL_GetTicks() - mLastTelemetryRefreshMs >= kTelemetryRefreshMs) {
        mLastTelemetryRefreshMs = SDL_GetTicks();
        refresh_debug_telemetry();
    }

    Window::update();

    if (activeTab == kCheatsTabIndex) {
        if (mPendingCheatLeftScroll >= 0.0f && mCheatLeftPane != nullptr) {
            mCheatLeftPane->root()->SetScrollTop(mPendingCheatLeftScroll);
            mPendingCheatLeftScroll = -1.0f;
        }
        if (mPendingCheatRightScroll >= 0.0f && mCheatRightPane != nullptr) {
            mCheatRightPane->root()->SetScrollTop(mPendingCheatRightScroll);
            mPendingCheatRightScroll = -1.0f;
        }
    }

    if (mLanguageRebuildPending) {
        mLanguageRebuildPending = false;
        rebuild_for_language();
        // 第 8 个页签(索引 7)就是「通用 · 语言」。
        set_active_tab(kGeneralTabIndex);
    }
}

void SettingsWindow::show_restart_prompt() {
    if (sRestartPromptOpen) {
        return;
    }
    sRestartPromptOpen = true;

    const auto dismiss = [](Modal& modal) {
        sRestartPromptOpen = false;
        modal.pop();
    };

    push_document(std::make_unique<Modal>(Modal::Props{
        .title = i18n::pick("需要重启生效", "需要重啟生效", "Restart Required", "再起動が必要です"),
        .bodyText = i18n::pick(
            "部分设置需要重启才能生效。现在重启游戏吗？",
            "部分設定需要重新啟動才能生效。現在重新啟動遊戲嗎？",
            "Some changes require a restart. Restart the game now?",
            "設定の反映には再起動が必要です。今すぐ再起動しますか？"),
        .actions = {
            ModalAction{
                .label = i18n::pick("稍后重启", "稍後重啟", "Later", "後で再起動"),
                .onPressed = [dismiss](Modal& modal) {
                    play_sound(kSoundWindowClose);
                    dismiss(modal);
                },
            },
            ModalAction{
                .label = i18n::pick("立即重启", "立即重啟", "Restart Now", "今すぐ再起動"),
                .onPressed = [dismiss](Modal& modal) {
                    play_sound(kSoundClick);
                    dismiss(modal);
                    app().emit(MM3_ACT_RESTART_APP);
                },
            },
        },
        .onDismiss = dismiss,
        .icon = "question-mark",
    }));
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

void SettingsWindow::open_cheats_tab() {
    set_active_tab(kCheatsTabIndex);
}

int SettingsWindow::active_tab_index() const noexcept {
    return mTabBar ? mTabBar->active_tab_index() : -1;
}

void SettingsWindow::build_tabs() {
    add_tab(i18n::pick("显示布局", "顯示佈局", "Display Layout", "画面レイアウト"),
            [this](Rml::Element* c) { build_display_tab(c); });
    add_tab(i18n::pick("画质性能", "畫質效能", "Quality / Performance", "画質・性能"),
            [this](Rml::Element* c) { build_quality_tab(c); });
    add_tab(i18n::pick("实验性功能", "實驗性功能", "Experimental", "実験的機能"),
            [this](Rml::Element* c) { build_experimental_tab(c); });
    add_tab(i18n::pick("音频", "音訊", "Audio", "オーディオ"),
            [this](Rml::Element* c) { build_audio_tab(c); });
    add_tab(i18n::pick("按键设置", "按鍵設定", "Controls", "操作設定"),
            [this](Rml::Element* c) { build_controls_tab(c); });
    add_tab(i18n::pick("调试", "除錯", "Debug", "デバッグ"),
            [this](Rml::Element* c) { build_debug_tab(c); });
    add_tab(i18n::pick("游戏数据", "遊戲資料", "Game Data", "ゲームデータ"),
            [this](Rml::Element* c) { build_game_data_tab(c); });
    add_tab(i18n::pick("通用 · 语言", "通用 · 語言", "General · Language", "一般・言語"),
            [this](Rml::Element* c) { build_general_tab(c); });
    // 「金手指」固定追加在最后,不打乱前面页签的序号(调试/游戏数据/按键 页签按下标判定)。
    add_tab(i18n::pick("金手指", "金手指", "Cheats", "チート"),
            [this](Rml::Element* c) { build_cheats_tab(c); });
}

void SettingsWindow::build_display_tab(Rml::Element* content) {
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

    // Horizontal Split Ratio + small-screen vertical position (Side-by-Side only).
    // Stored with a +151 / +1 bias so 0 means "field absent" for old hosts.
    {
        auto help = Rml::String(i18n::pick(
            "左右并排（横屏）时按滑条比例缩放上屏和下屏：-150~150，0 为两屏等大，往左滑上屏变大、下屏变小（最大 3:1），往右滑相反。下方选择较小那块屏幕的垂直位置，贴边可减少黑边占用。仅在横屏布局下生效。",
            "左右並排（橫屏）時按滑條比例縮放上螢幕和下螢幕：-150~150，0 為兩屏等大，往左滑上螢幕變大、下螢幕變小（最大 3:1），往右滑相反。下方選擇較小那塊螢幕的垂直位置，貼邊可減少黑邊佔用。僅在橫屏配置下生效。",
            "In Side-by-Side (Landscape) mode, scale the top and bottom screens: -150..150, 0 is equal, slider left makes the top screen larger (up to 3:1), slider right does the opposite. Pick the vertical position of the smaller screen below; edge alignment reduces unused black space. Only applies to the Side-by-Side layout.",
            "左右並び（横画面）では上下画面の表示比率を調整します。-150〜150、0は同等、左へスライドすると上画面が大きく（最大3:1）、右へスライドするとその逆です。下で小さい画面の垂直位置を選べます。横画面レイアウトのみ有効です。"));

        auto& splitRow = left.add_child<NumberButton>(NumberButton::Props{
            .key = i18n::pick("横屏双屏比例", "橫屏雙屏比例", "Side-by-Side Ratio", "横画面の比率"),
            .getValue = [] { return std::clamp(cfg().horizontal_split_bias, 1, 301) - 151; },
            .setValue = [](int v) {
                cfg().horizontal_split_bias = std::clamp(v + 151, 1, 301);
                commit();
            },
            .isDisabled = [] { return cfg().screen_layout != 4; },
            .min = -150,
            .max = 150,
            .step = 5,
        });
        left.register_control(splitRow, right, [help](Pane& pane) {
            pane.add_child<Slider>(Slider::Props{
                .min = -150,
                .max = 150,
                .step = 1,
                .getValue = [] { return std::clamp(cfg().horizontal_split_bias, 1, 301) - 151; },
                .setValue = [](int v) {
                    cfg().horizontal_split_bias = std::clamp(v + 151, 1, 301);
                    apply_live();
                },
                .commit = [] { commit(); },
                .isDisabled = [] { return cfg().screen_layout != 4; },
            });
            pane.add_text(i18n::pick("小屏位置", "小螢幕位置", "Small screen position", "小画面の位置"));
            for (int pos : {0, 1, 2}) {
                auto& opt = pane.add_button({
                    .text = small_pos_label(pos),
                    .isSelected = [pos] { return std::clamp(cfg().horizontal_small_pos_bias, 1, 3) - 1 == pos; },
                });
                opt.on_pressed([pos] {
                    play_sound(kSoundClick);
                    cfg().horizontal_small_pos_bias = pos + 1;
                    apply_live();
                });
            }
            pane.add_text(help);
        });
    }

    // PiP Corner (Corner Overlay)
    {
        auto help = Rml::String(i18n::pick(
            "当屏幕布局为“画中画叠加”时，设置下屏（或主副切换后的另一块屏幕）叠放在主屏幕的哪个角落（参考 Egg of Time 方案）。",
            "當螢幕佈局為「畫中畫疊加」時，設定下屏（或主副切換後的另一塊螢幕）疊放在主螢幕的哪個角落。",
            "Corner where the bottom screen is overlaid in Corner Overlay (PiP) mode.",
            "ピクチャーインピクチャー時の下画面の配置位置を設定します。"));

        auto& btn = left.add_select_button({
            .key = i18n::pick("下屏叠加位置", "下屏疊加位置", "PiP Corner", "下画面位置"),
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
            "调整画中画叠加下屏的尺寸比例（12% ~ 72%）；开启“叠加视口位置优化”时，超出黑边宽度的较大档位会自然延伸覆盖到主屏边缘。点击下屏区域仍可直接触发下屏触摸。",
            "調整畫中畫疊加下屏的尺寸比例（12% ~ 72%）；開啟「疊加視口位置最佳化」時，超出黑邊寬度的較大檔位會自然延伸覆蓋到主螢幕邊緣。",
            "Size ratio of the overlaid bottom screen in Corner Overlay mode (12%–72%). Larger sizes extend from the sidebar onto the main screen edge. Clicking inside it still maps to DS touch.",
            "下画面のサイズ倍率（12%〜72%）を設定します。大きいサイズは黒帯からメイン画面端へ重なります。"));

        auto& btn = left.add_select_button({
            .key = i18n::pick("下屏叠加大小", "下屏疊加大小", "PiP Size", "下画面サイズ"),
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

    // PiP border width (Corner Overlay)
    {
        auto help = Rml::String(i18n::pick(
            "调整画中画叠加布局下，下屏纯黑底色的保留范围（0%~100%）：100% 为原版完整黑底；80% 表示黑底从四周向内收缩 20%，外圈纯黑区域变为透明并露出上屏；0% 时全部纯黑底色均变为透明。非纯黑的 UI 内容不受影响；仅在画中画叠加布局下生效。",
            "調整畫中畫疊加配置下，下螢幕純黑底色的保留範圍（0%~100%）：100% 為原版完整黑底；80% 表示黑底從四周向內收縮 20%，外圈純黑區域變為透明並露出上螢幕；0% 時全部純黑底色均變為透明。非純黑的 UI 內容不受影響；僅在畫中畫疊加配置下生效。",
            "Size of the pure-black backdrop kept on the overlaid bottom screen in Corner Overlay (0%..100%): 100% keeps the original full black backdrop; 80% insets it by 20% making the outer black border transparent to show the top screen; 0% makes all pure-black pixels transparent. Non-black UI is unaffected.",
            "Corner Overlay 時の下画面の純黒背景を残す範囲（0%〜100%）。100% で元のフル黒背景、80% で外周から20%内側へ縮めて外側を透過し上画面を表示、0% で純黒部分をすべて透過します。黒以外の UI には影響しません。"));
        auto biasToPct = [] {
            const int bias = std::clamp(cfg().pip_border_width_bias, 1, 65);
            return static_cast<int>(std::lround((bias - 1) * 100.0 / 64.0));
        };
        auto pctToBias = [](int pct) {
            const int clamped = std::clamp(pct, 0, 100);
            return std::clamp(1 + static_cast<int>(std::lround(clamped * 64.0 / 100.0)), 1, 65);
        };
        auto& row = left.add_child<NumberButton>(NumberButton::Props{
            .key = i18n::pick("下屏黑底大小", "下屏黑底大小", "PiP Black Area", "下画面黒背景サイズ"),
            .getValue = biasToPct,
            .setValue = [pctToBias](int v) {
                cfg().pip_border_width_bias = pctToBias(v);
                commit();
            },
            .isDisabled = [] { return cfg().screen_layout != 5; },
            .min = 0,
            .max = 100,
            .step = 5,
            .suffix = "%",
        });
        left.register_control(row, right, [help, biasToPct, pctToBias](Pane& pane) {
            pane.add_child<Slider>(Slider::Props{
                .min = 0,
                .max = 100,
                .step = 5,
                .suffix = "%",
                .getValue = biasToPct,
                .setValue = [pctToBias](int v) {
                    cfg().pip_border_width_bias = pctToBias(v);
                    apply_live();
                },
                .commit = [] { commit(); },
                .isDisabled = [] { return cfg().screen_layout != 5; },
            });
            pane.add_text(help);
        });
    }

    bool_row(left, right,
        i18n::pick("叠加视口位置优化", "疊加視口位置最佳化", "Optimize Overlay Position", "オーバーレイ位置の最適化"),
        [](auto& s) -> int32_t& { return s.pip_prefer_outside; },
        i18n::pick(
            "开启后，画中画叠加会自动把下屏视口优先放到外侧黑边中，避免遮挡上屏；空间不足时回退到所选角落。\n按 F12 可针对当前画面调整并绑定布局：左键拖动移动，右键拖动缩放；Q/E 调下屏不透明度，Z/C 调上屏不透明度，方向键微调；Ctrl+C 复制布局，Ctrl+V 粘贴布局。之后同一画面出现时自动应用，离开后自动还原。\n关闭后停用整套自动定位：不再匹配或动态切换已录制的布局，F12 编辑也暂停，恢复原始画中画及所选角落。已保存的布局不会被删除，重新开启后恢复自动匹配。",
            "開啟後，畫中畫疊加會自動把下屏視口優先放到外側黑邊中，避免遮擋上螢幕；空間不足時會退回所選角落。\n按 F12 可針對目前畫面調整並綁定版面：左鍵拖曳移動，右鍵拖曳縮放；Q/E 調下屏不透明度，Z/C 調上屏不透明度，方向鍵微調；Ctrl+C 複製版面，Ctrl+V 貼上版面。之後同一畫面出現時自動套用，離開後自動還原。\n關閉後停用整套自動定位：不再比對或動態切換已錄製的版面，F12 編輯也暫停，恢復原始畫中畫及所選角落。已儲存的版面不會被刪除，重新開啟後恢復自動比對。",
            "On: Corner Overlay automatically places the bottom-screen viewport in the outer black sidebars when space allows, keeping the main screen clear; if space is insufficient it falls back to the chosen corner.\nPress F12 to fine-tune the layout for the current screen: left-drag to move, right-drag to resize; Q/E adjusts bottom opacity and Z/C adjusts top opacity; arrow keys nudge; Ctrl+C copies the layout and Ctrl+V pastes it. A bound layout is applied automatically when that screen appears and restored when it leaves.\nOff disables the entire automatic positioning feature: recorded layouts are not matched or switched, F12 editing is suspended, and the original PiP in the chosen corner is used. Saved layouts are kept and automatic matching resumes when turned back on.",
            "オンにすると、ピクチャーインピクチャー表示では外側の黒帯に下画面を優先配置し、メイン画面を遮らないようにします。余白が足りない場合は選択した隅へ戻ります。\nF12 で現在の画面に合わせてレイアウトを調整・保存できます。左ドラッグで移動、右ドラッグでサイズ変更、Q/E で下画面の不透明度、Z/C で上画面の不透明度、方向キーで微調整、Ctrl+C でコピー、Ctrl+V で貼り付け。同じ画面が表示されると自動適用され、消えると元に戻ります。\nオフにすると自動配置機能全体が無効になり、記録済みレイアウトの照合・動的切替と F12 編集を停止し、元のピクチャーインピクチャーと選択した隅に戻ります。保存済みレイアウトは削除されず、再びオンにすると自動照合を再開します。"),
        [] { return cfg().screen_layout != 5; });

    bool_row(left, right,
        i18n::pick("交换双屏位置 (F3)", "交換雙螢幕位置 (F3)", "Swap Screens (F3)", "上下画面入替 (F3)"),
        [](auto& s) -> int32_t& { return s.swap_screens; },
        i18n::pick("对调主屏幕与副屏幕的位置（左右并排为左右对调，画中画为两块屏幕互换）。",
                   "對調主螢幕與副螢幕的位置。",
                   "Swap top and bottom screens across Horizontal, Stacked, Single, and PiP modes (shortcut F3).",
                   "上画面と下画面の表示位置を入れ替えます (F3)。"));

    // Filter（上屏）
    {
        auto help = Rml::String(i18n::pick(
            "选择上屏画面滤镜（快捷键 F4）：自动、像素点对点、平滑线性，以及锐化 / 扫描线 / LCD 子像素 / NDS 色彩校正 / 亮度对比度 / 饱和度 / NTSC 渗色 / 强锐化 / DMG 绿屏 / 高清增强。后处理只作用于游戏画面，菜单 UI 不受影响。亮度对比度与饱和度以 50 为中性，其余滤镜 0 为关闭、100 最强。",
            "選擇上螢幕畫面濾鏡（快捷鍵 F4）：自動、像素點對點、平滑線性，以及銳化 / 掃描線 / LCD 子畫素 / NDS 色彩校正 / 亮度對比 / 飽和度 / NTSC 滲色 / 強銳化 / DMG 綠屏 / 高清增強。後處理只作用於遊戲畫面，選單 UI 不受影響。亮度對比與飽和度以 50 為中性，其餘濾鏡 0 為關閉、100 最強。",
            "Top screen filter (shortcut F4): Auto, Pixel, Smooth, plus Sharp / Scanline / LCD / NDS Color / Brightness / Saturation / NTSC / Ultra Sharp / DMG / HD Enhance. Post filters affect the game image only; menus stay untouched. Brightness and Saturation are neutral at 50; others 0=off, 100=strongest.",
            "上画面のフィルタを選択します (F4)：自動、ドット絵、スムース、シャープ / スキャンライン / LCD / NDS 色補正 / 明るさ / 彩度 / NTSC / 強シャープ / DMG / HD。後処理はゲーム画面のみ。明るさと彩度は 50 が中性、他は 0 でオフ・100 で最強です。"));

        auto& btn = left.add_select_button({
            .key = i18n::pick("滤镜 (上屏, F4)", "濾鏡 (上螢幕, F4)", "Filter (Top, F4)", "フィルタ (上画面, F4)"),
            .getValue = [] { return Rml::String(filter_label(cfg().graphics_filter)); },
        });
        left.register_control(btn, right, [help](Pane& pane) {
            for (int flt : {0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12}) {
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
            pane.add_text(i18n::pick("滤镜强度", "濾鏡強度", "Filter strength", "フィルタ強度"));
            pane.add_child<Slider>(Slider::Props{
                .min = 0,
                .max = 100,
                .step = 5,
                .suffix = "%",
                .getValue = [] { return cfg().filter_strength; },
                .setValue = [](int v) {
                    cfg().filter_strength = std::clamp(v, 0, 100);
                    apply_live();
                },
                .commit = [] { commit(); },
                .isDisabled = [] { return cfg().graphics_filter < 3; },
            });
            pane.add_text(help);
        });
    }

    // Filter（下屏独立）
    {
        auto help = Rml::String(i18n::pick(
            "下屏独立滤镜：默认自动（不额外处理）。可与上屏设置不同，例如上屏用锐化、下屏用 NDS 色彩校正。自动 / 像素 / 平滑不参与后处理。",
            "下螢幕獨立濾鏡：預設自動（不額外處理）。可與上螢幕設定不同，例如上螢幕用銳化、下螢幕用 NDS 色彩校正。自動 / 像素 / 平滑不參與後處理。",
            "Independent bottom screen filter: Auto by default. Can differ from the top screen, e.g. Sharp on top and NDS Color on bottom. Auto / Pixel / Smooth are not post-processed.",
            "下画面の独立フィルタ：既定は自動。上画面と異なる設定が可能です。自動 / ドット絵 / スムースは後処理対象外です。"));

        auto& btn = left.add_select_button({
            .key = i18n::pick("滤镜 (下屏)", "濾鏡 (下螢幕)", "Filter (Bottom)", "フィルタ (下画面)"),
            .getValue = [] { return Rml::String(filter_label(cfg().bottom_filter)); },
        });
        left.register_control(btn, right, [help](Pane& pane) {
            for (int flt : {0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12}) {
                auto& opt = pane.add_button({
                    .text = filter_label(flt),
                    .isSelected = [flt] { return cfg().bottom_filter == flt; },
                });
                opt.on_pressed([flt] {
                    play_sound(kSoundClick);
                    cfg().bottom_filter = flt;
                    commit();
                });
            }
            pane.add_text(i18n::pick("下屏滤镜强度", "下螢幕濾鏡強度", "Bottom filter strength", "下画面フィルタ強度"));
            pane.add_child<Slider>(Slider::Props{
                .min = 0,
                .max = 100,
                .step = 5,
                .suffix = "%",
                .getValue = [] { return cfg().bottom_filter_strength; },
                .setValue = [](int v) {
                    cfg().bottom_filter_strength = std::clamp(v, 0, 100);
                    apply_live();
                },
                .commit = [] { commit(); },
                .isDisabled = [] { return cfg().bottom_filter < 3; },
            });
            pane.add_text(help);
        });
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

    show_help(right, i18n::pick("调整显示布局、全屏与宽屏边距设置。",
                                "調整顯示佈局、全螢幕與寬螢幕邊距設定。",
                                "Configure DS screen layout, fullscreen, and margins.",
                                "画面レイアウト・フルスクリーン・ワイド余白を設定します。"));
}

void SettingsWindow::build_quality_tab(Rml::Element* content) {
    auto& left = add_child<Pane>(content, Pane::Type::Controlled);
    auto& right = add_child<Pane>(content, Pane::Type::Uncontrolled);

    // 3D internal render scale
    {
        auto help = Rml::String(i18n::pick(
            "【需重启游戏生效】渲染分辨率：1× 原版 256×192、2× 512×384、3× 768×576、4× 1024×768（推荐）。"
            "提高倍率可让 3D 画面更清晰，但 GPU 开销同步上升。",
            "【需重啟遊戲生效】渲染解析度：1× 原版 256×192、2× 512×384、3× 768×576、4× 1024×768（推薦）。"
            "提高倍率可讓 3D 畫面更清晰，但 GPU 開銷同步上升。",
            "[Requires game restart] Render resolution: 1× original 256×192, 2× 512×384, 3× 768×576, 4× 1024×768 (recommended). "
            "Higher values sharpen the 3D image but raise GPU cost.",
            "【ゲーム再起動で反映】描画解像度：1× オリジナル 256×192、2× 512×384、3× 768×576、4× 1024×768（推奨）。"));

        auto& btn = left.add_select_button({
            .key = i18n::pick("渲染分辨率", "渲染解析度", "Render Resolution", "描画解像度"),
            .getValue = [] { return Rml::String(render_scale_label(cfg().render_scale_3d)); },
        });
        left.register_control(btn, right, [help](Pane& pane) {
            for (int sc : {1, 2, 3, 4}) {
                auto& opt = pane.add_button({
                    .text = render_scale_label(sc),
                    .isSelected = [sc] { return cfg().render_scale_3d == sc; },
                });
                opt.on_pressed([sc] {
                    play_sound(kSoundClick);
                    cfg().render_scale_3d = sc;
                    commit();
                });
            }
            pane.add_text(help);
        });
    }

    // HD battle backdrop package
    bool_row(left, right,
        i18n::pick("战斗场景高清材质包", "戰鬥場景高畫質材質包",
                   "HD Battle Texture Pack", "戦闘シーン HD テクスチャパック"),
        [](auto& s) -> int32_t& { return s.hd_battle_bg; },
        i18n::pick("【需重启游戏生效】开启后战斗中加载外部高清 3D 背景材质包，并横向拓宽战斗 3D 背景，减少左右黑边。"
                   "需要把材质包放在 data/hd_battle 目录；关闭时完全保持原版战斗画面。",
                   "【需重啟遊戲生效】開啟後戰鬥中載入外部高畫質 3D 背景材質包，並橫向拓寬戰鬥 3D 背景，減少左右黑邊。"
                   "需將材質包放在 data/hd_battle 目錄；關閉時完全保持原版戰鬥畫面。",
                   "[Requires game restart] Loads the external HD 3D battle backdrop pack from data/hd_battle and widens the battle "
                   "3D backdrop to cut the side black bars. When off, the original battle visuals are preserved bit-for-bit.",
                   "【ゲーム再起動で反映】外部の高画質3D戦闘背景パックを data/hd_battle から読み込み、戦闘背景を横に広げて"
                   "左右の黒帯を減らします。オフの場合はオリジナルの戦闘画面をそのまま維持します。"));

    // 120 FPS 实验性模式:即时生效,不进入 needsRestart 判定。
    bool_row(left, right,
        i18n::pick("120 FPS 模式（实验性）", "120 FPS 模式（實驗性）",
                   "120 FPS Mode (Experimental)", "120 FPS モード（実験的）"),
        [](auto& s) -> int32_t& { return s.fps_120_experimental; },
        i18n::pick("通过 GX 命令流矩阵插值把 3D 画面提升到 120 FPS：每帧只混合 GX 矩阵命令的参数并重新重放，"
                   "顶点与多边形拓扑始终来自同一帧，因此不会出现旧版逐顶点插值的重影/闪烁；"
                   "游戏逻辑、动画与音频仍按原版 60Hz 速度运行，不会加速。即时生效，无需重启。"
                   "建议在 120Hz 及以上的高刷新率显示器上使用；如遇画面异常，随时关闭本开关即可恢复 60 FPS。",
                   "透過 GX 命令流矩陣插值將 3D 畫面提升到 120 FPS：每幀只混合 GX 矩陣命令的參數並重新重放，"
                   "頂點與多邊形拓撲始終來自同一幀，因此不會出現舊版逐頂點插值的殘影/閃爍；"
                   "遊戲邏輯、動畫與音訊仍依原版 60Hz 速度執行，不會加速。即時生效，無需重啟。"
                   "建議在 120Hz 以上的高更新率螢幕上使用；若遇到畫面異常，隨時關閉本開關即可恢復 60 FPS。",
                   "Raises 3D output to 120 FPS by interpolating the GX command stream: every display frame blends only the "
                   "matrix-command parameters and replays the stream, so vertices and polygon topology always come from one "
                   "frame (no ghosting/flicker as with per-vertex blending). Game logic, animation and audio still run at the "
                   "original 60 Hz speed. Applies immediately with no restart; 120 Hz or faster displays recommended. "
                   "If you see artifacts, turn it off to return to 60 FPS.",
                   "GX コマンドストリームの行列補間により 3D 映像を 120 FPS に引き上げます。表示フレームごとに行列コマンドの"
                   "パラメータだけを混合してストリームを再実行するため、頂点とポリゴンのトポロジは常に同一フレーム由来で、"
                   "旧来の頂点補間のようなゴースト/ちらつきは発生しません。ゲームロジック・アニメーション・オーディオは"
                   "従来どおり 60Hz の速度のままで、加速はしません。即時反映され再起動は不要です。"
                   "120Hz 以上の高リフレッシュレート表示での使用を推奨します。異常が出た場合はオフにすれば 60 FPS に戻ります。"));

    // Battle Camera Zoom (16:9 side black-bar mitigation)
    {
        auto help = Rml::String(i18n::pick(
            "在 16:9 宽屏战斗中略微推近 3D 战斗镜头（115% ~ 135%），让 3D 地面与场景铺满两侧，减少战斗左右黑边。立即生效。",
            "在 16:9 寬螢幕戰鬥中略微推近 3D 戰鬥鏡頭（115% ~ 135%），讓 3D 地面與場景鋪滿兩側，減少戰鬥左右黑邊。立即生效。",
            "Slightly zooms the 3D battle camera in 16:9 widescreen (115%–135%) so the 3D arena fills the side margins. Applies immediately.",
            "16:9戦闘時に3Dカメラを少しズームし、左右の黒帯を減らします。即時反映されます。"));
        auto& btn = left.add_select_button({
            .key = i18n::pick("战斗场景相机视距", "戰鬥場景相機視距", "Battle Camera Distance", "戦闘カメラ距離"),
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
        i18n::pick("性能叠加层 (FPS/卡顿监测)", "效能疊加層 (FPS/卡頓監測)", "Performance Overlay", "パフォーマンス表示"),
        [](auto& s) -> int32_t& { return s.show_perf_overlay; },
        i18n::pick("在画面左上角显示实时 FPS、帧耗时 (ms)、峰值卡顿耗时与 ARM9 PC；同时自动将 >40ms 的卡顿帧写入 perf_spikes.log。"
                   "F1 菜单栏的「叠加层」按钮也可一键开关。",
                   "在畫面左上角顯示即時 FPS、幀耗時 (ms)、峰值卡頓耗時與 ARM9 PC；同時自動將 >40ms 的卡頓幀寫入 perf_spikes.log。"
                   "F1 選單列的「疊加層」按鈕也可一鍵開關。",
                   "Shows live FPS, frame time (ms), spike peak, and ARM9 PC in the top-left corner, and logs >40ms spikes to perf_spikes.log. "
                   "The Overlay button in the F1 menu bar toggles this instantly too.",
                   "左上にFPS・フレーム時間・スパイク最大値・ARM9 PCを表示します。F1メニューバーの「オーバーレイ」ボタンでも切替できます。"));

    // 叠加层显示项(overlay_flags 的低 4 位):可以只留自己关心的行,避免遮住画面。
    left.add_section(i18n::pick("叠加层显示项", "疊加層顯示項目", "Overlay Rows", "オーバーレイ項目"));

    overlay_flag_row(left, right,
        i18n::pick("叠加层：窗口与 3D 分辨率", "疊加層：視窗與 3D 解析度",
                   "Overlay: Window & 3D Resolution", "オーバーレイ: 解像度・3D"),
        0x01,
        i18n::pick("在叠加层显示窗口尺寸与 3D 内部分辨率(例如 1024x768 / 4x)。关掉后这一行不再占用屏幕空间。",
                   "在疊加層顯示視窗尺寸與 3D 內部解析度(例如 1024x768 / 4x)。關掉後這一行不再佔用螢幕空間。",
                   "Show the window size and internal 3D resolution (e.g. 1024x768 / 4x) in the overlay.",
                   "オーバーレイにウィンドウサイズと 3D 内部解像度(例: 1024x768 / 4x)を表示します。"));

    overlay_flag_row(left, right,
        i18n::pick("叠加层：FPS 与帧时间", "疊加層：FPS 與幀時間",
                   "Overlay: FPS & Frame Time", "オーバーレイ: FPS・フレーム時間"),
        0x02,
        i18n::pick("在叠加层显示实时 FPS、当前帧耗时与最近峰值卡顿耗时。排查卡顿时建议保留。",
                   "在疊加層顯示即時 FPS、目前幀耗時與最近峰值卡頓耗時。排查卡頓時建議保留。",
                   "Show live FPS, current frame time and the recent peak frame time.",
                   "オーバーレイに FPS・現在のフレーム時間・直近のピーク値を表示します。"));

    overlay_flag_row(left, right,
        i18n::pick("叠加层：GPU 与内存占用", "疊加層：GPU 與記憶體用量",
                   "Overlay: GPU & Memory", "オーバーレイ: GPU・メモリ"),
        0x04,
        i18n::pick("在叠加层显示 GPU 等待/提交耗时与进程内存占用(MB),用于判断瓶颈在 CPU 还是 GPU。",
                   "在疊加層顯示 GPU 等待／提交耗時與行程記憶體用量(MB),用於判斷瓶頸在 CPU 還是 GPU。",
                   "Show GPU submit/wait time and process memory usage (MB).",
                   "オーバーレイに GPU の待ち時間とメモリ使用量(MB)を表示します。"));

    overlay_flag_row(left, right,
        i18n::pick("叠加层：联机延迟与质量", "疊加層：連線延遲與品質",
                   "Overlay: Online Latency & Quality", "オーバーレイ: 通信遅延・品質"),
        0x08,
        i18n::pick("联机时在叠加层显示连接类型(LAN 直连 / P2P 直连 / 中继 RELAY / 探测中)、实测延迟与连接质量评级;单人游戏时该行自动隐藏。",
                   "連線時在疊加層顯示連線類型(LAN 直連 / P2P 直連 / 中繼 RELAY / 探測中)、實測延遲與連線品質評級;單人遊戲時該行自動隱藏。",
                   "While online, show the link type (LAN / P2P / RELAY / probing), measured latency and a quality rating. Hidden in single player.",
                   "通信中はリンク種別(LAN / P2P / RELAY / 検出中)、遅延、品質評価を表示します。シングル時は自動的に隠れます。"));

    bool_row(left, right,
        i18n::pick("战斗高清场景资产加载", "戰鬥高清場景資產載入",
                   "Battle HD Asset Loading", "戦闘HDアセット読込"),
        [](Mm3UiSettings& s) -> int32_t& { return s.hd_status_overlay; },
        i18n::pick("战斗中在上屏顶部显示高清场景资产的加载进度与效果(L加载中 / R已就绪、匹配张数、缓存命中、解码耗时、缓存占用)。默认关闭;开启后需重启战斗才显示。",
                   "戰鬥中在上螢幕頂部顯示高清場景資產的載入進度與效果(L載入中 / R已就緒、匹配張數、快取命中、解碼耗時、快取佔用)。預設關閉;開啟後需重啟戰鬥才顯示。",
                   "Show HD scene asset loading progress and effect at the top of the upper screen in battle (L loading / R ready, matched count, cache hits, decode time, cache usage). Off by default; restart the battle to apply.",
                   "戦闘中、上画面上部にHDシーンアセットの読込進度と効果を表示します(L読込中 / R準備完了、一致数、キャッシュ命中、デコード時間、キャッシュ使用量)。既定はオフです。"));

    show_help(right, i18n::pick(
        "画质与性能设置。注意：渲染分辨率与战斗场景高清材质包修改后需要重启游戏才会生效"
        "（关闭设置窗口时会询问是否立即重启）；其余选项立即生效。"
        "大世界 60 帧性能联动已在后台全分辨率自动开启，无需手动配置。",
        "畫質與效能設定。注意：渲染解析度與戰鬥場景高畫質材質包修改後需要重啟遊戲才會生效"
        "（關閉設定視窗時會詢問是否立即重啟）；其餘選項立即生效。"
        "大世界 60 幀效能聯動已在背景全解析度自動開啟，無需手動設定。",
        "Quality and performance settings. The render resolution and HD battle texture pack take effect only after a restart "
        "(you will be asked whether to restart now when closing this window); everything else applies immediately. "
        "The world-map 60 fps performance linkage is now enabled automatically at every resolution.",
        "画質と性能の設定です。描画解像度と戦闘シーン HD テクスチャパックはゲームの再起動が必要です"
        "（このウィンドウを閉じる際に確認されます）。その他は即時反映されます。"
        "ワールドマップ60fpsの性能連動は全解像度で自動的に有効になります。"));
}

void SettingsWindow::build_experimental_tab(Rml::Element* content) {
    auto& left = add_child<Pane>(content, Pane::Type::Controlled);
    auto& right = add_child<Pane>(content, Pane::Type::Uncontrolled);

    // 生活质量更新：把常用的体验优化集中在一个详情页，开关本体都放在右栏，避免左栏误触。
    {
        auto& qol = left.add_select_button({
            .key = i18n::pick("生活质量更新", "生活品質更新", "Quality of Life", "生活质量向上"),
        });
        left.register_control(qol, right, [](Pane& pane) {
            auto addToggle = [&pane](const char* key, int32_t Mm3UiSettings::*field, Rml::String help) {
                auto& toggle = pane.add_select_button({
                    .key = key,
                    .getValue = [field] {
                        return Rml::String(cfg().*field
                            ? i18n::pick("开启", "開啟", "On", "オン")
                            : i18n::pick("关闭", "關閉", "Off", "オフ"));
                    },
                });
                toggle.on_pressed([field] {
                    cfg().*field = cfg().*field == 0 ? 1 : 0;
                    commit();
                });
                pane.add_text(std::move(help));
            };
            addToggle(i18n::pick("多周目难度设置", "多周目難度設定", "New Game+ Difficulty", "周回難易度設定"),
                      &Mm3UiSettings::ng_difficulty,
                      i18n::pick("合并中文版单机，重启生效。继承重开时选择难度，已有星星的存档可改变游戏模式。在记忆中心保存后写入对应槽位。",
                                 "合併中文版單機，重啟生效。繼承重開時選擇難度，有星星的存檔可改變模式。在記憶中心保存。",
                                 "Merged Chinese ROM, offline. Restart required. Choose difficulty on inheritance or change it on a starred save. Save at the memory center.",
                                 "統合中国語版・オフライン専用。再起動後、引き継ぎ時や星付きデータで難易度を選択。記録センターで保存。"));
            addToggle(i18n::pick("废铁分装", "廢鐵分裝", "Split scrap", "鉄くず分割"),
                                  &Mm3UiSettings::scrap_transfer,
                    i18n::pick("合并中文版单机，重启生效。普通废铁交换时左右选位，上下改数。捡到废铁时不是替换而是合并。回收与出售待验证，请先备份存档。",
                                "合併中文版單機，重啟生效。撿到廢鐵時不會覆蓋，而是合併。請先備份存檔。",
                                "Merged Chinese ROM, offline. Restart required. Scrap is added instead of replaced when picked up. Back up saves first.",
                                "統合中国語版のオフライン専用。再起動が必要です。鉄くず入手時は上書きせず加算されます。セーブをバックアップしてください。"));
            addToggle(i18n::pick("遇敌率优化", "遇敵率優化", "Encounter Rate Optimization", "エンカウント率最適化"),
                      &Mm3UiSettings::encounter_rate_opt,
                      i18n::pick("降低野外过高的遇敌率，减少长途行走时的连续战斗。修改后立即生效。",
                                 "降低野外過高的遇敵率，減少長途行走時的連續戰鬥。修改後立即生效。",
                                 "Reduces back-to-back battles in areas with high encounter rates. Takes effect immediately.",
                                 "敵の出現率が高い場所で、移動中の連戦を減らします。変更はすぐに反映されます。"));
            addToggle(i18n::pick("战车菜单：Y 切换，SELECT 整理", "戰車選單：Y 切換，SELECT 整理",
                                 "Vehicle Menu: Y to Switch, SELECT to Sort", "戦車メニュー：Yで切替、SELECTで整理"),
                      &Mm3UiSettings::tank_menu_y_switch,
                      i18n::pick("开启后，可像《重装机兵2R》一样，按 Y 在战车装备列表和道具列表之间快速切换。整理道具的按键由 Y 改为 SELECT。重启游戏后生效，仅支持中文版 ROM。",
                                 "開啟後，可像《重裝機兵2R》一樣，按 Y 在戰車裝備清單和道具清單之間快速切換。整理道具的按鍵由 Y 改為 SELECT。重新啟動遊戲後生效，僅支援中文版 ROM。",
                                 "Press Y to switch between vehicle equipment and items, just like in Metal Max 2R. To sort items, press SELECT instead of Y. Requires a restart. Chinese ROM only.",
                                 "『メタルマックス2：リローデッド』と同様に、Yで戦車の装備一覧と道具一覧を切り替えられます。道具の整理はYからSELECTに変わります。再起動後に反映されます。中国語版ROMのみ対応。"));
            addToggle(i18n::pick("扩展战斗指令", "擴展戰鬥指令", "Battle command bar", "戦闘コマンドバー"),
                      &Mm3UiSettings::battle_commands,
                      i18n::pick("逃走和设定移入「其他」，上下选择，取消返回。防御作用于本人或所乘战车，保护需选择队友。仅中文版单机。",
                                 "「其他」內可選逃走和設定，上下選擇，取消返回。灰色指令暫未開放。僅中文版單機。",
                                 "More opens Flee and Settings. Grey commands are unavailable. Offline Chinese ROMs only.",
                                 "「その他」から逃走と設定を選べます。灰色の項目は未対応です。中国語版のオフライン専用。"));
            addToggle(i18n::pick("战斗当前角色高亮", "戰鬥目前角色高亮", "Highlight active combatant", "戦闘中の入力キャラを強調"),
                      &Mm3UiSettings::battle_actor_highlight,
                      i18n::pick("选择战斗指令时，当前角色的名字会在原色和高亮色之间渐变。仅支持中文版。",
                                 "選擇戰鬥指令時，目前角色的名字會閃爍。僅支援中文版。",
                                 "The active character’s name pulses. Chinese ROMs only.",
                                 "コマンド入力中のキャラの名前が点滅します。中国語版のみ。"));
            auto& color = pane.add_select_button({
                .key = i18n::pick("高亮颜色", "高亮顏色", "Highlight color", "強調色"),
                .getValue = [] {
                    const char* colors[] = {
                        i18n::pick("金色", "金色", "Gold", "金"),
                        i18n::pick("红色", "紅色", "Red", "赤"),
                        i18n::pick("绿色", "綠色", "Green", "緑"),
                        i18n::pick("蓝色", "藍色", "Blue", "青"),
                        i18n::pick("紫色", "紫色", "Purple", "紫"),
                        i18n::pick("白色", "白色", "White", "白"),
                        i18n::pick("青色", "青色", "Cyan", "シアン"),
                        i18n::pick("自定义 RGB", "自訂 RGB", "Custom RGB", "カスタム RGB"),
                    };
                    return Rml::String(colors[std::clamp(cfg().actor_color, 0, 7)]);
                },
            });
            color.on_pressed([] {
                cfg().actor_color = (cfg().actor_color + 1) % 8;
                commit();
            });
            auto actorSlider = [&pane](const char* label, int32_t Mm3UiSettings::*field, bool rgb = false) {
                pane.add_text(label);
                pane.add_child<Slider>(Slider::Props{
                    .min = 0,
                    .max = rgb ? 255 : 200,
                    .step = rgb ? 1 : 25,
                    .suffix = rgb ? "" : "%",
                    .getValue = [field] { return cfg().*field; },
                    .setValue = [field, rgb](int v) {
                        cfg().*field = v;
                        if (rgb) cfg().actor_color = 7;
                    },
                    .commit = [] { commit(); },
                });
            };
            actorSlider(i18n::pick("闪烁速度（0% 常亮）", "閃爍速度（0% 常亮）", "Pulse speed (0% steady)", "点滅速度（0%で常灯）"), &Mm3UiSettings::actor_speed);
            pane.add_text(i18n::pick("调整下方任一色值会切换到自定义 RGB。", "調整下方任一色值會切換到自訂 RGB。", "Adjusting any channel selects Custom RGB.", "下の色を調整するとカスタム RGB に切り替わります。"));
            actorSlider(i18n::pick("红 R", "紅 R", "Red", "赤 R"), &Mm3UiSettings::actor_red, true);
            actorSlider(i18n::pick("绿 G", "綠 G", "Green", "緑 G"), &Mm3UiSettings::actor_green, true);
            actorSlider(i18n::pick("蓝 B", "藍 B", "Blue", "青 B"), &Mm3UiSettings::actor_blue, true);
            addToggle(i18n::pick("战斗结算优化", "戰鬥結算優化", "Battle results", "戦闘結果のまとめ"),
                      &Mm3UiSettings::battle_settlement,
                      i18n::pick("单机战斗结束后，一次显示全队升级、属性变化和战利品。技能和背包选择仍按原版处理。",
                                 "單機戰鬥結束後，一次顯示全隊升級、屬性變化和戰利品。技能和背包選擇仍按原版處理。",
                                 "Summarize level gains, stats and loot offline. Skill and inventory prompts are preserved.",
                                 "オフライン戦闘後の成長と戦利品を一覧表示します。スキルと所持品の選択はそのままです。"));
            addToggle(i18n::pick("优化售出界面", "優化售出介面", "Enhanced Sell UI", "売却画面の最適化"),
                      &Mm3UiSettings::stamp_shop_sell_ui,
                      i18n::pick("用 1:1 像素窗口显示商店的卖东西列表：支持多选 OK、数量选择、Y 批量卖出、战车 L/R 切换。重启后生效。",
                                 "用 1:1 像素視窗顯示商店的賣東西清單：支援多選 OK、數量選擇、Y 批次賣出、戰車 L/R 切換。重新啟動後生效。",
                                 "Show shop selling lists in a 1:1 pixel window with multi-select, quantity picker, batch sell and vehicle switching. Requires restart.",
                                 "1:1のピクセルウィンドウで商店の売却リストを表示します（複数選択・数量選択・一括売却・戦車切替）。再起動後に反映されます。"));
            addToggle(i18n::pick("Debug 日志模式", "Debug 日誌模式", "Debug Log", "デバッグログ"),
                      &Mm3UiSettings::stamp_shop_sell_ui_debug,
                      i18n::pick("输出出售窗口的调用点、切车、确认与结算日志（[STAMP-SELL]），排查问题时开启。重启后生效。",
                                 "輸出出售視窗的呼叫點、切車、確認與結算日誌（[STAMP-SELL]），排查問題時開啟。重新啟動後生效。",
                                 "Log sell-window call sites, vehicle switching and settlement under [STAMP-SELL]. Requires restart.",
                                 "売却ウィンドウの呼び出し元・戦車切替・精算ログ（[STAMP-SELL]）を出力します。再起動後に反映されます。"));
        });
    }

    {
        auto& jobs = left.add_select_button({
            .key = i18n::pick("副职业", "副職業", "Subjobs", "サブ職業"),
            .getValue = [] { return Rml::String(cfg().subjobs ? i18n::pick("开启", "開啟", "On", "オン") : i18n::pick("关闭", "關閉", "Off", "オフ")); },
        });
        left.register_control(jobs, right, [](Pane& pane) {
            pane.add_text(i18n::pick("可以像重装机兵2R一样使用第二个职业的技能。现在你可以配合变身可控，更舒服地独行游玩。",
                                    "可像重裝機兵2R一樣使用第二個職業的技能。現在你可以配合變身可控，更舒適地獨行遊玩。",
                                    "You can use skills from the second job just like Metal Max 2R. Combine this with controllable transformation for smoother solo play.",
                                    "メタルマックス2Rのようにサブジョブのスキルを使えるようになります。変身制御と組み合わせるとソロプレイが快適になります。"));

            pane.add_text(i18n::pick(
                "该功能已脱离原版sav记忆体，后续转为mm3save文件。若在已开启副职业的存档中，关闭副职业再进行保存，会使之前副职业的进度清零，请注意。",
                "此功能已脫離原版sav記憶體，改為使用mm3save檔案。若於已開啟副職業的存檔中關閉副職業後儲存，先前副職業進度將會清空，請留意。",
                "This feature no longer uses the original sav memory and now uses mm3save files. If you disable subjob and save in a subjob-enabled save, your subjob progress will be cleared.",
                "この機能は元のsavメモリを使用せず、mm3saveファイルで管理します。サブジョブを有効にしたセーブデータでサブジョブを無効にして保存すると、サブジョブの進捗が消去されますのでご注意ください。"
            ));

            pane.add_child<BoolButton>(BoolButton::Props{
                .key = i18n::pick("副职业", "副職業", "Subjobs", "サブ職業"),
                .getValue = [] { return cfg().subjobs != 0; },
                .setValue = [](bool on) { cfg().subjobs = on; commit(); },
                .isModified = [] { return false; },
            });
            pane.add_text(i18n::pick("合并中文版单机可用。两项设置均重启生效，关闭后保留进度。", "合併中文版單機可用。兩項設定均重啟生效，關閉後保留進度。", "Merged Chinese ROM, offline only. Both settings require a restart. Progress is retained.", "統合中国語版のオフライン専用。両設定とも再起動後に反映。進行を保持。"));
            pane.add_child<BoolButton>(BoolButton::Props{
                .key = i18n::pick("职业排重", "職業排重", "Prevent duplicate jobs", "同職業の重複防止"),
                .getValue = [] { return cfg().subjob_dedup != 0; },
                .setValue = [](bool on) { cfg().subjob_dedup = on; commit(); },
                .isModified = [] { return false; },
            });
            pane.add_text(i18n::pick("同职业使用副职业为主职业时，不增加新技能。", "同職業使用副職業為主職業時，不增加新技能。", "Matching main and secondary jobs grant no extra skills.", "主職と副職が同じ場合、特技は追加されません。"));

        });
    }
    bool_row(left, right,
        i18n::pick("战斗场景玩家信息布局优化", "戰鬥場景玩家資訊佈局優化",
                   "Battle Player Info Layout Optimization", "戦闘プレイヤー情報レイアウト最適化"),
        [](auto& s) -> int32_t& { return s.battle_hud_split; },
        i18n::pick("进入战斗时将下屏中队伍角色的血条/状态栏裁剪拆分，并贴靠到下屏最右侧对应精灵旁，"
                   "让战斗信息在宽屏下更紧凑（需在“画中画叠加”布局下生效）。",
                   "進入戰鬥時將下屏中隊伍角色的血條/狀態欄裁剪拆分，並貼靠到下屏最右側對應精靈旁，"
                   "讓戰鬥資訊在寬螢幕下更緊湊。",
                   "In battle, crops party status bars from the bottom screen and places them along the right edge next to the sprites, "
                   "keeping battle info compact in widescreen (Corner Overlay mode).",
                   "戦闘中、下画面のパーティステータス欄を切り出して右端のスプライト横に配置し、"
                   "ワイド画面でも戦闘情報をコンパクトに表示します。"));

    // 进入战斗时的动态画面过渡（实验性）。
    {
        auto transition_label = [](int mode) -> Rml::String {
            switch (mode) {
            case 1: return i18n::pick("关闭", "關閉", "Off", "オフ");
            case 2: return i18n::pick("弹簧臂", "彈簧臂", "Spring Arm", "スプリングアーム");
            case 3: return i18n::pick("波纹", "波紋", "Ripple", "波紋");
            case 4: return i18n::pick("EVA警戒", "EVA警戒", "EVA Alert", "EVA警戒");
            case 5: return i18n::pick("风车", "風車", "Pinwheel", "風車");
            case 6: return i18n::pick("超时空", "超時空", "Warp", "ワープ");
            case 7: return i18n::pick("墨染", "墨染", "Ink Bleed", "墨染め");
            case 8: return i18n::pick("像素崩解", "像素崩解", "Pixel Break", "ピクセル崩壊");
            case 9: return i18n::pick("镜面碎裂", "鏡面碎裂", "Mirror Break", "鏡面破砕");
            case 10: return i18n::pick("显像管", "顯像管", "CRT", "ブラウン管");
            default: return i18n::pick("关闭", "關閉", "Off", "オフ");
            }
        };
        auto& btn = left.add_select_button({
            .key = i18n::pick("战斗进入过渡（实验性）", "戰鬥進入過渡（實驗性）",
                              "Battle Entry Transition (Experimental)", "戦闘開始トランジション（実験的）"),
            .getValue = [transition_label] { return Rml::String(transition_label(cfg().battle_transition_mode)); },
        });
        left.register_control(btn, right, [transition_label](Pane& pane) {
            pane.add_section(i18n::pick("效果风格", "效果風格", "Effect Style", "エフェクト"));
            // 传回的编码:1=关闭, 2..10=内部模式 1..9。
            for (int mode : {2, 3, 4, 5, 6, 7, 8, 9, 10, 1}) {
                auto& opt = pane.add_button({
                    .text = transition_label(mode),
                    .isSelected = [mode] { return cfg().battle_transition_mode == mode; },
                });
                opt.on_pressed([mode] {
                    play_sound(kSoundClick);
                    cfg().battle_transition_mode = mode;
                    commit();
                });
            }
            pane.add_text(i18n::pick("过渡强度", "過渡強度", "Transition strength", "トランジション強度"));
            pane.add_child<Slider>(Slider::Props{
                .min = 10,
                .max = 100,
                .step = 5,
                .suffix = "%",
                .getValue = [] { return cfg().battle_transition_strength; },
                .setValue = [](int v) {
                    cfg().battle_transition_strength = std::clamp(v, 10, 100);
                    apply_live();
                },
                .commit = [] { commit(); },
                .isDisabled = [] { return cfg().battle_transition_mode == 0; },
            });
            pane.add_text(i18n::pick(
                "启用动态转场时只过渡上屏并先隐藏下屏；转场结束后若开启战斗玩家信息布局优化，"
                "四张角色信息卡会从右侧从上到下依次闪入。共九种效果，选择“关闭”可恢复原版白屏闪光。",
                "啟用動態轉場時只過渡上屏並先隱藏下屏；轉場結束後若開啟戰鬥玩家資訊佈局優化，"
                "四張角色資訊卡會從右側從上到下依次閃入。共九種效果，選擇「關閉」可恢復原版白屏閃光。",
                "With a dynamic transition enabled, only the top screen transitions while the bottom screen is hidden. "
                "When the battle player info layout "
                "optimization is enabled, its four cards flash in from the right in order after the transition. "
                "Choose Off to keep the original white flash; strength controls distortion and displacement.",
                "動的トランジション有効時は上画面だけを遷移させ、下画面は隠します。戦闘プレイヤー情報レイアウト最適化が有効な場合、"
                "遷移後に4枚のカードが右から順にスライドインします。オフで元の白いフラッシュに戻ります。"));
        });
    }

    // 战斗优化二级设置集中放在右栏，之后可以继续添加独立选项。
    {
        auto mode_label = [] {
            switch (cfg().battle_attack_memory_mode) {
            case 1: return i18n::pick("单场战斗记忆", "單場戰鬥記憶", "Current Battle", "戦闘ごと");
            case 2: return i18n::pick("全局战斗记忆", "全域戰鬥記憶", "Across Battles", "戦闘をまたぐ");
            default: return i18n::pick("关闭", "關閉", "Off", "オフ");
            }
        };
        auto& battle = left.add_select_button({
            .key = i18n::pick("战斗优化", "戰鬥最佳化", "Battle Optimizations", "戦闘の最適化"),
            .getValue = [mode_label] {
                Rml::String text = mode_label();
                if (cfg().battle_transform_control)
                    text += i18n::pick(" · 变身可控", " · 變身可控", " + Transform Control", "・変身制御");
                return text;
            },
        });
        left.register_control(battle, right, [mode_label](Pane& pane) {
            auto label = [](int value) -> Rml::String {
                if (value == -1) return "0.5x";
                if (value >= 2 && value <= 4) return std::to_string(value) + "x";
                return i18n::pick("原速", "原速", "Normal", "通常");
            };
            auto gapLabel = []() -> Rml::String {
                switch (cfg().battle_action_gap) {
                    case 2: return i18n::pick("短", "短", "Short", "短い");
                    case 3: return i18n::pick("更短", "更短", "Shorter", "より短い");
                    case 4: return i18n::pick("最短", "最短", "Shortest", "最短");
                    default: return i18n::pick("原版", "原版", "Original", "通常");
                }
            };
            auto animationLabel = []() -> Rml::String {
                return cfg().battle_animation_speed == 2 ? "2x" : "1x";
            };
            pane.add_section(i18n::pick("战斗加速", "戰鬥加速", "Battle Speed", "戦闘速度"));
            auto& gap = pane.add_select_button({
                .key = i18n::pick("行动间隔", "行動間隔", "Action gap", "行動間隔"),
                .getValue = gapLabel,
            });
            gap.on_pressed([] {
                auto& value = cfg().battle_action_gap;
                value = value >= 1 && value < 4 ? value + 1 : 1;
                commit();
            });
            pane.add_text(i18n::pick("连续行动的队员可在前一人普攻时提前出招。命中特效收尾时也可提前交接。选原版关闭间隔优化。动画速度单独设置，最高 2 倍。",
                                     "連續行動的隊員可在前一人普攻時提前出招。命中特效收尾時也可提前交接。選原版關閉間隔最佳化。動畫速度單獨設定，最高 2 倍。",
                                     "Consecutive allies can start during the previous normal attack. Hit effects may overlap. Original disables gap reduction. Animation speed is separate, up to 2x.",
                                     "味方の通常攻撃や命中演出が終わる前に次の行動を開始します。通常で間隔短縮を解除。アニメ速度は別設定で最大2倍です。"));
            auto& animation = pane.add_select_button({
                .key = i18n::pick("战斗动画", "戰鬥動畫", "Battle animations", "戦闘アニメ"),
                .getValue = animationLabel,
            });
            animation.on_pressed([] {
                auto& value = cfg().battle_animation_speed;
                value = value == 2 ? 1 : 2;
                commit();
            });
            auto& messages = pane.add_select_button({
                .key = i18n::pick("战报速度", "戰報速度", "Battle messages", "戦闘メッセージ"),
                .getValue = [label] { return label(cfg().battle_message_speed); },
            });
            messages.on_pressed([] {
                auto& value = cfg().battle_message_speed;
                value = value == 4 ? -1 : (value >= 1 && value < 4 ? value + 1 : 1);
                commit();
            });
            pane.add_text(i18n::pick("战报从下一条生效。三项均仅限单机。", "戰報從下一條生效。三項均僅限單機。",
                                     "Applies to new messages. All options are offline only.", "次のメッセージから反映。すべてオフライン専用。"));

            pane.add_section(i18n::pick("回合记忆", "回合記憶", "Battle Memory", "戦闘記憶"));
            auto& memory = pane.add_select_button({
                .key = i18n::pick("战斗内回合光标记忆（连射装置）", "戰鬥內回合游標記憶（連射裝置）",
                                  "Battle Cursor Memory (Rapid Fire)", "戦闘カーソル記憶（連射装置）"),
                .getValue = [mode_label] { return Rml::String(mode_label()); },
            });
            memory.on_pressed([] {
                cfg().battle_attack_memory_mode = (std::clamp(cfg().battle_attack_memory_mode, 0, 2) + 1) % 3;
                commit();
            });
            pane.add_text(i18n::pick("将战斗中使用连射装置也加入回合记忆。",
                                     "將戰鬥中使用連射裝置也加入回合記憶。",
                                     "Includes rapid-fire commands in battle turn memory.",
                                     "戦闘中の連射装置の使用もターン記憶に含めます。"));

            pane.add_section(i18n::pick("摩托特技", "摩托特技", "Motorcycle Skills", "バイク特技"));
            auto& bike = pane.add_select_button({
                .key = i18n::pick("士兵的六项特技", "士兵的六項特技", "Six Soldier Skills", "ソルジャーの特技6種"),
                .getValue = [] { return Rml::String(cfg().battle_bike_skills
                    ? i18n::pick("开启", "開啟", "On", "オン")
                    : i18n::pick("关闭", "關閉", "Off", "オフ")); },
            });
            bike.on_pressed([] {
                cfg().battle_bike_skills = !cfg().battle_bike_skills;
                commit();
            });
            pane.add_text(i18n::pick("单机骑摩托时可用挑衅稻草人、速攻、大吼、双重攻击、疯狂投掷、全力打击。", "單機騎摩托時可用挑釁稻草人、速攻、大吼、雙重攻擊、瘋狂投擲、全力打擊。",
                                     "On motorcycles in single player: Taunting Scarecrow, Quick Attack, Roar, Double Attack, Frenzied Throw and Full Power Strike. ", "シングルプレイのバイク限定。挑発カカシ、速攻、大声、ダブルアタック、乱れ投げ、全力攻撃。"));

            pane.add_section(i18n::pick("剑齿虎变身", "劍齒虎變身", "Sabertooth Transformation", "サーベルタイガー変身"));
            auto transform_label = [] {
                return Rml::String(cfg().battle_transform_control
                    ? i18n::pick("开启", "開啟", "On", "オン")
                    : i18n::pick("关闭", "關閉", "Off", "オフ"));
            };
            auto& transform = pane.add_select_button({
                .key = i18n::pick("变身可控（变身优化）", "變身可控（變身優化）",
                                  "Transform Control", "変身制御"),
                .getValue = [transform_label] { return Rml::String(transform_label()); },
            });
            transform.on_pressed([] {
                cfg().battle_transform_control = cfg().battle_transform_control != 0 ? 0 : 1;
                commit();
            });

            pane.add_text(i18n::pick("变身后玩家可自主操控，不会像原版那样失控。注意：变身状态主动撤退会卸下手部武器，需要手动重新装备；该功能在联机模式下不生效。",
                                     "變身後玩家可自主操控，不會像原版那樣失控。注意：變身狀態主動撤退會卸下手部武器，需要手動重新裝備；該功能在連機模式下不生效。",
                                     "Retain control after transforming, unlike the vanilla version. Warning: retreating while transformed unequips your hand weapon and requires manual re-equipping. This feature does not work in online mode.",
                                     "変身後はプレイヤーが操作可能で、原作のように制御不能になりません。注意：変身中に撤退すると手持ち武器が外れ、手動で装備し直す必要があります。この機能はオンラインモードでは無効です。"));

            auto& autoRelease = pane.add_select_button({
                .key = i18n::pick("原版自动解除变身", "原版自動解除變身",
                                  "Original Automatic Reversion", "原作の自動変身解除"),
                .getValue = [] {
                    return Rml::String(cfg().battle_transform_auto_release
                        ? i18n::pick("开启", "開啟", "On", "オン")
                        : i18n::pick("关闭", "關閉", "Off", "オフ"));
                },
            });
            autoRelease.on_pressed([] {
                cfg().battle_transform_auto_release = cfg().battle_transform_auto_release != 0 ? 0 : 1;
                commit();
            });
            pane.add_text(i18n::pick("变身行动6个回合后有概率自动解除变身并血量跌落至个位数。",
                                     "變身行動6個回合後有機率自動解除變身並血量跌落至個位數。",
                                     "After six turns transformed, there is a chance of reverting automatically and dropping to single-digit HP.",
                                     "変身状態で6ターン行動すると、一定確率で変身が解除され、HPが1桁になります。"));
            auto addPercent = [&pane](const char* label, int32_t Mm3UiSettings::*setting, int min, int max) {
                pane.add_child<NumberButton>(NumberButton::Props{
                    .key = label,
                    .getValue = [setting] { return cfg().*setting; },
                    .setValue = [setting](int value) {
                        if (cfg().*setting == value) return;
                        cfg().*setting = value;
                        commit();
                    },
                    .min = min,
                    .max = max,
                    .suffix = "%",
                });
            };
            addPercent(i18n::pick("手动解除变身惩罚", "手動解除變身懲罰",
                                  "Manual Reversion Penalty", "手動変身解除のペナルティ"),
                       &Mm3UiSettings::battle_transform_release_hp_percent, 0, 99);
            pane.add_text(i18n::pick("解除变身后按比例扣除原身血量作为惩罚。",
                                     "解除變身後按比例扣除原身血量作為懲罰。",
                                     "A percentage of your base HP will be deducted when reverting.",
                                     "変身解除時に素体のHPが割合で減少します。"));
            addPercent(i18n::pick("咆哮霸体概率", "咆哮霸體機率", "Roar Status Resistance", "咆哮の状態異常耐性"),
                       &Mm3UiSettings::battle_roar_armor_percent, 0, 100);
            pane.add_text(i18n::pick("咆哮后有 5 回合可以抵抗麻痹、睡眠、昏迷等控制效果，伤害照常结算。",
                                     "咆哮後有 5 回合可以抵抗麻痺、睡眠、昏迷等控制效果，傷害照常結算。",
                                     "Roar grants five turns of resistance to disabling statuses. Damage still applies.",
                                     "咆哮を使うと5ターンの間、行動を妨げる状態異常に抵抗します。ダメージは通常どおり受けます。"));
            addPercent(i18n::pick("额外行动概率", "額外行動機率", "Extra Action Chance", "追加行動の確率"),
                       &Mm3UiSettings::battle_roar_extra_action_percent, 0, 100);
            pane.add_text(i18n::pick("仅在咆哮霸体期间生效，每回合最多额外选择一次指令。",
                                     "僅在咆哮霸體期間生效，每回合最多額外選擇一次指令。",
                                     "During Roar, choose up to one bonus command per round.",
                                     "咆哮の効果中は、各ターンに最大1回の追加行動を選べます。"));
            addPercent(i18n::pick("裂钢爪伤害", "裂鋼爪傷害", "Steel Claw Damage", "鋼裂爪のダメージ"),
                       &Mm3UiSettings::battle_steel_claw_damage_percent, 10, 1000);
            addPercent(i18n::pick("AT斩击伤害", "AT斬擊傷害", "AT Slash Damage", "AT斬撃のダメージ"),
                       &Mm3UiSettings::battle_at_slash_damage_percent, 10, 1000);
            addPercent(i18n::pick("猎人杀手伤害", "獵人殺手傷害", "Hunter Killer Damage", "ハンターキラーのダメージ"),
                       &Mm3UiSettings::battle_hunter_killer_damage_percent, 10, 1000);
        });
    }
//
//     {
//         auto& hd = left.add_select_button({
//             .key = i18n::pick("高清文字渲染[可能不生效]", "高畫質文字渲染", "HD Dialogue Text", "高精細テキスト"),
//             .getValue = [] { return Rml::String(cfg().hd_dialog_text ? i18n::pick("开启", "開啟", "On", "オン") : i18n::pick("关闭", "關閉", "Off", "オフ")); },
//         });
//         left.register_control(hd, right, [](Pane& pane) {
//             pane.add_child<BoolButton>(BoolButton::Props{
//                 .key = i18n::pick("高清对话正文", "高畫質對話正文", "HD dialogue", "高精細な会話文"),
//                 .getValue = [] { return cfg().hd_dialog_text != 0; },
//                 .setValue = [](bool enabled) { cfg().hd_dialog_text = enabled ? 1 : 0; commit(); },
//                 .isModified = [] { return false; },
//             });
//             auto choices = [&pane](const char* title, int32_t Mm3UiSettings::*field, std::initializer_list<const char*> labels) {
//                 pane.add_text(title);
//                 int index = 0;
//                 for (auto label : labels) {
//                     const int value = index++;
//                     auto& button = pane.add_button({
//                         .text = label,
//                         .isSelected = [field, value] { return cfg().*field == value; },
//                     });
//                     button.on_pressed([field, value] {
//                         play_sound(kSoundClick);
//                         cfg().*field = value;
//                         commit();
//                     });
//                 }
//             };
//             choices(i18n::pick("正文字体", "正文字體", "Font", "フォント"), &Mm3UiSettings::hd_dialog_font, {
//                 i18n::pick("微软雅黑", "微軟雅黑", "YaHei", "YaHei"), i18n::pick("宋体", "宋體", "SimSun", "SimSun"),
//                 i18n::pick("黑体", "黑體", "SimHei", "SimHei"), i18n::pick("楷体", "楷體", "KaiTi", "KaiTi") });
//             choices(i18n::pick("字号（原屏像素）", "字級（原屏像素）", "Size (DS pixels)", "サイズ (px)"),
//                     &Mm3UiSettings::hd_dialog_size, { "11.5", "10", "11", "12", "13" });
//             choices(i18n::pick("正文框调色", "正文框調色", "Window tint", "会話枠の色"), &Mm3UiSettings::hd_dialog_tint, {
//                 i18n::pick("原色", "原色", "Original", "オリジナル"), i18n::pick("紫罗兰", "紫羅蘭", "Violet", "紫"),
//                 i18n::pick("海蓝", "海藍", "Ocean", "青"), i18n::pick("暖棕", "暖棕", "Chestnut", "茶"),
//                 i18n::pick("墨绿", "墨綠", "Forest", "深緑") });
//             pane.add_text(i18n::pick("重启生效。请关闭 NPC 对话接管。仅替换已识别的正文，保留原版输入和翻页。",
//                 "重新啟動生效。請關閉 NPC 對話接管。僅替換已識別的正文。",
//                 "Restart required. Turn off NPC Dialogue Takeover. Original input and timing are preserved.",
//                 "再起動後に有効。NPC 会話の置換をオフにしてください。"));
//         });
//     }
//
    {
        auto& npc = left.add_select_button({
            .key = i18n::pick("NPC 对话接管", "NPC 對話接管", "NPC Dialogue Takeover", "NPC 会話の置換"),
            .getValue = [] { return Rml::String(cfg().rmi_windowed ? i18n::pick("开启", "開啟", "On", "オン") : i18n::pick("关闭", "關閉", "Off", "オフ")); },
        });
        left.register_control(npc, right, [](Pane& pane) {
            auto addToggle = [&pane](Rml::String key, auto getRef, Rml::String help) {
                pane.add_child<BoolButton>(BoolButton::Props{
                    .key = std::move(key),
                    .getValue = [getRef] { return getRef(cfg()) != 0; },
                    .setValue = [getRef](bool enabled) { getRef(cfg()) = enabled ? 1 : 0; commit(); },
                    .isModified = [] { return false; },
                });
                pane.add_text(help);
            };
            addToggle(i18n::pick("RMI窗口化", "RMI視窗化", "RMI Dialogs", "RMIダイアログ"),
                [](auto& s) -> int32_t& { return s.rmi_windowed; },
                i18n::pick("用框架显示已接入的游戏对话,重启后生效。",
                           "以框架顯示已接入的遊戲對話,重啟後生效。",
                           "Use framework dialogs for supported interactions. Requires restart.",
                           "対応する会話をフレームワークで表示します。要再起動。"));
            auto dialogueMode = [&pane](int32_t bit, Rml::String key, Rml::String help) {
                pane.add_child<BoolButton>(BoolButton::Props{
                    .key = std::move(key),
                    .getValue = [bit] { return (cfg().disabled_npc_dialogue_modes & bit) == 0; },
                    .setValue = [bit](bool enabled) {
                        if (enabled) cfg().disabled_npc_dialogue_modes &= ~bit;
                        else cfg().disabled_npc_dialogue_modes |= bit;
                        commit();
                    },
                    .isModified = [] { return false; },
                });
                pane.add_text(help);
            };
            dialogueMode(1, i18n::pick("接管普通对白", "接管普通對白", "Replace Normal Dialogue", "通常会話を置換"),
                i18n::pick("0203C0D8。原版展开或按消息 ID 取文，逐页用自绘框。需开启 RMI 窗口化并重启。",
                           "0203C0D8。原版展開或按訊息 ID 取文，逐頁用自繪框。需開啟 RMI 視窗化並重啟。",
                           "0203C0D8. Replaces supported dialogue pages. Requires RMI Dialogs and restart.",
                           "0203C0D8。対応する通常会話を置換します。RMI ダイアログと再起動が必要です。"));
            dialogueMode(2, i18n::pick("接管确认后清字或保留", "接管確認後清字或保留", "Replace Confirm-to-clear or Retain Dialogue", "確認後に消去・保持する会話を置換"),
                i18n::pick("公共正文 0206FC38。确认末页后清字或保留正文，包含地图脚本调用。需开启 RMI 窗口化并重启。",
                           "公共正文 0206FC38。確認末頁後清字或保留正文，包含地圖腳本呼叫。需開啟 RMI 視窗化並重啟。",
                           "0206FC38. Confirm the final page, then clear or retain text. Includes map script calls. Requires restart.",
                           "0206FC38。最終ページの確認後に本文を消去または保持します。マップ会話を含みます。要再起動。"));
            dialogueMode(16, i18n::pick("接管确认后关闭对白", "接管確認後關閉對白", "Replace Confirm-to-close Dialogue", "確認後に閉じる会話を置換"),
                i18n::pick("末页等待确认，再调用原版收框。需开启 RMI 窗口化并重启。",
                           "末頁等待確認，再呼叫原版收框。需開啟 RMI 視窗化並重啟。",
                           "Waits for confirmation on the final page, then closes through the original game. Requires RMI Dialogs and restart.",
                           "最終ページで入力を待ち、原版の処理で閉じます。RMI ダイアログと再起動が必要です。"));
            dialogueMode(32, i18n::pick("接管末页不等待对白", "接管末頁不等待對白", "Replace Dialogue Without Final Wait", "最終ページで待たない会話を置換"),
                i18n::pick("末页直接交回脚本，按原参数保留正文、清字或收框。需开启 RMI 窗口化并重启。",
                           "末頁直接交回腳本，按原參數保留正文、清字或收框。需重啟。",
                           "Return on the final page and retain, clear or close as requested by the script. Requires restart.",
                           "最終ページでスクリプトに戻り、指定に従い本文を保持・消去、または閉じます。要再起動。"));
            dialogueMode(64, i18n::pick("接管定时正文", "接管定時正文", "Replace Timed Dialogue", "時間指定の会話を置換"),
                i18n::pick("按原版帧数推进，负时长允许原版输入提前结束。需开启 RMI 窗口化并重启。",
                           "按原版影格數推進，負時長允許原版輸入提前結束。需開啟 RMI 視窗化並重啟。",
                           "Advances using game frames. Negative durations allow early input. Requires RMI Dialogs and restart.",
                           "ゲーム内フレームで進行します。負の指定では入力で進めます。要再起動。"));
            dialogueMode(128, i18n::pick("接管追加正文", "接管追加正文", "Replace Appended Dialogue", "追記の会話を置換"),
                i18n::pick("可关联自绘或已捕获的原版前文时接管追加。找不到前文时由原版显示。需重启。",
                           "可關聯自繪或已擷取的原版前文時接管追加。需重啟。",
                           "Append to a retained framework page or a captured native page. Requires restart.",
                           "表示中の自作本文または取得した原版本文に追記します。要再起動。"));
            dialogueMode(4, i18n::pick("接管通用提问和选项", "接管通用提問和選項", "Replace General Prompts and Choices", "共通の質問と選択肢を置換"),
                i18n::pick("0203C2F8 / 02045898 / 020458DC。接管能关联提问的菜单，保留原版编号和取消规则。需重启。",
                           "0203C2F8 / 02045898。接管可關聯的提問與選項，保留原版編號。需開啟 RMI 視窗化並重啟。",
                           "0203C2F8 / 02045898. Replaces linked prompts and choices and preserves original results. Requires RMI Dialogs and restart.",
                           "0203C2F8 / 02045898。対応する質問と選択肢を置換します。RMI ダイアログと再起動が必要です。"));
            dialogueMode(2048, i18n::pick("接管专用多行正文", "接管專用多行正文", "Replace Multiline Dialogue", "複数行の専用会話を置換"),
                i18n::pick("0206F5F0。显示多行正文，原版逐页等待并处理末页停留与收尾。需重启。",
                           "0206F5F0。顯示多行正文，原版逐頁等待並處理末頁停留與收尾。需重啟。",
                           "0206F5F0. Replaces multiline text with original page waits, final hold and cleanup. Requires restart.",
                           "0206F5F0。複数行の本文に対応し、ページ待機と終了は原版が処理します。要再起動。"));
            dialogueMode(4096, i18n::pick("接管居中正文", "接管置中正文", "Replace Centered Dialogue", "中央表示の会話を置換"),
                i18n::pick("0206F8E8。支持居中、左对齐、末页保留，以及可关联前文的追加。等待和清字由原版处理。需重启。",
                           "0206F8E8。支援置中、靠左、末頁保留及可關聯前文的追加。原版處理等待及清字。需重啟。",
                           "0206F8E8. Supports centered and left-aligned text, final-page retention and append with a captured preceding page. Requires restart.",
                           "0206F8E8。中央・左揃え、最終ページの保持、取得済み本文への追記に対応。要再起動。"));
            dialogueMode(8192, i18n::pick("接管独立编号菜单", "接管獨立編號選單", "Replace Indexed Choices", "番号付き選択肢を置換"),
                i18n::pick("020457E0。原版筛选并展开选项，保留取消规则和原始编号。需重启。",
                           "020457E0。原版篩選並展開選項，保留取消規則與原始編號。需重啟。",
                           "020457E0. The game filters and formats choices and keeps its cancellation rules and original indices. Requires restart.",
                           "020457E0。絞り込みと整形は原版が行い、取消ルールと選択番号を保ちます。要再起動。"));
            dialogueMode(8, i18n::pick("剧情对白接管总开关", "劇情對白接管總開關", "Story Dialogue Takeover", "イベント会話の置換"),
                i18n::pick("0205CEA8。控制以下三项剧情显示。原版解释器继续处理控制码和剧情分支。需重启。",
                           "0205CEA8。控制以下三項劇情顯示。原版直譯器繼續處理控制碼和劇情分支。需重啟。",
                           "0205CEA8. Enables the three story options below. The game interprets control codes and story branches. Requires restart.",
                           "0205CEA8。以下のイベント会話の設定を有効にします。制御コードと分岐は原版が処理します。要再起動。"));
            dialogueMode(1024, i18n::pick("接管剧情确认与选项", "接管劇情確認與選項", "Replace Story Confirmation and Choices", "イベントの確認と選択肢を置換"),
                i18n::pick("模式 0 的即时正文、独立确认页和可解码选项。返回原版选项编号。",
                           "模式 0 的即時正文、獨立確認頁和可解碼選項。回傳原版選項編號。",
                           "Mode 0 immediate text, standalone confirmation pages and decodable choices. Preserves original choice indices.",
                           "モード 0 の即時表示、確認ページ、選択肢に対応します。原版の選択番号を返します。"));
            dialogueMode(256, i18n::pick("接管剧情逐字显示", "接管劇情逐字顯示", "Replace Story Typewriter Display", "イベントの逐次表示を置換"),
                i18n::pick("模式 0。跟随原版逐字光标，每帧只显示原版已推进的正文。",
                           "模式 0。跟隨原版逐字游標，每影格只顯示原版已推進的正文。",
                           "Mode 0. Reveals text at the original interpreter's glyph cursor on each frame.",
                           "モード 0。原版の文字カーソルに従って表示します。"));
            dialogueMode(512, i18n::pick("接管剧情非零模式直绘", "接管劇情非零模式直繪", "Replace Alternate Story Text Draws", "非ゼロモードのイベント本文を置換"),
                i18n::pick("接管 0205CFAB、0205CFC1、0205D0A9 的可读正文。原版继续等待与收尾。",
                           "接管 0205CFAB、0205CFC1、0205D0A9 的可讀正文。原版繼續等待與收尾。",
                           "Replaces decodable text at 0205CFAB, 0205CFC1 and 0205D0A9. The game handles waits and cleanup.",
                           "0205CFAB、0205CFC1、0205D0A9 の本文に対応し、待機と終了は原版が処理します。"));
            addToggle( i18n::pick("NPC 对话字形码", "NPC 對話字形碼", "NPC Dialogue Glyph Codes", "NPC 会話の字形コード"),
                [](auto& s) -> int32_t& { return s.npc_dialogue_glyph_debug; },
                i18n::pick("在右上角显示对话的字形码，重启后生效。",
                           "在右上角顯示對話的字形碼，重啟後生效。",
                           "Show dialogue glyph codes in the upper-right corner. Requires restart.",
                           "会話の字形コードを右上に表示します。要再起動。"));
            addToggle( i18n::pick("RMI窗口化 Debug", "RMI視窗化 Debug", "RMI Dialog Debug", "RMIダイアログのデバッグ"),
                [](auto& s) -> int32_t& { return s.rmi_windowed_debug; },
                i18n::pick("记录窗口化对话的调用点和选择结果，重启后生效。",
                           "記錄視窗化對話的呼叫點和選擇結果，重啟後生效。",
                           "Log framework dialog call sites and results. Requires restart.",
                           "会話の呼び出し元と選択結果をログに記録します。要再起動。"));

        });
    }

    {
        auto& sellUi = left.add_select_button({
            .key = i18n::pick("优化售出界面", "優化售出介面", "Enhanced Sell UI", "売却画面の最適化"),
            .getValue = [] {
                return Rml::String(cfg().stamp_shop_sell_ui
                    ? i18n::pick("开启", "開啟", "On", "オン")
                    : i18n::pick("关闭", "關閉", "Off", "オフ"));
            },
        });
        left.register_control(sellUi, right, [](Pane& pane) {
            auto addToggle = [&pane](const char* title, int32_t Mm3UiSettings::*field) {
                auto& toggle = pane.add_select_button({
                    .key = title,
                    .getValue = [field] {
                        return Rml::String(cfg().*field
                            ? i18n::pick("开启", "開啟", "On", "オン")
                            : i18n::pick("关闭", "關閉", "Off", "オフ"));
                    },
                });
                toggle.on_pressed([field] {
                    cfg().*field = cfg().*field == 0 ? 1 : 0;
                    commit();
                });
            };
            addToggle(i18n::pick("优化售出界面", "優化售出介面", "Enhanced Sell UI", "売却画面の最適化"),
                      &Mm3UiSettings::stamp_shop_sell_ui);
            pane.add_text(i18n::pick(
                "用 1:1 像素窗口显示商店的卖东西列表：支持多选 OK、数量选择、Y 批量卖出、战车 L/R 切换。重启后生效。",
                "用 1:1 像素視窗顯示商店的賣東西清單：支援多選 OK、數量選擇、Y 批次賣出、戰車 L/R 切換。重新啟動後生效。",
                "Show shop selling lists in a 1:1 pixel window with multi-select, quantity picker, batch sell and vehicle switching. Requires restart.",
                "1:1のピクセルウィンドウで商店の売却リストを表示します（複数選択・数量選択・一括売却・戦車切替）。再起動後に反映されます。"));
            addToggle(i18n::pick("Debug 日志模式", "Debug 日誌模式", "Debug Log", "デバッグログ"),
                      &Mm3UiSettings::stamp_shop_sell_ui_debug);
            pane.add_text(i18n::pick(
                "输出出售窗口的调用点、切车、确认与结算日志（[STAMP-SELL]），排查问题时开启。重启后生效。",
                "輸出出售視窗的呼叫點、切車、確認與結算日誌（[STAMP-SELL]），排查問題時開啟。重新啟動後生效。",
                "Log sell-window call sites, vehicle switching and settlement under [STAMP-SELL]. Requires restart.",
                "売却ウィンドウの呼び出し元・戦車切替・精算ログ（[STAMP-SELL]）を出力します。再起動後に反映されます。"));
        });
    }

    bool_row(left, right,
        i18n::pick("战车菜单：Y 切换，SELECT 整理", "戰車選單：Y 切換，SELECT 整理",
                   "Vehicle Menu: Y to Switch, SELECT to Sort", "戦車メニュー：Yで切替、SELECTで整理"),
        [](auto& s) -> int32_t& { return s.tank_menu_y_switch; },
        i18n::pick("开启后，可像《重装机兵2R》一样，按 Y 在战车装备列表和道具列表之间快速切换。整理道具的按键由 Y 改为 SELECT。重启游戏后生效，仅支持中文版 ROM。",
                   "開啟後，可像《重裝機兵2R》一樣，按 Y 在戰車裝備清單和道具清單之間快速切換。整理道具的按鍵由 Y 改為 SELECT。重新啟動遊戲後生效，僅支援中文版 ROM。",
                   "Press Y to switch between vehicle equipment and items, just like in Metal Max 2R. To sort items, press SELECT instead of Y. Requires a restart. Chinese ROM only.",
                   "『メタルマックス2：リローデッド』と同様に、Yで戦車の装備一覧と道具一覧を切り替えられます。道具の整理はYからSELECTに変わります。再起動後に反映されます。中国語版ROMのみ対応。"));

    bool_row(left, right,
        i18n::pick("装载物品替换前确认", "裝載物品替換前確認",
                   "Confirm Item Replacement", "アイテム入れ替え確認"),
        [](auto& s) -> int32_t& { return s.tank_replace_confirm; },
        i18n::pick("在战车装载列表覆盖已有物品前，先弹出原生“是／否”确认框。关闭后按 A 会像原版一样直接替换。即时生效，仅支持中文版 ROM。",
                   "在戰車裝載清單覆蓋已有物品前，先跳出原生「是／否」確認框。關閉後按 A 會像原版一樣直接替換。即時生效，僅支援中文版 ROM。",
                   "When replacing an occupied slot in the vehicle loading list, ask for confirmation with a native Yes/No dialog. When off, pressing A replaces immediately as before. Applies immediately. Chinese ROM only.",
                   "戦車の積載リストで既存のアイテムを上書きする前に、ネイティブの「はい／いいえ」確認を表示します。オフでは従来どおりAですぐに置き換えます。即時反映。中国語版ROMのみ対応。"));

    {
        auto& encounters = left.add_select_button({
            .key = i18n::pick("图鉴诱敌", "圖鑑誘敵", "Guide Encounters", "図鑑エンカウント"),
        });
        left.register_control(encounters, right, [](Pane& pane) {
            auto addToggle = [&pane](const char* title, int32_t Mm3UiSettings::*field) {
                auto& toggle = pane.add_select_button({
                    .key = title,
                    .getValue = [field] {
                        return Rml::String(cfg().*field
                            ? i18n::pick("开启", "開啟", "On", "オン")
                            : i18n::pick("关闭", "關閉", "Off", "オフ"));
                    },
                });
                toggle.on_pressed([field] {
                    cfg().*field = cfg().*field == 0 ? 1 : 0;
                    commit();
                });
            };
            addToggle(i18n::pick("调查图鉴", "調查圖鑑", "Monster Guide", "モンスター図鑑"),
                      &Mm3UiSettings::guide_encounter);
            pane.add_text(i18n::pick("在怪物数据中按 SELECT 寻找已遇见的怪物。",
                                     "在怪物資料中按 SELECT 尋找已遇見的怪物。",
                                     "Press SELECT in Monster Data to seek a monster you have encountered.",
                                     "モンスターデータでSELECTを押すと、遭遇済みのモンスターを探せます。"));
            addToggle(i18n::pick("诱敌随机性", "誘敵隨機性", "Nearby Monsters", "周辺のモンスター"),
                      &Mm3UiSettings::guide_encounter_mix_neighbors);
            pane.add_text(i18n::pick("目标至少出现一只。其余名额可能混入图鉴前后各两条中的已遇见怪物。",
                                     "目標至少出現一隻。其餘名額可能混入圖鑑前後各兩條中的已遇見怪物。",
                                     "At least one target appears. Extra slots may draw from the two entries on either side that you have encountered.",
                                     "対象は必ず1体以上出現します。残りは図鑑の前後2件にいる遭遇済みの敵が混ざることがあります。"));
            auto& count = pane.add_select_button({
                .key = i18n::pick("诱敌数量上限", "誘敵數量上限", "Maximum Enemies", "誘敵数の上限"),
                .getValue = [] { return Rml::String(std::to_string(std::clamp(cfg().guide_encounter_max_enemies, 1, 6)).c_str()); },
            });
            count.on_pressed([] {
                cfg().guide_encounter_max_enemies = std::clamp(cfg().guide_encounter_max_enemies, 1, 6) % 6 + 1;
                commit();
            });
            pane.add_text(i18n::pick("每次随机出现 1 只到设定上限。设为 1 时只出现选中的怪物。",
                                     "每次隨機出現 1 隻到設定上限。設為 1 時只出現選中的怪物。",
                                     "Encounters contain a random count from 1 to the selected limit. At 1, only the selected monster appears.",
                                     "出現数は1体から設定した上限の間でランダムです。1なら選んだ敵だけが出現します。"));
            addToggle(i18n::pick("赏金首", "賞金首", "Wanted List", "賞金首"),
                      &Mm3UiSettings::bounty_encounter);
            pane.add_text(i18n::pick("在赏金首列表中按 SELECT，再次挑战已击破的赏金首。",
                                     "在賞金首清單中按 SELECT，再次挑戰已擊破的賞金首。",
                                     "Press SELECT in the Wanted List to rematch a defeated target.",
                                     "賞金首リストでSELECTを押すと、撃破済みの賞金首に再挑戦できます。"));
        });
    }

    {
        // 左侧只保留入口，不再放开关本体，避免在列表里误按 A 把总开关切掉。
        // 开关本体（多人载具 / 允许狗上车）都挪到右侧详情页，按 A 才切换。
        auto& vehicleBtn = left.add_select_button({
            .key = i18n::pick("多人载具", "多人載具", "Multi-person Vehicles", "多人乗車"),
            .getValue = [] {
                return Rml::String(cfg().vehicle_passengers
                    ? i18n::pick("开启", "開啟", "On", "オン")
                    : i18n::pick("关闭", "關閉", "Off", "オフ"));
            },
        });
        left.register_control(vehicleBtn, right, [](Pane& pane) {
            // 右侧详情页：总开关 + 允许狗上车 + 各车座位上限。
            // 这里用 ControlledSelectButton 而不是 BoolButton：BoolButton 会吞掉左右方向键，
            // 在右栏里按左右会误触发开关；用 SelectButton 则只有 A(Confirm) 才切换，
            // 按 B 键可退回左栏。
            auto& master = pane.add_select_button({
                .key = i18n::pick("多人载具", "多人載具", "Multi-person Vehicles", "多人乗車"),
                .getValue = [] {
                    return Rml::String(cfg().vehicle_passengers
                        ? i18n::pick("开启", "開啟", "On", "オン")
                        : i18n::pick("关闭", "關閉", "Off", "オフ"));
                },
            });
            master.on_pressed([] {
                cfg().vehicle_passengers = cfg().vehicle_passengers != 0 ? 0 : 1;
                commit();
            });

            // auto& dogRow = pane.add_select_button({
            //     .key = i18n::pick("允许狗上车", "允許狗上車", "Allow Dog Onboard", "犬の乗車を許可"),
            //     .getValue = [] {
            //         return Rml::String(cfg().allow_dog_vehicle
            //             ? i18n::pick("开启", "開啟", "On", "オン")
            //             : i18n::pick("关闭", "關閉", "Off", "オフ"));
            //     },
            // });
            // dogRow.on_pressed([] {
            //     cfg().allow_dog_vehicle = cfg().allow_dog_vehicle != 0 ? 0 : 1;
            //     commit();
            // });

            // 备注分成一段一条的要点,紧跟在两个开关后面（座位上限列表之前）。
            pane.add_section(i18n::pick("使用说明", "使用說明", "Notes", "注意事項"));
            auto add_note = [&pane](const char* zh_cn, const char* zh_tw, const char* en,
                                    const char* ja) {
                Rml::String text(i18n::pick(zh_cn, zh_tw, en, ja));
                auto* elem = pane.add_rml(Rml::String("<span class=\"note-dot\">•</span>") + text);
                elem->SetClass("note-item", true);
            };
            add_note("启动多人载具 / 编辑配置需重启后生效。",
                     "啟動多人載具 / 編輯配置需重啟後生效。",
                     "Enabling Multi-person Vehicles or editing this config requires a restart to take effect.",
                     "多人乗車機能の有効化・設定編集は再起動後に反映されます。");
            add_note("支持像 MM2R 一样多名角色共乘战车。",
                     "支援像 MM2R 一樣多名角色共乘戰車。",
                     "Allows multiple characters to ride together in a tank, just like in MM2R.",
                     "MM2R のように複数キャラクターで戦車に同乗できます。");
            add_note("超员存档在原版中加载会出现战车重复，重新上下车即可恢复正常。",
                     "超員存檔在原版中載入會出現戰車重複，重新上下車即可恢復正常。",
                     "Overloaded saves loaded in the original game may spawn duplicate tanks; reboarding fixes this.",
                     "定員オーバーのセーブデータを原作で読み込むと戦車が重複することがあります。乗り降りし直せば正常に戻ります。");
            add_note("注意：从战斗即时存档切换至其他存档也可能引发战车重复，需要重启修复。",
                     "注意：從戰鬥即時存檔切換至其他存檔也可能引發戰車重複，需要重啟修復。",
                     "Note: Switching from a battle quicksave to another save may also cause duplicate tanks; restart to resolve.",
                     "注意：戦闘中のクイックセーブから別のセーブに切り替えた場合も戦車が重複することがあり、再起動で修復できます。");
            add_note("注意：狗狗上车后，战斗中无法主动下车，只能在战车损毁时离开。",
                     "注意：狗狗上車後，戰鬥中無法主動下車，只能在戰車損毀時離開。",
                     "Note: Once the dog boards, it cannot disembark voluntarily in battle; it can only leave if the tank is destroyed.",
                     "注意：犬が乗車すると戦闘中に自発的に降りることができず、戦車が破壊された場合のみ降車します。");
            add_note("目前仅汉化版经过测试。",
                     "目前僅漢化版經過測試。",
                     "Only the Chinese-translated ROM has been tested so far.",
                     "現状は中国語版のみ動作確認済みです。");
            add_note("注意！！使用联机模式前，请先脱离多人载具再存档，关闭本功能后重启，否则会崩溃。",
                     "注意！！使用連機模式前，請先脫離多人載具再存檔，關閉本功能後重啟，否則會崩潰。",
                     "Warning!! Before using online mode, disembark from the multiplayer vehicle and save, then disable this function and restart, otherwise it will crash.",
                     "注意！！オンラインモードを使用する前に、マルチプレイヤー乗り物から降りてセーブし、この機能を無効にして再起動してください。さもないとクラッシュします。");

            pane.add_text(i18n::pick("各车座位上限（1~4 席；01/03/09 为摩托，固定 1 席不可改；13、14、15 为出租车位置）",
                                     "各車座位上限（1~4 席；01/03/09 為摩托車，固定 1 席不可改；13、14、15 為出租車位置）",
                                     "Seat limit per vehicle (1-4; No.1/3/9 are motorcycles, fixed at 1; No.13/14/15 are taxis)",
                                     "車両ごとの乗員上限（1～4 席。01/03/09 はバイクで 1 席固定・変更不可。13/14/15 はタクシー）"));
            for (int slot = 0; slot < 15; ++slot) {
                const bool motorcycle = slot == 0 || slot == 2 || slot == 8;
                pane.add_child<NumberButton>(NumberButton::Props{
                    .key = Rml::String(std::format("{:02d} {}", slot + 1,
                                                   i18n::pick("号车", "號車", "Car", "号車"))),
                    .getValue = [slot] { return std::clamp(cfg().vehicle_seat_limits[slot], 1, 4); },
                    .setValue = [slot](int v) {
                        cfg().vehicle_seat_limits[slot] = std::clamp(v, 1, 4);
                        commit();
                    },
                    .isDisabled = [motorcycle] { return motorcycle; },
                    .isModified = [] { return false; },
                    .min = 1,
                    .max = 4,
                    .step = 1,
                });
            }
        });
    }

    // 血条显示：把敌人血量的显示范围与显示方式收在一个详情页里。
    {
        auto hp_choices = [](Pane& pane, const char* title, int32_t Mm3UiSettings::*field,
                             std::vector<Rml::String> labels, Rml::String help) {
            pane.add_section(title);
            for (int i = 0; i < static_cast<int>(labels.size()); ++i) {
                auto& opt = pane.add_button({
                    .text = labels[i],
                    .isSelected = [field, i] { return cfg().*field == i; },
                });
                opt.on_pressed([field, i] {
                    play_sound(kSoundClick);
                    cfg().*field = i;
                    commit();
                });
            }
            pane.add_text(std::move(help));
        };

        auto& hp = left.add_select_button({
            .key = i18n::pick("血条显示", "血條顯示", "HP Bar Display", "HPゲージ表示"),
        });
        left.register_control(hp, right, [hp_choices](Pane& pane) {
            hp_choices(pane,
                i18n::pick("显示范围", "顯示範圍", "Targets", "表示対象"),
                &Mm3UiSettings::enemy_hp_scope,
                {i18n::pick("关闭","關閉","Off","オフ"), i18n::pick("全部敌人","全部敵人","All enemies","すべて"),
                 i18n::pick("仅 Boss","僅 Boss","Bosses only","ボスのみ"), i18n::pick("仅小怪","僅小怪","Regular enemies only","通常の敵のみ")},
                i18n::pick("当前角色拥有「猎人之眼」时，选择攻击目标可在敌人名称下方查看血量。默认显示全部敌人。", "目前角色擁有「獵人之眼」時，選擇攻擊目標可在敵人名稱下方查看血量。預設顯示全部敵人。",
                           "Shows HP below the selected enemy’s name if the acting character has Hunter’s Eye. Defaults to all enemies.", "行動するキャラクターがハンターアイを習得していると、選択した敵の名前の下に残りHPを表示します。"));
            hp_choices(pane,
                i18n::pick("显示方式", "顯示方式", "Format", "表示形式"),
                &Mm3UiSettings::enemy_hp_style,
                {i18n::pick("血条和数值","血條和數值","Bar and numbers","ゲージと数値"),
                 i18n::pick("仅血条","僅血條","Bar only","ゲージのみ"), i18n::pick("仅数值","僅數值","Numbers only","数値のみ")},
                i18n::pick("血条表示剩余生命比例，数值显示当前 HP / 最大 HP。", "血條表示剩餘生命比例，數值顯示目前 HP / 最大 HP。",
                           "The bar shows remaining health. Numbers show current / maximum HP.", "ゲージは残りHPの割合、数値は現在HP / 最大HPを示します。"));
        });
    }

    show_help(right, i18n::pick(
        "实验性功能：可能随版本调整或移除。",
        "實驗性功能：可能隨版本調整或移除。",
        "Experimental features that may change or be removed.",
        "実験的機能です。予告なく変更・削除される場合があります。"));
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

void SettingsWindow::build_controls_tab(Rml::Element* content) {
    cancel_capture();
    mControlsPage = ControlsPage::Keyboard;

    auto& left = add_child<Pane>(content, Pane::Type::Controlled);
    auto& right = add_child<Pane>(content, Pane::Type::Uncontrolled);
    mControlsPane = &right;

    // 左栏:键盘映射 / 手柄映射(切换右栏 15 项) / 当前手柄 / 恢复默认按键。
    auto& keyboardBtn =
        left.add_group_button({.text = i18n::pick("键盘映射", "鍵盤映射", "Keyboard", "キーボード")});
    left.register_control(keyboardBtn, right, [this](Pane& pane) {
        cancel_capture();
        render_controls_page(pane, ControlsPage::Keyboard);
    });

    auto& gamepadBtn =
        left.add_group_button({.text = i18n::pick("手柄映射", "手把映射", "Gamepad", "ゲームパッド")});
    left.register_control(gamepadBtn, right, [this](Pane& pane) {
        cancel_capture();
        render_controls_page(pane, ControlsPage::Gamepad);
    });

    // 「当前手柄」只显示已连接手柄名称,不切换右栏(右栏必须常驻 15 项绑定列表)。
    left.add_select_button({
        .key = i18n::pick("当前手柄", "目前手把", "Device", "デバイス"),
        .getValue = [] { return gamepad_name(); },
        .submit = false,
    });

    auto& resetBtn =
        left.add_button(i18n::pick("恢复默认按键", "恢復預設按鍵", "Reset to Defaults", "デフォルトに戻す"));
    resetBtn.on_pressed([this] {
        play_sound(kSoundClick);
        app().bindingsData = ::input::Bindings::defaults();
        commit_bindings();
        refresh_controls_pane();
        push_toast({"info", i18n::pick("按键重置", "按鍵重置", "Controls", "操作設定"),
                    i18n::pick("已恢复默认键位 (WSAD / KJUI / QE / 1 2)。",
                               "已恢復預設鍵位 (WSAD / KJUI / QE / 1 2)。",
                               "Default bindings restored (WSAD / KJUI / QE / 1 2).",
                               "デフォルトキー設定を復元しました。"),
                    std::chrono::milliseconds(1800)});
    });

    // 默认直接渲染键盘 15 项,不需要再点任何按钮。
    render_controls_page(right, ControlsPage::Keyboard);
}

void SettingsWindow::render_controls_page(Pane& pane, ControlsPage page) {
    mControlsPage = page;
    mControlsPane = &pane;
    pane.clear();
    pane.add_section(i18n::pick("NDS 手柄按键", "NDS 手把按鍵", "DS Buttons", "DSボタン"));

    auto add_binding_row = [&](::input::Action act) {
        const Rml::String lbl = control_action_name(act);
        auto& row = pane.add_select_button({
            .key = lbl,
            .getValue = [this, page, act] {
                if (mCapture && mCapture->page == page && mCapture->action == act) {
                    return Rml::String(i18n::pick("请按键...", "請按鍵...", "Press input...", "入力待ち..."));
                }
                if (page == ControlsPage::Keyboard) {
                    return key_text(app().bindingsData.key[int(act)]);
                }
                return pad_text(app().bindingsData.pad[int(act)]);
            },
        });
        row.on_pressed([this, page, act, lbl] {
            play_sound(kSoundClick);
            begin_capture(page, act, lbl);
        });
    };

    using A = ::input::Action;
    for (A a : {A::Up, A::Down, A::Left, A::Right, A::A, A::B, A::X, A::Y, A::L, A::R, A::Select, A::Start}) {
        add_binding_row(a);
    }

    pane.add_section(i18n::pick("系统快捷键", "系統快捷鍵", "Shortcuts", "ショートカット"));
    for (A a : {A::OpenMenu, A::Fullscreen, A::FastForward, A::OpenCheats, A::DeveloperTools}) {
        add_binding_row(a);
    }

    pane.add_section(i18n::pick("即时存档快捷键", "即時存檔快捷鍵", "Save State Shortcuts", "ステート保存"));
    for (A a : {A::SlotSave, A::SlotLoad, A::SlotPrev, A::SlotNext}) {
        add_binding_row(a);
    }

    pane.add_text(i18n::pick("点击任意条目后按下新按键 / 手柄按钮;Esc 取消,Delete 或 Backspace 清除绑定。",
                             "點擊任意項目後按下新按鍵 / 手把按鈕;Esc 取消,Delete 或 Backspace 清除綁定。",
                             "Click any row then press a key or gamepad button. Esc cancels; Delete clears the binding.",
                             "項目を選んでキー／パッドボタンを押してください。Escでキャンセル、Deleteで解除。"));
}

void SettingsWindow::refresh_controls_pane() {
    if (mControlsPane != nullptr) {
        render_controls_page(*mControlsPane, mControlsPage);
    }
}

void SettingsWindow::begin_capture(ControlsPage page, ::input::Action action, const Rml::String&) {
    mCapture = CaptureState{page, action, SDL_GetTicks() + kCaptureTimeoutMs};
    ui::set_event_capture([this](const SDL_Event& ev) { return handle_capture_event(ev); });
}

void SettingsWindow::cancel_capture() {
    if (mCapture) {
        mCapture.reset();
        ui::set_event_capture({});
    }
}

bool SettingsWindow::handle_capture_event(const SDL_Event& event) {
    if (!mCapture) {
        return false;
    }

    if (event.type == SDL_EVENT_KEY_DOWN) {
        if (event.key.repeat) {
            return true;
        }
        if (event.key.scancode == SDL_SCANCODE_ESCAPE) {
            play_sound(kSoundWindowClose);
            cancel_capture();
            refresh_controls_pane();
            return true;
        }
        if (event.key.scancode == SDL_SCANCODE_DELETE || event.key.scancode == SDL_SCANCODE_BACKSPACE) {
            if (mCapture->page == ControlsPage::Keyboard) {
                ::input::bind_key(app().bindingsData, mCapture->action, SDL_SCANCODE_UNKNOWN);
            } else {
                ::input::bind_pad(app().bindingsData, mCapture->action, {});
            }
            play_sound(kSoundBindingChanged);
            commit_bindings();
            cancel_capture();
            return true;
        }
        if (mCapture->page == ControlsPage::Keyboard) {
            ::input::bind_key(app().bindingsData, mCapture->action, event.key.scancode);
            play_sound(kSoundBindingChanged);
            commit_bindings();
            cancel_capture();
            return true;
        }
        return true;
    }

    if (mCapture->page == ControlsPage::Gamepad) {
        if (event.type == SDL_EVENT_GAMEPAD_BUTTON_DOWN) {
            ::input::bind_pad(app().bindingsData, mCapture->action,
                              ::input::PadInput::button(SDL_GamepadButton(event.gbutton.button)));
            play_sound(kSoundBindingChanged);
            commit_bindings();
            cancel_capture();
            return true;
        }
        if (event.type == SDL_EVENT_GAMEPAD_AXIS_MOTION) {
            const int v = event.gaxis.value;
            if (v >= kAxisCaptureThreshold || v <= -kAxisCaptureThreshold) {
                ::input::bind_pad(app().bindingsData, mCapture->action,
                                  ::input::PadInput::axis(SDL_GamepadAxis(event.gaxis.axis), v > 0));
                play_sound(kSoundBindingChanged);
                commit_bindings();
                cancel_capture();
                return true;
            }
        }
    }
    return false;
}

void SettingsWindow::build_debug_tab(Rml::Element* content) {
    auto& left = add_child<Pane>(content, Pane::Type::Controlled);
    auto& right = add_child<Pane>(content, Pane::Type::Uncontrolled);

    // 左栏:常用调试动作按钮(直接内嵌,不再弹出独立 DebugWindow)。
    left.add_section(i18n::pick("常用调试操作", "常用除錯操作", "Quick Actions", "操作"));

    auto add_action = [&left](const Rml::String& text, Mm3Action act) {
        auto& btn = left.add_button(text);
        btn.on_pressed([act] {
            play_sound(kSoundClick);
            app().emit(act);
        });
    };

    add_action(i18n::pick("暂停 / 继续执行", "暫停 / 繼續執行", "Pause / Resume", "一時停止 / 再開"),
               MM3_ACT_PAUSE_GAME);
    add_action(i18n::pick("单帧步进 (Step Frame)", "單幀步進 (Step Frame)", "Step 1 Frame", "1フレーム進める"),
               MM3_ACT_STEP_FRAME);
    add_action(i18n::pick("清除屏幕亮度遮罩", "清除螢幕亮度遮罩", "Clear Master Brightness", "ブライトネス遮罩解除"),
               MM3_ACT_FORCE_BRIGHT_CLEAR);

    left.add_section(i18n::pick("存档操作", "存檔操作", "Save Data", "セーブデータ"));    add_action(i18n::pick("立即写入当前存档到磁盘", "立即寫入目前存檔到磁碟", "Flush Save to Disk", "セーブをディスクへ書込"),
               MM3_ACT_SAVE_BATTERY);
    add_action(i18n::pick("导入 / 加载存档 (.mm3save / .sav)...", "匯入 / 載入存檔 (.mm3save / .sav)...", "Load / Import Save (.mm3save / .sav)...",
                          "セーブデータ読込 (.mm3save / .sav)..."),
               MM3_ACT_IMPORT_SAVE);
    add_action(i18n::pick("导出 / 备份存档 (.mm3save / .sav)...", "匯出 / 備份存檔 (.mm3save / .sav)...", "Export / Backup Save (.mm3save / .sav)...",
                          "セーブデータ書き出し (.mm3save / .sav)..."),
               MM3_ACT_EXPORT_SAVE);

    left.add_text(i18n::pick("存档类操作会弹出系统文件对话框;暂停状态下可用单帧步进配合寄存器观察。",
                             "存檔類操作會彈出系統檔案對話方塊;暫停狀態下可用單幀步進配合暫存器觀察。",
                             "Save actions open the system file dialog; while paused, use single-frame stepping to inspect registers.",
                             "セーブ操作ではシステムのファイルダイアログが開きます。一時停止中は1フレーム実行でレジスタを確認できます。"));

    // 战斗调试：属性倍率只影响之后入场的敌人。
    // 直接放在左栏,不占用右栏的实时遥测面板。
    left.add_section(i18n::pick("战斗调试", "戰鬥除錯", "Battle Debug", "バトルデバッグ"));

    left.add_child<NumberButton>(NumberButton::Props{
        .key = i18n::pick("敌人入场 HP 覆盖", "敵人入場 HP 覆蓋", "Enemy Entry HP Override", "敵出現時HP上書き"),
        .getValue = [] { return std::clamp(cfg().battle_enemy_hp_override, 0, kMaxEnemyHpOverride); },
        .setValue = [](int v) {
            cfg().battle_enemy_hp_override = std::clamp(v, 0, kMaxEnemyHpOverride);
            commit();
        },
        .isDisabled = [] { return cheats_disabled(); },
        .isModified = [] { return false; },
        .min = 0,
        .max = kMaxEnemyHpOverride,
        .step = 100,
    });

    auto stat_percent = [&left](Rml::String title, int32_t Mm3UiSettings::*field) {
        const int limit = (field == &Mm3UiSettings::enemy_hp_pct ? kMaxEnemyHpOverride : 65535) * 100;
        left.add_child<NumberButton>(NumberButton::Props{
            .key = std::move(title),
            .getValue = [field] { return cfg().*field; },
            .setValue = [field, limit](int v) {
                cfg().*field = std::clamp(v, 1, limit);
                commit();
            },
            .isDisabled = [] { return cheats_disabled(); },
            .isModified = [field] { return cfg().*field != 100; },
            .min = 1, .max = limit, .step = 5, .suffix = "%",
        });
    };
    stat_percent(i18n::pick("敌人 HP 倍率", "敵人 HP 倍率", "Enemy HP", "敵HP倍率"), &Mm3UiSettings::enemy_hp_pct);
    stat_percent(i18n::pick("敌人攻击力倍率", "敵人攻擊力倍率", "Enemy ATK", "敵攻撃倍率"), &Mm3UiSettings::enemy_attack_pct);
    stat_percent(i18n::pick("敌人防御力倍率", "敵人防禦力倍率", "Enemy DEF", "敵防御倍率"), &Mm3UiSettings::enemy_defense_pct);
    stat_percent(i18n::pick("敌人速度倍率", "敵人速度倍率", "Enemy SPD", "敵速度倍率"), &Mm3UiSettings::enemy_speed_pct);
    left.add_child<BoolButton>(BoolButton::Props{
        .key = i18n::pick("调试倍率全部覆盖难度", "除錯倍率全部覆蓋難度", "Override all difficulty stats", "全倍率をデバッグ値で上書き"),
        .getValue = [] { return cfg().enemy_force_defaults != 0; },
        .setValue = [](bool v) { cfg().enemy_force_defaults = v; commit(); },
        .isDisabled = [] { return cheats_disabled(); },
        .isModified = [] { return false; },
    });
    left.add_child<BoolButton>(BoolButton::Props{
        .key = i18n::pick("实时敌人属性", "即時敵人屬性", "Live enemy stats", "敵ステータス表示"),
        .getValue = [] { return cfg().enemy_stats_hud != 0; },
        .setValue = [](bool v) { cfg().enemy_stats_hud = v; commit(); },
        .isDisabled = [] { return cheats_disabled(); },
        .isModified = [] { return false; },
    });
    left.add_text(i18n::pick(
        "100% 沿用难度，其他值逐项覆盖。开启全部覆盖后 100% 为原值。HP 输入 50000 即 500 倍，上限 9999999 点。仅新入场生效，固定 HP 优先。",
        "100% 沿用難度，其他值逐項覆蓋。全部覆蓋時 100% 為原值。固定 HP 優先，僅新入場生效。",
        "100% inherits difficulty unless overriding all stats. Fixed HP wins. New enemies only.",
        "100%は難易度を継承。全上書き時は原作値。固定HP優先。以後の出現時に適用。"));

    left.add_child<NumberButton>(NumberButton::Props{
        .key = i18n::pick("敌方伤害倍率", "敵方傷害倍率", "Enemy Damage Multiplier", "敵のダメージ倍率"),
        .getValue = [] { return std::clamp(cfg().battle_enemy_damage_mult, 1, 5); },
        .setValue = [](int v) {
            cfg().battle_enemy_damage_mult = std::clamp(v, 1, 5);
            commit();
        },
        .isDisabled = [] { return cheats_disabled(); },
        .isModified = [] { return false; },
        .min = 1,
        .max = 5,
        .step = 1,
        .suffix = "×",
    });

    left.add_text(i18n::pick(
        "敌人入场 HP 覆盖:敌人出现后把当前 HP 与最大 HP 一起改成设定值,0 表示关闭,上限 9999999(按确认键可直接输入数值);只对之后入场的敌人生效。",
        "敵人入場 HP 覆蓋:敵人出現後把目前 HP 與最大 HP 一起改成設定值,設為 0 表示關閉,上限 9999999(按確認鍵可直接輸入數值);只對之後入場的敵人生效。",
        "Enemy Entry HP Override: when an enemy enters, its current and maximum HP are both set to the chosen value; 0 disables it and the maximum is 9999999 (press Confirm to type an exact value). It only applies to enemies that enter afterwards.",
        "敵出現時のHP上書き:敵が出現すると現在HPと最大HPを設定値に変更します。0で無効、上限は9999999(決定キーで数値を直接入力できます)。後から出現する敵にのみ有効。"));
    left.add_text(i18n::pick(
        "敌方伤害倍率:把敌方对我方造成的伤害放大到设定倍数(1 为原版),不影响我方输出;联机时战斗调试停用。",
        "敵方傷害倍率:把敵方對我方造成的傷害放大到設定倍數(1 為原版),不影響我方輸出;連線時戰鬥除錯停用。",
        "Enemy Damage Multiplier: multiplies the damage enemies deal to your party (1 = unmodified); your own attacks are unaffected. Battle debug is disabled in multiplayer.",
        "敵のダメージ倍率:敵から受けるダメージを指定倍に増やします(1で原作通り)。味方の攻撃には影響しません。オンライン中は無効です。"));

    // 右栏:实时遥测文本(在 update() 中每 200 ms 刷新一次)。
    render_debug_telemetry(right);
    refresh_debug_telemetry();
}

void SettingsWindow::render_debug_telemetry(Pane& pane) {
    pane.clear();
    pane.add_section(i18n::pick("实时遥测", "即時遙測", "Live Telemetry", "リアルタイム計測"));
    mDebugText = pane.add_text(Rml::String());
    pane.add_text(i18n::pick("数值每 200 毫秒自动刷新。",
                             "數值每 200 毫秒自動重新整理。",
                             "Values refresh automatically every 200 ms.",
                             "数値は200ミリ秒ごとに自動更新されます。"));
    mLastTelemetryRefreshMs = 0;
}

void SettingsWindow::refresh_debug_telemetry() {
    if (mDebugText == nullptr) {
        return;
    }

    const auto& t = app().telemetry;
    const char* status = !t.game_running
        ? i18n::pick("未启动", "未啟動", "Idle", "停止中")
        : (t.paused ? i18n::pick("已暂停", "已暫停", "Paused", "一時停止中")
                    : i18n::pick("运行中", "運行中", "Running", "実行中"));

    // 行与行之间用 <br/>,避免依赖中文文本的自动换行。
    std::string rml = std::format(
        "状态 {} · FPS {:.1f} · CPU {:.1f}%<br/>"
        "帧耗时 {:.2f} ms (峰值 {:.2f} ms)<br/>"
        "ARM9 PC {:08X} · ARM7 PC {:08X}<br/>"
        "DISPCNT A {:08X} · B {:08X}<br/>"
        "MASTER_BRIGHT {:04X}/{:04X} · BLDCNT {:04X}/{:04X}<br/>"
        "DISP3DCNT {:08X} · 多边形 {}<br/>"
        "VRAM {} · 调色板 {} · OAM {}<br/>"
        "3D 渲染 {}×{} (Scale3D {}×)",
        status, t.fps, t.cpu_speed_pct,
        t.frame_ms, t.max_frame_ms,
        t.arm9_pc, t.arm7_pc,
        t.disp_a, t.disp_b,
        t.bright_a, t.bright_b, t.bld_cnt_a, t.bld_cnt_b,
        t.disp3d_cnt, t.polygon_count,
        t.vram_nz, t.pal_nz, t.oam_nz,
        t.render_width_3d, t.render_height_3d, t.scale_3d);

    mDebugText->SetInnerRML(rml);
}

void SettingsWindow::build_game_data_tab(Rml::Element* content) {
    auto& left = add_child<Pane>(content, Pane::Type::Controlled);
    auto& right = add_child<Pane>(content, Pane::Type::Uncontrolled);
    mGameDataLeftPane = &left;
    mGameDataRightPane = &right;

    const auto& gd = app().native_game_data;
    mGameDataRevision = gd.revision;
    mGameDataVehicleSig = game_data_vehicle_signature(gd);

    auto& refreshBtn = left.add_button(i18n::pick("刷新数据", "重新整理資料", "Refresh", "更新"));
    refreshBtn.on_pressed([] {
        play_sound(kSoundClick);
        app().emit(MM3_ACT_NATIVE_GAME_REFRESH);
    });

    // 筛选：输入关键字按名字/ID/介绍过滤；开关「只看缺字」快速列出尚未解出中文的条目。
    auto& filterRow = left.add_child<StringButton>(StringButton::Props{
        .key = i18n::pick("筛选关键字", "篩選關鍵字", "Filter", "絞り込み"),
        .getValue = [this] { return mGameDataFilter; },
        .setValue = [this](Rml::String value) {
            mGameDataFilter = std::move(value);
            if (mGameDataRightPane != nullptr) render_game_data_detail(*mGameDataRightPane);
        },
        .maxLength = 32,
    });
    filterRow.listen(Rml::EventId::Mouseover, [](Rml::Event&) {
        // 悬停提示由 RmlUi title 属性提供；此处仅保留占位以便后续接入统一帮助面板。
    });
    left.add_text(i18n::pick("按名字 / ID 筛选；留空显示全部。输入 ? 可只看缺字条目。",
                             "按名字 / ID 篩選；留空顯示全部。輸入 ? 可只看缺字條目。",
                             "Filter by name / ID; leave empty for all. Enter ? for undecoded names.",
                             "名前/IDで絞り込み。空欄で全表示、? で未解読のみ。"));

    auto& missingBtn = left.add_child<BoolButton>(BoolButton::Props{
        .key = i18n::pick("只看缺字", "只看缺字", "Undecoded only", "未解読のみ"),
        .getValue = [this] { return mGameDataOnlyMissing; },
        .setValue = [this](bool value) {
            mGameDataOnlyMissing = value;
            if (mGameDataRightPane != nullptr) render_game_data_detail(*mGameDataRightPane);
        },
    });

    left.add_text(i18n::pick(
        "读取游戏主存中的背包与战车数据。采用手动刷新：修改游戏内数据后点「刷新数据」更新，避免编辑输入框时被自动重绘打断。",
        "讀取遊戲主記憶體中的背包與戰車資料。採用手動重新整理：修改遊戲內資料後點「重新整理資料」更新，避免編輯輸入框時被自動重繪打斷。",
        "Reads inventory and vehicle data from live game memory. Manual refresh: click Refresh after changing in-game data, so editing inputs is not interrupted by auto-redraw.",
        "ゲームメモリのアイテム・戦車データを読み取ります。手動更新方式：ゲーム内で変更後に「更新」を押してください。"));

    if (gd.running == 0) {
        left.add_section(i18n::pick("游戏数据", "遊戲資料", "Game Data", "ゲームデータ"));
        left.add_text(i18n::pick(
            "游戏尚未运行。启动游戏后这里会显示背包与战车的实时数据。",
            "遊戲尚未運行。啟動遊戲後這裡會顯示背包與戰車的即時資料。",
            "The game is not running. Start the game to inspect live inventory and vehicles.",
            "ゲームが実行されていません。起動するとアイテムと戦車の情報が表示されます。"));
        render_game_data_detail(right);
        return;
    }

    left.add_section(i18n::pick("背包", "背包", "Inventory", "所持品"));
    for (int cat = 0; cat < 4; ++cat) {
        auto& row = left.add_select_button({
            .key = item_category_label(cat),
            .getValue = [cat] {
                const auto& d = app().native_game_data;
                if (d.running == 0) return Rml::String("-");
                return Rml::String(std::format("{} 件 / {} 格", d.category_count[cat], d.category_slots[cat]));
            },
            .submit = false,
        });
        auto on_select = [this, cat](Rml::Event&) { select_game_data(cat); };
        row.listen(Rml::EventId::Focus, on_select);
        row.listen(Rml::EventId::Mouseover, on_select);
    }

    left.add_section(i18n::pick("战车", "戰車", "Vehicles", "戦車"));
    const int vehicleCount = std::clamp(gd.vehicle_count, 0, MM3_NATIVE_MAX_VEHICLES);
    if (vehicleCount == 0) {
        left.add_text(i18n::pick(
            "当前没有玩家可见的战车。", "目前沒有玩家可見的戰車。",
            "No vehicles are currently visible to the player.", "表示中の戦車はありません。"));
    } else {
        for (int v = 0; v < vehicleCount; ++v) {
            Rml::String key = std::format("{}（ID {}）", game_data_vehicle_name(gd, v), gd.vehicle_id[v]);
            auto& row = left.add_select_button({
                .key = key,
                .getValue = [v] {
                    const auto& d = app().native_game_data;
                    if (d.running == 0 || v >= d.vehicle_count) return Rml::String("-");
                    return Rml::String(std::format("容量 {}/{}", d.vehicle_used_capacity[v], d.vehicle_capacity[v]));
                },
                .submit = false,
            });
            auto on_select = [this, v](Rml::Event&) { select_game_data(4 + v); };
            row.listen(Rml::EventId::Focus, on_select);
            row.listen(Rml::EventId::Mouseover, on_select);
        }
    }

    if (mGameDataSelection < 0 || mGameDataSelection >= 4 + vehicleCount) {
        mGameDataSelection = 0;
    }
    render_game_data_detail(right);
}

void SettingsWindow::select_game_data(int selection) {
    if (mGameDataSelection == selection) {
        return;
    }
    mGameDataSelection = selection;
    if (mGameDataRightPane != nullptr) {
        render_game_data_detail(*mGameDataRightPane);
    }
}

void SettingsWindow::render_game_data_detail(Pane& pane) {
    const float scroll = pane.root() != nullptr ? pane.root()->GetScrollTop() : 0.0f;
    pane.clear();
    const auto& d = app().native_game_data;

    if (d.running == 0) {
        pane.add_section(i18n::pick("游戏数据", "遊戲資料", "Game Data", "ゲームデータ"));
        pane.add_text(i18n::pick(
            "游戏尚未运行。启动游戏后这里会显示背包与战车的实时数据。",
            "遊戲尚未運行。啟動遊戲後這裡會顯示背包與戰車的即時資料。",
            "The game is not running. Start the game to inspect live inventory and vehicles.",
            "ゲームが実行されていません。起動するとアイテムと戦車の情報が表示されます。"));
        if (pane.root() != nullptr) pane.root()->SetScrollTop(0.0f);
        return;
    }

    const int itemCount = std::clamp(d.item_count, 0, MM3_NATIVE_MAX_ITEMS);
    const int vehicleCount = std::clamp(d.vehicle_count, 0, MM3_NATIVE_MAX_VEHICLES);
    const int selection = std::clamp(mGameDataSelection, 0, 3 + vehicleCount);

    if (selection < 4) {
        const int cat = selection;
        pane.add_section(std::format("{}（{} 件 / {} 格）", item_category_label(cat),
                                     d.category_count[cat], d.category_slots[cat]));
        // 筛选条件：关键字匹配名字/ID/介绍；「只看缺字」与输入 ? 等价。
        const std::string filter = lower_utf8_ascii(std::string(mGameDataFilter));
        const bool onlyMissing = mGameDataOnlyMissing || filter.find('?') != std::string::npos;
        std::string needle = filter;
        if (!needle.empty()) needle.erase(std::remove(needle.begin(), needle.end(), '?'), needle.end());

        std::string lines;
        int shown = 0;
        for (int i = 0; i < itemCount; ++i) {
            if (d.item_category[i] != cat) continue;
            const std::string name = d.item_name[i];
            if (onlyMissing && name.find('?') == std::string::npos) continue;
            if (!needle.empty()) {
                const std::string idText = lower_utf8_ascii(std::to_string(d.item_id[i]));
                const std::string desc = lower_utf8_ascii(std::string(d.item_description[i]));
                if (lower_utf8_ascii(name).find(needle) == std::string::npos &&
                    idText.find(needle) == std::string::npos &&
                    desc.find(needle) == std::string::npos) continue;
            }
            if (!lines.empty()) lines += "<br/>";
            lines += std::format("槽 {:>3}　ID {:>4}　× {}　{}", d.item_slot[i], d.item_id[i],
                                 d.item_quantity[i], name);
            ++shown;
        }
        if (lines.empty()) {
            lines = (onlyMissing || !needle.empty())
                ? i18n::pick("（没有符合条件的道具）", "（沒有符合條件的道具）",
                             "(No items match the filter)", "（条件に合う道具がありません）")
                : i18n::pick("（当前分类为空）", "（目前分類為空）", "(This category is empty)",
                             "（この分類は空です）");
            pane.add_rml(lines);
        } else {
            // 每行显示普通文本；数量编辑通过下方独立的“编辑数量”区域完成，避免大量按钮拖慢渲染。
            pane.add_rml(lines);
            pane.add_section(i18n::pick("修改数量（输入 槽位:数量）", "修改數量（輸入 槽位:數量）",
                                        "Set quantity (slot:count)", "数量変更（スロット:数）"));
            pane.add_text(i18n::pick(
                "例如输入 0:50 表示把槽 0 的数量改为 50。槽位见上方列表第一列。",
                "例如輸入 0:50 表示把槽 0 的數量改為 50。槽位見上方列表第一欄。",
                "e.g. enter 0:50 to set slot 0's quantity to 50. Slot numbers are the first column above.",
                "例: 0:50 と入力するとスロット0の数量を50に変更します。"));
            static Rml::String s_qtyText;
            auto& qtyRow = pane.add_child<StringButton>(StringButton::Props{
                .key = i18n::pick("数量编辑", "數量編輯", "Quantity", "数量"),
                .getValue = [] { return s_qtyText; },
                .setValue = [cat](Rml::String value) {
                    s_qtyText = std::move(value);
                    const auto first = s_qtyText.find_first_not_of(" \t\r\n");
                    if (first == Rml::String::npos) return;
                    const auto last = s_qtyText.find_last_not_of(" \t\r\n");
                    const Rml::String text = s_qtyText.substr(first, last - first + 1);
                    const auto colon = text.find(':');
                    if (colon == Rml::String::npos) return;
                    const std::string path = std::string(text.substr(0, colon)) + ":" +
                                             std::string(text.substr(colon + 1));
                    app().emit(MM3_ACT_NATIVE_SET_ITEM_QUANTITY, cat, path.c_str());
                },
                .maxLength = 16,
            });
            (void)qtyRow;
        }
    } else {
        const int v = selection - 4;
        const std::string name = game_data_vehicle_name(d, v);
        pane.add_section(std::format("{}（ID {}）", name, d.vehicle_id[v]));
        pane.add_text(std::format("{}：{} / {}", i18n::pick("容量", "容量", "Capacity", "積載量"),
                                  d.vehicle_used_capacity[v], d.vehicle_capacity[v]));

        pane.add_section(i18n::pick("装备（显示全部原始偏移，点击任意值可修改）", "裝備（顯示全部原始偏移，點擊任意值可修改）",
                                     "Equipment (all raw offsets shown, click any value to edit)", "装備（全オフセット表示、値をクリックで変更）"));
        pane.add_text(i18n::pick("每行 = 装备槽；+0/+2/... 是字节偏移，值括号内为十六进制。点任意字段改原始 u16，改完点「刷新数据」看游戏内变化。",
                                 "每行 = 裝備槽；+0/+2/... 是位元組偏移，值括號內為十六進位。點任意欄位改原始 u16，改完點「重新整理資料」看遊戲內變化。",
                                 "Each row = one equipment slot; +0/+2/... are byte offsets, hex in parentheses. Click any field to edit its raw u16, then Refresh to see the in-game effect.",
                                 "各行=装備スロット。+0/+2/... はバイトオフセット、括弧内は16進数。任意フィールドをクリックして生u16を変更し、「更新」でゲーム内の変化を確認。"));
        // 已知字段含义（仅作提示，值仍以原始 u16 显示/编辑）
        auto equip_field_hint = [](int word) -> const char* {
            switch (word) {
            case 0: return "ID";
            case 5: return "防御";
            case 6: return "攻击/命中";
            case 7: return "弹/避/载";
            case 9: return "重量x100";
            default: return "";
            }
        };
        for (int s = 0; s < MM3_NATIVE_EQUIP_SLOTS; ++s) {
            const uint16_t itemId = d.vehicle_equip_item_id[v][s];
            const auto* raw = d.vehicle_equip_raw[v][s];
            Rml::String title = itemId == 0
                ? Rml::String(std::format("{}　{}", equipment_slot_label(s),
                                          i18n::pick("（空）", "（空）", "(empty)", "（空き）")))
                : Rml::String(std::format("{}　{}　{} {}　ID", equipment_slot_label(s),
                                          d.vehicle_equip_name[v][s],
                                          i18n::pick("状态", "狀態", "status", "状態"),
                                          d.vehicle_equip_status[v][s]));
            pane.add_text(std::move(title));

            // ROM 基础属性 → 当前实例属性（含星级/改造）对照。
            {
                const auto* raw = d.vehicle_equip_raw[v][s];
                const int kind = d.vehicle_equip_kind[v][s];
                int baseAtk = d.vehicle_equip_base_attack[v][s];
                int baseDef = d.vehicle_equip_base_defense[v][s];
                int baseAmmo = d.vehicle_equip_base_ammo[v][s];
                int baseW = d.vehicle_equip_base_weight[v][s];
                int curAtk = raw[6], curDef = raw[5], curAmmo = d.vehicle_equip_bytes[v][s][8], curW = raw[9];
                std::string cmp;
                // +C 字段：武器=攻击，C装置=命中，引擎=载重(0.01t)
                if (kind == 1 && baseAtk)
                    cmp += std::format("攻击 {}(基础{}) ", curAtk, baseAtk);
                else if (kind == 2)
                    cmp += std::format("载重 {:.2f}t(基础{:.2f}t) ", curAtk / 100.0f, baseAtk / 100.0f);
                else if (kind == 3)
                    cmp += std::format("命中 {} ", curAtk);
                if (baseDef) cmp += std::format("防御 {}(基础{}) ", curDef, baseDef);
                // +E 字段：武器=当前弹，C装置=回避
                if (kind == 1 && baseAmmo)
                    cmp += std::format("弹药 {}(上限{}) ", curAmmo, raw[7]);
                else if (kind == 3)
                    cmp += std::format("回避 {} ", raw[7]);
                if (baseW) cmp += std::format("重量 {:.2f}t(基础{:.2f}t) ", curW / 100.0f, baseW / 100.0f);
                // 状态中文
                const char* statusNames[] = {"正常", "损伤", "破损"};
                int lvl = std::clamp<int>(d.vehicle_equip_status_level[v][s], 0, 2);
                cmp += std::format("状态{} ", statusNames[lvl]);
                // 卖价
                if (d.vehicle_equip_sell_price[v][s] > 0)
                    cmp += std::format("卖价{} ", d.vehicle_equip_sell_price[v][s]);
                // 类型/范围/属性/特性中文标签（导出脚本已随目录生成）
                const char* tags = d.vehicle_equip_tags[v][s];
                if (tags[0]) cmp += std::format("[{}]", tags);
                if (!cmp.empty()) pane.add_text(Rml::String(cmp));
            }

            // 文档已确认的语义字段（字节级），每个可点击编辑。
            {
                const auto* bytes = d.vehicle_equip_bytes[v][s];
                auto addByteField = [panePtr = &pane, v, s](const char* label, int byteOff, int value) {
                    Rml::String key = Rml::String(std::format("{} {}", label, value));
                    panePtr->add_child<StringButton>(StringButton::Props{
                        .key = std::move(key),
                        .getValue = [v, s, byteOff] {
                            const auto& cur = app().native_game_data;
                            return Rml::String(std::to_string(cur.vehicle_equip_bytes[v][s][byteOff]));
                        },
                        .setValue = [v, s, byteOff](Rml::String value) {
                            const auto first = value.find_first_not_of(" \t\r\n");
                            if (first == Rml::String::npos) return;
                            const auto last = value.find_last_not_of(" \t\r\n");
                            value = value.substr(first, last - first + 1);
                            int num = std::atoi(value.c_str());
                            const int realVehicleId = app().native_game_data.vehicle_id[v];
                            const std::string path = std::format("{}:{}:{}", s, byteOff, num);
                            app().emit(MM3_ACT_NATIVE_SET_VEHICLE_BYTE, realVehicleId, path.c_str());
                        },
                        .maxLength = 4,
                    });
                };
                addByteField("星级", 9, bytes[9]);
                addByteField("当前弹", 8, bytes[8]);
                addByteField("改造防", 2, (int8_t)bytes[2]);
                addByteField("改造攻", 3, (int8_t)bytes[3]);
                addByteField("改造弹", 4, (int8_t)bytes[4]);
            }

            // 全部 10 个 u16 字段，每个都可点击编辑（十进制输入，显示 十进制(十六进制)）。
            for (int w = 0; w < 10; ++w) {
                const uint16_t val = raw[w];
                const char* hint = equip_field_hint(w);
                Rml::String key = hint[0]
                    ? Rml::String(std::format("+{:02X} {}({:04X}) {}", w * 2, val, val, hint))
                    : Rml::String(std::format("+{:02X} {}({:04X})", w * 2, val, val));
                pane.add_child<StringButton>(StringButton::Props{
                    .key = std::move(key),
                    .getValue = [v, s, w] {
                        const auto& cur = app().native_game_data;
                        return Rml::String(std::to_string(cur.vehicle_equip_raw[v][s][w]));
                    },
                    .setValue = [v, s, w](Rml::String value) {
                        const auto first = value.find_first_not_of(" \t\r\n");
                        if (first == Rml::String::npos) return;
                        const auto last = value.find_last_not_of(" \t\r\n");
                        value = value.substr(first, last - first + 1);
                        int num = std::atoi(value.c_str());
                        const std::string path = std::format("{}:{}:{}", s, w, num);
                        // 必须用真实车辆ID（d.vehicle_id[v]），v 是列表索引，宿主按车辆ID算地址。
                        const int realVehicleId = app().native_game_data.vehicle_id[v];
                        app().emit(MM3_ACT_NATIVE_SET_VEHICLE_RAW, realVehicleId, path.c_str());
                    },
                    .maxLength = 6,
                });
            }
        }

        pane.add_section(i18n::pick("容量道具（点击 ID 可修改）", "容量道具（點擊 ID 可修改）", "Cargo (click ID to edit)", "積載アイテム（IDをクリックで変更）"));
        const int capacity = std::clamp(d.vehicle_capacity[v], 0, MM3_NATIVE_CARGO_SLOTS);
        if (capacity == 0) {
            pane.add_text(i18n::pick("（无容量格）", "（無容量格）", "(no cargo slots)", "（積載枠なし）"));
        } else {
            for (int c = 0; c < capacity; ++c) {
                const uint16_t itemId = d.vehicle_cargo[v][c];
                Rml::String key = itemId == 0
                    ? Rml::String(std::format("{:>2}　{}", c, i18n::pick("（空）", "（空）", "(empty)", "（空き）")))
                    : Rml::String(std::format("{:>2}　{}　{:.2f}t　ID", c, d.vehicle_cargo_name[v][c],
                                             d.vehicle_cargo_weight[v][c] / 100.0f));
                pane.add_child<StringButton>(StringButton::Props{
                    .key = std::move(key),
                    .getValue = [v, c] {
                        const auto& cur = app().native_game_data;
                        return Rml::String(std::to_string(cur.vehicle_cargo[v][c]));
                    },
                    .setValue = [v, c](Rml::String value) {
                        const auto first = value.find_first_not_of(" \t\r\n");
                        if (first == Rml::String::npos) return;
                        const auto last = value.find_last_not_of(" \t\r\n");
                        value = value.substr(first, last - first + 1);
                        const std::string path = std::format("C:{}:{}", c, value.c_str());
                        const int realVehicleId = app().native_game_data.vehicle_id[v];
                        app().emit(MM3_ACT_NATIVE_SET_VEHICLE_ITEM, realVehicleId, path.c_str());
                    },
                    .maxLength = 5,
                });
            }
        }

        pane.add_section(i18n::pick("炮弹", "砲彈", "Ammo", "砲弾"));
        std::string ammo;
        for (int a = 0; a < MM3_NATIVE_AMMO_SLOTS; ++a) {
            if (d.vehicle_ammo_shell[v][a] == 0) continue;
            if (!ammo.empty()) ammo += "<br/>";
            ammo += std::format("{} {}　× {}", i18n::pick("弹种", "彈種", "shell", "弾種"),
                                d.vehicle_ammo_shell[v][a], d.vehicle_ammo_quantity[v][a]);
        }
        if (ammo.empty()) ammo = i18n::pick("（无）", "（無）", "(none)", "（なし）");
        pane.add_rml(ammo);
    }

    if (pane.root() != nullptr) pane.root()->SetScrollTop(scroll);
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
                        // 不能在这个按钮自己的回调里 clear_content()：会销毁正在派发事件的
                        // 选项按钮（以及它的 lambda 闭包），切到繁中/日文时容易崩溃。
                        // 推迟到 SettingsWindow::update() 下一帧再重建页签。
                        mLanguageRebuildPending = true;
                    }
                });
            }
            pane.add_text(help);
        });
    }

    // Interface Style
    {
        auto help = Rml::String(i18n::pick(
            "切换标题、设置与游戏菜单的界面风格，立即生效并保存到 settings.ini。",
            "切換標題、設定與遊戲選單的介面風格，立即生效並儲存到 settings.ini。",
            "Switch the title, settings and in-game menu appearance. Applied immediately and saved to settings.ini.",
            "タイトル、設定、ゲームメニューの外観を切り替えます。すぐに反映され、settings.ini に保存されます。"));
        auto styleValue = []() { return cfg().ui_style == 2 ? 2 : 1; };
        auto& btn = left.add_select_button({
            .key = i18n::pick("界面风格", "介面風格", "Interface Style", "UIスタイル"),
            .getValue = [styleValue] {
                return styleValue() == 2
                    ? Rml::String(i18n::pick("经典版", "經典版", "Classic", "クラシック"))
                    : Rml::String(i18n::pick("荒原终端", "荒原終端", "Wasteland Terminal", "ウェイストランド端末"));
            },
        });
        left.register_control(btn, right, [help, styleValue](Pane& pane) {
            for (int style : {2, 1}) {
                auto& opt = pane.add_button({
                    .text = style == 2
                        ? Rml::String(i18n::pick("经典版", "經典版", "Classic", "クラシック"))
                        : Rml::String(i18n::pick("荒原终端", "荒原終端", "Wasteland Terminal", "ウェイストランド端末")),
                    .isSelected = [style, styleValue] { return styleValue() == style; },
                });
                opt.on_pressed([style] {
                    play_sound(kSoundClick);
                    if ((cfg().ui_style == 2 ? 2 : 1) != style) {
                        cfg().ui_style = style;
                        commit();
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
        i18n::pick("窗口失焦时暂停", "視窗失焦時暫停", "Pause When Unfocused", "非アクティブ時に一時停止"),
        [](auto& s) -> int32_t& { return s.pause_unfocused; },
        i18n::pick("切换到其他窗口时自动暂停游戏，切回窗口后自动恢复。默认关闭，且联机时强制禁用。",
                   "切換到其他視窗時自動暫停遊戲，切回視窗後自動恢復。預設關閉，且連線時強制停用。",
                   "Automatically pause emulation while the window loses focus. Off by default and forced off during multiplayer.",
                   "ウィンドウが非アクティブになった時に一時停止します。既定オフ、マルチプレイ中は強制無効です。"));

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

void SettingsWindow::build_cheats_tab(Rml::Element* content) {
    auto& left = add_child<Pane>(content, Pane::Type::Controlled);
    auto& right = add_child<Pane>(content, Pane::Type::Uncontrolled);
    mCheatLeftPane = &left;
    mCheatRightPane = &right;

    // 顶部说明:所有开关都只在单人游戏里生效,联机时整体禁用。
    left.add_text(i18n::pick(
        "仅在单人游戏中生效；进入联机模式后金手指会自动关闭并禁用，避免破坏联机平衡。"
        "48 项功能按「战斗辅助 / 探索与遇敌 / 战车与改造 / 商店、道具与角色」四类分组，"
        "其中经验 / 金钱 / 移动速度为多档倍率选择，切换后立即写入 cheat_flags 与 cheat_flags_hi 并通知宿主生效。",
        "僅在單人遊戲中生效；進入連線模式後金手指會自動關閉並停用，避免破壞連線平衡。"
        "48 項功能依「戰鬥輔助 / 探索與遇敵 / 戰車與改造 / 商店、道具與角色」四類分組，"
        "其中經驗 / 金錢 / 移動速度為多檔倍率選擇，切換後立即寫入 cheat_flags 與 cheat_flags_hi 並通知宿主生效。",
        "Single-player only. All cheats are turned off and disabled while playing online. "
        "The 48 features are grouped into Combat, Exploration & Encounters, Tanks & Upgrades, and "
        "Shops/Items/Party; EXP, money and movement speed are multi-step multipliers, and every change is "
        "written to cheat_flags / cheat_flags_hi and applied immediately.",
        "シングルプレイ専用です。オンライン中はすべて自動的にオフ・無効化されます。"
        "48項目は4分類で表示され、経験値・所持金・移動速度は多段倍率で選択できます。"
        "切り替えると即座に cheat_flags / cheat_flags_hi へ書き込まれます。"));

    // 实时状态行:联机中显示「金手指已自动禁用」,单人时显示可用。
    left.add_select_button({
        .key = i18n::pick("金手指状态", "金手指狀態", "Cheat Status", "チート状態"),
        .getValue = [] {
            if (cheats_disabled()) {
                return Rml::String(i18n::pick("当前处于联机模式，金手指已自动禁用",
                                              "目前處於連線模式，金手指已自動停用",
                                              "Online: cheats are disabled automatically",
                                              "オンライン中のためチートは自動的に無効です"));
            }
            return Rml::String(i18n::pick("单人模式 · 金手指可用（48 项功能）",
                                          "單人模式 · 金手指可用（48 項功能）",
                                          "Single player: cheats available (48 features)",
                                          "シングル: チート利用可（48項目）"));
        },
        .submit = false,
    });

    // 四大分类:严格按 bit 升序排列,便于和 cheat_flags / cheat_flags_hi 的位定义一一对应。
    // 其中「经验 / 金钱 / 移动速度」三项为多档倍率选择控件,紧随所属分类之后。
    add_cheat_section(left, right,
                      i18n::pick("① 战斗辅助（bit 0 - 9、50）", "① 戰鬥輔助（bit 0 - 9、50）",
                                 "1) Combat (bits 0-9, 50)", "① 戦闘補助（bit 0-9・50）"),
                      kCheatCombat);

    // 战斗辅助下的两个多档倍率(复用 cheat_flags_hi bit10..bit12 / bit13..bit15)。
    cheat_select_row(
        left, right, "战斗结算经验倍率", kCheatExpRateLabels,
        std::size(kCheatExpRateLabels), cheat_exp_rate, set_cheat_exp_rate,
        "战斗结算获得的经验值按所选倍率放大（最高 128×），即时生效，无需重启游戏。");
    cheat_select_row(
        left, right, "战斗结算金钱倍率", kCheatMoneyRateLabels,
        std::size(kCheatMoneyRateLabels), cheat_money_rate, set_cheat_money_rate,
        "战斗结算获得的金钱按所选倍率放大（最高 100×），即时生效，无需重启游戏。");

    add_cheat_section(left, right,
                      i18n::pick("② 探索与遇敌（bit 11 - 18、41）", "② 探索與遇敵（bit 11 - 18、41）",
                                 "2) Exploration & Encounters (bits 11-18, 41)",
                                 "② 探索・エンカウント（bit 11-18・41）"),
                      kCheatExplore);

    // 探索与遇敌下的多档移动速度(复用 cheat_flags_hi bit16..bit17)。
    cheat_select_row(
        left, right, "移动速度倍率", kCheatMoveRateLabels, std::size(kCheatMoveRateLabels),
        cheat_move_rate, set_cheat_move_rate,
        "大世界步行与战车行驶速度按所选倍率提升（最高 2.5×），即时生效；高速移动时请留意狭窄地形。");
    add_cheat_section(left, right,
                      i18n::pick("③ 战车与改造（bit 19 - 26）", "③ 戰車與改造（bit 19 - 26）",
                                 "3) Tanks & Upgrades (bits 19-26)", "③ 戦車・改造（bit 19-26）"),
                      kCheatTank);
    add_cheat_section(left, right,
                      i18n::pick("④ 商店、道具与角色（bit 27 - 40、51 - 54）",
                                 "④ 商店、道具與角色（bit 27 - 40、51 - 54）",
                                 "4) Shops, Items & Party (bits 27-40, 51-54)",
                                 "④ ショップ・アイテム・仲間（bit 27-40・51-54）"),
                      kCheatShop);

    // 快捷操作:仅一键关闭原生金手指(低 32 位与高 32 位同时清零,含多档倍率位字段),
    // 不会改动下面「⑤ 自定义金手指」的文件与分组开关。
    auto& resetBtn = left.add_button(i18n::pick(
        "关闭全部原生金手指", "關閉全部原生金手指", "Turn All Native Cheats Off", "ネイティブチートをすべてオフ"));
    resetBtn.on_pressed([] {
        play_sound(kSoundClick);
        cfg().cheat_flags = 0;
        cfg().cheat_flags_hi = 0;
        app().emit(MM3_ACT_SETTINGS_CHANGED);
        // 各开关在下一帧由 update() 自动回读最新位掩码,多档倍率也会回显「关闭 (1×)」。
    });

    // ⑤ 自定义金手指：文件驱动（data/cheats/custom.txt），一个 [标题] 加后面多行代码为一组。
    // 保存后宿主会把正文同步过来，这里按组分列并给出每组开关。
    left.add_section(i18n::pick("⑤ 自定义金手指", "⑤ 自訂金手指", "5) Custom Cheats", "⑤ カスタムチート"));
    left.add_select_button({
        .key = i18n::pick("自定义金手指状态", "自訂金手指狀態", "Custom Cheat Status", "カスタムチート状態"),
        .getValue = [] {
            if (app().custom_cheats_status.empty()) {
                return Rml::String(i18n::pick("尚未加载", "尚未載入", "Not loaded", "未読み込み"));
            }
            return Rml::String(app().custom_cheats_status);
        },
        .submit = false,
    });
    auto& editCheatsBtn = left.add_button(
        i18n::pick("编辑自定义金手指", "編輯自訂金手指", "Edit Custom Cheats", "カスタムチートを編集"));
    editCheatsBtn.on_pressed([] {
        play_sound(kSoundClick);
#if defined(__ANDROID__) || defined(MM3_UI_ANDROID)
        app().emit(MM3_ACT_CUSTOM_CHEATS_OPEN);
#else
        show_custom_cheats_editor();
#endif
    });
    auto& openCheatsBtn = left.add_button(
        i18n::pick("用系统编辑器打开 custom.txt", "用系統編輯器開啟 custom.txt",
                   "Open custom.txt in system editor", "custom.txt を既定のエディタで開く"));
    openCheatsBtn.on_pressed([] {
        play_sound(kSoundClick);
        app().emit(MM3_ACT_CUSTOM_CHEATS_OPEN);
    });
    auto& reloadCheatsBtn = left.add_button(
        i18n::pick("重新加载自定义金手指", "重新載入自訂金手指",
                   "Reload Custom Cheats", "カスタムチートを再読み込み"));
    reloadCheatsBtn.on_pressed([] {
        play_sound(kSoundClick);
        app().emit(MM3_ACT_CUSTOM_CHEATS_RELOAD);
    });

    const std::vector<CustomCheatGroupView> customGroups = parse_custom_cheat_groups(app().custom_cheats_text);
    mCustomCheatTitles.clear();
    mCustomCheatEnabled.clear();
    mCustomCheatTitles.reserve(customGroups.size());
    mCustomCheatEnabled.reserve(customGroups.size());
    for (const auto& group : customGroups) {
        mCustomCheatTitles.push_back(group.title);
        mCustomCheatEnabled.push_back(group.enabled ? 1 : 0);
    }

    if (customGroups.empty()) {
        left.add_text(i18n::pick(
            "还没有保存的自定义金手指。点击“编辑自定义金手指”，用 [标题] 开始一组，后面的多行代码都属于该组。",
            "還沒有儲存的自訂金手指。點擊「編輯自訂金手指」，用 [標題] 開始一組，後面的多行程式碼都屬於該組。",
            "No custom cheats saved yet. Click \"Edit Custom Cheats\", start a group with [Title], and the following code lines belong to that group.",
            "保存されたカスタムチートはまだありません。「カスタムチートを編集」を押し、[タイトル] でグループを開始すると、後続のコード行がそのグループに属します。"));
    } else {
        for (std::size_t i = 0; i < customGroups.size(); ++i) {
            auto& row = left.add_child<BoolButton>(BoolButton::Props{
                .key = Rml::String(mCustomCheatTitles[i]),
                .getValue = [this, i] {
                    return i < mCustomCheatEnabled.size() && mCustomCheatEnabled[i] != 0;
                },
                .setValue = [this, i](bool newValue) {
                    if (i >= mCustomCheatTitles.size()) {
                        return;
                    }
                    if (i < mCustomCheatEnabled.size()) {
                        mCustomCheatEnabled[i] = newValue ? 1 : 0;
                    }
                    app().emit(MM3_ACT_CUSTOM_CHEATS_TOGGLE,
                               static_cast<int32_t>(i) * 2 + (newValue ? 1 : 0),
                               mCustomCheatTitles[i].c_str());
                },
                .isDisabled = [] { return cheats_disabled(); },
                .isModified = [] { return false; },
            });
            Rml::String help = i18n::pick("自定义金手指：", "自訂金手指：", "Custom cheat: ", "カスタムチート：");
            help += mCustomCheatTitles[i];
            help += i18n::pick(
                "。按确认切换整组启用状态；联机时整组会被跳过。",
                "。按確認切換整組啟用狀態；連線時整組會被略過。",
                ". Press Confirm to toggle the whole group; all groups are skipped while online.",
                "。決定でグループ全体の有効/無効を切り替えます。オンライン中はスキップされます。");
            auto onFocus = [&right, help](Rml::Event&) { show_help(right, help); };
            row.listen(Rml::EventId::Focus, onFocus);
            row.listen(Rml::EventId::Mouseover, onFocus);
        }
    }

    // 快捷操作:一键关闭全部自定义金手指分组(写回 off 标记并重载),不触碰原生金手指。
    auto& resetCustomBtn = left.add_button(i18n::pick(
        "关闭全部自定义金手指", "關閉全部自訂金手指", "Turn All Custom Cheats Off", "カスタムチートをすべてオフ"));
    resetCustomBtn.on_pressed([] {
        play_sound(kSoundClick);
        app().emit(MM3_ACT_CUSTOM_CHEATS_DISABLE_ALL);
    });

    mCheatWanState = app().telemetry.wan_active;
    mCustomCheatsRevision = app().custom_cheats_revision;
    show_help(right, cheats_help_text());
}

}  // namespace ui
