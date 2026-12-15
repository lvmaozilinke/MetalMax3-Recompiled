# Android 性能优化进度总览（P0 → HW3D 阶段 2 尝试）

> 设备：小米平板 5（SD860 / Adreno 640 / Android 13 / 2560×1564），adb `192.168.1.8:43117`
> 仓库：`C:\Games\MM3\MM3-StaticRecomp2`，分支 `feature/android-arm64`
> 整理时间：2026-12-15 20:20（以当前工作区和已安装 APK 为准）
> 本文汇总所有已尝试方法、每轮实测数据、失败原因与当前缺口；详细原始记录见 `ANDROID_P*_RESULT.md`、`ANDROID_HW3D_P*_RESULT.md`。

---

## 0. 当前结论（先看这一段）

### 已经取得的收益

| 方向 | 结果 | 场景/备注 |
|---|---|---|
| CPU 2D 合成 | `cpu2d` 从 P0 的 70~75ms 降到 P1 的 **28~46ms**，CoreCLR 下约 **23~28ms**（skip160） | 单线程、无并行；仍高于 15~25ms 目标 |
| 提交侧 | `submitMs` 从 15.7~22.1ms 降到 **1.2~1.8ms**（CoreCLR 重场景） | `bgCopyMs` 已降到 0.00ms |
| 调度交接 | 菜单 `handoffs/frame` 从约 **1110** 降到 **403**；重场景 skip160 约 **2291 → 1942** | Halt 仍占约 50%；未达到 <300 目标 |
| 2D 快路径 | 冻结 2D 净耗时 **28.2 → 4.6ms**（polys=26）；全渲染动态重场景 2D 相关 GPU **75.3 → 43.1~49.0ms** | `DrawFrameFast + DrawObj` |
| 3D 硬件化（阶段 1） | 重场景纯 3D `gpuAvg` **45.2 → 2.3ms**；全渲染 **43.3 → 6.9ms** | 无贴图、顶点色；画面尚未对齐 |
| .NET 运行时 | Mono → CoreCLR：重场景默认 `gameFps` 11.9~12.5 → **18.9~23.5** | CoreCLR 是实验性运行时，APK 变大且仍有崩溃 |

### 仍未解决的核心问题

1. **3D 贴图/画质未闭环**：当前硬件 3D 只有顶点色，无 NDS 纹理解码与 Atlas；原 Compute 3D 仍 40~56ms，重场景实际只有 10~15fps、游戏时钟约 0.17~0.25 倍速（放慢）。
2. **CoreCLR 稳定性**：多次在 `libcoreclr.so` 内发生 SIGSEGV；包括冻结场景和普通动态场景，尚未定位到可复现的托管异常。
3. **Warp 3D 阶段 2 的 `Hw3DPack`**：Adreno 640 对采样/存储图像 compute 均返回 `vkCreateComputePipelines ErrorUnknown`，已回退到阶段 1 路径。
4. **帧率口径混乱**：`gameFps`（模拟逻辑帧）与系统 SurfaceView FPS（含重复 Present）不是同一个数；现场出现“叠加层 40~45、手机测 10、放慢”的现象。
5. **2 分钟连续实玩、可见 OBJ 重场景、纹理 RGB 对齐** 等硬验收仍未完成。
6. **虚拟键盘现场问题**（非性能）：`pad_anchor` 被设为“仅左侧摇杆”时 ABXY 面键被隐藏；已把设备设置改回“两侧”并验证 A 键可触发。

### 当前生效配置

- 运行时：**CoreCLR**（`src/android/mm3.android.csproj` 中 `<UseMonoRuntime>false</UseMonoRuntime>`），`RunAOTCompilation=false`、`AndroidEnableProfiledAot=false`，TieredCompilation 默认开启。
- 2D：**`fast2d=true` 默认开启**；`DrawFrameFast.spv` 41,536B + `DrawObj.spv` 30,840B。
- 3D：**`hw3d=false` 默认关闭**，保持原 `Rasterize_NoInt64.spv`（91,024B `-O0`）兜底；硬件 3D 仅作实验开关。
- 关闭/回退开关：`--ez fast2d false`、`--ez hw3d false`、`--ez hw3dmode 0/1/2/3`、`--ez hw3dcheck true`（单帧）。
- 设备设置：虚拟键盘位置已恢复“两侧（Both）”，ABXY 可见。
- APK（其他 AI 19:34 构建并已安装）：122,210,710B，SHA-256 `4433A4F3F97475186612035FF19F6E2814B9997BE4E516D8A5F05B069D38C62F`。
- 当前工作区 HEAD：`f15c86e`；另有未提交改动：`runtime/NTRModern/SystemClock.cs`（对端 Halt 时直接代推时钟/事件优化）、`runtime/NDSRenderer/FrameRenderer.Hw3D.cs`（清理失败的 Hw3DPack 死代码）。APK 包含这两处改动，尚未在本文的对照实验中单独 A/B。

---

## 1. 测量口径与工具

### 1.1 日志字段

`perf:` 每秒一行（AndroidHost 的 present 线程）：

