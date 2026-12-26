# 地图 NPC 浏览器与服务

## 自定义 NPC 转身和换装

合并中文版交谈入口 02064AD4 在 LR 02064B0B 处查找定义，自定义分支返回空定义，跳过原版后续处理。FacePlayerForTalk 按 NPC 到队长的 X/Z 位移较大轴选方向，等距时优先 Z，同位置不转。由交谈钩子保护寄存器，结束时 RestoreTalkDirection 复核节点所有权再恢复现场朝向。预览不触发。

合并中文版 02037968 加载 TEX 后调用 02036F70(actor,0,0) 固定首帧。只更新方向向量和 02032ADC 时，+C4、+C8 已变但画面仍朝南。NativeNpcControl.Control 在自建节点换装或转身后检查节点 +D8 的 0x10 位，必要时调用 02036F70(node+0x44,-1,0) 恢复按方向选帧。原生剧情对象不解除固定帧。参见[位置配置与读档注意事项](../../Experimental/DialogueEvents/extensions/README.md)。

## 第三十五阶段　分地图编号、交谈与即时档

合并中文版单机，启动参数 --dev-tools。以下为当前规则，旧阶段的固定范围仅作历史记录。入口见[五图示例](../../Experimental/DialogueEvents/extensions/README.md)。

- [编号表](../Resources/NativeNpcRanges.json)逐图列出原版表长、占用号和起点。通过 tools/map_rom.py 的 npc_group 读取 MAP_INFO 每条 20 字节记录 +0 的逻辑名称前三位匹配 MSG，+4 的资源名找 COP。商人营地 #336、#338 都加载 C02 场景，消息表分别是 C01、C03，实测分别 32、12 条。不能用资源名前缀统一查表。
- `NativeNpcService.FirstExtra(map)` 返回 max(NPCT 字节数 / 32, 最大 COP 人物编号 + 1)，返回 0 时关闭。18 张地图的 COP 已用到表外号。例 #338 起点仍为 32。IsExtra(map,local) 检查起点起连续 10 个号。SupportsSlot(map,local) 另允许 #164 的旧载体 24 和 2。每图最多注册 10 人，其他图可以重复使用局部号。F8 → NPC → 当前地图看候选范围。
- 扫描 363 条，356 张有候选段。#0 世界图的 FIELD 表有 202 项，分区 COP 共 59 个不同人物编号，暂不开放分区加载。#79 缺少同名 COP。#352、353、356、357、359 未找到非空 NPCT。未逐图验证 356 张。候选段不保证剧情、地形和外观可用。
- NativeNpcLifecycle 在创建和交谈前校验表长及 SHA-256。每条首 4 字节加载后会变化，校验副本置零，保留后 28 字节。另核对原版管理器查重和节点所有权。扩展号走 020716DC，旧号仍按模板和 TEXT 校验。不要用扩展号索引 NPCT。NativeLandingService.TryGround(c,scene,point,out dest,out reason,movingNode) 返回占位 NPC 号、支撑面、高度差或障碍物等原因。队伍占位在上层另查。
- 现场编辑和回收仍用 SpawnOrRemove、Control。调用者通过当前地图和局部号查找角色，对话按现场节点复核。即时槽保存和认领见 [dev.npcs](../SaveExtensions/README.md)。无配对记录不接管已有节点，切图可重建。载具或牵引状态不生成，恢复步行后可用 F8 创建或重新进图。

### 现有存档隔离实测

