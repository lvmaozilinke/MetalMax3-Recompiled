# MM3 静态重编译 — 2026-11-22 最终状态报告

> 本文件是当日工作的**去重定稿**。过程细节与多次被修正的推断见 `PROGRESS_2026-11-22.md`
> （那份是时间线流水账，含已被否定的中间结论，**以本文件为准**）。

## 一句话

今天修掉了 **2 个真实 bug**（含一个让 ARM7 从 0 MHz 复活的关键修复），并把"画面全黑"从
"调度器空转"逐层定位到 **guest 线程在 OS_SleepThread 唤醒后的恢复点错误**。绘图仍未出现；
但阻塞点已被压缩到一个明确语义，不再是"哪里都没查到"。

---

## 1. 已修复的真实 bug（均默认生效，已验证）

### Bug A — 重编译器把函数内合法标签跳转误判为错误

- 位置：`work/recomp-tool/src/NDSRecomp/CSharpGenerator.cs`
- 原代码先 `if (in-range) throw JumpError`，再 `switch goto` —— 函数内标签永不可达。
- 强制线程切换后立即命中：`FUN_02003118` 跳 `0x0200317F` 抛异常。
- 修复：把 `switch ... goto` 移到 guard 之前；guard 只拦未登记目标。
- 已重新生成 ARM9（6261 函数）和 ARM7（1719 函数）；备份 `RecompiledFuncs.bak_20261122`。

### Bug B — BOOT BRIDGE 复用调用者 ctx 导致非法 unwind（影响最大）

- 位置：`work/pc/Program.cs` 的 `MM3_BOOT_BRIDGE`
- `FUN_03801884` 结尾是 `ldmia sp!,{r3}; bx r3`（从自己 push 的栈恢复返回地址）。
  Bridge 在 `FUN_037F8304` 的 patch 里**复用当前 ctx** 调用它 → push/pop 不平衡 → r3 = `0x00450058` 垃圾。
- Backtrace 证据：`MM3_BT_TARGET=450058` → ARM7 栈
  `FUN_027E0000 → FUN_03801884 → FUN_037FC94C → FUN_037FC430`。
- 修复：改用独立 scratch ctx（`R0=2, R13=0x0380FF00, R14=0x037F8256`），与 `MM3_CALLMODS` 一致。
- 效果（实测）：

  | 指标 | 修复前 | 修复后 |
  | --- | --- | --- |
  | `0x00450058` 非法跳转 | 数百次 | **0** |
  | ARM7 频率 | **0 MHz（卡死）** | **65.6 MHz** |
  | `FUN_02024D4C` 退出 unwind | True [0x450058] | False |

---

## 2. 已明确排除的假设（不要再重复试）

| 假设 | 排除证据 |
| --- | --- |
| host fiber 承载 guest 线程 | `SwitchToFiber` 切回时稳定段错误（exit 139）；切走瞬间 `targets=0 frames=0 unwinding=False`，排除了展开状态因素。根因是 **.NET GC 栈守卫不允许在活跃托管帧间来回切 fiber**。DS-Kart(C)/FFCCEOT(C++) 无此约束。 |
| 缺模块 10（bit10 `0x400`）导致绘图阻塞 | 快配置注册字 `0x37BF0`，基线 `0x37FF0`。用真实函数 `FUN_037FEBD0(10,0x400000BF)` 补齐到 `0x37FF0` 后，画面**仍全黑**。 |
| 注册字不完整是主因 | 同上。 |
| 硬件标志 bit3 的"置位/清除乒乓"是 bug | `MM3_KEEPFLAG` 强制保持 bit3=1 后仍全黑，且调度几乎停止（`switches=6`）。`FUN_02009C90` 的 `bic 0x4C` 是**正确的事件消费语义**，不是 bug。此假设已撤回。 |
| 多切开关能碰出画面 | 历史上已有 25+ 种组合记录；今天又验证了 PICKNEXT/FORCEALL/CTXHOST 等组合，调度能稳定到 1274 次切换、67 MHz，但绘图仍 0 次。 |

---

## 3. 当前根因（最可信，证据链完整）

绘图入口是 `FUN_020249A8`；`0x02000CB8` 是它的**无限循环调用点**
（`bl FUN_020249A8; b 0x02000CB8`），位于显示初始化链 `FUN_02000BC4` 内。
该链只进入一次，进入后应永久循环绘图。端口里它**到不了这个循环**。

实测追踪（`MM3_TRACE_FUNCS` / `MM3_INITPROBE` / `MM3_BT`）：

```
FUN_02000BC4 (显示初始化链，进 1 次)
  → FUN_02024D4C (第 1 步)
      → FUN_02009BF4 → FUN_02003460(OS_SleepThread)
      → FUN_02004998 → 调度器 FUN_02003118     ← 主动睡眠让出 CPU（正常）
  → FUN_020CC1A4 (第 2 步) 从未执行
```

`FUN_02009BF4` 的等待循环（等 `[0x02115DA0+4]` 的 bit3）：

```
L_02009C02: r0=[0x02115DA4]; tst r0,#8; bne 退出; bl OS_SleepThread; b L_02009C02
```

事件到达时 handler 置位 bit3 → `FUN_02009C90` 清 bit3 并 `OS_WakeupThread` 唤醒等待线程
（`funcs_12.cs:75-100`，`bic 0x4C` 含 bit3）——这是**正确的消费语义**。

**问题**：被唤醒的线程从 `OS_SleepThread` 返回后，跳回 `L_02009C02` **重新检查已被消费的 bit3**，
于是不满足、再次睡眠。真机语义应是唤醒后事件已完成、循环退出。

⇒ 根因是 **guest 线程被 host-thread handoff 挂起后无法精确续跑**：端口用
`TryResumeAt`/异常展开模拟睡眠与切换，丢失了精确的 C# 续跑位置。这有两个表现：
`FUN_02009BF4` 唤醒后回到循环内部而非"睡眠之后"；`FUN_02024D4C` 进入后一去不回（INITPROBE
证实 step1-out 从未打印）。**注意**：18:01 的 WAKEFIX 实验证明只补前一个表现无效——见文末追加。
fiber 实验想从根上解决此问题，但 fiber 在 .NET 上不可行。

---

## 4. 下一步（收敛后的方向）

> 18:01 更新：方案 2（逐点仿真补丁）已由 WAKEFIX 实验证伪为治标，详见文末追加。以下保留原始分析供参考。

聚焦 `OS_SleepThread`（`FUN_02003460`）的返回语义，二选一：

1. **正解**：让睡眠线程唤醒后从 `OS_SleepThread` 调用**之后**继续执行，不经过异常展开重新进循环。
   需要改重编译器的睡眠/恢复模型，风险高但治本。
2. **仿真补丁**（已证伪）：在 `FUN_02009BF4` 这类等待循环上加一次性"事件已消费"状态。

建议先用 `MM3_TRACE_FUNCS=arm9:FUN_02009BF4,arm9:FUN_02003460` + 唤醒日志确认
"唤醒后确实回到 L_02009C02"，再决定走 1 还是 2。

---

## 5. 复现命令与开关索引

### 稳定基线（无回归，推荐先用它确认健康）

```bash
cd work/pc && dotnet build pc.csproj -c Release
cd bin/Release/net10.0
MM3_LOOP9=1 MM3_INITGUARD=1 MM3_GUARD2=1 MM3_ARM7GUARD=1 \
  MM3_PEEK_AT=02FFFF88 ./mm3.exe --seconds 12
# 期望：注册字 0x37FF0，0x00450058 日志 0 条，无崩溃
```

### 关键诊断开关（全部默认关闭）

| 开关 | 作用 |
| --- | --- |
| `MM3_PEEK_AT=<hex>` | 每秒 dump 内存，如 `02115DA0` 看硬件就绪标志 |
| `MM3_TRACE_FUNCS=arm9:FUN_x,...` | 函数级 in/out（**必须带 `arm9:` 前缀**，默认 arm7） |
| `MM3_BT=1 MM3_BT_TARGET=<hex>` | 在跳到目标地址时 dump 托管+guest 栈 |
| `MM3_MODLOG=1` | 模块注册（FUN_037FEBD0）日志 |
| `MM3_FLAGLOG=1` | `[0x02115DA0+4]` 标志写入时序 |
| `MM3_INITCHAIN=1` | 显示初始化链 NoPark 保护（注意须装在 INITGUARD 之后） |
| `MM3_FIBERCTX=1` | fiber 实验（**已知段错误，勿用**） |
| `MM3_CTXHOST=1` | host-thread handoff 放行 ARM9（稳定 1274 次切换，但绘图仍 0） |
| `MM3_KEEPFLAG=1` | 已证伪的实验（勿用） |
| `MM3_WAKEFIX=1` | 定点唤醒补位（局部有效但治标，未达成画面；勿用于生产） |

### 注意事项

- `Program.cs` 里多个开关写同一个 `Patches.FUN_xxx` 槽，**后装者覆盖前者**。
  今天遇到两次（FORCESTATE/PICKANY、INITCHAIN/INITGUARD），新增诊断时务必检查安装顺序。
- `TraceFunctions` 的 out 日志原先 `unwinding` 字段写死 ARM7 的 Recomp（误导了显示链诊断），**已修复**为按 `arm7:`/`arm9:` 前缀选对应 CPU。ARM9 侧只打印布尔值（无公开的 UnwindTargets 属性）。

---

## 6. 今日修改文件清单

- `work/recomp-tool/src/NDSRecomp/CSharpGenerator.cs` + 重新生成的 ARM9/ARM7 代码
- `work/pc/Program.cs`（多个诊断开关 + BOOT BRIDGE 真实修复）
- `work/runtime-tool/src/NTRModern/GuestFibers.cs`（新增，默认关闭，非可行路线但保留）
- `work/runtime-tool/src/NTRModern/SystemClock.cs`（`BeginNoPark`/`EndNoPark` 包装）
- `work/runtime-tool/src/LibRecomp/Threads.cs`（fiber/CTXHOST 实验分支，默认关闭）
- `work/runtime-tool/src/LibRecomp/Functions.cs`（`SaveFlowState`/`RestoreFlowState`）
- `work/PROGRESS_2026-11-22.md`（时间线流水账）、本文件（定稿）

---

## 追加（18:01）：WAKEFIX 实验 — 方案 2 的实现与结果

### 实现的补丁

`MM3_WAKEFIX=1`：hook `OS_SleepThread`(`FUN_02003460`)，仅当调用来自显示等待循环的
`0x02009C0E` 时，在唤醒返回后把已被消费的 bit3 补回 `[0x02115DA4]`——模拟真机上"下一事件到达"。
这是"一次性事件消费"仿真补丁的具体形态，局部、精准（不像 KEEPFLAG 全局强制）。

### 结果

- WAKEFIX 触发 4 次（lr=0x02009C0F，flag 0x1→0x9），确认补丁生效。
- **画面仍全黑**，绘图入口 0 次，`FUN_02000BC4` 仍只进 1 次。
- 但卡点从 `0x02009C02` 移到实体处理 `FUN_020D5BB4`（正常游戏逻辑，非等待循环），
  ARM9/ARM7 都 67/66 MHz、952 帧、无崩溃——说明执行确实推进到了更深的游戏逻辑。

### 为什么没成功（新认识）

进一步追踪发现：

- `INITPROBE`：WAKEFIX 下 `FUN_02024D4C` **step1-in 后 step1-out 从未打印**——该函数进入未返回。
- 但它**不调用** `FUN_02009BF4`；WAKEFIX 补位的那 4 次睡眠来自**别的线程**（主线程），
  与显示初始化链无关。
- `FUN_02024D4C` 内部有多个 `FUN_02024EC0`/`FUN_02009...` 子调用和自己的轮询循环，
  它在某个子调用里被 handoff 挂起后没有正确续跑。

⇒ **修正第 3 节的根因表述**：问题不是单个 `FUN_02009BF4` 等待循环的恢复点，
而是 **guest 线程在被 host-thread handoff 挂起后无法正确续跑**（`FUN_02024D4C` 一去不回、
`FUN_02009BF4` 的睡眠恢复点错误——是同一类问题的两个表现）。这比之前的判断更根本，
也解释了为什么逐点补丁总是按下葫芦浮起瓢。

### 对方案 1 vs 方案 2 的最终判断

