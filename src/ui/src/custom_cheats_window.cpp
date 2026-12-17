#include "custom_cheats_window.hpp"

#include "app.hpp"
#include "button.hpp"
#include "host.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"
#include "window.hpp"

#include <RmlUi/Core.h>
#include <RmlUi/Core/Elements/ElementFormControlTextArea.h>

#include <memory>
#include <utility>
#include <vector>

namespace ui {
namespace {

bool sEditorOpen = false;

// 菜单内的自定义金手指文本编辑器:复用 modal 外壳，中间是可滚动的多行 textarea。
// 保存时把整段文本通过 MM3_ACT_CUSTOM_CHEATS_SAVE 交给宿主落盘并立即重载生效。
class CustomCheatsEditorDocument final : public WindowSmall {
public:
    CustomCheatsEditorDocument() : WindowSmall("modal") {
        if (mDialog == nullptr || mDocument == nullptr) {
            return;
        }

        auto* header = append(mDialog, "modal-header");
        append_text(append(header, "modal-title"),
            i18n::pick("编辑自定义金手指", "編輯自訂金手指", "Edit Custom Cheats", "カスタムチート編集"));

        auto* body = append(mDialog, "modal-body");
        body->SetInnerRML(i18n::pick(
            "每行一条：<b>地址:值[:宽度]</b>（十六进制，宽度 1/2/4）或 <b>Action Replay 码</b>（XXXXXXXX YYYYYYYY）。"
            "用 [标题] 开始一组，后面的多行代码都属于该组；行首 off 可停用单条或整组。"
            "保存后立即生效并回到列表页，可以在列表中逐组开关；联机时自动跳过。",
            "每行一條：<b>位址:值[:寬度]</b>（十六進位，寬度 1/2/4）或 <b>Action Replay 碼</b>（XXXXXXXX YYYYYYYY）。"
            "用 [標題] 開始一組，後面的多行程式碼都屬於該組；行首 off 可停用單條或整組。"
            "儲存後立即生效並回到列表頁，可以在列表中逐組開關；連線時自動跳過。",
            "One entry per line: <b>address:value[:width]</b> (hex, width 1/2/4) or an <b>Action Replay code</b> "
            "(XXXXXXXX YYYYYYYY). Start a group with [Title]; all following code lines belong to that group until the next "
            "title. Prefix a line or group with off to disable it. Saving applies immediately and returns to the list, "
            "where every group can be toggled on or off; everything is skipped while online.",
            "1 行に 1 項目：<b>アドレス:値[:幅]</b>（16 進、幅 1/2/4）または <b>Action Replay コード</b>（XXXXXXXX YYYYYYYY）。"
            "[タイトル] でグループを開始すると、次のタイトルまでのコード行がそのグループに属します。"
            "行頭に off を付けるとその行またはグループを無効にできます。保存後すぐに反映されて一覧へ戻り、"
            "グループごとに有効/無効を切り替えられます。オンライン中は自動でスキップされます。"));

        auto* content = append(mDialog, "modal-content");
        content->SetClass("active", true);

        auto elem = mDocument->CreateElement("textarea");
        elem->SetAttribute("id", "custom-cheats-editor");
        elem->SetAttribute("rows", "14");
        elem->SetAttribute("spellcheck", "false");
        mTextArea = rmlui_dynamic_cast<Rml::ElementFormControlTextArea*>(elem.get());
        if (mTextArea != nullptr) {
            mTextArea->SetMaxLength(65535);
            mTextArea->SetValue(app().custom_cheats_text);
            mTextArea->SetProperty("width", "100%");
            mTextArea->SetProperty("height", "260dp");
            mTextArea->SetProperty("min-height", "140dp");
            mTextArea->SetProperty("padding", "8dp 10dp");
            mTextArea->SetProperty("border-radius", "4dp");
            mTextArea->SetProperty("border-width", "1dp");
            mTextArea->SetProperty("border-color", "#88A870");
            mTextArea->SetProperty("background-color", "rgba(12, 18, 22, 90%)");
            mTextArea->SetProperty("color", "#FFFDF4");
            mTextArea->SetProperty("font-size", "16dp");
            mTextArea->SetProperty("overflow", "auto");
        }
        content->AppendChild(std::move(elem));

        if (mTextArea != nullptr) {
            listen(mTextArea, Rml::EventId::Keydown, [this](Rml::Event& event) {
                const auto key = static_cast<Rml::Input::KeyIdentifier>(
                    event.GetParameter<int>("key_identifier", Rml::Input::KI_UNKNOWN));
                if (key == Rml::Input::KI_ESCAPE) {
                    event.StopPropagation();
                    cancel();
                } else if (key == Rml::Input::KI_S && event.GetParameter("ctrl_key", 0)) {
                    event.StopPropagation();
                    save();
                }
            });
            listen(mTextArea, Rml::EventId::Click, [](Rml::Event& event) {
                event.StopPropagation();
            });
        }

        auto* actions = append(mDialog, "modal-actions");
        auto saveBtn = std::make_unique<ControlledButton>(actions, ControlledButton::Props{
            .text = i18n::pick("保存并生效", "儲存並生效", "Save & Apply", "保存して反映"),
            .isSelected = {},
            .isDisabled = {},
        });
        saveBtn->root()->SetClass("modal-btn", true);
        saveBtn->on_pressed([this] { save(); });
        mButtons.push_back(std::move(saveBtn));

        auto cancelBtn = std::make_unique<ControlledButton>(actions, ControlledButton::Props{
            .text = i18n::pick("取消", "取消", "Cancel", "キャンセル"),
            .isSelected = {},
            .isDisabled = {},
        });
        cancelBtn->root()->SetClass("modal-btn", true);
        cancelBtn->on_pressed([this] { cancel(); });
        mButtons.push_back(std::move(cancelBtn));
    }

