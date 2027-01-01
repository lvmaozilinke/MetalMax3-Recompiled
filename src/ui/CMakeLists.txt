cmake_minimum_required(VERSION 3.24)
project(mm3_ui VERSION 1.0.0 LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_C_STANDARD 11)

if(MSVC)
  set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
  add_compile_options(/W3 /permissive- /utf-8 /wd4100 /wd4201)
  add_compile_definitions(_CRT_SECURE_NO_WARNINGS NOMINMAX WIN32_LEAN_AND_MEAN)
else()
  add_compile_options(-Wall -Wextra -Wno-unused-parameter)
endif()

include(FetchContent)

# 1. SDL3 (shared so C# host & mm3_ui share identical SDL runtime state)
set(SDL_SHARED ON CACHE BOOL "" FORCE)
set(SDL_STATIC OFF CACHE BOOL "" FORCE)
set(SDL_TEST_LIBRARY OFF CACHE BOOL "" FORCE)
set(SDL_EXAMPLES OFF CACHE BOOL "" FORCE)
if(WIN32 AND EXISTS "${CMAKE_CURRENT_SOURCE_DIR}/third_party/libusb/bin/libusb-1.0.dll")
  set(LibUSB_INCLUDE_PATH "${CMAKE_CURRENT_SOURCE_DIR}/third_party/libusb/include" CACHE PATH "" FORCE)
  set(LibUSB_LIBRARY "${CMAKE_CURRENT_SOURCE_DIR}/third_party/libusb/lib/libusb-1.0.lib" CACHE FILEPATH "" FORCE)
  set(SDL_HIDAPI_LIBUSB ON CACHE BOOL "" FORCE)
  set(SDL_HIDAPI_LIBUSB_SHARED ON CACHE BOOL "" FORCE)
endif()
FetchContent_Declare(
  SDL3
  GIT_REPOSITORY https://github.com/libsdl-org/SDL.git
  GIT_TAG release-3.4.18
  GIT_SHALLOW TRUE
  EXCLUDE_FROM_ALL
)
FetchContent_MakeAvailable(SDL3)

# 2. FreeType (static)
set(BUILD_SHARED_LIBS OFF CACHE BOOL "" FORCE)
foreach(dep ZLIB BZIP2 PNG HARFBUZZ BROTLI)
  set(FT_DISABLE_${dep} ON CACHE BOOL "" FORCE)
endforeach()
FetchContent_Declare(
  freetype
  GIT_REPOSITORY https://github.com/freetype/freetype.git
  GIT_TAG VER-2-14-3
  GIT_SHALLOW TRUE
  EXCLUDE_FROM_ALL
)
FetchContent_MakeAvailable(freetype)
if(NOT TARGET Freetype::Freetype)
  add_library(Freetype::Freetype ALIAS freetype)
endif()

# 3. RmlUi 6.3 (static)
set(RMLUI_SAMPLES OFF CACHE BOOL "" FORCE)
set(RMLUI_FONT_ENGINE "freetype" CACHE STRING "" FORCE)
set(RMLUI_PRECOMPILED_HEADERS OFF CACHE BOOL "" FORCE)
set(RMLUI_TESTS OFF CACHE BOOL "" FORCE)
FetchContent_Declare(
  RmlUi
  GIT_REPOSITORY https://github.com/mikke89/RmlUi.git
  GIT_TAG 6.3
  GIT_SHALLOW TRUE
  EXCLUDE_FROM_ALL
)
FetchContent_MakeAvailable(RmlUi)