1. 槽 8 通过临时地图回调依次 Travel 到 163/1、165/4、1/1、2/2、164/2。每图一个自定义角色，场景总数依次 21 → 19 → 3 → 51 → 22 → 21。模拟方向键后按 A 交谈，分别命中 34002、34003、34004、34005、34001。仅写朝向向量时部分图没有触发，复测使用实际方向输入。部分入口用 experimental 参数，未更改传送白名单。
2. 另用临时测试包在身边创建，#108 的 879 号北侧被障碍物拒绝，南侧创建并交谈。#202 步行创建 7 号成功。#336、338、337 分别创建 32、32、9 号并触发各自事件。槽 3 在 #202 非步行状态被拒绝。未测试世界地图动态分区。
3. 在隔离目录分别保存 1 人、10 人即时槽，再启动加载。配对数据认回 1/1、10/10，首人命中 34001。仅复制十人快照而不带配对数据时，十人均提示未认领，没有再生成或接管。测试代码已移除。

## 第三十四阶段　地图 #164 扩展编号

合并中文版 H01 明奇室内，单机 --dev-tools。见[十人包与缩减步骤](../../Experimental/DialogueEvents/extensions/README.md)。NativeNpcLifecycle.cs 中 当时的 SupportedSlots 只列出 45–54，SupportsSlot 另接受旧包的 24 和 2。最多注册 10 人，SpawnOrRemove 在运行时也限制同时持有 10 个节点。上限是测试范围，不是引擎极限。

- 原版 NPCT 有 45 条，每条 32 字节。扩展号不能传给 02060440，它会读取不存在的记录。校验表特征、管理器地址和虚表后调用 020716DC(manager, 10, 0x1004, local)，再换 TEX。ReadScene 中扩展对象的 Model=10 是创建模板，实际外观见 F8 自定义 NPC 页。扩展号没有原生 TEXT，交谈按 local 和节点所有权路由。勿将其当作原版事件编号。
- 创建示例为 `SpawnOrRemove(c,45,false,Facing.South,fixedPoint:new V(-10451,-1,25791),costume:10)`，V 为 NativeMapService.Vector。仅限地图回调。返回 null 表示成功。需要交谈时应由 CustomNpcRegistry.Create 关联配置，直接创建节点不会注册对话。回收传 `SpawnOrRemove(c,45,true,expected:obj.Node)`，obj 来自当前场景。旧节点不能用于下一次进图。
- 使用槽 8 副本，开局向前交谈后持续向北，Z 从 28791 到 27459 停住。回收 45 后继续向北可到 19134。通过 Travel 依次进入 #163 入口 1、#164 入口 2，回图后按节点逆序回收全部，再按配置重建。三组均检查 45 号的阻挡，未逐人测试每个方向。

|新增|首次总数|回收 45 后|#163 扩展数|回图总数|全部回收后|重建总数|
|---:|---:|---:|---:|---:|---:|---:|
|3|23|22|0|23|20|23|
|5|25|24|0|25|20|25|
|10|30|29|0|30|20|30|

三组分别按键命中首人事件 34001。十人同场另用临时测试代码轮换面前的人物，再逐个按键选“你是谁”，依次命中 34001–34010。

首轮 47 号在 (-13451,-1,28791) 读档时可创建，回图时落点检查拒绝，三组均少一人。改为 (-7451,-1,19791) 后通过。没有放宽碰撞检查，也不自动搬移失败的 NPC。采样时场景有效，NPCT 1440 字节与首次生成后的快照一致。未验证其他地图、长时间循环或含扩展节点的即时档恢复所有权。

## 第三十二阶段　已验证的两个载体

[注册器、目录配置、F8 编辑和验证](../../Experimental/DialogueEvents/README.md)。合并中文版 #164 使用 H01 的 24（模型 10、TEXT 0x3A4C）和 2（模型 19、空 TEXT），均无原生回调。SpawnOrRemove(ctx, local, remove, side, expected, fixedPoint, costume) 要求自由行动回调，fixedPoint 为空时 side 表示玩家哪侧，否则表示人物朝向。回收校验 expected 和本次所有权。Owns(scene, local) 与 IsOwnedInteraction(local, node) 按节点核验。场景析构通知和读档重置仅清理所有权，不强制释放原版节点。进图自动创建由注册器负责。下方旧阶段的手动创建步骤适用于关闭自动生成的配置。

