// Cross-compilation probe: proves that RmlUi 6.3 + FreeType 2.14.3 build and link for the
// target Android ABI, and that the C ABI surface exported for .NET is sane. Replaced by the
// real UI sources in Phase 4 (see docs/ANDROID_PORT_PLAN.md §10).

#include <RmlUi/Core.h>
#include <cstdint>
#include <string>

namespace {
std::string g_version;

int copy_out(const std::string& value, char* out, int cap) {
    int n = 0;
    if (out != nullptr && cap > 1) {
        for (char c : value) {
            if (n >= cap - 1) {
                break;
            }
            out[n++] = c;
        }
        out[n] = '\0';
    }
    return static_cast<int>(value.size());
}
}

extern "C" {

// Mirrors the shape of the real mm3_ui API so the symbol table looks right from day one.
__attribute__((visibility("default"))) int mm3_ui_probe_version(char* out, int cap) {
    g_version = Rml::GetVersion();
    return copy_out(g_version, out, cap);
}

// Creating a context exercises the font engine (FreeType), the style/layout engines and the
// static destruction path, which is where cross-link problems usually show up.
__attribute__((visibility("default"))) int mm3_ui_probe_init(int width, int height) {
    if (width <= 0 || height <= 0) {
        return -1;
    }
    Rml::Initialise();
    Rml::Context* context = Rml::CreateContext("probe", Rml::Vector2i(width, height));
    if (context == nullptr) {
        Rml::Shutdown();
        return -2;
    }
    // A missing font file is expected in the probe (no assets embedded yet); what matters is
    // that the FreeType-backed loader ran without crashing.
    const bool loaded = Rml::LoadFontFace("res/fonts/AlegreyaSans-Regular.ttf", false);
    Rml::RemoveContext("probe");
    Rml::Shutdown();
    return loaded ? 1 : 0;
}
}
