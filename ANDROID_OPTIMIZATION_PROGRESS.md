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

---

## 10. 最新进展与待排查清单（2026-12-17）

### 10.1 已完成优化与工程进展（均在本地工作区未提交）
- **GC 与帧率优化**：
  - `runtime/NTRModern/GeometryDebug.cs`：新增 `EnableSnapshot` 开关（默认 `false`），消除每帧无条件拷贝顶点/多边形导致的 ~6.6 MB/s 托管堆分配。
  - `runtime/NTRModern/GeometryEngine.Polygons.cs`：缓存 4 个静态顶点顺序数组，消除 `SetVertex` 逐多边形 `int[]` 分配（~2 MB/s）。
  - `runtime/NDSRenderer/FrameRenderer.cs`：复用静态窗口数组、改用索引循环避免枚举器装箱、缓存 `LastRenderTarget` 字符串、`_frameBack` 采用高水位倍增扩容；`hw3dcheck` 升级为单次触发连续捕获 5 帧。
  - 实测城镇稳态 `gc` 从 `8~9/1/0` 降至 `0~2/0/0`，关闭 R2R 后 APK 从 82.9 MB 缩至 **33.08 MB**，RSS 从 ~685 MB 降至 **~370–410 MB**，满频稳态可达 **58.5–59.8 FPS**。
- **自动化测试管线**：
  - `src/android/MainActivity.cs`：新增诊断广播 `--ez startgame true`，支持免手动点触自动启动游戏。
  - `src/android/AndroidHost.cs`：通过 `prctl(PR_SET_NAME)` 命名原生线程（`mm3-game`、`ARM9`、`ARM7`、`mm3-present`、`mm3-cpu2d`、`mm3-vk-init`）。
  - 已切换至 Wi-Fi ADB（新版 Android SDK `adb 1.0.41`）并打通 DSH 宿主脚本自动化编译、安装、连按 A 进 3D 城镇、向下移动并抓取 `hw3dcheck` 遥测。

### 10.2 稳定性（CoreCLR 崩溃）进展
- **MonoVM 方案已排除**：实测 `<UseMonoRuntime>true</UseMonoRuntime>` 下 `ARM7`（`0x04806000`）因无尾调用优化在启动 1.5s 内即溢出 16 MB 栈，且 `arm7Ms` 退化 ~10 倍（20~101 ms），本机无 Windows Mono LLVM AOT 工具链，确认必须保留 CoreCLR。
- **已消除 7 秒必现 `Thread.StartInternal` OOM**：精简 `src/android/AndroidEnvironment.txt`（仅保留 `DOTNET_TieredPGO=0` 与 `DOTNET_ReadyToRun=0`，移除 `DOTNET_EnableWriteXorExecute=0` / `DOTNET_GCHeapHardLimit` / `OSR=0` / `QuickJitForLoops=0`），并保留 `<PublishReadyToRun>false</PublishReadyToRun>` 后，启动可稳定进入 3D 城镇。
- **仍待解决**：
  1. `<TieredQuickJit>true</TieredQuickJit>` 下偶发 ARM7 `FUN_037F81A4` / `static_1_037F819A` 深递归触发 OOM（Tier0 未做尾调用消除），后续需对比 `<TieredQuickJit>false</TieredQuickJit>`（不带 OSR/W^X 环境变量）与 `<TieredCompilation>false</TieredCompilation>`。
  2. CoreCLR `.NET 10.0.11` 偶发 `PreStubWorker -> 0x3c94a8` `SIGSEGV`（固定 `fault addr 0x628d` / `0x38ff`），需验证关闭分级编译或定位寄存器污染来源并完成 3 分钟自动长跑验收。

### 10.3 Hw3D 移动底部黑块进展
- **已修复并完成 15 帧移动 `hw3dcheck` 验收**：
  - 对齐宽屏 `MarginPolygons` 与 Fog 清屏色后，2026-12-18 在 3D 城镇（`polys=829` / `405`）连续 3 轮共 15 帧移动中 `hw3dcheck` 验证通过：**`nonClearIoU = 99.98%–100.00%`、`hwBlack = 0–4`（均在阈值 `<=10` 内，未再触发 `hw3dcheck-black`）**。
  - 已清理 `FrameRenderer.Hw3D.cs` 中用于定位黑块的冗余临时诊断日志，仅保留精简版 `hw3dcheck:` / `hw3dcheck-diff#` / `hw3dcheck-up:` / `hw3dcheck-black:`。

### 10.4 3 分钟自动化长跑压测验收（2026-12-18）
- **配置**：`System.Runtime.TieredQuickJit=false`（显式写入 `mm3.android.csproj` runtimeconfig）+ `PublishReadyToRun=false` + `AndroidEnvironment.txt`（`DOTNET_TieredPGO=0`、`DOTNET_ReadyToRun=0`、`DOTNET_TieredQuickJit=0`、`MM3_ADPF=1`、`MM3_ARM9_CPU6=1`、`MM3_SPLIT_PRESENT_GAME=1`）。
- **结果**：在 3D 城镇内循环执行四向移动 + 停顿 **181.4s**，全程 `pid=11987` 未变且存活；`logcat -b crash` **0 新增崩溃**，`flight_recorder.log` **0 `GAME ERROR` / 0 致命 OOM**；稳态 `gameFps=24.7–30.3`、`dispFps=65.2–89.3`、`arm9Ms=17.6–24.6ms`、`cpu2d=3.45–11.83ms`、`rss=347–426MB`、`rwx=0MB`、`gc=1~4/0~2/0~1`。

### 10.5 0.5x 慢放变调与核调度修复（2026-12-18 晚）
- **根因**：`FramePacer.cs` 与 `Sound.cs` 使用了未乘 `BudgetScale` 的 `CyclesPerSecond`（`67.03M`），导致 `budgetScale=2.0` 下 `targetMs` 被锁死在 `33.43ms`（29.9 FPS = 0.5 倍速），VBlank 驱动的 UI 动画与音频同步变慢并伴随 `aud(ur≈308)` 欠载变调；同时 `AndroidEnvironment.txt` 中 `MM3_ARM9_CPU6=1` 把 `ARM9` 降级到了 CPU6。
- **修复**：
  - `runtime/NTRModern/FramePacer.cs`、`runtime/NTRModern/Sound.cs`：恢复使用 `SystemClock.ScaledCyclesPerSecond`（保留 `EnsureLowTimerSlack()`）。
  - `src/android/AndroidEnvironment.txt`：将 `MM3_ARM9_CPU6=0`，把超大核 CPU7 归还给 `ARM9`。
- **实测效果**：标题/过场稳态从 `29.8 FPS` 恢复至 **`58.5–60.8 FPS`**（1.0x 原速），`arm9Ms` 从 `17.9ms+` 降至 **`8.7–12.5ms`**，`gDt` 抖动收敛至 `4.6–32.1ms`。
- **待跟进**：`aud(ur=319, buf=0)` 仍偏高（需排查 `AndroidAudioOut` 缓冲/节拍），以及 `4X` 分辨率黑屏需在真机进入 3D 城镇并由菜单切换 `4X` 时抓取 `logcat` 进一步定位。

