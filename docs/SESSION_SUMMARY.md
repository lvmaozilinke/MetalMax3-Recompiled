# MM3 静态重编译 PC 版 — 会话进度总结

## 项目背景

把 Metal Max 3（NDS，ARM9+ARM7 双核，NitroSDK）用**静态重编译**方式移植到 PC（C# + dotnet + Vulkan）。
做法与开源项目 DS-Kart-Recompiled（马力欧卡丁车 DS 静态重编译）类似：
把 ARM9/ARM7 机器码翻译成 C# 函数，外面写 runtime 模拟 DS 硬件。

- 参考实现：自编译的 melonDS（完整模拟器），用于对照行为
- 端口代码：`work/runtime-tool/src/`（LibRecomp + NTRModern）
- 实验开关全部集中在 `work/pc/Program.cs`

## 目标

让游戏真正跑起来：`vram sum` 从常量 `56497340` 变化（即开始绘制内容）。

## 当前状态（实测数字）

| 指标 | 参考（melonDS） | 端口 |
| --- | --- | --- |
| 模块注册字 `[0x02FFFF8C]` | `0x00037FF0` | **`0x00037FF0`** ✅ |
| ARM9 频率 | ~67 MHz | **67.4 MHz** ✅ |
| 帧率 | ~55 fps | **58 fps** ✅ |
| `VRAMCNT` | 已配置 | **`83,8B,00,93,83`** ✅ |
| ARM9 位置 | `0x02004CB0`（WFI） | `0x02004CA4`（WFI） ✅ |
| 中断链 | 完整 | 完整（VBlank handler + 4 子调用都执行）✅ |
| 线程睡眠 `OS_SleepThread` | — | 80 次 ✅ |
| **`OSThread +0x64` (state)** | **1（3/4 线程）** | **0** ❌ |
| **绘图入口 `FUN_020249A8`** | 运行 | **0 次** ❌ |
| **画面** | 有 | **全黑** ❌ |

## 本会话修复的真实 bug（8 个）

1. **token 基址错误**
   `Threads.cs` 的 `TokenBase` 从 `0x0F000000` 改为 `0xEE000000`（照 FFCCEOT-Recomp 的做法）。
   原来 token 落在 ARM9 缓存例程的合法地址段里，一开启就抛 `NotSupportedException`。
   同时让 `Boot.StartOnce`、ARM9/ARM7 Memory 的取指路径接受 `0xEE000000`。

2. **ARM7 被饿死（窄守卫）**
   `CPU.HandleEvents` 的 `MM3_GUARD2` 分支只覆盖 ARM9。加 `MM3_ARM7GUARD` 后
   `FUN_037F81C8` 也能跑完（注册字 `0x33000 → 0x37CA0`）。
   注意：守卫范围**扩大到 9 个函数反而倒退到 0x3000**，所以只能窄守。

3. **IPC 只有 16 位**
   `MM3_IPC32=1` 让 ARM9 的消息变成 `0x80004106` / `0x40400006`，与参考逐条一致。
   （默认 16 位 FIFO 会截断高半字。）

4. **`vram sum` 指标本身是无效的**
   原实现走 `0x06000000..0x06060000` 的**映射总线**。当 VRAM bank 全部配成 MST=3（3D 纹理）时，
   每次 `Peek32` 都抛异常，哈希塌缩成常量 **`0x56497340`**（数学验证：192 次全抛 = 该值）。
   已改为直接读物理 `VRAM.Data` 的 hash + 报告 `mapped` 字节数 + `VRAMCNT`。
   真实物理 VRAM 一直是 0（确实没有任何图形数据）。

5. **`Functions.Lookup` 缓存了委托快照**
   IRQ 分发器走 `Lookup(handler)`，取的是加载时冻结的 `Original` 委托，
   所以所有针对 IRQ 处理函数的 patch 都失效。
   改成延迟绑定：`_interceptors` 表 + `Intercept()`，`Lookup` 和 `IndirectJump` 每次都查表。

6. **`MM3_BOOT_BRIDGE`（默认开启）**
   ARM7 的 init 链 `FUN_037F81C8` 在 `0x037F824C bl FUN_037F8314` 处被线程切换展开，
   永远到不了 `0x037F8252 bl FUN_03801884`（那个函数注册模块 4/6/8/9 = 缺的 `0x350`）。
   实验：在 `FUN_037F8304` 的 patch 里主动调用游戏**真实的** `FUN_03801884`。
   结果：注册字 `0x37CA0 →`**`0x37FF0`**，与参考完全一致。
   （调用的是真实函数，不是伪造数据；`MM3_NOBRIDGE=1` 可关闭对照。）

