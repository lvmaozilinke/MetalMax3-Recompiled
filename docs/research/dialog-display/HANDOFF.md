# 对话显示接续记录

## 战斗提示补充

[原版脚本消息的自绘等待页](../../../src/host/Features/NpcDialog/README.md)已覆盖遇敌开场 0x65–67 / LR 0x020927F1 和 AT 爱国者禁用提示 0x45 / LR 0x02080D0B。后续重影请同时核对调用点、格式化 flags 和原版等待边界，避免全局清空仍需追加的正文。

## 第三十五阶段，最新接续入口

1. [服务说明与测试记录](../../../src/host/NativeGame/Service/README.Npc.md)和[五图配置](../../../src/host/Experimental/DialogueEvents/extensions/README.md)。合并中文版 --dev-tools 单机。每图自动分配最多 10 人，字符串 ID 全局唯一。#164 旧载体仍兼容。F8 编辑动作传注册表索引，交谈用地图、local 和节点核验。没有修改 NpcDialog。
2. 在仓库根分别运行 python tools/export_npc_ranges.py 和 python tools/export_npc_catalog.py，均传合并中文版 ROM 路径，后者先准备同版脚本索引。两个脚本共用 map_rom.npc_group。MAP_INFO +0 逻辑名称与 +4 资源代码在 24 张子地图上前三位不同。按资源名初筛的 361 张候选和 10 张表外占用已作废。校正后 363 条中 356 张有候选，18 张存在表外 COP 人物。当前明确关闭 0、79、352、353、356、357、359。需保留场景消息表校验。
3. 槽 8 副本验证泣母镇、麦秆、商人营地、艾尔鲁斯及恶徒博物馆共 10 个地图号的创建与交谈，#108 实测 local 879。槽 3 验证载具限制。临时切图、站位测试代码均已移除。测试记录见服务说明。没有逐图或长期压力验证。
4. [dev.npcs v1](../../../src/host/NativeGame/SaveExtensions/README.md) 使用既有即时槽配对文件，保存与重启验证 1 和 10 人。缺少配对时拒绝认领，切图重建。不要根据地址或 local 单独接管。后续优先研究 #0 WORLD_ATT 分区装卸、载具下车时机和剧情地图切换。未改 .sav。

## 第三十四阶段，历史记录

- 合并中文版，单机 --dev-tools → F8 → 自定义 NPC。先看[十人包](../../../src/host/Experimental/DialogueEvents/extensions/README.md)和[服务与结果表](../../../src/host/NativeGame/Service/README.Npc.md)。仅 #164。local 省略时按字符串 ID 分配 45–54。旧 24、2 仅显式支持，共用十人上限。F8 保存会固定编号。未修改 NpcDialog、ROM 或存档格式。
- 槽 8 隔离副本，3、5、10 人各用模拟按键确认首人事件 34001 和阻挡，回收后能通过。临时测试代码调用 Travel 切到 163 再回 164，回收后均余 20 个原生对象，重建后分别为 23、25、30。另在十人同场时用临时 Place 对调站位，保持玩家不动，依次模拟 A、A、B，日志逐一对应 lab.passenger.00 至 .09 和 34001 至 34010。换位只用于验证交谈路由，未证明所有站位均可步行到达。测试代码已移除。
- 原 47 号位置在回图时失效，示例已改用两次都通过检查的位置。若注册数正确但缺人，检查 NPC-EVENT 的 local、spawn 和 F8 落点错误。后续应区分地形、原生人物和队伍占位，验证其他入口与已含扩展节点的即时档。不能把 45 当作全地图通用起点。

## 第三十三阶段，历史记录

[多人数组与进图时序](../../../src/host/Experimental/DialogueEvents/README.md)。npc.json 兼容单对象或数组，按 id 关联 dialogue.json，省略 local 自动选 24、2。#164 仍最多两人。正常切图在 02063BB6 返回后初始化。即时档走安全回调，目标图短暂延后提交画面。槽 8 验证配置反序匹配、保存、事件与切图。开发者工具仍需 --dev-tools。不要直接在 020618B4 后放置，队伍尚未就绪。NpcDialog 未改。

## 第三十二阶段

[多实例配置、编辑和验证](../../../src/host/Experimental/DialogueEvents/README.md)。--dev-tools 槽 8 的 #164 进图自动生成邮差 #24 与向导 #2。F8 自定义 NPC 编辑、回收、保存与无奖励预览。CustomNpcRegistry.cs 加载 data/extensions，CustomNpcInteraction.cs 路由。旧 courier.json 仅作无目录时的兼容。已验证重复 ID、分别交谈、发奖及 164 → 163 → 164 重新创建。只允许已验证两载体，下一步继续验证其他地图的空闲定义与归属。NpcDialog、技能与扩展存档暂不改。

## 第三十一阶段

[自定义 NPC、按键、验证](../../../src/host/Experimental/DialogueEvents/README.md)。用存档 8，默认 F8 → 当前地图创建邮差阿岚。custom.courier.001 仅绑定本次 #164:24，CustomCourier.cs 在 NPCT 查询时核验 R4，复用 game-dialog 和 CommonEvents。#31001 确认后给能量胶囊，#31002 闲聊。当前可重复领取，尚无持久任务标志。配置文件 data/dialogue-events/courier.json。改键槽 20，宿主和 UI 必须配套。下一步先做多实例注册和所有权测试。NpcDialog 未动，技能、存档方案仍暂缓。

## 第三十阶段

[地图落点、动态 NPC 接口及验证](../../../src/host/NativeGame/Service/README.Npc.md)。槽 8 → F8 → NPC 浏览器 → 当前地图 → 默认北侧创建 → 关面板按 A。#164 使用 H01 空闲 #24，已验证真实交谈、翻页、回收、重复创建拦截和出门析构。NativeLandingService 检查支撑面和部分碰撞，NativeNpcLifecycle.cs 管理单个实例。读档放弃所有权。下一步优先做仅限自建实例的事件路由，勿改共享的 #163:24。NpcDialog 未改，技能和存档方案暂缓。

## 第二十九阶段

