# MM3 explicit Guest Scheduler 集成设计（只读审计，2026-11-24）

**本轮严格只读：** 未修改任何源码、生成代码、固件或运行时行为；未注入 bit3、未强制唤醒；未把普通 Yield 当调度器，未把普通 Call/Return 当 SaveContext/RestoreContext。
证据来源：解密 ARM9 `dsd/extract_ok5/arm9/arm9.bin`、`recomp/RecompiledFuncsBxYield`、`recomp-tool` 生成器源码、
`runtime-tool/src/LibRecomp`、生产 void 路径 `MM3_FLAGLOG` 日志、L1 explicit 运行日志。

**证据等级：** 【E1】运行直接观测 ｜【E2】静态精确（镜像字节/生成代码 + 地址）｜【E3】静态推断 ｜【E4】未知。

---

## 0. 结论摘要

Guest 调度由三层组成，必须分开处理：

| 层 | 内容 | 归属 | 当前状态 |
| --- | --- | --- | --- |
| **策略层** | 选哪个线程：就绪队列、state、优先级、睡眠对象 | Guest 代码 `FUN_02003118` / `FUN_020034F8` / `FUN_02002FD8` | 已在镜像里，逻辑完整；explicit 从不执行 |
| **机制层** | 上下文保存/恢复与二次返回：`FUN_020036F8` / `FUN_02003744` | Guest 代码 + CPU 上下文布局 | explicit 完全没有对应机制 |
| **执行层** | 每个 Guest task 的显式帧栈 | `ExecBridge` / `ExecDriver` | L1 已按 GuestBlock 隔离，但没有“切换”入口 |

**两个独立缺陷（必须同时修）：**

1. **`returns_twice_funcs` 的裸 Yield 把三个函数的函数体整体跳过**：
   `FUN_02003460`（OS_SleepThread）、`FUN_02008114`（一次性初始化）、`FUN_02007FF0`（创建事件线程 + 设置 `[0x02115C18]` + 注册作业回调）。
   证据：全量生成代码中找不到任何 `ExecResultKind.Call` 指向这三个地址，只有三个 `Yield` 调用点；
   解密镜像中也没有 `0x02007FF0/0x02007FF1/0x02008114/0x02008115` 的函数指针字面量【E2】。
2. **没有 Guest 上下文切换机制**：即使调度器执行，`SaveContext` 的“二次返回”和 `RestoreContext` 的“切到目标帧栈”在 explicit 中无表达。

**设计原则：Guest 代码保留调度策略，Bridge 只实现上下文切换机制。**
也就是：把 `OS_SleepThread` / `FUN_02003118` 作为**普通 Call 真正执行**；只把 `SaveContext` / `RestoreContext`
作为**两种新的执行结果**交给 Driver 处理。不要重写 Guest 调度器。

---

# 一、Guest 调度器审计（任务 A）

## 1.1 数据结构（线程/上下文块 = GuestBlock）

每个 Guest 线程就是一个“上下文块”，同时也是调度节点。字段（全部来自生成代码）【E2】：

| 偏移 | 含义 | 证据 |
| --- | --- | --- |
| +0x00 | CPSR（保存时） | `FUN_020036F8 @0x02003714` |
| +0x04..+0x3C | r0..r14（保存时） | `0x0200372C stmia r1,{r0-lr}` |
| +0x38 | 用户态 SP | `FUN_0200368C @0x020036A4` |
| +0x3C | 用户态 LR | `0x0200372C` 的 r14 槽 |
| +0x40 | 恢复链接（`lr` 来源） | `FUN_020036F8 @0x02003734` 写 `0x02003740`；`FUN_0200368C @0x02003690` 写 `entry+4` |
| +0x44 | SVC SP | `FUN_020036F8 @0x02003720` 写 `[r1+0x40]`（r1=block+4） |
| +0x48..+0x62 | 硬件状态（DMA/IRQ 寄存器快照） | `FUN_02008130` / `FUN_02008170` |
| +0x64 | 线程状态：0=睡眠，1=可运行，2=跳过保存 | `0x02003480`、`0x0200314A`、`0x020034E8` |
| +0x68 | 就绪队列 next | `FUN_020034F8 @0x020034FE` |
| +0x70 | 优先级 | `FUN_02002FD8 @0x02002FEA` |
| +0x78 | 睡眠对象 | `FUN_02003460 @0x02003478` |
| +0x7C / +0x80 | 等待队列 prev / next | `FUN_02002FD8` |

调度器控制块 `0x02113A84`：

| 偏移 | 含义 | 证据 |
| --- | --- | --- |
| +0x00 | 平台切换钩子 1 | `0x0200315C` |
| +0x04 | 重入守卫（非 0 直接返回） | `0x0200311C-0x02003120` |
| +0x08 | “当前线程槽”指针，`[[ctl+8]]` = 当前节点 | `0x02003138-0x0200313A` |
| +0x0C | 另一个钩子 | `0x02003168` |
| +0x1E | 半字启动/IRQ 标志 | `0x02003122` |
| +0x20 | 当前节点（切换后更新为 next） | `0x02003176` |
| +0x24 | 就绪队列头 | `FUN_020034F8 @0x020034FA` |

辅助全局 `0x02113AA0`：+0x0 半字“标志”，+0xC 第二个切换钩子【E2】。

## 1.2 `FUN_02002FD8`：按优先级插入等待队列

