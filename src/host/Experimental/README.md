# 实验性功能开发指南

[MMFX 战斗特效](BattleEffects/README.md) 在合并中文版单机启动时读取 data/battle_effects/*.mmfx，按角色、技能和动作号播放上屏特效，不依赖副职业开关。

合并中文版单机调试见[开发者工具](DeveloperTools/README.md)。默认关闭，用 --window --autostart --dev-tools 启动，在地图自由行动时按 F8。仅另加 --inspect-npc 才写最近交谈NPC.txt。

[NPC 对话与通用事件](DialogueEvents/README.md)读取 data/dialogue-events/dialogue.json，默认关闭。合并中文版的猎人办事处示例通过已验证的交互绑定扩展菜单，复用 RmlUi 输入会话。可与 gameplay.rmi_windowed 同时启用。猎人扩展匹配成功时接收该次菜单，其他消息沿用原来的通用处理与回退。

[高清文字渲染](HdDialogText/README.md) 由 Program 单独安装，随 Vulkan 提交原版 BG2 正文的高清字形。它与 [只读画布探针](DialogRenderProbe/README.md) 分开，玩家版无需启用探针。

本目录管理由 PC 宿主挂载的游戏逻辑补丁。新增功能时，先看 [ExperimentalFeatures.cs](ExperimentalFeatures.cs)，再按生效时机选择参考实现。配置保存在运行目录的 `data/settings.ini`。

| 设置页功能 | 配置键 | 生效时机 | 实现 |
| --- | --- | --- | --- |
| 敌人血量 | `display.enemy_hp_scope`、`display.enemy_hp_style` | 即时 | [EnemyHp.cs](EnemyHp.cs) |
| 遇敌率优化 | `gameplay.encounter_rate_opt` | 即时 | [EncounterRate.cs](EncounterRate.cs) |
| 图鉴诱敌（调查图鉴、赏金首） | `gameplay.guide_encounter`、`gameplay.bounty_encounter`、`gameplay.guide_encounter_mix_neighbors`、`gameplay.guide_encounter_max_enemies` | 即时 | [EncounterLure/GuideEncounter.cs](EncounterLure/GuideEncounter.cs) |
| 战车菜单：Y 切换，SELECT 整理 | `gameplay.tank_menu_y_switch` | 重启游戏后 | [TankMenuSwitch.cs](TankMenu/TankMenuSwitch.cs) |
| 战斗调试：敌人入场 HP 覆盖 | `battle.enemy_hp_override` | 即时（只对之后入场的敌人生效） | [BattleDebug/EnemyEntryStats.cs](BattleDebug/EnemyEntryStats.cs) |
| 战斗调试：四项入场倍率、实时属性表 | battle.enemy_{hp,attack,defense,speed}_pct、battle.enemy_stats_hud | 倍率仅新入场，表即时 | [说明](BattleDebug/README.md) · [计划](BattleDebug/PLAN.md) |
| 战斗调试：敌方伤害倍率 | `battle.enemy_damage_multiplier` | 即时 | [BattleDebug/EnemyDamageMultiplier.cs](BattleDebug/EnemyDamageMultiplier.cs) |
| 变身优化（变身可控） | `battle.transform_control` | 即时 | [BattleTransformControl.cs](BattleTransformControl.cs) |

同一设置页中的“战斗场景玩家信息布局优化”使用 `display.battle_hud_split`，由 [FrameRenderer.cs](../../../runtime/NDSRenderer/FrameRenderer.cs) 处理。纯显示功能可以沿用渲染器的设置流程。

## 开关何时生效

[Program.cs](../Program.cs) 负责调用以下三个入口。

1. **启动器显示前**，`new ExperimentalFeatures(_settings)` 保存需要重启的开关值，并初始化即时设置。
2. **游戏启动前**，宿主确认 ROM 有效后调用 `experiments.Install(Game.GetValidatedRomHash(GameId))`，根据实际 ROM 选择地址和资源。挂载完成后才调用 `Game.Start`。
3. **用户修改设置时**，宿主从原生 UI 读回设置、写入配置文件，再调用 `ExperimentalFeatures.ApplyLiveSettings`。这里只更新允许即时生效的选项。

### 即时生效：遇敌率优化

合并版已包含低遇敌曲线，所以即使开关关闭，宿主也需要挂载 `EXT_FUN_01F20400`。关闭时直接传递原始判定值，开启时调用合并版内置函数。判定值不超过 4 时保持原值，超过 4 时按 `4 + (原值 - 4) / 8` 计算，除法向下取整。这个开关不改变遇敌判定间隔。

UI 线程更新 `EncounterRate.Enabled`，ARM9 线程在下一次判定时读取该值。切换开关无需重新注册函数。

### 重启生效：战车菜单

启动时开关为开启状态，且 ROM 和图块资源匹配时，才安装战车菜单钩子。Y 在战车装备和道具列表之间切换，SELECT 整理道具。选择“稍后重启”时，本进程继续沿用启动时的状态，即使此时仍停留在启动器。

| 多人载具 | `gameplay.vehicle_passengers` | 重启游戏后（**默认开启**，可手动关闭） | [载具共乘交接](VehiclePassengers/README.md) |
| └ 允许狗上车 | `gameplay.allow_dog_vehicle` | 重启游戏后（**默认关闭**，需自行打开） | 设置页「多人载具」右侧详情 |
| └ 各车座位上限 | `gameplay.vehicle_seat_limits` | 重启游戏后（默认 4，1~4） | 设置页「多人载具」右侧详情 |
| 文件 | 职责 |
| --- | --- |
| [TankMenuLayout.cs](TankMenu/TankMenuLayout.cs) | 按 ROM 哈希选择菜单地址、调用点返回地址、显存位置和资源名 |
| [TankMenuSwitch.cs](TankMenu/TankMenuSwitch.cs) | 安装钩子、处理按键、恢复战车和光标位置 |
| [TankMenuPrompts.cs](TankMenu/TankMenuPrompts.cs) | 加载提示图块，更新下屏提示，清理本功能占用的格子 |
| [Resources](TankMenu/Resources/) | 存放游戏内提示图块，由 [mm3.csproj](../mm3.csproj) 嵌入宿主程序集 |

## 战斗调试（Battle Debug）

「系统设置 → 调试」页里的「战斗调试」分组，入场属性只影响之后生成的敌人，实时表与伤害倍率即时生效，联机时强制停用。

### 战斗对象表

战斗对象表基址 `0x021A5EE8`，每个对象 `0xB0` 字节。槽位 0..6 属我方、7..16 属敌方（与 `EnemyHp.cs` 的判定一致）。关键字段：

| 偏移 | 含义 |
| --- | --- |
| `+0x02` | 怪物编号（`-1` 表示空槽） |
| `+0x06` | 已激活标记 |
| `+0x0D` | 类型：0 = 人类、2 = 我方载具、3 = 敌方 |
| `+0x0E` | 阵营标记（敌方为 1） |
| `+0x3A` | 防御池 |
| `+0x3C` | 装甲百分比 |
| `+0x48` / `+0x4A` | 当前 HP / 最大 HP |
| `+0x4C` / `+0x4E` | 当前 SP / 最大 SP |
| `+0x50` / `+0x52` | SP 恢复量 |

战斗状态结构基址 `0x021A5C98`：`+0x2C` 伤害类型、`+0x30` 伤害值、`+0x34` 技能效果百分比、`+0x64` 受击者槽位、`+0x68` 攻击方槽位。

### 槽位解析

`FUN_02087808(slot)` 读 `entry[slot].+0x0D`，为 1 或 2（载具类）时把槽位减 4，换成对应的人类序号。战车战斗里战斗状态的 `+0x64` 存的是载具槽位（4/5/6），而 HP 写在原始槽位上、SP 写在解析后的槽位上，按需分别处理。

### 敌人入场 HP 覆盖

FUN_02087920 正常返回后仅对该敌人缩放属性。固定 HP 同时覆盖当前与最大值，优先于 HP 百分比。读入战斗中的即时存档不会重跑初始化，快照血量原样保留。

敌人 HP 原生字段仍为 u16。超过 65535 时由 EnemyHealth 维护真实血量，入场固定值上限为 9,999,999。详见 [扩展血量说明](BattleDebug/README.md)。

## 变身优化（变身可控）

变身后原版会给战斗对象加上 bit30「迷失自我」，导致指令菜单被跳过。开启 `battle.transform_control` 后：

- 多拉姆坎变身后可下指令。手部武器和原有特技暂存，解除变身或结束战斗后恢复。
- 变身期间显示裂钢爪、AT斩击、猎人杀手和咆哮。四招使用原版特技数据，每次变身各从 99 次开始。第五格是「解除变身」。特技配置接口和「解除变身」的实现见[战斗特技](../../../docs/战斗特技.md)。
- 变身期间拒绝上车，可以下车。
- 「战斗优化」详情中的「原版自动解除变身」默认关闭。开启后恢复原版自动解除判定和自动解除时的低 HP 效果。关闭时，可用特技手动解除，也可维持到战斗结束。
- 「手动解除扣除最大 HP」默认 0%，菜单按 10% 递增直到 90%，最后一档为 99%。从当前 HP 减去最大 HP × 所选比例，向下取整，存活时最低保留 1 HP。自动解除沿用原版扣血。

### 敌方伤害倍率

伤害结算是 `FUN_0208A268`。战斗状态 `+0x30` 存的是**减伤前**的原始伤害，原版流程是「`+0x30` × (100 − 装甲%) / 100 → 防御池吸收 → 从受击者 `+0x48` 扣掉 → 0x0208A70A 写回」，最后才做死亡与强制退车判定。伤害有两条来源：

- **路径 A**：`+0x30` 非 0，原版直接取用（0x0208A482 分支）。在函数入口按倍率放大这个值，原版护甲、防御池、部件损坏、强制退车全部作用在放大后的数值上，流程不变。
- **路径 B**：`+0x30` 为 0，原版走 0x0208A422 之后的兜底分支（查表 `0x020F01D8` 重算伤害）。这个值在函数内部算出来，入口放大不到，改为在函数返回后按实际掉血量补扣差额。

战车 SP 在 `FUN_0208BCA8` 内部的 0x0208C8DC 处扣（`SP = SP + SP * percent / 100`），该函数体量太大无法从内部挂钩，改为在它返回前后对比我方 0..6 号槽的 SP，把实际扣除量按倍率补扣。

设 `MM3_BATTLE_DEBUG_TRACE=1` 可以在日志里看到每次放大的原始值与结果（`BATTLEDBG` 前缀）。

## 新增一个实验性开关

1. **实现功能。** 简单功能可直接放在本目录。涉及多组地址、资源或多个钩子时，参考 `TankMenu/` 拆分。重新编译 ROM 会覆盖 `build/recompiled/` 下的生成代码，避免直接在其中修改。
2. **保存配置。** 在 [Settings.cs](../Settings.cs) 增加属性和默认值，补齐 `Load`、`Save`、`ToNative` 和 `FromNative`。确认旧配置缺少新字段时仍能启动。
3. **同步 C# 和 C++。** 在 [UiBridge.cs](../UiBridge.cs) 与 [mm3_ui_api.h](../../ui/src/mm3_ui_api.h) 的 `Mm3UiSettings` 末尾按相同顺序追加字段。布尔开关沿用 C# `int` 和 C++ `int32_t`，用 0、1 表示。重新构建原生 UI 和宿主，确保运行目录中的 `mm3_ui.dll` 与宿主匹配。
4. **添加界面。** 在 [settings_window.cpp](../../ui/src/settings_window.cpp) 的 `build_experimental_tab` 中添加开关，使用 `i18n::pick` 提供简中、繁中、英文和日文说明。需要重启时，在 [settings_window.hpp](../../ui/src/settings_window.hpp) 增加初始值字段，并同步更新 `snapshot_restart_settings` 和 `hide` 中的 `needsRestart` 条件。调试类开关放在「系统设置 → 调试」页的 `build_debug_tab` 里，与「常用调试操作」并列分组，不另套一层「游戏内操作」。
5. **接入挂载入口。** 在 `ExperimentalFeatures.Install` 注册功能。即时开关通过 `ApplyLiveSettings` 更新，重启开关在构造时保存初始值。避免在每次设置变化时重复包装同一个函数。
6. **补充测试。** 验证默认状态、启用、关闭，以及对现有功能和存档的影响。将可重复验证的逻辑加入 [Experimental.Tests](../../../tools/Experimental.Tests/Program.cs)。

## ROM 适配与存档兼容

- **以游戏数据识别版本。** [RomVersions.cs](../RomVersions.cs) 集中定义已知哈希，[Game.cs](../../../runtime/LibRecomp/Game.cs) 缓存校验结果。切换 UI 语言不会改变 ROM 地址。战车菜单目前只匹配中文合并版和中文联机修复底包，未知版本跳过挂载。
- **新增英文或日文 ROM 支持时**，先确认对应版本可正常重编译并启动，再核对生成函数、Thumb 返回地址最低位、菜单状态编号和显存映射。补齐对应布局和提示资源后再加入 `ForRom`。当前图块格式为两行，每行 25 块，每块 32 字节，共 1600 字节。
- **保护调用上下文。** 共享函数要核对具体调用点。原函数可能改变 `R14`，应在调用前记录匹配结果。原函数返回后，若 `Recomp.IsUnwinding` 为真，跳过额外的菜单处理。
- **检查内存占用。** 中文战车菜单使用 `0x020F0D68–0x020F0D6F` 保存切换中的光标和战车状态，这些字节会随即时存档恢复。新增功能或适配其他 ROM 时，先确认暂存区没有重叠。
- **按需刷新提示。** `Memory.PeekVramPage` 返回当前映射页的只读视图，不要跨帧保存它。写入仍使用模拟器的显存写接口，以便渲染器追踪变化。读档或游戏重绘后应能恢复被覆盖的提示。

## 验证

在仓库根目录使用 .NET 10 SDK 运行。首次构建先按[项目说明](../../../README.md)准备与 ROM 匹配的 ARM9、ARM7 重编译代码。实验性功能测试引用宿主工程，运行时使用合成数据，不读取玩家存档。

```powershell
dotnet run --project tools/Experimental.Tests -c Release
dotnet run --project tools/LibRecomp.Tests -c Release
```

两组测试成功时都会输出 `ALL PASS`。自动化测试覆盖 ROM 校验缓存、开关生效时机、遇敌曲线、战车列表切换、光标恢复及提示图块的重绘和清理。

敌人血量默认开启（全部敌人、血条和数值），仅当前下指令的角色拥有「猎人之眼」并选择单体敌人时显示。只靠装备显示奖励信息不会触发血条。范围按 0–3 对应关闭、全部、仅 Boss、仅小怪，样式按 0–2 对应血条和数值、仅血条、仅数值。按怪物类别的最低位区分 Boss，不按 HP 高低判断。每帧从光标读取目标槽位，切换或取消选择时不会沿用上一个目标。移植其他 ROM 时需要核对光标调用地址和战斗数据布局。

实际游戏验收时，建议在独立存档目录中检查以下行为。

- 在启动器中修改战车菜单开关并选择稍后重启，当次游戏保持原行为。重启后确认配置生效，再关闭并重启确认恢复。
- 在战车装备、道具和背包入口分别验证 Y、SELECT 和光标位置。角色道具页不应误切换到战车菜单。
- 在菜单中即时保存、读取并离开页面，检查提示是否恢复、退出后是否残留。

[第三十一阶段的邮差实验](DialogueEvents/README.md)随合并中文版 --dev-tools 启用，使用既有 game-dialog 和通用事件。按键设置中的「开发者工具」支持键盘和手柄，默认 F8，仍需 --dev-tools。与即时读档共用 F8 时开发模式优先打开工具。改成 F9 后 F8 可恢复读档。普通启动不占用读档键。配置位于 settings.ini 的 controls.scancode.developertools 和 controls.pad.developertools。

[自定义 NPC 注册器](DialogueEvents/README.md)随 --dev-tools 扫描 data/extensions。存档 8 自动载入邮差与向导，F8 自定义 NPC 页可编辑。

## 战斗节奏

[BattleTempo](BattleTempo/README.md) 提供「实验性功能 → 战斗加速」中的行动间隔、战斗动画和战报速度。相邻队员在步行普攻期间可提前起手，动画可在原速与 2× 之间切换。ExperimentalFeatures.Install 注册中文合并版 ARM9 钩子，ApplyLiveSettings 实时设置三项参数，联机时禁用。进战等待的独立启动脚本不影响回合内设置。ROM 地址、调试日志和待验证范围见包内说明。

### 战斗结算优化

[BattleSettlement](BattleSettlement/README.md) 由 ExperimentalFeatures 安装。合并中文版单机可选启用，保留原版升级与物品发放，集中显示累计成长和战利品。

[全队人类六职业测试](SoldierTrial/README.md)仅合并中文版单机可用，在实验性功能开启副职业并重启后所有人类独立成长，狗除外。战斗特技用左右或 L/R，强度和地图特技用左右切页，强度的特技下方可选副职业。旅店同时补充当前副职次数。
六职业动作见 [MotionMapping.cs](SoldierTrial/MotionMapping.cs)。成长模式自动启用记忆中心三档完整包和即时槽的独立配对。

副职业二级设置的职业排重由 ExperimentalFeatures 构造时读取，重启后生效。EnemyHp.cs 在主职未找到猎人之眼时查询同一角色的副职。合并版地址、验证入口与限制见 [SoldierTrial](SoldierTrial/README.md#六职业核对与职业排重)。


### 摩托特技（实验性）

ExperimentalFeatures 根据 battle.bike_skills 同步开关，默认关闭，联机禁用。按技能编号判断，副职业习得也适用。在单机战斗优化中开启后，用摩托测试挑衅稻草人、速攻、大吼、双重攻击、疯狂投掷和全力打击，并对照步行、普通战车和次数耗尽的情况。完整回合效果仍待实机验证。

[废铁分装](ScrapTransfer/README.md) 在合并中文版单机的战车道具交换中按重量拆分、跨车移动或合并普通废铁，默认关闭。

[多周目难度设置](NgDifficulty/README.md) 在合并中文版单机启动时读取 experimental.ng_difficulty 和 data/difficulty.json。标题按原版星数解锁，记忆中心分槽保存，BattleDebug 可覆盖敌人入场倍率。

## 战斗当前角色高亮

实验性插件 → 生活质量更新 → 战斗当前角色高亮，默认关闭。也可在 data/settings.ini 设置 `battle.actor_highlight = true`。只读游戏状态，无需重启游戏或修改存档。

ExperimentalFeatures 按 ChineseMerged / ChineseBase 版本启用地址读取。Program 提交画面时调用 BattleActorHighlight.CurrentSlot。战斗结构 0x021A5C98 的 +0x28 为 3 时读取 +0x18 行动者，按 0x021A5EE8 + 槽号 × 0xB0 的 +6 检查活跃位。菜单 0x021A47F0 的 +0x48、+0x78 应为 1、4，+0x50 排除空闲及已提交的 0xBE。直接从指令菜单读档也能判断，不依赖进战斗事件。返回 -1 隐藏边框。

调试时在指令栏读档，确认首人亮起、提交后切到下一人、行动时消失。当前验证了槽位 1 的普通双屏布局，拆分 HUD、变身和特殊子菜单仍需实机复核。位置见 FrameRenderer.ActorBounds，颜色和周期见 UI 的 host.cpp。

生活质量更新中的高亮颜色按金、红、绿、蓝、紫、白、青、自定义 RGB 循环，对应 battle.actor_color 的 0–7。修改任一 RGB 滑块会自动选择自定义，battle.actor_red、battle.actor_green、battle.actor_blue 范围均为 0–255。切换预设会保留自定义数值。battle.actor_speed 为 0–200%，0 常亮，默认 100% 每秒一次。battle.actor_width 为 50–200%，默认 100%，按角色框高度换算并取整，最细 1 像素。用槽位 1 确认了自定义常亮和紫色预设，并验证了设置保存与重载。

## 扩展战斗指令

生活质量更新 → 扩展战斗指令由宿主管理主栏、武器、特殊炮弹、特技与道具的选择和分页，以及防御和保护结算，RmlUi 显示预览、列表与「其他」菜单。开关独立于角色高亮，地址、输入与验证范围见 [BattleCommands](BattleCommands/README.md)。
