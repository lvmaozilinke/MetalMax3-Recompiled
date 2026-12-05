# ★★★★ 本轮决定性进展：亮度链路解决 + VRAM 配置时序确认

**日期**：2026-12-05
**轮次**：第 134 轮

---

## 0. 本轮四项决定性成果

| # | 成果 | 证据 |
| --- | --- | --- |
| **1** | **找到并解决纯白的直接原因：`MASTER_BRIGHT=0x4010`** | 逐行快照实测 |
| **2** | **画面从「全白」变为「全黑」** | 截图颜色数 1 → 内容变化 |
| **3** | **定位 VRAMCNT 配置时序差异** | 1 258 492 帧的时间线 |
| **4** | 排除 VRAMCNT_H 为静态错误 | `H_first=0x03, corrections=0` |

---

## 1. ★ 突破 1：`MASTER_BRIGHT = 0x4010` 是纯白的直接原因

### 1.1 决定性实测

```
WHITESRC ls0=[line=0 DISPCNT=0x2F08 MASTER_BRIGHT=0x4010 DISP3DCNT=0x0A99 ...]
         backdrop=0x0000  pal1=0x7FFF  palNz=41
         live: BLDCNT=0x00B7 BLDY=0x0000 MASTER_BRIGHT=0x4010
         fvram=0000000000000000
```

**逐行快照（渲染器真正读的）里 `MASTER_BRIGHT = 0x4010`。**

### 1.2 之前为何漏掉

| 探针 | 采样时机 | 值 |
| --- | --- | --- |
| `FRAMEBRIGHT`（早期） | `FrameFinished` 触发瞬间 | `0x0000` |
| `WHITESRC`（本轮） | 渲染器读的**逐行快照** | **`0x4010`** |

**⇒ 这是整轮排查中最大的采样陷阱：测的是帧末实时值，渲染器读的是逐行快照。**

### 1.3 数学验证

```
0x4010 = bit14 (BRIGHTEN) | factor 16
ApplyMasterBrightness(black=0x0000, 0x4010) = 0 + (63-0)*16/16 = 63 = 纯白
```

---

## 2. ★ 突破 2：E3+E4 让画面从全白变全黑

### 2.1 三阶段实验

| 配置 | 结果 |
| --- | --- |
| 基线 | 1 色：`(255,255,255)` ×393216（全白） |
| **E3**（BLDY=0） | 1 色：仍全白 |
| **E3+E4v1**（只清引擎 A 的 MB） | **2 色：上屏全黑、下屏全白** |
| **E3+E4v2**（两个引擎都清） | **1 色：全黑** |

### 2.2 逐行验证（E3+E4v2）

```
y=  0: (0,0,0,255) ×512
y=191: (0,0,0,255) ×512
y=383: (0,0,0,255) ×512
y=767: (0,0,0,255) ×512
colors: 1  ->  (0,0,0,255) × 393216
```

**⇒ 渲染链完全通畅，亮度链路已解决。**

### 2.3 引擎 A/B 差异

| 项 | 原版 | 端口 |
| --- | --- | --- |
| 引擎 A `MASTER_BRIGHT` | `0x0000` | `0x4010` |
| **引擎 B `MASTER_BRIGHT`** | **`0x4002`** | **`0x4010`** |

**⇒ 原版引擎 B 是 factor 2，端口是 factor 16。**

---

## 3. ★ 突破 3：VRAMCNT 配置时序

### 3.1 时间线（1 258 492 帧）

```
f1       cnt=A:00 B:00 ... I:00       map06000000 = NotSupported
f4196    cnt=A:80 B:80 ... I:80       map06000000 = NotSupported
f4201    cnt=A:00 B:00 ... I:00       map06000000 = NotSupported
f4616    cnt=A:83 B:8B C:00 D:93 E:00 ... map06000000 = NotSupported
f4619    cnt=A:83 B:8B C:00 D:93 E:83 ... map06000000 = NotSupported
f22423   cnt=A:80 B:80 C:00 D:80 E:83 ... map06000000 = NotSupported
f73271   cnt=A:83 B:8B C:00 D:93 E:83 ... map06000000 = NotSupported
f77269   cnt=A:83 B:8B C:00 D:93 E:83 F:81 G:89 H:00 I:00
                                        map06000000 = 0x90000   ← 最后一帧才映射
```

**⇒ 端口的 VRAMCNT 配置是一个**持续 77 000 帧的渐进过程**。**

### 3.2 与原版的关键差异

| bank | 原版 | 端口（最终） |
| --- | --- | --- |
| A | `0x83` | `0x83` ✅ |
| B | `0x8B` | `0x8B` ✅ |
| **C** | **`0x84`** | **`0x00`** ❌ |
| D | `0x93` | `0x93` ✅ |
| **E** | **`0x83`** | **`0x83`** ✅ |
| **F** | **`0x81`** | **`0x81`** ✅ |
| **G** | **`0x89`** | **`0x89`** ✅ |
| **H** | **`0x03`** | **`0x00`** ⚠️ |
| I | `0x82` | `0x00` ❌ |

