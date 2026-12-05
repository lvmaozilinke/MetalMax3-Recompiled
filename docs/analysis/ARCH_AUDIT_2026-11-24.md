# Guest Execution Context per-task 架构迁移前审计（2026-11-24）

**本轮只读，未修改任何文件（除本审计文档）。**

## 结论先行

**NOT SAFE TO IMPLEMENT（按你给定的边界）。**

原因不是方案错，而是**当前生产 host 根本不跑 explicit 引擎**：
生产 `pc/` 用的是 void 生成代码（`public static void FUN_xxx(RecompContext ctx)`），
explicit 生成代码只存在于 `recomp/RecompiledFuncsBxFix|BxYield|Explicit/` 与 `pc_bxyield/` 等旁路目录。

因此「最小迁移方案（不破坏生产 `pc.csproj` 与 `RecompiledFuncs`）」在物理上不可能——
一旦要让 explicit 帧栈承担绘图链，就必须换生成器产物，等于改变生产树。

---

## 一、旧 unwind 机制审计

### 1.1 状态字段（`LibRecomp/Functions.cs`）

| 字段 | 位置 | 读 | 写 |
| --- | --- | --- | --- |
| `_unwindStack : List<uint>` | :13 附近 | 多处 | 见 1.3 |
| `_unwindTarget : uint` | :13 | 多处 | PushUnwind / TryResumeAt |
| `IsUnwinding : bool` | :28 | 生成代码每 `bl` 后 | PushUnwind / IndirectJump / TryResumeAt / ClearUnwind |
| `_stickyUnwind : HashSet<uint>` | :640 | TryResumeAt | MakeUnwindSticky |
| `_stickyChain : HashSet<uint>` | 新增 | ClearUnwind | AddStickyChain |
| `_frames` / `_activeFrameId` | :557 附近 | SaveFlowState | — |

### 1.2 写入点（`IsUnwinding = true`）

```
Functions.cs:651   RePushUnwind
Functions.cs:664   PushUnwind
Functions.cs:1315  IndirectJump（真实展开）
```

### 1.3 `_unwindStack` 的写点

```
:495 / :504 / :517   Clear()                （RunFrom 的终止/重入路径）
:562-563             RestoreFlowState
:652 / :665          Add（RePush / Push）
:1314                Add（IndirectJump）
删除：TryResumeAt 的 RemoveAt(idx)
```

### 1.4 状态机（当前实际行为）

```
[进入生成函数]
  ├─ bl 后：if (IsUnwinding && !TryResumeAt(返回点)) return;   ← 每层都检查
  ├─ 真正 throw：IndirectJump 把目标压栈 + IsUnwinding = true
  └─ TryResumeAt 成功：删条目；IsUnwinding = (栈非空)          ← ★ 关键耦合

[Task 切换]
  SaveFlowState()  → 抓 _unwindStack / _unwindTarget / IsUnwinding / _frames
  RestoreFlowState → 写回

[Yield → 调度器跳转]
  Threads.ContinueAt → cpu.Functions.RunFrom(entryPc)
  RunFrom 若发现 IsUnwinding → 自消费（:495/:504/:517 的 Clear）
```

### 1.5 仍然依赖 CLR 嵌套调用栈的地方

**整个 void 路径。** 生成代码是 `Funcs.FUN_xxx(ctx)` 直接调用，
guest 调用链 = CLR 调用链，`ThreadYield` 一抛就全展开。

=> 这一条决定了：**void 路径下任何 `_unwindStack` 修补都不可能可靠。**
本会话的 19 种机制与该判断一致。

---

## 二、现有 ExecDriver 能力审计

### 2.1 `ExecDriver`（`ExecDriver.cs`）

```
Frame { Function; ResumePC; CallerResume }
Depth / Paused / TopResumePC
Start(function, callerResume)   ← 清空帧栈后压一帧
Resume()                        ← 只清 Paused，帧栈保留 ✅
Step(ctx, trace)                ← 解释 ExecResult
```

转换语义（`Step` 的 switch，:102-155）：

| ExecResult | 行为 | 评价 |
| --- | --- | --- |
| `Call(target)` | 修改当前帧 ResumePC，push 新帧 | ✅ 正确 |
| `TailCall(target)` | **替换**当前帧，保留 CallerResume | ✅ 正确 |
| `Return` | pop 当前帧 | ⚠️ 只 pop，未用 CallerResume 推进父帧（父帧在 Call 时已写，勉强可行，但缺显式校验） |
| `Yield(pc)` | 写 top.ResumePC，`Paused = true` | ✅ 帧栈保留 |
| `Halt(pc)` | 同上，等 IRQ Resume | ✅ |

