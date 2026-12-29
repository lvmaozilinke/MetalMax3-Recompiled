# ARM9 重编译库

mm3_recompiled.csproj 编译 build/recompiled/ARM9 内由项目构建脚本生成并应用补丁的 C# 文件，依赖 LibRecomp 与 NTRModern。先执行项目原有生成步骤，再用 .NET 10 构建宿主。

EnemyHealth.targets 的 PrepareBattleHp 在 CoreCompile 前调用 RoslynCodeTaskFactory，针对当前 MM3 ARM9 的 funcs_77 至 funcs_80 创建 obj 下 BattleHp 副本，替换编译输入，不写回生成目录。只处理列出的指令，保留变身补丁、总线时序和死亡分支。源码位置或指令形态变化会使构建失败，应先对照 xmap 和生成文件复核地址列表、分片和寄存器。不得删除检查后直接发布。

调试时在副本搜索 EnemyHealth.Read、Write、Transfer。宿主、重编译库、NTRModern 和原生 UI 要一起更新。通过 tools/Experimental.Tests 检查治疗、限幅和快照，实测步骤见 [BattleDebug](../host/Experimental/BattleDebug/README.md)。
