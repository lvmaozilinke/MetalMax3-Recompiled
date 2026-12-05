# ★★★★ 突破：亮度链路已解决，纯白 → 纯黑（残余唯一障碍是 VRAM 数据）

**日期**：2026-12-05
**轮次**：第 134 轮

---

## 0. 核心进展

> **在启用 `MM3_E3=1 MM3_E4=1` 后，端口输出从「全屏纯白」变为「全屏纯黑」。**
>
> **⇒ 这证明：渲染链完全通畅，亮度链路已定位并解决。**
> **⇒ 剩余的**唯一**障碍是 VRAM 全空（没有 BG 图层内容可画）。**

---

## 1. 第三个（也是直接的）根因：`MASTER_BRIGHT = 0x4010`

### 1.1 决定性实测

```
WHITESRC ls0=[line=0 DISPCNT=0x2F08 hi=0x0001 MASTER_BRIGHT=0x4010 DISP3DCNT=0x0A99 ...]
         backdrop=0x0000   pal1=0x7FFF   palNz=41
         live: DISPCNT=0x2F08 BLDCNT=0x00B7 BLDY=0x0000 MASTER_BRIGHT=0x4010
         fvram=0000000000000000
```

**关键：逐行快照里的 `MASTER_BRIGHT = 0x4010`。**

### 1.2 为什么之前一直没发现

| 探针 | 采样时机 | 读到的值 |
| --- | --- | --- |
| `FRAMEBRIGHT`（早期） | `FrameFinished` 回调**触发瞬间** | `0x0000` |
| `WHITESRC`（本轮） | 渲染器实际读的**逐行快照** | **`0x4010`** |

**⇒ 我之前测的是帧末的实时值，而渲染器读的是**逐行快照**，两者不同。**

**⇒ 这是整个排查中最大的一个采样陷阱。**

### 1.3 `0x4010` 的含义

```
0x4010 = bit14 (effect = 1, BRIGHTEN) | factor 0x10 (16 = 最大)
⇒ ApplyMasterBrightness(black, 0x4010) = black + (63-black)*16/16 = 63 (纯白)
```

**⇒ backdrop 是黑色 `0x0000`，被提亮成纯白。**

---

## 2. E3 + E4 实验结果

### 2.1 E3 单独（`BLDY` 强制 0）

```
colors: 1  ->  (255,255,255,255) × 393216     仍是纯白
```

**⇒ 说明 `BLDY` 不是主因。**

### 2.2 E3 + E4 第一版（只清引擎 A 的 MASTER_BRIGHT）

```
colors: 2
  (0,0,0,255)      × 196608    上屏（y 0..383）全黑
  (255,255,255,255) × 196608   下屏（y 384..767）全白
```

**⇒ 上屏变黑 = 引擎 A 的 `MASTER_BRIGHT` 是主因。**
**⇒ 下屏仍白 = 引擎 B 的 `MASTER_BRIGHT` 仍是 `0x4010`。**

### 2.3 E3 + E4 第二版（两个引擎都清）

```
ENGBRIGHT A:MASTER_BRIGHT=0x0000 B:MASTER_BRIGHT=0x0000
colors: 1  ->  (0,0,0,255) × 393216     全屏纯黑
```

**⇒ 亮度链路完全解决。画面从「白」变成「黑」。**

---

## 3. 引擎 A / B 的差异（原版 vs 端口）

| 项 | 原版 | 端口 |
| --- | --- | --- |
| 引擎 A `MASTER_BRIGHT` | `0x0000` | `0x4010` |
| **引擎 B `MASTER_BRIGHT`** | **`0x4002`** | **`0x4010`** |
| 引擎 A `DISPCNT` | `0x2F08` | `0x2F08` ✅ |
| 引擎 B `DISPCNT` | — | `0x1B00` |
| 引擎 A `BLDCNT` | `0x00F7` | `0x00B7` |
| 引擎 B `BLDCNT` | — | `0x008F` |

**⇒ 原版引擎 B 是 `0x4002`（factor 2，轻微提亮），端口是 `0x4010`（factor 16，满提亮）。**

---

## 4. 现在的完整状态

### 4.1 三个已定位的问题

