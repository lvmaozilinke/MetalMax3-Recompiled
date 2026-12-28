# 项目工具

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
