<div align="center">
  <strong>简体中文</strong> · <a href="README.ja.md">日本語</a> · <a href="README.en.md">English</a>
</div>

# Metal Max 3 — 静态重编译（NDS → C# / .NET 10）

《重装机兵 3》（*Metal Max 3*，NDS）的 **C# / .NET 10 原生静态重编译**移植项目。  
本项目不是传统模拟器：`NDSRecomp` 将 ARM9（含全部 4 个 Overlay）与 ARM7 机器码静态转译为 C#，运行时由 `NTRModern`、`LibRecomp` 与 Vulkan `NDSRenderer` 提供硬件行为与渲染能力。

项目目前可以完整播放片头、完成起名与开场剧情、进入大世界与战斗，并提供宽屏、高清材质、即时存档、联机框架与 1.5.4 单人增强等功能。

---

## 项目状态

- 静态重编译 ARM9 / ARM7 与全部 Overlay，原生运行在 .NET 10 上。
- 使用 SDL3 处理窗口、输入与音频，Vulkan 负责渲染，不依赖 WinForms / `winmm`。
- 独立 C++20 `src/ui/` UI 模块，基于 SDL3 + RmlUi，支持简中、繁中、英语、日语。
- 支持 ReadyToRun（R2R）预编译发布。
- `main` 为简体中文主开发分支，`Recomp-jp` 与 `Recomp-en` 分别为日文、英文移植分支。后续新功能在 `main` 开发，再合并到其他语言分支。

---

## 当前功能

### v1.9.0 新增功能（相对 v1.8.0）

| 功能 | 说明 |
|---|---|
| **画面滤镜系统** | 显示设置中的“滤镜 (F4)”扩展为 13 档：自动、像素点对点、平滑线性、锐化、扫描线、LCD 子像素、NDS 色彩校正、亮度/对比度、饱和度、NTSC 渗色、强锐化、DMG 绿屏、高清增强；上屏可用 F4 循环切换，下屏可独立选择滤镜与强度，菜单 UI 不受影响 |
| **横屏双屏比例与小屏位置** | 横屏并排模式新增 -150..150 的双屏比例滑条（约 3:1 极值）与居上/居中/居下位置；两屏保持 256×192 比例，触摸反算同步，修复 16:9 扩展误作用于下屏 |
| **敌人血量显示（实验性）** | 拥有「猎人之眼」并选择单体敌人时，可按全部/Boss/小怪范围显示血条与数值、仅血条或仅数值；在 F1 → 设置 → 实验性功能中调整 |
| **加载与音频优化** | 双核同步在 Halt 状态跳过无谓线程切换，减少场景切换/大世界加载时的卡顿；缓存 Halt 委托、优化卡带读取与 DMA 扇区搬运 |
| **战斗高清包更新** | `data/texturepack/battle_3d` 更新为 30 条内容哈希条目，继续保持仅远景背景使用 HD、敌人/前景不串图 |
| **安卓测试版（arm64-v8a）** | .NET 10 Android CoreCLR 原生测试版，RmlUi 设置/触摸 UI、Vulkan 2D/3D、Hw3D 4X、虚拟按键、手势设置抽屉、存档与日志导出；详细说明见发布目录的《安卓测试版说明》 |
| **Windows 快进稳定性热修复** | 修复 120FPS 插值 + 高刷新呈现模式下，无限制快进会绕过呈现节拍，导致 GPU 提交速率失控并可能触发 `vkQueueSubmit failed with ErrorDeviceLost` 的问题；现在快进仍加速模拟，但显示提交继续受目标刷新率节拍约束 |

> **v1.9.2 整合包默认配置**：在 v1.8.0 的开箱即用配置基础上增加滤镜强度、下屏滤镜、横屏比例/位置与敌人血量项目；上屏滤镜仍为 `pixel`（无后处理），下屏为 `auto`，默认不改变原有画面。默认开启战斗 HUD 拆分、战车菜单 Y 切换、遇敌率优化、多人载具（`gameplay.vehicle_passengers=true`，1.9.2 起默认开启，三辆摩托固定单席）、战斗高清背景与 120FPS 实验开关；「允许狗上车」仍默认关闭。整合包不包含任何个人存档与即时存档槽位。

### v1.8.0 特性支持矩阵

