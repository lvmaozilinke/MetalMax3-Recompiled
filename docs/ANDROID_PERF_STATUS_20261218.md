# Android 性能现状与优化记录（2026-12-18）

> 设备：小米平板 5（21051182G / SD860 / Adreno 640 / Android 13），2560×1564 横屏，Wi‑Fi ADB `192.168.1.8:34645`。
> 当前 APK：**R31**（2026-12-19 00:05，另一个 AI 的 23:48–00:00 多文件改动后重建），SHA-256 `087C0A004AE65B6A80BD902DCC450AC9997B3397E428605ADCA05EEA2E70A8FA`（81,340,822 bytes）。
> R31 已在 **小米平板 5** 与 **OnePlus PJZ110（Android 17，USB）** 两台设备验收，详细见 `dist/android-acceptance-r31-20261219/R31_REPORT.md`；此前 R25–R30 结果见对应目录，未覆盖。
> 更早的逐轮记录见仓库根 `ANDROID_OPTIMIZATION_PROGRESS.md` 与 `dist/android-acceptance-r*/` 报告。

## 1. 当前结论（先看这里）

- **120Hz 插值已关闭**：`fps_120_experimental=0`，`InterpolationEnabled=False`。关闭后 `displayFps == gameFps`，不再生成中间插值帧；重场景下不再有启用时的 `display≈62fps / game≈21fps`。
- **关闭 120Hz 后暴露的 BG 平面槽位卡死已修**：`FrameRenderer.RenderFrame()` 每帧无条件 `UploadBgPlanes()`，且 4 个 ready 槽位耗尽时 `TryAcquireBgPlaneSlot()` 可复用最旧的 ready 槽位。`fps120=false` 已能连续通过 GATE1 + 12 段 + 4X/回切。
- **CPU 调度**：`MM3_CPU_BOOST=1`（R22 A/B 后从 0 改回 1）。空闲不触摸时大核被 schedutil/MIUI 降到约 **710MHz**，加 boost 后维持约 **2227–2419MHz**；12 段重场景 gameFps 中位 **21.4 → 36.95**（R21 → R22）。这是当前 **空闲掉帧/触摸才升频** 问题的主要对策。
- **当前仍打折**：R31 重场景 12 段 gameFps 中位 **平板44.65 / OnePlus59.8**；平板恢复至目前最佳（R30 29.0），本轮 handoff spin 12000、boost 1线程且 **0 OOM**；仍未全程60。
- **新场景加载卡顿仍在**：表现为进新场景/加载/首次执行新代码时短暂大幅掉帧，之后恢复。现在用 PerfRecorder 能把这段精确记录下来，下一步需要针对该时间段定位（JIT / GC / GPU / 场景 polys / 3D Atlas）。
- **音频欠载显著改善**：`aud(ur)` 由 R11c 约 305/s 降到约 **20–24/s**（dr=0，buf=0），仍未到 0。
- **4X 切换可正常呈现**：R27 两台设备都切换 `scale3D=4` 后回切 1X 成功，截图均非黑屏（平板 mean121.2/dark8.3%；OnePlus mean88.3/dark15.1%）。
- **未做**：1X 重场景 **90 段 full**（约 3 分钟）；4X 长稳；启动期 `CreateThread OOM` 仍偶发 attempt1 但能重试恢复。

## 2. 当前生效配置

| 项 | 值 |
|---|---|
| 设备设置 | `layout=5`、`render_scale=2`、`render_scale_3d=1`、`fps_120_experimental=0` |
| `AndroidEnvironment.txt` | `DOTNET_TieredPGO=0`、`DOTNET_ReadyToRun=0`、`DOTNET_TieredQuickJit=0`、`DOTNET_TC_BackgroundWorkerTimeoutMs=600000`、`MM3_CPU_BOOST=1`、`MM3_CPU_BOOST_CPUS=4`（R25 起）、`MM3_ADPF=1`、`MM3_ARM9_CPU6=0`、`MM3_SPLIT_PRESENT_GAME=1` |
| cpu 预算 | `Video.CpuBudgetScale=2.0`、`FrameCycles=2,240,760`、`ScaledCyclesPerSecond=134,055,928` |
| 时钟 | `FramePacer.TicksPerFrame` 与 `Sound.SoundCyclesPerSecond` 均用 `ScaledCyclesPerSecond` |
| 音频 | `AndroidAudioOut`: AutoResetEvent 预缓冲(2048 short)、`AudioTrack.UnderrunCount`、drop=0 |
| 当前 Apk 额外改动 | `ApplyPendingScale3D()` 后 `_outputValid=false`/`_frameUnchanged=false`；`EnsureOutput` resize 日志 |
| 测试录制 | Android PerfRecorder（F9 等价）：`--es perf start/stop/toggle`；正常退出/Quit/Restart/Shutdown 自动停止保存 |

