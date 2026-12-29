# 实验性功能回归

运行 dotnet run --project tools/Experimental.Tests -c Release -- --mmfx 可单独检查战斗特效。TestBattleEffects 覆盖角色、特技和动作筛选、延迟、持续帧数与出战清理。专项入口还检查姿势替换的事件保留和临时字段恢复。可设置 MMFX_SAMPLE 为编辑器默认示例包路径，验证其 24 帧动画在 48 个游戏帧内播完。完整套件中 EnemyHpPct 的偏移与设置布局检查统一为 700，688 为 SubjobDedup。

测试项目使用 net10.0-windows 以匹配宿主的 Windows 桌面框架依赖。Program.cs 的 TestSkillOwnership 直接调用战斗回调，检查右键切入、长按和松开不翻页、左键返回主职及再次进入。生成的 ARM9 是否实际调用这些回调由根目录 build.ps1 单独检查。

使用 .NET 10 和已生成的 ARM9、ARM7 项目，在仓库根运行 dotnet run --project tools/Experimental.Tests -c Release。Program.cs 在独立进程用合成内存与临时文件测试宿主，不需要玩家存档。失败时按 Check 的消息定位断言。

TestSubjobs 覆盖配置和存档包。TestSkillOwnership 在最后安装合并版副职业钩子，以合成技能表验证同职业、不同职业、被动门槛、同 ID 指令与次数归属。原版地址和实机测试边界见 [副职业文档](../../src/host/Experimental/SoldierTrial/README.md#六职业核对与职业排重)。改变 UI 配置字段时同步修改 Program.cs 的结构大小与偏移检查。

战车回归在 TestSkillOwnership 的 Execute 中先选副职，再模拟战斗记录 +0x32 接收技能 ID、+0x2E 改成武器指令。检查主职有次数、耗尽和无同招时都只扣副职，并检查主职选择回到原版。测试使用合成记录，不执行战车伤害或装甲计算。

## 战斗调试回归

Program.cs 用合成单敌初始化函数验证设置往返、联机保护、固定 HP、四项倍率、低血量与实时 HUD。无需 ROM。实际入场及显示验证见 [BattleDebug 计划](../../src/host/Experimental/BattleDebug/PLAN.md)。

扩展 HP 测试覆盖原始半字、65536、百万与 9999999、分裂复制、读档、槽位复用、HUD 以及 FUN_0208B540 的治疗上限。测试依赖重编译项目生成的 BattleHp 副本。

多周目用例覆盖星数门槛与继承、配置解析和怪物优先级、三槽及快照扩展、其他模块保留、调试覆盖、HP 封顶及 716 字节 UI 布局。标题交互实测见 [BattleDebug 计划](../../src/host/Experimental/BattleDebug/PLAN.md)。

选档预览测试覆盖零星留白、旧星档默认普通、未解锁档位回退以及按已保存难度显示简称。

倍率覆盖与分类优先级使用独立的测试倍率，修改 difficulty.json 的平衡数值不影响这两项断言。

选档标签位置测试覆盖原版 4:3 上屏、左右各扩展 32 和 64 像素及非零窗口坐标。开窗淡入需通过游戏画面验证。
选档简称测试覆盖 ShortName 解析、空白回退、保留菜单全名及零星隐藏。
攻防速倍率用例覆盖 50 倍、500 倍和 65535 倍的 INI、原生设置往返、难度 JSON、越界校验与入场封顶。
MMFX 专项同时验证跨动作选帧的次序、原事件保留和纯人物动作包不显示叠加层。
专项入口 --mmfx 检查 PNG 姿势的分部标记、保留影子、事件时长、混排和恢复。MMFX_SPRITE_SAMPLE 可指向主角 0 技能 7 原动作 33 首帧为非空自定义 PNG 的包。
设置 MMFX_TYPHOON_SAMPLE 为主角使用男摔跤手台风猛烈削的跨职业包时，--mmfx 逐帧验证 54 与 97 借用 11 的画面覆盖、三段和四段命中事件及待机恢复。
专项测试可用 MMFX_GROUP_SAMPLES 指向含 roles.mmfx（角色 2、3、5 使用男艺术家技能 46 原动作）和 all.mmfx（全员使用男艺术家技能 49 原动作）的目录，检查多选角色过滤、附加动作和个人覆盖。
