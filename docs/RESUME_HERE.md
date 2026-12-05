# 从这里继续（给下一个会话的第一页）

> 入口页（2026-11-20 第 44 批重写，压缩了 360 行的追加日志）。
> 细节史在 `PC_REPORT.md`（§882–§919）；施工图在 `THREADMODEL_PLAN.md`；
> ARM7 模块初始化专项审计在 `AUDIT_ARM7_MODULE_INIT.md`。

## 现状一句话

端口能启动、双 CPU 能跑、**模块注册已达到参考值 `0x37FF0`**，
但**画面仍全黑**（`vram sum` 恒为 `56497340`）。
判断进度**只用 `vram sum`**，不要用 `frames`。

## 当前推荐运行配置

```bash
cd work/pc && dotnet build pc.csproj -c Release
cd work/pc/bin/Release/net10.0
MM3_LOOP7=1 MM3_LOOP9=1 MM3_TASKS=1 MM3_LABELRESUME=1 MM3_PARKTICK=1 ./mm3.exe --seconds 15
```

实测（15 秒）：注册字 `0x00037FF0`、`parked9=0 parked7=0`、`arm7MHz≈67`、
无 `GAME ERROR`、`vram sum` 不变。

## 已确认解决/正常（都是实测）

| 项 | 证据 |
| --- | --- |
| ARM7 模块初始化**会返回** | `MM3_TASKS`：任务创建返回给创建者（§909） |
| 注册字 = 参考值 `0x37FF0` | `MM3_PEEK_AT=02FFFF88`，多次复现 |
| 单执行循环（ARM7 + ARM9） | `MM3_LOOP7`/`MM3_LOOP9`：`parked=0`、无宿主线程 park（§915） |
| SDK 恢复跳板 | `0x037FCC48 → bx lr → 0x037FC49C`，与 melonDS 逐字段一致（§890） |
| 卡带传输 | `CompletedTransfers` 随时间增长（§911.33） |
| ARM9 调度器/选择器/LoadContext | 全链路 trace 正常（§911/§916） |
| ARM9 进入空闲循环 `0x02003630` | **块跟踪**命中（函数 trace 不可靠，§916.8） |
| ARM7 boot 段数据搬运 | `FUN_02380000/FUN_02380100` 各执行 1 次（§912.24） |
| ARM9 LZ77 解压函数本身 | 参数与 ROM 表一致（§912.17） |

## 当前唯一缺口（本轮收敛到这条）

```
显示初始化从未执行：
  参考 MM3_WWATCH=04000000 → 7 次 DISPCNT 写入
  端口 MM3_WATCH=04000000  → 0 次

调用链：FUN_02024D4C →(0x02024D74) FUN_0202829C →(0x020282CC) FUN_02001654 → DISPCNT
实测：FUN_02024D4C 进入 1 次，但 ThreadYield to 0x02003630（切到空闲任务）后再没回来
```

补符号**无效**：已加 `0x02001640`/`0x020016B0` 到 `fixups_arm9_dsd.json`（备份 `.bak6`），
重新生成 6261 函数 / 127 changed，构建 0 错误，但 DISPCNT 仍 0 次写入（§919）。

另注：`FUN_02024D4C` 调用时 `r3=0x2968`（§766 记录过的"错栈弹值"特征），参数可疑。

## 下一轮唯一动作（本轮已把断点定到根）

**断点位置**（§919.17–§919.26）：

```
0x02000BC4 (FUN_02000BC4, 由 ITCM 引导以 bx r1 进入, lr=0xFFFF0000)
  → 0x02000BCE bl FUN_02024D4C
      → 0x02024D4E bl FUN_0202D428   ← 三层都在这里被 ThreadYield(0x02003630) 打断
```

**同一次 `ThreadYield(0x02003630)`（切到空闲任务）把整条 C# 栈丢掉**，
此后没有任何机制回到 `0x02024D53` / `0x02000BD2`。

**修法**：切到空闲任务的 yield，在 `throw` 之前把真实的 `ctx.R14`
（调用点返回地址，如 `0x02024D53`）压进 unwind，让 `PendingResume` 机制在恢复时接上。
注意与 §903.5 的失败区别：**不要压 `stoppedAt`**（那是 `0x037FCC48`，无用）。

