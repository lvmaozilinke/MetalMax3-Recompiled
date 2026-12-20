# Android P0 第一阶段优化结果（ANDROID_P0_RESULT）

> 真机：小米平板 5（SD860 / Adreno 640 / Android 13 / 2560×1564），adb `192.168.1.8:43117`
> 时间：2026-12-15 13:00~14:10。测量期间未改动 `Frame.slang` / `DrawFrame_NoInt64.spv`。

---

## 1. 改动摘要与 Commit 列表

| # | 文件 | 改法 | Commit |
|---|---|---|---|
| 1 | `runtime/NDSRenderer/FrameRenderer.cs`、`src/android/AndroidHost.cs`、`runtime/NTRModern/SystemClock.cs`、`HostTuning.cs`、`Video.cs`、`SPI.cs` | 新增每秒 `gpuAvg/gpuP95/gpuFrames`（只统计实际执行 RunShader 的帧）与 `bgCopyMs`；HandOff 按原因计数（MaxLead/Halt/CatchUp/ThreadSwitch/事件名），每秒 Top5 日志 | `b0e8213` |
| 2 | `runtime/NTRModern/SystemClock.cs`、`runtime/LibRecomp/Game.cs`、`src/android/AndroidHost.cs`、`src/android/MainActivity.cs` | 冷启动自动绑定大核：模拟线程启动时经 `HostTuning.OnEmulationThreadStarted` 调 `CpuAffinity.Apply()`；移除 DiagReceiver 里无条件 Apply 的遗留块 | `cef46ee` |
| 3 | `runtime/NDSRenderer/FrameRenderer.cs` | 修复 `lock (_submittedLock)` 只包计时行的竞态；打包写入 `_frameBack`（锁外），锁内交换 `_frame/_frameBack` + 元数据 + `OnGxSubmit`；`RenderFrame` 全程持锁保护 GX/上传对 `_frame` 的读写 | `0d404e5` |
| 4 | `runtime/NDSRenderer/FrameRenderer.cs`、`src/android/AndroidHost.cs` | BG 平面双缓冲 staging（优先 HOST_CACHED，非 coherent 调 `vkFlushMappedMemoryRanges`）；`mm3-cpu2d` 直接写空闲槽位，模拟线程不再拷 1.5MB；槽位发布/上传/GPU空闲回收协议；cpudump 改从槽位读；修复帧缓冲扩容误释放 staging 导致 cpu2d SIGSEGV | `81003f1` |
| 5 | `runtime/NDSRenderer/YSorting.cs`、`FrameRenderer.cs`、`FrameRenderer.Gx.cs` | `SortedPolygon` 改 struct，`SortInto` 去 LINQ + 复用 List + 稳定插入排序；Submit/GX 各持复用列表；高分辨率路径同步改循环排序（每帧零分配） | `6837229` |
| 6 | `runtime/NTRModern/CpuScanline.cs`、`src/android/AndroidHost.cs` | CPU2D 单线程优化：按行比较 VRAMCNT 复用 9-bank 目录；调色板逐行 1KB 内容比较复用；只清 enabled 文字 BG 层；去掉 `ThreadPriority.Lowest`；状态改 ThreadStatic | `a1f6c10` |
| 7 | `runtime/NTRModern/CpuScanline.cs`、`src/android/AndroidHost.cs`、`src/android/MainActivity.cs` | 调色板改为 1KB 内容 `SequenceEqual` + 字节解析；新增两引擎并行（`mm3-cpu2d-b` + `--ez cpupar`）。实测并行更差，`ParallelEngines` 默认 **false**，保留开关 | `87afb24` |
| — | `runtime/NDSRenderer/Shaders/Rasterize_NoInt64.spv`、`NDSRenderer.csproj` | `-O1` 实验：编译通过但 Adreno 拒绝管线，已完整回退，未产生提交 | 无 |

---

## 2. 关键探针原始数据（改造前基线）

### 2.1 `bgCopyMs` 在 `submitMs` 中的占比（`b0e8213` 探针构建，菜单场景）