合并中文版单机，默认关闭。用 --window --autostart --dev-tools 启动，在地图自由行动时按 F8，向下滚动左栏选择 NPC 浏览器。打开时列出当前地图，关键词留空可全列。输入后点击当前地图或全游戏搜索，每页 12 条，列表底部翻页。详情第一行返回。再次点击当前地图刷新坐标。普通查看无需 --inspect-npc，不写最近交谈文件。

## 定位角色

优先搜索地图 ID:局部编号，例如 202:1。也可以搜猎人办事处、明奇、记录中心、H17_N1、H01、消息十六进制 ID、台词片段或同号贴图名。数字同时匹配地图号和局部号。● 表示原版对象链里有这条记录，不保证其当前可见或可对话。地图内会移动的角色以对象 XYZ 为参考，配置 XYZ 是 COP 原始定点坐标。未定位或未放置仅表示本次未匹配到地图编号或对象。

| 查询 | 资源与回调 | 核对点 |
|---|---|---|
| 202:1 | H16.MSG / H17_N1 | 恶徒博物馆猎人办事处，模型参数 23，配置 (-33654,-1,-1987) |
| 163:1 | H01.MSG / H01_SOTO_N1 | 泣母镇记录中心，模型参数 24，配置 (-51829,0,-4917) |
| 164:11 | H01.MSG / H01_MINTI_N1 | Dr.明奇，模型参数 54 |
| 164:37 | H01.MSG / H01_MINTI_N3 | 存档 8 实际交谈回调，原始 NAME 为空，不能靠姓名反推交互对象 |

202:1 的脚本是 H16.NUT，函数名 H17_N1，静态调用 +1170 _M 0xC59111B7 可以查到“有钱人”。同一地图多个角色共享 TEXT +0，不能把那条候选当作实际问候。项目自定义 NPC 标识 hunter-office.h17 属于扩展配置，目录不改这个标识。局部号跨图复用，回调也能由多个对象共享。建议自定义事件用地图号、局部号、回调三项一起核验，不能保存浏览器内部行号。

## 调用与文件

NativeNpcService.cs 提供嵌入式目录 All、Search(query,map) 和对象快照 Current()。Search 返回 Index 和 Row，Index 仅供本版本 UI 导航。Current 只在模拟线程地图自由行动回调内调用，ReadScene(ram,map) 也能接收离线 4 MiB 主存。Scene.Valid 为 false 时只参考静态配置。无修改或触发事件的接口。

~~~cs
var scene = NativeNpcService.Current();
foreach (var (_, row) in NativeNpcService.Search("猎人", scene.Map))
{
    scene.Objects.TryGetValue(row.Local, out var obj);
    Console.WriteLine($"{row.Map}:{row.Local} {row.Name} {obj?.Binding ?? row.Data?.Binding}");
}
~~~