- `r0` = 等待队列（`[ctl+8]` 指向的结构），`r1` = 要插入的线程。
- 从 `[r0]` 开始沿 `+0x80` 遍历，比较 `[node+0x70]` 与 `[r1+0x70]`，找到第一个优先级不高于新节点的位置插入；
  维护 `+0x7C`（prev）/`+0x80`（next）和队首/队尾。
- 不改变线程 state。返回 `r0`/`r1` 不变。【E2】

## 1.3 `FUN_02003460`：OS_SleepThread（真睡眠）

```
02003460  push {r4-r6,lr}
02003462  r5 = r0                       ; 睡眠对象（0 = 仅让出）
02003464  blx 0x02004984                ; 关中断，返回旧 I 位
02003468  r6 = r0
0200346A  r0 = 0x02113A84
0200346E  r0 = [r0+8]                   ; 当前线程槽
02003470  r4 = [r0]                     ; 当前线程
02003472  if (r5 == 0) goto 0200347E
02003474  r0 = r5; r1 = r4
02003478  [r4+0x78] = r5                ; 记录睡眠对象
0200347A  bl 0x02002FD8                 ; 插入等待队列（按优先级）
0200347E  r0 = 0
02003480  [r4+0x64] = 0                 ; state = 睡眠
02003482  bl 0x02003118                 ; ★ 进入调度器
02003486  r0 = r6
02003488  blx 0x02004998                ; 恢复中断
0200348C  pop {r4-r6,pc}                ; 返回调用者（二次返回后）
```

关键：**`FUN_02003460` 不是“暂停当前 driver”**，而是“把当前线程挂到等待队列、置 state=0、调用调度器”。
第二次返回时它从 `0x02003486` 继续（恢复中断、返回等待循环）。【E2】

## 1.4 `FUN_02003118`：调度器核心

```
02003118  push {r4-r6,lr}
0200311A  r4 = 0x02113A84
0200311C  if ([r4+4] != 0) return       ; 重入守卫
02003122  ... 启动/IRQ 条件，可能直接返回
02003138  r0=[r4+8]; r4=[r0]            ; current
0200313C  bl 0x020034F8                 ; next = 选就绪线程
02003140  r5 = r0
02003142  if (next == current) return
02003146  if (next == 0) return
0200314A  if ([current+0x64] == 2) goto 0200315A
02003150  r0 = current
02003152  blx 0x020036F8                ; ★ SaveContext(current)
02003156  if (r0 != 0) return           ; ★ 二次返回：直接返回调度器调用者
0200315A  ... 平台钩子 [ctl] / [0x02113AA0+0xC]
02003174  [ctl+0x20] = next
02003178  r0 = next
0200317A  blx 0x02003744                ; ★ RestoreContext(next)，硬件上不返回
0200317E  return
```

语义：

- `next` 由 `FUN_020034F8` 从就绪队列选：`[ctl+0x24]` 起沿 `+0x68` 找第一个 `[node+0x64]==1` 的节点；没有则返回 0。
- 只有 `next != current && next != 0` 才切换。
- 当前 state==2 时跳过 SaveContext（直接切）。
- **SaveContext 返回 0 = 第一次**：继续执行平台钩子并 RestoreContext。
- **SaveContext 返回非 0 = 第二次**：当前线程被恢复，调度器直接 `return`，回到 `FUN_02003460`
  的 `0x02003486`，再返回等待循环。这是整个“二次返回”机制的落点。【E2】

## 1.5 `FUN_020034F8`：选下一个可运行线程

```
020034F8  r0 = [0x02113A84+0x24]        ; 就绪队列头
020034FC  goto 02003500
020034FE  r0 = [r0+0x68]                ; next
02003500  if (r0 == 0) return 0
02003504  if ([r0+0x64] != 1) goto 020034FE
0200350A  return r0
```

纯策略：先到先得，只检查 state==1；没有优先级比较。【E2】

## 1.6 `FUN_020036F8`：OS_SaveContext（第一次返回 0）

```
020036F8  push {r0,lr}
020036FC  r0 = r0 + 0x48
02003700  blx 0x02008130               ; 保存硬件状态到 block+0x48
02003708  pop {r0,lr}
0200370C  r1 = r0                      ; r1 = block
02003710  r2 = CPSR
02003714  [r1] = CPSR; r1 += 4
02003718  msr cpsr_c, 0xD3             ; 切 SVC
02003720  [r1+0x40] = sp               ; block+0x44 = SVC SP
02003724  msr cpsr_c, r2
02003728  r0 = 1
0200372C  stmia r1, {r0-lr}            ; block+4..+0x3C = r0..r14
02003730  r0 = pc + 8                  ; = 0x02003740
02003734  [r1+0x3C] = r0               ; block+0x40 = 0x02003740
02003738  r0 = 0
0200373C  bx lr                        ; 第一次返回 0
```

返回地址是 `0x02003156`（调度器里的 `blx` 下一条）。【E2】

## 1.7 `FUN_02003744`：OS_RestoreContext（切到目标线程）

