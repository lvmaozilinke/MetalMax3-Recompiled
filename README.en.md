<div align="center">
  <a href="README.md">简体中文</a> · <a href="README.ja.md">日本語</a> · <strong>English</strong>
</div>

# Metal Max 3 — Static Recompilation (NDS → C# / .NET 10)

A **native C# / .NET 10 static recompilation** of *Metal Max 3* for Nintendo DS.  
This project is not a traditional emulator: `NDSRecomp` statically translates ARM9 (including all four overlays) and ARM7 machine code into C#, while `NTRModern`, `LibRecomp`, and the Vulkan `NDSRenderer` provide hardware behavior and rendering.

The game can play through the intro, character naming, opening story, overworld, and battles. It also adds widescreen support, HD textures, save states, an online framework, and 1.5.4 single-player enhancements.

---

## Project Status

- Static recompilation of ARM9, ARM7, and all overlays, running natively on .NET 10.
- SDL3 handles windows, input, and audio; Vulkan handles rendering. No WinForms / `winmm` dependency.
- Native C++20 `src/ui/` module based on SDL3 + RmlUi, with Simplified Chinese, Traditional Chinese, English, and Japanese UI languages.
- ReadyToRun (R2R) precompiled publishing is supported.
- `main` is the Simplified Chinese development branch; `Recomp-jp` and `Recomp-en` are Japanese and English ports. New features are developed on `main` and then merged into the language branches.

---

## Features

### v1.7.7 Feature Support Matrix

| Feature | `main` Simplified Chinese | `Recomp-jp` Japanese | `Recomp-en` English |
| --- | :---: | :---: | :---: |
| Eight-direction / diagonal movement | ✅ | ✅ | ✅ |
| Low encounter curve | ✅ | ✅ | ❌ |
| 2R dialogue box | ✅ | ❌ | ❌ |
| On-demand bestiary | ✅ | ❌ | ❌ |
| Shared shelf / cross-vehicle equipment | ✅ | ✅ | ✅ |
| Drop loading / drop shelf | ✅ | ✅ | ✅ |

> Note: `Recomp-jp` currently enables the four code-only 1.5.4 features. The 2R dialogue and on-demand bestiary require RAM-resident code that the current recompiled host cannot execute; their resource pack is retained but not wired up. `Recomp-en` has confirmed support for diagonal movement, the shared shelf, and drop loading; the encounter setting, 2R dialogue, and bestiary remain unverified or unavailable. The encounter curve is baked into generated code and gated at runtime by the "Encounter Rate Opt" setting; it is off by default and only takes effect after being enabled in the F1 settings.

### Core and Runtime

- **Native static recompilation**: ARM9 / ARM7 machine code is translated to C#, not interpreted.
- **Hardware runtime**: `NTRModern` / `LibRecomp` implement NDS memory, ARM semantics, interrupts, and scheduling; `NDSRenderer` renders 2D/3D through Vulkan.
- **3D Geometry Engine support**: `NORMAL`, `DIF_AMB`, `SPE_EMI`, `LIGHT_VECTOR`, `LIGHT_COLOR`, and related instructions, fixing dark enemy shading in battles.

### Graphics and UI

- **16:9 widescreen and dual-screen layouts**: horizontal dual screen, picture-in-picture, margin filling, and `F11` fullscreen.
- **Battle HUD split**: separate battle HUD with `FillMargins` compute shader; bottom screen is restored after battle pickup/loading.
- **Battle HD textures and scaling**: 16:9 3D battle HD textures and 2x / 4x IR scaling.
- **120FPS mode**: matrix interpolation over the GX command stream to reduce artifacts at high frame rates.
- **Olive/khaki themed UI**: launcher, top menu bar, settings panels, performance overlay, and debugging tools.

### Gameplay Enhancements