判据：`MM3_WATCH=04000000,4` 出现写入 ⇒ 再看 `vram sum`。

## 不要再去试（都实测失败）

| 方向 | 结果 |
| --- | --- |
| `MM3_TRAMPOLINE` | 唤醒 +0.25% |
| `MM3_TIMERPUMP` | 注册字掉到 `0x33080/0x37080` |
| `MM3_PARKIRQ` | 跳 `0x400`；判 I 位后永不投递 |
| `MM3_CTXPARK` | 现场修对、恢复的是"错的人" |
| `MM3_YIELDSTACK/2` | 只压 1 条或结果更差 |
| `MM3_A9WAITBOOT`（自旋/让出） | 均死锁 |
| `MM3_ARM7FIRST` | 两 CPU 同时停滞 |
| `IDLESCHED`/`IRQPARKDELIVER`/`IME_FORCE`/`BLOCKKEY` | 均停在 `0x37CA0` |

## 观测陷阱（务必遵守）

| 字段 | 不能用来判断 |
| --- | --- |
| `MM3_WATCH` 的 `pc` | 写入指令地址（是 `R15`，Thumb +4 / ARM +8） |
| `MM3_TRACE_FUNCS` 的命中次数 | 函数是否执行（符号边界/Thumb 位问题；**用 `MM3_BLOCKTRACE`**） |
| `MM3_A7PC` 的 `lr` | 调用者 |
| `TRACE` 的 `depth` | 递归深度 |
| `MM3_A7RECENT` 出现同一地址 | "在推进"（循环也会重复） |

## 常用命令

```bash
# 基线判定（≥3 次取多数值；约 1/4–1/5 会给 0x378A0/0x37880）
work/check_baseline.sh 3 8
work/check_baseline.sh 3 8 MM3_LOOP7=1

# 注册字 / 就绪链 / 切换序列 / 显示寄存器
MM3_PEEK_AT=02FFFF88 …
MM3_READYLIST=1 MM3_A9SEL=1 …
MM3_LOOPLOG=1 …
MM3_PEEK_IO=04000000,04000240 …   （16 位读；读未写过的显示寄存器会抛 unsupported，属正常）

# 参考环境（melonDS，需 export PATH="/c/msys64/ucrt64/bin:$PATH"）
MM3_CPU=1            # 每帧 ARM9 PC/CPSR/halt
MM3_A7PC=<hex>       # ARM7 PC 命中（仅 ARM7）
MM3_WWATCH=<hex>     # 写监视（主 RAM 与 I/O 都能命中）
MM3_MW=<hex> MM3_MW_W=<len>   # 主 RAM 读写监视（含 pc/lr/r0/r1）
MM3_PEEK_FILE=… MM3_PEEK_RANGE=<addr>:<len>  # 内存 dump
```

### 关键补充（§919.28）：`MM3_TASKS` 误判了"切到空闲任务"

```
LOOP7 yield n=16 pc=0x02003630 block=0x02113AB0 lr=0x02003329
TASK queued pc=0x02003630 block=0x02113AB0 creator-lr=0x02003329
```

⇒ 判据 `ctx.R14` 是代码地址且 ≠ 目标」把**任务切换**误当成**创建任务**，
于是把控制权交给了另一个任务的地址 `0x02003329`，初始化链的真实返回地址 `0x02024D53` **丢失**。

**修法**：区分 A（真创建，目标任务从未运行）与 B（真切换，目标已是已存在任务）。
对 B 类：不排队、不 return-to-creator，而是把 `ctx.R14` 压进 unwind 以便恢复。

### 进展（§919.32）：误判已修复，但链仍断

已在 `Boot.cs` 的 `MM3_TASKS` 分支加入 `!IsExistingTask(...)` 判据（检查 `PendingTasks` 与
ARM9 就绪链表 `[0x02113AA8]`）。实测 `TASK queued pc=0x02003630` **不再出现**（误判排除），
但 `FUN_02024D4C → FUN_0202D428` 仍在同一 yield 处断开，DISPCNT 仍 0 次。

⇒ 下一步：对 **B 类 yield（切到已存在任务）**，在 `throw` 之前 `PushUnwind(ctx.R14)`
（保存真实调用点，如 `0x02024D53`）。**不要压 `stoppedAt`**（§903.5 已证无用）。