| 字段 | 含义 |
|---|---|
| `gameFps` | 每秒 `renderer.Submit()` 的帧数 = **模拟器逻辑帧率**（不是屏幕实际更新率） |
| `presentFps` | present 线程循环次数，可能包含重复 Present |
| `frameMs` | `1000 / gameFps` |
| `gpuAvg/gpuP95/gpuFrames` | 只统计实际执行 `RunShader` 的帧的 `vkQueueSubmit→wait` GPU 平均/P95/帧数 |
| `submitMs` | 模拟线程 `renderer.Submit` 单帧耗时 |
| `cpu2d(thread)` | CPU 扫描线 2D 合成单帧耗时（另一行日志） |
| `arm9ExecMs/arm7ExecMs` | 两 CPU 线程活跃段（**含 Halt 循环里的事件推进**，不等于纯客体指令执行） |
| `simHandoffMs/simEventsMs/simCaptureMs/simSwitchMs` | 调度交接/事件/捕获/切换耗时；`simHandoffMs` 是两线程累计阻塞，可能超过 frameMs |
| `handoffs/frame` | 每帧 HandOff 次数 | 
| `polys` | 本帧提交的 3D 多边形数 |
| `fast2d` | DrawFrameFast 命中率（`drawFrameFrames` 分母） |
| `hw3d` | Hw3D 命中率（`drawFrameFrames` 分母；`skip 128` 时为 0%，但硬件仍可能执行） |
| `hw3dPackMs` | Hw3D 顶点打包 CPU 耗时/帧 |

### 1.2 冻结 vs 动态

- P0/P1/P2B/P2B2 早期使用了 `--ez freeze true` 冻结 A/B，6 秒中位数 `gpuWaitMs`；冻结能拆纯 GPU 子项（`skip 32` 跳过 Rasterize，`skip 128` 跳过 DrawFrame）。**CoreCLR 下冻结多次触发退出**，因此后续 HW3D 阶段改用非冻结动态场景 10 秒中位数。
- 动态 A/B 同时记录 `gameFps`、`gpuAvg`、`gpuP95`、`gpuFrames`、`polys`、`fast2d`/`hw3d`。
- `skip 128`：跳过 DrawFrame（只做 3D 渲染/FinishRendering）。
- `skip 32`：跳过 Rasterize（保留 FinishRendering）。
- `skip 160` = 32 + 128：纯模拟（跳过 3D 和 2D 合成）。
- `fast2d=false` 时 `DrawObj` 也不 dispatch；`skip 128` 时若 `fast2d=true`，`DrawObj` 仍在 `DrawFrame` 之前被 dispatch（会污染纯 3D 测量），所以纯 3D 用 `fast2d=false`。

### 1.3 画面验证

- 截图：`adb shell screencap -p /sdcard/x.png` + `adb pull`，2560×1564，8 像素网格，RGB 绝对差之和 >12 记差异点；阈值通常 0.2%。
- `cpudump`：对比 CPU2D 平面与逐像素精确结果，要求 `mismatches=0`。
- `hw3dcheck`：同一帧分别跑 Compute 3D 与 Hw3D，临时 staging 回读各 192KB `Output3D`，统计像素/IoU/bbox/RGB MAE/matchRate。

---

## 2. 里程碑总表（只列有数据的关键点）

| 阶段 | 场景 | gameFps | gpuAvg / gpuP95 | 其他关键指标 | 画面 |
|---|---|---:|---|---|---|
| 审计基线（P0 前） | 7 文字层重场景 polys219 | 7.7~11.2 | 未插桩 | submit 15.7~22.1ms，bgCopy ~6~11ms，cpu2d 43~59ms | diff 0.09~0.16% |
| P0 后 | 7 文字层重场景 polys228~323 | 11.9~12.5 | 85.3~94.4 / 88.7~132.2ms | submit 9.2~10.2ms，bgCopy 0，cpu2d 70.6~74.9（退化） | diff 0.13%，cpudump 0 |
| P1 后 | 菜单/纯模拟 | 22.8~24.3（菜单） | 51.0~54.6 / 66.8~90.0（菜单） | cpu2d 36.8~42.5（菜单）/28.5~37.8（skip160）；handoffs/frame 403 | 未记新截图 |
| P2A2 CoreCLR | 7 文字层重场景默认 | 18.9~23.5 | 76.8~80.7 / 86.9~107.6 | submit 1.2~1.8ms，cpu2d 23.5~49.8 | 未记新截图 |
| P2A2 CoreCLR | 7 文字层重场景 skip160 | 19.0~21.0 | — | arm9 13.8~15.4，arm7 12.7~13.3，simSwitch 13.7~18.0，handoffs/frame≈1942 | 未记新截图 |
| P2B fast2d | polys=26 冻结 | — | 总 GPU 51.4→21.9ms；2D 净 28.2→4.6ms | fast2d=100% | diff 0.11%（OBJ stub） |
| P2B2 fast2d | 重场景 polys219~323 动态 | 21.4（off）→23.2~23.8（on） | off 75.3 / on 43.1~49.0ms | off gpuP95 87.3 / on 51.2~56.1；gpuFrames 15→20~26 | 仅 poly0~1 的 diff 0.12% |
| HW3D P1（无贴图） | 重场景 polys219 | off 24.3 / hw 22.0（纯3D组） | 纯3D 45.2→2.3ms；全渲染 43.3→6.9ms | hw3dPack 0.91~1.31ms，hw3d=100% | 未对齐（无贴图） |
| 最新外部 APK（hw3d=true） | 重场景 polys219 | 31.7~33.2 | 5.5~6.3 / 7.5~10.1ms | hw3dPack 1.44~1.58ms；纯3D 2.2ms | `hw3dcheck` nonClearIoU 40.84%，rgbMAE 27.89，matchRate 13.32% |
| 最新外部 APK（默认 hw3d=false） | 重场景 polys~50（崩溃前） | 10~19.5 | 37.9~56.0 / 40.8~63.1ms | presentFps 44~81；系统 SceneDaemon fps 44；hw3d=0% | 之后 libcoreclr 崩溃 |

