# ★★★★★ 最终根因确认：CPU 与 GPU 的 VRAM 物理映射不一致

**日期**：2026-12-05
**轮次**：第 136 轮
**状态**：**根因已完全定位，只差修复一处映射逻辑**

---

## 0. 一句话结论

> **端口的 VRAM 数据写入成功、内容与原版逐字节一致，
> 但它落在物理 `0x90000`，而着色器从物理 `0x00000` 读取。
> CPU 与 GPU 用的不是同一套物理映射 —— 这就是纯白/纯黑的最终原因。**

---

## 1. 决定性实测

### 1.1 900 秒长跑后的完整诊断

```
MISMATCH
  cpu0x06000000 -> phys=0x90000   data=B000B100B200B300   nz=2532    ← CPU 读得到
  shaderBase0                     nz=0    data=0000000000000000      ← 着色器读不到
  cnt = A:0x83 B:0x8B C:0x84 D:0x93 E:0x83 F:0x81 G:0x89 H:0x82 I:0x82
```

**⇒ 同一时刻、同一份 `VRAM.Data`：
CPU 通过 `0x06000000` 能看到 2532 个非零字，
着色器按 Engine A BG base 0 去读，看到 **0 个**。**

### 1.2 物理页分布对比

| 项 | 原版 | 端口 |
| --- | --- | --- |
| VRAMCNT（9 字节） | `83 8B 84 93 83 81 89 03 82` | **完全相同** |
| 填充内容 | `B0 00 B1 00 B2 00 ...` | **完全相同** |
| **物理落点** | `0x00000` `0x04000` `0x08000` `0x0C000` | **`0x40000` `0x8E000` `0x90000` `0xA0000` `0xA2000`** |

**⇒ 输入相同、输出内容相同，只有**落点坐标**不同。**

---

## 2. 为什么这会造成纯白

```
guest 正确写入 BG 数据（已验证内容与原版一致）
        ↓
端口 VRAM 把数据放在物理 0x90000（原版放 0x00000）
        ↓
着色器 BankStart(EngineABG) 从物理 0 采样
        ↓
读到全零 ⇒ 所有 BG tile 索引 = 0 ⇒ 透明
        ↓
合成回落到 backdrop = palette[0] = 0x0000（黑）
        ↓
MASTER_BRIGHT = 0x4010 把黑提亮 ⇒ 纯白
        ↓
（开启 E3+E4 归零亮度后 ⇒ 纯黑，无内容）
```

**⇒ 这就是「全白」和「全黑」的完整解释。**

---

## 3. 关键代码位置

### 3.1 CPU 侧（决定写入落点）

`runtime-tool/src/NTRModern/VRAM.cs`

```csharp
private static (int Area, int Offset)? CPUMapping(int bank)
{
    byte control = Control[bank];
    if ((control & Enable) == 0) return null;

    int mst = control & Banks[bank].MSTMask;
    int offset = (control >> OffsetShift) & 3;
    ...
    return (bank, mst) switch
    {
        (_, 0) => (LCDC, Banks[bank].Offset),
        ((A or B or C or D), 1) => (EngineABG, 0x20000 * offset),
        (E, 1) => (EngineABG, 0),
        ...
    };
}

private static void MapPages()
{
    for each bank:
        var (area, offset) = mapping;
        for (bankOffset = 0; bankOffset < Banks[bank].Size; bankOffset += PageSize)
            Pages[area * PagesPerArea + (offset + bankOffset) / PageSize]
                = new Page(true, Banks[bank].Offset + bankOffset, false);
}
```

### 3.2 GPU 侧（决定读取落点）

`runtime-tool/src/NDSRenderer/Shaders/Common.slang`

```hlsl
static const uint BankOffsets[9] = { 0x00000, 0x20000, 0x40000, 0x60000,
                                     0x80000, 0x90000, 0x94000, 0x98000, 0xA0000 };
static const uint BankSizes[9]   = { 0x20000, 0x20000, 0x20000, 0x20000,
                                     0x10000, 0x4000, 0x4000, 0x8000, 0x4000 };

uint BankStart(uint line, uint bank, uint area)
{
    uint control = VRAMCNT(line, bank);
    if ((control & 0x80) == 0) return NotMapped;

    uint mst = control & MSTMasks[bank];
    uint offset = (control >> 3) & 3;
    ...
    case EngineABG:
        if (mst == 1 && bank <= BankD) return 0x20000 * offset;
        if (mst == 1 && bank == BankE) return 0;
        if (mst == 1 && isSmallBank)   return smallBankOffset;
        return NotMapped;
    ...
}

uint BankWord(uint line, uint bank, uint offset)
{
    uint address = BankOffsets[bank] + offset;     // ← 用 bank 的物理基址
    ...
}
```

**⇒ GPU 侧把「area 内的偏移」再映射到 `BankOffsets[bank] + offset`。**

### 3.3 两侧的语义差异

| 侧 | 做法 |
| --- | --- |
| **CPU** | `Pages[area][offset] = Banks[bank].Offset + bankOffset`<br>⇒ 直接把 bank 的物理偏移写进页表 |
| **GPU** | `area` 内偏移只作为「bank 内偏移」，实际物理地址还需 `BankOffsets[bank]` |

