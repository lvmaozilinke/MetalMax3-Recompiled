# Metal Max 3 — 静态重编译（NDS → C# / .NET）

把《重装机兵3》（Metal Max 3，NDS）从 ARM9 + ARM7 机器码**静态重编译**成 C#，
在 .NET 10 上运行一个 PC 原生版本。

---

> # ⚠️ 重要：目前**还不能显示画面，也不能游玩**
>
> **这是一个进行中的实验性研究项目，不是可用的模拟器，也不是可玩的移植版。**
>
> | 能力 | 状态 |
> | --- | --- |
> | 加载 ROM、启动两个 CPU 核心 | ✅ 可以 |
> | 执行重编译出来的 guest 代码 | ✅ 可以 |
> | **显示游戏画面** | ❌ **不可以** |
> | **操作游戏、进入标题/存档/剧情** | ❌ **不可以** |
> | 正常速度运行 | ❌ 约 **3.24 % 实时**（慢 30 倍） |
> | 音声 | ❌ 未验证 |
>
> ### 画面到底处于什么状态
>
> 端口初始输出是**一整屏纯白**。经过排查，纯白来自两个被误设的亮度寄存器
> （`MASTER_BRIGHT = 0x4010`，把黑色背景提亮成白色）。
>
> 用两个**实验开关**（`MM3_E3` + `MM3_E4`）把亮度强制归零后，
> 画面变成一屏**纯黑**——因为此时 VRAM 里还没有任何图层数据。
>
> 再等待约 **900 秒**墙钟时间（端口太慢，guest 才跑到原版第 12–22 秒的进度），
> VRAM 被填入数据后，截图会变成 **16 色**，其中包含一块蓝色图形内容：
>
> ```
> (255,255,255) 196608    上屏（白）
> (251,251,251) 185656    下屏底色
> (  0, 65,121)   6012    ★ 一块蓝色图形（下屏 y=176..205，x=40..469）
> ... 共 16 色
> ```
>
> **这仍然不是游戏画面。** 它是初始化阶段写进 VRAM 的一块数据被正确渲染出来的结果，
> 距离「标题画面」「地图」「菜单」还差很远。
>
> ### 所以这个仓库是什么
>
> 是一份**可复现的研究记录**：完整的问题定位过程、被推翻的假设、可复用的分析脚本、
> 以及当前卡在哪里的明确说明。**不建议当作成品使用。**
>
> 想了解现状与后续计划，看 [`PLAN.md`](PLAN.md)。
> 想知道每一项结论的证据，看 [`docs/INDEX.md`](docs/INDEX.md)。

---

> **仓库内容说明**
>
> 本仓库收录：计划书、文档、分析脚本、三个本地工具副本、
> **重编译生成的 C# 代码**（ARM9 6 241 个函数 / ARM7 1 723 个函数）、
> 以及 Ghidra 导出的函数表与 I/O 映射报告。
>
> **不包含**：ROM 本体、真机固件、官方 BIOS、Ghidra 数据库、构建产物。
> 运行需要你自己持有原版 ROM（哈希见下）。

---

## 1. 用的是哪个 ROM

**所有分析、调试、对比都以这一份为准：**

| 项 | 值 |
| --- | --- |
| 文件名 | `重装机兵3(汉化)联机对战修复版.nds` |
| 大小 | 66 103 592 字节 |
| SHA-256 | `195e55b79f45123df2dacc8a8fc4446e2a6abc66928f185fed323e79821251d1` |
| 游戏代号 | `BM9J` |
| 标题 | `METALMAX3` |
| 语言 | 简体中文（汉化版） |
| 来源 | 《重装机兵3》NDS 汉化版的联机对战修复版本 |

**提取出的裸镜像（用于 Ghidra 与重编译）：**

| 镜像 | 大小 | SHA-256 | 加载基址 | 入口 |
| --- | --- | --- | --- | --- |
| `arm9.bin` | 1 128 896 B | `acdde6091ed9d7444fa1c5fdd5651e9c72ef418667796ce41cb2861a0f566ab0` | `0x02000000` | `0x02000800` |
| `arm7.bin` | 145 160 B | `fafd6aa620d38c8391d841f3e892dc849d9ed60fcf4e2a36ab7582a050daa26e` | `0x02380000` | `0x02380000` |

