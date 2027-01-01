#include "save_slots_window.hpp"

#include "app.hpp"
#include "bool_button.hpp"
#include "button.hpp"
#include "component.hpp"
#include "modal.hpp"
#include "pane.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"

#include <ctime>
#include <functional>
#include <memory>
#include <string>
#include <utility>

namespace ui {
namespace {

bool sDeleteConfirmOpen = false;
bool sGuideOpen = false;
bool sGuideShownThisSession = false;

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

bool has_any_save_slot() {
    const int count = app().save_slots_count < kSaveSlotCount ? app().save_slots_count : kSaveSlotCount;
    for (int i = 0; i < count; ++i) {
        if (app().save_slots[i].exists != 0) {
            return true;
        }
    }
    return false;
}

void show_savestate_guide_modal() {
    if (sGuideOpen) {
        return;
    }
    sGuideOpen = true;
    const auto dismiss = [](Modal& modal) {
        sGuideOpen = false;
        modal.pop();
    };

    const Rml::String title = i18n::pick(
        "即时存档新手引导",
        "即時存檔新手引導",
        "Save State Guide",
        "ステートセーブ案内");
    const Rml::String body = i18n::pick(
        "本项目提供两种存档模式，可在界面左上角随时切换：\n\n"
        "1. 半即时存档（默认推荐 · 安全模式）\n"
        "   要求在大世界中且未打开任何界面、可自由移动时才能保存。\n"
        "   优点：读取不易卡死或崩溃，更适合跨版本保留。\n\n"
        "2. 即时存档（自由模式）\n"
        "   直接保存内存快照，可在战斗、对话等任意时机保存。\n"
        "   缺点：读档后有概率崩溃，更新游戏版本后可能不兼容。\n\n"
        "重要提醒：迁移或更新游戏版本前，请务必先在游戏内找「蓝色小姐姐」存档一次，然后迁移 .sav 文件！",
        "本專案提供兩種存檔模式，可在介面左上角隨時切換：\n\n"
        "1. 半即時存檔（預設推薦 · 安全模式）\n"
        "   要求在大世界中且未開啟任何介面、可自由移動時才能儲存。\n"
        "   優點：讀取不易卡死或崩潰，更適合跨版本保留。\n\n"
        "2. 即時存檔（自由模式）\n"
        "   直接儲存記憶體快照，可在戰鬥、對話等任意時機儲存。\n"
        "   缺點：讀檔後有機率崩潰，更新遊戲版本後可能不相容。\n\n"
        "重要提醒：遷移或更新遊戲版本前，請務必先在遊戲內找「藍色小姐姐」存檔一次，然後遷移 .sav 檔案！",
        "Two save state modes are available (toggle at the top-left):\n\n"
        "1. Safe Semi-Instant Mode (Default)\n"
        "   Only saves while freely movable in the overworld with no UI open.\n"
        "   Pros: Much less likely to freeze/crash; safer across versions.\n\n"
        "2. Full Instant Mode (Memory Snapshot)\n"
        "   Saves anytime (even in battle/dialogue).\n"
        "   Cons: May occasionally crash on load; may break after updates.\n\n"
        "Migration tip: Save once at the Blue Lady in-game and migrate your .sav file before updating!",
        "本バージョンでは2つのモードを切り替えできます：\n\n"
        "1. 半ステート（標準・安全モード）\n"
        "   フィールド上で移動可能な時のみ保存可能。安定性が高く互換性も良好です。\n\n"
        "2. フルステート（自由モード）\n"
        "   いつでもメモリを保存可能。読込時に落ちる場合や更新後に非互換となる場合があります。\n\n"
        "移行時の注意：バージョン更新前はゲーム内でセーブし、.sav ファイルを移行してください。");

    push_document(std::make_unique<Modal>(Modal::Props{
        .title = title,
        .bodyText = body,
        .actions = {
            ModalAction{
                .label = i18n::pick("我知道了", "我知道了", "Got it", "了解"),
                .onPressed = [dismiss](Modal& modal) {
                    play_sound(kSoundWindowClose);
                    dismiss(modal);
                },
            },
        },
        .onDismiss = dismiss,
        .icon = "question-mark",
    }));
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

void request_delete_auto_save_confirm(const std::string& id, int displayIndex) {
    if (sDeleteConfirmOpen || id.empty()) {
        return;
    }

    sDeleteConfirmOpen = true;
    const auto dismiss = [](Modal& modal) {
        sDeleteConfirmOpen = false;
        modal.pop();
    };

    Rml::String body = i18n::pick("确定删除自动存档 #", "確定刪除自動存檔 #", "Delete auto save #", "自動ステート #");
    body += std::to_string(displayIndex);
    body += i18n::pick(" 吗？\n删除后无法恢复。", " 嗎？\n刪除後無法恢復。",
                       "?\nThis cannot be undone.", " を削除しますか？\n削除すると元に戻せません。");
    push_document(std::make_unique<Modal>(Modal::Props{
        .title = i18n::pick("删除自动存档", "刪除自動存檔", "Delete Auto Save", "自動ステートを削除"),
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
                .onPressed = [dismiss, id](Modal& modal) {
                    play_sound(kSoundClick);
                    dismiss(modal);
                    app().emit(MM3_ACT_DELETE_AUTO_SAVE, 0, id.c_str());
                },
            },
        },
        .onDismiss = dismiss,
        .variant = "danger",
        .icon = "delete",
    }));
}

class AutoSlotCard final : public Component {
public:
    AutoSlotCard(Rml::Element* parent, int displayIndex, const Mm3AutoSaveSlotInfo& info, int currentManualSlot)
        : Component(make_div(parent, "save-slot-card auto-slot-card")) {
        const std::string id = fixed_string(info.id, sizeof(info.id));

        auto* left = make_div(mRoot, "save-slot-left");
        auto* infoColumn = make_div(left, "save-slot-info");

        auto* titleRow = make_div(infoColumn, "save-slot-title-row");
        auto* title = make_div(titleRow, "save-slot-title");
        Rml::String titleText = i18n::pick("自动存档 #", "自動存檔 #", "Auto Save #", "自動 #");
        titleText += std::to_string(displayIndex);
        append_text(title, titleText);

        const char* tierClass = "save-slot-badge tier-recent";
        Rml::String tierLabel = i18n::pick("最近", "最近", "Recent", "最近");
        if (info.tier == 1) {
            tierClass = "save-slot-badge tier-hourly";
            tierLabel = i18n::pick("小时", "小時", "Hourly", "時間");
        } else if (info.tier == 2) {
            tierClass = "save-slot-badge tier-daily";
            tierLabel = i18n::pick("每日", "每日", "Daily", "日次");
        }
        auto* tierBadge = make_div(titleRow, tierClass);
        append_text(tierBadge, tierLabel);

        if (info.save_mode == 1 || info.save_mode == 2) {
            const bool isSafe = info.save_mode == 1;
            auto* badge = make_div(titleRow, isSafe ? "save-slot-badge safe" : "save-slot-badge free");
            append_text(badge, isSafe
                ? i18n::pick("安全", "安全", "Safe", "安全")
                : i18n::pick("自由", "自由", "Free", "自由"));
        }

        auto* time = make_div(infoColumn, "save-slot-time");
        const std::string formatted = format_time(info.saved_at_unix);
        Rml::String timeText = i18n::pick("保存时间：", "儲存時間：", "Saved: ", "保存日時：");
        timeText += formatted.empty() ? std::string("--") : formatted;
        append_text(time, timeText);

        auto* hint = make_div(infoColumn, "save-slot-select-hint");
        Rml::String hintText = i18n::pick("可转存至手动槽位 ", "可轉存至手動槽位 ", "Copy to manual slot ", "手動スロットへ転送 ");
        hintText += std::to_string(currentManualSlot);
        append_text(hint, hintText);

        auto* shot = make_div(left, "save-slot-shot");
        const std::string screenshot = fixed_string(info.screenshot_path, sizeof(info.screenshot_path));
        if (!screenshot.empty()) {
            auto image = mRoot->GetOwnerDocument()->CreateElement("img");
            image->SetClass("save-slot-shot-image", true);
            image->SetAttribute("src", screenshot);
            shot->AppendChild(std::move(image));
        } else {
            auto* placeholder = make_div(shot, "save-slot-shot-empty");
            append_text(placeholder, i18n::pick("暂无截图", "暫無截圖", "No screenshot", "スクリーンショットなし"));
        }

        auto* actions = make_div(mRoot, "save-slot-actions");
        add_action(actions, i18n::pick("读取", "讀取", "Load", "読み込み"), false, [id] {
            app().emit(MM3_ACT_LOAD_AUTO_SAVE, 0, id.c_str());
        });
        Rml::String promoteLabel = i18n::pick("转存#", "轉存#", "Save#", "転送#");
        promoteLabel += std::to_string(currentManualSlot);
        add_action(actions, promoteLabel, false, [id, currentManualSlot] {
            app().emit(MM3_ACT_PROMOTE_AUTO_SAVE, static_cast<int32_t>(currentManualSlot), id.c_str());
        });
        add_action(actions, i18n::pick("删除", "刪除", "Delete", "削除"), true, [id, displayIndex] {
            request_delete_auto_save_confirm(id, displayIndex);
        });

        listen(mRoot, Rml::EventId::Keydown, [this](Rml::Event& event) {
            const auto cmd = map_nav_event(event);
            if (cmd != NavCommand::Up && cmd != NavCommand::Down &&
                cmd != NavCommand::Left && cmd != NavCommand::Right) {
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
            const int dir = (cmd == NavCommand::Down || cmd == NavCommand::Right) ? 1 : -1;
            const int next = current + dir;
            if (next >= 0 && next < static_cast<int>(mButtons.size())) {
                if (mButtons[next]->focus()) {
                    play_sound(kSoundItemFocus);
                    event.StopPropagation();
                }
                return;
            }
            if (cmd == NavCommand::Left || cmd == NavCommand::Right) {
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

    bool focus_from(NavCommand cmd) override {
        if (cmd == NavCommand::Up) {
            for (int i = static_cast<int>(mButtons.size()) - 1; i >= 0; --i) {
                if (mButtons[i]->focus()) {
                    return true;
                }
            }
            return false;
        }
        return focus();
    }

private:
    void add_action(Rml::Element* parent, const Rml::String& text, bool danger, std::function<void()> onClick) {
        auto button = std::make_unique<Button>(parent, Button::Props{text});
        button->root()->SetClass("save-slot-action", true);
        if (danger) {
            button->root()->SetClass("danger", true);
        }
        button->on_pressed([onClick = std::move(onClick)] {
            play_sound(kSoundClick);
            onClick();
        });
        mButtons.push_back(button.get());
        mChildren.emplace_back(std::move(button));
    }

    std::vector<Button*> mButtons;
};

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

        auto* titleRow = make_div(infoColumn, "save-slot-title-row");
        auto* title = make_div(titleRow, "save-slot-title");
        Rml::String titleText = i18n::pick("槽位 ", "槽位 ", "Slot ", "スロット ");
        titleText += std::to_string(slot);
        append_text(title, titleText);

        if (exists && (info.save_mode == 1 || info.save_mode == 2)) {
            const bool isSafe = info.save_mode == 1;
            auto* badge = make_div(titleRow, isSafe ? "save-slot-badge safe" : "save-slot-badge free");
            append_text(badge, isSafe
                ? i18n::pick("安全", "安全", "Safe", "安全")
                : i18n::pick("自由", "自由", "Free", "自由"));
        }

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

        // 操作按钮为纵向排列（保存 / 读取 / 删除）：
        // 方向键上下/左右均可在按钮之间顺畅切换；只有在首个按钮按上或末个按钮按下时，
        // 才放行事件冒泡给 Pane，让手柄自然切到上一张 / 下一张槽位卡片。
        listen(mRoot, Rml::EventId::Keydown, [this](Rml::Event& event) {
            const auto cmd = map_nav_event(event);
            if (cmd != NavCommand::Up && cmd != NavCommand::Down &&
                cmd != NavCommand::Left && cmd != NavCommand::Right) {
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
            const int dir = (cmd == NavCommand::Down || cmd == NavCommand::Right) ? 1 : -1;
            const int next = current + dir;
            if (next >= 0 && next < static_cast<int>(mButtons.size())) {
                if (mButtons[next]->focus()) {
                    play_sound(kSoundItemFocus);
                    event.StopPropagation();
                }
                return;
            }
            // 左右到达边界时吞掉事件，避免 Pane::Right 误触发选中态切换。
            if (cmd == NavCommand::Left || cmd == NavCommand::Right) {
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

    bool focus_from(NavCommand cmd) override {
        if (cmd == NavCommand::Up) {
            for (int i = static_cast<int>(mButtons.size()) - 1; i >= 0; --i) {
                if (mButtons[i]->focus()) {
                    return true;
                }
            }
            return false;
        }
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

class SavePanelTabs final : public Component {
public:
    SavePanelTabs(Rml::Element* parent,
                  int activePanel,
                  int autoCount,
                  std::function<void(int)> onSelect)
        : Component(make_div(parent, "save-panel-tabs")) {
        Rml::String manualLabel = i18n::pick("手动存档 (8)", "手動存檔 (8)", "Manual (8)", "手動 (8)");
        Rml::String autoLabel = i18n::pick("自动存档 (", "自動存檔 (", "Auto (", "自動 (");
        autoLabel += std::to_string(autoCount);
        autoLabel += "/";
        autoLabel += std::to_string(kAutoSaveSlotCount);
        autoLabel += ")";

        add_tab(manualLabel, 0, activePanel == 0, onSelect);
        add_tab(autoLabel, 1, activePanel == 1, std::move(onSelect));

        listen(mRoot, Rml::EventId::Keydown, [this](Rml::Event& event) {
            const auto cmd = map_nav_event(event);
            if (cmd != NavCommand::Left && cmd != NavCommand::Right) {
                return;
            }
            if (mButtons.size() < 2) {
                return;
            }
            auto* target = event.GetTargetElement();
            int current = mButtons[0]->contains(target) ? 0 : (mButtons[1]->contains(target) ? 1 : -1);
            if (current < 0) {
                return;
            }
            int next = cmd == NavCommand::Right ? current + 1 : current - 1;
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

    bool focus_from(NavCommand cmd) override {
        if (cmd == NavCommand::Up || cmd == NavCommand::Left) {
            for (int i = static_cast<int>(mButtons.size()) - 1; i >= 0; --i) {
                if (mButtons[i]->focus()) {
                    return true;
                }
            }
            return false;
        }
        return focus();
    }

private:
    void add_tab(const Rml::String& label, int index, bool active, std::function<void(int)> onSelect) {
        auto button = std::make_unique<Button>(mRoot, Button::Props{label});
        button->root()->SetClass("save-panel-tab", true);
        if (active) {
            button->root()->SetClass("active", true);
        }
        button->on_pressed([index, onSelect = std::move(onSelect)] {
            onSelect(index);
        });
        mButtons.push_back(button.get());
        mChildren.emplace_back(std::move(button));
    }

    std::vector<Button*> mButtons;
};

}  // namespace

SaveSlotsWindow::SaveSlotsWindow() : Window(Window::Props{.tabBar = false}) {
    set_content([this](Rml::Element* content) { build_content(content); });
    if (!sGuideShownThisSession && !has_any_save_slot()) {
        sGuideShownThisSession = true;
        show_savestate_guide_modal();
    }
}

uint64_t SaveSlotsWindow::current_signature() const {
    uint64_t hash = 1469598103934665603ULL;
    auto mix = [&hash](uint64_t value) {
        hash ^= value;
        hash *= 1099511628211ULL;
    };

    mix(static_cast<uint32_t>(app().save_slots_revision));
    mix(static_cast<uint32_t>(app().save_current_slot));
    mix(static_cast<uint32_t>(app().auto_save_slots_revision));
    mix(static_cast<uint32_t>(app().auto_save_enabled));
    mix(static_cast<uint32_t>(app().auto_save_interval_minutes));
    mix(static_cast<uint32_t>(mActivePanel));
    mix(static_cast<uint32_t>(app().settings.language));
    mix(static_cast<uint32_t>(app().settings.allow_unsafe_savestate));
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

    left.add_child<SavePanelTabs>(
        mActivePanel,
        app().auto_save_slots_count,
        [this](int panel) {
            if (mActivePanel != panel) {
                play_sound(kSoundTabChanged);
                mActivePanel = panel;
                mPendingScrollTop = 0.0f;
            }
        });

    if (mActivePanel == 1) {
        left.add_section(i18n::pick("后台自动存档设置", "背景自動存檔設定", "Auto Save Settings", "自動セーブ設定"));
        left.add_child<BoolButton>(BoolButton::Props{
            .key = i18n::pick("后台自动即时存档", "背景自動即時存檔", "Background Auto Save", "バックグラウンド自動保存"),
            .getValue = [] { return app().auto_save_enabled != 0; },
            .setValue = [](bool enabled) {
                play_sound(kSoundClick);
                app().auto_save_enabled = enabled ? 1 : 0;
                app().emit(MM3_ACT_TOGGLE_AUTO_SAVE, enabled ? 1 : 0);
            },
            .valueOverride = []() -> Rml::String {
                if (app().auto_save_enabled == 0) {
                    return i18n::pick("已关闭", "已關閉", "Off", "OFF");
                }
                Rml::String txt = i18n::pick("开启 · 每 ", "開啟 · 每 ", "On · Every ", "ON · ");
                txt += std::to_string(app().auto_save_interval_minutes > 0 ? app().auto_save_interval_minutes : 10);
                txt += i18n::pick(" 分钟", " 分鐘", " min", " 分毎");
                return txt;
            },
        });

        left.add_section(i18n::pick("自动存档列表（由近到远）", "自動存檔列表（由近到遠）", "Auto Save Slots (Newest First)", "自動ステート一覧（新しい順）"));
        const int count = app().auto_save_slots_count < kAutoSaveSlotCount ? app().auto_save_slots_count : kAutoSaveSlotCount;
        int rendered = 0;
        for (int i = 0; i < count; ++i) {
            if (app().auto_save_slots[i].exists == 0) {
                continue;
            }
            left.add_child<AutoSlotCard>(rendered + 1, app().auto_save_slots[i], app().save_current_slot);
            ++rendered;
        }
        if (rendered == 0) {
            left.add_text(i18n::pick(
                "暂无自动存档。在大世界可自由移动状态下累计游玩满 10 分钟后会自动生成。",
                "暫無自動存檔。在大世界可自由移動狀態下累計遊玩滿 10 分鐘後會自動產生。",
                "No auto saves yet. Created automatically after 10 minutes of active overworld play.",
                "自動ステートはまだありません。フィールドで10分プレイすると自動生成されます。"));
        }

        right.add_section(i18n::pick("自动保存规则", "自動儲存規則", "Auto Save Rules", "自動保存ルール"));
        right.add_text(i18n::pick(
            "• 最多保留 10 个自动存档，按时间由近到远排列。",
            "• 最多保留 10 個自動存檔，按時間由近到遠排列。",
            "• Up to 10 auto saves are kept, sorted newest first.",
            "• 最大10個の自動ステートを新しい順に保持します。"));
        right.add_text(i18n::pick(
            "• 近期层（6 个）：按累计游玩时间每 10 分钟保存一次。",
            "• 近期層（6 個）：按累計遊玩時間每 10 分鐘儲存一次。",
            "• Recent (6): saved every 10 min of active playtime.",
            "• 最近枠（6個）：プレイ時間10分ごとに保存。"));
        right.add_text(i18n::pick(
            "• 小时层（2 个）：每累计满 1 小时晋升保留一份。",
            "• 小時層（2 個）：每累計滿 1 小時晉升保留一份。",
            "• Hourly (2): promoted once per hour of active playtime.",
            "• 時間枠（2個）：プレイ時間1時間ごとに1つ昇格。"));
        right.add_text(i18n::pick(
            "• 每日层（2 个）：跨自然日时晋升保留一份。",
            "• 每日層（2 個）：跨自然日時晉升保留一份。",
            "• Daily (2): promoted once per calendar day.",
            "• 日次枠（2個）：日付が変わると1つ昇格。"));
        right.add_section(i18n::pick("安全与快捷键", "安全與快捷鍵", "Safety & Hotkeys", "安全性とホットキー"));
        right.add_text(i18n::pick(
            "• 仅在大世界可自由移动时触发自动存档；到点时若正在战斗或对话，会等回到大世界后自动补存。",
            "• 僅在大世界可自由移動時觸發自動存檔；到點時若正在戰鬥或對話，會等回到大世界後自動補存。",
            "• Only triggers while freely movable on the overworld; deferred until safe if in battle/dialogue.",
            "• フィールドで移動可能な時のみ保存されます。戦闘/会話中は終了後に自動保存されます。"));
        right.add_text(i18n::pick(
            "• 快捷键（F5/F8 等）仅操作手动槽位 1–8，不会覆盖自动存档。",
            "• 快捷鍵（F5/F8 等）僅操作手動槽位 1–8，不會覆蓋自動存檔。",
            "• Hotkeys only affect manual slots 1–8 and never overwrite auto saves.",
            "• ホットキーは手動スロット 1–8 のみを対象とし、自動ステートは上書きされません。"));
        return;
    }

    left.add_section(i18n::pick("存档模式", "存檔模式", "Save Mode", "保存モード"));
    left.add_child<BoolButton>(BoolButton::Props{
        .key = i18n::pick("即时存档（自由模式）", "即時存檔（自由模式）",
                          "Full Instant Mode", "フルステート"),
        .getValue = [] { return app().settings.allow_unsafe_savestate != 0; },
        .setValue = [](bool enabled) {
            play_sound(kSoundClick);
            app().settings.allow_unsafe_savestate = enabled ? 1 : 0;
            app().emit(MM3_ACT_SETTINGS_CHANGED);
        },
        .valueOverride = [] {
            return app().settings.allow_unsafe_savestate != 0
                ? i18n::pick("开启 · 任意时机可存", "開啟 · 任意時機可存", "On · Save Anytime", "ON · いつでも保存")
                : i18n::pick("关闭 · 半即时安全模式", "關閉 · 半即時安全模式", "Off · Safe Overworld", "OFF · 安全モード");
        },
    });

    left.add_section(i18n::pick("即时存档槽位", "即時存檔槽位", "Save State Slots", "セーブステート"));

    for (int slot = 1; slot <= kSaveSlotCount; ++slot) {
        const int index = slot - 1;
        Mm3SaveSlotInfo info{};
        if (index < app().save_slots_count) {
            info = app().save_slots[index];
        }
        left.add_child<SlotCard>(slot, info, slot == app().save_current_slot);
    }

    right.add_section(i18n::pick("模式说明与引导", "模式說明與引導", "Mode Guide", "モード説明"));
    right.add_text(i18n::pick(
        "• 半即时存档（关闭开关，推荐）：要求在大世界无界面可移动状态下存档，不易卡死死机，可跨版本。",
        "• 半即時存檔（關閉開關，推薦）：要求在大世界無介面可移動狀態下存檔，不易卡死當機，可跨版本。",
        "• Semi-Instant (Off, recommended): Overworld only with no UI open; much safer and more portable.",
        "• 半ステート（OFF・推奨）：フィールド移動中のみ保存可能。安定性が高く互換性も良好。"));
    right.add_text(i18n::pick(
        "• 即时存档（开启开关）：内存快照，任意时机可存；但读档后有概率崩溃，更新版本后可能不兼容。",
        "• 即時存檔（開啟開關）：記憶體快照，任意時機可存；但讀檔後有機率崩潰，更新版本後可能不相容。",
        "• Full Instant (On): Memory snapshot anytime; may crash on load or break after version updates.",
        "• フルステート（ON）：いつでも保存可能。読込時クラッシュや更新後の非互換の可能性があります。"));

    auto& guideBtn = right.add_child<Button>(Button::Props{
        i18n::pick("查看新手引导", "查看新手引導", "View Guide", "案内を表示")
    });
    guideBtn.on_pressed([] {
        play_sound(kSoundWindowOpen);
        show_savestate_guide_modal();
    });

    right.add_section(i18n::pick("版本迁移提醒", "版本遷移提醒", "Migration Notice", "バージョン移行の注意"));
    right.add_text(i18n::pick(
        "更新或迁移游戏版本时，最好先在游戏内找「蓝色小姐姐」存档一次，然后迁移 .sav 电池存档文件。",
        "更新或遷移遊戲版本時，最好先在遊戲內找「藍色小姐姐」存檔一次，然後遷移 .sav 電池存檔檔案。",
        "Before updating or migrating, please save once at the Blue Lady in-game and migrate your .sav file.",
        "バージョン移行時はゲーム内でセーブしてから .sav ファイルを移行してください。"));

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
}

}  // namespace ui
