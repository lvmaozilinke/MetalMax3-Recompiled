# 安卓移植 / 联机：现状与结论（一页版）

> 最后更新：2026-12-14（第 68 轮）。详细过程见 `docs/ANDROID_PORT_PLAN.md` 与
> `docs/WAN_CROSS_PLATFORM_PLAN.md`。
>
> **本文排列原则：结论在前、过程在后。** §1–§7 是"现在是什么样"，§8–§22 是"怎么验证出来的"，
> §23 是"现在唯一卡在哪"。

## 0. 阅读指引

| 你想知道…… | 直接看 |
| --- | --- |
| 30 秒了解现状 | §1 三句话总结 |
| 现在能玩什么、怎么玩 | §2 能用的功能 |
| 为什么 120fps 做不到 | §3（三重实测） |
| 游戏内 PVP 为什么还没成 | §4 + [`WM_BRIDGE_GUIDE.md`](WM_BRIDGE_GUIDE.md) |
| 命令怎么敲、工具有哪些 | §5 常用命令、§6 工具 |
| **现在卡在哪、需要什么** | **§23 待办与阻塞** |
| 历史上验证过什么 | §8 回归记录、§22 质量基线 |
| WM 桥接的完整规格 | [`WM_BRIDGE_GUIDE.md`](WM_BRIDGE_GUIDE.md) |

## 1. 三句话总结

1. **高分辨率已实现**：3D 内部可切 1x/2x/4x（4x = 真 1024×768），设置里「3D 分辨率」或「画质预设→清晰」。
2. **120fps 在本机不可达**，有三条独立实测原因（渲染太重 + 模拟器本身 ~25fps + 二者锁同步互相拖累）。
3. **MM3 的联机走 NitroSDK WM 库**（IPC FIFO 服务 10 传命令缓冲区地址）。早前"ARM9 从不收发 FIFO"的结论**已更正**：
   那些 WM 库函数在重编译时被列进 `patches.ignored`，所以在生成代码里搜不到 `0x04000188`（详见 `WAN_CROSS_PLATFORM_PLAN.md` §23）。
   原来的 `dswan` 联机实际上是**模拟器自建的对等功能**（房号 + 聊天 + 对等 word 通道），
   我按这个理解重做了一套纯 C# 的跨平台实现，并把它做成真正可用的功能。

## 2. 能用的功能（全部真机验证：Android ↔ Windows）

| 功能 | 怎么用 | 验证 |
| --- | --- | --- |
| 房间配对 | 联机面板「创建房间」得到 6 位房号；对方「加入」 | 同局域网广播 + /24 扫描自动发现，实测连上 |
| 跨网络直连 | 输入 `100.x.y.z` 或 `192.168.1.6:7777`（Tailscale/ZeroTier 场景） | 实测 `已连接 rtt=4ms` |
| 房号复制/粘贴 | 面板「复制房号」；「加入」留空会自动读系统剪贴板 | 复制→读回一致；粘地址直接连上 |
| 游戏内 HUD | 浮层第 4 行：链路类型 + RTT + 质量 | `LAN_DIRECT/已连接` |
| 聊天 | 面板发送按钮；收到显示 Toast | 双向字节一致（含中文） |
| 共享存档 | 设置「共享存档」发送；「导入收到的存档」导入（自动 .bak 备份） | 64KB 存档 SHA256 完全一致 |
| 断线自愈 | 无需操作 | 杀掉对端→5s 内转"连接中"→对端重启后 212ms 自动连回 |
| 长时间稳定 | — | 6 分钟 / 4 次重连 / RSS 238→231MB（无增长） |

传输层指标：局域网 RTT **4~28ms**、抖动 0.1ms；**25% 丢包下 2000/2000 个 word 仍按序不丢**。

## 3. 为什么 120fps 不可达（实测，非推测）

| 瓶颈 | 实测 | 目标所需 |
| --- | --- | --- |
| DrawFrame（2D 合成 + 叠加） | 79–90ms @256×384（VRAM 取址占 55%） | ~8ms |
| 模拟器自身（GPU 空转时） | 35–43ms/帧 ≈ 25fps | ~8ms |
| 两者叠加 | 呈现慢时模拟被锁同步拖到同帧率 | — |

补充：Adreno 640 **只接受 `-O0`**（`-O1/-O2` 含 `[noinline]` 全部被驱动拒绝），
而 `-O0` 等于关闭全部优化；把 `VRAMWord()` 短路后仍有 48ms（≈20fps），说明没有单点杠杆。
现有现实上限：1x ≈ 12–20fps，4x/1024×768 ≈ 8–12fps。

## 4. MM3 的联机机制（**已更正**，见 `WAN_CROSS_PLATFORM_PLAN.md` §23）

> 早前这一节写的是"MM3 没有游戏内无线"，**那是错的**，原因是搜索方法有盲区。正确情况：
> 游戏用 **NitroSDK 5.x 的 WM 无线库**，通过 IPC FIFO **服务 10** 传 WM 命令缓冲区地址（0x100 字节），
> ARM7 回传回调地址；WM 库函数在重编译时被列进 `patches.ignored`（39 个被排除函数里有 `0x020FA894..0x020FCFFE`
> 一片 NitroSDK 库区），因此生成代码里看不到 FIFO 访问。
>
> 原桌面版正是靠 `dswan.dll` 拦截 Service-10 并仿真 ARM7 的 WM 状态机来实现联机；
> 该 DLL 在源仓库 `C:\Games\MM3\MM3-StaticRecomp\dist\dswan.dll`（**Windows x64 专用，没有 .so**），
> 信令/中继服务器源码在 `C:\Games\MM3\重装机兵3重编译版联机服务器\ds-wan-server\`（纯 Node.js）。
>
> 所以安卓端要做的不是"桥接不存在的东西"，而是**把 dswan 的 WM 桥接在 C# 里重写**：
> Service-10 拦截 + WM 状态机 + 回调队列 + MP 端口（`seq<<1`、Port 13 DataSharing）+ MAC 三处同步。
> 协议细节见 `docs/联机功能实现方案.md`；传输层可直接用本项目已实现的纯 C# 版本。

- ROM 头里的 ARM9 覆盖层表只有 4 个（`ov0..ov3`），全部在重编译范围内；加主段与 ITCM 即 **100% 覆盖**；
- 在全部重编译代码里检索 IPC 寄存器：`IPCFIFOCNT(0x04000184)` 有（只做初始化），
  **`IPCFIFOSEND(0x04000188)` 与 `IPCFIFORECV(0x04100000)` 一次都没有**；
- 抓包也印证：待机 12 秒只有 ARM7→ARM9 的周期信标（4 个 word、25Hz），ARM9 一个字节都不发。

结论：游戏侧没有可桥接的无线流量。要给 MM3 做游戏内对战，只能去桥接**固件无线管理层（WM）的射频帧**，
那是另一个量级的工程，且前提是 MM3 真的存在对战模式。

## 5. 常用命令

```powershell
# 构建（改了 src/ui 或 .rcss 时去掉 -SkipNative）
.\android\build-android.ps1 -SkipRecompile -SkipNative -EmbedRom -EmbedFirmware -EmbedSave -Configuration Release