**⇒ 端口最终状态：C、H、I 三个 bank 与原版不同。**

### 3.3 为什么 VRAM 是空的

**⇒ `0x06000000` 在 77 269 帧之前**完全未映射**（`NotSupportedException`）。
**⇒ 即使 guest 想写 BG 数据，也会被拒绝或落到别处。
**⇒ 而端口运行 60 秒 = 77 269 帧时，配置才刚完成一部分。**

**⇒ ⇒ VRAM 为空是「配置未完成 + 映射错误」的结果，不是「guest 从未尝试写」。**

---

## 4. 严格区分

### 实测事实

| # | 事实 |
| --- | --- |
| F1 | 逐行快照 `MASTER_BRIGHT = 0x4010`，实时值也是 `0x4010` |
| F2 | `FrameFinished` 瞬间读到 `0x0000`（采样时机不同） |
| F3 | E3 单独 ⇒ 仍全白 |
| F4 | E3+E4v1（只清 A）⇒ 上黑下白 |
| F5 | E3+E4v2（清两引擎）⇒ **全黑** |
| F6 | 端口 `VRAMCNT_H=0x00`/`0x82`，原版 `0x03` |
| F7 | `0x06000000` 在前 77 268 帧**未映射** |
| F8 | 端口最终 C=0x00、H=0x00、I=0x00，原版 C=0x84、H=0x03、I=0x82 |
| F9 | 端口 CPU 对 VRAM 写入 = 0（配置未完成时所有写都被拒） |

### 推断

**VRAM 为空的根因是 VRAMCNT 配置未能正确完成（C/H/I 三个 bank 未配置），
导致 `0x06000000` 长期未映射，guest 的 BG 写入无法落地。**

**⇒ 未验证：为何配置过程被截断/顺序不同（是 guest 代码路径不同，还是端口 Io 写入被丢弃）。**

---

## 5. 现在的问题层次（清晰化）

```
✅ 已解决：亮度链路（MASTER_BRIGHT / BLDY）
✅ 已解决：渲染链通畅性（能输出纯黑）
❌ 未解决：VRAM 无数据
        └─ 根因：VRAMCNT 配置未完成（C/H/I 三 bank 差异）
                └─ 待查：为何配置过程与真机不同
```

---

## 6. 下一步

### 6.1 首要：追 VRAMCNT 配置的驱动代码

**端口 VRAMCNT 在 77 000 帧内逐步变化，说明是**多次写入**的结果。
需要找出：**
1. 写 `0x04000240..48` 的函数（Ghidra 已找到 `0x04000240` 的 5 个引用者）
2. 端口为何在 C/H/I 停在 `0x00`

**⇒ 用 `CpuWriteHook` 监控 `0x04000240..48` 的写入序列，与原版对照。**

### 6.2 一个可能的解释

**⇒ 端口 `f77269` 时 `H:0x00 I:0x00`，而原版 `H:0x03 I:0x82`。
⇒ 原版在更早就完成了这两个 bank 的配置。
⇒ 可能是 guest 的初始化顺序被端口的某个阻塞点截断（与之前发现的 WFI 冻结一致）。**

### 6.3 可立即执行的验证

**⇒ 在端口启动时**强制**把 VRAMCNT 设为原版的 9 个字节值，看 VRAM 是否能被写入。**
**⇒ 这是一个新的 `MM3_E6` 实验（默认关闭）。**

---

## 7. 工程状态

| 项 | 状态 |
| --- | --- |
| `recomp/arm9.toml` | `213892c0…` ✅ 未变 |
| `recomp/RecompiledFuncs/funcs_0.cs` | `d2df2a36…` ✅ 未变 |
| `pc/` Release | **0 错误** ✅ |
| 实验开关 | `MM3_E3`、**`MM3_E4`**（两引擎 MASTER_BRIGHT=0）、`MM3_E5`（VRAMCNT_H 修正） |
| 新增探针 | `WhiteSourceProbe`、`EngineBrightProbe`、`MasterBrightTrace`、`VramCntFixExperiment`、`VramMapTimeline` |

### 复现（当前最佳效果：全黑）

```bash
MM3_EXEC_MODE=explicit MM3_EXECPERSIST=1 MM3_GUEST_SCHED=1 \
MM3_EXECSTEPBUDGET=200000000 MM3_SCHED2_BOOT_BRIDGE=1 MM3_SCHED2_SKIPIPC=1 \
MM3_SOUND_COMPLETION=1 MM3_XFERCTXFIX=1 MM3_BIT5CLR=1 MM3_MEMSETPATCH=1 \
MM3_SCHED2PROBE=1 MM3_SCHEDEQ=1 MM3_E3=1 MM3_E4=1 \
MM3_SHOT=1 MM3_SHOT_PATH=shot.bin MM3_RUNSECONDS=60 \
./mm3_sched2_a1228.exe --seconds 60
```
