// Roguelike expedition overlay (full-screen, host-driven RML fragment).
#include "roguelike_window.hpp"

#include "app.hpp"
#include "host.hpp"
#include "input.hpp"
#include "mm3_ui_api.h"
#include "sound.hpp"
#include "ui.hpp"

#include <RmlUi/Core.h>
#include <RmlUi/Core/Elements/ElementFormControlInput.h>
#include <SDL3/SDL.h>

#include <cctype>
#include <mutex>
#include <utility>

namespace ui {
namespace {

struct RoguelikeState {
    std::mutex mutex;
    std::string markup;
    std::uint64_t revision = 0;
    std::string focusedCommand;
    std::uint64_t focusRevision = 0;
    bool visible = true;
    // Mirrors whether a RoguelikeWindow is currently displayed (or covered) in the UI stack.
    // Maintained on the UI thread and read by mm3_ui_is_roguelike_open() from any thread.
    bool open = false;
    // Number of live RoguelikeWindow instances. A closed window can briefly coexist with its
    // replacement during pop_to_or_push; its destructor must not clear the new window's state.
    int live = 0;
};

RoguelikeState& state() {
    static RoguelikeState s;
    return s;
}

void publish_open(bool open) {
    auto& s = state();
    std::lock_guard lock(s.mutex);
    s.open = open;
}

constexpr const char* kDocumentSource = R"RML(
<rml>
<head>
    <link type="text/rcss" href="res/rml/theme.rcss" />
    <link type="text/rcss" href="res/rml/roguelike.rcss" />
</head>
<body>
    <div id="roguelike-mount"></div>
</body>
</rml>
)RML";

// Shown until the host publishes its first markup fragment (and whenever it publishes an
// empty one). It doubles as a reference for the expected class names and data attributes.
// Shown briefly until the host publishes a snapshot-backed original-data page.
constexpr const char* kFallbackMarkup = R"RML(
<div class="rl-shell"><div class="rl-loading">正在读取原版游戏数据…</div></div>
)RML";

std::string trim_command(const Rml::String& raw) {
    std::size_t begin = 0;
    std::size_t end = raw.size();
    const auto is_space = [](unsigned char c) {
        return std::isspace(c) != 0;
    };
    while (begin < end && is_space(static_cast<unsigned char>(raw[begin]))) {
        ++begin;
    }
    while (end > begin && is_space(static_cast<unsigned char>(raw[end - 1]))) {
        --end;
    }
    return raw.substr(begin, end - begin);
}

bool attribute_marks_disabled(const Rml::Element& element) {
    if (element.HasAttribute("disabled")) {
        return true;
    }
    if (element.GetAttribute<Rml::String>("aria-disabled", "") == "true") {
        return true;
    }
    return element.IsClassSet("rl-disabled");
}

// Diff the gm-focused class over the existing DOM only; never rebuilds markup.
// The element whose data-focus-cmd matches the focused command is reported through firstMatch.
void apply_focus_recursive(Rml::Element* element, const std::string& target, Rml::Element*& firstMatch) {
    if (element == nullptr) {
        return;
    }
    const int childCount = element->GetNumChildren();
    for (int i = 0; i < childCount; ++i) {
        Rml::Element* child = element->GetChild(i);
        if (child == nullptr) {
            continue;
        }
        if (child->HasAttribute("data-focus-cmd")) {
            const std::string cmd = trim_command(child->GetAttribute<Rml::String>("data-focus-cmd", ""));
            const bool wanted = !target.empty() && cmd == target;
            if (child->IsClassSet("gm-focused") != wanted) {
                child->SetClass("gm-focused", wanted);
            }
            if (wanted && firstMatch == nullptr) {
                firstMatch = child;
            }
        }
        apply_focus_recursive(child, target, firstMatch);
    }
}

}  // namespace

void roguelike_set_markup(std::string markup) {
    auto& s = state();
    std::lock_guard lock(s.mutex);
    if (s.markup == markup) {
        return;
    }
    s.markup = std::move(markup);
    ++s.revision;
    if (s.revision == 0) {
        s.revision = 1;
    }
}

void roguelike_set_visible(bool visible) {
    auto& s = state();
    std::lock_guard lock(s.mutex);
    s.visible = visible;
}

