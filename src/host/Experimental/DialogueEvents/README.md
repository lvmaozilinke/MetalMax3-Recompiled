# NPC 对话与通用事件实验

## 配置加载（嵌入为默认，外部覆盖优先）

dialogue.json、courier.json 与 extensions 下的 JSON 均由 mm3.csproj 以 EmbeddedResource 嵌入 mm3.dll，发布目录 data/ 下不再生成这些文件。PackResources.cs 统一读取：默认读嵌入资源，若 data/ 下手动放了同相对路径的文件则优先用它（如 data/extensions/npcs/courier/npc.json、data/dialogue-events/dialogue.json、data/roguelike/roguelike_config.json）。F8 保存 NPC 位置时，若外部文件尚不存在，会先把嵌入内容导出到 data/ 再写回。改内置配置请改源码后重编；临时试调可在运行目录 data/ 下放同名文件，重启生效。

## 交谈时面向玩家

单机 --dev-tools 下，自建 NPC 被玩家按 A 选中后，CustomNpcInteraction.cs 在打开 game-dialog 前调用 FacePlayerForTalk。选项和通用事件执行期间保持面向玩家。结束或取消后恢复交谈前的现场方向，不改 npc.json。F8 预览、原版 NPC 和未认领节点不参与。

## 第三十五阶段　按地图注册和恢复

从[五图示例](extensions/README.md)开始。CustomNpcRegistry.cs 在启动时统一验证 ID，先分配显式号，再按 ID 在各图候选段独立分配，切图时只创建当前地图配置。CustomNpcInteraction.cs 按当前地图、局部编号和原版选中的节点派发。正文中的固定编号和容量按对应阶段理解，以[最新服务说明](../../NativeGame/Service/README.Npc.md)为准。

CustomNpcSnapshot.cs 注册 dev.npcs v1。读即时槽时先暂存配对信息，到第一次安全地图回调认领已存在节点。缺少配对记录或身份不符时不接管，待切图重建。现场换装会随匹配的快照恢复。未生成的 autoSpawn 角色仍按进图策略创建，手动回收并非永久删除。

## 第三十四阶段　多人配置和进图时机

请用字符串 id 关联对话和业务数据。local 是地图内的运行编号，新增或删除排在前面的 ID 可能改变自动分配结果。多个包共用名额，超限或冲突时仅跳过出错项，原因见 F8 列表。安全落点失败也会跳过，不主动挤开原生 NPC。详见[压力测试和底层调用](../../NativeGame/Service/README.Npc.md)。

现在 npc.json 既可放一个对象，也可放对象数组。完整可用的[两人放置](extensions/examples/duo/npc.json)和[两人对话](extensions/examples/duo/dialogue.json)位于 data/extensions/examples/duo，示例默认不扫描。实际扫描 data/extensions/npcs 下每个一级目录。要试用合并配置，先停用 courier、guide 两个包（各自 dialogue.json 中 enabled 改为 false），再将 duo 整个目录复制到 npcs 下，保留 common-events/items.json，重启。每个目录使用一份 dialogue.json，npcs 和放置表按 id 一一匹配，不要求同序。包内 binding 要非空且互异，事件数组供同包所有角色使用，不能与共享事件重号。

- local 可以省略。先注册显式指定的载体，再按自定义 ID 的序号顺序从当前地图候选段中分配。每图所有包合计最多 10 人，旧配置显式指定的 #24、#2 也占名额。autoSpawn 为 false 仍占用注册名额。F8 保存按 ID 更新数组中的目标，记录实际分配的 local，其他条目的字段和顺序保留。手工修改后重启。
- 合并中文版正常切图走 020633DC。020618B4 返回时已放置原生对象，但队伍坐标仍属前图。改在 02063BB6 调用 02060A7C 返回后（LR 02063BBB）执行同一注册器，早于后面的两次 020249A8 刷新。该入口不调度开发者写操作，F8 仍等自由行动。没有改 ROM、NPCT 表或原版事件。
- 即时读档跳过上述入口。Program 在游戏启动前调用 BeginRestore，目标图有自动生成配置时，等待安全回调并为绘制队列留出 3 帧，总等待最多 12 个模拟帧。只延后提交画面，仍处理输入、时钟和模拟。若读档处在剧情、战斗，或地面、占位条件不满足，不能保证第一帧出现。已存在的未认领节点不会被接管。
- 隔离槽 8 复测。单文件两人、省略 local、台词顺序反转，两个事件分别命中 31001 和 32001。保存邮差后向导未新增 local。通过原版传送 164 → 163 → 164，回到室内加载期间记录原生对象 20，追加两人后 22。截图见开发机 build/lab27/pics33c 第 298、302 帧。即时档最初第 2 至 5 帧可见空地，修正后 pics33final 首张捕获为第 7 帧，已见两人。没有覆盖所有入口或设备。