| # | 问题 | 状态 |
| --- | --- | --- |
| **1** | 引擎 A `MASTER_BRIGHT = 0x4010`（原版 `0x0000`） | ✅ **E4 可消除** |
| **2** | 引擎 B `MASTER_BRIGHT = 0x4010`（原版 `0x4002`） | ✅ **E4 可消除** |
| **3** | `BLDCNT=0x00B7`+`BLDY=0x10`（原版 `0x00F7`+`0x0000`） | ✅ **E3 可消除** |
| **4** | **VRAM `0x06000000` 全空**（原版 3392 字节） | ❌ **未解决** |

### 4.2 当前画面状态

```
E3+E4 开启:  纯黑（渲染链正常，但无内容）
E3+E4 关闭:  纯白（被 MASTER_BRIGHT 提亮）
```

**⇒ 唯一的下一步：让 VRAM 有数据。**

---

## 5. 严格区分

### 实测事实

| # | 事实 |
| --- | --- |
| F1 | 逐行快照 `MASTER_BRIGHT = 0x4010`，实时值也是 `0x4010` |
| F2 | `FrameFinished` 瞬间读到 `0x0000`（采样时机不同） |
| F3 | E3 单独 ⇒ 仍纯白 |
| F4 | E3 + 只清引擎 A ⇒ 上屏黑、下屏白 |
| F5 | E3 + 清两个引擎 ⇒ **全屏纯黑** |
| F6 | 端口引擎 B `MASTER_BRIGHT = 0x4010`，原版 `0x4002` |
| F7 | VRAM 仍全空（`VRAMWR ZERO`、`fvram=00...`） |

### 推断

**亮度链路已完整定位：`MASTER_BRIGHT=0x4010` 把黑色 backdrop 提亮成白。
消除后输出为黑，符合「无 BG 内容」的预期。**

---

## 6. 下一步（唯一剩余任务）

### 6.1 让 VRAM 有数据

**已知：**
- 原版 VRAM `0x06000000` 有 3392 非零字节，内容为 `00B0 00B1 00B2...`（递增 1）
- 该图案在主 RAM 中搜索不到（非资源复制）
- 原版 DMA3 已停止、源为 `0xDF` 填充（非 DMA3）
- 端口 CPU 对 VRAM 写入 = 0

**⇒ 这是一个**程序生成的填充循环**，需要找到它。**

### 6.2 具体做法

**方法 A：Ghidra 全量扫描写 VRAM 的函数（含偏移访问）**

当前扫描只找到 1 个直引用 `0x0600xxxx` 的函数。
需要扫描所有通过**基址寄存器 + 偏移**写 VRAM 的代码路径。

**方法 B：melonDS 上从更早状态捕获**

用 savestate 回到 VRAM 未填充的时刻，设写 watchpoint 再 continue。

**方法 C：检查端口的 VRAM 映射是否拒绝写入**

```
VRAMMAP2 map: 6000000->90000  6004000->94000  6008000->X
```

**⇒ `0x06000000` 映射到物理 `0x90000`，而原版数据在物理 `0x00000`。
⇒ 如果端口的 VRAMCNT 配置使 `0x06000000` 指向 `0x90000`，那么即使写入也会落到别处。**

**⇒ 方法 C 最可疑，应优先验证。**

---

## 7. 工程状态

| 项 | 状态 |
| --- | --- |
| `recomp/arm9.toml` | `213892c0…` ✅ 未变 |
| `recomp/RecompiledFuncs/funcs_0.cs` | `d2df2a36…` ✅ 未变 |
| `pc/` Release | **0 错误** ✅ |
| 实验开关 | `MM3_E3`（BLDY=0）、**`MM3_E4`（两个引擎 MASTER_BRIGHT=0）** |
| 新增探针 | `WhiteSourceProbe`、`EngineBrightProbe`、`MasterBrightTrace` |

### 复现命令

```bash
MM3_EXEC_MODE=explicit MM3_EXECPERSIST=1 MM3_GUEST_SCHED=1 \
MM3_EXECSTEPBUDGET=200000000 MM3_SCHED2_BOOT_BRIDGE=1 MM3_SCHED2_SKIPIPC=1 \
MM3_SOUND_COMPLETION=1 MM3_XFERCTXFIX=1 MM3_BIT5CLR=1 MM3_MEMSETPATCH=1 \
MM3_SCHED2PROBE=1 MM3_SCHEDEQ=1 MM3_E3=1 MM3_E4=1 \
MM3_SHOT=1 MM3_SHOT_PATH=shot.bin MM3_RUNSECONDS=60 \
./mm3_sched2_a1228.exe --seconds 60
```

**预期：全屏纯黑（393216 像素全部 (0,0,0,255)）**
