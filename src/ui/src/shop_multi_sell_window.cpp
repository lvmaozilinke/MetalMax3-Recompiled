#include "shop_multi_sell_window.hpp"
#include "app.hpp"
#include "button.hpp"
#include "sound.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"
#include "window.hpp"

#include <RmlUi/Core.h>

#include <algorithm>
#include <cstdint>
#include <cstdlib>
#include <memory>
#include <string>
#include <utility>
#include <vector>

namespace ui {
namespace {

bool sSellOpen = false;

struct SellEntry {
    uint32_t key = 0;     // 回传给宿主的唯一标识：人类道具=物品ID，战车行=(group<<24)|槽索引
    uint32_t price = 0;
    int quantity = 1;
    std::string name;
};

std::vector<std::string> split_tabs(const std::string& line) {
    std::vector<std::string> out;
    size_t start = 0;
    while (true) {
        const size_t pos = line.find('\t', start);
        if (pos == std::string::npos) {
            out.push_back(line.substr(start));
            break;
        }
        out.push_back(line.substr(start, pos - start));
        start = pos + 1;
    }
    return out;
}

struct RowRefs {
    Rml::Element* row = nullptr;
    Rml::Element* cursor = nullptr;
    Rml::Element* mark = nullptr;
    Rml::Element* name = nullptr;
    Rml::Element* qty = nullptr;
    Rml::Element* price = nullptr;
};

class ShopMultiSellDocument final : public WindowSmall {
public:
    explicit ShopMultiSellDocument(std::string payload) : WindowSmall("modal") {
        if (mDialog == nullptr || mDocument == nullptr) return;
        ParsePayload(payload);
        mSelected.assign(mItems.size(), 0);

        // ── 标题 ──
        auto* header = append(mDialog, "modal-header");
        std::string title = i18n::pick("批量出售", "批次出售", "Batch Sell", "まとめて売却");
        if (!mShopTitle.empty()) title = mShopTitle + " · " + title;
        append_text(append(header, "modal-title"), title);

        auto* body = append(mDialog, "modal-body");

        // ── 顶屏摘要：仿 MM2R 出售面（出售合计 / 所持金 / 光标物品详情）──
        auto* panel = append(body, "div");
        panel->SetProperty("background-color", "#0B1530");
        panel->SetProperty("border", "1dp solid #5C6F9A");
        panel->SetProperty("border-radius", "6dp");
        panel->SetProperty("padding", "10dp 14dp 9dp 14dp");
        panel->SetProperty("margin-bottom", "8dp");

        auto* totalRow = append(panel, "div");
        totalRow->SetProperty("display", "flex");
        totalRow->SetProperty("align-items", "baseline");
        totalRow->SetProperty("justify-content", "space-between");

        auto* totalWrap = append(totalRow, "div");
        totalWrap->SetProperty("display", "flex");
        totalWrap->SetProperty("align-items", "baseline");
        mTotalLabel = append_text(totalWrap, "span");
        mTotalLabel->SetProperty("font-size", "15dp");
        mTotalLabel->SetProperty("color", "#CBD8EE");
        mTotalValue = append_text(totalWrap, "span");
        mTotalValue->SetProperty("font-size", "26dp");
        mTotalValue->SetProperty("font-weight", "bold");
        mTotalValue->SetProperty("color", "#FFE28A");
        mTotalValue->SetProperty("margin-left", "4dp");
        mTotalValue->SetProperty("min-width", "24dp");
        mTotalValue->SetProperty("text-align", "right");
        mTotalUnit = append_text(totalWrap, "span");
        mTotalUnit->SetProperty("font-size", "15dp");
        mTotalUnit->SetProperty("color", "#FFE28A");
        mTotalUnit->SetProperty("margin-left", "4dp");

        auto* moneyWrap = append(totalRow, "div");
        moneyWrap->SetProperty("display", "flex");
        moneyWrap->SetProperty("align-items", "baseline");
        mMoneyLabel = append_text(moneyWrap, "span");
        mMoneyLabel->SetProperty("font-size", "13dp");
        mMoneyLabel->SetProperty("color", "#AEBEDC");
        mMoneyValue = append_text(moneyWrap, "span");
        mMoneyValue->SetProperty("font-size", "15dp");
        mMoneyValue->SetProperty("color", "#E8F1FF");

        mDetail = append_text(panel, "div");
        mDetail->SetProperty("margin-top", "7dp");
        mDetail->SetProperty("padding-top", "6dp");
        mDetail->SetProperty("border-top", "1dp dashed rgba(130,150,190,45%)");
        mDetail->SetProperty("font-size", "14dp");
        mDetail->SetProperty("color", "#FFF4D6");
        mDetail->SetProperty("min-height", "20dp");
        mDetail->SetProperty("white-space", "nowrap");
        mDetail->SetProperty("overflow", "hidden");
        mDetail->SetProperty("text-overflow", "ellipsis");

        mHint = append_text(panel, "div");
        mHint->SetProperty("font-size", "12dp");
        mHint->SetProperty("color", "#93A7CE");
        mHint->SetProperty("margin-top", "5dp");

        // ── 列表标题行 ──
        auto* caption = append(body, "div");
        caption->SetProperty("display", "flex");
        caption->SetProperty("justify-content", "space-between");
        caption->SetProperty("align-items", "baseline");
        caption->SetProperty("margin-bottom", "4dp");
        mListCaption = append_text(caption, "span");
        mListCaption->SetProperty("font-size", "12dp");
        mListCaption->SetProperty("color", "#A9B8D6");
        mSelCaption = append_text(caption, "span");
        mSelCaption->SetProperty("font-size", "12dp");
        mSelCaption->SetProperty("color", "#FFE28A");

        // ── 可滚动列表 ──
        mPane = append(body, "div");
        mPane->SetProperty("height", "246dp");
        mPane->SetProperty("max-height", "34vh");
        mPane->SetProperty("overflow-y", "auto");
        mPane->SetProperty("padding-right", "4dp");
        mPane->SetProperty("background-color", "rgba(5,10,20,45%)");
        mPane->SetProperty("border", "1dp solid rgba(120,140,180,28%)");
        mPane->SetProperty("border-radius", "5dp");

        if (mItems.empty()) {
            auto* empty = append_text(mPane, "div");
            empty->SetProperty("padding", "18dp");
            empty->SetProperty("font-size", "14dp");
            empty->SetProperty("color", "#AEBEDC");
            empty->SetProperty("text-align", "center");
            empty->SetInnerRML(escape(i18n::pick("这里没有可以出售的物品。", "這裡沒有可以出售的物品。",
                "Nothing can be sold here.", "売れるものはありません。")));
        }

        for (size_t i = 0; i < mItems.size(); ++i) {
            RowRefs refs;
            auto* row = append(mPane, "div");
            row->SetProperty("display", "flex");
            row->SetProperty("align-items", "center");
            row->SetProperty("gap", "8dp");
            row->SetProperty("padding", "7dp 10dp");
            row->SetProperty("margin", "3dp 3dp");
            row->SetProperty("border", "1dp solid rgba(136,168,112,28%)");
            row->SetProperty("border-radius", "4dp");
            listen(row, Rml::EventId::Click, [this, i](Rml::Event&) { RowClick(i); });

            refs.cursor = append_text(row, "span");
            refs.cursor->SetProperty("width", "14dp");
            refs.cursor->SetProperty("flex", "0 0 14dp");
            refs.cursor->SetProperty("font-size", "14dp");
            refs.cursor->SetProperty("color", "#FFE28A");

            refs.mark = append_text(row, "span");
            refs.mark->SetProperty("width", "30dp");
            refs.mark->SetProperty("flex", "0 0 30dp");
            refs.mark->SetProperty("font-size", "15dp");
            refs.mark->SetProperty("font-weight", "bold");

            refs.name = append_text(row, "span");
            refs.name->SetProperty("flex", "1 1 auto");
            refs.name->SetProperty("min-width", "0");
            refs.name->SetProperty("font-size", "15dp");
            refs.name->SetProperty("color", "#FFFDF4");
            refs.name->SetProperty("white-space", "nowrap");
            refs.name->SetProperty("overflow", "hidden");
            refs.name->SetProperty("text-overflow", "ellipsis");

            refs.qty = append_text(row, "span");
            refs.qty->SetProperty("flex", "0 0 44dp");
            refs.qty->SetProperty("text-align", "right");
            refs.qty->SetProperty("font-size", "13dp");
            refs.qty->SetProperty("color", "#9FB4D8");

            refs.price = append_text(row, "span");
            refs.price->SetProperty("flex", "0 0 92dp");
            refs.price->SetProperty("text-align", "right");
            refs.price->SetProperty("font-size", "14dp");

            refs.row = row;
            refs.name->SetInnerRML(escape(mItems[i].name));
            refs.qty->SetInnerRML(mItems[i].quantity > 1 ? "×" + std::to_string(mItems[i].quantity) : "");
            refs.price->SetInnerRML(std::to_string(static_cast<unsigned long long>(mItems[i].price) *
                static_cast<unsigned long long>(mItems[i].quantity)) + " G");
            mRows.push_back(refs);
        }

        // ── 操作按钮（鼠标可用；键盘 A=勾选 / Start=确认出售 / B=取消）──
        auto* actions = append(body, "div");
        actions->SetProperty("display", "flex");
        actions->SetProperty("gap", "8dp");
        actions->SetProperty("margin-top", "10dp");

        auto addButton = [this, actions](const char* text, ButtonCallback cb) {
            auto btn = std::make_unique<ControlledButton>(actions, ControlledButton::Props{
                .text = text,
                .isSelected = {},
                .isDisabled = {},
            });
            btn->on_pressed(std::move(cb));
            mButtons.push_back(std::move(btn));
        };
        addButton(i18n::pick("全选", "全選", "Select All", "すべて選択"), [this] { ToggleAll(); });
        addButton(i18n::pick("清空选择", "清空選擇", "Clear", "選択解除"), [this] {
            if (mDone || mItems.empty()) return;
            std::fill(mSelected.begin(), mSelected.end(), 0);
            play_sound(kSoundClick);
            for (size_t i = 0; i < mRows.size(); ++i) RefreshRow(i);
            RefreshSummary();
        });
        addButton(i18n::pick("确认出售", "確認出售", "Sell Selected", "売却する"), [this] { Confirm(); });
        addButton(i18n::pick("取消", "取消", "Cancel", "キャンセル"), [this] { Cancel(); });

        mCursor = 0;
        for (size_t i = 0; i < mRows.size(); ++i) RefreshRow(i);
        SetDefaultHint();
        RefreshSummary();
    }

