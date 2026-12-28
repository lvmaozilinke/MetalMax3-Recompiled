#include "hunter_intel.hpp"
#include "modal.hpp"
#include "ui_i18n.hpp"
#include <RmlUi/Core/Factory.h>
#include <RmlUi/Core/FileInterface.h>
#include <RmlUi/Core/StyleSheetContainer.h>
#include <SDL3/SDL.h>
#include <filesystem>
#include <fstream>
#include <iterator>

namespace ui::hunter_intel {
namespace {
Rml::String read_asset(const char* name, bool external) {
    // if (external) {
    //     if (auto* base = SDL_GetBasePath()) {
    //         std::ifstream file(std::filesystem::u8path(base) / "data" / "components" / "hunter-intel" / name, std::ios::binary);
    //         if (file) {
    //             Rml::String s{std::istreambuf_iterator<char>(file), {}};
    //             if (s.starts_with("\xEF\xBB\xBF")) s.erase(0, 3);
    //             if (!s.empty()) return s;
    //         }
    //     }
    // }
    Rml::String s;
    // Rml::GetFileInterface()->LoadFile(Rml::String("res/components/hunter-intel/") + name, s);
    return s;
}

class IntelWindow final : public Modal {
public:
    explicit IntelWindow(Props props) : Modal(std::move(props)) {
        auto css = Rml::Factory::InstanceStyleSheetString(read_asset("theme.rcss", true));
        if (!css) css = Rml::Factory::InstanceStyleSheetString(read_asset("theme.rcss", false));
        if (css) {
            if (auto* base = raw()->GetStyleSheetContainer()) raw()->SetStyleSheetContainer(base->CombineStyleSheetContainer(*css));
            else raw()->SetStyleSheetContainer(css);
        }
        auto* body = raw()->QuerySelector("modal-body");
        body->QuerySelectorAll(pages, ".report");
        if (pages.empty()) {
            set_body(read_asset("intel.rml", false));
            body->QuerySelectorAll(pages, ".report");
        }
        show_page(0);
    }
    void show_page(size_t index) {
        if (pages.empty()) return;
        current = index % pages.size();
        for (size_t i = 0; i < pages.size(); ++i)
            pages[i]->SetProperty("display", i == current ? "block" : "none");
        raw()->QuerySelector("modal-body")->SetScrollTop(0);
    }
    void next() { show_page(current + 1); }
private:
    Rml::ElementList pages;
    size_t current = 0;
};
} // namespace

void open() {
    if (dynamic_cast<IntelWindow*>(top_document())) return;
    // Modal::Props props{};
    // props.title = i18n::pick("猎人办事处 · 扩展情报", "獵人辦事處 · 擴展情報", "Hunter Intel", "ハンター情報");
    // props.variant = "hunter-intel";
    // props.bodyRml = read_asset("intel.rml", true);
    // props.actions.push_back({.label = i18n::pick("下一条", "下一條", "Next", "次へ"),
    //     .onPressed = [](Modal& modal) { static_cast<IntelWindow&>(modal).next(); }});
    // props.actions.push_back({.label = i18n::pick("返回", "返回", "Back", "戻る"),
    //     .onPressed = [](Modal& modal) { modal.pop(); }});
    // push_document(std::make_unique<IntelWindow>(std::move(props)));
}
} // namespace ui::hunter_intel