- Resources/NativeNpcCatalog.json 由 mm3.csproj 嵌入。Experimental/DeveloperTools/NpcBrowser.cs 负责列表、坐标、详情和分页，DeveloperTools.cs 分发查询与现场控制命令。UI 在 src/ui/res/components/developer-tools/panel.rml 的 page13 片段和 developer_tools.cpp。未接管对话。
- 地图代码对应 SubMap/<CODE>_ATT.COP，世界图对应 World/WORLD_ATT.COP。020631F0 处理变长对象，类型 0x1004 的首个 u16 是本地编号。普通图按逻辑场景名的前三位匹配 MSG，世界图用 FIELD。共享资源保留多张图，特殊分区、剧情替换和备用包仍需验证。
- NPCT 每条 32 字节。+0 指 NAME 偏移，+4 为标志，低 16 位经 02061DE8、02071788 传入对象创建流程，作为模型参数。+8 为最多 16 字节的回调，+24 为 TEXT 偏移。TCRC 关联消息键。Char/NPCnnn.TEX 只表示同号贴图存在，不能据此确定最终模型、换装、调色板或动画。NAME 使用现有字形表，仅对“记录空心”作局部校正，台词仍可能有缺字、错字和控制符。
- 02064AFA 取对象 +0x22 的编号，02064B06 调用 0206F570 查询。0x0219C0B8 指向消息管理器，+0xB4 为表指针，+0xB8 为数目。0x0219C0D0 指向对象管理器，+0x14 为链首，+0x1C 为数量，节点 +0x0C 为下一项，+0x20 为类型，+0x74 为 XYZ。限制主存范围、数量和循环链。动态模型和回调在详情独立显示。
- 事件区优先显示同包同名 NUT 函数，跨包仅展示唯一同名候选。+数字是脚本偏移，不是通用事件 ID。取本包或 COMMON 的消息。静态脚本解析只覆盖索引支持的命令。空调用列表不代表没有事件。TEXT 偏移为 0 且有回调时不按该候选正文匹配，详情仍可查看。对照 F8 的 NPC 与字形页检查实际交谈。

## 重新导出与检查

在根目录用同一版本 ROM，先准备已有字形表、npc-dialogue-all.json 和生成的 ARM9 目录。map_rom.py 是地图和 NPC 导出器共享的 NitroFS、PAK 和 COP 读取模块。

~~~powershell
$rom = 'build/shop24/data/mm3.nds'
python tools/export_map_catalog.py $rom
node tools/index_npc_dialogue.mjs $rom build/recompiled/ARM9 build/npc-dialogue-index.json
python tools/export_npc_catalog.py $rom
python tools/check_npc_catalog.py (Get-ChildItem build/dialog-pages/data/saves/slots/slot?.mm3state).FullName
~~~

导出后重编宿主。当前 ROM 有 73 个 MSG，2805 条非空定义，2035 条带回调。1142 条有同包函数，781 条为跨包候选，727 条至少有一个已提取调用。190 种模型参数，2750 条定义有同号贴图。目录 3078 行包括地图复用、101 条未匹配地图号的配置及 252 条未绑定 COP 的定义。284 张地图有编号匹配的 NPC 配置，75 个地图对象行缺定义，保留坐标。数量不代表独立角色总数。

八个原始即时槽离线核对共 118 次对象记录，编号、模型参数、回调一致。F8 点击测试用 2、3、7、8 的隔离副本，202 号图 6 个对象，164 号图 20 个对象。用上阶段 .sav 冷启动到 163 号图读取 18 个对象，翻第二页、详情、返回和中文搜索通过。测试记录在本地 build/lab27/npc28.txt 和 build/lab28/npc28.txt，临时自动点击已移除。未逐图实测。

## 第三十阶段　地面探测和可交谈 NPC（当前版本）

适用于合并中文版单机。用 --window --autostart --dev-tools 加载测试槽 8，步行自由行动时按 F8 → NPC 浏览器 → 当前地图。第 1 页顶部选择方向（默认 2 北），7 秒内点击两次创建。关闭面板按 A，继续按 A 翻页。对话结束后重新打开当前地图，点两次回收。实验仅开放泣母镇明奇室内 #164。测试期间请勿覆盖正常存档。

### 接口与边界

在 NativeFieldService.TrySchedule 的回调内调用。返回 null 表示成功，其他字符串是拒绝原因。以下两段应在不同的自由行动时刻执行。

~~~csharp
// 创建。先选择一块空地，玩家与 NPC 会相向。
string? error = NativeNpcService.SpawnOrRemove(ctx, 24, false, NativeNpcService.Facing.North);
~~~

~~~csharp
// 回收。只允许本次创建的节点，不能拿原生 NPC 当作实验对象。
var scene = NativeNpcService.Current();
if (NativeNpcService.Owns(scene,24))
{
    uint node = scene.Objects[NativeNpcService.CourierSlot].Node;
    string? error = NativeNpcService.SpawnOrRemove(ctx, 24, true, expected: node);
}
~~~

