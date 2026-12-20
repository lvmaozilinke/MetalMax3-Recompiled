# 安卓端性能优化报告（截至第 63 轮，2026-12-15）

> 详细流水记录、原始测量数据、失败原因都在 [ANDROID_PERF.md](ANDROID_PERF.md)。
> 这份报告是"一页结论 + 已尝试方法清单"，用于快速了解现状与决策。

## 1. 环境

- 设备：小米平板 5（SD860 / Adreno 640 / Android 13 / 2560×1564）
- 调试：WiFi adb `192.168.1.8:43117`
- 构建：`.\android\build-android.ps1 -SkipRecompile -SkipNative -EmbedRom -EmbedFirmware -EmbedSave -Configuration Release`
- 游戏：Metal Max 3（`com.mm3recomp.android` 包名 `io.github.mm3recomp.android`）

## 2. 现状（默认配置）

默认开启的渲染开关（`AndroidHost` 静态构造）：

| 开关 | 含义 |
| --- | --- |
| `DebugFlags = 8` | 混合 2D：BG 平面由 CPU 线程预合成，GPU 着色器只取一次样本 |
| `UseCpuComposition = true` | 启动 `mm3-cpu2d` 合成线程（最低优先级 + 钉到小核 0~3） |
| `SkipUnchangedFrame = true` | 整帧输入哈希 + 绘制参数都没变时跳过全部渲染 pass |
| `SkipUnchanged3D`（默认关） | 只跳过 3D 两个 pass，可选开关 `--ez skip3d true` |

实测（游戏内，`perf:` 日志）：

| 场景/指标 | 混合前（`debugflags 0`） | 当前默认（`debugflags 8`） |
| --- | --- | --- |
| 动态帧 `gpuWaitMs`（2D 为主） | 258~315ms | **97~108ms** |
| 动态帧 `gpuWaitMs`（3D 重，polys≈220~320） | 300~320ms | **140~160ms** |
| 冻结菜单场景 `gpuWaitMs` | 62~74ms | **27~31ms** |
| 静态帧 `gpuWaitMs` | 整帧去重命中 ≈0 | 整帧去重命中 ≈0，`presentFps` 90~120 |
| `gameFps` | 14~22 | **14~21**（受模拟吞吐限制，混合不改模拟） |
| CPU 合成线程耗时（两引擎） | — | 36~45ms/帧（小核） |

画面正确性：冻结场景下 `debugflags 0` 与 `debugflags 8` 截图做 8 像素网格逐点 diff，
差异 **0.09~0.16%**（噪声量级）；去掉自证诊断前 `--ez bgdiag` 自证 8 秒内零不一致。
`SkipUnchangedFrame` 在游戏内命中约 **30~40%** 的帧。

**尚未标记完成**：动起来的帧仍明显达不到 60fps（`gameFps` 15~21，动态 `gpuWait` ~100~160ms）。

## 3. 仍然存在的瓶颈

1. **`DrawFrame` 的每像素固定开销**：即使 BG 已被 CPU 平面替代，256×384 个像素的
   2D 合成仍有 ~27~31ms（菜单冻结场景）；层数更多时（战斗 7 个文字层）会到 ~100ms。
   Adreno 640 对 DrawFrame 的寄存器/内联边界非常紧（约 85~90KB 可跑，
   104KB 运行时崩、115KB 卡创建、`-O1` 被拒）。
2. **3D `Rasterize`**：约 50ms（宽松场景），`FinishRendering` ≈0。
3. **模拟吞吐**：`gameFps` 14~21，受 ARM9/ARM7 调度限制；整帧去重只覆盖 30~40% 的帧。
4. **CPU 平面拷贝**：`SubmitCpuBgPlanes` 每帧在新帧上拷 1.5MB（`submitMs` 13~16ms 的一部分），
   还在模拟线程上。
5. **未做动帧人眼确认**：CPU 平面相对当前模拟帧可能滞后约 1 帧（设计固有），
   只在冻结场景做过客观比对，真实动画中的观感待用户确认。

## 4. 已采用/生效的方法