```
02003744  push {r0,lr}
02003748  r0 = r0 + 0x48
0200374C  blx 0x02008170               ; 从 block+0x48 恢复硬件状态
02003754  pop {r0,lr}                  ; r0 = target block
02003758  r1 = CPSR; r1 = ~0x1F|0xD3; msr cpsr_c
02003768  r1 = [r0]; r0 += 4           ; SPSR = target CPSR
0200376C  msr spsr_fsxc, r1
02003770  sp = [r0+0x40]               ; SVC SP = block+0x44
02003774  lr = [r0+0x3C]               ; 链接 = block+0x40
02003778  ldmia r0, {r0-lr}^            ; 用户 r0..r14 = block+4..+0x3C
02003780  subs pc, lr, #4              ; PC = (block+0x40)-4
```

- 对**已保存线程**：`[block+0x40] = 0x02003740`，`PC = 0x0200373C`，即“从 SaveContext 的 `bx lr` 处二次返回”。
- 对**新线程**：`FUN_0200368C` 把 `[block+0x40]` 设为 `entry+4`，于是 `PC = entry`；
  `[block+0x44]` 是新线程的 SVC SP，`[block+0x38]` 是用户 SP。【E2】

## 1.8 `FUN_0200368C`：新线程上下文初始化

```
0200368C  r1 += 4
02003690  [block+0x40] = r1            ; 链接 = entry+4
02003694  [block+0x44] = r2            ; SVC SP = 栈
0200369C..A4  [block+0x38] = r2-0x40   ; 用户 SP
020036AC..B4  [block+0] = 0x3F / 0x1F  ; CPSR（含 Thumb 位）
020036B8..F0  [block+4..+0x3C] = 0     ; 寄存器清零
```

因此**新线程的入口 = `[block+0x40] - 4`**，SP = `[block+0x44]`，CPSR = `[block+0]`。【E2】
（这也是 `FUN_02003260` 创建线程时调用的初始化器。）

## 1.9 `FUN_020034DC`：唤醒线程

```
020034DC  push {r3-r5,lr}
020034DE  r5 = r0
020034E0  blx 0x02004984               ; 关中断
020034E4  r4 = r0
020034E6  r0 = 1
020034E8  [r5+0x64] = 1                ; state = 可运行
020034EA  bl 0x02003118                ; 进入调度器
...
```

即“置 state=1 + 立即调度”，不修改就绪队列链接（线程创建时已在队列里）。【E2】

## 1.10 完整状态转换

```
创建：FUN_02003260
  state=0, 入口写入 [block+0x40]=entry+4, SP/CPSR 初始化
  插入就绪队列（+0x68）

唤醒：FUN_020034DC
  state=1 → FUN_02003118

当前线程睡眠：FUN_02003460
  [block+0x78]=obj, 插入等待队列(+0x7C/0x80)
  state=0 → FUN_02003118

调度：FUN_02003118
  current = [[ctl+8]]
  next = 就绪队列第一个 state==1
  next==current 或 0 → 返回（不切换）
  state!=2 → SaveContext(current)（第一次返回 0）
      平台钩子
      [ctl+0x20]=next
      RestoreContext(next) → 目标线程从 0x02003156 二次返回（r0=1）
      → FUN_02003118 返回 → FUN_02003460 恢复中断 → 返回等待循环

唤醒后：SaveContext 第二次返回 1
  → 0x02003158 bne → 调度器返回
  → FUN_02003460 0x02003486 → 恢复中断 → 返回
  → 等待循环 0x02009C0E → 重新检查 bit3
```

---

# 二、explicit 调用引擎审计（任务 B）

## 2.1 `ExecBridge` / `ExecDriver`（当前 L1 后状态）

| 组件 | 现状 | 缺口 |
| --- | --- | --- |
| `ExecBridge.s_drivers` | `(Processor, GuestBlock)` → `ExecDriver`，已按任务隔离 | 没有“切换”入口；身份仍优先取 `Boot.LoopCurrentBlock`，root 链可能以 0 为键 |
| `ExecDriver._frames` | 每 task 的显式帧栈；`Call/Return/TailCall/Yield/Halt` | 没有 Save/RestoreContext 语义；`Yield` 只是暂停 |
| `ExecBridge.Pump` | 单 driver 循环；`Yield` → `ThreadYield` 给生产 `StartLoop` | 不会在 driver 之间转移控制 |
| `ExecDriver.StartAt` | 可从 interior PC 开始（L1 新增） | 没有“从 checkpoint 二次返回”的入口 |
| `ExecBridge.RunOriginal` | 绕过补丁执行 guest 原函数 | 可用于执行 SaveContext 原体，但没有切换结果 |

## 2.2 `GuestTaskTable.Entry`

字段齐全（`Block/PC/CPSR/Registers/Flow/ExecutionStack/Cached*`），但：

- `ExecutionStack` **从未创建/读写**（仅字段与 `GuestExecutionStack.SelfTest`）【E2】。
- `Flow` 只保存 `Functions.FlowState`（void 路径的 unwind 栈），与 explicit 帧无关。
- 结论：**不需要扩展 `GuestTaskTable`**；explicit 帧归 `ExecBridge` 的 driver 表，任务状态仍由 Guest 内存
  `[block+0x64/+0x68/+0x78]` 权威维护。

## 2.3 `Threads.SaveContext/RestoreContext/ReturnFromException`

- `SaveContext`（`Threads.cs:496`）：`context = ctx.R0`；调用 patched 原体；`_saved[thread]=(PC-4,SP)`；
  `_blockOf[thread]=context`；`_activationOfBlock[context]=thread`；可选 `GuestTaskTable.Save`。