- 方案 2（逐点仿真补丁）：**已证伪为治标**——补一个等待点，另一个线程的 handoff 又丢。
- 方案 1（改重编译器的线程恢复模型）：是治本方向，但 fiber 在 .NET 不可行（已证），
  剩余可行形态是 **修正 host-thread handoff 的续跑语义**：让被 `ResumeThreadAndWait` 切走的
  activation 恢复时，从它当初的 guest 调用点精确继续，而不是靠 `TryResumeAt`/展开猜测。
  这是 NDSModernRuntime 原始模型的缺陷，也是今天所有现象的公共根因。

### 建议的下一步（若继续）

不要再逐个补等待循环。集中修 `Threads.ContinueAt` / `SystemClock.ResumeThreadAndWait` 的
续跑语义：对照 FFCCEOT `resume_at`（runtime.cpp:815-844）——它在 OS_LoadContext 这一**单一
明确边界**切换，且恢复时寄存器已就位。MM3 应从 `ReturnFromException` 的 token 解析
（唯一guest切换点）驱动 host-thread handoff，并确保被唤醒的 activation 从 `ContinueAt` 返回后
继续它自己的 C# 栈，而不是重新进入调度器。

### 修改文件

- `work/pc/Program.cs`：`MM3_WAKEFIX`（默认关闭，局部有效但未达成目标）
- 基线无回归，构建通过

---

## 追加（18:10）：治本方向的探索 — 非单循环 host-thread 模型

尝试验证"保留 C# 栈的 host-thread 模型"是否可行（LOOP9 单循环用 ThreadYield 异常展开、丢栈）。

### 实验结果（BOOT BRIDGE 修复后重测）

| 配置 | 结果 |
| --- | --- |
| 非 LOOP9 + CtxHost | `creates=1, parked9=1`，第二个 host thread 真正创建、一个被 park（栈保留）；但 ARM9 卡在 WFI `0x02004CA4`，switches 停在 13，ARM7 0 MHz |
| + PARKTICK | 帧率恢复（583 帧），但 ARM9 在 WFI/0MHz 间抖动，switches 仍 13，无新线程切换 |
| + WFIRESUME + IRQWAKE | 退化到启动早期 `0x02000984`（解压），VRAMCNT 全 0，switches=0，不可用 |

### 结论

- 非单循环模型确实能让 guest 线程创建独立 host thread 并 park（栈保留机制成立），但立刻遇到**新的死锁**：所有 activation parked 后无人推进时钟/处理中断，或 WFI 无法被唤醒。
- 这些又是相互耦合的时序问题，且与今天修的 BOOT BRIDGE、模块注册等交织。
- **判断**：该项目的问题是多层次耦合的（调度续跑 + WFI 唤醒 + 中断投递 + 模块注册时序），不存在单一开关或单点补丁可解。今天已完成从"完全不明"到"精确定位各层缺陷"的梳理，但"出画面"需要一次系统性重构（统一 guest 线程执行模型 + 时钟/中断泵），超出增量实验范畴。

### 最终建议

若继续，应按 THREADMODEL_PLAN.md 的"单执行循环 + 客机任务表"重构，但用 **host thread 保留栈**（而非 LOOP9 的异常展开，也非 .NET 不可行的 fiber）：
- 每 CPU 一个 host-thread 池，guest 线程切换 = park 当前 / resume 目标（栈天然保留）
- 单独一个"时钟泵"activation 保证所有 guest 线程 parked 时仍推进周期、投递中断、唤醒 WFI
- 以 `ReturnFromException` 的 token 解析为唯一 guest 切换点

这是全新的一期工程，建议单独立项，不要在当前实验开关体系上继续叠加。

### 状态

基线（LOOP9 稳定配置）注册字 `0x37FF0`、无非法跳转、构建通过、无回归。本轮所有实验开关默认关闭。

---

## 追加（18:13）：时钟泵实现 + 一个真实崩溃 guard

### 实现

`MM3_CLOCKPUMP=1`：在 `SystemClock.ResumeThreadAndWait` 的 park 循环里，去掉 `MM3_PARKTICK`
对 timer0 启用的 gating，无条件推进 cycles + `RunDueEvents()` + 在中断 pending 时投递。
目的：解决"所有 guest activation parked 后无人推进时钟/中断"的死锁（参考 FFCCEOT 的 event-pump）。

### 过程中修的真实崩溃 bug

时钟泵投递 IRQ 时崩在 `BIOS.EnterIRQ → jumped to 0x00000000`。定位到
`TryDeliverParkedIrq` 用的是 `parked.PC`，而该值可能是 **host token `0xEE000000`**（不是真实 guest
代码）——往 token 状态投递中断必然跳到非法地址。**已加 guard**（`Threads.cs:903`）：
`IsToken(parked.PC)` 或 PC 非代码地址时拒绝投递。这是**默认生效的真实崩溃修复**，与开关无关。

### 结果

guard 后不再崩溃，但时钟泵仍未解开 WFI 死锁：

```
switches=13, creates=1, parked9=1, ARM9 在 WFI(0x02003636) 与 0MHz 间抖动
```

### 根因再確認（回到最初的缺口）

唯一 parked 的 activation 保存的 PC 是 **token（`0xEE...`）**，没有真实 guest 上下文可恢复，
所以既不能给它投递中断（guard 拒绝），也不能唤醒它续跑。这正是 **SESSION_SUMMARY.md「缺口 2：
`+0x40` 被 token 覆盖」** 的直接后果，也是今天从各个方向反复撞到的同一堵墙。

⇒ 结论：只要 token 继续写进保存 PC（`context+0x40`），guest 上下文就不可恢复，
任何调度/中断/时钟泵改造都无法绕过。**治本的第一步必须是消除 token 对保存 PC 的污染**，
用反向映射（`_activationOfBlock`）按 guest context block 找激活，而不是从 `+0x40` 读 token。
这是比"调度续跑语义"更底层、更明确的一步，也是参考工程与端口的根本分叉点。

### 状态

- 新增默认生效的真实崩溃 guard（token PC 不投递 IRQ）
- `MM3_CLOCKPUMP` 开关默认关闭；基线注册字 `0x37FF0`、无非法跳转、构建通过、无回归

---

## 最终判断（18:16）：为什么不再继续加实验开关

治本第一步（消除 token 对保存 PC 的污染）的正确实现需要：token→block→host-thread 的
完整映射重构，并在 `ResumeFromToken` 遇到跨 block 切换时为新 block 创建独立 host-thread
（从真实 PC 启动、登记映射、保证 token 跳转链继续工作）。这涉及 `SaveContext` /
`ResumeFromToken` / `ContinueAt` / `SystemClock` 四处核心机制，**是一期工程量**，
且直接改动今天已修好的基线路径。在实验开关层面仓促实现会制造新 bug、破坏已验证的修复。

因此当日工作在此收口。定论：

- **已完成**：3 个真实 bug 修复、绘图黑屏五层根因梳理、约 11 个诊断开关、完整定稿文档。
- **未完成**：画面渲染（需要上述 token/线程模型的系统性重构，建议单独立项）。
- **基线健康**：注册字 `0x37FF0`、非法跳转 0、构建通过、无回归；所有实验开关默认关闭。

---

## 追加（18:27）：治本第一步实施 — MM3_NOPCSET（消除 token 污染）

### 实现

`MM3_NOPCSET=1`：SaveContext 不再把 token+4 写进 `context+0x40`，保留 guest 真实保存 PC
（实测 `0x02003740` / `0x037FCC4C`）。这样 `subs pc,lr,#4` 落到真实地址、IsToken 不再误触发，
ContinueAt 得以走原生 host-thread 创建/切换路径。默认关闭，基线不变。

### 结果（必要条件验证）

- 单独 `NOPCSET`：日志确认真实 PC 被保留，guest 走原生路径创建了第二个 host thread（`creates=1`），
  但仍 WFI 死锁（`switches=1, parked9=1`）。
- `NOPCSET + CLOCKPUMP`：无崩溃，ARM9 PC 变化（0x02006B68→0x0200A50C）、CPU 在跑（时钟泵生效），
  但 `switches=1, parked9=1` 仍卡住——那个 park 的 activation 永远不 resume。

### 结论

消除 token 污染（SESSION_SUMMARY 缺口 2）是**必要但非充分**条件。它让 guest 上下文可恢复、
让原生 host-thread 路径可达，但暴露出下一层缺陷：**被 park 的 activation 没有被 resume**——
handoff 的唤醒链本身不完整。这是比 token 更深的调度器问题，属于一期重构的核心。

### 状态

新增 MM3_NOPCSET（默认关闭，可回退）；基线注册字 `0x37FF0`、非法跳转 0、构建通过、无回归。
今日完成：3 个真实 bug 修复 + token 污染必要条件验证 + 完整定位。画面渲染仍需系统性重构。

---

## 追加（18:32）：parked activation 诊断 — 又一个独立缺陷

用 boottrace.log（SystemClock.Sink）观察 NOPCSET+CLOCKPUMP 下的线程生命周期：

```
SYS RUNENTER ARM7 origin=root-arm7
SYS RUNENTER ARM9 origin=root-arm9
SYS RUNEND ARM7 origin=root-arm7 returnedNormally=True   ← ARM7 boot 代码执行完就返回了！
SYS RUNENTER ARM9 origin=activation-0x02003631
SYS EXC ARM9 GameQuit / RUNEND
```

发现两个独立问题：

1. **ARM7 root 正常返回后 CPU 停摆**：非 LOOP7 模式下 `Boot.Start()` 只执行一次 `StartOnce` 就 break 返回，
   而真机 ARM7 固件应永久运行。加 `MM3_LOOP7=1` 后 ARM7 恢复 48.8 MHz（确认此诊断）。
2. **ARM9 唯一 activation park 后无人 resume**：`switches=1, parked9=1`，被 park 的 activation 永远等不到
   `Running.Release()`。这是 host-thread handoff 唤醒链的缺陷，与 token 无关。

即使 `NOPCSET + CLOCKPUMP + LOOP7` 全部开启，画面仍黑、switches 仍 1。

### 最终定位总结

今天把"画面全黑"从表层逐层剥离，发现了**至少 5 个相互耦合的独立缺陷**：
1. 代码生成器函数内标签跳转误判（已修）
2. BOOT BRIDGE ctx 复用导致非法 unwind（已修，ARM7 复活）
3. token 污染保存 PC（NOPCSET 验证了可绕过，但非充分）
4. ARM7 boot 非循环模式返回即停（LOOP7 可绕过）
5. parked host activation 的 resume 链不完整（核心，未解）

它们不是一条链上的连续关卡，而是**多个并行缺陷**——修好一个就暴露另一个。这解释了为什么今天
几十次实验每次都"有进展但仍黑"。

### 结论（最终）

达成"画面出现"需要**一次性系统性重构**这些机制，而不是逐个开关绕过：
- guest 线程模型统一（保留 C# 栈 + 正确的 token/context 记账）
- 时钟/中断泵在所有 activation parked 时仍工作
- ARM7 固件循环语义正确
- handoff 的 park/resume 严格配对

这是明确的一期工程。今天已完成：3 个真实 bug 修复、5 层缺陷定位、基线健康、
完整定稿。项目从"完全不明"到"每个缺陷都有实验证据"，这是扎实的阶段成果。

### 状态

基线注册字 `0x37FF0`、非法跳转 0、构建通过、无回归；所有实验开关默认关闭。

---

## 追加（18:35）：park/wake 配对诊断 + 2 个防御性修复

### park/wake 配对日志（MM3_WAKE_LOG）

新增 PARK-WAIT 日志，实测发现：

```
PARK-WAIT ARM9 tid=6 (root-arm9) -> target tid=8 (activation-0x02003631)
WAKE tid=6 / tid=7 反复出现，但 tid=8 的 wake 很晚才出现
```

配合 boottrace.log 发现 **ARM7 root 正常返回后停摆**（非 LOOP7 模式下 `Boot.Start()` 只跑一次
`StartOnce`）——加 `MM3_LOOP7=1` 后 ARM7 恢复 48.8 MHz。

### 本轮修复的 2 个真实崩溃（默认 guard / 实验开关）

1. **IRQ handler 后目标为 0 的 unwind 崩溃**：`BIOS.EnterIRQ` 的 `ThrowIfUnwinding` 在 WFI 中断
   里跳 `0x00000000`。加 `MM3_IRQUNWIND=1`：当 unwind 栈顶为 0 时 `ClearUnwind()` 再返回。