    bool handle_nav_command(Rml::Event& event, NavCommand cmd) override {
        switch (cmd) {
        case NavCommand::Up:
            if (!mDone) { MoveCursor(-1); return true; }
            break;
        case NavCommand::Down:
            if (!mDone) { MoveCursor(1); return true; }
            break;
        case NavCommand::Next:
            if (!mDone) { MoveCursor(5); return true; }
            break;
        case NavCommand::Previous:
            if (!mDone) { MoveCursor(-5); return true; }
            break;
        case NavCommand::Confirm: // 手柄 A / 回车：勾选或取消当前行（可连续标记多行）
            if (!mDone) { ToggleCursor(); return true; }
            break;
        case NavCommand::Menu: // 手柄 Start / F1：确认出售已勾选的物品
            if (!mDone) {
                if (SelectedCount() > 0) {
                    Confirm();
                } else {
                    play_sound(kSoundWarning);
                    SetHint(i18n::pick("还没有勾选任何物品：先按 A 勾选要出售的行。", "還沒有勾選任何物品：先按 A 勾選要出售的行。",
                        "Nothing selected yet: press A to check the rows you want to sell.", "まだ何も選択されていません：A で売る行を選んでください。"));
                }
                return true;
            }
            break;
        case NavCommand::Cancel: // 手柄 B / Esc：返回商店
            if (!mDone) { Cancel(); return true; }
            break;
        default:
            break;
        }
        return WindowSmall::handle_nav_command(event, cmd);
    }

private:
    int SelectedCount() const {
        int n = 0;
        for (uint8_t s : mSelected) n += s ? 1 : 0;
        return n;
    }