[现场控制与创建销毁研究](../../../src/host/NativeGame/Service/README.Npc.md)。F8 当前地图标准对象详情已接入 NativeNpcService.Control，支持移动归位、朝向、显隐、TEX 外观和同图靠近。存档 3 验证牵引拦截，8 验证步行落点。未做碰撞检查，未开放生成销毁。优先研究安全落点、队伍轨迹和切图清理，再试已有 NPCT 空闲定义。保留 NpcDialog，技能与存档方案暂缓。

## 第二十八阶段

[地图 NPC 接口、验证与导出](../../../src/host/NativeGame/Service/README.Npc.md)。只读 F8 page13 已接入，未改 NpcDialog。202:1 是 H16.MSG 的 H17_N1，164:11 为署名明奇，164:37 才是存档 8 捕获到的交互回调。八个即时槽 118 次对象记录核对通过，另用 .sav 冷启动核对泣母镇室外。目录覆盖 2805 条非空 NPCT，3123 行含复用和未定位项。模型参数、同号贴图、脚本静态候选及实际交谈分开展示。后续优先核对 T06002、T09 分区、未匹配对象与动态脚本，不按回调前缀猜地图。技能和扩展存档继续暂缓。

## 第二十七阶段（历史）

先读[战车验证](../../战车改造与存读档验证.md)和[战车接口](../../../src/host/NativeGame/Service/README.Vehicle.md)。新增 NativeVehicleShop.cs 的 Shop、Quote 和 AllowsWeight。临时测试钩子已移除，工坊仍免费。21 个槽的原版报价对照一致。存档 3 实战 #904 零星 197、三星 257，#1008 对鬼怪炮 A 实测扣血 91。存档 7 减载副本对照双引擎入战 SP。两轮原版记录中心保存后冷启动，4、5 号车各 598 字节均一致。仅覆盖样本。下一阶段做地图 NPC 浏览器，技能和扩展存档暂停。不要把调试档位 0–20 当作原版上限。

## 第二十六阶段（历史）

底盘升级见[接口和限制](../../../src/host/NativeGame/Service/README.Vehicle.md)。NativeVehicleRoutes.cs 读取本车系直接后继并调用 02086C98，在副本核对普通装备与货物、固定件、载重。F8 → 战车工坊 → 进入 → 底盘路线。开发工具免费，不支持撤销。重要返回值陷阱见接口文档，旧 NativeChassisRestoration 的还原流程未改动，后续可单独复查。

build/shop24/branch26.txt 为本地 RmlUi 临时点击记录，前段为修正返回值前的试跑，按后段复测为准。存档 3 车 5 连升 1322 → 1326 → 1334，货舱 15 → 16 → 17。车 4 满甲升级超载 6.17 t 被拒，车 10 无后继。存档 7 卸甲副本车 4 升至 1305，#951 退回货舱 1。另用混合测试副本给车 5 换上存档 8 的初始底盘并清除后三孔，验证 1313 → 1314 → 1316 开孔，车 4 填满目标货舱后拒绝丢件。未逐条验证 518 条路线。下一步核对改造费用、特殊车兼容、战斗和原版存读档往返。扩展存档与技能仍暂停。

## 第二十五阶段（历史）

存档包设计和技能暂停。未改 NpcDialog。单机 --dev-tools 启动，在自由行动地图按 F8 → 战车工坊。[接口、地址与示例](../../../src/host/NativeGame/Service/README.Vehicle.md)和[工具说明](../../../src/host/Experimental/DeveloperTools/README.md)。服务实现 NativeVehicleTuning.cs，页面 page12，宿主 Workshop.cs。原版 020772E4 模式 1 负责实例重算。双引擎按底盘能力和开孔状态校验。特殊弹药读取从 13 格纠正为 14 格。停放查询为只读。

本地 build/shop24 下用临时 RmlUi 点击脚本测试副本，发布试玩前移除脚本。trial25.txt 中存档 3 查到 7 辆停放车，5 号车 #899 攻击 803→883，弹仓 32→37，保留 7 发。榴弹 0→8，超容量追加拒绝，清空成功。10 号车狂乱弹设 2 后合计 5/32。4 号车已装第二引擎时拒绝关闭。存档 8 无随队车辆，停放 0。存档 7 副本 scenario7 的 stars25.txt 记录 #899 一星改二星并加一档防御，防御 99→109，四星被拒绝，#771 载重 65→68.25 吨，#810 命中 0→2。另用存档 3 派生副本减载，验证 4 号车关槽再开槽、卸下和重新安装 #771（engine25.txt），5 号车第 14 个物理格放 1 发后可读且参与限容。

工具免费，仅普通可拆件，非负改造档 0–20 是工具限制。后续核对各型号店铺上限与费用、负档、特殊车辆、战斗效果和正常存读档往返。XYZ 保留原始值。未验证全部底盘。

## 第二十四阶段（历史）

技能专项暂缓。F8 → 战车工坊选驾驶或牵引车，游戏数据库 → 战车部件查看全部 891 条。入口和限制见[战车接口](../../../src/host/NativeGame/Service/README.Vehicle.md)。目录重新提取，修复标签和 30 条名称。工坊使用原版 020772E4 初始化部件，宿主整条交换、修理、普通补弹与装甲核算。固定件、底盘只读，第二引擎仅已有时替换。旧车载道具添加现在计重。下一步验证特殊车型、改造与战斗效果，之后继续地图 NPC 浏览器。

build/shop24 的 trial24.txt、trial24b.txt、trial24c.txt 为临时窗口自动点击日志。存档 3 车 5 添加和装卸 45mm炮，4 和 10 满载拒绝。存档 7 副本 scenario7 日志 53832，实测主炮回装、机枪、导弹和 C 装置，弱引擎超载拒绝。受损、满舱、引擎测试使用存档 3 派生副本，分别修复损伤 110→0、弹药 1→32、拒绝满舱、替换同型引擎。15832 满舱，55656 引擎，57412 存档 8 无车。测试代码已移除。未实测全部车型、战斗、记忆中心持久化或中文输入法。

[存档包讨论稿](../../../src/host/NativeGame/Plans/SavePackages.md)仅设计。build/shop24/check 调用 Game.ImportSave 和 Game.ExportSave 在隔离目录空闲状态往返 65536 字节一致。未改原版存档入口，未实现包导入、NPC 双写或启动优先级。

