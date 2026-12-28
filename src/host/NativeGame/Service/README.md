# NativeGame Service 层接口文档

## 第三十五阶段　按地图分配 NPC 编号

见[服务、落点诊断与测试范围](README.Npc.md)和[可复制的五图配置](../../Experimental/DialogueEvents/extensions/README.md)。FirstExtra(map) 返回候选起点，0 表示关闭。每张地图最多注册 10 人，#164 的旧版载体也计算在内。

合并中文版单机调试见[开发者工具](../../Experimental/DeveloperTools/README.md)。默认关闭，用 --window --autostart --dev-tools 启动，在地图自由行动时按 F8。仅另加 --inspect-npc 才写最近交谈NPC.txt。

[特技数据库、后备栏与旅店演出](README.Skills.md) 记录原版地址、调用条件和数据导出流程。

[战车工坊、底盘路线、部件改造、星级、双引擎、特殊弹药及停放查询](README.Vehicle.md)

本目录是 `MetalMax3.NativeGame` 的业务数据访问层（Service 层），所有方法均为静态方法，
查询服务读取主存或即时存档，业务动作在模拟线程操作运行中的游戏。两者均不依赖 UI。

## 文档索引

| 文档 | 服务类 | 内容 |
| --- | --- | --- |
| [README.Item.md](README.Item.md) | `NativeInventoryService` | 背包四类道具（恢复 / 战斗 / 特殊 / 装备） |
| [README.Vehicle.md](README.Vehicle.md) | `NativeVehicleService` | 可见战车、9 个装备槽、容量道具、炮弹 |
| 本文档 | `NativeGameMemory` / `NativeGlyphMap` | 主存访问与字库解码等基础能力 |
| [NativeGameActions.cs](NativeGameActions.cs) | NativeGameActions | 恢复道具、余额、队员 HP 和住宿 |
| [README.Map.md](README.Map.md) | NativeMapService / NativeFieldService | 地图入口、朝向、队伍和传送 |
| [README.Player.md](README.Player.md) | NativePlayerService / NativeEquipmentService | 人物属性、抗性、异常和换装 |
| [../Plans/README.md](../Plans/README.md) | NativeGame 长期计划 | 内容包、敌人、NPC、任务和扩展存档 |

## 运行时业务动作

仅适配合并中文版，调用者先核对 ROM 和游戏状态。在可同步返回的模拟线程回调里调用。C++ 窗口只返回选择，C# 事件负责条件和顺序，Service 负责 ARM 调用、参数检查和读回。无需单独开关。示例入口见 [ItemGift.Confirm](../../Experimental/DialogueEvents/ItemGift.cs)，测试见 [事件说明](../../Experimental/DialogueEvents/README.md)。

- Count、Has 和 ChangeItem 支持类别 8 的单字节恢复道具，先用 Supported 判断。正数走 02075C14 预检和提交，负数走 02075C50。扣光依读回判断。
- Money、ChangeMoney 读 0219F768 并调用 02075840 增减余额。Heal 按队列位置 0 至 3 读取 0219F7F4，直接改 021A0BCC 起每 0x70 字节角色记录的 +0x18，封顶 +0x1A。Rest 扣总价后调 02076AF8 恢复队伍，不含演出。
- Result 提供 Before、After 和 Error。失败可能已经部分生效，禁止自动重试。读档展开或待恢复时停止分派。换装和地图切换见下节。
- 新增封装按领域组织，记录 ROM 版本、参数、线程、返回值、副作用及存档复测。新功能避免在 UI 或剧情脚本重复写地址。跨帧操作需单独管理完成、取消与读档恢复。

## 人物、装备、地图和自由行动（合并中文版）

参见[扩展路线](../README.md)。Program 在安装实验功能后注册 NativeFieldService。按下面的方式从事件提交一次性动作。TrySchedule 返回是否入队，最多一个待执行请求，不能用返回值判断业务成功。当前不提供游戏内调试按钮。回调运行在模拟线程，勿阻塞、抛异常或持有上下文到下一次。

~~~csharp
bool accepted = NativeFieldService.TrySchedule(ctx =>
{
    var player = NativePlayerService.Read(0);
    if (player == null) return;
    var result = NativeEquipmentService.Equip(ctx, 0, 3, 387);
    GameLogger.Info("EQUIP", $"{result.Before} → {result.After} {result.Error}");
});
// 卸下用 NativeEquipmentService.Unequip(ctx, 0, 3)。
// 另一次事件可提交 NativeFieldService.TrySchedule(ctx => NativeMapService.Travel(ctx, 164, 2))。
~~~

### 角色与换装