| 功能 | `main` 简体中文 | `Recomp-jp` 日文 | `Recomp-en` 英文 |
| --- | :---: | :---: | :---: |
| 八方向 / 斜向移动 | ✅ | ✅ | ✅ |
| 遇敌优化（低遇敌曲线） | ✅ | ✅ | ❌ |
| 2R 对话框 | ✅ | ❌ | ❌ |
| 按需图鉴 | ✅ | ❌ | ❌ |
| 共享货架 / 跨车装备 | ✅ | ✅ | ✅ |
| 掉落装载 / 掉落货架 | ✅ | ✅ | ✅ |

> 说明：`Recomp-jp` 当前启用四项代码类 1.5.4 特性；2R 与按需图鉴所需的 RAM 常驻代码无法由当前重编译宿主执行，资源包保留但未接线。`Recomp-en` 已实测确认八方向、共享货架、掉落装载可用；遇敌优化、2R 与按需图鉴仍按未验证或未启用处理；遇敌曲线已固化到生成代码，但运行时由“遇敌率优化”设置控制；默认关闭，仅在 F1 设置中开启后生效。

### v1.8.0 新增功能（相对 v1.7.5，main 分支）

| 功能 | 说明 |
|---|---|
| **战斗场景 16:9 高清材质包** | 按原版背景贴图内容哈希匹配 `battle_3d/manifest.json`；当前 19 条（16 个 256×256 图层为 2720×1530 16:9 AI 重绘/高清图 + BGB001 SKY/远山层）；仅远景背景多边形采样 HD，敌人/前景不串图 |
| **自定义金手指** | F1 → 设置 → 金手指页新增“自定义金手指”：地址写入 + Action Replay（AR）码、`data/cheats/custom.txt` 热重载/分组开关/外部编辑器；新增打开金手指面板键位（默认不绑定）；原版金手指新增敌人全物品掉落、背包首道具×99。详见 [`docs/自定义金手指.md`](docs/自定义金手指.md) |
| **战车菜单快捷切换（实验性）** | 设置 → 实验性功能开启（默认关闭，需重启）：Y 在战车装备/道具列表间切换，原 Y 整理道具改为 SELECT，保留光标与当前战车；仅匹配中文合并版/中文联机修复底包。详见 [`src/host/Experimental/README.md`](src/host/Experimental/README.md) |
| **遇敌率优化运行时开关** | 设置 → 实验性功能 → 遇敌率优化（默认关闭，即时生效）：开启后使用低遇敌曲线（>4 时 `4 + (原值-4)/8`），不改变遇敌判定间隔 |
| **手柄即时存档快捷键** | 修复 F5/F8/F6/F7 对应手柄按键/摇杆无法触发的问题；加入按住/边沿检测与菜单状态保护 |
| **实验性功能模块化 + 测试** | 统一注册/挂载入口；拆分 `EncounterRate` 与 `TankMenu`；复用 ROM 校验缓存；优化菜单提示图块渲染；新增 `tools/Experimental.Tests` 自动回归测试 |
| **文档与多语言** | 重构简中/日/英三语 README，补充 ROM 校验与功能支持矩阵，更新 v1.7.7 实测结果与 v1.8.0 高清包文档 |

> **整合包默认配置**：`data/settings.ini` 默认开启四项实验性功能——战斗场景玩家信息布局优化（`display.battle_hud_split=true`）、战车菜单 Y 切换（`gameplay.tank_menu_y_switch=true`）、遇敌率优化（`gameplay.encounter_rate_opt=true`）、多人载具（`gameplay.vehicle_passengers=true`，1.9.2 起默认开启）；`gameplay.allow_dog_vehicle` 仍默认关闭。同时默认开启 `video.hd_battle_bg=true`、`video.fps_120_experimental=true`。整合包不包含任何个人存档与即时存档槽位。

### 战斗场景高清材质包（v1.8.0，main 分支）

- **战斗场景 16:9 高清材质包**：按原版背景贴图内容哈希匹配 `data/texturepack/battle_3d/manifest.json`；当前 19 条（16 个 256×256 图层为 2720×1530 的 16:9 AI 重绘/高清图，另含 BGB001 的 SKY/远山层），不再依赖 VRAM 地址平铺。
- **战斗 HD 防串图**：背景 HD 仅允许远景背景多边形（全部顶点深度 ≥ 16,000,000）采样；敌人/前景即使复用同一 VRAM 地址与尺寸也回落原版贴图。
- **显存预算**：外部 HD 贴图表默认 512 MiB，可用 `MM3_HD_BUDGET_MB` 调整。

