# Android P2-A 第二阶段专项结果（ANDROID_P2A_RESULT）

> 真机：小米平板 5（SD860 / Adreno 640 / Android 13），adb `192.168.1.8:43117`
> 时间：2026-12-15 14:56~15:10。基线：`ANDROID_P1_RESULT.md`（commit `af52233`）。
> 约束：本轮未修改任何 `.slang`/`.spv` 与 `CpuScanline.cs`。

## 1. Commit 列表

| Commit | 改法 | 文件 |
|---|---|---|
| `bfb220b` | 新增 `simHandoffMs` / `simEventsMs` / `simCaptureMs` / `simExecMs` 探针；HandOff 拆 `Halt(A)/Halt(B)` | `runtime/NTRModern/SystemClock.cs`、`Video.cs`、`HostTuning.cs`、`src/android/AndroidHost.cs` |

本轮除此之外**没有保留任何调度改动**：GameCard 突发读改造因破坏游戏已回退；`SyncLeadLines` 4/16/64 对比无稳定收益，未修改默认值。

## 2. 任务1 基线拆账（`--ei skip 160`，10 秒稳态）

采样时游戏处于菜单（`kindsB=1/0/0/0`，polys=1；**不是** 7 文字层重场景，重场景基线见 P1 的 15.6~20.9fps）。实测 perf（节选）：

```
15:04:33 perf: gameFps=16.9 frameMs=59.1 submitMs=5.0 simHandoffMs=76.6 simEventsMs=15.5 simCaptureMs=3.8 simExecMs=0.0 frames=452 handoffs=751449
15:04:34 perf: gameFps=24.0 frameMs=41.6 submitMs=4.0 simHandoffMs=51.4 simEventsMs=11.3 simCaptureMs=2.6 simExecMs=0.0 frames=479 handoffs=762554
15:04:35 perf: gameFps=23.0 frameMs=43.5 submitMs=4.1 simHandoffMs=54.2 simEventsMs=11.9 simCaptureMs=2.9 simExecMs=0.0 frames=502 handoffs=772000
15:04:36 perf: gameFps=24.0 frameMs=41.7 submitMs=5.0 simHandoffMs=48.8 simEventsMs=13.4 simCaptureMs=3.4 simExecMs=0.0 frames=526 handoffs=781627
```

| 分项 | 实测 |
|---|---|
| `frameMs` | 41.6~59.1ms |
| `submitMs` | 4.0~5.0ms |
| `simHandoffMs` | **48.8~76.6ms**（两 CPU 线程累计阻塞等待，会超过 frameMs，不能直接与 frameMs 相减） |
| `simEventsMs` | 11.3~15.5ms |
| `simCaptureMs` | 2.6~3.8ms |
| `simExecMs` | 0.0（因为 handoff 双线程累计值已超过 frameMs，公式饱和） |

- **结论**：排第一的是 HandOff 等待（双线程累计 ~50~77ms/帧），其次是 RunDueEvents（11~15ms/帧）、CaptureMemory（2.6~3.8ms/帧）；`simExecMs` 公式需要改为按单线程计时/去重，当前只能说明“几乎全部时间都压在交接与事件上”，不能作为精确余量。
- **Halt 拆分**：`Halt(B)`（ARM7）2500~4000 次/秒，`Halt(A)`（ARM9）825~1265 次/秒；Top5 中始终 `Halt(B) > Halt(A) > HBlank(A)/HBlank(B)/StartLine`；Halt(B) 约占 Halt 总数 73~76%。
- 触发来源 Top3（事件名，来自 `handoff-causes`）：`Video.HBlank(A)`、`Video.HBlank(B)`、`Video.StartLine`（GameCard/Geometry 视场景插空）。未采集到 PC 地址（本探针只按事件归类）。

## 3. 任务2：尝试与结论（未达成目标）