```
13:08:46 perf: ... submitMs=12.0 bgCopyMs=7.59 ... polys=1
13:08:47 perf: ... submitMs=10.5 bgCopyMs=6.41 ... gameFps=20.5
13:18:59 perf: ... submitMs=17.1 bgCopyMs=11.08 ... frames=184
```
- 占 `submitMs`：`7.59/12.0 = 63.3%`、`6.41/10.5 = 61.0%`、`11.08/17.1 = 64.8%`。
- **结论：1.5MB 从模拟线程拷入 single `_bgPlaneStaging` 就是 `submitMs` 的大头**（约 6~11ms）。根因与内存类型/每帧单次 CPU copy 均相关；改造后 `bgCopyMs = 0.00`。

### 2.2 `HandOff` 触发原因 Top 5（改造前，每秒）

**(a) 菜单/静态模拟场景（13:08:47，gameFps≈20.5，`handoff-causes`）**

| 排名 | 原因 | 次数/秒 | 占比 |
|---|---|---|---|
| 1 | `Halt`（对端/本端挂起） | 20,405 | 84.1% |
| 2 | `event:Video.HBlank(A)` | 988 | 4.1% |
| 3 | `event:Video.HBlank(B)` | 966 | 4.0% |
| 4 | `event:Video.StartLine` | 963 | 4.0% |
| 5 | `event:GeometryEngine.Run` | 930 | 3.8% |

前 5 合计 24,252 次/秒。另一秒（13:08:46）：`Halt=15472, HBlank(A)=780, StartLine=762, GeometryEngine.Run=762, HBlank(B)=760`（Halt 83.5%）。

**(b) 更早的 10 秒游戏内动态抓取（13:18:59，gameFps≈10.9，`Submit` 双缓冲后、bgPlane 修复前）**

| 排名 | 原因 | 次数/秒 | 占比 |
|---|---|---|---|
| 1 | `Halt` | 11,272 | 48.6% |
| 2 | `event:GameCard.OnWordReady` | 3,339 | 14.4% |
| 3 | `event:Video.StartLine` | 2,675 | 11.5% |
| 4 | `event:Video.HBlank(A)` | 2,672 | 11.5% |
| 5 | `event:Video.HBlank(B)` | 2,583 | 11.1% |

前 5 合计 22,541 次/秒。**基线结论：`Halt` 是绝对主因（48%~84%），其余为 Video 事件（StartLine/HBlank）与 GeometryEngine.Run / GameCard.OnWordReady；`MaxLead` 与 `ThreadSwitch` 未进入 Top5。**

改造后重场景（14:08，gameFps≈12，polys≈228~323）Top5 变为：
`Halt=23,515, event:GeometryEngine.Run=10,953, event:Video.HBlank(A)=2,077, event:Video.StartLine=2,069, event:Video.HBlank(B)=1,931`（每秒），即 3D 活跃时 GeometryEngine.Run 上升，Halt 仍为第一。

---

## 3. 前后同轮实测对比

### 3.1 动态场景（非冻结，7 文字层重场景：`kindsA=5/1/1/1`、`kindsB=1/1/1/1`）

**改造前（审计基线，12:46，polys=219）**：`gameFps 7.7~11.2`、`submitMs 15.7~22.1`、`bgCopyMs` 未插桩、`cpu2d 43.2~58.7ms`、`handoffs ≈ 22.4K/s ÷ 9.8fps ≈ 2,280 次/帧`、`gpuAvg/gpuP95` 无。

**改造后（最终构建，14:08，polys=228~323）**：

| 指标 | 改造前（同期基线） | 改造后（14:08 采样） |
|---|---|---|
| `gameFps` | 7.7~11.2 | **11.9~12.5** |
| `submitMs` | 15.7~22.1ms | **9.2~10.2ms** |
| `bgCopyMs` | 探针基线 6.4~11.1ms（占 submit 61~65%） | **0.00ms** |
| `cpu2d ms` | 43.2~58.7ms | **70.6~74.9ms（未达 <10ms 目标，见 §6）** |
| `handoffs/frame` | ≈2,280 | **≈2,471**（93,900 次 / 38 帧） |
| `gpuAvg` | 本次未插桩 | **85.3~94.4ms** |
| `gpuP95` | 本次未插桩 | **88.7~132.2ms** |
| `gpuFrames` | 本次未插桩 | 15 帧/秒 |

