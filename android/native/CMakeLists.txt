# --- Android NDK build of the native UI layer (RmlUi 6.3 + FreeType + Vulkan) ---
#
# This builds the *real* mm3_ui shared library for Android. The UI sources are written against SDL3; on Android
# there is no SDL window (the managed Activity owns the ANativeWindow), so a minimal SDL3 surface is provided by
# src/ui/android_sdl_stub/ + src/ui/src/sdl_compat_android.cpp instead of linking SDL. The UI sources themselves
# are unchanged and shared with the desktop build.
#
cmake_minimum_required(VERSION 3.22)
project(mm3_ui_android C CXX)

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# Android 15+ requires 16 KB page alignment for arm64 shared libraries.
add_link_options(-Wl,-z,max-page-size=16384)

# NDK injects -g even in Release; strip the shipped library.
add_link_options(-Wl,--strip-all)

# ---------------------------------------------------------------------------
# Third-party sources (offline build; see docs/BUILDING_ANDROID.md §1.3)
# ---------------------------------------------------------------------------
set(MM3_DEPS_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../.deps" CACHE PATH "Local dependency cache")
set(MM3_UI_SRC_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../src/ui")

if(NOT MM3_RMLUI_DIR)
  if(EXISTS "${MM3_DEPS_DIR}/rmlui-6.3/CMakeLists.txt")
    set(MM3_RMLUI_DIR "${MM3_DEPS_DIR}/rmlui-6.3")
  endif()
endif()
if(NOT MM3_FREETYPE_DIR)
  if(EXISTS "${MM3_DEPS_DIR}/freetype-2.14.3/CMakeLists.txt")
    set(MM3_FREETYPE_DIR "${MM3_DEPS_DIR}/freetype-2.14.3")
  endif()
endif()
if(NOT EXISTS "${MM3_RMLUI_DIR}/CMakeLists.txt")
  message(FATAL_ERROR "RmlUi source not found. Set -DMM3_RMLUI_DIR=<path to RmlUi 6.3>.")
endif()
if(NOT EXISTS "${MM3_FREETYPE_DIR}/CMakeLists.txt")
  message(FATAL_ERROR "FreeType source not found. Set -DMM3_FREETYPE_DIR=<path to freetype 2.14.3>.")
endif()
if(NOT EXISTS "${MM3_DEPS_DIR}/stb/stb_image.h")
  message(FATAL_ERROR "stb_image.h not found at ${MM3_DEPS_DIR}/stb (public-domain PNG decoder used by the Android UI build).")
endif()
message(STATUS "RmlUi:    ${MM3_RMLUI_DIR}")
message(STATUS "FreeType: ${MM3_FREETYPE_DIR}")
message(STATUS "UI src:   ${MM3_UI_SRC_DIR}")

# ---------------------------------------------------------------------------
# FreeType (static, all optional codecs disabled)
# ---------------------------------------------------------------------------
set(BUILD_SHARED_LIBS OFF CACHE BOOL "" FORCE)
set(FT_DISABLE_ZLIB     ON CACHE BOOL "" FORCE)
set(FT_DISABLE_BZIP2    ON CACHE BOOL "" FORCE)
set(FT_DISABLE_PNG      ON CACHE BOOL "" FORCE)
set(FT_DISABLE_HARFBUZZ ON CACHE BOOL "" FORCE)
set(FT_DISABLE_BROTLI   ON CACHE BOOL "" FORCE)
add_subdirectory("${MM3_FREETYPE_DIR}" "${CMAKE_CURRENT_BINARY_DIR}/freetype" EXCLUDE_FROM_ALL)
if(NOT TARGET Freetype::Freetype)
  add_library(Freetype::Freetype ALIAS freetype)
endif()

# ---------------------------------------------------------------------------
# RmlUi 6.3 (static, FreeType font engine)
# ---------------------------------------------------------------------------
set(RMLUI_SAMPLES             OFF CACHE BOOL "" FORCE)
set(RMLUI_TESTS               OFF CACHE BOOL "" FORCE)
set(RMLUI_PRECOMPILED_HEADERS OFF CACHE BOOL "" FORCE)
set(RMLUI_FONT_ENGINE         "freetype" CACHE STRING "" FORCE)
add_subdirectory("${MM3_RMLUI_DIR}" "${CMAKE_CURRENT_BINARY_DIR}/rmlui" EXCLUDE_FROM_ALL)

# ---------------------------------------------------------------------------
# Embedded UI assets (.rcss, fonts, images) - same script as the desktop build
# ---------------------------------------------------------------------------
set(MM3_UI_RES_DIR "${MM3_UI_SRC_DIR}/res")
file(GLOB MM3_UI_STYLES CONFIGURE_DEPENDS "${MM3_UI_RES_DIR}/rml/*.rcss")
file(GLOB MM3_UI_IMAGES CONFIGURE_DEPENDS "${MM3_UI_RES_DIR}/images/*.png")
file(GLOB MM3_UI_PROMPTS CONFIGURE_DEPENDS "${MM3_UI_RES_DIR}/prompts/*.png")
file(GLOB MM3_UI_STATIC_ICONS CONFIGURE_DEPENDS "${MM3_UI_RES_DIR}/static/icons/*.png")
set(MM3_UI_ASSET_FILES
  "${MM3_UI_RES_DIR}/components/battle-command/panel.rml"
  "${MM3_UI_RES_DIR}/components/battle-command/theme.rcss"
  "${MM3_UI_RES_DIR}/components/subjob/panel.rml"
  "${MM3_UI_RES_DIR}/components/subjob/theme.rcss"
  "${MM3_UI_RES_DIR}/components/scrap_transfer/panel.rml"
  "${MM3_UI_RES_DIR}/components/scrap_transfer/theme.rcss"
  "${MM3_UI_RES_DIR}/components/game-dialog/dialog.rml"
  "${MM3_UI_RES_DIR}/components/game-dialog/theme.rcss"
  "${MM3_UI_RES_DIR}/components/hunter-intel/intel.rml"
  "${MM3_UI_RES_DIR}/components/hunter-intel/theme.rcss"
  "${MM3_UI_RES_DIR}/components/developer-tools/theme.rcss"
  "${MM3_UI_RES_DIR}/components/developer-tools/panel.rml"
  ${MM3_UI_STYLES}
  ${MM3_UI_IMAGES}
  ${MM3_UI_PROMPTS}
  ${MM3_UI_STATIC_ICONS}
  "${MM3_UI_RES_DIR}/fonts/FusionPixel12-ZH.ttf"
  "${MM3_UI_RES_DIR}/fonts/ConcisePixel-12-Regular.ttf"
  "${MM3_UI_RES_DIR}/fonts/AlegreyaSans-Regular.ttf"
  "${MM3_UI_RES_DIR}/fonts/AlegreyaSans-Bold.ttf"
  "${MM3_UI_RES_DIR}/fonts/Cinzel.ttf"
  "${MM3_UI_RES_DIR}/fonts/MaterialSymbolsRounded-Regular.ttf"
)
set(MM3_UI_ASSETS_CPP "${CMAKE_CURRENT_BINARY_DIR}/ui_assets.cpp")
add_custom_command(
  OUTPUT "${MM3_UI_ASSETS_CPP}"
  COMMAND ${CMAKE_COMMAND}
          -D BASE_DIR=${MM3_UI_SRC_DIR}
          -D OUTPUT=${MM3_UI_ASSETS_CPP}
          "-DFILES=${MM3_UI_ASSET_FILES}"
          -P "${MM3_UI_SRC_DIR}/cmake/EmbedFiles.cmake"
  DEPENDS ${MM3_UI_ASSET_FILES} "${MM3_UI_SRC_DIR}/cmake/EmbedFiles.cmake"
  COMMENT "Embedding Metal Max 3 UI styles and fonts (Android)"
  VERBATIM
)

# ---------------------------------------------------------------------------
# The UI library itself
# ---------------------------------------------------------------------------
file(GLOB MM3_UI_SOURCES CONFIGURE_DEPENDS "${MM3_UI_SRC_DIR}/src/*.cpp")

add_library(mm3_ui SHARED
  "${MM3_UI_SRC_DIR}/res/components/battle-command/battle_command.cpp"
  "${MM3_UI_SRC_DIR}/res/components/subjob/subjob.cpp"
  "${MM3_UI_SRC_DIR}/res/components/scrap_transfer/scrap.cpp"
  "${MM3_UI_SRC_DIR}/res/components/game-dialog/game_dialog.cpp"
  "${MM3_UI_SRC_DIR}/res/components/hunter-intel/hunter_intel.cpp"
  "${MM3_UI_SRC_DIR}/res/components/developer-tools/developer_tools.cpp"
  ${MM3_UI_SOURCES}
  "${MM3_UI_ASSETS_CPP}")
target_include_directories(mm3_ui PRIVATE
  # The SDL3 stubs and the RmlUi/Vulkan include shims must win over the real backends.
  "${MM3_UI_SRC_DIR}/android_sdl_stub"
  "${MM3_UI_SRC_DIR}/src"
  "${MM3_RMLUI_DIR}/Include"
  "${MM3_RMLUI_DIR}/Backends"
  "${MM3_DEPS_DIR}/stb"
)
target_compile_definitions(mm3_ui PRIVATE
  MM3_UI_ANDROID=1
  MM3_UI_EXPORTS=1
  RMLUI_STATIC_DEFINE=1
  RMLUI_SDL_VERSION_MAJOR=3
)
# The vendored UI code is third-party-flavoured; keep its warnings out of the build log.
target_compile_options(mm3_ui PRIVATE -w)
target_link_libraries(mm3_ui PRIVATE RmlUi::RmlUi log android)

set_target_properties(mm3_ui PROPERTIES
  LIBRARY_OUTPUT_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/out"
  OUTPUT_NAME "mm3_ui")