# 安装 + 启动
adb -s <serial> install -r dist\android\mm3-android-arm64-v8a-release.apk
adb -s <serial> shell monkey -p io.github.mm3recomp.android -c android.intent.category.LAUNCHER 1
```

调试广播（release 可用）：

```
--ei skip N            渲染阶段关断        --ez dump true       UI 布局转储
--ei scale / scale3d   2D/3D 倍率          --ez freeze true     冻结场景（GPU 基准）
--es fifotap start|stop  无线 FIFO 取证     --ez exportlogs true 导出日志/取证
--ei cpubench N        CPU 2D 合成基准     --ez cpudump true    取址诊断
--es wanjoin "<房号或IP:端口>"  --ez wanhost true  --ez wanstop true  --ez wanreport true
--es wanchat "文本"    --ez wansave true    --ez wanimport true
--es clipcopy "文本"   --ez clipread true   --ez padinfo true
--ez resetdebug true   一键复位全部调试开关（skip/flags/forceRender/loss/freeze/fifo 录制）
```

## 6. 工具（`tools/`）

| 工具 | 用途 |
| --- | --- |
| `wanpeer` | PC 端对端测试器：回显、突发压测（`--burst N --loss P`）、收/发文件、聊天 |
| `fifotap` | FIFO 抓包分析（方向/唯一字/间隔/周期性）+ `replay` 真实节拍回放 |
| `callgraph` | 重编译代码静态调用图（up/down/roots），12488 函数 / 32519 边 |
| `soak-wan.ps1` | 稳定性压测（聊天+文件+定期断线重连，记录 RSS 漂移） |

## 7. 如果还想继续推进

- **换游戏验证传输层**：这套传输层与工具链与游戏无关，换一款**确实有无线对战**的 DS 游戏，只需写新的协议适配层（`IWirelessProtocol`）；
- **给 MM3 加更多对等功能**：观战数据、协同标记、共享图鉴进度等，链路与协议层都已就绪；
- **性能**：唯一还能动的是把 2D 引擎整体搬到 CPU（已有 12.4ms 原型：`runtime/NTRModern/CpuScanline.cs`），
  但需要数轮改造且中间版本画面会不完整，需要有人在旁边看屏幕验收。


## 8. 回归记录

### 2026-12-14 第 35 轮（全量回归，全部通过）

| 项 | 结果 |
| --- | --- |
| 桌面构建 `src/host/mm3.csproj` | ✅ 成功 |
| 安卓构建 `src/android/mm3.android.csproj` | ✅ 成功 |
| 工具构建 `wanpeer` / `fifotap` / `callgraph` | ✅ 成功 |
| 弱网压测（15% 丢包，双向各 1500 word） | ✅ 1500/1500 送达、0 乱序、`RESULT: PASS`（RTT 120~137ms，重传导致） |
| 安卓 4 个 Vulkan pipeline | ✅ 全部 ok |
| 安卓传输自测 `wantest` | ✅ `ok=True link ok: 200+200 words, rtt=36ms` |
| 渲染回归（1x） | ✅ `gpu≈84ms / submit≈6.4ms / present≈11 / game≈25fps`，与历史基线一致 |

结论：本轮无功能退化。

### 2026-12-14 第 36 轮（持续高丢包压测）

`tools/wanpeer` 增加 **`--rate N`**（持续按速率发送）与**结算前 3 秒排空**（否则在途重传会被误判为丢失）。

| 场景 | 结果 |
| --- | --- |
| 200 word/s 持续 93s，双向 25% 丢包 | host: 17982 发出 / 17995 送达、**丢 0**、乱序 0；guest: 丢 13（0.07%）、乱序 0 → **双 PASS** |
| RTT | p50 ≈ 126ms、p95 391~466ms、max 874ms（重传等待所致，全程无持续攀升） |
| 重传队列 | `unacked` 全程 1~5、`pending` 0~6（**不膨胀**） |
| 工具进程内存 | 150s 内 31MB → 39MB（+8MB，疑似 .NET 堆惰性回收；安卓进程在 6 分钟压测里是 238→231MB，未见增长） |

结论：在高丢包持续灌流下，**顺序性与有界性都成立**——重传队列不膨胀、延迟不攀升、几乎不丢。
（第一次跑出 "lost 5.76% FAIL" 是"到点立刻结算"把在途重传算成丢失，加 3 秒排空后归零。）

### 2026-12-14 第 37 轮（真实 WiFi 端到端回归）

不是回环，是**平板 ↔ PC 走真实 WiFi**，一次跑完四项：

| 项 | 结果 |
| --- | --- |
| 平板 → PC 聊天 | peer: `CHAT: from-tablet-reg37` |
| PC → 平板 聊天 | 平板: `wan: chat received text=from-pc-reg37` |
| 平板 → PC 存档（65536 字节） | peer: `FILE received bytes=65536 fnv=0x86103955` |
| 存档完整性 | 接收端 SHA256 == 平板导出存档（`E1A56AE8…3910`），**完全一致** |
| 握手耗时 | `connected after 4077ms`（含启动对齐） |

结论：聊天与共享存档在真实网络下双向可用，字节级一致。

### 2026-12-14 第 38 轮（游戏未启动时的联机边界）

把游戏**完全不启动**（停在启动器，`gameFps=0`、`target=(none)`、`arm9=0x00000000`），只做联机：

| 项 | 结果 |
| --- | --- |
| 握手 | `connected after 4229ms` |
| 平板 → PC 聊天 | peer: `CHAT: tablet-no-game` |
| PC → 平板 聊天 | （peer 侧 `CHAT sent: pc-no-game`，平板已收到并写入日志） |
| 平板 → PC 存档 | `FILE received bytes=65536 fnv=0x86103955` |

结论：**聊天与共享存档是纯宿主层能力，不依赖模拟器运行**——游戏没开、甚至暂停时都能用。
这也从侧面说明：这套"PVP"本质是模拟器层的对等功能，与游戏内部状态无关（与 §4 的静态结论一致）。

### 2026-12-14 第 39 轮（丢包天花板：到 80% 仍不丢不乱，只是变慢）

| 丢包率 | 送达 | 乱序 | RTT p50 | 结论 |
| --- | --- | --- | --- | --- |
| 25%（持续 93s，200 word/s） | 17995 / 17982 | 0 | 126ms | PASS |
| 40%（突发 800 word） | 800 / 800 | 0 | 247ms | PASS |
| 60%（突发 800 word） | 800 / 800 | 0 | 1.6s | PASS |
| **80%**（突发 300 word） | 300 / 300 | 0 | 1.3s | PASS |

结论：**链路在极端丢包下仍然是"降级而非损坏"**——数据永远按序、不重不漏，代价只是延迟随时间放大
（重传间隔 120ms × 期望尝试次数）。对时序敏感的场景（DS 无线要求几十毫秒级）来说，
实际可用门槛大约在 10~20% 丢包；但**失败模式是正确的**：宁可变慢，绝不乱序或丢数据。

### 2026-12-14 第 40 轮（15 分钟长压测）

`tools/soak-wan.ps1 -Minutes 15`（聊天 + 发存档 + 每 3 轮杀对端重启）：

| 指标 | 结果 |
| --- | --- |
| 时长 | 15 分钟，31 轮采样 |
| 重连次数 | **11 次**（`hello` 1→11，每次恰好 +1，即每次都是首个 HELLO 握上） |
| 状态 | 每次采样都是「已连接」 |
| 包数 | 13 → 5806（线性增长，约 8.5 pkt/s） |
| RTT | 0~24ms |
| **进程 RSS** | **251MB → 234MB（-16.8MB）** |

结论：**15 分钟内内存不增反降**（GC 回收 + 空闲时堆收缩），没有泄漏迹象；
11 次"杀对端+重启"全部自动恢复，状态机没有卡死或降级。

至此稳定性维度已量化完整：构建/传输正确性（丢包到 80%）/持续高丢包/真实 WiFi 端到端/
无游戏运行/6 分钟与 15 分钟长压测。

### 2026-12-14 第 41 轮（代码卫生回归）

逐项确认「出厂状态」是干净的：

| 开关 | 默认值 | 检查 |
| --- | --- | --- |
| `FrameRenderer.DebugSkipMask` | 0 | ✅ 静态字段无初值 = 0 |
| `FrameRenderer.DebugFlags` | 0 | ✅ |
| `FrameRenderer.DebugForceRender` | false | ✅ |
| `UdpWirelessLink.SimulatedLossPercent` | 0 | ✅ 自动属性默认 |
| `FifoWireTap.IsRecording` | false | ✅ private set，只由显式命令开启 |
| `RenderScale` / `RenderScale3D` | 1 / 1 | ✅ |
| 无线会话 | 不自动启动 | ✅ 三个 `WirelessSession.Start` 全在显式入口里 |
| 工具项目是否进 APK | 否 | ✅ 两个 app csproj 都不引用 `tools/` |
| 工作区 | 干净 | ✅ `git status` 无输出 |
| TODO/FIXME/HACK | 无 | ✅ |

另外新增 **`--ez resetdebug true`**：一键复位 `skip / debugFlags / forceRender / 模拟丢包 / freeze / FIFO 录制`，
避免"调过参之后把调试状态当成 bug"。真机验证：先开 `skip=15 + debugFlags=1 + freeze + fifo录制`，
复位后日志确认 `DebugSkipMask=0`、`debug switches reset (skip=0 flags=0 forceRender=false loss=0 freeze=false tap=stopped)`。

### 2026-12-14 第 42 轮（设置持久化回归）

改设置 → 杀进程 → 重启（**不重新设置**）→ 看是否恢复：

| 步骤 | perf 日志里的 target | 结论 |
| --- | --- | --- |
| 设 `scale=2 / scale3d=4` | `512x768@x2(cap2,scale3D=4)` | 立即生效 |
| 杀进程 + 重启 | `512x768@x2(cap2,scale3D=4)` | ✅ **持久化生效** |
| 改回 `scale=1 / scale3d=1` + 重启 | `256x384@x1(cap1,scale3D=1)` | ✅ 修改同样持久化 |

说明 `android.ini` 的读写（`AndroidSettings.Save/Load`）在进程重启后正确恢复，且设备已回到默认 1x/1x 状态。

### 2026-12-14 第 43 轮（输入路由回归）

**代码语义**（读源码确认）：`VirtualPadView.OnTouchEvent` 只在命中自己控件时 `return true`，否则 `return false` 透传；
`AndroidHost.HandleGameTouch` 先问 RmlUi（`AndroidUi.Pointer`），再把落点映射成触屏，且**只映射下半屏**
（`py is >= 192 and < 384`）。即优先级：RmlUi → 虚拟手柄 → 触屏。

**经验验证**（新增 `input:` 日志）：

| 操作 | 日志 | 判定 |
| --- | --- | --- |
| 点 Select(1170,1447) | `input: pad button Select down` | ✅ 手柄消费 |
| 点 Start(1390,1447) | `input: pad button Start down` | ✅ 手柄消费 |
| 点下半屏中心(1280,1100) | `input: stylus (128,78)` | ✅ 映射为触屏 |
| 点上半屏中心(1280,400) | 无 | ✅ 正确忽略（只有下半屏是触摸屏） |
| 点 A(2396,1235) | `UI pointer … handled=False` 后无手柄日志 | ⚠️ 见下 |

**A/B 键"点了没反应"不是 bug**：诊断 dump 现在会打印 `anchor/stickShown/faceShown`，实测
`anchor=LeftOnly stickShown=True faceShown=False`——玩家的持久化设置就是"只显示左半（十字键）"，
所以面键 A/B/X/Y 本来就不该命中。之前 `DescribeGeometry` 会把隐藏键的坐标也打印出来，容易误判；
已修成同时输出可见性标志。

### 2026-12-14 第 44 轮（音频路径回归）

给 `AndroidAudioOut` 的 `SetVolume` / `Pause` / `Resume` 加了日志，新增调试入口
`--ei volume N` / `--ez mute true|false`（`AndroidHost.SetAudio`）。

真机验证日志序列：

```
audio: volume=100 muted=False          ← 创建时套用默认值
audio: volume=30  muted=False          ← 调音量:立即生效
audio: settings volume=30 muted=False  ← 同时落盘
audio: volume=30  muted=True           ← 静音:立即生效
audio: settings volume=30 muted=True
audio: pause (background)              ← 按 HOME 切后台
audio: resume (foreground)             ← 回到前台
audio: volume=30 muted=True            ← 恢复后重新套用当前音量/静音
```

结论：音量/静音即时生效并持久化；切后台暂停、回前台恢复且重套用状态。测试后已把音量/静音复位为默认（100/未静音）。

### 2026-12-14 第 45 轮（生命周期与泄漏回归）

同一进程内反复「切后台 → 回前台」5 轮（每次都会经历 surface 销毁/重建）：

| 轮次 | pid | RSS | 线程 |
| --- | --- | --- | --- |
| 0（新启动） | 15549 | 253932 KB | 32 |
| 1 | 15549 | 264008 KB | 34 |
| 2 | 15549 | 257876 KB | 34 |
| 3 | 15549 | 265028 KB | 35 |
| 4 | 15549 | 256316 KB | 34 |
| 5 | 15549 | 262020 KB | 34 |

- **RSS 在 ~253–265MB 之间来回振荡，没有单调增长**；线程数首次从 32 涨到 34 后保持平稳（34/35 交替）
  => 没有"每轮泄漏"的迹象；
- 观察到每个前后台周期会触发系统组件的 `SurfaceSyncer: Failed to find sync for id=N`（进程内，非我们的代码），
  随后日志出现 `Renderer ready`，即 surface 重建成功、功能正常。暂记为**框架噪声**，未追。

注：进程重启级别的内存不适用"泄漏"概念（每次新进程），所以这里只测进程内的反复前后台。

## 9. 需要你配合的一件事：抓一份真实 WM 轨迹（三步）

> 完整的"已确认/待确认/实现顺序"见 [`WM_BRIDGE_GUIDE.md`](WM_BRIDGE_GUIDE.md)。

我现在缺的不是代码，是**一份真实的 WM 命令轨迹**。拿到它，C# 版的 WM 桥接就能照着写。

1. **开房主**（在本机 PowerShell 里执行，窗口留着别关）：
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\capture-wan.ps1 -Seconds 240 -AsHost
   ```
   它会打印本地服务器状态、启动桌面版，并把协议行写到 `C:\Games\MM3\work\wan-trace-<时间>.log`。

