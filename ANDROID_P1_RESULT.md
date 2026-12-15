# Android P1 第二阶段优化结果（ANDROID_P1_RESULT）

> 真机：小米平板 5（SD860 / Adreno 640 / Android 13 / 2560×1564），adb `192.168.1.8:43117`
> 时间：2026-12-15 14:19~14:45。基线：`ANDROID_P0_RESULT.md` / commit `3d4f65f`。
> 约束遵守：`Frame.slang` 与 `DrawFrame_NoInt64.spv` 全程未改动；Rasterize 实验失败后已回退。

## 1. Commit 列表与关键代码位置

| Commit | 内容 | 关键位置 |
|---|---|---|
| `294163a` | 任务1：cpu2d 回退负优化（ThreadStatic/调色板内容比对/并行实验），回托管数组整帧连续拷贝到 staging；亲和性 err22 修复 + 内存属性日志 | `src/android/CpuAffinity.cs`（`Apply`/`PinThreadToSmallCores`/`OnlineCpuMask`/`GetCurrentAffinityMask`）、`src/android/AndroidHost.cs`（`_cpu2dScratch`、`Cpu2dWorkerLoop`、`EnsureCpu2dWorker` 提前到 `StartGame`）、`runtime/NTRModern/CpuScanline.cs`（恢复静态状态）、`runtime/NDSRenderer/FrameRenderer.cs`（`CreateHostStagingBuffer` 日志） |
| `6a5c12e` | 任务2：Halt 交接风暴削减；事件时间缓存 | `runtime/NTRModern/SystemClock.cs`（`Limit` 对 Halt 对端不截断、`Halt` 对双 Halt 不再每事件 HandOff、`EarliestEvent` 版本缓存、`Event.When` setter） |
| — | 任务4：Rasterize `INLINE_LEVEL=1 -O1` 实验，pipeline 被拒，`git checkout` 回退 | 无提交（`.spv` 恢复 91,024B） |

未产生 Task3 提交：**独立 `DrawFrameFast.spv` 未实现**（原因见 §4，如实记录）。

## 2. 任务1 数据：cpu2d 退化与亲和性

### 2.1 `_bgPlaneStaging` 实际内存属性

```
bgPlanes staging memory: type=2 flags=DeviceLocalBit, HostVisibleBit, HostCoherentBit, HostCachedBit needsFlush=False
```
- 两块 staging 均为 **HostCached + HostCoherent**（DeviceLocal），`needsFlush=False`；因此上一轮 cpu2d 退化**不是**非缓存显存导致，而是 `ThreadStatic` 频繁访问 + 1KB 调色板内容比对（每行 384KB 比对/帧）+ 线程被错误绑到受限大核等叠加。已回退 `ThreadStatic`、调色板内容比对、并行实验，仅保留 bank 目录按行复用、仅清启用文字层等改动。

### 2.2 cpu2d 耗时前后

| 场景 | P0 改造后（退化） | P1 改造后 |
|---|---|---|
| 菜单（kindsB=1/0/0/0） | 48~49ms（P0 报告）/ 70~75ms（P1 起始重场景） | **34.6~46.0ms**（14:30 采样），后续 **36.8~42.5ms**（14:43） |
| 重场景 skip160（7 文字层） | — | **28.5~37.8ms** |
| 目标 | — | 15~25ms（**未达到**，但已从 70~75ms 回到 28~46ms） |

`bgCopyMs` 全程保持 **0.00ms**；模拟线程不再做 1.5MB 拷贝。`cpu2d` 计时现在只包含“取槽位后”的合成 + 连续 CopyTo 到 staging（不含等槽位）。

### 2.3 `PinThreadToSmallCores` 日志状态

修复后（无 `err22`）：
```
cpu-affinity(cpu2d): small <- mm3-cpu2d#5743 tid=5743 target=0xF online=0xFF allowed=0x6F final=0xF
cpu-affinity: [4,5,6,7] <- Game#5742 tid=5742 target=0xF0 online=0xFF allowed=0x6F final=0xF0
cpu-affinity: [4,5,6,7] <- ARM9#5744 tid=5744 target=0xF0 online=0xFF allowed=0x60 final=0xF0
```
- 旧故障：`changed thread ... target=0xF allowed=0xF0 final=0xF errno=22`；根因是 `allowed` 是线程继承到的 affinity（如来自模拟线程的 0xF0），不是 cgroup cpuset 上限；拿它与小核求交为空/或与目标冲突导致 EINVAL。
- 处理：`Apply` 改为**只设置调用线程自身（tid=0）**，且仅当自身 comm 是 `Game/ARM9/ARM7` 才设置，因此不会碰 `mm3-cpu2d`；`mm3-cpu2d` 在 `StartGame`（UI 线程）预创建，避免继承大核掩码；`PinThreadToSmallCores` 只与在线核 `online=0xFF` 求交，不拿继承掩码收窄（曾试过交集，结果 Game 被缩到单核 0x20，反而更慢，已修正）。现在 `cpu2d` 实际 final=0xF（小核 0~3），无 err22。

## 3. 任务2 数据：HandOff 削减

### 3.1 菜单场景（kindsB=1/0/0/0，非冻结）