## 第三十二阶段　多实例注册与现场编辑

合并中文版单机，--window --autostart --dev-tools。读存档 8 进入 #164，自由行动后邮差阿岚在北侧，向导小禾在东侧。按 A 与当前面向的人交谈。默认按 F8 → 自定义 NPC → 编辑。预览显示实际 game-dialog 菜单，选中任何选项只退出预览，奖励必须在地图交谈中确认。可重复领取，暂不写任务进度。

### 如何改内容

运行目录 data/extensions 与源码 [extensions](extensions) 结构一致，默认由 mm3.csproj 嵌入 mm3.dll，data/ 下同名文件可覆盖（见「配置加载」）。修改运行目录的文件后重启。若目录 npcs 已存在，旧 data/dialogue-events/courier.json 不再读取。只有整个 npcs 目录缺失时才尝试旧版手动创建配置。已有旧版自定义台词请手动合并进新目录，勿重复定义共享事件。

|文件|编辑内容|
|---|---|
|[npcs/courier/npc.json](extensions/npcs/courier/npc.json)|id、地图 map、原生载体 local、贴图 model、整数坐标 x/y/z、方向 direction 和 autoSpawn|
|[npcs/courier/dialogue.json](extensions/npcs/courier/dialogue.json)|enabled 控制该包，npcs 可有多人，id 与放置文件一致。name、greeting、options、局部事件 31002 在这里修改。binding 保留非空字符串，实际路由核验载体和对象所有权。|
|[npcs/guide/dialogue.json](extensions/npcs/guide/dialogue.json)|向导指路 32001，eventId 为 0 表示离开。|
|[common-events/items.json](extensions/common-events/items.json)|事件数组。31001 调 giveItem，物品 22 能量胶囊，数量 1。每个包都能引用。共享编号不能与该包的局部编号重复。|

新人物建议省略 local。旧版 #24、#2 仅地图 #164 支持显式指定。想换人可以先将一个包的 enabled 设为 false，再复制目录并修改两处 id、姓名、台词、位置和事件。没有开放任意 NPCT 编号。显式载体优先，再按 ID 排序，跨包重复 ID 或重复载体保留先通过校验的一项。错误显示在角色列表和 NPC-EVENT 日志。共享事件文件整体解析失败会影响全部包。

### 现场编辑

- 方向 0 南 1 西 2 北 3 东。先移动、转身或换装，每次写入都需在 7 秒内再点一次确认。坐标取原版整数，移动会探测地面并排除占位。试穿提供同图外观，也可输入已有 TEX 编号。外观是贴图，原始模型参数仍保留。
- 保存读取已经生效的现场状态，写回当前运行目录对应 npc.json 并启用 autoSpawn。只输入数字而没有执行移动、转身、换装不会被保存。保存前比较磁盘配置，冲突则拒绝覆盖。此操作不写 .sav 或即时档。回收只移除本次实例。可在玩家一侧或按配置重新创建。
- 进图只尝试一次，落点被挡时不会逐帧重试。走到空地再手动创建。即时档若带有旧对象，读档后不认领、不允许删除。请重新进图或恢复干净副本。未启用开发工具时不安装扩展注册器。

### 代码路径与验证

CustomNpcRegistry.cs 启动扫描和校验。NativeFieldService.OnEnterField 在切图准备阶段或自由行动回调检查地图变化，NativeNpcLifecycle.cs 按局部号跟踪节点，原版析构通知清理，回图重新生成。CustomNpcInteraction.cs 在原版交谈选中 R4 后核对地图、局部号、对象地址与定义指纹。CommonEvents.Run 仅在真实交谈分派。DeveloperTools/CustomNpcs.cs 生成编辑行与预览。