> 不同阶段场景和测量口径不同（冻结/动态、polys 数、是否 skip），只能做同阶段对照，不能把上表所有数字直接横向比较。

---

## 3. 分阶段详细记录

### 3.1 P0：先修提交/CPU2D 管线（13:00~14:10）

**提交**：`b0e8213`（probe）、`cef46ee`（冷启动大核亲和）、`0d404e5`（Submit 锁/双缓冲）、`81003f1`（BG staging 双缓冲直接写）、`6837229`（多边形排序零分配）、`a1f6c10`（CPU2D bank 目录/调色板复用/只清启用层）、`87afb24`（调色板内容比对 + 并行实验）、报告 `3d4f65f`。

**关键改动与数据**

- 探针发现 `bgCopyMs` 占 `submitMs` 61~65%：`7.59/12.0`、`6.41/10.5`、`11.08/17.1`。
- BG 平面改双 staging（HostCached+HostCoherent）后由 `mm3-cpu2d` 直接写槽位，`bgCopyMs` 从 6.4~11.1ms 降到 **0.00ms**。
- `Submit` 锁作用域修复 + `_frame/_frameBack` 双缓冲；多边形排序由 LINQ/class 改为 struct + 复用 List + 稳定插入排序。
- CPU2D 单线程：VRAMCNT 按行复用 9-bank 目录、调色板 1KB 内容比较、只清启用的文字 BG 层；去掉 `ThreadPriority.Lowest`。
- 动态重场景（polys 219~323）：

| 指标 | 改造前 | 改造后 |
|---|---:|---:|
| gameFps | 7.7~11.2 | **11.9~12.5** |
| submitMs | 15.7~22.1 | **9.2~10.2** |
| bgCopyMs | 探针 6.4~11.1 | **0.00** |
| cpu2d | 43.2~58.7 | **70.6~74.9（退化）** |
| gpuAvg | 未插桩 | 85.3~94.4 |
| gpuP95 | 未插桩 | 88.7~132.2 |
| gpuFrames | — | 15 |

- 冻结 GPU 拆账（最终 P0 构建，polys243，6 秒中位数）：`debugflags 8` 68.4ms、`8+skip32` 30.8ms、`8+skip128` 38.7ms；审计基线 69.5 / 29.7 / 40.2ms，说明本轮没有改 shader，GPU 侧不变。
- 画面：`cpudump checked=5376 mismatches=0`；截图 diff **0.13%**。
- 失败/异常：`Rasterize_NoInt64.spv -O1` 产物 **220,108B** 被 Adreno 拒绝（`ErrorUnknown`），已完整回退；CPU2D 并行 `--ez cpupar` 实测更差（并行 cpu2d 50~60ms、gameFps 11~13 vs 顺序 15~18），默认关闭；ThreadStatic/调色板逐行比对造成 P0 后期退化，P1 回退。

### 3.2 P1：修复 CPU2D 退化 + 削减 Halt（14:19~14:45）

**提交**：`294163a`（回退负优化/亲和性 err22/内存属性）、`6a5c12e`（Halt 交接削减 + EarliestEvent 版本缓存）、报告 `af52233`。**任务3 DrawFrameFast 未做，任务4 Rasterize `-O1` 失败。**

- 复查 staging 实际属性：`type=2 DeviceLocal|HostVisible|HostCoherent|HostCached, needsFlush=False`，排除了“非缓存显存”假说。
- cpu2d 从 70~75ms 回到菜单 **34.6~46.0ms**、重场景 skip160 **28.5~37.8ms**；`bgCopyMs` 保持 0.00。
- 亲和性：`allowed` 是线程继承掩码不是 cpuset，旧代码拿它对小核求交导致 `errno=22`；修复为只对调用线程自身（Game/ARM9/ARM7）设置，与在线核求交，`mm3-cpu2d` 在 UI 线程预创建避免继承大核掩码。日志出现 `cpu-affinity(cpu2d): small ... final=0xF`。
- Halt/事件：菜单 HandOff Top `Halt` 由 15,472~20,405/s 降到 **4,586~5,811/s**；`handoffs/frame` **1110 → 403**；动态 skip160 重场景 gameFps 15.6~20.9（无同条件改造前值，不可严格对比）。
- Rasterize 再次失败：`INLINE_LEVEL=1 -O1` 331,768B / `INLINE_LEVEL=2 -O1` 332,168B，Adreno `ErrorUnknown`；恢复原 91,024B `-O0`。
- DrawFrameFast：**未开始，无数据**（明确记录为缺口）。

### 3.3 P2-A：纯模拟吞吐拆账（14:56~15:10）

**提交**：`bfb220b`（sim 分项探针；Halt(A)/Halt(B) 分类）、报告 `9d7ac56`。

- `--ei skip 160` 菜单（polys=1，非重场景）：`frameMs 41.6~59.1`、`submitMs 4.0~5.0`、`simHandoffMs 48.8~76.6`（**两线程累计阻塞**，可超过 frameMs）、`simEventsMs 11.3~15.5`、`simCaptureMs 2.6~3.8`，`simExecMs` 因公式饱和为 0。
- `Halt(B)` 2500~4000/s、`Halt(A)` 825~1265/s（ARM7 占 Halt 73~76%）；Top 事件为 HBlank/StartLine。
- 尝试 GameCard 突发读（取消逐字事件）：进游戏即 `GAME ERROR: The ARM9 accessed 0xE1A08644` 并 SIGABRT，**已回退**。
- `--ei synclead 4/16/64` 5 秒：lead4 19.2~21.9、lead16 21.2~25.4、lead64 20.0~21.9fps；16 略高但无稳定收益，未改默认。
- 结论：本阶段**无吞吐突破**；handoffs/frame 2291→<300、gameFps 45~60 目标未达成；2 分钟实玩未完成。