void roguelike_set_focus(std::string command) {
    auto& s = state();
    std::lock_guard lock(s.mutex);
    if (s.focusedCommand == command) {
        return;
    }
    s.focusedCommand = std::move(command);
    ++s.focusRevision;
    if (s.focusRevision == 0) {
        s.focusRevision = 1;
    }
}

// sound.cpp 的 play_sound 当前不共享可变状态（noexcept 空实现），可直接从调用线程播放；
// 后续接入宿主音频混音器时也应保持该函数线程安全。
void roguelike_play_sound(int32_t soundKind) {
    switch (soundKind) {
    case 0: play_sound(kSoundClick); break;
    case 1: play_sound(kSoundItemFocus); break;
    case 2: play_sound(kSoundItemEnable); break;
    case 3: play_sound(kSoundPlay); break;
    case 4: play_sound(kSoundWarning); break;
    case 5: play_sound(kSoundTabChanged); break;
    default: break;
    }
}

bool roguelike_visible_requested() noexcept {
    auto& s = state();
    std::lock_guard lock(s.mutex);
    return s.visible;
}

bool roguelike_is_open() noexcept {
    auto& s = state();
    std::lock_guard lock(s.mutex);
    return s.open;
}

void roguelike_open() {
    if (!host::is_initialized()) {
        return;
    }
    pop_to_or_push<RoguelikeWindow>([](RoguelikeWindow&) {});
}

RoguelikeWindow::RoguelikeWindow() : Document(kDocumentSource, false, DocumentScope::Window) {
    {
        auto& s = state();
        std::lock_guard lock(s.mutex);
        ++s.live;
    }
    if (mDocument == nullptr) {
        return;
    }
    mMount = mDocument->GetElementById("roguelike-mount");
#if defined(__ANDROID__) || defined(MM3_UI_ANDROID)
    if (mMount != nullptr) {
        mMount->SetClass("android", true);
    }
#endif
    listen(Rml::EventId::Click, [this](Rml::Event& event) { on_click(event); });
    // RmlUi 6.3 对每次插入/删除都会派发 Change；只有单行输入框回车时 linebreak 才为 true。
    // 仅在回车提交时上送，避免每次按键重建整页（会替换输入框导致中文输入丢焦点）。
    listen(Rml::EventId::Change, [this](Rml::Event& event) { on_change(event); });
    apply_content(snapshot());
}

RoguelikeWindow::~RoguelikeWindow() {
    auto& s = state();
    std::lock_guard lock(s.mutex);
    if (s.live > 0) {
        --s.live;
    }
    if (s.live == 0) {
        s.open = false;
    }
}

RoguelikeWindow::Snapshot RoguelikeWindow::snapshot() {
    auto& s = state();
    std::lock_guard lock(s.mutex);
    Snapshot copy;
    copy.markup = s.markup;
    copy.revision = s.revision;
    copy.visible = s.visible;
    copy.hasMarkup = !s.markup.empty();
    copy.focusedCommand = s.focusedCommand;
    copy.focusRevision = s.focusRevision;
    return copy;
}

void RoguelikeWindow::apply_content(const Snapshot& stateSnapshot) {
    if (mMount == nullptr) {
        return;
    }
    if (mHasApplied && mAppliedRevision == stateSnapshot.revision) {
        return;
    }
    clear_pending_confirm(false);
    mHasApplied = true;
    mAppliedRevision = stateSnapshot.revision;
    if (stateSnapshot.hasMarkup) {
        mMount->SetInnerRML(stateSnapshot.markup);
    } else {
        mMount->SetInnerRML(Rml::String(kFallbackMarkup));
    }
    // Fresh DOM: gm-focused classes must be reapplied without touching the fragment again.
    mHasAppliedFocus = false;
}

void RoguelikeWindow::apply_focus(const Snapshot& stateSnapshot) {
    if (mMount == nullptr) {
        return;
    }
    const bool revisionChanged = mFocusObserved && mAppliedFocusRevision != stateSnapshot.focusRevision;
    if (mHasAppliedFocus && !revisionChanged) {
        return;
    }
    const std::string target = trim_command(stateSnapshot.focusedCommand);
    Rml::Element* firstMatch = nullptr;
    apply_focus_recursive(mMount, target, firstMatch);
    mHasAppliedFocus = true;
    mFocusObserved = true;
    mAppliedFocusRevision = stateSnapshot.focusRevision;
    if (revisionChanged && firstMatch != nullptr && !mClosed && !mVisibilityHidden && !mCovered &&
        Document::visible()) {
        play_sound(kSoundItemFocus);
    }
}

