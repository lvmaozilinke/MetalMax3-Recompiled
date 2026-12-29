# 实验性功能回归

测试项目使用 net10.0-windows 以匹配宿主的 Windows 桌面框架依赖。Program.cs 的 TestSkillOwnership 直接调用战斗回调，检查右键切入、长按和松开不翻页、左键返回主职及再次进入。生成的 ARM9 是否实际调用这些回调由根目录 build.ps1 单独检查。

使用 .NET 10 和已生成的 ARM9、ARM7 项目，在仓库根运行 dotnet run --project tools/Experimental.Tests -c Release。Program.cs 在独立进程用合成内存与临时文件测试宿主，不需要玩家存档。失败时按 Check 的消息定位断言。

TestSubjobs 覆盖配置和存档包。TestSkillOwnership 在最后安装合并版副职业钩子，以合成技能表验证同职业、不同职业、被动门槛、同 ID 指令与次数归属。原版地址和实机测试边界见 [副职业文档](../../src/host/Experimental/SoldierTrial/README.md#六职业核对与职业排重)。改变 UI 配置字段时同步修改 Program.cs 的结构大小与偏移检查。

战车回归在 TestSkillOwnership 的 Execute 中先选副职，再模拟战斗记录 +0x32 接收技能 ID、+0x2E 改成武器指令。检查主职有次数、耗尽和无同招时都只扣副职，并检查主职选择回到原版。测试使用合成记录，不执行战车伤害或装甲计算。
