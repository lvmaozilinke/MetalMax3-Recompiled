# Metal Max 3 静态重编译 — 高清渲染、战斗 3D 贴图替换与 60fps 性能优化指南

> 更新日期：2026-12-20  
> 所有新增特性均通过环境变量开关控制，**默认关闭时 100% 保持原版基线行为**。

---

## 一、核心功能总览

| 功能模块 | 环境变量开关 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- |
| **大世界真 60fps 解锁（零热路径开销）** | `MM3_CPU_BUDGET_SCALE` | `1.0` | 推荐 `1.5`（可选 `1.5`~`2.0`）。放大每扫描线模拟周期预算，并同步对 `Video`、`FramePacer`、`Sound`（音高+采样时钟）与 `Timers` 做数学归一，彻底消除大世界 30fps 慢动作，且音乐与 60Hz 现实帧率 100% 原速 |
| **3D 内部高分辨率渲染（IR Scale）** | `MM3_IR_SCALE` | `1` | 支持 `1`（256×192）/ `2`（512×384）/ `4`（1024×768）。`OnScreen()` 直接按高分辨率视口计算顶点坐标（子像素精度），`Scale3D > 1` 时跳过 O(W²) 原生 AA 前缀和，保留 2D UI 原生清晰度 |
| **战斗 L 型 3D 模型 16:9 拓宽 + 高清贴图替换** | `MM3_HD_BATTLE_BG` | `0` | 设为 `1` 开启。在 16:9 宽屏下自动横向拓宽远景 3D 战斗背景多边形消除黑边，并支持从 `data/texturepack/battle_3d/` 加载任意分辨率（如 2K/4K）高清 RGBA PNG 贴图（保留 12.4 子纹素 UV 精度 + 2×2 双线性插值） |
| **大世界（非战斗）远景贴图高清替换** | `MM3_HD_BATTLE_BG` | `0` | 与战斗共用开关。设为 `1` 且存在 `data/texturepack/world_3d/manifest.json` 时，非战斗帧按当前远景贴图**内容哈希**匹配并绑定任意分辨率 RGBA PNG；主层与 16:9 宽屏边距层都覆盖。只作用于 `z >= 16,000,000` 的远景多边形，前景/人物不受影响；未提供的贴图自动回落原 VRAM，可分批追加 |
| **解除几何引擎硬件周期扣除** | `MM3_UNLOCK_GE_CYCLES` | `0` | 设为 `1` 开启。解除 NDS 几何命令硬件周期扣除 |
| **ARM9 原生加速补丁** | `MM3_DISABLE_FAST_PATCHES` | `0`（默认开启） | 默认原生化 ITCM VRAM-safe `memcpy` (`FUN_01FF9A60`)；设为 `1` 可一键关闭回退做 A/B 对比 |
| **实验性：3D 帧间插值** | `MM3_INTERP` | `0` | 实验性功能（屏幕空间顶点插值），默认关闭 |

---

## 二、快速启动组合示例

### 1. 大世界 60fps + 2× 高清 + 战斗高清材质包（推荐日常）
```bat
set MM3_CPU_BUDGET_SCALE=1.5
set MM3_IR_SCALE=2
set MM3_HD_BATTLE_BG=1
set MM3_UNLOCK_GE_CYCLES=1
mm3.exe
```

### 2. 原版基线模式
直接双击 `mm3.exe`（不设任何环境变量），100% 保持原版 NDS 行为。

---

## 三、战斗场景 3D 贴图导出与高清替换规范

### 1. 运行时无损导出当前战斗背景贴图
开启 `MM3_HD_BATTLE_BG=1` 进入战斗后，程序会自动将当前战斗远景背景多边形（`z >= 16,000,000`）用到的原版 3D 贴图，按 NDS `fmt=5`（4×4 压缩纹理 + 调色板）100% 原色无损导出至：
```text
data/texturepack/battle_3d_dump/
  tex_800_256x256.png    ← 地面
  tex_4800_128x64.png    ← 天空
  tex_5000_128x32.png    ← 飘动云层
  tex_5400_256x32.png    ← 远山/地平线
```

### 2. 放入高清替换贴图
将高清化后的**标准 8-bit RGBA PNG**（支持任意分辨率，如 `2048×2048`、`4096×512`；HD 贴图表预算默认 512 MiB、按需分配，可用 `MM3_HD_BUDGET_MB` 调整并会自动夹到 Vulkan `maxStorageBufferRange` 以内）保持上述原文件名，放入：
```text
data/texturepack/battle_3d/
```
> 注意：请确保文件为真实 PNG 格式（而非改了后缀的 JPEG），否则会被解码器跳过。

