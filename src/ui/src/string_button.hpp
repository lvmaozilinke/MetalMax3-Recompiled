#pragma once

#include "select_button.hpp"

#include <RmlUi/Config/Config.h>

namespace ui {

class BaseStringButton : public BaseControlledSelectButton {
public:
    // 当前正在编辑的输入框数量；数据页据此暂停自动重绘，避免输入框被销毁导致闪烁。
    static int editing_count() { return s_editingCount; }
    static bool any_editing() { return s_editingCount > 0; }
    struct Props {
        Rml::String key;
        Rml::String type = "text";
        int maxLength = -1;
        bool setOnChange = false;
    };

    BaseStringButton(Rml::Element* parent, Props props);
    void update() override;
    void start_editing();
    void request_stop_editing(bool commit, bool refocusRoot);

protected:
    bool is_editing() { return mInputElem != nullptr; }
    bool handle_nav_command(NavCommand cmd) override;
    virtual void set_value(Rml::String value) = 0;
    virtual Rml::String input_value() { return format_value(); }

private:
    void focus_input();
    void stop_editing(bool commit = true, bool refocusRoot = false);

    Rml::ElementFormControlInput* mInputElem = nullptr;
    std::vector<std::unique_ptr<ScopedEventListener>> mInputListeners;
    Rml::String mType;
    int mMaxLength;
    static int s_editingCount;
    int mPendingInputFocusFrames = 0;
    bool mPendingStopEditing = false;
    bool mPendingCommit = true;
    bool mPendingRefocusRoot = false;
    bool mSetOnChange = false;
    Rml::String mOriginalValue;
};

class StringButton : public BaseStringButton {
public:
    struct Props {
        Rml::String key;
        std::function<Rml::String()> getValue;
        std::function<void(Rml::String)> setValue;
        std::function<bool()> isDisabled;
        std::function<bool()> isModified;
        int maxLength = -1;
        bool setOnChange = false;
    };

    StringButton(Rml::Element* parent, Props props);
    bool modified() const override;
    bool disabled() const override;

protected:
    Rml::String format_value() override { return mGetValue(); }
    void set_value(Rml::String value) override {
        if (mSetValue) {
            mSetValue(std::move(value));
        }
    }

private:
    std::function<Rml::String()> mGetValue;
    std::function<void(Rml::String)> mSetValue;
    std::function<bool()> mIsDisabled;
    std::function<bool()> mIsModified;
};

}  // namespace ui
