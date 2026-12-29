# NTRModern 运行时与即时存档

本库提供 NDS 内存、视频、时钟等硬件模拟，宿主通过 LibRecomp 使用。NTRModern.csproj 面向 .NET 10。MachineState.cs 的 Capture 和 Restore 按区块保存及恢复机器状态，VRAM.cs 管理显存物理数据、银行控制寄存器和 CPU 地址映射。

## 读档时的显存映射

启动加载即时存档或进程内恢复时，Restore 写回 vram.data 与 vram.control 后立即调用 VRAM.MapPages。Pages 是由控制寄存器派生的页表，不在快照中保存。直接恢复数组不会触发 WriteVRAMCNT，若不重建，首次 DMA 可能丢失写入，直到游戏再次配置银行。MapPages 与 Reset、WriteVRAMCNT 共用，不清除显存数据，不改变存档格式。此修复对所有走 Restore 的即时存档生效，与高清文字开关无关。

## 验证与维护

用 .NET 10 构建 NTRModern.csproj，确保宿主加载本次生成的 NTRModern.dll。当前合并中文版可用存档 6 冷启动，检查获得护镜提示的前几十帧。若发生缺字，检查 Restore 后的 VRAMCNT 和 Pages，再查 DMA 目标。改变银行映射规则时检查 CPUMapping 与 MapPages，避免仅修改读档路径。回放输入及验证边界见[对话显示交接](../../docs/research/dialog-display/HANDOFF.md)。

## 即时读档后的几何处理

GeometryEngine.cs 的 Execute 按 GX 命令分发。矩阵加载和乘法的局部变量限定在各自 case 的块中，避免其他命令分配捕获变量的闭包。保留这两个作用域。

GeometryEngine.Polygons.cs 的 Clip 为每个线程保留两份临时顶点列表。每个轴先裁正面、再裁负面，然后按原顺序处理颜色。临时列表只用于同步、非重入的裁剪，输出顶点列表仍独立分配。IsHiddenOneDot 逐顶点检查屏幕位置和深度，避免捕获谓词。

随 NTRModern 自动启用，依赖宿主的几何命令流。调试时比较同一槽位、同一视角的分配量和帧率，检查屏幕边缘和单点多边形。当前只在静止地图做了性能采样，复杂战斗与其他地图仍需回归。

SoldierTrialHooks.cs 为合并中文版战斗特技窗口提供可选切页、构表、次数上限和确认回调。默认未注册，入口、调试与适用范围见[士兵测试模块](../../src/host/Experimental/SoldierTrial/README.md)。

合并中文版单机副职业由宿主 SoldierTrial.Install 注册 SoldierTrialHooks.HasPassive。arm9_cheats.patch 在 funcs_74 的 02079E80 和 funcs_76 的 0207E6C8 将角色地址及技能 ID 9 或 29 交给回调，复用原成功分支。未启用时委托为空。已有旧补丁的生成目录需重新生成 ARM9 后应用完整补丁，检查上述两处 HasPassive，再编译并运行 tools/Experimental.Tests。模拟检查不覆盖实际药品效果。


### 摩托特技（实验性）

BattleBikeSkills.cs 仅对前四个我方槽位的摩托状态 1 和技能 13、14、15、17、18、20 返回步行比较值。实际战斗对象 +0x0C 不变。在单机战斗优化中开启后，用摩托测试挑衅稻草人、速攻、大吼、双重攻击、疯狂投掷和全力打击，并对照步行、普通战车和次数耗尽的情况。完整回合效果仍待实机验证。

## MM3 敌人扩展 HP

ARM9/EnemyHealth.cs 提供单机战斗对象的扩展值、原生比例映射与总线读写。ARM9/Memory.Reset 清空扩展槽。MachineState 在有扩展对象时附加 battle.enemyHp.v1（10 组 32 位当前及最大 HP，共 80 字节），恢复主存后检查范围和映射再应用，旧档缺块时清空。入口、地址及验证见 [BattleDebug](../../src/host/Experimental/BattleDebug/README.md)。
GeometryEngine.cs 中 BattleSprite.Drawing 由合并中文版 MMFX 人物绘制钩子临时设置。GX FIFO 和 PIPE 的 Entry 按入队时的标记传给 GeometryEngine.Polygons.cs 的 Polygon，保证延迟执行仍对应当前姿势。未导入时为空。调试及适用范围见 [MMFX](../../src/host/Experimental/BattleEffects/README.md)。
