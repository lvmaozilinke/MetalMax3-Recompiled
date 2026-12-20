// Android stand-in for RmlUi's Backends/RmlUi_Include_Vulkan.h.
//
// The upstream version defines VK_USE_PLATFORM_XCB_KHR whenever RMLUI_PLATFORM_UNIX is set, which would drag in
// X11/XCB headers that do not exist on Android. Everything else is identical: the vendored glad Vulkan declarations
// plus the Vulkan Memory Allocator, configured for dynamic (loader-resolved) functions.
#pragma once

#define VMA_STATIC_VULKAN_FUNCTIONS 0
#define VMA_DYNAMIC_VULKAN_FUNCTIONS 1

#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wall"
#pragma clang diagnostic ignored "-Wextra"
#pragma clang diagnostic ignored "-Wgnu-zero-variadic-macro-arguments"
#pragma clang diagnostic ignored "-Wnullability-completeness"

#include "RmlUi_Vulkan/vulkan.h"
#include "RmlUi_Vulkan/vk_mem_alloc.h"

#pragma clang diagnostic pop
