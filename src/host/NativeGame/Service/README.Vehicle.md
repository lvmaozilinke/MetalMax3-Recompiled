# 战车接口文档

地图场景请用 FieldVehicles(ram) 和 SwapFieldCargo(vehicleId, fromSlot, toSlot)。合并中文版从 0x0219F804 的四格驾驶与牵引记录按车号去重，Row 为原驾驶或牵引槽号。交换使用车号和从零开始的货舱格号。停放车辆不在范围内。GetVehicleList / Parse 仍依赖原版装备菜单临时表，在地图上可能为空。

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
| `Ammo` | `IReadOnlyList<NativeVehicleAmmo>` | 炮弹（14 组中非空的：弹种 + 数量） |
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
| 炮弹 ×14 | `0x021A1DBC + id * 0x256` | 每组 2 字节：弹种 + 数量 |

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


## 战车工坊（合并中文版）

NativeVehicleWorkshop.cs 的 Find(vehicle) 只查驾驶与牵引车，ArmorInfo(car) 返回当前 SP 和满载上限。写操作在 NativeFieldService.TrySchedule 的回调内执行，返回 Result.Ok 和 Message。示例为 NativeFieldService.TrySchedule(ctx => { var result = NativeVehicleWorkshop.AddPart(ctx, 5, 846); GameLogger.Info("WORKSHOP", result.Message); });。返回的排队结果与业务是否成功分开处理。

| 方法 | 行为 |
|---|---|
| AddPart(ctx, vehicle, item) | 只生成类别 12–16、价格大于 2 的普通部件。02026C94 分配临时槽，参照 02077798 调用 020772E4(slot,0,0)，原版初始化星级和实例值，02026CE8 释放。星级可能变化，失败也可能推进随机数 |
| AddCargo(vehicle, item, count) | 普通车载道具 20–23 每件占一格，写 ID 和重量。旧 NativeVehicleService.AddFieldItems 委托此方法 |
| Equip(vehicle, cargo, item, slot) | 复核来源 ID、目标型号和底盘孔位，整条交换 20 字节，旧部件回原货格 |
| Unequip(vehicle, slot, item) | 搬到首个空货格，清空原槽。槽 0 底盘和固定件禁止，槽 3 要求底盘支持且第二引擎槽已开，卸下仍需满足载重 |
| Repair(vehicle) | 已装备的目录部件 +6 损伤清零，不处理货舱 |
| RefillAmmo(vehicle) | 武器 +8 补到实例 +14 的上限，跳过 0 或超过 255 的弹仓，不动特殊弹种表 |
| RefillArmor(vehicle) / RemoveArmor(vehicle, amount) | 补满或主动卸下指定 SP。按 020769CC 和 02076A18 模式 2 核算双引擎载重减装备、货舱重量。100 SP 占 1 吨 |

车辆基址 021A1B8C + 车号 × 0x256。先改整车副本，检查容量、载重与原记录是否变化再提交。禁止加重超载，不自动扣甲，无收费或商店演出。装备槽 1 为 C 装置，2、3 为引擎，4–8 对应五孔。孔类别从底盘原始记录 +6 起每 6 字节读一次。适配为宿主校验，特殊车型、改造和战斗被动未穷举。目录和验证过程见[部件资料](../../../../docs/战车装备数据.md)。

## 战车工坊扩展（合并中文版，开发调试）

在单机地图自由行动时，使用 NativeFieldService.TrySchedule 的模拟线程回调。以下每行是独立调用示例，实际使用时先读车和槽，核对 ID，逐次检查 Result.Ok 和 Message。只改当前游戏现场，免费，未接改造店结算。驾驶和牵引车可写。工坊会在整车副本上检查容量、载重和原记录是否变化，再提交。

~~~cs
// 在文件顶部 using W = MetalMax3.NativeGame.Service.NativeVehicleWorkshop;
// 在回调内，ctx 为回调参数。下列编号按存档 3 举例。
var car = W.Find(5);
if (car == null) return;
var info = W.Details(car); // Capability、Mode、ShellCapacity
var tuning = W.Tune(ctx, 5, 4, 899, stars: 2, defense: 1, power: 0, magazine: 0);
var shells = W.SetShell(5, 1, 3); // 榴弹总量设为 3，清除传 0
var parked = W.Locations().Where(p => p.Located);
// 仅在 4 号车底盘仍为 1304、第二槽未开且为空时使用
// var opened = W.SetDualEngine(ctx, 4, 1304, true);
~~~

- NativeVehicleTuning.cs 与 NativeVehicleWorkshop.cs 共同实现工坊。Tune 接受已安装、可拆的普通部件，依次传车号、槽、物品 ID、星级 0–3、防御档、攻击档、弹仓档。C 装置最后两项为命中和回避，引擎省略后两项。参数为目标值，工具仅开放非负 0–20 档，原版上限与报价见下方改造店章节。无弹仓武器不加弹仓。减少容量会丢失现有弹数时拒绝。Tune 不开放固定件和负档位，底盘分支使用下方独立接口。
- 车辆基址 0x021A1B8C，步长 0x256。槽内 +9 星级、+2/+3/+4 有符号档位。临时槽调用 FUN_020772E4(槽,1,0) 重算，创建新件才用模式 0。损伤和当前弹数等实例字段若变化则拒绝。
- 底盘表 +0x31 为 0 不支持、1 可开孔、2 原生双引擎。车辆 +0x19 为实际状态。参考 0204B96C、0204B9C0。SetDualEngine 只切换类型 1，关闭前需卸下槽 3。已有双引擎可用 Unequip 和 Equip 操作槽 3。卸下后货物也计重，超载会拒绝。
- SetShell 按 ID 1–14 设定绝对数量 0–255。车辆 +0x230 开始 14 对字节，+0x22 是全车共用容量。原版 02076444 检查总量，02077B46 / 0207826E 写入和读取 14 格。普通补弹仍独立。
- Locations 读取 0x0219C49C 起的 15 条 16 字节位置记录。按 0205E9CA 判断 (flags & 0x101)==1，按 0205E1F0 排除 0x0C 标志和随队车。地图 0 有效，0xFFFF 或坐标 int.MaxValue 排除。Located 表示可定位的停放车。XYZ 是原始定点值，不可直接当地图入口。12–14 号特殊车辆的租赁状态还需单独验证。

