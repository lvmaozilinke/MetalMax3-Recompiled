// Android stand-in for RmlUi's SDL platform backend header.
//
// Only the two things src/ui actually uses are declared: SystemInterface_SDL (host.cpp derives from it) and
// RmlSDL::InputEventHandler (host.cpp forwards events through it). Implemented in sdl_compat_android.cpp.
#pragma once

#include <RmlUi/Core/Input.h>
#include <RmlUi/Core/SystemInterface.h>
#include <RmlUi/Core/Types.h>

#include <SDL3/SDL.h>

class SystemInterface_SDL : public Rml::SystemInterface {
public:
    explicit SystemInterface_SDL(SDL_Window* window);
    ~SystemInterface_SDL() override;

    double GetElapsedTime() override;
    void SetMouseCursor(const Rml::String& cursor_name) override;
    void SetClipboardText(const Rml::String& text) override;
    void GetClipboardText(Rml::String& text) override;
    void ActivateKeyboard(Rml::Vector2f caret_position, float line_height) override;
    void DeactivateKeyboard() override;

private:
    SDL_Window* window = nullptr;
};

namespace RmlSDL {

bool InputEventHandler(Rml::Context* context, SDL_Window* window, SDL_Event& ev);

Rml::Input::KeyIdentifier ConvertKey(int sdl_key);

int ConvertMouseButton(int sdl_mouse_button);

int GetKeyModifierState();

}  // namespace RmlSDL
