#include "host.hpp"

#include "rml_vk_renderer.hpp"
#include "ui_assets.hpp"

#include <RmlUi/Core.h>
#include <RmlUi/Core/Log.h>
#include "RmlUi_Platform_SDL.h"

#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <memory>
#include <mutex>
#include <unordered_map>
#include <string>
#include <vector>

#ifdef __ANDROID__
#include <android/log.h>
#endif

#include "mm3_ui_api.h"
#include "app.hpp"
#include <cmath>

namespace fs = std::filesystem;

// ROM portraits are dynamic resources. Keep them in memory, separate from user overrides.
static std::mutex portrait_mutex;
static std::unordered_map<std::string, std::vector<unsigned char>> portraits;

namespace {
bool is_icon_on_disk(const std::string& name) {
    if (name.find("..") != std::string::npos) return false;
    const char* base = SDL_GetBasePath();
    if (!base) return false;
    const auto baseDir = fs::u8path(base);
    std::error_code ec;
    for (auto folder : {"data/resources/static/icons/", "resources/static/icons/", "data/battle_menu/"}) {
        if (name.starts_with("eye_") && std::string_view(folder) == "data/battle_menu/") continue;
        auto file = baseDir / folder / fs::u8path(name);
        if (fs::exists(file, ec) && fs::is_regular_file(file, ec)) return true;
    }
    return false;
}

bool has_memory_portrait(const std::string& name) {
    if (!name.starts_with("eye_")) return false;
    std::lock_guard lock(portrait_mutex);
    return portraits.find(name) != portraits.end();
}
}

MM3_UI_API int mm3_ui_has_icon(const char* key) {
    if (!key || !*key) return 0;
    const std::string name = std::string(key) + ".png";
    if (is_icon_on_disk(name) || has_memory_portrait(name)) return 1;
    return ui::find_asset("res/static/icons/" + name) != nullptr;
}

MM3_UI_API void mm3_ui_set_portrait(int index, const unsigned char* png, int length) {
    if (index < 0 || index >= 16 || !png || length <= 0 || length > 65536) return;
    std::lock_guard lock(portrait_mutex);
    char name[16];
    std::snprintf(name, sizeof(name), "eye_%02d.png", index);
    portraits[name].assign(png, png + length);
}