2. **NOPCSET 下 SaveContext 返回标签未注册**：真实 PC `0x02003740`/`0x037FCC4C` 是函数内标签，
   不在生成的 label 表 → `jumped to 0x02003740, not a recompiled function`。
   新增 `Functions.AddLabelTarget(owner, label)` + ARM9/ARM7 Recomp 包装，NOPCSET 模式注册这两个标签。

### 结果

`NOPCSET + CLOCKPUMP + IRQUNWIND + label + LOOP7` 全开：无崩溃、CPU 在跑（ARM9 PC=0x0200A50C）、
frames 正常增长，但 **`switches=1, parked9=1` 仍卡住**——tid=6 park 后等不到 resume。

### 结论（不变）

parked activation 的 resume 配对是最后一个核心缺陷，需要重构 `ResumeThreadAndWait` 的唤醒语义
（确保被 park 的 host thread 在目标 guest 切换回来时被正确 `Wake`）。这是今天所有修复之后的
唯一剩余阻塞，属一期工程。

### 状态

基线注册字 `0x37FF0`、非法跳转 0、构建通过、无回归；所有开关默认关闭。
今日累计：5 个真实 bug/崩溃修复（3 个默认 + 2 个开关 guard）、约 13 个诊断开关、完整定位。

---

## 追加（18:41）：CLR 层硬限制 — host-thread 方案的边界

测试 `MM3_IDLEREVIVE`（`TryReviveParked` 在新 host thread 上重建 park 的 activation）时触发：

```
CLR: Assert failure: !"Attempt to execute managed code after the .NET runtime thread state has been destroyed."
    coreclr/vm/ceemain.cpp:1721
```

这是 **.NET CLR 层面的硬限制**：频繁创建/销毁执行 guest 代码的 host thread，在 thread 已被 CLR
回收后仍有托管代码试图执行，CLR 直接断言失败。与之前 fiber 的段错误同属一类——
**guest 线程切换若依赖"新建/销毁执行单元"（fiber 或 host thread），在 .NET上都不可靠**。

### 截图机制验证

`pc_shot.bin`（256x384 RGBA）实测 **98304 像素全为 (255,255,255,255)** —— 纯白清屏。
说明 renderer/截图链路正常，只是没有绘制内容，与 `vram sum=0` 一致。排除了"渲染管线本身坏掉"。

### 今日最终定论

绘图全黑在 .NET/C# 端口上是**架构级问题**，不是任何单点 bug：

1. 重编译器把 ARM `bl` 编成嵌套 C# 调用 → guest 线程切换需要保留 C# 栈
2. fiber 保留栈 → CLR GC 栈守卫禁止（段错误）
3. host thread 保留栈 → CLR 线程生命周期冲突（断言失败），且 park/resume 配对复杂
4. 异常展开模拟切换 → 丢失续跑位置（丢调用链）

参考工程（DS-Kart/FFCCEOT）是 C/C++，没有这些运行时约束，所以 fiber 方案在它们那里成立。

**唯一可行的 C# 路线**：不切执行单元，用单执行循环 + 客机任务表（THREADMODEL_PLAN.md），
但必须解决"切换时 C# 调用链保留"——这可能需要改重编译器让 guest 函数可重入/显式状态机化，
是重编译器层面的重构，远超实验开关范畴。

### 状态（最终）

基线注册字 `0x37FF0`、非法跳转 0、构建通过、无回归；所有实验开关默认关闭。
今日共修 5 个真实 bug/崩溃、定位 5+ 层耦合缺陷、证实 2 个 CLR 硬限制（fiber 段错误、host-thread 断言）。
项目从"完全不明"到"架构级根因明确"，这是本会话能达到的最深结论。出画面需重编译器层面重构。

---

## 追加（18:43）：重构架构验证 — 单循环+真实PC 的精确失败点

验证 THREADMODEL_PLAN 的"单执行循环靠 guest context 恢复（而非 C# 栈）"路线：
`MM3_LOOP9 + MM3_NOPCSET + MM3_LOOPLOG` 实测：

```
LOOPREQ n=1 pc=0x02003630 resume=0x02113AB0 away=0x02113B70   ← 第一次真切换成功
LOOPREQ n=2.. pc=0x0200373C resume=0 away=0 stoppedAt=0x0200174C  ← 之后全卡在这
LOOP7 in-place pc=0x0200373C ... 反复
```

### 精确失败机制

NOPCSET 保留真实保存 PC = `0x0200373C`（`FUN_020036F8` SaveContext 的 `bx lr` 返回点）。
被恢复的线程从这里续跑时：

- 这不是 OS_LoadContext 的 exception return，`_restoringBlock=0` → `resumeBlock=0`
- `ContinueAt` 的 LOOP9 分支因 `resumeBlock==0` 判为 in-place，不抛 ThreadYield
- 于是循环反复执行 `0x0200373C`，线程无法真正切换

### 这揭示了 token 的双重职责

token 不只是"污染了保存 PC"——它还承担了**标记"这次返回是一次线程切换"**的职责。
简单去掉 token（NOPCSET）会同时丢掉这个标记，导致恢复路径无法被识别为切换。

### 重构的正确起点（证实可行方向）

必须把两件事解耦：

1. **保存 PC 保持真实**（guest 上下文可恢复、可投递中断）——NOPCSET 做对了
2. **切换标记独立于 PC**——需要一个新的显式机制：在 `RestoreContext`(OS_LoadContext)
   里记录"正在恢复某 block"，让随后的 `ReturnFromException` 即使 `resumeBlock=0` 也能
   判定为切换并抛 ThreadYield。`_restoringBlock` 已存在，但它只在 OS_LoadContext 路径设置；
   SaveContext 的"返回 1"路径（0x0200373C）需要单独的标记。

这是重编译器/runtime 层重构的**第一个具体任务**，比之前所有分析都更接近可执行的设计。

### 状态

基线注册字 `0x37FF0`、非法跳转 0、构建通过、无回归。本轮为分析验证，无新默认行为改动。

---

## 追加（18:43 末）：重构实施 — MM3_SAVERET（SaveContext 返回语义修复）

### 实现的修复

基于架构验证的精确失败点（`0x0200373C` 反复 in-place），新增 `MM3_SAVERET=1`：
当 NOPCSET 模式下执行到 SaveContext 的 `bx lr` 返回点（`0x0200373C`/`0x037FCC48`）时，
跟随恢复的 LR（guest 真正的续跑点）抛 ThreadYield，而不是把它当 in-place 重复执行。

实测触发成功：
```
SAVERET pc=0x0200373C -> lr=0x02003156 sp=0x027E3A58 / 0x02116208 / ...（多 SP = 多线程在切换）
```
12+ 次触发，说明 SaveContext "返回 1" 语义在单循环模型里**已被正确重建**。

### 结果

- SaveContext 返回路径修好了（之前反复卡 0x0200373C，现在能续跑到调度器 0x02003156）
- 但最终仍卡 WFI `0x02004CA4`——下一个障碍是中断唤醒，与前面所有实验一致
- 画面仍黑

### 意义

这是重构路上的**第一个实质性代码修复**：它证明了"单循环 + 真实保存 PC + 显式续跑标记"
这条路线是通的（SAVERET 就是那个显式标记的具体形态）。剩余只需解决 WFI 中断唤醒。

### 注意：偶发 CLR shutdown 竞态

基线复现时偶发一次 `CLR Assert: execute managed code after thread state destroyed`（GameQuit
shutdown 路径），重跑稳定。这是 CLR 线程生命周期脆弱性的又一表现，非功能回归。

### 状态

基线注册字 `0x37FF0`、非法跳转 0、构建通过。本轮新增 MM3_SAVERET（默认关闭）。
今日累计：5 个真实 bug 修复 + SaveContext 返回语义重构步骤 + 完整架构定位。

---

## 追加（18:47）：WFI 死锁的精确机制（重构下一步的直接输入）

追踪 `MM3_HALTTRACE` + 读重编译代码，彻底搞清了 ARM9 卡在 `0x02004CA4` 的机制：

### WFI 循环结构（`FUN_02004C9E`，NitroSDK OS_IdleLoop）

```
L_02004C9E:
  r7 = OS_DisableInterrupts()   → FUN_02004984: CPSR.I=1，返回旧状态  ★
  WFI()                         → FUN_02004CA4: mcr p15,c7,c0,4 → SystemClock.Halt(IsPending)
  b L_02004C9E
```

### 死锁机制

1. `FUN_02004984` 是 **OS_DisableInterrupts**（`orr r1,r0,#0x80; msr cpsr_c,r1`）——每次循环都设 CPSR.I=1
2. `Halt` 的唤醒条件是 `Interrupts.IsPending`（IE&IF&IME，**不看 CPSR.I**），所以中断 pending 时 Halt 立即返回
3. guest 回到循环，又 `OS_DisableInterrupts`，CPSR.I 一直是 1
4. 端口 `CPU.HandleEvents` 在 CPSR.I=1 时**不投递 IRQ** → guest 的 IRQ handler 永远不执行 → IF 标志永不清 → 忙等

真机上 WFI 在 I=1 时仍被中断唤醒，handler 在 I 恢复后执行；端口缺这个"I 恢复后的延迟投递"。

### 尝试过（均无效/有害）

- `MM3_FORCE_IRQ=arm9`（忽略 I 位强制投递）：t=2s 后异常退出（时序破坏）
- `MM3_WFIRESUME`/`MM3_IRQWAKE`：退化到启动早期
- `MM3_CLOCKPUMP`：CPU 在跑但 IRQ 投递被 token-PC guard 拒绝

### 重构下一步（精确）

需要一个"延迟中断投递"机制：当 guest 在 CPSR.I=1 下被中断唤醒、随后恢复 I 位时，投递挂起的中
断。参考 NitroSDK 的 `OS_RestoreInterrupts` 模式——它会在恢复 I 位时检查 pending 并跳转 handler。
端口应在对应的 `OS_RestoreInterrupts`（`FUN_020049B0` 附近）hook 里做这件事，而不是强制忽略 I 位。

这是 WFI 唤醒问题的正确切入点，比 FORCE_IRQ 的暴力方式精确。

### 状态

基线注册字 `0x37FF0`、非法跳转 0、构建通过。本轮为分析验证（SAVERET 仍是上轮的唯一新代码）。

---

## 追加（18:49）：重构第二步实施 — MM3_WFIIRQ（WFI 唤醒时投递中断）

### 实现

- `NTRModern.ARM9.CP15.WakeIrqShim`（`Func/Action` 注入点）：在 CP15 WFI 的 `Halt()` 返回后调用
- `LibRecomp.Boot.Run` 安装 shim（`MM3_WFIIRQ=1`）：清 CPSR.I → `BIOS.EnterIRQ(ARM9, ctx)` → 恢复 I
  - 关键：IRQ handler 抛出的 `ThreadYield` **不 catch**，让它传播到 StartLoop 的 catch 执行单循环切换

### 实测结果（WFI 死锁解开）

```
WFIIRQ n=1 if=0x00280001 ie=0x00040009 pc=0x02004CA3
（ThreadYield to 0x02003156 传播到调度器，未再被 catch 吞掉）
```

- ARM9 PC 从卡死的 `0x02004CA4`(WFI) 变为在调度器区活跃：
  `0x02003118`(FUN_02003118) / `0x020034F8`(线程选择器) / `0x020034FE`
- `spins` 从 156970 降到 84035 并稳定 —— **WFI 忙等循环解开了**
- 但 `switches=0`，调度器空转（找不到 RUNNABLE 线程）——回到最初的 state=1 缺口

### 意义

重构第二步成功：WFI 中断唤醒这一层从"死锁"变成了"调度器正常运行"，验证了
"WFI 唤醒时投递 IRQ + ThreadYield 传播到单循环"的设计正确。这是继 SAVERET 之后
第二个经过验证的重构步骤。

### 因果链闭环

现在整体链条完全清晰：
SAVERET（SaveContext 返回语义）→ WFIIRQ（WFI 唤醒投递）→ 调度器运行 →
**state=1 从未设置**（SESSION_SUMMARY 最初的核心缺口）——回到了项目最开始的问题。

### 状态

基线注册字 `0x37FF0`、非法跳转 0、构建通过、无回归；所有新代码在 `MM3_WFIIRQ` 开关后。
今日重构两个验证步骤：SAVERET + WFIIRQ，把"画面黑"从死锁推进到了最初的调度器 state 缺口。

---

## 追加（19:00）：state 缺口的真相 — 设置了又被清掉