NativePlayerService.Read(position) 取队伍位置 0 至 3 的即时快照，缺席或未支持返回 null。0219F7F4 为队列，FF 空缺，当前仅取 ID 0 至 8。角色位于 021A0BCC + ID × 0x70。偏移均为十六进制，0C 职业掩码索引，0E 状态，10 等级，14 经验，18/1A 当前和最大 HP，1C/1E/20 为基础攻防速，2A 起八个装备 ID，54 起三个武器攻击，5C/5E 为重算防御和速度。字段语义来自 02076E28、02077170 和存档观察，特殊职业待核对。升级和技能学习尚未开放写入。

NativeEquipmentService 的参数依次为上下文、队伍位置、槽位和物品 ID。槽 0 至 2 为武器，3 至 7 对应类别 2、3、5、4、6。依照 0207B914 读取 020EFCC4，0203C8C0 查物品，02075D84/02075DE4 查职业掩码，02106094 按职业索引取位。依照 02082668 附近换装流程调用 02075C14 和 02075C50，核对 0219FF6C 起 297 格数量，随后写角色槽，02077170 重算。Result 返回前后装备 ID 和错误。特殊武器状态拒绝操作，异常回滚仅限正常返回后读回不符的装备袋，不能保证跨读档回滚。满袋、特殊角色和全部职业待测。

### 地图与保存时机

NativeMapService.Current 读 0219C096 地图、0219C08A 入口、0219CA20 起的三个原始坐标。Travel 依据 02032DE6 的传参调用 020633DC，R0 地图，R1 入口，R2、R3 和栈首参数置零。默认开放七组目的地，拒绝同图和未授权的携车切图。详见 [地图接口](README.Map.md)。返回 true 说明目标编号已写入，落地需等待后续自由行动回调。坐标由原版地图入口决定，不能直接指定 XYZ。切换后结束当前动作。尚未验证所有来源地图、剧情锁和乘车状态。

NativeFieldService 检查 020245D0 的 LR 0206775D 及返回零，同一帧须走到 020646F4 的 LR 020678EB。新输入开始先失效。允许最近一帧的通过标记以兼容宿主轮询，另排除战斗锁存、GameDialogs 占用和待执行动作。该判据是已测分支的近似，仍需测试切换边界。读档时 Reset 清队列和标记。SaveSlots.SaveState 在捕获前后检查 CanSave，临时文件写完后同目录替换。当前只对合并中文版启用，其他 ROM 沿用原行为。开发用底层快照探针和电池存档不受限制。

## 命名空间

```csharp
using MetalMax3.NativeGame.Entity.Item;     // 背包实体
using MetalMax3.NativeGame.Entity.Vehicle;  // 战车实体
using MetalMax3.NativeGame.Service;         // 所有服务
```

## 基础服务

### `NativeGameMemory`

统一负责取出 4MB ARM9 主存（`0x02000000..0x023FFFFF`），并提供按绝对地址读取的辅助方法。
`NativeInventoryService` 与 `NativeVehicleService` 都复用它。

| 方法 | 参数 | 返回 | 异常 | 说明 |
| --- | --- | --- | --- | --- |
| `ReadLiveRam()` | 无 | `byte[]` | `InvalidDataException`：主存未初始化 | 当前运行中的 4MB 主存（直接引用，不拷贝） |
| `ReadStateFile(string path)` | `.mm3state` 路径 | `byte[]` | `InvalidDataException`：无效存档或缺少 `mainMemory` | 从快照解出 4MB 主存 |
| `TryExtractMainMemory(ReadOnlySpan<byte> machine, out byte[]? mainMemory)` | machine state 块 | `bool` | 无 | 从 `S3MM` 分块中解出 `mainMemory` |
| `ReadU8(byte[] ram, uint address)` | 主存、ARM9 绝对地址 | `int` | 越界抛异常 | 读 1 字节 |
| `ReadU16(byte[] ram, uint address)` | 同上 | `ushort` | 越界抛异常 | 读小端 u16 |
| `ReadU32(byte[] ram, uint address)` | 同上 | `uint` | 越界抛异常 | 读小端 u32 |
| `ReadBytes(byte[] ram, uint address, int length)` | 同上 + 长度 | `byte[]` | 越界抛异常 | 读指定长度字节数组（拷贝） |

```csharp
byte[] ram = NativeGameMemory.ReadLiveRam();
uint money = NativeGameMemory.ReadU32(ram, 0x021A5CA8u); // 例：金钱
```

### `NativeGlyphMap`

把游戏的 2 字节自定义字形码位解码成中文文本。映射表内嵌在 `Resources/NativeGlyphMap.json`。