**ROM 本体不在仓库内**（版权原因，且 GitHub 单文件上限 100 MB）。仓库里只有哈希，
你可以用哈希确认自己手上的是同一份。

---

## 2. 当前状态（诚实版）

| 目标 | 状态 |
| --- | --- |
| ROM 提取 / ARM9+ARM7 分离 | ✅ 完成 |
| Ghidra 导入与分析 | ✅ 完成（ARM9 4 575 函数 / ARM7 314 函数） |
| 静态重编译生成 C# | ✅ 完成（ARM9 6 241 函数，ARM7 1 723 函数） |
| 在 .NET 上启动运行 | ✅ 完成 |
| **显示游戏画面** | ❌ **未达成** |
| **可游玩** | ❌ **未达成** |
| 速度 | ❌ 约 3.24 % 实时 |

### 2.1 画面：目前显示的是什么

**注意：下面的「16 色」并不是游戏画面**，而是初始化阶段写入 VRAM 的一块数据
被渲染器正确画出来的结果。它证明渲染管线是通的，但离标题画面/地图/菜单还很远。

```
基线                       →  1 色：纯白  (255,255,255) ×393216
加 MM3_E3（BLDY→0）        →  1 色：纯白    （无效）
加 MM3_E3 + MM3_E4         →  1 色：纯黑    （亮度归零，但 VRAM 还空）
再等 900 秒（VRAM 被填充） → 16 色：包含 (0,65,121) 蓝色数据块
```

16 色截图的构成（512×768 RGBA）：

```
(255,255,255) 196608    上屏
(251,251,251) 185656    下屏底色
(  0, 65,121)   6012    ★ 一块蓝色数据（下屏 y=176..205，x=40..469）
(243,251,251)   1148
(121,162,186)    804
... 共 16 色
```

**这是通过实验开关 + 15 分钟等待才出现的，还没有变成生产代码的修复，
也不是可玩的画面。**

### 2.2 三个已定位的问题

| # | 问题 | 证据 | 状态 |
| --- | --- | --- | --- |
| 1 | 引擎 A `MASTER_BRIGHT = 0x4010`（原版 `0x0000`） | 逐行快照实测 | ✅ `MM3_E4` 可消除 |
| 2 | 引擎 B `MASTER_BRIGHT = 0x4010`（原版 `0x4002`） | 同上 | ✅ `MM3_E4` 可消除 |
| 3 | `BLDCNT=0x00B7`+`BLDY=0x10`（原版 `0x00F7`+`0x0000`） | 逐寄存器对照 | ✅ `MM3_E3` 可消除 |

`0x4010` = bit14（BRIGHTEN）| factor 16 ⇒ 把黑色 backdrop 提亮成纯白。
这是纯白的**直接原因**。

---

## 3. 架构

```
  原版 ROM (.nds)
        │
        ├─ ndstool / dsd 提取
        ▼
   arm9.bin  (1.1 MB)        arm7.bin (145 KB)
        │                          │
        │  mkxmap3.py 生成 xMAP    │
        │  （解码 + 可达性闭包 + 符号修正）
        ▼                          ▼
   arm9.toml                 arm7.toml
        │                          │
        │      NDSRecomp（重编译工具）
        ▼                          ▼
   RecompiledFuncs/*.cs      RecompiledFuncsARM7/*.cs
        │       （每个 guest 函数 → 一个 C# 方法）
        └──────────┬───────────────┘
                   ▼
        NDSModernRuntime（运行时）
        ├─ LibRecomp    : CPU 状态、调度、执行桥
        ├─ NTRModern    : NDS 硬件模拟（内存、IO、DMA、VRAM、2D 引擎）
        └─ NDSRenderer  : Slang 着色器实现的 2D/3D 合成器
                   ▼
              pc/（宿主）
              Vulkan 窗口 + 双屏合成 + 键盘输入
```

### 3.1 关键数字

| 项 | 值 |
| --- | --- |
| ARM9 guest 函数（Ghidra） | 4 575 |
| ARM9 guest 函数（重编译产物） | 6 241 |
| ARM7 guest 函数 | 1 723 |
| Ghidra 识别的 I/O 常量 | 397 |
| 端口运行速度 | 约 **3.24 % 实时**（CPU 密集） |
| 1 帧 | 1 120 380 周期 @ 67 027 964 Hz |

---

## 4. 仓库结构

