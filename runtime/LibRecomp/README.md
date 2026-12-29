# LibRecomp 游戏存档入口

Game.cs 在 Game.Start 时通过 SaveFile.cs 装载电池数据，运行中按修改状态延迟写盘。Game.FlushSave 可在原版写入完成时主动刷盘。BackedUpFile.cs 管理临时文件和上一代 .bak。

Game.ImportSave 检查普通文件长度，Game.ApplySave 供宿主写入已验证的字节并刷新已加载的 SaveMemory。完整包校验、开关和调试方法见[副职业说明](../../src/host/Experimental/SoldierTrial/README.md)。Game.ExportSave 仅导出电池内容。运行 tools/Experimental.Tests 可在临时目录验证导入与回退。

Game.CurrentSave 在模拟线程提供当前卡带存档的只读视图，包含即时读档后恢复的数据。仅同步使用，避免跨帧保存引用。

Game.Start 的可选 prepareRom 在 Boot.Run 前为宿主生成本次启动使用的内存副本。回调必须保留已校验的原始数组不变，以便下次启动重新加载外观包。