### 3.4 P2-A2：运行时/AOT 对比与活跃时间（15:10~15:42）

**提交**：`5e4c967`（arm9/arm7Exec、simEventsNet、simSwitch 探针）、`1168eaf`（切 CoreCLR）、报告 `62da9d5`。

| 方案 | 构建耗时 | APK | 运行证据 |
|---|---:|---:|---|
| Mono Mini JIT（基线） | 226.6s | 68.7MB | `SGen worker` |
| **CoreCLR（保留）** | 192.7s | 116.4MB | `.NET BGC` + `Jit thread pool`，XA1040 实验警告 |
| Mono Full AOT（无 LLVM） | 560.7s | 113.4MB | AOT .so 在 APK 内，但菜单性能接近 Mono 基线，未保留 |

- 重场景 skip160：

| 指标 | Mono/P2A 参考 | CoreCLR |
|---|---:|---:|
| gameFps | 15.6~20.9 | **19.0~21.0** |
| arm9ExecMs | 未测新探针 | 13.8~15.4 |
| arm7ExecMs | 未测新探针 | 12.7~13.3 |
| simEventsNetMs | 未测 | 4.2~4.7 |
| simSwitchMs | 未测 | 13.7~18.0 |
| submitMs | 3.3~4.1 | **1.3~1.8** |
| handoffs/frame | ≈2291 | **≈1942** |
| cpu2d | 28.5~37.8 | **24.3~28.2** |

- CoreCLR 重场景默认：gameFps 18.9~23.5、gpuAvg 76.8~80.7、gpuP95 86.9~107.6、gpuFrames 9~12、cpu2d 23.5~49.8。
- 结论：CoreCLR 显著降低 submit/cpu2d 并抬高默认帧率；但 `simSwitch` 仍 13.7~18ms，瓶颈在调度与 3D GPU，不在 JIT 执行本身。Full AOT 无收益；LLVM 未测试。

### 3.5 P2-C：CoreCLR 热点与安全交接排查（15:47~16:00）

**提交**：`9be3044`（hot-pc + sync/halt 计数）、报告 `1b6a284`。**无行为优化落地。**

- 菜单/地图 skip160：arm9Syncs 465~502/帧、arm7Syncs 97~106/帧；两核 cycles 各约 1.09~1.17M/帧；ARM9 Halt 308~343K（28~31%），ARM7 Halt 712~750K（65~69%）。`arm7ExecMs` 包含 Halt 循环/事件推进，不能理解为纯指令执行。
- ARM9 Top PC 在 `FUN_01FF97FC`（ITCM word 拷贝循环）、`FUN_0201CE7C`、`FUN_0201CA40`；ARM7 在 `FUN_037FF214`（比较循环）、`FUN_037FF6F4`（1322 行大函数）。
- `TieredCompilation=false` A/B：gameFps 19~23 → **12~14**、arm9Exec 12~13 → 24~27、arm7 11~13 → 17~20；严重退化，已回退。
- GameCard DMA 块级批量、Synchronize 仅真实唤醒交接：均未实施（风险/时间）。`simSwitch` 无下降。
- 2 分钟实玩未完成。

### 3.6 P2-B：独立 2D 快路径 `DrawFrameFast`（16:06~16:22）

**提交**：`795f245`、报告 `dfa6a6b`。

- 从 `Frame.slang` 程序化裁剪：删除 `TileColor256`/Affine 慢 BG，`BackgroundPixel` 只读 `bgPlanes`，删除无条件 `PrepareVram`，margin 特化；为过 45KB 门控，OBJ 暂 stub 为 `NoObject`。
- `.spv` 体积：

| 版本 | -O0 | -O1 | -O2 |
|---|---:|---:|---:|
| 完整含 OBJ | 64,100 | 111,304 | 88,584 |
| 无 OBJ（最终） | 45,628 | 59,112 | **39,256（采用）** |

- 冻结 A/B（polys=26，6 秒中位数 `gpuWaitMs`）：`fast2d false + skip32` **28.2ms** → `true + skip32` **4.6ms**；总 GPU **51.4 → 21.9ms**。
- 截图 diff **0.11%**；但 OBJ 未实现，场景可能无可见 OBJ。
- 动态默认（polys≈26）：gameFps off 19.0~23.3 → on **21.2~24.6**；gpuAvg off 37.7~58.7 → on 40.8~49.1（GPU 收益被 CPU/场景波动掩盖）；fast2d=100%。
- 稳定性：16:18 一次冻结 A/B+截图期间 `libcoreclr.so` 崩溃（`fast2d_on.png` 0 字节），重试正常，原因未明；2 分钟实玩未做。

### 3.7 P2-B2：补回 OBJ（独立 `DrawObj` Pass，16:28~16:50）

**提交**：`bfbe32d`、报告 `5f54d4b`；手动重场景数据补记 `b21096d`。

- 新增 `DrawObj.slang/.spv`：`-O0 -DMM3_NO_INT64=1 -DMM3_OPT_WITH_NOINLINE -DMM3_INLINE_LEVEL=1`，**30,840B**（-O2 52,952B 超 45KB）；复用 binding 5 写 384KB `objPlane`（1 uint32/像素：15bit BGR555 + 3bit priority + semi + 5bit bitmapAlpha + objWindow + valid）。
- `DrawFrameFast.spv` 改为解包 `objPlane`；`-O0 44,832 / -O1 58,700 / -O2 41,536B`，采用 **-O2 L2 41,536B**。
- 真机管线创建：`DrawFrameFast 189.3ms`、`DrawObj 1.3ms`；两者任一失败自动回退原 `DrawFrame`。
- 重场景动态 A/B（polys 219~323，10 秒中位数）：