## 3. 近期实测快照（均为重场景 12 段短跑，非 90 段 full）

| 版本 | 条件 | gameFps 中位 | displayFps 中位 | arm9Ms | cpu2d | a9Cycles/s | aud(ur) 中位 | 结果 |
|---|---|---:|---:|---:|---:|---:|---:|---|
| R11c | `fps120=true`，90 段 full | 24.8 | 68.7 | 21.9 | — | 55.1M=82.2% | 305/s | 稳定基线，显示靠插值 |
| R21 | `fps120=false`，CPU_BOOST=0 | 21.4 | 20.8 | 30.5 | 11.73ms | 47.61M=71.0% | 20/s | 修完 BG 槽位，卡死消失 |
| R22 | `fps120=false`，CPU_BOOST=1 | 36.95 | 36.95 | 12.9 | 11.31ms | 83.17M | 24/s | A/B 有效，但仅短跑 |
| R23(perf on) | `fps120=false`，CPU_BOOST=1 | 25.5 | 25.5 | 14.3 | 5.45ms | — | 23/s | PerfRecorder 全程录制 |
| R23(no perf) | 同上、不启动录音 | 34.3 | 34.3 | 14.6 | 7.49ms | — | 24/s | 对照 |
| R24 | `fps120=false`，CPU_BOOST=1，boost cpus=7,4 | **35.5** | 35.15 | 12.45 | 10.62ms | — | 24.5/s | 另一个 AI 优化后，PerfRecorder 录制，GATE1/12段/4X 全过 |
| R25 | `fps120=false`，CPU_BOOST=1，boost cpu=4 | **41.7** | 41.2（max60.3） | 15.7 | 3.53ms | — | 20.0/s | 另一 AI 再改后；GATE1/12段/4X 全过；PerfRecorder VBlank39.36 |

说明：R23 两组 polys 中位 685 vs 755，场景负载/GPU 频率波动也很大；短跑数值只能作同轮 A/B 参考，不能据此断言 PerfRecorder 有显著开销。R23 的 `perf_report.txt`：81.72s，VBlank 平均 30.08fps、真实 3D Swap 24.25fps、3D 覆盖率 80.63%、dt Avg 32.82ms P95 56.60ms Max 1909.37ms（启动加载尖峰）、submit Avg 2.03ms、waitGpu Avg 0.04ms、present Avg 2.93ms、GC G0=89/G1=9/G2=3。

R24 的 `perf_report.txt`（84.92s，3134 帧）：VBlank 平均 **36.90fps**（R23 30.08）、真实 3D Swap **31.32fps**（R23 24.25）、3D 覆盖率 84.88%、无 Swap 15.19%、dt Avg **26.82ms** P95 40.02ms Max 1856.83ms、submit Avg **0.39ms** Max7.69ms（R23 2.03ms）、waitGpu Avg0.03ms、present Avg2.61ms、polys Avg189.5 Max541、GC G0=99/G1=10/G2=3。12 段窗口（40 行）：gameFps 中位35.5、arm9Ms12.45、arm7Ms2.0、subMs0.4、cpu2d10.62ms、c6 中位2419MHz（min2016）、polys中位639、aud(ur)中位24.5/s、dr=0、buf=0。

另一个 AI 的最新改动涉及：`runtime/NDSRenderer/YSorting.cs`（ThreadStatic 复用列表/sort key + Span 快速路径，减少排序分配）、`runtime/NTRModern/Sound.cs`（左右声道单次混音、tick 移位优化）、`runtime/NTRModern/SystemClock.cs`（线程交接/预创建/事件处理等优化）、`src/android/CpuAffinity.cs` 与 `src/android/AndroidHost.cs`，并把 `MM3_CPU_BOOST_CPUS` 改为 `7,4`。R24 对比 R23：VBlank平均 30.08→36.90，3D Swap 24.25→31.32，submit avg 2.03→0.39ms，12段 gameFps 中位 25.5→35.5，arm9Ms 14.3→12.45，subMs 3.3→0.4，c6 2227→2419MHz。**仍未到 60fps，新场景加载/JIT 卡顿仍未专门验证。**