## 第二十三阶段

按用户要求暂停技能专项，原有功能保留。接下来优先战车部件目录和原版初始化，再推进地图 NPC 浏览器。新接入的[通用扩展存档](../../../src/host/NativeGame/SaveExtensions/README.md)替代上一阶段按快照摘要共用扩展的写法。Program 在启动模拟线程前按实际加载路径注册和恢复，SaveSlots.SaveState 调用 Commit。移植存档同时带上同名 .extensions.json。保留 .bak，恢复时用 --load-state 指向备份。旧格式首次保存迁移，原版电池档未改。开发模块仅调整序列化接入，未修改技能玩法。

隔离测试 build/save23。旧槽 1、4 为上阶段存档 3、8 的派生副本。日志末尾 58076、56588 依次迁移覆盖测试槽 5；34488 从槽 5 的 .bak 读取并另存 6。38008 使用普通模式 --state-load 5 另存 7，未启用的模块内容保留。独立命令 dotnet run --project tools/SaveExtensionChecks 覆盖相同快照跨槽隔离、迁移、未知模块、拒绝降级、模拟中断和损坏保护。未验证物理掉电或进程内重载。任何新的模拟线程模块需另行处理捕获期间同步。

## 第二十二阶段

入口仍是 build/native-dev-play 下开发快捷方式，单机 --dev-tools 进地图按 F8。[操作说明](../../../src/host/Experimental/DeveloperTools/README.md)和[Service 技术说明](../../../src/host/NativeGame/Service/README.Skills.md)。tools/export_skill_catalog.py 重生成 76 条特技。CatalogPicker.cs + developer_tools.cpp 在同一模态窗口内按名称或 ID 检索，30 条一页。游戏数据库可看特技、物品 1606 条（含占位）、装备、地图 363 条（含地图 0）。战车行绑定车号，背包和车载添加沿用原服务。

原版九格不扩写。第 10–20 格是 SkillReserve.cs 管理的后备，交换后才能进战斗。SaveSlots.SaveState 写 dev-skills-快照SHA256.json，Program 在 Game.Start 之前清空并按快照恢复。普通运行、原版电池存档不载入，迁移时同目录复制。当前没有战斗中翻页，未穷举全部技能资格或效果。下一步先验证职业与被动技能限制、战斗消耗和恢复，再研究战斗菜单分页。避免旧版第 21 阶段的仅会话上限说明误导。

0203C5FC 直接调用会进入随机事件，窗口测试停在对话。NativeInnService 改用普通分支音效 0x3A、恢复及淡出淡入，免费，不调用剧情回调。原收费快速住宿保留。窗口测试日志 build/dialog-pages/row22.txt 和 log 下末尾 58656（存档 3，睡眠后测试槽 1）、6328（第 10 格读回，HP 7825）、45372（存档 8）、29248（第 20 格交换，睡眠后测试槽 4）、55480（去测试代码后读槽 4）。验证中文字符串检索、背包、车 4、装备搜索、泣母镇入口、HP、亮度变化与保存。未实听音效、未手动验证中文输入法和不同尺寸。测试槽仅在 dialog-pages，试玩目录不覆盖存档。旧 NpcDialog 未改。

## 第二十一阶段

开发工具仍用 --dev-tools 和 F8。详见[操作说明](../../../src/host/Experimental/DeveloperTools/README.md)。输入框改 38dp 高，行内按钮由 report 代理。EditorRows.cs 输出纯文本行，保存前复核旧值。添加物品通过 NativeGameActions.AddToBag 和 NativeVehicleService.AddFieldItems 分流。车载只开放普通道具 20–23，写空货格，未验证所有物品的原生使用效果。特技复用 BattleSkillSlots，开发模式在变身补丁之前包装 02076AA4，会话上限不持久化。第十格以后需另做存储、战斗菜单和派发，不要顺延地址。

build/dialog-pages/rowtest.txt 为测试构建临时窗口点击日志。存档 3 恢复饮料 99→7，胶囊 3→4，头盔 1→2，车 4 装入传真系统 656。存档 8 胶囊和头盔 0→1，无车拒绝。两档技能 68、剩余 15、上限 22 读回。实际输入框客户区高度 45.5px，窗口截图未成功。测试后移除自动操作，添加反馈改到状态栏。待测中文输入法、战斗消耗和旅店恢复、任务物品及不同 DPI。

## 第二十阶段

先读[宿主接口与操作](../../../src/host/Experimental/DeveloperTools/README.md)和[组件与构建](../../../src/ui/res/components/developer-tools/README.md)。独立试玩目录 build/native-dev-play 有存档 3 和 8 的快捷方式。合并中文版用 mm3.exe --window --autostart --dev-tools 启动，地图自由行动时 F8。工具默认关闭，单独使用不写最近交谈NPC.txt，需文件另加 --inspect-npc。写入前 7 秒内同参数再点确认，使用副本，保存会持久化。

Program.cs 按 ROM 和参数启用 Pump。RmlUi 的 developer_tools.cpp 通过 mm3_dev_poll / mm3_dev_reply 交换请求与结果，DeveloperTools.cs 经 NativeFieldService.TrySchedule 交给模拟线程，超时 1.5 秒。九页覆盖常用业务，未开放任意 ARM 调用和依赖窗口现场的接口。车辆用 FieldVehicles 取驾驶与牵引记录，快捷登记同步切换。地图仅允许已验证目的地，携车停车需明确选择。原始部件写入不执行完整换装流程。

窗口回归日志在 build/dialog-pages。dev20e.log 存档 3 地图 202，胶囊 22 数量 3→4→3，车 4 还原预检 CargoFull。dev20d.log 金钱 99991967→99991999。dev20f.log 存档 8 地图 164，无车，胶囊 0→1→0。自动点击已移除，重编后 finaldev20.log 与 normal20.log 检查参数开关，build/native-dev-play/devsmoke.log 命中 H17_N1。尚需手测不同窗口尺寸、中文输入、付费还原成功、部件写入、出售和传送组合。未改旧 NpcDialog，未发布。

## 第十九阶段

