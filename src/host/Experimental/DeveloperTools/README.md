# 开发者工具

## 查看玩家坐标

单机自由行动时按 F8，默认“人物”页读取结果首行显示当前地图编号、中文名和队长 X、Y、Z。点击“读取人物”刷新。“地图 → 当前队形”、“NPC 浏览器 → 当前地图”和“自定义 NPC → 角色列表 / 编辑”也可查看。人物和当前队形查询会将位置作为首行写入游戏日志的 DEV 记录。数据由 DeveloperTools.PlayerPosition 格式化，来自 NativeMapService.Current 或队形快照，单位与 npc.json 一致。按查询时刻显示，不逐帧刷新。

## 第三十五阶段　跨图自定义 NPC

合并中文版 --dev-tools，F8 → NPC → 当前地图第一页查看候选号。F8 → 自定义 NPC 优先排列本图角色，显示本图注册数、局部号及落点错误。动作使用启动时注册表索引，执行前复查地图、节点和所有权。其他地图允许预览，不允许跨图修改。旧 #24 快捷操作仍限 #164。参见[五图配置和测试路线](../DialogueEvents/extensions/README.md)。

仅支持合并中文版、单机窗口模式。普通启动不注册面板入口。启动参数必须传给 mm3.exe，不能写到 settings.ini。

~~~powershell
.\mm3.exe --window --autostart --dev-tools --load-state data/saves/slots/slot3.mm3state
~~~

地图上关闭游戏和系统菜单，能移动时按 F8。点击左侧页签自动查询，改输入框后点对应按钮，滚轮查看结果。写操作先显示参数，在 7 秒内再次点击同一个按钮才提交。更改参数、切换页签或超时后必须重新确认。用「返回游戏」或取消键关闭。部分窗口若暂停、战斗、已有动作或不在自由行动分支，需返回地图后重试。游戏不会为了工具暂停。队员与货舱格号从 0 开始，特技页面显示第 1–20 格。

**用副本进行调试。** 修改直接进入运行中的主存，正常游戏保存或即时存档会保留修改。没有全局撤销或自动备份。不要在正式档尝试原始部件写入、出售、还原或携车切图。NPC 查询仅保存在内存，同时加 --inspect-npc 才输出最近交谈NPC.txt。常规玩家包不要附带开发快捷方式或日志。

## 页面与调用

| 页面 | 对接接口与操作 |
|---|---|
| 人物 | NativePlayerService.Read / Set / SetResistance / ClearAilments，NativeGameActions.Heal。属性序号与元素序号分别见页面说明，抗性临时覆盖会因换装重算失效 |
| 背包 | NativeInventoryService.FromLiveRam / SetQuantity，NativeGameActions.Count / Has / ChangeItem，NativeItemShortcutService。分类 0 恢复、1 战斗、2 特殊、3 装备。发放扣除仅支持目录类别 8，1–99。改数量和登记必须填对应格的物品 ID |
| 装备 | NativeEquipmentService.Equip / Unequip，0–2 武器，其余为防具，换装后重算。例：队员 0、槽 3、物品 387 |
| 金钱与住宿 | Money / ChangeMoney / Rest，减钱填负数，住宿为正数总价。快速住宿无演出。睡觉演出免费，确认后关窗并执行原版淡出、恢复、音效与淡入 |
| 战车 | 地图时读取驾驶与牵引车辆。FieldVehicles、SwapFieldCargo、TryRegisterVehicleCargoItem。还原报价和付费还原使用 NativeChassisRestoration.Prepare 与 TryApply。先看报价，再确认，提交会重算。车辆估价走 NativeShopService，按其原有车号范围过滤 |
| 地图 | NativeMapService.Snapshot / Nearest / Find / Maps / Face / Travel。可搜名称、资源代码、数字 ID。查看入口显示的是候选，传送只用 Verified 列表。地图 202 的 0 为额外实测默认入口。步行模式拒绝带车，允许停车会让原版处理车辆。切图后重新点当前队形 |
| 商店 | NativeShopService.GetStampProgress / QuoteSaleItem / BuildBagSaleRows / SettleBatchSale。一次一行出售，先核对分类、格号、物品 ID、数量。印章结算按本次总价计分 |
| NPC 与字形 | 关闭工具与 NPC 交谈后再按 F8，读取 NpcInspector 最近一次捕获的记录。NativeChoiceCatalog 仅在菜单参数仍有效时取值。NativeGlyphMap.Decode 用空格分隔十六进制字码 |
| 部件调试 | 仅用于开发副本。车号是内部 ID，装备槽 0–8。偏移索引供 SetByte 和 SetRawField 使用，前者按字节，后者按双字节。SetItemId 直接换货舱或装备 ID，填 0 清 ID。只改字段，不重建关联的其他十九或十八字节，不检查装配兼容，不进行入袋和扣款 |
| 添加物品 | 输入中文名片段或完整数字 ID，留空显示全部，分别搜索背包或车载道具。背包走原版入袋，在车辆行直接选择目标，每件车载道具占一格。任务物品不会触发对应剧情，请用副本 |
| 角色特技 | 队员从 0 编号，点击读取，逐格编辑技能十进制 ID（1–76，0 清空）、剩余次数（0–99）与自定上限（1–99，0 跟随原版）。左列显示有效上限。请优先填第一个空位，部分原版逻辑遇空会停止遍历 |

