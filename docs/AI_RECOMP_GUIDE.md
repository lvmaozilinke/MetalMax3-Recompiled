# NDS《重装机兵》系列静态重编译指南（AI 工程执行手册）

> 本文档面向接手或复现 **NDS 平台《重装机兵》系列**（如《重装机兵 3》`BM9J`、《重装机兵 2：重装上阵》等 NitroSDK 游戏）**C# / .NET 10 静态重编译**任务的 AI Agent 与工程师。  
> 总结了《重装机兵 3》从“长期白屏/0.4% 实时速度”到“~60 FPS 亮屏可游玩”的完整工程方法论、核心根因与避坑铁律。

---

## 1. 技术栈与核心架构

本方案直接沿用并适配上游 C# NDS 静态重编译生态：

| 组件 | 目录 / 工程 | 职责 |
| --- | --- | --- |
| 静态重编译器 | `tools/NDSRecomp` | 读取 `.nds` 与 `.xmap` 符号表，将 ARM9 / ARM7 机器码静态翻译为 C#（`ARM9/*.cs`、`ARM7/*.cs`） |
| Overlay 预处理 | `tools/RomPrep` & `recomp/prepare_overlays.py` | 对 ROM 中 BLZ 压缩的 ARM9 Overlay 解压并写入临时编译用 ROM，避免 `NDSRecomp` 跳过压缩 Overlay |
| 硬件模拟层 | `runtime/NTRModern` | 模拟 NDS 双核总线、VRAM、2D/3D 几何引擎、DMA、IRQ、卡带、EEPROM、触摸屏、按键与音频合成 |
| 运行时调度层 | `runtime/LibRecomp` | 管理重编译函数表、线程上下文切换（`SaveContext`）、BIOS SWI 与 Overlay 动态加载/卸载 |
| Vulkan 渲染器 | `runtime/NDSRenderer` | 使用预编译 SPIR-V 着色器（`Shaders/*.spv`）渲染双屏并支持 `TryFindPixel` 触摸屏反算 |
| 宿主机入口 | `src/host/Program.cs` | Win32 窗口、输入法屏蔽与键盘轮询、`winmm` 音频输出、最小原生补丁与无头日志遥测 |

---

## 2. 为什么此前方案会长期卡在“纯白屏 + 极慢速度”？（必读避坑）

在移植《重装机兵 3》的前期探索中，曾出现**数百轮次无法亮屏**的现象，事后证实根因全部来自以下 5 类工程误区：

1. **误修改运行库引入解释器开销（致命性能退化）**  
   在 `ExecDriver` 中引入每条指令/每次函数调用的 Dictionary 查找、Frame 拷贝和探针统计，会导致真实速度跌至 **~0.4% 实时（慢 ~250 倍）**，使初始化淡入（`MASTER_BRIGHT = 0x4010`）与显示主循环在数分钟内根本无法推进到加载资源阶段。  
   **铁律**：保持 `NTRModern` / `LibRecomp` / `NDSRenderer` 与上游一致，禁止在热路径上加锁、字典查表或解释器循环；优先直接调用重编译生成的静态 C# 方法。

2. **遗漏 `returns_twice_funcs`（`OS_SaveContext`）**  
   NitroSDK 的线程切换依赖 `setjmp` 语义函数 `OS_SaveContext`（在 MM3 ARM9 中为 `FUN_020036F8`，ARM7 中为 `FUN_037FCC18`）。若未在 `arm9.toml` / `arm7.toml` 的 `returns_twice_funcs` 中声明，多线程恢复时会破坏调用栈并导致调度器异常。

3. **过度将函数加入 `patches.ignored` 与 NOP 掉 Overlay 调用**  
   此前配置将上百个函数放入 `ignored`（包括关键游戏主循环 `FUN_02025218`）并用 34 条 `[[patches.instruction]]` 强行 NOP 掉 Overlay 调用，等于直接阉割了游戏逻辑与防拷/初始化流程。  
   **铁律**：`ignored` 只能保留极少数真正无法静态分析的底层 stub 或数据混杂函数，任何运行时命中 `NotImplementedException` 的函数都必须定位原函数并修复 `xmap` 或补写精确补丁。