先读 [NativeGame README](../../../src/host/NativeGame/README.md)、[地图接口](../../../src/host/NativeGame/Service/README.Map.md)、[人物接口](../../../src/host/NativeGame/Service/README.Player.md) 和 [长期计划](../../../src/host/NativeGame/Plans/README.md)。本阶段从合并中文版 ROM 提取 363 条 MAP_INFO，358 条有入口候选，得到 1075 个 0x1002 入口候选和 8570 个对象记录，生成 [NativeMapCatalog.json](../../../src/host/NativeGame/Resources/NativeMapCatalog.json)、[MapEntrances.csv](MapEntrances.csv)、[MapObjects.csv](MapObjects.csv)。导出命令见 tools/export_map_catalog.py。地名有 8 个 LC12 字形人工校字，仍需复核，不把方框猜成最终译名。

NativeMapService 新增 Maps、Find、Current、Nearest、Party、Snapshot、Face、Verified、Request、Travel。NativeFieldService.TrySchedule 负责自由行动时序。已在存档 3 跑 163/1、164/3、1/8、2/2、202/1、164/2 的独立传送探针，均读回目标地图和入口。202/0→163/1→164/3 与 164/2→163/1→164/3 回程成功，队友生成和坐标会在后续自由行动才稳定。携车默认拒绝，原版进室内会清除乘车关系，未开放车辆保留假设。任意 XYZ、朝向持久化、碰撞检查和全部入口实际可达性仍待验证。

NativePlayerService 新增人物属性快照、Stat 写入、六项抗性、异常清除，NativeEquipmentService 维持换装。存档 3 强度页面读到战斗等级 137、驾驶等级 147、伤痕 4、基础男子气概 45、最终男子气概 120。独立副本修改为 112、124、16、30，读回男子气概 105，抗性 10/20/30/40/50/60，队长朝向改为 East，显示与队伍快照吻合。写入仍只改主存，不自动存档。异常位命名、死亡、特殊职业和重读档持久性未完成。

对话试玩副本 settings.ini 已开启 gameplay.rmi_windowed=true，测试目录日志 rml19final.log 加载 2190 条静态对白，猎人菜单仍显示 8 项并完成赠物。此前看到原版外观的原因是测试目录配置仍为 false。普通原版对白与自定义菜单同时安装仍要按入口回归，不能据此宣称所有窗口已统一。game-dialog 模板路径为 src/ui/res/components/game-dialog，NativeNpcChoices 和 NativeNpcDialogue 仍按时序和模式分流。

临时探针已从 NativeFieldService 移除，build/npc-events-play 更新宿主并备份到 build/map-backup-*。未部署 dist。旧 NpcDialog 未修改。

## 第十八阶段

先读 [NativeGame 路线](../../../src/host/NativeGame/README.md) 和 [Service 调用示例](../../../src/host/NativeGame/Service/README.md)。合并中文版，已更新 build/npc-events-play/mm3.dll，保留原配置和存档，未部署 dist。换装和地图服务通过 NativeFieldService.TrySchedule 提交一次，没有绑定正式剧情或快捷键。

- build/dialog-pages/round18.txt 为存档 3 的临时测试回调，队长 Lv99，经验 4121998，HP 7824/7825。槽 3 的 374 和槽 0 的 649 各卸下再装回。换装 374→387，防御 552→566、速度 408→423，错把 374 装进槽 0 被拒。202/0→164/2→202/0，后续自由行动回调读到两处落点。travel18.txt 和截图另测移动。返回原版入口会改变坐标。临时测试回调已从最终构建移除。
- 存档副本 3、5，独立测试目录，使用 --state-save 7 在第 100 帧尝试保存，MM3_DIALOG_INPUT_TEST=1。final18free.txt 静止自由行动成功，final18dialog.txt 用 10:18:up,a,wait*25，final18menu.txt 用 10:18:x,wait*25，final18story.txt 用存档 5 剧情。后三者拒绝。final18load.txt 重载新槽 7 可再次命中 H17_N1，交谈中拒绝覆盖。哈希一致。gate18battle.txt 为早期临时调用 NativeEncounterLauncher 的回归，已拒绝战斗保存。未验证进程内连读、旧对话快照修复、所有特殊地图和所有帧边界。
- 下一步提取入口表、职业和装备限制，补满袋与乘车回归。保持旧 NpcDialog 独立。原版 mm3.sav 保留 EEPROM64K，扩展持久化与内容包见路线，尚未实现。

## 第十七阶段

合并中文版查询改为仅命令行 --inspect-npc 启用，旧 inspect 字段无效。普通启动不生成或更新最近交谈NPC.txt。开发快捷方式放在 build 下，发布不带调试输出。存档 3 回归 normal173.log 旧 inspect=true 时文件时间未变，赠物 3→4。inspect17.txt 对应关闭扩展后带参数运行，记录 H17_N1、索引 1 和提问 815B16DE。

业务动作已移到 src/host/NativeGame/Service/NativeGameActions.cs，沿用该目录 README。旧 RMI 分支和扩展菜单仍互斥，不要为统一外观直接同时安装两个输入接管器。后续统一 dialog.rml 应先验证普通对白与提问，再逐类测试计时、追加、保留、清字和选择返回。脚本 02035084 可直达 0206FC38，需保留原版等待和关闭语义。

## 第十六阶段

先读 src/host/Experimental/DialogueEvents/README.md。试玩 build/npc-events-play/猎人办事处扩展-存档3.lnk，已备份并更新宿主和配置。交谈后查同目录最近交谈NPC.txt，存档 3 H17_N1 局部 1 提问 815B16DE，存档 8 H01_MINTI_N3 局部 37。只有前者接管菜单，示例 greeting 和动作页复用 game-dialog。旧 NpcDialog 未修改。窗口日志 build/dialog-pages/giftwin.log 509 帧，领物后取消返回 -1，尚未逐像素核对开场切换。

