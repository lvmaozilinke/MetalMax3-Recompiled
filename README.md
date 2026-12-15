# Metal Max 3 — 静态重编译（NDS → C# / .NET 10）

《重装机兵 3》（*Metal Max 3*，NDS）的 **C# / .NET 10 原生静态重编译**移植项目（非传统模拟器）。
通过 `NDSRecomp` 将 ARM9（含全部 4 个 Overlay）与 ARM7 机器码静态转译为 C#，配合 `NTRModern` + `LibRecomp` + Vulkan `NDSRenderer` 在 PC 上以 ~60 FPS 原生运行。

> **当前进度：已亮屏、可进入游戏与战斗，宿主已升级为跨平台 SDL3 + RmlUi（《重装机兵 3》军绿/卡其风格）UI，支持 ReadyToRun (R2R) 预编译发布**
> - ✅ 完整播完版权/开发商 Logo 与 *METAL MAX 3* 片头动画，可通过起名确认与开场剧情进入实机游玩
> - ✅ 补全 NDS 3D Geometry Engine 光照指令（`NORMAL` / `DIF_AMB` / `SPE_EMI` / `LIGHT_VECTOR` / `LIGHT_COLOR`），修复战斗中敌人表面发黑遮罩问题
> - ✅ 宿主升级为跨平台 `.NET 10` + `SDL3` + `Vulkan`，移除 WinForms / `winmm` 平台依赖，支持 R2R 预编译加速
> - ✅ 新增独立 C++20 `src/ui/`（SDL3 + RmlUi Vulkan）UI 模块：军绿/卡其主题风格，支持 `zh-CN` / `zh-TW` / `en` / `ja` 多语言、启动器（Prelaunch）、顶部悬停 / `F1` 菜单栏、性能监控悬浮窗及调试工具

---

## 特殊功能（相较于原版新增）

相比原版 NDS 实机，本项目新增了以下原生 PC 特性与增强功能：
- **原生静态重编译与高性能运行**：非传统模拟器，将 ARM9/ARM7 机器码静态转译为 C# / .NET 10（支持 ReadyToRun 预编译），通过 Vulkan 硬件渲染与 SDL3 音频输出，实现流畅高帧率运行。
- **16:9 宽屏与多种双屏布局**：支持 16:9 宽高比预设、水平双屏（Horizontal）、画中画（PiP，支持多种尺寸与外黑边/边缘叠放）及全屏切换（`F11`）。
- **战斗 HUD 分离与边缘填充**：支持战斗界面 HUD 分离（Battle HUD Split）与 `FillMargins` 计算着色器，优化宽屏下的战斗视觉与黑边填充体验；战斗结算拾取/装载掉落物时自动还原下屏。
- **1.5.4 单人增强特性合并（扩展内存重定位）**：支持通过 `tools/MergeRom/merge_rom.py` 将 1.5.4 增强特性（八方向移动、遇敌优化、2R 对话框、按需图鉴、共享货架、掉落装载）重定位至扩展内存（`0x01F00000..0x01F40000`），同时完整保留联机修复版底包逻辑与资源。
- **专属主题 UI 与多语言支持**：内置《重装机兵 3》军绿/卡其（Olive/Khaki）风格独立 UI，支持简中/繁中/英/日四语切换、启动器、画面/布局/音频设置及调试工具（Debug Tools）。
- **内存级即时存档（8 槽位）**：F1 菜单直接有「即时存档」入口，8 个大卡片显示槽位号、保存时间、当时截图和保存/读取/删除按钮；点击卡片左侧可设为当前槽位；`F5` 保存当前状态、`F8` 进程内立即读档（不重启游戏），支持战斗、对话、菜单等任意时刻；`F6/F7` 切换槽位，快捷键提示随按键设置实时更新。详见 [`docs/即时存档.md`](docs/即时存档.md)。
- **实时性能监控悬浮窗**：内置 FPS、帧时间等实时性能监控叠加层与性能尖峰日志。
- **现代键鼠与手柄操作**：完整支持键盘自定义映射、游戏手柄即插即用，以及鼠标左键直接点击/拖拽操作下屏触摸。

---

## 免责声明（不含任何游戏资产）

**本仓库不包含任何任天堂或游戏版权资产**：不含 `.nds` ROM、不含固件/BIOS、不含游戏贴图/音频、也不包含预生成或预编译的游戏二进制文件。
所有游戏代码均由你在本地通过自己的原版 ROM 运行 `build.ps1` 生成与编译。

---

## 目录结构

```text
MM3-StaticRecomp/
├── build.ps1 / build.bat        # 一键构建脚本（从 rom/ 读取 ROM → 解压 Overlay → 重编译 → 输出 dist/mm3.exe）
├── rom/                         # 放置你的 .nds ROM（已被 .gitignore 忽略）
├── runtime/                     # 干净的 NDS 硬件运行库（NTRModern / LibRecomp / NDSRenderer）
├── recomp/                      # 重编译配置（arm9.toml / arm7.toml）与符号表（xmap）
├── src/
│   ├── host/                    # 跨平台 SDL3 宿主机窗口、Vulkan 渲染桥接、键鼠/手柄映射与 UI 桥接
│   ├── ui/                      # 独立 C++20 SDL3 + RmlUi (Dusklight 风格) Vulkan UI 模块（输出 mm3_ui.dll）
│   ├── recompiled_lib/          # ARM9 重编译 C# 工程（编译 build/recompiled/ARM9）
│   └── recompiled_lib_arm7/     # ARM7 重编译 C# 工程（编译 build/recompiled/ARM7）
├── tools/
│   ├── NDSRecomp/               # 静态重编译器源码
│   └── RomPrep/                 # 纯 .NET 10 BLZ Overlay 解压工具
└── docs/                        # 历史排查记录与技术归档
    └── AI_RECOMP_GUIDE.md       # 给 AI / 开发者看的 NDS《重装机兵》系列静态重编译方法论与避坑指南
```