- `RestoreContext`（`Threads.cs:429`）：`_restoringBlock = ctx.R0`；调用 patched 原体；
  原体最终 `Recomp.ReturnFromException`。
- `ReturnFromException`（`Threads.cs:657`）：清 `_saved`/`_blockOf`，取 `resumeBlock=_restoringBlock`，
  调 `ContinueAt(ctx, target, saved, pullingBlock, resumeBlock)`。
- `ContinueAt`：在 LOOP7/LOOP9 路径下，`resumeBlock!=0` 且 `pc` 不是 token 时，
  最终 `throw ThreadYield(pc, resumeBlock, awayBlock, ...)`（`Threads.cs:1396`）。
- 这套机制是 **void 路径的 C# 栈 + 异常展开**模型；explicit 路径没有它的接入点。

## 2.4 `ThreadYield` 与 `StartLoop`

- `ThreadYield(pc, block, awayBlock, sp, cpsr, callerLr, stackPc)`（`SystemClock.cs:28`）。
- `Boot.StartLoop`（`Boot.cs:516`）catch 后：`LoopCurrentBlock = yield.Block`，
  LOOP9 路径直接 `nextPc = yield.PC` 继续，**不做任务选择**。
- `sameYield > 256` 保护：连续同 PC 的 yield 会结束循环。
- 结论：`ThreadYield` 适合“让出给生产调度器/IRQ”，**不适合表达 Guest 线程切换**；
  后者必须在 `ExecBridge` 内部完成，不应经过异常展开。

## 2.5 `returns_twice_funcs` 生成逻辑（关键缺陷）

配置（`recomp/arm9_bxyield.toml`）：

```
returns_twice_funcs = ["FUN_02003460", "FUN_02008114", "FUN_02007FF0"]
```

生成逻辑（`CSharpGenerator.cs:957-970`）：

```csharp
case FlowKind.Call:
  if (_explicitFrames) {
    if (calleeFn?.ReturnsTwice == true)
      Emit($"return new ExecResult(ExecResultKind.Yield, 0x{returnAddress:X8}u);");
    else
      Emit($"return new ExecResult(ExecResultKind.Call, ...);");
  }
```

即：**对这三个函数的调用点，完全不发出 Call，只发一个 Yield 到返回地址。**
全量生成代码验证【E2】：

| 函数 | 生成代码中的 Call | 生成代码中的 Yield | 镜像字面量 |
| --- | --- | --- | --- |
| `FUN_02003460` | **0** | 2 处：`0x02009C0A`（bit3 等待循环）、`0x02009C4C`（`FUN_02009C2C` 的 bit2 等待），均发 `Yield` | 无 |
| `FUN_02008114` | **0** | 1 处（`0x0202D436`） | `0x02008114/15` 0 处 |
| `FUN_02007FF0` | **0** | 1 处（`0x02008122`） | `0x02007FF0/F1` 0 处 |

**后果：**

- `FUN_02003460` 的“挂等待队列 + state=0 + 调度器”从不执行 → 这是 bit3 审计发现的直接原因。
- `FUN_02008114` 的“一次性初始化 + 调 `FUN_02007FF0` + 调 `FUN_02006EC4`”从不执行。
- `FUN_02007FF0` 的“创建事件线程 + `[0x02115C18]=控制器` + 注册作业回调 `0x02007F69`”从不执行。

后两条意味着：**即使只修好睡眠调度，生产者也可能因为从未注册而不会运行**。所以本设计的实施顺序是
先接通调度机制，再让这两个初始化函数真正执行（它们的内部 `FUN_020034DC → FUN_02003118`
同样依赖新的切换机制）。

其中 `FUN_02008114` 有 `[0x02115C7C]` 重入守卫、`FUN_02007FF0` 以正常 `bx lr` 结束（有 epilogue）。
它们被标成 `returns_twice` 的真实原因不是自身逻辑，而是它们经 `FUN_020098A4 → FUN_02003260/FUN_020034DC
→ FUN_02003118` 间接进入了调度器：创建/唤醒新线程时可能发生上下文切换，创建者会在嵌套的 SaveContext 处
被挂起、稍后二次返回。因此正确做法不是跳过它们，而是让它们作为普通 Call 执行，并由
Save/RestoreContext 的 checkpoint 机制处理其内部的切换。【E2 + E3】

## 2.6 缺口汇总

| 缺口 | 现状 | 目标 |
| --- | --- | --- |
| OS_SleepThread 函数体 | 被 Yield 跳过 | 普通 Call，真正执行 |
| FUN_02008114 / FUN_02007FF0 | 被 Yield 跳过 | 普通 Call，真正执行 |
| SaveContext 第一次返回 | 无表达 | `ContextSave` 结果，返回 0，记录 checkpoint |
| SaveContext 第二次返回 | 无表达 | 恢复目标 driver 时，从 checkpoint 以 r0=1 继续 |
| RestoreContext 切换 | 无表达（会走 ReturnFromException/ThreadYield） | `ContextRestore` 结果，Bridge 切 driver |
| Driver 身份 | 优先 `Boot.LoopCurrentBlock`，root=0 | SaveContext 时以 `ctx.R0` 的 block 为准，必要时 rekey |
| 新线程入口 | 无 | `[block+0x40]-4`，SP/CPSR 从 block 读取 |
| 线程销毁清理 | `Forget` 无调用者 | 线程 state=2 / ExitThread 时清理 |

---

