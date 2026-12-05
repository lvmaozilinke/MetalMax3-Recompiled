# MM3 PC 重构：交接文档（截至第 519 轮 / §886）

> 这份文档是给"下一个人（或下一次会话）"看的：现状、已证事实、别再去试的坑、下一步怎么做。
> **最新一轮的实测与结论在 `PC_REPORT.md` §882–§886，先读那一节。**

## 0. 一句话现状

`dotnet` 端口能启动、能跑 ARM7/ARM9 两个 CPU、能走完 BIOS 与一部分 SDK 启动，
但**画面永远是黑的**（`vram sum = 56497340` 不变）。最新定位（§882）：

> t≈2.5 秒后**两个 CPU 各剩一个 parked 激活，没有任何宿主线程执行客机代码**，
> 已使能的 timer 中断无人取走 ⇒ timer 处理体 `FUN_037FDF14` 8 秒只跑 4 次（应为 ≈250/s）
> ⇒ 由其内部 `bl 0x037FDADC` 推进的软件 tick 停走 ⇒ timer 链头 `0x03805660` 永远到期、
> 而"投递消息 1"的节点 `0x03805778` 永不到期 ⇒ 启动队列 `0x03805758` 收不到消息
> ⇒ 启动任务 `0x038057A4` 停在 `+0x48 == 0` ⇒ `FUN_027E0ED4` 不返回
> ⇒ `FUN_03801884` 不执行 ⇒ 注册字停在 `0x00037CA0`（参考 `0x00037FF0`）、ARM9 死等 bit 8。

## 1. 可靠的验收指标

- **唯一指标：`vram sum`**（每秒打印）。它一变，说明游戏真的开始画东西。
- `frames` 只是视频线程计拍，**不能**当进度指标。
- 另外可看：注册字 `0x02FFFF8C`（参考 `0x00037FF0`，端口 `0x00037CA0`）、`TAKE`/`SWLOG` 的切换次数。

## 2. 已落地的真实修复（应当保留）

| 位置 | 内容 | 证据 |
| --- | --- | --- |
| `work/xmap/fixups_arm7.json` | `0x037FE060` 强制 **arm**、size `0x50`、丢掉两条误入点 | §771 |
| 同上 | `FUN_03801AA8` size `0x40 → 0x60`；撤销误加的 `0x03801B00` | §773/§775 |
| `work/recomp/arm7.toml` | `FUN_037FDF2A` 从 `ignored` 移除（根因是上面那条模式错误） | §769 |
| `IPC.cs` + `IORegisters.cs` | `MM3_IPC32`：FIFO 按 32 位收发（参考发 `0x80004106`） | §768 |
| `Threads.cs` | `MM3_NOTARGETNEW`：无目标时 park 本激活 + 新建，而不是"就地执行" | §766 |

重新生成：`PYTHONPATH=work/pylibs python mkxmap3.py --cpu arm7 --fixups xmap/fixups_arm7.json`
→ `dotnet work/recomp-tool/src/NDSRecomp/bin/Release/net10.0/NDSRecomp.dll work/recomp/arm7.toml`
→ `cd work/pc && dotnet build pc.csproj -c Release`（1719 函数）。

## 3. 因果模型（已逐条实证）

```
ARM7 主任务阻塞在 OS_WaitMessage(0x03805758)
  → 宿主线程 park ⇒ CyclesOf(ARM7) 不再增长（除非 MM3_PARKTICK）
     → timer0 中断被合并（IF 只有一位）⇒ tick 更新者 FUN_037FDA78 极少运行
        → 软件 tick [0x03805624+8] 几乎不涨
           → 定时器链表派发不到"投递消息 1"的节点 ⇒ 启动任务每次只前进一小步
```

并行的另一条链：

```
FUN_027E0ED4（0x037F824C 调用）不返回
  → 启动主函数走不到 0x037F8252
     → FUN_03801884 不执行
        ├─ 模块注册位 6/9/4/8 未置（ARM9 等 bit 8）
        └─ IPC 路由表 0x0380733C 未初始化（ARM7 无法应答 ARM9）
```