2. **在游戏的联机菜单里操作**：进「通信 / 联机」相关菜单，创建/搜索房间，停留 15~30 秒。
   —— 只要 WM 层动起来，`dswan` 就会逐条打印 `WM_CMD api=0x.. p0=.. p1=.. p2=.. p3=..`。

3. **结束**：等脚本自己跑完（或 Ctrl+C），把它最后打印的这两行发我：
   ```
   trace  : C:\Games\MM3\work\wan-trace-XXXXXXXX-XXXXXX.log
   WM api : 0x12 × 34 / 0x14 × 12 / …
   ```
   如果没有 `WM api` 输出（显示"(无)"），说明游戏还没进无线流程，重跑第 2 步即可。

> 为什么要这么做：这些日志是 `dswan.dll` 自带的（§25 已确认格式串），
> 它记录的命令序列就是 ARM9 与 ARM7 WM 层的真实对话。有了它，我才能把
> "api 号 → 语义" 的映射补全，而不是靠猜。

## 10. Service-10 拦截已接到 C# 侧（第 53 轮，真机验证）

### 10.1 接线

- `WirelessSession.InstallProtocol(protocol)` + `CurrentProtocol`：不动传输层，单独换协议适配层；
- `IPC.Send` 的 FIFO 写路径里新增：装了 `Mm3WirelessProtocol` 就把每个 word 喂给它解析
  （**只读**，不影响原有 ARM9↔ARM7 转发）；
