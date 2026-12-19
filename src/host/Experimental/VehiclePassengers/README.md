# 载具乘坐调整交接

## 当前状态

- 仓库是 `D:/workspaces/MetalMax3-Recompiled`，分支是 `feat/vehicle-passengers`。`b30857c` 放开原版菜单的人类共乘确认，`747b9ff` 接入实验开关、战斗共乘和当时的狗选座入口。
- 狗上车暂时关闭。包裹／装备／强度重复车辆、战斗烟雾和准备动作的改动已在分支上。地图上下车及战斗共乘位置的最新改动请查看工作区差异。
- 「设置 → 实验性功能 → 载具乘坐调整」默认关闭，开启后重启游戏。配置键为 `gameplay.vehicle_passengers`。宿主按 ROM 哈希挂载，目前配置了中文合并版和中文底包，最近的实测使用中文合并版。
- 三辆摩托固定单座。车辆编号从 01 开始，代码中的槽位从 0 开始，摩托排除槽位为 0、2、8，即 01、03、09。人类通过原版 Y 乘降菜单选座，牵引继续走原版流程。

## 从哪里改

| 入口 | 当前职责 |
| --- | --- |
| [ExperimentalFeatures.cs](../ExperimentalFeatures.cs) | 在游戏启动前识别 ROM、开启共乘钩子。配置和原生 UI 接线见[实验性功能开发指南](../README.md)。 |
| [arm9_cheats.patch](../../../../tools/CheatPatches/arm9_cheats.patch) | 原版菜单确认 `0x020815D0` 允许可共乘车辆保留重复座位，保留原本的摩托限制。地图菜单列表 `0x0207C5FE` 和 `0x0207D51C` 改用 `ReadMenuVehicle`，同一辆车只给第一个对应条目，同时保留各角色。重新生成 ARM9 代码后由构建脚本重新应用。 |
| [VehiclePassengerHooks.cs](../../../../runtime/NTRModern/VehiclePassengerHooks.cs) | 提供编号车辆判定、菜单显示查重和战斗装甲地址重定向。菜单查重只处理展示读取，原版乘坐记录保持原值。 |
| [VehiclePassengerField.cs](VehiclePassengerField.cs) | 地图绘制入口为 `FUN_0202CDB0`。队列顺序表为 `0x0219C12C`，座位表为 `0x0219F804`。队伍精灵组件从 `0x0219C9AC + 0x44` 开始，步长 `0x140`。绘制时根据当前队列和座位保留同车的首位乘员。普通地图跟随由 `FUN_020C2718` 处理，原版用对象的 `+0x12E` 记录当前路径延迟，用 `+0x130` 记录目标延迟。共乘时从目标延迟扣除前面被隐藏的队列间隔。座位变化后，下次跟随更新按新队形取样。共用同一贴图资源的乘员只由可见代表运行 `FUN_0202CC0C` 的动画更新。 |
| [VehiclePassengerCombat.cs](VehiclePassengerCombat.cs) | 原版战斗槽保留每个人的指令。按车辆编号归并敌方单体目标、范围命中结果、装甲读写和战斗车体；视觉模型查找会把同车乘员的角色标签和车辆标签都归到代表，效果/状态图标循环对重复乘员跳过模型查找。原版弹药消费需要用实际战斗回归。 |
| [VehicleBattleTargets.cs](VehicleBattleTargets.cs) | 根据当前乘员归并车辆和目标，选择车辆代表及装甲数据槽。首位乘员上下车时要复核代表变化与装甲数据归属。 |
| [VehicleDogSeat.cs](VehicleDogSeat.cs) | 保留上一版 X 选座与附加显示的实现。当前宿主暂停调用 `Install` 和 `UpdateMenu`，所以狗一直按步行处理。若之后恢复，要重新验证选座、读档、上下车以及狗的战斗目标。 |

### 战斗显示定位

- `FUN_0206E260` 压掉同车的重复车体。烟雾由另一条效果路径画出，所以单独隐藏车体仍可能在空位冒烟。
- `FUN_02098988` 是共享的模型查找函数。来自 `R14 = 0x02098AF5` 的准备／归位动作改用同车代表的模型。来自 `R14 = 0x0209A8C1` 的效果循环跳过同车的重复模型，保留一次冒烟。以上是 Thumb 返回地址，最低位是 1。其他调用点仍走原版模型查找。
- 战斗效果更新 `FUN_0209A8B0` 同步同车模型的当前坐标，保留各槽位原版的休止点及进退点（`+0x118` 和 `+0x11C`）。
- 主动乘降经 `FUN_020987A4`（返回地址 `0x02088E13`）。需要换站位时，先让当前车体用原版动作驶出，待其位移结束后再让接手的乘员所在位置执行驶入。期间只画驶出的车体。指令取消后重新从当前乘坐状态选择接手者。
- `FUN_0208736C` 来自 `0x0208753D` 或 `0x02089D7D` 时沿用原版强制下车流程处理其余同车乘员。主动下车仍逐人处理。
- 战斗单位表从 `0x021A5EE8` 开始，记录步长 `0xB0`。直接敌方攻击由 `FUN_020989B8` 处理，范围目标在 `FUN_02098F24` 执行原版范围计算后按车辆归并，目标列表起始地址为 `0x021A756C`。