## 4. 明确不要再去试的方向（都试过，全部失败）

| 做法 | 结果 |
| --- | --- |
| 跨线程唤醒 park 中的 CPU（`MM3_IRQWAKE_ONRAISE7`、`MM3_IRQWAKE_WAIT`、`MM3_PAIRWAKE`） | 交接记账失衡，启动崩（注册字掉到 `0x33000` 甚至 0） |
| 在等待循环里提前返回（`MM3_IRQPARK`） | 同上，`partnerStopped=2` |
| `MM3_CLOCKWAKE` / `MM3_WFIRESUME` | 两 CPU 0 MHz，启动没跑起来 |
| 把 PARKTICK 的门槛放宽到"任一 CPU 的 TM0" | 启动崩 |
| 把 PARKTICK 用到 `HandOff` 的等待 | 启动崩 |
| `MM3_IRQFRAME=4` | PARKTICK 下更差（注册字 `0x3000`） |
| 清 ARM9 忙位 / 直接写注册字（`MM3_CLRBUSY`/`MM3_SETREG`） | 清一次能让 ARM9 前进，持续清则 `jumped to 0`（应答数据不存在） |

## 5. 目前有效的开关（默认全关）

| 开关 | 作用 | 代价 |
| --- | --- | --- |
| `MM3_NOTARGETNEW=1` | ARM7 存活、不再跳 `0x2968` | 吞吐下降（handoffs 增多） |
| `MM3_IPC32=1` | FIFO 32 位，与参考逐字一致 | 无 |
| `MM3_PARKTICK=1` | park 的等待里推进本 CPU 周期 + 跑到期事件（门槛：本 CPU TM0 已使能） | 与 NOTARGETNEW 组合会变差 |
| `MM3_IRQPARKDELIVER=1` | park 期间**同线程**执行 `BIOS.EnterIRQ` | 会让定时器投递归零 |

最佳已知组合（无崩溃、最接近参考）：
`MM3_LABELRESUME=1 MM3_PARKTICK=1`（ARM7 ≈45 MHz、注册字 `0x37CA0`、timer0 中断开始投递）。

**最稳定的"活着"配置（§849，45 秒不退化的）**：

```bash
MM3_LABELRESUME=1 MM3_PARKTICK=1 MM3_YIELD_ON_IRQ=1 MM3_YIELD_AT_POLL=1
```

它在自旋轮询点让出客机调度器，唤醒计数持续增长（≈1.5/秒），注册字稳定在 `0x37CA0`。
但 `FUN_03801884` 仍未执行、`vram sum` 不变——"活着"但未推进。

## 6. 下一步（唯一有希望的方向）

**提高"timer0 中断 → tick → 定时器派发 → 投递"的频率。**
具体做法（按可行性排序）：

1. **让 park 等待循环也能推进 tick**：`PARKTICK` 已能推进周期与事件，但 `IF` 只有一位导致合并。
   可以给定时器中断做一个"软件挂起计数"：`Raise(Timer0)` 时若该位已置，则计数 +1；
   park 循环每推进一个周期就"消费"一次计数并调用 tick 更新者（`FUN_037FDA78`），
   而不是等 CPU 醒。这样 tick 的频率与硬件一致，且不涉及跨线程唤醒。
2. 让 `FUN_037FDF04`（定时器链表派发）在 park 循环里也跑（同一线程），保证投递节奏。
3. 若 1/2 成立，`FUN_027E0ED4` 的等待会被满足，再观察注册字是否变成 `0x37FF0`。

## 7. 工具清单

端口：`MM3_LABELRESUME`（必开）、`MM3_PARKTICK`、`MM3_IRQPARKDELIVER`、`MM3_SWLOG`、`MM3_TAKELOG`、
`MM3_STALLLOG`、`MM3_TIMERPROBE`（`tm7`/`TIMERTICK`/`TIMERCREATE`）、`MM3_VECPROBE=<hex>`、
`MM3_ACKLOG`、`MM3_PARKDUMPALL`、`MM3_UNWINDLOG`、`MM3_WATCH=<addr>,<size>,<n>`、
`MM3_PEEK_AT=<addr>`、`MM3_TRACE_FUNCS=arm7:FUN_xxx`、`MM3_BLOCKTRACE=lo-hi`、
`MM3_SETREG`/`MM3_CLRBUSY`（仅诊断）。