### 核心与运行时

- **原生静态重编译**：ARM9 / ARM7 机器码转译为 C#，非解释执行。
- **硬件行为运行时**：`NTRModern` / `LibRecomp` 提供 NDS 内存、ARM 指令语义、中断与调度；`NDSRenderer` 使用 Vulkan 渲染 2D/3D。
- **3D Geometry Engine 补全**：支持 `NORMAL`、`DIF_AMB`、`SPE_EMI`、`LIGHT_VECTOR`、`LIGHT_COLOR` 等指令，修复战斗中敌人表面发黑问题。

### 画面与 UI

- **16:9 宽屏与多种双屏布局**：水平双屏、画中画（PiP）、边缘填充与 `F11` 全屏切换。
- **战斗 HUD 分离**：战斗界面可拆分为独立 HUD，并使用 `FillMargins` 计算着色器填充边缘；战斗结算拾取/装载掉落物后自动还原下屏。
- **战斗高清材质与缩放**：支持 16:9 战斗 3D 高清材质、2x / 4x IR 缩放。
- **120FPS 模式**：基于 GX 命令流矩阵插值，降低高帧率模式下的残影与闪烁。
- **军绿/卡其主题 UI**：启动器、顶部菜单栏、设置面板、性能监控悬浮窗与调试工具。

### 游戏增强

- **1.5.4 单人增强特性**：八方向移动、低遇敌曲线、2R 对话框、按需图鉴、共享货架、掉落装载等；`main` 通过 `tools/MergeRom/merge_rom.py` 将增强代码重定位到扩展内存。
- **语言分支适配**：日文分支已修复 8dir 字面量池、X/Y 菜单与共享货架路径；英文分支已完成对应 1.5.4 特性适配与英文图鉴资源注入。
- **内存级即时存档**：8 个槽位，`F5` 保存、`F8` 进程内读取、`F6/F7` 切换槽位；键盘与手柄快捷键均支持（v1.8.0 修复手柄快捷键）；`F1` 菜单提供带缩略图的存档管理面板。详见 [`docs/即时存档.md`](docs/即时存档.md)。
- **广域网联机框架**：集成 dswan 广域网联机框架与联机 UI 面板，通过 HTTP 信令服务器、6 位房间码、UDP 打洞与自动中继连接双方；支持公网 / 局域网服务器切换、链路类型与 RTT 显示。当前双机联调处于战斗数据交换阶段，详见 [`docs/后续计划/广域网联机设计与当前进度.md`](docs/后续计划/广域网联机设计与当前进度.md)。
- **金手指系统**：支持宿主 RAM 类与 ARM9 补丁类金手指，重编译后由构建后处理自动恢复分支逻辑；v1.8.0 新增自定义金手指（地址写入 / AR 码 / 分组 / 热重载）与“敌人全物品掉落”“背包首道具×99”原版金手指。
- **实验性功能**：设置页统一管理；遇敌率优化（即时生效）、战车菜单 Y 切换（重启生效）；新增自动回归测试。
- **现代输入**：键盘映射可自定义，游戏手柄即插即用（含即时存档快捷键），鼠标可点击/拖拽下屏触摸区域。

---

## ROM 与校验值

本仓库**不包含任何任天堂或游戏版权资产**：不含 `.nds` ROM、固件/BIOS、游戏贴图/音频或预编译游戏二进制。请只使用你自己合法持有的 ROM。

| 语言 / 分支 | 推荐 ROM 文件名 | SHA-256 | SHA-1 |
| --- | --- | --- | --- |
| 简体中文 `main` | `mm3.nds`（1.5.4 合并版，程序实际加载的 ROM） | `8933d177a6f439433ea64dcac004b2d6d09fa80b33465e06943ad6bf1d1a7ff7` | `bac7455bfdb8f350e3f36e6cc7daab0e035847e0` |
| 日文 `Recomp-jp` | `Metal Max 3 (Japan).nds` | `ac9964b13915eb2576dcbde0aedaf879716954207c90c3ceb79b342d41569522` | `320901ad2778842e40a2c0c7871bb6bd2804cd75` |
| 英文 `Recomp-en` | `Metal Max 3 (Japan) [T-En by Metal Dreamers v1.0].nds` | `4c47388a075a2deee3cabd1e630e1968d844b51b0a29429e2743fa8ec00e3595` | `e1b3eff313b24c9975146500689d46af93b822bb` |

**中文版用哪个 ROM：**

