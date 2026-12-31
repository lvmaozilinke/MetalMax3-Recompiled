# RmlUi 战斗指令

武器预览的纯黑外框在四角保留 0.10em 线宽，draw_list 添加的 .frame-h 和 .frame-v 将直边向外加厚到 0.15em。

攻击按钮上方的单行武器预览独立使用 #battle-list.weapon-preview，黑色外框、浅色内线和灰褐色斜边由 theme.rcss 控制。draw_list 在展开列表时移除该类。预览图标中心在 9.5%，名称从 19% 开始，有限弹药用 .limited 缩短名称区，无限弹药用 .unlimited 放大并内收。测试切换人用枪、有限弹药战车武器及展开列表。

主栏使用五个独立圆角按钮。theme.rcss 中每个 .cell 宽 19%，#cmd0 至 #cmd4 在各自的 20% 槽位内右移 0.5%，按钮间露出 1% 的深色底板。.cell .band 控制上沿高光，.cell.selected 控制选中时的浅色边框和底色。调整时检查五个按钮的图标、文字居中和手指位置，列表标题仍用独立的 .band 样式。

橙色三角 #tip 只在攻击（cursor=0）显示。人物乘降（cursor=1）使用原版逻辑。只有波奇（cursor=4）使用 draw_ride_picker。开启扩展战斗指令后逐格移动检查三角显隐，并确认人物乘降不再打开列表。

选狗行在 draw_ride_picker 中复用 .choice 居中，左右各预留 8% 的空间。车辆行仍按头像宽度左对齐车名。

「其他 → 波奇」由宿主 BattleDogMenu 提供两层文本，cursor=4、selected>=0、other=-1 时走 draw_ride_picker。与“其他”右对齐，选狗只显示名字，选车按行显示包裹头像和存档车名，无标题、车号前缀和人数。行高与面板宽度在 battle_command.cpp，图标与高亮在 theme.rcss。开启多人乘车、允许狗上车和扩展战斗指令后测试 A 确认、B 逐层返回和空列表。当前仅支持一条狗。改动组件或图标后需重建 UI。

实验性插件 → 生活质量更新 → 扩展战斗指令。panel.rml 定义五格主栏、武器预览、列表、页码和其他弹窗。battle_command.cpp 在 mm3_ui_battle_commands 中按上屏像素放置各面板。CMakeLists.txt 将 panel.rml 和 theme.rcss 嵌入 mm3_ui.dll。发布前重建 UI DLL。

## 样式注释

[panel.rml](panel.rml) 的中文注释标出五个按钮、动态列表、弹窗和光标。调色、改间距或动画时，在 [theme.rcss](theme.rcss) 搜索“选中的按钮”“数量区”“摆幅”等关键词，可找到对应规则及需要同步调整的属性。

## 热刷新主题

1. 双击 [debug-battle-command.cmd](debug-battle-command.cmd) 启动 dist/mm3.exe，在实验性插件中打开扩展战斗指令，进入战斗或读取即时存档 1。脚本透传游戏命令行参数。
2. 编辑同目录 [theme.rcss](theme.rcss) 并保存。脚本用 MM3_BATTLE_COMMAND_THEME 指向完整源码主题。菜单显示时每 500 毫秒检查修改时间，光标不动也生效。外部文件移走后恢复内置主题。
3. 试改 .cell.selected 的 background-color 检查选中背景。#cmd0 到 #cmd4 控制各格横向位置，.band 控制亮带，#other 与 #battle-list 控制弹窗和列表，.head 控制标题，#tip 控制三角颜色，hand-nod 控制斜指动画。

正常启动时，若存在 dist/data/battle-command-theme.rcss，则把它作为增量样式叠加在内置主题上。脚本只影响新启动的进程。样式使用 RmlUi RCSS 语法；结构、图标路径、C++ 动态计算的像素位置和行高等仍需修改 panel.rml 或 battle_command.cpp 并重新编译。运行时资源刷新不改动存档、指令选择和翻页状态。

[battle_command.cpp](battle_command.cpp) 的中文注释说明动态属性。调整手指速度看 animate_hand，调整图标尺寸看 theme.rcss 顶部，列表行高与宽度看 draw_list，主栏和其他弹窗定位看 mm3_ui_battle_commands。

## 调整图标大小

用 debug-battle-command.cmd 启动后，打开特技列表，修改 theme.rcss 顶部 .skill-icon 的 height，保存后无需移动光标。width 和 height 是图标框的宽高上限，图片按原比例放入，保留 PNG 自带的透明边距。若调高后看不到变化，检查宽度是否已经限制了缩放。放大后若压到文字，可调整 .label.with-icon 或 .label.weapon 的 left。