```
docs/                        文档
├── README.md                工作区索引（原始，1862 行）
├── STATUS_FOR_AI.md         给 AI 的状态说明
├── STATUS_FINAL_*.md        阶段性结论
├── PROGRESS_FOR_REVIEW.md   审查文档
├── RESUME_HERE.md / HANDOVER.md / SESSION_SUMMARY.md
├── BREAKTHROUGH_SCREEN_VISIBLE_2026-12-05.md   ★ 画面出现 16 色的记录
├── ROOTCAUSE_FINAL_MAPPING_MISMATCH_*.md
├── ROUND134/135_*.md        逐轮排查记录
└── analysis/
    ├── PC_REPORT.md         完整调试史（2.4 MB）
    ├── PROGRESS_2026-11-26.md  主日志（20 508 行）
    ├── ARCH_AUDIT_*.md
    ├── DESIGN_GUEST_SCHEDULER_*.md
    ├── NDSRECOMP_NOTES.md   换游戏可复用的经验
    └── RECOMP_ISSUE_DRAFT.md  可提交上游的技术说明

tools/                       分析脚本
├── arm9.toml / arm7.toml    重编译配置
├── ghidra/                  Ghidra Java 脚本
│   ├── ReportMM3.java       导出函数表
│   ├── Dis1.java            反汇编
│   ├── Xrefs.java           交叉引用
│   └── Funcs.java           函数检索
├── analysis/                Python 分析器
│   ├── map_ioregs.py        ★ I/O 常量 → 所属函数（397 个）
│   ├── compare_funcs.py     函数表对比
│   ├── query.py             命令行封装
│   └── ...
├── desmume/                 melonDS GDB 调试器（53 个脚本）
│   ├── gdb_client.py        RSP 客户端
│   ├── controller.py        Session 封装
│   ├── run_experiment.py    ★ 一次性运行器
│   ├── compare_port_regs.py ★ 原版 vs 端口逐寄存器对照
│   └── ...
└── reports/                 Ghidra 导出的文本报告
    ├── arm9_report.txt      ARM9 函数表（4 575 个函数，136 KB）
    ├── arm7_report.txt      ARM7 函数表（314 个函数，12 KB）
    ├── arm9_ioregs.txt      ★ I/O 常量 → 所属函数（397 条，52 KB）
    └── func_diff.txt        Ghidra vs 端口函数差异

src/                         源码
├── pc/                      宿主工程（Program.cs + pc.csproj）
├── runtime-tool/            NDSModernRuntime（本地改过的副本，149 文件）
├── recomp-tool/             NDSRecomp（本地改过的副本，48 文件）
└── recompiled/              ★ 重编译生成的 C#（本项目核心产物，99 MB）
    ├── ARM9/                128 个文件，6 241 个函数
    │   ├── funcs_0.cs .. funcs_127.cs
    │   ├── func_table.cs    函数地址表（2.0 MB）
    │   └── data.cs          数据段符号表
    └── ARM7/                37 个文件，1 723 个函数

binary/                      ★ 预编译的 Windows 运行包（27 MB）
├── README.md                使用说明：缺什么、怎么跑、会看到什么
├── mm3.exe / mm3.dll        主程序（含 6 844 个重编译函数）
├── LibRecomp.dll            CPU 状态 / 调度 / 执行桥
├── NTRModern.dll            NDS 硬件模拟
├── NDSRenderer.dll          Slang 着色器合成器
├── Silk.NET.*.dll           Vulkan 绑定
└── *.deps.json / *.runtimeconfig.json
```

> **关于 `src/recompiled/`**
>
> 这是重编译的**真正产物**：每个 guest 函数被翻译成一个 C# 方法。
> 它是纯文本、可 diff、可由 `tools/arm9.toml` 重新生成。
> 之所以收录，是因为它本身就是本项目最有价值的输出之一。

> **关于 `binary/`**
>
> 不想自己构建的话，可以直接用这份预编译包。**但它不含 ROM、DS 固件、
> 官方 BIOS**——这三样是受版权保护的，需要你自己准备，放在 `binary/data/` 下：
>
> ```
> binary/data/mm3.nds                    ← ROM（哈希见 §1）
> binary/data/saves/mm3.ds.firmware      ← 真机固件 dump
> binary/data/saves/[BIOS] ... .bin      ← 官方 BIOS
> ```
>
> **没有这三样，程序启动即失败。** 详细说明见 [`binary/README.md`](binary/README.md)。
>
> 相对原构建输出（174 MB），已剔除：`data/`（全部是那三份受版权文件）、
> `runtimes/{ios,tvos,osx,maccatalyst,iossimulator,tvossimulator}`（73 MB 跨平台原生库）、
> `*.pdb` 调试符号、`obj/` 中间产物。
>
> 它**不包含** ROM 的原始数据段——`data.cs` 只有符号声明，函数体是逐指令翻译的代码。

