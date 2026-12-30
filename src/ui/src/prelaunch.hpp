#pragma once

#include "button.hpp"
#include "document.hpp"

#include <string>

namespace ui {

class Prelaunch final : public Document {
public:
    Prelaunch();

    void show() override;
    void hide(bool close) override;
    void update() override;
    bool focus() override;
    bool visible() const override;
    bool permanent() const override { return true; }
    bool obscures_game() const override { return true; }

    void rebuild_text();

protected:
    bool handle_nav_command(Rml::Event& event, NavCommand cmd) override;

private:
    void build_menu_buttons();
    void update_status();
    void update_prompt_bar();

    Rml::Element* mRoot = nullptr;
    Rml::Element* mMenuList = nullptr;
    Rml::Element* mPromptBar = nullptr;
    Rml::Element* mRomStatus = nullptr;
    Rml::Element* mRomStatusLabel = nullptr;
    Rml::Element* mRomDetail = nullptr;
    Rml::Element* mServerStatus = nullptr;
    Rml::Element* mEyebrow = nullptr;
    Rml::Element* mTitleText = nullptr;
    Rml::Element* mVersion = nullptr;
    Rml::Element* mChangelogButton = nullptr;

    std::unique_ptr<Button> mPlayButton;
    std::unique_ptr<Button> mRoguelikeButton;
    std::unique_ptr<Button> mOnlineButton;
    std::unique_ptr<Button> mSettingsButton;
    std::unique_ptr<Button> mStyleButton;
    std::unique_ptr<Button> mSelectRomButton;
    std::unique_ptr<Button> mQuitButton;
    std::unique_ptr<Button> mCreditsButton;

    int mLastLang = -1;
    int mLastRunning = -1;
    int mLastRomReady = -1;
    int mLastServerOnline = -99;
    int mLastServerPingMs = -99;
    uint64_t mLastPromptRev = 0;
    int mLastPromptRunning = -1;
    int mLastPromptLang = -1;
    std::string mLastRomLabel;
    bool mHiding = false;
    uint64_t mHideStartMs = 0;
};

}  // namespace ui