合并中文版 Release，存档副本 3，测试目录临时替换事件 1003 后还原。MM3_DIALOG_INPUT_TEST=1，MM3_AUTOPRESS=10:18:up,a,up,up,a,a,a,b,wait*20，MM3_SAVESTATE_PROBE=140。build/dialog-pages 下 giveItem3、takeItem3、clear3、poor3、hasItem3 的日志和快照分别覆盖胶囊 3→4、3→2、扣光、扣 4 拒绝、只读。changeMoney3 最后一次 99991967→99991999，之前扣 32 到 99991935。heal3 加 32 封顶 7824→7825，rest3 扣 32 且恢复至 7825。测试未覆盖全道具、死亡或多角色异常状态。

未完成装备和传送。下一步跟踪人类换装前后角色记录、装备袋交换、职业限制和属性重算，再验证满袋卸装。传送需追踪真实出入口的地图加载、落点、队伍和战车同步，0227E180 仅调试目的地。勿将孤立改值暴露为业务动作。

## 第十五阶段

猎人办事处新增「测试领道具」，见 [业务动作与回调名来源](../../../src/host/Experimental/DialogueEvents/README.md)。复用 game-dialog 和 C ABI，仍保留 hunter-intel 独立预览。事件 1003 确认后经原版函数发 1 个能量胶囊，允许多次主动领取。源配置默认关闭。build/npc-events-play 已开启，旧配置另存 dialogue.json.before-gift。

build/dialog-pages 用存档 3 副本，MM3_DIALOG_INPUT_TEST=1，MM3_AUTOPRESS=10:18:up,a,up,up,a,a,a,b,wait*20，第 140 帧快照 gift3.bin 恢复栏编号 22 数量 3 → 4，cancel153.bin 按下再确认取消后恢复栏不变。仅在隔离的合成快照中测试缺货 new153（0 → 1）、上限 cap153（99 不变）、满格 pack153（0 不变），后两项检查返回 -1。giftwin.log 窗口输入 65:22 起步，运行 507 帧正常结束，确认入袋一次、返回菜单、取消。未人工核对不同缩放下的八项菜单及鼠标体验。未做自动存盘或跨存档去重。

## 第十四阶段

用户截图确认第十三阶段扩展正文透出原版问候、两份名牌重叠。已在 CommonEvents.Choose 与 FrameRenderer.Submit、Frame.slang 做显示切换，见 [模块说明](../../../src/host/Experimental/DialogueEvents/README.md)。保持原版内存和交互，不要直接清原版正文。使用上一阶段脚本，build/dialog-pages/layer3/layers.png 自上而下为第 105、125、147、166 帧底层图，原版在两个支线页消失并于主菜单恢复。无窗口截图不含 RmlUi。fix14.log 为窗口回放，人工最终合成检查待补。仅更新 build/npc-events-play 的 mm3.dll 和 NDSRenderer.dll，保留用户配置存档。

## 第十三阶段

见 [NPC 扩展与通用事件](../../../src/host/Experimental/DialogueEvents/README.md)。代码默认关闭，build/npc-events-play 配置开启，存档 3 快捷方式为独立副本。未修改 NpcDialog。原版五个选项用 NativeChoiceCatalog 保留源编号。RmlUi 仅对匹配菜单与新增事件接管，高清原版正文仍可用。当前示例只读剧情，无任务状态和奖励。新增 NPC 地图生成推迟。

本机 build/dialog-pages/trace133.log 给出实际绑定与调用链。无窗口回放 MM3_DIALOG_INPUT_TEST=1，--auto-newgame --load-state data/saves/slots/slot3.mm3state --seconds 8，MM3_AUTOPRESS=10:18:up,a,down,down,down,down,a,a,a,b,wait*20。route3.log 验证 1001 → 1002 → 菜单 → -1。clue.log 直接命中 1002，original.log 返回 0，exit.log 返回 4，unrelated.log 存档 8 未接管，invalid.log 引用 9999 时回退。build/npc-events-play/evwin.log 在窗口模式以 65:22 起步运行 488 帧，观察到完整分支后正常退出。自动输入与日志未覆盖鼠标、手柄、各分辨率下的遮挡、菜单中途读档及其余三个原版分支。下一步先验证这些边界，再引入可持久化的任务状态，奖励必须独立防重复发放。

## 第十二阶段

用户要改的是实际 NPC 正文框。先读 [hd-dialog 组件说明](../../../src/ui/res/components/hd-dialog/README.md)。单文件 theme.rcss 是受限样式规则，由 C# 解析，未将正文换成 RmlUi 模态框。源码默认保留底部位置和 F1 设置。原试玩目录运行中，未覆盖，另建 build/hd-dialog-skin，含存档副本和两个快捷方式，运行目录的 data/components/hd-dialog/theme.rcss 预置顶部紫框金色楷体。配置和存档不自动同步。未改 NpcDialog、game-dialog 和正式发布。不要提交本地试玩目录。

编译时 DrawFrame.spv 已经 C:/Games/MM3/work 中转，必须配套更新 NDSRenderer.dll 和 mm3.dll。见 [渲染器说明](../../../runtime/NDSRenderer/README.md)。build/dialog-pages 复用第六阶段存档输入，三倍截图间隔 6 帧。finalSkin3、finalSkin8 测顶部，avoid3 测居中遇菜单避让，第 43 帧靠上，第 80 帧恢复居中。invalidSkin3 的 999px 触发 HD-SKIN 回退。四组第 140 帧快照与 oldN.bin 一致。新试玩 autostart3.log 窗口版 341 帧正常退出。中间版默认样式对比 look03 的 49、73、89、106 帧 RGB 相同，第 129 帧在上屏 x567–617 y315–356 有差异，未证明全帧一致。尚需验证其他名牌、HUD 遮挡、动画、多布局及插帧性能。

自建剧情若经相同原版窗口绘制可沿用识别路径。任意 C# 文本目前没有直接显示 API。后续优先设计共用 DialogSkin 的自定义会话入口和结束回调，保留原版逻辑。不要把 hunter-intel 预览当成 NPC 对话接管。

## 第十一阶段

新增 [猎人办事处扩展情报](../../../src/ui/res/components/hunter-intel/README.md)。按用户偏好使用 RML 片段与 RCSS，沿用 Modal 公共按钮，外部文件逐个优先并在重开时重读。Ctrl+I 与高清文字设置页的预览按钮独立于原版 NPC。内置两页示例，无奖励，无存档写入。未动 game-dialog 与 NpcDialog。以后更新试玩版时保留玩家已有外部文件。

