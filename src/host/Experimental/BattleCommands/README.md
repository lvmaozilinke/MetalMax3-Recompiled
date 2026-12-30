# 扩展战斗指令

在实验性插件 → 生活质量更新开启「扩展战斗指令」，也可设置 battle.commands = true。默认关闭，支持 ChineseMerged 和 ChineseBase 对应地址的单机游戏。角色框高亮开关独立。

## 操作

- 左右切换主栏。攻击显示默认武器，确认直接攻击，上键展开武器列表。上下选行，左右切页。战车武器显示弹数或 ∞。
- 特技使用主职业和已有副职业系统提供的战斗技能，左右或 L/R 切换可用职业页。副职没有可用技能、职业排重或变身限制时，由 SoldierTrial 判断是否提供第二页。
- 道具按战斗内部方法构建的顺序显示，每页最多 9 条，上下循环，左右翻页。保留原背包槽号，部分道具仍有职业或角色限制，由游戏判定。
- 其他菜单可二次确认逃走或打开设定。防御立即提交，保护选择队友后提交，波奇仍灰显且仅在 VehiclePassengerHooks.Enabled 时出现。取消关闭当前列表。乘降、选目标、提示和行动结算继续走游戏内部流程。

## 实现与调试

ExperimentalFeatures 安装 BattleCommandBar.Install 并同步开关。BattleCommandBar.cs 处理轮询和内部函数衔接，BattleLists.cs 保存焦点、页、行并生成显示数据。Program 将快照与当前帧一起提交，UiBridge 把它交给 src/ui/res/components/battle-command。读档、退出战斗和重置时清空临时选择，不向存档增加字段。关闭、联机或文档未就绪时放行原流程。

以下地址及偏移为中文版十六进制。FUN_02024C38 返回 02024B83 时读取 0212919A 新按和 +4 连发。菜单 021A47F0 的 +48/+50 为 1/1、2/6E、4/82、3/78 时分别对应主栏、武器、特技和道具。进入列表时用 +28 和 +30 初始化页和行，保留默认选择、连射记忆与读档位置。之后宿主管理导航，向 +28/+30 同步选中位置，阻止 FUN_02085FFC 再移动光标。仅确认和取消时调用其内部处理路径。武器和道具在 FUN_02079138 返回托管页号。没有向游戏发送模拟方向键。

0219E200 指向控件数组，第 11 项步长 30，+24 是默认武器或指令，+28/+2C 为弹药信息。列表由内部方法构建在 021A4A08，每行 10 字节，页偏移为 9 行。道具和武器 +70 表示最后页的零基索引。主副职业共用同一块九行表，调用 SoldierTrial 的 ReadSkillMenu 取实际页码。02084DBA 根据实际特技条数查 020EFD78 布局表并写入菜单 +78。Count 用相同的表反查本页有效行数，避免把道具菜单残留的非零行当作技能。名称来自物品、车辆和技能目录，缺失时显示编号。BattleLists.cs 为预览和数据行附加第三列图标键，按装备类别、特殊炮弹 ID 和道具类别选择素材。恢复类（8）显示药箱，战斗类（9）显示战斗道具图，其余显示普通背包。标题随选中行同步。武器预览和列表共用 WeaponArt。

槽位 1 已验证默认预览、战车和人用武器选敌、主副职业切换、道具三页及不可用提示、取消和其他菜单。空列表、变身、特殊炮弹多页、多人共乘与不同版本的特殊装备仍需扩展验证。

回归检查：槽位 1 从道具返回再打开特技，主职显示 4 行；从道具第一行取消后移至乘降，旧手形消失。槽位 3 验证不同纹理地址下的主栏、副职业 2 行与选敌光标。

## 特殊炮弹与回合指令