### 2.2 `GuestExecutionStack`（`GuestExecutionStack.cs`）

- 独立的 stage-3 原型，`Frame { FunctionAddress; Step:int; CallerResume }`
- `Step` 是 **int**，不是 guest 地址（注释明确 stage-4 才改地址）
- 有 `Call / Return / Pause / Resume`，有 `SelfTest()`
- **与 `ExecDriver` 并存但不互操作**：`GuestTaskTable.Entry.ExecutionStack` 字段存在，
  但生产路径**从不创建**它（只有 `MM3_EXECSTACKTEST` 自测使用）

=> **两套帧栈模型并存，互不连接。这是真实的技术债。**

### 2.3 帧栈与 TaskId 的绑定

| 机制 | 是否按 task 隔离 |
| --- | --- |
| `ExecBridge.s_drivers` | ✅ `Dictionary<(Processor, HostThread), ExecDriver>` |
| `GuestTaskTable.Entry.ExecutionStack` | ✅ 字段按 block |
| `Functions._unwindStack` | ❌ **全局；两 CPU 各一份，CPU 内所有 task 共享** |
| `Functions.FlowState` | ✅ 通过 `TaskTable.SaveFlow/RestoreFlow` 按 block 保存/恢复 |

=> **唯一的全局共享项就是 `_unwindStack`。**

### 2.4 绕过 ExecDriver 的路径

explicit 生成代码里仍有 `Recomp.LookupFunc(...)` 调用（另一 AI 修过 `blx reg`），
但 `Funcs.FUN_xxx(ctx)` 形式的直接调用在 explicit 产物里已改为 `ExecResult.Call`。

=> `recomp/RecompiledFuncsBxYield/` 是当前最完整的 explicit 产物。

---

## 三、绘图链失败证据（本轮重新确认）

### 3.1 关键观测

```
DRAW enter n=1  uw=96   has249BA=True
DRAW enter n=2  uw=69   has249BA=False   hasCB8=True
栈顶 = [0x02024B94, 0x02024B98, 0x02024B9E, 0x02024BAE, 0x02000CB8, 0x02000CBC]

UW2 BE4 entry  unwinding=True  depth=75      ← 进入被调用函数时已处于展开态
```

### 3.2 第一次 `TryResumeAt` 失败的位置

```
FAILRESUME at=0x02024A46   （bl FUN_020299BC 的返回点）
FAILRESUME at=0x02024BFC   （bl FUN_02024BE4 的返回点）
FAILRESUME at=0x02024B7A   （bl FUN_020CC2E0 的返回点）
```

=> 都在 `FUN_020249A8` 体内，且**都是合法续点**（在 53 标签表内）。

### 3.3 失败是否发生在合法 Yield/Resume 之后

**是。** 时序为：`BOOTPROG` 压 96 项 → 绘图入口 → 某个 `bl` 内 `IndirectJump`
→ `IsUnwinding = true` → 后续 `bl` 的 `TryResumeAt` 命中**错误的层**
（因全局 `LastIndexOf`）。

### 3.4 `FUN_020248E4` 不可达的证明

```
0x02024B74  ldr r0,[pc,#0x4C]
0x02024B76  bl  0x02024BE4      ← 进入时 IsUnwinding=True
0x02024B7A  bl  0x020CC2E0      ← 若上一层失败则整函数 return
0x02024B7E  bl  0x02024C38
0x02024B82  cmp r6,#0           ← r6 实测 = 0，应 pass
0x02024B94  bl  0x020248E4      ← 永不执行（实测 in=0）
```

=> 失败点在 `0x02024B76`–`0x02024B7E` 三个 `bl` 的返回处理里。

### 3.5 压栈数量与执行次数的单调关系（结构性证据）

| 压栈条目 | `FUN_020249A8` 调用次数 |
| --- | --- |
| 53 | 370000 |
| 262 | 1 |
| 1152 | 0 |

=> 全局 `List<uint>` + `LastIndexOf` 的匹配语义与「每层都检查」的生成代码
**结构性不兼容**。

---

## 四、任务切换审计

