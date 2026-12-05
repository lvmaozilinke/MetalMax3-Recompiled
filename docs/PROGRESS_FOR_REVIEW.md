# NDS METALMAX 3 → PC 静态重编译移植：进度与状态审查文档

> 面向：外部审查 AI / 工程师
> 生成时间：第 189 轮
> 替代：`work/HANDOVER_FOR_REVIEW.md`（旧版，已被本文档取代）
> 详细逐轮日志：`work/PC_REPORT.md`（约 1200 节，本文档只给结论与证据索引）

---

> ⚠️ **本文档正文截止第 189 轮（§553）。第 190–196 轮有重大修订，请务必先读文末「附录 A」——
> 其中 §7 的"两张回调表不一致＝根因"已经被**实验反证**（`dispatch[18]` 已正确安装 IPC 处理函数）。
> 附录 A 给出当前（第 196 轮）的真实阻塞点。**


## 0. 一句话结论

**重建（静态重编译）本身是成功的**：ROM 能完整翻译成 C#、能编译、能启动、双 CPU 都能跑、
ARM9 跑到 **~30–70 MHz**、ARM7 跑到 **~24 Hz 的定时器中断**、`exit 0`、无错误。

**但移植还不能用**：画面全黑（VRAM `sum=56497340` 恒定），
因为 **ARM9 在启动阶段卡在一个 IPC 完成等待上**（`arm9pc = 0x02008762` 永恒不变），
而 ARM7 虽然活着、时钟在走、中断在进出，却**从不消费 ARM9 发来的 IPC 命令**。

当前最有价值的发现（本文档 §7）：
**ARM7 的回调注册表（`0x03805358`）与中断分派表（`0x03805328`）不是同一张表**，
注册发生了、分派读到的却永远是 0 → 中断处理什么都不做 → IPC 永不处理。

---

## 1. 目标与验收标准

**目标**：把 NDS《METALMAX 3》ROM 静态重编译为 PC 原生程序，直到**画面能显示**。

**验收（按顺序四步）**：

| 步 | 判据 |
| --- | --- |
| 1 | 启动 → 初始化 → 进入主循环（`FUN_020249A8`） |
| 2 | 显示初始化（`FUN_02057C10`）被执行 |
| 3 | VRAM 出现非空内容（`vram sum` 变化） |
| 4 | 帧持续输出 |

**当前卡在第 1 步之前**。

---

## 2. 工程结构

| 路径 | 内容 |
| --- | --- |
| `work/recomp-tool/` | 本地打补丁的 NDSRecomp（.NET）：吃 xMAP → 生成 C# 方法 |
| `work/runtime-tool/` | 本地 NDSModernRuntime（.NET）：DS 硬件模型 + 重编译代码执行器 |
| `work/recomp/` | 输入（`mm3.nds`、`mm3_arm7.xmap`、`mm3_arm9.xmap`、`arm7.toml`、`arm9.toml`）与输出（`RecompiledFuncsARM7/`、`RecompiledFuncs/`） |
| `work/pc/` | PC 前端（`Program.cs`，Vulkan 渲染，`mm3.exe`） |
| `work/xmap/` | xmap 生成与修正脚本（`mkxmap3.py`、`fix_arm7_extents.py`、`fixups_arm7*.json`） |
| `work/PC_REPORT.md` | 逐轮技术日志（本文档的证据来源） |
| `work/README.md` | 状态摘要（每轮更新） |

### 2.1 重新生成 ARM7（**唯一当前可用的生成链路**）

```bash
cd work/recomp
dotnet run --project ../recomp-tool/src/NDSRecomp -- arm7.toml
# 期望输出：Recompiled 1705 functions into 37 files … 0 changed
```

> **ARM9 的生成链路当前不可用**：`arm9.toml` 会报 **22 个错误**（`jump table dispatch … no range check`、
> `Execution runs past the end …`），并输出 `Nothing was written`。
> 这**与任何改动无关**——用未修改的 xmap 复跑同样报错（对照实验已验证）。
> 因此 **ARM9 侧任何 xmap 改动都无法落地**，这是硬约束。

### 2.2 构建与运行

```bash
cd work/pc
dotnet build pc.csproj -c Release
MM3_LABELRESUME=1 ./bin/Release/net10.0/mm3.exe --seconds 8
```

`MM3_LABELRESUME=1` **必须**开启（否则不启用 label-resume，行为不同）。

---

## 3. 当前客观数据（可复现基线）

```
errors = 0            exit code = 0
ARM7 函数数 = 1705    ARM9 函数数 = 6258
arm9pc = 0x02008762   arm7pc = 0x037FB224
frames ≈ 120–320 / 6–8 s      arm9MHz ≈ 30–70
arm7MHz = 0.0（口径问题，见 §5.6）      parked7 = 1
vram sum = 56497340（恒定，无画面）
```

**IPC 实测（`MM3_IPCLOG=1`）**

```
IPCSEND ARM9 0x004D → IPCRECV ARM7 0x004D      （握手，唯一成功的一对）
IPCSEND ARM7 0x004D → IPCRECV ARM9 0x004D
IPCSEND ARM9 0x4106 → IPCSEND ARM9 0x0006      （之后 ARM7 再也没有读）
```

**因此：`0x4106` / `0x0006` 两个字永远留在 ARM7 的接收队列里。**

---

## 4. 已确认的事实链（按因果顺序，均带证据）

### 4.1 ARM9 侧

| 事实 | 证据 |
| --- | --- |
| 启动路径 = `0x0200080A b 0x02000BC6` → `FUN_02000BC4`（向量表跳转，不是函数调用） | §431 |
| `FUN_02000BC4` 第一条 `bl` 就是卡带初始化 `FUN_02024D4C`（`0x02000BCE`） | §423 |
| `FUN_02000BC4` / `FUN_02024D4C` **各只进入 1 次**，之后不再进出 | §475 |
| 卡死点是 `FUN_0202924C` 内部的忙位等待 `FUN_02008760`，等 `0x02115CBA` bit1 | §355/§423 |
| 该 bit 由 `FUN_02008478`（下发命令 6）置 2，**无人清除** | §363/§424 |
| 命令 6 通过 `0x02006050` 发出两个字：`0x4106 = (0x104<<6)|6`、`0x0006 = (0<<6)|6` | §424/§425 |
| 消息格式两侧一致：`value = (msgId << 6) | (type & 0x3F)` | §425 |
| ARM9 有两线程 `0x02113B70` / `0x02115DC8`，正常交替；**启动线程从不 park**（在自旋） | §467/§476 |
| ARM9 从不写 `IPCSYNC`（`0x04000180`） | §490 |
| ARM9 侧中断正常（VBlank / 定时器，`delivered≈185/6s`） | §464 |

### 4.2 ARM7 侧

| 事实 | 证据 |
| --- | --- |
| 50 个 `.nds` 的 ARM7 二进制**完全相同**（SHA-256 前缀 `0dac7581957114f0`，145,136 字节） | 早期轮次 |
| 定时器 0/1 已使能（`TIMER0_CNT = 0xC1`），**溢出与 IRQ 投递都正常**（`delivered≈40/6s`） | §463/§464 |
| `IE = 0x40099` = bits {0,3,4,7,18}；**IPC 中断位（16/17）从未使能** | §490 |
| 发送原语 = `FUN_037FEB1C → FUN_037FEB24`（写 `IPCFIFOCNT = 0xC408`、读写 `IPCSYNC`） | §521/§496 |
| **接收路径 = `FUN_037FB9A4`（IRQ 入口）→ `FUN_037FECBC`（读 `IPCFIFORECV`）** | §522 |
| `IPCSYNC` 被轮询 **768 次/8s**，`IPCFIFOCNT` 只读 **6 次** | §514 |
| ARM7 任务系统有 2 个上下文（`0x038054F4`/`0x038057A4`），能交替，但只切换 2 次后停止 | §467 |
| ARM7 的「停摆」本质是**在约 24 Hz 的轮询里空转**，不是死循环 | §499 |

### 4.3 ARM7 中断链（完整结构，已逐层读出）

```
IRQ 向量表 [0x0380FFFC] = 0x037FB9A4          （我们的运行时读这个地址，§539）
  ↓
FUN_037FB9A4（IRQ 入口）                      执行 50 次/8s
  ├ stmdb sp!,{lr}
  ├ 读 IME(0x04000208)；0 → 返回
  ├ 读 IE2/IF2(0x04000210)；IE2&IF2 == 0 → 返回
  ├ r0 = 扫描 IE2&IF2 得到的**中断位号**（0..31，不会越界）
  ├ str r2,[IF]  ← **确认中断（ack）**
  └ 查分派表 0x0380520C[位号] → bx r0
        ↓
     表项 = veneer（0x03804xxx 区）或真实函数
        ↓
     veneer: adds r0,r1,#0; ldr r3,[pc]; bx r3  → 真实处理函数
        ↓
     真实处理函数（0x037Fxxxx）
```

**分派表 `0x0380520C` 的内容（全部是合法代码地址）**

```
037FBC30 037FBB20 037FBB20 037FBBF0 037FBC00 037FBC10 037FBC20 027E0579
037FBBB0 037FBBC0 037FBBD0 037FBBE0 037FBB20 037FBB20 037FBB20 037FBB20
```

**表项都是极小 veneer**：`ldr ip,[pc,#4]; mov r0,#原因码; bx ip` → 公共体 **`0x037FBB24`**。

**公共体 `0x037FBB24`（关键）**

```asm
037FBB24  push {r3,r4,r5,lr}
037FBB28  mov  r1,#0xc
037FBB2C  mul  r5,r0,r1          ; r5 = 原因码 × 12
037FBB30  ldr  r2,[pc,#0x64]     ; → 0x037FBB9C → **0x03805328**（分派表 A，读）
037FBB3C  ldr  r1,[r2,r5]        ; r1 = 表A[原因码] = **已注册的回调指针**
037FBB4C  str  r0(0),[r2,r5]     ; 取走后清零
037FBB50  cmp  r1,#0             ; 非空才调用
```

**注册函数 `0x037FBD40`（存在且**在运行**）**

```asm
037FBD40  push {r3,r4,r5,lr}
037FBD48  mul  r5,r0,#0xc        ; 原因码 × 12
037FBD4C  ldr  r4,[pc,#0x28]     ; → 0x037FBD7C → **0x03805358**（注册表 B，写）
037FBD54  str  r1,[r4,r5]        ; **表B[原因码] = 回调指针**
```