# 三、七个关键问题（任务 C）

### Q1. Guest 调度器选择的新线程在哪里确定？

`FUN_02003118 @0x0200313C` 调 `FUN_020034F8`，后者从 `[0x02113A84+0x24]` 起沿 `+0x68` 找第一个
`[node+0x64]==1` 的节点；结果存在 `r5`。【E2】

### Q2. 新线程对应的 GuestBlock 如何获得？

`r5` 就是线程/上下文块指针，`FUN_02003118 @0x02003178` 把它作为 `r0` 传给 `FUN_02003744`。
所以 **target block = RestoreContext 入口的 `ctx.R0`**，与 `Threads.RestoreContext` 的 `_restoringBlock`
是同一个值（例如 `0x02113B70` / `0x02115DC8`）。【E2 + L1 日志 E1】

### Q3. RestoreContext 如何通知 ExecDriver 切换 Driver？

现在**没有通知**：ContextPatch 用 `RunOriginal` 跑原体，原体最终 `ReturnFromException`
→ `ContinueAt` → `ThreadYield`；执行中的 driver 根本不知道“应该换人”。
设计上必须让 `RestoreContext` 产生一个 **driver 级切换请求**（新结果类型 `ContextRestore`，
Target=`ctx.R0`），由 `ExecBridge.Pump` 处理；**不能**再经过 `ThreadYield`。

### Q4. 原线程 Driver 如何保留完整调用帧？

`s_drivers[(proc, block)]` 已保存 driver 对象；切换时：

- 不销毁 driver；
- 把它 `Paused=true`，并记下 checkpoint（见 Q5）；
- 帧栈保留在 `_frames` 中。

L1 已证明同一 block 的 257 次 resume 都命中同一 driver（`reused=True`），所以“保留”不是问题，
缺的是“什么时候停、停在哪个 ResumePC”。

### Q5. SaveContext 首次返回与 RestoreContext 后二次返回如何映射到 explicit ResumePC？

- **首次返回**：`blx 0x020036F8` 返回 0，调度器继续执行到 `0x02003156` 之后（平台钩子、RestoreContext）。
- **二次返回**：目标线程被恢复时，从 **`0x02003156`** 继续，且 `r0=1`；
  于是 `0x02003158 bne 0x0200317E` 直接返回调度器 → `FUN_02003460` 恢复中断 → 等待循环 `0x02009C0E`。
- 因此 checkpoint = `(block, frameDepth at save, resumePc=0x02003156)`；
  恢复时把帧栈截断到该深度、把栈顶 `ResumePC` 设回 `0x02003156`、把 `ctx.R0` 设为 1。
- **不要**用 guest 的 `0x02003740/0x0200373C` 恢复蹦床；那是硬件上下文布局，explicit 直接用 checkpoint 的 ResumePC 更精确。

### Q6. 线程唤醒后如何找到原来的 Driver？

- 键是 `(Processor, GuestBlock)`；block 来自 `RestoreContext` 的 `ctx.R0`。
- 在 `s_drivers` 中按该键查找：
  - 若存在且 `Checkpoint != null` → `ResumeAtCheckpoint(1)`；
  - 若存在但无 checkpoint（例如只发生过普通 Yield）→ 按普通 `Resume()`；
  - 若不存在（新线程）→ 用 `[block+0x40]-4` 入口新建 driver。
- 前提：**身份必须在第一次 SaveContext 时以 block 为准 rekey**（见 §4.3）。

### Q7. SleepThread 的普通返回路径和二次返回路径是否都能正确表达？

- 普通返回（未被切换，例如 `next==0`）：`FUN_02003460` 正常返回，driver 继续，**无需特殊处理**。
- 二次返回（被切换后恢复）：由 checkpoint 机制在 `0x02003156` 以 `r0=1` 继续，
  driver 的帧栈里仍然有 `FUN_02009BF4 → FUN_02003460 → FUN_02003118` 三层帧，
  所以能自然返回到等待循环。
- 结论：**可以**，但必须用 checkpoint，不能用 `returns_twice` 的裸 Yield。

---

# 四、最小改动设计（任务 D）

## 4.1 设计原则

1. **Guest 调度策略不动**：`FUN_02003118`、`FUN_020034F8`、`FUN_02002FD8` 作为普通 Guest 代码执行。
2. **只把机制层交给 Bridge**：`FUN_020036F8` / `FUN_02003744` 是 Guest 调度器与 CPU 上下文之间的边界，
   由 Driver 用两种新结果处理。
3. **Driver 切换不经过 CLR 异常**：`ThreadYield` 只用于“让出给生产/IRQ”，不用于 Guest 线程切换。
4. **默认关闭**：`MM3_GUEST_SCHED=1` 才启用；生产 `pc` 和 `RecompiledFuncs` 零改动。

## 4.2 新增执行结果类型

在 `ExecResultKind` 增加两个（值接在 `Halt=3`、`TailCall=4` 之后）：

| Kind | 发出点 | 语义 | Target |
| --- | --- | --- | --- |
| `ContextSave` | `bl 0x020036F8` 的调用点 | 保存当前 guest 上下文；第一次返回 0 | 返回地址（`0x02003156`） |
| `ContextRestore` | `bl 0x02003744` 的调用点 | 请求切到目标 block | 目标 block（`ctx.R0`） |

`ExecResult` 结构不新增字段（Target 已够用）；`CallerResume` 这两个 kind 不用。

