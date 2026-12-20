# Third-Party Notices and Attributions

*Metal Max 3 Static Recompilation* (`MetalMax3-Recompiled`) is licensed under the GNU General Public License v3.0 (`LICENSE`), and includes or builds against the following open-source components and assets:

- **Dusklight UI** (`src/ui/res/rml/*.rcss`, widget & window framework in `src/ui/src/`):
  Adapted from Dusklight (CC0 1.0 Universal) and `FFCCEOT-Recomp` (`GPL-3.0-or-later`).
- **RmlUi** (version 6.3, `MIT License`):
  HTML/CSS game user interface library and Vulkan/SDL3 backend shaders/headers (`Backends/RmlUi_Platform_SDL.*`, `Backends/RmlUi_Vulkan/`).
- **SDL3** (`zlib License`):
  Cross-platform windowing, Vulkan surface creation, keyboard/mouse/gamepad input, file dialogs, and audio playback.
- **FreeType** (`FreeType License / GPLv2`):
  Font rasterization engine used by RmlUi.
- **Vulkan Memory Allocator (VMA)** (`MIT License`, bundled via RmlUi Vulkan backend).
- **Android port** (`src/android/`, `android/`):
  - Reuses the same **RmlUi 6.3** (`MIT License`) and **FreeType 2.14.3** (`FreeType License / GPLv2`, used here under
    the FTL) sources, cross-compiled with the Android NDK into `libmm3_ui.so`. Both are statically linked into that
    library; their license texts must accompany any distributed APK.
  - **Does not use SDL3 on Android**: the managed `MainActivity` owns the `ANativeWindow` and hands it to
    `VK_KHR_android_surface`, audio goes through `AudioTrack`, and input through Android touch/key/motion events.
- **Fonts**:
  - *Cinzel* (`SIL Open Font License 1.1` — `src/ui/res/fonts/OFL-Cinzel.txt`)
  - *Alegreya Sans* (`SIL Open Font License 1.1` — `src/ui/res/fonts/OFL-AlegreyaSans.txt`)
  - *Material Symbols Rounded* (`Apache License 2.0` — `src/ui/res/fonts/LICENSE-Apache-2.0.txt`)