### 4.4 链式执行计数（`MM3_BLOCKCOUNT=100000` + `DumpBlocks(300)`，8 秒）

| 地址 | 角色 | 次数 |
| --- | --- | --- |
| `0x037FB9A4` | IRQ 入口 | **50** |
| `0x037FB9F8` | 分派后继续点 | **50** |
| `0x037FBD40` | **回调注册函数** | **69** |
| `0x037FD9F4` | 上层初始化/搬运（推测） | **2** |
| `0x037FDA78` | 定时器初始化 + 注册（推测） | **0** |

---

## 5. 三个已落地的真实修复（保留，勿回退）

### 5.1 `IndirectJump` 用了错误的寄存器（§451）**收益最大**

`OS_LoadContext` 的 `ldm …,lr^`（带 `^`）写的是**用户态 lr**，而硬件 `subs pc,lr,#4` 用的是 **SVC lr**。
原实现的兜底是 `IndirectJump(ctx, ctx.R14)` → 跳到**用户态 lr**，对 init 线程而言就是 `0x02003329`
（关机例程），于是 ARM9 被带进"关机链"。

```csharp
// work/runtime-tool/src/LibRecomp/Threads.cs
// 原： cpu.Functions.IndirectJump(ctx, ctx.R14);
// 改： cpu.Functions.IndirectJump(ctx, target);      ← 与硬件语义一致
```

**效果**：`frames` 从 ~190 涨到 **~500/12s**、`arm9MHz` 35 → **54–62**。

### 5.2 `IPCFIFORECV` 的 16 位读未接上 IPC（§497）

`IORegisters.cs` 原来只有 `IPCFIFORECV when size == 4`，`ldrh` 读会落到 `GameCard.Read`
（**既不消费也不报错**，静默返回无效值）。

```csharp
IPCFIFORECV when size == 4 => IPC.ReceivePair(processor),
IPCFIFORECV when size == 2 => IPC.Receive(processor),   // 新增
IPCFIFORECV               => IPC.Receive(processor),    // 兜底
```

### 5.3 IPC 中断由**边沿触发**改为**电平触发**（§502）

NDS 的 IPC 中断是电平语义。原实现只在"条件变为真"的那一次 `Raise`，
若那次 `IME=0`/`IE` 未使能就**永久丢失**。现改为条件成立即保持 `IF` 置位。

---

## 6. **已撤回 / 被否证的结论清单**（重要：避免审查者重走）

| 曾认为 | 实际 | 章节 |
| --- | --- | --- |
| ARM7 与 ARM9 的 ARM7 固件有差异 | **50 个 ROM 的 ARM7 完全相同**，跨 ROM 比对无意义 | 早期 |
| 145 KB ARM7 是"SDK 声音驱动" | 声音假设被削弱（`SOUNDxCNT` 写入全为 0） | §408 |
| type-6 命令 = syscall 6，需要任务条目 | syscall 6 是"按位掩码批量写字段"，与任务无关 | §412 |
| `0x037FCD2C` 是"闸门"，返回 0 导致丢弃 | 该函数是**中断配置助手**（写 IE2/IME），与分派无关 | §414 |
| `FUN_037FB9F8` 是"链表遍历" | 它是**跳转表分派的继续点**（`lr = 0x037FB9F8` 由分派器装入） | §536/§538 |
| `0x02003328` 是线程入口 / 是返回地址（反复） | 它是**分派后的返回点**；栈是配平的，**不存在栈失衡** | §536/§537 |
| 删除"重叠符号" `FUN_037FB9F8` 能修复 | **删掉后 ARM7 连握手 `0x004D` 都不再发送** ⇒ **回退** | §535 |
| `0x0480815E` 的 AUXSPI 位导致 ARM7 卡死 | `PCHIST` 是**块进入次数**（~24/s），属**周期轮询**，不是死循环 | §499 |
| ARM7 停在 `0x08000004` 是内存模型缺口 | 该地址由代码自己构造 `(2<<26)+4`（ARM9 才可访问卡带），是执行流跑偏的结果 | §510 |
| `0x01FF94FC` 是"未编译的 IPCSYNC 写入" | 该处是**数据**（ARM/Thumb 都不成指令） | §520 |
| 补一次 ARM9→ARM7 的 `IPCSYNC` 写入即可打通 | **实验否证**（4 种字节值均无变化） | §519 |
| ARM7 IRQ 入口"从未执行" | **执行 50 次/8s**（之前 grep 漏了 `entry … count=` 格式） | §552 |
| "断开寄存器/未初始化导致跳飞"（多处） | 数值来自**帧外残值**，根因是**执行流跑偏**而非单点 bug | §458/§465 |

---

## 7. **当前最强线索：注册表 ≠ 分派表**

### 7.1 事实

```
分派器 0x037FBB30  ldr r2,[pc,#0x64] → [0x037FBB9C] = **0x03805328**   （读）
注册器 0x037FBD4C  ldr r4,[pc,#0x28] → [0x037FBD7C] = **0x03805358**   （写）

0x03805328（读）: 00000000 00000000 00000000 00000000 …        **全 0**
0x03805358（写）: **037FDA78** 00000001 00000000 **037FDF04** 00000001 …
```

两者相差 **`0x30` = 4 条 12 字节记录**。

### 7.2 两种解释

1. **真实缺陷**：两张表本应相同（注册器应写 `0x03805328`），
   当前 `0x30` 偏差可能是重建时的地址/字面量偏差；
2. **设计如此**：这是两张不同用途的表，缺的是"**把注册表搬到分派表**"的步骤。
   佐证：注册表里有 **`0x037FDA78`**，而该函数**执行次数为 0** —— 它很可能就是那个"搬运/初始化"步骤。

### 7.3 下一步判定方法

读 `0x037FDA78`（0x54 字节，`0x037FDA78`–`0x037FDACC`，其字面量池在 `0x037FDACC` 起，
含 `0x037FBD40`（注册器）与 `0x04000102`（TIMER0_CNT）），确认它是否：
- 就是"把 `0x03805358` 的内容搬到 `0x03805328`"；
- 以及它**为什么没被调用**（它无静态 `bl` 调用者，只作为数据指针出现在 `0x037FDA64` / `0x037FDAD8`，
  且 `0x03804A78` 处是 veneer `FUN_03804A70` 的字面量 → 说明它被"表/veneer"间接引用）。

---

## 8. 建议的下一步（按优先级）

| 优先级 | 动作 | 理由 |
| --- | --- | --- |
| **P0** | 读 `0x037FDA78`，判定 §7.2 的两种解释 | 这是唯一"数据层面"可验证的断点，且两侧计数已有(69 vs 0) |
| P1 | 若确认为①：修注册器/分派器的表基址（**ARM7 生成链路可用**，可改 xmap/toml 并重生成） | ARM7 侧改动可落地；ARM9 侧不可（22 错） |
| P1 | 若确认为②：找"搬运"函数的调用者，沿链上溯到"总初始化" | 已连续多层"登记但未调用"（§541/§545/§546） |
| P2 | 让 ARM9 的生成链路可用（修那 22 个错误） | 否则 ARM9 侧任何符号修正都无法落地（**硬约束**） |
| P2 | 用 melonDS（**带 Lua 的版本**）跑一次真机，抓两侧 `0x04000184`/`0x04000180` 写入序列 | 作为"标准答案"对比，可一次性校正协议理解 |
| P3 | 复核 `IE` 为何从不使能 IPC 位（bit16/17） | 若 ARM7 设计上不该被 IPC 中断，则应靠轮询；需解释轮询点为何不消费 |

---

## 9. 调试开关速查（全部默认关闭，不影响默认行为）

| 开关 | 作用 |
| --- | --- |
| `MM3_LABELRESUME=1` | **必需**，启用 label-resume |
| `MM3_STUCKDETECT=1` | 自动检测"最近 8 个块地址落在同一 0x100 窗口"的自旋，打印 `STUCK <cpu> window=…` |
| `MM3_BLOCKCOUNT=<上限>` | 块进入次数直方图（**值是条目上限**，用 `100000`）；退出时打印前 300 名 |
| `MM3_WATCH=<addr>,<len>,<n>[,<stack>]` | 写监视；`MM3_WATCH_STACK=1` 附宿主栈 |
| `MM3_WATCH_RD=<addr>,<len>,<n>` | **读监视**（含 IO 区） |
| `MM3_IPCLOG=1` / `MM3_IPCRECENT=1` | IPC 收发 + 队列深度 + 最近执行地址 |
| `MM3_ENTERIRQ=1` / `MM3_IRQCOUNT=1` / `MM3_ACKLOG=1` | 中断进入点 / 投递计数 / IF 清除日志 |
| `MM3_CALLERPROBE=1` / `MM3_RXPROBE=1` | 对 `FUN_037FB9F8` / `FUN_037FECBC` 打点（打印 sp/lr，进出各一次） |
| `MM3_BADJUMP=1` | 非法间接跳转检测（打印目标/寄存器/栈） |
| `MM3_MEMSTACK=1` | 内存越界访问时打印宿主栈 |
| `MM3_CRT? =1` 系列 | `MM3_CTXTRACE`（上下文保存/恢复四点）、`MM3_THREADLOG`（park/resume）、`MM3_THREADDUMP`（线程表） |

---

## 10. 方法论教训（这些坑已经踩过，请勿重复）

1. **"字面量出现在镜像里" ≠ "那里有访问该地址的指令"**
   判定前必须反汇编确认该位置是**合法指令**（ARM 与 Thumb 都试）。
   本节曾导致 3 次误判（§493/§515/§520）。

2. **`WATCH … pc=` 里的 `pc` 是"最近的块起始地址"，可能滞后**
   判定"谁写了某地址"**必须看宿主栈**（`MM3_WATCH_STACK=1`），不要看 `pc=`。

3. **`DumpBlocks` 混用两种输出格式**（`PCHIST a7:…xN` 与 `entry … count=N`）
   统计时必须同时匹配，否则会得出"从未执行"的错误结论（§551→§552）。

4. **`PCHIST` 的计数是"块进入次数"**
   ~24 次/秒 = 周期轮询；几十万次/秒 = 死循环。判断"卡死"要看数量级。

5. **`Patches.X` 钩子只对"经 `Funcs.X` 调用"的函数有效**
   经向量跳转/标签跳转进入的函数（如 `FUN_02000BC4`）**拦不到**，只能靠 `Recomp.NoteEntry` 计数。

6. **`Environment.StackTrace` 会扰动时序**
   某些偶发路径只在带栈时出现（例如 `0x08000004` 崩溃），结论需在"不带栈"下复核。

