# MMFX 游戏端

仅 MM3 合并中文版单机支持。用 [编辑器](../../../../tools/BattleEffects/README.md) 创建 .mmfx 文件放到游戏 data/battle_effects 顶层，重启生效。与副职业开关独立。无包则不额外安装动作钩子。查 log 中 MMFX 的 Loaded 和异常行。目录按文件名忽略大小写升序处理，同一绑定后者生效。具体角色优先于全部角色，同一角色下具体动作优先于任意动作。

BattleEffects.cs 中 InstallEffectPacks 由 ExperimentalFeatures.Install 调用。通过 SoldierTrial/MotionMapping.cs 的 020C499C 调用点 LR=020A3BC7，按 visual+6D 的战斗位置取得角色编号，并读取 visual+84 指向的类型 5 命令。+2 为技能 ID，+6 为位置加一。先匹配原动作号，再处理副职缺失动作。可选 Pose 只取当前精灵动作表中的画面，0206E914 暂时替换图片号，保留每帧时长和事件，返回后恢复。没有可借画面时保留原有逻辑。

Program.cs 按提交帧调用 NextFrame，NDSRenderer 的 Frame.slang 在上屏固定坐标混合透明像素。动作按最后一次匹配重新开始，离开战斗、恢复存档或联机时停止。没有阻止原版命中效果，也不修改伤害。快进会影响播放速度。实战分支及各种屏幕布局仍需核验。

MMFX v1 为 UTF-8 JSON。bindings 是 actor、skill、motion 的整数数组条目，actor 和 motion 允许 -1。pose 可空。count 为帧数，hold 为每帧持续的 1–12 个游戏帧，delay 为延迟。pixels 为按帧连续排列的 256 × 192 RGBA8 直通透明度数据，经 gzip 和 Base64 编码。其他字段供编辑器恢复图层，游戏只消费烘焙结果。单包上限 48 MiB，解压后总预算 256 MiB。修改协议需同步 editor.html 和本模块。运行 tools/Experimental.Tests 的 --mmfx 检查合成动作及画面恢复，可通过 MMFX_SAMPLE 指向原样导出的烈焰冲击进行往返验证。

## 自编人物动作

简易编辑器写入可选的 sequence 数组，每项 motion 为本人的精灵动作号，frame 为该动作内从 0 起的帧序号。最多 32 项。ResolveMotion 从当前精灵 +A8 读取动作表，逐项检查动作与帧范围后采样到原技能时间轴。某个来源不存在时放弃整条自编序列，回到单姿势或默认路径。poseOnly 为 true 时只替换人物，pixels 可以为空字符串，不创建上屏特效。旧包未带这些字段时行为不变。

## 导入 PNG 姿势

序列项 motion=-1 时 frame 指向 spritePixels 内的 Base64 RGBA8 数据，每格按字节数区分 64、128 或 256 边长，可混用，按实际长度计入内存预算。逻辑脚下锚点 (32,54)。最多 32 格，越界或长度错误跳过该包。MotionMapping 按原动作事件挑选画面，在合并版 0206E464（LR 0206EDA7）根据 R5 精灵实例和 R4 分部标记非阴影几何命令。NTRModern 传递标记，FrameRenderer.BattleSprites.cs 仅在找到对应多边形时替换身体。主屏以外、原版遮挡及动态镜头仍待实机核验。修改切分与预览见 tools/BattleEffects/easy.js。
跨职业画面由编辑器在保存时提取为 spritePixels。可选 motionFrames 按绑定动作号选择独立图片索引序列，优先于通用 sequence。主角台风猛烈削的 54 和 97 分别对应三段和四段。旧包仅有 look 字段不能提供其他职业的画面，需重新保存。
多个角色共用同一个包的像素及特效数据，bindings 按存档角色、技能和原动作号匹配。角色 -1 为全部人类，单人优先。每条动作序列最多 32 帧，跨分支共用的 spritePixels 最多 128 张。简易版导出由 Skills.csv 自动补齐附加动作，不需要为不同角色编写代码。
扩展战斗指令的防御和保护通过 ReadGuardFrames 读取 MMFX 自编人物主序列，不注册特技绑定，由 BattleCommands/DefenseArt.cs 直接使用 BattleSprite 的身体替换通道。姿势和脚下锚点沿用 MMFX 导入帧，见 src/ui/res/static/sprites/README.md。

BattleActorAppearance.Read 从合并中文版人物记录 0x021A0BCC + 0x70 × 人物编号的 +0x0D 读取当前外观。0、7 为主角普通和变身，1～6 与 9～14 为六职业男女，其他值不匹配。Load 扫描内嵌 sprites 和外部 data/resources/static/sprites 的 -skill-NN.mmfx，后者同绑定优先。Trigger 先查传统 data/battle_effects 指令绑定，再查外观、特技、动作号。变身专属技能仍不经过普通技能入口。日志搜索 MMFX 或 DefenseArt，所有职业组合尚未逐个实机验证。