- **1.5.4 single-player enhancements**: eight-direction movement, low encounter curve, 2R dialogue box, on-demand bestiary, shared shelf, and auto-loading drops. On `main`, `tools/MergeRom/merge_rom.py` relocates the enhancement code into extended memory.
- **Language-branch adaptations**: the Japanese branch fixes 8dir literal pools, X/Y menus, and shared-shelf paths; the English branch includes the corresponding 1.5.4 code adaptations and English bestiary resources.
- **In-memory save states**: 8 slots, `F5` save, `F8` in-process load, `F6/F7` slot switching, and an `F1` thumbnail-based save manager. See [`docs/即时存档.md`](docs/即时存档.md).
- **WAN multiplayer framework**: dswan integration and an in-game online UI panel. It uses an HTTP signaling server, 6-digit room codes, UDP hole punching, and automatic relay fallback; it supports public/LAN server switching and live link/RTT display. Two-machine battle synchronization is still under active testing, see [`docs/后续计划/广域网联机设计与当前进度.md`](docs/后续计划/广域网联机设计与当前进度.md).
- **Cheats**: host RAM cheats and ARM9 patch cheats; build-time post-processing restores ARM9 branches after recompilation.
- **Modern input**: configurable keyboard mapping, gamepad support, and mouse click/drag for the lower touch screen.

---

## ROM Files and Checksums

This repository contains **no Nintendo or game copyrighted assets**: no `.nds` ROM, firmware/BIOS, game textures/audio, or prebuilt game binaries. Use only ROMs you legally own.

| Language / Branch | Recommended ROM filename | SHA-256 | SHA-1 |
| --- | --- | --- | --- |
| Simplified Chinese `main` | `mm3.nds` (1.5.4 merged; ROM actually loaded by the app) | `8933d177a6f439433ea64dcac004b2d6d09fa80b33465e06943ad6bf1d1a7ff7` | `bac7455bfdb8f350e3f36e6cc7daab0e035847e0` |
| Japanese `Recomp-jp` | `Metal Max 3 (Japan).nds` | `ac9964b13915eb2576dcbde0aedaf879716954207c90c3ceb79b342d41569522` | `320901ad2778842e40a2c0c7871bb6bd2804cd75` |
| English `Recomp-en` | `Metal Max 3 (Japan) [T-En by Metal Dreamers v1.0].nds` | `4c47388a075a2deee3cabd1e630e1968d844b51b0a29429e2743fa8ec00e3595` | `e1b3eff313b24c9975146500689d46af93b822bb` |

**Which Chinese ROM is used?**

- The app loads `dist\data\mm3.nds`, copied byte-for-byte from `rom\mm3.nds`. The runtime log line `rom=...size=66713600` refers to this file.
- The current `rom\mm3.nds` / `dist\data\mm3.nds` is the **1.5.4 merged image**, SHA-1 `BAC7455BFDB8F350E3F36E6CC7DAAB0E035847E0`.

**How many ROMs are needed to build `main`?**

- If you already have the merged `mm3.nds` (SHA-1 `BAC7455BFDB8F350E3F36E6CC7DAAB0E035847E0`), `build.ps1` needs only that one ROM at `rom\mm3.nds`.
- To rebuild the merged image from source ROMs, two input ROMs are required:
  1. Online-fix base: `重装机兵3(JP)(泛游系&游趣星&α聯合漢化組)(512Mb)联机对战修复版.nds`, SHA-1 `7D3208918257332B6B3C20E0CEB5FC94644DADC6`, SHA-256 `195E55B79F45123DF2DACC8A8FC4446E2A6ABC66928F185FED323E79821251D1`;
  2. 1.5.4 patch ROM: `重装机兵3(1.5.4)-汉化-斜向移动_遇敌优化_2R对话框_按需图鉴_共享货架_掉落装载.nds`, SHA-1 `1A43B9DA04F64A98FFF23D4F7D864C712F63E2F5`, SHA-256 `14BD40738E96E0A4210B80498686D33711AE21739070C865A8DC42D7FCB7AC70`.
- Run `tools/MergeRom/merge_rom.py` with the two inputs to produce the merged `mm3.nds`, then pass that merged ROM to `build.ps1`. No ROM is distributed by this repository.
- Japanese and English patched images are also generated locally from the corresponding original ROMs by the build tools.

---