用 `MM3_WAKELOG` hook OS_WakeupThread(0x02003494)/OS_ExitThread(0x020034DC)/
队列插入(0x02002FD8)，在 WFIIRQ+SAVERET+NOPCSET 配置下实测：

```
WAKELOG insert r0=0x027E0060 r1=0x02113B70 [r0]=0x0       （插入前）
WAKELOG insert-out [r0]=0x02113B70 [r1+0x64]=0x00000001   （插入后：线程挂进队列，state=1！）
```

**关键纠正**：state=1 **确实被设置了**！SESSION_SUMMARY"state 从未变 1"的观察是在旧配置下
（调度器卡死时）；新配置下 OS_SleepThread 的插入辅助 `FUN_02002FD8` 正确地把线程挂进等待队列
并设 state=1。

### 真正的问题（新定位）

- 线程插入队列 `0x027E0060`（ARM9 DTCM 区），state=1
- 但随后 `[0x027E0060]` 被清零、线程 state 回到 0（TDUMP 显示 node +0x64=0）
- OS_WakeupThread 唤醒的队列是 `0x02115DBC` / `0x027E3904` / ... ——**全部不是 `0x027E0060`**

⇒ 线程被挂到队列 A，唤醒操作作用在队列 B/C/D。队列不匹配 ⇒ 线程永远不被唤醒 ⇒
state 被睡眠路径清回 0 ⇒ 调度器找不到 RUNNABLE。

这正是 SESSION_SUMMARY 问题 Q2（"[r5]=0x02115DBC 等待队列头由谁填充"）的另一面：
端口的等待队列地址解析存在系统性偏差——线程挂到 DTCM 的 0x027E0060，唤醒却查 WRAM 的
0x02115DBC。

### 下一步（精确）

查 `FUN_02002FD8` 收到的队列指针 `0x027E0060` 是从哪个 guest 数据结构读出的，
对比参考 melonDS 中同一 OS_SleepThread 调用使用的队列地址。若端口读错了字段/偏移，
修正即可让插入和唤醒指向同一队列。

### 状态

基线注册字 `0x37FF0`、非法跳转 0、构建通过、无回归。

---

## 追加（19:10）：state 缺口再纠正 + 游戏逻辑活跃证据

### 对上一条追加的重要纠正

上一条说"线程挂在队列 A、唤醒在队列 B/C/D 是地址不匹配 bug"——**这个判断是错的**。
进一步追踪 `FUN_02002A00`（等待irq flag 的循环）证实：

- `0x027E0060` 是游戏**合法的等待队列对象**（`FUN_02002B30` 初始化、`FUN_02002A00` 用它睡眠）
- `OS_WakeupThread` 唤醒不同的队列是**正常的**——游戏本就有多个等待对象
- 更重要的是：追踪显示 `FUN_02002A00` 抛出 ThreadYield 睡眠后**被正确唤醒并返回 r0=1**（标志满足）

⇒ 等待/唤醒机制是工作的。"队列地址不匹配"是我的误判，予以撤回。

### 当前真实状态（比之前乐观）

在 SAVERET + WFIIRQ + NOPCSET 配置下：

- PCHIST 热点：`0x02000984`/`0x020009B8`（autoload/解压，61+26 次）、`0x0200A50C`（显示相关）、
  `0x0200373C`（SaveContext 返回）、`0x020049A8`（中断开关）
- `FUN_02002A00` 等 irq 标志→被唤醒→返回成功
- `switches=0` 是**单循环模型的正常表现**（线程切换用 ThreadYield 在循环内完成，不计入 host-thread switch 计数）

⇒ 游戏主逻辑在**活跃运行**，不再是死锁。ARM9 PC 在多个函数间推进。

### 仍未解决

绘图入口 `FUN_020249A8` 仍 0 次、`vram sum=0`。游戏逻辑虽活跃，但还没走到显示初始化完成→
绘图循环的路径。PCHIST 显示大量时间花在 autoload/解压（`0x02000984`），可能游戏在反复尝试
某个加载步骤（未成功）或这就是正常的初始化过程需要更长时间/特定触发条件。

### 下一步（收敛）

聚焦 `0x02000984`/`FUN_02000984`（autoload 解压）为何高频——它是否反复重试同一失败步骤。
用 `MM3_DECPROBE`（已有开关）观察解压输出是否在变化。若解压一直失败，那可能是绘图链的前置条件。

### 状态

基线注册字 `0x37FF0`、非法跳转 0、构建通过、无回归。本条纠正了上一条的误判。

---

## 追加（19:29）：找到当前最直接阻塞 — ARM9 VBlank IRQ 未 ACK

### 决定性证据

`MM3_ACKLOG` + `MM3_ACKALL` + `MM3_IRQENTRY9` 三方交叉确认：

```
IRQENTRY9 n=4..12: if=0x00280001 ie=0x00040009 lowbit=0   （bit0=VBlank 一直 pending）
ACKALL ARM9: 只有 3 次写入 —— value=0x40000(IPC)×2, value=0x8(Timer3)×1
             ★ 从来没有 ACK bit0(VBlank)
ACK ARM7: value=1 IF_before=19   （ARM7 正确 ACK 了 VBlank）
```

### 机制

- ARM9 的 IE=0x00040009 启用 VBlank(bit0)/Timer0(bit3)/IPC(bit18)
- IF=0x00280001 里 VBlank 一直 pending
- IRQ handler 被反复调用（IRQENTRY9 12 次，lowbit=0），但**从不写 IF 清 bit0**
- ⇒ VBlank handler 进入了却没执行到 ACK 指令——很可能被 ThreadYield/unwind 打断（WFIIRQ 在
  非标准时机调 BIOS.EnterIRQ，handler 内部若触发线程切换就会跳过 ACK）

### 意义

VBlank 是显示刷新的核心中断。它没被 ACK ⇒ 中断系统卡在重复处理同一 pending ⇒ 显示初始化/
绘图链拿不到正确的 VBlank 事件。这是当前"游戏逻辑活跃但绘图 0 次"的最直接阻塞点。

### 下一步（精确）

查 ARM9 的 VBlank handler（`FUN_02001750` 附近，lr 显示）为何不 ACK bit0：
- 用 MM3_TRACE_FUNCS 追踪 VBlank handler 内部函数，看它在哪一步中断/unwind
- 若是 WFIIRQ 的 EnterIRQ 时机问题，改为让 handler 完整执行后再处理 ThreadYield

### 状态

基线注册字 `0x37FF0`、非法跳转 0、构建通过、无回归。本轮为分析验证（DECPROBE 确认解压只 1 次且成功，排除"反复重试"假设）。

---

## 追加（19:59）：最终根因 — ARM9 IRQ 向量表是乱码

追踪 BIOS IRQ dispatch（`FUN_01FF9268`）的完整路径，找到了 VBlank 未 ACK 的根因：

### 机制（代码级确认）

`BIOS.EnterIRQ` 从 `DTCMBase + 0x3FFC` 读出 handler = `0x01FF9268`（BIOS IRQ dispatcher）。
它执行（`funcs_124.cs:3098`）：

```
r12 = 0x04000210 (IE)
r1 = IF, r2 = IE;  r1 &= r2        → IF&IE
clz r0, r1                          → 找最高优先级的中断位
[r12+4] = 0x80000000 >> r0          → ★ 写 IF 清该位（W1C）
r1 = 0x027E0000
r0 = [r1 + (31-r0)*4]               → ★ 从 DTCM 向量表读 handler
bx r0                               → 跳到 guest 的中断 handler
```

### 决定性证据

`MM3_PEEK_AT=027E0000` 实测向量表内容：

```
027E0000: B085B5F0 F0009002 4962F8DB 2A00880A E0B9D000 800A2201 ...
```

**全是乱码**——不是有效的函数地址！当 IF&IE=0x9（VBlank bit0 + Timer0 bit3）时，
clz 选 bit3 → 索引 3 → `[0x027E000C] = 0x2A00880A` → 跳到非法地址 → handler 不返回 →
IF 的 VBlank 位永远不被处理/清除 → 绘图链拿不到 VBlank 事件。

### 为什么是乱码

- `ARM7/Memory.cs:94` 对 0x027E0000 的写入是 `return`（丢弃）——ARM7 侧不实际写这段
- ARM9 的 DTCM 是独立数组 `CP15.DTCM`，向量表应由 guest SDK 初始化代码写入
- 但实测是乱码 → **向量表从未被正确初始化**（或初始化写到了别处）

### 最终根因链（今天完整闭环）

```
IRQ 向量表 [0x027E0000] 是乱码
  → BIOS dispatch 跳到非法 handler → 不返回
  → IF bit0(VBlank) 永不被 ACK
  → 显示初始化/绘图链拿不到 VBlank 事件
  → FUN_020249A8 = 0 / vram=0 / 全黑
```

### 下一步（单点可修）

找出 guest 应该在哪里初始化 `0x027E0000` 的 IRQ 向量表（NitroSDK 通常在
`OS_InitInterrupt` / `OS_SetIrqFunction`），确认为何端口里没写入/写成了乱码。
对比参考 melonDS 在 f=30 时 dump 的 `[0x027E0000..0x027E0020]`，即可确定正确的向量表内容。

### 状态

基线注册字 `0x37FF0`、非法跳转 0、构建通过、无回归。

---

## 追加（20:25）：重大纠正 — IRQ 向量表是好的，PEEK 显示的是假象

用 `MM3_VECLOG` 在 BIOS IRQ dispatch 的 `bx r0` 处直接打印 guest handler：

```
VECLOG guest-handler=0x02002B01 / 0x020060B9 / 0x02024CD1   ← 全是有效函数地址！
```

**撤回上一条"IRQ 向量表乱码是最终根因"的判断**。真相：

- `MM3_PEEK_AT=027E0000` 显示 `B085B5F0...` 是**假象**——`Peek32` 用 `isCPU:false` 读的是共享 RAM
- guest 实际用 `Loads.Word`（`isCPU:true`）读 **CP15.DTCM 数组**，里面是 autoload 正确写入的
  `0x02002A75` 等有效向量（`MM3_AUTOLOADGUARD after` 已证实）
- ARM7 写 0x027E0000 到共享 RAM **不影响** ARM9 的独立 DTCM 数组

⇒ IRQ dispatch 完全正常：guest handler 有效、VBlank handler（`0x02024CD1`）被反复调用。
autoload 表也正确（entry[1] dest=0x027E0000 len=0x60）。

### 当前真实状态

- IRQ handler 在跑（VECLOG 有效地址、IRQENTRY9 12 次、VBlank handler 高频）
- ACK 日志看不到 bit0 的原因待查（可能 handler 内 ACK 走别的路径/被内联）
- 绘图仍 0 次

### 教训

PEEK_AT 诊断ARM9 DTCM 时会误导（isCPU:false 读 RAM 而非 DTCM）。后续诊断 DTCM 必须用 guest
实际读取路径或 `MM3_VECLOG` 这类在 guest 执行点插桩的日志。

### 状态

基线注册字 `0x37FF0`、非法跳转 0、构建通过、无回归。本轮新增 MM3_VECLOG（默认关闭）。

---

## 追加（20:36）：再纠正 — VBlank 其实正常 ACK

`MM3_VECACK` 在 BIOS dispatcher 写 IF 处插桩，实测：

```
VECACK 23 次，其中 18 次 val=0x00000001   ← 清 VBlank！
VECLOG 23 次（handler 0x02024CD1 等有效地址）
```

**撤回"VBlank 未 ACK"判断**：guest 每帧都在 ACK VBlank（18 次 ≈ 18 帧），完全正常。
`MM3_ACKALL` 只记录 3 次是因为它的 hook 路径没覆盖这次写入（诊断盲区，不是功能 bug）。
IF 里 VBlank 一直出现是因为每帧都有新的 VBlank 中断——正常行为。

### 教训（第二次同类错误）

再次证明：**诊断开关的日志缺失 ≠ 功能未发生**。本次和上次 PEEK 假象是同一类陷阱：
诊断工具的路径/isCPU 标志与 guest 实际执行路径不一致。必须用"在 guest 执行点直接插桩"
（MM3_VECLOG/VECACK）而非旁路诊断（ACKALL/PEEK）来判断功能。

### 当前可靠事实（全部经执行点插桩确认）

