# Metal Max 3 — 静态重编译（NDS → C# / .NET 10）

《重装机兵 3》（*Metal Max 3*，NDS）的 **C# / .NET 10 原生静态重编译**移植项目（非传统模拟器）。
通过 `NDSRecomp` 将 ARM9（含全部 4 个 Overlay）与 ARM7 机器码静态转译为 C#，配合 `NTRModern` + `LibRecomp` + Vulkan `NDSRenderer` 在 PC 上以 ~60 FPS 原生运行。

> **当前进度：已亮屏、有声音与键鼠交互，可过标题/起名确认进入开场剧情与实机画面**
> - ✅ 完整播完版权/开发商 Logo 与 *METAL MAX 3* 片头动画
> - ✅ 通过 `ov0` + DS-Protect 校验并稳定进入标题画面（~58–60 FPS）
> - ✅ 支持实时立体声音频输出（`winmm` `32768 Hz`）与键鼠控制（已屏蔽中文输入法干扰）
> - ✅ 可通过主角起名确认并进入后续开场剧情与 3D/2D 场景（已补全 `FUN_02030C80` / `02030D38` / `020313C8` 与 ARM9 DMA Mode 7 GXFIFO）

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
│   ├── host/                    # 宿主机窗口、Vulkan 渲染桥接、键鼠映射与最小补丁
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
- 支持 Vulkan 的显卡驱动
- 你自己持有的《重装机兵 3》NDS ROM（`BM9J`，已验证 SHA-1：`7D3208918257332B6B3C20E0CEB5FC94644DADC6`）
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