### 3. 离线战斗背景专项导出脚本
仓库提供离线导出工具 [`tools/export_battle_bg_only.py`](../tools/export_battle_bg_only.py)（零第三方依赖，仅用 Python 标准库），已与运行时 VRAM 导出完成 0 像素差异校验：
```powershell
python tools/export_battle_bg_only.py --rom data/mm3.nds --out <输出目录> --limit 5
```

---

## 三·补、大世界（非战斗）贴图高清替换

大世界地面是 3D 多边形、贴图来自 VRAM，因此复用与战斗完全相同的 `HdTextureLookup`（12.4 子纹素 + 2×2 双线性）。
与战斗的区别只在「如何找到当前场景用的是哪几张图」：大世界地图多、同一张贴图在不同地图的 VRAM 地址会变（例如 `BGF_G01` 在存档1 是 `0x1B000`、在存档3 是 `0xBD40`），所以按**内容哈希**而不是地址匹配。

### 1. 运行时行为（`MM3_HD_BATTLE_BG=1`）

- `FieldBackdropPack` 读取 `data/texturepack/world_3d/manifest.json`（格式与 `battle_3d/manifest.json` 相同：`entries[]` 含 `hash`、`file`、`tex`、`origW`、`origH`）。
- 非战斗帧每 6 帧（约 10Hz）由 `VramTextureDumper.DecodeFieldTextures` 解码当前帧远景贴图：主层 `Rendering.Polygons` + 宽屏边距 `Rendering.MarginPolygons` 中所有顶点深度 `>= 16,000,000` 的纹理，按 `(vramOfs,w,h,fmt,palBase)` 去重。
- 用 `Program.ComputeBackgroundHash` 算内容哈希查清单：**`fmt5`/`A3I5`/`A5I3` 用 RGBA 四通道 sha256；2bpp/4bpp/8bpp 只用 RGB 三通道 sha256**。连续两次轮询得到同一匹配集合才提交（过滤切图/淡入淡出一帧中间态）。
- 命中后在后台线程解码 PNG + `FrameRenderer.PackHdTextures`，帧线程下一帧 `SetHdWords` 一次 GPU 上传；首次/扩容会有一次 `DeviceWaitIdle`（本次实测 1 张 2048² 后台解码+打包约 324–457 ms，不阻塞模拟帧）。已解码 PNG 走 `TryGetDecodedPng` 的 LRU 缓存。
- 切地图/进出战斗：`InvalidateHdLoads()` 递增 `s_hdLoadEpoch` 并丢弃未消费结果，旧后台任务完成时因 epoch 不匹配被丢弃；同时 `SetHdTextures(empty)` 撤掉旧表，避免旧图被新地图相同 `(vramOfs,w,h)` 撞上。匹配集合为空时清空绑定、全部回落原 VRAM。匹配集合与 manifest 版本不变时不重复加载。
- 战斗中仍走原有 `TryBeginBattleHashHdLoad`（只处理主层 `DecodeBackgroundTextures`，不变）；若只装了 `world_3d` 而没有任何旧式 `tex_*.png` 战斗贴图，进入战斗保持原 VRAM，不再生成测试网格。

### 2. 制作并安装大世界高清包

素材与模板：`C:\Games\MM3\素材整理\DSH解包\08_大世界贴图高清化_229张`（229 个贴图名 / 228 个内容哈希，`BGF_D05ZIMEN` 与 `BGF_H19ZIMEN` 内容相同）。
工作区：`C:\Games\MM3\work\ai4x`（模板、打包脚本、说明与验证截图）。

```powershell
# 1) AI 高清图放进 output\，文件名 = 贴图名（BGF_G01.jpg / BGF_G01.png / BGF_G01_4x.png 等）
# 2) 打包（直接写入 dist\data\texturepack\world_3d\，只列实际生成的条目）
cd C:\Games\MM3\work\ai4x
& 'C:\Users\WETALWAX\.dsh\dsh-runtimes\dsh-primary-runtime\dependencies\python\python.exe' .\build_world_3d_pack.py --dry-run
& 'C:\Users\WETALWAX\.dsh\dsh-runtimes\dsh-primary-runtime\dependencies\python\python.exe' .\build_world_3d_pack.py
# 也可以直接双击「打包到游戏.bat」
```