7. **ARM9 的生成链路当前不可用（22 个错误）**
   任何"改 ARM9 xmap 再重生成"的方案都会失败，这是硬约束，不要在这上面浪费时间。

---

## 11. 需要审查者重点回答的问题

1. §7 的两张表（`0x03805328` 分派读 / `0x03805358` 注册写）——是缺陷还是两个不同用途？
   `0x037FDA78` 是否就是"搬运"步骤？
2. ARM7 设计上是否本应靠 `IPCSYNC` 轮询消费 IPC？若是，**轮询点在哪、条件是什么**？
   （已知 `IPCSYNC` 被读 768 次/8s，但 `IPCFIFORECV` 只读 1 次）
3. 我们的运行时用 `[0x0380FFFC] = 0x037FB9A4` 作为 ARM7 IRQ 处理入口，这个约定是否正确？
   （ARM7 的 `0x00000018` 在我们的模拟里读出全 `0xFFFFFFFF`，即 BIOS 区未建模）
4. `IE` 从不使能 IPC 位（bit16/17）这一现象，是真实固件行为还是我们 `IE` 写入路径的偏差？

---

## 12. 附：关键地址速查

| 地址 | 含义 |
| --- | --- |
| `0x0200080A` | ARM9 启动向量跳转 |
| `0x02000BC4` | ARM9 启动初始化 |
| `0x02024D4C` | 卡带初始化（ARM9 卡死点） |
| `0x0202924C` | 发命令 6 + 等待 |
| `0x02008760` | 忙位等待循环（`arm9pc=0x02008762`） |
| `0x02115CBA` | 忙位（bit1） |
| `0x020249A8` | 主循环（从未到达） |
| `0x02057C10` | 显示初始化（从未到达） |
| `0x0380FFFC` | ARM7 IRQ 处理入口指针 = `0x037FB9A4` |
| `0x037FB9A4` | ARM7 IRQ 入口（50 次/8s） |
| `0x037FB9F8` | 分派后继续点（50 次/8s） |
| `0x037FB9E0` | 中断位号 → 表项 分派器 |
| `0x0380520C` | 中断分派表（16 项，全合法） |
| `0x037FBB24` | 按原因码查回调的公共体 |
| `0x03805328` | **分派器读的回调表（全 0）** |
| `0x03805358` | **注册器写的回调表（有内容）** |
| `0x037FBD40` | 回调注册函数（69 次/8s） |
| `0x037FECBC` | IPC 接收（读 `IPCFIFORECV`，仅 1 次） |
| `0x037FEB24` | IPC 发送原语（写 `IPCFIFOCNT=0xC408`、读写 `IPCSYNC`） |
| `0x037FDA78` | 定时器初始化 + 注册（**0 次**，高度可疑） |
| `0x03804A70` | veneer → `0x037FD9F4` |

---

# 附录 A：第 190–196 轮修订（**优先级高于正文 §7**）

## A.1 最重要：§7 的结论已被实验反证

正文 §7 认为"注册写表 B（`0x03805358`）、分派读表 A（`0x03805328`）⇒ 中断回调永不执行"。
**这个结论是错的**，原因是**我只读了分派表的前 16 项**，而安装器用 **`r0` 位掩码**索引：

```
实测 0x0380524C（= dispatch[16..23]）：
dispatch[16]=037FBB20  dispatch[17]=037FBB20  **dispatch[18]=037FECBD**  dispatch[19..23]=037FBB20
```

`0x037FECBD` 正是 **IPC 接收函数 `0x037FECBC` 的 Thumb 入口**。

**⇒ 安装器工作正常，IPC 处理函数已被正确安装到"中断位 18"的槽位上。**

### 两张表的真实关系（不是 bug，是分段设计）

安装器 **`FUN_037FBCA4`**（`0x037FBCA4`，0x90 字节）：

```asm
037FBCF8  cmp  sb, #6
037FBCFC  addle r6, sb, #1
037FBD00  mlale sl, r6, r2, r7   ; sl = (sb+1)*12 + 0x03805328  ⇒ A[sb+1]
037FBD04  ble  0x037FBD14        ; sb<=6 → 跳到公共写入
037FBD0C  strne r1, [r4, sb, lsl #2]   ; sb>6 → dispatch[sb] = r1   （r4=0x0380520C）
037FBD18  stmne sl, {r1, ip, lr}       ; 把 {handler, ip, lr} 写进 A[sb+1]（12 字节）
037FBD20  cmp  sb, #0x19         ; 循环 25 个槽（sb = 0..0x18）
```

* **原因码 0..6** → 写入**表 A**（`0x03805328`，12 字节/条）
* **原因码 7..24** → 写入**分派表**（`0x0380520C`，4 字节/条）
* 两者用途不同，**不是同一张表，也不是"搬运缺失"**

### 安装器的调用参数（运行时探针，§196 轮）

```
VEN in r0=0x00040000 r1=0x037FECBD lr=0x037FEB69  ← 来自 IPC 发送原语 FUN_037FEB24
VEN in r0=0x00000001 r1=0x037F8425 lr=0x037F821B
```

`r0` 是**中断位掩码**，`r1` 是处理函数。`r0=0x40000` = bit18 ⇒ 安装 `dispatch[18]`（IPC）✓

> 另一批调用（`MM3_BCA4PROBE`）里 `r0=0` 是**合法的"不装任何东西"**，不是缺陷。

## A.2 同时撤回：`FUN_037FDA78` 不是"表搬运步骤"

正文 §7.2 / §545 / §546 推测它是"把 B 搬到 A"的缺失步骤。**外部审查意见判断正确**：
**它本身就是被注册的回调**。反汇编（§554）：

```asm
037FDA78  ldr  r0,[pc,#0x4c]   ; → 0x03805624（结构）
037FDA88  adds r2,r2,#1        ; 64 位 tick 计数 +1
037FDA98  ldr  r1,[r0,#4]      ; 标志
037FDAB4  strhne r1(0xC1),[r2] ; **TIMER0_CNT = 0xC1（使能定时器 0）**
037FDA9C  ldr  ip,[pc,#0x2c]   ; → 0x037FBD40（注册函数）
037FDAC0  ldr  r1,[pc,#0x10]   ; → 0x037FDA78（**它自己**）
037FDAC8  bx   ip              ; **尾调用 register(0, self, 0)**
```

⇒ 它**把自己注册成原因码 0 的回调**（实测 `0x03805358[0] = 0x037FDA78` 吻合）。
它"执行次数 0"是**结果**（原因码 0 从未被中断触发），**不是原因**。

## A.3 当前（第 196 轮）的真实阻塞点

| 环节 | 状态 | 证据 |
| --- | --- | --- |
| ARM9 发出 `0x4106` / `0x0006` | ✅ | §424/§425 |
| ARM7 IRQ 入口 `0x037FB9A4` | ✅ 运行 50 次/8s | §552 |
| 安装器 `FUN_037FBCA4` | ✅ 运行，`dispatch[18]` 已装 IPC 处理函数 | §560 |
| 分派器 `0x037FBB24` | ✅ 运行 | §556 |
| **IPC 接收函数 `0x037FECBC`** | ❌ **只被调用 1 次** | §522 |
| IPC 中断 `IF` bit18 | 只置起/ack 过 1 次 | §503 |

**⇒ 真正的问题是：IPC 中断只触发了一次，之后再也不触发。**

即：ARM7 第一次把 `0x004D` 收走之后，就再也没有收到"FIFO 非空"的中断；
而 ARM9 后续发的 `0x4106`/`0x0006` 一直躺在队列里。

## A.4 下一步唯一要回答的问题

**为什么 `IF` 的 bit18 只置起一次？**

建议做法（三条并行、都很便宜）：

1. 在每次 `IPCRECV ARM7` 前后打印 `IE2/IF2`（`0x04000210`）的值 —— 看 ack 之后有没有再次置起；
2. 检查 `IPCFIFOCNT` 的 **bit10（Receive FIFO Not Empty IRQ enable）** 是否在第一次处理后被清掉
   —— 若被清，客户机就再也不会收到接收中断（**这是我们运行时一侧可修的**）；
3. 用 `MM3_WATCH_RD=04000184,2,N` 统计 `IPCFIFOCNT` 的**写**与**读**（现在已知只读 6 次）
   —— 确认"接收中断使能位"的历史。

## A.5 仍然成立的结论（不要在下一轮推翻）

* 三个已落地的修复（§5.1 `IndirectJump`、§5.2 16 位 FIFO 读、§5.3 IPC 电平触发）**保留**；
* ARM9 的生成链路不可用（22 个错误）—— **硬约束**；
* ARM7 生成链路可用（`1705 functions, 0 changed`）；
* 所有"静态 `bl` 搜索 = 0"的结论都**不可靠**：ARM7 固件几乎全部是 **veneer 表间接调用**（§548/§559）；
* 判定"谁写了某地址"必须看**宿主栈**；`WATCH` 的 `pc=` 是块地址、会滞后；
* 块直方图有**两种输出格式**（`PCHIST … xN` 与 `entry … count=N`），统计必须同时匹配。

---

# 附录 B：第 190–249 轮更新（**优先级最高，覆盖前面所有结论**）

## B.1 结论先行

**当前唯一被证据支持的阻塞点**：

> **ARM9 在 `0x027E0408 + index*4` 处轮询一个标志位，而该标志区从启动清零之后再没被写过（写监视 8 次全部为 0）。**

因果链：

```
ARM9 发命令（0x4106 / 0x0006）
   → ARM7 应处理并把结果写进 0x027E0408 + index*4（ARM7→ARM9 完成标志区）
      → **从未写入** ⇒ ARM9 的 test_bit 永远为 0 ⇒ 无限重试 ⇒ 停在 0x02008762
```

## B.2 已修复的 3 个真实缺陷（**不要回退**）

| 修复 | 位置 | 效果 |
| --- | --- | --- |
| `IndirectJump` 用了用户态 lr 而非 SVC lr | `LibRecomp/Threads.cs` | frames 190 → ~500/12s，ARM9 35 → 60 MHz |
| `IPCFIFORECV` 缺 16 位读 | `NTRModern/IORegisters.cs` | ARM7 的 `ldrh` 不再落到 GameCard |
| IPC 中断改电平触发 | `NTRModern/IPC.cs` | 不再因 `IME/IE` 未就绪而永久丢失 |

## B.3 已逐一否证的 11 条"最后一道门"假设（**请勿重走**）