隔离槽 8 同图 20 → 22 个对象，分别命中 31001（能量胶囊 0 → 1）和 32001。F8 模拟点击修改邮差 X 为 -10700、西向、外观 23，保存、回收、按配置重建和 RML 预览成功。测试副本加入重复 ID 被拒。调用 Travel 从 164 到 163（室外 18 个对象，两项均不属于扩展），再回 164（22 个对象，两项重新认领新节点，读回已存位置及方向）。发行示例仍用原始坐标和外观。开发机记录 build/lab27/ui32.txt、npc32.txt、pics32e。未覆盖全地图、长期内存和即时档跨版本恢复。

## 第三十一阶段　邮差阿岚（历史配置）

合并中文版单机，启动参数 --window --autostart --dev-tools。在存档 8 原地步行，按默认 F8 → NPC 浏览器 → 当前地图 → 保持方向 2，七秒内点两次创建。退出工具后按 A，选领取补给并确认，背包增加一个能量胶囊。取消、闲聊、下次再说均不发奖。结束后可以再次交谈或回收。同一人可重复领，暂未实现一次性任务记录。请用测试副本。

### 内容与路由

- 试玩时改游戏目录 data/dialogue-events/courier.json，改完重启。源码改 [courier.json](courier.json)，mm3.csproj 负责嵌入。此文件与办事处 dialogue.json 独立启用。enabled 关闭、配置无效或缺文件时，创建的载体仅有原版台词。
- id 是自定义身份 custom.courier.001，name 为名牌，greeting 为问候，options 为选项。binding 保留 DEMO_H01_24，它是本实验的挂接标记。原版载体仍用地图 164 的 H01 局部号 24 和 NPC010.TEX。没有增加新的 ROM 编号。独立事件字典中 31001 走 giveItem，itemId 22，amount 1。31002 是闲聊，0 结束当前分支。邮差结束分支后直接回地图。
- ExperimentalFeatures 在猎人办事处扩展之后安装 CustomNpcInteraction.cs。02064AD4 选择交谈对象，02064B06 调用 0206F570 时核对 LR 02064B0B、R1 编号、R4 实际对象指针、当前地图、创建所有权和 NPCT 指纹。未命中或首次展示失败时交还原查询。成功展示后返回空记录走 02064D62，避免再次弹出原版文字。仅持有本次创建身份的对象可触发，切图或读档会失去身份。
- CommonEvents.Choose → NativeDialogPresentation → GameDialogs 使用 [dialog.rml](../../../ui/res/components/game-dialog/dialog.rml) 和 [theme.rcss](../../../ui/res/components/game-dialog/theme.rcss)。修改样式会影响共用此模板的窗口。CommonEvents.Run 按事件号分派，ItemGift.Confirm 收到确认后在模拟线程调用 NativeGameActions.ChangeItem，读取前后数量和错误。新增业务动作要同步校验与执行器。

### 回归记录

存档 8 的隔离副本使用窗口模式。按键配置改为 F9 后，模拟 SDL F8 没打开面板，F9 打开。通过页面按钮创建，三次 RML 展示返回成功，选项数依次为 3、2、1。NPC-EVENT 日志显示 31001 对 #22 的实际数量从 0 到 1，回到地图仍为 1。取消、闲聊和离开后仍为 0。额外测试先撤销同一节点的所有权，原版 TEXT +3A4C 正常交谈，未发奖。未单独走到室外 163:24 交谈。手柄硬件和长时间跨地图操作待测。开发机记录 build/lab27/npc31.txt、ui31.txt。临时注入已移除。

## 猎人办事处扩展

用 --dev-tools 启动，交谈结束回到地图后按 F8，在[开发者工具](../DeveloperTools/README.md)的「NPC 与字形」查看最近一次交谈。单独开启工具不会写定位文件。若扩展提前接管原版选项入口，可能只有回调与提问，没有选项列表。