| 位置 | 选择器 |
| --- | --- |
| 特技行、标题头像 | .skill-icon、.actor-icon |
| 道具行、顶部分类 | .item-icon、.item-header-icon |
| 攻击预览、武器列表、弹药列表 | .preview-icon、.weapon-icon、.ammo-icon |
| 五格按钮 | #cmd0 .button-icon 到 #cmd4 .button-icon |
| 摩托和步行模式 | .mode.motorcycle、.mode.human，缺图时用 .mode-symbol 对应类的 font-size |
| 横向手指和主栏斜指 | .hand-icon、#hand.diagonal .hand-icon |

列表图标还带有不含扩展名的文件名类。例如只改治疗特技可追加 .skill-icon.skill_heal { height: 95%; }。行高、主栏尺寸和手指锚点仍由 C++ 计算。保留装饰器中的 contain 以避免拉伸。

## 运行流程

宿主 BattleCommandBar 持有主栏焦点、分页及行选择。文档不抢系统焦点，不接受鼠标。cursor 为 0–4，负数或空矩形隐藏，other 为 -1 时隐藏二级菜单。dog 控制波奇显隐。选择“设定”时，宿主 BattleCommandBar 隐藏 RmlUi 主栏并进入原版游戏设定。原有 mm3_ui_battle_settings 导出保留给旧宿主，新宿主不再调用。

rows 是 UTF-8 多行文本，每行用制表符分隔名称、数量和可选图标键，draw_list 转义后写入。selected 为 -1 表示单行武器预览，否则首行是标题和页码，后续最多九行，selected 以首条数据为 0。按上打开武器列表，进入特技或道具检查中文、数量、焦点和最后一行是否避让主栏。列表用中文版目录，图标来自提供的 MetalMax2R/battle_menu 参考包，res/static/icons/ 中的 PNG 由 CMake 自动嵌入。主栏使用 attack、ride、skill、item、other，dlg_cursor 为共用小手。panel.rml 用分层亮带模拟按钮渐变，battle_command.cpp 的 draw_list 定位各行、箭头和页码，图片路径只接受受限图标键。非中文标签、自定义裁剪和极小窗口未全面验证。
特殊炮弹复用列表，首行为战车号、车名与页码。其他 → 保护进入原版战场选人，RmlUi 隐藏主栏与弹窗，B 返回保护项。扩展指令开启时，副职战斗页码只显示在 RmlUi 特技标题栏。

标题第三列取选中类别图标或角色 eye_NN，第四列表示按下的翻页方向。battle_command.cpp 统一使用 res/static/icons/，道具行和标题使用不同图标键。theme.rcss 的 qty 和 colon 控制右对齐数字及独立冒号，battle_command.cpp 的 animate_hand 按 SDL 时钟在缓存命中时继续移动横指，hand-nod 控制主栏斜指动画。列表与预览共用半透明圆角框。存档 1 可检查恢复胶囊标题、不同位数数量对齐、主副职头像和翻页反馈。
双页摩托武器面板的 mode_icon 优先使用程序目录 data/resources/static/icons/mode_motorcycle.png 和 mode_human.png，重启加载。缺图用 Material Symbols。当前页高亮，另一页压暗。hand 按行高的 80% 计算手指宽度。

弹药预览、武器列表与特技次数均使用 theme.rcss 的 ratio 三列布局，左右数字分别右对齐，斜杠固定。draw_list 单独处理标题页码、无限次数和道具数量。用存档 4 比较 47/47 与 4/4 的分隔符位置。
draw_list 对道具与特技按标题加九行统一计算行高，末页仅缩短面板。图标用 RmlUi 的 image 装饰器按 contain 模式等比缩放，包括外部覆盖图片。存档 1 通过道具左右翻页对比 1/3 和 3/3。高清画布尺寸见 ../../static/icons/README.md。

## 战车标题

合并中文版中，BattleLists.VehicleTitle 提供 No.X 和车名。draw_list 只在攻击的武器和特殊炮弹标题行拆分编号，将白色车号叠在车型轮廓上。1、3、9 号为摩托，2 号为赛车，其余为坦克。人用武器页不显示车号。用存档 1 按上查看 3 号摩托。通过 debug-battle-command.cmd 调试 theme.rcss，.vehicle-badge 控制整组位置，.vehicle-icon 调整图框，.vehicle-number 调整编号，.label.vehicle-name 调整车名。更换图片后重启游戏。