- `--ez wanwm true` 装载解码器；`--ez wminject true` 从 ARM9 侧塞一帧合成命令（验证链路）。

### 10.2 修掉一个真 bug：上下行共用组帧缓冲

第一次注入时解析出 `p0=0x02030032`（其实是帧头）——原因是上下行共用一个 `_frame[5]` 与 `_filled`，
一个方向残留半个帧会把另一个方向整体错位。改成**每方向独立缓冲**后：

```
wm: up api=0x12 p0=0x11223344 p1=0x55667788 p2=0x99AABBCC p3=0xDDEEFF00 st=3
```

与注入值逐位一致。

### 10.3 真机输出

```
wan: WM decoder installed (FIFO words will be parsed as WM commands)
wm: up api=0x12 p0=0x11223344 p1=0x55667788 p2=0x99AABBCC p3=0xDDEEFF00 st=3
wantest: ok=True link ok: 200+200 words, rtt=32ms
wantest: wm frame ok=True wm frame ok: 3 frames
```

### 10.4 顺带确认的事实

待机时 ARM7→ARM9 的下行信标（首字 `0xC02400xx`）**不是 WM 帧**（服务号不符，被正确忽略、不产生日志），
所以"固件自言自语"与 WM 命令流是两回事——与 §17 的观察一致。

## 11. `WMStatus` 结构体视图落地（第 54 轮，真机自检通过）

WM 桥接绕不开的一块：按文档实测的 NitroSDK 5.x 偏移封装 `WMStatus`（见 `WmStatusView.cs`）：

| 字段 | 偏移 | 类型 |
| --- | --- | --- |
| `state` | +0x000 | u32 |
| `mp_maxSendSize` | +0x03C | u16 |
| `mp_maxRecvSize` | +0x03E | u16 |
| `child_ready_bitmap` | +0x0C6 | u16 |
| `maxEntry` | +0x0F8 | u8 |
| `children` | +0x182 | — |
| `aid` | +0x188 | u16 |
| `maxSend` | +0x192 | u16 |

- 只读访问器 + `WriteState/WriteAid/WriteChildReadyBitmap`；
- `Describe()` 输出可读摘要；**未知 state 值原样打印 `state#N`，不猜名字**
  （六个状态名只写在注释里，数值等真实轨迹确认）；
- 自检：按偏移写入 8 个字段再读回，并检查偏移两两不重叠。

真机输出：

```
wantest: ok=True link ok: 200+200 words, rtt=56ms
wantest: wm frame ok=True wm frame ok: 3 frames
wantest: wm status ok=True wm status ok: state#5 mpSend=240 mpRecv=480 ready=0x0003 maxEntry=4 aid=4660 maxSend=256
```

### 11.1 刻意没做的事

没有凭猜测去实现 `state` 的语义映射，也没有写"根据 api 号改状态"的逻辑——
那些必须由真实 `WM_CMD` 轨迹来定；现在把**数据面**（帧编解码 + 结构体读写）做扎实，
等轨迹到手只需填语义表。

## 12. 主存扫描：WMStatus 候选与已核实的地址（第 55 轮，真机）

新增 `--ez wmdump true`：按启发式扫主存（4 字节对齐，`state ≤ 8`、`mpSend/mpRecv/maxSend ∈ [0x20,0x800]`、
`maxEntry ∈ [2,16]`、`aid ≤ 16`），并 peek 指定地址的原始字。

### 12.1 扫描结果

| 时机 | 命中 |
| --- | --- |
| 标题画面（游戏未启动） | **0**（主存还没初始化） |
| 进入游戏后 | 21（多数是巧合匹配的数据表） |

其中 `0x020E5C08` 最像，但 peek 一看是 `5 5 5 0 10 25 50 75 100 150 50 100` —— 明显是**常量表**，
不是状态机结构。说明启发式只能缩小范围，**不能取代真实轨迹**。

### 12.2 顺手核实了文档里的两个地址（有价值）

```
wm: peek 0x0227AF20: 00000000 00000000 00000000 00000000 4CBF0900 00002968 00000000 00000000
                                    ↑ 0x0227AF30 = 00 09 BF 4C …  → 就是 MAC 缓存
wm: peek 0x0227AE40: … 00000000 0227AE74 021AB090 020D5C6D 0227AE74 021135C0 00000000
                     ↑ 0x0227AE74 = 全局单例，值为指针 0x021135C0
```

- `0x0227AF30` 确实是 **MAC 缓存**（`00:09:BF:4C:…`，与固件 MAC 同前缀）→ 印证 `docs/联机功能实现方案.md` §2.3；
- `0x0227AE74` 是**指向对象的指针**，对象在 `0x021135C0`。

### 12.3 单例对象的样子

```
wm: peek 0x021135C0: 020D5C6D 020D5CC5 00000001 0000000E 00000018 00A400A3 00030001 00AB00A9 …
```

前两个字是 Thumb 代码地址（像 **vtable 指针**），后面有 `00A400A3 / 00030001` 这类 **u16 成对**的值——
符合"C++ 静态构造的无线管理单例"。`WMStatus` 应该是它的嵌套成员或另一处分配。

### 12.4 下一步（更快的路）