### 负结果（§920，已完整回退）

- `MM3_YIELDRET`（切走前 `PushUnwind(ctx.R14)`）：只压 1 条、DISPCNT 仍 0 次。
- `SeenTasks` 判据（按"曾切到过"判定已存在任务）：**注册字 `0x37FF0` → `0x33880`**，
  并出现 CLR 断言 `Attempt to execute managed code after the .NET runtime thread state has been destroyed`。
- 两项均已回退；当前状态 = §919.32（`IsExistingTask` 链表版 + `MM3_TASKS` 原判据），
  已验证 `peek7 = 0x37FF0`、`exit=0`、无断言。

⇒ **"切走前压栈"这条路不成立**（与 §903.5 同结论）。根因仍是线程模型：
被 `ThreadYield`（异常展开）打断的 C# 调用链无法恢复。

**建议方向**（不再加压栈）：把"切到空闲任务"从 `throw` 改成"可重入 yield"
（保存续点 + 寄存器快照，在同一 C# 栈上返回），或按 `THREADMODEL_PLAN.md` 第 3 步
把 ARM9 切换改成显式任务表 + 循环内切换。

### 新进展（§921）：`MM3_YIELDSAVE=1` 安全记录续点（默认关）

```csharp
// Boot.cs：不碰 unwind 栈
private static readonly List<(uint PC, uint Block)> Continuations = [];
// ThreadYield 时记录 (ctx.R14, yield.Block)
```

15 秒实测：记录 8 条（ARM9 2 条 + ARM7 6 条），**注册字保持 `0x37FF0`，无回归**。

同时澄清：进程**退出期**的 CLR 断言 `Attempt to execute managed code after ...`
是既有问题（基线与本轮都有，出现在 `shot` 之后），与 `MM3_YIELDSAVE` 无关。

**下一步（未实现）**：给这些续点加消费方——空闲任务结束后，若有对应任务块已就绪的续点，
就用 `RunFrom(ctx, entry.PC)` 直接重入（不走 unwind / PendingResume）。

### 续点消费方（§921.5）：已实现但未触发

- `TryTakeContinuation` + `StartLoop` 空闲分支的消费代码已就位；
- 实测 20 秒：`YIELDSAVE` 记录 11 条，**`YIELDRESUME` 0 次**，DISPCNT 仍 0 次，注册字仍 `0x37FF0`。
- 原因：消费代码在"入口返回"分支，而 ARM9 一直停在 `0x02003510`（调度器内），**从未返回**。

**下一步**：把消费点挪到 `yield.PC == 0x02003630`（ARM9 空闲任务）的 yield 处理里——
先 `pc = contPc; continue;`，让被切走的链先跑完，而不是先切到空闲任务。

### 基线噪声提醒
本轮连续采样默认基线得到 `0x33080 / 0x37880 / 0x378A0 / 0x37CA0 / 0x37CA0`，
**波动比 §899 记录的更大**，单次结果不可作判据（必须 ≥3 次取多数）。

### 关键负结果（§921.10–§921.12）：`CallerLR` 在抛出点也取不到正确值

已在 `ThreadYield` 增加 `CallerLR` 字段并在**抛出点**捕获 `ctx.R14`，实测仍是：

```
YIELDSAVE ARM9 pc=0x02003328 block=0x02115DC8    （调度器自己的 LR）
（从来没有 0x02024D53 —— 显示初始化链第三层的返回地址）
```

**原因**：`ThreadYield` 由 ARM9 调度器的 `OS_LoadContext` 抛出（深度 ≈ `0x02003156`），
`ctx.R14` 属于调度器。显示初始化链的返回地址**只在 guest 栈上**（`sp≈0x027E3A90`）。

⇒ **"保存调用点"这条路在机制上无效**。下一步只有两条：
1. 从 **guest 栈**扫描返回地址链（`ctx.R13` 起，筛落在代码区的值）；
2. 按 `THREADMODEL_PLAN.md` 第 3 步：把 ARM9 切换**移出 `throw` 路径**，
   改成显式任务表 + 循环内切换（不再依赖 C# 调用栈）。

### 三种"抓续点"方式全部失败（§921.13–§921.15）