| # | 假设 | 否证依据 |
| --- | --- | --- |
| 1 | 回调表 A 未填充 | `dispatch[18]` 已正确装入 IPC 处理函数 `0x037FECBD`（§560） |
| 2 | `IME=0` / 临界区漏退出 | 临界区进入/退出严格交替（33/32，差 1 为退出时仍开着）（§580） |
| 3 | ARM7 卡在 `0x037FC968` | 该等待条件可满足（下一节点 `+0x48` 被 `0x037FE804` 置 1）（§579） |
| 4 | 任务状态无人置 1 | 同上，置位者存在且工作（§579） |
| 5 | 两个"置位函数"缺失 | `0x037FC754`/`0x037FC7F0` 全镜像**无任何引用**，是死代码（§578） |
| 6 | `0x037FCC4C` 是任务入口 / `ldm ^` 语义错 | 它是 `OS_LoadContext`，生成代码正确（§582/§583） |
| 7 | 异常恢复清空 `IF` | `IDLE-IRQ-FAIL` 实测 **0 次**（§597） |
| 8 | ARM7 靠轮询而非中断 | 所谓"768 次 IPCSYNC 轮询"实为**发送原语内部读写**（§600） |
| 9 | 缺周期性电平刷新 | 每事件刷新后 `IPCRECV` 仍为 1，且性能崩塌（0.7 MHz）（§603） |
| 10 | 两个 `Interrupts` 实例 | 同跑哈希一致（§604/§605） |
| 11 | 主 RAM 应为 16 MB / 越界应 open-bus | 两种"更正确"的改法都让游戏**偏离 IPC 路径**（§615/§616） |

## B.4 关键机制性发现（**方法论级别**）

1. **`pc=` 不可作为访问点依据**——它是"最近的块起始地址"，会滞后/错位（§494/§520/§564/§573/§600）。
   判"谁写了某地址"**必须看宿主栈**。
2. **块直方图有**两种输出格式**（`PCHIST a7:…xN` 与 `entry … count=N`），统计必须同时匹配（§551→§552）。
3. **日志上限会制造假象**——三次误判都源于此（§551/§563/§595）。**任何"某事件没有发生"的结论，先确认日志没被截断。**
4. **`Patches.X` 钩子对"经 label-resume 进入"的函数无效**（§585），
   因此本会话里所有基于 `Patches` 的"进入次数"**可能偏低**，应以 `NoteEntry` 计数或 ack 次数为准。
5. **ARM7 固件的调用结构几乎全是"表 + veneer 间接调用"**，
   所以**静态 `bl` 搜索处处为 0 是正常的**，不能据此判断"死代码"（§559）。
6. **"某个字面量出现在镜像里" ≠ "那里有一条访问该地址的指令"**（§493/§515/§520）。

## B.5 一个仍未解的疑点（交给审查者）

`0x027E0408` **超出 4 MB 主 RAM**，我们的模型把它**别名**到 `0x023E0408`（那里恰好是代码/数据）。
但：

* 换成 **16 MB** ⇒ 游戏完全变路（`IPCSEND ARM9` 变 0）；
* 换成 **open-bus** ⇒ 同样变路（`IPCSEND ARM9` 变 0）；
* **只有"4 MB + 别名"** 才能让 ARM9 发出 `0x4106`/`0x0006`。

**⇒ 这说明本作确实在把 `0x02400000+` 当作 RAM 使用，但该区域的"正确内容"我们无从推断。**
**这一处最需要真机对照**（本机 melonDS 为 GUI 版、无 Lua 接口，§607）。

**补充（第 251 轮）**：**已排除"漏掉写入通道"这一可能**——
`NTRModern/DMA.cs`（299 行）已实现且已接在 IO 写入路径（`IORegisters.cs:57-58`），
而写监视里**没有任何来自 DMA 的写**。
⇒ **CPU 两侧 + DMA 全部没有写过该区域**，所以"从未置位"是**事实**，不是测量遗漏。

## B.6 建议的下一步（按价值排序）

| 优先级 | 动作 |
| --- | --- |
| **P0** | 用**带脚本能力的真机模拟器**（melonDS + Lua / 或自行编译）抓 `0x027E0408` 区域在真机上的**初始内容与所有写入** |
| P0 | 若拿到真机数据，则按其内容校准我们的内存模型（很可能只需一个"该区域初值"表） |
| P1 | 在 `0x027E0408` 上做"**写入者考古**"：把 ARM9/ARM7 两侧所有对该区域的写（含 DMA）逐一登记 |
| P2 | 修 ARM9 的生成链路（22 个错误）——**硬约束**，否则 ARM9 侧任何符号修正都无法落地 |
| P3 | 复核 `IE` 从不使能 IPC 位（bit16/17）与 `IME` 恒 0 是否真实固件行为 |

## B.7 当前可复现状态

```
dotnet build → 0 错误        运行 → errors = 0, exit 0
arm9pc = 0x02008762   arm7pc = 0x037FC224/0x037FC968
frames ≈ 100–210 / 6–8 s     arm9MHz ≈ 30–70     arm7MHz = 0.0（口径问题）
vram sum = 56497340（恒定，黑屏）
```

**注意**：`MM3_OPENBUS`、`MM3_A7AUTOACK`、`MM3_IPC_ONLY`、`MM3_IPCREFRESH`、`MM3_IME_FORCE`、
`MM3_FIFOCNT_BIT4`、`MM3_SYNCNOTIFY` 等**实验开关全部默认关闭**，默认行为与基线一致。

---

# 附录 C：最终交接（第 252 轮）

## C.1 这份工程的现状

| 维度 | 状态 |
| --- | --- |
| 静态重编译 | ARM7 **1705** 函数、ARM9 **6258** 函数，产物可运行 |
| 构建 | `dotnet build` **0 错误**；ARM7 可重新生成（1705, 0 changed） |
| 运行 | `errors=0`、`exit 0`、双 CPU 都在执行 |
| 可玩性 | **未达成**：黑屏，`vram sum` 恒定 `56497340` |
| 阻塞点 | **ARM9 轮询 `0x027E0408 + index*4` 的标志位，该位从未被置** |

## C.2 交给下一位工程师的三件事

**① 一个明确的问题**

> `0x027E0408`（ARM9 视角）这一带在**真机**上：初始内容是什么？由谁写？写什么值？
> 我们这边三种内存模型（4 MB 别名 / 16 MB / open-bus）**只有第一种**能让 ARM9 发出 IPC 命令，
> 而第一种恰恰把该地址**别名到了代码区**（所以读到的不是标志）。

**② 一套已验证的工具与方法**（都在 `work/runtime-tool` + `work/pc`）

* `MM3_WATCH[_RD][_STACK]`：读/写监视 + 宿主栈（**判"谁访问了某地址"必须用它，不能看 `pc=`**）
* `MM3_BLOCKCOUNT=100000`：块/函数进入计数（**注意两种输出格式**）
* `MM3_IPCLOG` / `MM3_QDIAG` / `MM3_UPLLOG` / `MM3_IPCRAISE` / `MM3_ACK18` / `MM3_IRQINLOG`：IPC 全链路
* `MM3_RXPROBE` / `MM3_POLLPROBE` / `MM3_LCXPROBE`：函数入口打点（**对 label-resume 进入会漏计**）
* `MM3_MEMSTACK`：越界访问时打印宿主栈

**③ 一份"别再走"的清单**

`PROGRESS_FOR_REVIEW.md` 的 **B.3（11 条已否证假设）** 与 **B.4（6 条方法论发现）**，
是本会话用 250 轮换来的，**请先读完再动手**，能省掉大量重复试错。

## C.3 实话

**没有达成"重建成功"（看到画面）。** 但把问题从"整体黑屏、原因不明"
收敛成了"**一个具体地址上的一个标志位从未被置，且所有已知写入通道都已排除**"。

**最有可能的下一次突破来自**：真机（melonDS + 脚本）在该地址上的**实测数据**，
而不是继续在静态分析里推进——本会话最后 60 轮已多次证明：
**内部能推的都推完了，剩下的需要外部事实。**

---

# 附录 D（第 257 轮）：参考模拟器取证结果——**根因不在 ARM7，而在 ARM9 的 IME**

> 这一轮按审查意见执行 P0：在**可修改源码的参考模拟器**里对目标地址做内存访问取证。
> **没有修改生产 Runtime 的内存映射**，只加了观测点。

## D.1 工具与方法（可复现）

| 项 | 内容 |
| --- | --- |
| 参考模拟器 | `Project/melonDS_CHN`（melonDS 1.1 的分支，本机已有 `C:/msys64/ucrt64` 的 cmake/ninja/Qt6） |
| 构建 | `cd Project/melonDS_CHN/build && ninja`（增量 3 步，秒级） |
| 新增观测点 | `MM3_MW`（主 RAM 读写窗：值/PC/寄存器/帧号）、`MM3_IRQLOG`（真实 IRQ 投递）、`MM3_IMELOG`（IME 写入） |
| 挂接代码 | `work/refwatch_patch.py`；`Project/melonDS_CHN/src/NDS.cpp` 的 `mm3MemWatch`、`src/ARM.cpp` 的 `TriggerIRQ` 探针 |
| 运行 | `MM3_MW=02115CB8 MM3_MW_W=10 MM3_MW_EVERY=0 MM3_IRQLOG=1 MM3_IMELOG=1 ./melonDS.exe <rom>`（stderr 收日志） |
| 对照 ROM | 同一个 `work/recomp/mm3.nds`（重编译输入）与英文原版，行为一致 |

## D.2 三个关键事实

### (1) 地址映射：4 MiB + 别名是**真机行为**，不是巧合
melonDS 原版 `src/NDS.cpp` 未修改处即：
`MainRAMMask = 0x3FFFFF;`（DS 模式）、`MainRAM[addr & MainRAMMask]`（ARM9/ARM7 读写的 `0x02` 段）。
⇒ `0x027E0408` 落到 `0x023E0408`。**B.5 里"16 MiB / open-bus"才是错的。**

### (2) `0x027E0408` **不是完成标志**
`MM3_MW=027E0408` 跑 1216 帧：只有 **f=2、ARM7、pc=0x02380130** 一次 64 字节写入（内容是 Thumb 指令），
此后 **`MWR` 计数为 0** —— 没有任何 CPU 读过它。
⇒ 该区域是"被搬到 RAM 的一段高位代码副本"，此前"ARM9 轮询完成标志"的推断**在启动阶段不成立**。