---

## 快速开始（Windows）

### 前置要求
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [CMake](https://cmake.org/) 3.22+ 与 C++20 编译器（首次构建独立 `src/ui/` 原生模块时需要）
- 支持 Vulkan 的显卡驱动
- 你自己持有的《重装机兵 3》NDS ROM：
  - **当前默认底包**：`重装机兵3(JP)(泛游系&游趣星&α聯合漢化組)(512Mb)联机对战修复版.nds`（`BM9J`，已验证 SHA-1：`7D3208918257332B6B3C20E0CEB5FC94644DADC6`）；若使用 `tools/MergeRom/merge_rom.py` 合并 1.5.4 补丁版，合并后 ROM SHA-1 为 `BAC7455BFDB8F350E3F36E6CC7DAAB0E035847E0`。
  - **日版分支（`Recomp-jp`）底包**：`Metal Max 3 (Japan).nds`（`BM9J`），SHA-256：`ac9964b13915eb2576dcbde0aedaf879716954207c90c3ceb79b342d41569522`，SHA-1：`320901ad2778842e40a2c0c7871bb6bd2804cd75`。该分支通过 `tools/ExternalPatches/jp_154.toml` 生成 `tools/ExternalPatches/mm3_patched.nds` 并据此重编译 C#；该生成镜像 SHA-256：`5f9d25c7f62d5d1c54a860efff46c279e3b6c2dfe5cb900c72a5868af4c5f54f`。
- 你自己持有的 NDS 固件转储（首次运行需放在 `dist/data/saves/mm3.ds.firmware`）

### 一键构建与运行

1. 将你的 `.nds` ROM 放入 `rom/` 目录（任意 `.nds` 文件名均可）。
2. 在仓库根目录运行：
   ```powershell
   .\build.ps1 -Run
   ```
   （或直接双击 `build.bat`，构建完成后运行 `dist\mm3.exe`）。
3. 可选无头日志遥测模式（无需窗口/截图，用于自动化测试）：
   ```powershell
   .\dist\mm3.exe --seconds 30
   ```

---

## 默认按键映射

| NDS 按键 | 键盘映射 |
| --- | --- |
| 上 / 下 / 左 / 右 | `W` / `S` / `A` / `D` |
| A / B / X / Y | `K` / `J` / `U` / `I` |
| L / R | `Q` / `E` |
| Select / Start | `1` / `2` |
| 触摸屏（下屏） | 鼠标左键点击 / 拖拽 |
| 显示 / 隐藏菜单栏 | `F1` 或鼠标移至窗口顶部 |
| 全屏切换 | `F11` |

---

## 贡献者

- **lvmaozilinke**（项目作者 / 维护者）：静态重编译管线（`NDSRecomp` / `RomPrep`）、`NTRModern` / `LibRecomp` / `NDSRenderer` 运行时与 Vulkan 渲染、SDL3 + RmlUi 原生 UI、联机（dswan）、单人金手指系统、1.5.4 增强特性合并与整合包发布等。
- **lllllin**（GitHub [@zwt13703](https://github.com/zwt13703)）：**内存级即时存档 / 读档**功能（8 槽位、`F5`/`F8` 保存与进程内读取、`F6`/`F7` 切换槽位、`F1`「即时存档」面板、完整机器状态快照与恢复、重编译续点生成器支持，以及 [`docs/即时存档.md`](docs/即时存档.md) 等文档，PR #1）。
- 感谢所有提交问题反馈、提供测试存档与参与讨论的玩家和开发者。

---

## 发布版本

- GitHub Releases 提供的发布包**不包含**游戏 ROM、NDS 固件与战斗贴图素材包；请自备合法持有的《重装机兵 3》NDS ROM，并将 ROM 放到程序目录的 `data/mm3.nds`、固件放到 `data/saves/mm3.ds.firmware` 后运行 `mm3.exe`。
- 需要开箱即用（已内置 ROM / 固件 / 高清贴图素材）的版本，请使用发布目录中的整合包；整合包同样只应在合法持有游戏 ROM 的前提下使用。

---

## 参考项目与工具致谢

本项目在静态重编译、硬件运行时、UI 框架与逆向分析过程中参考或使用了以下项目与工具（对应本地 `tool/` 参考目录）：

- **`NDSRecomp`**：静态重编译器核心，本仓库 `tools/NDSRecomp` 基于其进行适配改造，用于将 ARM9/ARM7 机器码静态转译为 C#。
- **`NDSModernRuntime`**：NDS 硬件运行时与 Vulkan 渲染框架参考来源（对应 `runtime/NTRModern`、`runtime/LibRecomp`、`runtime/NDSRenderer`）。
- **`FFCCEOT-Recomp`**：参考其 Dusklight 风格 `SDL3 + RmlUi` UI 框架（`src/ui/`，详见 [`NOTICE.md`](NOTICE.md)），以及纤程上下文切换的高位 Token（`0xEE000000`）方案。
- **`DS-Kart-Recompiled`**：参考其缺失函数运行时反馈闭环（`missing` 函数收集与 `xmap` 补全）及 IRQ 退出时的调度唤醒（reschedule）思路。
- **`DQIV-Recompiled` / `egg-of-time` / `ndsrecomp`**：作为 16:9 宽屏画面扩展、原生化改造与静态重编译工程实践的参考项目。
- **`ghidra` / `dsd` / `desmume`**：用于函数符号逆向分析、ARM9 Overlay 提取与原版模拟器状态对照调试。