# 4. Embed UI assets (.rcss & fonts)
set(MM3_UI_RES_DIR ${CMAKE_CURRENT_SOURCE_DIR}/res)
file(GLOB MM3_UI_STYLES CONFIGURE_DEPENDS ${MM3_UI_RES_DIR}/rml/*.rcss)
get_filename_component(MM3_PRIVATE_UI "${CMAKE_CURRENT_SOURCE_DIR}/../resources/ui/images" ABSOLUTE)
file(GLOB MM3_UI_IMAGES CONFIGURE_DEPENDS ${MM3_PRIVATE_UI}/*.png
  ${MM3_PRIVATE_UI}/icons/shared/*.png)
file(GLOB MM3_UI_PROMPTS CONFIGURE_DEPENDS ${MM3_PRIVATE_UI}/prompts/*.png)
set(MM3_UI_ASSET_FILES
  ${MM3_UI_RES_DIR}/components/battle-command/panel.rml
  ${MM3_UI_RES_DIR}/components/battle-command/theme.rcss
  ${MM3_UI_RES_DIR}/components/subjob/panel.rml
  ${MM3_UI_RES_DIR}/components/scrap_transfer/panel.rml
  ${MM3_UI_RES_DIR}/components/subjob/theme.rcss
  ${MM3_UI_RES_DIR}/components/scrap_transfer/theme.rcss
  ${MM3_UI_RES_DIR}/components/game-dialog/dialog.rml
  ${MM3_UI_RES_DIR}/components/game-dialog/theme.rcss
  ${MM3_UI_RES_DIR}/components/hunter-intel/intel.rml
  ${MM3_UI_RES_DIR}/components/hunter-intel/theme.rcss
  ${MM3_UI_RES_DIR}/components/developer-tools/theme.rcss
  ${MM3_UI_RES_DIR}/components/developer-tools/panel.rml
  ${MM3_UI_STYLES}
  ${MM3_UI_IMAGES}
  ${MM3_UI_PROMPTS}
  ${MM3_UI_RES_DIR}/fonts/FusionPixel12-ZH.ttf
  ${MM3_UI_RES_DIR}/fonts/ConcisePixel-12-Regular.ttf
  ${MM3_UI_RES_DIR}/fonts/AlegreyaSans-Regular.ttf
  ${MM3_UI_RES_DIR}/fonts/AlegreyaSans-Bold.ttf
  ${MM3_UI_RES_DIR}/fonts/Cinzel.ttf
  ${MM3_UI_RES_DIR}/fonts/MaterialSymbolsRounded-Regular.ttf
)
set(MM3_UI_ASSETS_CPP ${CMAKE_CURRENT_BINARY_DIR}/ui_assets.cpp)
add_custom_command(
  OUTPUT ${MM3_UI_ASSETS_CPP}
  COMMAND ${CMAKE_COMMAND}
          -D BASE_DIR=${CMAKE_CURRENT_SOURCE_DIR}
          -D PRIVATE_UI=${MM3_PRIVATE_UI}
          -D OUTPUT=${MM3_UI_ASSETS_CPP}
          "-DFILES=${MM3_UI_ASSET_FILES}"
          -P ${CMAKE_CURRENT_SOURCE_DIR}/cmake/EmbedFiles.cmake
  DEPENDS ${MM3_UI_ASSET_FILES} ${CMAKE_CURRENT_SOURCE_DIR}/cmake/EmbedFiles.cmake
  COMMENT "Embedding Metal Max 3 UI styles and fonts"
  VERBATIM
)

# 5. RmlUi SDL3 platform backend (shared SDL3)
set(RMLUI_BACKENDS ${rmlui_SOURCE_DIR}/Backends)

file(GLOB MM3_UI_SOURCES CONFIGURE_DEPENDS
  ${CMAKE_CURRENT_SOURCE_DIR}/src/*.cpp
)

# Android-only: provides the SDL3 surface shim used when the UI is built for Android. On desktop SDL3 is the real
# library, so compiling it would duplicate every SDL symbol.
list(REMOVE_ITEM MM3_UI_SOURCES ${CMAKE_CURRENT_SOURCE_DIR}/src/sdl_compat_android.cpp)

add_library(mm3_ui SHARED
  res/components/battle-command/battle_command.cpp
  res/components/subjob/subjob.cpp
  res/components/scrap_transfer/scrap.cpp
  res/components/game-dialog/game_dialog.cpp
  res/components/hunter-intel/hunter_intel.cpp
  res/components/developer-tools/developer_tools.cpp
  ${MM3_UI_SOURCES}
  ${MM3_UI_ASSETS_CPP}
  ${RMLUI_BACKENDS}/RmlUi_Platform_SDL.cpp
)
target_include_directories(mm3_ui PRIVATE
  ${CMAKE_CURRENT_SOURCE_DIR}/src
  ${RMLUI_BACKENDS}
)
target_compile_definitions(mm3_ui PRIVATE
  MM3_UI_EXPORTS=1
  RMLUI_SDL_VERSION_MAJOR=3
  RMLUI_STATIC_DEFINE=1
)
target_link_libraries(mm3_ui PRIVATE
  RmlUi::RmlUi
  SDL3::SDL3
)
set_target_properties(mm3_ui PROPERTIES
  RUNTIME_OUTPUT_DIRECTORY ${CMAKE_CURRENT_BINARY_DIR}/out
  LIBRARY_OUTPUT_DIRECTORY ${CMAKE_CURRENT_BINARY_DIR}/out
  RUNTIME_OUTPUT_DIRECTORY_RELEASE ${CMAKE_CURRENT_BINARY_DIR}/out
  LIBRARY_OUTPUT_DIRECTORY_RELEASE ${CMAKE_CURRENT_BINARY_DIR}/out
)

if(WIN32)
  # The host and packaging scripts load mm3_ui.dll with both MSVC and MinGW.
  set_target_properties(mm3_ui PROPERTIES PREFIX "")
endif()

foreach(t freetype rmlui_core rmlui_debugger)
  if(TARGET ${t})
    target_compile_options(${t} PRIVATE $<IF:$<BOOL:${MSVC}>,/w,-w>)
  endif()
endforeach()