显示切换由 CommonEvents.Choose 管理。主菜单 greeting 为 null 时保留原版提问，只有选项使用 RmlUi。自定义问候和支线事件显示正文时，ReplacesPrompt 通知渲染器仅过滤猎人办事处的原版框、名牌、箭头和文字，原版内存不变。退出、取消或回退经 finally 解除。复测时检查支线内没有旧文字、返回主菜单恢复原问候。更换 NPC 前须验证其框和名牌几何与裁剪范围。

先看 [dialogue.json](dialogue.json)。源码示例默认关闭。独立试玩 build/npc-events-play 已开启。修改游戏目录 data/dialogue-events/dialogue.json，保存 UTF-8 并重启。需合并中文版 ChineseMerged，试玩已打开 gameplay.rmi_windowed，高清正文在此模式下不叠加。存档 3 面朝上与办事处交谈。查看日志 NPC-EVENT。

## 定位 NPC 和编辑外观

合并中文版用命令 `mm3.exe --window --autostart --inspect-npc` 启动，交谈后查看 mm3.exe 旁的「最近交谈NPC.txt」，核对时间。NpcInspector.cs 监听 02064AD4 交互中的 0206F570 查询，记录 NPCT 局部索引、回调、flags、TEXT 和捕获到的对白或提问。其他入口不会更新文件，历史记录查日志 NPC-ID。存档 3 猎人办事处 H17_N1，索引 1。存档 8 明奇 H01_MINTI_N3，索引 37。索引不能跨地图单独作为键。查询独立于 enabled 和旧 RMI 开关。旧 JSON 的 inspect 仅兼容解析，不再启用查询。普通启动不会写入或删除既有文件，发布请排除历史诊断文件、日志和调试快捷方式。

猎人菜单问候、支线和确认使用 src/ui/res/components/game-dialog/dialog.rml 与 theme.rcss。试玩打开 gameplay.rmi_windowed 后，其他支持的对白经通用 RmlUi 绘制，未支持的消息回退原版。扩展菜单优先匹配完整指纹。

## 通用事件动作

在 data/dialogue-events/dialogue.json 中替换 events 里的 1003，保留入口选项并同步改其标题。例如


```json
{"id":1003,"text":"住宿恢复全队吗？","action":"rest","amount":32,"options":[]}

```

ItemGift.Confirm 处理动作页，[NativeGameActions.cs](../../NativeGame/Service/NativeGameActions.cs) 提供模拟线程业务接口。动作的 options 必须为空，amount 省略为 1，写操作需确认，完成返回菜单。当前仅适配合并中文版。

| action | 参数 | 实现 |
|---|---|---|
| giveItem / takeItem | itemId 和正数 amount，1 到 99 | ChangeItem 只支持目录类别 8 的单字节恢复道具。02075C14 预检后入袋，02075C50 扣除，扣光后按背包实读判断 |
| hasItem | 同上 | Count 和 Has 查询数量，页面显示足够或不足。复杂条件跳转可在 C# 使用 Has |
| changeMoney | amount 正增负减 | ChangeMoney 调 02075840，0219F768 读回，余额不足或超过有符号整数上限拒绝 |
| heal | position 0 到 3 默认 0，amount 正数 | Heal 参照旅店函数取 0219F7F4 队列，角色基址 021A0BCC，步长 70 十六进制，直接写 +18 当前 HP，封顶 +1A，跳过死亡 |
| rest | amount 为正数总价 | Rest 先扣款再调原版 02076AF8 恢复队伍，包含原版状态处理。无过夜动画、剧情或失败回滚 |

## 写剧情

- enabled 控制整包。改为 false 或移走文件后重启恢复原版。编译时 mm3.csproj 嵌入示例，正式发布前备份外部配置。
- npcs 中 id 是作者定义的唯一 NPC 标识，binding 是连接原版的回调名，当前只接 H17_N1。name 用于扩展窗口标题。greeting 省略或填 null 时保留原版提问，示例已填入问候。填入最多 48 字可覆盖菜单显示期间的问候，不改变菜单出现前的原始台词或 ROM。
- 根 options 可写 1 至 3 项，按顺序插在「没事」之前。每个选项有同级唯一的字符串 id、最多 16 字的 text、非负整数 eventId（0 结束当前分支）。不要把原版结果编号写在这里。
- events 是共享字典的来源。每个事件的 id 必须是唯一正整数，text 是 1 至 256 字的普通文本，可用 JSON 换行。建议每行约 16 个汉字、每页两到三行。options 为空时显示「返回」，有选项时最多 5 项。事件内的 eventId 为 0 表示回到 NPC 主菜单，取消当前事件也返回主菜单。所有跳转都等待新确认，不会自动串行发奖。
- 配置有重复 ID、未知字段、断开的事件引用或越界项时整包回退并记日志。用不同选项引用相同 ID 即可复用事件。示例中 request → 1001 → details → 1002，clue → 1002。改动 1002 的文本，两处都会变。