| 方式 | 抓到的值 | 为什么错 |
| --- | --- | --- |
| `stoppedAt.PC`（§903.5） | `0x037FCC48` | SDK 跳板，不是续点 |
| `ctx.R14`（§920/§921.10） | `0x02003328` | 调度器的 LR |
| guest 栈扫描（§921.13，`MM3_YIELDSTACKSCAN`） | `0x02003156` 等 | `OS_LoadContext` 已切到 SVC 栈，扫到的是调度器的栈 |

**根因**：`ThreadYield` 由 `OS_LoadContext` 抛出，那时 `ctx` 的寄存器与栈都属于**调度器**。
被切走那条链的续点只存在于它**自己的 C# 栈帧**里，无法经异常传递。

⇒ **唯一剩余方向**：把切换移出 `throw` 路径（`THREADMODEL_PLAN.md` 第 3 步）——
`OS_LoadContext` 不再抛异常，而是返回一个"切换请求"，执行循环在同一层完成切换；
被切走的链天然保留在自己的 C# 栈上，回来时自然继续（**不需要传递任何续点信息**）。

### 断点已收敛到"块边界"（§923.14–§923.16）

```
FUN_02007FF0  push {...}      ← 执行了
               bl 0x020098A4  ← **没执行**（块跟踪 0 次）
```

⇒ `ThreadYield` 不是任何 guest 调用抛的，而是**生成代码的块边界 `HandleEvents`**
（`Scheduler.Cycles >= NextEvent`）触发的；事件处理里发生 OS 切换，
把 5 层 C# 帧全部展开。

**完整链**：`0x02000BC4 → FUN_02024D4C → FUN_0202D428 → FUN_02008114 → FUN_02007FF0 → 块边界`
之后 `FUN_0202829C`、`FUN_02001654`（DISPCNT 写入者）**从未执行**。

**因此修法**：让 `HandleEvents` 在初始化链执行期间不触发切换，或让切换不走异常
（`THREADMODEL_PLAN.md` 第 3 步）。

### 基线噪声修正（§923.17）
默认基线实测约 **1/2** 给退化值（`0x33080`/`0x37880`），比 §899 的估计更频繁；
判定必须 ≥3 次取多数。`MM3_LOOP7+LOOP9+TASKS` 稳定给 `0x37FF0`，不受此噪声影响。

## **重大进展（§925，第 562 轮）：DISPCNT 首次被写入**

把 `MM3_INITGUARD=1` 的守卫函数从 5 个扩到 **11 个**后，实测：

```
WATCH ARM9 W 04000000 = 00000000  pc=0202829C
WATCH ARM9 W 04000000 = 00010000  pc=02001850    ← ★ 首次写入 DISPCNT（bit16）
MM3_WATCH=06000000,8  → 0 次（VRAM 仍未写）
vram sum 仍 56497340
```

⇒ **显示初始化终于开始执行**（此前 20 秒 0 次）。这是本会话第一次让端口的显示代码真正跑起来。

**当前推荐配置**：
```bash
MM3_LOOP7=1 MM3_LOOP9=1 MM3_TASKS=1 MM3_INITGUARD=1 MM3_LABELRESUME=1 MM3_PARKTICK=1 ./mm3.exe --seconds 25
```

**下一步**：沿 `0x0202829C` / `0x02001850` 继续（VRAM 映射 / BG / 调色板），
判据仍是 `vram sum` 变化。守卫列表见 `Program.cs` 的 `MM3_INITGUARD` 块（11 个函数）。

### 显示初始化已开始，但 VRAM 未映射（§925.13–§925.18）

```
端口：DISPCNT 2 次写入（bit16）、BG0CNT 2 次、调色板清零 2 次、VRAMCNT 1 次（值 0）
参考：VRAMCNT 12 次写入（lr=0x020282D8 / 0x020282EC）
```

⇒ **VRAM bank 从未被映射**，这是 `0x06000000` 无写入的直接原因。

**关键线索**：参考的映射调用点在 `0x020282D8`/`0x020282EC`，而端口已跑到 `0x0202829C`（DISPCNT 写入），
但 `MM3_BLOCKTRACE=020282D4-020282E0` **命中 0 次** ⇒ 链在 `0x0202829C` 之后又断了。