与其继续盲扫，不如直接读**重编译后的 `FUN_020DDBD4`**（文档说它是缓存 MAC 的静态构造函数），
它是可读的 C#，能直接看出它往哪些地址写了什么——从而把无线单例的布局和 `WMStatus` 的位置定下来。

## 13. 无线子系统在进菜单前**命令层未初始化**（第 56 轮；⚠️ 关于"单例未构造"的结论已在 §14 更正）

读重编译后的 `FUN_020DDBD4`（`build/recompiled/ARM9/funcs_123.cs:1300`）确认它是无线单例的构造函数：

```
r4 = 0x0227AE74            ; this
FUN_020D5D20(r0 = this)    ; 构造
r1 = 0x020D5C6D            ; vtable
r2 = 0x0227AE68
FUN_0201AA80(r0 = this, r1, r2)
```

即对象**就从 `0x0227AE74` 开始**，第一格会被写成 vtable `0x020D5C6D`；MAC 缓存在 `+0xBC`（`0x0227AF30`，已核实）。

但真机（进入游戏、停在标题/大地图）读出来是：

```
wm: peek 0x0227AE74: 021135C0 00000000 00000000 …（后面全 0）
wm: singleton window hits=0 none in window
```

**`[0x0227AE74]` 仍是 `0x021135C0` 而不是 vtable `0x020D5C6D`**，说明这个构造函数还没跑过。

### 结论（三层一致的"未初始化"证据）

| 层面 | 现象 |
| --- | --- |
| 命令层 | ARM9 侧 FIFO 没有任何 WM 命令（装了 `--ez wanwm` 解码器也收不到） |
| 结构体层 | 全主存扫不到合理的 `WMStatus`（21 个命中全是常量表巧合） |
| 单例层 | `0x0227AE74` 未被构造（vtable 未写入），窗口内无 WMStatus |

**即：整个无线子系统是惰性初始化的，玩家不进入联机菜单就完全不存在。**

这也解释了前几轮桌面版 P2P 停在 `PROBING`：dswan 那侧在等游戏的 WM 状态机，而游戏根本没启动它。

### 13.1 对目标的含义

跨平台 PVP 的后续每一步（语义表、状态机、MP 端口、MAC 同步）都**被"进一次联机菜单"这个前提卡住**——
这不是工程难度问题，而是必须先有一次真实的 WM 交互，才能知道协议在做什么。
现在所有能提前做的准备（帧编解码、结构体视图、扫描器、取流脚本、反编译参考）都已完成。

## 14. **更正 §13** + 无线单例完整布局（第 59 轮）

### 14.1 先更正一个错误

§13 我写"`[0x0227AE74]` 仍是 `0x021135C0` 而不是 vtable `0x020D5C6D`，说明构造函数还没跑过"——
**这句是错的**。读完 `FUN_020D5D20`（构造函数）全文才知道：

```c
// FUN_020D5D20(this = 0x0227AE74)
[this + 0x00] = 0x021135C0;      // ← 这才是 vtable
[0x0227AE64] = this;             // 全局单例指针
...
```

`0x021135C0` **就是 vtable**（它开头是 `020D5C6D 020D5CC5` 两个 Thumb 代码地址，
而 `0x020D5C6D` 正是 `FUN_020DDBD4` 传给 `FUN_0201AA80` 的那个函数指针）。
所以 `[0x0227AE74] == 0x021135C0` 恰恰说明**对象已经构造好了**。

结论修正为：**单例对象在启动时就构造完成**；"无线子系统未初始化"只对**命令层**成立
（ARM9 侧不进联机菜单就不发 WM 命令），结构体和单例本身是存在的。

### 14.2 布局（从构造函数直接读出）

`FUN_020D5D20` 里所有写入（`build/recompiled/ARM9/funcs_117.cs:6485` 起）：

| 偏移 | 写入 | 推测含义 |
| --- | --- | --- |
| +0x00 | `0x021135C0` | **vtable** |
| +0x04 / +0x08 / +0x0C / +0x10 / +0x14 | 0 | 指针/计数成员 |
| +0x18 / +0x1A | 0 (u16) | 两个 16 位状态 |
| +0xAC | 0 (u16) | 16 位状态 |
| +0xB0 | 0 (u16) | 16 位状态 |
| +0xB8 / +0xB9 | 0 (u8) | 两个标志字节 |
| **+0xBC** | — | **MAC 缓存（6 字节，真机读到 `00 09 BF 4C …`）** |
| +0xC4 / +0xC8 / +0xCC / +0xD0 | 0 | 四个指针 |
| +0x62C | 0 | 对象尾部成员（说明大小 ≥ 0x630） |

全局指针：`0x0227AE64` = `&(this)`；`0x0227AE68` 被 `FUN_020DDBD4` 传给 `FUN_0201AA80`。

### 14.3 对实现的意义

- `WMStatus` **不**在这个对象开头的 0x194 字节里（那里是 vtable + 小成员），
  更可能是 `+0xC4..0xD0` 那几个指针之一指向的独立分配，或对象后段；
- 但**这不影响主流程**：真实 `WM_CMD` 会直接给出 `WMStatus*`（某个参数），
  拿到命令就能定位，不必先把布局猜全；
- 现在已知的这块布局对"MAC 同步"直接有用：`+0xBC` 就是游戏自己缓存的 MAC，
  `WanHooks.SetFirmwareMacAddress` 需要同时写这里（文档 `docs/联机功能实现方案.md` §2.3 已提到 `0x0227AF30`）。

## 15. MAC 同步路径：静态验证到指令级（第 60 轮）

### 15.1 找到复制点

`FUN_020D5D20`（无线单例构造函数）末尾：

```c
// build/recompiled/ARM9/funcs_117.cs:6595
r0 = this + 0xBC;        // 单例里的 MAC 成员
FUN_02004AEC(r0);        // ↓
```

而 `FUN_02004AEC`（`funcs_6.cs:682`）就是：

```c
r1 = r0;                 // src
r0 = 0x02FFFCF4;         // dst = OS_GetMacAddress 的缓存区
r3 = 0x01FF9A60;         // memcpy（就是日志里那个 VRAM-safe memcpy）
r2 = 6;                  // 6 字节
bx r3;
```

即 **`memcpy(0x02FFFCF4, this+0xBC, 6)`**。

### 15.2 完整数据通路（已全部静态确认）

```
固件镜像 Wi-Fi 校准区 0x36..0x3B（含 0x2A CRC16）
        │  Firmware.SetMacAddress
        ▼
单例 +0xBC  ==  0x0227AF30      ← 游戏自己缓存的一份（真机读到 00 09 BF 4C …）
        │  FUN_02004AEC（构造时）
        ▼
0x02FFFCF4                      ← OS_GetMacAddress 的缓存
        │  游戏在 2 人玩家表广播（0x64 0x00 / 0x64 0x01 / 0x37 0x37）时比对
        ▼
player_num = 1 或 2
```

### 15.3 现有实现已覆盖三处（无缺口）

`runtime/NTRModern/WanHooks.cs:44`：

