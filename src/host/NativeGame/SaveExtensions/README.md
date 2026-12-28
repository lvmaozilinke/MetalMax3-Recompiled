# 即时槽扩展存档

## dev.npcs v1

合并中文版 --dev-tools 下由 Program 在 SaveExtensions.Begin 后注册 [CustomNpcSnapshot.cs](../../Experimental/DialogueEvents/CustomNpcSnapshot.cs)。保存时只采集本场景已认领的自定义 NPC，字段为字符串 Id、Map、Local、Node 和当前外观 Model。只有配对快照通过 ROM 和快照摘要检查后才暂存，第一次安全地图回调再校验配置、场景节点、分配头及地图定义。记录中的地址只用于比较，不直接解引用。

迁移即时槽时请一起复制同名 .mm3state.extensions.json。旧档缺少模块或配置变动时，不按编号猜测身份，已有对象需切图重建。已回收的 autoSpawn 角色可能按进图规则重新创建。此模块不保存永久任务进度，不修改 .sav。

宿主为 C# 功能包保存可序列化的数据。原版 EEPROM 和双 CPU 快照布局保持原样。只覆盖 SaveSlots.SaveState 生成的即时槽，未接入记忆中心、联机、调试原始内存导出。无需单独命令行开关。普通启动仍可透传未启用模块，开发工具模块只在 --dev-tools 和合并中文版下注册。

## 文件与恢复

- 当前快照 slot3.mm3state，对应 slot3.mm3state.extensions.json。复制或重命名时同步处理两者。普通空槽首次保存可以没有 JSON。
- 覆盖前保留 slot3.mm3state.bak 和对应的 slot3.mm3state.bak.extensions.json。未使用扩展时备份可能只有快照。删除槽位时删除当前配对，保留上次备份。用 mm3.exe --window --autostart --load-state data/saves/slots/slot3.mm3state.bak 启动上一代，需要开发功能再加 --dev-tools。建议先保存到空槽验证。
- 配对 JSON 的 Schema 当前为 1，Rom 为运行时识别的 ROM 版本，Snapshot 为快照 SHA-256，Modules 按稳定模块名存 Version 和 Data。摘要用于配对，不能鉴别外部文件来源。
- 覆盖时先备份旧代次，再写新扩展，最后切换快照。每个文件经同目录临时文件、Flush(true)、替换。若扩展已更新而快照仍旧，仅当备份扩展与当前快照匹配时才回退。版本过高、内容损坏等错误会清空模块运行态并阻止本次即时保存，查看日志 SAVE-EXT 并加载可用的完整配对。首次写入若中断可能遗留孤立 JSON，备份后移出槽位目录再试。未做物理掉电测试。
- 缺少新 JSON 时兼容同目录 dev-skills-摘要.json，下一次保存转成模块，旧文件不删除。新旧文件都不存在时按无扩展旧档初始化，无法判断是否人为漏复制。未知模块随下一次保存转存，不执行内容。

## 开发接入

SaveExtensions.cs 管理注册、校验、迁移入口和配对写入。Program.cs 在启动模拟线程前调用 Begin、注册、Restore。每次重建游戏都重新注册。模块使用独立 ID，下面是示意代码。

~~~csharp
SaveExtensions.Register("example.quest", 1,
    () => JsonSerializer.SerializeToElement(progress),
    () => progress = 0,
    (version, data) => progress = data.GetInt32());
~~~

Restore 委托负责验证数据并迁移可识别的旧版本，无法迁移时抛 InvalidDataException。Reset 须可重复执行。模块只存稳定 ID 和纯数据，不保存指针、委托、窗口。SaveSlots 在主线程捕获快照、复查自由行动后调用 Commit。当前注册的开发模块只经宿主提交操作，新的后台写入者需要另行同步，不可假设任意模拟线程对象与快照一起冻结。

[独立测试](../../../../tools/SaveExtensionChecks/README.md)可在没有 ROM 的环境检查版本兼容、槽位隔离和提交中断。实际读档路径含 --load-state、--state-load 和进程内重载，当前回归实测了 --load-state 和 --state-load。
合并中文版副职业成长测试在实验性功能开启副职业并重启或使用旧版成长调试入口时注册 [mm3.subjobs](../../Experimental/SoldierTrial/Snapshot.cs) 版本 1。仅保存自由行动时稳定的职业选择、等级、经验和次数。校验后的数据在 MachineState 恢复角色状态时应用，未开启时沿用宿主保留未知模块的规则。

## 记忆中心完整包

新增 RecordExtensions.cs，独立管理正式三槽模块。版本迁移、禁用透传、双注册示例与回归见[完整存档与功能模块接入指南](SavePackages.md)。