void RoguelikeWindow::show() {
    const Snapshot s = snapshot();
    if (!s.visible) {
        mVisibilityHidden = true;
        publish_open(false);
        return;
    }
    mVisibilityHidden = false;
    mCovered = false;
    Document::show();
    if (!mOpenSoundPlayed) {
        mOpenSoundPlayed = true;
        play_sound(kSoundWindowOpen);
    }
    apply_content(s);
    apply_focus(s);
    publish_open(!mClosed && !mPendingClose);
}

void RoguelikeWindow::hide(bool close) {
    Document::hide(close);
    if (close) {
        publish_open(false);
    }
    // Being covered by another document is not a visibility request from the host.
    if (close || !mCovered) {
        mVisibilityHidden = true;
    }
}

void RoguelikeWindow::cover() {
    mCovered = true;
    mWasVisible = visible();
    hide(false);
}

void RoguelikeWindow::uncover() {
    mCovered = false;
    if (mWasVisible) {
        show();
    } else {
        focus();
    }
}

void RoguelikeWindow::update() {
    if (mClosed || mDocument == nullptr) {
        publish_open(false);
        return;
    }
    const Snapshot s = snapshot();
    if (!s.visible) {
        if (!mVisibilityHidden) {
            mVisibilityHidden = true;
            if (!mCovered) {
                Document::hide(false);
            }
        }
        publish_open(false);
        return;
    }
    if (mVisibilityHidden) {
        mVisibilityHidden = false;
        if (!mCovered) {
            Document::show();
            apply_content(s);
            apply_focus(s);
        }
        publish_open(!mClosed && !mPendingClose);
        return;
    }
    apply_content(s);
    apply_focus(s);
#if defined(__ANDROID__) || defined(MM3_UI_ANDROID)
    if (!mPendingConfirmCmd.empty() && (SDL_GetTicks() - mPendingConfirmMs) > 4000) {
        clear_pending_confirm(true);
    }
#endif
    publish_open(!mClosed && !mPendingClose);
}

bool RoguelikeWindow::focus() {
    if (mClosed || mVisibilityHidden || mDocument == nullptr) {
        return false;
    }
    if (!Document::visible()) {
        return false;
    }
    if (has_focus()) {
        return true;
    }
    return mDocument->Focus(true);
}

bool RoguelikeWindow::active() const {
    return !mVisibilityHidden && Document::active();
}

bool RoguelikeWindow::handle_nav_command(Rml::Event& event, NavCommand cmd) {
    if (cmd == NavCommand::Cancel) {
        // 避免 RmlUi Cancel 与手柄确认/返回键冲突导致误关外部 UI，统一由宿主控制关闭。
        event.StopPropagation();
        return true;
    }
    if (cmd == NavCommand::Menu) {
        request_close();
        return true;
    }
    return Document::handle_nav_command(event, cmd);
}

