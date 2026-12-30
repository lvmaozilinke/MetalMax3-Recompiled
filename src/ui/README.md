# 原生设置窗口

合并中文版单机调试见[开发者工具](../host/Experimental/DeveloperTools/README.md)。默认关闭，用 --window --autostart --dev-tools 启动，在地图自由行动时按 F8。仅另加 --inspect-npc 才写最近交谈NPC.txt。

实际 NPC 高清正文框的位置、字体、颜色统一维护在 [hd-dialog](res/components/hd-dialog/README.md)。它由宿主和 Vulkan 使用，样式不随发布复制到 data/components/hd-dialog（需自定义时手动放置 theme.rcss，缺失则回退到 F1 菜单设置），也不经过 CMake 嵌入。旧 game-dialog 和扩展情报是独立的 RmlUi 文档。

[扩展情报窗口](res/components/hunter-intel/README.md)由游戏内 Ctrl+I 打开。高清文字设置页不再提供预览按钮。RML 与 RCSS 随 DLL 嵌入，支持在可执行文件旁 data/components/hunter-intel/ 中分别覆盖，重开窗口刷新。只展示自定义情报，未接管游戏选项。

CMakeLists.txt 构建 SDL3、FreeType、RmlUi 和 mm3_ui.dll。src/mm3_ui_api.cpp 负责与宿主交互，src/mm3_ui_api.h 的 Mm3UiSettings 与宿主 UiBridge.cs 字段布局必须一致。src/settings_window.cpp 构建设置页，settings_window.hpp 保存启动值以判断重启。资源见 res。

实验性功能中的高清文字渲染使用 hd_dialog_text 开关和末尾三个 int32 字段 hd_dialog_font、hd_dialog_size、hd_dialog_tint。右栏的字体、字号和框色按钮按列表索引保存，经 commit 交给宿主 Settings.cs 持久化，重启生效。索引顺序见[功能说明](../host/Experimental/HdDialogText/README.md)。旧 RMI 接管优先。RmlUi 负责设置，正文和底板仍由 Vulkan 绘制。

本机本轮使用已有 build-mingw-ninja 和 D:/tools/mingw64/bin 的 Ninja，运行 cmake --build src/ui/build-mingw-ninja --target mm3_ui，配套部署 out/mm3_ui.dll、SDL3.dll 和 MinGW 运行库。宿主默认从 src/ui/build/out 复制 UI，需同步产物。使用 MSVC 时按根目录 AGENTS.md 加载 vcvars64 并处理头文件依赖。新旧结构大小不同，避免混用宿主和 UI。

## 开发者工具按键

按键设置中的「开发者工具」支持键盘和手柄，默认 F8，仍需 --dev-tools。与即时读档共用 F8 时开发模式优先打开工具。改成 F9 后 F8 可恢复读档。普通启动不占用读档键。配置位于 settings.ini 的 controls.scancode.developertools 和 controls.pad.developertools。 原生 mm3_ui_api.h、input_defs.hpp 及宿主 UiBridge.cs、Settings.cs 同步新增末尾槽位 20，总数 21。两个按键页面由 controls_window.cpp、settings_window.cpp 生成，ui.cpp 处理事件，Program.PollSlot 避免同键读档。设置结构布局改变，必须配套部署 mm3.dll 和 mm3_ui.dll。

## 实验性功能中的战斗加速

settings_window.cpp 的 build_experimental_tab 中，「战斗加速」并入「战斗优化」详情页的首个分组，分别设置行动间隔、战斗动画和战报速度。battle_action_gap 的 1 至 4 表示原版、短、更短、最短，控制相邻队员普攻起手和命中特效收尾的交接。battle_animation_speed 只有原速和 2×，作用于战斗行动阶段。战报速度可选原速、2 至 4 倍、半速。commit 后即时保存，联机禁用。详见 [战斗节奏实验](../host/Experimental/BattleTempo/README.md)。

mm3_ui_api.h 的 Mm3UiSettings 末尾三个 int32_t 与 UiBridge.cs 保持一致，偏移 656、660、664，总大小 668 字节。修改后重编所有 UI 对象，并成对部署 mm3_ui.dll 和 mm3.dll。用 tools/Experimental.Tests 核对布局和设置往返。

### 战斗结算开关

settings_window.cpp 的实验性功能页使用 battle_settlement，与 mm3_ui_api.h、宿主 UiBridge.cs 末尾的 32 位字段成对更新。运行入口和测试见 [战斗结算优化](../host/Experimental/BattleSettlement/README.md)。

### 生活质量更新与血条显示

