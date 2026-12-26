# 特技目录、扩展槽与睡眠

## 中文版特技数据

在仓库根目录运行 python tools/export_skill_catalog.py build/dialog-pages/data/mm3.nds。脚本校验合并版 ROM，使用 [NativeGlyphMap.json](../Resources/NativeGlyphMap.json) 解码 xls/data/pack_data.pak 中 SKILL_TABLE.NAM 的名称，生成 [NativeSkillCatalog.json](../Resources/NativeSkillCatalog.json)。重新构建宿主使嵌入资源生效。

NativeSkillService.All 返回 76 条，NativeSkillService.Find(68) 返回裂钢爪。表始于 ARM9 0x020E6D48，记录长度 14。0 为占位，ID 1–76 包含变身和特殊行动，不能推断每个角色都能使用。Text 是名称偏移，Action 是入口行动 ID。Level、Flag、Base、Step 是 +4 到 +7 的字节，Raw 是整条十六进制记录。Flag 及其他未解码字段保留原值。行动分派、伤害公式、职业资格与说明文案不属于这张表。

FUN_02076AA4 对 Step 为 0 的记录返回 0，否则按 Base + (角色等级 - Level) / Step 计算，上限 99。显示时调用原版函数。Level 是计算参数，不保证等同于学习条件。开发模式可通过 EditorRows.cs 按角色、槽位、技能指定上限。

## 原版与后备

合并版角色记录 0x021A0BCC + 0x70 × 角色 ID，从 +0x3A 开始为九组 ID 和剩余次数。BattleSkillSlots 仍只读写九格。SkillReserve.cs 的第 10–20 格只在宿主管理，exchange 同时交换 ID、次数与上限。第 10 格在宿主中的索引为 9。原版旅店只补充出战栏。用法及即时存档扩展见[开发工具](../../Experimental/DeveloperTools/README.md)。

## 旅店

- NativeGameActions.Rest(ctx, price) 扣钱并调用 02076AF8 恢复存活成员，无演出。
- NativeInnService.Sleep(ctx) 仅在 NativeFieldService.TrySchedule 的模拟线程回调执行，返回是否正常结束。免费，期间地图输入不可用，不能保存。调用方应先释放交互窗口。
- 原版脚本 020661B4 以 (0,0,0,1,0) 调用 0203C5FC，再经 02024758 淡入。默认 020E3110 的 +6 是 30，随机分支可能打开额外剧情对话。BedNeru 的 0203CCB8 另走床铺分支。开发演出沿用普通路径的音画和恢复函数，跳过随机分支和脚本回调。020CCD14 读取背景声，020CCD44 渐弱，02024700 双屏淡出，02076AF8 恢复，020CCAA0 播放 0x3A，020249A8 与 020CCC2C 等待结束，020CCCA0 恢复背景声，02024758 淡入。没有引入外部音频。
