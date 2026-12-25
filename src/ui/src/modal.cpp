#include "modal.hpp"

#include "ui.hpp"

#include <algorithm>
#include <utility>

namespace ui {

namespace {

// 游戏对话框每段话都以中文左引号「开头；已有则不再重复添加。
Rml::String quote_game_dialog_lines(std::string_view text) {
    constexpr char kQuote[] = "\xE3\x80\x8C";  // U+300C 「
    Rml::String out;
    out.reserve(text.size() + 16);
    size_t start = 0;
    while (start <= text.size()) {
        const size_t end = text.find('\n', start);
        const std::string_view line = text.substr(start, (end == std::string_view::npos ? text.size() : end) - start);
        const bool has_quote = line.size() >= 3 && static_cast<unsigned char>(line[0]) == 0xE3 &&
                               static_cast<unsigned char>(line[1]) == 0x80 &&
                               static_cast<unsigned char>(line[2]) == 0x8C;
        if (!line.empty() && !has_quote) out += kQuote;
        out += line;
        if (end == std::string_view::npos) break;
        out += '\n';
        start = end + 1;
    }
    return out;
}

}  // namespace

Modal::Modal(Props props) : WindowSmall("modal"), mProps(std::move(props)) {
    if (!mProps.variant.empty()) {
        mRoot->SetClass(mProps.variant, true);
    }

    if (!mProps.layout.empty()) mDialog->SetInnerRML(mProps.layout);
    const auto slot = [](Rml::Element* parent, const char* tag) {
        if (auto* child = parent->QuerySelector(tag)) return child;
        return append(parent, tag);
    };
    auto* header = slot(mDialog, "modal-header");

    auto* title = slot(header, "modal-title");
    append_text(title, mProps.title);

    if (!mProps.icon.empty()) {
        auto* icon = append(header, "icon");
        icon->SetClass(mProps.icon, true);
    }

    auto* body = slot(mDialog, "modal-body");
    if (mProps.bodyText) {
        // 游戏对话框每段话都以「开头；其余弹窗保持原样。
        if (mProps.variant == "game-dialog") {
            const Rml::String quoted = quote_game_dialog_lines(*mProps.bodyText);
            body->SetInnerRML(escape_lines(quoted));
        } else {
            body->SetInnerRML(escape_lines(*mProps.bodyText));
        }
    } else {
        body->SetInnerRML(mProps.bodyRml);
    }

    mContentRoot = slot(mDialog, "modal-content");

    // 单个「继续」选项（宿主就是这么传的）按纯对白态处理，只显示倒三角、不显示文字按钮。
    const bool dialogueOnly = mProps.variant == "game-dialog" && mProps.actions.size() == 1 &&
        (mProps.actions.front().label.empty() || mProps.actions.front().label == "继续");
    mRoot->SetClass("dialogue-only", dialogueOnly);
    auto* actions = slot(mDialog, "modal-actions");
    if (mProps.isVertical) {
        actions->SetClass("vertical", true);
    }

    for (auto& action : mProps.actions) {
        add_action(std::move(action));
    }

    play_sound(kSoundWindowOpen);
}

void Modal::update() {
    if (mContentPane != nullptr) {
        mContentPane->update();
    }
    for (const auto& button : mButtons) {
        button->update();
    }
    if (mPendingAction) {
        auto action = std::exchange(mPendingAction, {});
        action(*this);
    }
    WindowSmall::update();
}

Pane& Modal::content_pane() {
    if (mContentPane == nullptr) {
        mContentRoot->SetClass("active", true);
        mContentPane = std::make_unique<Pane>(mContentRoot, Pane::Type::Uncontrolled);
    }
    return *mContentPane;
}

void Modal::add_action(ModalAction action) {
    auto* actions = mDialog->QuerySelector("modal-actions");
    // 对白态按钮只用来接收点击，文字必须为空，否则「继续」会和正文重叠。
    const Rml::String button_text = mRoot->IsClassSet("dialogue-only")
                                        ? Rml::String()
                                        : (action.icon.empty() ? action.label : Rml::String());
    auto btn = std::make_unique<ControlledButton>(
        actions, ControlledButton::Props{
                     .text = button_text,
                     .isDisabled = std::move(action.isDisabled),
                 });
    btn->root()->SetClass("modal-btn", true);
    if (mProps.variant == "game-dialog") {
        if (mRoot->IsClassSet("dialogue-only")) {
            append_text(append(btn->root(), "continue-marker"), "▼");
        } else {
            auto* marker = append(btn->root(), "choice-marker");
            marker->SetInnerRML("&#xE913;");
        }
    }
    if (!action.icon.empty()) {
        auto* icon = append(btn->root(), "icon");
        icon->SetClass(action.icon, true);
        append_text(btn->root(), action.label);
    }
    btn->on_pressed([this, callback = std::move(action.onPressed)] {
        if (!callback) {
            return;
        }
        if (mContentPane != nullptr) {
            mPendingAction = callback;
        } else {
            callback(*this);
        }
    });
    mButtons.push_back(std::move(btn));
}

void Modal::set_body(const Rml::String& bodyRml) {
    mDialog->QuerySelector("modal-body")->SetInnerRML(bodyRml);
}

void Modal::set_body_text(const Rml::String& bodyText) {
    set_text_content(mDialog->QuerySelector("modal-body"), bodyText);
}

void Modal::set_icon(const Rml::String& icon) {
    auto* iconElem = mDialog->QuerySelector("icon");
    if (icon.empty()) {
        if (iconElem != nullptr) {
            iconElem->GetParentNode()->RemoveChild(iconElem);
        }
        return;
    }
    if (iconElem == nullptr) {
        // The constructor only creates the icon element when Props.icon is set.
        iconElem = append(mDialog->QuerySelector("modal-header"), "icon");
    }
    iconElem->SetClassNames(icon);
}

bool Modal::focus_action(int index) {
    return index >= 0 && static_cast<size_t>(index) < mButtons.size() && mButtons[index]->focus();
}

bool Modal::focus() {
    if (mContentPane != nullptr && mContentPane->focus()) {
        return true;
    }
    for (const auto& button : mButtons) {
        if (button->focus()) {
            return true;
        }
    }
    return false;
}

void Modal::dismiss() {
    if (mProps.onDismiss) {
        mProps.onDismiss(*this);
        return;
    }
    pop();
}

bool Modal::handle_nav_command(Rml::Event& event, NavCommand cmd) {
    if (cmd == NavCommand::Cancel || cmd == NavCommand::Menu) {
        play_sound(kSoundWindowClose);
        dismiss();
        return true;
    }

    auto* target = event.GetTargetElement();
    if (mContentPane != nullptr && mContentPane->contains(target) && cmd == NavCommand::Down) {
        for (const auto& button : mButtons) {
            if (button->focus()) {
                play_sound(kSoundItemFocus);
                return true;
            }
        }
    }
    if (mContentPane != nullptr && cmd == NavCommand::Up &&
        std::ranges::any_of(
            mButtons, [target](const auto& button) { return button->contains(target); }) &&
        mContentPane->focus_last())
    {
        play_sound(kSoundItemFocus);
        return true;
    }

    int direction = 0;
    NavCommand prevCommand = mProps.isVertical ? NavCommand::Up : NavCommand::Left;
    NavCommand nextCommand = mProps.isVertical ? NavCommand::Down : NavCommand::Right;
    if (cmd == prevCommand) {
        direction = -1;
    } else if (cmd == nextCommand) {
        direction = 1;
    } else {
        return false;
    }

    for (int i = 0; i < static_cast<int>(mButtons.size()); ++i) {
        if (mButtons[i]->contains(target)) {
            for (int next = i + direction; next >= 0 && next < static_cast<int>(mButtons.size());
                next += direction)
            {
                if (mButtons[next]->focus()) {
                    play_sound(kSoundItemFocus);
                    return true;
                }
            }
            return false;
        }
    }
    return false;
}

}  // namespace ui
