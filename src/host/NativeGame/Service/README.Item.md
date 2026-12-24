# 道具 / 背包接口文档

> 服务类：`MetalMax3.NativeGame.Service.NativeInventoryService`
> 实体命名空间：`MetalMax3.NativeGame.Entity.Item`
> 源文件：`NativeInventoryService.cs`

## 快速开始

```csharp
using MetalMax3.NativeGame.Entity.Item;
using MetalMax3.NativeGame.Service;

// 读当前运行中的游戏（UI 实时刷新用这个）
InventorySnapshot bag = NativeInventoryService.FromLiveRam();

// 读 .mm3state 离线快照（不启动游戏，验证/测试用）
InventorySnapshot offline = NativeInventoryService.FromStateFile(path);

// 取某一类（含空槽；ItemId == 0 表示空）
foreach (NativeItem item in bag.Recovery) { ... }

// 取某一类的非空条目
foreach (NativeItem item in bag.ByCategory(ItemCategory.Equipment)) { ... }

// 全部非空条目
int total = bag.Filled.Count();
```

## 方法

| 方法 | 参数 | 返回 | 异常 | 说明 |
| --- | --- | --- | --- | --- |
| `FromLiveRam()` | 无 | `InventorySnapshot` | `InvalidDataException`：游戏主存尚未初始化 | 从当前运行中的游戏主存读取背包四类道具 |
| `FromStateFile(string path)` | `path`：`.mm3state` 文件路径 | `InventorySnapshot` | `InvalidDataException`：不是有效即时存档，或缺少 `mainMemory` 块 | 直接从快照读取，无需启动游戏 |

## 返回结构

### `InventorySnapshot`

| 属性 | 类型 | 含义 |
| --- | --- | --- |
| `Recovery` | `IReadOnlyList<NativeItem>` | 恢复道具，37 格（36 连续 + 1 尾槽），含空槽 |
| `Battle` | `IReadOnlyList<NativeItem>` | 战斗道具，44 格，含空槽 |
| `Special` | `IReadOnlyList<NativeItem>` | 特殊/任务道具，178 格，含空槽 |
| `Equipment` | `IReadOnlyList<NativeItem>` | 装备，297 格（185 + 112），含空槽 |
| `Filled` | `IEnumerable<NativeItem>` | 四类中所有非空条目 |
| `ByCategory(ItemCategory)` | `IEnumerable<NativeItem>` | 指定分类的非空条目 |

### `NativeItem`

| 成员 | 类型 | 含义 |
| --- | --- | --- |
| `ItemId` | `int` | 游戏内部物品编号，0 表示空槽 |
| `Quantity` | `int` | 数量；装备/特殊道具通常为 1 |
| `Category` | `ItemCategory` | 所属分类 |
| `Slot` | `int` | 在该分类数组中的槽位下标 |
| `NameGlyphs` | `ushort[]` | 原始字形码位（游戏自定义 2 字节字形） |
| `Name` | `string` | 尽力还原的中文名；字库未覆盖时为空或含 `?` |
| `IsEmpty` | `bool` | `ItemId == 0` |

### `ItemCategory`

| 枚举值 | 含义 |
| --- | --- |
| `Recovery` | 恢复道具 |
| `Battle` | 战斗道具 |
| `Special` | 特殊/任务道具 |
| `Equipment` | 装备 |

## 数据来源

| 分类 | 地址 | 格数 | 编码 |
| --- | --- | --- | --- |
| 恢复道具 | `0x0219F918` + 尾槽 `0x0219F9B8` | 36 + 1 | `u16 = 数量 << 8 \| 编号` |
| 战斗道具 | `0x0219F960` | 44 | 同上 |
| 特殊/任务道具 | `0x0219FC78` | 178 | `u32 = 数量 << 16 \| 编号` |
| 装备 A | `0x0219FF6C` | 185 | 同上 |
| 装备 B | `0x021A0250` | 112 | 同上 |

二屏列表不是独立数据源，而是游戏用这些全局数组按分类重建的 UI，所以直接读数组即可。

## 当前限制

- 物品中文名表运行时从 ROM 归档按需载入，不在 RAM 明文里；目前 `NativeItem.Name` 尚未填充，UI 可先显示 `ItemId`。
- `ItemId` 是游戏内部编号，普通装备（约 350..650）与战车部件（约 650..1600）属于不同编号域。