R25（22:15 构建，另一个 AI 又改了 `SystemClock.cs`、`AndroidHost.cs`、`CpuAffinity.cs`、`AndroidEnvironment.txt`、`GeometryEngine.cs`、`Program.Patches.cs`；boost cpus 7,4→4；新增 ARM7 填充循环迭代化补丁与 ITCM `MI_GXCommand` 批量 GXFIFO 写入）：
- 12 段 flight（39 行）：gameFps 中位 **41.7**（mean41.38、min22.9、max60.3）、dispFps 41.2、arm9Ms15.7、arm7Ms2.0、subMs0.5、cpu2d3.53ms、c6中位2227MHz（min1286）、polys中位506、aud(ur)中位20/s（min1 max25）、dr=0、buf=0。
- PerfRecorder：81.09s/3192 帧；VBlank 平均 **39.36fps**（R24 36.90）、真实3D Swap **30.79**（R24 31.32）、无Swap21.80%、3D覆盖率78.23%（R24 84.88%）；dt Avg25.09 P9549.67 Max1820.71、submit Avg0.46、waitGpuAvg0.03、presentAvg3.27、GC **G0=249**/G1=10/G2=3（R24 G0=99）。
- R25 vs R24：12段 gameFps 35.5→41.7、cpu2d10.62→3.53、aud ur24.5→20.0；但 c6 中位2419→2227、arm9Ms12.45→15.7、polys639→506，且 PerfRecorder G0 GC 99→249。短跑样本有波动，**这些变化需继续 90 段 full 复核**；重场景平均仍未达 60，启动/新场景加载的最慢帧仍约1.8s。

## 8. OnePlus PJZ110（Android 17）R26 验收（2026-12-18 22:22–22:28）

- 设备：OnePlus PJZ110，Android 17/SDK37，1440×3168，landscape 3168×1440，arm64，USB `41dd3e20`，无 root；`install -r` 保留数据成功，沿用 R25 APK（源码无新改动）。
- 手机旧设置：render_scale=1（`target=342x384@x1(cap1,...)`）、画质1x；脚本广播 `scale3d=1` / `fps120=false`。旧存档为 `E1A56AE8…3910`（不是平板 candA），但仍成功进入 heavy。
- 适配坐标（`--ez padinfo true`）：stick=(405,1035) r312，A=(2924,953)，开始按钮(572,762)；12段方向点 Down(405,1215)/Right(585,1035)/Up(405,855)/Left(225,1035)。
- 结果：GATE1 PASS taps194/32.27s/lastPolys555；12段37.52s；ERROR=0；4X→1X（截图 mean89.3，dark15.4%）；`--ez quit` 自动保存 perf_report（6305B）。
- 12段 flight（37行）：gameFps 中位 **53.3**（mean52.72、min47.9、max57.8）；dispFps52.2；arm9Ms8.6；arm7Ms1.5；subMs0.2；cpu2d1.59ms；c6中位1958MHz；polys中位588；aud(ur)中位 **12/s**、dr=0、buf=0。
- PerfRecorder（85.21s/4312帧）：VBlank平均 **50.61fps**；3D Swap **44.78**；无Swap11.53%；覆盖率88.50%；dtAvg19.62 P9543.98 Max1615.56；submitAvg0.20；waitGpuAvg0.00；presentAvg2.17；GC G0=283/G1=12/G2=3。
- 注意：手机 render_scale=1、CPU/系统调度不同，数值不能直接与平板 R25（render_scale=2）横比；手机 12段整体仍未稳定 60、启动加载尖峰仍在、90段 full 未做。

## 9. R27：ADPF 目标 16.67ms + CPU 拓扑选择，两设备结果（2026-12-18 22:33–22:44）

