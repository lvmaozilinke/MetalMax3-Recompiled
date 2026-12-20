#include "shop_multi_sell_window.hpp"

#include "app.hpp"
#include "button.hpp"
#include "sound.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"
#include "window.hpp"

#include <RmlUi/Core.h>

#include <algorithm>
#include <cstdlib>
#include <memory>
#include <string>
#include <utility>
#include <vector>

namespace ui {
namespace {

bool sSellOpen = false;

struct SellEntry {
    uint32_t id = 0;
    uint32_t price = 0;
    int quantity = 0;
    std::string name;
};

// 商店出售列表的批量多选窗口。勾选若干物品后一次性确认；
// 真正的加钱/扣库存仍由模拟线程在验证后执行，这里只负责选择和结果回传。
class ShopMultiSellDocument final : public WindowSmall {
public:
    explicit ShopMultiSellDocument(std::string payload) : WindowSmall("modal") {
        if (mDialog == nullptr || mDocument == nullptr) return;
        ParsePayload(payload);
        mSelected.assign(mItems.size(), 0);

        auto* header = append(mDialog, "modal-header");
        append_text(append(header, "modal-title"),
            i18n::pick("批量出售", "批量出售", "Batch Sell", "まとめて売却"));

        auto* body = append(mDialog, "modal-body");
        mSummary = append(body, "div");
        mSummary->SetProperty("padding", "10dp 12dp");
        mSummary->SetProperty("margin-bottom", "8dp");
        mSummary->SetProperty("border-radius", "4dp");
        mSummary->SetProperty("border-width", "1dp");
        mSummary->SetProperty("border-color", "rgba(136, 168, 112, 45%)");
        mSummary->SetProperty("background-color", "rgba(12, 18, 22, 55%)");
        mSummary->SetProperty("color", "#DCE8C8");
        mSummary->SetProperty("font-size", "14dp");
        mSummary->SetProperty("line-height", "1.5");

        auto* content = append(mDialog, "modal-content");
        content->SetClass("active", true);
        content->SetProperty("height", "270dp");
        content->SetProperty("max-height", "42vh");
        content->SetProperty("margin-top", "0dp");
        content->SetProperty("padding", "0dp");
        mPane = append(content, "div");
        mPane->SetProperty("display", "flex");
        mPane->SetProperty("flex-direction", "column");
        mPane->SetProperty("gap", "6dp");
        mPane->SetProperty("height", "100%");
        mPane->SetProperty("max-height", "100%");
        mPane->SetProperty("overflow-y", "auto");
        mPane->SetProperty("padding", "8dp");
        mPane->SetProperty("box-sizing", "border-box");

        for (size_t i = 0; i < mItems.size(); ++i) {
            const auto& item = mItems[i];
            auto* row = append(mPane, "div");
            row->SetProperty("display", "flex");
            row->SetProperty("flex-direction", "row");
            row->SetProperty("align-items", "center");
            row->SetProperty("gap", "8dp");
            row->SetProperty("flex", "0 0 auto");
            row->SetProperty("padding", "9dp 10dp");
            row->SetProperty("border-radius", "4dp");
            row->SetProperty("border-width", "1dp");
            row->SetProperty("box-sizing", "border-box");

            auto* mark = append(row, "span");
            mark->SetProperty("flex", "0 0 auto");
            mark->SetProperty("width", "30dp");
            mark->SetProperty("font-size", "15dp");
            mark->SetProperty("font-weight", "bold");
            mark->SetProperty("text-align", "center");

            auto* name = append(row, "span");
            name->SetProperty("flex", "1 1 auto");
            name->SetProperty("min-width", "0dp");
            name->SetProperty("font-size", "15dp");
            name->SetProperty("color", "#FFFDF4");
            name->SetInnerRML(escape(item.name));

            auto* qty = append(row, "span");
            qty->SetProperty("flex", "0 0 auto");
            qty->SetProperty("width", "42dp");
            qty->SetProperty("font-size", "14dp");
            qty->SetProperty("text-align", "right");
            qty->SetProperty("color", "#DCE8C8");
            qty->SetInnerRML("×" + std::to_string(item.quantity));

            auto* price = append(row, "span");
            price->SetProperty("flex", "0 0 auto");
            price->SetProperty("width", "78dp");
            price->SetProperty("font-size", "14dp");
            price->SetProperty("text-align", "right");
            price->SetProperty("color", "#FFE7A8");
            price->SetInnerRML(std::to_string(static_cast<unsigned long long>(item.price) * item.quantity) + " G");

            mRows.push_back({row, mark, price});
            listen(row, Rml::EventId::Click, [this, i](Rml::Event& event) {
                event.StopPropagation();
                if (mDone || i >= mSelected.size()) return;
                mSelected[i] = mSelected[i] ? 0 : 1;
                play_sound(kSoundClick);
                RefreshRow(i);
                RefreshSummary();
            });
        }

        auto* actions = append(mDialog, "modal-actions");
        auto selectAllBtn = std::make_unique<ControlledButton>(actions, ControlledButton::Props{
            .text = i18n::pick("全选 / 取消", "全選 / 取消", "Select / Clear All", "すべて選択 / 解除"),
            .isSelected = {},
            .isDisabled = {},
        });
        selectAllBtn->root()->SetClass("modal-btn", true);
        selectAllBtn->on_pressed([this] { ToggleAll(); });
        mButtons.push_back(std::move(selectAllBtn));

        auto confirmBtn = std::make_unique<ControlledButton>(actions, ControlledButton::Props{
            .text = i18n::pick("确认出售", "確認出售", "Sell Selected", "選択を売却"),
            .isSelected = {},
            .isDisabled = [this] { return mDone || SelectedCount() == 0; },
        });
        confirmBtn->root()->SetClass("modal-btn", true);
        confirmBtn->on_pressed([this] { Confirm(); });
        mButtons.push_back(std::move(confirmBtn));

        auto cancelBtn = std::make_unique<ControlledButton>(actions, ControlledButton::Props{
            .text = i18n::pick("取消", "取消", "Cancel", "キャンセル"),
            .isSelected = {},
            .isDisabled = {},
        });
        cancelBtn->root()->SetClass("modal-btn", true);
        cancelBtn->on_pressed([this] { Cancel(); });
        mButtons.push_back(std::move(cancelBtn));

        if (mItems.empty()) {
            auto* empty = append(mPane, "div");
            empty->SetProperty("padding", "18dp 8dp");
            empty->SetProperty("text-align", "center");
            empty->SetProperty("color", "#B9C7A5");
            empty->SetInnerRML(i18n::pick("没有可出售的物品。", "沒有可出售的物品。",
                "Nothing available to sell.", "売却できるアイテムはありません。"));
        }

        for (size_t i = 0; i < mRows.size(); ++i) RefreshRow(i);
        RefreshSummary();
    }