    uint64_t SelectedTotal() const {
        uint64_t total = 0;
        for (size_t i = 0; i < mItems.size() && i < mSelected.size(); ++i) {
            if (!mSelected[i]) continue;
            total += static_cast<uint64_t>(mItems[i].price) * static_cast<uint64_t>(mItems[i].quantity);
        }
        return total;
    }

    void SetDefaultHint() {
        SetHint(i18n::pick("方向键 移动光标　·　A 勾选/取消（可多行）　·　Start 确认出售　·　B 返回",
            "方向鍵 移動游標　·　A 勾選/取消（可多行）　·　Start 確認出售　·　B 返回",
            "D-pad: move　·　A: check/uncheck　·　Start: sell selected　·　B: back",
            "方向キー：移動　·　A：選択/解除　·　Start：売却　·　B：戻る"));
    }

    void SetHint(const char* text) {
        if (mHint != nullptr) mHint->SetInnerRML(escape(text));
    }

    void ParsePayload(const std::string& payload) {
        size_t start = 0;
        while (start <= payload.size()) {
            const size_t nl = payload.find('\n', start);
            std::string line = payload.substr(start, nl == std::string::npos ? std::string::npos : nl - start);
            if (!line.empty() && line.back() == '\r') line.pop_back();
            start = nl == std::string::npos ? payload.size() + 1 : nl + 1;
            if (line.empty()) continue;
            const auto p = split_tabs(line);
            if (p.empty()) continue;
            if (p[0] == "M" && p.size() >= 2) {
                mMoney = static_cast<uint32_t>(std::strtoul(p[1].c_str(), nullptr, 10));
            } else if (p[0] == "S" && p.size() >= 2) {
                mShopTitle = p[1];
            } else if (p[0] == "I" && p.size() >= 5) {
                SellEntry e;
                e.key = static_cast<uint32_t>(std::strtoul(p[1].c_str(), nullptr, 10));
                e.price = static_cast<uint32_t>(std::strtoul(p[2].c_str(), nullptr, 10));
                e.quantity = std::max(1, std::atoi(p[3].c_str()));
                e.name = p[4];
                mItems.push_back(std::move(e));
            }
        }
    }

