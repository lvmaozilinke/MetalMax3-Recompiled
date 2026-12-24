# 战车接口文档

> 服务类：`MetalMax3.NativeGame.Service.NativeVehicleService`
> 实体命名空间：`MetalMax3.NativeGame.Entity.Vehicle`
> 源文件：`NativeVehicleService.cs`

## 快速开始

```csharp
using MetalMax3.NativeGame.Entity.Vehicle;
using MetalMax3.NativeGame.Service;

// 1) 右侧车列表（只含当前玩家可见的战车）
IReadOnlyList<NativeVehicleInfo> vehicles = NativeVehicleService.GetVehicleList();

// 2) 某一辆车的整套装备：底盘、C装置、引擎1、引擎2、装备1..5
VehicleLoadout? loadout = NativeVehicleService.GetVehicleEquipment(4);
NativeVehicleEquipment chassis = loadout.Chassis;          // 槽 0
NativeVehicleEquipment cDevice = loadout.ControlDevice;    // 槽 1
NativeVehicleEquipment engine1 = loadout.Engine1;          // 槽 2
NativeVehicleEquipment engine2 = loadout.Engine2;          // 槽 3
NativeVehicleEquipment equip1 = loadout.Equipment1;        // 槽 4 .. Equipment5 槽 8
foreach (NativeVehicleEquipment slot in loadout.All) { ... }       // 9 槽含空
foreach (NativeVehicleEquipment slot in loadout.Equipped) { ... }  // 只含非空

// 3) 某一辆车的容量道具（长度 = 该车 Capacity，最多 18 格，含空槽）
IReadOnlyList<NativeVehicleCargoSlot> cargo = NativeVehicleService.GetVehicleCargo(4);
foreach (NativeVehicleCargoSlot slot in cargo) { ... }

// 4) 直接取某辆车对象（一次拿到上面所有数据）
NativeVehicleInfo? v = NativeVehicleService.GetVehicle(4);
// v.Id / v.Name / v.Capacity / v.UsedCapacity / v.Loadout / v.Cargo / v.CargoItems / v.Ammo

// 离线验证：不启动游戏，直接读 .mm3state
IReadOnlyList<NativeVehicleInfo> offline = NativeVehicleService.FromStateFile(path);
```

## 方法

| 方法 | 参数 | 返回 | 异常 / 空值 | 说明 |
| --- | --- | --- | --- | --- |
| `GetVehicleList()` | 无 | `IReadOnlyList<NativeVehicleInfo>` | `InvalidDataException`：主存未初始化 | 当前可见战车列表（按菜单行号升序） |
| `GetVehicle(int vehicleId)` | `vehicleId`：车辆内部 ID（0..11） | `NativeVehicleInfo?` | 不可见或不存在返回 `null` | 按 ID 取一辆可见战车 |
| `GetVehicleEquipment(int vehicleId)` | `vehicleId` | `VehicleLoadout?` | 不可见返回 `null` | 取该车 9 个装备槽 |
| `GetVehicleCargo(int vehicleId)` | `vehicleId` | `IReadOnlyList<NativeVehicleCargoSlot>` | 不可见返回空列表 | 取该车容量格（长度 = `Capacity`） |
| `FromLiveRam()` | 无 | `IReadOnlyList<NativeVehicleInfo>` | `InvalidDataException`：主存未初始化 | 同 `GetVehicleList()` |
| `FromStateFile(string path)` | `path`：`.mm3state` 路径 | `IReadOnlyList<NativeVehicleInfo>` | `InvalidDataException`：无效快照 | 离线读取 |

## 返回结构

### `NativeVehicleInfo`（一辆可见战车）

| 成员 | 类型 | 含义 |
| --- | --- | --- |
| `Row` | `int` | 战车菜单行号（1/3/5/7/9/11 为战车行） |
| `Id` | `int` | 车辆内部 ID（0..11，如 4 / 10 / 5） |
| `Name` | `string` | 车名（如「狼一05」） |
| `NameGlyphs` | `ushort[]` | 车名原始字形码位（8 个 u16） |
| `Capacity` | `int` | 容量格数（如 11 / 18 / 15） |
| `UsedCapacity` | `int` | 已占用容量格数 |
| `Loadout` | `VehicleLoadout` | 按语义命名的 9 个装备槽 |
| `EquipmentSlots` | `IReadOnlyList<NativeVehicleEquipment>` | 9 个装备槽（按槽号 0..8，含空槽） |
| `ChassisItemId` | `int` | 底盘物品 ID（槽 0，空槽为 0） |
| `ControlDeviceItemId` | `int` | C 装置物品 ID（槽 1，空槽为 0） |
| `Cargo` | `IReadOnlyList<NativeVehicleCargoSlot>` | 容量格（长度 = `Capacity`，含空槽） |
| `CargoItems` | `IReadOnlyList<NativeVehicleCargoSlot>` | 容量格中仅非空条目 |
| `Ammo` | `IReadOnlyList<NativeVehicleAmmo>` | 炮弹（13 组中非空的：弹种 + 数量） |
| `GetEquipment(VehicleEquipmentSlot)` | `NativeVehicleEquipment` | 按枚举取某个装备槽 |

