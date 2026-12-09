#include "ui_i18n.hpp"

namespace ui::i18n {

const char* pick(const char* zhCn, const char* zhTw, const char* en, const char* ja) noexcept {
    switch (current_lang()) {
    case Lang::ZhCn: return zhCn;
    case Lang::ZhTw: return zhTw;
    case Lang::En: return en;
    case Lang::Ja: return ja;
    default: return zhCn;
    }
}

const char* lang_display(int langIndex) noexcept {
    switch (langIndex) {
    case 0: return "简体中文";
    case 1: return "繁體中文";
    case 2: return "English";
    case 3: return "日本語";
    default: return "简体中文";
    }
}

}  // namespace ui::i18n