本机隔离窗口版从存档 3 启动，临时在 ui::update 派发 Ctrl+I 并调用 RmlUi 按钮 Click。build/dialog-pages/intel-check.txt 记录内置两页、外部三页测试，最后六行依次显示第 1、2、3 页、关闭、重开第一页、关闭。页面高度 189、223、59，检查到同一时刻只有一页可见。测试驱动已移除。未人工验证手柄、设置页返回焦点和所有屏幕尺寸。下一步先做第十阶段提及的 020457E0 与 0205CC94 只读跟踪，再决定如何给特定 NPC 追加入口。不得在绘制回调中触发奖励。

## 第十阶段，2026-12-25

[高清正文外观设置](../../../src/host/Experimental/HdDialogText/README.md)已接入 F1 实验性功能，右栏选字体、字号、正文框调色，重启生效。设置结构末尾增加三个 int32，必须配套使用 mm3.dll、NDSRenderer.dll、mm3_ui.dll。独立试玩 build/hd-dialog-play 保留旧设置和存档。未改 NpcDialog。参阅[渲染器说明](../../../runtime/NDSRenderer/README.md)及[UI 构建说明](../../../src/ui/README.md)。

本机 build/dialog-pages 使用存档 3、第六阶段输入、display.layout=stacked、MM3_CAPTURE_SCALE=3、MM3_CAPTURE_EVERY=8。look03、look13、look23、look33、look43 分别对应字体索引 0、1、2、3、0，字号和调色索引各为 0 至 4。styles.png 从上到下按此顺序，截取第 41 或 43 帧。五份第 140 帧快照分别与 old3.bin 相同。autostart3.log 窗口模式运行 331 帧退出码 0。通过 ini 验证这五组，未逐项测试 F1 点击、滚动、重启及全部组合。普通提交已验证，插帧和非默认内部倍率待测。

后续自定义事件建议先做猎人办事处的只读选项观察。参考 NpcDialog/NativeIndexedChoices.cs 的 020457E0 → 0205CC94，核对当前调用点、NPC、原始选项索引、压缩索引和取消返回，勿按文字单独匹配。原版分支照常返回。新增选项由独立 RmlUi 界面处理，用稳定事件 ID 分派，避免把新增编号传入原版数组。先用无副作用的自定义情报页验证取消与返回、一次确认只触发一次，再研究任务存档和奖励幂等。此阶段尚未接管任何选项。

## 第九阶段，2026-12-25

先看 [窗口绘制与定制边界](WINDOW-GX.md)。正文框由 BG0 上的九块 3D 四边形拼成。已在独立测试中验证正文框单独调色，以及框、箭头、手形光标分组移除后保留文字。build/dialog-pages/proof39.png 和 proof78.png 是存档 3 第 44、78 帧三列对照。测试代码已撤下，未改试玩版和 NpcDialog。尚未提供调色、字体、字号或位置设置。下一步建议先做有完整九宫格校验的调色与字体预览，再做框、文字、箭头联合平移。不要根据纹理地址全局过滤。

## 第八阶段，2026-12-25

独立试玩已更新 mm3.dll。未改共享字表、NpcDialog、原存档或 dist。参见[模块说明](../../../src/host/Experimental/HdDialogText/README.md)。以下日志与截图均在本机 build/dialog-pages，属于临时证据。

code6.log 的 4EDD 在第 8 和 37 帧均为小写 i 点阵。NativeItemCatalog 的 Id 99 名称首码正是 4EDD，消息 0xBD22E65F 的 Ai-Fi 也两次使用此码。保留原样。story5.log 第 1287 帧 537F 原点阵为「博」，出现在明奇自我介绍。只在高清层更正，存档 8 第 113 帧截图 doctor.png 已验证，原来 16 个匹配字变为 17 个。

存档 5 原剧情以 10:10:a*150 回放 1767 帧未滚动。隔离压力测试 trial5 使用临时测试构建，在公共正文 0205BAA8 入口 R5 指向 68C9 5E43 时将后续第 2、5、8、15、18 个 u16 替换为 000A，强制同段超过三行。只改测试进程的文本缓冲，测试代码已移除，试玩版只读。原版 0206FD58 遇换行置标志，0206FDA0 调 02025414。trial5.log 有四次完整的 2、4、6、8、10、12、14 偏移，188、202、218、232 帧底部清除 y=33 h=15 触发行搬移。scroll.png 对应 180、186、191 帧。滚出上边缘的字不计入 drawn，不能要求此时 drawn 等于 sent。尚未用自然长剧情覆盖另一条 0205D38E 或任意半字清除。

移除临时代码后 Release 按第六阶段输入回放未改存档各 8 秒，三倍截图间隔 8 帧。hd8N.log 的 3、5、6、8 各有 178、128、77、232 条 drawn，均与 sent 相等。四组第 140 帧快照与 oldN.bin 一致。下一步可只读分析窗口底板、边框和箭头的图层归属，继续保留原版交互。

## 第七阶段，2026-12-25

已更新 build/hd-dialog-play 的 mm3.dll 和 NTRModern.dll，两个文件与实测版本哈希一致。未动 NpcDialog 和 dist。先看[高清文字](../../../src/host/Experimental/HdDialogText/README.md)及[运行时](../../../runtime/NTRModern/README.md)。

第六阶段漏匹配分两类。build/dialog-pages/miss6.log 中首字少 96 个原像素，冷读档恢复控制值却没恢复 CPU 映射。MachineState.Restore 在恢复 vram.control 后调用 VRAM.MapPages，影响所有即时读档，包括关闭高清文字时。存档 6 原先第 5 至 38 帧缺字，现第 5 帧起即匹配。miss3、miss5 中则只有额外像素，来源为同一行步长 7 和 4 的后续字。StartGlyph 在透明检查后裁掉旧格重叠空白，FitNarrow 使窄字墨迹落在实际字宽内。中间版本 fix5 虽然计数全匹配，截图仍丢圆点，回归须检查画面。