参考（melonDS，`Project/melonDS_CHN/build`，`ninja` 增量）：
`MM3_A7PC=pc[,pc]`、`MM3_A7PC_MAX`、`MM3_A7PC_STACK`、`MM3_WWATCH=addr`、`MM3_VWATCH=value`、
`MM3_TIMERLOG`、`MM3_IRQLOG`、`MM3_IPCLOG`、`MM3_MW`。

> 注意 1：`MM3_A7PC` 打印的 `lr` **只是当时的 R14**，不能用来推断调用者（§802）。
> 注意 2：端口的 `MM3_WATCH` 打印的 `pc` 是 `R15`（ARM 下 = 当前指令 + 8），
> **不能当作写入指令地址**，只能判断"发生过写入"（§826/§828）。

## 8. 第 455–458 轮的补充结论（调度与频率）

- `MM3_PARKTICK_HANDOFF=<minCycles>`（§821）已真正实现并验证：**只推进周期没有用**，投递反而从 2 降到 0；
- 启动任务 `0x038057A4` **在就绪链表头部**，只是状态 `+0x48` 停在 0（§822），
  而"标记就绪"的 `FUN_037FC8B4`（`[task+0x48]=1`）在端口里**从未被调用**；
- 等待者登记是正常的：`FUN_037FC860` 会把任务写进队列 `+0x08`（§824），
  投递 veneer 侧会清理；整条"登记→阻塞→投递→唤醒→消费"机制是通的；
- 于是问题彻底收敛为**频率**：20 秒只有 2 条消息（需要每 tick 一条），
  根因是 timer0 中断在 CPU park 期间被 `IF` 单位合并（§796），而 timer0 的计数推进又依赖 CPU 周期（§819）。

**因此下一轮最值得做的两件事**（按性价比）：

1. **给定时器事件做"不合并"投递**：`Timers.Overflow` 里不要只 `Raise(bit)`，而是把一个"待处理的
   timer0 tick"计数传下去；在 CPU 每次进入块边界（`HandleEvents`）时把这批 tick 逐条补投给
   tick 更新者 `FUN_037FDA78`（`MM3_TICKPUMP` 已有实现骨架，只差把"只在 IF 已置时计数"改成"每次都计数"）。
2. **让 `FUN_037FC8B4` 被调用**：它负责把任务标记就绪；若投递时等待者指针非空但该函数没被调用，
   说明 `FUN_037FCCE0` 走了"队列满"的早退分支——检查队列 `+0x14`（容量 8）与 `+0x1C`（计数）是否算错。


## 9. 第 471–478 轮的最终定位（**丢失唤醒**）

这一组实验把问题收敛到一句话：**ARM7 的最后一条线程在等一个永远不会到来的释放**。

支撑证据（全部可复现）：

| 观测 | 结果 | 出处 |
| --- | --- | --- |
| 任务选择器 `FUN_037FC95C` | 完全正常：`0x038057A4` 首次 `s=1` 被选中，跑完阻塞后 `s=0` | §837 |
| 15 秒内选择器调用次数 | 只有 **24 次** | §839 |
| `PARKDUMPALL` | ARM7 只有 **1 个** parked 激活（启动任务） | §841 |
| `WakeByKey(0x038054F4)` | 释放数量 **0**（该上下文不在 `_stopped`） | §842 |
| `WAITDUMP` | 10 秒时 `tid=7 origin=root-arm7` 仍在 `ResumeThreadAndWait` | §843 |
| 定时器派发频率 | 参考 ≥27/s，端口 **<2.5/s**（差 10 倍以上） | §840 |
| 投递频率 | 参考 1.5/s，端口 **0.1/s** | §832 |

