# 地图、朝向、队伍和车辆接口

适用合并中文版。源码 [NativeMapService.cs](NativeMapService.cs)，运行入口 [NativeFieldService.cs](NativeFieldService.cs)。静态索引可随时读取，实时状态和修改在 ARM9 模拟线程执行。当前没有传送按钮或自动切图。

## 从地图表查入口

[入口表 CSV](../../../../docs/research/dialog-display/MapEntrances.csv) 可用 Excel 按地图 ID 或代码筛选。同名室内、室外和剧情变体需分别核对。ID 以十进制显示。资源坐标为有符号定点整数，X/Z 为水平面，Y 为高度，4096 对应一个原版定点单位。它们和屏幕像素、可站立格子没有直接对应关系。

~~~csharp
using MetalMax3.NativeGame.Service;

var town = NativeMapService.Find(164);
foreach (var door in town!.Entrances)
    GameLogger.Info("MAP", $"{town.Name} {town.Code} / {door.Id} ({door.X},{door.Y},{door.Z})");
~~~

| 成员 | 输入与结果 |
|---|---|
| Maps / Find | 全表，或按地图 ID 查一条，越界返回 null。Code 对应资源，HasCop 是同名 COP 是否存在 |
| Current | 当前地图、进入时传入的入口号和实时 XYZ，走动后入口号不会随最近的门变化 |
| Nearest | 输入 Location，按水平直线距离返回最近的入口候选。没有入口时为 null，跨楼层会误判 |
| Party / Snapshot | 读取队伍位置、角色 ID、车号、坐标、朝向。Snapshot 还含 Location 与 Tow。255 为空，Point 为空代表尚未生成跟随坐标 |
| Face | 仅在自由行动回调里修改队长向量，North 为负 Z，East 为正 X。返回写入读回是否一致。下一次原版移动会改变方向 |
| Verified | 是否在已实测的目的地列表内，不能代表任意来源和剧情都安全 |
| Request | 提交一次切图，返回是否排队。completed(before, after) 在原版恢复行动时读取新状态，拒绝或无法安排读回时 after 为空。读档会清队列，不保证回调 |
| Travel | 已在 TrySchedule 内才用此同步入口。true 表示目标编号已写入，尚不能读最终落点。切图后立即结束该回调 |

## 从剧情请求传送

~~~csharp
bool queued = NativeMapService.Request(163, 1, (before, after) =>
{
    if (after == null) { GameLogger.Info("MAP", "未切图或未能核实落地"); return; }
    GameLogger.Info("MAP", $"{before.Location} → {after.Location}，队员 {after.Members.Length}");
    NativeFieldService.TrySchedule(_ => NativeMapService.Face(NativeMapService.Direction.East));
});
~~~

默认 allowParking=false，队员乘车或牵引时拒绝。明确接受原版停车行为可传 allowParking:true。存档 3 携车号 4、10 和牵引 5，进入室内后原版确实会清除乘车关系。地图实体、跟随路径、同乘显示和停车由游戏切图流程处理，服务不把车号强写回室内。没有保证跨地图保留车辆、召回停车位置或强行对齐队友的功能。队友可能在走动后才出现。

默认 experimental=false。只开放 163/1、164/2、164/3、1/8、2/2、202/1、202/0。最后一个为实测的默认入口特例。开启 experimental 仍要求目标在目录中存在对应对象。未测试入口可能出现剧情异常、卡死或错误落点，使用隔离副本。拒绝同图切换，不支持任意 XYZ 强制瞬移。坐标数据用于定位，原版会修正落点高度和站位。

## 数据来源与复现

在仓库根目录运行下列命令，重新构建宿主使嵌入资源生效。

~~~powershell
python tools/export_map_catalog.py build/dialog-pages/data/mm3.nds
~~~

- 通过 NitroFS 和 PAK 树读取 xls/data 中 MAP_INFO.ARR 的 363 条 20 字节记录，按 +2、+4 查询 MAP_INFOW.NAM、MAP_INFOA.NAM。使用 NativeGlyphMap 和 8 个 LC12.NFTR 人工校字，仅用于本表。地名按 ROM 短名保留，人工校字待复核。
- [NativeMapCatalog.json](../Resources/NativeMapCatalog.json) 关联 SubMap 的 CODE_ATT.COP。依 020631F0 遍历变长对象，以类型 0x1002 作为入口候选。358 条地图有 1075 条关联，含共享资源。同名资源不代表相同的剧情状态。
- [对象表 CSV](../../../../docs/research/dialog-display/MapObjects.csv) 另存 SubMap 与 World 全部 8570 个非终止对象，含未挂接资源。0 是世界地图，使用分区资源。79 缺同名 COP，322、335、361 无 0x1002。这五项未推测可用入口。世界分区、脚本生成点和原版默认回退点需另查。
- 020633DC 参数来自 02032DE6。0219C096 和 0219C08A 是地图与入口。0219C12C 为队伍映射，0219C9AC 起每 0x140 一行，+0x68 是方向，+0x74 是坐标。0219F804 开始为驾驶位，+3 牵引、+4 狗座。调试时在下一次自由行动比较 Snapshot，勿以原版函数返回瞬间的旧坐标判断失败。