### 10.6 音频泵重构与 `ApplyPendingScale3D` 修复（2026-12-18 晚）
- **音频泵重构（[AndroidAudioOut.cs](file:///c:/Games/MM3/MM3-StaticRecomp2/src/android/AndroidAudioOut.cs)）**：
  - 用 `AutoResetEvent _dataReady` 替代 `Pump()` 中的 `Thread.Sleep(3)` 盲轮询，消除每秒 300+ 次假欠载计数。
  - 增加开声前预缓冲（`_primed`，等待 `_count >= 2048` short 再写入 `AudioTrack`），并改用 `AudioTrack.UnderrunCount` 统计真实硬件欠载增量。
- **4X 切换黑屏修复（[FrameRenderer.cs](file:///c:/Games/MM3/MM3-StaticRecomp2/runtime/NDSRenderer/FrameRenderer.cs)）**：
  - 在 `ApplyPendingScale3D()` 重建 `_renderingBuffer` 并 `RecreateHw3DTargets(scale)` 后，显式清零 `_outputValid = false;` 与 `_frameUnchanged = false;`，防止 `SkipUnchanged3D` / `SkipUnchangedFrame` 在重建缓冲后跳过首帧渲染。
  - 在 `EnsureOutput()` 末尾补充 `output target resized -> {width}x{height} (scale3D={Scale3D})` 诊断日志。
- **编译与部署**：已通过 DSH 宿主脚本完成 Release APK 编译（`0` 错误）并安装到 `192.168.1.8:44297`。

### 10.7 R18 验收尝试（2026-12-18 19:19–19:40，构建成功 / 真机卡在 CreateThread OOM）

- **构建**：host Release `0` 错误；Android Release APK `0` 错误（17.3s），产物 81,127,830 bytes，SHA-256 `3A6AF65FF1D464BF961D861C3E5AA29FE270683D4A08FB4DACA37F571710F4FE`，已 `adb install -r` 成功。详见 `dist/android-acceptance-r18-20261218/R18_REPORT.md`。
- **真机尝试**：3 次启动（其中两次先恢复 `candA` 重存档并 `am kill-all`）：
  - 2 次在 `Game started.` 后 2~3s 触发 ARM9 客户线程 `CreateThread OOM attempt=1/15..15/15`（栈 4MB→2MB→1MB 均失败）→ `GAME ERROR: System.OutOfMemoryException` → `SIGABRT`（`pthread_mutex_lock called on a destroyed mutex`），未进入 GATE1。日志显示 `gc=82MB`、`totalThreads=3..17`、MemAvailable 1.4~1.6GB，疑似 MIUI cgroup/线程创建限制或久跑状态，不是托管堆耗尽。
  - 1 次无崩溃但 `GATE1 inGame=False taps=376/100s lastPolys=1`（内部存档非 candA，未进 heavy）。
  - 因此本轮 **没有** 新的 1X heavy 长跑 / 90 段 full / `aud(ur,buf)` / 4X 黑屏修复后的真机截图数据；4X 切换与音频泵改进仍待验收。
- **设备状态**：19:39 为清内存压力执行 `adb reboot`；重启后 `192.168.1.8` 可 ping 但 Wi-Fi ADB `44297` 端口拒绝连接、mDNS 不再广播该平板（仅发现另一台 Quest 3S，已断开）。需重新打开平板无线调试或接 USB 调试后继续。
- **诊断字段提醒**：`Video.PacerTargetMs`（`pace-diag targetMs=`）仍按未缩放的 `CyclesPerSecond` 打印 33.43ms；`FramePacer.TicksPerFrame` 实际已恢复 `ScaledCyclesPerSecond`，该日志字段仅误导、不影响实际 pace。

### 10.8 R18 重新连接后的对照复测（2026-12-18 20:02–20:10，端口 `192.168.1.8:34645`）

- **`fps120=true` 通过**：同 R18 APK、重放 `candA` 后 `GATE1 PASS (taps136/30.79s/lastPolys539)`；12 段重场景长跑 38.46s、PID25163 存活、`GAME ERROR=0`、无 Fatal signal（启动期 9 次 CreateThread OOM 重试后继续，非致命）。
  - 12 段 flight（39 行）：gameFps 中位 **21.0**，dispFps 中位 **62.7**（≥60：24/39=61.5%），subMs 8.9，arm9Ms 31.2，cpu2d 9.24ms，a9Cyc 2,245,220 → arm9Cycles/s **47.27M=70.5%**（polys 中位 716，与 R11c 非同负载，不能直接横比）。
  - **aud(ur) 中位 21/s（mean19.9、max25），dr=0，buf=0**；较 R11c 的 ur≈305/s 明显改善。`pacerWaitMs` 中位0。
  - **4X 切换/回切成功**：`3D render scale -> 4x (63 MB)` → `scale4.png` 过 OCR（2560×1600，mean90.6，dark8%，非黑屏）→ `3D render scale -> 1x (3 MB)`；`ApplyPendingScale3D` 修复的真机分支已实际走到。
- **`fps120=false`（目标默认）重场景卡死，3/3 次复现**：20:08（以及19:48、19:58）在 `Game started` 后 9~19s 日志停掉全部 `perf/hw3d/cpu2d` 帧遥测，但 `input: pad button A down` 仍持续（本轮 389 次）、pid 存活、`GAME ERROR/Fatal/OOM` 均无；ARM9/ARM7 线程时间停滞而 present/cpu2d 线程继续占 CPU——疑似 Interpolation off + 60Hz FIFO 呈现路径与 cpu2d/BG 平面槽位的等待链卡死，尚未做代码级定论。**在修复前 `fps120=false` 不能视为可用默认**。
- 证据：`dist/android-acceptance-r18-20261218/R18_REPORT.md` §6、`phase1-scale1-fps120-probe/`（成功）、`phase1-scale1-probe/`（20:08 卡死）、`phase1-scale1-probe-title60-stall/`、`phase1-scale1-probe-false-stall2/`、`phase2-scale4-check/`、`analyze_r18_success.py`。
- 测试全程未再 `adb reboot`；只做 install / force-stop / 恢复 candA / 启停 App。注意 `phase1-scale1-fps120-probe/actions.log` 第2行的文字标签误写为 `fps120=false`，实际广播为 true（logcat `diag: fps120 -> True`）。

### 10.9 R21：关闭 120Hz 后重场景卡死修复 + `fps120=false` 最终验收（2026-12-18 20:49–20:53）

- **修复**（`runtime/NDSRenderer/FrameRenderer.cs`）：
  1. `RenderFrame()` 每帧无条件 `UploadBgPlanes()`（原只在 `RunShader()` 内；upload 去重/不跑 shader 时 BG 平面 ready 槽位不释放，4 个槽位耗尽后 cpu2d 卡在 `TryAcquireBgPlaneSlot` → `_cpu2dDone` 不置位 → ARM9 `_cpu2dDone.Wait()` → PresentLoop 等 `_cpu2dCompletedSeq` 卡死）。
  2. `TryAcquireBgPlaneSlot()` 四槽位全为 ready/in-flight 时复用最旧 ready 槽位兜底。
  - `AndroidHost.cs` 临时 `present-gate` 诊断已移除；`AndroidSettings.Fps120Experimental=false` 原本已是默认，无需再改。设备 `android.ini` 已是 `fps_120_experimental=0`。
- **最终 R21 APK**：`dist/android/mm3-android-arm64-v8a-release.apk`，SHA-256 `3BE5240FFA237607E75C8908FDBE05316E4FB0666E01EF4F8C87025AAEAA752E`。
- **最终验证（`fps120=false`）连续 2 次完整通过**（R20 中间版另 2 次通过）：
  - run1：GATE1 PASS taps120/32.63s/lastPolys539；12 段 40.11s；PID11669 存活；ERROR=0；4X→1X 成功。
  - run2：GATE1 PASS taps132/36.62s/lastPolys539；12 段 39.10s；PID17783 存活；ERROR=2（启动期 CreateThread OOM attempt1 重试成功，无 GAME ERROR/Fatal）；4X→1X 成功。
  - run2 flight：gameFps 中位 21.4；displayFps 中位 20.8（插值关闭故等于 gameFps）；subMs 8.6；arm9Ms 30.5；cpu2d 11.73ms；a9Cycles/s 47.61M=71.0%；`aud(ur)` 中位 20/s、max25、dr=0、buf=0。
  - 4X 截图 `scale4.png` 2560×1600 mean100.0/std51.5/dark7.9%，OCR 可见 HUD 与 `3D 4x (1024x…)`，非黑屏；回切 `3D render scale -> 1x (3 MB)` 成功。
- **仍未完成**：1X 重场景 90 段 full（本轮只有 12 段/约 40s）；关闭 120 后无插值，重场景 displayFps=gameFps≈21，未达 60fps；启动期仍偶发 CreateThread OOM attempt1 重试（均恢复）。
- 证据：`dist/android-acceptance-r21-20261218/R21_REPORT.md`、`phase1-scale1-probe-run1/`、`phase1-scale1-probe/`、`phase2-scale4-check/`、`analyze_r21_run1.py`、`analyze_r21_run2.py`；中间版 r19（失败）/r20（2 次通过）。全程未再 `adb reboot`。

### 10.10 空闲掉帧 / 触摸升频调查 + `MM3_CPU_BOOST=1` A/B（2026-12-18 20:58–21:14）

- **现场证据**：用户会话 flight（451 行）：`c6=710MHz` 246 行 gameFps 中位 20.1、arm9Ms32.4、cpu2d13.7；`c6>=1804` 80 行中位 50.2/12.8/3.1（同时 polys 更低，存在负载混淆）。`in!=0` 108 行中位34.0 vs `in==0` 343 行22.5。例 20:55:19 c6=2016/fps55.6(? pol307)；20:55:24 c6=710/fps18.7(pol759)。GPU 时钟 257↔345↔427MHz 来回摆动（257时fps≈31，427时≈49）；并非单调降频。
- **A/B 改动**：把 `src/android/AndroidEnvironment.txt` 从 `MM3_CPU_BOOST=0` 改回 `1`（原旧要求保留0；本轮实验验证需要）；构建 R22，SHA-256 `3C07050402D590D1E2158323CA50977E76D9FC39D93F4C2E4DB782635CD24C13`。
- **R22 结果（fps120=false，12段）**：GATE1 PASS taps220/54.71s/lastPolys539；长跑38.92s；PID17785存活；ERROR=0；4X与回切1X完成。
  - gameFps 中位 **36.95**（R21 对照 21.4）；c6 中位 **2419MHz（min2323）**（R21 1286/min710）；arm9Ms 12.9（30.5）；subMs3.35（8.6）；a9Cycles/s83.17M=124.1%（47.61M=71.0%）；aud(ur)中位24/s。
  - 测试后无触摸30s：c6 保持2227MHz，gameFps约21→39→32→35波动，未再回落到15–20的空闲低点；电池温度采样33.2°C。
- **仍存**：重场景 gameFps 中位36.95，未到60；R22 GATE1进入heavy用220taps/54.71s（R21 120taps/32.63s），“新场景卡/编译完恢复”没有被证明解决，需用户给出具体时间点再拉flight/mm3.log区分JIT/GC/GPU/场景负载；GPU 257↔427MHz 波动未处理。
- 证据：`dist/android-acceptance-r22-20261218/R22_REPORT.md`、`phase1-scale1-probe/`、`analyze_r22.py`、`dist/android-diagnostics-20261218/flight-user-2058.log`、`analyze_idle.py`、`logcat-now.txt`。当前设备已装 R22（CPU_BOOST=1、fps120=0、scale3d=1），未再 reboot。

### 10.11 R23：Android 接入 F9 PerfRecorder + 退出自动保存 + 新性能总览文档（2026-12-18 21:25–21:35）

- **Android 接入 F9 录制器**：`src/host/PerfRecorder.cs` 链接进 Android 工程；`AndroidHost.OnFrameFinished` 录制时逐帧调用 `OnFrame(frameSeq, dtMs, submitMs, dGc)`；`Start()`/`Stop()` 公开化、`OutputDirectory` 可指向外部 `files/logs`；新增 `--es perf start|stop|toggle` 诊断广播；`RequestQuit`/`RequestRestart`/`Shutdown` 自动 Stop 保存；新增 `--ez quit true` 供测试验证退出路径。
- **端到端验证（R23 APK SHA-256 `FD5AECD378AE188BBE425C832DB6BFB0C446F767C28A64E97A95840233BB783E`）**：
  - `run_r23_probe.ps1`：`--es perf start`（21:30:56）→ GATE1 PASS taps108/27.31s → 12段39.21s ERROR=0 → 4X/回切 → `--ez quit true` → `[PERF] 已保存 .../perf_report.txt frames=2458 dur=81.72s vblankFPS=30.08 swap3D=24.25`；进程退出（pidof 为空）；报告已 `adb pull` 到 `dist/android-acceptance-r23-20261218/phase1-scale1-probe/perf_report.txt`（6267B）与时间戳副本。
  - perf_report：VBlank 平均30.08fps、真实3D Swap24.25fps、无Swap19.45%、dt Avg32.82 P95 56.60 Max1909.37ms、submit Avg2.03ms、waitGpu Avg0.04ms、present Avg2.93ms、polys Avg180.9 Max541、GC G0=89/G1=9/G2=3。
  - 同 APK 不启动 PerfRecorder 的对照 GATE1 taps140/35.75s；12段38.84s；gameFps中位34.3（vs perf-on25.5，polys755 vs685，波动大不能断言开销）。
- **新文档**：`docs/ANDROID_PERF_STATUS_20261218.md` 汇总当前性能现状、配置、已定位问题、历史优化尝试/结果与下一步；另有 `dist/android-acceptance-r23-20261218/R23_REPORT.md`。

### 10.12 R24：另一 AI 性能改动后的重建与验收（2026-12-18 21:47–21:57）

- 源码：另一 AI 最近改了 `runtime/NDSRenderer/YSorting.cs`、`runtime/NTRModern/Sound.cs`、`runtime/NTRModern/SystemClock.cs`、`src/android/CpuAffinity.cs`、`src/android/AndroidHost.cs`，`MM3_CPU_BOOST_CPUS` 7,6→**7,4**。
- 构建：host 0 错误（12 warning）；Android Release 0 错误（1 XA1040 warning）；APK 81,336,726B，SHA-256 `5780CC815D93EF4C3154117FB41763304123A87B6EF7A81D4A7AF593B019668E`。
- `run_r24_probe.ps1`（fps120=false，CPU_BOOST=1，cpus=7,4）：GATE1 PASS taps124/30.52s/lastPolys539；12段 38.97s；ERROR=0；PID4144存活；4X 63MB 与回切1X（截图 mean96.8/96.5，dark7.9%）；`--ez quit true` 自动保存并退出；perf_report 已 pull（6407B）。
- PerfRecorder：84.92s/3134帧；VBlank 平均 **36.90fps**（R23 30.08）、3D Swap **31.32**（24.25）、覆盖率84.88%、无Swap15.19%、dtAvg26.82 P9540.02 Max1856.83、submitAvg **0.39ms**（R23 2.03）、waitGpuAvg0.03、presentAvg2.61、polysAvg189.5 Max541、GC99/10/3。
- R24 12段 flight（40行）：gameFps 中位 **35.5**（R23 25.5）、arm9Ms12.45、arm7Ms2.0、subMs0.4、cpu2d10.62ms、c6中位2419MHz、polys中位639、aud(ur)中位24.5/s、dr=0、buf=0。
- 结论：另一 AI 的优化有效（submit 2.03→0.39，gameFps 25.5→35.5）；重场景仍未60fps，启动/新场景加载的最慢帧仍达1.86s；90段full未做。
- 文档：`dist/android-acceptance-r24-20261218/R24_REPORT.md`；`docs/ANDROID_PERF_STATUS_20261218.md` 已同步 R24 行/数据。

### 10.13 R25：另一 AI 再次优化后的重建与验收（2026-12-18 22:05–22:18）

- 源码：另一 AI 22:05–22:06 再改 `SystemClock.cs`、`GeometryEngine.cs`、`Program.Patches.cs`、`AndroidHost.cs`、`CpuAffinity.cs`、`AndroidEnvironment.txt`；`MM3_CPU_BOOST_CPUS` 7,4→**4**；新增 ARM7 填充循环迭代化 / ITCM MI_GXCommand 批量 GXFIFO 写入。
- 构建：host 0 错误（4 warning）；Android Release 0 错误（58 warning）；APK 81,144,355B，SHA-256 `01C7D274D9C9B4157FD6A93A52FA00330DDD9F5386112B6A07362683A3658EC3`。
- `run_r25_probe.ps1`：GATE1 PASS taps112/27.19s/lastPolys539；12段38.99s；ERROR=0；PID19939存活；4X 63MB 与回切1X（mean97.2/97.0，dark7.8%）；`--ez quit true` 自动保存退出；perf_report 已 pull（6247B）。
- R25 12段 flight（39行）：gameFps 中位 **41.7**（max60.3）；dispFps41.2；arm9Ms15.7；arm7Ms2.0；subMs0.5；cpu2d3.53ms；c6中位2227MHz；polys中位506；aud(ur)中位20.0/s、dr=0、buf=0。
- PerfRecorder：81.09s/3192帧；VBlank平均 **39.36fps**；3D Swap **30.79**；无Swap21.80%、覆盖率78.23%；dtAvg25.09 P9549.67 Max1820.71；submitAvg0.46；waitGpuAvg0.03；presentAvg3.27；GC G0=249/G1=10/G2=3。
- R24→R25：12段 gameFps 35.5→41.7，max56.3→60.3，cpu2d10.62→3.53ms，aud ur24.5→20.0；但 c6 2419→2227、arm9Ms12.45→15.7，PerfRecorder 3D覆盖率84.88→78.23%、G0 99→249。重场景平均仍未60，启动/新场景最慢帧仍约1.8s；90段full未做。
- 文档：`dist/android-acceptance-r25-20261218/R25_REPORT.md`；`docs/ANDROID_PERF_STATUS_20261218.md` 同步 R25。

### 10.14 R26：OnePlus PJZ110（Android 17）USB 真机安装与验收（2026-12-18 22:22–22:28）

- 设备：OnePlus PJZ110，Android 17/SDK37，landscape 3168×1440，arm64，USB `41dd3e20`，无 root；`install -r` 更新到 R25 APK（81,144,355B，SHA-256 `01C7D274…3658EC3`）并保留原数据；未覆盖平板 R25 结果。
- 适配：`--ez padinfo true` 得 stick=(405,1035) r312、A=(2924,953)；GATE1 开始按钮(572,762)；12段方向点 Down(405,1215)/Right(585,1035)/Up(405,855)/Left(225,1035)。
- 手机旧设置 render_scale=1（cap1，画质1x）、画质与平板2x不同；旧存档 E1A56AE8…3910（不是 candA）但 GATE1 仍进 heavy：PASS taps194/32.27s/lastPolys555；12段37.52s；ERROR=0；4X→1X 截图 mean89.3/dark15.4%；`--ez quit` 自动保存并退出。
- 12段 flight（37行）：gameFps 中位 **53.3**（max57.8）；dispFps52.2；arm9Ms8.6；arm7Ms1.5；subMs0.2；cpu2d1.59ms；c6中位1958MHz；polys中位588；aud(ur)中位12/s、dr=0、buf=0。
- PerfRecorder：85.21s/4312帧；VBlank平均 **50.61fps**；3D Swap **44.78**；无Swap11.53%、覆盖率88.50%；dtAvg19.62 P9543.98 Max1615.56；submitAvg0.20；waitGpuAvg0.00；presentAvg2.17；GC G0=283/G1=12/G2=3。
- 注意：手机 render_scale1/系统不同，不能直接与平板比较；12段 min47.9、max57.8，仍未全程60；加载尖峰与90段full未完成。报告：`dist/android-acceptance-r26-oneplus-20261218/R26_REPORT.md`；`docs/ANDROID_PERF_STATUS_20261218.md` §8。

### 10.15 R27：ADPF 目标 16.67ms + CPU 拓扑改动，两设备验收（2026-12-18 22:33–22:44）

- 改动：`AndroidAdpf.cs`（targetNs 33430000→**16670000**，16.67ms）、`CpuAffinity.cs`（2+6 拓扑 Preferred*Cpu 选择）；host 0 errors/11 warnings；Android 0 errors/1 XA1040 warning；APK 81,340,822B，SHA-256 `E1E62158C5AC5C43CB0924BE5444FA92977BCCA29F5DEAB7951ED42B2A8EF55C`。
- **小米平板 R27**：恢复 candA；GATE1 PASS taps118/29.08s/539；12段39.16s ERROR=0 PID19941存活；4X/回切成功（mean121.2/121.4，dark8.3/8.4%）；quit自动保存，perf_report 82.72s/3131帧。12段 gameFps中位 **32.8**（R25 41.7；min5.6/max60.0）、arm9Ms20.0、arm7Ms2.5、subMs0.6、cpu2d3.71ms、c6中位2131MHz、polys527、aud ur中位21/s。PerfRecorder VBlank **37.85**（R25 39.36）、3D Swap30.62、覆盖率80.90%、dtAvg26.05/Max1969.92、submitAvg0.60、GC G0=88。**回退**；日志 `arm9-repin→CPU6`（R25→CPU7），疑似新拓扑选择回退，需修回平板优先CPU7再复测。
- **OnePlus R27**：USB 无root，沿用上次保存；GATE1 PASS taps238/42.59s/555；12段38.06s ERROR=0 PID2557存活；4X/回切（mean88.3/88.9，dark15.1%）；quit自动保存，perf_report 98.66s/5685帧。12段 gameFps中位 **59.8**（R26 53.3；mean59.56/min54.8/max60.0）、arm9Ms12.45、arm7Ms2.0、subMs0.2、cpu2d2.59ms、c6中位1209MHz、polys502.5、aud ur中位0/s（mean0.58,max6）、dr0/buf0。PerfRecorder VBlank **57.62**（R26 50.61）、3D Swap52.70、无Swap8.58%、覆盖率91.45%、dtAvg17.22/P9520.50/Max1661.63、submitAvg0.28、GC G0=138。ADPF session 工作且 targetNs16.67ms（R26 33.43ms）；**大幅提升**，但与拓扑选择同时发生、不能单独归因。
- 两设备 GATE1/12段/4X/退出全部通过；90段full未做。报告：`dist/android-acceptance-r27-20261218/R27_REPORT.md`；`docs/ANDROID_PERF_STATUS_20261218.md` §9。

### 10.16 R28：22:55 的 CPU 拓扑/SystemClock/AndroidHost 改动后两设备验收（2026-12-18 23:01–23:07）

- 源码改动（22:55）：`AndroidHost.cs`、`CpuAffinity.cs`、`SystemClock.cs`（`PreferredArm9Cpu` 有Prime优先），`MM3_CPU_BOOST_CPUS=4`；host 0 errors/3 warnings，Android 0 errors/1 XA1040，APK 81,340,822B，SHA-256 `680C73A223F0A65DC63A5174D01DE043348689F1FA0901A5B5E5FFA874554729`。
- **小米平板第一次尝试：失败**。恢复candA后 `CreateThread OOM attempt=1…15/15`（末次totalThreads40 alive12 stackSize1MB gc91MB）→GAME ERROR→SIGABRT；GATE1 inGame=False taps146/37.85s，crashed=True oom=True。失败日志独立保存于 `tablet/phase1-scale1-probe-attempt1-oom/`（其中perf_report为旧R27文件，不可用）；未重启设备。**第二次重试成功**：GATE1 PASS taps108/31.5s/539，12段37.74s，PID8899存活，OOM attempts1–3后恢复（LONGRUN_ERROR_COUNT=6即3条FIRSTCHANCE+3条OOM retry，无GAME ERROR）。4X/回切成功；quit自动保存。
- 平板 R28 12段（37行）：gameFps中位 **43.5**（mean41.15/min20.0/max60.0）、arm9Ms16.1、arm7Ms2.2、subMs0.6、cpu2d4.03ms、c6中位2419MHz、polys829、aud ur中位18/s、dr0/buf0。PerfRecorder 84.40s/3248帧：VBlank **38.48**、3D Swap32.73、Coverage85.04%、无Swap14.99%、dtAvg25.69/P9553.44/Max2118.02、submitAvg0.62、waitGpuAvg0.02、presentAvg3.65、GC G0=88/G1=11/G2=4。**ARM9仍钉CPU6**（R25为CPU7），该修复在平板未生效。
- **OnePlus R28**：GATE1 PASS taps200/37.53s/555，PID18538；12段38.47s ERROR=0；4X/回切（mean88.1/88.8，dark15.1%）；quit自动保存，perf_report 93.49s/5370帧。12段（39行）gameFps中位 **59.8**（mean59.66/min56.3/max60.5）、arm9Ms12.3、arm7Ms2.1、subMs0.2、cpu2d2.68ms、c6中位1209MHz、polys531、aud ur中位0/s、dr0/buf0。PerfRecorder VBlank **57.44**、3D Swap52.22、覆盖率90.91%、dtAvg17.29/P9520.83/Max1631.50、submitAvg0.29、GC G0=140/G1=11/G2=3。**与R27持平**。
- 仍：两台都非全程60（OnePlus min56.3，平板min20），启动加载尖峰1.6–2.1s，90段full未做；平板 ARM9 pin 仍待修。报告 `dist/android-acceptance-r28-20261218/R28_REPORT.md`，状态文档 §10。

### 10.17 R29：23:13 CpuAffinity/SystemClock 改动后两设备验收（2026-12-18 23:19–23:27）

- 改动：`CpuAffinity.cs`、`SystemClock.cs`（23:13）；host 0errors/0warnings，Android 0errors/1 XA1040 warning；APK 81,340,822B，SHA-256 `A98A1863CA9EA230E811B27378FF2B7C98ED4C5CA2C304DC794EE7DB092A62B5`。
- **平板 run1**：恢复candA，GATE1 PASS taps146/35.72s/539，12段39.18s；`CreateThread OOM attempt=1..13` 13次重试后恢复，`LONGRUN_ERROR_COUNT=48`（重试行，无GAME ERROR），`arm9-repin→CPU7`。12段 gameFps中位 **27.65**、arm9Ms27.95、subMs1.3、cpu2d4.22ms、c6中位1804MHz、polys654、aud ur中位24/s、dr0/buf0；PerfReport 89.82s/2484帧 VBlank **27.66**、3D22.48、dtAvg35.79/Max7054.05（OOM等待）、GC G0=104/G1=29/G2=24。已另存 `phase1-scale1-probe-run1-oom13/`。
- **平板 run2（主结果）**：GATE1 PASS taps106/28.44s/539，12段37.80s；OOM attempts1–3后恢复，ERROR=6（重试行），arm9-repin→CPU7。12段(38行) gameFps中位 **28.55**（mean33.02/min24.2/max60.3）、arm9Ms26.5、arm7Ms2.7、subMs0.9、cpu2d3.83ms、c6中位1920MHz、polys681.5、aud ur中位23/s、dr0/buf0；PerfReport 82.14s/2846帧 VBlank **34.65**、3D28.97、无Swap16.41%、覆盖率83.63%、dtAvg28.49/P9547.44/Max2112.82、submitAvg0.76、presentAvg3.70、GC G0=72/G1=10/G2=4。4X/回切 mean88.9/89.2、dark7.9/8.0%。
- **OnePlus R29**：GATE1 PASS taps250/44.43s/556，12段38.18s ERROR=0，PID951。12段(38行) gameFps中位 **59.8**（mean59.54/min53.8/max60.0）、arm9Ms12.5、arm7Ms2.0、subMs0.2、cpu2d2.5ms、c6中位1209MHz、polys501.5、aud ur中位0/s（max10）、dr0/buf0。PerfReport 99.94s/5777帧 VBlank **57.81**、3D52.93、无Swap8.46%、覆盖率91.57%、dtAvg17.19/P9520.40/Max1644.02、submitAvg0.29、presentAvg1.94、GC G0=133/G1=11/G2=3。4X/回切 mean88.3/88.7、dark15.1%。**与R28持平**。
- 结论：OnePlus稳定59.8。**平板 R29两次都约28fps，较R28 43.5回退**；ARM9已回CPU7但未恢复性能，需继续查CPU7/本轮SystemClock变化。OOM仍频繁（13次/3次重试）；90段full未做。报告：`dist/android-acceptance-r29-20261218/R29_REPORT.md`，状态文档 §11。

### 10.18 R30：23:31 CpuAffinity 改动后两设备验收（2026-12-18 23:33–23:38）

- 改动：仅 `CpuAffinity.cs`（仅多个Prime或ADPF活跃时优先Prime）；host 0errors/0warnings，Android 0errors/1 XA1040；APK 81,340,822B，SHA-256 `42F092F6E658765718AE455C1393D64B0B8DD2AACB178517BE0F6EA8B9F9E7A7`。
- **小米平板**：恢复candA，GATE1 PASS taps140/35.39s/539，PID29529；12段39.24s；启动 **ARM7 CreateThread OOM attempts1–11**后恢复，LONGRUN_ERROR_COUNT=22（重试相关行，无GAME ERROR）；`arm9-repin→CPU6`。12段(38行) gameFps中位 **29.0**（mean32.5/min21.2/max59.5）、arm9Ms26.9、arm7Ms2.7、subMs0.6、cpu2d3.98ms、c6中位2016MHz、polys521.5、aud ur中位23/s、dr0、buf中位0；PerfReport 89.97s/2867帧 VBlank **31.87**、3D Swap26.44、noSwap17.09%、覆盖率82.98%、dtAvg31.04/P9551.03/Max6479.62（OOM等待）、submitAvg0.61、waitGpu0.02、present3.53、GC G0=109/G1=19/G2=12。4X/回切 mean102.4/102.1 dark7.9%。
  - **CPU6仍29.0fps（R29 28.55、R28 43.5）：R29回退不只是CPU7 pin；23:13 SystemClock改动仍是最大嫌疑，需要A/B。**
- **OnePlus**：GATE1 PASS taps222/47.66s/556，PID13116；12段38.72s ERROR=0；4X/回切 mean113.0/113.0 dark15.3%；quit自动保存。12段(39行) gameFps中位 **59.8**（mean59.02/min46.8/max60.5）、arm9Ms10.9、arm7Ms1.9、subMs0.3、cpu2d2.05ms、c6中位1209MHz、polys中位67（mean141.77低，对比R29 206.1）、aud ur中位0/s（max11）、dr0、buf0。PerfReport 101.01s/5814帧 VBlank **57.56**、3D Swap48.26、noSwap16.17%、覆盖率83.85%、dtAvg17.26/P9523.50/Max1639.30、submitAvg0.22、present1.68、GC G0=193/G1=12/G2=3。**本轮跨过更多低polys场景，3D覆盖率下降不能直接当性能回退。**
- 90段full未做。报告：`dist/android-acceptance-r30-20261218/R30_REPORT.md`；状态文档 §12。

### 10.19 R31：23:48–00:00 多文件改动后两设备验收（2026-12-19 00:05–00:10）

- 改动：`AndroidHost.cs`、`CpuAffinity.cs`、`SystemClock.cs`、`ARM7/IO.cs`、`ARM9/CP15.cs`、`GameCard.cs`；host 0errors/3warnings，Android 0errors/1 XA1040；APK 81,340,822B，SHA-256 `087C0A004AE65B6A80BD902DCC450AC9997B3397E428605ADCA05EEA2E70A8FA`。logcat：`handoff spin: 12000`（R30 2000），`cpu-boost: started 1 thread(s) on [4]`（R30 2）。
- **小米平板**：恢复candA；GATE1 PASS taps98/24.75s/539，PID29531；12段36.90s；**ERROR=0、0 OOM**；`arm9-repin→CPU6`。12段(38行) gameFps中位 **44.65**（mean44.91/min26.4/max60.3）、arm9Ms14.55、arm7Ms2.3、subMs0.5、cpu2d3.21ms、c6中位2323MHz、polys中位826.5、aud ur中位19.5/s、dr0/buf0；PerfReport 76.51s/3375帧 VBlank **44.11**、3D Swap **37.72**、noSwap14.58%、覆盖率85.51%、dtAvg22.39/P9540.65/Max1853.43、submitAvg0.53、present3.20、GC G0=86/G1=9/G2=4。4X/回切 mean94.6/94.0 dark7.9%。**目前平板最佳、R30回退恢复**。
- **OnePlus**：GATE1 PASS taps158/30.32s/555，PID963；12段39.17s ERROR=0；4X/回切 mean88.1/88.6 dark15.4%；quit自动保存。12段(39行) gameFps中位 **59.8**（mean59.59/min54.8/max60.0）、arm9Ms13.2、arm7Ms1.6、subMs0.2、cpu2d2.02ms、c6中位1689MHz、polys中位561、aud ur中位0/s（max7）、dr0/buf0。PerfReport 86.06s/4935帧 VBlank **57.34**、3D51.66、noSwap9.93%、覆盖率90.09%、dtAvg17.31/P9521.69/Max1621.71、submitAvg0.24、present1.63、GC G0=123/G1=10/G2=3。
- 仍：平板min26.4、OnePlusmin54.8，非全程60；启动加载尖峰1.6–1.85s；90段full未做。报告：`dist/android-acceptance-r31-20261219/R31_REPORT.md`，状态文档 §13。

### 10.20 R32：仅小米平板，CPU_BOOST_CPUS=4,6（2026-12-19 08:33–08:41）

- 改动：`AndroidEnvironment.txt`（`MM3_CPU_BOOST_CPUS=4,6`）、`AndroidHost.cs`、`CpuAffinity.cs`；host 0errors/12warnings，Android 0errors/51warnings；APK 81,340,822B，SHA-256 `84E95C13B7DD1AC1BB4C3B7A976744CEB576C245E4D297A80BB625247EE70CA4`。**本轮只测小米平板**，OnePlus 未测。
- 日志：`handoff spin: 12000`、`cpu-boost: started 2 thread(s) on [4,6]`、`arm9-repin→CPU6`，**OOM=0/GAMEERROR=0**。恢复candA，UI READY+3.81s，GAME STARTED+10.27s，GATE1 PASS taps130/29.22s/539，PID13590；12段38.57s ERROR=0。
- 12段(38行，08:40:38.147–08:41:16.999)：gameFps中位 **54.5**（mean47.57/min22.7/max60.5）、dispFps54.0、arm9Ms12.45、arm7Ms1.8、subMs0.3、cpu2d2.75ms、c6中位2323MHz、polys中位354.5（mean291.76、min0、max829）、aud ur中位6.0/s（mean10.5）、dr0/buf0。
- PerfRecorder 82.28s/3741帧：VBlank **45.47**、3D Swap34.49、noSwap24.19%、覆盖率75.86%、dtAvg21.66/P9543.77/Max1818.39、submitAvg0.35、waitGpuAvg0.09/Max136.93、presentAvg2.70、polysAvg92.3/Max541、GC G0=177/G1=11/G2=3。4X/回切 mean121.7/121.7 dark8.3/8.4%。
- R31→R32：12段gameFps中位44.65→54.5，VBlank44.11→45.47，但polys中位826.5→354.5，3D Swap37.72→34.49、覆盖率85.51→75.86%；**负载不同，不能当同负载提升**。仍非全程60（min22.7），90段full未做。报告：`dist/android-acceptance-r32-20261219/R32_REPORT.md`，状态文档 §14。

### 10.21 R33：仅小米平板，CPU_BOOST_CPUS=4,6,7（2026-12-19 08:45–08:51）

- 改动：`AndroidEnvironment.txt`（`MM3_CPU_BOOST_CPUS=4,6,7`）、`CpuAffinity.cs`；host 0errors/0warnings，Android 0errors/51warnings；APK 81,340,822B，SHA-256 `BB02E9368995035909CBBFACB4744903337F5D3F59760D1D60B38D576501BD70`。**仅测小米平板**，OnePlus未测。
- 日志：`handoff spin: 12000`、`cpu-boost: started 3 thread(s) on [4,6,7]`、`arm9-repin→CPU6`，OOM=0/GAMEERROR=0。恢复candA，UI READY+3.38s，GAME STARTED+14.49s；GATE1 PASS taps104/25.12s/540，PID23353；12段38.25s ERROR=0。
- 12段(39行)：gameFps中位 **58.8**（mean54.09/min34.7/max60.3）、dispFps58.8、arm9Ms12.2、arm7Ms1.7、subMs0.3、cpu2d2.6ms、c6中位2419MHz、polys中位335（mean312.13、min0、max829）、aud ur中位4.0/s、dr0、bufmax1024。
- PerfRecorder 78.13s/4037帧：VBlank **51.67**、3D Swap **40.00**、noSwap22.69%、覆盖率77.41%、dtAvg19.04/P9529.68/Max1771.62、submitAvg0.33、waitGpuAvg0.02/Max43.63、presentAvg2.50、polysAvg92.4/Max541、GC G0=167/G1=10/G2=3。4X/回切 mean122.4/122.7 dark8.3/8.4%。
- R32→R33：gameFps中位54.5→58.8（mean47.57→54.09、min22.7→34.7），VBlank45.47→51.67，3D Swap34.49→40.00，dtAvg21.66→19.04；polys中位354.5→335相近，**本轮提升较可信**。仍非全程60，90段full未做。报告：`dist/android-acceptance-r33-20261219/R33_REPORT.md`，状态文档 §15。

### 10.22 R34：仅小米平板，cpu2d→CPU7 / ARM7→CPU5 / ARM9→CPU6（2026-12-19 08:53–09:12）

- 改动：仅 `CpuAffinity.cs`（单Prime拓扑：`PreferredCpu2dCpu`→CPU7，`PreferredArm7Cpu`→CPU5，`PreferredArm9Cpu`→CPU6）；host 0errors/0warnings，Android 0errors/51warnings；APK 81,340,822B，SHA-256 `233C813CE5D746F89983FAF8B6A6D0717AD5A5E67E8EDFE02B64EE1CAB25DE0F`。仅测小米平板。
- logcat 绑定：`cpu-affinity: [7] <- mm3-cpu2d#25883 ... final=0x80`、`cpu2d-repin→CPU7`；`arm7-repin→CPU5`；`arm9-repin→CPU6`。注意 `cpu-boost: started 3 thread(s) on [4,6,7]` 仍占6/7，非严格物理独占。
- 测试：candA；UI READY+3.4s，GAME STARTED+9.79s；GATE1 PASS taps112/27.86s/539，PID23364；12段38.91s ERROR=0，OOM=0；4X/回切 mean121.4/121.7 dark8.3/8.4%；quit自动保存。
- 12段(39行)：gameFps中位 **57.8**、mean **53.45**、min **30.4**、max60.5；arm9Ms13.0、arm7Ms1.7、subMs0.3；swMs mean0.82/p955.5/max6.1，≥5ms样本3/39（R33 mean1.60/p957.0/max7.9，7/39）；cpu2d中位2.73ms/mean2.70/p953.02（R33 2.60/2.57/2.79，未下降略升）；c2d skips中位8/mean10.82（R33 124/126.79）；c6中位2419MHz；polys中位316/mean282.74；aud ur中位3/s，dr0/buf0。
- PerfRecorder 81.96s/4089帧：VBlank **49.89**（R33 51.67）、3D Swap **38.65**（R33 40.00）、无Swap22.57%、覆盖率77.48%、dtAvg19.75/P9535.33/Max1767.93、submitAvg0.36、waitGpuAvg0.02、presentAvg2.62、polysAvg83.2/Max541、GC G0=159/G1=10/G2=4。
- 结论：CPU绑定目标达成；swMs明显改善但仍3/39个≥5ms（max6.1）；cpu2d耗时未下降、skips大降；FPS/PerfRecorder较R33略低且未继续逼近60。90段full未做。报告：`dist/android-acceptance-r34-20261219/R34_REPORT.md`，状态文档 §16。

### 10.23 R35：仅小米平板，CpuAffinity 更新后（2026-12-19 09:15–09:27）

- 本轮相对 R34 新改的是 `src/android/CpuAffinity.cs`（09:15:13，54,582 bytes）；其余运行配置沿用 R34。Host Release **0错误0warning**；Android Release **0错误51warning**；APK `mm3-android-arm64-v8a-r35.apk`，81,340,822B，SHA-256 `432E194566389A5BA63C4100CC296E9ADF27882DEA5EAF2181F17028AF024FB9`。**仅测小米平板**，OnePlus 未测，未重启。
- 恢复 candA 后按同一脚本连续跑两遍，均 GATE1 PASS、12段存活、4X/回切成功、quit 保存 PerfRecorder、OOM=0/GAMEERROR=0：run1 PID17267，UI READY+3.24s，GAME STARTED+10.6s，GATE1 taps74/27.26s/539，12段41.78s；run2 PID17276，UI READY+2.94s，GAME STARTED+8.93s，GATE1 taps106/25.87s/540，12段39.69s。首次目录保留，复跑写入 `...-run2`。
- **CPU7 boost repin 旧签名消失但绑定失败未修好。** R34 3次 `cpu7 repin ... pin_rc=-1 got=0x40 fb=True`，R35 两遍合计0次；但 R35 变为 `got=0x7F fb=False`（run1 15次、run2 12次）及0x30/0x5D/0x77/0x7D/0x7E。按日志行统计（约5s节流，是可见次数非全部重试）：R34 合计78行，cpu7 `pin_rc=0` 44/失败4（其中1行rc0却got0x5F不含7，实际有效mask含7为43）；run1 合计49行，cpu7 rc0 0/失败17；run2 合计49行，cpu7 rc0 1（仅初始09:25:38.612 got0x80）/失败16。R35 的 `fb=True` 仅在run1 cpu6、run2 cpu4各1次，cpu7全False。测试后 `online=0-7`、offline为空，CPU7在线但有效mask被运行时拒绝含7。
- **c7 仍掉到 825MHz 且更频繁**：flight 逐秒 `scaling_cur_freq`，c7=825 由 R34 5/39（12.8%）升至 run1 25/38（65.8%）、run2 25/35（71.4%）；c7中位1497→825/825，均值1694.59→1304.03/1211.71。c7低不必然低帧（run1 09:21:11–15 c7=825仍57–60fps）；但run1 09:21:17–25 c4–c7同时825时 fps约15–28、arm9Ms32–36、sw9–22ms、Gen0 174–203/s，09:21:28.154 再出现fps0.7/sw1352。
- **a9Cpu 实际迁移仍存在**：当前 `PreferredArm9Cpu()`（MM3_ARM9_CPU6=0/ADPF未激活）返回CPU6，日志仍有 `arm9-repin ... pinned to CPU6 (affinity audit)`（run1 8次、run2 6次）；但 flight `a9Cpu` 是 ARM9 在 `HandOff` 的 `GetCurrentCpu()` 实际值：R34为6×34、7×5；run1为6×18、7×12、4×1、5×7；run2为6×23、7×7、0×1、3×2、4×1、5×1。run2严重停顿段出现3/0/4/6。审计时刻绑定日志与逐秒实际值不矛盾，但不能证明全程驻留；下一步需记录实际mask及迁移时序。
- **FPS/PerfRecorder 两遍同步大幅回退**：R34/run1/run2：flight gameFps中位57.8→25.5/40.0、mean53.45→34.58/33.72、min30.4→0.7/0.2；arm9Ms中位13.0→18.45/20.7、mean14.38→21.55/27.28；swMs mean0.82→51.46/157.55、max6.1→1352/4354.2；cpu2d中位2.73→3.46/3.41ms；PerfRecorder VBlank49.89→33.00/32.92、3DSwap38.65→24.73/24.94；无Swap22.57%→25.10/24.29%；3D覆盖率77.48%→74.94/75.78%；dtAvg19.75→29.71/30.05、P9535.33→67.45/73.08、Max1767.93→2705.62/4270.08；presentAvg2.62→3.35/3.40、submitAvg0.36→0.45/0.41；Perf polysAvg83.2→189.6/122、Max541→578/541。录制时长/帧数run1 84.39s/2785帧、run2 79.42s/2614帧；两条独立流程均通过但都严重掉帧。
- **Gen0 GC反常暴涨**：R34/run1/run2 的 Perf GC G0=159→6622/6455，G1=10→13/12，G2=4→3/2；flight 12段窗口 G0 sum106→3514/3127。G1/G2未同比涨，符合大量短命分配的Gen0风暴而非老年代泄漏。run1首个cpu7失败09:20:21.998后，09:20:23.689秒统计G0=124；此前59fps时约78–80/s，低谷时174–203/s。
- **典型停顿**：run1 09:21:17–25 c4–c7全825，fps51.5→16.5/14.8/18.5/17.4/17.7/28.2/23.6/15.3；run2 09:26:22–30 fps4.5–7.6、polys0、sw75–155ms、arm9约33–78ms、Gen0129–208/s，09:26:34.891 fps0.2/sw4354.2ms，09:26:35.902恢复57.5fps。Perf记录单帧dt4270.08ms（frame1872，arm9PC0x0200A50C，swap0，polys0，GC7/0/0），另有加载期dt1902.67ms（frame14，GC240/1/1）。两遍停顿都在场景切换/扫描行进中出现，符合用户“进新场景加载就卡、稳下来才恢复”的描述；本轮未单独打点JIT，不能全归因GC或JIT。负载未固定：flight polys中位R34 316/run1 930/run2 140，但run2较轻仍更差，且两遍同向。
- **最可疑代码路径（尚未证实因果）**：boost pin失败重试每5–10ms反复调用 `OnlineCpuMask()`（约54–83行）；它每次 `File.ReadAllText(...).Trim()` 后多次 `Split`/`TryParse`，产生字符串/数组等短命分配。boost外层628–635行、自旋每64轮725–768行均调用；绑定失败且不能fallback时665–674/757–761行 `needSpin=false; Thread.Sleep(10); continue;`，下轮再走。该路径与G0暴涨、fps下降时间吻合，但尚未做allocator profiler或移除调用的A/B；未改用户源码。
- 结论：R35 没有修复 cpu7 repin/c7掉频/a9Cpu迁移，反而带来 Gen0 暴涨和明显的秒级回退，**当前不建议作为性能改善版发布**。下一步优先做最小A/B：缓存或移除 `OnlineCpuMask()` 热路径分配（或还原该重试路径改动），并记录 ARM9 实际 `sched_getaffinity`/失败mask；同脚本复测重点看 G0、cpu7失败、c7=825、gameFps min、PerfRecorder VBlank/3DSwap。报告：`dist/android-acceptance-r35-20261219/R35_REPORT.md`，状态文档 §17。

### 10.24 R36：仅小米平板，OnlineCpuMask 10秒缓存（2026-12-19 09:49–09:59）

- 相对R35只改 `src/android/CpuAffinity.cs`（09:49:05，54,714B）：`OnlineCpuMask()`（57–99行）缓存结果10秒，命中直接返回，失败回退缓存/当前affinity；其余配置不变（CPU_BOOST=1、boost 4,6,7、CPU2D→7、ARM7→5、ARM9→6）。Host Release 0错误0warning；Android 0错误51warning；APK 81,340,822B，SHA-256 `EEBE76C103408A739A63C705F6A53351C2F224417C9199C1D6499039A71C7412`。仅测小米平板，OnePlus未测，未重启。
- 恢复candA后连续两遍完整流程，均GATE1 PASS、12段存活、4X→1X（63MB→3MB）成功、quit保存PerfRecorder、GAME ERROR=0。run1 PID17281，UI READY+3.57s，GAME STARTED+9.74s，GATE1 taps120/29.09s/539，12段44.07s；run2 PID12945，UI READY+3.13s，GAME STARTED+9.25s，GATE1 taps156/36.92s/539，12段38.70s。run2启动ARM7 `CreateThread OOM attempt=1/15…12/15` 后恢复（09:58:06），`ERROR_LINE_COUNT=24`是OOM+FIRSTCHANCE，不是GAME ERROR，推高Perf dtMax；quit后的SIGABRT是流程完成后的退出路径，非游戏内崩溃。
- **Gen0 目标达成**：Perf G0由R35 6622/6455降到 **126/89**（R34=159），G1/G2=10/4与20/13（run2偏高主要是启动OOM/初始帧，长跑窗口G1=3/G2=0）；flight 12段窗口G0 sum由3514/3127降到 **77/35**（R34=106），每秒中位1.5/1、max9/3。本轮唯一源码变化就是缓存`OnlineCpuMask()`，支持上一轮“在线mask热路径分配”推断；未做allocation profiler，仍属强观察性A/B。建议保留缓存。
- **CPU7 pin 目标未达成**：repin可见行两遍各72；cpu7合计17/14、rc0=0/0、有效含0x80=0/0、失败17/14；R34为48/44/43/4，R35为17/0/0/17与17/1/1/16。旧签名`rc=-1 got=0x40 fb=True`两遍0（R34=3），但失败换成 **`got=0x10`（CPU4）14/13次**及少量0x20/0xFF等；`fb=True`3/2次来自cpu4/6，不是恢复。c7=825MHz占 **44/44、28/38**（R34 5/39；R35 25/38、25/35）；a9Cpu run1=6×32/7×7/4×3/3×1/5×1，run2=6×18/7×15/5×3/4×2，ARM9审计日志仍记CPU6但逐秒实际值仍会迁移。设备`online=0-7`、offline为空，问题在运行时亲和性/cpuset限制而非CPU7离线。
- **FPS只部分回升，未达R33目标**：R33/R34/R35两轮/R36 run1/R36 run2的flight gameFps中位58.8/57.8/25.5/40.0/**48.0/33.05**，mean54.09/53.45/34.58/33.72/**45.50/35.98**，min34.7/30.4/0.7/0.2/**8.9/17.3**；Perf VBlank51.67/49.89/33.00/32.92/**43.77/35.22**，3D Swap40.00/38.65/24.73/24.94/**33.35/30.01**；dtAvg/P95/Max run1=22.61/48.03/1843.20、run2=28.08/54.86/7722.31（启动OOM）。run1/run2 flight polys中位665/1739（mean575/1714），run2明显更重，不能直接同负载横比。
- **无Gen0风暴时重场景仍慢**：run1 09:54:32–38 fps24–27.6、polys1138、arm9 24.6–26.3ms、sw5.5–11.7ms、GC0–1/s；run2 09:59:02–09:59:08 fps17.3–20.6、polys1716–2082、arm9 23.3–29.5ms、sw17.2–19.6ms、GC0–2/s、c7=825/c6 1286–1920。剩余瓶颈更指向重场景ARM9/绘制工作量和CPU调度（CPU7未绑、c6降频），不是继续只盯GC；本轮仍未单独打点JIT。
- 其他：`hw3dDiag rst/miss=0`；aud ur中位9/22/s、max26、dr=0、buf=0；4X截图非黑屏。run2首帧OOM导致G1/G2偏高和dtMax7722ms，启动线程OOM仍未根除。结论：保留缓存，GC改善已验证；CPU7绑定、c7降频、R33级FPS与启动稳定性未达成，当前不能算60fps改善版发布。报告：`dist/android-acceptance-r36-20261219/R36_REPORT.md`，状态文档 §18。