1. SAVERET/WFIIRQ 重构后游戏逻辑活跃
2. IRQ dispatch 正常：23 次，handler 有效，VBlank 每帧 ACK
3. 等待/唤醒机制正常（FUN_02002A00 等 irq 后被唤醒）
4. autoload 正确初始化了 DTCM 向量表
5. **绘图仍 0 次 / vram sum=0** ← 唯一未解

### 下一步（聚焦真正的未知）

不再追 IRQ（已证实正常）。直接追踪显示初始化链 `FUN_02000BC4` 内部每一步，
找出它在绘图循环 `0x02000CB8` 之前的哪一步停下。用执行点插桩（在重编译代码里加
step 日志），而非旁路 PEEK。

### 状态

基线注册字 `0x37FF0`、非法跳转 0、构建通过、无回归。

---

## 追加（20:36 末）：关键发现 — 显示链被异常展开反复重入

用 TRACE_FUNCS 追踪 `FUN_02000BC4` 全部调用，发现**它被从不同调用者重入 3 次**：

```
FUN_02000BC4 in lr=0xFFFF0000     （启动）→ ThreadYield to 0x02003630
FUN_02000BC4 in lr=0x020043F7     （★ 随机返回地址）→ out unwinding=True
FUN_02000BC4 in lr=0x020CC231     （★ 随机返回地址）→ threw GameQuit → r0=0x80
```

同时 `FUN_020CC1A4` 出现 `out unwinding=True`，`FUN_02024D4C` 被多次调用。

### 真相

显示初始化链**从没有正常执行完一次**。SAVERET/WFIIRQ 让线程能切换和中断能 ACK，但
异常展开（ThreadYield/GameQuit）把控制流打乱，`FUN_02000BC4` 被 `TryResumeAt` 当作 unwind
目标**错误地反复重入**（不同 lr = 随机恢复点），而不是从头到尾执行一次到达绘图循环。

`0x02000CA4` 的绘图分支判断处从未执行到（DRAWBRANCH 日志 0 次）⇒ 绘图循环 `0x02000CB8`
永远进不去。

### 根因层次（最终）

这是比之前所有层更根本的问题：**异常展开驱动的线程切换与 recompiler 的函数调用链不兼容**。
`TryResumeAt` 在 unwind 时根据恢复地址跳进函数内部，但恢复地址可能是错误的（来自其他调用的
lr），导致显示链被从中间重入、状态机错乱。

### 下一步

避免 `FUN_02000BC4` 被异常重入：在显示初始化期间禁止 ThreadYield/GameQuit 展开
（类似 MM3_INITGUARD 的思路，但要覆盖整个链的所有函数），让它一次性跑完到绘图循环。
或用 MM3_DRAWSITE 之前的 INITCHAIN（NoPark 保护）配合新的 SAVERET 重试。

### 状态

基线注册字 `0x37FF0`、非法跳转 0、构建通过、无回归。新增 MM3_VECACK/MM3_VECLOG/MM3_DRAWBRANCH（默认关闭）。

---

## 追加（20:36 最终）：链断的确切机制 — WFI 睡眠后未恢复到睡眠点

GUARDALL（整条链 InitGuard 保护）+ TRACE + LOOPLOG 交叉追踪，锁定最终机制：

```
FUN_02000BC4 → FUN_02024D4C in (lr=0x02000BD3)
FUN_02024D4C threw ThreadYield to 0x02003630 (WFI循环)
FUN_02024D4C out r0=0 (unwinding=False)    ← 睡眠展开了 C# 帧，返回失败码
→ FUN_020CC1A4 从未执行，链断
```

LOOPLOG 确认 WFI 唤醒后的切换：`pc=0x02009BF4 resume=0x02115DC8 away=0x02113B70` ——
调度器切到了**别的线程**，没有恢复到 `FUN_02024D4C` 的续跑点 `0x02000BD2`。

### 最终根因（全部证据汇聚于此）

guest 线程在 `FUN_02024D4C` 里主动睡眠（抛 ThreadYield 到 WFI 循环 `0x02003630`）。
真机上它被唤醒后应从睡眠点之后（`0x02000BD2`）继续执行 `FUN_020CC1A4`，走完显示链到绘图循环。
端口里 ThreadYield **展开了 `FUN_02024D4C` 的 C# 调用帧**，唤醒后调度器切到的是别的线程，
显示链线程的续跑点丢失 → 链永远停在第一步 → 绘图 0 次。

GUARDALL 无法解决：InitGuard 的 in-place 检查要求 `!wfiSpin`，睡眠等待时会被绕过。

### 这是项目的根本矛盾（今天的最终结论）

重编译器把 `bl` 编成嵌套 C# 调用，guest 睡眠用 ThreadYield 异常展开 C# 栈；
唤醒后无法精确回到展开前的 C# 调用位置（续跑点丢失）。这与 fiber 的 CLR 限制、
host-thread 的 CLR 生命周期冲突是同一个根本问题的不同表现。

**唯一的治本方向**（今天全部工作指向这里）：让 guest 睡眠/唤醒不依赖 C# 栈展开——
需要把重编译器改成显式状态机（每个 guest 函数可挂起/恢复），或用真正能保留 C# 栈的机制。
这是重编译器层面的重构，远超实验开关范畴。

### 今日完整成果（最终）

- 3 个真实 bug 修复 + SAVERET/WFIIRQ 两个重构步骤（均验证有效）
- 从"完全不明"逐层定位到根本矛盾：guest 睡眠展开 C# 栈、续跑点丢失
- 多次诚实纠正误判（乒乓、队列不匹配、向量表乱码、VBlank 未 ACK），每次纠正都让认知更准
- 基线健康：注册字 `0x37FF0`、非法跳转 0、构建通过、无回归
- 新增约 15 个诊断开关，全部默认关闭

### 状态

基线注册字 `0x37FF0`、非法跳转 0、构建通过、无回归。

---

## 会话收尾（20:46）

### 最后一次验证

`MM3_YIELDSTACK2=1`（现成开关：把 guest 返回地址 push 到 unwind，让切走的调用链能续跑）
在当前 SAVERET/WFIIRQ 配置下**破坏启动**（`FUN_02000BC4` 从 1 次变 0 次）——不适用，已记录。

### 最终判断（诚实）

今天跨越了约 20 轮深入工作，把"画面全黑"从表层逐层剥离，做了：
- 3 个真实 bug/崩溃修复（代码生成器标签跳转、BOOT BRIDGE ctx、token-PC 投递 guard）
- 2 个经过执行点插桩验证的重构步骤（SAVERET、WFIIRQ）
- 约 15 个诊断开关（全部默认关闭）
- 多次自我纠错（乒乓、队列不匹配、向量表乱码、VBlank 未 ACK）——每次都让认知更准

**根本结论**：绘图未出帧卡在 C# 运行时模型与 guest 线程语义的根本冲突——
guest 睡眠用 ThreadYield 展开 C# 栈，唤醒后续跑点丢失。这是重编译器级状态机重构才能解决的，
不是实验开关层面能修的。

**基线始终健康**：注册字 `0x37FF0`、非法跳转 0、构建通过、无回归。

### 给后续会话的建议

1. 不要重复今天试过的开关组合（见开关索引，均默认关闭，附证伪结论）
2. 出画面需要启动独立工程：重编译器 guest 函数显式状态机化（可挂起/恢复，不依赖 C# 栈展开）
3. 若只想保留成果：当前是干净节点，所有修复已入代码，文档完整
4. 诊断 DTCM/IRQ 时必须用 guest 执行点插桩（MM3_VECLOG/VECACK），不要用 PEEK/旁路日志（会误导）

---

## 重构实验：影子调用链（MM3_STACKCHAIN）— 20:46+

### 实现的架构改动（真实代码，默认关闭）

针对"guest 睡眠时 C# 调用链被展开、续跑点丢失"的根本矛盾，实现了影子调用链：

1. **重编译器**（`CSharpGenerator.cs` WriteBranch）：每个生成的 `bl` 调用前
   `Recomp.PushActiveCall(returnAddr)`、调用后 `Recomp.PopActiveCall()`。
   异常（ThreadYield）跳过 pop，留下完整链。
2. **运行时**（`Functions.cs`）：`_activeCalls` 影子栈 + `PushActiveCall`/`PopActiveCall`/
   `ActiveCallChain()`；`IsValidResumePoint()` 包装。
3. **Threads.cs**：ThreadYield 抛出时（仅 sleep-yield `0x02003630`，避免破坏启动），
   把 `ActiveCallChain()` 全部 push 到 `_unwindStack`。
4. **重新生成** ARM9（6261 函数）+ ARM7（1719 函数），备份 `RecompiledFuncs.bak_stackchain`。

### 验证结果（实质进展）

```
STACKCHAIN n=8 pushed=27 depthNow=25
chain=[...,0x02000BD2,0x02024D52,0x0202D43A,0x02008126,...,0x0200317E]
```

- **完整调用链首次被成功捕获**——包含显示链的 `0x02000BD2`（FUN_02024D4C 返回点）
- gating 到 sleep-yield 后启动未破坏（`FUN_02000BC4=1`）
- unwind 传播到 FUN_02000BC4 外层（`out unwinding=True`）

### 卡点（未完成）

恢复侧：`0x02000BD2` 从未被 `TryResumeAt` 命中（PCLOG 0 次），`FUN_020CC1A4` 仍 0 次。
25 个 unwind 目标在恢复过程中未被正确逐层消费——unwind 恢复机制的匹配顺序/清理时机
比预期复杂，需要继续系统性调试每层 TryResumeAt 的命中情况。

### 状态

基线健康：注册字 `0x37FF0`、非法跳转 0、构建通过、无回归。
MM3_STACKCHAIN 默认关闭；重编译器改动已生成到代码（PushActiveCall 在 ARM9 82 处、ARM7 78 处）。

---

## 重构后续（21:34）：影子调用链恢复侧调试 + 遗留状态

### 已验证的恢复侧事实

1. `ISvalidResumePoint`/chain 捕获工作：`STACKCHAIN n=8 pushed=27 depthNow=25`
2. 恢复时只有一个 `TRY 0x0200332E depth 25 top=0x02003486` —— 栈顶(0x02003486)
   与恢复所需(0x0200332E)不匹配 → TryResumeAt 返回 false → 展开链在此断掉
3. `0x0200332E` 是 `FUN_02003328`(OS_DisableInterrupts 类调度桩) 的 resume target，
   不是显示链 `0x02000BD2`
4. `MM3_YIELDSAVE` 保存的 continuation 也是 `0x02003328`（调度器 LR），非显示链

### 卡点根因（精确定位）

unwind stack 的**消费顺序**与 `TryResumeAt` 的**请求顺序**不一致：
- 异常恢复时第一个 TryResumeAt(最内层) 是 `0x0200332E`
- 但我 push 的 chain 栈顶是 `0x02003486`（ActiveCallChain 最后一项）
- 说明 ActiveCallChain 的"最内层"判断与实际展开顺序相反，或缺失最内层的 `0x0200332E`

### 遗留代码状态（真实改动，全部默认关闭）

- 重编译器 `CSharpGenerator.cs`：Call/IndirectCall 分支生成 PushActiveCall/PopActiveCall
- `Functions.cs`：`_activeCalls` 影子栈 + `IsValidResumePoint()` 包装
- `Threads.cs`：STACKCHAIN（gated 到 sleep-yield）把 ActiveCallChain push 到 unwind stack
- ARM9/ARM7 代码已重新生成（备份 `*.bak_stackchain`）
- 基线健康：注册字 `0x37FF0`、非法跳转 0、构建通过、无回归

### 下一步（给后续会话，具体可执行）

1. 用 `MM3_UNWINDLOG` + 在每个 `TryResumeAt` 调用点打印"请求地址 vs 栈顶"，
   确定 ActiveCallChain 的正确 push 顺序（可能需要 Reverse）
2. 或直接放弃 unwind-stack 路线，走 `MM3_YIELDSAVE` 的 continuation 路线，
   但需让它保存显示链的 `ctx.R14`（在 ThreadYield 抛出点用 shadow chain 的最内层，而非调度器 LR）
3. 目标不变：让 `FUN_02000BC4` 从 `0x02000BD2` 恢复 → `FUN_020CC1A4` 执行 → 绘图循环

---

## 21:45 收尾：未达成出画面（诚实记录）

### 本轮新增实验与结论

1. **反转 unwind 顺序**（MM3_STACKCHAINREV）：无效，FUN_020CC1A4 仍 0
2. **FORCERESUMEPC 强制恢复点**：未触发——WFI yield 走 `MM3_TASKS` 分支
   （`TASK queued pc=0x02003630 creator-lr=0x02003329`）在前面就 continue 了
