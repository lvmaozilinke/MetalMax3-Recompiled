# NDSRecomp + NDSModernRuntime：可复用的经验（MM3 实战）

这份笔记只记录**换游戏也能用**的部分；MM3 特有的调试过程在 `PC_REPORT.md`。

## 1. 压缩的 ARM9 镜像

很多 NDS 游戏的 ARM9 区是压缩的：头部声明的大小只是"存储大小"，镜像前 `0x4037` 字节是明文
CRTO/MMU 引导桩，其后是**反向 LZ77** 块，运行时在原地展开。

- 判断：读头部 `0x30` 处的 `(rom_offset, entry, base, size)`，若 `size` 明显小于实际代码量，且
  桩之后紧跟着压缩块，就是这种情况。
- 展开点的线索：引导桩里会读一个 `dest` 值（MM3 在 `image+0xB9C`），其后 8 字节是
  `(压缩长度, 剩余解码长度)`。
- 必须在喂给 NDSRecomp **之前**展开，并让 `Cartridge.Data` 返回展开后的数组；否则工具会用
  `SDK_STATIC_SIZE` 去比较一个"压缩后的大小"，直接拒绝定位 `.main`。
- 展开后 ARM7 引导代码、各 overlay 的 ROM 偏移都要整体后移。

## 2. 符号（xMAP）从哪里来

NDSRecomp 依赖 xMAP/ELF 的符号。没有反编译工程时，可以自己生成：

1. **模块参数表**（NitroSDK static module params）：魔数 `0xDEC00621 0x2106C0DE`（ARM9）/
   `0xDEC08133 0x3381C0DE`（ARM7），其前 0x1C 字节是
   `[AUTOLOAD_LIST, AUTOLOAD_LIST_END, AUTOLOAD_START, BSS_START, BSS_END]`。
   用它声明 `.main` / `.ITCM` / `.DTCM`（ARM9）与各 autoload 段（ARM7）。
2. **可达性闭包**：以入口点、ITCM 基址、代码区里所有"指向代码的字"（bit0 = Thumb）为种子，
   按 CFG 递归下降；`BL` 保持模式、`BLX` 翻转模式，指针的 bit0 作为模式线索。
3. **冲突处理**：落在别的函数体内的候选，除非被显式调用，否则视为分支目标而不是新函数。
4. **函数尺寸**：取 CFG 能到达的最后一条指令；含跳表分发的函数要延长到下一个函数。

## 3. ARM 代码里最容易出错的三处

- **ARM/Thumb 误判**：一旦把一个 ARM 函数标成 Thumb，解码会从中间开始，产生"像指令的垃圾"，
  典型表现是突然 `b` 到一个无关地址。修法：在 fixups 里显式 `mode: "arm"`。
- **函数被切开**：如果某个函数的"尾声标签"同时是分支目标，别把它切成独立函数——它的
  `pop {r3}; bx r3` 依赖父函数的栈帧。
- **跳板（veneer）**：`bx pc; ldr pc,[pc,#-4]` 是 8 字节的跳板，字面量里是真实目标。
  下游运行时如果把它当"间接跳转"，尾跳会丢掉调用方的返回地址。

## 4. 符号表缺函数时的批量补法

运行时报 `jumped to 0x... which is not a recompiled function` 时，不要一个一个补。批量扫描：

1. 解析现有 xMAP 得到所有符号区间；
2. 遍历每个 autoload 模块的字节，取所有 4 字节值，筛出"指向模块代码区且不在任何符号内"的；
3. 再看候选开头是不是 `push`/`stmdb` 之类的函数序言，是的话加进 `extra_funcs`（带模式）；
4. 重新生成 xMAP → 重跑 NDSRecomp。个别候选会被工具拒绝（跳表无法识别），按报错剔除即可。

在 MM3 上这一步一次补进约 210 个函数，把"每次运行只报一个地址"变成"一次补一批"。

## 5. 运行时侧的注意点

- `NDSModernRuntime` **不处理 autoload**：模块拷贝是游戏自己的引导桩做的，别去替它做。
- 它用一个**单槽**表示"正在展开的返回地址"（`Functions._unwindTarget`）。遇到
  "间接调用 + 尾跳"混用的代码时，这个槽会丢信息；MM3 的 ARM7 就卡在这里（见 `PC_REPORT.md` §17）。
- 调试手段很值钱：给 `IndirectJump`（压栈）和 `TryResumeAt`（认领）各加一行日志，就能看出
  "有压入但无人认领"这类问题；再给 ARM7 内存写加监视（带 PC），能直接指认是哪个函数写的。

## 6. 构建/运行备忘

```bash
# 生成 xMAP（含 fixups）
python mkxmap3.py --cpu arm7 --fixups xmap/fixups_arm7.json

# 重编译
dotnet src/NDSRecomp/bin/Release/net10.0/NDSRecomp.dll "<abs>/arm7.toml"

# PC 工程
dotnet build pc.csproj -c Release
./bin/Release/net10.0/mm3.exe --seconds 10
```

注意：`dotnet build` 有时不会因引用项目变化而重新链接，改过运行时后要么 `--no-incremental`，
要么先单独构建被引用的 csproj，再构建主工程——否则你测的是旧 exe（这个坑实际踩过）。