## 底盘路线（合并中文版）

NativeVehicleRoutes.cs 扩展 NativeVehicleWorkshop。W.Routes(1322) 枚举直接后继 1326 和 1327。底盘表 +0x22 开始四个 u16，+0x32 核对车系。静态目录含 409 条底盘记录、518 条直接关系，其中 201 条包含原先为空的孔位变为可用孔或固定武器。目录统计包含特殊车辆，不能视为每辆车都能实改。

~~~cs
// W 是 NativeVehicleWorkshop，在 NativeFieldService.TrySchedule 的单机地图回调中执行。
var result = W.UpgradeChassis(ctx, vehicle: 5, current: 1322, target: 1326);
// 先检查 result.Ok 与 result.Message，再重新 W.Find(5) 读取装备和容量。
~~~

参考原版 02048764，调用 FUN_02086C98(临时整车地址, 目标底盘 ID)。固定件可能被替换或迁移，普通件可退货舱。020809F0 成功退件返回 0，02086C86 随后置 1，满仓也可能得到 1。不要仅用转换返回值判失败。按整条 20 字节记录核对普通武器和货物的多重集合，检查孔位、容量、引擎和特殊弹药，再由 Modify 复核载重和原记录。只允许直接升级，不提供任意孔位编辑、自由安装固定武器、跨系、撤销或商店扣款。底盘更换可能丢弃旧固定武器，测试前保留存档副本。

## 改造店档位与报价（合并中文版）

NativeVehicleShop.cs 提供只读规则。VehicleEquipmentCatalog.Records 从已有目录的 equipmentRecordHex 读取原始记录，ChassisRecords 仍只返回底盘。单机地图回调中可以这样查当前实例。

~~~cs
// W = MetalMax3.NativeGame.Service.NativeVehicleWorkshop
if (W.Find(5) is {} car && W.Shop(car.EquipmentSlots[4]) is {} shop)
{
    foreach (var g in shop.Grades)
        Console.WriteLine($"{g.Label} 当前 {g.Current} 范围 {g.Min}～{g.Max} 可改 {g.Enabled}");
    // 存档 3 的 #899，按攻击、防御、弹仓填写，0/0/0 → 2/1/1 为 4000 G。
    int gold = shop.Quote(2, 1, 1);
}
~~~

Quote 传目标档，按 Grades 的原版顺序。武器为攻、防、弹，C 装置为命中、回避、防御，引擎仅防御，底盘为防御、特殊弹仓。不要直接照搬 Tune 的参数顺序。禁用项保留原值。参数数量不符或目标越界抛出 ArgumentException 或其子类。固定武器无独立报价。Shop 在没有适用规则时返回 null。调试器仍免费，星级属于独立调试项。报价不扣钱，不代表能成交。另用 AllowsWeight 检查重算后的单件重量（0.01 t），再检查全车载重、弹药和余额。原版有些超限状态只允许保持原档，改星后应重新查规则。

### 原版算法

- FUN_02042DC4 的四个入口依次为武器 020429DC、引擎 0204252C、C 装置 020427E8、底盘 020426C8。静态装备记录 +0 的 u16 是每档基费 B，+2 是基础重量。重量下界为基础重量 × 70 / 100 取整，上界为基础重量 × 2。单件重量之外仍有全车载重限制。
- 以下偏移是十六进制。武器攻击基础值和限值为 +06 和 +12 的 u16，弹仓为 +0D 和 +11；武器、引擎和 C 装置防御为 +04 和 +05。C 装置命中 +06/+08，回避 +07/+09。底盘防御 +2A/+2B，特殊弹仓 +2C/+2D。限值为 0 时对应项目关闭。
- 020424AC 百分比型项目以基础值 V、限制值 L 得到 -10 至 trunc((L−V)×20/V)。武器攻击、引擎及 C 装置防御还需按星级和实例加成逐档试算，超过 L 的档不可升。剩余差额不大于基础值的 5% 取整时，上限锁在当前档。武器防御没有这一步。星级倍率为 100%、105%、110%、120%。先将基础值乘倍率取整，再乘 (100+5×档位)/100 取整，最后加入实例 +5 字节数值的 5 倍。
- 020424E8 弹仓为 −trunc(V/5) 至 trunc((L−V)/5)，每档 5 发。底盘特殊弹仓的菜单另在 02042F60 限制不能低于进入时的档位。02042514 命中和回避为 −trunc(V/2) 至 L−V。档位按有符号字节解释。
- 02042BD4 对每项分别处理。当前档 a，目标档 b。对 i 从 1 到 |b−a|，计算 k = |a+i|，即使降档也加 i。k 为 1～3、4～5、6～8、其他（含 0）时，依次加 B、2.5B、5B、10B，每一步截去小数再求和。例如从 3 降到 1 按 4、5 两档共计 5B。倍率来自 02042CCC 起的四个双精度高字。02043080 返回总报价。该公式不含底盘路线升级费、双引擎开孔、维修或商店其他服务。

测试数据、原版 NPC 保存读回和战斗对照见[第二十七阶段验证记录](../../../../docs/战车改造与存读档验证.md)。