- 改动：`AndroidAdpf.cs`（目标 `targetNs 33430000→16670000`）、`CpuAffinity.cs`（2+6 等拓扑的 `Preferred*Cpu`）；APK 81,340,822 bytes，SHA-256 `E1E62158C5AC5C43CB0924BE5444FA92977BCCA29F5DEAB7951ED42B2A8EF55C`。
- **小米平板 R27（candA，12段39行）**：gameFps 中位 **32.8**（R25 41.7；min5.6,max60.0）、arm9Ms20.0、arm7Ms2.5、subMs0.6、cpu2d3.71ms、c6中位2131MHz、polys527、aud ur中位21/s、dr0、buf0。PerfRecorder 82.72s/3131帧：VBlank **37.85**、3D Swap30.62、无Swap19.16%、覆盖率80.90%、dtAvg26.05/P9553.22/Max1969.92、submitAvg0.60、waitGpuAvg0.03、presentAvg3.62、GC G0=88/G1=10/G2=3。**较 R25 回退**；日志显示 `arm9-repin ... pinned to CPU6`（R25 为 CPU7）、`cpu2d-repin→CPU7`，很可能为新拓扑选择在平板的回退点。平板 ADPF HAL 仍不支持（CreateHintSession null）。
- **OnePlus R27（USB，12段38行）**：gameFps 中位 **59.8**（R26 53.3；mean59.56,min54.8,max60.0）、arm9Ms12.45、arm7Ms2.0、subMs0.2、cpu2d2.59ms、c6中位1209MHz、polys502.5、aud ur中位0/s（mean0.58,max6）、dr0、buf0。PerfRecorder 98.66s/5685帧：VBlank **57.62**、3D Swap52.70、无Swap8.58%、覆盖率 **91.45%**、dtAvg17.22/P9520.50/Max1661.63、submitAvg0.28、waitGpuAvg0.00、presentAvg1.95、GC G0=138/G1=12/G2=3。**较 R26 明显提升**；ADPF session 工作中、目标16.67ms（R26 为33.43ms），与 CPU 拓扑改动同时发生，不能单独归因。
- 两设备 GATE1 PASS、12段完成、ERROR=0、4X/回切成功、quit 自动保存并 pull PerfRecorder；90段 full 未做。

## 10. R28：22:55 的 CPU 拓扑 / SystemClock / AndroidHost 改动后两设备结果（2026-12-18 23:01–23:07）

- 改动：`AndroidHost.cs`、`CpuAffinity.cs`、`SystemClock.cs`；`PreferredArm9Cpu` 改为有 Prime 核优先用 Prime。APK 81,340,822 bytes，SHA-256 `680C73A223F0A65DC63A5174D01DE043348689F1FA0901A5B5E5FFA874554729`。
- **小米平板第一次尝试失败**：恢复 candA 后 `CreateThread OOM attempt=1…15/15`（最后 totalThreads=40 alive=12 stackSize=1048576 gc=91MB）→ `GAME ERROR: OutOfMemoryException` → SIGABRT；GATE1 inGame=False(146 taps/37.85s/crashed=True/oom=True)。证据独立保存在 `tablet/phase1-scale1-probe-attempt1-oom/`；其中的 perf_report 是误拉到的旧 R27 文件（22:42:24），不可用。未重启设备，重试成功。
- **小米平板重试**：GATE1 PASS taps108/31.5s/539，PID8899；12段37.74s；启动 OOM attempts1–3后恢复，`LONGRUN_ERROR_COUNT=6`（3条FIRSTCHANCE+3条OOM retry，无GAME ERROR）。4X/回切（mean91.9/91.6，dark7.9%）；quit自动保存。
  - 12段 flight（37行）：gameFps中位 **43.5**（mean41.15,min20.0,max60.0）、arm9Ms16.1、arm7Ms2.2、subMs0.6、cpu2d4.03ms、c6中位2419MHz、polys中位829、aud ur中位18/s、dr0/buf0。
  - PerfRecorder 84.40s/3248帧：VBlank **38.48**（R27 37.85）、3D Swap32.73、无Swap14.99%、覆盖率85.04%、dtAvg25.69/P9553.44/Max2118.02、submitAvg0.62、waitGpuAvg0.02、presentAvg3.65、GC G0=88/G1=11/G2=4。
  - 日志仍显示 `arm9-repin ... pinned to CPU6`（R25 是CPU7）；`PreferredArm9Cpu` 修改未在平板生效（设备 cpu7 capacity1024/max2956800 有 Prime）。R27→R28 gameFps32.8→43.5但polys527→829、c6 2131→2419，短跑波动，不能单次定论。