### `VehicleLoadout`（整套装备）

| 属性 | 槽号 | 含义 |
| --- | --- | --- |
| `Chassis` | 0 | 底盘 |
| `ControlDevice` | 1 | C 装置 |
| `Engine1` | 2 | 引擎 1 |
| `Engine2` | 3 | 引擎 2 |
| `Equipment1` | 4 | 装备 1 |
| `Equipment2` | 5 | 装备 2 |
| `Equipment3` | 6 | 装备 3 |
| `Equipment4` | 7 | 装备 4 |
| `Equipment5` | 8 | 装备 5 |
| `All` | 0..8 | 全部 9 槽（含空） |
| `Equipped` | — | 只含非空槽 |

### `NativeVehicleEquipment`（单个装备槽）

| 成员 | 类型 | 含义 |
| --- | --- | --- |
| `Slot` | `int` | 槽号 0..8 |
| `ItemId` | `int` | 物品 ID，0 表示空槽 |
| `Status` | `int` | 槽结构 `+6` 的状态字节（`>=100` 视为未装备/损坏） |
| `Label` | `string` | 槽位标签：底盘 / C装置 / 引擎1 / 引擎2 / 装备1..5 |
| `Address` | `uint` | 该槽在 ARM9 主存中的绝对地址 |
| `Raw` | `IReadOnlyList<byte>` | 槽起始处 0x14 字节原始数据 |
| `IsEmpty` | `bool` | `ItemId == 0` |

### `NativeVehicleCargoSlot`（单个容量格）

| 成员 | 类型 | 含义 |
| --- | --- | --- |
| `Slot` | `int` | 容量槽下标（0 起，最多 18 格） |
| `ItemId` | `int` | 物品 ID，0 表示空槽 |
| `Address` | `uint` | 该格在 ARM9 主存中的绝对地址 |
| `Raw` | `IReadOnlyList<byte>` | 槽起始处 0x14 字节原始数据 |
| `IsEmpty` | `bool` | `ItemId == 0` |

> 容量格每格只放一个道具，没有堆叠数量；相同道具会占用多个格。

### `NativeVehicleAmmo`

| 成员 | 类型 | 含义 |
| --- | --- | --- |
| `ShellId` | `int` | 弹种 ID |
| `Quantity` | `int` | 数量 |

## 内存布局（ARM9 主存）

| 内容 | 地址 / 公式 | 格式 |
| --- | --- | --- |
| 可见战车行表 | `0x021A47F0 + 0x98` | 12 行，每行 u32 车辆 ID |
| 行类型表 | `0x021A47F0 + 0xC8` | 12 行，每行 u32，`2` = 战车行 |
| 车辆记录 | `0x021A1B8C + id * 0x256` | 名称 8 个 u16 字形码位 |
| 载货上限 | `record + 0x20` | u8 |
| 装备槽 ×9 | `0x021A1BA0 + id * 0x256 + slot * 0x14` | `+0` 物品 ID(u16)，`+6` 状态字节 |
| 容量格 ×18 | `record + 0xC8 + slot * 0x14` | `+0` 物品 ID(u16)，有效格数 = Capacity |
| 炮弹 ×13 | `0x021A1DBC + id * 0x256` | 每组 2 字节：弹种 + 数量 |

## slot1 实测参考

| 车 | ID | 容量 | 底盘 | C装置 | 引擎1 | 引擎2 | 装备1..5 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 狼一05 | 4 | 11 | 1304 | 813 | 771 | 771 | 904 / 951 / 998 / 1008 / 997 |
| 11 | 10 | 18 | 1569 | 811 | 771 | 771 | 1015 / 889 / 空 / 1000 / 975 |
| 06 | 5 | 15 | 1322 | 810 | 771 | 空 | 899 / 943 / 999 / 空 / 1030 |

容量道具（槽 0 起）：

| 车 | 已用 | 各格物品 ID |
| --- | --- | --- |
| 狼一05 | 9 | 663, 空, 空, 664, 672, 678, 668, 662, 661, 665, 675 |
| 11 | 6 | 825, 空, 701, 672, 701, 669, 664, 其余空 |
| 06 | 1 | 656, 其余空 |

## 当前限制

- 战车部件/道具的中文名表尚未从 ROM 名字库解析，`ItemId` 已可读，名称暂缺。
- `GetVehicleList` / `GetVehicle` 只返回**当前玩家可见**的战车；不可见的车辆 ID 不会出现在列表里。
