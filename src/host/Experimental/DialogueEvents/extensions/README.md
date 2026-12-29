# NPC 内容目录

## 修改位置和初始朝向

启动 dist/mm3.exe 时默认读取嵌入在 mm3.dll 中的配置；若 dist/data/extensions/npcs 下放了同名文件则优先覆盖（见上层 README「配置加载」）。源码下的同名文件用于打包嵌入。F8 保存只改运行目录，若外部文件尚不存在会先导出嵌入内容再写回。修改 JSON 后重启游戏，带 --dev-tools 进图。即时档若已认领原来的节点，会沿用快照现场。请切到别的地图再回来，或在 F8 自定义 NPC 页回收后选“按配置位置生成”。

- 默认邮差改 courier/npc.json，向导改 guide/npc.json。一个目录可放多人，但该目录的 dialogue.json 必须有完全对应的 npcs，不能让另一个启用的目录重复注册同一个 id。
- direction 取 0 南、1 西、2 北、3 东。X 正向朝东，Z 正向朝南。坐标用原版定点单位，40 单位在此场景几乎看不出位移。可先在 F8 查看实际 XYZ，再选空地尝试移动约 3000 单位。地面高度和占位都要通过检查。
- 查看 dist/log 最新日志的 NPC-EVENT，区分整包 ID 不匹配、落点拒绝、快照认领和 spawn=ok。


## 第三十五阶段　跨地图示例

[地图放置表](examples/maps/npc.json)和[对话表](examples/maps/dialogue.json)包含 5 个独立角色。测试时在运行目录 data/extensions 下停用其他示例和默认角色包，将 examples/maps 整个复制为 npcs/maps。与 ten 使用相同测试 ID，请勿同时启用。带 --dev-tools 重启，在 F8 → 自定义 NPC 核对当前地图。复制示例前先保护已编辑的内容。

|地图|测试入口|自动 local|面对 NPC 的方向|“你是谁”事件|
|---|---|---|---|---|
|164 泣母镇室内|槽 8 或入口 2|45|北|34001|
|163 泣母镇室外|1|45|北|34002|
|165 泣母镇室内|4|45|南|34003|
|1 麦秆室外|1|139|东|34004|
|2 麦秆室内|2|139|北|34005|

新角色直接修改 map、坐标、贴图和字符串 id，并在 dialogue.json 同步 id。建议删除 local 由注册器分配。不同地图可复用 local，id 跨地图仍须唯一。坐标按测试入口选取，其他存档或剧情中可能被占用。F8 当前地图第一页显示候选号，实际是否生成看自定义 NPC 页。详见[全图范围及限制](../../../NativeGame/Service/README.Npc.md)。

每个 npcs 子目录包含 npc.json 和 dialogue.json，共用事件数组放在 common-events。当前仅在合并中文版的 --dev-tools 下启用，存档 8 可直接测试。修改运行目录 data/extensions 后重启，编辑方法、编号限制和测试见[注册器说明](../README.md)。

```
字段	用途
id	自定义 NPC 唯一身份
map	所属地图编号
local	可选，按地图自动分配。旧包仅在 164 可显式使用 24 或 2
model	人物外观贴图编号
x	地图 X 坐标
y	地面高度
z	地图 Z 坐标
direction	人物朝向 0-南,1-西,2-北,3-东
autoSpawn	进入地图时是否自动生成
````

[多人放置示例](examples/duo/npc.json)与[对应台词](examples/duo/dialogue.json)按 ID 配对。示例未自动启用。使用时停用原两个包并复制 duo 到 npcs 下，local 可省略。此示例使用地图 164，每张地图跨目录合计最多 10 人。

## 第三十四阶段　十人测试包

[放置表](examples/ten/npc.json)和[对话表](examples/ten/dialogue.json)不会自动加载。用隔离运行目录，停用其他 NPC 包，把 data/extensions/examples/ten 整个复制到 data/extensions/npcs/ten，再带 --dev-tools 读槽 8。F8 → 自定义 NPC 应显示 10/10。旅人 1 至 10 选择“你是谁”会触发 34001 至 34010，只显示测试编号。文字中的编号是假定只有本包时的预期值。

要重现 3 人或 5 人测试，请同时截取 npc.json 数组及 dialogue.json 的 npcs、events 数组的前 3 或 5 项，重启后再读原槽。只对比 local 会漏掉生成失败，请同时核对在场标记。切图和回收步骤见[服务记录](../../../NativeGame/Service/README.Npc.md)。