### (3) 卡住点 `0x02008762` 的真相：**ARM9 自己的 VBlank 中断清掉忙位**
```
02008760  ldr  r1,[pc,#8]      ; 0x02115C80
02008762  ldrh r2,[r1,#0x3a]   ; *(u16*)0x02115CBA
02008764  tst  r2,r0           ; r0 = 调用者掩码
02008766  bne  0x02008762
02008768  bx   lr
```
参考环境按时间顺序（节选）：
```
MWW f=29 cpu=0 addr=02115CBA val=00000002 pc=020084FE   ; 置忙位 bit1
MWR f=29 cpu=0 addr=02115CBA val=00010002 pc=02008764 lr=02029279 r0=2   ; 进入等待
MM3IRQ f=29 cpu=0 pc=02008766 lr=02029279 if=002C0000 ie=00040009 ime=00000001   ; ★等待循环内投递 IRQ
MWR f=29 cpu=0 addr=02115CBA val=00010002 pc=020082BA   ; 中断处理读
MWW f=29 cpu=0 addr=02115CBA val=00000000 pc=020082C0   ; ★中断处理清忙位
```
`IME` 的打开就在同一帧、紧挨着：
```
MM3IME9 f=29 pc=02024F06 lr=02024DC5 val=00000001      ; ★ARM9 写 IME=1
MM3IME9 f=35 pc=02002C3A lr=02002BED val=00000001      ; 之后周期性 1/0（临界区）
```

## D.3 对我们的意义

| 项 | 参考环境 | 我们的 Runtime |
| --- | --- | --- |
| ARM9 `IME` | f=29 起 = 1 | **始终 0** |
| ARM9 IRQ 投递 | 每 VBlank | 几乎不发生 |
| 忙位 `0x02115CBA` | IRQ 处理清 0 | 置 1 后无人清 |
| 结果 | 1 帧内退出等待 | 30 秒不动 |

**"忙位没人清"与"ARM7 不消费 IPC"是同一个错觉的两面**：真正缺的是 **ARM9 的 VBlank 中断**，
而它没进来是因为 **`IME` 没被置 1**。这条链把 `PC_REPORT.md` §619/§620/§621（以及 B.5）的因果解释全部替换掉。

## D.4 下一轮的最小验证（不需要再猜）

1. 端口探针 `0x02024F06`（写 `0x04000208=1` 的指令）与 `0x02002C3A`：ARM9 是否执行到、写值是否 1、落到哪个地址。
   现成线索：我们日志里唯一"非零"IME 写入是 **`0x04000000`**（等于地址本身，bit0=0）——参考环境里也有这一次写，
   说明它是代码行为，但**不是**开中断的那次；真正开中断的 `val=1` 我们从未见过。
2. 若没执行到 `0x02024F06`：对齐"最后一个已执行 PC"，找与参考环境的分叉点。
3. 若执行到而 IME 仍 0：查 `0x04000208` 的写入路径（地址译码 / 8-16-32 位宽度 / 重编译 store 语义）。

## D.5 验收口径（本轮新增，后续所有轮次适用）

> 任何修改，先问"参考环境在同一帧、同一地址是什么值"，再看"改完是否把该值对齐"；
> **不再用"改完跑得更远"作为正确性证据**（这正是审查意见第五条）。

## D.6 端口侧复核（同轮完成）

用 4000 条上限重测 `0x04000208` 的全部写入（`MM3_IMEW=1`，8 秒，490 条）：

```
p=ARM9 : 1 次（开机 size=4 val=0x04000000，bit0=0）
p=ARM7 : 489 次，其中 226 次 merged=1（ARM7 临界区反复开关中断）
```

**⇒ 准确的断点是"ARM9 的 IME 从未置 1"**（不是"IME 从未启用"；那是 §580 触到日志上限的误判）。
参考环境里开中断的是一条确定的指令：`pc=0x02024F06`（`lr=0x02024DC5`）写 `IME=1`，第 29 帧。
下一轮只需回答一个问题：端口是否执行到 `0x02024F06`。

## D.7 端口侧逐条对照（第 258 轮）：**IME 是开的，缺的是 ARM9 的 IPC 中断**

**先纠正 D.6**：上一版"ARM9 的 IME 从未置 1"是**按聚合值统计、未按处理器分别计数**导致的误判。
补上计数后：`IMEw` 464 条中 `p=ARM9` 有 40 条，其中就有 `val=1`；并且它紧跟在 `FUN_02024EFC` 入口之后
（`IEEFC lr=0x02024DC5`，与参考环境调用者逐字节一致）。`IE=0x00040009` 也与参考**逐位相同**。

**逐条对照表**

| 观测点 | 参考环境 | 我们的端口 |
| --- | --- | --- |
| 进入等待 `FUN_02008760` | 进入，`r0=2`、`lr=0x02029279` | **完全一致**（`r0=2`、`lr=0x02029279`） |
| 等待返回 | 投递 IRQ 后返回 | **永不返回**（`WAITout=0`） |
| 清忙位例程 `FUN_020081AC` | IRQ 调用，写 `0x02115CBA=0` | **从未进入**（`CLR=0`） |
| `IME` | 1 | 1 |
| `IE` | `0x00040009` | `0x00040009` |
| `IF` | `0x002C0000`（含 **bit18**） | `0x00280000`（**缺 bit18**） |

**再纠正 D.3/D.4 的"VBlank"说法**：参考环境那次投递的 `IF=0x002C0000`，**bit0(VBlank)=0**；
真正 pending 且使能的是 **bit18 = IPC**。所以打断等待的是 **IRQ18（IPC 接收）**。

**⇒ 缺口精确到一句话**：**ARM7 从未向 ARM9 发送任何东西（回应或 `IPCSYNC`）**
⇒ ARM9 的 `IF.bit18` 永不置起 ⇒ 中断进不来 ⇒ 忙位不清 ⇒ `0x02008762` 死等。

**下一轮的两个观测（不改生产逻辑）**
1. 参考环境：监视 `0x04000188`（ARM7 `IPCFIFOSEND`）与 `0x04000180`（`IPCSYNC`）的写入，
   记录"第几帧、哪条 PC、发了什么"，以及 ARM9 的 `IF.bit18` 何时置起。
2. 端口：同一时刻这两类写入的对照（`MM3_QDIAG`/`MM3_UPLLOG` 已覆盖大半）。

## D.8 第 258 轮收尾：差异收敛到**两条消息**

参考环境（`MM3_IPCLOG` 打在 `IPCFIFO9.Write`/`IPCFIFO7.Write`）：

```
f=24 ARM9→ARM7 004D  ；ARM7 立刻回 004D
f=29 ARM9→ARM7 4106  ；ARM7 当帧回 0x4006   （发送点固定 pc=0x037FECAE）
f=29 ARM9→ARM7 0006  ；ARM7 当帧回 0x0086
f=29 ARM9→ARM7 4007  ；ARM7 当帧回 0x00C6
10 秒计数：ARM9→ARM7 17 条，ARM7→ARM9 779 条
```

端口（`MM3_QDIAG`）：

```
ARM9→ARM7 004D  ；ARM7 回 004D        ✔（机制本身是通的）
ARM9→ARM7 4106  ；无回应             ✘
ARM9→ARM7 0006  ；无回应             ✘
```

**⇒ 本轮把"黑屏"的最后一环钉死为**：
ARM7 的 IPC 接收处理在 `0x037FECBC`，参考环境在 `0x037FECAE` 发回应；
端口里 msgId=1 的 `0x004D` 能回，msgId=0x104 的 `0x4106` 与 msgId=0 的 `0x0006` 不回。

**下一轮唯一目标**：把 ARM7 的 IPC 消息 id 分派链（`0x037FECBC` → `0x037FECAE` 之间）在端口里打点，
回答"收到 `0x4106` 后为什么没走到 `0x037FECAE`"。这仍然是**运行时缺陷**，不涉及内存模型，不需要改硬件模型。

## D.9 第 259 轮：ARM7 接收链拆开 + 中断投递矛盾

**静态（`FUN_037FECBC`，0x8C，Thumb）**
```
037FECE6  bl   0x37FE740          ; 临界区
037FECEC  tst  r1,r7              ; CNT.bit8(接收空) → 直接返回
037FECFA  ... ldr r4,[0x04100000] ; ARM7 IPCFIFORECV
037FED14  index = (msg>>5)&0x1F
037FED1E  r3 = *(u32*)(0x03805690 + index*4)   ; 分发表（ARM7 WRAM，运行时数据）
037FED26  msgId = msg>>6
037FED2A  bl 0x037FB9A0           ; handler veneer（真正入口在 r3）
```
发送助手 = `FUN_037FEC78`（内含 `str → 0x04000188`），与参考环境记录的 `pc=0x037FECAE` 完全对应。

**端口实测（`MM3_IPCPROBE`）**
```
RX n=1 → DISP msgId=1 handler=0x03804B81 → SEND7 0x004D      ✔
RX n=2 （空 CNT 分支直接返回）
之后 5 秒：DISP=0、SEND7=0                                     ✘
```

**矛盾点**：消息确实在队列（`peerSent=2`），`UPL ARM7 ... recvNotEmpty=True`，
`CPSR.I=0`、`masked=0`，但 `IRQCOUNT ARM7 delivered=0 enabledWithPending=0`。
⇒ 只能是 "`Raise` 没置到 ARM7 的 IF" 或 "ARM7 的 IPC 接收不是中断驱动、而是上电时被调用过两次"。

**下一轮第一条命令**：在 `Raise()` 内打印 `IF` 前置/后值与实例标识，再读 `0x04000214` 对照；
以及确认 ARM7 是否进过 IRQ 入口。二者必居其一，一到两次运行即可定案。

## D.10 第 260 轮：不是 IPC 逻辑错，是"ARM7 睡着没人叫醒"

上一轮的两个假设都被否证：

- `IF.bit18` **确实**被置起（`IPCRAISE ARM7 ... if_before=0x19/0x40019`，共 10 次），`IE=0x1040099`、`IME=1`；
- ARM7 的接收**确实**是中断驱动（`RX lr=0x037FB9F8` 在 IRQ 分发器内）。

真正的门限：`probe` 行长期是 `arm7pc=037FC968 arm7MHz=0.0 parked7=1`——
**ARM7 处于 parked（空闲等待）状态、不执行 block，而中断投递只发生在 block 边界的 `HandleEvents` 里**。