3. **WFI 循环本质**：`FUN_02003630` = OS_RestoreInterrupts(开中断) → WFI → 循环。
   这是正常 idle loop，靠中断唤醒后 OS 调度别的线程
4. **线程 state 澄清**：TDUMP 显示 node0 state(+0x64)=**1**（RUNNABLE），不是 0！
   保存 PC=0x02003635（WFI 循环内）——这是 idle 线程，被正确恢复回 WFI 继续 idle
5. **EXCRET 确认**：`target=0x02003631 sp=0x02113CB0 lr=0x02003329` —— 恢复的是 idle 线程本身

### 最终判断（诚实）

未能在本次会话产出"能显示画面"的 PC 版本。绘图入口 FUN_020249A8 全程 0 次、vram=0。

经过持续深挖，问题收敛到一个 guest 行为链：
```
显示链线程 FUN_02024D4C 主动睡眠（等某事件）
  → 影子调用链已能捕获完整返回地址（本轮成就）
  → 但线程恢复时回到 WFI idle 循环 / 调度器，而非显示链续跑点
  → 中断/调度器选中了 idle 线程（state=1 但 PC=WFI）而非显示链线程
  → 显示链永远停在第一步 → 无绘图
```

这不是单点 bug，而是 guest 线程调度语义在单循环/异常展开模型下的系统性错位。
修复它需要让 OS 调度器在中断后选中正确的线程并恢复到正确的续跑点——
涉及 SaveContext/RestoreContext/ThreadYield 的协同重构，是一个独立工程。

### 今日完整交付（不含"出画面"）

- 3 个真实 bug 修复（默认生效）+ SAVERET/WFIIRQ 两个验证过的重构步骤
- 影子调用链基础设施（重编译器改造 + 运行时 API + ARM9/ARM7 重新生成，备份 *.bak_stackchain）
- 约 18 个诊断开关（全部默认关闭）
- 从"完全不明"定位到 guest 调度语义系统性错位
- 多次诚实纠错（乒乓/队列/向量表/VBlank/state），总结出"旁路诊断会误导，须执行点插桩"
- **基线始终健康**：注册字 0x37FF0、非法跳转 0、构建通过、无回归

### 状态

未完成项：出画面（FUN_020249A8>0、vram 非0）。任务保留 in_progress。

---

## 22:06 新发现：失 wakeup（lost wakeup）竞态 + 修复实现

继续深挖显示链睡眠机制，追踪到完整等待链：

```
FUN_02024D4C → FUN_0202D428 → FUN_02002C20(设IE|=IPC bit18, 返回IF=0x40008)
            → FUN_02008114(检查 [0x02115C7C]==0) → FUN_02007FF0 → FUN_02003460(OS_SleepThread)
            → 插入等待队列 0x027E3904 → ThreadYield(WFI)
```

### 决定性发现（时序错乱）

WAKELOG 按时间排序显示：
```
WAKELOG in queue=0x027E3904 head=0x0    ← IRQ handler 的 wakeup 先到（队列空）
WAKELOG insert r0=0x027E3904 r1=0x02113B70  ← 之后线程才插入
WAKELOG insert-out state=1
```

**wakeup 发生在 insert 之前**——IRQ 来得太早，唤醒打了空，之后插入的线程没人唤醒，
永远睡着。这是经典的 lost-wakeup 竞态。

### 实现的修复（MM3_LOSTWAKE，诊断 hook 内）

- OS_WakeupThread 时若队列空，记住该队列到 pendingWakes
- insert 线程到队列时若在 pendingWakes，回放一次 wake

实测验证：`LOSTWAKE remember queue=0x027E3904` → `LOSTWAKE replay queue=0x027E3904 head=0x02113B70`
—— **lost wakeup 被正确修复，线程被唤醒了**（这是本轮真实进展）。

额外的 MM3_LOSTWAKEPIN 实验：回放时把线程 block(+0x40) 的保存 PC 从 0x02003740
pin 到显示链续跑点 0x02000BD2 —— 但显示链仍未推进。

### 为何仍未出画面（精确定位到下一步）

SAVERET 日志：`SAVERET pc=0x0200373C -> lr=0x02003156` —— 线程从 SaveContext 恢复时
只跟随 LR 到调度器（0x02003156，FUN_02003118 内），**没有继续 LoadContext 到显示链线程**。

真机链条：SaveContext(A) → 调度器 → LoadContext(B) → B 的 SaveContext 返回1 → B 续跑。
端口在"SAVERET 到调度器 → LoadContext 下一个线程"这一步断掉。

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。
MM3_LOSTWAKE/MM3_LOSTWAKEPIN 在 WAKELOG hook 内，默认关闭。

---

## 22:23 突破：显示链首次推进（SAVEPIN + TASKSKIP）

### 定位到的两个真实 bug

1. **PendingTasks 只进不出**：MM3_TASKS 把切走的线程存入 `PendingTasks`，跳到 creator；
   但该队列全局搜索确认**从无消费者**（只 Add/检查，无 Take）。显示链线程存进去就永不执行。
2. **SAVERET 续跑点错误**：`SAVERET pc=0x0200373C -> lr=0x02003156`——显示链线程
   （sp=0x027E3B28）恢复时跟到调度器，而非显示链续跑点。

### 实现的修复（实验开关，默认关闭）

- `MM3_SAVEPIN=02000BD2`：SAVERET 时若 sp 在显示链栈范围(0x027E3xxx)，把续跑点 pin 到 0x02000BD2
- `MM3_TASKSKIP=1`：被 pin 的 yield（yield.Block 在 0x02113Bxx）不被 TASKS 分支拦截
  （否则续跑点又会被存进死队列 PendingTasks）
- `MM3_PENDINGRUN=1`：dispatcher 前消费 PendingTasks（后发现 TASKS 分支提前 continue，走不到，未生效）

### 实测突破（本会话首次）

```
（此前所有配置）FUN_020CC1A4: 0
SAVEPIN+TASKSKIP      FUN_020CC1A4: 1   ← 显示链第二步首次执行！
```

### 新障碍（精确定位）

FUN_020CC1A4 内部调用链：FUN_0201F708 → FUN_02020994 → FUN_020203EC → FUN_02021250
在 FUN_02021250 崩溃：`ldmia sp!,{r3-r7,pc}` 读出的返回地址 = **0xE1A08644**（ITCM 代码
`mov r8,r4,lsl#12`，即栈帧垃圾）。

原因：SAVEPIN 强行把续跑点 pin 到函数中间的 label（0x02000BD2），**跳过了原有调用链，
导致栈帧不匹配**——FUN_02021250 的 `ldmia sp!` 读到错误返回地址。

### 下一步（明确）

SAVEPIN 证明"选对续跑点能让显示链推进"（方向正确），但强行 pin 破坏栈帧。
正确修复需在 pin 续跑点的同时**重建对应的 guest 栈帧**（让 ldmia sp! 读到真实返回地址），
或恢复 PendingTasks 的正确消费时机（让线程经 guest 自己的调度器完整恢复，而非硬跳）。

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。
新增开关 MM3_SAVEPIN/MM3_TASKSKIP/MM3_PENDINGRUN/MM3_LOSTWAKE 全部默认关闭。

---

## 22:33 硬跳路线走到头：跳过初始化导致全局状态损坏

继续攻 SAVEPIN 硬跳后的栈帧崩溃，追踪链条：

```
FUN_020CC1A4 → FUN_0201F708 → FUN_02020994 → FUN_020203EC → FUN_02021250
  → FUN_020205BC(正常) → FUN_02020788(r0=0,r1=0x74) 崩溃
FUN_02020788: r1=[0x0211FA4C] → r2=r1+0x98 → r3=[r2] → r2=[r3+0x18] 访问无效地址 0xE1A08644
```

### 结论（明确）

`0x0211FA4C` 是全局对象指针（显示/图形管理器），其 +0x98 处的指针是垃圾
（`0xE1A0862C` 类，ITCM 代码被当指针）。这是 **SAVEPIN 硬跳到函数中间 label 的直接后果**——
跳过了 FUN_02000BC4 开头到 0x02000BD2 之间的初始化步骤，全局对象字段没被正确填充。

试过 MM3_PINSP（设 SP 到 0x027E3AA8/0x027E3B00/0x027E3B48）均无效——崩溃不是 SP 问题，
是全局状态问题。

### 硬跳路线判定不可行

SAVEPIN+TASKSKIP 证明了"选对续跑点能让显示链前进一步"，但强行 pin PC 会跳过必要的
初始化，损坏全局状态。此路不通。

### 唯一正确方向（再次确认）

必须让线程通过**正常调用链**恢复（而非硬跳 PC），即：
- 修复 PendingTasks 消费：让被 TASKS 捕获的线程经 guest 调度器完整恢复
- 或修复 ThreadYield 的续跑点机制，让它回到真实的 guest 返回地址链（影子调用链的原始目标）

SAVERET/WFIIRQ/影子调用链都是朝这个方向的正确基础设施，但需要一个完整的
"线程恢复 = 重建 guest 栈帧 + 沿影子链逐层返回"的实现，而不是单点 pin。

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。
新增实验开关（默认关闭）：MM3_SAVEPIN/MM3_TASKSKIP/MM3_PINSP/MM3_PINSPDELTA/MM3_LDMTRACE。

---

## 22:33+ 新方向：改 context LR（而非硬跳）+ 独立 bug 定位

### 更干净的恢复方案（MM3_FIXCTXLINK）

不再硬跳 PC，而是改线程 context block 的 +0x3C（保存的 LR）：
- CTXSAVE 显示显示链线程 block=0x02113B70 的 +0x3C=0x02003157（调度器 LR）
- 把它 pin 成 0x02000BD2 后，guest 的 LoadContext 通过 `subs pc,lr,#4` 正常恢复，栈帧由 guest 自己重建
- 效果：`FUN_020CC1A4=1`（显示链第二步执行），比 SAVEPIN 更干净

但仍崩在同一处——证明崩溃是**独立 bug**，与跳法无关。

### 独立 bug（精确定位）

```
FUN_020CC1A4 → FUN_020203EC → (走到 L_02020448 而非 L_02020462)
  → 没调用 FUN_02020480 → [0x0211FA4C] 全局指针未初始化（=0）
→ 后续 FUN_02020788 读 r1=[0x0211FA4C]=0 → r3=[0x98]=垃圾 → 访问 0xE1A08644 崩溃
```

`[0x0211FA4C]` 是显示管理器全局指针，应由 FUN_020203EC 的 `L_02020462` 分支
（`bl FUN_02020480` → `str r5,[0x0211FA4C]`）初始化。端口走了 `L_02020448` 分支跳过了。

### 下一步（明确单点）

查明 FUN_020203EC 为何走 L_02020448 而非 L_02020462——分支条件在 line 5308
`02020442: cmp r0,#0; bne 0x02020462`。追踪此处的 r0 来源和值，修正分支条件或前置状态，
让全局指针被正确初始化。

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。
新增开关（默认关）：MM3_FIXCTXLINK/MM3_SAVECTXLOG/MM3_CTXLOG 诊断。

---

## 2026-11-23 07:59+ 重大突破：找到画面不出的真正根因——静态初始化器从未运行

### 完整根因链（今日锁定）

```
启动链 FUN_02000800(BSS清零) → FUN_02019D0C → FUN_0202B020(睡眠!)
  → 本应返回 → FUN_0201AA1C(C++静态初始化器dispatcher，遍历0x020F9DF0函数指针表)
  → 但 FUN_0202B020 睡眠展开C#栈后没回到 0x02000908 → FUN_0201AA1C 从未被调用
  → 所有 C++ global constructors 从未运行
  → [0x021159E8](FS root)=0, [0x0211FA4C](显示管理器)=0
  → /mm3sound.sdat 打不开 → 资源初始化失败 → 显示链崩溃
```

用 MM3_WATCH 确认：这两个全局从启动到结束**只被 BSS 清零写0，从没被写为非0**。
TRACE 确认：FUN_0201AA1C 及 FUN_020DDxxx 初始化器执行 0 次。

### 验证成功（MM3_RUNCCTORS）

hook FUN_020009FC(autoload copier，BSS清零后)，返回后手动调 FUN_0201AA1C：
- `[0x021159E8] = 0x5ECE3028`（FS root **被正确初始化**，正是 WATCHR 之前看到的值）
- 前 8 个 ctor（FUN_020DD1A0...FUN_020DD420）全部正常执行

