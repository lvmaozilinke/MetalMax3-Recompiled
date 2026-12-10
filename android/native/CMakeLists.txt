# --- Android NDK cross-compilation of the native UI layer (RmlUi 6.3 + FreeType 2.14.3) ---
#
# This project intentionally does NOT depend on SDL3: on Android the host is the managed
# .NET Activity, which owns the ANativeWindow and feeds input directly. The platform-specific
# bits are isolated in si_android.cpp (system interface) / rml_platform_android.cpp.
#
# Phase 1a scope: prove that RmlUi + FreeType cross-compile and link for arm64-v8a.
# The shared library below is grown into the full mm3_ui in later phases.
#
cmake_minimum_required(VERSION 3.22)
project(mm3_ui_android C CXX)

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# Android 15+ requires 16 KB page alignment for arm64 shared libraries.
add_link_options(-Wl,-z,max-page-size=16384)

# NDK injects -g even in Release; strip the shipped library (44 MB -> a few MB).
add_link_options(-Wl,--strip-all)

# ---------------------------------------------------------------------------
# Third-party sources. Prefer an explicit override, then the local .deps cache
# (this repo is built offline; see docs/BUILDING_ANDROID.md).
# ---------------------------------------------------------------------------
set(MM3_DEPS_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../.deps" CACHE PATH "Local dependency cache")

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
message(STATUS "RmlUi:    ${MM3_RMLUI_DIR}")
message(STATUS "FreeType: ${MM3_FREETYPE_DIR}")

# ---------------------------------------------------------------------------
# FreeType (static, all optional codecs disabled -> no zlib/png/bzip2/harfbuzz)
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
# RmlUi 6.3 (static, FreeType font engine, no samples/tests/PCH)
# ---------------------------------------------------------------------------
set(RMLUI_SAMPLES             OFF CACHE BOOL "" FORCE)
set(RMLUI_TESTS               OFF CACHE BOOL "" FORCE)
set(RMLUI_PRECOMPILED_HEADERS OFF CACHE BOOL "" FORCE)
set(RMLUI_FONT_ENGINE         "freetype" CACHE STRING "" FORCE)
add_subdirectory("${MM3_RMLUI_DIR}" "${CMAKE_CURRENT_BINARY_DIR}/rmlui" EXCLUDE_FROM_ALL)

# ---------------------------------------------------------------------------
# Probe shared library: links RmlUi + FreeType and instantiates a context, so a
# successful build proves the whole cross toolchain works on the target ABI.
# ---------------------------------------------------------------------------
add_library(mm3_ui SHARED probe.cpp)
target_include_directories(mm3_ui PRIVATE "${MM3_RMLUI_DIR}/Include")
target_link_libraries(mm3_ui PRIVATE RmlUi::RmlUi)
target_compile_definitions(mm3_ui PRIVATE RMLUI_STATIC_DEFINE=1)
set_target_properties(mm3_ui PROPERTIES
  LIBRARY_OUTPUT_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/out"
  OUTPUT_NAME "mm3_ui")

# Keep third-party warnings out of our build log.
foreach(t freetype rmlui_core rmlui_debugger)
  if(TARGET ${t})
    target_compile_options(${t} PRIVATE -w)
  endif()
endforeach()
