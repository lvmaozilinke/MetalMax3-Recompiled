# MM3 画面问题：原版 vs 端口完整对照（本轮最终结论）

**日期**：2026-12-05
**轮次**：第 131–132 轮
**方法**：Ghidra 静态分析 + 端口运行时探针 + 原版 melonDS GDB stub 逐项对照

---

## 0. 核心结论

### 0.1 原版是正常的

```
DISPCNT  = 0x2F08   bit7 forced-blank = 0
                    BG0-3 = [1,1,1,1] 全开
BLDCNT   = 0x00F7   effect = 3 (DARKEN)
BLDY     = 0x0000   factor = 0
MASTER_BRIGHT = 0x0000
palette  = 26 非零字节（0x7FFF 白 / 0x001F 红 / 0x03E0 绿 / 0x7C00 蓝）
VRAM     = 引擎A p0=3392 非零字节，引擎B p1-p3 各 8192
BG0 map[0] = b000 -> tile=176, pal=0
⇒ 原版画面正常显示
```

### 0.2 端口有两处**独立**分歧

| # | 项目 | 原版 | 端口 | 后果 |
| --- | --- | --- | --- | --- |
| **1** | `BLDCNT` / `BLDY` | `0x00F7` / `0x0000`（**深色遮罩，factor 0**） | `0x00B7` / `0x0010`（**提亮，factor 16**） | 端口把整屏提亮成白 |
| **2** | VRAM `0x06000000` | 3392 非零字节 | **全零** | 无 BG 内容可显示 |

**⇒ 两者都必须修。**

---

## 1. 寄存器逐项对照（12 项）

| 寄存器 | 原版 | 端口(45s) | 结果 |
| --- | --- | --- | --- |
| `DISPCNT` | `0x2F08` | `0x2F08` | ✅ |
| `BG0CNT` | `0x0003` | `0x0003` | ✅ |
| `BG1CNT` | `0x0002` | `0x0002` | ✅ |
| `BG2CNT` | `0x0101` | `0x0101` | ✅ |
| `BG3CNT` | `0x0200` | `0x0200` | ✅ |
| `WININ` | `0x002F` | `0x002F` | ✅ |
| `WINOUT` | `0x002B` | `0x002B` | ✅ |
| **`BLDCNT`** | **`0x00F7`** | **`0x00B7`** | ❌ **effect 3(darken) vs 2(brighten)** |
| `BLDALPHA` | `0x0000` | `0x0000` | ✅ |
| **`BLDY`** | **`0x0000`** | **`0x0010`** | ❌ **factor 0 vs 16** |
| `MASTER_BRIGHT` | `0x0000` | `0x0000` | ✅ |
| `DISP3DCNT` | `0x0A99` | `0x0A99` | ✅ |

**⇒ 差异集中在**混合/亮度**这一组：原版是 `0x00F7`+`BLDY=0`，端口是 `0x00B7`+`BLDY=16`。**

**关键位差异：**
```
BLDCNT bit0-5（第一目标）: 原版 0x37   端口 0x37   （相同）
BLDCNT bit6-7（effect）  : 原版 0b11=3  端口 0b10=2   ← 不同
```
- 原版 `0x00F7`：bit6-7 = **3 = DARKEN**，`BLDY=0` ⇒ factor 0 ⇒ **无效果**
- 端口 `0x00B7`：bit6-7 = **2 = BRIGHTEN**，`BLDY=16` ⇒ factor 16 ⇒ **全白**

---

## 2. VRAM 为空（第二个独立缺陷）

### 2.1 端口从不写 VRAM

```
VRAMWR ZERO writes into 0x06000000..0x06060000
VRAMFILL dataNz=0（86 640 次采样全零）
```

**⇐ 探针挂在 `Memory.Write32` 的 CPU 路径（`CpuWriteHook`），覆盖全部 32 位写入。**

### 2.2 端口唯一引用 VRAM 的函数

```
port functions referencing 0x0600xxxx: 1  ->  FUN_02058268
STOPPOINT 0x02058268 = 37      （执行 37 次）
```

**它开头即跳过初始化：**

```thumb
0205826C  ldr  r0,=0x021959A8
0205826E  ldr  r0,[r0,#0x1c]      ; = [0x021959C4]
02058270  cmp  r0,#0x0
02058272  bne  0x020582EC         ; 非 0 → 跳过
```

### 2.3 但该假设被实测推翻

```
原版 guard 0x021959C4 = 0x022AB740   (非零)
端口 guard 0x021959C4 = 0x022AB740   (非零)   ← 完全相同
```

**⇒ 原版 guard 也非零、也跳过该初始化，但原版 VRAM 仍有数据。**
**⇒ ⇒ VRAM 不是通过这个函数填的。**

### 2.4 DMA 也不是

```
原版 DMA3: SAD=0x02358A68 DAD=0x06898000 CNT=0x04000180  (stopped, count=384)
  源数据 = 0xDF 填充值 ×64
  目的地 0x06898000 = 全零
端口 DMA3: SAD=0x040000EC DAD=0x04000360 CNT=0x05000018
```

**⇒ 原版 DMA3 已停止、源是填充值、目的全零 ⇒ **DMA3 不是 VRAM 的来源**。**

### 2.5 原版 VRAM 内容的性质

```
first 32 halfwords: 00B0 00B1 00B2 ... 00CF
deltas: [1,1,1,1,1,1,1,1,1,1,1,1,1,1,1]     ← 连续递增 1
主 RAM 中搜索 b000b100b200b300 = 未找到
```

**⇒ 这是**程序生成的规律图案**（调色板索引渐变），不是从资源复制的。**

---

## 3. 两个独立缺陷的完整因果链