## 用 5 号存档复测

原始存档在 `C:/Users/15777/Documents/MM3 Roms/saves/slots/slot5.mm3state`。将副本放到隔离测试目录的 `data/saves/slots/slot5.mm3state`，例如本机的 `build/hp-lab`。在该目录开启共乘、重启并读档。存档起点在查看「猎人之眼」的界面，退回地图后按 Y 进入原版乘降菜单。

| 场景 | 验收 |
| --- | --- |
| 三人均选已冒烟的 02 号车 | 地图移动和转向只看见一辆 02，车头方向跟随移动。 |
| 在地图按 X 打开包裹、装备和强度 | 每个界面里 02 各出现一次，装备和强度里的角色仍可分别选择。 |
| 同一辆冒烟的 02 进战斗 | 只在实际车体位置冒一次烟。切换到同车其他乘员下指令时，同一个车体做前移准备动作。狗在地面。 |

最近一轮已经用 5 号档副本通过以上检查，并重新用打包成品检查了强度和冒烟战斗。结果截图在本机 `build/hp-lab/ride-map-draw-fixed`、`ride-final-bag`、`ride-final-equip`，以及 `build/vehicle-package/ride-final-strength`、`ride-final-smoke`。这些是本地生成文件。自动测试 `tools/Experimental.Tests` 输出了 `ALL PASS`。

可在隔离目录使用宿主的按键脚本。下面会用原版菜单选座并打开强度，三个座位来自按键操作。

```powershell
$env:MM3_AUTOPRESS = '50:30:B*6,Y,A,None*3,B,None*3,Y,Down,A,A,None,Down*3,A,None,A,None,A,None*5,X,None*5,A,None*10'
$env:MM3_CAPTURE_EVERY = '30'
Start-Process .\mm3.exe -ArgumentList '--seconds 34 --state-load 5 --auto-newgame --capture-dir ride-strength' -Wait
Remove-Item Env:MM3_AUTOPRESS, Env:MM3_CAPTURE_EVERY
```

## 后续验收和待办

1. 用原版菜单让两人坐 02、另一人骑 03，同一场战斗里验证两个载具模型，狗作为独立的地面单位。让敌方群攻覆盖两辆车，核对每辆车只扣一次装甲。
2. 保留同车乘员各自下指令、下车和再上车。让同车两人选择只剩最后一发的同一武器，先行动者用完后，后行动者应提示弹药不足并跳过射击。关掉无限弹药再测。最新显示修复这轮没有完整重跑这两项战斗回归。
3. 按车辆编号设置 1–4 人，以及多人同车时按最高驾驶属性计算的开关，仍待实现。现有原版座位结构只有三名人类记录和独立的牵引项，扩展座位时需要核对存档、菜单和战斗数据。狗上车继续保持关闭，等用户明确恢复再接回。
4. 将英文或日文 ROM 纳入支持前，先确认该版本实际的地址和调用点。切换界面语言与换 ROM 是两个独立操作。

## 构建和交付

- 使用 .NET 10 **SDK**。这台机器使用 `D:/dotnet`。只有运行时会导致 `RomPrep` 的 `dotnet run` 报找不到 SDK。
- 从仓库根目录按[项目说明](../../../../README.md)运行 `.\build.ps1 -RomPath <实际 ROM 路径>`。改过 ARM9 补丁或换 ROM 时加 `-ForceRecomp`，并确认补丁在本次构建中已应用。持久改动放在源码或补丁文件，`build/recompiled` 是构建产物。改过设置 UI 时核对包内的 `mm3_ui.dll` 已刷新。
- 自动测试命令为 `dotnet run --project tools/Experimental.Tests -c Release`。功能跑通后覆盖原测试包 `D:/workspaces/mm3-hunters-eye-test` 的程序文件，保留其 `data` 下的 ROM、设置和存档。Git 提交范围见[仓库开发规范](../../../../AGENTS.md)。