| 指标 | fast2d false | fast2d true 第1轮 | fast2d true 第2轮 |
|---|---:|---:|---:|
| gameFps | 21.4 | 23.8 | 23.2 |
| gpuAvg | 75.3ms | 43.1ms | 49.0ms |
| gpuP95 | 87.3ms | 51.2ms | 56.1ms |
| gpuFrames | 15 | 20 | 26 |
| polys | 219 | 219 | 219 |
| fast2d 命中 | 0% | 100% | 100% |

- 轻场景截图 diff **0.12%**（polys 0~1）；冻结重场景 A/B 因 App 失去前台/进程不存在无效；可见 OBJ 的精灵/半透明/遮挡专项核验未完成；2 分钟实玩未做。

### 3.8 P3-A：Rasterize 双 Pass 拆解与体积归因（16:53~17:05）

**提交**：`d115905`（报告，无实现）、`d3e5ca9` 探针、`1cda7ba` 回退探针。

1. **双 Pass 拆解未落地**：
   - 原 `Rasterize` Stage A（tid<64，`SetupSpan`→groupshared `batchSpans`）和 Stage B（256 像素线程按 batch 累积 `Layers`）在同一 workgroup；拆分后 Shade 仍需每行逐 batch 把 span 重装回 groupshared。
   - `CachedSpan` 24 字段 = 96B；按 3 窗口 × 192 行 × MaxPolygons：384 → **20.25MB**，512 → **27MB** `spanBuffer`。
   - 同源 `-O2` Shade 体积 156KB，无法降到 45KB；需要再拆 3~4 个 pass 或放宽门控。
2. **纯 PC 体积归因**（同参数 `-O2`，基线 156,280B）：

| 累进裁剪 | `.spv` | 本步减少 |
|---|---:|---:|
| 基线 | 156,280 | — |
| stub `HdTextureLookup` | 150,760 | 5,520 |
| 关闭 Shadow/Wireframe/Dot/RearPlane/Toon/Fog | 138,844 | 11,916 |
| 单层 Layers + 关 AA/EdgeMarking | 134,740 | 4,104 |
| stub `TextureLookup` | 72,200 | **62,540** |
| 额外 stub `Interpolate/InterpolateZ` | 48,092 | 24,108 |

- 结论：最大头是 `TextureLookup`+9-bank VRAM（62.5KB）、插值链（24KB）、低频特效（约17KB），单 Pass 精简无法在保留核心功能下 ≤45KB；`MM3_NO_INT64` 是手写 32 位分段乘法/移位，不是软 64 位乘除巨函数。
3. **RasterizeProbe 真机试金石**（`d3e5ca9`，80,532B；`TextureLookup` 换成 `bgPlanes` 线性读取；关闭冷特效）：
   - Adreno 管线创建成功，耗时 **878.1ms**。
   - 重场景 `skip128/fast2d false`：`fast3dprobe false` gpuAvg **43.7ms/gpuP95 52.2**；`true` gpuAvg **35.1ms/gpuP95 37.0**；全渲染 off 44.0 → on 36.4ms；**35ms 仍远高于目标**，且画面故意错误，已回退/清理。

### 3.9 HW3D 阶段 1：Vulkan 硬件 3D 底座（17:20~18:07）

**提交**：`1cda7ba`（清理探针）、`0a697b1`（Hw3D）、`a826c99`（报告）、`6e9dc2f`（hw3dcheck/stats 校准）、`73e87a4`（报告补齐）。

**实现**
- `Hw3D.vert.slang`→`Hw3DVert.spv` **1,004B**；`Hw3D.frag.slang`→`Hw3DFrag.spv` **1,636B**（`-O2`）。
- 离屏 `256×192` Color `R8G8B8A8_UNORM`（ColorAttachment|TransferSrc）+ `D32_SFLOAT` Depth，RenderPass/Framebuffer；graphics pipelines：opaque、translucent no-write、translucent write；创建耗时 **11.8ms**（resources 13.9ms；后续二次启动 1.2~1.3ms / 2.9~3.4ms）。
- 顶点缓冲 16384×40B=640KB（HostVisible|HostCoherent 映射）；按 40B 顶点打包 pos/depth/w/color/uv；使用 `CmdCopyImageToBuffer` 写 `_renderingBuffer` Output3D 区（偏移 6 层 = 1,179,648B）+ Compute ShaderRead barrier。
- 开关：`--ez hw3d true/false`（默认 false）、`--ez hw3dmode 0..3`；perf `hw3d`/`hw3dPackMs`；每秒 `hw3d-stats`；`--ez hw3dcheck true` 单帧自检。
- 失败回退：初始化 try/catch、顶点超 16384 先返回 false、`hw3d`/`fast2d` 任一管线失败回退 Compute。

**重场景 A/B（18:06，polys219，10 秒中位数）**

| 组 | 条件 | gameFps | gpuAvg | gpuP95 | gpuFrames | hw3dPackMs | hw3d |
|---|---|---:|---:|---:|---:|---:|---:|
| 1 | skip128, fast2d false, hw3d false | 24.3 | 45.2 | 52.1 | 21 | 0 | 0% |
| 2 | skip128, fast2d false, hw3d true | 22.0 | **2.3** | 3.5 | 20 | 1.310 | 0%（无 DrawFrame 分母） |
| 3 | skip0, fast2d true, hw3d false | 23.8 | 43.3 | 48.0 | 26 | 0 | 0% |
| 4 | skip0, fast2d true, hw3d true | 21.2 | **6.9** | 8.6 | 16 | 0.910 | 100% |

