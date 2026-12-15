# Android P2-A2 结果：运行时 / AOT 后端与活跃时间拆账（ANDROID_P2A2_RESULT）

> 真机：小米平板 5（SD860 / Adreno 640 / Android 13），adb `192.168.1.8:43117`
> 时间：2026-12-15 15:10~15:42。基线：`ANDROID_P2A_RESULT.md`（`9d7ac56`）。
> 约束：本轮未修改 `GameCard`/`SystemClock` 调度规则、未修改任何 `.slang/.spv`；只加了计时探针与运行时配置。

## 1. 当前构建运行时诊断结论

- 改动前 `src/android/mm3.android.csproj`：
  - `<TargetFramework>net10.0-android`，**没有** `UseMonoRuntime` 属性（默认 Mono）；
  - `<RunAOTCompilation>false</RunAOTCompilation>`、`<AndroidEnableProfiledAot>false</AndroidEnableProfiledAot>`；
  - 因此默认是 **Mono 运行时 + Mini JIT，无 AOT/Profiled AOT**。
- 真机证据（`/proc/<pid>/task/*/comm`）：存在 `SGen worker`（Mono 的 GC 线程）、`FinalizerDaemon`/`FinalizerWatchd`；无 `.aot.so` 加载迹象。
  `/proc/<pid>/maps` 在 shell 下 `Permission denied`（app uid 不同），故改用线程名 + `submitMs/arm9ExecMs` 变化与 APK 内容作为佐证。
- CoreCLR 构建加 `<UseMonoRuntime>false</UseMonoRuntime>` 后：线程名变为 `Jit thread pool`、`.NET BGC`，不再有 `SGen worker`；构建日志出现 SDK 警告 `XA1040: Android 上的 CoreCLR 运行时是一项实验性功能`；APK 从 68.7MB 涨到 116.4MB。
- Full AOT 构建（`RunAOTCompilation=true, AndroidEnableProfiledAot=false`，Mono）：APK 内确认生成
  `libaot-mm3_recompiled.dll.so (108.8MB)`、`libaot-mm3_recompiled_arm7.dll.so (6.8MB)`、`libaot-NTRModern.dll.so (853KB)`、`libaot-LibRecomp.dll.so (98KB)`，运行时仍为 Mono（`SGen worker` 出现）。LLVM 未开启（时间原因）。

## 2. Commit 列表

| Commit | 内容 | 文件 |
|---|---|---|
| `5e4c967` | 探针修正：`arm9ExecMs/arm7ExecMs`（按 CPU 活跃段累计）、`simEventsNetMs`（扣 capture+submit）、`simSwitchMs`；保留旧字段 | `runtime/NTRModern/SystemClock.cs`、`HostTuning.cs`、`src/android/AndroidHost.cs` |
| `1168eaf` | 切换 `.NET 10` Android **CoreCLR**（`UseMonoRuntime=false`） | `src/android/mm3.android.csproj` |
| — | Full AOT 实验分支了临时构建，未保留（已恢复 CoreCLR 配置） | 无提交 |

## 3. 三种方案同条件对比

### 3.1 运行配置与成本

| 方案 | 运行时/后端 | 构建耗时 | APK | 冷启动 | 验证 |
|---|---|---|---|---|---|
| Mono 基线（`5e4c967`） | Mono Mini JIT（无 AOT） | 226.6s | 68.7MB | 未测（本轮前未用 `am start -W`） | SGen worker |
| **CoreCLR**（`1168eaf`，最终保留） | .NET 10 CoreCLR（实验） | 192.7s（第二次 151.5s） | 116.4MB | `am start -W` TotalTime 744ms / WaitTime 772ms（仅 Activity 启动） | `.NET BGC` + JIT thread pool，无 SGen |
| Mono Full AOT（无 LLVM） | Mono AOT（全部热程序集 .so） | 560.7s | 113.4MB | 未测 | AOT .so 已在 APK；运行时仍 SGen |
| Mono Full AOT + LLVM | 未测试 | — | — | — | 时间不足 |

### 3.2 菜单场景（`--ei skip 160`，10 秒稳态）

| 指标 | Mono 基线 | CoreCLR | Mono Full AOT |
|---|---|---|---|
| `gameFps` | 19.0~24.9 | 菜单默认曾测 33.0~36.8（skip160 菜单未单独录） | 20~22（默认菜单） |
| `frameMs` | 40.2~52.6 | — | 44.6~50.5 |
| `arm9ExecMs` | 14.1~15.7 | — | 14.6~16.1 |
| `arm7ExecMs` | 15.9~17.8 | — | 17.3~18.4 |
| `simEventsNetMs` | 4.7~5.7 | — | 4.8~5.4 |
| `simCaptureMs` | 2.9~3.7 | — | 3.3~3.5 |
| `submitMs` | 4.1~4.7 | 菜单默认 0.5~1.1 | 4.5~4.9 |
| `simSwitchMs` | 0~6.0 | — | 0~5.5 |
| `handoffs/frame` | ≈402 | — | 未计算 |
| `cpu2d` | 34.6~46.0（P1 菜单） | 菜单默认未单列 | 未单列 |

> 说明：CoreCLR 的 skip160 菜单 10 秒日志没有单独采集（采集窗口落在 7 文字层重场景），用重场景 skip160 + 默认菜单数据代替；表格中已标明缺失，未编造。

### 3.3 7 文字层重场景（`kindsB=1/1/1/1`）`--ei skip 160`

