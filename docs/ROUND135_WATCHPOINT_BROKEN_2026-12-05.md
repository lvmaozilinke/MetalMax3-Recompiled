# 第 135 轮报告：melonDS watchpoint 不可用（重要方法学修正）+ VRAM 填充区间收窄

**日期**：2026-12-05

---

## 0. 本轮核心成果

| # | 成果 | 影响 |
| --- | --- | --- |
| **1** | **确认 melonDS GDB stub 不支持 watchpoint** | 作废之前所有基于 watchpoint 的结论 |
| **2** | 修正 `0x0200A522` 的身份（卡带 FIFO→RAM，非 VRAM） | 推翻上一轮的关联 |
| **3** | VRAM 填充区间收窄到 `0x02008198 → 0x02009BF4` | 缩小搜索范围 |
| **4** | 发现原版在反复读卡带 FIFO | 解释了启动慢的原因 |

---

## 1. ★ 关键方法学发现：watchpoint 完全不可用

### 1.1 控制实验设计

**对 `0x040001A4`（卡带 ROM 控制寄存器）设 `Z2` watchpoint。该寄存器在 boot 期间**必定**被写。**

```
# startup pc=0x02000800
# VRAM[0..0x10] = 00000000000000000000000000000000

=== control test: watchpoint on a CPU-written register ===
  write@0x040001A4: no hit within 12.0s (TimeoutError)
  -> a CPU-written control register ALSO produced no hit

=== test watchpoint on VRAM ===
  write@0x06000000: no hit within 12.0s (TimeoutError)

=== conclusions ===
  watchpoints do NOT work in this stub -> need a different method

# VRAM now = b000b100b200b300b400b500b600b700
```

**⇒ `Z2`/`Z3`/`Z4` 都返回 `OK`，但**从不触发**。**
**⇒ 连 CPU 明确写入的寄存器都抓不到。**

### 1.2 影响

| 之前的结论 | 是否有效 |
| --- | --- |
| 「watchpoint 未命中 ⇒ 不是 CPU 写入」 | ❌ **全部作废** |
| 「VRAM 由 DMA 填充（因为 watchpoint 没命中）」 | ❌ **推论无效**（可能只是 watchpoint 不工作） |
| 「DMA3 不是来源（目的全零）」 | ✅ **仍然有效**（那是直接读寄存器，不是 watchpoint） |

---

## 2. 修正：`0x0200A522` 不是 VRAM 写入者

### 2.1 实测活跃寄存器

```
HIT at 0x0200A522
  pc=0x0200A522 lr=0x0200A37F sp=0x027E3B10
  r0=0x00800000  r1=0x00000000  r2=0x705B0160  r3=0xA1C16017
  r4=0x021164A0  r5=0x00000088  r6=0x00000001  r7=0x00000200

  store target = r4 + r1 = 0x021164A0 + 0x00000000 = 0x021164A0
  value        = r2 = 0x705B0160
  -> NOT VRAM (the write goes elsewhere)
```

### 2.2 该循环的真实身份

**反汇编 `0x0200A4B4..0x0200A528`：**

```thumb
0200A4C2  ldr  r0,=0x040001A4    ; 卡带 ROM 控制
0200A4C8  ...
0200A50C  ldr  r1,=0x040001A4    ; 卡带控制
0200A50E  ldr  r3,[r1]
0200A512  tst  r1,r0
0200A516  ldr  r1,=0x04100010    ; ★ 卡带数据 FIFO
0200A518  cmp  r6,#0x80
0200A51A  ldr  r2,[r1]           ; 从 FIFO 读
0200A51E  lsl  r1,r6,#2
0200A520  add  r6,r6,#1
0200A522  str  r2,[r4,r1]        ; ★ 写入 RAM 0x021164A0
```

**⇒ 这是**卡带 FIFO → RAM 的拷贝循环**，与 VRAM 无关。**

**⇒ 上一轮基于时间窗口（`0x0200A510 → 0x0200373C`）的关联是**巧合**。**

---

## 3. VRAM 填充区间（执行断点二分）

### 3.1 阶梯法结果

| 断点地址 | 命中 | VRAM 状态 |
| --- | --- | --- |
| `0x02000800` | ✅ | 全零 |
| `0x02000998` | ✅ | 全零 |
| `0x020009CC` | ✅ | 全零 |
| `0x0200A510` | ✅ | 全零 |
| `0x0200A51A` | ✅ | 全零 |
| `0x02003730` | ✅ | 全零 |
| `0x0200373C` | ✅ | 全零 |
| `0x02008170` | ✅ | 全零 |
| `0x02008198` | ✅ | 全零 |
| **`0x02009BF4`** | ❌（CPU 已在 WFI） | **`b000b100...` 已填充** |