**下一步**：继续用 `MM3_INITGUARD` 的同一手法给 `0x020282xx` 区上加守卫，
让链走过 `0x020282D8`，直到 `0x04000240` 出现非零写入。

### 显示链已推进到 `FUN_0202829C` 尾部（§926）

`FUN_0202829C` 是 **ARM 函数**（之前用 Thumb 反汇编是错的），其结构：

```
020282C4  str r1,[r0]           ← DISPCNT 写 0x5000（已执行）
020282CC  blx 0x02001654        ← 已返回
020282D4  blx 0x02002718        ← 已返回（r0=0x04000249）
020282D8  mov r0,r7
020282DC  mov r1,#0x06800000    ← VRAM 地址
020282E0  mov r2,#0x0A4000      ← 长度
020282E4  bl 0x01FF9814         ← **从未执行**（该函数被调 4 次，但 lr 都不是 0x020282E8）
```

⇒ 断点在 `0x020282D8`–`0x020282E4` 之间（三条不含调用的指令）⇒ 又是**块边界切换**。

**下一轮**：查 `0x020282D8` 之后的块为何不执行（`MM3_BLOCKTRACE=020282DC-020282E8` 命中 0 次），
说明该块从未进入 —— 需要确认 `FUN_0202829C` 是否真的执行到 `0x020282D8`
（也许在 `0x020282D4` 的返回路径上就离开了）。

## **重大进展（§927，第 564 轮）：显示初始化已完整执行到"清屏"阶段**

之前"VRAM memset 未执行"是**trace 打印上限**造成的误判（`MM3_TRACE_MAX` 默认 12，我用了 4）。
提到 60 后实测：

```
FUN_01FF9814 in r1=0x06800000 r2=0xA4000 lr=0x020282E8   ← VRAM 清零 640 KiB
FUN_01FF9814 in r1=0x05000000 r2=0x400   lr=0x02028300   ← 主调色板清零
FUN_01FF9814 in r1=0x05000400 r2=0x400   lr=0x02028310   ← 副调色板清零
FUN_01FF9814 in r1=0x07000000 r0=0xC0    lr=0x02028328   ← OAM 初始化
FUN_01FF9814 in r1=0x07000400 r0=0xC0    lr=0x02028338
FUN_0202829C out r0=0x00010000 unwinding=False          ← 函数完整返回
```

⇒ **DISPCNT / BG0CNT / VRAM 清零 / 双调色板 / OAM 全部执行**。
`vram sum` 不变是因为**画面内容本身就是全 0**（刚清屏），不是初始化失败。

**下一步**：等真正的绘图（BG 数据 / 精灵 / 3D）。查 ARM9 是否离开 idle 桩 `0x02008762`
进入主循环，以及 `0x06000000` 是否有新的写入。

**教训**：`MM3_TRACE_MAX` 太小会造成"函数未执行"的误判——这也是观测陷阱之一。

## 执行层已与参考等价，缺口锁定为"VRAM 图形数据从未写入"（§930，第 567–568 轮）

**推荐配置**（本轮新增两项移植）：
```bash
MM3_LOOP7=1 MM3_LOOP9=1 MM3_TASKS=1 MM3_INITGUARD=1 MM3_IRQRESCHED=1 MM3_LABELRESUME=1 MM3_PARKTICK=1 ./mm3.exe --seconds 20
```

**已与参考等价的观测**：

| 项 | 端口 | 参考 |
| --- | --- | --- |
| ARM9 常态 | WFI `0x02004CA4` | WFI `0x02004CB0` |
| 任务轮转 | 14 次切换（`MM3_IRQRESCHED` 后） | 有 |
| 标志字 `0x02115DA4` | 00/01/05/0D 循环 | 相同 |
| 显示初始化 | DISPCNT/BG0CNT/VRAM 清零/调色板/OAM 全执行 | 相同 |
| 注册字 | `0x37FF0` | `0x37FF0` |
| **VRAM 数据写入** | **0 次** | 有 |

**唯一缺口**：参考第一次 VRAM 写入来自 `0x02058020`（`lr=0x02057FF5`，16 位成组写）；
端口 `MM3_BLOCKTRACE=02058000-02058060` **命中 0 次** ⇒ 该绘图函数从未被调用。

