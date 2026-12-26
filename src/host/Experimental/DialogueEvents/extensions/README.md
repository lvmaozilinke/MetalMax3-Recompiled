# NPC 内容目录

每个 npcs 子目录包含 npc.json 和 dialogue.json，共用事件数组放在 common-events。当前仅在合并中文版的 --dev-tools 下启用，存档 8 可直接测试。修改运行目录 data/extensions 后重启，编辑方法、编号限制和测试见[注册器说明](../README.md)。

```
字段	用途
id	自定义 NPC 唯一身份
map	所属地图编号
local	当前复用的原版 NPC 定义编号 
model	人物外观贴图编号
x	地图 X 坐标
y	地面高度
z	地图 Z 坐标
direction	人物朝向 0-南,1-西,2-北,3-东
autoSpawn	进入地图时是否自动生成
````

[多人放置示例](examples/duo/npc.json)与[对应台词](examples/duo/dialogue.json)按 ID 配对。示例未自动启用。使用时停用原两个包并复制 duo 到 npcs 下，local 可省略。仅支持地图 164 的两个空闲载体。
