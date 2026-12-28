#include "controls_window.hpp"

#include "app.hpp"
#include "modal.hpp"
#include "pane.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"

#include <SDL3/SDL_gamepad.h>
#include <SDL3/SDL_keyboard.h>
#include <SDL3/SDL_timer.h>

namespace ui {
namespace {

constexpr Uint64 kCaptureTimeoutMs = 8000;
constexpr int kAxisCaptureThreshold = 22000;

void commit() {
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

const char* action_name(::input::Action a) {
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
    default: return "";
    }
}

}  // namespace

ControlsWindow::ControlsWindow() {
    add_tab(i18n::pick("按键设置", "按鍵設定", "Controls", "操作設定"),
            [this](Rml::Element* content) { build_tab(content); });
}

ControlsWindow::~ControlsWindow() {
    cancel_capture();
}

void ControlsWindow::build_tab(Rml::Element* content) {
    cancel_capture();
    auto& left = add_child<Pane>(content, Pane::Type::Controlled);
    auto& right = add_child<Pane>(content, Pane::Type::Uncontrolled);
    mRightPane = &right;

    left.register_control(
        left.add_group_button({.text = i18n::pick("键盘映射", "鍵盤映射", "Keyboard", "キーボード")}),
        right,
        [this](Pane& p) {
            mPage = Page::Keyboard;
            render_page(p, Page::Keyboard);
        });

    left.register_control(
        left.add_group_button({.text = i18n::pick("手柄映射", "手把映射", "Gamepad", "ゲームパッド")}),
        right,
        [this](Pane& p) {
            mPage = Page::Gamepad;
            render_page(p, Page::Gamepad);
        });

    left.register_control(
        left.add_select_button({
            .key = i18n::pick("当前手柄", "目前手把", "Device", "デバイス"),
            .getValue = [] { return gamepad_name(); },
            .submit = false,
        }),
        right,
        [](Pane& p) {
            p.add_text(i18n::pick("连接任何 SDL3 兼容手柄即可自动识别映射。",
                                  "連接任何 SDL3 相容手把即可自動識別映射。",
                                  "Plug in any SDL3-supported controller for automatic detection.",
                                  "SDL3対応コントローラーを接続すると自動認識されます。"));
        });

    auto& resetBtn = left.add_button(i18n::pick("恢复默认按键", "恢復預設按鍵", "Reset to Defaults", "デフォルトに戻す"));
    resetBtn.on_pressed([this] {
        play_sound(kSoundClick);
        app().bindingsData = ::input::Bindings::defaults();
        commit();
        if (mRightPane) {
            render_page(*mRightPane, mPage);
        }
        push_toast({"info", i18n::pick("按键重置", "按鍵重置", "Controls", "操作設定"),
                    i18n::pick("已恢复默认键位 (WSAD / KJUI / QE / 1 2)。",
                               "已恢復預設鍵位 (WSAD / KJUI / QE / 1 2)。",
                               "Default bindings restored (WSAD / KJUI / QE / 1 2).",
                               "デフォルトキー設定を復元しました。"),
                    std::chrono::milliseconds(1800)});
    });
}

void ControlsWindow::render_page(Pane& pane, Page page) {
    pane.clear();
    pane.add_section(i18n::pick("NDS 手柄按键", "NDS 手把按鍵", "DS Buttons", "DSボタン"));

    auto add_binding_row = [&](::input::Action act) {
        const Rml::String lbl = action_name(act);
        auto& row = pane.add_select_button({
            .key = lbl,
            .getValue = [this, page, act] {
                if (mCapture && mCapture->page == page && mCapture->action == act) {
                    return Rml::String(i18n::pick("请按键...", "請按鍵...", "Press input...", "入力待ち..."));
                }
                if (page == Page::Keyboard) {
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

    pane.add_text(i18n::pick("点击条目后按下新按键；Esc 取消，Delete/Backspace 清除。",
                             "點擊項目後按下新按鍵；Esc 取消，Delete/Backspace 清除。",
                             "Click any binding then press a key or button. Esc cancels; Delete clears.",
                             "項目を選択してキー/ボタンを押して設定。Escでキャンセル、Deleteで解除。"));
}

void ControlsWindow::begin_capture(Page page, ::input::Action action, const Rml::String&) {
    mCapture = CaptureState{page, action, SDL_GetTicks() + kCaptureTimeoutMs};
    ui::set_event_capture([this](const SDL_Event& ev) { return handle_capture_event(ev); });
}

void ControlsWindow::cancel_capture() {
    if (mCapture) {
        mCapture.reset();
        ui::set_event_capture({});
    }
}

bool ControlsWindow::handle_capture_event(const SDL_Event& event) {
    if (!mCapture) return false;

    if (event.type == SDL_EVENT_KEY_DOWN) {
        if (event.key.repeat) return true;
        if (event.key.scancode == SDL_SCANCODE_ESCAPE) {
            play_sound(kSoundWindowClose);
            cancel_capture();
            return true;
        }
        if (event.key.scancode == SDL_SCANCODE_DELETE || event.key.scancode == SDL_SCANCODE_BACKSPACE) {
            if (mCapture->page == Page::Keyboard) {
                ::input::bind_key(app().bindingsData, mCapture->action, SDL_SCANCODE_UNKNOWN);
            } else {
                ::input::bind_pad(app().bindingsData, mCapture->action, {});
            }
            play_sound(kSoundBindingChanged);
            commit();
            cancel_capture();
            return true;
        }
        if (mCapture->page == Page::Keyboard) {
            ::input::bind_key(app().bindingsData, mCapture->action, event.key.scancode);
            play_sound(kSoundBindingChanged);
            commit();
            cancel_capture();
            return true;
        }
        return true;
    }

    if (mCapture->page == Page::Gamepad) {
        if (event.type == SDL_EVENT_GAMEPAD_BUTTON_DOWN) {
            ::input::bind_pad(app().bindingsData, mCapture->action,
                              ::input::PadInput::button(SDL_GamepadButton(event.gbutton.button)));
            play_sound(kSoundBindingChanged);
            commit();
            cancel_capture();
            return true;
        }
        if (event.type == SDL_EVENT_GAMEPAD_AXIS_MOTION) {
            const int v = event.gaxis.value;
            if (v >= kAxisCaptureThreshold || v <= -kAxisCaptureThreshold) {
                ::input::bind_pad(app().bindingsData, mCapture->action,
                                  ::input::PadInput::axis(SDL_GamepadAxis(event.gaxis.axis), v > 0));
                play_sound(kSoundBindingChanged);
                commit();
                cancel_capture();
                return true;
            }
        }
    }
    return false;
}

void ControlsWindow::update() {
    if (mCapture && SDL_GetTicks() >= mCapture->deadlineMs) {
        cancel_capture();
    }
    Window::update();
}

bool ControlsWindow::consume_close_request() {
    if (mCapture) {
        cancel_capture();
        return true;
    }
    return Window::consume_close_request();
}

}  // namespace ui
