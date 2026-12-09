#pragma once

#include "app.hpp"
#include <string>

namespace ui::i18n {

enum class Lang : int {
    ZhCn = 0,
    ZhTw = 1,
    En = 2,
    Ja = 3,
};

inline Lang current_lang() noexcept {
    int l = app().settings.language;
    if (l < 0 || l > 3) l = 0;
    return static_cast<Lang>(l);
}

const char* pick(const char* zhCn, const char* zhTw, const char* en, const char* ja) noexcept;
const char* lang_display(int langIndex) noexcept;

}  // namespace ui::i18n