**生成器分类**（替代 `returns_twice` 的粗粒度处理）：

```
context_save_funcs    = ["FUN_020036F8"]
context_restore_funcs = ["FUN_02003744"]
returns_twice_funcs   = []          # 三个全部移出
```

- 对 `ContextSave` 调用点：`return new ExecResult(ExecResultKind.ContextSave, returnAddress);`
- 对 `ContextRestore` 调用点：`return new ExecResult(ExecResultKind.ContextRestore, ctx.R0);`
- 其余普通 Call 保持现状。

## 4.3 Driver 检查点（Checkpoint）

在 `ExecDriver` 增加（只描述，不提交代码）：

| 成员 | 含义 |
| --- | --- |
| `Checkpoint? Checkpoint` | `(Block, FrameDepth, ResumePc)` |
| `uint? SwitchToBlock` | `ContextRestore` 请求的目标 |
| `SuspendAtCheckpoint()` | 截断 `_frames` 到 checkpoint 深度，`Paused=true` |
| `ResumeAtCheckpoint(uint value)` | 截断到 checkpoint 深度，栈顶 `ResumePC=checkpoint.ResumePc`，`ctx.R0=value`，`Paused=false` |

`ContextSave` 处理（Driver.Step）：

1. `targetBlock = ctx.R0`（SaveContext 的参数就是当前线程块）。
2. 若当前 driver 的键不是 `targetBlock`（例如 root=0），**rekey** 到 `targetBlock`；
   若该键已有别的 driver，记录冲突并拒绝（不静默覆盖）。
3. 执行 SaveContext 原体（`RunOriginal`）以写入 block+0x48 硬件状态、寄存器、CPSR、SP、链接；
   原体正常返回 0；这一步不会切换。
4. `Checkpoint = (targetBlock, _frames.Count, result.Target /*0x02003156*/)`。
5. `ctx.R0 = 0`；栈顶 `ResumePC = result.Target`；`Step` 继续。

注意：**不在这一步压入 SaveContext 的普通帧**，否则二次返回时它会残留。

`ContextRestore` 处理：

1. `targetBlock = result.Target`（调用点的 `ctx.R0`）。
2. 若 `targetBlock == current block` → 忽略（自切换）。
3. 运行 RestoreContext 原体？两种方案（见 4.4）。
4. 设置 `SwitchToBlock=targetBlock`，`Paused=true`，`SuspendAtCheckpoint()`。
5. `ExecBridge.Pump` 看到 `SwitchToBlock` 后执行切换。

## 4.4 RestoreContext 的两种实现方案

### 方案 B1（推荐，Bridge 拥有上下文布局）

- 不执行 Guest `FUN_02003744` 原体。
- Bridge 按 §1.1 布局把目标 block 装入 `ctx`：
  CPSR=[block+0]，r0..r14=[block+4..+0x3C]，用户 SP=[block+0x38]，SVC SP=[block+0x44]。
- 调 `FUN_02008170`（`RunOriginal`）恢复硬件状态（block+0x48）。
- 优点：完全可控，不依赖 `ReturnFromException`/`ThreadYield`。
- 风险：banked 寄存器/用户态 r8-r14 的写入必须与 Guest 原体一致（原体用 `ldmia ^` + `WriteUserRegister`）；
  Bridge 需复刻这一细节。

### 方案 B2（Guest 原体复用，作为回退）

- 执行 Guest `FUN_02003744` 原体，但在 `Threads.ReturnFromException` 顶部加一个 **Bridge 钩子**：
  若 `ExecBridge` 正在 explicit 调度，则记录 `PendingSwitch = _restoringBlock` 并返回（不 ContinueAt/不抛异常）。
- 原体已经完成硬件状态恢复和寄存器加载；原体返回后，Driver 看到 `PendingSwitch`，切 driver。
- 优点：完全复用 Guest 的 banked/SPSR/硬件语义。
- 风险：需要修改 `Threads.ReturnFromException` 的语义（即使只在 explicit 开关下），
  且原体返回后必须**立即**切走，不能继续执行 `0x0200317E`（需要在调用点用 `ContextRestore` 结果阻止原体继续）。

> 推荐：先用 B1（改动集中在 LibRecomp + 生成器），B2 作为硬件状态/寄存器不一致时的回退。

## 4.5 切换算法（Bridge.Pump）

```
当前 driver D：
  Step() 直到：
    - Return 且 Depth==0（任务结束）→ drop D，若还有就绪任务则继续
    - Yield（真正的 IRQ/等待）→ 抛 ThreadYield 给生产循环（保持现状）
    - SwitchToBlock != null：
        D.SuspendAtCheckpoint()
        target = s_drivers[block]
        if target == null:
            entry = Peek32(block+0x40) - 4
            target = NewDriver(entry, callerResume = Peek32(block+0x3C))
            target.Start(entry & ~1, 0)
        LoadContext(ctx, block)          // B1；B2 已由原体完成
        if target.Checkpoint != null: target.ResumeAtCheckpoint(1)
        else:                          target.Resume() / Start(...)
        current = target; continue
```

关键点：

- **切换不抛异常**，`Pump` 内部循环换 `current`。
- `ThreadYield` 只在整个系统没有就绪任务（或 IRQ 需要生产层处理）时抛。
- `D.SuspendAtCheckpoint()` 把帧栈截断到 SaveContext 的深度，保证恢复时从 `0x02003156` 继续。

