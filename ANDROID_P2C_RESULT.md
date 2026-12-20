# Android P2-C 结果：CoreCLR 活跃时间/热点定位与安全交接实验（ANDROID_P2C_RESULT）

> 真机：小米平板 5（SD860 / Adreno 640 / Android 13），adb `192.168.1.8:43117`
> 时间：2026-12-15 15:47~16:00。基线：`ANDROID_P2A2_RESULT.md`（`62da9d5`，CoreCLR 保留版）。
> 约束：未修改任何 `.slang/.spv` 与 `CpuScanline.cs`；未改 GameCard/SystemClock 时序规则。

## 1. Commit 列表

| Commit | 改动 | 文件 |
|---|---|---|
| `9be3044` | 新增 `arm9Syncs/arm7Syncs`、`arm9Cycles/arm7Cycles`、`arm9Halt/arm7Halt`（每帧均值）与每 256 次 HandleEvents 抽样一次的 `hot-pc` Top5（固定 256 槽数组、零 GC） | `runtime/LibRecomp/CPU.cs`、`HotPc.cs`、`runtime/NTRModern/SystemClock.cs`、`HostTuning.cs`、`src/android/AndroidHost.cs` |

- `TieredCompilation=false` 为临时 A/B，结果严重退化，已 `git checkout` 回退（无提交、最终未保留）。

## 2. 任务1 核心发现

### 2.1 探针口径核查

- `arm9ExecMs/arm7ExecMs` 的起止：**当前线程取得 turn（`WaitForTurn` 返回）之后 → 进入下一次 `HandOff`/线程切换之前**，不含 `WaitForTurn` 的阻塞等待。但它**包含**该线程在 `Synchronize` 里执行 `RunDueEvents`、以及 **`Halt` 循环里的空闲推进/事件处理**，所以不是“纯客体指令执行时间”。
- 新增计数（CoreCLR，`--ei skip 160`，地图/菜单采样 15:53；polys 8~25，不是 7 文字层窗口）：

```
15:53:23 perf: gameFps=23.0 frameMs=43.5 arm9ExecMs=12.3 arm7ExecMs=11.3 simSwitchMs=15.2
arm9Syncs=478.9 arm7Syncs=105.2 arm9Cycles=1138267 arm7Cycles=1138303 arm9Halt=309895 arm7Halt=749705
hot-pc: ARM9[0x01FF9800:11 0x0201CA40:7 0x01FF97FC:6 0x0201EC38:5 0x0202F8C0:5]
        ARM7[0x037FF1F4:3 0x037FB2AA:2 0x037FF242:1 0x037FF716:1 0x037FF7B6:1]
```

- `arm9Syncs ≈ 465~502/帧`，`arm7Syncs ≈ 97~106/帧`（ARM9 是 ARM7 的 ~4.7 倍）。
- 两核总周期均约 **1.09~1.17M/帧**（与 263 行 ×4260 周期 ≈1.12M 吻合）；其中 `arm9Halt ≈ 308~343K`（约 28~31%），`arm7Halt ≈ 712~750K`（约 65~69%）。
- **对“ARM7 13ms 反常”的解释**：ARM7 的 1.1M 周期里约 2/3 是 `Halt` 跳过/事件推进，不是真正执行 33MHz 指令；而 `arm7ExecMs` 把 ARM7 在 `Halt` 循环内推进事件、运行 RunDueEvents 的时间也算进了活跃时间。ARM7 真正指令执行窗口很短，但 `Halt` 循环的宿主耗时被记到了 `arm7ExecMs`，所以它接近 ARM9 是**计量口径 + Halt 事件处理**共同造成的表象，而非 ARM7 跑了同等指令数。

### 2.2 热点 PC（CoreCLR + skip160，地图场景采样）

**ARM9 Top 5**（多数落在一个 ITCM 拷贝循环）：
| PC | 计数（sample） | 反查函数 | 行数/行为 |
|---|---|---|---|
| 0x01FF9800 | 7~14 | `FUN_01FF97FC`（`build/recompiled/ARM9/funcs_124.cs:6301`） | ~67 行，`add r12,r0,r2 / cmp r0,r12 / ldmltia r0!,{r2}`：**ITCM 中 word 拷贝循环** |
| 0x0201CE88 | 4~14 | `FUN_0201CE7C`（`funcs_21.cs:2240`） | ~134 行，保存 r3-r7/lr、寄存器/表操作 |
| 0x01FF97FC | 3~7 | 同上 `FUN_01FF97FC` | 拷贝循环入口/首块 |
| 0x0201CA40 | 3~7 | `FUN_0201CA40`（`funcs_21.cs:476`，已有 `Patches.FUN_0201CA40`） | 游戏逻辑函数，非简单循环 |
| 0x0201EC38 / 0x0201E51C | 3~7 | `FUN_0201EC38`/`FUN_0201E504`（`funcs_21.cs`） | 游戏逻辑 |

**ARM7 Top 5**：
| PC | 计数 | 反查函数 | 行数/行为 |
|---|---|---|---|
| 0x037FF1F4 / 0x037FF242 / 0x037FF2BC | 1~3 | `FUN_037FF214`（`ARM7/funcs_8.cs:2674`） | ~299 行，`cmp r0,r1` 开头的比较/循环函数 |
| 0x037FF716 / 0x037FF7B6 | 1~2 | `FUN_037FF6F4`（`ARM7/funcs_8.cs:5867`） | **1322 行超大函数**（疑似软数学/音频或解压循环） |
| 0x037FB2AA | 2~3 | `FUN_037F8258` 内的调用块（`funcs_0.cs:2385`） | 游戏逻辑调用点 |
| 0x037FE598 / 0x037FDC7C 等 | 1~2 | `FUN_037FE5xx` 等 | 音频/街区逻辑可能 |