**下一轮**：找 `0x02057FF5` 的调用者（游戏主循环/场景加载），逐级确认哪一层没走到。

## 绘图链的根找到了，就是 `FUN_02000BC4`（§931，第 569 轮）

**调用链（4 层，全部 0 次执行）**：
```
FUN_02000BC4 → FUN_020249A8 → FUN_02058A2C → FUN_02057C10 → FUN_02057FF0 → FUN_0205800C（VRAM 写）
FUN_02000BC4 → FUN_020CFD58 → FUN_020CF5A4 → FUN_0205800C（VRAM 写）
```

**端口实测**：`MM3_BLOCKTRACE=02000BC4-02000D90` → **只有入口块 `0x02000BC4`**。
即使加了 `MM3_INITGUARD`（16 个函数）+ `MM3_IRQRESCHED`，它仍然只执行 `push` 就被切走。

**根因**：它由 ITCM 引导以 `bx r1` + `lr=0xFFFF0000` 进入（§919.21），
端口没有把它当"一次性启动调用"处理。

**下一轮**：在 `Boot.StartLoop` 进入 `0x02000BC4` 前直接置 `InitGuardDepth=1`，
让它整段执行完再清零。判据：`FUN_020249A8` / `FUN_02058A2C` 命中 > 0 ⇒ VRAM 写入。

## 参考侧逐帧轨迹已取得，可用于逐帧差分（§941，第 579 轮）

```
参考 MM3_CPU=1：
f=1  02000804 sp=03002F7C
f=2-19  020009Cx（BIOS/中断处理为主）
f=25-27 FFFF01E4 / FFFF010C（BIOS 区）
f=28 02003C24
f=30-32 0200A512 / A51C / A528   ← FUN_0200A4B4 循环体
f=35 02004CB0                     ← WFI（已进入 idle）
```

**关键**：参考在 **~30 帧（0.5 秒）** 就完成了初始化并进入 WFI。
端口长期停在 WFI 但更早的分叉点未定位。

**下一轮**：逐帧对比（参考 `MM3_CPU` vs 端口 `probe` 的 `arm9pc`），
找出**第一次分叉**的帧号与 PC。这是最直接的差分法。

## **因果链已闭合（§942）：唯一起因是 `0x02115C80` 区域未被解压结果填充**

逐帧差分（本轮新增 `MM3_FRAMEHIST`）给出同精度对照：

```
参考 1071 帧：1071 次在 0x02004CB0（真 idle）
端口  400 帧： 343 次在 0x02008762（自旋）
```

`0x02008760` 是极短自旋函数：
```
02008760 ldr r1,[pc,#8]        ; r1 = 0x02115C80
02008762 ldrh r2,[r1,#0x3A]    ; r2 = [0x02115CBA] ← 端口实测 = 0x0000
02008766 bne 0x02008762        ; 恒为 0 ⇒ 无限自旋
```

**完整链条**：解压输出落点错（参考→0x02115C80，端口→0x02000B88）
→ [0x02115CBA]=0 → 自旋 86% 时间 → 进不了真 idle → 绘图分支不启动 → vram 不变。

**最后一步**：查谁把压缩数据放到 `0x020D1AF8`（参考是压缩数据，端口是代码）。
精确对照见 PC_REPORT §942.12。

## 最后一步已明确（§951，第 589 轮）：解压输出没有落到 `0x02117FC0`

**已验证正确的部分**：
- `Boot.CopyAutoloadPayload`：file `0x1179C0` → RAM `0x021139C0`（4648 字节），回读一致 ✅
- 搬运器读到的源数据 `0x70B77119` 与 ROM `@0x02117FE0` 一致 ✅

**唯一错误**：ROM `@0x02117FC0` 是**压缩数据**（`dest=0xBB5B9B31` 之类非法表项），
guest 解压后才是合法表项（`dest=0x01FF8000 len=0x45A0`）。
端口解压的输出落到了 `0x02000B88`（表头），**没有落到 `0x02117FC0`**。

⇒ 下一步：手写 C# LZ77 解压，输入 `0x021139C0` 载荷，输出 `0x02117FC0`。
判据：`[0x02117FC0]` 变合法表项 ⇒ `[0x027E0014]` 正确 ⇒ `vram sum` 变化。
