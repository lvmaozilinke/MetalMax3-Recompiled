#pragma once

#include "mm3_ui_api.h"

namespace ui::game_dialog {
bool open(uint64_t session, const char* title, const char* body,
    const Mm3DialogOption* options, int32_t count, Mm3DialogCallback onResult, bool centered = false, bool leftAligned = false);
void set_screen(uint32_t x0, uint32_t y0, uint32_t x1, uint32_t y1);
void close(uint64_t session);
void focus(uint64_t session, int32_t option);
void set_body(uint64_t session, const char* body);
}
