# tools/ —— 联机与逆向辅助工具

> 本 README 只覆盖**联机与逆向辅助**这几个工具（`wanpeer` / `fifotap` / `callgraph` / `soak-wan.ps1`）。
> `tools/` 下还有 ROM 处理与反编译相关的既有工具（`RomPrep` / `NDSRecomp` / `desmume` / `ghidra` /
> `analysis` / `reports` / `MergeRom`），不在本文范围内。

这些工具都是独立的 .NET 10 控制台项目（`dotnet run --project <目录> -c Release -- <参数>`），
不参与 APK 构建。它们的作用是**在没有第二台设备、甚至不碰游戏的情况下**验证链路与协议。

## wanpeer —— PC 端对端测试器

```powershell
# 当房主（等待安卓/另一台 PC 连进来）
dotnet run --project tools/wanpeer -c Release -- host 7777 ROOM

# 当客机
dotnet run --project tools/wanpeer -c Release -- guest 192.168.1.6 7777 ROOM

# 突发压测：连上后一次性灌 2000 个带序号 word，统计丢包/乱序/RTT 分位/抖动
dotnet run --project tools/wanpeer -c Release -- host 7777 ROOM --burst 2000

# 弱网：丢弃 25% 的发出包（验证重传仍按序送齐）
dotnet run --project tools/wanpeer -c Release -- host 7777 ROOM --burst 2000 --loss 25

# 聊天 / 发文件（对方是安卓时就对应 app 里的聊天与共享存档）
dotnet run --project tools/wanpeer -c Release -- host 7777 ROOM --chat "hello"
dotnet run --project tools/wanpeer -c Release -- host 7777 ROOM --send-file C:\path\mm3.sav
```

收到的文件会写到 `%TEMP%\wanpeer_received_*.bin` 并打印字节数与 FNV 校验和。

## fifotap —— 无线 FIFO 抓包分析 / 回放

```powershell
# 分析安卓 --es fifotap 导出的 CSV：方向分布、唯一 word、间隔直方图、突发、周期性
dotnet run --project tools/fifotap -c Release -- C:\path\mm3_fifotap.csv
dotnet run --project tools/fifotap -c Release -- C:\path\mm3_fifotap.csv --json out.json

# 把抓包按原始节拍通过真实 UDP 链路回放给 wanpeer，校验顺序与数量
dotnet run --project tools/fifotap -c Release -- replay C:\path\mm3_fifotap.csv 192.168.1.6 7777 ROOM --direction 2
```

## callgraph —— 重编译代码静态调用图

```powershell
# 谁调用了这个函数（向上追溯到入口）
dotnet run --project tools/callgraph -c Release -- up FUN_02006050 4

# 它调用了谁
dotnet run --project tools/callgraph -c Release -- down FUN_02008478 3

# 调用者最少的顶层函数（找菜单/状态机入口）
dotnet run --project tools/callgraph -c Release -- roots 0
```

解析 `build/recompiled/ARM9/funcs_*.cs`，按"函数定义 → 内部的 `FUN_xxx(ctx)` 调用"建边。

## soak-wan.ps1 —— 稳定性压测

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\soak-wan.ps1 -Minutes 6
```

循环"发聊天 + 发存档 + 每 3 轮杀掉对端再重启"，逐轮记录 `packets/hello/state/rtt` 与进程 `VmRSS`。

> 注意：脚本必须存成 **UTF-8 with BOM**（PS 5.1 会把无 BOM 的中文注释读成乱码），
> 且不能用 `$pid`（PowerShell 只读自动变量）。


## capture-wan.ps1 —— 一键抓 dswan 的协议级日志

```powershell
# 房主（另开一个窗口跑 -Join <房间码> 当客机）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\capture-wan.ps1 -Seconds 180 -AsHost

# 客机
powershell -NoProfile -ExecutionPolicy Bypass -File tools\capture-wan.ps1 -Seconds 120 -Join ABC123
```

脚本会：起本地 ds-wan 服务器（Node，8899/8898）→ 起桌面版（headless）→ 抽取
`WM_CMD / MP_TX / MP_RX / MP_STAT / [WAN]` 行到 `work\wan-trace-<时间>.log` → 打印 WM api 号直方图。

**用途**：`dswan.dll` 自带协议级日志（见 `docs/WAN_CROSS_PLATFORM_PLAN.md` §25），
只要游戏进入无线流程，它就会逐条打印 WM 命令的 api 号与四个参数、以及每个 MP 端口的收发帧。
这份轨迹就是 Android 端用 C# 复刻 WM 桥接的对照数据。

> 踩坑记录：`-Host` 不能作参数名（PowerShell 只读自动变量 `$Host`），所以用 `-AsHost`；
> `$args` 同理不能占用。脚本必须存成 **UTF-8 with BOM**。
## wm-probe.ps1 —— 安卓端一条命令取证

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\wm-probe.ps1 -Seconds 90
```

依次：清 logcat → 装 WM 解码器 → 录 FIFO → **等待期间请进游戏「通信/联机」菜单并创建/搜索房间**
→ 停止录制 → 拉日志 → 输出 api 直方图与"六个待确认项"的 `[有]/[缺]` 判定。

结束会打印 `trace:` 路径；若全部 `[缺]` 且显示"WM 命令: 无"，说明游戏还没进无线流程，重跑即可。
（判定 WMStatus 只认**单例窗口**命中，不看全主存命中——后者大多是常量表巧合。）