- NativeLandingService.TryGround(ctx, scene, candidate, out ground) 从队长 +10（0219C9BC）读取地图结构，调用 02031160 取支撑面。无地面返回 int.MinValue。中心和周围八点采样，容许高度差 512。按地图 +1D38、+1D3C 取形状列表，用现有 02030D38 实现检查类型 2、3、5，另检查可见 NPC 占位。足迹半径、容差和间距均为本实验参数。调用后恢复栈指针、易失寄存器与标志。
- NativeNpcControl.Approach 对队伍每个有效落点先检查再整体移动，沿所选侧偏移 4096，失败请换侧。只开放步行，乘车或牵引时拒绝。创建在玩家一侧 3000 处，另检查队友。没有模拟整条步行路径，薄墙、脚本触发器、多层结构和斜坡仍可能误判。手动 XYZ 和归位继续允许调试特殊高度，不经过此检查。
- NativeNpcLifecycle.cs 只允许当前 H01 消息表中 #24、标志 0x0A、空回调、TEXT +0x3A4C。该定义在 #163 有原有放置，室内 #164 原先未加载。新增的是原生对象实例，沿用原版文字和交谈流程，没有新增字码、NPCT 表项或事件脚本。
- 020BDC98 查重 → 02060440(0x1004,24) → 重新遍历链表获取节点。仅置可见位可能有对话却看不见角色。先注销再注册显示，使用 #10 贴图并朝向玩家。回收按 02035ED4 的单对象分支，02026E04 检查本版堆头（节点前 24 字节，步长 488，数量 1）和虚表，020BFF40 析构，02026CE8 释放，再核对链表。切图由原版清理，NativeFieldService.Install 安装析构观察，Reset 读档时丢弃所有权。即时档可能保留对象，但重读后工具拒绝认领或删除，需离开地图或恢复干净副本。

### 验证与后续

槽 8 隔离副本。无地面点 (-5951,-1,34791) 被拒。服务连续五轮 20 → 21 → 20，拒绝重复创建和删除原版 #11。F8 自动点击两轮创建回收，明奇西侧步行传送通过。默认北侧创建于 (-10451,-1,25791)，原版交谈记录命中 #24，显示木箱和衣柜提示，按 A 翻页结束后可回收。另一次保留实例出门，观测到 020BFF40 命中并进入室外。未做长时间堆泄漏统计、全图验证或自定义脚本。临时探针已移除。开发机记录在 build/lab27/npc30.txt、ui30.txt、pics30h、pics30i。下一步验证自定义事件路由及切图重建，先区分地图号、运行时所有权和共享定义，避免影响原有 #163:24。

## 第二十九阶段　现场控制（历史，传送限制见上方第三十阶段）

合并中文版单机调试。打开 F8 → NPC 浏览器 → 当前地图 → ● 条目的详情。只有通过虚表、自指针和附件范围检查的实例提供按钮。修改要在 7 秒内用相同参数再点一次。请用测试副本，切图或脚本可覆盖修改，即时存档可能保留现场内存。没有新增持久化或修改 ROM。

|操作|实现与边界|
|---|---|
|移动、归位|输入带符号的 X、Y、Z 原始整数。按 02032C70 写 +74 坐标、+90 高度并清 +48 的掩码 2。归位取静态 COP 坐标，不还原剧情移动进度。|
|转身|方向 0 南、1 西、2 北、3 东。更新 +68 向量并经 NpcSetDir 的 02032ADC 更新 +C4、+C8 和动画。特殊贴图可能没有四向帧。|
|隐藏、显示|SetNpcVisible 的 02035F88 调虚表 +10，再改 +24 掩码 2，最后通过 02060300 改可见位表。本工具仅执行前两步，重复操作跳过注册。隐藏不销毁，不保证关闭碰撞或交互。|
|换装、试穿、还原|调用 NpcSetTex 内部 02037968(local,0,id,0) → 020BEFF0。更换普通 NPC 的 TEX 外观，不替换骨架、逻辑或 NPCT。可参考同图最多六种其他配置外观。编号框预填配置值，无法反查当前实际贴图。还原取同号默认贴图，剧情变体不保证恢复。|
|传送|同地图，按所选侧距离 4096，队长面向目标。平移 0219C9AC 起步长 140（十六进制）的有效队伍行，跳过隐藏行，拒绝牵引。没有地面和障碍检测，柜台、楼层及独立交互点可能落入不可走区域。无法移动时重读测试副本。未验证多人跟随历史、乘车同步和跨图。|

