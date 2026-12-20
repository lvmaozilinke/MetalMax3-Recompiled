# 性能优化计划（参考 ndsrecomp / DQ9Recompiled 的调度设计）

> 最后更新：2026-12-14（第 72 轮之后）。
> 参考对象：`mstan/ndsrecomp`（DQ9Recompiled 的上游框架）的 `runner/src/scheduler.h/.cpp`。
> 结论先行：**差距主要在"CPU 调度模型"，不在单条指令的微优化。**

## 1. 两套架构的对照（都有源码/实测依据）

| 维度 | 参考实现（ndsrecomp） | 本项目（NTRModern C#） |
| --- | --- | --- |
| CPU 交错方式 | **单线程协作式**：两个 CPU 在同一宿主线程上按切片轮转，`g_cpu` 在切片边界切换 | **双线程**：ARM9 / ARM7 各一个 OS 线程 |
| 切片粒度 | **64 周期**（`scheduler_profile` 注释："64-cycle interleave"） | `MaxLead = CyclesPerLine × SyncLeadLines`（当前 4 行 ≈ 1 千周期） |
| 切换代价 | 一次函数返回 + 状态交换（栈在边界处为空） | **信号量 release + wait**，真线程切换（`ResumeThreadAndWait`），并 `Interlocked` 计数 |
| 空闲处理 | **halt / DMA-stalled 快进**：`halted[]`、`halt_wake_pending[]`、`dma_stalled[]`、`arm7_wakes`，空闲 CPU 直接跳到下次唤醒 | `Halt()` 把周期推到下一事件后**仍然交接线程** |
| 每帧驱动 | `scheduler_run(arm9_cycle_budget)`：一次调用跑满一帧周期预算，ARM7 按 ~1:2 时钟比插在其中 | 由 `SystemClock.Synchronize` 在**每个基本块**里判断是否越过 `Limit`，越过就交接 |
| guest 线程 | 协作式，无 OS 线程 | **每个 guest 线程一个 OS 线程** + 交接 |
| 极限手段 | `offline_arm7*.cpp`：把 ARM7 的 VBlank/LED/卡带/音频服务**用宿主原生代码替换**，不再模拟 guest 代码 | 无 |
| 剖析 | 内建 `switch_ns` / `switches` / `crs_words` 等分桶，连切换开销都单独计量 | 有 `handoffs` 计数，无耗时归因 |

参考实现自己的注释也点明了切换开销值得单独测量——而我们这边恰恰是**最贵的那种切换**。

## 2. 本项目的实测现状（可复现）

```
--ei emubench 6   →  33.8M / 35.9M cycles/s（凉爽状态）
                     0.50~0.54× DS 实时速度
```

- 120fps 目标（预算 1×，每帧 1.12M 周期）需要 **134M cycles/s**，即核心**再快约 4 倍**；
- 已证伪：每指令的指令缓存模拟不是瓶颈（跳过它无差别）；
- 已证伪：绑大核反而更慢（13 个线程挤 4 核）；
- perf 行里 `handoffs` 单次会话 200 万+，代码注释也承认"每模拟秒约 1.6 万次交接……**这占据 Android 上的帧时间大头**"。

**测量注意**：设备长时间跑会降频，同一配置吞吐可从 33.8M 掉到 12–20M cycles/s。
所有 A/B **必须在凉爽状态、交替采样、用 `emubench` 而不是 fps** 来做。

## 3. 四阶段改造计划

### P1（首选）：把"双 OS 线程"改成"单线程协作式交错"

现状（`runtime/NTRModern/SystemClock.cs`）：

```csharp
ResumeThreadAndWait(processor, thread) {
    Interlocked.Increment(ref Video.SyncHandOffs);
    Current[(int)processor] = thread;
    thread.Running.Release();      // 唤醒对端
    current.Running.Wait();        // 自己睡下 ← 真线程切换
}
```

目标形态（照搬参考实现的思路）：

```
while (未到帧预算) {
    if (ARM9 未 halt) 跑 ARM9 直到 切片结束 或 到达事件 或 越过预算;
    if (ARM7 未 halt) 跑 ARM7 直到 切片结束 或 到达事件 或 越过预算;
}
```