- **OnePlus R28**：GATE1 PASS taps200/37.53s/555，PID18538；12段38.47s ERROR=0；4X/回切（mean88.1/88.8，dark15.1%）；quit自动保存，perf_report 93.49s/5370帧。
  - 12段（39行）：gameFps中位 **59.8**（mean59.66,min56.3,max60.5）、arm9Ms12.3、arm7Ms2.1、subMs0.2、cpu2d2.68ms、c6中位1209MHz、polys531、aud ur中位0/s（mean0.46,max11）、dr0/buf0。
  - PerfRecorder：VBlank **57.44**（R27 57.62）、3D Swap52.22、无Swap9.11%、覆盖率90.91%、dtAvg17.29/P9520.83/Max1631.50、submitAvg0.29、waitGpuAvg0.01、presentAvg2.10、GC G0=140/G1=11/G2=3。与 R27 基本持平。
- 仍：两台都非全程60（OnePlus min56.3、平板min20），启动加载尖峰1.6–2.1s，90段full未做。

## 11. R29：23:13 的 CpuAffinity / SystemClock 改动后两设备结果（2026-12-18 23:19–23:27）

- 改动：`CpuAffinity.cs`、`SystemClock.cs`；host 0错误0warning，Android 0错误1warning；APK 81,340,822B，SHA-256 `A98A1863CA9EA230E811B27378FF2B7C98ED4C5CA2C304DC794EE7DB092A62B5`。
- **小米平板 run1（13次OOM重试后通过）**：GATE1 PASS taps146/35.72s/539，12段39.18s，ERROR_LINE_COUNT=48（13次OOM重试相关的OOM/FIRSTCHANCE，无GAME ERROR），`arm9-repin→CPU7`。12段 gameFps中位 **27.65**、arm9Ms27.95、c6中位1804MHz、polys654、aud ur中位24/s，dr0/buf0；PerfRecorder 89.82s/2484帧 VBlank **27.66**、3D Swap22.48、dtAvg35.79/Max7054.05（含OOM等待）、GC G0=104/G1=29/G2=24。4X/回切成功。
- **小米平板 run2（3次OOM重试后通过，主结果）**：GATE1 PASS taps106/28.44s/539，12段37.80s，ERROR=6（3次OOM重试），`arm9-repin→CPU7`。12段 gameFps中位 **28.55**（min24.2,max60.3）、arm9Ms26.5、arm7Ms2.7、subMs0.9、cpu2d3.83ms、c6中位1920MHz、polys681.5、aud ur中位23/s、dr0/buf0；PerfReport 82.14s/2846帧 VBlank **34.65**、3D Swap28.97、覆盖率83.63%、无Swap16.41%、dtAvg28.49/P9547.44/Max2112.82、submitAvg0.76、presentAvg3.70、GC G0=72/G1=10/G2=4。4X/回切 mean88.9/89.2，dark7.9/8.0%。两个run均约28fps，**低于R28 43.5**；arm9已回CPU7但未恢复性能，需继续排查。
- **OnePlus R29**：GATE1 PASS taps250/44.43s/556，PID951；12段38.18s ERROR=0。12段（38行）gameFps中位 **59.8**（mean59.54/min53.8/max60.0）、arm9Ms12.5、arm7Ms2.0、subMs0.2、cpu2d2.5ms、c6中位1209MHz、polys501.5、aud ur中位0/s（max10）、dr0/buf0。PerfReport 99.94s/5777帧 VBlank **57.81**、3D Swap52.93、无Swap8.46%、覆盖率91.57%、dtAvg17.19/P9520.40/Max1644.02、submitAvg0.29、presentAvg1.94、GC G0=133/G1=11/G2=3。4X/回切 mean88.3/88.7、dark15.1%。**与R28持平。**
- 仍：OnePlus min53.8、平板min24.2，非全程60；启动加载尖峰1.6–2.1s；90段full未做。

## 12. R30：23:31 CpuAffinity 回退 CPU6 后两设备结果（2026-12-18 23:33–23:38）

