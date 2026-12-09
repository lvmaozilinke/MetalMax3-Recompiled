#pragma once

namespace ui {

enum class Sound {
    Click,
    Play,
    BindingChanged,
    MenuOpen,
    MenuClose,
    WindowOpen,
    WindowClose,
    TabChanged,
    ItemFocus,
    ItemChange,
    ItemEnable,
    ItemDisable,
    Warning,
};

constexpr Sound kSoundClick = Sound::Click;
constexpr Sound kSoundPlay = Sound::Play;
constexpr Sound kSoundBindingChanged = Sound::BindingChanged;
constexpr Sound kSoundMenuOpen = Sound::MenuOpen;
constexpr Sound kSoundMenuClose = Sound::MenuClose;
constexpr Sound kSoundWindowOpen = Sound::WindowOpen;
constexpr Sound kSoundWindowClose = Sound::WindowClose;
constexpr Sound kSoundTabChanged = Sound::TabChanged;
constexpr Sound kSoundItemFocus = Sound::ItemFocus;
constexpr Sound kSoundItemChange = Sound::ItemChange;
constexpr Sound kSoundItemEnable = Sound::ItemEnable;
constexpr Sound kSoundItemDisable = Sound::ItemDisable;
constexpr Sound kSoundWarning = Sound::Warning;

void play_sound(Sound sound) noexcept;

}  // namespace ui