关键改造点：
1. `SystemClock.Synchronize` 越界时，从"`HandOff` 到另一个线程"改成"**返回到调度循环**"
   （需要把 recompiled 代码的 yield 语义从"线程挂起"改为"返回一个续行点"）。
2. `HostThread` 与 `ThreadTerminated` 异常机制要保留语义但不再对应 OS 线程
   （guest 线程改为主机侧协程/队列）。
3. `Video.SyncLeadLines` 从"扫描行"改成"周期切片"（直接对齐参考实现的 64 周期，可按需放大）。

风险：这是动调度核心，影响面最大（所有 guest 线程、Halt、CatchUp、事件）。
缓解：保留双线程路径，用 `MM3_CPU_SCHED=threads|inline|auto` 切换，先做 A/B 再切换默认。

预期收益：去掉每模拟秒上万次信号量交接；参考实现能在手机上跑到满速，说明这条路是通的。

### P2：空闲/停滞快进（halt / DMA skip）

参考实现有 `halted[]`、`halt_wake_pending[]`、`dma_stalled[]`、`arm7_wakes`。
我们 `Halt()` 目前把周期推到下一事件后**仍然做一次线程交接**——即使在单线程模型里这也是纯浪费。

做法：单线程模型下，halted 的 CPU 直接把"下次可运行时刻"记下来，调度循环跳过它，
直到事件时间到达或唤醒条件满足。同时识别 **ARM7 的已知空转循环**（固件在 `IPCFIFOCNT`/`VCOUNT` 上的忙等），
把它直接推进到下一个事件。

预期：ARM7 目前有 8 个 host 线程，大半在空转；这一项收益可能很大。

### P3：ARM7 服务宿主原生化（长期）

参考实现的 `offline_arm7*.cpp`（VBlank 计数、LED、卡带 IPC、DirectPCM）说明：
成熟做法是**逐个子系统用宿主代码替换 guest 实现**，而不是追求把 guest 代码跑快。

对 MM3 的可行顺序：VBlank 计数 → 定时器 → 音频命令 → 卡带 IPC → 串口/SPI。
这一步也是"跨平台联机"要用的同一套基础设施（我们已经做了 WM 命令解码）。

### P4：渲染（等 P1–P3 之后再做）

当前 1x 的 DrawFrame 79–90ms，其中 55% 是逐像素 VRAM 取址。
但**在模拟核心只有 0.5× 实时速度时，把渲染做到 0ms 也只有 20–30fps**，所以渲染排最后。
届时的重点是把"每像素一次地址计算"改成**每行一次**（参考实现在 2D 引擎里按行推进、按 POWCNT1 路由）。

## 4. 验证方式

1. 主指标：`--ei emubench N` 的 **cycles/s**（与场景、帧 pacing 无关）；
2. 次指标：固定场景下的 `gameFps` / `presentFps`（`--ei skip` 分阶段关断定位）；
3. 正确性：`--ez wantest` 七项自检 + 进游戏跑 10 分钟不出错 + 存档可读；
4. 每个阶段都要保留**运行时开关**，便于回退与对照。

## 5. 现在就能做的第一步

先把 P2 的"**halt 时不交接**"与 P1 的"**切片粒度改成周期制**"落地（两者可以独立于线程模型先做一半），
用 `emubench` 在设备凉爽时验证；再决定是否整体改成单线程。

> 设备状态提醒：本轮末尾测得吞吐从 33.8M 掉到 12–20M cycles/s，说明机器已经热降频，
> 任何对比都要等它凉下来（或重启）再做，否则结论会被噪声带偏。


## 2.5 渲染侧的实测拆解（第 72 轮补测，1x）

用 `--ez skip` 位逐档关断（每档 8 秒，读 `gpuWaitMs`）：

| skip | 2D 扫描 | Blit | hooks | game | gpuWait | 解读 |
| --- | --- | --- | --- | --- | --- | --- |
| 15 | 关 | 关 | 关 | 12.6fps | **0.0ms** | 渲染确实全关 |
| 11 | 关 | 关 | **开** | 14.9fps | **0.0ms** | **hooks 免费** |
| 13 | 关 | **开** | 关 | 21.2fps | **24.2ms** | **Blit ≈ 24ms** |
| 14 | **开** | 关 | 关 | 14.9fps | **119.7ms** | **2D 扫描 ≈ 120ms** |
| 0 | 开 | 开 | 开 | 16.3fps | 171.8ms | 合计 ≈ 145ms |