最终 Release 复用第六阶段五组输入，各运行 9 秒，MM3_CAPTURE_SCALE=3、MM3_CAPTURE_EVERY=10。build/dialog-pages/hd7N.log 中存档 3、5、6、8 分别有 315、128、77、288 帧记录 drawn，逐帧等于 sent。存档 2 无正文。五个 hd7N.bin 和 oldN.bin 第 140 帧分别哈希一致。unit 模拟裁剪测试通过。seven.png 为护镜、圆点和 DOOM 三倍截图抽样。计数不含未知码、未通过布局检查的帧或 GPU 最终判定。

后续优先校对护镜前 i 形符号是否为图标，补测进程内跨场景重载、真实非零滚动和半字清除。冷读档的结果不能代表这些路径。

## 第六阶段，2026-12-25

只修改 [高清正文模块](../../../src/host/Experimental/HdDialogText/README.md)及文档。Release 已更新 build/hd-dialog-play/mm3.dll，保留试玩设置、存档、快捷方式和正式 dist。未改 NpcDialog、渲染器和着色器。先看模块 README 中的 DMA 发布时机、局部裁剪和滚动提交条件。原版控制事件、等待、翻页、道具和输入，高清层仍需字码映射。

本机 build/dialog-pages 用独立存档副本回放。MM3_HD_TEXT_TRACE=1、MM3_SAVESTATE_PROBE=140、MM3_CAPTURE_EVERY=10，按模块 README 的无窗口方式运行 10 秒。oldN.bin 与 finalN.bin 对应同一输入修改前后的第 140 帧快照，以下五组逐组 SHA-256 一致。finalN.log 统计通过 Prepare 检查且至少一格可画的帧数，分母为有 drawn 记录的帧数，不能视作最终 GPU 覆盖率。check.png 为截图抽样。

|存档|MM3_AUTOPRESS|结果|
|---|---|---|
|8 明奇|10:18:+up,+up,+up,a*30,wait*20|343/343，逐帧 drawn 等于 sent。第 120 帧工作页已有 1 字，显示仍是 16 字，第 121 帧切到 1 字|
|3 猎人办事处|10:18:up,a*30,wait*20|284/286，命中 x12 y0 宽232 高48 的正文矩形清除。部分帧仅匹配 16/20 字|
|5 剧情停顿|12:38:a*20,wait*20|134/134，部分帧仅匹配 2/6 字|
|6 获得护镜|12:22:a*25,wait*20|43/77，第 5 至 38 帧未匹配，截图初期原框也缺字|
|2 宝箱附近|10:18:+up,a*25,wait*20|未触发正文，只能作为状态对照|

本机在 build/dialog-pages 执行 D:/dotnet/dotnet.exe run --project unit 通过。临时反射测试使用三行模拟字格，逐像素比较 0 至 47 全部偏移、跨两行裁掉 4×12 区域前后、依次搬移 2、13、15、18 像素后的高清平面。此测试随 build 清理会丢失。回放尚未触发非零滚动和半字擦除，测试未覆盖真实寄存器变化与搬移回调时序。下一步用长台词确认 scroll 非零后 move=True，追踪存档 3、5、6 的不匹配字格并对照第三阶段冷读档问题。不要跳过 VRAM 校验或用旧页强盖。

## 第五阶段，2026-12-25

已实现独立 [高清文字渲染](../../../src/host/Experimental/HdDialogText/README.md)，可用 Release 试玩。先读模块说明和 [渲染器说明](../../../runtime/NDSRenderer/README.md)。用户要求保留 NpcDialog，该目录未改。正式 dist 未覆盖。build/hd-dialog-play 为本地独立预览，含 ROM、存档副本和快捷方式，不提交。默认配置新开关关，预览开启，旧接管关闭。菜单位置在实验性功能。启动时锁定，变更后重启。UI 结构新增末尾字段，必须配套部署。

实际路径是按原版主绘制和阴影记录透明字格，读取帧末 VRAM 比对，按字码缓存三倍字体，FrameRenderer.Submit 同帧打包，DrawFrame 在 BG2 内替换。独立于第四阶段双渲染探针。开发机用 MinGW/Ninja 构建 UI，Slang 2026.24.2 经 work 中转，D:/dotnet 的 .NET 10 Release 构建。测试日志在预览目录。autostart3.log 对应窗口直读存档 3，匹配 17 字并正常退出；不加 --autostart 的窗口测试被启动器拦截。无窗口存档 8 逐字路径命中。存档 3 的 large3 和 off3 第 41 帧三倍截图 RGB 差异范围 [59,447)×[432,515)，仅正文。Release 开关两轮第 72 帧快照 SHA-256 均为 32B309843E3FEEE0BCDA4331B48FA342B8DF8C05A06E7DD29999B32B0AFFAD63，勿跨 Debug 和 Release 比较。尚未人工操作验证菜单切换、滚动、所有剧情与长期性能。

下一步先收集用户实际体验。重点是局部擦除和非零滚动期间维持已有字格、特殊颜色与变宽字，补齐 537F 等字码前先校对。当前不改底板、名牌和菜单，不主动修复第三阶段读档页表问题。之前各阶段“下一步”仅作历史参考。

## 2026-12-25 第四阶段

Debug 探针 v4 已完成选帧 Vulkan 双渲染及中文高清字预览。先看 [模块复现说明](../../../src/host/Experimental/DialogRenderProbe/README.md)，再看第三阶段的 VRAM-BG.md。没有修改 NpcDialog、Shader、运行时或 dist。build/dialog-render-preview/文字对照.html 是本机查看页，依赖旁边的 bg-probe/30452 和 47788，清理构建产物前注意保留。图片和存档不提交。

| 存档 | 帧 | BG2 候选数与实际变化数（原始分辨率） |
| --- | --- | --- |
| 3 | 39、72、86 | 1131、1859、1994 |
| 8 | 70、72、110、138 | 182、208、1251、817 |

两组日志 preview3.log、preview8.log。7 帧仅隐藏正文的目标外 RGB 差异为 0；四种输出下屏逐字节相同。3 的帧 31 因传输未映射跳过，34 因多布局跳过。8 的帧 110 中 537F 标注为方框，原位保留点阵，未改字表。首轮独立 FrameRenderer 初始化影响 GeometryEngine.GxRecordingEnabled，导致 3 的机器快照缺少录制块。现在构造后立即恢复，复测帧 72 的 SHA-256 与前一阶段基线一致（3 为 666BB627…，8 为 255D78DE…）。只比较了这些时点。

