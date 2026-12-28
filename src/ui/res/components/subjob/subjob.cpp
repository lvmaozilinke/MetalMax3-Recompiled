#include "mm3_ui_api.h"
#include "host.hpp"
#include <RmlUi/Core/FileInterface.h>

// Passive document, deliberately outside the modal stack. DS input remains with the game.
MM3_UI_API void mm3_ui_subjob(const int32_t* rects, const char* const* text, int percent) {
    auto* context = ui::host::context();
    if (!context) return;
    auto* doc = context->GetDocument("subjob-panel");
    if (!rects) { if (doc) doc->Hide(); return; }
    if (!doc) {
        Rml::String source;
        if (!Rml::GetFileInterface()->LoadFile("res/components/subjob/panel.rml", source)) return;
        doc = context->LoadDocumentFromMemory(source);
        if (!doc) return;
        doc->SetId("subjob-panel");
    }
    auto place = [&](const char* id, const int32_t* r) {
        auto* e = doc->GetElementById(id);
        e->SetProperty("left", std::to_string(r[0])+"px");
        e->SetProperty("top", std::to_string(r[1])+"px");
        e->SetProperty("width", std::to_string(r[2])+"px");
        e->SetProperty("height", std::to_string(r[3])+"px");
        e->SetProperty("font-size", std::to_string(r[2]*0.045f)+"px");
    };
    place("upper", rects);
    place("lower", rects + 4);
    const char* ids[] = {"choices", "job", "stars", "level", "exp", "next", "skills"};
    for (int i=0; i<7; ++i) doc->GetElementById(ids[i])->SetInnerRML(text[i]);
    doc->GetElementById("upper")->SetProperty("display", *text[0] ? "block" : "none");
    doc->GetElementById("fill")->SetProperty("width", std::to_string(percent)+"%");
    if (!doc->IsVisible()) {
        doc->Show(Rml::ModalFlag::None, Rml::FocusFlag::None);
        doc->PushToBack();
    }
}