4. **遗漏 BLZ 压缩的 ARM9 Overlay（`ov0..ov3`）与 DS-Protect**  
   NDS 卡带的 Overlay 在 ROM 中通常是 BLZ 压缩存储的（存储大小 < RAM 大小），`NDSRecomp` 会直接跳过未解压的 Overlay。同时《重装机兵 3》在 `ov0` 中包含 DS-Protect 运行时自解密校验（`OV0_FUN_02280FD0` 解密 `0x02280828..0x02280978`）。

5. **低效的测试方式（禁止盲目挂机与高频截图）**  
   - **禁止用“挂机几十分钟等出画面”来碰运气**；真正卡点几乎都在 20 秒内暴露。  
   - **禁止用自动截图作为常规测试手段**（消耗大量多模态 Token 且慢）。应使用纯文本日志遥测（`--seconds N` 打印 `FRAME`、`dispA/B`、`brightA/B`、`vramNZ`、`palNZ`、`oamNZ`、`OVLOAD`、`TICK` PC 指针）。

---

## 3. 移植另一部 NDS《重装机兵》的标准流程（SOP）

以下流程可直接复用于《重装机兵 2：重装上阵》（MM2R）等同类 NitroSDK NDS 游戏：

### 第 1 步：ROM 体检与基线固定
使用同一份未加密/已确认 SHA-1 的 ROM（静态重编译高度依赖代码段偏移，**不同改版/补丁只要改动了 `arm9.bin` 大小或函数偏移，就必须重新生成 `.xmap`**）：
- 提取并记录：`SHA-1`、游戏代号、`SaveType`、`arm9.bin` / `arm7.bin` 偏移与大小、Overlay 数量与压缩状态。

### 第 2 步：生成并修正 `.xmap`（ARM9 + ARM7）
1. 通过符号提取工具生成初始 `arm9.xmap` 与 `arm7.xmap`。
2. **检查 ARM7 常见断裂（高频坑点）**：
   - NitroSDK 消息队列函数（如 `OS_ReceiveMessage`）与音频步进器（Thumb `switch` 跳转表）容易被误拆成多个碎片，导致 `cmp` 边界检查与跳转表分离而在重编译后报未实现或越界；需在 `arm7.xmap` 中合并为完整函数。
   - 检查 64 位移位运行时库函数（`_ll_shift_l` / `_ll_ushift_r`）是否遗漏在 `xmap` 空隙中。
3. **解压并分析 ARM9 Overlays**：
   - 用 `RomPrep`（或等价 BLZ 解压脚本）生成仅用于重编译的临时 ROM（运行时仍读取原始未修改 ROM）。
   - 为每个 Overlay 扫描入口（`.ctor` 表、Thumb `push {..., lr}`、ARM `stmdb sp!, {..., lr}`、`bl/blx` 目标），排除字面量池地址，按 `OV{id}_FUN_{addr:08X}` 追加到 `mm3_arm9_with_ov.xmap` 的 `SDK_OVERLAY.ov{id}` 段中。

### 第 3 步：配置 `arm9.toml` / `arm7.toml` 并重编译
1. 在 `arm9.toml` 与 `arm7.toml` 中分别定位并填好 `returns_twice_funcs`（`OS_SaveContext`）。
2. 将 `ignored` 列表缩减到最小集（仅保留 ITCM 启动/拷贝 stub 及少量无法分析的 `.ctor` 包装器）。
3. 运行 `NDSRecomp`，确保 ARM9 与 ARM7 均以 **0 错误** 生成 C# 文件。