- 改动：仅 `CpuAffinity.cs`（只有多个Prime或ADPF活跃时优先Prime）；host 0错误0warning，Android 0错误1warning；APK 81,340,822B，SHA-256 `42F092F6E658765718AE455C1393D64B0B8DD2AACB178517BE0F6EA8B9F9E7A7`。
- **小米平板**：恢复candA；GATE1 PASS taps140/35.39s/539，PID29529；12段39.24s。启动为 **ARM7 CreateThread OOM attempt=1…11** 后恢复，`LONGRUN_ERROR_COUNT=22`（11次OOM+11条FIRSTCHANCE，无GAME ERROR）；`arm9-repin→CPU6`。12段（38行）gameFps中位 **29.0**（min21.2,max59.5）、arm9Ms26.9、arm7Ms2.7、subMs0.6、cpu2d3.98ms、c6中位2016MHz、polys521.5、aud ur中位23/s、dr0、buf中位0（1个样本1024）。PerfRecorder 89.97s/2867帧 VBlank **31.87**、3D Swap26.44、覆盖率82.98%、无Swap17.09%、dtAvg31.04/P9551.03/Max6479.62（OOM等待）、submitAvg0.61、waitGpuAvg0.02、presentAvg3.53、GC G0=109/G1=19/G2=12。4X/回切均值102.4/102.1、dark7.9%。
  - 回到CPU6后仍29.0（R29 28.55、R28 43.5）：R29的回退不只是CPU7 pin；**23:13 SystemClock 改动是主要嫌疑**，下一步要A/B。
- **OnePlus**：GATE1 PASS taps222/47.66s/556，PID13116；12段38.72s ERROR=0；4X/回切 mean113.0/113.0 dark15.3%；quit自动保存。12段（39行）gameFps中位 **59.8**（mean59.02、min46.8、max60.5）、arm9Ms10.9、arm7Ms1.9、subMs0.3、cpu2d2.05ms、c6中位1209MHz、**polys中位67**（mean141.77 vs R29 206.1）、aud ur中位0/s（max11）、dr0、buf0。PerfReport 101.01s/5814帧 VBlank **57.56**、3D Swap48.26、覆盖率83.85%、无Swap16.17%、dtAvg17.26/P9523.50/Max1639.30、submitAvg0.22、presentAvg1.68、GC G0=193/G1=12/G2=3。**场景polys明显更低（中位67），3D覆盖率下降不能当性能回退；需固定场景复核。**
- 仍：90段full未做；OnePlus本轮min46.8、平板min21.2。

## 13. R31：23:48–00:00 多文件改动后两设备结果（2026-12-19 00:05–00:10）

- 改动：`AndroidHost.cs`、`CpuAffinity.cs`、`SystemClock.cs`、`ARM7/IO.cs`、`ARM9/CP15.cs`、`GameCard.cs`；host 0错误3warning，Android 0错误1warning；APK 81,340,822B，SHA-256 `087C0A004AE65B6A80BD902DCC450AC9997B3397E428605ADCA05EEA2E70A8FA`。logcat：`handoff spin: 12000`（R30 2000）、`cpu-boost: started 1 thread(s) on [4]`（R30 2）。
- **小米平板 R31**：恢复candA；GATE1 PASS taps98/24.75s/539，PID29531；12段36.90s；**LONGRUN_ERROR_COUNT=0，无 CreateThread OOM**；`arm9-repin→CPU6`。12段(38行) gameFps中位 **44.65**（mean44.91/min26.4/max60.3）、arm9Ms14.55、arm7Ms2.3、subMs0.5、cpu2d3.21ms、c6中位2323MHz、polys中位826.5、aud ur中位19.5/s、dr0、buf0；PerfReport 76.51s/3375帧 VBlank **44.11**、3D Swap **37.72**、noSwap14.58%、覆盖率85.51%、dtAvg22.39/P9540.65/Max1853.43、submitAvg0.53、waitGpu0.02、present3.20、GC G0=86/G1=9/G2=4。4X/回切 mean94.6/94.0、dark7.9%。**最大恢复且目前 R 系列最高平板成绩**（R30 31.87/29.0、R28 38.48/43.5）。
- **OnePlus R31**：GATE1 PASS taps158/30.32s/555，PID963；12段39.17s ERROR=0；4X/回切 mean88.1/88.6 dark15.4%；quit自动保存。12段(39行) gameFps中位 **59.8**（mean59.59/min54.8/max60.0）、arm9Ms13.2、arm7Ms1.6、subMs0.2、cpu2d2.02ms、c6中位1689MHz、polys中位561、aud ur中位0/s（max7）、dr0、buf0。PerfReport 86.06s/4935帧 VBlank **57.34**、3D51.66、noSwap9.93%、覆盖率90.09%、dtAvg17.31/P9521.69/Max1621.71、submitAvg0.24、present1.63、GC G0=123/G1=10/G2=3。与 R29/R30 的60fps档持平。
- 仍：平板min26.4、OnePlusmin54.8，非全程60；启动加载尖峰1.6–1.85s；90段full未做。报告：`dist/android-acceptance-r31-20261219/R31_REPORT.md`，状态文档 §13。