**⇒ VRAM 在**执行离开 `0x02008198` 之后、到达 `0x02009BF4` 之前**被填充。**

### 3.2 单步 5000 条的结果

```
     0: pc=0x0200819C  visited=1
   250: pc=0x02003BC8  visited=200
   500: pc=0x0200989C  visited=399
   750: pc=0x0200A512  visited=603
  1000-4250: pc 在 0x0200A50C..0x0200A528 之间循环，visited 停在 610
  4500: pc=0x0200A328  visited=668
  4750: pc=0x02002F80  visited=804

# no VRAM change within 5000 steps (visited 905 distinct pcs)
# visited range: 0x01FF9814 .. 0xFFFF01E4
```

**⇒ 该路径**反复循环在卡带 FIFO 拷贝**（`0x0200A510..0x0200A528`），
在 5000 步内耗尽了预算，还没走到 VRAM 填充。**

**⇒ 这解释了端口启动为什么慢：卡带读取循环占了大量时间。**

---

## 4. 严格区分

### 实测事实

| # | 事实 |
| --- | --- |
| F1 | `Z2`/`Z3`/`Z4` 返回 `OK` 但从不触发（连 `0x040001A4` 也不触发） |
| F2 | `0x0200A522` 的 `str` 目标是 `0x021164A0`（RAM），不是 VRAM |
| F3 | 该循环读写 `0x040001A4`（卡带控制）与 `0x04100010`（卡带 FIFO） |
| F4 | VRAM 在 `0x02008198` 后、`0x02009BF4` 前被填充 |
| F5 | 单步 5000 条仍在卡带 FIFO 循环中，未触及 VRAM |
| F6 | 执行断点（`Z0`）**工作正常** |

### 推断

**VRAM 填充发生在卡带数据加载完成之后的初始化阶段。**

**⇒ 未验证：具体是哪条指令（需要更多步数或更聪明的二分）。**

---

## 5. 方法学记录（第 68 条）

> **melonDS 的 GDB stub 接受 `Z2`/`Z3`（watchpoint）并返回 `OK`，但从不触发。**
>
> **⇒ 必须用「已知会被写的地址」做**控制实验**，才能发现这类沉默失效。**
>
> **本例中：对 `0x040001A4`（boot 必写）设 watchpoint，12 秒无命中 —— 这就是判据。**
>
> **教训：任何一个「没有观测到」的结论，都必须先证明观测手段本身有效。**

---

## 6. 工程状态

| 项 | 状态 |
| --- | --- |
| `recomp/arm9.toml` | `213892c0…346c2` ✅ 未变 |
| `recomp/RecompiledFuncs/funcs_0.cs` | `d2df2a36…73a8` ✅ 未变 |
| `pc/` Release | **0 错误** ✅ |
| melonDS 配置 | `BreakOnStartup = true`（已启用，便于从启动点跟踪） |

### 新增脚本（`desmume_ai/`）

| 脚本 | 用途 |
| --- | --- |
| `catch_vram_startup.py` | 从启动点抓 VRAM 写入 |
| `poll_vram_boot.py` | 轮询 VRAM 与 DMA 状态 |
| `bisect_vram_fill.py` | 按时间窗口二分 |
| `identify_fill_loop.py` | 解析填充循环的字面量 |
| `read_store_regs.py` | **读 store 指令的活跃寄存器（关键）** |
| `hit_after_fill.py` | 填充后断点 |
| `step_to_vram_write.py` | 单步找写入者 |
| `test_watchpoints.py` | **★ 验证 watchpoint 可用性（关键）** |
| `bisect_exec_bp.py` | **★ 执行断点二分（有效方法）** |
| `step_from_bracket.py` | 从区间起点单步 |
| `step_wide.py` | 单步 5000 条 |

---

## 7. 下一步

### 7.1 继续用执行断点二分（有效方法）

**区间 `0x02008198 → 0x02009BF4` 仍较大。需要：**
1. 在该区间内取中间地址设执行断点
2. 若 VRAM 仍空 ⇒ 向后半区继续
3. 若 VRAM 已填 ⇒ 向前半区收缩

**⇒ 可自动化的二分脚本。**

### 7.2 另一个角度：既然卡带 FIFO 循环耗时巨大

**⇒ 原版在启动时大量读卡带。
⇒ 端口如果卡带读取实现有差异（速度/时序），可能导致后续初始化迟迟不执行。
⇒ 这与「端口 3.24% 实时速度」的发现一致。**

### 7.3 建议

**⇒ 优先做 7.1 的自动二分，它能在有限步数内精确定位写入指令。**