7. **`MM3_BLOCKTOKENS`（默认开启）**
   `TokenFor` 按 host activation 分配 token，但端口只有 1 个 activation
   ⇒ 游戏创建的两个 guest 线程块（`0x02113BB0` / `0x02115E04`）存的是**同一个 token** `0xEE000004`
   ⇒ 调度器每次"切换"都是切到自己。
   改为按 guest context block 分配 token，并登记进 `_parkedByToken`。
   结果：`token-resume` 从 **0 → 12**，`parked` 从 **0 → 2..5**，第一次出现真正的线程切换。

8. **`MM3_WFISWITCH`**
   ARM9 的空闲循环 `FUN_02003630`（`blx WFI; b self`）被 `INITGUARD` 锁死在里面。
   让守卫排除该地址后，ARM9 频率 7.8 → 13–22 MHz。

## 三个调度诊断开关（证明 `state` 是核心阻塞）

| 开关 | 作用 | ARM9 频率 | 帧率 |
| --- | --- | --- | --- |
| 无 | — | 7.8 MHz | 7 fps |
| `MM3_WFISWITCH` | 允许从 WFI 循环被切走 | 13–22 | ~13 |
| `MM3_FORCESTATE` | 选择器执行前把链表头 `+0x64` 设为 1 | 24.3 | 21 |
| `MM3_PICKANY` | 选择器返回值强制为链表头 | 56.7 | 45 |
| **三者组合** | — | **67.4** | **58** |

⇒ **执行速度已与参考持平，但全部在调度器里空转。**

## 关键结构（从参考侧 dump 确认，不再靠猜）

用自编译 melonDS 加了 `MM3_THREADDUMP=1`，在 f=30 dump 出权威布局：

```
调度器全局块 0x02113A84
  +0x20 = 可运行链表头
  +0x24 = 同上（副本）
  +0x2C = 优先级掩码 0x1F
  +0x00 = 0    ← 参考里也是 0（之前误认为"切换回调"）

OSThread 节点（参考 4 个）
  +0x00 = 状态标志 0x9F
  +0x14 = context 指针
  +0x34 = 另一 context
  +0x38 = SP
  +0x3C = 保存的 Guest PC
  +0x40 = context 块
  +0x64 = state（1=RUNNABLE / 2=SWITCHING / 0=STOPPED）
  +0x68 = next（链表）
  +0x6C / +0x70 = 优先级相关
```

同地址 `0x02115DC8` 的逐字段对照，端口除两处外**完全一致**：

| 偏移 | 参考 | 端口 |
| --- | --- | --- |
| `+0x00` | 0000009F | 0000009F ✅ |
| `+0x14` | 02115DC8 | 02115DC8 ✅ |
| `+0x34` | 02116208 | 02116208 ✅ |
| `+0x38` | 02003157 | 02003157 ✅ |
| **`+0x3C`** | **02003740（真实 PC）** | **EE000008（token）** ❌ |
| `+0x40` | 02116280 | 02116280 ✅ |
| **`+0x64`** | **00000001（RUNNABLE）** | **00000000（STOPPED）** ❌ |
| `+0x68` | 02120430 | 02113B70 ✅ |

参考有 **3 个 state=1 的线程**，端口一个都没有。

## 剩余两个具体缺口

### 缺口 1：`+0x64` state 从未变成 1

`state=1` 在 ARM9 代码里只有两处写入：

```
0x020034B0  str r4,[r0,#0x64]  （r4=1）← 在 FUN_02003494 的唤醒循环里
0x020034E8  str r0,[r5,#0x64]  （r0=1）← 在 FUN_020034DC（ExitThread）
```

- `FUN_02003494` 的入参队列 `[r5]` 为 0 ⇒ `0x020034A2 beq` 跳过整个循环
  ⇒ `FUN_02003034`（取下一节点的辅助函数）**从未执行**（`in=0` 为证）
- 整个 `OS_StartThread` 族（`0x0200337C` / `0x020033A4` / `0x020033E8` / `0x02003440` / `0x02003450`）
  在基线配置下 **`in=0`，从未执行**