原始日志节选（14:08）：
```
perf: gameFps=12.5 presentFps=8.9 frameMs=80.0 gpuWaitMs=110.9 presentCallMs=0.9 presentMs=127.0 sortMs=1.7 polys=323 st1=0.3 st2=1.0 st3=0.1 st4=4.1 cp=660KB lay=1 submitMs=9.2 bgCopyMs=0.00 intervalMs=82.7 gpuAvg=94.4 gpuP95=110.9 gpuFrames=15 frames=1808 presents=14760 handoffs=3444496
perf: gameFps=11.9 presentFps=9.4 frameMs=84.2 gpuWaitMs=83.2 presentCallMs=0.8 presentMs=99.0 sortMs=2.1 polys=228 st1=0.4 st2=1.3 st3=0.1 st4=5.1 cp=660KB lay=1 submitMs=9.8 bgCopyMs=0.00 intervalMs=84.0 gpuAvg=89.4 gpuP95=97.4 gpuFrames=15 frames=1827 presents=14775 handoffs=3491817
perf: gameFps=12.4 presentFps=9.8 frameMs=80.4 gpuWaitMs=87.1 presentCallMs=1.0 presentMs=104.3 sortMs=2.1 polys=228 st1=0.4 st2=1.3 st3=0.1 st4=5.2 cp=660KB lay=1 submitMs=10.2 bgCopyMs=0.00 intervalMs=79.0 gpuAvg=85.3 gpuP95=88.7 gpuFrames=15 frames=1846 presents=14790 handoffs=3538396
```

**同场景（菜单，polys=1）补充对比**：

| 指标 | 改造前 13:08 | 改造后 14:05 |
|---|---|---|
| `gameFps` | 19.0 / 20.5 | 17.3 / 18.7 |
| `submitMs` | 12.0 / 10.5 | **4.8 / 6.1** |
| `bgCopyMs` | 7.59 / 6.41 | **0.00 / 0.00** |
| `cpu2d ms` | 30.7 / 33.8 | 49.2 / 48.6（波动/退化，见 §6） |
| `handoffs/frame` | ≈1,110 | ≈1,067 |
| `gpuAvg / gpuP95` | 未插桩 | 53.2/67.2、61.5/86.1 |

### 3.2 冻结场景 GPU 拆账（同版本内同轮 A/B，冻结 `--ez freeze true`，6 秒/项取中位数）

**最终构建，3D 重场景（`polys=243`）**：

| 配置 | 样本 | 中位数 `gpuWaitMs` | 原始值(ms) |
|---|---|---|---|
| `debugflags 8` | 6 | **68.4** | 66 62 69 68 68 69 |
| `8 + skip 32`（跳过 Rasterize） | 5 | **30.8** | 31 30 31 30 32 |
| `8 + skip 128`（跳过 DrawFrame） | 5 | **38.7** | 39 38 39 39 41 |

对照审计基线（同为 7 文字层、polys=219，改造前）：`debugflags 8 = 69.5ms`、`skip 32 = 29.7ms`、`skip 128 = 40.2ms`。**GPU 侧三段耗时在噪声内基本不变**（本轮未改着色器/DrawFrame；符合预期）。

> 说明：最终构建还曾在菜单（polys=1）冻结测过一次：`8=1.0ms`、`skip32=0.3ms`、`skip128=0.3ms`；上表重场景窗口与审计基线场景一致才具可比性。

---

## 4. `Rasterize_NoInt64.spv -O1` 实验结论：**失败，已回退**