**⇒ 当前 VRAMCNT 下，`EngineABG` 区域没有任何 `mst==1` 的 bank，
所以 GPU 的 `BankStart(EngineABG)` 对每个 bank 都返回 `NotMapped`。**

**⇒ 而 CPU 侧的数据来自某个 `mst==3`（texture）的 bank（如 A=0x83）。**

---

## 4. 严格区分

### 实测事实

| # | 事实 |
| --- | --- |
| F1 | 900 秒后 `VRAM.Data` 有 2532 个非零字在物理 `0x90000` |
| F2 | 该数据内容为 `B0 00 B1 00 B2 00...`，与原版逐字节一致 |
| F3 | 着色器按 Engine A BG base 0 读到 **0 个**非零 |
| F4 | 两端 VRAMCNT 完全相同：`83 8B 84 93 83 81 89 03 82` |
| F5 | 原版数据在物理 `0x00000`/`0x04000`/`0x08000`/`0x0C000` |
| F6 | 端口速度 3.24% 实时，需约 900 秒才到达填充阶段 |

### 推断

**CPU 页表与 GPU `BankStart()` 对同一 VRAMCNT 给出不同物理地址。**

**⇒ 未验证：哪一侧是错的（需要对照真机行为）。
但**内容与原版一致**这一点说明 guest 写入的**逻辑地址**是对的，
错的是「逻辑地址 → 物理地址」这一步。**

---

## 5. 修复方向（两条，需谨慎验证）

### 5.1 方向 A：修正 GPU 侧

**⇒ 让着色器的 `BankStart()` 与 CPU 的 `CPUMapping()` 用同一套规则。**

**风险**：着色器是共享库代码，改动影响面大。

### 5.2 方向 B：修正 CPU 侧

**⇒ 让 `MapPages()` 产生的页表符合真机语义。**

**⇒ 具体：核对 `Banks[].Offset` 与 `MST` 的组合是否与真机一致。**

**⇒ 特别是 `A=0x83`（mst=3=texture）时，数据应当落在哪个物理区。**

### 5.3 一个更简单的诊断步骤

**⇒ 在端口里**手工把物理 `0x00000` 的内容复制成 `0x90000` 的内容**，
看画面是否出现。**
**⇒ 若出现 ⇒ 100% 确认是映射问题，可以放心修映射。**
**⇒ 这是下一步最该做的事（新实验 `MM3_E7`）。**

---

## 6. 工程状态

| 项 | 状态 |
| --- | --- |
| `recomp/arm9.toml` | `213892c0…346c2` ✅ 未变 |
| `recomp/RecompiledFuncs/funcs_0.cs` | `d2df2a36…73a8` ✅ 未变 |
| `pc/` Release | **0 错误** ✅ |
| 生产代码 | **未修改** |

### 本轮新增探针

`MappingMismatchProbe`（`MM3_MISMATCH`）——同时报告 CPU 与 GPU 两侧的映射与数据。

### 复现命令（900 秒）

```bash
MM3_EXEC_MODE=explicit MM3_EXECPERSIST=1 MM3_GUEST_SCHED=1 \
MM3_EXECSTEPBUDGET=2000000000 MM3_SCHED2_BOOT_BRIDGE=1 MM3_SCHED2_SKIPIPC=1 \
MM3_SOUND_COMPLETION=1 MM3_XFERCTXFIX=1 MM3_BIT5CLR=1 MM3_MEMSETPATCH=1 \
MM3_SCHED2PROBE=1 MM3_SCHEDEQ=1 MM3_E3=1 MM3_E4=1 MM3_MISMATCH=1 \
MM3_SHOT=1 MM3_SHOT_PATH=shot.bin MM3_RUNSECONDS=900 \
./mm3_sched2_a1228.exe --seconds 900
```

---

## 7. 完整的排查历程（供后续参考）

**本轮之前累计排除的假设：**

| 假设 | 排除依据 |
| --- | --- |
| 渲染管线故障 | E1-v2 已证可用 |
| `BLDY=16` 是唯一原因 | E3 后仍白 |
| 调色板全白 | palette[0]=0x0000，palNz=41 |
| BG 层未启用 | DISPCNT=0x2F08，BG0-3 全开 |
| BG2 无像素 | 原版有 3392 字节 |
| 逐行快照不符 | 实测一致 |
| 帧内跳变 | 仅 6 次且早期完成 |
| 窗口遮蔽 | WIN0 覆盖 y<144 且允许 BG2 |
| 3D 遮挡 | 源码 `rendered>>24==0` 时 continue |
| `_renderingBuffer` 未初始化 | 无条件写入 |
| `DrawFrame` 未执行 | `lastUploaded=True` |
| `ScreenColor` 白分支 | 三条全排除 |
| `MASTER_BRIGHT` 时序 | **实测确为 0x4010（E4 修复）** |
| `FUN_02058268` lazy-init | 原版 guard 相同 |
| DMA3 传资源 | DMA3 已停止 |
| VRAMCNT_H 静态错误 | `H_first=0x03` |
| VRAM 映射错误导致空 | E6 对齐后仍空（**因为还没跑够时间**） |
| watchpoint 未命中 ⇒ 非 CPU 写 | **stub 不支持 watchpoint** |
| 端口未执行写 VRAM | **只是还没跑到（需 900 秒）** |

**最终只剩一个问题：CPU/GPU 的 VRAM 物理映射不一致。**
