# NativeGame Service 层接口文档

本目录是 `MetalMax3.NativeGame` 的业务数据访问层（Service 层），所有方法均为静态方法，
直接读取游戏主存或 `.mm3state` 即时存档，不依赖 UI。

## 文档索引

| 文档 | 服务类 | 内容 |
| --- | --- | --- |
| [README.Item.md](README.Item.md) | `NativeInventoryService` | 背包四类道具（恢复 / 战斗 / 特殊 / 装备） |
| [README.Vehicle.md](README.Vehicle.md) | `NativeVehicleService` | 可见战车、9 个装备槽、容量道具、炮弹 |
| 本文档 | `NativeGameMemory` / `NativeGlyphMap` | 主存访问与字库解码等基础能力 |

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