- 但在快配置（三开关组合）下 `FUN_020033A4` 执行 1 次、`FUN_02003460`（SleepThread）执行 80 次、
  `FUN_020034DC`（ExitThread）执行 4 次 ⇒ 游戏确实在调度线程

⇒ 也就是说：线程 API 是活的，但**没有任何线程被提升为 RUNNABLE 并挂进可运行链**。

### 缺口 2：`+0x3C` 被 token 覆盖

`MM3_BLOCKTOKENS` 把 `TokenForBlock()` 的 token 写进 `context + 0x40`（即 `+0x3C` 位置），
覆盖了真实的保存 PC。这让切换能用，但破坏了 Guest 上下文的可恢复性。

需要权衡：token 机制（让切换可用）vs 真实 PC（让上下文可恢复）。

## 已排除的尝试（约 25 种，全部记录在 PC_REPORT.md §1013–§1066）

`MM3_ARM7FIRST`、`MM3_CLOCKWAKE`、`MM3_HANDOFFMODS`（两种实现）、`MM3_GUARDYIELD`、
`MM3_LABELRESUME`、`MM3_ARM7GUARD`（扩大到 9 函数）、`IndirectJump` 加 `lr==target` 保护、
`MM3_RESUMERESCUE`、`MM3_FORCE_IRQ`、`MM3_ARM9FIFO`、`MM3_IPCREFRESH`（守卫内外）、
`MM3_ARM9FULLGUARD`、`MM3_NOTARGETNEW`、`MM3_CALLMODS`、注册 `0x037FE7A8`、`MM3_HALTBLOCK`、
`MM3_YIELD_ON_IRQ`、`MM3_CTXPARK`、守卫到 `FUN_037FCD2C` 等

## 最想请教的问题

1. **NitroSDK 的 `OSThread` 里，`state=1`（RUNNABLE）通常在什么时机被写入？**
   端口已有的写入点是 `OS_WakeupThread` 的循环和 `OS_ExitThread`，
   但两者都没把游戏线程提升为 RUNNABLE。是否还有第三个写入点（例如 `OS_StartThread` 的另一个变体）？

2. **`[r5]`（`0x02115DBC`）这个"等待队列"头应该由谁填充？**
   参考里它非 0（有线程在等），端口里始终为 0。

3. **静态重编译器处理 `OS_LoadContext`（"不返回"的调用）的标准做法是什么？**
   端口目前是"原地执行 `restoreContext(ctx)`"（源码注释已承认这是妥协）。
   是否应该改成"挂起当前 activation + 唤醒目标 activation"？

4. **token 写进保存 PC 是否应该避免？**
   若不用 token，如何区分两个 guest 线程块？

## 关键文件

- `work/pc/Program.cs` — 所有实验开关与 patch
- `work/runtime-tool/src/LibRecomp/Threads.cs` — 线程/token 机制
- `work/runtime-tool/src/LibRecomp/Functions.cs` — 延迟绑定、unwind 机制
- `work/runtime-tool/src/LibRecomp/CPU.cs` — `HandleEvents` 守卫分支
- `work/runtime-tool/src/NTRModern/IPC.cs` — IPC FIFO
- `work/PC_REPORT.md` — §1013–§1066 全部实测记录

## 复现命令

```bash
cd work/pc && dotnet build pc.csproj -c Release
cd bin/Release/net10.0

# 稳定基线（注册字 0x37FF0，ARM9 67 MHz，无崩溃）
MM3_LOOP9=1 MM3_INITGUARD=1 MM3_GUARD2=1 MM3_ARM7GUARD=1 ./mm3.exe --seconds 30

# 快配置（67.4 MHz / 58 fps，但调度器空转）
MM3_LOOP9=1 MM3_INITGUARD=1 MM3_GUARD2=1 MM3_ARM7GUARD=1 \
MM3_SKIPWAIT=1 MM3_SKIPSPIN=1 MM3_TOKENS=1 MM3_TASKS=1 MM3_LABELRESUME=1 \
MM3_WFISWITCH=1 MM3_FORCESTATE=1 MM3_PICKANY=1 ./mm3.exe --seconds 45
```

参考侧（需自编译 melonDS）：
```bash
cd Project/melonDS_CHN/build
MM3_THREADDUMP=1 ./melonDS.exe ../../work/mm3_test.nds   # dump OSThread 结构
```