## Quick Start (Windows)

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [CMake](https://cmake.org/) 3.22+ and a C++20 compiler (needed the first time the native `src/ui/` module is built)
- A Vulkan-capable GPU driver
- A legally owned *Metal Max 3* NDS ROM
- NDS firmware dump on first run: `dist/data/saves/mm3.ds.firmware`

### Build and Run

1. Place the ROM for your language branch in `rom/`.
2. From the repository root, run:

   ```powershell
   .\build.ps1 -Run
   ```

   Or double-click `build.bat`. The executable will be written to `dist` (`mm3.exe`, or a language-specific name such as `mm3-jp.exe` / `mm3-en.exe`).
3. Headless logging mode:

   ```powershell
   .\dist\mm3.exe --seconds 30
   ```

---

## Default Controls

| NDS Button | Keyboard |
| --- | --- |
| D-pad | `W` / `S` / `A` / `D` |
| A / B / X / Y | `K` / `J` / `U` / `I` |
| L / R | `Q` / `E` |
| Select / Start | `1` / `2` |
| Touch screen | Left mouse click / drag |
| Show / hide menu bar | `F1` or move the mouse to the top edge |
| Fullscreen | `F11` |

Controls can be remapped in the settings panel; gamepads are supported.

---

## Repository Layout

```text
MM3-StaticRecomp/
├── build.ps1 / build.bat        # One-click build script
├── rom/                         # Your own .nds ROM (git-ignored)
├── runtime/                     # NTRModern / LibRecomp / NDSRenderer runtime
├── recomp/                      # Recompilation configs and symbol maps
├── src/
│   ├── host/                    # SDL3 host, Vulkan bridge, input, UI integration
│   ├── ui/                      # SDL3 + RmlUi native UI module
│   ├── recompiled_lib/          # ARM9 recompiled C# project
│   └── recompiled_lib_arm7/     # ARM7 recompiled C# project
├── tools/
│   ├── NDSRecomp/               # Static recompiler
│   ├── RomPrep/                 # BLZ / overlay preprocessing
│   └── MergeRom/                # 1.5.4 merge and extended-memory relocation
└── docs/                        # Design and debugging documents
```

---

## Language Branches

| Branch | Language | Description |
| --- | --- | --- |
| `main` | Simplified Chinese | Main development branch; new features land here first |
| `Recomp-jp` | Japanese | Japanese ROM port |
| `Recomp-en` | English | English translation ROM port |

This page is the default English README. The Simplified Chinese and Japanese versions are [`README.md`](README.md) and [`README.ja.md`](README.ja.md). Localized READMEs will be synchronized to their branches after review.

---

## Contributors

- **lvmaozilinke** (author / maintainer): static recompilation pipeline (`NDSRecomp` / `RomPrep`), `NTRModern` / `LibRecomp` / `NDSRenderer` runtime and Vulkan renderer, SDL3 + RmlUi native UI, online play, cheats, 1.5.4 enhancement merging, and release packages.
- **lllllin** (GitHub [@zwt13703](https://github.com/zwt13703)): in-memory save states / loading, including 8 slots, `F5`/`F8`, `F6/F7`, the `F1` save manager, full machine-state snapshots, recompiler resume-point generator support, and [`docs/即时存档.md`](docs/即时存档.md), PR #1.
- Thanks to everyone reporting issues, providing test saves and translations, and participating in discussions.

---

## Releases

- Standard GitHub Releases **do not include** game ROMs, NDS firmware, or battle texture packs. Bring your own legally owned ROM and firmware.
- All-in-one packages with ROM / firmware / HD textures are available in the release directory and should only be used by players who legally own the game.

---

## References and Acknowledgements

- **`NDSRecomp`**: core static recompiler; `tools/NDSRecomp` is based on it.
- **`NDSModernRuntime`**: reference for NDS hardware runtime and Vulkan rendering.
- **`FFCCEOT-Recomp`**: reference for SDL3 + RmlUi UI and high-token fiber context switching.
- **`DS-Kart-Recompiled`**: reference for missing-function collection, `xmap` completion, and IRQ wakeup scheduling.
- **`DQIV-Recompiled` / `egg-of-time` / `ndsrecomp`**: references for widescreen extensions and static recompilation practices.
- **`ghidra` / `dsd` / `desmume`**: tools for symbol recovery, ARM9 overlay extraction, and emulator comparison.