另外两项排除：
- `presentCallMs`（`vkQueuePresentKHR` 本身）只有 **0.3~1.0ms** —— 不是合成器不收；
- 着色器各阶段 `st1..st4` 合计只有 ~5ms —— 不是 GPU 计算量，而是**指令膨胀**。

### 真正的病根（原开发者注释已写明）

`Shaders/Common.slang` 第 123–127 行：

> Adreno 6xx rejects the fully optimized (-O1) variants … **-O0 accepts them but disables inlining entirely,
> and the VRAM access chain (VRAMWord → 9x BankStart → BankWord → VideoMemoryWord → LineWord) then costs
> ~200 real function calls per pixel.** So the build selects a per-shader inlining level: the rasterizer can
> take the whole chain (level 3), **DrawFrame only the cheap leaves (level 1)**.

即：GPU 侧慢的不是算法复杂度，而是**每个像素 ~200 次未内联的函数调用**（Adreno 只接受 `-O0`）。
256×384 ≈ 98K 像素 × 200 次 ≈ 2000 万次调用/帧 —— 120ms 完全对得上。

### 因此渲染优化的正确做法

不是"少算几个像素"，而是**把调用链压平，让内联档 1 也能便宜**：

1. 每行预计算 9 个 bank 的 `start/size` 到小数组（`PrepareVram` 里已有 `g_vramCnt`，扩成一张表即可），
   让 `VRAMWord` 里只剩比较 + 一次 `BankWord`，去掉 `BankStart` 的映射运算；
2. 进一步做"每行 area→bank 列表 + 计数"，通常只有 1 个 bank 命中，循环可直接退出；
3. 目标是让 `VRAMWord` 成为 2 层调用，即使 `-O0` 也可接受。

预期：这一项如果能把 120ms 压到 10~20ms，配合模拟侧的单线程改造，1x 下才有机会冲高帧率。

> 补充：`--ei emubench` 与这组 `skip` 拆解都保留在代码里，作为后续对照基准。

### 2.6 VRAM 读与其余合成工作的比例（真机，只开 2D 扫描）

用运行期开关 `--ei debugflags 1`（让 `VRAMWord` 直接返回 0，保留其余全部 ALU）对照：

| debugFlags | game | present | frameMs | **gpuWait** |
| --- | --- | --- | --- | --- |
| 0（正常） | 16.1fps | 5.9fps | 62.2ms | **159.1ms** |
| 1（VRAM 读置零） | 21.3fps | 12.8fps | 46.9ms | **83.8ms** |

即 **VRAM 读 ≈ 75ms（47%）**，其余合成工作 ≈ 84ms（53%）。
注意"置零"只是去掉最后一次 `frame` 随机读，`BankStart` 的 9 路分支和 `BankWord` 的调用链仍在——所以那 84ms 里
也包含大量未内联调用。

### 2.7 结论：两条腿都要改，且都指向"减少未内联调用"

| 问题 | 现状 | 可做的改造 |
| --- | --- | --- |
| 每像素 ~200 次未内联调用 | `-O0` 下 `VRAMWord→9×BankStart→BankWord→VideoMemoryWord→LineWord` 全是真实调用 | ① 把 VRAM 取数**手工展开进像素循环**（减少调用层数）；② 或把每行 9 个 bank 的 `start/size` 放进 **groupshared** 表，`VRAMWord` 只做比较+一次 `BankWord` |
| VRAM 随机读 75ms | 每像素数次跨 bank 随机读，工作组内发散 | 按 **tile 行**批量取数（8 像素共用一个 word），让相邻线程读相邻地址 |

**优先做①/②**（它们同时改善那 84ms），再考虑 tile 批量取数。
验证方式很干净：`--ei skip 14 --ei debugflags 0` 下只读 `gpuWaitMs`，目标从 ~160ms 降到 20ms 以内。

> 提醒（已踩过的坑）:不要在 Slang 里用 `static` 数组做 bank 表——会落到 Private 存储并溢出寄存器，
> 之前的 `g_areaStarts[9]` 实验就是这样把收益抵消掉的。要用 `groupshared` + `GroupMemoryBarrier`。