| 指标 | Mono/P2A 参考（同场景） | **CoreCLR（15:27，10s）** | Mono Full AOT |
|---|---|---|---|
| `gameFps` | 15.6~20.9（P1） | **19.0~21.0** | 未采集重场景 |
| `frameMs` | 47.8~64.0 | 47.6~52.6 | — |
| `arm9ExecMs` | 未测（新探针） | **13.8~15.4** | — |
| `arm7ExecMs` | 未测 | **12.7~13.3** | — |
| `simEventsNetMs` | 未测 | **4.2~4.7** | — |
| `simCaptureMs` | 未测 | **0.2~0.3** | — |
| `submitMs` | 3.3~4.1（P1） | **1.3~1.8** | — |
| `simSwitchMs` | 未测 | **13.7~18.0** | — |
| `handoffs/frame` | ≈2,291 | **≈1,942**（118,486 / 61 帧） | — |
| `cpu2d` | 28.5~37.8（skip160，P1 后） | **24.3~28.2** | — |

原始 CoreCLR skip160 日志（15:27:16~19）：
```
perf: gameFps=19.0 frameMs=52.6 submitMs=1.7 simEventsMs=6.5 simCaptureMs=0.3 arm9ExecMs=15.2 arm7ExecMs=13.0 simEventsNetMs=4.5 simSwitchMs=18.0 frames=1670 handoffs=2371521
perf: gameFps=21.0 frameMs=47.6 submitMs=1.3 simEventsMs=6.2 simCaptureMs=0.2 arm9ExecMs=14.4 arm7ExecMs=13.3 simEventsNetMs=4.7 simSwitchMs=13.7 frames=1691 handoffs=2412130
cpu2d(thread): 25.95 ms/frame ... kindsB=1/1/1/1
cpu2d(thread): 27.20 ms/frame ... kindsB=1/1/1/1
```
**结论**：CoreCLR 明显压低了 `submitMs`（1.3~1.8ms vs Mono 3.3~4.1ms）和 `cpu2d`（24~28ms vs 28~38ms），但重场景 `gameFps` 只从 15.6~20.9 提到 19~21；`simSwitchMs` 仍 13.7~18ms、`handoffs/frame` 仍 ~1,942，瓶颈已很明确地落在调度切换而非 JIT 执行（arm9+arm7 活跃合计约 27~28ms，frame 47~53ms）。

## 4. 默认全开模式（不加 skip）重场景 / 菜单

**CoreCLR 7 文字层重场景（15:27:36~40，polys=219）**：
```
perf: gameFps=18.9 frameMs=52.9 submitMs=1.2 bgCopyMs=0.00 arm9ExecMs=15.4 arm7ExecMs=12.9 simEventsNetMs=4.0 simSwitchMs=19.2 gpuAvg=78.3 gpuP95=98.8 gpuFrames=12
perf: gameFps=19.3 frameMs=51.8 submitMs=1.8 ... gpuAvg=80.7 gpuP95=107.6 gpuFrames=9
perf: gameFps=23.5 frameMs=42.5 submitMs=1.7 ... gpuAvg=76.8 gpuP95=86.9 gpuFrames=11
cpu2d(thread): 23.46 / 25.14 / 33.33 / 49.80 ms/frame (kindsB=1/1/1/1)
```
- 对比 P1 Mono 重场景默认：`gameFps 11.9~12.5`、`submitMs 9.2~10.2`、`cpu2d 70.6~74.9`、`gpuAvg 85.3~94.4`。
- CoreCLR 菜单默认（15:26:45~48）：`gameFps 22.5~36.8`、`submitMs 0.5~1.1`、`arm9ExecMs 6.3~17.1`、`arm7ExecMs 8.0~10.4`、`cpu2d` 未单列。

## 5. 稳定性验证与下一步瓶颈

- CoreCLR：多次 force-stop/安装/冷启动、进入菜单与重场景、默认与 skip160 运行约十余分钟，未出现崩溃/闪退；`XA1040` 仅实验性警告。**未完成严格的“2 分钟连续实玩（战斗/切场景/读卡/存档/音频）”验收**，只确认了运行与采样期间稳定。
- AOT：Full AOT 构建成功且热程序集 `.so` 在 APK 内，菜单可运行；未见相对 Mono 的明显收益；未做重场景对比与稳定性长跑。
- 下一步瓶颈判断：CoreCLR 下 `arm9ExecMs + arm7ExecMs ≈ 27~28ms/帧`，`simSwitchMs ≈ 14~18ms/帧`；`simEventsNetMs` 仅 4~5ms，`submitMs` 1~2ms、`capture` 0.2~0.3ms。即**活跃执行仍占一半以上**，但 `simSwitch`/handoff 也占 25~35%，与上一轮 `handoffs/frame≈1942`、`Halt` 20~28K/s 一致。后续若继续提高重场景纯模拟帧率，需要同时：把 ARM9/ARM7 活跃执行再降（AOT 对 Mono 无效，CoreCLR 已明显降低 submit/cpu2d；可继续看 arm9/arm7 热点 PC）以及削减 handoff（上一轮 GameCard 突发读已证实会破坏时序，需按 DMA 块粒度重做）。

## 6. 取舍

- **保留 CoreCLR（`UseMonoRuntime=false`）**：APK 增加 47.7MB、实验性警告，但 `submitMs`、`cpu2d` 和默认重场景 `gameFps` 有明确提升，且运行稳定。
- Mono Full AOT 未保留（构建慢 560.7s、APK 113.4MB、收益不明显）；LLVM 未测。