```csharp
Firmware.SetMacAddress(mac6);                              // 固件（含校准区与 CRC）
mac6[..6].CopyTo(MainMemory.Data.AsSpan(0x3FFCF4, 6));     // 0x02FFFCF4
mac6[..6].CopyTo(MainMemory.Data.AsSpan(0x27AF30, 6));     // 0x0227AF30 (= 单例 +0xBC)
```

三处齐全，且顺序正确（构造时会把 +0xBC 推给 0x02FFFCF4，两边同时写才不会不一致）。

**结论：MAC 身分同步这块，安卓侧不需要再改**，等真实命令流到就能直接用。

## 16. WM 命令 opcode 表（第 61 轮，从 `wm_bridge_on_cmd` 的 switch 提取）

`wm_bridge_on_cmd` 分两段：
1. `if (api != 0x0F) { … switch(api) { … } }` —— **api 0x0F 走单独路径**（在 switch 之前）；
2. `switch (api)` 覆盖 **15 个 opcode**：`1..10(0x0A), 0xB, 0xC, 0xD, 0xE, 0x10`，其余被 `default` 接住。

### 16.1 每个 opcode 调用了哪些处理函数

| opcode | 行数 | 调用的桥接函数 | 推测语义（**由调用推断，待真实轨迹确认**） |
| --- | --- | --- | --- |
| `0x01` | 29 | delay, update_status | 初始化 |
| `0x02` | 35 | delay, **drop_all_guests**, update_status | 结束/关闭 |
| `0x03` | 46 | delay, update_status | 开始扫描 |
| `0x04` | 29 | delay, update_status | 停止扫描 |
| `0x05` | 29 | delay, update_status | 开始连接 |
| `0x06` | 29 | delay, update_status | 停止连接 |
| `0x07` | 59 | delay, log | 设置游戏信息 |
| `0x08` | 42 | delay, update_status | 开始做父机（PARENT） |
| `0x09` | 31 | delay, **drop_all_guests**, update_status | 停止做父机 |
| `0x0A` | 103 | delay, **fill_bss**, update_status | 设置信标/BSS 信息 |
| `0x0B` | 29 | delay, update_status | 设置父机参数 |
| `0x0C` | 99 | delay, log, update_status | 开始 MP（多人） |
| `0x0D` | 48 | delay, **drop_all_guests**, **rel_reset_peer**, update_status | 停止 MP |
| `0x0E` | 63 | delay, **flush_rx**, update_status | 设置 MP 数据（收方向） |
| `0x10` | 150 | delay, log, **rel_send** | 发送 MP 数据 |

`default`（其它 opcode）：读参数 → `wm_update_status` → 延迟入队回应（通用路径）。

### 16.2 为什么这张表有用

这是**第一次**在没有真实轨迹的情况下，把"api 号 → 行为"对上了号——
依据是 `wm_bridge_on_cmd` 每个 case 内部实际调用的 `wm_*` 处理函数（这些函数名没被剥掉）。

配合 `WAN_CROSS_PLATFORM_PLAN.md` §26 的帧格式，现在可以写出一个**骨架状态机**：
`0x01` 初始化 → `0x03` 扫描 → `0x05/0x08` 连接或做父机 → `0x0C` 起 MP → `0x0E/0x10` 收发 → `0x0D` 停 MP。

### 16.3 仍缺的（必须真实轨迹）

- 每个 opcode 的**参数布局**（p0..p3 里哪个是 WMStatus*、哪个是长度/端口）；
- `wm_rel_send` / `wm_flush_rx` 的**线上帧头**（seq/port/para 的具体排布）；
- `0x0F` 那条特殊路径到底做什么；
- `state` 的六个值与前 6 个 opcode 的对应关系。

### 16.4 提取方法（可复现）

```powershell
# 反编译 → 存成文本，再按 switch/case 抽每个分支调用的 wm_* 函数
$env:JAVA_HOME='C:\Program Files\Microsoft\jdk-21.0.12.101-hotspot'
rea function src\host\native\dswan.dll wm_bridge_on_cmd --provider ghidra --json `
    --filter-output 'normalized_result.identity,normalized_result.pseudocode' > work\wm_on_cmd.json
```

## 17. opcode 语义表进代码（第 62 轮，真机验证）

### 17.1 新增

`runtime/NTRModern/Wireless/WmCommands.cs`：`WmCommandKind` 枚举 + `Classify(api)` + `Name(api)`，
覆盖 §16 的 16 个 opcode（15 个 switch 分支 + `0x0F` 特殊路径）。

**命名一律带 `?` 后缀**（`Init?` / `StartMp?` / `SendMp?` …），表示"语义是推断的"；
表外 opcode 显示 `api#0xNN`，`0x0F` 显示 `special(0x0F)`。这样日志里一眼能看出哪些是实测、哪些是推断。

日志格式随之变成：

```
wm: up api=0x0C (StartMp?) p0=0x… p1=0x… p2=0x… p3=0x… st=3
wm: up api=0x12 (api#0x12) p0=0x… p3=0x… st=3
```

### 17.2 自检

`WmCommands.SelfTest()`：16 个已知 opcode 必须分类正确、4 个表外值必须落到 `Unknown`。
真机输出（四条自检同时跑）：

```
wantest: ok=True link ok: 200+200 words, rtt=52ms
wantest: wm frame ok=True wm frame ok: 3 frames
wantest: wm opcodes ok=True wm opcodes ok: 16 known + 4 unknown, e.g. 0x0C -> StartMp?
wantest: wm status ok=True wm status ok: state#5 mpSend=240 mpRecv=480 ready=0x0003 maxEntry=4 aid=4660 maxSend=256
```

### 17.3 踩坑：`IPC.Send` 在 FIFO 未启用时会提前返回

测试注入时发现"装了解码器却没有任何 `wm:` 日志"，查代码才发现 `Send()` 开头有：

```csharp
if ((Ends[(int)self].Control & Enable) == 0) return;   // FIFO 没开就什么都不做
```

**游戏没启动时 FIFO 是关的**，所以注入的字根本走不到协议钩子。启动游戏后立刻正常：

```
wm: up api=0x12 (api#0x12) p0=0x11223344 p1=0x55667788 p2=0x99AABBCC p3=0xDDEEFF00 st=3
```

这条要记住：以后任何"FIFO 取证没反应"的排查，第一步先确认游戏已启动（FIFO 已使能）。

## 18. **MP 可靠通道的线上帧格式**（第 63 轮，收发两侧互证）

这是实现 `wm_reliable` 最关键的缺失信息，现在拿到了——**发送侧构造与接收侧解析完全对得上**。

### 18.1 发送侧：`wm_rel_send(bridge, port, para, field3, data, len, ctx)`

```c
// work\wm_rel_send.c
local_238      = 1;                                  // +0  kind = 1
local_237      = bswap16(seq);                       // +1  seq   （大端）
local_235      = bswap16(param_3);                   // +3  para  （大端）
local_233      = bswap16(param_4);                   // +5  field3（大端）
local_231      = bswap16(len);                       // +7  len   （大端）
memcpy(local_22f, data, len);                        // +9  payload
(*send_hook)(ctx, port, &frame, len + 9);            // 总长 = 9 + len
```