- ARM9 最热的是 ITCM 拷贝循环（`FUN_01FF97FC`），与 `submitMs/cpu2d` 已由 CoreCLR 降到 1~2ms 不同，这段是**客体自己在跑的拷贝**；可考虑用 `NativeFastPatches` 思路替换为 C# 批量拷贝，但本轮未做（需精确还原寄存器/返回语义）。
- ARM7 的 `FUN_037FF6F4` 1322 行超大方法在 RyuJIT 下可能产生较大的优化/内联决策成本，但本轮未做方法拆分（不能动重编译生成物/补丁语义）。

### 2.3 `TieredCompilation=false` A/B（单点实验）

条件：CoreCLR + `--ei skip 160`，临时加 `<TieredCompilation>false</TieredCompilation>`，清 `src/android/{obj,bin}` 重建（117.1s），菜单/地图场景（polys=1）：

| 指标 | TieredCompilation 默认（开） | `TieredCompilation=false` |
|---|---|---|
| `gameFps` | 19.0~23.0 | **12.0~14.0** |
| `arm9ExecMs` | 12.2~13.5 | **24.2~26.9** |
| `arm7ExecMs` | 11.0~12.8 | **17.0~20.3** |
| `simSwitchMs` | 15.2~22.0 | 20.6~26.8 |

- 结论：**关闭分层编译严重退化**（所有方法首次 Tier-1 编译造成巨大编译成本/代码质量下降？实测很可能是启动后持续全量优化编译 + 大函数 MinOpts 行为变化），已回退，不做保留。
- 关于“大方法触发 RyuJIT 优化退化”：`FUN_037FF6F4`（1322 行）确实是超大方法，但无法通过关闭 Tiered 改善；后续可考虑仅对 ARM7 大函数强制 `[MethodImpl(NoOptimization)]` 或拆分（需改生成器，风险评估另做）。

## 3. 重场景 `--ei skip 160` 前后对比表

本轮**没有保留任何行为改动**（只有探针），因此“改造后”数据与 P2A2 基线相同；新探针的 7 文字层重场景窗口未再捕获到（15:53 采样是 polys 8~25 的地图/菜单，kinds 未打印），下表重场景列使用 P2A2 的 7 文字层数据，并明确标注新探针列为地图场景值：

| 指标 | P2A2 CoreCLR 重场景（基线） | P2C 后重场景（无行为改动） | P2C 新探针（地图/菜单，仅参考） |
|---|---|---|---|
| gameFps | 19.0~21.0 | 同左（未变） | 19.0~23.0 |
| frameMs | 47.6~52.6 | 同左 | 43.5~52.6 |
| arm9ExecMs | 13.8~15.4 | 同左 | 12.2~13.5 |
| arm7ExecMs | 12.7~13.3 | 同左 | 11.0~12.8 |
| simEventsNetMs | 4.2~4.7 | 同左 | 3.6~4.0 |
| simSwitchMs | 13.7~18.0 | 同左 | 15.2~22.0 |
| handoffs/frame | ≈1,942 | 同左 | 未重算（约 1,9xx） |
| submitMs | 1.3~1.8 | 同左 | 0.8~1.0 |
| arm9Syncs / arm7Syncs | 未测 | 未测（探针在 P2C） | 465~502 / 97~106 |

## 4. 任务2 / 任务3 执行情况

- 任务2（热点定点优化）：未提交任何改动。定位已完成（ARM9 ITCM 拷贝循环、ARM7 大函数），但替换/拆分重编译热点属于高风险改动，剩余时间不足以同时保证语义与真机回归，按“宁可不改”停手。
- 任务3（`simSwitchMs` 安全压低）：
  - **GameCard DMA 块级批量未实施**：P2-A 的逐字突发已证实会破坏时序；本轮未找到能安全区分 DSP 卡带 DMA 与 CPU 读的验证手段，未改 GameCard。
  - **Synchronize 仅在真实唤醒对端时交接未实施**：只做了探针，未改调度的 `Limit/HandOff` 规则。
  - 因此 `simSwitchMs` 仍 13.7~18ms（重场景）/15.2~22ms（地图），本轮无下降。

## 5. 默认全开模式（CoreCLR，7 文字层重场景）

P2A2 已有且本轮行为未变：
- `gameFps 18.9~23.5`，`gpuAvg 76.8~80.7`，`gpuP95 86.9~107.6`，`gpuFrames 9~12`，`cpu2d 23.5~49.8ms`，`submitMs 1.2~1.8`。
- 本轮最终安装的仍是 CoreCLR 默认（`TieredCompilation` 未关），AOT/Mono 配置均已回退。

## 6. 稳定性与结论

- 参数探针版本和 Tiered 临时版本都完成过启动/进游戏/采样，无崩溃；Tiered=false 版本性能退化已回退；最终重新构建并安装 CoreCLR 默认版（二次构建 244.6s，APK 116.5MB）。
- **2 分钟连续实玩验收未完成**（本轮仍时间不足），只验证了启动、菜单/地图/采样期间的稳定运行。
- **本轮没有性能提升**：探针解释了口径（`arm7ExecMs` 含 Halt 事件推进），排除了 `TieredCompilation=false`（大幅退化），但 ARM9 ITCM 拷贝热点与 `simSwitch` 的调度重写尚未落地。下一步应优先做 ARM9 `FUN_01FF97FC` 的 C# 批量拷贝补丁（先在桌面端验证语义），再按“只对 DMA 块批量”的保守方案处理 GameCard。
