# 即时槽扩展存档

## dev.npcs v1

合并中文版 --dev-tools 下由 Program 在 SaveExtensions.Begin 后注册 [CustomNpcSnapshot.cs](../../Experimental/DialogueEvents/CustomNpcSnapshot.cs)。保存时只采集本场景已认领的自定义 NPC，字段为字符串 Id、Map、Local、Node 和当前外观 Model。只有配对快照通过 ROM 和快照摘要检查后才暂存，第一次安全地图回调再校验配置、场景节点、分配头及地图定义。记录中的地址只用于比较，不直接解引用。

旧版即时槽迁移时仍需同名 .mm3state.extensions.json。旧档缺少模块或配置变动时，不按编号猜测身份，已有对象需切图重建。已回收的 autoSpawn 角色可能按进图规则重新创建。此模块不保存永久任务进度，不修改 .sav。

宿主为 C# 功能包保存可序列化的数据。原版 EEPROM 和双 CPU 快照布局保持原样。覆盖 SaveSlots.SaveState 即时槽和 SaveStateToPath 战前快照，未接入记忆中心、联机、调试原始内存导出。无需单独命令行开关。普通启动仍可透传未启用模块，开发工具模块只在 --dev-tools 和合并中文版下注册。

## 文件与恢复

- 新版只需复制 slot3.mm3state。槽位截图 PNG 仍独立保存。旧版程序无法打开 v6 包。旧 v5 快照仍可配合原 .extensions.json 读取，无配对文件时兼容 dev-skills-摘要.json 或按空扩展处理。
- SaveExtensions.CapturePackage 将 Schema 1 的 JSON 与原 v5 快照交给 LibRecomp.Savestate.Pack。Rom 标识 ROM，Snapshot 是裸快照 SHA-256，Modules 保存每个模块的 Version 和 Data。整包摘要用于检查损坏，不能鉴别来源。未识别 ROM 且无模块时保留裸格式。
- Commit 覆盖已有槽位前先写独立 .mm3state.bak，再写主文件，两次均用同目录临时文件刷盘替换。旧配对在备份时合并，两代提交成功后清理旧配对文件。旧版提交中断时仍按摘要尝试备份 JSON。不会批量迁移。战前快照不走槽位备份流程。
- 用 mm3.exe --window --autostart --load-state data/saves/slots/slot3.mm3state.bak 回读上一代。内嵌数据优先，未知模块透传。包损坏时拒绝加载，扩展版本过高或解析失败时重置模块并阻止覆盖，查看 SAVE-EXT 日志。未做物理掉电测试。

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