## 2.8 实测收益：DrawFrame 内联档 1 → 2（真机，1x）

| 配置 | 只开 2D 扫描（skip=14）gpuWait | gameFps |
| --- | --- | --- |
| 档 1（原状，82,264 字节） | 119.7 ~ 159.1ms | 12.6 ~ 16.3 |
| **档 2（84,360 字节）** | **69.3 ~ 72.8ms** | **20.2 ~ 21.5** |
| 档 3（179,948 字节） | 驱动拒绝（`No spillable register?`） | — |

渲染全开时（skip=0）也同步改善：`gpuWait` 峰值从 134~172ms 降到 ~70~100ms，`gameFps` 从 13~16 升到 15~28。

**结论：档 2 是 Adreno 640 上的最优内联档**（档 3 寄存器不够）。

### 2.8.1 两个必须知道的操作坑（都已踩过）

1. **改 `.spv` 必须清缓存重建**：`NDSRenderer.csproj` 的 `CompileShaders` 增量检查只看 `*.slang` 与 csproj，
   替换 `Shaders/*.spv` **不会**触发重新内嵌，`-SkipRecompile` 更会直接复用旧 DLL。
   正确做法：删掉 `runtime/NDSRenderer/{obj,bin}` 与 `src/android/{obj,bin}` 再 `build-android.ps1`（不带 `-SkipRecompile`）。
   症状：日志里 `pipeline FAILED ... No spillable register?`，即使换回了正确的 .spv 也一样——那是旧 DLL 在作祟。
2. **完整重建会把 `dist\data\mm3.nds` 覆盖成 `rom\` 里的那个 ROM**，而编译好的代码对应的是 `SHA1=BAC7455B…`；
   换错了 ROM 后 `build.ps1` 仍会打印 "Recompiled C# sources already exist"，但 App 会拒绝导入。
   症状：`perf: gameFps=0.0 arm9=0x00000000 target=(none)` 一直不起游戏。
   恢复：把 `BAC7455B…` 的 ROM 拷回 `dist\data\mm3.nds`，再用 `-SkipRecompile -EmbedRom` 重建。

## 2.9 手工展平 `BankStart`：没有额外收益（负结果，第 72 轮）

把 `BankStart` 的 11 路分支直接写进 `VRAMWord` 的循环（源码里 `#if MM3_FLAT_VRAM`，默认关），
编译成 85,240 字节并在真机测试（skip=14 只开 2D 扫描）：

| 版本 | gpuWait | gameFps |
| --- | --- | --- |
| 档 2（不展平） | 69.3 ~ 72.8ms | 20.2 ~ 21.5 |
| 档 2 + 展平 | 69.6 ~ 79.3ms | 20.8 ~ 26.8 |

**没有差别**——说明在档 2 下（`VRAMCNT`/`LineWord`/`VideoMemoryWord`/`BankWord` 都已内联），
`BankStart` 那 9 次调用的开销已经不是瓶颈；剩下的 ~70ms 是**存储读写本身**。

### 2.9.1 下一步：减少 VRAM 访问的"次数"，而不是每次都变便宜

观察 `Frame.slang` 的 BG 取数（第 143 行起）：

```c
entry = VRAM16(line, area, screenBase + ...(((y >> 3) & 31) * 32 + ((x >> 3) & 31)) * 2);
```

**每个像素都读一次所属 8×8 图块的 map entry**，而同一个图块里的 8×8 = 64 个像素读的是**同一个值**。
着色器已经是 `[numthreads(8, 8, 1)]`，一个工作组正好覆盖一个图块 —— 因此可以把 map entry
放进 `groupshared`，每个工作组只读一次，理论上前者能减 64 倍的重复读。

同类冗余还有：
- 4bpp 图块里 8 个相邻像素共用同一个 word（每像素各读一次）；
- 调色板颜色对同一 tile 内的像素重复率也很高。

这是接下来最值得做的一项：**用 groupshared 做"每工作组/每图块一次"的 VRAM 缓存**，
预期能把剩下那 70ms 再砍一半以上。验证方式不变：`--ei skip 14` 只看 `gpuWaitMs`。