- 画质：仅顶点色，无纹理；`hw3d-stats`：`polys=219 opaque=219 translucent=0 tri=0 quad=0 >4=219 wire=0 dot=0 shadowMask=0 shadow=0 fmt=125/0/0/61/31/1/1/0 uniqueTex=7 estRgbaKB=344 disp3dcnt=0x0A99`。
- `hw3dcheck`：compute/hw 均 49152 pixels、IoU 100%、bbox 全屏；因 `CLEAR_COLOR` alpha 非 0，满屏 alpha 导致平凡结果，不能证明轮廓对齐（已注明）。
- 截图 mode0/mode1：整屏差异 7.99%，其余约 92% 2D/UI 一致；无人工目视确认方向。
- 缺口：D24 回退、translucent 按 bit11 分组未用、AlphaTest/Fog/Edge/Toon/贴图未实现；2 分钟实玩未做。

### 3.10 HW3D 阶段 2 尝试（18:20~18:31，未完成）

**提交**：`eecdc13`（hw3dcheck 升级 + stats 校准 + 失败尝试记录）、`f15c86e`（报告）。

尝试内容：
- 全量程 `r6/63, a5/31` + 新 `Hw3DPack`（采样图像 / 存储图像，-O2/-O0）替代 `CmdCopyImageToBuffer`；
- NDS 纹理格式解码、Atlas 缓存、UV/调制（尚未实现）。

结果：
- `Hw3DPack` 三个版本（2,088B 采样 O2、2,176B 采样 O0、2,096B 存储 O2）**全部** `vkCreateComputePipelines failed for Hw3DPack: ErrorUnknown`；Adreno 640 拒绝。
- 为避免 Hw3D 整体初始化失败，回退阶段 1 的 `a5/255` 与 `CmdCopyImageToBuffer`，Hw3D 恢复（1.2ms/2.9ms）。
- 升级版 `hw3dcheck`（非清屏 IoU、rgbMAE、nonClearRgbMAE、matchRate、top5 差异）与 stats 校准代码保留（`eecdc13`）。
- 本轮切 `hw3d true` 重场景时进程退出（`libcoreclr` 风险未排除），因此**无有效 4 组 A/B、无真实 RGB 数据、无截图/1 分钟稳定性**；阶段 2 主目标（贴图 Atlas + 全量程混合）未完成。
- 未实现：NDS 贴图解码、Atlas 排布/上传、UV Repeat/Flip、Modulation/Decal、Fog、AlphaTest、translucent write 按 bit11 分发。

### 3.11 最新外部 APK（19:34 构建，20:03 安装测试）

**APK**：122,210,710B，SHA-256 `4433A4F3F97475186612035FF19F6E2814B9997BE4E516D8A5F05B069D38C62F`。
**安装/启动**：`adb install -r` 成功；Hw3D 图形管线创建 1.3ms、resources 3.4ms；无 `Hw3DPack`/ErrorUnknown 日志（仍为阶段 1 路径）。
**重场景 hw3d=true（polys=219）**：
- 全渲染：hw3d=100%、gpuAvg **5.5~6.3ms**、gpuP95 **7.5~10.1ms**、hw3dPackMs **1.44~1.58ms**、gameFps **31.7~33.2**。
- 纯 3D（skip128 fast2d false hw3d true）：gpuAvg **2.2ms**、gpuP95 **3.4ms**、gpuFrames 44、polys 219。
- `hw3d-stats` 与阶段 1 一致（fmt 125/0/0/61/31/1/1/0、unique 7、344KB、disp3dcnt 0x0A99）。
- `hw3dcheck`（升级版）：

```
computePixels=29589 hw3dPixels=32776 inter=18083 union=44282
nonClearIoU=40.84% computeBBox=(0,255,16,191) hw3dBBox=(0,255,0,191)
rgbMAE=27.89 nonClearRgbMAE=30.96 matchRate=13.32%
top diffs: compute=(0,0,0,31) hw=(63,63,63,31) at (1..5,0)
```

> 这是无贴图顶点色硬件 3D 与带贴图 Compute 3D 的差异，说明**当前 APK 画质仍未对齐**，不能作为正常版本启用。

**随后实际游玩崩溃（20:14）**：
- 进程 19774，崩溃前最后 perf：`gameFps=14.4 presentFps=50.7 gpuAvg=56.0 gpuP95=63.1 arm9ExecMs=37.5 hw3d=0%`，polys 37~50。
- 系统 SceneDaemon 同秒记录 SurfaceView `fps=44`（`"jank":9,"big_jank":5,"frame_time":86`）。
- 20:14:37.672 `SIGSEGV` in Thread-14，`#00..#06` 全部 `libcoreclr.so`（BuildId `5dfb6cb...`），无 Vulkan/Exception；之后 pid 消失。
- 用户体感：叠加层显示 40+ 帧、手机测 10 帧、明显放慢。数据解释：`presentFps`/系统统计的是**重复 Present**；实际逻辑帧率 14.4fps，视觉接近 10fps；游戏时钟按 14.4/60 ≈ 24% 速度推进（若 gameFps=40 时则 67%），从而慢动作。

---

## 4. 帧率显示与实际不一致专题