参考环境在这一点的行为是硬性的（melonDS `NDS::SetIRQ`）：
```c
if ((cpu == 1) && (CPUStop & CPUStop_Sleep)) {
    if (IE[1] & (1 << irq)) { CPUStop &= ~CPUStop_Sleep; CPUStop |= CPUStop_Wakeup; ... }
}
```
**"ARM7 收到使能中断必须从睡眠醒来"**。

现有 `MM3_A7WAKE=1` 实验：`parked7` 归 0，但整机随后**双 CPU 停摆**（`arm9MHz=arm7MHz=0`，帧停住），
`DISP/SEND7` 仍只有最初一次 ⇒ **不能当修法**。

**下一轮**：先加 `MM3_PARKPEND` 采样确认"有挂起中断时 ARM7 恰好 parked"，
再定位 ARM7 进入 parked 的路径（调用点、park 前 PC/栈）并与参考环境的同一时刻对照，
最后才按"中断唤醒"语义改调度器（默认关闭、可一键回退）。

## D.11 第 261 轮：ARM7 是"被挂起"，参考环境是"忙等"——模型错位造成环形死锁

**参考环境的 `0x037FC968` 是 ARM 忙等循环**（无 SWI/WFI）：
```
037FC968  ldr r0,[r0,#0x4c]
037FC96C  cmp r0,#0
037FC970  bxeq lr
037FC974  ldr r1,[r0,#0x48]
037FC978  cmp r1,#1
037FC97C  bne 0x037FC968        ; 直到 [r0+0x48]==1
037FC980  bx lr
```
`I=0` ⇒ 忙等**可以被中断抢占**；而置这个位的正是 ARM7 的 IRQ 处理链（`FUN_037FECBC`）。

**端口里同一个 PC 的形态是 `parked7=1 / arm7MHz=0.0`**：ARM7 的宿主线程被 `Threads._stopped` 挂起，
根本不执行这个循环 ⇒ 中断投递（只在 block 边界的 `HandleEvents` 里）永远不发生。

**两个既有唤醒实验都不成立（实测）**

| 实验 | 结果 |
| --- | --- |
| `MM3_IRQWAKE=1` | `IRQWAKE` 计数 0；`partnerStopped=0`（说明 `SystemClock.IsStopped` 与 `Threads._stopped` **不是同一个状态**，钩子永远走不到） |
| `MM3_IRQWAKE=1 MM3_CLOCKWAKE=1` | `parked7=0` 但 `QDIAG` 一条都没有、`switches=0`，启动路径整体偏离 |

**环形死锁**：忙等 → 需要 IRQ 抢占 → 端口不跑 ARM7 ⇒ IRQ 不投递 ⇒ 位永远 0。

**下一轮**：在 `Threads` 的 park 点打印 `pc/SP/key`，查明谁把"仍在忙等"的激活挂起；
若是调度判定错误就修判定，若确属 guest SWI 睡眠则补"中断唤醒"语义（不能用清标记的假修法）。

## D.12 第 262 轮：park 是 guest 自己做的，ARM7 停机后时钟被冻结

- **park 位置是 guest 的线程切换例程**：ARM7 两次 park 都在 `pc=0x037FCC48`；ARM9 在 `pc=0x0200373C`。
  也就是说线程挂起不是运行时"乱挂"。
- **冷的事实**：`arm7Stopped=True` 且 ARM7 周期数停在 **54.6M**，而 ARM9 已到 **88.1M**
  ⇒ ARM7 的定时器永不到期 ⇒ 不会有"定时器中断把它叫醒"（§471 的现代复现）。
- **两套状态没打通**：`probe` 一直打印 `partnerStopped=0`，而 `IsStoppedFor(ARM7)=True`，
  所以 `MM3_IRQWAKE` 那条分支从未执行（计数为 0 由此解释）。
- **四种唤醒手段全部失败**（实测）：`MM3_A7WAKE`（整机停摆）、`MM3_IRQWAKE`（分支走不到）、
  `MM3_IRQWAKE+MM3_CLOCKWAKE`（启动路径偏离）、`MM3_WAKE`（无变化）。

**重新定性**：分歧在 **guest 调度器"判定没有可运行线程"这一步**，不在唤醒 API。
参考环境的 ARM7 一直在 `0x037FC968` 忙等、**时钟从未冻结**；端口里最后一个激活也被 park 了。

**下一轮**：在 `pc=0x037FCC48` 的 park 点打印 `ctx` 与线程状态块（`0x03805xxx`）的关键字段，
并与参考环境同帧的同一块内存逐字节比较——这是唯一还没做过的对照。

## D.13 第 263 轮：ARM7 走 SWI Halt，唤醒谓词正确但循环不再推进

```
HALT ie=1040099 if=0 ime=1
HALT ARM7 interrupted=False      (LibRecomp/BIOS.cs:248 HaltCPU)
```

- 唤醒谓词（`Functions.cs:298`）是 `PendingResume != 0 || InterruptsOf(ARM7).IsPending`，
  `IsPending = IME&1 && (IE&IF)!=0` —— **与 melonDS 的 `NDS::HaltInterrupted` 语义一致，代码没错**；
- 但 ARM7 周期数冻结在 54.6M（ARM9 已 88.1M），`arm7MHz=0.0`、`parked7=1`
  ⇒ **Halt 的宿主线程没有推进**；
- `IF` 在 Halt 时刻为 **0**，§626 里那 10 次 `IPCRAISE ARM7` 很可能全部发生在 Halt 之前。

**下一轮二选一（一次运行即可读出）**：在 `SystemClock.Halt` 循环里打印
`isInterrupted()/IF/IE/IME/mine/next`：

| 观察 | 结论 |
| --- | --- |
| 循环体不再执行 | **Halt 与线程 park 两套模型打架**（修：Halt 期间不 park，或把 `isInterrupted` 作为唤醒条件） |
| 循环在跑但 `IsPending` 恒 false | `IF.bit18` 在 Halt 之后确实没置起（回到 `IPC.Send → UpdateIRQs` 的 ARM7 分支） |

## D.14 第 264 轮：定案——Halt 循环在跑，但 ARM7 的 `IF` 恒为 0

`MM3_HALTTRACE`（新开关）输出 30 轮：`if=0x00000000 ie=0x01040099 ime=1`，周期每轮 +~4270。
⇒ 宿主线程没卡死，**是 `IF.bit18` 在 Halt 之后从未置起**（§629.3 二选一取第 2 种）。
`MM3_IPCREFRESH=1` 无效（仍 `DISP=1/SEND7=1`，且速度掉到 0.6 MHz）。

**下一轮**：在 `IPC.Send(ARM9→ARM7)` 时刻打印 `Control / peerSent / receiveNotEmpty / Raise 后的 IF`，
查"`Control=0x8400` 且队列有 2 条，为什么没置起 bit18"。

## D.15 第 265 轮更正：ARM7 会退出 Halt，并在 `0x037FC968` 轮询

把 `MM3_HALTTRACE` 改成全程稀疏采样后，5 秒只出现 3 行（`n=1..3`，没有 `n=20000`）：
**Halt 循环迭代 < 2 万次就结束了**，此后 ARM7 的 PC 长期在 `0x037FC968`（忙等轮询）。

⇒ §630 的"Halt 里 IF 恒为 0"只覆盖了 Halt 的前 ~30 次迭代（那时 IPC 报文还没发），是**时间窗口误判**。
同时 `peerPending=0 / peerSent=1 / ctrl=0x8400` 说明 Halt 时 ARM9 尚未发出 `0x4106`/`0x0006`。

**真正要解释的仍是一句话**：ARM7 在轮询时，为什么只被 IPC 中断打断过两次。

**下一轮**：把 ARM7 的 IRQ 投递做全程定量采样（`MM3_IRQINLOG` 覆盖全程 + `BIOS.EnterIRQ` 逐次打印 `pc/if`），
先回答"ARM9 发出 `0x4106` 之后 ARM7 进没进过 IRQ 入口"。

## D.16 第 266 轮：ARM7 带 bit18 的 IRQ 入口只有 2 次、`pc` 为空，之后 ARM7 完全不再执行

```
18entries=2  totals=0
ENTERIRQ18 #1 total=1 pc= if=0x00040000 ie=0x00040000 ime=1
ENTERIRQ18 #2 total=2 pc= if=0x00040000 ie=0x00040000 ime=1
```
- IPC 中断确实投递过 **2 次**，但**没有返回地址**（从空闲路径进）；
- `ENTERIRQ7TOTAL` 从未打印（阈值 5000）⇒ ARM7 的 IRQ 入口总数远小于 5000；
- ARM9 发出 `0x4106`/`0x0006` 之后，**ARM7 再也没有进过 IRQ 入口**。

完整链条：Halt → 退出（~105 轮）→ 在 `pc=0x037FCC48` 被 park → `arm7Stopped=True`、周期冻结 54.6M
→ ARM9 才发报文 → ARM7 不执行 ⇒ IRQ 不投递 ⇒ 不回应 ⇒ ARM9 死等 `0x02008762`。

**阻塞点唯一：park 之后没有任何机制恢复 ARM7 执行。** 四种唤醒手段（§628.4）已全部失败。

**下一轮**：在 `pc=0x037FCC48` 的 park 点打印 `ctx` 与线程控制块（`R0` 指向的 `+0x00/0x04/0x08/0x0C` 与状态字），
与参考环境同帧同一内存逐字节比较。**在这之前不再改调度器代码。**

## D.17 第 267 轮：参考环境也在 `0x037FCC48` 切换，而且反复轮转

给 melonDS 加了 ARM7 侧 PC 命中探针（`MM3_A7PC`，打印寄存器）。参考环境在同一 PC 上：

```
hit=1 r0=0 r1=038054F8 sp=0380F90C lr=037FC49C cpsr=8000009F
hit=2 r0=0 r1=038057A8 sp=03805B98
hit=3 r0=1 r1=038054FC sp=0380F90C
hit=4 r0=0 r1=038054F8 sp=0380F90C
hit=5 r0=0 r1=038074A4 sp=038078A8
```

⇒ **参考环境在这条 PC 上反复切换、多个激活在轮转**（`r1`/`sp` 都在变）；
端口记录的两处 park 块键（`0x038054F4 / 0x038057A4`）正好是参考 `r1-4`，说明是同一代码点。

**分歧定性**：不是"参考不 park"，而是**参考切得过去、端口切不回来**（park 后没有可运行的 goal thread）。

**下一轮**：在端口同一 PC 打印 `r0/r1/sp/lr/cpsr` 与 `_stopped[key].Count`、当前线程 block/SP，
与参考逐项对照：`sp` 对得上却被 park ⇒ 判定错误；`sp` 对不上 ⇒ 上下文早已分叉。

