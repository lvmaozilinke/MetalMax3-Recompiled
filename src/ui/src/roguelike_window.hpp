#pragma once

#include "document.hpp"

#include <cstdint>
#include <string>

namespace ui {

// Roguelike expedition overlay.
//
// The host drives the content as an RML fragment through the free functions below (or the
// equivalent C ABI wrappers). All three functions are thread-safe with respect to the UI
// thread: they only publish state, and the window applies it on the next show()/update().
//
//   roguelike_set_markup(fragment)  stage a new fragment for the mount point (#roguelike-mount)
//   roguelike_set_visible(bool)     hide/show the overlay without destroying its state
//   roguelike_open()                open (or bring back) the full-screen overlay
//   roguelike_is_open()             true while a non-closed overlay is displayed or covered
//                                   by another window (false after a local close / hide)
//   roguelike_set_focus(command)    publish the focused data-roguelike command; visible windows
//                                   diff only the gm-focused class on [data-focus-cmd] nodes
//   roguelike_play_sound(kind)      play one UI sound: 0=Click 1=ItemFocus 2=ItemEnable
//                                   3=Play 4=Warning 5=TabChanged
//
// Click delegation: any element carrying data-roguelike="<command>" emits
// MM3_ACT_ROGUELIKE with arg 0 and path "<command>", except data-roguelike="close" which
// plays the window-close sound and closes the window locally. ESC and the menu key (F1)
// also close the overlay locally.
void roguelike_set_markup(std::string markup);
void roguelike_set_visible(bool visible);
void roguelike_open();
bool roguelike_visible_requested() noexcept;
bool roguelike_is_open() noexcept;
void roguelike_set_focus(std::string command);
void roguelike_play_sound(int32_t soundKind);

class RoguelikeWindow final : public Document {
public:
    RoguelikeWindow();
    ~RoguelikeWindow() override;

    RoguelikeWindow(const RoguelikeWindow&) = delete;
    RoguelikeWindow& operator=(const RoguelikeWindow&) = delete;

    // Document
    void show() override;
    void hide(bool close) override;
    void update() override;
    bool focus() override;
    bool active() const override;
    void cover() override;
    void uncover() override;

    // Convenience mirrors of the free functions, kept for callers that already hold the window.
    void set_markup(const std::string& markup) { roguelike_set_markup(markup); }
    void set_visible(bool visible) { roguelike_set_visible(visible); }
    void open() { roguelike_open(); }

protected:
    bool handle_nav_command(Rml::Event& event, NavCommand cmd) override;

private:
    struct Snapshot {
        std::string markup;
        std::uint64_t revision = 0;
        bool visible = true;
        bool hasMarkup = false;
        std::string focusedCommand;
        std::uint64_t focusRevision = 0;
    };

    static Snapshot snapshot();
    void apply_content(const Snapshot& state);
    void apply_focus(const Snapshot& state);
    void on_click(Rml::Event& event);
    void on_change(Rml::Event& event);
    void request_close();
    void clear_pending_confirm(bool restoreDom = true);

    Rml::Element* mMount = nullptr;
    std::string mPendingConfirmCmd;
    std::uint64_t mPendingConfirmMs = 0;
    Rml::Element* mPendingConfirmEl = nullptr;
    Rml::Element* mPendingConfirmLabelEl = nullptr;
    std::string mPendingConfirmOrigLabel;
    std::uint64_t mAppliedRevision = 0;
    bool mHasApplied = false;
    // Focus diff state: mHasAppliedFocus means the gm-focused classes currently in the DOM
    // match mAppliedFocusRevision (reset whenever apply_content rebuilds the DOM).
    std::uint64_t mAppliedFocusRevision = 0;
    bool mHasAppliedFocus = false;
    bool mFocusObserved = false;
    bool mOpenSoundPlayed = false;
    // True while the overlay is hidden because the host requested visible=false.
    bool mVisibilityHidden = false;
    // True while another document is stacked on top of this one.
    bool mCovered = false;
};

}  // namespace ui