### 第 4 步：宿主机最小补丁（`Program.cs`）
只补写确实被重编译器跳过或需要运行时桥接的函数，**禁止随意 NOP 游戏逻辑**：
1. **`SaveContext`**：将 ARM9 / ARM7 的 `OS_SaveContext` 桥接到 `LibRecomp.*.Recomp.SaveContext`。
2. **ITCM `__fill_mem` / `__copy_mem`**：注意 NitroSDK 的参数约定为 `__copy_mem(src, dst, len)`（`r0=src, r1=dst, r2=len`），**与标准 C `memcpy(dst, src, len)` 相反**！搞反会直接写坏源内存。
3. **Overlay 动态加载钩子（`FS_StartOverlay`）**：拦截 `FS_StartOverlay`，读取 Overlay ID 并调用 `LibRecomp.ARM9.Recomp.LoadOverlayById(ovId)`。
4. **DS-Protect 透传（若存在）**：若目标游戏在 `ov0` 等位置含有运行时自解密防拷入口（特征：将函数指针放在 `r0`、参数放在 `r1`，解密区返回 `callback(arg)`），在加载对应 Overlay 时通过 `RegisterOverlayFunc` 注册透传桩。

### 第 5 步：纯文本遥测排障循环（核心方法论）
不要靠猜，也不要依赖截图，使用 `--seconds 30` 无头遥测跑通前 30 秒：
1. **看 `NotImplementedException` / `No recompiled function at 0x...`**：
   - 落在 ARM9/ARM7 主体 → 检查 `.xmap` 是否拆碎函数或漏掉叶子函数。
   - 落在 Overlay 地址区间 → 检查对应 `ov{id}` 是否解压分析并加载。
2. **看硬件异常**：
   - 未映射 VRAM 越界访问（如超出 Bank 容量边界）→ 在 `VRAM` / `ARM9/Memory.cs` 按真实硬件语义做“读返回 0、写忽略”。
   - 3D 几何引擎未支持命令（如 `0x30..0x33` 光照/材质命令）→ 在 `GeometryEngine.cs` 补齐参数消费长度。
   - 未映射 ARM7 I/O（如 DSi 扩展寄存器 `0x04004xxx`）→ 读返回 0、写静默。
3. **判别是否真正出图（验收标准）**：
   - `OVLOAD` 成功触发且无报错；
   - `dispA` / `dispB` 切换到有效显示模式；
   - `brightA` / `brightB` 从 `0x4010` / `0x8010` 淡入归 `0x0000`；
   - `vramNZ`、`palNZ`、`oamNZ` 持续增长至非零高值（MM3 标题画面：`vramNZ=166949`、`palNZ=905`、`oamNZ=678`）。

### 第 6 步：交互体验收尾（Windows 宿主机注意事项）
1. **音频**：必须订阅 `NTRModern.Sound.SamplesReady` 并接入非阻塞音频后端（如 `winmm.dll` 多缓冲环形队列，`32768 Hz` 立体声 16-bit PCM）。
2. **中文输入法兼容**：Win32 游戏窗口创建后必须调用 `ImmAssociateContext(hwnd, 0)`，否则中文输入法开启时字母键会被截获为 `VK_PROCESSKEY (0xE5)` 导致按键无效；配合前景窗口焦点检测与 `GetAsyncKeyState` 轮询可彻底避免粘键与丢键。

---

## 4. 仓库交付规范（版权合规）

对外开源仓库应严格遵守：
- **绝不提交**：`.nds` ROM、`.firmware` 固件/BIOS、`.sav` 存档、游戏提取素材、预编译 `.exe/.dll` 以及由 ROM 重编译出的 `ARM9/*.cs` / `ARM7/*.cs`。
- **只提交**：干净运行库（`runtime/`）、重编译工具与预处理工具（`tools/`）、地址符号映射与配置（`recomp/`）、宿主机工程（`src/`）与一键本地构建脚本（`build.ps1` / `build.bat`）。