    void update() override {
        for (auto& button : mButtons) button->update();
        WindowSmall::update();
    }

    bool handle_nav_command(Rml::Event& event, NavCommand cmd) override {
        if (cmd == NavCommand::Cancel || cmd == NavCommand::Menu) {
            Cancel();
            return true;
        }
        return WindowSmall::handle_nav_command(event, cmd);
    }

private:
    struct RowRefs {
        Rml::Element* row = nullptr;
        Rml::Element* mark = nullptr;
        Rml::Element* price = nullptr;
    };

    static uint32_t ParseUInt(const std::string& text) {
        char* end = nullptr;
        unsigned long value = std::strtoul(text.c_str(), &end, 10);
        if (end == text.c_str()) return 0;
        if (value > 0xFFFFFFFFul) return 0xFFFFFFFFu;
        return static_cast<uint32_t>(value);
    }

    static std::vector<std::string> Split(const std::string& line, char sep) {
        std::vector<std::string> parts;
        size_t start = 0;
        while (true) {
            size_t pos = line.find(sep, start);
            if (pos == std::string::npos) {
                parts.push_back(line.substr(start));
                break;
            }
            parts.push_back(line.substr(start, pos - start));
            start = pos + 1;
        }
        return parts;
    }

    void ParsePayload(const std::string& payload) {
        size_t start = 0;
        while (start < payload.size()) {
            size_t end = payload.find('\n', start);
            std::string line = payload.substr(start, end == std::string::npos ? std::string::npos : end - start);
            start = end == std::string::npos ? payload.size() : end + 1;
            if (line.empty()) continue;
            auto parts = Split(line, '\t');
            if (parts.size() >= 2 && parts[0] == "M") {
                mMoney = ParseUInt(parts[1]);
            } else if (parts.size() >= 5 && parts[0] == "I") {
                SellEntry entry;
                entry.id = ParseUInt(parts[1]);
                entry.price = ParseUInt(parts[2]);
                uint32_t qty = ParseUInt(parts[3]);
                entry.quantity = static_cast<int>(std::min<uint32_t>(qty, 9999u));
                entry.name = parts[4];
                if (entry.id == 0 || entry.quantity <= 0) continue;
                if (entry.name.empty()) entry.name = "#" + std::to_string(entry.id);
                mItems.push_back(std::move(entry));
            }
        }
    }