限制与下一步。当前是选中帧的离屏试验，标色来自双渲染的 RGB 差异，高清文字是截图缓冲上的 GDI+ 合成。不要当作已接入实时窗口。样本 3 第 39 帧保留了 BG1 菜单和名牌。点阵消失后场景直接露出，不能由此断言已处理所有底板。下一步先实现逐字形像素归属和清理、滚动、同色覆盖及换页失效，替换当前坐标字典和固定 13 像素格；未知位置或遮挡应整帧回原画。正式路径应复用渲染器，在同帧原子提交精确掩码和高清层，不能把逐字复制、反射、GPU 回读及 GDI+ 放入实时路径。仍保持旧 NpcDialog 独立。

## 2026-12-25 第三阶段

已完成 [VRAM 与 BG 离线研究](VRAM-BG.md)，探针版本 3。下一会话先读该文和 [探针 README](../../../src/host/Experimental/DialogRenderProbe/README.md)。现有 NpcDialog 不动。未改运行时、Shader 或发布目录，没有在游戏中真的隐藏文字。

存档 3 和 8 分别验证引擎 A 的 BG1 其他窗口文字、BG2 正文及 WIN0 裁切，35 帧中 26 帧满足分析条件，模拟剔除使用写前透明和实测字形变化。第 72 帧存档 3 快照仍与第二阶段基线一致。读档初期 VRAM 控制与派生页表不一致已实测，未修。接下来应先验证 BG2 诊断叠色、非零滚动和混合内容，再考虑显示替换。历史第二阶段的“下一步”已部分完成，以第三阶段结论为准。

## 2026-12-25 第二阶段，Debug 实测

先读 [探针说明和复现命令](../../../src/host/Experimental/DialogRenderProbe/README.md)。探针版本 2 已在原有 Debug 依赖上编译成功，160 个警告、零错误。只有 Program.cs 增加条件入口，独立探针在 src/host/Experimental/DialogRenderProbe。没有改现有 NpcDialog 或发布目录。测试为无窗口运行，未进行高清绘制、像素隐藏和最终画面验收。

本地证据在 build/dialog-render-preview/evidence-v2，属于可丢弃构建产物，不提交 ROM、存档和日志。以下数字保留在文档，即使日志轮换也可以复测。测试 ROM 的 SHA-1 为 BAC7455BFDB8F350E3F36E6CC7DAAB0E035847E0。存档 3、5、8 的 SHA-256 前缀为 5493A433137B7844、C72BF51382B8F50D、3A3EF06FEE572544，槽号会被用户复用，先查内容。

### 证据和结论

1. 存档 3，日志 mm3_20261225_162115_57884.log。f=28 和 50 命中 0203C193 提问正文，f=64 命中剧情入口。主绘制 LR 0205BB0F 共 33 次、0205D42B 共 56 次、020255D5 共 38 次，各有相同次数的偏移绘制。三条路径都实测进入 0201BAF4。第三条在 funcs_28.cs 的 02025576 推进字码游标，0202557E 取原码，02025584 查询。用当前指针减 2 解出的样本为“猎人办事处”。这是运行期新增发现。
2. 这一场景 W=021225D4、S=02195A5C，但 f=29 的另一张画布 C=02195A20、buf=02196040、32×18，文字起点 (13,121)。正文样本 C=02195A60、buf=0219A840、32×6，起点 (13,0)。两者 vt=020E296C。不能用 W 或 S 唯一决定绘制目标。原版有局部填充，LR 0203C15F 的样本为 (12,0) 232×48，另有 (12,121) 240×21。
3. 存档 8，mm3_20261225_162133_54220.log。向上移动后 f=64 命中 02035127 公共正文。44 次主绘制及 44 次偏移绘制。仅按 A 未触发。存档 5 早期版本 f=111 命中相同入口，观察到 f=142、156、158 分批绘制及下一帧 DMA。此样本没有证明 @w10 的精确时长。
4. 以上存档 3、8 两次运行中，DMA 目标 06001600、源 02196040、长度 0x6000。存档 8 的 44 次完全一致，存档 3 的 13 次有 10 次一致，f=29、30、31 返回 -2，表示当时无法取到完整映射，原因未明。按地址差推算正文在 06005E00 起，不能据此硬编码隐藏范围。
5. 存档 3 另做关、开、关三次同输入对照。日志尾号 47476、8156、41156。用 MM3_SAVESTATE_PROBE=72 抓到三个 6,517,402 字节机器快照，SHA-256 均为 666BB627E22B7AC40A6981C2FFEA3979464FC45392F49F6EF0F22335C23DAFBE。开关两份逐字节差异为 0。只证明这一帧的序列化内容一致，不代表所有场景、画面和耗时相同。
6. 存档 1 在首帧前报 ARM9 访问 0x4D47B75C，堆栈 FUN_0203C204。关探针同样报错，见 run1.txt。尚未查明存档兼容性。存档 2 仅按 A 没有触发目标。未试删除存档。此次没有验证整面填充、非零滚动、选择菜单返回或奖励流程。

### 下一步

先在同一存档 3 采集 f=28–32 的 VRAM bank 映射、BG 控制和卷轴，核对 -2 的原因。以 C 和 buf 加帧内次序区分画布，对照 06001600、06005E00 对应的 tile map 和 4bpp 字节，确认是否有共享底色。再做仅标记样本的诊断图，原画保持完整。补充有明确滚动和菜单的存档样本。不要依据画布地址直接关闭 BG 或清 VRAM。若要恢复上下文，先读本文、探针说明和静态报告第四节，再核对 git 状态。

用户要求保留现有 NpcDialog。先读同目录 README.md，资源核对用 audit.py。当前任务是独立的 Debug 只读观察，禁止借机改原版绘制、等待和输入。工作区已有用户暂存和未提交内容，勿重置或提交。SDK 在 D:/dotnet，测试只用 build 下的预览和存档副本。