| 方法 | 效果（同轮 A/B） | 备注 |
| --- | --- | --- |
| DrawFrame 内联档 1→2 | 2D 合成 120~160ms → 69~73ms（~2×） | 档 3 被驱动拒（`No spillable register?`） |
| 整帧去重 `SkipUnchangedFrame` | 静止帧 `gpuWait` 134→0.0 / `presentFps` 6.9→44~120；游戏内命中 30~40% | 默认开 |
| 混合 2D（CPU 预合成 BG 平面 → `StructuredBuffer` → 着色器取样） | 动态帧 `gpuWait` 265~315 → 97~108ms | 默认开（含下列修复后） |
| 修复 CPU 侧小 bank 编号 6/7→5/6、补扩展调色板 bank case、块基址公式、`BgPlaneInvalid` 语义 | 画面从"缺层"变为与 GPU 一致（截图 diff 0.1~0.16%） | 混合方案真正生效的前提 |
| CPU 合成器逐字移植着色器文本 BG、按行缓存 9-bank、调色板预取 | 75~131ms → 36~45ms | 两引擎合计 |
| 合并单调用点函数体：`BackgroundPixelSlow`、`TextBackgroundPixel`、`ScreenColor`、`InsetsOver` 并入调用方；删除自证分支与死代码 `DrawFrameTiled` | SPIR-V 87.5KB → 85.4KB；每像素少若干次调用，冻结场景 28~37→27~31ms | 稳定边界内 |
| CPU 合成线程独立 + Lowest 优先级 + 钉小核（按 max_freq 识别） | 不再和已钉大核 4~7 的模拟线程抢核；`gameFps` 14~16→16~19 | 止损型优化 |

## 5. 尝试过但失败/无收益/危险的方法（不要再重复）

### 渲染/着色器
- 内联档 3：驱动拒绝（寄存器溢出）。
- 内联 `ScreenColor`：无收益。
- 手工展平 `BankStart`（`MM3_FLAT_VRAM`）：无差异。
- tile-row 批处理（1 线程 8 像素）：**慢一倍**。
- 16×16 工作组：无收益。
- `-O1` + `-DMM3_OPT_WITH_NOINLINE=1`：`slangc` 能编，Adreno 创建管线报 `ErrorUnknown`。
- 只把 `VRAMWord/VRAM8/VRAM16` 提到 MID（内联进调用者）：管线创建卡死 >1 分钟。
- 12 个热点函数 `[ForceInline]`：管线能建但进游戏进程退出（日志无 `mm3`、pid 重启）。
- 单独 `[ForceInline] BackgroundKind`：驱动能接受但冻结 A/B 无收益（26~31ms vs 27~30ms），已回退。
- 把混合平面取样就地展开进 `GraphicsColor`：SPIR-V 变大、A/B 无收益甚至更差，已回退。
- 新 entry point（抽取函数 / 只抽函数调一次 / 复制函数体独立 entry+独立 pipeline 且默认不绑定）：
  **三次全部崩溃或卡死**；Adreno 下不能再加一份 DrawFrame 家族实现。
- `BgPlaneInvalid` 按层/按像素语义搞错（已修）：会把整层吃掉。
- 平面容器 storage image vs StorageBuffer：单独换容器收益很小（真正收益来自语义修正）。
- 3D 哈希收窄到"渲染头+多边形+逐行 texture bank"：理论可行但实现复杂，易漏（3D 贴图不复位），未做。
- 跳过"每帧抖动的寄存器槽"以提高整帧去重命中率：命中 35%→40%、平均 149→139ms，噪声内，无效。

### CPU/线程/模拟
- 把模拟线程绑大核：更慢（13 个线程挤 4 核）。
- 提高 `SyncLeadLines`：被 `EarliestEvent` 截断，交接率不变。
- 忙等交接 `handoffspin`：同轮扫描 0/300/1500 无差异，默认改 0；原"1.8×"结论作废。
- 缓存模拟（FastTiming）：无差别。
- CPU 合成绑大核（`SkipUnchangedFrame` 之前）：抢核；现在改钉小核。