- 应用 HUD 的 `Fps` 字段来自 `_lastFps = (float)gameFps`，即**模拟器每秒提交帧数**（AndroidHost.cs `perf` 计算）。
- `presentFps` 是 present 线程循环/swapchain 提交次数，可能以 50~80 次/秒重复 Present 同一画面。
- 系统游戏助手/SceneDaemon 统计 SurfaceView 的 Present 帧率，因此显示 44；实际内容更新只有 10~14 次/秒。
- 当 simulated `gameFps = 40` 时，游戏逻辑每帧 1/60s，但 wall-clock 25ms/帧，游戏时钟只有 67% 速度；`gameFps=14` 时只有 23%。这是“放慢”的直接原因。
- 结论：**用户看到的 40~45 帧是系统重复 Present 口径**；玩游戏实际逻辑帧率应看 `gameFps`。若要修复“显示不对”，应增加 `displayFps`（新帧呈现率）并明确区分；若要修复“慢动作”，需要把 `gameFps` 拉回 60（GPU/CPU 优化），不能靠改显示。

---

## 5. 失败/负优化实验清单（逐条记录）

| 实验 | 数据/结果 | 结论 |
|---|---|---|
| `Rasterize_NoInt64.spv -O1`（220,108B） | Adreno `ErrorUnknown`，启动失败，回退 | 不可用；-O0 91,024B 兜底 |
| `Rasterize -O1` L1/L2（331,768/332,168B） | 同样 `ErrorUnknown` | 不可用，回退 |
| CPU2D ThreadStatic + 调色板逐行内容比对 | cpu2d 43~59ms → 70~75ms | 负优化，P1 回退 |
| CPU2D 并行 `--ez cpupar`（双线程） | 顺序 cpu2d 49~60ms、gameFps 15~18；并行 50~60ms、11~13 | 更差，默认 false |
| 调色板 1KB 内容比较（保留部分） | 减少重复读；P1 继续优化后 cpu2d 28~46ms | 部分保留 |
| GameCard 突发读（取消逐字事件） | ARM9 非法访问 0xE1A08644 + SIGABRT | 时序依赖，已回退 |
| SyncLeadLines 4/16/64 | gameFps 19.2~25.4 无稳定差异 | 不采用 |
| `TieredCompilation=false` | gameFps 19~23→12~14，arm9 12~13→24~27 | 严重退化，已回退 |
| AOT Full（Mono，无 LLVM） | 构建 560.7s、APK 113.4MB、性能接近 Mono 基线 | 不保留 |
| 冻结截图 A/B（多条） | 多次 `libcoreclr` 崩溃；冻结 `gpuWait` 有两次无效（前台丢失） | 后续禁止 freeze；改用动态 A/B |
| Rasterize 双 Pass 拆解 | spanBuffer 20.25/27MB，Shade 156KB，阶段 1 无法 ≤45KB | 未实现；需更多 pass/放宽门控 |
| 单 Pass Rasterize 精简 | 累进裁剪后仍 72,200B（stub 纹理）/48,092B（再 stub 插值） | 不可行（破坏核心功能且仍>45KB） |
| RasterizeProbe（线性读 bgPlanes） | 80,532B；管线 878.1ms；纯3D 43.7→35.1ms | 探针证明仍 35ms；已清理 |
| Hw3DPack（采样/存储图像 compute） | 2,088/2,176/2,096B；均 `ErrorUnknown` | Adreno 拒绝；回退阶段 1 |
| Hw3D 阶段2（Atlas/UV/Fog/AlphaTest） | 未实现，无有效数据 | 下一阶段主线 |
| HW3D 全量程 alpha + Pack | 因 Pack 失败无法上机；回退 `a5/255` | 混合因子仍偏弱 |
| RasterizeProbe 冻结/动态 | 阶段1 hw3d 曾工作；P2 尝试时重场景切 true 进程退出 | 稳定性仍需排查 |
| `fast3dprobe` 探针 | 80,532B；纯3D 35.1ms；已被回退 | 只证明 Compute 天花板 |
| 虚拟键盘 `pad_anchor=LeftOnly` | faceShown=False，ABXY 不可见 | 设备设置改回 Both 后 A 键工作 |

---

## 6. 稳定性与崩溃记录

| 时间 | 构建/场景 | 现象 |
|---|---|---|
| 16:18 | P2-B fast2d 冻结 A/B + 截图 | `libcoreclr.so` 崩溃；重试正常 |
| 18:1x | HW3D P1 轻场景 | 多次启动/切换无崩溃；mode 截图异常 7.99% 差异但无崩溃 |
| 18:2x | HW3D P2 尝试，重场景切 `hw3d=true` | 进程退出（SIGSEGV/CoreCLR 风险） |
| 20:14 | 最新 APK，重场景默认 `hw3d=false`，polys 37~50 | `SIGSEGV` fault 0x38ff，thread-14，全部在 `libcoreclr.so`；首次/多次同类 |
| 20:03~20:06 | 最新 APK 安装/重场景硬件3D | `hw3d=true` 测试期间稳定，未经 1 分钟稳定性 |

- 当前所有崩溃栈都在 CoreCLR 内；没有找到 Vulkan/Shader 错误。可能原因：CoreCLR 实验运行时在 Android/高负载/GC/信号场景的偶发 bug；需要带符号 CoreCLR dump 或切 Mono 对照。
- 从未完成 **2 分钟连续实玩**（战斗/切场景/读卡/音频/存档）；所有阶段均有此缺口。

---

## 7. 当前代码/开关/构建速查

### 7.1 关键构建配置