- 编译：`slangc Rasterize.slang -target spirv -entry Rasterize -DMM3_NO_INT64=1 -DMM3_INLINE_LEVEL=3 -O1`，产物 **220,108 字节**（原 `-O0` 91,024 字节）。
- 清理 `runtime/NDSRenderer/{obj,bin}`、`src/android/{obj,bin}` 后完整重建并打入 APK（68.7MB）。
- Adreno 640 拒绝创建管线，完整 logcat 错误：
```
shader variant: no-int64 / -O0 fallback
pipeline cache: 4869958 bytes from disk
pipeline FAILED: Rasterize_NoInt64: vkCreateComputePipelines failed for 'Rasterize_NoInt64' with ErrorUnknown.
pipeline ok: FinishRendering
pipeline ok: DrawFrame_NoInt64
pipeline ok: FillMargins
Renderer creation failed: InvalidOperationException: The GPU driver rejected 1 compute pipeline(s): Rasterize_NoInt64. On Adreno this means the shader needs more registers than the driver can allocate ("No spillable register?").
```
- 因此 **3D 耗时无法测（管线创建即失败）**。已 `git checkout` 回退 `.spv`（91,024 字节）与 `.csproj` 注释，并再次清缓存重建安装，恢复 `-O0` 稳定版。`DrawFrame_NoInt64.spv` 全程未动。

---

## 5. 画面正确性验证结果

- `--ez cpudump true`（最终构建）：`plane-vs-exact: checked=5376 mismatches=0`（改造早期同样验证过 `checked=3072 mismatches=0`）。
- 冻结场景截图对比（`debugflags 0` vs `debugflags 8`，截图走 `adb shell screencap -p /sdcard/*.png` + `adb pull`；2560×1564 图按 8 像素网格抽样、RGB 绝对差之和 >12 记为差异点）：
  - **diff = 0.13%**（在审计基线 0.09~0.16% 噪声区间内）。
  - 同一轮 CPU2D 单线程优化后也曾测得 0.13%。
- 说明：本轮未改任何 shader 源码/编译选项（`-O1` 实验已回退），CPU 平面格式/BG 回退语义保持。

---

## 6. 未达目标/遗留问题（必须如实记录）

1. **`mm3-cpu2d` 未达到 `<10ms`**：最终重场景仍 **70.6~74.9ms**（改造前 43.2~58.7ms），菜单也见 48~49ms。已完成 bank 目录复用、调色板内容缓存、按层清零、去掉 Lowest 优先级，但：
   - 小核绑定失败：日志 `cpu-affinity(cpu2d): small <- mm3-cpu2d#18955:err22`（`sched_setaffinity` 返回 `EINVAL`）；`mm3-cpu2d` 线程实际继承了大核掩码（`Cpus_allowed_list 4-6` 等），与模拟线程竞争大核，可能是 CPU2D 变慢与波动的原因之一。
   - 并行双引擎（`mm3-cpu2d-b`）实测反而更差：`cpu2d` 50~60ms、`gameFps` 从 15~18 降到 11~13（线程落在大核/抢模拟核），故 `ParallelEngines=false`。
   - 下一步应优先修 `PinThreadToSmallCores` 的 errno22（怀疑 mask 与 cpuset/在线 CPU 的交集或 P/Invoke 传参问题），并把 4 个文字层的 span 渲染/1.5MB 平面写入做真正并行（线程池或持久小核线程），再评估 `<10ms`。
2. **冷启动大核亲和性最终未稳定保持**：代码路径已生效（13:12 日志：无任何 diag 广播，出现 `cpu-affinity: [4,5,6,7] <- Game#... ARM9#... ARM7#...`），但最终构建运行中直接读 `/proc/24847/task/*/status` 看到 `Game/ARM9/ARM7` 的 `Cpus_allowed_list` 为 `0-6`、`0-7`、单核（如 `6`）等不稳定值；`OnEmulationThreadStarted` 回调确实在每次新线程启动时调用了 `Apply`，但系统/线程继承或后续调度把掩码改掉了。需继续排查（或改为在固定时机 + 重试/校验）。
3. **`gpuAvg/gpuP95/gpuFrames`** 已在改造后可用；改造前无此探针，故基线只能用 `gpuWaitMs` 单点值，见 §3.2。
4. 本轮未执行 `simpleperf`（上轮已确认设备无权限 `cpu-cycles: Permission denied`）。
5. `Rasterize -O1` 被 Adreno 拒绝；`DrawFrame` 保持在 85,436 字节红线内未动。