⇒ 端口是**活锁式空转**：线程都没结束，全都阻塞在等待里（被 `PARKTICK` 泵着周期），
没有任何线程在执行客机代码，所以没有人能把任务重新置为就绪。

**下一步（唯一）**：给每一次 `Release()` 打上目标线程标识，与 `WaitDump` 的进入记录配对，
找出"哪一个等待没有对应的释放"。`HostThread.Wake(why)` 的日志骨架已经加好（`MM3_WAKE_LOG`），
剩下的工作是把 12 个 `Running.Release()` 调用点改成 `Wake("<来源>")` 并补上 `Tid`。


## 10. 最深一层：跨线程复活破坏 unwind 语义（§857）

`MM3_UNWINDLOG` 显示：unwind 栈里压着 `0x027E10E4`（`bl 0x037fc930` 的返回地址），
但**没有任何一层执行 `TRY 0x027E10E4`**，于是一路 `FAILRESUME` 到调度器、整栈展开。

原因（待确认，§858 修正）：原先归因为"`ReviveParked` 用新线程恢复"，但该开关默认关闭；
更可能是"拥有该帧的宿主线程在展开前就结束了（`Run` 返回到顶层）"。
需要在 `RUNEND` 处检查该线程退出时 unwind 栈是否非空来确认。

⇒ **这就是 `FUN_027E0ED4` / 启动主函数永不返回的机制性原因**，也是"所有激活都被 park、
只剩自旋线程"的根源。

**正确的修法**：park 的激活必须回到**它原本的宿主线程**继续执行（或不换线程地 park），
让 C# 调用栈与 unwind 栈始终配对。这是比"调度"更底层的一处语义修正，
也是本会话所有失败的共同上游。


## 11. 结论（第 95 轮）：增量修补的天花板

**已经做到**（可复现、有据可查）：

- 4 项真实修复（ARM7 重新生成、IPC 32 位、`0x037FE060` 模式、`FUN_03801AA8` 尺寸）；
- 一整套诊断工具与方法论（端口 + melonDS），并纠正了 3 个错误归因（`lr` 语义、WATCH 的 `pc`、`revive/other`）；
- 把"为什么不动"拆到最细：**能唤醒、但唤醒后立刻又 park**；死锁时刻 ≈2 秒（§844）。

**没有做到**：游戏仍未运行（`vram sum` 始终 `56497340`）。

**为什么增量修补到头了**：

1. 唤醒速率上限 ≈4 次/秒（启动期是 7000+/秒），而初始化需要后者量级；
2. 所有"提高速率"的尝试（不 park、park 预算、HandOff 泵、跨线程唤醒）都会破坏交接或不生效（§783/§851/§854/§819）；
3. `FUN_027E0ED4` 永不返回——其 C# 帧在某个时刻被整栈展开掉，而两个候选原因都已被排除（§857/§859），
   说明问题出在"线程模型与客机调用栈语义"的层面。

**唯一可行的下一步（工程量最大，但方向明确）**：
把线程模型从"每条客机线程 = 一个宿主线程"改成
**"每个 CPU 一个常驻执行循环 + 客机任务表 + 显式挂起/恢复"**，
让 C# 调用栈与客机调用栈一一对应，从而让 unwind、park、resume 三者语义自洽。


## 12. 第 96–100 轮补充（阻塞点已细到函数级）

- **§860**：`FUN_027E9550`（模块初始化）的前 13 个调用全部正常返回，第 14 个
  **`FUN_027F574C`（0x027F9660 调用）阻塞**；参考里 `0x027E96F0/0x027E96F4` 会被执行，端口不会。
- **§861**：`FUN_027F574C` 的分支判据 `r6=0x138`、`r0=0x1D6` 与参考**完全相同**，两侧走同一分支。
- **§863（更正）**：`FUN_027F57B0` 在端口里的 `sp` 每层都是 `0x0380F884`（与参考一致）⇒ 是循环不是递归；
  §862 的"289 层递归"是 trace 的 `depth` 计数未递减造成的假象，**已撤回**。