## D.18 第 268 轮：同点同帧逐寄存器对比——上下文一致，只有"切换判定"不同

端口（`MM3_A7PARKDUMP`）park #2 与参考环境同一 PC 的同一次切换：

| 项 | 端口 | 参考 |
| --- | --- | --- |
| `atPC` | `037FCC48` | `037FCC48` |
| `r1` | `038054F8` | `038054F8` |
| `r2` | `8000009F` | `8000009F` |
| `r3` | `03805C48` | `03805C48` |
| `sp` | `0380F90C` | `0380F90C` |
| `lr` | `037FC49C` | `037FC49C` |
| `cpsr` | `8000009F` | `8000009F` |
| **动作** | **park（挂起）** | **继续执行（不 park）** |

且端口两次 park 的 `atSP`（`0380F90C` / `03805B98`）正好是参考两次命中的两个 `sp` ⇒ **两个激活都存在，上下文没有提前分叉**。

**结论**：这是**线程模型把"正常上下文恢复"误判为"线程切换 + 挂起"**的判定错误，
已被同点同帧逐寄存器对比钉死。之后 `arm7Stopped=True`、周期冻结 54.6M，ARM7 再无执行，
所以 `0x4106`/`0x0006` 永远得不到回应。

**下一轮**：在 park/resume 判定分支打印 `awayBlock/resumeBlock/命中情况`，确认"park #2 之后为什么找不到目标"；
若是"resume 目标 `037FCC48` 与当前块相同却被判成不同块"，就修 `same-block` 判定
（代码里已有 `continue-in-place` 分支，说明这类情形本意是支持的）。修完验收：
`arm7Stopped` 不再为 True、`arm7Cycles` 继续增长、`DISP/SEND7` 出现第 2 次以上。

## D.19 第 269 轮：切换是通的，缺的是"报文到达时 IF.bit18 没再置起"

**更正 D.18 的过头结论**：`MM3_CTXTRACE` 5 秒内记录 **111 条 ARM7 切换事件**，
`save-in/save-out/restore-in/continueAt` 成套、块在 `038054F4/038057A4/038074A0/03806E3C` 间轮转，
`arm7MHz=1.3` ⇒ **ARM7 一直在跑、一直在切换**（park 是切换的正常一步，之后确有 restore）。

**关键事实（采样上限提到 3000、覆盖全程）**：
```
IEIF 行数 = 72；其中 both 含 bit18 = 1（仅最早一次）
ARM9 发出 0x4106 / 0x0006 之后：IEIF 没有任何一行
```
⇒ 两条报文到达后，ARM7 的 `IE&IF` 再没变化，`IF.bit18` 从未被置起。

**同时否证"两个 Interrupts 实例"**：`IPCRAISE ARM7 inst=17653682` 与 `IEIF inst=17653682` **同一个实例**。

**已排除清单**：实例不一致 ✘、电平重断言缺失 ✘（`MM3_IPCREFRESH` 无变化）、
Halt 中收不到 ✘（已退出 Halt 并在轮询）、park 后不再切换 ✘（111 条切换）。

**下一轮唯一目标**：在 `IPC.Send` 的 `UpdateIRQs()` 那一刻打印
ARM7 的 `Control`、`Ends[ARM9].Sent.Count`、`receiveNotEmpty`、`Raise` 前后 `IF`
—— 唯一能区分"条件算成 false"与"算 true 没置上"。

## D.20 第 270 轮：IPC 侧完全正确，缺的是 ARM7 的投递门限

`MM3_SENDIRQ`（`IPC.Send` 内 `UpdateIRQs()` 前后直接读 `IF`）：

```
from=ARM9 v=4106 target=ARM7 ctrl=0x8400 peerQ=1 cond=True ifBefore=0x00000019
after            target=ARM7 ifAfter=0x00040019      ← bit18 置起
from=ARM9 v=0006 target=ARM7 ctrl=0x8400 peerQ=2 cond=True ifBefore=0x00040019
after            target=ARM7 ifAfter=0x00040019
```

- **IPC 侧逻辑正确**（cond、Control、队列都对）；
- `MM3_ACK18` 在报文之后**一条都没有** ⇒ 没人清掉 bit18；
- 报文之后 ARM7 **再没有一次 `ENTERIRQ`**（51 次入口全在报文之前，`if_reg=0x10/0x1`）；
- 但 `PCHIST a7:037FC968 x46` ⇒ **ARM7 在报文之后确实执行了 46 次轮询块**。

⇒ **三件事同时成立**：bit18 置起、无人清除、ARM7 在跑。**唯缺投递门限**
（`HandleEvents` 没把它送进 `BIOS.EnterIRQ`）。

**同时更正 §635**："发送后 `IE&IF` 无变化"是基于 `IEIF` 的间接推断，直接读数证明 `bit18` 是置起的；
`IEIF` 没打印是采样/比较方式所致（同类"采样窗口"教训，本会话第四次）。

**下一轮（最后一个待测点）**：在 `CPU.HandleEvents` 入口对 ARM7 打印
`pc/CPSR/AreIRQsEnabled/IE/IF/IME/IsPending/Cycles vs NextEvent`（限 40 条），
三选一定案：没进 HandleEvents / 进了但 I=1 / 进了且 pending 却不投递。

## D.21 第 271 轮：报文到达后 ARM7 再没进过 `HandleEvents`（投递链断在事件节流）

`MM3_HETRACE`（`CPU.HandleEvents` 入口，ARM7，前 40 条 + 每 2000 条一条）：

```
HE n=14000 cpsr=0x0000009F en=False ie=0x00040000 if=0x00000000 ime=0 pend=False cyc=36797880 next=36802140
HE n=16000 cpsr=0x0000009F en=False ie=0x00040000 if=0x00000000 ime=0 pend=False cyc=42024900 next=42027954
HE n=18000 cpsr=0x8000001F en=True  ie=0x00040008 if=0x00000000 ime=0 pend=False cyc=47076984 next=47077260
HE n=20000 cpsr=0x2000001F en=True  ie=0x00040099 if=0x00000000 ime=1 pend=False cyc=49691306 next=49696112
```

- 采样止于 `n=20000`（≈49.7M 周期），此后再无 `n=22000`；
- 两条报文发生在**这之后**，而 `PCHIST a7:037FC968 x46` 证明 ARM7 报文后仍执行了 46 次轮询块；
- 全程 **`pend=True` 的 HE 行为 0**。

**⇒ "中断进不来"既不是 `I` 位、也不是实例或 `Raise`，而是事件检查的节流**：
生成的块只在 `Scheduler.Cycles >= Scheduler.NextEvent` 时调用 `HandleEvents`；
`Raise()` 里的 `RequestInterruptCheck` 本应把 `NextEvent` 拉到当前周期，
但报文之后 ARM7 依然一次 `HandleEvents` 都没有。

**下一轮**：给 `RequestInterruptCheck` 加日志（`processor/cycles/nextEvent` 前后值），
并确认 `Raise` 之后 `NextEventOf(ARM7)` 是否真被拉到当前周期；
若已拉到而轮询块仍不调用 `HandleEvents`，则说明该轮询块跑在一个不经过检查点的循环里
（很可能是宿主线程 `ResumeThreadAndExit` 直接跳进块中段），需要补检查点。

## D.22 第 272 轮：`RequestInterruptCheck` 正常；§637 的结论按测量方法作废

`MM3_RICLOG`：
```
RIC n=33 ARM7 cycles=48874020 next=48874020 pulled=False ie=0x00040099 if=0x00000010 ime=1 pend=True
RIC n=39 ARM7 cycles=48992122 next=48992122 pulled=False ie=0x00040099 if=0x00000001 ime=1 pend=True
```
`next == cycles`、`pulled=False`、`pend=True` ⇒ **`NextEvent` 与中断检查这一环没有问题**。

**同时作废 §637 的"节流"推断**：§637 依据的是"`HE` 打印止于 n=20000"，
但 `MM3_HETRACE`/`MM3_RICLOG` 都是"前 N 条 + 每 2000 条"的**稀疏采样**——
**看不见第 22000 条只说明没打印，不说明没发生**。这是本会话第五次同类错误。

**下一轮的硬要求（先改测量、再谈修复）**：
1. 给 `HandleEvents`（ARM7）与 `IF.bit18` 加**永不采样的累加器**；
2. 用"`bit18` 置起 → 被 `EnterIRQ` 消耗"之间的 **HandleEvents 调用次数**与**周期数**来判定；
3. 只有这两个数为 0 时，才允许说"投递链断了"。

## D.23 第 273 轮：所有线索收敛到 ~54M 周期——ARM7 停在那儿了

按 §638 要求改用**无采样累加器**（`MM3_HECNT`，每 1024 次调用打印一行）：

```
HECNT arm7Calls=20480 with18=3 ... cyc=50714254
HECNT arm7Calls=21504 with18=3 ... cyc=53353552
（最后一条在第 72 行；两条报文在第 118/120 行）
```

- `arm7Calls=21504` ⇒ **§637"没进 HandleEvents"被彻底否证**；
- 53.35M 周期后不再有新的 1024 次调用 ⇒ **ARM7 在 ~53.3M 后基本停止执行**；
- **两条报文发生在其后** ⇒ 报文到达时 ARM7 已不运行；
- 与独立测得的 `arm7Stopped=True`、`arm7Cycles` 冻结 **54.6M**、§631 的 Halt 结束点 **完全吻合**。

**结论：`IF.bit18` 被置起却无人投递，原因是 CPU 不再运行**（不是中断模型、不是 IPC、不是实例）。

**下一轮**：记录 `arm7Cycles≈54M` 时最后 5 个 ARM7 block PC 与 `IsStoppedFor(ARM7)` 首次翻转，
并在参考环境同周期区间（53–56M）抓 ARM7 PC 轨迹对照，决定是"恢复 ARM7"还是"修正 park 判定"。

## D.24 第 274 轮：找到"ARM7 被判停机"的那一行代码，并给出修复方案

`SystemClock.Run` 的 `finally`（`SystemClock.cs:379-386`）：
```csharp
else if (Current[(int)processor] == thread && !IsStopped[(int)processor])
{
    IsStopped[(int)processor] = true;      // ★ ARM7 在这里被判停机
    Current[(int)Other(processor)]!.Running.Release();
}
```
当 ARM7 的宿主激活 `code()` 返回且没有下一个激活时即停机；此后无宿主线程、`arm7Cycles` 冻结、
`HandleEvents` 不再调用（与 §639 的 53.3M 之后无新采样一致）。