## 4. 已定位的问题与结论

### 4.1 0.5x 慢放/变调（已修）
`FramePacer.TicksPerFrame` / `Sound.SoundCyclesPerSecond` 曾用未乘 `BudgetScale` 的 `CyclesPerSecond`（67.03M），导致 `budgetScale=2.0` 时帧预算 33.43ms（29.9FPS≈0.5x），VBlank 驱动 UI/音频变慢并欠载。恢复 `ScaledCyclesPerSecond` 后标题/轻场景 58.5–60.8FPS，arm9Ms 17.9→8.7–12.5ms。

### 4.2 音频泵 300+/s 伪欠载（已改）
`AndroidAudioOut` 用 `AutoResetEvent _dataReady` 取代 `Thread.Sleep(3)` 盲轮询；开声前预缓冲（`_count>=2048` short 才写 AudioTrack）；`TakeStats` 读 `AudioTrack.UnderrunCount` 硬件增量。`aud(ur)` 从 305/s 降到 20–24/s。

### 4.3 120Hz 关闭后帧循环卡死（已修）
`RenderFrame` 中 upload 被去重/不跑 shader 时，原 `RunShader()` 内的 `UploadBgPlanes()` 不执行；cpu2d 每帧发布 BG 平面，4 个 ready 槽位耗尽 → `TryAcquireBgPlaneSlot` 永远 false → `_cpu2dDone` 不置位 → ARM9 卡在 `_cpu2dDone.Wait()`，PresentLoop 卡在等待 `_cpu2dCompletedSeq`。修法：RenderFrame 每帧无条件消费 BG 槽位 + 最旧 ready 槽位兜底；`fps120=false` 卡死从前 3/3 复现变为正常通过。

### 4.4 空闲掉帧 / 触摸才升频
用户会话 flight（20:51–20:59）：
- `c6=710MHz` 的 246 行：gameFps 中位 20.1、arm9Ms 32.4、cpu2d 13.7；`c6>=1804MHz` 的 80 行：中位 50.2、12.8、3.1（同时 polys 偏低，存在负载混淆）。
- `in!=0` 108 行 gameFps 中位 34.0 vs `in==0` 343 行 22.5。
- GPU `gpuclk` 也在 257/345/427MHz 间摆动（257MHz 时约 31fps，427MHz 时约 49fps）。
- R22 `MM3_CPU_BOOST=1` 后长时间无触摸抽样 c6 保持 2227MHz，gameFps 约 21→39→32→35 波动，不再回到 15–20 的空闲低点。**结论：当时触摸帧率上升主要是系统按触摸/负载把 CPU 从 710 提到 2.4GHz；开 CPU_BOOST 后不再依赖触摸升频。**

### 4.5 新场景加载卡顿 / 重场景帧率
- 进入高 polys 场景或首次执行新区域/新代码时会短暂掉帧，之后恢复；可能来源包括 JIT 首次编译、GC、3D Atlas/资源加载、GPU 降频，或场景 polys 自身。
- R23 PerfRecorder 已能记录每秒趋势和 Top20 最慢帧（含 arm9PC/gc）；`perf_report` 的启动期 Max dt 1909ms 说明录制包含加载尖峰。尚未按“某次新场景卡顿的时间点”把原因拆开验证。
- 重场景 gameFps 仍 25–37，没到 60；当前最大限制是 CPU 调度（已用 boost 缓解）+ GPU（257↔427 摆动）+ 场景 polys。

### 4.6 启动期线程 OOM
CoreCLR `SystemClock.CreateThread` 建 ARM9 guest 线程时偶发 `OutOfMemoryException`（重试 15 次内通常第 2 次成功）。R19/R21 曾全 15/15 失败并 SIGABRT（需重启干净状态）；R22/R23 多为 attempt1 后恢复。仍未根除。

## 5. 历史优化步骤摘要（含失败尝试）