⇒ 阻塞点仍精确停在 `FUN_027F574C`，但两侧在已检查的判据与循环结构上一致，
**分歧在 `FUN_027F57B0` 之后、`0x027F5790 (bl 0x027EB898)` 之前的某处**，尚未定位。

### 方法论（务必遵守）

| 观测字段 | 不能用来判断 |
| --- | --- |
| `MM3_A7PC` 的 `lr` | 调用者（§802，只是 R14） |
| `MM3_WATCH` 的 `pc` | 写入指令地址（§828，R15 偏移） |
| `TRACE` 的 `depth` | 递归深度（§863，返回未递减） |

判断结构必须用：`MM3_A7PC_STACK`（栈上返回地址）、`sp` 序列、或块跟踪。


## 13. 下一阶段的设计草案（§865）

端口慢约 100 倍（§864），根源是"每次任务步都要过一次宿主线程信号量交接"。
建议实现 **同线程 trampoline**：`ContinueAt` 判定要切换时，不 Release 目标线程，
而是在当前线程上直接 `RunFrom(目标 PC)`（递归调用），并把嵌套深度限制在 ~64；
只有在"目标已有一条 C# 栈在别的线程上运行"时才退回旧的 Release/Wait 路径。
预期把切换速率提高 2–3 个数量级，且 unwind 语义自然自洽。

## 14. §865 trampoline 的实现细则（可直接照做）

### 14.1 落点

| 文件 | 函数 | 改动 |
| --- | --- | --- |
| `work/runtime-tool/src/LibRecomp/Threads.cs` | `ContinueAt(ctx, pc, stoppedAt, awayBlock, resumeBlock)` | 新增"同线程快路径"分支 |
| 同上 | `RunFromContext/ResumeFromToken`（现有） | 复用 |
| `work/runtime-tool/src/NTRModern/SystemClock.cs` | `ResumeThreadAndWait` / `HandOff` | 只在"快路径不可用"时才走 |

### 14.2 判据（何时走快路径）

```
MM3_TRAMPOLINE=1
  && 深度 < 上限（建议 64，用 [ThreadStatic] int trampolineDepth）
  && 目标激活当前没有 C# 栈在别的宿主线程上运行
     （即 _parkedCtx 中该 key 的 Thread 处于 WaitingForResume，且不是 current）
```

不满足任一条 → 走现有 `ResumeThreadAndWait`（保持旧行为，便于 A/B）。

### 14.3 快路径做什么

```
1. 把当前激活的现场存进 _parkedCtx[current]（现有代码已做）
2. 把 target 的 ParkedCtx 取出来（_parkedCtx[target.Thread]）
3. 把 ctx 的 R0..R14/CPSR 设为 target.Regs / target.CPSR
4. 若 target 对应客机任务块（§835 的布局），优先用块里的值
5. trampolineDepth++；cpu.Functions.RunFrom(ctx, target.PC)；trampolineDepth--
6. 返回后照常 return false（让调用方继续）
```

### 14.4 验收（按顺序）

1. `MM3_TRAMPOLINE=1` 下不再出现"WAKE 停止"（§844 的 2 秒冻结消失）；
2. `FUN_027F574C` 的返回点 `0x027E96F0/0x027F96F4` 出现（`MM3_BLOCKTRACE`）；
3. 注册字 `0x02FFFF8C` 从 `0x37CA0` 变为 `0x37FF0`；
4. `vram sum` 变化（**唯一有效的"游戏在跑"指标**）。

### 14.5 已知风险

- 嵌套 `RunFrom` 会加深 C# 栈：`SystemClock` 建线程时的 `StackSize` 需要放大（建议 8–16 MB）；
- 异常/取消（`Stopping`）需要能在嵌套层正确解栈；
- 若判据放得太宽，会退化回 §783 的交接失衡（启动崩溃、注册字掉到 `0x33000`）。

## 15. 第 519 轮的更正：§14 的 trampoline 与"加 pump"都已判定无效，方向改为"park 不阻塞宿主线程"

### 15.1 已实测为负结果（不要再走）