## 战车工坊

F8 → 战车工坊 → 车辆行点进入。先检查 SP 与货舱余量，必要时输入卸甲 SP，点击卸甲。添加部件按中文名、类别或完整 ID 搜索，确认后返回，货舱行自动建议槽位，可修改再安装。原件会返回货舱。槽号从 0 起，不能安装的孔位由服务拒绝。修理、补弹仅作用于已装部件，补满装甲按当前重量计算。操作免费，写入需再次点击。存档 3 建议先选 5 号车试 45mm炮。日志看 WORKSHOP 和 DEV。详情见[战车接口](../../NativeGame/Service/README.Vehicle.md)。

游戏数据库 → 战车部件可查看全部 891 条，含固定件和底盘。工坊可添加其中 261 条。原有部件调试页直接改字段，不应拿来生成实例。

## 名称选择器与数据库

游戏数据库 → 特技、物品总表、装备、地图，点击选择查看详情。目录来自 ROM，包含未持有物品、未学习特技和未开放地图。输入名称片段或完整数字 ID，点击搜索，留空查看全部，每页 30 条。CatalogPicker.cs 负责分类与分页。选择器在 F8 弹窗内打开，点返回回到原页面。

- 背包 → 添加道具可直接按数量添加。选择物品仅回填物品 ID 和分类。装备 → 选择装备会带入 ID 与适用槽位，安装仍需持有且角色兼容。
- 战车或添加物品 → 在车辆行点添加 → 搜索车载道具。确认标题显示目标车号。只列驾驶与牵引车辆，不支持停放车辆或改造件生成。地图页选择地图后填入 ID，优先使用已验证入口，未开放入口仍会拒绝传送。
- 角色特技 → 点击技能名或空位 → 搜索并选择 → 修改剩余和上限 → 保存。默认回填基础次数，若为 0 请根据用途指定次数。出战格 1–9，后备格 10–20。输入两个格号后点交换，可将后备带入原版战斗栏，技能、剩余和上限一起移动。战斗中仍是九格，原版部分流程遇空停止，尽量连续放置。

背包每行可单独保存数量 0–255，0 清空，建议保持原版 1–99。保存前核对格号、ID 和旧数量。一次只编辑一行，保存会刷新整个列表。上方的发放与扣除仍仅支持恢复类。

EditorRows.cs 构造行并在启用开发工具时包装合并中文版 FUN_02076AA4。上限按角色、槽位、技能 ID 匹配，影响原版查询及旅店补充，联机禁用。SkillReserve.cs 通过 dev.skills 注册到[通用即时槽扩展存档](../../NativeGame/SaveExtensions/README.md)。复制 slotN.mm3state 时带上同名 .extensions.json。旧 dev-skills-摘要.json 可兼容读取。普通运行透传未启用模块，原版电池档不加载扩展。出战栏和剩余次数仍属于原版角色数据。详见[特技和旅店](../../NativeGame/Service/README.Skills.md)。

## 实现和扩展

- Program 在 Game.Start 释放 ROM 缓存前确认版本和开关，UI 帧循环调用 DeveloperTools.Pump。C ABI 的 mm3_dev_poll 和 mm3_dev_reply 仅主线程调用，命令为操作名与竖线分隔的输入值。NativeFieldService.TrySchedule 在下一次自由行动时执行，超过 1.5 秒的请求丢弃。队列回复仅在当前页面和命令序号一致时显示。读档取消未执行的回调。已确认的操作不会因切换页面而撤回。
- [RML 组件](../../../ui/res/components/developer-tools/README.md) 负责布局、输入、确认。新增操作要同步更新 panel.rml 的 data-op、C++ 只读集合和 DeveloperTools.Execute 分支。未列为只读的按钮走二次确认。不要从渲染线程调用 ARM。
- 底层内存、离线快照解析、任意 ARM 调用不作为面板命令。NativePromptText、NativeSpeaker 等依赖原版消息上下文的流程仍由游戏交谈入口处理。没有向面板暴露悬空消息指针。接口说明见 [Service](../../NativeGame/Service/README.md)。
- 日志筛选 [DEV]。测试目录 build/dialog-pages，dev20e.log 和 dev20f.log 记录存档 3、8 的临时自动化窗口测试。正式组件无自动点击。未逐项实测部件原始写入、付费还原成功、所有出售及传送组合。