    void RefreshRow(size_t index) {
        if (index >= mRows.size() || index >= mSelected.size()) return;
        const RowRefs& r = mRows[index];
        const bool on = mSelected[index] != 0;
        const bool cur = index == mCursor;
        if (r.cursor != nullptr) r.cursor->SetInnerRML(cur ? "▶" : "");
        if (r.mark != nullptr) {
            r.mark->SetInnerRML(on ? "[X]" : "[  ]");
            r.mark->SetProperty("color", on ? "#D6FFA8" : "#6F7F9A");
        }
        if (r.row != nullptr) {
            r.row->SetProperty("background-color",
                on ? (cur ? "rgba(126,178,92,48%)" : "rgba(126,178,92,28%)")
                   : (cur ? "rgba(120,150,210,28%)" : "rgba(12,18,22,55%)"));
            r.row->SetProperty("border-color", cur ? "#FFE28A" : (on ? "#B7E08A" : "rgba(136,168,112,32%)"));
        }
        if (r.price != nullptr) r.price->SetProperty("color", on ? "#FFE28A" : "#C9B990");
    }

    void RefreshSummary() {
        if (mTotalLabel != nullptr) mTotalLabel->SetInnerRML(escape(i18n::pick("出售合计：", "出售合計：", "Sell Total: ", "売却合計：")));
        if (mTotalValue != nullptr) mTotalValue->SetInnerRML(std::to_string(static_cast<unsigned long long>(SelectedTotal())));
        if (mTotalUnit != nullptr) mTotalUnit->SetInnerRML("G");
        if (mMoneyLabel != nullptr) mMoneyLabel->SetInnerRML(escape(i18n::pick("所持金：", "所持金：", "Money: ", "所持金：")));
        if (mMoneyValue != nullptr) mMoneyValue->SetInnerRML(std::to_string(static_cast<unsigned long long>(mMoney)) + " G");
        if (mListCaption != nullptr) {
            mListCaption->SetInnerRML(escape(i18n::pick("可出售物品：", "可出售物品：", "Sellable items: ", "売却可能な物：")) +
                std::to_string(mItems.size()) + i18n::pick(" 种", " 種", "", " 種"));
        }
        if (mSelCaption != nullptr) {
            mSelCaption->SetInnerRML(escape(i18n::pick("已勾选 ", "已勾選 ", "Checked ", "選択 ")) +
                std::to_string(SelectedCount()) + " / " + std::to_string(mItems.size()));
        }
        RefreshDetail();
    }