namespace ui::host {
namespace {

std::string normalize_path(const std::string& path) {
    std::vector<std::string> parts;
    size_t pos = 0;
    while (pos <= path.size()) {
        size_t slash = path.find('/', pos);
        if (slash == std::string::npos) slash = path.size();
        const std::string part = path.substr(pos, slash - pos);
        if (part == "..") {
            if (!parts.empty()) parts.pop_back();
        } else if (!part.empty() && part != ".") {
            parts.push_back(part);
        }
        pos = slash + 1;
    }
    std::string out;
    for (const auto& p : parts) {
        if (!out.empty()) out += '/';
        out += p;
    }
    return out;
}

class EmbeddedFiles final : public Rml::FileInterface {
    struct Handle {
        const Asset* asset;
        std::vector<unsigned char> data;
        size_t pos;
    };

public:
    Rml::FileHandle Open(const Rml::String& path) override {
        const auto normalized = normalize_path(path);
        // External asset pack lookup (data/resources/...) takes precedence over
        // legacy override folders and any bundled fallback assets.
        constexpr std::string_view icons = "res/static/icons/";
        if (normalized.starts_with(icons)) {
            if (const char* base = SDL_GetBasePath()) {
                const auto name = normalized.substr(icons.size());
                for (auto folder : {"data/resources/static/icons/", "resources/static/icons/", "data/battle_menu/"}) {
                    if (name.starts_with("eye_") && std::string_view(folder) == "data/battle_menu/") continue;
                    auto file = fs::u8path(base) / folder / fs::u8path(name);
                    if (auto handle = open_disk(file)) return handle;
                }
            }
            if (const auto name = normalized.substr(icons.size()); name.starts_with("eye_")) {
                std::lock_guard lock(portrait_mutex);
                if (auto it = portraits.find(name); it != portraits.end())
                    return reinterpret_cast<Rml::FileHandle>(new Handle{nullptr, it->second, 0});
            }
            if (const auto* a = find_asset(normalized))
                return reinterpret_cast<Rml::FileHandle>(new Handle{a, {}, 0});
            return 0;
        }
        // External image & prompt packs: res/images/* and res/prompts/*
        for (const auto& [prefix, folders] : std::vector<std::pair<std::string_view, std::vector<const char*>>>{
                 {"res/images/", {"data/resources/images/", "resources/images/"}},
                 {"res/prompts/", {"data/resources/prompts/", "resources/prompts/"}},
             }) {
            if (normalized.starts_with(prefix)) {
                if (const char* base = SDL_GetBasePath()) {
                    const auto name = normalized.substr(prefix.size());
                    for (auto folder : folders) {
                        auto file = fs::u8path(base) / folder / fs::u8path(name);
                        if (auto handle = open_disk(file)) return handle;
                    }
                }
                break;
            }
        }
        const Asset* a = find_asset(normalized);
        if (a) return reinterpret_cast<Rml::FileHandle>(new Handle{a, {}, 0});

        // 运行时生成的槽位缩略图不在嵌入式资源里，按普通文件从磁盘读取。
        fs::path diskPath = fs::u8path(path);
        if (path.starts_with("data/battle_menu/") && path.find("..") == std::string::npos)
            if (const char* base = SDL_GetBasePath()) diskPath = fs::u8path(base) / diskPath;
        return open_disk(diskPath);
    }
    static Rml::FileHandle open_disk(const fs::path& diskPath) {
        std::error_code ec;
        if (fs::exists(diskPath, ec) && fs::is_regular_file(diskPath, ec)) {
            std::ifstream ifs(diskPath, std::ios::binary | std::ios::ate);
            if (ifs) {
                const std::streamsize sz = ifs.tellg();
                if (sz > 0 && sz <= 16 * 1024 * 1024) {
                    std::vector<unsigned char> data(static_cast<size_t>(sz));
                    ifs.seekg(0, std::ios::beg);
                    if (ifs.read(reinterpret_cast<char*>(data.data()), sz)) {
                        return reinterpret_cast<Rml::FileHandle>(new Handle{nullptr, std::move(data), 0});
                    }
                }
            }
        }
        return 0;
    }
    void Close(Rml::FileHandle file) override {
        delete reinterpret_cast<Handle*>(file);
    }
    size_t Read(void* buffer, size_t size, Rml::FileHandle file) override {
        auto* f = reinterpret_cast<Handle*>(file);
        const unsigned char* source = f->asset ? f->asset->data : f->data.data();
        const size_t total = f->asset ? f->asset->size : f->data.size();
        const size_t n = std::min(size, total - f->pos);
        std::memcpy(buffer, source + f->pos, n);
        f->pos += n;
        return n;
    }
    bool Seek(Rml::FileHandle file, long offset, int origin) override {
        auto* f = reinterpret_cast<Handle*>(file);
        const size_t total = f->asset ? f->asset->size : f->data.size();
        const long base = origin == SEEK_SET ? 0 : origin == SEEK_CUR ? long(f->pos) : long(total);
        const long p = base + offset;
        if (p < 0 || size_t(p) > total) return false;
        f->pos = size_t(p);
        return true;
    }
    size_t Tell(Rml::FileHandle file) override {
        return reinterpret_cast<Handle*>(file)->pos;
    }
};

class System final : public SystemInterface_SDL {
public:
    using SystemInterface_SDL::SystemInterface_SDL;
    bool LogMessage(Rml::Log::Type type, const Rml::String& message) override {
        if (type <= Rml::Log::LT_WARNING) {
#ifdef __ANDROID__
            __android_log_print(
                type <= Rml::Log::LT_ERROR ? ANDROID_LOG_ERROR : ANDROID_LOG_WARN,
                "mm3ui", "rml: %s", message.c_str());
#else
            std::fprintf(stderr, "mm3_ui: %s\n", message.c_str());
#endif
        }
        return true;
    }
};

struct State {
    SDL_Window* window = nullptr;
    EmbeddedFiles files;
    std::unique_ptr<System> system;
    std::unique_ptr<RmlVkRenderer> renderer;
    Rml::Context* context = nullptr;
    std::vector<std::vector<Rml::byte>> runtimeFonts;
    float uiScale = 0.0f;
    bool initialized = false;
};
State s;

void load_cjk_fallback_fonts(bool registerSimHeiAlias) {
    auto try_load_file = [registerSimHeiAlias](const fs::path& path) -> bool {
        std::error_code ec;
        if (!fs::exists(path, ec)) return false;
        std::ifstream ifs(path, std::ios::binary | std::ios::ate);
        if (!ifs) return false;
        const std::streamsize sz = ifs.tellg();
        if (sz <= 0 || sz > 64 * 1024 * 1024) return false;
        ifs.seekg(0, std::ios::beg);
        std::vector<Rml::byte> buf(static_cast<size_t>(sz));
        if (!ifs.read(reinterpret_cast<char*>(buf.data()), sz)) return false;
        s.runtimeFonts.push_back(std::move(buf));
        const auto& stored = s.runtimeFonts.back();
        if (Rml::LoadFontFace({stored.data(), stored.size()}, "MM3CJK",
                              Rml::Style::FontStyle::Normal, Rml::Style::FontWeight::Auto, true, 0)) {
            if (registerSimHeiAlias)
                Rml::LoadFontFace({stored.data(), stored.size()}, "SimHei",
                                  Rml::Style::FontStyle::Normal, Rml::Style::FontWeight::Auto, false, 0);
            std::fprintf(stderr, "mm3_ui: loaded CJK fallback font %s\n", path.string().c_str());
            return true;
        }
        s.runtimeFonts.pop_back();
        return false;
    };

    // 1. Optional portable font dropped into <app>/data/fonts/
    const char* base = SDL_GetBasePath();
    const fs::path baseDir = (base && *base) ? fs::path(base) : fs::current_path();
    for (const char* rel : {
             "data/fonts/NotoSansSC-Regular.ttf",
             "data/fonts/NotoSansCJK-Regular.ttc",
             "data/fonts/cjk.ttf",
             "data/fonts/cjk.ttc",
         }) {
        if (try_load_file(baseDir / rel)) return;
    }

    // 2. OS system CJK fonts (plus Wine/Proton Z:/ paths for Steam Deck / Linux)
    static const char* const kCandidates[] = {
#if defined(_WIN32)
        "C:/Windows/Fonts/msyh.ttc",
        "C:/Windows/Fonts/NotoSansSC-VF.ttf",
        "C:/Windows/Fonts/simhei.ttf",
        "C:/Windows/Fonts/YuGothR.ttc",
        "Z:/usr/share/fonts/noto-cjk/NotoSansCJK-Regular.ttc",
        "Z:/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc",
        "Z:/usr/share/fonts/truetype/noto/NotoSansCJK-Regular.ttc",
        "Z:/usr/share/fonts/noto-cjk/NotoSansCJKsc-Regular.otf",
        "Z:/usr/share/fonts/adobe-source-han-sans/SourceHanSansCN-Regular.otf",
        "Z:/usr/share/fonts/wenquanyi/wqy-microhei/wqy-microhei.ttc",
#elif defined(__APPLE__)
        "/System/Library/Fonts/PingFang.ttc",
        "/System/Library/Fonts/Hiragino Sans GB.ttc",
#else
        "/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc",
        "/usr/share/fonts/noto-cjk/NotoSansCJK-Regular.ttc",
        "/usr/share/fonts/truetype/noto/NotoSansCJK-Regular.ttc",
        "/system/fonts/NotoSansCJK-Regular.ttc",
#endif
    };
    for (const char* path : kCandidates) {
        if (try_load_file(path)) return;
    }

    // 3. Guaranteed fallback: embedded FusionPixel12-ZH so CJK UI never renders blank
    if (const Asset* a = find_asset("res/fonts/FusionPixel12-ZH.ttf")) {
        if (Rml::LoadFontFace({reinterpret_cast<const Rml::byte*>(a->data), a->size}, "MM3CJK",
                              Rml::Style::FontStyle::Normal, Rml::Style::FontWeight::Auto, true)) {
            if (registerSimHeiAlias)
                Rml::LoadFontFace({reinterpret_cast<const Rml::byte*>(a->data), a->size}, "SimHei",
                                  Rml::Style::FontStyle::Normal, Rml::Style::FontWeight::Auto, false);
            std::fprintf(stderr, "mm3_ui: using embedded FusionPixel12-ZH as CJK fallback font\n");
            return;
        }
    }
    std::fprintf(stderr, "mm3_ui: warning: no CJK fallback font available\n");
}

void load_fonts() {
    bool hasSimHei = false;
#if defined(_WIN32)
    // Let Windows supply SimHei without bundling the system font.
    hasSimHei = Rml::LoadFontFace("C:/Windows/Fonts/simhei.ttf", false);
#endif
    struct FontDesc {
        const char* file;
        const char* family;
        Rml::Style::FontWeight weight;
        bool fallback;
    };
    for (const FontDesc& f : {
             FontDesc{"res/fonts/FusionPixel12-ZH.ttf", "Fusion Pixel 12", Rml::Style::FontWeight::Normal, false},
             FontDesc{"res/fonts/FusionPixel12-ZH.ttf", "Fusion Pixel 12", Rml::Style::FontWeight::Bold, false},
             FontDesc{"res/fonts/AlegreyaSans-Regular.ttf", "Alegreya Sans", Rml::Style::FontWeight::Normal, true},
             FontDesc{"res/fonts/AlegreyaSans-Bold.ttf", "Alegreya Sans", Rml::Style::FontWeight::Bold, false},
             FontDesc{"res/fonts/Cinzel.ttf", "Cinzel", Rml::Style::FontWeight::Auto, false},
             FontDesc{"res/fonts/MaterialSymbolsRounded-Regular.ttf", "Material Symbols Rounded", Rml::Style::FontWeight::Auto, false},
             FontDesc{"res/fonts/ConcisePixel-12-Regular.ttf", "Concise Pixel", Rml::Style::FontWeight::Auto, false},
         }) {
        const Asset* a = find_asset(f.file);
        if (!a || !Rml::LoadFontFace({reinterpret_cast<const Rml::byte*>(a->data), a->size},
                                     f.family, Rml::Style::FontStyle::Normal, f.weight, f.fallback)) {
            std::fprintf(stderr, "mm3_ui: cannot load embedded font %s\n", f.file);
        }
    }
    load_cjk_fallback_fonts(!hasSimHei);
}

}  // namespace

bool init(SDL_Window* window) {
    if (s.initialized) return true;
    if (!window) return false;
    s.window = window;
    s.renderer = std::make_unique<RmlVkRenderer>();
    s.system = std::make_unique<System>(window);

    Rml::SetFileInterface(&s.files);
    Rml::SetSystemInterface(s.system.get());
    Rml::SetRenderInterface(s.renderer.get());
    if (!Rml::Initialise()) {
        std::fprintf(stderr, "mm3_ui: Rml::Initialise failed\n");
        return false;
    }
    load_fonts();

    int w = 0, h = 0;
    SDL_GetWindowSizeInPixels(window, &w, &h);
    s.context = Rml::CreateContext("main", {std::max(w, 1), std::max(h, 1)});
    if (!s.context) {
        std::fprintf(stderr, "mm3_ui: Rml::CreateContext failed\n");
        return false;
    }
    s.initialized = true;
    return true;
}

void shutdown() {
    if (!s.initialized) return;
    if (s.renderer) s.renderer->Shutdown();
    Rml::Shutdown();
    s.context = nullptr;
    s.renderer.reset();
    s.system.reset();
    s.runtimeFonts.clear();
    s.window = nullptr;
    s.initialized = false;
}

bool is_initialized() { return s.initialized; }
Rml::Context* context() { return s.context; }
SDL_Window* window() { return s.window; }

bool vk_init(void* vkInstance, void* vkPhysicalDevice, void* vkDevice, void* vkQueue, uint32_t queueFamily) {
    if (!s.renderer) return false;
    return s.renderer->Init(
        static_cast<VkInstance>(vkInstance),
        static_cast<VkPhysicalDevice>(vkPhysicalDevice),
        static_cast<VkDevice>(vkDevice),
        static_cast<VkQueue>(vkQueue),
        queueFamily);
}

void vk_draw(void* vkCommandBuffer, void* vkImage, void* vkImageView, uint32_t vkFormat,
             uint32_t width, uint32_t height, uint32_t currentLayout) {
    if (!s.context || !s.renderer) return;
    if (width == 0 || height == 0) return;

    if (s.context->GetDimensions() != Rml::Vector2i{int(width), int(height)}) {
        s.context->SetDimensions({int(width), int(height)});
    }
    const float baseScale = window_size().scale;
#if defined(MM3_UI_ANDROID)
    // On Android, AndroidHost::UiDensity() already computes the safe logical DIP ratio for the device
    // (capped so logical viewport >= 1280x720dp). Do not let desktop autoScale (1380x860) override it
    // upward and push tablets/foldables into unexpected layout buckets.
    const float dp = s.uiScale > 0.0f
        ? s.uiScale
        : std::clamp(baseScale, 0.75f, 3.0f);
#else
    const float autoScale = std::min(float(width) / 1380.0f, float(height) / 860.0f);
    const float dp = s.uiScale > 0.0f
        ? s.uiScale
        : std::clamp(std::max(baseScale, autoScale), 0.75f, 3.0f);
#endif
    s.context->SetDensityIndependentPixelRatio(dp);
    s.context->Update();

    if (s.renderer->BeginFrame(
            static_cast<VkCommandBuffer>(vkCommandBuffer),
            static_cast<VkImage>(vkImage),
            static_cast<VkImageView>(vkImageView),
            static_cast<VkFormat>(vkFormat),
            width, height,
            static_cast<VkImageLayout>(currentLayout))) {
        // 先画通用位图 overlay，再画 RmlUi：保证设置窗口/对话框/Toast 永远盖在 overlay 之上。
        s.renderer->RenderOverlay();
        s.context->Render();
        s.renderer->EndFrame();
    }
}

void vk_deinit() {
    if (s.renderer) {
        s.renderer->Shutdown();
    }
}

void vk_invalidate_framebuffers() {
    if (s.renderer) {
        s.renderer->InvalidateFramebuffers();
    }
}

bool set_overlay_bitmap(int32_t slot, const uint8_t* rgba, int32_t width, int32_t height,
                      uint32_t x0, uint32_t y0, uint32_t x1, uint32_t y1) {
    if (!s.renderer) return false;
    return s.renderer->SetOverlay(slot, rgba, width, height, x0, y0, x1, y1);
}

void set_overlay_offset(int32_t slot, float offsetX, float offsetY) {
    if (s.renderer) s.renderer->SetOverlayOffset(slot, offsetX, offsetY);
}

void clear_overlay(int32_t slot) {
    if (s.renderer) s.renderer->ClearOverlay(slot);
}

WindowSize window_size() {
    WindowSize size;
    if (!s.window) return size;
    SDL_GetWindowSizeInPixels(s.window, &size.width, &size.height);
    const float scale = SDL_GetWindowDisplayScale(s.window);
    size.scale = scale > 0.0f ? scale : 1.0f;
    return size;
}

void set_ui_scale(float scale) {
    s.uiScale = std::clamp(scale, 0.0f, 4.0f);
}

void forward_event(const SDL_Event& event) {
    if (!s.context) return;
    switch (event.type) {
    case SDL_EVENT_KEY_DOWN:
    case SDL_EVENT_KEY_UP:
    case SDL_EVENT_TEXT_INPUT:
    case SDL_EVENT_MOUSE_MOTION:
    case SDL_EVENT_MOUSE_BUTTON_DOWN:
    case SDL_EVENT_MOUSE_BUTTON_UP:
    case SDL_EVENT_MOUSE_WHEEL:
    case SDL_EVENT_WINDOW_MOUSE_LEAVE:
        break;
    default:
        return;
    }
    SDL_Event copy = event;
    RmlSDL::InputEventHandler(s.context, s.window, copy);
}

void set_input_type(InputType) {}

bool animations_enabled() {
    static const bool enabled = !std::getenv("MM3_NO_UI_ANIM");
    return enabled;
}

}  // namespace ui::host
