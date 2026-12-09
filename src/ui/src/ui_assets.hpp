#pragma once

#include <cstddef>
#include <string_view>

namespace ui {

struct Asset {
    const char* path;
    const unsigned char* data;
    std::size_t size;
};

extern const Asset kAssets[];
extern const std::size_t kAssetCount;

inline const Asset* find_asset(std::string_view path) noexcept {
    for (std::size_t i = 0; i < kAssetCount; ++i) {
        if (path == kAssets[i].path) {
            return &kAssets[i];
        }
    }
    return nullptr;
}

}  // namespace ui
