#include "save_slots_window.hpp"

#include "app.hpp"
#include "button.hpp"
#include "component.hpp"
#include "modal.hpp"
#include "pane.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"

#include <ctime>
#include <memory>
#include <string>
#include <utility>

namespace ui {
namespace {

bool sDeleteConfirmOpen = false;

std::string fixed_string(const char* data, std::size_t capacity) {
    std::size_t length = 0;
    while (length < capacity && data[length] != '\0') {
        ++length;
    }
    return std::string(data, length);
}

std::string format_time(int64_t unixSeconds) {
    std::time_t time = static_cast<std::time_t>(unixSeconds);
    std::tm local{};
#if defined(_WIN32)
    if (localtime_s(&local, &time) != 0) {
        return {};
    }
#else
    if (localtime_r(&time, &local) == nullptr) {
        return {};
    }
#endif
    char buffer[32]{};
    if (std::strftime(buffer, sizeof(buffer), "%Y-%m-%d %H:%M:%S", &local) == 0) {
        return {};
    }
    return buffer;
}

std::string key_name(::input::Action action) {
    if (app().bindings == nullptr) {
        return {};
    }
    return ::input::key_label(app().bindings->key[int(action)]);
}

Rml::Element* make_div(Rml::Element* parent, const char* className = nullptr) {
    auto* document = parent->GetOwnerDocument();
    auto element = document->CreateElement("div");
    if (className != nullptr && *className != '\0') {
        element->SetClass(className, true);
    }
    return parent->AppendChild(std::move(element));
}

void request_delete_slot_confirm(int slot) {
    if (sDeleteConfirmOpen) {
        return;
    }

    sDeleteConfirmOpen = true;
    const auto dismiss = [](Modal& modal) {
        sDeleteConfirmOpen = false;
        modal.pop();
    };

    const Rml::String slotText = std::to_string(slot);
    Rml::String body = i18n::pick("确定删除槽位 ", "確定刪除槽位 ", "Delete save state in slot ", "スロット ");
    body += slotText;
    body += i18n::pick(" 的即时存档吗？\n删除后无法恢复。", " 的即時存檔嗎？\n刪除後無法恢復。",
                       "?\nThis cannot be undone.", " のステートを削除しますか？\n削除すると元に戻せません。");
    push_document(std::make_unique<Modal>(Modal::Props{
        .title = i18n::pick("删除即时存档", "刪除即時存檔", "Delete Save State", "ステートを削除"),
        .bodyText = body,
        .actions = {
            ModalAction{
                .label = i18n::pick("取消", "取消", "Cancel", "キャンセル"),
                .onPressed = [dismiss](Modal& modal) {
                    play_sound(kSoundWindowClose);
                    dismiss(modal);
                },
            },
            ModalAction{
                .label = i18n::pick("删除", "刪除", "Delete", "削除"),
                .onPressed = [dismiss, slot](Modal& modal) {
                    play_sound(kSoundClick);
                    dismiss(modal);
                    app().emit(MM3_ACT_DELETE_SLOT, static_cast<int32_t>(slot));
                },
            },
        },
        .onDismiss = dismiss,
        .variant = "danger",
        .icon = "delete",
    }));
}

class SlotCard final : public Component {
public:
    SlotCard(Rml::Element* parent, int slot, const Mm3SaveSlotInfo& info, bool isCurrent)
        : Component(make_div(parent, "save-slot-card")) {
        const bool exists = info.exists != 0;
        if (!exists) {
            mRoot->SetClass("empty", true);
        }
        if (isCurrent) {
            mRoot->SetClass("current", true);
        }

        auto* left = make_div(mRoot, "save-slot-left");
        auto* infoColumn = make_div(left, "save-slot-info");

        auto* title = make_div(infoColumn, "save-slot-title");
        Rml::String titleText = i18n::pick("槽位 ", "槽位 ", "Slot ", "スロット ");
        titleText += std::to_string(slot);
        append_text(title, titleText);

        auto* time = make_div(infoColumn, "save-slot-time");
        if (exists) {
            const std::string formatted = format_time(info.saved_at_unix);
            Rml::String timeText = i18n::pick("保存时间：", "儲存時間：", "Saved: ", "保存日時：");
            timeText += formatted.empty() ? std::string("--") : formatted;
            append_text(time, timeText);
        } else {
            append_text(time, i18n::pick("未保存", "未儲存", "Empty", "未保存"));
        }

        auto* selectHint = make_div(infoColumn, "save-slot-select-hint");
        append_text(selectHint, isCurrent ? i18n::pick("当前槽位", "目前槽位", "Current slot", "現在のスロット")
                                          : i18n::pick("点击设为当前槽位", "點擊設為目前槽位",
                                                       "Click to make current", "クリックで現在のスロットに設定"));

        auto* shot = make_div(left, "save-slot-shot");
        const std::string screenshot = fixed_string(info.screenshot_path, sizeof(info.screenshot_path));
        if (exists && !screenshot.empty()) {
            auto image = mRoot->GetOwnerDocument()->CreateElement("img");
            image->SetClass("save-slot-shot-image", true);
            image->SetAttribute("src", screenshot);
            shot->AppendChild(std::move(image));
        } else {
            auto* placeholder = make_div(shot, "save-slot-shot-empty");
            append_text(placeholder, exists ? i18n::pick("暂无截图", "暫無截圖", "No screenshot", "スクリーンショットなし")
                                            : i18n::pick("空槽位", "空槽位", "Empty", "空き"));
        }

        if (!isCurrent) {
            left->SetClass("selectable", true);
            listen(left, Rml::EventId::Click, [slot](Rml::Event& event) {
                play_sound(kSoundClick);
                app().emit(MM3_ACT_SET_SLOT, slot);
                event.StopPropagation();
            });
        }

        auto* actions = make_div(mRoot, "save-slot-actions");
        add_action(actions, i18n::pick("保存", "儲存", "Save", "保存"), MM3_ACT_SAVE_SLOT, slot, false);
        if (exists) {
            add_action(actions, i18n::pick("读取", "讀取", "Load", "読み込み"), MM3_ACT_LOAD_SLOT, slot, false);
            add_action(actions, i18n::pick("删除", "刪除", "Delete", "削除"), MM3_ACT_DELETE_SLOT, slot, true);
        }

        // 支持手柄/键盘左右切换槽位内的「保存 / 读取 / 删除」按钮。
        listen(mRoot, Rml::EventId::Keydown, [this](Rml::Event& event) {
            const auto cmd = map_nav_event(event);
            if (cmd != NavCommand::Left && cmd != NavCommand::Right) {
                return;
            }
            if (mButtons.empty()) {
                return;
            }
            auto* target = event.GetTargetElement();
            int current = -1;
            for (int i = 0; i < static_cast<int>(mButtons.size()); ++i) {
                if (mButtons[i]->contains(target)) {
                    current = i;
                    break;
                }
            }
            if (current < 0) {
                return;
            }
            const int dir = cmd == NavCommand::Right ? 1 : -1;
            const int next = current + dir;
            if (next >= 0 && next < static_cast<int>(mButtons.size()) && mButtons[next]->focus()) {
                play_sound(kSoundItemFocus);
                event.StopPropagation();
            }
        });
    }