## 4.6 新线程

- 入口：`entry = [block+0x40] - 4`（`FUN_0200368C` 写入 `entry+4`）。
- 初始帧：`Function=entry & ~1`，`ResumePC=0`，`CallerResume=[block+0x3C]`（线程退出 LR）。
- 如果 `entry` 不在 `s_entries`（未被重编译）：记录 `EXECDRIVER no-entry`，回退到生产 `ThreadYield` 或停止；
  不要静默跳到 0。
- 新线程第一次运行前由 `FUN_020034F8` 选中（state=1），所以 RestoreContext 会先于任何 SaveContext 到达。

## 4.7 无就绪任务 / 空闲

- `FUN_02003118` 在 `next==0` 时直接返回；`FUN_02003460` 随后恢复中断并返回，
  等待循环会再次 `OS_SleepThread`。
- explicit 下这意味着“所有任务都睡着”；应让出给生产循环处理 IRQ/事件：
  - `Pump` 检测到连续 N 次同 block/同 PC 的 sleep，抛 `ThreadYield(pc, block)` 给 `StartLoop`；
  - 或调用 `cpu.HandleEvents` 后重试（L1 已有每 64 步 `HandleEvents`）。
- 这一层与 L2-B 的 IRQ 唤醒相关，建议在 Guest 调度器接通后再单独处理。

## 4.8 线程销毁与 Driver 清理

- `FUN_020036F8` 保存 state=2 的线程时跳过 SaveContext（调度器只切不复存）。
- `FUN_020034DC` 置 state=1；线程正常退出时，其初始用户 LR 是 **`0x02003329`**
  （`FUN_02003260 @0x020032D2` 写入），进入 `FUN_02003328`：关中断、取 `[ctl+0x20]` 当前线程、
  调 `FUN_02003340`（摘除/重新调度，语义为 E3）。【E2/E3】
- Bridge 清理点：
  1. `driver.Depth==0` 且任务返回 → `s_drivers.Remove(key)`（L1 已有）；
  2. `context block` 被重新创建（`FUN_02003260` 对同一 block）→ `ExecBridge.Forget(block)`；
  3. state==2 → 下一次该 block 被选中时 drop（需要 Bridge 读 `[block+0x64]`）。
- 不要用 HostThread 作为清理键。

## 4.9 涉及文件

| 文件 | 改动 |
| --- | --- |
| `recomp-tool/src/NDSRecomp/Config.cs` | 新增 `context_save_funcs` / `context_restore_funcs`；`returns_twice_funcs` 改为空 |
| `recomp-tool/src/NDSRecomp/Context.cs` | `Function` 增加 `CallKind`（Normal/Save/Restore） |
| `recomp-tool/src/NDSRecomp/FunctionAnalysis.cs` | 标记调用点类型 |
| `recomp-tool/src/NDSRecomp/CSharpGenerator.cs` | 发出 `ContextSave`/`ContextRestore`；去掉 `returns_twice` 的裸 Yield 分支 |
| `recomp/arm9_sched.toml`（新） | 新配置；输出到 `RecompiledFuncsSched`（新目录） |
| `runtime-tool/src/LibRecomp/ExecResult.cs` | 新增两个 Kind |
| `runtime-tool/src/LibRecomp/ExecDriver.cs` | Checkpoint / SwitchToBlock / 处理两个 Kind |
| `runtime-tool/src/LibRecomp/ExecBridge.cs` | 切换循环、rekey、LoadContext、新线程、清理 |
| `runtime-tool/src/LibRecomp/Threads.cs` | （仅 B2）`ReturnFromException` 的 explicit 钩子；否则不改 |
| `pc_bxyield/` | 引用新生成目录 + `MM3_GUEST_SCHED` 开关 + 诊断；生产 `pc/` 不动 |

**不修改**：`pc/pc.csproj`、`recomp/RecompiledFuncs/`、固件、`Functions._unwindStack`、`GuestTaskTable` 结构。

## 4.10 开关与回退

- `MM3_GUEST_SCHED=1`：启用新调度；默认 0 时行为与 L1 完全一致。
- `MM3_GUEST_SCHED_TRACE=1`：记录每次 Save/Restore/切换的 block、depth、resumePc、r0。
- 回退：保留旧 `returns_twice` 生成目录；`pc_bxyield` 通过 csproj 条件引用切换。
- 失败策略：任何 driver 找不到入口/block 布局异常 → 记录并**停止该 CPU**，不静默跳 0、不写坏 ctx。

## 4.11 实施顺序（建议，分三小步，各自可回退）

| 步 | 内容 | 预期可观测 |
| --- | --- | --- |
| S1 | 新生成器 + 两个 Context 结果 + Driver checkpoint；`FUN_02003460` 改普通 Call（另两个暂不改） | 等待循环不再 256 同 PC；出现 Save/Restore 切换；bit3 是否置位仍取决于生产者是否已注册 |
| S2 | `FUN_02008114` / `FUN_02007FF0` 改普通 Call（启用初始化链） | `[0x02115C18]` 非 0；作业回调 `0x02007F69` 注册；生产者可运行 |
| S3 | 空闲/IRQ 让出与线程销毁清理 | 全睡眠时不再自旋退出；线程退出后 driver 被清理 |