## wan-selftest.ps1 —— 联机自检一键回归

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\wan-selftest.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tools\wan-selftest.ps1 -Restart   # 先重启 app 再测
```

触发安卓端的 `--ez wantest`（六条自检），收集结果并给出 `[PASS]/[FAIL]` 汇总。

退出码：**全部通过 = 0 / 有失败 = 1 / 环境问题（无设备、app 未运行）= 2**。

覆盖的六项：

| 子项 | 内容 |
| --- | --- |
| `link` | 传输层回环（200+200 word，RTT） |
| `wm frame` | WM 命令帧编解码（3 帧） |
| `mp frame` | MP 帧编解码 + 逐字节分片往返 |
| `mp bridge` | MP 帧 ↔ word 流（两帧背靠背，端口透传） |
| `wm opcodes` | 16 个 opcode 分类 + 表外兜底 |
| `wm status` | `WMStatus` 8 个偏移读写 + 不重叠 |

实测（本机）：六项全 `[PASS]`，退出码 0；把设备序列号/包名改错时正确返回 2。

## doc-links.ps1 —— 文档一致性检查

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\doc-links.ps1
```

检查三类问题，退出码 **0 = 干净 / 1 = 有问题**：

1. **markdown 相对链接失效**：括号里指向的 .md 文件是否存在；
2. **跨文档引用**：`` `WAN_STATUS.md` §23 `` 这种写法，目标文件里是否真有 `## 23.` 章节；
3. **裸章节号自引用**：本文件内是否有对应章节（同一行里已出现"文件名 + 章节号"的连写会被正确归给那个文件）。

当前状态：35 条链接 + 16 条跨文档引用，**0 问题**。

> 用途：文档改多了容易互相引用错，而**错引比没有文档更误导人**。改完文档跑一次即可。

## healthcheck.ps1 —— 一键体检

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\healthcheck.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tools\healthcheck.ps1 -Build        # 连编译一起查
powershell -NoProfile -ExecutionPolicy Bypass -File tools\healthcheck.ps1 -SkipDevice   # 没有设备时
```

四步，最后给汇总表，退出码 **0 = 全过 / 1 = 有失败**：

| 步骤 | 内容 | 可跳过 |
| --- | --- | --- |
| 1 | 编译（桌面 / 安卓 / wanpeer） | 默认跳过，加 `-Build` |
| 2 | 联机六条自检（走 `wan-selftest.ps1`） | `-SkipDevice` |
| 3 | 文档一致性（走 `doc-links.ps1`） | — |
| 4 | 弱网压测（本机回环，`--burst 600 --loss 15`） | 调 `-StressWords` / `-StressLoss` |

实测：

```
[OK] wan-selftest   PASS=6 FAIL=0 exit=0
[OK] doc-links      链接 35 条、跨文档引用 17 条，问题 0 条
[OK] weaknet stress 600/600 送达，lost=0，outOfOrder=0，rtt p50=19.6ms
全部通过（4 项）
```

## Windows 原生 UI 打包

根目录的 `build_update_dist.ps1` 和 `build.ps1` 都加载 NativeUiBuild.ps1。Test-UiBuildRequired 检查标准目录中的 DLL、金手指导出标记、SDL3 和非 Markdown 输入时间。Invoke-UiBuild 优先用 vswhere 查找带 C++ x64 的 VS 并调用 vcvars64，否则显式选择 Ninja + MinGW。MinGW 产物同步回 src/ui/build/out 和 src/ui/build/_deps/sdl3-build。可在仓库根用 Windows PowerShell 单独验证原生 UI。

```powershell
. .\tools\NativeUiBuild.ps1
Invoke-UiBuild (Get-Location).Path
```

## 地图 NPC 编号扫描

在仓库根目录运行 `python tools/export_npc_ranges.py "合并中文版.nds"`。依赖 map_rom.py、Python 标准库及同版本 NativeMapCatalog.json。重新生成 src/host/NativeGame/Resources/NativeNpcRanges.json 后重建宿主。脚本遍历 xls/npc 消息包、SubMap 的 COP 及 World 分区，保留原版表外角色号。候选段须通过运行时校验，见[服务说明](../src/host/NativeGame/Service/README.Npc.md)。

## 地图和 NPC 目录

map_rom.py 共享解析合并中文版 ROM 的 NitroFS、PAK 名称树和 COP 对象。export_map_catalog.py 导出地图。index_npc_dialogue.mjs 建立脚本索引，export_npc_catalog.py 将地图配置、NPCT 和 NUT 关联。check_npc_catalog.py 校验目录，支持附加本地即时槽文件核对。运行顺序见[浏览器文档](../src/host/NativeGame/Service/README.Npc.md)。
## 六职业动作表
在仓库根目录执行 python tools/export_subjob_motions.py dist/data/mm3.nds。依赖 ndspy 与 export_pak_members.py，仅适用合并中文版。输出 MotionData.cs、Skills.csv、Motions.csv、Missing.csv 到 src/host/Experimental/SoldierTrial。候选画面修改位置与验证方法见[功能说明](../src/host/Experimental/SoldierTrial/README.md)。

执行 dotnet run --project tools/Experimental.Tests -c Release，在临时目录验证副职业三档迁移、关闭后重存、格式导入、完整包校验和原版升级消息替换。无需玩家存档。
