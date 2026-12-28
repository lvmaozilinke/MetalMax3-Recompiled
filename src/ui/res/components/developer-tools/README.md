# 开发者工具 RmlUi 组件

单机合并中文版用 --dev-tools 启动，地图自由行动时按 F8。玩家默认启动不显示。使用说明和命令列表见[宿主 README](../../../../host/Experimental/DeveloperTools/README.md)。

- panel.rml 是 Modal 的正文片段。左侧 .tab 顺序对应 page0 至 page13。每页第一个 .op 自动执行，必须设为只读。每个 .op 的 data-op 是内部命令，data-label 用于二次确认。input 按文档先后顺序传参，不支持竖线。
- theme.rcss 控制窗口、侧栏、输入框、操作按钮、警告与滚动结果区，dp 随界面缩放。该样式表只附加到此文档。
- developer_tools.cpp 使用 ScopedEventListener 封装的 listen、Modal 导航与 SDL 文本输入。按页和请求编号过滤过期结果。宿主只通过 mm3_dev_poll / mm3_dev_reply 交换 UTF-8 文本，结果经 escape_lines 转义。写操作须在七秒内重复相同参数。
- src/ui/src/ui.cpp 判断 F8，游戏必须已启动且前台没有其他文档。绑定冲突时先检查系统菜单与金手指快捷键。普通启动不会调用 mm3_dev_poll，也不会创建文档。
- 资源由 src/ui/CMakeLists.txt 嵌入 mm3_ui.dll。编辑后重编 mm3_ui，配套更新宿主 mm3.dll。当前构建目录为 src/ui/build-mingw-ninja，使用 cmake --build src/ui/build-mingw-ninja --target mm3_ui -j 6。布局检查可看控件实际尺寸；游戏底层截帧通常没有原生 UI。

输入框按 border-box 计算，38dp 高，22dp 行高，上下各 6dp 内边距。结果区接收 @rows 首行标记，后续每行用制表符分隔命令、名称、按钮和各输入值。markup 转义文本，结果区代理点击 .save，重新构建时无需保留旧元素。背包、添加物品和特技共用 .line 样式。

## 通用选择器

在 panel.rml 用 .pick 和 data-kind 指定目录。F8 模态窗口内切换 .deck 和 #picker，#query 接受名称或编号，#results 显示每页 30 条。返回时保留原来的输入。开发工具的 picker、lookup、choose 管理目标字段与返回，行命令由 CatalogPicker.cs 生成。选择技能时用命令标识找回原行。战车行携带 vehicle|车号，提交 addcar 时再次检查该车。新增只读命令还需更新 send 的只读表。sleep 确认提交后关闭面板让出画面。

page12 是战车工坊。fleet 返回车辆行，inspectcar 回填车号。parts 使用该车的 ID，返回时刷新装备。models 打开全图鉴。fit 的输入框为目标装备槽，unfit 绑定原槽与物品 ID，写入需二次确认。宿主命令在 Workshop.cs、CatalogPicker.cs、DeveloperTools.cs。

回归时检查小窗口滚动、鼠标输入、超时取消、切换页签、退出后方向键恢复，以及未带 --dev-tools 时 F8 不生成开发窗口。

page12 新增 tuning、shells、parked 三个只读请求。tune、dual、shell 行命令绑定当前车号，沿用二次确认，车号改变时重新查询。tune 行按星级、防御、攻击、弹仓排列，引擎末两列由破折号占位，不提交。命令在宿主 DeveloperTools.cs 分发，Workshop.cs 生成数据行。停放查询不依赖已选车辆。

page12 的 routes 读取底盘路线，upgrade|车号|原底盘|目标底盘 行需二次确认，并检查输入车号是否变化。Workshop.cs 中 RoutesPage 控制孔位预览，服务层再次核对直接后继。

改造与星级页的店铺信息由 Workshop.cs 作为只读 head 行下发，显示有效档位和基费。原有重算按钮仍为免费调试。

page13 是 NPC 浏览器。npchere、npcall 提交输入框关键词，npcinfo、npcpage 在行命令后追加当前查询。详情返回保留范围与页码。单机 --dev-tools 启动，F8 向下滚动左栏。中文搜索及现场核对见[宿主说明](../../../../host/Experimental/DeveloperTools/README.md)。

page13 当前地图第一页由宿主 NpcBrowser.cs 下发 npcspawn 方向输入或 npcdrop 回收行，单机存档 8 可试。两个命令都追加查询词，不能加入只读列表。page13 的控制行沿用 7 秒二次确认，developer_tools.cpp 将行参数和查询词传给宿主。npcmove 和 actormove 的三个输入支持负号和 8 位字符，宽度在 theme.rcss 的 input.xyz 调整。npcwear 将同图贴图编号放入命令。修改后重编嵌入资源。

按键设置中的「开发者工具」支持键盘和手柄，默认 F8，仍需 --dev-tools。与即时读档共用 F8 时开发模式优先打开工具。改成 F9 后 F8 可恢复读档。普通启动不占用读档键。配置位于 settings.ini 的 controls.scancode.developertools 和 controls.pad.developertools。 页面第 13 组显示宿主提供的自定义 ID、名字与创建、回收操作。关闭面板后按 A 进入共用 game-dialog。

page14 自定义 NPC 对应 CustomNpcs.cs。actors、actor 只读，actorpreview 提交后退出面板进入无奖励预览，其他操作要求二次确认。修改 panel.rml 或 developer_tools.cpp 后重编嵌入资源。

page15 音效测试对应 SoundTest.cs。seinfo 为页面首个只读命令，只显示有效数量与当前试听状态，不会播放；se 播放输入框中的代码并自动停止上一个试听音效；sestop 立即停止当前试听音效。三个命令均为只读单次点击，输入框原样传给宿主，支持十进制或 0x 十六进制。宿主校验 0–580 并调用原版 SE，异常只显示结果。