每一步都必须先跑 L1 的双任务自测（确保 driver 隔离/checkpoint 不退化的合成测试），
再跑真实 MM3 的 bit3/绘图链指标；生产 `pc` 基线每步复核 `0x37FF0`。

---

# 五、风险清单

| # | 风险 | 影响 | 缓解 |
| --- | --- | --- | --- |
| 1 | 移除三个 `returns_twice` 后，`FUN_02003460/02008114/02007FF0` 真的会二次返回 | 可能重复执行初始化/创建线程 | 先只读验证三者的所有返回路径；`FUN_02008114` 有 `[0x02115C7C]` 守卫，`FUN_02007FF0` 有 epilogue；用 feature flag 逐函数启用 |
| 2 | `FUN_02008114` 未被调用（0x0202D436 之前的分支未到） | 即便修好 Sleep，生产者仍未注册 | 先追踪 0x0202D436 的上游；确认 `[0x02115C18]` / 作业注册是否被执行 |
| 3 | Driver 身份 rekey 与已有键冲突 | 丢失另一任务的帧 | rekey 前检查目标键；冲突则拒绝并记录 |
| 4 | RestoreContext 的 banked 寄存器/SPSR 复刻不完整 | 目标线程寄存器错误 | 优先 B2（复用原体）；B1 需逐字段对照 `FUN_02003744` |
| 5 | 硬件状态（DMA/IRQ 0x04000290）未恢复 | 中断/传输配置错乱 | 调用 `FUN_02008130/70` 原体 |
| 6 | 调度器重入守卫 `[ctl+4]` 被破坏 | 调度器递归/死锁 | 不模拟守卫，原样执行 Guest 代码；Bridge 切换不重入 `FUN_02003118` |
| 7 | 所有任务睡眠时无就绪任务 | 自循环/256 同 PC 退出 | 检测并让出生产循环处理 IRQ；后续 L2-B |
| 8 | 新线程入口 `[block+0x40]-4` 推断错误 | 从错误 PC 启动 | 用 `FUN_0200368C`/`FUN_02003260` 的写入验证；运行日志对比 |
| 9 | 线程销毁/block 复用未清理 driver | 旧帧被新线程继承 | `Forget(block)` + 创建时清理 + state==2 检查 |
| 10 | `ThreadYield` 仍被用于调度切换 | 回到 256 同 PC | 明确禁止：切换只在 Pump 内部换 driver；Yield 只给 IRQ/空闲 |
| 11 | 显式帧与 Guest 上下文 SP 不一致 | Guest 的 push/pop 与帧栈脱节 | 保留 Guest 的 SP 操作；driver 只跟踪函数/ResumePC，不改 SP 语义 |
| 12 | 生产基线回归 | 违反“生产零污染” | 新生成目录 + 新 host/开关；`pc` 与 `RecompiledFuncs` 不动；跑 `check_baseline.sh` |

---

# 六、残余未知与验证计划（仍只读）

| 未知 | 验证方式 |
| --- | --- |
| 生产者 `FUN_02007F68` 运行在哪个 block | 在 `FUN_02007F68`/`FUN_0200A724` 入口记录 `Boot.LoopCurrentBlock` 与 ctx 寄存器（只读探针） |
| `[0x02115C18]` 在 explicit 运行时是否为 0 | 在 `FUN_02007F68` 入口读 `[0x02115C18]`（只读） |
| `FUN_02008114` 的调用点 0x0202D436 是否被执行 | 在 `FUN_02008114` 入口/调用点加只读计数 |
| 就绪队列 `[0x02113A84+0x24]` 在 worker 睡眠时的内容 | 在 `FUN_02003460` 进入调度器前 dump 队列 |
| 线程 state==2 的语义 | 追踪写 `[node+0x64]=2` 的代码 |
| `FUN_02007FF0` 是否真的只返回一次 | 只读入口/出口计数；确认无二次进入 |
| 新线程 `[block+0x40]` 的实际值 | 在 `FUN_0200368C` 出口 dump block+0x38..+0x44 |
| 线程退出 `FUN_02003328/FUN_02003340` 的 state/队列操作 | 在入口记录 `[ctl+0x20]`、state，确认是否置 2/摘链 |
| `FUN_02003118` 的 `[ctl+0x1E]` 与 `0x020049E8` 条件 | 只读记录该半字与返回值，确认“启动/IRQ”含义 |

**建议顺序：**

1. 只读探针确认 `[0x02115C18]` 与 `FUN_02007F68` 的可达性（判断“未注册”还是“未调度”）。
2. 只读探针确认 `FUN_02008114` 调用点是否到达。
3. 在 `pc_bxyield` 旁路实现 §4 的 `MM3_GUEST_SCHED`，先只接 `FUN_02003460` + Save/Restore，不动另外两个 init。
4. 验证 bit3 是否开始循环、`FUN_020248E4` 是否执行。
5. 若生产者仍未注册，再启用 `FUN_02008114/02007FF0` 的普通 Call。

---

## 七、产物

- 本设计：`DESIGN_GUEST_SCHEDULER_2026-11-24.md`
- 前序审计：`AUDIT_BIT3_2026-11-24.md`（bit3 链路）、`L1_RESULT_2026-11-24.md`（driver 隔离）
- 运行证据：`audit_bit3_void_bootprog.log`、`l1_run1/2/3.log`
- 解密 ARM9：`dsd/extract_ok5/arm9/arm9.bin`（只读）
