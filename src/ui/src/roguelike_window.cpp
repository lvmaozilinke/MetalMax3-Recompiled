// Roguelike expedition overlay (full-screen, host-driven RML fragment).
#include "roguelike_window.hpp"

#include "app.hpp"
#include "host.hpp"
#include "input.hpp"
#include "mm3_ui_api.h"
#include "sound.hpp"
#include "ui.hpp"

#include <RmlUi/Core.h>

#include <cctype>
#include <mutex>
#include <utility>

namespace ui {
namespace {

struct RoguelikeState {
    std::mutex mutex;
    std::string markup;
    std::uint64_t revision = 0;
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
constexpr const char* kFallbackMarkup = R"RML(
<div class="rl-shell">
    <div class="rl-topbar">
        <div class="rl-brand"><span class="rl-brand-mark">MM3</span><span>肉鸽远征</span><span class="rl-brand-sub">ROGUELIKE EXPEDITION</span></div>
        <div class="rl-resources">
            <span class="rl-chip"><span class="rl-muted">金币</span><span class="rl-gold">120</span></span>
            <span class="rl-chip"><span class="rl-muted">生命</span><span class="rl-hp">86 / 100</span></span>
            <span class="rl-chip"><span class="rl-muted">护甲</span><span class="rl-armor">24</span></span>
            <button class="rl-btn rl-btn-ghost rl-btn-small" data-roguelike="close">关闭</button>
        </div>
    </div>
    <div class="rl-body">
        <div class="rl-side">
            <div class="rl-panel">
                <div class="rl-panel-title">远征档案</div>
                <div class="rl-stat-row"><span class="rl-stat-label">当前区域</span><span class="rl-stat-value">废铁回廊</span></div>
                <div class="rl-stat-row"><span class="rl-stat-label">生命</span><span class="rl-stat-value rl-hp">86 / 100</span></div>
                <div class="rl-bar"><div class="rl-bar-fill rl-hp" style="width: 86%;"></div></div>
                <div class="rl-stat-row"><span class="rl-stat-label">护甲</span><span class="rl-stat-value rl-armor">24 / 50</span></div>
                <div class="rl-bar"><div class="rl-bar-fill rl-armor" style="width: 48%;"></div></div>
                <div class="rl-stat-row"><span class="rl-stat-label">弹药</span><span class="rl-stat-value rl-gold">32 / 50</span></div>
                <div class="rl-bar"><div class="rl-bar-fill rl-gold" style="width: 64%;"></div></div>
            </div>
            <div class="rl-panel">
                <div class="rl-panel-title">战利品</div>
                <div class="rl-list">
                    <div class="rl-item"><div class="rl-item-title">生锈的齿轮</div><div class="rl-item-desc">可拆解为 3 个废铁。</div></div>
                    <div class="rl-item"><div class="rl-item-title">猎人徽章</div><div class="rl-item-desc">下一场战斗先手 +1。</div></div>
                    <div class="rl-item"><div class="rl-item-title">裂开的燃料罐</div><div class="rl-item-desc">战斗胜利后额外恢复 4 点弹药。</div></div>
                </div>
            </div>
        </div>
        <div class="rl-main">
            <div class="rl-panel">
                <div class="rl-big-title">肉鸽远征 · 待命中</div>
                <div class="rl-route"><span class="rl-tag">第 1 层</span><span class="rl-muted">→</span><span class="rl-tag">废铁回廊</span><span class="rl-muted">→</span><span class="rl-tag rl-danger">首领：锈蚀巨像</span></div>
                <div class="rl-stage">远征队正在回收战车残骸。接入宿主数据后，这里会显示当前房间、事件与战斗情报。</div>
                <div class="rl-grid">
                    <button class="rl-choice-card" data-roguelike="fallback:recon">
                        <span class="rl-choice-icon">侦</span>
                        <span class="rl-choice-title">侦察前路</span>
                        <span class="rl-choice-desc">花 1 点行动力查看下一房间与敌人配置，并标记一条安全路线。</span>
                        <span class="rl-choice-tag">行动 · 消耗 1</span>
                    </button>
                    <button class="rl-choice-card" data-roguelike="fallback:rest">
                        <span class="rl-choice-icon">整</span>
                        <span class="rl-choice-title">整备战车</span>
                        <span class="rl-choice-desc">恢复 25% 生命，护甲补满，并清除一层负面状态。</span>
                        <span class="rl-choice-tag">休整 · 安全</span>
                    </button>
                    <button class="rl-choice-card" data-roguelike="close">
                        <span class="rl-choice-icon">撤</span>
                        <span class="rl-choice-title">撤离远征</span>
                        <span class="rl-choice-desc">结束本次远征并返回大世界，保留已获得的战利品。</span>
                        <span class="rl-choice-tag rl-danger">危险 · 放弃剩余奖励</span>
                    </button>
                </div>
            </div>
        </div>
    </div>
</div>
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
    listen(Rml::EventId::Click, [this](Rml::Event& event) { on_click(event); });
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
    return copy;
}

void RoguelikeWindow::apply_content(const Snapshot& stateSnapshot) {
    if (mMount == nullptr) {
        return;
    }
    if (mHasApplied && mAppliedRevision == stateSnapshot.revision) {
        return;
    }
    mHasApplied = true;
    mAppliedRevision = stateSnapshot.revision;
    if (stateSnapshot.hasMarkup) {
        mMount->SetInnerRML(stateSnapshot.markup);
    } else {
        mMount->SetInnerRML(Rml::String(kFallbackMarkup));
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
    apply_content(s);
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
        }
        publish_open(!mClosed && !mPendingClose);
        return;
    }
    apply_content(s);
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
    if (cmd == NavCommand::Cancel || cmd == NavCommand::Menu) {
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
            request_close();
            return;
        }
        const std::string payload = command;
        app().emit(MM3_ACT_ROGUELIKE, 0, payload.c_str());
        return;
    }
}

void RoguelikeWindow::request_close() {
    if (mClosed || mPendingClose) {
        return;
    }
    play_sound(kSoundWindowClose);
    pop();
}

}  // namespace ui
