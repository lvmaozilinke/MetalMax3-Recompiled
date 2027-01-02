#pragma once

#include <RmlUi/Core.h>
#include <SDL3/SDL.h>
#include <cstdint>

namespace ui::host {

bool init(SDL_Window* window);
void shutdown();
bool is_initialized();

bool vk_init(void* vkInstance, void* vkPhysicalDevice, void* vkDevice, void* vkQueue, uint32_t queueFamily);
void vk_draw(void* vkCommandBuffer, void* vkImage, void* vkImageView, uint32_t vkFormat, uint32_t width, uint32_t height, uint32_t currentLayout);
void vk_deinit();
void vk_invalidate_framebuffers();
bool set_overlay_bitmap(int32_t slot, const uint8_t* rgba, int32_t width, int32_t height,
                      uint32_t x0, uint32_t y0, uint32_t x1, uint32_t y1);
void set_overlay_offset(int32_t slot, float offsetX, float offsetY);
void clear_overlay(int32_t slot);

Rml::Context* context();
SDL_Window* window();

struct WindowSize {
    int width = 0;
    int height = 0;
    float scale = 1.0f;
};
WindowSize window_size();

void set_ui_scale(float scale);
void forward_event(const SDL_Event& event);

enum class InputType { Text, Number };
void set_input_type(InputType type);
bool animations_enabled();

}  // namespace ui::host
