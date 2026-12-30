# LibRecomp 游戏存档入口

Game.cs 在 Game.Start 时通过 SaveFile.cs 装载电池数据，运行中按修改状态延迟写盘。Game.FlushSave 可在原版写入完成时主动刷盘。BackedUpFile.cs 管理临时文件和上一代 .bak。

Game.ImportSave 检查普通文件长度，Game.ApplySave 供宿主写入已验证的字节并刷新已加载的 SaveMemory。完整包校验、开关和调试方法见[副职业说明](../../src/host/Experimental/SoldierTrial/README.md)。Game.ExportSave 仅导出电池内容。运行 tools/Experimental.Tests 可在临时目录验证导入与回退。

Game.CurrentSave 在模拟线程提供当前卡带存档的只读视图，包含即时读档后恢复的数据。仅同步使用，避免跨帧保存引用。

Game.Start 的可选 prepareRom 在 Boot.Run 前为宿主生成本次启动使用的内存副本。回调必须保留已校验的原始数组不变，以便下次启动重新加载外观包。

## 即时存档与中断返回

`Savestate.Capture` 在 VBlank 请求冻结，由两个 CPU 的可重入代码块或实际线程切换提供寄存器和恢复地址，`Boot.Run` 读入 v5 快照后交给 `Functions.RunDriver`。依赖 NTRModern 的机器快照和生成代码的续点表。

`Threads.ContinueAt` 须先比较 PC 和 SP。BIOS 的 Halt 等 SWI 调用 HandleEvents 时可能没有显式返回地址，IRQ LR 会保留旧值。线程未切换时由原宿主调用栈继续执行，此时跳过切换点捕获，等待下一处可重入块。旧档中已写错的地址无法通用推断。

在隔离发布目录用 `mm3.exe --window --seconds 5 --load-state <副本路径> --state-save 2` 测试（会覆盖测试槽 2），再用 `--window --seconds 5 --state-load 2` 回读。检查日志 CAP-BLOCK、DRIVER 和 FINAL 的 audioEnergy，纯无窗口模式未订阅声音。菜单、跨地图与其他闪退需分别实测。

## 即时档单文件包

Savestate.Pack 在原 v5 裸快照外写入同一 Magic、版本 6、两个带 32 位小端长度的块（裸快照、宿主扩展 JSON），最后追加前面所有字节的 SHA-256。TryValidate 与 TryRead 共用 Unpack，校验后按原格式解析。宿主负责扩展迁移，详见 [SaveExtensions](../../src/host/NativeGame/SaveExtensions/README.md)。调试捕获仍可输出裸快照。