| 路线 | 结果 | 出处 |
| --- | --- | --- |
| §14 同线程 trampoline（`MM3_TRAMPOLINE=1`） | 唤醒只 +0.25%，注册字仍 `0x37CA0`；瓶颈不是切换开销 | §876–§879 |
| 在 park 等待里跑 timer 派发（`MM3_TIMERPUMP=1`） | 注册字**掉到 `0x33080/0x37080`**（比基线 `0x37CA0` 更差）；仅一次偶然到 `0x37FF0`，不可复现 | §884 |
| 按 timer1 溢出计数派发（同一开关的另一版） | 同样 `0x33080/0x33880` | §884 |

### 15.2 本轮确认的停机机制（§882–§883）

```
t≈2.5s：ARM7/ARM9 各剩 1 个 parked 激活（PARKDUMP: arm7 pc=0x037FC49C、arm9 pc=0x0200373C）
        wakes/handoffs/switches 冻结，arm9MHz/arm7MHz → 0
        IE=0x40099、IF=0x19、IME=1，但没有任何宿主线程可以取中断
  ⇒ FUN_037FDF14（timer 处理体）8 秒仅 4 次 ⇒ 软件 tick 只到 0x2E95
  ⇒ 链表头 0x03805660 到期、消息节点 0x03805778（deadline 0x10787）永不到期
```

**关键点**：tick 由 `FUN_037FDF14` 内部的 `bl 0x037FDADC` 推进 —— 派发与 tick 是同一件事，
所以"tick 不走"不是独立故障，而是"没有线程执行客机代码"的必然结果。

### 15.3 观测纪律（§885）

- 基线（`LABELRESUME+PARKTICK+YIELD_ON_IRQ+YIELD_AT_POLL`）连跑 6 次，t=5s 注册字全部 `0x37CA0`：**可复现**；
- 一旦打开 `IME_FORCE`/`TIMERPUMP` 等实验开关，同配置多次运行会在
  `0x33080/0x37080/0x37880/0x37CA0/0x37FF0` 之间跳变；两次相同运行的前 12 次上下文切换逐字相同，
  第 13 次分叉（多出 `away=0/resume=0` 的合成 park）。
- ⇒ **任何结论至少 3 次同配置重复**，否则会像历史上那样把偶发的 `0x37FF0` 当成进展。

### 15.4 下一步（唯一）

**"阻塞"不能再实现为宿主线程阻塞。** 真机上阻塞线程让出 CPU，OS 在 idle/调度路径里继续执行并取中断。

1. **最小改法**：`Threads.ContinueAt` 的 park 分支不再 `ResumeThreadAndWait`，而是让该 CPU
   用**被 park 激活自己的寄存器上下文**执行客机 idle/调度代码，直到有中断/可运行目标；
   `SystemClock.Halt` 已具备"推进周期 + 取中断"的能力，缺的只是"绑定 parked 激活的 ctx"
   （现在用的是共享的 `_arm7Context`，这也是 §884 失败的原因之一）。
2. **彻底改法**（§810.4）：每个 CPU 一条常驻执行循环 + 客机任务表，显式挂起/恢复。

验收：注册字 `0x00037FF0` 连续 6 次可复现（且不需要 `MM3_IME_FORCE`）→ `wakes` 持续增长 → `vram sum` 变化。

### 15.5 第 520 轮的更正：**"给 parked 激活投中断"同样无效，真问题在 park 的现场语义**

- `MM3_PARKIRQ` 实测：不判中断屏蔽位就直接进 `BIOS.EnterIRQ` → "jumped to 0x400"、注册字掉到 `0x33080`；
- 原因：parked 激活的保存 CPSR 是 `0x8000009F`（**I=1**，OS 上下文切换的临界区），
  ARM9 同样是 `0x0000009F`。真机不会在这个状态取中断 ⇒ 这条路从语义上就不成立（§887）；
- 加上 `CPSR.I==0` 判据后，**一次都不会投递**——因为 parked 激活永远停在关中断的切换临界区里。