    bool focus() override {
        for (auto* button : mButtons) {
            if (button->focus()) {
                return true;
            }
        }
        return false;
    }

    bool focus_from(NavCommand) override {
        return focus();
    }

private:
    void add_action(Rml::Element* parent, const Rml::String& text, Mm3Action action, int slot, bool danger) {
        auto button = std::make_unique<Button>(parent, Button::Props{text});
        button->root()->SetClass("save-slot-action", true);
        if (danger) {
            button->root()->SetClass("danger", true);
        }
        button->on_pressed([action, slot] {
            play_sound(kSoundClick);
            if (action == MM3_ACT_DELETE_SLOT) {
                request_delete_slot_confirm(slot);
            } else {
                app().emit(action, slot);
            }
        });
        mButtons.push_back(button.get());
        mChildren.emplace_back(std::move(button));
    }

    std::vector<Button*> mButtons;
};

}  // namespace

SaveSlotsWindow::SaveSlotsWindow() : Window(Window::Props{.tabBar = false}) {
    set_content([this](Rml::Element* content) { build_content(content); });
}

uint64_t SaveSlotsWindow::current_signature() const {
    uint64_t hash = 1469598103934665603ULL;
    auto mix = [&hash](uint64_t value) {
        hash ^= value;
        hash *= 1099511628211ULL;
    };

    mix(static_cast<uint32_t>(app().save_slots_revision));
    mix(static_cast<uint32_t>(app().save_current_slot));
    mix(static_cast<uint32_t>(app().settings.language));
    const auto* bindings = app().bindings;
    if (bindings != nullptr) {
        mix(static_cast<uint32_t>(bindings->key[int(::input::Action::SlotSave)]));
        mix(static_cast<uint32_t>(bindings->key[int(::input::Action::SlotLoad)]));
        mix(static_cast<uint32_t>(bindings->key[int(::input::Action::SlotPrev)]));
        mix(static_cast<uint32_t>(bindings->key[int(::input::Action::SlotNext)]));
    } else {
        mix(0);
    }
    return hash;
}

void SaveSlotsWindow::update() {
    const uint64_t signature = current_signature();
    if (signature != mSignature) {
        const float scrollTop = mLeftPane != nullptr ? mLeftPane->root()->GetScrollTop() : 0.0f;
        mSignature = signature;
        rebuild_content();
        mPendingScrollTop = scrollTop;
    }

    Window::update();

    if (mPendingScrollTop >= 0.0f && mLeftPane != nullptr) {
        mLeftPane->root()->SetScrollTop(mPendingScrollTop);
        mPendingScrollTop = -1.0f;
    }
}

void SaveSlotsWindow::build_content(Rml::Element* content) {
    auto& left = add_child<Pane>(content, Pane::Type::Controlled);
    auto& right = add_child<Pane>(content, Pane::Type::Uncontrolled);
    mLeftPane = &left;

    left.add_section(i18n::pick("即时存档槽位", "即時存檔槽位", "Save State Slots", "セーブステート"));

    for (int slot = 1; slot <= kSaveSlotCount; ++slot) {
        const int index = slot - 1;
        Mm3SaveSlotInfo info{};
        if (index < app().save_slots_count) {
            info = app().save_slots[index];
        }
        left.add_child<SlotCard>(slot, info, slot == app().save_current_slot);
    }

    right.add_section(i18n::pick("快捷键", "快捷鍵", "Hotkeys", "ホットキー"));

    const std::string saveKey = key_name(::input::Action::SlotSave);
    const std::string loadKey = key_name(::input::Action::SlotLoad);
    const std::string prevKey = key_name(::input::Action::SlotPrev);
    const std::string nextKey = key_name(::input::Action::SlotNext);
    auto show_key = [](const std::string& key) {
        return key.empty() ? std::string("--") : key;
    };

    Rml::String currentText = i18n::pick("当前槽位：", "目前槽位：", "Current slot: ", "現在のスロット：");
    currentText += std::to_string(app().save_current_slot);
    currentText += " / ";
    currentText += std::to_string(kSaveSlotCount);
    right.add_text(currentText);
    right.add_text(show_key(saveKey) + "  " + i18n::pick("保存当前槽位", "儲存目前槽位", "Save current slot", "現在のスロットを保存"));
    right.add_text(show_key(loadKey) + "  " + i18n::pick("读取当前槽位", "讀取目前槽位", "Load current slot", "現在のスロットを読み込む"));
    right.add_text(show_key(prevKey) + " / " + show_key(nextKey) + "  " +
                   i18n::pick("切换槽位", "切換槽位", "Switch slot", "スロット切替"));

    Rml::String useText = i18n::pick("关闭菜单后按 ", "關閉選單後按 ", "Close the menu, then press ", "メニューを閉じて ");
    useText += show_key(saveKey) + " / " + show_key(loadKey);
    useText += i18n::pick(" 使用当前槽位。", " 使用目前槽位。", " to use the current slot.", " で現在のスロットを使用。");
    right.add_text(useText);
    right.add_text(i18n::pick("战斗中、对话中均可存档；读档立即恢复。", "戰鬥中、對話中皆可存檔；讀檔立即恢復。",
                              "Save in battle or dialogue; loading restores immediately.",
                              "戦闘中・会話中でも保存可能。読み込みは即座に復元されます。"));
}

}  // namespace ui