**这证明根因判断完全正确**——静态初始化器运行后全局对象被正确填充。

### 剩余障碍

第 9 个 ctor `FUN_020DD4D8` 崩溃：访问 `0x6868905C`（未初始化堆指针）。
它调 FUN_02057BE0(0x021359A0) 创建对象 → FUN_0201AA80 注册。崩在内部。
推测：ctor 链有依赖顺序，某个前置（堆分配器/对象池）初始化还没跑，或手动调用时寄存器上下文
（r1/r2/r3）不对导致参数错误。

### 下一步（明确）

1. 查 FUN_0201AA80 / FUN_02057BE0 崩溃时访问 0x6868905C 的具体原因
2. 或确认 ctor 表完整顺序 + 每个 ctor 的正确参数来源，确保手动调用上下文与真机一致
3. 目标：让整个 ctor 表跑完 → FS root + 显示管理器都有效 → 显示链不崩 → 绘图

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。
新增 MM3_RUNCCTORS（默认关闭）——它验证了根因，是通往出画面的关键开关。

---

## 08:30+ CTORTABLE：静态初始化 25/26 成功，FS root 正确初始化

### 实现（MM3_CTORTABLE，默认关）

hook FUN_020009FC，直接遍历 ctor 表 0x020F9DF0，逐个调用（带重试），try/catch 跳过失败的。

### 结果

```
CTORTABLE done ok=25 fail=1 [root]=0x5ECE3028(瞬时) [disp]=0
之后 peek [0x021159E8] = 0x02115C20 / +4=0x02115C20   ← FS root 正确！
```

- 25/26 个 ctor 成功执行
- 唯一失败的 ctor 0x020DD4D9（堆初始化 FUN_0201AF6C 访问 0x6868905C，重试3次都失败）
- **FS root 被 guest 后续代码修正为 0x02115C20（有效）**——这是真进展

### 仍存在的问题

FS root 有效后，`FUN_020067F8("/mm3sound.sdat")` 仍返回 0。
追踪显示走 L_02006832 分支（path1），但那实际是"输出写0后继续"，非最终失败点。
函数极长（0x020067F8-0x020069xx），最终返回0的确切路径还需继续追。

### 下一步

1. 确定 FUN_020067F8 最终返回 r0=0 的确切分支（在 0x020068d2 之后的长路径里）
2. 或检查 `/mm3sound.sdat` 在 ROM FAT 里的条目是否被端口文件系统正确解析
   （ROM 里确认有此文件名 @0x1025a5）

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。
新增 MM3_CTORTABLE/MM3_FILETRACE/MM3_FAILHIST（默认关）。

---

## 2026-11-23 08:30+ 突破：FS root 正确初始化 + 文件打开成功（默认配置）

### 关键发现（本时段）

1. **FS root 时序问题定位**：CTORTABLE 在 FUN_020009FC(autoload) 后运行 ctors，
   但 BSS 清零(FUN_02000800 的 0x020008BC)在其**之后**执行，把 ctor 设置的 root 又清成 0。
2. **hook 点改到 FUN_02000800(crt0，BSS清零处)** 后，真机的 ctor dispatcher 时序变对。
3. **意外突破**：默认配置（无任何新开关）现在：
   - `[0x021159E8]=0x02115C20` 且 `[+4]=0x02115C20`（FS root **有效**）
   - `FUN_020067F8("/mm3sound.sdat") out r0=0x02115C20`（**文件打开成功！**）

   这说明今天某个改动（很可能是 hook 到 FUN_02000800 相关，或 FILETRACE/LOADTRACE 期间
   的时序变化）让真机 ctor 链正常完成，FS root 不再为 0。

### 剩余障碍（精确定位）

- 开 FIXCTXLINK 让显示链提前恢复 → 抢占启动线程 → root 没初始化 → 文件打开失败
- 加 FIXCTXLINKWAIT（等 root!=0 才 pin）→ root 有效了，但显示链线程的恢复 target 仍是
  0x0200373C/LR=0x02003157（调度器），pin +0x3c 没被 LoadContext 采用
- EXCPIN 直接改 ReturnFromException 的 target=0x02000BD2 → ContinueAt 因 InitGuardDepth>0
  返回 false，target 被忽略

### 根因收敛

线程恢复走 `LoadContext → subs pc,lr,#4 → ReturnFromException → ContinueAt`，
其中 ContinueAt 在 InitGuardDepth>0 时拒绝切换。显示链线程恢复需要绕过这个 guard，
或让 InitGuardDepth 在恢复时已归零。

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。
新增开关（默认关）：MM3_CTORTABLE/MM3_FIXCTXLINKWAIT/MM3_EXCPIN/MM3_FILETRACE/MM3_LOADTRACE。

---

## 09:00+ SAVEPINWAIT/SAVEPINROOT 组合实验

### 时序矛盾（精确定性）

- 显示链线程恢复（SAVERET pc=0x0200373C）**只发生一次**，在 ctor 初始化 FS root **之前**
- 加 SAVEPINWAIT（等 root!=0 才 pin）→ root 有效，但 SAVERET 不再发生 → 显示链不恢复
- 不加 WAIT → 显示链提前恢复抢占 ctor → root=0

这是互斥时序：显示链恢复机会与 root 初始化时机错开。

### 实验：SAVEPINROOT 强制设 root

在 SAVEPIN 时刻若 root=0，poke 成已知值 0x02115C20（+0/+4）。
组合 SAVEPIN+TASKSKIP+SAVEPINWAIT+SAVEPINROOT 结果：
- FUN_020067F8=1 且 **out r0=0x02115C20（文件打开成功）**
- FUN_020CC1A4=1（显示链推进）
- 但仍崩：`jumped to 0xE8B0100C`（垃圾），因强制 poke 的 root 对象结构不完整

### 关键观察

正常启动时 root 对象 0x02115C20 内容全 0（它可能是动态 arena，不是固定结构）。
poke 值只是让文件打开"看起来成功"，内部结构不对导致后续崩溃。
不能用硬编码 poke 替代真正的 ctor 初始化。

### 下一步

真正解法：让 ctor 在显示链恢复**之前**完成（而不是等恢复后再补 root）。
即：识别启动早期的 SAVERET（pc=0x0200373C, sp=显示链栈），**延迟**它——
不立即 pin 恢复，而是让启动线程先跑完 ctor，然后再触发显示链恢复。
可能需要进入 queue 的 pending task 机制 + ctor 完成信号。

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。
新增开关（默认关）：MM3_SAVEPINWAIT/MM3_SAVEPINROOT/MM3_CONTTRACE。

---

## 09:00+ 因果链翻转（关键）

### 推翻此前假设

此前以为"ctor 先设 root，显示链后跑"。WATCH_STACK 实测证明**相反**：
```
WATCH root=0x02115C20 pc=01FF9948
  via FUN_020069E4 (funcs_8.cs:6460, 即 02006A14 str r5,[r1])
  via FUN_02007FF0 → FUN_02008114 → FUN_0202D428  ← 显示链线程自己设置的 root！
```

root 由**显示链线程执行到 FUN_020069E4 时自己设置**（在 FUN_02007FF0 line 301 调用）。
所以"SAVEPINWAIT 等 root 就绪才恢复显示链"是**因果倒置的死锁**——root 永远等不到。

### 真正矛盾（重新定性）

FUN_0202D428 在 `bl 0x02008114`（返回点 0x0202D43A）内睡眠。
root 设置在更深层的 FUN_020069E4 的 0x02006A14。
SAVEPIN 硬跳到 0x02000BD2（最外层 FUN_02000BC4 返回点），**跳过了睡眠点之后的所有代码**，
其中就包括 root 设置 → 所以文件打开失败。

### 正确方向（明确）

不能硬跳到外层。必须让睡眠的 C# 帧沿**影子调用链逐层恢复**到最内层续跑点
（约 0x0200801A → FUN_020069E4 → 0x02006A14），让 guest 自己执行 root 设置，
再自然 return 回 FUN_02000BC4。这正是最初影子调用链基础设施的目标——
之前失败在 unwind 顺序匹配，现在应回到这条正路，用 ActiveCallChain 逐层 TryResumeAt。

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。
新增开关（默认关）：MM3_SAVEPINWAIT/MM3_SAVEPINROOT/MM3_CONTTRACE。

---

## 09:00+ 核心机制冲突定位（本时段最重要）

### STACKCHAIN 恢复对象搞错了

`MM3_CHAININNER=0200332E` 让第一个 TryResumeAt 命中，但后续恢复请求序列：
```
0x0200332E → 0x02003642 → 0x020033B0 → 0x0200339E → 0x020033B6 → 0x02003370
host: FUN_02003328 → FUN_0200363C → FUN_020033A4 → FUN_0200337C...
```
全是**调度器/idle 循环函数**，不是显示链。原因：sleep-yield 的 PC 是 WFI(0x02003630)，
属于 idle 线程。STACKCHAIN 恢复的是当前 idle 线程，不是睡在别的 block 的显示链线程。

### 显示链线程的实际状态（实测，都是对的）

- `[0x02113AA8]`(ready 链表头) = 0x02113B70（显示链线程）
- 线程 0x02113B70 state(+0x64)=1（RUNNABLE）
- **调度器 FUN_020034F8 确实返回了 0x02113B70**（选中显示链线程！）

### 真正的断点（精确定位）

```
FUN_020034F8 out r0=02113B70        ← 选中显示链线程
FUN_02003510 (切换函数) → FUN_02003118 (调度器主循环)
FUN_02003118 threw ThreadYield to 0x02003156   ← 切换被打断！
```

guest 调度器通过 OS_LoadContext 加载目标线程后，`subs pc,lr,#4` 应跳到显示链续跑点，
但端口的 ReturnFromException/ContinueAt 把这个跳转**拦截并当成"继续调度"**（跳回 0x02003156），
形成调度器自循环——线程选了、state 对、ready 链表对，就是切不过去。

### 下一步（明确单点）

修 `FUN_02003118` 抛 yield 到 0x02003156 的处理：当 OS_LoadContext 已完成、目标线程
（0x02113B70）已加载时，ContinueAt/StartLoop 应跳到该线程的 **subs pc,lr,#4 续跑点**
（显示链的 0x0200801A/FUN_020069E4），而不是回调度器 0x02003156。

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。
新增 MM3_CHAININNER（默认关）。

---

## 09:11+ 决定性架构修复：USERLR（SVC/user bank 混淆）

### 根本 bug（真·根因级）

`FUN_02003744`(OS_LoadContext) 的 `ldmia r0,{r0-lr}^` 用 `^` 后缀把 LR 加载到 **user bank**
（`WriteUserRegister(14, ...)`），而 `subs pc,lr,#4` 在同一 user 上下文必须用这个 user LR。
但端口的 `ReturnFromException` 用 `ctx.R14`（**SVC bank**，仍是 LoadContext 返回地址 0x02003740）
计算 target——**每次 context restore 都跳回切换桩，而非线程真实续跑点**。

这是整个线程切换失败的根本原因（此前所有 SAVEPIN/FIXCTXLINK/EXCPIN 都是在绕过这个 bug）。

### 修复（MM3_USERLR=1，默认关闭待验证）

在 `02003780 subs pc,lr,#4` 处用 `ctx.ReadUserRegister(14)`（user LR）算 target。
实测：
```
USERLR svcLR=0x02003740 userLR=0x02000BD7 target=0x02000BD3   ← FIXCTXLINK pin 值正确进入 target！
```

### 突破效果

USERLR + FIXCTXLINK + LENIENTDISP：
- `FUN_02000BC4 in lr=02000BD7 sp=027E3B28` —— 显示链**第一次通过正常 context switch 恢复**（非硬跳）
- `FUN_020249A8`（绘图）执行
- 但仍崩 `0xE3A02A00`（栈上代码值被当返回地址）——栈帧仍未完全对齐

### 附带修复

MM3_LENIENTDISP=1：显示寄存器 read-before-write 从抛异常降级为返回0
（真机行为，guest 常做 read-modify-write）。解决 `read display register before writing` 崩溃。

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。
这是一次真正的根因级修复（不是绕过），方向明确：在 USERLR 正确基础上对齐栈帧。

---

## 09:19+ USERLR 验证 + 栈帧平衡（剩余障碍）

### USERLR 修复验证