```
缺陷 1: BLDCNT=0x00B7(effect=BRIGHTEN) + BLDY=16
        ↓
        Brighten(backdrop, 16) => 全屏纯白

缺陷 2: VRAM 全零
        ↓
        所有 BG tile 索引 = 0 = 透明
        ↓
        只剩 backdrop（palette[0]=0x0000 黑）
        ↓
        再被缺陷 1 提亮 => 纯白
```

**⇒ 单独任何一个都足以造成纯白。**

---

## 4. 严格区分

### 实测事实

| # | 事实 |
| --- | --- |
| F1 | 原版 `BLDCNT=0x00F7`（DARKEN，effect=3）、`BLDY=0`；端口 `0x00B7`（BRIGHTEN，effect=2）、`BLDY=16` |
| F2 | 其余 10 项显示寄存器原版与端口完全相同 |
| F3 | 原版 VRAM `0x06000000` 有 3392 非零字节，内容为 `00B0 00B1 00B2...` 递增 1 |
| F4 | 端口对 VRAM 窗口的 CPU 写入 = **0**，`VRAM.Data` 全零 |
| F5 | 端口唯一引用 VRAM 的 `FUN_02058268` 执行 37 次但走跳过分支 |
| F6 | 该跳过用的 guard 值原版与端口**相同**（`0x022AB740`） |
| F7 | 原版 DMA3 已停止，源为 `0xDF` 填充，目的全零 |
| F8 | 原版 VRAM 图案在主 RAM 中搜索不到（非资源复制） |

### 推断

**缺陷 2 的成因尚未确定**：
- 排除：`FUN_02058268` 的惰性初始化（两端 guard 相同）
- 排除：DMA3（已停止且目的全零）
- **剩余可能**：程序生成的填充循环未执行 / 走了别的 VRAM 映射路径

---

## 5. 本轮的真实进展与未完成项

### 已完成

| 项 | 结果 |
| --- | --- |
| 建立原版调试环境 | ✅ melonDS GDB stub，可用 |
| 逐寄存器对照 | ✅ 找到 `BLDCNT`/`BLDY` 差异 |
| Ghidra 静态分析 | ✅ ARM9 4575 / ARM7 314 函数，397 个 I/O 常量 |
| 排除「端口漏函数」 | ✅ 121 个伪入口，无真缺失 |
| VRAM 写入计数 | ✅ **确认为 0** |
| 排除 lazy-init 假设 | ✅ 两端 guard 相同 |
| 排除 DMA3 假设 | ✅ DMA3 已停止且目的全零 |

### 未完成

| 项 | 状态 |
| --- | --- |
| 缺陷 2 的确切成因 | ❌ **未确定** |
| 画面正常显示 | ❌ **未达成** |

---

## 6. 方法学记录

**本轮被推翻的三个假设：**

| # | 假设 | 推翻依据 |
| --- | --- | --- |
| 1 | `BLDY=16` 是唯一原因 | 修掉后仍全白 |
| 2 | `FUN_02058268` 的 lazy-init guard 导致跳过 | 原版 guard 值相同却有数据 |
| 3 | DMA3 把资源传入 VRAM | DMA3 已停止、源是填充值、目的全零 |

**教训：**每次「根因确定」都必须用**原版同位置对照**验证，
而不是只在端口内部推理。本轮靠这个对照连续推翻三个假设，
避免了在错误方向上做修改。

---

## 7. 工程状态

| 项 | 状态 |
| --- | --- |
| `recomp/arm9.toml` | `213892c0…` ✅ 未变 |
| `recomp/RecompiledFuncs/funcs_0.cs` | `d2df2a36…` ✅ 未变 |
| `pc/` Release | **0 错误** ✅ |
| 生产代码 | 未修改 |

### 新增探针（全部默认关闭）

`MM3_E3`（BLDY 强制 0）、`MM3_VRAMWR`、`MM3_VRAMFILL`、`MM3_VRAMLOC`、
`MM3_VRAMMAP2`、`MM3_CAPDIAG`、`MM3_DMASTATE`、`MM3_LAZYINIT`

### 新增文件

`pc_bxyield/`：`FadeLevelExperiment.cs`、`VramMapProbe.cs`、`VramWriteCount.cs`、
`VramFillProbe.cs`、`VramLocateProbe.cs`、`VramMapDiag2.cs`、
`RendererViewProbe.cs`、`CaptureDiag.cs`、`DmaStateProbe.cs`、`LazyInitProbe.cs`

`runtime-tool/`：`Memory.CpuWriteHook`、`Memory.BlendRegisterWriteHook`、
`Video.VramDataForProbes()`、`Video.VramPhysForProbes()`

`desmume_ai/`：`compare_port_regs.py`、`dump_fade_block.py`、
`compare_lazy_init.py`、`find_vram_writer.py`、`find_vram_origin.py`、
`baseline_screen.py`、`trace_dma3.py`

---

## 8. 下一步建议

**缺陷 1（`BLDCNT`/`BLDY`）现在有了新认识：**
原版是 `BLDCNT=0x00F7`（DARKEN）+ `BLDY=0`；端口是 `0x00B7`（BRIGHTEN）+ `BLDY=16`。
**⇒ 应查 `FUN_02024788` / `FUN_02024558` 里的 effect 位为何从 3 变成 2。**

**缺陷 2（VRAM 全零）：**
- 原版内容是**递增 1 的生成图案**，提示是循环填充而非资源复制
- 下一步：在 melonDS 上对 `0x06000000` 设**写 watchpoint**，
  恢复到更早的 savestate（VRAM 尚未填充时）再 continue，捕获写入者
- 或用 Ghidra 查所有写 `0x0600xxxx` 的函数（含偏移访问，当前扫描只找到 1 个直引用）