### 测量/方法上的坑
- `am start --ez ...` 到不了诊断入口，必须用 `am broadcast -a io.github.mm3recomp.diag ...`。
- 跨轮绝对值不可比（同版本 `gpuWait` 见过 68~106ms 波动），必须同轮 A/B。
- `freeze` 会强制每帧重跑全部 pass，**不能**用来测整帧去重（会永远不命中）。
- `freeze` 也会改变绝对值，只能用于同轮相对比较。
- `adb exec-out screencap -p > x.png` 在 PowerShell 里会把 PNG 写坏；必须
  `adb shell screencap -p /sdcard/x.png` + `adb pull`。
- 冻结场景的两次截图也不一定逐像素相同（UI 覆盖层/光标仍在动），要按区域统计/网格 diff。
- 改 `.spv` 后要确认 APK 真的内嵌了新文件（必要时删 `runtime/NDSRenderer/{obj,bin}` 与
  `src/android/{obj,bin}` 全量重建）。

## 6. 诊断设施（可以直接用）

广播入口：`adb shell am broadcast -a io.github.mm3recomp.diag ...`

| 参数 | 作用 |
| --- | --- |
| `--ei skip N` | 位掩码：1=RenderFrame 2=Blit 4=hooks 8=clear 16=upload 32=Rasterize 64=FinishRendering 128=DrawFrame |
| `--ei debugflags N` | bit0=禁 VRAM 读 bit1=跳 OBJ bit2=跳 BG bit3=混合 2D bit4=跳 Rasterize bit5=跳 Finish bit6=跳两侧 Margin 窗口 |
| `--ez cpu2d true/false` | 开关 CPU 合成线程（默认开） |
| `--ez skipframe true/false` | 开关整帧去重（默认开） |
| `--ez skip3d true/false` | 开关只跳过 3D pass（默认关） |
| `--ez freeze true/false` | 停模拟并强制重渲染（测冻结场景） |
| `--ez cpudump true` | CPU 平面 vs 逐像素精确版自比对（输出 `plane-vs-exact`） |
| `--ez bgdiag true` / `--ez bgdump true` | 旧的着色器自证（自证代码已删，现无实际作用） |
| `--ez framediff true` | 抓两帧快照逐字 diff，打印每帧变化的字 |
| `--ez resetdebug true` | 复位调试开关（保留 bit3 混合 2D） |

日志关键字段（`logcat -s mm3:V`）：
`gameFps`（模拟帧率）、`presentFps`（呈现帧率）、`gpuWaitMs`（GPU 等待≈渲染耗时）、
`presentMs`、`submitMs`、`intervalMs`、`polys`、`frames/presents`、`arm9/arm7`；
`cpu2d(thread): xx ms/frame ... kindsA=... kindsB=...`（合成线程耗时 + 每引擎 BG 类型）。

## 7. 下一步（按性价比排序）

1. **把 1.5MB 平面拷贝挪出模拟线程**：合成线程直接写渲染器双缓冲的映射内存，模拟线程只提交版本号
   （预计把 `submitMs` 13~16ms 里的拷贝部分去掉，直接改善 `gameFps`）。
2. **动帧人眼确认**：让用户实际玩一会儿，确认混合方案在动画中无错位/闪烁；
   如有问题再调 1 帧滞后。
3. **拆 `DrawFrame` 结构/算法**（拆 pass）或把 3D 哈希范围收窄：潜在收益最大，
   但受 Adreno 寄存器/管线限制，且多次尝试已证明风险高，需要专门预算。
4. **模拟吞吐**：改双线程调度/单线程协作式（ndsrecomp 方向），属于模拟器级改动。

## 8. 相关提交

- `54e9ded` 合并 BackgroundPixel；`01d516c` 合并 TextBackgroundPixel；
  `9e683fd` 合并 ScreenColor；`3c1db86` 合并 InsetsOver；
  `4c9907c` 回退 BackgroundKind 内联；`0b85ec2` 回退 GraphicsColor 就地展开；
  `fc0b39d` CPU 合成线程钉小核；`e17d0c4` 混合 2D 根因修复；`1fe6556` 默认开启混合 2D。