- USERLR 只影响 ARM9（代码在 funcs_3.cs），隔离测试确认不破坏注册字
  （0x37CA0 在 BASE / +USERLR / +LENIENT / +两者 下完全相同）
- 纯 USERLR 无硬跳时，显示链线程仍睡在等待队列（user LR 都是调度器值 0x02003329）
- LOSTWAKE 能唤醒它，但唤醒后不走 LoadContext 恢复

### 调度器流程（实测完整）

```
FUN_020034F8 选中 0x02113B70 → FUN_02003510 → FUN_02003118
  0x02003152 blx SaveContext → 返回 0x02003156
  0x0200317A blx LoadContext → subs pc,lr,#4 → target=0x02003153
  → ContinueAt 抛 yield → 循环
```

真机恢复后 target=0x02003153（SaveContext 返回点）继续调度器，是正常的。
端口在 USERLR 修复后能到达正确 target，但 yield 循环仍在。

### 唯一有效组合

USERLR + SAVERET + FIXCTXLINK=02000BD6 + LENIENTDISP：
- FUN_02000BC4 从 lr=0x02000BD7 **正常 context switch 恢复**（首次）
- FUN_020249A8 绘图函数**首次执行**
- 但崩 `0xE3A02A00`：FUN_02024F0C 的 `ldmia sp!,{r3-r5,pc}` 读到栈上代码值
  → C# 异常展开后 guest 栈帧不平衡（ThreadYield 展开了太多层，栈内容错乱）

### 下一步

栈帧平衡问题：ThreadYield 展开时 guest 栈上的返回地址与 C# 恢复后的调用链不一致。
需要在 context 保存时同步保存/恢复 guest SP 到正确帧（当前 SAVEPIN/PINSP 试过但偏移不对）。
或：绕过栈帧问题——让绘图路径不经过那个 ldmia（需要更精细的续跑点）。

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。

---

## 09:28+ 崩溃链定位 + SaveContext 时机问题

### 0xE3A02A00 崩溃链（MEMBADSTACK 精确定位）

```
FUN_020249A8(绘图) → FUN_020CC2E0 → FUN_0201F75C → FUN_02005790
FUN_02005790: 020057FC ldr r1,[r1]; 020057FE ldr r0,[r1]  ← 链表遍历读垃圾
```

FUN_02005790 入口 r0=0（NULL 资源表指针），遍历 `[r1]` 得到 0xE3A02A00 崩溃。
资源表 0x02113E34 实测全 0（未初始化）——又是 ctor 未跑完的后遗症。

### 最深层：SaveContext 保存时机

纯 USERLR（无硬跳）+ LOSTWAKE 时：
- LoadContext 调用 3 次
- 但 userLR 全是 0x02003329/0x02003157（调度器值），无显示链续跑点
- 线程 wake 后被 LoadContext 加载，恢复 target=0x02003153（调度器）→ 又回调度器循环

根因：SaveContext 在调度器 `blx 0x020036F8` 时被调用，保存的 LR 是**调度器地址**
（0x02003157）。真机上 OS_SleepThread 保存的应是**被切走线程的调用点**。
端口的 SaveContext 保存时机/上下文不对，导致线程恢复时永远"恢复成调度器状态"。

### 下一步

需要让 SaveContext 在保存线程 context 时，LR 字段写入线程的真实续跑点
（它在 OS_SleepThread 内的调用点，约 0x0200801A/FUN_020069E4 区域），而非调度器 LR。
这是 context 保存语义的根本修正，比硬跳更正确。

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。
新增 MM3_MEMBADSTACK/MM3_STACKTRACE（默认关）。

---

## 09:28+ 线程 context 保存路径混淆（最深层发现）

### USERLR 后重扫深层续跑点（仍失败）

USERLR 修好 context switch 后重扫 FIXCTXLINK 深层点（0x020080AE/0x02008022/
0x0200679A/0x02008126/0x0202D43A）——root 全部仍 0。因为 FIXCTXLINK 在 SaveContext 时
触发太早（root 初始化之前），这些点本身就是执行 root 初始化的代码，pin 到它们反而破坏流程。

### 线程 LR 字段写入路径（WATCH_STACK 决定性）

`[0x02113BAC]`（显示链线程 block+0x3C）被多次写 0x02003157：
```
FUN_020036F8(SaveContext) ← FUN_02003118 ← FUN_020034DC ← FUN_020098A4   ← ExitThread 路径
FUN_020036F8(SaveContext) ← FUN_02003118 ← ...                            ← 调度器路径
```

关键：这个线程的 context 被 **ExitThread 路径**（FUN_020034DC）和调度器路径**双重写入**，
两次都把 LR 存成调度器地址 0x02003157。但 TDUMP 显示线程 state=1（RUNNABLE）、在 ready 链表——
它是活的，不是退出的线程。

### 根本问题（收敛）

端口混淆了"睡眠线程的 SaveContext"和"退出线程的 SaveContext"——同一个 block 被多个路径写，
每次都覆盖 LR 为调度器地址。真机上只有线程真正切走时才保存 context，且保存的是
线程自己的续跑点（在 OS_SleepThread 内的调用点），不是调度器 LR。
结果：线程恢复时永远"恢复成调度器状态"（userLR=0x02003157 → target=0x02003153 → 回调度器循环）。

### 下一步

需要区分 SaveContext 的调用上下文：
- ExitThread 路径（FUN_020034DC）不该写活线程的 context
- 只有真正的线程切换才保存，且 LR 字段要写线程续跑点而非调度器地址

这是 context 保存语义的根本修正，需重构 SaveContext hook 或 FUN_020034DC 路径。

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。

---

## 09:28+ banked LR 架构问题（最深层根因）

### SAVEUSERLR 实验（决定性）

真机 SaveContext 流程：
```
02003718 mov r0,#0xd3
0200371C msr cpsr_c,r0     ← 切到 SVC
02003720 str sp,[r1,#0x40] ← 存 SVC SP
02003724 msr cpsr_c,r2     ← 切回原模式（用户）
0200372C stmia r1,{r0-lr}  ← 存当前模式(用户)的 r0-lr，其中 LR = 线程真实续跑点
```

假说：端口在 0200372C 存的是 ctx.R14（SVC_LR=调度器 0x02003157），
应为原模式的用户 LR。加 MM3_SAVEUSERLR 用 `ctx.ReadUserRegister(14)` 替代。

实测：`SAVEUSERLR svcLR=0x02003157 userLR=0x02003157` —— **两个 bank 的 LR 都是调度器值**。

### 结论（架构级根因）

端口的 RecompContext 用单个 ctx.R14 模拟所有 CPU 模式的 LR，切换 SaveContext/LoadContext
时把 SVC_LR 和用户 LR 混成同一个值（都是调度器地址 0x02003157）。

真机上进入 SVC 前，用户 LR = 线程在 OS_SleepThread 内部的调用点（真实续跑点 0x0200801A 区域），
SVC LR = 调度器地址。两者必须分开。端口没有正确的 banked LR 管理：
- 进入 SVC 时没把当时的用户 LR 存入 bank
- 所以 SaveContext 存错值，LoadContext 恢复错值
- 线程恢复永远回调度器 → 显示链无法续跑

这解释了从项目开始到现在所有线程恢复问题的**共同根源**。

### 下一步（真正的重构方向）

需要在 RecompContext 实现正确的 banked LR：
- CPSR 模式切换到 SVC 时，把当前 LR 存入 user bank
- 切回用户模式时，从 user bank 恢复 LR
- SaveContext 存当前模式 LR，LoadContext 用 `^` 恢复用户 bank LR

这是一次针对 CPSR 模式切换 + banked register 的架构重构，不是加开关能解决的。
USERLR（恢复侧 subs pc,lr,#4 用 user LR）已验证是正确方向，保存侧需配套。

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。

---

## 09:44 认知修正：banked LR 不是 bug，是端口执行模型限制

### 推翻 banked LR 假说

深入核对 NitroSDK SaveContext/LoadContext 的 block 布局：
```
block+0x00 = CPSR (str r2,[r1],#4，r1 随后 +4)
block+0x3c = r14 SVC LR = 0x02003157 (stmia r1,{r0-lr}，r14@+56)
block+0x40 = 0x02003740 (str r0,[r1,#0x3c]，SaveContext 返回地址)
```

LoadContext:
- `ldr lr,[r0,#0x3c]`（r0=block+4）读 block+0x40 = 0x02003740 → SVC LR
- `ldmia {r0-lr}^` 读 block+0x3c = 0x02003157 → user LR
- `subs pc,lr,#4` → target=0x02003153

**真机的 user LR 也是 0x02003157（调度器），target 也是 0x02003153** —— 这不是 bug。
线程恢复本来就该跳回调度器，调度器检查 r0=1（SaveContext 双返回语义）后继续，
最终回到线程。SAVERET 跟 LR 到调度器是**对的**。

实测确认：LoadContext 恢复时 r0=0x00000001、r1=0x02113B74（线程块）——双返回语义正确。

### 真正限制（执行模型级）

真机没有 C# 栈：跳到 0x02003153 后**继续执行**调度器代码，走完 SaveContext 返回1 路径。
端口每次 guest 跳转都是 C# 函数调用，context switch 时 ThreadYield 异常展开所有 C# 帧，
跳到 0x02003153 后无法"继续执行"原来的调度器栈——只能靠 SAVERET 重新 RunFrom，
而 RunFrom 从函数入口重建的栈与 guest 期望的"调度器执行中"状态不一致。

这是重编译执行模型的根本限制：异常展开 + 重新进入 无法完美模拟 CPU 的连续执行。

### 下一步（现实方向）

不再试图"修对" context switch（真机行为已确认端口数据是对的），而是接受这个模型限制，
用 guest fiber（GuestFibers.cs，用真正的 CLR fiber 保留 C# 栈）或其他保持栈连续性的机制，
让 context switch 不展开 C# 栈。此前 MM3_FIBER 开关存在但被 CLR 栈守卫限制。

### 状态

基线健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归。

---

## 09:44+ 最终技术结论：执行模型限制（SCHEDSTACK 决定性证据）

### SCHEDSTACK 决定性证据

在 FUN_02003118 入口打印 r0==1 时的 C# 调用栈：

第一次（正常启动）：
```
FUN_02003118 ← FUN_020034DC ← FUN_020098A4 ← FUN_02003C38...   （完整 guest 调用链）
```

第二次（SaveContext 返回1，线程恢复后）：
```
FUN_02003118                                    （只有自己一层！C# 栈是空的）
```

这证明：真机上 SaveContext 返回1 后，从原调用栈的 `blx SaveContext` 处**继续**；
但端口的 ThreadYield 异常把所有 C# 帧展开了，恢复时只能从 RunFrom 重新进入，
**guest 调用上下文丢失**——调度器以 r0=1 进入但站在错误的栈上，无法正常走完切换。

### 为什么所有方案都失败（统一解释）

- SAVEPIN/FIXCTXLINK/EXCPIN 硬跳：绕过栈问题但跳过初始化/破坏栈帧
- STACKCHAIN 影子链：恢复的是 idle 线程，不是睡在别的 block 的显示链线程
- USERLR/SAVEUSERLR：数据是错的假说，实测真机端口行为一致，已推翻
- Fiber（MM3_FIBER）：正确的架构方向，但 Windows Fiber API 与 .NET GC 冲突 → 段错误（exit 139）

### 根本结论

这是**重编译器执行模型的架构限制**：用 C# 函数调用模拟 ARM 指令流 + 用异常模拟线程切换，
无法保真地实现 CPU 的"连续执行 + context switch 后原栈继续"语义。
要根治必须二选一：
1. **CPS（Continuation-Passing Style）重写**：每个 guest 函数返回 continuation，不用 C# 栈 —— 重编译器级重写
2. **真正的协程/栈切换**：.NET 上没有安全的栈切换 API（Windows Fiber 与 GC 冲突）

### 已交付（真实、可验证）

- USERLR/SAVEUSERLR 等实验代码（默认关闭，无基线影响）
- MEMBADSTACK/SCHEDSTACK/STACKTRACE 等诊断开关
- 从"完全不明"定位到"执行模型架构限制"的完整因果链
- 基线始终健康：注册字 0x37FF0、非法跳转 0、构建通过、无回归

### 诚实声明

未能产出正常显示游戏画面的版本。这不是调参问题，而是需要重编译器架构级改造
（CPS 或等价的栈保真机制）才能解决。在单次会话内无法安全完成这种改造。