| 指标 | 改造前（探针基线） | 改造后（6a5c12e） |
|---|---|---|
| `handoff-causes` Top5 | `Halt=15472~20405`, HBlank(A)=780~988, StartLine=762~963, Geometry=762~930, HBlank(B)=760~966 | `Halt=4586~5811`, HBlank(A)=1000~1259, StartLine=953~1235, HBlank(B)=979~1229, Geometry=961~1097 |
| `handoffs/frame` | ≈1,110 | **≈403**（725880→735547 / 24 帧） |
| Halt 占比 | 83~84% | ≈50~55% |

### 3.2 动态重场景（7 文字层，`--ei skip 160` 纯模拟，非冻结）

```
perf: gameFps=15.6 presentFps=117.2 ... submitMs=4.1 bgCopyMs=0.00 ... frames=805 handoffs=963938
handoff-causes: Halt=28264 event:GameCard.OnWordReady=16563 event:Video.StartLine=4057 event:Video.HBlank(A)=4056 event:Video.HBlank(B)=3903
perf: gameFps=20.9 ... frames=826 handoffs=1007395
handoff-causes: Halt=21129 event:Video.HBlank(A)=5649 event:Video.StartLine=5647 event:Video.HBlank(B)=5440 event:GameCard.OnWordReady=4630
perf: gameFps=16.0 ... frames=842 handoffs=1048707
handoff-causes: Halt=20127 event:GameCard.OnWordReady=8176 event:Video.HBlank(A)=4106 event:Video.StartLine=4104 event:Video.HBlank(B)=3954
```
- `--ei skip 160`（跳过 Rasterize+DrawFrame）时纯模拟 `gameFps = 15.6~20.9`（重场景）。**注意：改造前同条件 skip160 基线未采集**（P0 未测），因此只能与“默认重场景 11.9~12.5fps”参照，不能给出严格同条件前后值；后续应补测。
- 动态场景 `handoffs/frame` 可从日志估算：963938→1048707 = 84,769 次 / (842-805=37 帧) ≈ **2,291 次/帧**；Halt 仍高（20~28K/s），`GameCard.OnWordReady` 在纯模拟下成为第二大原因。

## 4. 任务3：独立极简 `DrawFrameFast.spv` —— **未完成（本轮缺口）**

- 未创建 `DrawFrameFast.slang` / `DrawFrameFast.spv`，未做帧级路由与 `--ez fast2d`，没有 2D 净耗时 A/B 或截图 diff。
- 原因：本轮把时间用在了任务1（两次崩溃修复 + 亲和性排查 + 托管缓冲回退）、任务2（调度器修改与多次真机验证）和任务4（两次全量清缓存重建）上；实现一个不触碰 `Frame.slang`、独立且完整保留 OBJ/窗口/优先级混合/InsetsOver 的全新 shader，需要完整复制并裁剪约 38KB 的 `Frame.slang`（约 1000 行 Slang），剩余上下文/时间不足以安全完成并验证，按“宁可不交付坏 shader”的原则停在这里。
- 这项目标（2D 30.8ms → <5ms）与 `fast2d` A/B 仍待下一轮；当前 2D 仍走原 `DrawFrame_NoInt64.spv`（85,436B）。

## 5. 任务4 数据：Rasterize 降内联 + `-O1`

| 版本 | 编译结果 | `.spv` 字节 | Adreno 管线 | 3D 净耗时 |
|---|---|---|---|---|
| `INLINE_LEVEL=1 -O1` | 编译成功 | **331,768** | **失败** `vkCreateComputePipelines ... ErrorUnknown`，随后 `Renderer creation failed: ... (No spillable register?)` | 无法测（启动即失败） |
| `INLINE_LEVEL=2 -O1` | 编译成功 | 332,168 | 未测试（L1 已失败，按“若通过且稳定再试 L2”停止） | — |
| 原 `INLINE_LEVEL=3 -O0` | 已回退 | 91,024 | 正常 | 基线见 P0（skip128=38.7ms） |

已 `git checkout` 回退 `.spv` 并清缓存重建安装，恢复 `-O0`；`DrawFrame_NoInt64.spv` 未动。

## 6. 综合实机表（默认配置）

| 指标 | P0 前后（重场景，P1 前） | P1 后（菜单/纯模拟可测项） |
|---|---|---|
| `gameFps` | 11.9~12.5 | 菜单 22.8~24.3；重场景 skip160 15.6~20.9（默认重场景未重新采样） |
| `submitMs` | 9.2~10.2ms | 菜单 4.8~5.3ms；重场景 skip160 3.3~4.1ms |
| `cpu2d` | 70.6~74.9ms | 菜单 36.8~42.5ms；重场景 skip160 28.5~37.8ms |
| `gpuAvg/gpuP95/gpuFrames` | 85.3~94.4 / 88.7~132.2 / 15 | 菜单 51.0~54.6 / 66.8~90.0 / 6~8；skip160 0.9~1.0 / 1.0~1.4 / 2~10 |
| `handoffs/frame` | ≈2,471（重场景） | 菜单 ≈403；重场景 skip160 ≈2,291 |
| `bgCopyMs` | 0.00 | 0.00 |

**结论**：任务1/2 已落地并真机验证，cpu2d 从 70~75ms 降到菜单 37~42ms / 重场景 skip160 28~38ms，Halt 降低约 70%（菜单）且无 err22；任务3整个未完成，任务4被 Adreno 拒绝并回退。下一步优先补 Task3（新 `DrawFrameFast.slang`）并继续把 cpu2d 压到 <25ms（需继续查 1.5MB staging CopyTo / 文字层 span 循环开销）。
