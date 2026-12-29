#include "mm3_ui_api.h"
#include "host.hpp"
#include <RmlUi/Core/FileInterface.h>

MM3_UI_API void mm3_ui_scrap(const int32_t* r, const char* content) {
    auto* context = ui::host::context();
    if (!context) return;
    auto* doc = context->GetDocument("scrap-panel");
    if (!r) { if (doc) doc->Hide(); return; }
    if (!doc) {
        Rml::String source;
        if (!Rml::GetFileInterface()->LoadFile("res/components/scrap_transfer/panel.rml", source)) return;
        doc = context->LoadDocumentFromMemory(source);
        if (!doc) return;
        doc->SetId("scrap-panel");
    }
    auto* box = doc->GetElementById("box");
    const char* props[] = {"left", "top", "width", "height"};
    for (int i=0; i<4; ++i) box->SetProperty(props[i], std::to_string(r[i])+"px");
    box->SetProperty("font-size", std::to_string(r[2]*0.063f)+"px");
    box->SetInnerRML(content);
    if (!doc->IsVisible()) {
        doc->Show(Rml::ModalFlag::None, Rml::FocusFlag::None);
        doc->PushToBack();
    }
}