## 工坊改造与停放

用 --dev-tools 启动，单机自由行动按 F8 → 战车工坊。停放查询无需先选车，按车号列出随队、停放和其他状态，只有可定位停放车显示地图 ID、中文名和原始 XYZ。该页只读。

选择战车 → 进入 → 改造与星级。输入目标星级 0–3 和改造档 0–20，点两次重算。武器按防御、攻击、弹仓填写，C 装置按防御、命中、回避填写，引擎仅星级与防御。底盘允许时首行可开关第二引擎槽，点刷新回到装卸页，安装引擎时目标槽填 3。原生双引擎不可关闭。特殊弹药逐行显示中文名和 ID，填最终数量并两次保存，0 清除此类。全车共用容量。所有操作免费，店铺计算与战斗已有样本验证，未覆盖所有型号及实际扣款。

## 底盘路线

F8 → 战车工坊 → 选择战车 → 进入 → 底盘路线。先看五个当前孔位，再看各目标下方的变化。7 秒内点两次同一行的升级。固定武器会随路线替换，普通武器可能退回货舱。升级免费且无撤销，建议用存档副本。成功后显示下一步，点刷新查看实际装备。载重不足时主动卸甲，货舱不足先腾空间。存档 3 的 5 号车可测试 1322 → 1326 → 1334。

## 店铺范围与免费调试

改造与星级页面的店铺行来自 NativeVehicleWorkshop.Shop，按实例列出各项档位和每档基费。基费不是总价。参考行允许出现负档，调试输入仍为 0–20，星级 0–3，重算不扣钱。价格、星级与重量规则见[战车接口](../../NativeGame/Service/README.Vehicle.md)。

## 地图 NPC 浏览器

F8 左栏滚动至 NPC 浏览器。默认当前地图，输入猎人办事处、H17_N1、202:1 或台词，点全游戏搜索。每页 12 条，底部翻页，详情顶部返回。● 表示对象已加载。NpcBrowser.cs 生成列表并区分配置、对象链、同号贴图和脚本候选。[数据来源与限制](../../NativeGame/Service/README.Npc.md)。

当前地图 ● 标准对象详情支持移动、归位、显隐、转身、换装、同图传送。方向和落点侧用 0 南 1 西 2 北 3 东。点两次确认，步行传送检查地面与占位。存档 8 进入 F8 当前地图第一页，npcspawn 创建 H01 #24，默认北侧，关闭工具按 A 交谈。对话结束后 npcdrop 回收。仅 #164 本次创建的节点可回收。DeveloperTools.cs 从目录行重取地图和局部号，连同现场地址传给 NativeNpcService.Control 校验。见[调用与验证](../../NativeGame/Service/README.Npc.md)。

## 自定义 NPC 与工具按键

按键设置中的「开发者工具」支持键盘和手柄，默认 F8，仍需 --dev-tools。与即时读档共用 F8 时开发模式优先打开工具。改成 F9 后 F8 可恢复读档。普通启动不占用读档键。配置位于 settings.ini 的 controls.scancode.developertools 和 controls.pad.developertools。

存档 8 当前地图第一页显示自定义身份、姓名和原版载体。示例进图自动创建，关闭工具后按 A，领取补给 → 确认。每次确认发一个能量胶囊，可重复。见[事件配置与验证](../DialogueEvents/README.md)。

## 自定义 NPC 编辑页

F8 → 自定义 NPC → 编辑。列表显示实际 local、注册数与上限，详情区分扩展号和旧载体。注册数包含未生成的 NPC，切图后请看在场标记和失败原因。CustomNpcs.cs 在地图回调处理角色列表、方向、XYZ、外观、回收与创建。预览退出面板展示菜单但不执行事件。保存只写已应用的现场值到 data/extensions/npcs 下对应 npc.json 并启用自动生成，详见[注册器说明](../DialogueEvents/README.md)。

[多人配置](../DialogueEvents/README.md)支持一个 npc.json 放多条记录。保存按 ID 更新当前角色并固定所用 local，保留同文件其他人物。