    void RefreshRow(size_t index) {
        if (index >= mRows.size() || index >= mItems.size()) return;
        auto& refs = mRows[index];
        bool on = mSelected[index] != 0;
        refs.mark->SetInnerRML(on ? "[X]" : "[  ]");
        refs.mark->SetProperty("color", on ? "#D6FFA8" : "#B9C7A5");
        refs.row->SetProperty("background-color", on ? "rgba(126, 178, 92, 32%)" : "rgba(12, 18, 22, 55%)");
        refs.row->SetProperty("border-color", on ? "#B7E08A" : "rgba(136, 168, 112, 40%)");
        refs.price->SetProperty("color", on ? "#FFE7A8" : "#C9B990");
    }

    size_t SelectedCount() const {
        size_t count = 0;
        for (uint8_t value : mSelected) count += value ? 1 : 0;
        return count;
    }

    uint64_t SelectedTotal() const {
        uint64_t total = 0;
        for (size_t i = 0; i < mItems.size() && i < mSelected.size(); ++i) {
            if (mSelected[i]) total += static_cast<uint64_t>(mItems[i].price) * mItems[i].quantity;
        }
        return total;
    }

    void RefreshSummary() {
        if (mSummary == nullptr) return;
        std::string text = i18n::pick("持有金钱：", "持有金錢：", "Money: ", "所持金：");
        text += std::to_string(static_cast<unsigned long long>(mMoney)) + " G　";
        text += i18n::pick("已选 ", "已選 ", "Selected ", "選択 ");
        text += std::to_string(SelectedCount()) + i18n::pick(" 种", " 種", " kinds", " 種");
        text += i18n::pick("　合计 <b>", "　合計 <b>", "　Total <b>", "　合計 <b>");
        text += std::to_string(static_cast<unsigned long long>(SelectedTotal())) + " G</b>";
        mSummary->SetInnerRML(text);
    }

    void ToggleAll() {
        if (mDone || mItems.empty()) return;
        bool all = SelectedCount() == mItems.size();
        std::fill(mSelected.begin(), mSelected.end(), all ? 0 : 1);
        play_sound(kSoundClick);
        for (size_t i = 0; i < mRows.size(); ++i) RefreshRow(i);
        RefreshSummary();
    }

    void Confirm() {
        if (mDone || SelectedCount() == 0) return;
        std::string result;
        for (size_t i = 0; i < mItems.size() && i < mSelected.size(); ++i) {
            if (!mSelected[i]) continue;
            result += std::to_string(mItems[i].id) + "\t" + std::to_string(mItems[i].quantity) + "\n";
        }
        play_sound(kSoundClick);
        mDone = true;
        sSellOpen = false;
        app().emit(MM3_ACT_SHOP_SELL_COMMIT, 1, result.c_str());
        pop();
    }

    void Cancel() {
        if (mDone) return;
        play_sound(kSoundWindowClose);
        mDone = true;
        sSellOpen = false;
        app().emit(MM3_ACT_SHOP_SELL_COMMIT, 0, nullptr);
        pop();
    }

    uint32_t mMoney = 0;
    std::vector<SellEntry> mItems;
    std::vector<uint8_t> mSelected;
    std::vector<RowRefs> mRows;
    Rml::Element* mSummary = nullptr;
    Rml::Element* mPane = nullptr;
    std::vector<std::unique_ptr<ControlledButton>> mButtons;
    bool mDone = false;
};

} // namespace

void show_shop_multi_sell(std::string payload) {
    if (sSellOpen) return;
    sSellOpen = true;
    play_sound(kSoundWindowOpen);
    push_document(std::make_unique<ShopMultiSellDocument>(std::move(payload)), true);
}

} // namespace ui