- BattleLists.cs 在 0x021A47F0 的类型 0x35、模式 0x70 读取 0x021A4A08 的 16 字节记录。战车号取人物槽加 4 所对应的战斗对象 +2，再加 1 显示。车名从 0x021A1B8C + 车辆索引 × 0x256 解码，适用于上述中文版。槽位 4 可检查 No.5 狼-05、三种炮弹、确认选敌和原版保护选人。
- BattleGuards.cs 的 SelectProtectedAlly 从主栏 FUN_02085FFC 调用点 02083F04 进入。中文版 FUN_0206BF14 初始化控件，隐藏空道具说明后调用 FUN_020971F4（0x19 单体友方），由原版处理战场小手、名字、方向和确认。返回 -1 表示取消并回到「其他 → 保护」，0～3 为人物，4～6 为对应车辆槽。自己和同车队友不能提交，不消耗道具。存档 1 可测试保护、下键、A 或 B。
- BattleGuards.cs 在 FUN_02088AD0 结束指令阶段时把已确认的防御和保护改为空行动，下一轮清除。返回角色主栏可重选。指令在宿主内存中，未写入即时存档，测试请从下指令前读档。
- FUN_0208A268 在敌方命中后先代伤，再减伤。防御每人每轮抽取 20%～50%，同车按车辆索引求和，上限 60%。战斗等级取常驻人物记录 +0x22。Chance 从 1 级 30% 线性升至 99 级 75%，Share 从 40% 起，保护者比被保护者每高一级增加 2 个百分点，上限 100%。每击至多一人代伤。只处理属性 0、1、2、6，暂按物理、火、冰、激光映射，异常状态不转移。
- 代伤通过 Memory.Read16 / Write16 访问共乘装甲。保护者保留最后 1 点，溢出交回原目标，避免绕开死亡或退车事件。槽位 4 已测试普通回合和隔离放大伤害，尚需逐属性、致死、共乘、变身追加行动实测。

## 角色与技能图标

BattleArt.Prepare 在 Game.Start 加载 ROM 时读取内存副本的菜单包（FAT 77、条目 26、ICON07.TEX），合并版先应用角色外观包。校验 TXIM 和 TXPL 后将 16 个 28×16 头像通过 mm3_ui_set_portrait 注册为内存资源，不落盘。可用 data/resources/static/icons/eye_00.png 至 eye_15.png 覆盖。BattleLists 从人物记录 +0x0D 取外观索引，名字读前六个字形。已测合并中文版存档 1，其他版本和变身外观待验证。

skill_icons.json 按 NativeSkillCatalog 的 76 个技能 Id 配图。Name 仅供查阅，Icon 初始分类按技能含义估计，非原版逐项核定。主副职业共用，技能数值和可用性仍由游戏处理。默认读取宿主内嵌配置，也可编辑发布目录 data/battle_menu/skill_icons.json，重启游戏读取。图标键限小写英文字母、数字及下划线，最长 48 字符。默认对应 skill_human.png、skill_tank.png、skill_motorcycle.png、skill_heal.png，透明 PNG 放 data/resources/static/icons 即可。单项定制可将 Id 12 的 Icon 改成 salvo，再放入 skill_salvo.png。缺图回退内置分类素材，未知键或配置读取失败使用闪电图标，错误可查 BattleArt 日志。

翻页按键记录方向与 155 毫秒截止时间，标题第四列为 -1、0 或 1。测试时检查主副职切换、道具跨类别移动及左右翻页后的恢复。

## 武器与摩托切页

BattleLists.WeaponArt 以 NativeItemCatalog 装备类别 14、15、16 区分普通主炮、副炮、S-E。类别 17、18、19 是固定大炮、固定机枪、固定 S-E，在攻击预览和武器列表中共用 weapon_fixed.png，缺图时回退到相应炮种。人用武器独立，技能 63 保留特殊炮弹入口图标 weapon_shell.png。武器列表和攻击预览中的其他特技共用 skill_icons.json，64～67（加农炮速攻、火神炮速攻、S-E速攻、神之怒）默认使用 skill_tank.png。BattleArt 在第一次打开时检测 data/resources/static/icons/weapon_fixed.png、weapon_main.png、weapon_sub.png、weapon_se.png、weapon_human.png、weapon_shell.png，缺失用嵌入素材。特殊炮弹展开后保留各弹种图标。双页武器表第一组为车载、第二组为人用时，标题第二列传 motorcycle 或 human，由 RmlUi 画双图标。存档 1 按上、左右可检查，普通道具和特技页码不变。