---

## 5. 如何复现

### 5.1 前置

- Windows（本项目在 Windows 10/11 上开发）
- .NET 10 SDK
- [Slang](https://github.com/shader-slang/slang/releases)，`slangc` 需在 PATH 上
- Ghidra 1.22（仅静态分析需要）
- melonDS 1.1（仅原版对照调试需要，需开 GDB stub）
- Python 3.10+（分析脚本）

### 5.2 提取 ROM

```bash
# 用 ndstool（或本项目使用的 dsd）
ndstool -x "重装机兵3(汉化)联机对战修复版.nds" -9 arm9.bin -7 arm7.bin
# 核对哈希
sha256sum arm9.bin   # 应为 acdde609...566ab0
sha256sum arm7.bin   # 应为 fafd6aa6...0daa26e
```

### 5.3 生成符号并重编译

```bash
# 生成 xMAP（需要 capstone）
PYTHONPATH=./pylibs python mkxmap3.py --cpu arm9 --fixups xmap/fixups_arm9.json
PYTHONPATH=./pylibs python mkxmap3.py --cpu arm7 --fixups xmap/fixups_arm7.json

# 重编译（约 1 秒）
dotnet src/recomp-tool/src/NDSRecomp/bin/Release/net10.0/NDSRecomp.dll tools/arm9.toml
dotnet src/recomp-tool/src/NDSRecomp/bin/Release/net10.0/NDSRecomp.dll tools/arm7.toml
```

### 5.4 构建并运行

```bash
cd src/pc
dotnet build -c Release
# 需要真机固件：data/saves/mm3.ds.firmware
./bin/Release/net10.0/mm3.exe --seconds 60
```

### 5.5 复现「16 色画面」

端口只有约 **3.24 % 实时速度**，而 VRAM 要等 guest 跑到原版 12–22 秒才被填充，
换算过来需要 **约 900 秒**墙钟时间。

```bash
MM3_EXEC_MODE=explicit MM3_EXECPERSIST=1 MM3_GUEST_SCHED=1 \
MM3_EXECSTEPBUDGET=2000000000 MM3_SCHED2_BOOT_BRIDGE=1 MM3_SCHED2_SKIPIPC=1 \
MM3_SOUND_COMPLETION=1 MM3_XFERCTXFIX=1 MM3_BIT5CLR=1 MM3_MEMSETPATCH=1 \
MM3_SCHED2PROBE=1 MM3_SCHEDEQ=1 MM3_E3=1 MM3_E4=1 \
MM3_SHOT=1 MM3_SHOT_PATH=shot.bin MM3_RUNSECONDS=900 \
./mm3_sched2_a1228.exe --seconds 900
```

---

## 6. 实验开关

所有开关默认关闭，只增不改语义。

| 开关 | 作用 |
| --- | --- |
| `MM3_E3` | 强制 `BLDY = 0` |
| `MM3_E4` | ★ 两个引擎的 `MASTER_BRIGHT` 强制 0（画面出现的关键） |
| `MM3_E5` | 修正 `VRAMCNT_H` |
| `MM3_E6` | 强制 9 字节 `VRAMCNT` 对齐原版 |
| `MM3_E7` | 把物理 `0x90000` 的 BG 数据镜像到物理 0 |
| `MM3_SCHEDEQ` | 调度/寄存器探测器总开关 |
| `MM3_VRAMWR` / `MM3_VRAMFILL` / `MM3_VRAMLOC` / `MM3_MISMATCH` | VRAM 诊断 |

---

## 7. 方法学（踩过的坑）

这些是花了大量时间才确认的，写下来避免重复踩。

### 7.1 Ghidra

- **PyGhidra 不可用**：`.py` Ghidra 脚本会报 "Ghidra was not started with PyGhidra"。
  必须写 **Java** 脚本。
- **基址只能经 loader 设置**：`-loader BinaryLoader -loader-baseAddr 0x02000000`。
- **`getOpObjects()` 拿不到 `ldr rX,=0x040000XX` 的常量**，它返回字面量池地址。
  正确做法是扫原始字节里落在 `0x04000000..0x0400FFFF` 的小端字，再用函数表归属。
- **ARM/Thumb 混合代码会产生大量伪函数入口**。121 个「Ghidra 独有函数」逐条验证后
  全部位于已有函数内部，首字节也不是合法序言。

### 7.2 melonDS GDB stub

- **必须先发 `+`**：stub 的 `WaitAckBlocking` 要求客户端先发一个 `+`。
- **不能用 TCP connect 探测端口**：会消耗掉唯一的 `accept()`，
  之后端口仍 LISTENING 但拒绝连接，只能重启模拟器。
- **`Z2`/`Z3` watchpoint 返回 `OK` 但从不触发**。
  判据：对一个 boot 期间必定被写的寄存器（如 `0x040001A4`）设 watchpoint，
  12 秒无命中即证明该功能未实现。**任何「没观测到」的结论都要先证明观测手段有效。**

### 7.3 采样时机

- **同一个寄存器，在「帧末实时采样」和「渲染器逐行快照」里可以是完全不同的值。**
  这就是为什么 `MASTER_BRIGHT = 0x4010` 被漏掉了 20 多轮：
  帧末读到 `0x0000`（看起来正常），逐行快照才是 `0x4010`（真凶）。
  **必须读渲染器实际使用的那份数据。**

### 7.4 速度换算

- **「端口没有执行某操作」与「端口还没执行到那一步」是两回事。**
  端口 3.24 % 实时 ⇒ 60 秒墙钟 ≈ 2 秒原版时间。目标操作在 12–22 秒处 ⇒ 差 6–11 倍。
- 任何「N 秒内未观测到」的结论都要先乘以 30 换算成原版时间。

### 7.5 原版对照

- **每个「根因确定」都必须用原版同位置数据验证。**
  本项目靠这条规则连续推翻了 5 个假设（`BLDY` 唯一论、lazy-init guard、
  DMA3 传资源、`VRAMCNT_H` 静态错误、VRAM 映射错误），
  避免了在错误方向上做修改。

---

## 8. 下一步

### 8.1 把实验开关变成真正的修复

目前画面靠 `MM3_E3 + MM3_E4` 两个开关。需要追出 `MASTER_BRIGHT = 0x4010` 的
**来源 PC**，然后修在正确的位置。

Ghidra 已定位 6 个 `0x0400006C` 写入者：

```
0x020245C4  FUN_02024548
0x020246F0  FUN_02024648
0x020247D0  FUN_02024788
0x02058A00  FUN_02058944
0x02065FF8  FUN_02065CBC
0x020666FC  FUN_02065CBC
```

### 8.2 性能

端口只有 3.24 % 实时速度。`SWI #3` 忙等（`WaitByLoop`）吃掉 81.6 % 的周期。
优化这一点能显著缩短复现时间（900 秒 → 更短）。

### 8.3 完整的 VRAM 映射审计

CPU 页表（`VRAM.CPUMapping`/`MapPages`）与 GPU 查表（`Shaders/Common.slang`
里的 `BankStart`）对同一份 `VRAMCNT` 给出的物理地址需要逐 bank 核对一致性。

---

## 9. 参考

- [Asphaltian/NDSRecomp](https://github.com/Asphaltian/NDSRecomp) — 重编译工具
- [Asphaltian/NDSModernRuntime](https://github.com/Asphaltian/NDSModernRuntime) — 运行时
- [melonDS](https://github.com/melonDS-emu/melonDS) — 用于原版对照调试
- [Ghidra](https://ghidra-sre.org/) — 静态分析
- [GBATEK](https://problemkaputt.de/gbatek.htm) — NDS 硬件参考

`src/runtime-tool` 与 `src/recomp-tool` 是上面两个上游项目的**本地修改副本**，
包含为 MM3 做的补丁（压缩 ARM9 展开、间接调用返回地址、函数中段入口分发、
ARM 半字跳转表、Thumb 字节跳转表等）。

---

## 10. 许可

本仓库的文档与脚本：见 `LICENSE`（若有）。
`src/runtime-tool` 与 `src/recomp-tool` 各自保留上游的 LICENSE。

**不包含任何 ROM 或游戏资源。** 使用本项目需要你合法持有《重装机兵3》原版卡带/ROM。
