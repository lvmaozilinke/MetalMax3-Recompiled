# 宿主即时读档

Program.cs 的 ProcessActionQueue 通过 SaveSlots.cs 定位槽位，先读取文件并调用 LibRecomp.Savestate.TryValidate，成功后停止游戏线程、重建函数表并调用 StartEmulation。启动参数读档也共用预检。存档格式与恢复逻辑见 runtime/LibRecomp。

在游戏内选择即时读档即可。查看运行目录 log 下的 [STATE] in-process load 记录，各项单位为毫秒。readMs 包含文件读取和预检，stopMs 包含现场清理与停止线程，tablesMs 是函数表注册，startMs 是启动调用耗时。后台恢复完成以 [SAVESTATE] restore ok 为准。首次启动和超时回退不走这组计时。

对比同一槽位首次和后续读档，开启 MM3_GX_STATS=1 查看恢复后数秒的 simFps 和 presentFps。修改分段计时请同步调整 Program.cs 中的采样点。

# 即时存档运行时

Game.cs 管理游戏线程与 ROM。首次启动和选择新 ROM 时仍校验文件。Start 保存已验证的数组引用，StopForReload 等旧线程退出并刷新存档后才允许复用。GameCard 与运行时共享数组，不能原地改写。运行期间直接替换磁盘 ROM 时须重启游戏才能使用新文件。

Savestate.cs 的 TryValidate 只检查版本 5 的文件头、块边界和 PC 字段是否完整，不验证机器状态内部语义。Boot.cs 调用 TryRead 时才复制机器和两个 CPU 的数据块，再恢复调度。改格式时同步修改写入、解析和版本号。

由宿主选择即时读档触发，无需额外设置。对照日志中的 [STATE] 和 [SAVESTATE] restore ok 排查线程启动和恢复耗时。实际帧率需在相同场景复测。


## 首次读档与动态编译

mm3.csproj 通过 System.Runtime.TieredPGO=false 关闭宿主进程的动态 PGO，保留分层编译。重新构建后需同时使用生成的 mm3.runtimeconfig.json，单独替换 DLL 不会带入此设置。该选项影响整个进程。若要对比默认行为，移除此项后重新生成配置并重启。每次从新进程开始，用同一槽位比较首次读档后前几秒及第二次读档的逻辑帧率，同时关注长时间运行和战斗表现。

## 发布与读档性能复测

Windows x64 发行测试使用项目已有的 ReadyToRun 发布设置。用 dotnet publish src/host/mm3.csproj -c Release -r win-x64 --no-self-contained -p:PublishReadyToRun=true -o build/perf-publish 生成托管文件，在独立测试目录配齐原生库、配置和本地游戏数据。不要用普通 build 输出覆盖已预编译的 NTRModern.dll、LibRecomp.dll 或 mm3.dll。发布脚本回退到 PublishReadyToRun=false 时需单独记录，避免混比。

从新进程读取相同槽位，分别记录 [STATE] 到 restore ok、首次恢复后的帧间隔，以及移动时 [GXSTATS] 的 changedParams、blended 和 replayMs。仅有方向键事件不能证明插帧路径已运行，需确认 blended 计数增长。

## 内部调试即时存档

关闭游戏后，在运行目录 data/settings.ini 手动添加 `debug.allow_unsafe_savestate = 1`，重启生效。改为 0 或删除该行恢复限制。Settings.cs 只在手动配置过时保留该项，默认配置和设置界面不显示。

Program.cs 的槽位保存和 --state-save 将此选项传给 SaveSlots.SaveState，开启后跳过捕获前后的地图自由行动检查。联机菜单限制、双核快照安全检查和扩展校验保持不变。开发工具仍使用 NativeFieldService.CanSave。战斗、对话和转场中的宿主状态可能无法完整恢复，调试请用独立槽位。