| 问题 | 答案 | 证据 |
| --- | --- | --- |
| `SaveContext` / `RestoreContext` 由谁调用 | guest 的 `OS_SaveContext` / `OS_LoadContext`（ARM9 `FUN_020036F8` / `FUN_02003744`，ARM7 对应） | `pc/Program.cs:1715-1718` 的 patch |
| Task Switch 是否保存 explicit 帧栈 | **否**（`ExecBridge` 的 driver 按 `HostThread` 缓存，不按 guest block） | `ExecBridge.cs:124` |
| `PendingResume` 是否按 Task 隔离 | **否**（`Functions.PendingResume` 是 static，CPU 级） | `Functions.cs` |
| 恢复任务时是否恢复相同执行帧 | **否**（void 路径无帧栈；explicit 路径按 HostThread） | — |
| 是否可能 Guest PC 属 Task A、执行帧属 Task B | **是**（`HostThread` 复用 + 全局 `_unwindStack` 共享） | — |

### 4.6 绑定链条

```
Guest task (OSThread block 0x02113xxx)
   ↕  SaveContext / RestoreContext
HostThread (SystemClock 的 activation)
   ↕  ExecBridge.s_drivers[(Processor, HostThread)]
ExecDriver (显式帧栈)
```

=> 绑定发生在 **HostThread 层**，而 HostThread 数量由 `MM3_BLOCKTOKENS` 决定（2–5 个）。

=> **guest task 数量 > HostThread 数量时，帧栈归属必然错位。**

根因的最终形态：

> **帧栈的天花板是 HostThread 数量，而不是 guest task 数量。**

---

## 五、现有执行模型与 Guest task 的绑定情况（汇总）

| 层 | 数据结构 | 键 | 是否 per-guest-task |
| --- | --- | --- | --- |
| 寄存器 | `RecompContext` | 每 HostThread | ✅（按 activation） |
| guest 线程状态 | `GuestTaskTable.Entry` | guest block | ✅ |
| 控制流快照 | `Functions.FlowState` | guest block（经 TaskTable） | ✅ |
| 展开列表 | `Functions._unwindStack` | **CPU 级** | ❌ |
| explicit 帧栈 | `ExecDriver._frames` | **HostThread** | ❌ |
| 备用帧栈 | `GuestExecutionStack` | 未被使用 | — |

=> 三处 per-task（寄存器 / 线程状态 / 控制流），两处不 per-task（展开列表 / 帧栈）。

=> 迁移只需把后两者改成 guest block 键。

---

## 六、最小迁移方案（若获授权）

### 6.1 不做什么

- 不重新实现 `ExecDriver`（它的 `Call/Return/TailCall/Yield` 是正确的）
- 不删除 `GuestExecutionStack`（可作为 `ExecDriver` 的 task 化容器）
- 不改 ARM7 void 路径

### 6.2 要做什么（三层）

**L1：把 `ExecDriver` 的归属从 HostThread 改为 guest block**

```csharp
// 现在：s_drivers[(Processor, HostThread)]
// 改为：s_drivers[(Processor, uint guestBlock)]
```

`ExecBridge` 在 yield 时拿不到 guest block → 需要 `ThreadYield.Block` 透传。

**L2：让 `SaveFlowState` / `RestoreFlowState` 覆盖 `ExecDriver`**

```csharp
record FlowState(..., List<Frame> explicitFrames, bool explicitPaused);
```

**L3：`Functions._unwindStack` 在 explicit 路径上不启用**

explicit 产物里本就没有 `TryResumeAt`（它返回 `ExecResult`），
所以这一步是「不启用」而不是「删除」。

### 6.3 涉及的类

| 类 | 改动 |
| --- | --- |
| `ExecBridge` | driver 键从 HostThread 改 guest block |
| `ExecDriver` | 增加 `SaveFrames()` / `LoadFrames()` |
| `GuestTaskTable.Entry` | 启用 `ExecutionStack` |
| `Functions.FlowState` | 增加 explicit frames |
| `ThreadYield` | 保证 `Block` 在所有路径上非 0 |
| `Boot.cs` | `BOOTPROG` 在 explicit 模式下不压 `_unwindStack` |

### 6.4 迁移风险

| 风险 | 影响 |
| --- | --- |
| 生产树必须换生成产物 | 破坏「生产 `pc.csproj` 不变」约束 |
| `MM3_BOOT_BRIDGE` / `BOOTPROG` 依赖 void 路径 | 需重新验证 `0x37FF0` |
| explicit 产物函数覆盖率 | `RecompiledFuncsBxYield` 约 6261 函数，需核对是否含绘图链全部 224 个 |
| `GuestExecutionStack.Step` 还是 int | 必须改成 guest 地址才能用 |

### 6.5 回归测试（必须先在合成测试上通过）