- 输出 PNG 会被缩放到 2 的幂、转 RGBA8，命名 `hd/<运行时哈希前16位>__<TEX>__<原W>x<原H>.png`；`manifest.json` 的 `hash` 已按贴图格式选对规则（`fmt5/A3I5/A5I3`→`sha256_rgba`，`4bpp/8bpp`→`sha256_rgb`）。
- 只生成了一部分也能用：manifest 只列已有 PNG，其余运行时自动回落原图。日志关键字 `[WORLD-HASH]`（`匹配 <TEX>` / `匹配到 M 张 HD` / `已回落原 VRAM` / `丢弃过期的 HD 绑定结果`）。
- 注意：`08_…\world_3d_manifest.模板.json` 曾把 4bpp/8bpp 的 5 张也按 `sha256_rgba` 作键（与运行时只哈希 RGB 不一致、永远匹配不上），已于 2026-12-20 修正为按格式取键；229 张 PNG 重算的 RGBA/RGB 哈希与 `运行时哈希对照.csv` 全部一致。

### 3. 已验证（2026-12-20，存档1 = 绿洲、存档3 = 港口）

| 存档 | 命中 | 对照（同一帧号，有/无 `world_3d`） |
| --- | --- | --- |
| 存档1 | `BGF_G01`(256²) @ `0x1B000` → 2048²，13 张远景匹配 1 张 | 主屏 20.48% 像素变化，Laplacian 锐度 1.52×；副屏 UI 0 变化 |
| 存档3 | 同一 `BGF_G01` @ `0xBD40` → 2048²，19 张远景匹配 1 张 | 主屏 15.82% 变化，锐度 1.15×；副屏 0 变化 |
| 存档2 | 当前场景无已提供贴图 | 保持原 VRAM，无报错 |

证据与逐帧截图：`C:\Games\MM3\work\ai4x\验证\`（`slot1_HD`、`slot1_无HD对照`、`slot3_HD`、`slot3_无HD对照`、`对比图\`）。

---

## 四、性能监控与 F9 一键录制工具

### 1. 右上角性能叠加层
在 `src/ui/src/overlay.cpp` 与 `UiBridge.cs` 中扩展了实时遥测，游戏右上角实时显示：
```text
Win: 窗口分辨率 | 3D: 倍率 (渲染分辨率)
FPS: 帧率 | Frame: 帧耗时 (Max 峰值)
Submit: 提交耗时 | Mem: 内存占用MB
```

### 2. F9 一键性能录制器
游戏运行中按 **`F9`** 即可开始/停止录制（录制期间纯内存缓冲、零磁盘 IO），停止后自动保存：
- `perf_report.txt`（固定名，便于脚本分析）
- `perf_report_yyyyMMdd_HHmmss.txt`（带时间戳留档）

报告包含：
- 总 VBlank FPS 与 **真实 3D Swap FPS**（精确区分主机卡顿 vs 游戏本体 30fps 逻辑掉帧）
- `pacerWait`（节流睡眠时间）与 `emulWork`（模拟器真实执行时间）
- 按秒分桶趋势表及最慢 Top 20 帧明细（含 `arm9PC`）。

---

## 五、关键文件变更索引

- **3D 高分辨率渲染与外部贴图**：`runtime/NDSRenderer/FrameRenderer.cs`、`Shaders/Common.slang`、`Shaders/Rasterize.slang`、`Shaders/Frame.slang`、`VramTextureDumper.cs`、`src/host/BattleBackdropPack.cs`
- **大世界远景贴图高清通道**：`src/host/FieldBackdropPack.cs`、`src/host/Program.cs`（`FieldHdOnFrame` / `InvalidateHdLoads` / `TryBeginBattleHashHdLoad` 的 epoch 校验）、`runtime/NDSRenderer/VramTextureDumper.cs`（`DecodeFieldTextures`）
- **零开销 60fps 周期预算缩放**：`runtime/NTRModern/SystemClock.cs`、`Video.cs`、`FramePacer.cs`、`Sound.cs`、`Timers.cs`
- **几何引擎与热路径优化**：`runtime/NTRModern/GeometryDebug.cs`、`GeometryEngine.cs`、`GeometryEngine.Polygons.cs`、`src/host/NativeFastPatches.cs`
- **性能录制与叠加层**：`src/host/PerfRecorder.cs`、`src/host/UiBridge.cs`、`src/ui/src/mm3_ui_api.h`、`src/ui/src/overlay.cpp`
- **离线解包脚本**：`tools/export_battle_bg_only.py`、`tools/export_battle_3d_tex.py`