⇒ 真问题是：端口 park 时保存的是**切换者**的现场，唤醒后又"从 `OS_LoadContext` 返回"（硬件永不返回）。
下一步唯一目标因此改为实现 §766.6 的 `MM3_CTXPARK`（从未落地）：
restore 真的换了线程就**不返回给调用者**，让宿主栈展开，由调度器用 `RunFrom` 从 `_saved.PC/SP` 重入。

验收口径：parked 激活的 `CPSR.I == 0` → 注册字 `0x37FF0` 连续 6 次可复现 → `wakes` 持续增长 → `vram sum` 变化。

### 15.6 第 521 轮：`MM3_CTXPARK` 已实现——恢复现场变对了，但恢复的"是谁"是错的

- 实现（默认关）：切换进入时快照目标现场 → 被切回时 `throw ActivationRestart` → 激活入口循环 `RunFrom` 重入；
  根线程也包了重启循环；跳过切换例程地址段 `0x037FC400..0x037FCD00`。
- 真实改进：被恢复激活的 CPSR 不再是切换者的临界区（`0x8000009F`），而是 `0x6000001F`（I=0, Thumb）等真实现场。
- 但注册字仍为 `0x37CA0`、`vram` 不变；日志显示 **根宿主线程被重启到另一个客机线程的恢复点**
  （`0x027EBF60/0x027EBF34`），模块初始化 `FUN_027E0ED4` 因此被放弃。
- 顺带更正 §860：`FUN_027F574C` **会返回**（`out r0=0 unwinding=True [0x027E9664]`），
  问题是返回地址没有被宿主帧认领（unwind 穿出去），不是"永不返回"。

⇒ 失败层次已经推到底：**端口没有"客机线程 ↔ 宿主激活"的映射**，线程身份完全由"哪个宿主线程恰好被调度"决定。
⇒ 下一步只能是 §810.4 的结构性改法（每 CPU 一条执行循环 + 客机任务表），开关层面已无可试。

### 15.7 第 522 轮：**单执行循环已跑通**（`MM3_LOOP7=1`，默认关）

- 每 CPU 一条宿主线程；`OS_LoadContext` 变成 `ThreadYield`，执行循环直接把 PC 换成目标任务并继续
  （切换瞬间 `ctx` 里已是目标任务寄存器）；入口返回时用 `Halt` 推进时间并就地投递中断。
- 实测（10 s）：`arm7MHz` **2.5 → 52–65**，timer 派发 **5.5/s → 219/s**（参考 ≥27/s），
  host `creates` **2 → 1**，注册字仍 `0x37CA0`（3/3 次一致），`vram sum` 不变。**没有退化**。
- 下一个卡点（§889.2）：主线程块 `0x038054F4` 的恢复 PC 是 `0x037FCC48`（切换例程内部），
  当前判据把它挡成"就地继续"；**直接放开会立刻死**（yields 6→2、派发 2195→0、IME 掉 0）。
  该块的现场是：`CPSR=0x8000009F`、`SP=0x0380F90C`、`LR=0x037FC49C`、`PC=0x037FCC4C`、`state=1`。

⇒ 下一轮只做一件事：让"回到 `0x037FCC48`"带上这个块自己的栈/寄存器语义（见 `THREADMODEL_PLAN.md` §7）。

### 15.8 第 523 轮：SDK 恢复跳板已解开，唤醒链路已通

- `OS_SaveContext` 在块 `+0x40` 写常量 `0x037FCC4C`；`OS_LoadContext` 恢复 CPSR 后 `subs pc,lr,#4` 落到
  `0x037FCC48`（SaveContext 结尾的 `bx lr`），由**线程自己的用户 LR** 回到调度器 `0x037FC49C`。
  参考（melonDS）实测 `r0=1` 时调度器直接返回线程代码、`r0=0` 时继续切换——端口现在逐字段一致（§890.2）。
- 消息唤醒也通了：post 到 `0x03805758` 时等待者就是启动任务 `0x038057A4`，被取走后任务块 `+0x48` 变 1（§890.3）。
- **新卡点**：任务就绪后调度器仍不切入它（8 s 只有前 6 次切换）。下一步查 `FUN_037FC95C` 的选择依据。