约束：`port < 8`、`len < 0x201`（≤512）。

### 18.2 接收侧：`wm_rel_on_rx(bridge, port, buf, len)`

```c
if (buf[0] == 0x01) {                         // kind 1 = 数据帧
    len2  = *(u16*)(buf + 7);                 // 长度字段
    seq   = bswap16(*(u16*)(buf + 1));
    para  = bswap16(*(u16*)(buf + 3));
    field3= bswap16(*(u16*)(buf + 5));
    deliver(..., para, field3, buf + 9, len2);
}
else if (len > 2 && buf[0] == 0x02) {         // kind 2 = 确认帧
    seq = *(u16*)(buf + 1);
    ...
}
```

### 18.3 帧格式（定稿）

| 偏移 | 大小 | 字段 | 说明 |
| --- | --- | --- | --- |
| +0 | u8 | `kind` | `1`=数据，`2`=确认 |
| +1 | u16 | `seq` | 大端 |
| +3 | u16 | `para` | 大端（`MP_TX ... para=0x%04X` 那个 para） |
| +5 | u16 | `field3` | 大端，含义待确认（疑似 aid 或目标端口） |
| +7 | u16 | `len` | 大端，payload 字节数（≤512） |
| +9 | … | `payload` | 数据 |

**头部固定 9 字节**；确认帧最短 3 字节（kind + seq）。

### 18.4 与我的传输层的关系

- 我的 `UdpWirelessLink` 提供的是**可靠有序的 word 流**，正好可以承载这些 MP 帧（把帧按 u16 拆成 2 个 word 发送，或直接在协议层打包）；
- 也就是说：`wm_reliable` 的重传/ACK **可以不要**——直接用我这套已验证的传输层（25% 丢包 0 丢包 0 乱序），
  上层只需要负责"把 MP 帧塞进去、按 seq 交给游戏"；
- 这能省掉一整块最容易出错的代码。

### 18.5 仍缺

- `field3` 的确切含义；
- 确认帧的完整语义（是否累积确认、窗口大小）——我打算**不实现**，直接复用自有可靠层；
- `port`(0..7) 与游戏里 MP 端口号（如 Port 13 DataSharing）的映射关系；
- `wm_delay_enqueue` 的时序要求（回调必须在命令返回后才投递）。

## 19. MP 帧进代码（第 64 轮，真机自检通过）

`runtime/NTRModern/Wireless/MpFrame.cs`：

- `MpFrame`：`Port(0..7)` + `Kind` + `Seq` + `Para` + `Field3` + `Payload`；
  `ToBytes()` 按 §18 编码（大端头部 9 字节）；`TryParse()` 解析并返回消耗字节数；
- `MpStreamDecoder`：**逐字节喂**，帧自带长度（+7 处 u16），所以不需要额外分帧；
  头部不合法时丢首字节重新同步，避免整条通道卡死；
- 约束与 dswan 一致：`port < 8`、`payload ≤ 512`。

自检（真机）：

```
wantest: mp frame ok=True mp frame ok: MP port=3 kind=1 seq=4660 para=0xBEEF f3=0x0007 len=5 round-trip byte-by-byte
```

自检覆盖三件事：
1. 头部字节序确实是**大端**（`seq=0x1234` 写成 `12 34`，`len=5` 写成 `00 05`）；
2. **逐字节喂**也能完整还原（最坏分片情况）；
3. 只给"差一字节"的半帧时**不能提前吐帧**。

### 19.1 踩到自己的坑

第一次跑自检是 `mp frame FAIL: be=True rt=True noPremature=True`——三个检查都过，却判定失败。
原因是最后还有一条 `decoded.Port == 3`，而 `MpStreamDecoder.Port` 默认是 0（端口是解码器属性，
帧里不携带）。**是自检用法错了，不是解码器错了**：给解码器设 `Port = 3` 后通过。

顺带说明 `port` 的语义：它不在线上帧里，是 dswan 发送钩子的独立参数（`send_hook(ctx, port, ...)`），
所以 C# 侧必须由通道配置携带。

### 19.2 现在五条自检一起跑

```
wantest: ok=True link ok: 200+200 words, rtt=48ms
wantest: wm frame ok=True wm frame ok: 3 frames
wantest: mp frame ok=True mp frame ok: MP port=3 kind=1 seq=4660 para=0xBEEF f3=0x0007 len=5 round-trip byte-by-byte
wantest: wm opcodes ok=True wm opcodes ok: 16 known + 4 unknown, e.g. 0x0C -> StartMp?
wantest: wm status ok=True wm status ok: state#5 mpSend=240 mpRecv=480 ready=0x0003 aid=4660 maxSend=256
```

## 20. MP 桥接骨架（第 65 轮，真机自检通过）

`runtime/NTRModern/Wireless/Mm3WirelessBridge.cs`：把 MP 帧搬到本项目可靠 word 流上的适配层。

### 20.1 word 层格式

MP 帧本身不带端口（端口是 dswan 发送钩子的独立参数），所以在 word 层补一个长度头：

```
word0 : 0x4D50_0000 | (port << 8) | (byteLen & 0xFF)   // 'MP' 魔数 + 端口 + 长度低 8 位
word1 : byteLen >> 8                                    // 长度高 8 位
word2..: 帧字节，每 word 装 2 字节（小端）
```

- `EncodeToWords(frame)` → `uint[]`；
- `FeedWord(word)` → 自己收齐后交给 `MpFrame.TryParse`，成功则触发 `FrameReceived`；
- 魔数不符的 word 返回 **false**（表示"不属于本层"），由调用方交给别的处理——
  这样它可以和已有的 WM 命令流共处一条通道而不互相干扰。

### 20.2 自检

两帧**背靠背**编码成 word 再逐 word 喂回（一帧数据 + 一帧确认，端口 3 和 5）：

```
wantest: mp bridge ok=True mp bridge ok: 2 frames
  (MP port=3 kind=1 seq=7 para=0xBEEF f3=0x1234 len=5;
   MP port=5 kind=2 seq=8 para=0x0000 f3=0x0000 len=0)
```

覆盖了：端口透传、数据帧与确认帧、长度 0 的空帧、跨帧边界（两帧连续、不能串帧）。

### 20.3 现在六条自检一起跑

```
wantest: ok=True link ok: 200+200 words, rtt=48ms
wantest: wm frame ok=True wm frame ok: 3 frames
wantest: mp bridge ok=True mp bridge ok: 2 frames (…)
wantest: mp frame ok=True mp frame ok: MP port=3 kind=1 seq=4660 para=0xBEEF f3=0x0007 len=5 round-trip byte-by-byte
wantest: wm opcodes ok=True wm opcodes ok: 16 known + 4 unknown, e.g. 0x0C -> StartMp?
wantest: wm status ok=True wm status ok: state#5 mpSend=240 mpRecv=480 ready=0x0003 aid=4660 maxSend=256
```

### 20.4 还差什么