    ~CustomCheatsEditorDocument() override {
        sEditorOpen = false;
    }

    void update() override {
        if (mTextArea != nullptr && mFocusCountdown > 0) {
            --mFocusCountdown;
            if (mFocusCountdown == 0) {
                host::set_input_type(host::InputType::Text);
                if (mTextArea->Focus(true)) {
                    // 光标放到末尾而不是全选:打开编辑器后直接输入不会误覆盖整份文件。
                    const int end = static_cast<int>(
                        Rml::StringUtilities::LengthUTF8(mTextArea->GetValue()));
                    mTextArea->SetSelectionRange(end, end);
                }
            }
        }

        for (const auto& button : mButtons) {
            button->update();
        }
        WindowSmall::update();
    }

protected:
    bool handle_nav_command(Rml::Event& event, NavCommand cmd) override {
        if (cmd == NavCommand::Cancel || cmd == NavCommand::Menu) {
            cancel();
            return true;
        }
        return WindowSmall::handle_nav_command(event, cmd);
    }

private:
    void save() {
        if (mDone) {
            return;
        }

        mDone = true;
        if (mTextArea == nullptr) {
            cancel();
            return;
        }

        app().custom_cheats_text = mTextArea->GetValue();
        play_sound(kSoundClick);
        app().emit(MM3_ACT_CUSTOM_CHEATS_SAVE, 0, app().custom_cheats_text.c_str());
        sEditorOpen = false;
        pop();
    }

    void cancel() {
        if (mDone) {
            return;
        }

        mDone = true;
        play_sound(kSoundWindowClose);
        sEditorOpen = false;
        pop();
    }

    Rml::ElementFormControlTextArea* mTextArea = nullptr;
    // 等一帧完成布局后再聚焦输入框,保证移动端软键盘能拿到正确的光标矩形。
    int mFocusCountdown = 2;
    bool mDone = false;
    std::vector<std::unique_ptr<ControlledButton>> mButtons;
};

}  // namespace

void show_custom_cheats_editor() {
    if (sEditorOpen) {
        return;
    }

    sEditorOpen = true;
    play_sound(kSoundWindowOpen);
    push_document(std::make_unique<CustomCheatsEditorDocument>(), true);
}

}  // namespace ui