| 方法 | 参数 | 返回 | 说明 |
| --- | --- | --- | --- |
| `Decode(ReadOnlySpan<ushort> glyphs)` | 字形码位序列，遇 0 结束 | `string` | 未收录字形以 `?` 占位 |
| `DecodeResolved(ReadOnlySpan<ushort> glyphs)` | 有零终止符的已展开字形序列 | `string?` | 保留换行，遇未知字形或未展开控制码时返回 null |

```csharp
string text = NativeGlyphMap.Decode(glyphs); // 例：狼一05
```

## 游戏内实时查看

游戏运行时打开 **设置 → 游戏数据** 页签即可边玩边看（数据约每 200ms 自动刷新）：

- 左栏：背包四类（恢复 / 战斗 / 特殊 / 装备）与当前可见战车列表，顶部有「刷新数据」按钮可立即强制重读；
- 右栏：选中分类后显示该分类全部道具（槽位 / ID / 数量 / 名称），选中战车后显示装备 9 槽（含名称）、容量道具与炮弹；
- 宿主侧由 `NativeGameUiData.Update()` 把 Service 读到的快照推送给 UI（`mm3_ui_set_native_game_data`），仅数据变化时才推送。

## 调试与验证

`NativeGameDebug`（`src/host/NativeGame/NativeGameDebug.cs`）把背包 + 战车快照格式化成可读文本，宿主命令行提供了两个调试入口：

```powershell
# 离线：不启动游戏，直接读取 .mm3state 并打印背包/战车（内容同时写入 log/mm3_*.log）
dist\mm3.exe --dump-native dist\data\saves\slots\slot1.mm3state

# 运行中：每隔几秒把当前主存快照写入日志（配合 --load-state / --state-load 使用）
dist\mm3.exe --load-state dist\data\saves\slots\slot1.mm3state --seconds 10 --dump-native-live
```

在自己的代码里调试时，可直接调用：

```csharp
// 抛异常版（适合脚本 / 探针）
string text = NativeGameDebug.DumpLiveRam();

// 安全版（主存未就绪静默跳过，读取结果写入日志）
NativeGameDebug.TryLogLiveRam();
```

## 通用约定

- `FromLiveRam()` 读当前运行中的游戏，适合 UI 按需刷新；`FromStateFile(path)` 读离线快照，适合测试与验证。
- 所有 `ItemId == 0` 表示空槽，返回列表通常包含空槽；需要非空时用实体上的 `Filled` / `Equipped` / `CargoItems`。
- 主存地址均为 ARM9 绝对地址，`NativeGameMemory` 内部会减去 `0x02000000` 映射到数组下标。
- 当前物品/战车部件的**中文名表尚未从 ROM 名字库解析**，实体里的 `Name` 暂为空，ID 与数量可正常使用。

## 通用对话文本

通用对话使用 `NativePromptText.ResolvePages` 调用中文版原版消息查询、分页读取与格式化。地图脚本已经取得消息对象时，可直接传入该对象。正常返回时恢复消息游标。提问和选项使用 `ResolveSinglePage`，遇到多页时由调用方执行回退。普通对白要求每一页均完整解码，未知字形或不完整的输出会尝试静态目录或原版显示。

[改造店规则和报价](README.Vehicle.md)由 NativeVehicleShop.cs 提供。Shop 读取当前装备实例，Quote 只报价，实际调试仍免费。

[地图 NPC 浏览器与接口](README.Npc.md) 提供 NativeNpcService.All、Search、Current 和 ReadScene。地图号与局部号共同定位配置，通过 NativeNpcService.Control 在地图回调修改标准对象的位置、朝向、显隐和 TEX 外观，或同图传送到旁边。NativeLandingService.TryGround 探测地面和占位，NativeNpcService.SpawnOrRemove 在明奇室内创建或回收可交谈实例。详见链接内第三十阶段示例和限制。

[自定义 NPC 发奖样例](../../Experimental/DialogueEvents/README.md)用 NativeNpcService.IsOwnedInteraction 区分实例，确认后从 ItemGift 调用 NativeGameActions.ChangeItem。

[第三十二阶段](README.Npc.md)新增两个独立节点的创建回收、进图生成与安全落点编辑，第三十四阶段开放 #164 的扩展号 45–54，旧号 24 和 2 仍兼容，合计最多 10 人。

NativeGlyphMap.Encode 反查内嵌字形表，换行返回 10，缺字返回 0，排除控制码和格式占位符。合并中文版的 [LevelText.cs](../../Experimental/SoldierTrial/LevelText.cs) 用此方法生成原版升级消息，缺字回退为通知。