**唤醒路径没有和中断相连**：`WakePartner` 只在 `MM3_IRQWAKE=1` 的调度分支里被调用，而该分支实测从未执行
（`partnerStopped=0` 与 `IsStoppedFor(ARM7)=True` 并存）。

**⇒ 缺的行为一句话**：ARM7 因"没有可运行激活"被标记 `IsStopped` 后，**任何已使能挂起中断都不会唤醒它**
——正是 melonDS `NDS::SetIRQ` 对 `cpu==1 && CPUStop_Sleep` 显式处理的那件事。

**修复方案（§640.1，默认关闭）**：在 `Interrupts.Raise()` 末尾、`IsPending` 为真且目标 CPU
`IsStoppedFor(...)` 且有 parked 激活时，调用 `SystemClock.WakePartner`。
与 §628.4 的 `MM3_A7WAKE` 不同：这次是**从中断置起的那一刻**唤醒，语义与硬件一致。
验收：`IsStoppedFor(ARM7)` 不再为真 + `arm7Cycles` 增长 + `DISP/SEND7` ≥ 2。

## D.25 第 275 轮：实现"中断即唤醒"后，缺陷位置移到唤醒实现本身

在 `Interrupts.Raise()` 末尾加（默认关闭 `MM3_IRQWAKE_ONRAISE=1`）：
```csharp
if (IsPending && SystemClock.IsStoppedFor(processor)) SystemClock.WakePartner?.Invoke(processor);
```
实测：`IRQWAKERAISE=1` 次、`parked7` 1→0，但**整机停摆**（`arm9pc=02003C1C`、`arm7pc=00000000`、双 CPU 0 MHz、`DISP/SEND7` 仍为 1）。

**⇒ 调用点已经正确（中断置起那一刻，符合 melonDS `NDS::SetIRQ` 语义）；失效的是被调用的实现**
——`ResumeThreadAndExit` 无法让一个已完成的宿主激活从保存的上下文继续执行。

**下一步二选一**：
1. 修 `ResumeThreadAndExit`（按保存的 `(PC,SP,CPSR)` 重新进入 recompiled 代码）；
2. **（建议）**把 `park` 改成纯状态保存 `(PC,SP,CPSR)`、`wake` 改成 `RunFrom(savedPc)`——
   与现有 `Recomp.TakePendingResume` / `TryResumeAt` 天然兼容，风险更小。

验收不变：`IsStoppedFor(ARM7)` 不再为真 + `arm7Cycles` 增长 + `DISP/SEND7` ≥ 2。

## D.26 第 276 轮：唤醒的**前提根本不存在**——parked 激活没有 (PC,SP) 记录

试了方案 2（`MM3_PARKRUNFROM=1`：用 `CreateThread` + 按保存的 PC/SP `RunFrom`）：
```
PARKRUNFROM = 0        ← 分支一次都没走到
probe t=4s arm9pc=02003C1C arm7pc=00000000 frames=49 arm9MHz=0.0 arm7MHz=0.0
```
分支条件是 `_saved.TryGetValue(entry.Thread, out saved)`，**没有命中**：
`_saved` 只在 `ContinueAt` 里写，**被 park 的激活从来没被写进去**。

**⇒ park 之后不存在可恢复的上下文**——这解释了所有唤醒尝试为什么都"醒一下就死"：
`ResumeThreadAndExit` 拿已结束的宿主续体去恢复（结果 `arm7pc=0`），而"从保存 PC 重入"无数据可用。

**另一个新观察**：唤醒失败会把**整机一起带停**（`arm9pc=02003C1C`、双 CPU 0 MHz），
说明唤醒路径与调度器的 `Running.Release()` 交接不平衡。

**下一轮**（先补前提）：
1. 在 park 处把 `(PC,SP,CPSR)` 写进 `_stopped` 条目（`pc=037FCC48` 那次真值：`lr=037FC49C / sp=0380F90C / cpsr=8000009F`）；
2. 唤醒时用这组值 `RunFrom`；
3. 同时修 `Running.Release()` 配对。
验收不变：`IsStoppedFor(ARM7)` 不再为真 + `arm7Cycles` 增长 + `DISP/SEND7` ≥ 2。

## D.27 第 277 轮：补上 (PC,SP,CPSR) 后，重入式唤醒第一次跑通（但线程未放行）

改动（默认关闭 `MM3_PARKRUNFROM=1`）：park 时单独记录 `_parkedCtx[thread] = (at.PC, at.SP, ctx.CPSR)`；
唤醒改为 `CreateThread` + `RunFrom(savedPc)`（`wakeCtx.R13 = savedSp`）。

实测：
```
PARKRUNFROM key=0x038057A4 pc=0x037FCC48 sp=0x03805B98 cpsr=0x8000009F   ← 分支命中、上下文正确
probe t=5s arm9pc=02008762 arm7pc=037FC968 frames=144 arm9MHz=44.2 arm7MHz=0.0 parked7=0
DISP=1 SEND7=1 RX=2
```

| 指标 | 旧法（ResumeThreadAndExit） | 新法（RunFrom 重入） |
| --- | --- | --- |
| 整机 | **停摆**（双 0 MHz，frames 49） | **不停**（frames 144、arm9MHz 44.2） |
| 分支命中 | ✘（`_saved` 无记录） | ✔（`_parkedCtx` 有记录） |
| ARM7 恢复 | ✘（`arm7pc=0`） | ✘（仍在 `0x037FC968`，`arm7MHz=0.0`） |

⇒ 重入路径本身是通的，**但新创建的宿主线程没被放行**（`CreateThread` 后线程阻塞在 `Running.Wait()`，
唤醒路径没有像 `ContinueAt` 那样做交接）。

**下一轮**：对照 `ContinueAt` 里 `CreateThread` 之后的交接（`ResumeThreadAndWait`/`HandOff`）补上放行；
验收：`arm7MHz > 0`、`DISP/SEND7 ≥ 2`。

## D.28 第 278 轮：交接的两种做法都不行——需要"登记入队"而不是"立即切换"

| 方式 | 结果 |
| --- | --- |
| A. 不放行（§643） | 系统存活（`frames=144`、`arm9MHz=44.2`），但新线程阻塞在 `Running.Wait()`，`arm7MHz=0.0` |
| B. 立即放行 `ResumeThreadAndExit` | `ThreadTerminated` 从 `Raise()` 抛出，**整机冻结**（`arm9pc=02003C1C`、`arm7pc=00000000`、双 0 MHz） |

原因：`ResumeThreadAndExit` 会 `throw new ThreadTerminated(thread)`，
从 `Interrupts.Raise()` 里抛会把**发起中断的那条执行栈**一起展开；不抛则新线程永远等不到 release。

**⇒ 需要的是"登记一个可运行激活，等下一次正常交接时放行"**，现有 API 没有这个入口。

**下一轮**：在 `SystemClock` 加 `EnqueueRunnable(processor, HostThread)`，唤醒只入队；
在 `HandOff`/`Run` 的 `finally` 里按队列放行。验收：`arm7MHz>0`、`DISP/SEND7 ≥ 2`、整机不停摆。

## D.29 第 298–301 轮：收敛到"启动初始化多写了一个字段"

**证据链（全部可复现）**

1. `MM3_WATCH=02115CB8,8`（可靠、不依赖 `Patches`）记录到端口里该结构的**全部**写入：
   ```
   W 02115CB8 = 0 pc=020008BC   （启动初始化，32 位）
   H 02115CBC = 1 pc=0200A964
   H 02115CBA = 0 pc=02004998
   H 02115CBA = 2 pc=02008490   ← ★ 置忙位
   （之后无人写 0）
   ```
2. `MM3_WATCH_STACK` 显示该写入的调用链：`FUN_02024D4C → FUN_0202924C → FUN_02008478`，
   即**启动初始化链**，不是运行时握手。
3. 参考环境的初始化阶段（f=1–19）**不写** `0x02115CBA`；那里的 `=2` 出现在 **f=29 的运行时字段位操作**（§622.4）。
4. `FUN_02008478` 前导表明：**数组基址就是调用者传入的 `r2`**，写入值 `2` 是常量，
   对每个 8 字节元素各写一次 ⇒ 落到 `0x02115CBA` 说明**基址非对齐**。

**⇒ 结论**：端口启动时多跑了一次"数组初始化"，并用了一个会落到 `0x02115CBA` 的基址；
ARM9 随后按游戏逻辑等这个"忙位"被清除，而真实路径从未设置过它 ⇒ 永久等待（黑屏）。

**下一轮只有两个问题**（都不需要新假设，各一次运行可答）：
1. 调用者 `FUN_0202924C` 传给 `FUN_02008478` 的 `r2` 从哪算出来？
2. 参考环境里 `FUN_02008478` 是否被调用、`r2` 是多少？
   （把已实现的 `mm3Arm7PcHit` 挂到 ARMv5 执行路径即可获得 ARM9 的 PC+寄存器命中。）

## D.30 第 302 轮（最后一轮）：撤回 §665/§666，方法库再补一条

`MM3_INITPROBE`：
```
INIT n=1 lr=0x02029271 r0=0 r1=4 r2=0x021291D8 r3=0x10
```
`FUN_02008478` 只被调用一次，基址 **8 字节对齐**（`0x021291D8`），循环上界来自 `r3=0x10`，
初始化 16 个元素到 `0x021291DC`–`0x02129254`，**与 `0x02115CBA` 无关**。
⇒ §665/§666 的"初始化链写了忙位 / 指针错位"**撤回**。

原因：`MM3_WATCH` 的 `pc=` 来自 `RecentAddresses`（最近**块**起始地址，会过期），`WATCH_STACK` 同源。
**方法库补充**：`WATCH pc=` 只能当方向，不能当"就是这条指令"的证据。

**下一轮第一条命令**：在 `ARM9.Memory.Write16` 里加"地址过滤 + **真实指令地址**"的探针
（PC 必须来自 recompiled 代码当前执行点，而不是 `RecentAddresses`），
用它回答"谁在哪条指令上把 `0x02115CBA` 写成 2"。

**仍然成立的事实**：忙位被置 2 后无人清 0（多点一致）；参考环境里它是 f=29 置位、IRQ 处理清 0；
默认路径 ARM9 进了 200 次中断（中断链通）；唤醒实验能让 ARM9 离开 `0x02008762` 但那条路不开 IME。