```
Task A: 3 层嵌套 Call → Yield
Task B: 3 层嵌套 Call → Yield
Task A: Resume → 继续第 3 层 → Return → Return → Return
Task B: Resume → 同上
交替 N 次后：帧深、ReturnPC、GuestPC 全对
```

现有 `GuestExecutionStack.SelfTest()` 已覆盖 A/B/C/D 雏形，
但它是 int step，需先改成地址语义。

---

## 七、能否开始实现

### NOT SAFE TO IMPLEMENT

按你给的五条约束逐条核对：

| 约束 | 现状 | 判定 |
| --- | --- | --- |
| 不重新实现 ExecDriver | 可以不重写 | ✅ |
| 尽可能复用 GuestExecutionStack | 可复用，但 `Step:int` 需改 | ⚠️ |
| 移除全局 unwind 对 explicit 路径的依赖 | explicit 产物里本就没有 `TryResumeAt` | ✅ |
| 每个 Guest task 独立执行上下文 | 需要 guest block 键 | ⚠️ |
| 不破坏 ARM7 生产 void 路径 | 可保持 | ✅ |
| **保持生产 `pc.csproj` 和 `RecompiledFuncs` 不变** | ❌ **不可能**：explicit 帧栈需要 explicit 生成产物，而生产是 void | ❌ |

=> **最后一条与目标本身冲突。**

### 7.6 三种可行的边界（需选择）

**A. 在 `pc_bxyield/` 上继续（推荐）**

- 不动生产树
- 在那里实现 guest-block 键 + FlowState 扩展
- 达标后再决定是否合并
- 代价：`pc_bxyield` 需补固件、`RecompiledFuncsBxYield` 需核对覆盖率

**B. 在生产树上新增 explicit 子通道**

- 保持 void 为默认
- 新增 `MM3_EXPLICIT_HW=1` 开关，切换到 explicit 产物
- 代价：生产 csproj 需同时引用 `RecompiledFuncsBxYield`，体积翻倍

**C. 先只做 L1（driver 键改 guest block）在 `pc_bxyield` 上验证**

- 最小改动
- 能直接回答「帧栈归属是不是唯一问题」
- 风险最低、信息量最大

---

## 八、建议

**做 C。** 理由：

1. 它能用一个可证伪的实验回答「帧栈归属是否是根因」，而不动生产树。
2. 若 C 成功（双任务测试通过），再讨论 A/B 的合入方式。
3. 若 C 失败，说明问题在 `ExecDriver` 语义本身而非归属，能立刻收敛方向。

**不做的事：** 不要在 void 路径上再改 `_unwindStack`——
本会话 19 种机制已确证到极限（53→370000、262→1、1152→0 的单调关系）。

---

## 九、当前生产状态（供对照）

```
寄存器/线程状态/控制流：per-task ✅
展开列表/_unwindStack：CPU 级 ❌
显式帧栈/ExecDriver：HostThread 级 ❌

基线：reg = 0x37FF0（三连零波动，与参考一致）
构建：0 错误
主循环初始化 27+：全部执行
绘图链 7 个调用：执行
3D 初始化命令：281 条送达引擎
FUN_020248E4（正常渲染）：0 次
SWAP_BUFFERS：0 次（参考 840）
GE verts：0
画面：无
```

---

## 十、L1 实验结论（2026-11-24 晚，已实施）

详见 `L1_RESULT_2026-11-24.md`。

- 归属键已在 `pc_bxyield` 从 `(Processor, HostThread)` 改为 `(Processor, GuestBlock)`；
  生产 `pc.csproj` / `RecompiledFuncs` 未动，基线复核仍为 `0x37FF0`。
- 双任务（同一 host 线程）100 轮交替通过；真实 MM3 出现两个独立 driver：
  `block=0x00000000 depth=41` 与 `block=0x02115DC8 depth=1`，258 次 yield/resume 全部命中已保存帧。
- 绘图入口 / `FUN_020248E4` 仍为 0：真实卡点已收敛到 **sleep-yield 自循环**
  （`0x02009BF4` 等 `0x02115DA4` bit3，256 次同 PC 后生产循环退出），不再是帧栈归属。
- 额外发现并修复 Phase 0 前置缺陷：`ContextPatch` 的嵌套 `Run` 重入补丁导致
  2502 次 save / 0 次 restore 的递归；改用 `RunOriginal` 后为 1 次 save / 1 次 restore。
- 判定：**L1 成立，但不是当前绘图阻塞点的根因；不自动授权 L2。**