| 阶段 | 关键改动 | 结果 / 结论 |
|---|---|---|
| P0 | CPU2D 提交侧降本：BG 平面双 staging 直写、Submit 锁作用域、零分配排序、调色板复用 | submit 15.7–22.1→1.2–1.8ms；cpu2d 一度反退化到70–75ms（后回退） |
| P1 | 回退负优化、修 affinity mask、Halt/事件版本缓存 | cpu2d 回 28–46ms；handoffs/frame 1110→403；gameFps 仍 15–21 |
| P2A2 | Mono → CoreCLR | 默认重场景 gameFps 18.9–23.5；submit 1.2–1.8；Mono 的 ARM7 深递归栈溢出/慢 10 倍，必须 CoreCLR |
| P2B | DrawFrameFast 独立 2D 快路径 | 冻结 2D 净 28.2→4.6ms；动态重场景 gameFps 21.4→23.2–23.8 |
| P2B2 | DrawObj 独立 pass 补 OBJ | 重场景 gpuAvg 75.3→43.1–49.0ms；gameFps 23.8 |
| HW3D P1 | Vulkan 硬件3D底座（顶点色） | 纯3D GPU 45.2→2.3ms，全渲染43.3→6.9ms；但无纹理、画质未对齐 |
| HW3D 后续 | 纹理/Atlas、带宽、对齐、底部黑块修复、诊断清理 | 当前日志 hw3d=100%，重场景主要瓶颈变成CPU/调度/场景；黑块已修复（连续15帧 IoU≈99.98–100%） |
| R8–R17 | 核位/亲和性/ADPF/spin 尝试 | R11c 1X full 90段最佳：game 24.8、cycles55.1M=82.2%、display68.7、aud305/s；R14b四核峰值89.6但不稳、R17 prime cpu2d负结果 |
| R18–R21 | 恢复 FramePacer/Sound scaled、音频事件化、ApplyPendingScale3D invalidation、BG 槽位修复、关闭120 | 标题60fps、aud 305→20+/s、4X不黑屏；`fps120=false` 卡死修复 |
| R22 | 重新启用 `MM3_CPU_BOOST=1`（A/B） | 12段 gameFps 21.4→36.95；c6 1286→2419；arm9Ms 30.5→12.9 |
| R23 | Android 接入 PerfRecorder（F9 等价）、退出自动保存、测试自动拉取 | GATE1 PASS、12段39.21s、ERROR=0、4X/回切OK；perf报告已落盘并拉动到项目目录；重场景仍25–37fps |

已试过但不采用的负优化：Rasterize `-O1/-O2` Adreno 管线 ErrorUnknown；CPU2D 并行/ThreadStatic 内容比较；取消 GameCard 突发读（ARM9 非法访问+SIGABRT）；`TieredCompilation=false`；AOT Full（构建 560s、体积113MB、无收益）；Rasterize 双 Pass/单 Pass 裁剪（体积/效果不可行）；R14b 四核布局、R17 prime cpu2d（不稳定/负收益）；强制 120Hz 插值（display高但用户反馈抖动，已关闭）。

## 6. 测试与日志工具（F9 PerfRecorder）

- 桌面 `main` 的 F9 录制器已在 `src/host/PerfRecorder.cs`；Android 现在链接同一份，逐帧写入 `FrameSample`（预分配 36000 帧，零热路径分配）。
- Android 入口（同一运行进程）：
  - `adb shell am broadcast -a io.github.mm3recomp.diag --es perf start`
  - 同上 `--es perf stop` 或 `--es perf toggle`（F9 等价）
  - `--ez quit true`：正常退出路径，`RequestQuit` 先 `PerfRecorder.Stop()` 保存再退出；`RequestRestart` / `Activity Shutdown` 同样自动停止保存。
- 输出在设备 `/storage/emulated/0/Android/data/io.github.mm3recomp.android/files/logs/`：
  `perf_report.txt` + `perf_report_yyyyMMdd_HHmmss.txt`
- 测试脚本（`dist/android-acceptance-r23-20261218/run_r23_probe.ps1`）已自动：
  `layout ready → --es perf start → GATE1/12段/4X回切 → --ez quit → adb pull perf_report.txt 到项目目录`。
- 同时保留 `flight_recorder.log`（每秒 game/display/polys/aud/GC/freq）、`logcat-full.txt`。