## 公共图标与特技次数

SharedIcons.Resolve 优先检测 data/resources/static/icons，兼容 data/battle_menu。三种道具分别使用 item_normal、item_heal、item_battle，标题另加 _header。SkillAmount 读取战斗列表 +8 剩余次数，主职业用人物 +0x10 等级，副职业用 SoldierTrial.Level。BattleUseLimit 查中文版特技记录复用 MaximumAt 上限，255 或无次数限制显示 ∞。存档 1 可检查电光石火 2/3 及副职速攻 3/3。
SharedIcons.ItemHeader 允许 _title 作为 _header 的别名。先检查外部同类标题，再查 DLL 内置资源。

## 防御精灵

BattleGuards.CommitGuard、BattleLists.Enter 和 ResetGuards 管理 DefenseArt.cs 的显示周期。步行人物确认防御或保护时，通过 BattleActorAppearance.Read 按当前外观加载 -defend.mmfx 或 PNG，保护优先使用 -protect 动作。撤销指令时清除。FUN_02088AD0 返回且 State+0x28 为 4 时记录行动开始帧，防御和保护按 Program.GameFrame 每 6 帧循环换图，跨越敌方行动，下一轮重新进入指令选择或战斗重置时停止。仅在 FUN_0206E464 的 LR=0206EDA7，分部 1～5 且 R5 匹配本人模型时设置 BattleSprite.Drawing，通过 MMFX 的几何标记和渲染器替换身体，保留阴影。没有图片不替换，被保护者、车辆及其他人物不使用此图。不需要启用副职业或安装动作包。合并中文版槽位 1 可先乘降下车后测试，其他版本及特殊变身待验证。资源格式见 src/ui/res/static/sprites/README.md。

## 战斗内游戏设定

其他 → 设定调用原版游戏设定，可调整战斗模式和信息速度。BattleCommandBar.cs 在 FUN_02085FFC 的主栏调用点（LR 02083F09）保存 0x021A47F0 起的 0x84 字节菜单工作区，调用 FUN_0207DE64(0) 打开窗口 3。设定页状态为 0x65，LR 0208132F 继续执行原版输入。战斗模式与信息速度从 0x0219F7C2 起，不在恢复范围内。A 或 B 退出时只隐藏当前设定窗口，恢复主栏并选中“其他 → 设定”。大地图入口不建立该上下文，沿用系统菜单返回路径。

合并中文版已用槽位 1 对照地图设定、槽位 4 验证战斗内改值、重新打开与继续选择武器。ChineseBase 未实机验证。返回上下文不写入即时存档，开启非安全即时存档时请先退出战斗内设定页再保存。

查看防御和保护的计算时，从 BattleGuards.cs 的 CommitGuard（抽取本轮减伤）、Chance 和 Share（触发率与代伤比例）读到 ResolveHit（先代伤，再对剩余伤害应用防御）。方法内附有取整示例。

### 防御参数和异常免疫

修改 BattleGuards.cs 顶部的 DefenseMinPercent、DefenseMaxPercent、VehicleDefenseCapPercent、StatusImmunityPercent 后重新编译宿主并重启。单位均为整数百分比，免疫设为 0 可禁用，设为 100 可排查触发。
确认防御时每人独立抽取一次免疫（默认 60%），整轮复用。对车辆附加时同车任一防御者成功即免疫，直接附加给乘员时只看本人。保护不抽取免疫。中文版 0x0208AB7A 经 BattleTransformControl.ResistsActionLock 调用 BlocksEnemyStatus，仅拦截经过此判定点的敌方新状态，不清除已有状态。隔离测试覆盖触发范围、同车、敌我和回合重置，绕过此入口的特殊事件未验证。
