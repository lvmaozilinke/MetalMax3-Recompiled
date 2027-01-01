# 公共图标

ride_vehicle_0.png 至 ride_vehicle_14.png 为用户提供的汉化版包裹选车图集，按图集顺序编号。2 号即时存档中 vram.data 偏移 0x34190 起按 32 像素宽、21 行间隔读取索引，0x8F260 为 BGR555 调色板，索引 0 透明。运行时只读嵌入 PNG，不读取该存档。替换时保留 32×20 透明画布。战斗选车使用 BattleDogMenu 的图号映射，摩托仍受乘车规则限制。

游戏运行时将透明 PNG 放入 data/resources/static/icons，重启后生效。任意 RmlUi 组件均可使用 res/static/icons/文件名.png。host.cpp 的 EmbeddedFiles 按 data/resources/static/icons、旧 resources/static/icons、旧 data/battle_menu、内存头像或 DLL 内置图片的顺序查找。src/host/SharedIcons.cs 检查可选替换文件；没有独立素材时使用内置同类图。内置 PNG 源文件在 src/resources/ui/images/icons/shared，由 CMake 嵌入 mm3_ui.dll。

| 类型 | 列表 | 标题 |
| --- | --- | --- |
| 普通 | item_normal.png | item_normal_header.png |
| 恢复 | item_heal.png | item_heal_header.png |
| 战斗 | item_battle.png | item_battle_header.png |

- 固定大炮、固定机枪和固定 S-E 在攻击预览和武器列表中共用 weapon_fixed.png。可在 battle-command/theme.rcss 分别用 .preview-icon.weapon_fixed 和 .weapon-icon.weapon_fixed 调整大小。普通武器用 weapon_main.png、weapon_sub.png、weapon_se.png、weapon_human.png、weapon_shell.png。模式用 mode_motorcycle.png 和 mode_human.png。
- 技能用 skill_human.png、skill_tank.png、skill_motorcycle.png、skill_heal.png。技能 ID 配置默认内嵌，可在以下路径覆盖  data/battle_menu/skill_icons.json。
- 指令用 attack.png、ride.png、skill.png、item.png、other.png，光标用 dlg_cursor.png。角色头像可用 eye_00.png 至 eye_15.png 覆盖内存头像。
- 验证时开启扩展战斗指令，读存档 1，切换道具分类、武器和主副职页。替换某一类标题不应改变列表行。

默认 PNG 保存在此源码目录，修改后重建 mm3_ui.dll。编译、发布和启动均不自动导出 PNG。旧版 data/battle_menu/eye_*.png 为自动生成的旧头像，不作为替换源。
标题图兼容 _title.png 与 _header.png，外部替换优先，同一层优先 _header。缺少标题时复用该类列表图。

## 高清素材尺寸

使用透明 PNG，按实际纹理宽高等比缩放，以下是建议画布，不是硬性尺寸。透明留白会参与缩放，同类图标请保持一致的留白比例。

| 用途 | 比例 | 推荐像素 |
| --- | --- | --- |
| 道具、标题、技能分类、摩托与人形切换 | 1:1 | 128×128 或 256×256 |
| 横向武器、弹药 | 2:1 | 256×128 |
| 角色眼部头像 | 7:4 | 224×128 |
| 主栏指令（含原图右侧透明区域） | 32:17 | 256×136 |
| 手指 | 46:41 | 184×164 |

skill.png 是主栏特技按钮。列表按技能 ID 从 src/host/Experimental/BattleCommands/skill_icons.json 读取 Icon 键，文件名为 skill_加键名再加 .png。改源码默认 PNG 后重建 UI；单机替换使用 data/resources/static/icons 并重启。data/battle_menu/skill_icons.json 存在时覆盖默认映射。

战斗武器和特殊炮弹列表的标题使用 tank_0.png（摩托）、tank_1.png（赛车）、tank_2.png（坦克）。当前素材为 128×128 透明 PNG，车号由 battle-command 动态叠加。替换时保留车身周围留白，或在组件 theme.rcss 中调整相应的 .vehicle-icon。