- `src/android/mm3.android.csproj`：
  - `TargetFramework=net10.0-android`
  - `UseMonoRuntime=false`（CoreCLR，XA1040 实验警告）
  - `RunAOTCompilation=false`；`AndroidEnableProfiledAot=false`
- 清缓存构建：清 `runtime/NDSRenderer/{obj,bin}` 与 `src/android/{obj,bin}` 后：
  `.\android\build-android.ps1 -SkipRecompile -SkipNative -EmbedRom -EmbedFirmware -EmbedSave -Configuration Release`
- 着色器编译：`slangc` 输出到 `C:\Games\MM3\work\` 再拷贝回 `Shaders/`；Adreno 对 >45KB 的 2D/3D compute 管线容易报 `ErrorUnknown`。

### 7.2 运行时开关

```
--ez fast2d true|false        # 2D 快路径，默认 true
--ez hw3d true|false          # 硬件 3D，默认 false
--ei hw3dmode 0|1|2|3         # 0 顶点色正常 / 1 深度 / 2 UV 棋盘 / 3 纯白
--ez hw3dcheck true           # 单帧 Compute vs Hw3D Output3D 回读
--ez freeze true              # 禁止（CoreCLR 多次崩溃）
--ei skip 32/64/128/160       # 跳过 Rasterize/Finish/DrawFrame/纯模拟
```

### 7.3 当前提交索引

| 主题 | 提交/报告 |
|---|---|
| P0 | `3d4f65f`（报告）；`b0e8213`、`cef46ee`、`0d404e5`、`81003f1`、`6837229`、`a1f6c10`、`87afb24` |
| P1 | `af52233`（报告）；`294163a`、`6a5c12e` |
| P2-A | `9d7ac56`（报告）；`bfb220b` |
| P2-A2 | `62da9d5`（报告）；`5e4c967`、`1168eaf` |
| P2-C | `1b6a284`（报告）；`9be3044` |
| P2-B | `dfa6a6b`（报告）；`795f245` |
| P2-B2 | `5f54d4b`（报告）；`bfbe32d`、`b21096d` |
| P3-A | `d115905`（报告）；`d3e5ca9`、`1cda7ba` |
| HW3D P1 | `a826c99`（报告）；`0a697b1`、`6e9dc2f`、`73e87a4` |
| HW3D P2 尝试 | `f15c86e`（报告）；`eecdc13` |
| 当前未提交 | `runtime/NTRModern/SystemClock.cs`（对端 Halt 代推优化）、`runtime/NDSRenderer/FrameRenderer.Hw3D.cs`（清理 pack 死代码） |

---

## 8. 下一步优先级建议

1. **稳定性优先（P0）**：用同一 APK/场景做 CoreCLR vs Mono（`UseMonoRuntime=true`，其余不变）长跑对比；或构建带符号 CoreCLR 分析 SIGSEGV。当前 10~20 分钟即崩溃，不解决无法谈体验。
2. **HW3D 阶段2（性能/画质唯一大杠杆）**：
   - NDS 纹理解码（Fmt 1..7）、调色板/BGR555 扩展、Color0 透明；
   - CPU Atlas 缓存（按 `(TextureParameters, PaletteBase)` + 源数据哈希），只上传脏矩形；
   - `Hw3D.frag` UV/Repeat/Flip/texelFetch/Modulation/Decal；Fog/AlphaTest；
   - 若 `Hw3DPack` 图像采样 compute 被 Adreno 拒绝，改用 `CmdCopyImageToBuffer`→纯存储缓冲打包，或 CPU 打包；
   - 全量程 `r6/63, a5/31` 与 `translucent write` 按 bit11 分发。
3. **HUD 口径**：增加 `displayFps`（真正新帧呈现率）与 `gameFps` 并列显示；避免把重复 Present 的 40 帧误认为游戏帧率。
4. **纯模拟瓶颈**：在 CoreCLR 上用 `hot-pc` 做 ARM9 `FUN_01FF97FC` ITCM 拷贝的 C# 批量补丁（先桌面验证语义），再评估 DMA 块级 GameCard 批量；当前 `simSwitch` 13.7~18ms、handoffs/frame≈1942 仍是 60fps 的主要障碍。
5. **3D Compute 备选**：若继续 Compute，需接受多 Pass（Setup/Shade/Texture）或放宽 Shader 体积门控；单 Pass 156KB 无法直接用。
6. **验收补齐**：2 分钟实玩、可见 OBJ 重场景截图、`hw3dcheck` RGB 误差达标（nonClearIoU≥90%、matchRate 目标）、真实贴图下 4 组动态 A/B。

---

## 9. 数据可信度与未完成项

- 很多早期轮次**没有 7 文字层 `polys>=200` 场景**：P0 重场景为 polys 219~323（有 CPU 数据）；P2B 为 polys=26；P2B2 动态重场景为 polys219~323（有 A/B）但冻结截图失败；P3A probe 为重场景但画面故意错误；HW3D 阶段1/2 有重场景数据但无纹理。
- 冻结 A/B 与截图在 CoreCLR 下多次失败/崩溃；HW3D 阶段后统一改用非冻结动态 10 秒中位数。
- `arm7ExecMs` 含 Halt 循环/事件推进，不能当纯 ARM7 指令时间；`simHandoffMs` 是双线程累计阻塞；`gpuAvg` 只统计 RunShader 帧。
- 2 分钟连续实玩从 P0 到 P2 均未完成；本文标记的所有“未测/无效”项均不得当作通过。
- 当前工作区有未提交改动，且设备上的最新 APK 由另一 AI 构建（包含未提交改动）；本文明确区分了“已提交基线”和“当前 APK”的数据。