NativeNpcControl.cs 与 NativeNpcService.cs 共用一个类型。以下代码放在 NativeFieldService 的地图回调中，ctx 为当前 RecompContext。Control 成功返回 null，失败返回原因。每次重新读取现场，地址不能跨读档保存。同址重建同号对象无法单靠地址区分。

~~~csharp
var scene = NativeNpcService.Current();
if (scene.Map == 202 && scene.Objects.TryGetValue(1, out var npc) && npc.Binding == "H17_N1")
{
    var target = new NativeNpcService.Target(scene.Map, npc.Local, npc.Node);
    string? error = NativeNpcService.Control(ctx, target, NativeNpcService.Operation.Costume, 24);
}
~~~

### 创建和销毁研究（静态追踪，未开放执行）

- 地图装载 02061DE8 从 COP 取放置项，走管理器虚表 +8 的 02071788，初始化入口 020C0110。
- 脚本 CreateNpc 020369D4 用 020BDC98 查重，通过 02060440(0x1004,local) 查已有定义。管理器虚表 +C 的 020716DC 经 0207175C 分配、020BFEDC 构造、020C0198 初始化、02071728 登记，写 +28 自指针再调用 020717CC。仅给一个新编号仍缺 NPCT 和资源。
- NpcRemove 02035ED4 查对象后由 02026E04 按堆元数据执行虚表析构（标准对象 020BFF40），最后 02026CE8 释放。不能只摘链或清空指针。
- 后续先在隔离场景用已有未放置定义验证创建、交谈、销毁和反复切图，核对对象数、贴图引用和脚本句柄。再为自定义内容建立稳定 ID 与本图局部号映射，解决定义表容量、可见位表、事件路由和读档重建。

### 现场验证

隔离副本 3（202:1）和 8（164:11）自动点击 F8 详情、转身、负坐标提交、隐藏、显示、换装、传送。3 牵引时传送被拒，8 步行通过。另以服务探针验证 202:1 从 X -33654 到 -29558、换 #24 和还原 #23，164:11 西侧落点 (-15397,-1,9204)，164:37 南侧 (-11317,5385,18900)。后者是独立交互点，高度与明奇本体不同。局部号和回调字段保留，未验证换装后所有剧情。槽 2 本次未触发自由行动探针。临时探针已移除。日志在本地 build/lab27 的 npc29.txt 和 ui29.txt。

## 第三十一阶段　实例身份与自定义交谈

[邮差配置、事件路径和测试](../../Experimental/DialogueEvents/README.md)。默认开启开发工具的合并中文版在 #164 创建后使用自定义台词。NativeNpcLifecycle.cs 的 IsOwnedInteraction(local,node) 复核本次实例所有权和载体指纹，原版共享定义保持不变。读档不自动认领。上一阶段原版提示仅在未接管时出现。

## 第三十三阶段　场景加载

NativeFieldService 在 02060A7C 返回且 LR 为 02063BBB 时通知 OnEnterField，处于原版切图刷新之前。保留自由行动入口兼容即时存档，按地图去重。SupportedSlots 控制可自动分配的编号。见[配置和时序验证](../../Experimental/DialogueEvents/README.md)。