1. **GameCard 突发读（失败，已回退）**
   - 方案：首个字仍按原时序 `WordReady` 事件，之后 `ReadData` 直接把下一 word 填好置 ready，不再每 4 字节 `ScheduleAt` 一个事件。
   - 结果：进游戏即报
     `GAME ERROR: System.NotSupportedException: The ARM9 accessed 0xE1A08644, which isn't supported.`
     随后 `mm3-present` 因 `FORTIFY: pthread_mutex_lock called on a destroyed mutex` 触发 SIGABRT。说明游戏/库对字就绪时序或 DMA 单字回调有依赖，不能简单取消逐字事件。
   - 已 `git checkout -- runtime/NTRModern/GameCard.cs` 回退；未提交。
2. **SyncLeadLines 快速 A/B（无稳定收益，未改默认）**
   - `--ei skip 160`，`--ei synclead` 4 / 16 / 64（各 5 秒）：
     - lead=4: `gameFps = 21.6/21.9/21.1/20.8/19.2`
     - lead=16: `25.4/21.2/21.9/22.1`
     - lead=64: `21.9/21.8/20.6/20.1/20.0`
   - 16 仅略高且可能是场景/热噪声，未改默认值（保持 4）；不能作为收益声明。
3. **Video 每扫描线交接 / Synchronize 让权**：本轮未找到既能保持事件时序、又不破坏 Halt 语义的安全改法；`RunDueEvents` 后继续留在当前核的逻辑 P1 已部分具备，重场景每帧仍约 2,291 次 handoff（P1 数据），本轮未再降低。
4. **验收结果**：目标 `handoffs/frame 2,291 → <300`、`gameFps 45~60` **均未达成**。当前纯模拟仍约 **17~24fps（菜单）**、重场景 skip160 参考值 **15.6~20.9fps**（P1）。

## 4. 任务3（按拆账结果）

- `simCaptureMs` 2.6~3.8ms（<10ms），未做 CaptureMemory 优化；`simEventsMs` 11~15ms 较高，但 `simExecMs` 当前不可用，无法判断是否还存在 >10ms 的其他纯模拟耗时段。**未改 `CaptureMemory`**。

## 5. 默认全开模式数据（本轮最终构建，未加 skip）

本轮最终构建只多探针、行为与 P1 相同。菜单采样（`skip=0`）：
- `gameFps` 22.8~24.3；`submitMs` 4.8~5.3ms；`gpuAvg/gpuP95` 51.0~54.6 / 66.8~90.0ms；`handoffs/frame` ≈403（P1 已测）；`sim*` 见 §2 同构建。
- 重场景默认（7 文字层）本轮未重新进入采样；P1 数据：`gameFps 11.9~12.5`、`submitMs 9.2~10.2ms`、`gpuAvg/gpuP95 85.3~94.4/88.7~132.2ms`、`handoffs/frame ≈2,471`。

## 6. 稳定性验证

- GameCard 突发读版本在启动后崩溃，已回退；回退后重新安装、拉起游戏、进入菜单并运行 skip160/默认模式采样，**未再出现崩溃**。
- **要求中的“实玩 2 分钟（战斗/切场景/读卡/音频/存档）”未完整执行**：本轮未完成有效调度优化，时间消耗在两次探针编译与失败实验回退上；只做了启动/菜单运行验证，不能声称通过 2 分钟稳定性验收。

## 7. 结论与下一步

- 本轮**没有取得吞吐突破**：探针到位，明确 `simHandoff`+`simEvents` 是主成本，但 GameCard 突发读与 SyncLead 调整均不可用/无稳定收益。
- 下一步建议：
  1. 修正 `simExecMs` 计量（只用当前运行线程的 wall-clock 差值或按 `Synchronize` 调用次数计），把 `simHandoffMs` 区分“释放/等待”双线程。
  2. GameCard 改为“仅对 DMA 大块传输按 0x200 块一次事件、CPU 逐字读保留原时序”，避免破坏时序依赖。
  3. 针对 Video HBlank/StartLine 每行交接，重构 `Synchronize` 的 `NextEvent`/`Limit` 更新顺序（事件执行后直接更新对端 `NextEvent`，仅在会改变对端 `IE&IF` 时才让权），并做逐事件 IRQ 置位检查。