实验性功能页的「生活质量更新」详情页集中放置废铁分装（scrap_transfer）、遇敌率优化（encounter_rate_opt）、战车菜单 Y 切换（tank_menu_y_switch）、战斗结算优化（battle_settlement）、优化售出界面（stamp_shop_sell_ui）及售出 Debug 日志模式（stamp_shop_sell_ui_debug）等开关；开关本体放在右栏，用 SelectButton 按 A 切换，避免左栏误触，重启生效项仍由 snapshot_restart_settings / hide 的 needsRestart 判定。「血条显示」详情页集中放置敌人血量显示范围（enemy_hp_scope）与显示方式（enemy_hp_style）两组选项，设置键与宿主实现不变。

## 副职业与存档

settings_window.cpp 在实验性功能页通过副职业二级面板设置 subjobs 和 subjob_dedup（职业排重，默认关闭），变更后关闭设置时提示重启。mm3_ui_api.h 与 UiBridge.cs 末尾两个 int32 偏移 672、676，总长 680 字节。宿主与 UI 必须配套编译。menu_bar.cpp 的导入和导出由 Program.cs 处理 .mm3save 和 .sav。操作及测试见[副职业说明](../host/Experimental/SoldierTrial/README.md)。

[副职管理组件](res/components/subjob/README.md) 的 panel.rml 和 theme.rcss 由 CMake 嵌入，subjob.cpp 导出 mm3_ui_subjob。它使用原版角色栏，独立于模态窗口栈。


### 摩托特技（实验性）

settings_window.cpp 在战斗优化中提供开关。mm3_ui_api.h 的末尾字段 battle_bike_skills 对应 UiBridge.cs 的 BattleBikeSkills，结构大小 684 字节。更新时须同步构建宿主和 UI。在单机战斗优化中开启后，用摩托测试挑衅稻草人、速攻、大吼、双重攻击、疯狂投掷和全力打击，并对照步行、普通战车和次数耗尽的情况。完整回合效果仍待实机验证。

[废铁分装面板](res/components/scrap_transfer/README.md) 由宿主传入四位选数和目标提示。scrap_transfer 后追加战斗调试字段，Mm3UiSettings 现为 716 字节，宿主和原生 UI 需配套更新。

## 战斗调试

settings_window.cpp 支持输入固定 HP 0～9999999，并提供四项入场百分比和实时属性开关。mm3_ui_api.h 与宿主 UiBridge.cs 同步追加设置和 10 行遥测，每行六个 uint32，依次为 ID 加一（零表示空行）、HP、最大 HP、攻、防、速。overlay.cpp 在画面左上复用 perf-hud 样式，仅内容变化时更新，与性能显示独立。调试步骤见 [BattleDebug](../host/Experimental/BattleDebug/README.md)。修改头文件后需重新编译所有 UI 对象。

settings_window.cpp 的实验性工具新增「多周目难度设置」，重启生效。调试页的「调试倍率全部覆盖难度」及 HP 百分比输入用于新入场敌人。字段顺序须与 UiBridge.cs 一致。见[难度配置](../host/Experimental/NgDifficulty/README.md)。
战斗调试中攻防速百分比范围为 1～6553500，修改 settings_window.cpp 的 stat_percent 时同步 HostSettings.MaxEnemyStatPct。

## 战斗指令高亮

实验性插件 → 生活质量更新的开关由 settings_window.cpp 绑定 battle_actor_highlight。Mm3UiSettings 与宿主 UiBridge 末尾字段需同步，当前大小 760 字节。每次 vk_draw 前由 mm3_ui_actor_rect 传入交换链像素矩形，host.cpp 在 BeginFrame 后、普通 overlay 和 RmlUi 前绘制四边，宽高为零则跳过。draw_actor_border 读取 app().settings 中的颜色、速度和粗细。settings_window.cpp 的 actorSlider 在拖动时预览，松开时提交；调整 RGB 自动选择第 7 号自定义色。预设顺序必须与 host.cpp 的色表一致。用指令菜单读档并打开设置检查遮挡关系。需配套更新宿主和 UI DLL。

## 扩展战斗指令

生活质量更新中的 battle_commands 开关控制战斗主栏、默认武器预览、武器和主副职业特技、道具、特殊炮弹和保护目标列表。战斗图标与手形光标在公共 res/static/icons/ 目录，由 CMake 嵌入 DLL。组件、资源和调试说明见 [battle-command](res/components/battle-command/README.md)。宿主与 UI DLL 需要配套更新。
扩展战斗指令的外部头像和技能 PNG 通过 host.cpp 优先从程序目录的 data/resources/static/icons 加载，配置与替换方法见宿主 Experimental/BattleCommands/README.md。
按外观命名的防御、保护和特技动作统一放在 res/static/sprites，由宿主 mm3.csproj 嵌入并通过 MMFX 渲染，见该目录 README.md。
