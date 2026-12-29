# 扩展存档独立检查

仓库根目录执行 dotnet run --project tools/SaveExtensionChecks。需要 .NET 10，无需 ROM。项目直接编译宿主 SaveExtensions.cs 和 RomVersions.cs，Program.cs 以任务计数器验证跨槽、版本迁移、备份、模拟中断、损坏保护。运行数据只写进独立临时目录。没有启动模拟器，实际存档回归另见交接文档。

测试引用 LibRecomp 的 v6 打包接口，用模拟快照验证单文件复制、旧双文件迁移、独立备份及内嵌扩展损坏检测。