## 实现

ExperimentalFeatures.Install 在合并中文版中尝试安装。DialogueCatalog.cs 负责模型、解析与校验，HunterOffice.cs 负责绑定与原版返回值，CommonEvents.cs 在模拟线程按确认结果迭代跳转。显示使用 NativeDialogPresentation.TryChoose 与 GameDialogs 的输入会话，复用已有 RmlUi game-dialog。原版提问仍可用 hd-dialog 高清正文。没有更改原版 NPC 模块、RML 模板或 ROM。扩展菜单是替换该次五项选择的 RmlUi 窗口，不写入原版选项数组。

当前地址只验证合并中文版。02064AD4 管理交互作用域，0206F570 返回时核对 LR 02064B0B、NPCT 1、flags 40000017 和回调 H17_N1。0203C160 核对提问 815B16DE 与 LR 0204A3CD。仅在 02045898 的 LR 0204A3E1 且依次读出 F87E235D、617772E7、16704271、8814D7D2、1CDC036B 时接管。选项 0 至 4 原样返回，取消 -1。100 起为本次菜单内部的自定义选项编号，绝不交给原版。绑定不匹配或窗口创建失败时调用原函数。存档恢复、卸栈时不提交新增结果。

## 绑定来源与发道具示例

H17_N1 来自 ROM 的 /xls/npc/pack_data.pak 中 NPCT 记录，单条长 32 字节。运行时 0206F570 返回的记录 +8 是最多 16 字节的回调名。存档 3 的记录索引为 1。hunter-office.h17 才是本项目自定义的 NPC ID。查其他角色时在测试副本打开 gameplay.rmi_windowed_debug 后重启，交谈后查 NATIVE-DIALOG 的「NPC 交互绑定」、提问、选项和返回值。不要按 H17 字面推断地图号。新回调还需对应的适配器。

选项 gift → 事件 1003 → action giveItem → ItemGift.Confirm。空 options 的动作页由处理器创建确认和取消按钮。示例使用 itemId 22 能量胶囊，每次明确确认发 1 个，可以重复领取。没有任务持久化或去重。普通文本事件的 options 为空才直接显示返回。修改剧情内容编辑 JSON，新增业务动作须同时在 DialogueCatalog 校验参数、CommonEvents 分派并编写处理器。

窗口通过 NativeDialogPresentation、GameDialogs 与 C ABI 调用 C++ 的 game-dialog。原生界面负责显示、缩放和传回选择，模拟线程确认后调用重编译入口 FUN_02075C14。合并中文版 R0 为道具 ID，R1 为数量，R2 为 1 先检查、0 提交，检查返回负数时不提交。提交前后用 NativeInventoryService 读恢复栏合计验证。不从绘制或鼠标回调直接写背包。hunter-intel 仍是 Ctrl+I 和设置预览，未参与这个流程。

## 限制和下一步

当前支持分支及下列业务动作，未维护任务状态、战斗或一次性领奖记录。自定义角色入口见上方邮差示例。通用事件目前仍需模拟线程 RecompContext。新增原版 NPC 前先抓取完整调用指纹，勿直接复制地址或仅比较显示名。未验证所有地图是否复用同一回调。扩展菜单与自定义正文使用既有 RmlUi 布局，尚未跟随 hd-dialog 的任意位置，建议使用默认底部位置。


## 以后怎么查其他 NPC？
项目中已经有一部分相关的调试功能。

开启 gameplay.rmi_windowed_debug 后与 NPC 交谈，可以在日志中查看：
[NATIVE-DIALOG] NPC 交互绑定
[NATIVE-DIALOG] 提问 ID
[NATIVE-DIALOG] 选项
[NATIVE-DIALOG] 选项返回