    void RefreshDetail() {
        if (mDetail == nullptr) return;
        if (mItems.empty() || mCursor >= mItems.size()) {
            mDetail->SetInnerRML(escape(i18n::pick("请选择要出售的物品。", "請選擇要出售的物品。", "Select an item to sell.", "売る物を選んでください。")));
            return;
        }
        const SellEntry& it = mItems[mCursor];
        std::string s = "▶ " + escape(it.name);
        s += i18n::pick("　单价 ", "　單價 ", "　Unit ", "　単価 ");
        s += std::to_string(static_cast<unsigned long long>(it.price)) + " G";
        if (it.quantity > 1) {
            s += " × " + std::to_string(it.quantity);
            s += i18n::pick("　小计 ", "　小計 ", "　Subtotal ", "　小計 ");
            s += std::to_string(static_cast<unsigned long long>(it.price) * static_cast<unsigned long long>(it.quantity)) + " G";
        }
        mDetail->SetInnerRML(s);
    }

    void MoveCursor(int delta) {
        if (mDone || mItems.empty()) return;
        const int n = static_cast<int>(mItems.size());
        const int next = std::clamp(static_cast<int>(mCursor) + delta, 0, n - 1);
        if (next == static_cast<int>(mCursor)) return;
        const size_t old = mCursor;
        mCursor = static_cast<size_t>(next);
        play_sound(kSoundItemFocus);
        RefreshRow(old);
        RefreshRow(mCursor);
        RefreshSummary();
        if (mCursor < mRows.size() && mRows[mCursor].row != nullptr)
            mRows[mCursor].row->ScrollIntoView(false);
    }

    void ToggleCursor() {
        if (mDone || mItems.empty() || mCursor >= mSelected.size()) return;
        mSelected[mCursor] = mSelected[mCursor] ? 0 : 1;
        play_sound(kSoundClick);
        RefreshRow(mCursor);
        RefreshSummary();
        SetDefaultHint();
    }

    void RowClick(size_t index) {
        if (mDone || index >= mItems.size()) return;
        if (mCursor != index) {
            const size_t old = mCursor;
            mCursor = index;
            RefreshRow(old);
        }
        ToggleCursor();
    }

    void ToggleAll() {
        if (mDone || mItems.empty()) return;
        const bool all = SelectedCount() == static_cast<int>(mItems.size());
        std::fill(mSelected.begin(), mSelected.end(), all ? 0 : 1);
        play_sound(kSoundClick);
        for (size_t i = 0; i < mRows.size(); ++i) RefreshRow(i);
        RefreshSummary();
    }

    void Confirm() {
        if (mDone) return;
        if (SelectedCount() == 0) {
            play_sound(kSoundWarning);
            SetHint(i18n::pick("还没有勾选任何物品：先按 A 勾选要出售的行。", "還沒有勾選任何物品：先按 A 勾選要出售的行。",
                "Nothing selected yet: press A to check the rows you want to sell.", "まだ何も選択されていません：A で売る行を選んでください。"));
            return;
        }
        std::string result;
        for (size_t i = 0; i < mItems.size() && i < mSelected.size(); ++i) {
            if (!mSelected[i]) continue;
            result += std::to_string(mItems[i].key) + "\t" + std::to_string(mItems[i].quantity) + "\n";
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

    std::string mShopTitle;
    uint32_t mMoney = 0;
    std::vector<SellEntry> mItems;
    std::vector<uint8_t> mSelected;
    std::vector<RowRefs> mRows;
    std::vector<std::unique_ptr<ControlledButton>> mButtons;
    Rml::Element* mTotalLabel = nullptr;
    Rml::Element* mTotalValue = nullptr;
    Rml::Element* mTotalUnit = nullptr;
    Rml::Element* mMoneyLabel = nullptr;
    Rml::Element* mMoneyValue = nullptr;
    Rml::Element* mDetail = nullptr;
    Rml::Element* mHint = nullptr;
    Rml::Element* mListCaption = nullptr;
    Rml::Element* mSelCaption = nullptr;
    Rml::Element* mPane = nullptr;
    size_t mCursor = 0;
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
