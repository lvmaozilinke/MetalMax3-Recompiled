# 原版对话画布观察器

## v4 选帧显示实验

Windows Debug 下在下方原有无窗口步骤中，启动前额外设置以下变量。使用原来的独立预览目录和存档副本，保持 MM3_DIALOG_RENDER_PROBE=1。测试只需运行一次对应存档的命令，不同时设置两组帧号。

~~~powershell
$env:MM3_DIALOG_PREVIEW='1'
$env:MM3_DIALOG_BG_FRAMES='31,34,39,72,86' # 存档 3
# 存档 8 改用 '70,72,110,138' 及下文的向上按键脚本
~~~

[Preview.cs](Preview.cs) 仅在校验实测 F/G 布局、单一历史版本、原版 WIN0、零卷轴、地图和传输源后操作独立视频副本。Vulkan 用 Even 双屏 3 倍分辨率分别渲染原版和清除 BG2 字形候选半字节的副本。选帧目录中 original、hidden 分别为两次输出，marked 标出发生变化的 RGB。核对实际变化的原分辨率坐标集合与目标完全相同后，才使用微软雅黑和原版坐标生成 hd 预览。该输出只作视觉实验，未接 RmlUi。若系统未安装字体或标签未知，使用原版格子。量化指标 outside 针对隐藏前后，不针对新字体的笔画范围。通过快照前的绘字回调取得主绘制标签，DMA 提交时冻结字典，局部清理当前会清整张字典。坐标覆盖率不能证明文字语义或分页正确。

模块依赖 Windows 6.1+ 的 System.Drawing、现有 NDSRenderer 和 Vulkan。新建 FrameRenderer 会同步全局 GX 录制状态，预览会恢复进入前的设置。不要用此路径测 FPS。没有设置预览变量时沿用 v3 的数据导出。实验失败查看 DRAW-PROBE 的 preview skip、snapshot failed、outside、uncovered 和 fallback。

版本 3 新增 [BgCapture.cs](BgCapture.cs)。需另设 MM3_DIALOG_BG_FRAMES 为逗号分隔的宿主帧号，最多取前 40 项。未设置时不采集 BG。输出在预览目录 bg-probe/进程号，含画面资源，勿提交。按最后一个所选帧停止采集。通过反射读取当前 NTRModern 的内部字段，依赖本版字段名和布局。逐字缓冲复制、比较和写盘会影响性能。离线复查命令、支持条件、测试以及页表异常见 [第三阶段报告](../../../../docs/research/dialog-display/VRAM-BG.md)。

[Probe.cs](Probe.cs) 只在 Debug 编译。入口为 [Program.cs](../../Program.cs) 的 experiments.Install 之后、Game.Start 之前。仅无窗口模式、RmiWindowed 关闭、RomVersions.ChineseMerged 和 MM3_DIALOG_RENDER_PROBE=1 同时满足才安装。不开启时不装钩子。不要将测试目录覆盖到 dist。

## 复测

仓库根目录，已有 Debug 构建依赖和本地 ROM 时运行。用独立预览目录。预览中的日志只保留最新五份，重要证据应另存。请在独立 PowerShell 进程内执行，避免调试变量影响后续运行。

~~~powershell
$env:DOTNET_ROOT='D:/dotnet'
$env:PATH='D:/dotnet;'+$env:PATH
D:/dotnet/dotnet.exe build src/host/mm3.csproj -c Debug --no-restore --no-dependencies -p:PublishReadyToRun=false
if ($LASTEXITCODE -ne 0) { throw '构建失败' }
$p='build/dialog-render-preview'
New-Item -ItemType Directory -Force "$p/data/saves" | Out-Null
Copy-Item src/host/bin/Debug/net10.0/*.dll,src/host/bin/Debug/net10.0/mm3.*json $p
Copy-Item dist/data/mm3.nds,dist/data/saves/slots/slot[358].mm3state "$p/data"
Copy-Item dist/data/saves/mm3.sav,dist/data/saves/mm3.ds.firmware "$p/data/saves"
'gameplay.rmi_windowed = false' | Set-Content "$p/data/settings.ini"
Set-Location $p
$env:MM3_NO_DIALOG='1'
$env:MM3_DIALOG_RENDER_PROBE='1'
$env:MM3_AUTOPRESS='10:18:up,a,a,a,a,wait*20'
$env:MM3_SAVESTATE_PROBE='72'
D:/dotnet/dotnet.exe mm3.dll --seconds 15 --auto-newgame --load-state data/slot3.mm3state
Get-FileHash data/saves/probe.mm3state
~~~

若缺依赖先按仓库构建流程生成 Debug 依赖。检查输出有 restore ok 及 frame=72，避免把上次遗留的快照当成本次结果。对照组将探针变量置 0，其他参数保持一致。存档 8 改用 10:18:+up,+up,+up,a,a,a,a,a,wait*20。存档 5 用 12:38:a,a,a,a,wait*20。时间限制按本机帧率调整。自动按键只用于测试存档副本。

## 数据解释和修改位置

在预览 log 查 DRAW-PROBE。f 为宿主已提交帧计数，lr 为 Thumb 返回地址，args 依次为 R0–R3。W 和 S 来自当前公共槽，真正绘制目标看 c、buf 和 vt。画布以 8×8 瓦片计。颜色和 XY 为原版实参，图层和屏幕坐标尚需换算。字码是十六进制，text 仅为 NativeGlyphMap 辅助标签。日志可能含玩家取名和对白，留在本地。观察有耗时，不能用于比较 FPS。

- Install 串接 RecompiledFuncs.ARM9.Funcs.Patches，原委托照常执行。Ready 排除正在展开和恢复的入口，可能漏记，不能宣称逐帧完整。达到 20,000 个入口或读取异常后停止采集。当前设计用于单次启动单存档，不支持热切换。
- Describe 在 0201BAF4 读取画布。普通路径用 0205BAA8 入口 R2 的线程局部副本。剧情 LR 0205D40F、0205D42B 用 [SP+4C] 指针。另一条路径 LR 020255B9、020255D5 由 02025576 已推进的 [R5+28] 回退两字节。各对的前者为偏移绘制，后者为主绘制。未知返回地址不猜字码。整面填充和矩形填充分别观察 0201BD5C、0201BDF0。地址只适用于本次中文版。
- CompareTransfer 在 02004DA4 返回后只读核对 02196040 起连续 0x6000 字节，按 PeekVramPage 边界逐页比较。firstDiff 为 -1 时全部一致，-2 表示页不可读，非负值为首个不同的字节偏移。不能由一致性直接推断最终屏幕像素归属。只读依赖包括 LibRecomp、NTRModern、GameLogger 和 NativeGlyphMap。

实测数据、限制和下一步见 [交接记录](../../../../docs/research/dialog-display/HANDOFF.md)。
