# 战车货舱和原版道具操作

合并中文版的 TryRegisterVehicleCargoItem 通过 NativeVehicleService.FieldVehicles 校验驾驶与牵引车辆，地图上无需先打开装备菜单。vehicleId 填车号，停放车辆不可登记。

`VehicleEquipmentCatalog` 提供 ROM 型号资料。运行中车辆的容量和货舱移动放在 `NativeVehicleService`，道具快捷栏放在 `NativeItemShortcutService`。

## 容量和货舱移动

- `GetVehicleCargoCapacity(vehicleId)` 返回当前可用格数，车辆不可见时为 `null`。主存中每车预留 18 个格，底盘实例 `+0x0C`（车辆记录 `+0x20`）给出可用格数。原版 `FUN_020772E4` 从 ROM 底盘记录 `+0x30` 取基础值并写入实例。狼一05（ID 4）当前 11 格，车「11」（ID 10）当前 18 格。
- `TrySwapVehicleCargoSlots(vehicleId, fromSlot, toSlot)` 用于同车移动。槽索引从零开始。目标为空时是移动，目标已有道具时会互换。源为空、车辆不可见或任一槽超过当前可用容量时返回 `false`。
- 交换在 ARM9 菜单回调内执行，调用前应确认当前没有未完成的原版货舱操作。该接口交换完整 20 字节，和原版搬运的数据宽度一致。执行后重新读取自绘列表。原生列表及其临时选中项由原版菜单路径负责刷新。

## 快捷栏和使用入口

- `NativeItemShortcutService.GetRegisteredItemIds()` 读取快捷栏的六个物品 ID，底层为 `0x0219F816` 开始的六个小端 `u16`，0 表示空。
- `TryRegisterRecoveryItem(shortcutSlot, recoverySlot)` 和 `TryRegisterVehicleCargoItem(shortcutSlot, vehicleId, cargoSlot)` 在 ARM9 菜单回调中写登记表。快捷格、恢复格与货舱格均从 0 起算。恢复药要求该格有库存。战车道具需要位于原版快捷栏会搜索的车辆上，并通过类别检查。源物品数量和槽位数据均保留。快捷栏只保存 ID，重建时由原版 `FUN_0207CDCC` 重新找物品。已经打开的快捷页有工作列表，登记后重新进入才能让原版重建。
- 原版快捷栏使用分支在 `0x02081A48`。它从快捷格读出登记的物品 ID，并检查当前菜单临时记录是否有效。到 `0x02081A78` 时才将该记录的两个参数传给 `FUN_020806CC`。这个函数会写菜单工作字段，不能当成只接受物品 ID 的通用 API。
- 普通或恢复道具需要持有来源和使用目标。战斗道具需要走当前回合的指令选择与结算。装备需要走装备或卸下流程。战车道具还需要来源车辆、货舱槽和作用目标。后续动作入口需要在 ARM9 菜单或战斗回调里执行，并以原版选择、扣除和刷新流程为验证目标。

## 战车装备安装与卸下

原版安装提交分支从 `0x020827AA` 开始，是装备菜单状态机的一段。菜单先按目标装备槽和当前选择生成候选项。`0x0208283C` 到 `0x02082884` 负责移动整条实例。目标已有旧装备时，将旧装备放回新装备原来的货舱格。目标为空时，清空新装备原来的货舱格。随后原版还会更新列表、炮孔相关状态和车辆数据。

拆卸需要走原版的可拆卸检查和货舱落格流程。当前没有脱离原版菜单的安装或卸下接口。`SetItemId` 只写编号，不能代替这些动作。需要接自绘界面时，应接入原版装备菜单的选择和提交状态，分别验证兼容孔位、固定武器、货舱已满和换装后的车辆刷新。


NativeGameActions.AddToBag(ctx,id,quantity) 由开发工具调用。合并中文版类别 1–9 通过 02075C14 预检和入袋，总数最多 99，按分类回读。物品目录由 NativeItemCatalog.Entries 提供。未验证全部任务物品。