void RoguelikeWindow::on_click(Rml::Event& event) {
    Rml::Element* target = event.GetTargetElement();
    for (Rml::Element* element = target; element != nullptr && element != mDocument;
         element = element->GetParentNode()) {
        if (element->GetOwnerDocument() != mDocument) {
            break;
        }
        if (!element->HasAttribute("data-roguelike")) {
            continue;
        }
        if (attribute_marks_disabled(*element)) {
            return;
        }
        const std::string command = trim_command(element->GetAttribute<Rml::String>("data-roguelike", ""));
        if (command.empty()) {
            return;
        }
        event.StopPropagation();
        if (command == "close") {
            clear_pending_confirm(true);
            request_close();
            return;
        }
#if defined(__ANDROID__) || defined(MM3_UI_ANDROID)
        // 安卓触屏防误触：爬塔路线节点、战利品三选一、选择起始身份、奇遇抉择及战车替换/放弃操作需 4 秒内二次点击确认。
        const bool needsConfirm =
            command.rfind("orig_event:", 0) == 0 ||
            command.rfind("orig_reward:", 0) == 0 ||
            command.rfind("orig_apply_starter:", 0) == 0 ||
            command.rfind("orig_choice:", 0) == 0 ||
            command.rfind("orig_veh_replace:", 0) == 0 ||
            command == "orig_veh_discard";
        if (needsConfirm) {
            const std::uint64_t now = SDL_GetTicks();
            const bool samePending = (!mPendingConfirmCmd.empty() && mPendingConfirmCmd == command &&
                                      (now - mPendingConfirmMs) <= 4000);
            if (!samePending) {
                clear_pending_confirm(true);
                mPendingConfirmCmd = command;
                mPendingConfirmMs = now;
                // 若外层 .gm-card 与内层 .gm-cta 按钮带相同 data-roguelike 命令，统一高亮最外层卡片。
                Rml::Element* highlightEl = element;
                for (Rml::Element* anc = element->GetParentNode();
                     anc != nullptr && anc != mDocument;
                     anc = anc->GetParentNode()) {
                    if (anc->GetOwnerDocument() != mDocument) {
                        break;
                    }
                    if (!anc->HasAttribute("data-roguelike")) {
                        continue;
                    }
                    const std::string ancCmd =
                        trim_command(anc->GetAttribute<Rml::String>("data-roguelike", ""));
                    if (ancCmd == command) {
                        highlightEl = anc;
                    }
                }
                mPendingConfirmEl = highlightEl;
                highlightEl->SetClass("gm-confirm-pending", true);
                Rml::Element* labelTarget = nullptr;
                Rml::ElementList stateEls;
                highlightEl->GetElementsByClassName(stateEls, "gm-sn-state");
                if (!stateEls.empty() && stateEls[0] != nullptr) {
                    labelTarget = stateEls[0];
                } else {
                    Rml::ElementList ctaEls;
                    highlightEl->GetElementsByClassName(ctaEls, "gm-cta");
                    if (!ctaEls.empty() && ctaEls[0] != nullptr) {
                        labelTarget = ctaEls[0];
                    } else if (highlightEl->IsClassSet("gm-cta") ||
                               highlightEl->GetTagName() == "button") {
                        labelTarget = highlightEl;
                    }
                }
                if (labelTarget != nullptr) {
                    mPendingConfirmLabelEl = labelTarget;
                    mPendingConfirmOrigLabel = labelTarget->GetInnerRML();
                    labelTarget->SetInnerRML("再点确认");
                }
                play_sound(kSoundItemFocus);
                return;
            }
            clear_pending_confirm(true);
            play_sound(kSoundPlay);
            const std::string payload = command;
            app().emit(MM3_ACT_ROGUELIKE, 0, payload.c_str());
            return;
        }
        clear_pending_confirm(true);
#endif
        if (command.rfind("orig_tab:", 0) == 0 || command.rfind("orig_shop_subtab:", 0) == 0) {
            play_sound(kSoundTabChanged);
        } else {
            play_sound(kSoundClick);
        }
        const std::string payload = command;
        app().emit(MM3_ACT_ROGUELIKE, 0, payload.c_str());
        return;
    }
}

void RoguelikeWindow::on_change(Rml::Event& event) {
    Rml::Element* target = event.GetTargetElement();
    if (target == nullptr || target == mMount) {
        return;
    }
    if (!event.GetParameter<bool>("linebreak", false)) {
        return;
    }
    const Rml::String path = target->GetAttribute<Rml::String>("data-roguelike-field", "");
    if (path.empty() || attribute_marks_disabled(*target)) {
        return;
    }
    Rml::String value = target->GetAttribute<Rml::String>("value", "");
    if (const auto* input = dynamic_cast<const Rml::ElementFormControlInput*>(target)) {
        value = input->GetValue();
    }
    event.StopPropagation();
    const std::string payload = "field:" + path + "|" + value;
    app().emit(MM3_ACT_ROGUELIKE, 0, payload.c_str());
}

void RoguelikeWindow::clear_pending_confirm(bool restoreDom) {
    if (restoreDom) {
        if (mPendingConfirmEl != nullptr) {
            mPendingConfirmEl->SetClass("gm-confirm-pending", false);
        }
        if (mPendingConfirmLabelEl != nullptr) {
            mPendingConfirmLabelEl->SetInnerRML(mPendingConfirmOrigLabel);
        }
    }
    mPendingConfirmCmd.clear();
    mPendingConfirmMs = 0;
    mPendingConfirmEl = nullptr;
    mPendingConfirmLabelEl = nullptr;
    mPendingConfirmOrigLabel.clear();
}

void RoguelikeWindow::request_close() {
    clear_pending_confirm(false);
    if (mClosed || mPendingClose) {
        return;
    }
    play_sound(kSoundWindowClose);
    pop();
}

}  // namespace ui
