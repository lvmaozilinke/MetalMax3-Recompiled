# NativeGame 业务接口导航

[即时槽扩展存档与备份恢复](SaveExtensions/README.md)

合并中文版单机调试见[开发者工具](../Experimental/DeveloperTools/README.md)。默认关闭，用 --window --autostart --dev-tools 启动，在地图自由行动时按 F8。仅另加 --inspect-npc 才写最近交谈NPC.txt。

目标是把已经验证的游戏行为沉淀为 C# 服务，让剧情作者只处理角色、事件和资源 ID。原版内部函数按业务需要逐个适配。当前以合并中文版为验证目标，运行入口在 Program.cs 和 Experimental/ExperimentalFeatures.cs。

## 先从哪里看

- [Service/README.md](Service/README.md) 记录可调用接口、线程、返回值、原版位置及验证范围。Entity 保存数据结构，Resources 保存已提取的静态目录。
- [对话事件](../Experimental/DialogueEvents/README.md) 负责作者定义、确认、取消和分支。C++ RmlUi 负责显示和输入，业务写操作交由模拟线程执行。尚未给换装与传送添加 JSON 动作。
- NativeEncounterCatalog.cs 读取敌人、地图、编队、背景和掉落索引。EncounterParty.cs 校验敌人组，NativeEncounterLauncher.cs 请求原版战斗。已有索引可作为原版内容引用表。
- [交接记录](../../../docs/research/dialog-display/HANDOFF.md) 包含实测记录、限制和下一步。开发版本先备份配置及 saves，在独立副本中载入已有槽位。不要把测试指令编进发布程序。

## 常用入口

- [人物、异常、抗性和换装](Service/README.Player.md)
- [地图、落点、队形、朝向和传送](Service/README.Map.md)
- [长期计划](Plans/README.md) 和 [内容包与存档设计](Plans/Extensions.md)

[地图 NPC 浏览器](Service/README.Npc.md) 支持单机 F8 查询原始配置、对象坐标、模型参数、回调和候选台词。