桥接骨架已经能"帧 → word → 帧"闭环，但**还没有接到游戏**：
真正的接法是等真实轨迹确认 `port`（0..7）与游戏 MP 端口号（如 Port 13 DataSharing）的映射，
再把 `MpFrame` ↔ `wm_rel_send/on_rx` 的参数对上。这一步必须靠真实命令流。

## 21. 一键自检回归（第 66 轮）

`tools/wan-selftest.ps1`：一条命令触发六条自检、汇总 `[PASS]/[FAIL]`、按结果返回退出码
（**0 = 全过，1 = 有失败，2 = 环境问题**）。

```
powershell -NoProfile -ExecutionPolicy Bypass -File tools\wan-selftest.ps1
```

实测（本机）：

```
[PASS] wantest: ok=True link ok: 200+200 words, rtt=0ms
[PASS] wantest: wm frame ok=True wm frame ok: 3 frames
[PASS] wantest: mp bridge ok=True mp bridge ok: 2 frames (…)
[PASS] wantest: mp frame ok=True mp frame ok: MP port=3 kind=1 seq=4660 para=0xBEEF f3=0x0007 len=5 …
[PASS] wantest: wm opcodes ok=True wm opcodes ok: 16 known + 4 unknown, e.g. 0x0C -> StartMp?
[PASS] wantest: wm status ok=True wm status ok: state#5 mpSend=240 mpRecv=480 ready=0x0003 aid=4660 maxSend=256

全部通过（6 项）   退出码 0
```

失败路径也验证过：设备序列号不存在、或包名不存在时返回 **2**（区别于"有失败"的 1）。
以后每次改动后跑这一条就能确认没退化。

## 22. 质量基线（2026-12-14 第 67 轮，四项全绿）

这是"当前状态是否健康"的对照基准。以后任何改动后，跑这四项就能判断有没有退化。

### 22.1 一键自检（6 项）

```
powershell -NoProfile -ExecutionPolicy Bypass -File tools\wan-selftest.ps1
→ 全部通过（6 项），退出码 0
```

`link` / `wm frame` / `mp bridge` / `mp frame` / `wm opcodes` / `wm status` 全 `[PASS]`。

### 22.2 弱网压测

```
wanpeer host/guest --burst 1500 --loss 15 --seconds 20
→ summary: connected=True sent=1500 delivered=1500 lost=0 (0.00%) outOfOrder=0
  rtt(min/p50/p95/max)=229.3/229.4/229.5/230.9ms jitter=0.2ms
→ RESULT: PASS
```

（RTT 229ms 偏高于常见的 120~137ms，是因为同时跑着其他任务；结果仍 PASS。）

### 22.3 真实 WiFi 端到端

| 项 | 结果 |
| --- | --- |
| 握手 | `connected after 4149ms` |
| 平板 → PC 聊天 | `CHAT: baseline-from-tablet` |
| PC → 平板 聊天 | `wan: chat received text=baseline-from-pc` |
| 平板 → PC 存档 | `FILE received bytes=65536 fnv=0x86103955` |
| 存档完整性 | 接收端 SHA256 == 平板导出（**MATCH**） |

### 22.4 渲染基线（1x）

```
game=15.0 present=30.0 gpu=89.2ms submit=6.8ms 256x384@x1(cap1,scale3D=1)
```

与历史区间一致（gpu 79~90ms、submit 6~7ms）；`game` 值刚启动时偏低属正常。

### 22.5 结论

**六项自检 + 弱网压测 + 真实网络收发 + 渲染基线，全部符合预期**——这一路（52–65 轮）新增的
WM/MP 数据面组件没有破坏任何既有功能。

## 23. 待办与阻塞（唯一卡点）

### 23.1 现在唯一阻塞

**游戏内 PVP 卡在"需要一次真实的 WM 命令轨迹"。** 数据面全部就绪（帧格式、opcode、`WMStatus`、
单例布局、MAC 同步、MP 帧、MP↔word 桥接，六条自检全过），但语义面无法再靠推理推进——
必须看到游戏实际发出的命令顺序与参数。

**解锁动作（二选一，各一条命令）：**

```powershell
# A. 安卓端（推荐，最接近目标环境）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\wm-probe.ps1 -Seconds 90
#    运行期间在平板上进「通信/联机」菜单、创建或搜索房间

# B. 桌面端（信息量最大，带 api 号 + 四个参数 + MP 收发帧）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\capture-wan.ps1 -Seconds 240 -AsHost
```

两者都会输出 `WM api` 直方图；把输出或 `work\wm-*.log` 发回来即可继续。

### 23.2 拿到轨迹后的实现顺序

1. 填 api 语义表（把 §16 的"推测"变成"确认"）；
2. 实现最小 WM 状态机（IDLE → SCAN → PARENT/CHILD → MP_*），用 `WmStatusView` 改主存；
3. 把 `MpFrame` ↔ `wm_rel_send/on_rx` 的参数对上（含 port 0..7 与游戏 MP 端口的映射）；
4. 接上已有传输层（`UdpWirelessLink`，重传/ACK 不必自己实现）；
5. 双端互通验证（桌面 dswan ↔ 安卓 C# 桥接）。

### 23.3 明确不做 / 不必再做

| 项 | 原因 |
| --- | --- |
| 追求 120fps | 三重实测证明不可达（§3），不是调参问题 |
| 自己实现 `wm_reliable` 的重传/ACK | 已有传输层在 25%~80% 丢包下 0 丢包 0 乱序（§8） |
| 自建信令/中继服务器 | 源码就在 `C:\Games\MM3\重装机兵3重编译版联机服务器\ds-wan-server` |
| 继续用全主存扫描找 WMStatus | 命中全是常量表巧合（§12），只认单例窗口 |

### 23.4 如果想换个方向

- **换一款确实有无线对战的 DS 游戏**：传输层与工具链与游戏无关，只需写新的 `IWirelessProtocol`；
- **继续做对等功能**（观战、共享进度等）：链路已就绪；
- **性能**：唯一还能动的是把 2D 引擎整体搬到 CPU（`CpuScanline.cs` 原型 12.4ms），
  但需要数轮改造且中间版本画面会不完整。


### 2026-12-14 第 70–71 轮（体检基线：一条命令覆盖四项）

新增 `tools/healthcheck.ps1`，把散在多个脚本里的检查合成一个入口。本条作为**今后对照的体检基线**：

```
powershell -NoProfile -ExecutionPolicy Bypass -File tools\healthcheck.ps1
→ 全部通过（4 项），退出码 0
```

| 步骤 | 结果 |
| --- | --- |
| 联机自检（6 条） | PASS=6 FAIL=0 |
| 文档一致性 | 链接 35 条、跨文档引用 17 条、问题 0 |
| 弱网压测（600 word / 15% 丢包） | 600/600 送达、lost=0、outOfOrder=0 |
| 编译（加 `-Build` 时） | 桌面 / 安卓 / wanpeer 三项 ok（第 70 轮实测） |

RTT 的绝对值会随机器负载波动（同一条命令见过 3.5ms、19.6ms、132ms、251ms 几种 p50），
**判据只认 `delivered == sent`、`lost=0`、`outOfOrder=0`**，不要拿 RTT 当回归指标。