- 程序实际读取的是 `dist\data\mm3.nds`，它由 `rom\mm3.nds` 复制而来，两者文件完全相同；运行时日志中的 `rom=...size=66713600` 指的就是这个文件。
- 当前 `rom\mm3.nds` / `dist\data\mm3.nds` 是 **1.5.4 合并后的版本**，SHA-1 为 `BAC7455BFDB8F350E3F36E6CC7DAAB0E035847E0`。

**编译 `main` 分支需要几个 ROM：**

- 如果你已经持有合并后的 `mm3.nds`（SHA-1 `BAC7455BFDB8F350E3F36E6CC7DAAB0E035847E0`），`build.ps1` 只需要这一个 ROM，放到 `rom\mm3.nds` 即可。
- 如果要从原始 ROM 自行重建合并版，则需要两个输入 ROM：
  1. 联机修复版底包：`重装机兵3(JP)(泛游系&游趣星&α聯合漢化組)(512Mb)联机对战修复版.nds`，SHA-1 `7D3208918257332B6B3C20E0CEB5FC94644DADC6`，SHA-256 `195E55B79F45123DF2DACC8A8FC4446E2A6ABC66928F185FED323E79821251D1`；
  2. 1.5.4 补丁版：`重装机兵3(1.5.4)-汉化-斜向移动_遇敌优化_2R对话框_按需图鉴_共享货架_掉落装载.nds`，SHA-1 `1A43B9DA04F64A98FFF23D4F7D864C712F63E2F5`，SHA-256 `14BD40738E96E0A4210B80498686D33711AE21739070C865A8DC42D7FCB7AC70`。
- 两个输入 ROM 通过 `tools/MergeRom/merge_rom.py` 生成上面的合并版 `mm3.nds`，再把合并版交给 `build.ps1`。仓库不直接分发任何 ROM。
- 日文与英文分支的补丁 ROM 也由构建工具从对应原版 ROM 生成，仓库不直接分发生成结果。

---

## 快速开始（Windows）

### 前置要求

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [CMake](https://cmake.org/) 3.22+ 与 C++20 编译器（首次构建独立 `src/ui/` 原生模块时需要）
- 支持 Vulkan 的显卡驱动
- 你自己合法持有的《重装机兵 3》NDS ROM
- 首次运行需要 NDS 固件转储：`dist/data/saves/mm3.ds.firmware`

### 构建与运行

1. 将对应语言的 ROM 放入 `rom/` 目录。
2. 在仓库根目录运行：

   ```powershell
   .\build.ps1 -Run
   ```

   或直接双击 `build.bat`。构建完成后运行 `dist\mm3.exe`（语言分支产物名可能带 `-jp` / `-en` 后缀）。
3. 无头日志模式：

   ```powershell
   .\dist\mm3.exe --seconds 30
   ```

> 构建说明：`build.ps1` 在 `src\ui` 源文件比 `mm3_ui.dll` 新时会自动重新编译原生 UI，避免新宿主调用旧 `mm3_ui.dll` 缺少导出函数（如自定义金手指接口 `mm3_ui_set_custom_cheats_text`）导致启动崩溃。

### 一键编译更新到 dist（保留配置/高清包/ROM/固件/存档）

更新代码后，推荐直接**双击**仓库根目录的 `一键编译到dist.bat`（或命令行运行 `.\build_update_dist.ps1`）。脚本会自动：

1. 等待正在运行的 `mm3.exe` 退出；
2. 检查 `src\ui`，源文件更新/`mm3_ui.dll` 缺失或缺少导出时自动重编译原生 UI；
3. 自动判断是否需要重编译 ARM9/ARM7（`recomp\`、金手指补丁、`tools\NDSRecomp`、`src\recompiled_lib*` 等比 `build\recompiled` 新时自动加 `-ForceRecomp`）；
4. 调用 `build.ps1` 编译并发布到 `dist`，覆盖旧运行库/程序；
5. **保留** `dist\data\settings.ini`、`saves`（固件/存档/即时存档槽）、`cheats`、`texturepack`（含 `battle_3d`）与 `data\mm3.nds`；
6. 校验关键 DLL 与 `mm3_ui_set_custom_cheats_text` 导出。

可选参数：

```powershell
.\build_update_dist.ps1            # 日常：自动判断，保留数据
.\build_update_dist.ps1 -ForceRecomp   # 强制重跑 RomPrep + NDSRecomp
.\build_update_dist.ps1 -SyncHd    # 先从工作区同步 battle_3d 再编译
.\build_update_dist.ps1 -Run       # 编译完成后启动 dist\mm3.exe
```

说明：默认**不会**动现有高清包/配置/存档；只有 `-SyncHd` 才会从 `05_战斗场景_按场景分层` 重建 `dist\data\texturepack\battle_3d`。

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

按键可在设置面板中自定义，也支持游戏手柄。

---

## 目录结构

```text
MM3-StaticRecomp/
├── build.ps1 / build.bat        # 一键构建脚本
├── rom/                         # 放置你自己的 .nds ROM（git 忽略）
├── runtime/                     # NTRModern / LibRecomp / NDSRenderer 运行时
├── recomp/                      # 重编译配置与符号表
├── src/
│   ├── host/                    # SDL3 宿主、Vulkan 桥接、输入与 UI 集成
│   ├── ui/                      # SDL3 + RmlUi 原生 UI 模块
│   ├── recompiled_lib/          # ARM9 重编译 C# 工程
│   └── recompiled_lib_arm7/     # ARM7 重编译 C# 工程
├── tools/
│   ├── NDSRecomp/               # 静态重编译器
│   ├── RomPrep/                 # BLZ / Overlay 预处理
│   └── MergeRom/                # 1.5.4 合并与扩展内存重定位
└── docs/                        # 设计与排查文档
```

---

## 多语言分支

| 分支 | 语言 | 说明 |
| --- | --- | --- |
| `main` | 简体中文 | 主开发分支，新功能优先在此实现 |
| `Recomp-jp` | 日文 | 基于日版 ROM 的移植分支 |
| `Recomp-en` | 英文 | 基于英文翻译版 ROM 的移植分支 |

本页为默认简体中文 README；日语与英语版本分别见 [`README.ja.md`](README.ja.md) 与 [`README.en.md`](README.en.md)。多语言 README 验收通过后再同步到对应语言分支。

---

## 贡献者

- **lvmaozilinke**（项目作者 / 维护者）：静态重编译管线（`NDSRecomp` / `RomPrep`）、`NTRModern` / `LibRecomp` / `NDSRenderer` 运行时与 Vulkan 渲染、SDL3 + RmlUi 原生 UI、联机、金手指、1.5.4 增强特性合并与发布包。
- **lllllin**（GitHub [@zwt13703](https://github.com/zwt13703)）：内存级即时存档 / 读档功能（PR #1，含 8 槽位、`F5`/`F8`、`F6/F7`、`F1` 存档面板、机器状态快照与 [`docs/即时存档.md`](docs/即时存档.md)）；手柄即时存档快捷键修复（PR #2）；自定义金手指（PR #3，含地址写入/AR 码/自定义面板/新内置金手指）；战车菜单 Y 切换与实验性功能模块化重构、自动回归测试（PR #4/#5）。
- 感谢所有提交问题反馈、测试存档、翻译与参与讨论的玩家和开发者。

---

## 发布版本

- **v1.9.0 本地整合包**：包含 Windows x64 开箱即用包（内置 ROM、固件、30 条战斗高清包、默认配置与运行库）及 Android arm64-v8a 测试版 APK。发布说明与校验值以发布目录为准。
- GitHub Releases 的普通发布包**不包含**游戏 ROM、NDS 固件与战斗贴图素材包；请自备合法持有的 ROM 与固件。
- 需要开箱即用（已内置 ROM / 固件 / 战斗场景高清贴图素材）的版本，请使用发布目录中的整合包；整合包同样只应在合法持有游戏 ROM 的前提下使用。

---

## 参考项目与工具致谢

- **`NDSRecomp`**：静态重编译器核心，本仓库 `tools/NDSRecomp` 基于其适配改造。
- **`NDSModernRuntime`**：NDS 硬件运行时与 Vulkan 渲染框架参考来源。
- **`FFCCEOT-Recomp`**：SDL3 + RmlUi UI 框架与纤程上下文切换方案参考。
- **`DS-Kart-Recompiled`**：缺失函数收集、`xmap` 补全与 IRQ 调度唤醒思路参考。
- **`DQIV-Recompiled` / `egg-of-time` / `ndsrecomp`**：16:9 扩展、静态重编译工程实践参考。
- **`ghidra` / `dsd` / `desmume`**：函数符号逆向分析、ARM9 Overlay 提取与模拟器对照调试工具。
