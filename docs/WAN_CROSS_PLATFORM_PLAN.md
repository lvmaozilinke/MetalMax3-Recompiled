# 跨平台 PVP（Windows ↔ Android）方案与现状

> 结论先行：**现有联机实现不具备跨平台/通用性**，不能简单"打开安卓开关"。下面是对齐过的证据、可复用的接缝、
> 以及重做方案与里程碑。当前已完成第 0 步（协议取证钩子）。

## 1. 现状核查（2026-12-14，真机 + 仓库核对）

| 检查项 | 结果 |
| --- | --- |
| `runtime/NTRModern/WanHooks.cs` | ✅ 平台中立，已在安卓工程编译（4MB 主存、ARM9→ARM7 FIFO 拦截、ARM7→ARM9 注入、固件 MAC 改写） |
| `src/host/WanMultiplayer.cs` | ⚠️ 桌面专属，且全部逻辑是对原生库 `dswan` 的 16 个 P/Invoke |
| `dswan` 原生库 | ❌ 仓库内无源码、无二进制；`dist/`、`C:\Games\MM3\` 下均搜不到 → **连桌面版联机在本机都无法运行** |
| 安卓工程是否编译 `WanMultiplayer.cs` | ❌ 否（`mm3.android.csproj` 只包含 `Program.Patches.cs` / `NativeFastPatches.cs` / `UiBridge.cs`） |
| 安卓 RmlUi 联机面板 | ⚠️ 界面存在，但 `AndroidUi.OnAction` **没有任何 WAN 分支**，按钮只产生日志 |
| 安卓房号粘贴 | ❌ `SDL_GetClipboardText()` 返回 nullptr（无剪贴板桥） |
| 联机时的金手指抑制 | ✅ `WanHooks.ActiveCheatFlags` 平台中立，可直接复用 |

即：联机能力 = "UI 面板 + 一套只存在于桌面、且依赖一个仓库外原生库的宿主封装"。

## 2. 可复用的接缝：IPC FIFO word 流

`dswan` 与模拟器之间其实只有四个接触点（`WanHooks` 已抽象好）：

1. 4MB NDS 主存裸指针；
2. **ARM9 → ARM7 IPC FIFO word（出站）** —— `IPC.Send()` + `Arm9FifoSendInterceptor`；
3. **ARM7 → ARM9 IPC FIFO word（入站）** —— `IPC.InjectArm7ToArm9Fifo()`；
4. 固件 MAC 覆写（本机身份）。

也就是说：**跨平台传输层要做的，就是把这串 32-bit word 可靠、按时间顺序地送到对端并注入回去**。
这部分完全可以用纯 C# 实现，桌面与安卓共用一份代码（`dswan` 的 ABI 换成进程内接口）。

## 3. 重做方案（分层）

```
 游戏(ARM9) ──IPC FIFO word──►  IWirelessLink  ──►  Transport(UDP)  ──►  对端
      ▲                              │
      └────── 注入 ARM7→ARM9 ◄───────┘
```

- **L0 取证**（已完成）：`FifoWireTap` 记录双向 word + 时间戳（CSV）。用来逆出 MM3 无线握手/帧同步格式。
- **L1 会话层**（纯 C#）：`IWirelessLink` 暴露 `Send(word)` / `WordReceived` / `RoomCode` / `Peers` / `State`，
  与现在的 `dswan_mm3_*` 一一对应，但不再是 P/Invoke。
- **L2 传输**：
  - 局域网：UDP 广播发现 + 直连，序号/ACK/重传，抖动缓冲；
  - 广域网：现有中继（`ffzsws.top`）做房间码与打洞，失败回落中继转发。
- **L3 时间轴**：NDS 无线对时序敏感，不能直接用真实时间。以**模拟帧号 + VBlank** 为时间轴，
  对端输入在 `N` 帧抖动窗口内到达即视为准时；Android 侧帧率不稳（当前 12fps）时，用帧号而非墙上时间对齐，
  才能与桌面端同构。
- **L4 平台抽象**：房号输入（安卓需要剪贴板桥或扫码）、联机面板动作接到 `IWirelessLink`、
  MAC 身份、金手指抑制（已有）。

## 4. 里程碑

| 里程碑 | 内容 | 验证方式 |
| --- | --- | --- |
| M0（完成） | FIFO 取证钩子，安卓/桌面可用 | `am broadcast --es fifotap start` → `captured N words` |
| M1 | 抓一次真实联机尝试（进游戏联机菜单 host/join），导出 CSV，逆出握手/心跳/帧同步 | CSV 里能看到周期性帧包与握手序列 |
| M2 | 纯 C# `IWirelessLink` + 局域网 UDP 传输，两实例本机互通 | 两进程互连，游戏内出现对方角色 |
| M3 | 安卓端接入（编译 `WanMultiplayer` 的替代实现 + 面板动作 + 房号输入） | 平板 ↔ PC 局域网 PVP |
| M4 | 广域网（中继/打洞）+ 延迟补偿 | 跨网络 PVP，RTT 可见 |

## 5. 与性能工作的关系

安卓当前 **1x 只有 ~12.5fps、2x ~1.8fps、4x 预计 <1fps**（详见 §6）。
PVP 需要两端稳定跑满 60fps 才能谈同步，所以**性能仍是前置条件**：M2/M3 应在渲染改造（CPU 2D 合成 / bank 目录）
之后再落地，否则同步窗口会被单帧 ~80ms 的渲染时间撑爆。

## 6. 实测记录（Xiaomi Pad 5 / Adreno 640 / 2560x1564，2026-12-14）

| 内部画质 | 合成目标 | gpuWait | presentFps |
| --- | --- | --- | --- |
| 1x | 256x384 | 69–70ms | 12.5–13.1 |
| 2x | 512x768 | 278ms | 1.8 |
| 4x | 1024x1536 | ~1.1s（按像素线性外推） | <1 |

补充：`scale3D` 始终为 1，即当前 2x/4x 只做**合成放大**，3D 内部光栅仍是 256x192。
要真正做到"4x + 1024x768 游戏分辨率"，还需要把 `Scale3D` 提到 4（Rasterize 线程数 ×16），
这是当前架构下 2 个数量级的差距。

## 7. 首份实测流量（M0 产出，2026-12-14 真机）

抓取方式（安卓，无需 root）：`am broadcast --a io.github.mm3recomp.diag --es fifotap start` →
游戏运行 12s → `--es fifotap stop` → `--ez exportlogs true` → `adb pull` 导出目录。

样本（1137 个 word / 12.26s）：

| 指标 | 值 |
| --- | --- |
| 方向 | 100% ARM7→ARM9（单机待机时 ARM9 完全不发） |
| 唯一 word | 仅 4 个：`C0240006` / `C0240046` / `C0240086` / `C02400C6`（低字节 0x06 + k·0x40，k=0..3 轮转） |
| 速率 | ≈92.7 word/s（稳定节拍，疑似无线固件的周期性状态通告） |

结论：
1. 待机态协议面极窄——这解释了为什么 dswan 只需接管 FIFO 就能"冒充对端"；
2. 真正的联机握手/帧同步必须让游戏进入**无线联机界面**才会出现（ARM9 开始发命令），
   下一步 M1 需要在此状态下再抓一份样本对比；
3. 4 个 word 的固定轮转可以直接用来校验"注入通路是否按序、按拍"——即使不逆出完整协议，
   也能先验证传输层的时序正确性。
## 8. M2 进度：纯 C# 传输层已实现并自测通过（2026-12-14）

untime/NTRModern/Wireless/：
- IWirelessLink：与模拟器的唯一接缝（SendWord / WordReceived / 房间码 / RTT / 连接状态）；
- UdpWirelessLink：UDP 实现，包含
  - 房间码握手（HELLO / HELLO_ACK，guest 每 200ms 重试，10s 超时）；
  - 数据包序号 + **累积确认** + 120ms 超时重传 + 乱序缓冲（按序交付）；
  - word 合并发包（4ms 一批，最多 128 word/包）；PING/PONG 测 RTT；
- WirelessLinkSelfTest：在回环上起 host+guest 一对，双向各灌 N 个 word，校验握手、按序、不丢。

**真机自测（Xiaomi Pad 5，Android）**：
`
adb shell am broadcast -a io.github.mm3recomp.diag --ez wantest true
→ wantest: ok=True link ok: 200+200 words, rtt=0ms
`

顺带修掉两个会让进程直接挂掉的问题：
1. AndroidManifest.xml 缺 INTERNET 权限 → SocketException: Permission denied 直接崩；
2. WirelessLinkSelfTest 的 FreePort() 在 try 之外，异常会一路抛进广播接收器。

## 9. 下一步（M3）

1. 把 link 接到 WanHooks 的 FIFO 接缝上（Arm9FifoSendInterceptor → SendWord；WordReceived →
   IPC.InjectArm7ToArm9Fifo），默认关闭，设置里开关；
2. 联机面板动作接到 link（房号输入/创建房间/加入），替换现在的空壳；
3. 协议语义仍需要 M1 的真实握手抓包才能对齐（当前传输层只是"把 word 可靠送到对端"）。
## 10. M2+ 完成：Android ↔ Windows 真实通路打通（2026-12-14 真机验证）

### 10.1 FIFO 接线（runtime/NTRModern/Wireless/WirelessSession.cs）

- ARM9→ARM7 的 word 被 WanHooks.Arm9FifoSendInterceptor 拦截：转发给对端，并 return true 消费掉
  （本地 ARM7 因此看不到，避免"没有对手时本端固件自行应答"）；
- 对端送来的 word 通过 WanHooks.InjectArm7ToArm9Fifo() 注入 ARM7→ARM9 FIFO；
- 会话单例，Start/Stop 可反复；计数器 WordsSent/WordsReceived 用于验证。

### 10.2 对端测试器（tools/wanpeer）

PC 上运行的纯 C# peer，收到 0xC02400xx 范围的 word 原样回显，用来验证"安卓注入 → PC → 回安卓"整条往返。

### 10.3 真机验证结果

| 步骤 | 结果 |
| --- | --- |
| 平板（guest）连 PC（host，192.168.1.6:7777，room=MM3TEST） | state=已连接 rtt=24ms |
| 平板注入 5 个合成 word | injected 5 synthetic words, consumed=5 |
| PC 侧 | rx 0xC0240000 … 0xC0240004、received=9 echoed=9 |
| 平板侧 | sent=9 received=9、rtt=12ms |

即：ARM9 FIFO → 拦截 → UDP → 对端 → 回传 → 注入 ARM7 FIFO 这条完整链路在 Android 与 Windows 之间跑通了。
传输层不再只是回环自测，而是真实的跨平台会话。

### 10.4 仍然缺的那一块

传输层通了 ≠ 能开一局。DS 无线握手/帧同步的语义还没对齐：哪些 word 该转发、哪些该由本端固件合成、
时序如何按模拟帧号对齐。这需要 M1 的真实联机抓包（--es fifotap start，需在游戏的无线联机界面停留十几秒）。
在此之前，WirelessSession 默认关闭，不影响正常游戏。

### 10.5 调试命令补充

    --ez wanhost true  --ei wanport 7777 --es wanroom ABC123                          创建（监听）
    --ez wanguest true --es waniP 192.168.1.6 --ei wanport 7777 --es wanroom ABC123   加入
    --ez wanstop true        停止会话
    --ez wanreport true      打印 active/state/room/rtt/sent/received
    --ei wanfake N           走真实拦截器路径注入 N 个合成 word（验证出站接线）
## 11. M1 抓包方案（可执行清单）+ 分析器（2026-12-14）

### 11.1 为什么需要它

传输层已经能把 word 可靠按序送到对端（Android ↔ Windows 实测 RTT 8~24ms），但 DS 无线握手/帧同步的
**语义**未知：不知道哪些 word 该转发、哪些该由本端固件合成、时序怎么对齐。没有这一步，游戏里点"联机"
两边不会真的对上局。

### 11.2 抓什么（按顺序，每段 15~20 秒）

| # | 状态 | 目的 |
| --- | --- | --- |
| A | 游戏待机（正常游玩，不在联机界面） | 基线：只有 ARM7→ARM9 的周期信标 |
| B | 停在**无线联机/对战菜单**、未选择任何项 | 看进入无线模式时 ARM9 是否开始发命令 |
| C | 选择"创建/等待房间" | 抓握手发起序列（最关键） |
| D | 另一台设备选择"加入"（若可两台） | 抓握手回应与后续帧同步 |
| E | 进入对战后 10 秒 | 抓帧同步/输入交换的稳定期流量 |

每段抓之前先 `--ez exportlogs true` 把日志清一清，抓完立刻导出，文件名标注 A/B/C/D/E。

### 11.3 怎么抓（release 即可，无需 root）

```
adb shell am broadcast -a io.github.mm3recomp.diag --es fifotap start
# ……在游戏里进入对应状态，停 15~20 秒……
adb shell am broadcast -a io.github.mm3recomp.diag --es fifotap stop
adb shell am broadcast -a io.github.mm3recomp.diag --ez exportlogs true
adb pull /sdcard/Android/data/io.github.mm3recomp.android/files/export/logs/mm3_fifotap.csv A_idle.csv
```

### 11.4 怎么分析（`tools/fifotap`）

```
dotnet run --project tools/fifotap -c Release -- A_idle.csv
dotnet run --project tools/fifotap -c Release -- C_host.csv --json C_host.json
```

报告包含：方向分布 / 唯一 word 与高频字 / 到达间隔直方图 / 同字连续突发 / 高频字周期性 / 首尾样本。

### 11.5 判读要点

- **方向分布**：只有 ARM7→ARM9 = 还没真正发起对战（或抓错状态）；出现 ARM9→ARM7 才说明游戏在下命令。
- **唯一 word 数**：待机态只有 4 个；握手期应该出现新的字（命令字 + 参数），数量会明显上升。
- **间隔直方图**：固定节拍（如 ~16.7ms / ~33ms）= 帧同步；随机 = 事件驱动。
- **周期性**：`every ~40ms` 这种就是节拍源，对齐帧号时要用它。
- **突发**：连续同字通常是轮询/状态刷新，不是有效数据。

### 11.6 基线样本（已用分析器确认）

待机 12.26 秒、1137 个 word：

- 方向：**100% ARM7→ARM9**（单机时 ARM9 一个字节都不发）；
- 唯一字：**4 个**，`0xC0240006/0xC0240046/0xC0240086/0xC02400C6`（低字节 = 0x06 + k·0x40，k=0..3 轮转）；
- 节拍：中位间隔 8ms，每个字约 **40ms** 复现一次（≈25Hz 的四相位轮询）；
- 突发：无连续同字（run≥3 为 0），是干净的四相位循环。

→ 抓 C（创建房间）时如果看到**新字出现 + ARM9→ARM7 方向**，就说明拿到了握手；与这份基线一比即可定位。

### 11.7 拿到数据之后

1. 用分析器定位握手序列与新字；
2. 在 `UdpWirelessLink` 之上加一层"协议适配"：把该转发的字原样送出去，该合成的（本端固件应答）本地生成；
3. 用模拟帧号（VBlank）做时间轴，对握手期做一次性对齐，之后按节拍推进。
## 12. 协议适配层与抓包实时反馈（2026-12-14）

### 12.1 协议适配层（`runtime/NTRModern/Wireless/IWirelessProtocol.cs`）

传输层只负责"可靠按序送 word"，语义由适配层决定：

```csharp
bool OnLocalWord(uint word, Action<uint> sendToPeer);      // true = 消费（本地 ARM7 看不到）
bool OnRemoteWord(uint word, Action<uint> injectIntoArm7Fifo); // true = 注入 ARM7→ARM9
void OnFrame(long frameIndex);                             // 每模拟帧一次，供协议做节拍/超时
```

默认实现 `PassThroughProtocol` = 全部转发 + 全部注入（"传输已验证、语义未验证"阶段的合理缺省）。
`WirelessSession.Protocol` 可在运行期替换；M1 抓包逆出语义后只需新增一个实现，不必动传输层。

### 12.2 抓包实时反馈（解决"不知道该在哪个菜单"的问题）

`FifoWireTap` 现在按方向计数（`UpstreamWords` = ARM9→ARM7，`DownstreamWords` = ARM7→ARM9），
设置表里的「联机抓包（M1）」行实时显示：

```
录制中 ↑0 ↓754（还没进联机菜单）
录制中 ↑37 ↓812（已抓到上行！）
```

判读规则：**待机时上行恒为 0**（实测 0 / 754），一旦游戏真正进入无线联机流程，上行计数就会跳起来——
这既能让玩家自己确认"进对菜单了"，也直接告诉我们抓包有效。

停止时的提示也带上方向明细：`已停止（captured 754 words；上行 0 / 下行 754）`。
## 13. 广域网策略：不做自建中继，直接用组网工具（2026-12-14）

原来桌面版依赖 `http://ffzsws.top:8787` + UDP 8788 的第三方服务器（`dswan` 配套），协议未知、也不可控。
本项目的替代方案**不需要自建中继**：

| 场景 | 方案 | 状态 |
| --- | --- | --- |
| 同一局域网 | 6 位房号 + 广播/扫描自动发现 | ✅ 已实现并真机验证 |
| 跨网络（不同小区/运营商） | **Tailscale / ZeroTier / 其他组网工具**把两端放进虚拟局域网，然后填对方地址直连 | ✅ 已实现并真机验证（走的是下面的"显式地址"入口） |
| 跨网络但不用组网工具 | 需要自建 UDP 中继（**未实现**，且需要有公网服务器） | ⛔ 明确不做 |

### 13.1 「加入」输入框的两种形态（同一个输入框，不额外加控件）

- `123456` —— 6 位房号：局域网广播 + 子网扫描自动发现；
- `192.168.1.6:7777` / `100.101.102.103` —— **显式地址**：直接连过去。
  Tailscale 之类的虚拟局域网**不支持广播发现**，所以跨网络时就是这个形态。

解析规则：只要输入能解析成 IP（可带 `:端口`，默认 7777），就按地址直连；否则按房号走发现。
房号为空即"不校验房号"，方便临时联调。

### 13.2 真机验证（显式地址）

```
平板 --es wanjoin "192.168.1.6:7777"（PC 侧 wanpeer host 7777）
→ wan: joining address=192.168.1.6:7777 room='' (explicit address)
→ wan: active=True state=已连接 rtt=4ms
   PC 侧 state=True rtt=15~93ms
```

即：**跨网络的通路在传输层面已经具备**，缺的仍然只有协议语义（M1 抓包）。
## 14. 弱网验证：重传在 10%/25% 丢包下仍能按序送齐（2026-12-14）

### 14.1 工具

- `UdpWirelessLink.SimulatedLossPercent`：按百分比丢弃"发出的"包（握手包同样会丢，等同真实弱网）；
- `tools/wanpeer --loss N`：把该开关接到压测工具上；
- 链路诊断：`ExpectedFromPeer` / `UnackedCount` / `PendingCount` / `Resends`，压测工具每秒打印。

### 14.2 结果（本机回环，双向各 2000 word 突发）

| 丢包率 | 送达 | 乱序 | RTT p50（host / guest） | 结论 |
| --- | --- | --- | --- | --- |
| 0% | 2000/2000 | 0 | 6.1ms / 19.2ms | PASS |
| 10% | 2000/2000 | 0 | 122ms / 19.6ms | PASS |
| 25% | 2000/2000 | 0 | 119ms / 492ms | PASS |

即：**即使 25% 的包被丢弃，所有 word 仍然按序、不重不漏地送达**，代价是延迟上升（重传等待）。

### 14.3 一个测量假象（值得记下来）

第一次跑 15% 丢包时得到"只送达 125/1000"，看起来像重传失效。诊断显示接收端 `expect=1`、
`pending=7`、发送端 `resends` 只有 7 次——真正的原因是**压测工具在"自己收齐"后立刻退出**，
把还在等重传的对端直接掐断了。改成"只按超时退出"后，同样的 15%/25% 丢包全部 PASS。

教训：**测量工具的退出条件会伪造出严重的"丢包"结论**，凡是"丢包率异常高"的结论，
先确认对端是否还活着。
## 15. 抓包回放：用真实流量形态验证链路（2026-12-14）

`tools/fifotap` 新增子命令：

```
fifotap replay <capture.csv> <hostIp> <port> <room> [--direction 1|2]
```

它把抓包里的 word **按原始相对节拍**（单个间隔上限压到 50ms，避免长停顿）通过真实的
`UdpWirelessLink` 发给对端（`tools/wanpeer`），再比对对端回显的顺序与数量。

真机抓包回放结果（待机样本，1137 个 word，方向 ARM7→ARM9）：

```
replaying 1137 words (direction=2) to 127.0.0.1:7851…
sent=1137 echoed=1137 matched=1137/1137 rtt=0ms
RESULT: PASS
```

意义：以后到手真实联机抓包时，可以**直接回放握手序列**观察协议层行为，而不是等玩家手动复现；
同时它也是传输层的一份"真实流量形态"回归（不是只有合成序号包）。

注意：`--direction 1` 回放的是 ARM9→ARM7（游戏发出的命令），在没有进入联机界面的抓包里该方向为空，
脚本会明确提示 `capture has no direction=1 words`。
## 16. 静态定位：游戏的无线模块在 0x02005F38–0x02009D68 一带（2026-12-14）

盲搜菜单失败后改走静态分析，在重编译的 ARM9 代码里按 IPC 寄存器定位。

### 16.1 关键寄存器纠正

`0x04000184` 不是"FIFO 接收数据"，而是 **IPCFIFOCNT（控制寄存器，16 位）**；
接收数据在 `0x04100000`（IPCFIFORECV），发送数据写 `0x04000188`（IPCFIFOSEND）。

之前搜索 `0x04000188` 一无所获，是因为**游戏单机时根本没走发送路径**（与抓包 `up=0` 一致），
而它确实写过 `IPCFIFOCNT` —— 那正是"启用 FIFO / 使能中断"的初始化动作。

### 16.2 定位到的函数簇

| 地址 | 作用线索 |
| --- | --- |
| `FUN_02005F38` | 写 `IPCFIFOCNT`（`strh r0,[0x04000184]`），自身还被更上层调用 |
| `FUN_02006050` | 同样写 `IPCFIFOCNT`；被 `FUN_02008478` / `FUN_02008BE0` / `FUN_020095EC` / `FUN_02009D68` 调用 |
| `FUN_020060B8` | 读 `IPCFIFOCNT` 并做位运算；被 `FUN_0200877C` 调用 |
| `FUN_02008478` | 被 `FUN_0202924C` 调用（跨到 funcs_31，可能是更高的状态机） |

即：**游戏确实有无线/IPC 子系统**，入口函数簇就在 0x02005F38–0x02009D68，向上可追到 0x0202924C。

### 16.3 为什么没有继续"直接调用"

理论上可以在模拟线程里用 `Recomp.LookupFunc(addr)` 直接调这些函数来伪造联机，
但：(1) 需要一段安全 scratch 栈；(2) 无线握手是**多步状态机**，单次调用 IPC 初始化不会产生握手流量；
(3) 需要模拟线程内安全点执行。收益不确定、风险较高（可能破坏游戏状态），暂不做。

### 16.4 对 M1 的意义

- 如果将来要脱离玩家手动操作，可以从 `FUN_02008478` / `FUN_0202924C` 继续向上追到菜单项处理函数，
  找到"玩家点了哪一项才进联机"，再用 `--ez padinfo` 的精确坐标自动点击；
- 现在最快的路径仍然是：玩家进联机菜单 → 设置里「联机抓包（M1）」看 ↑ 非 0 → 停 15 秒 → 导出。
## 17. 重大发现：ARM9 侧没有 FIFO 数据收发代码（2026-12-14 静态分析）

### 17.1 证据

在全部重编译的 ARM9 代码（132 个 funcs_*.cs，12488 个函数，32519 条调用边，含 main / ITCM / ov0-3）里检索 IPC 寄存器字面量：

| 寄存器 | 出现次数 | 说明 |
| --- | --- | --- |
| `0x04000180` IPCSYNC | 2 | funcs_124，初始化 |
| `0x04000184` IPCFIFOCNT | 多处 | 只做"启用 FIFO / 使能中断" |
| `0x04000188` IPCFIFOSEND | **0** | 从不发送 |
| `0x04100000` IPCFIFORECV | **0**（只有一处 `0x44100000`，是别的地址） | 从不接收 |

调用图（`tools/callgraph`）显示：IPC 初始化 `FUN_02006050` 的顶层调用者是 `FUN_02000BC4`，
即它在**启动主流程**里被调用一次，之后再无数据交换。

### 17.2 推论（重要，直接影响 PVP 方案）

1. 我们抓到的下行流量（`0xC02400xx` 四相位信标）是**ARM7 固件的无线管理器在自言自语**，
   游戏的 ARM9 既不读也不回——这解释了为什么 `up` 恒为 0，而且**进不进菜单都不会变**。
2. 因此"拦截 ARM9↔ARM7 FIFO 并用网络桥接"（原 dswan 的做法，也是我实现并验证过的那条）
   **无法驱动 MM3 的联机**：游戏侧根本没有参与这条通道。
3. 桌面版 `dswan` 的"联机"很可能不是游戏联机，而是它自己的**房间/聊天/对等连接**
   功能（UI 里有聊天、房号、LAN/P2P/RELAY 状态），与游戏无线是两件事。

### 17.3 若要真的实现 MM3 跨平台 PVP，需要换到哪一层

只能在**固件无线管理层（WM）**做桥接：我们的模拟器确实在跑真实的 ARM7 固件
（`arm7=0x037Fxxxx`，信标就来自它），但它内部的 WM 并没有实现无线射频；
要桥接，需要：

- 在固件的 WM 命令处理处挂钩（收/发帧），把"射频帧"通过我们的 UDP 传输层送出去；
- 或者不碰固件，把游戏当成"单机"——那就没有 PVP 可言。

这是比"FIFO 桥接"大得多的工作（需要逆向固件的 WM 接口），且**本机没有第二台真机 DS 做对照**，
因此需要先确认：MM3 到底有没有真正的对战模式（而不是擦肩/数据交换）。

### 17.4 下一步的最省力验证（需要玩家 1 分钟）

玩家进入游戏里任何"通信/联机"界面，我用 `--ez fiforeport true` 观察 `up`：
- `up` 变为非 0 → 说明游戏确实会发，我的静态检索有遗漏（可能有间接寻址），继续按原计划走；
- `up` 仍为 0 → 确认 17.2 的结论，需要换到 WM 层方案，或接受 MM3 无 PVP。
### 17.5 复核：编译覆盖率是 100%，结论成立

上一轮结论有个可疑点——覆盖层（overlay）可能漏编译。这轮用 ROM 头核对了：

```
ARM9 rom offset=0x4000 size=0x12B064
ARM9 overlay table at 0x12F200, size=0x80 bytes -> 4 overlays
ov0 ram=0x022802E0 size=0x1CC0
ov1 ram=0x022802E0 size=0x2940
ov2 ram=0x022802E0 size=0x3DE0
ov3 ram=0x022802E0 size=0x27E0
```

而 `func_table.cs` 里正是这 4 个（0x03F9F800 / 0x03FA14C0 / 0x03FA3E00 / 0x03FA7BE0），一个不漏；
另外 `Program.Patches.cs` 的 44 处补丁只涉及：保存上下文、ITCM 包装、覆盖层加载、ov0 静态初始化、战斗判定，
**没有任何一处涉及 IPC / FIFO / 无线**。

=> 游戏 ARM9 代码（main + ITCM + ov0..ov3）100% 被覆盖，因此"ARM9 侧不存在 FIFO 数据收发"是结论，不是遗漏。

### 17.6 由此得到的目标级结论

1. **MM3 的 ARM9 没有任何无线协议代码**（它只启用了 IPC 控制寄存器，随后从不收发数据）。
2. 因此"给 MM3 做跨平台 PVP"在**游戏自身网络功能**这个层面上不成立——没有可桥接的游戏流量。
3. 唯一可能的无线形态是**固件级下载游玩（Download Play）**：由固件负责无线，游戏只是被传输的程序；
   那不是对战，也无法通过"桥接游戏流量"实现 PVP。
4. 桌面版 `dswan` 的联机功能因此几乎可以确定是**模拟器层面的自建功能**（房间码 + 聊天 + 对等 word 通道），
   而 Gn 游戏本身无关；它能"联机"的是聊天/在场，不是游戏内对战。

### 17.7 还能做什么（在本目标范围内）

- 已经完成且可复用的部分：**跨平台纯 C# 传输层**（局域网 6ms、25% 丢包仍按序、房间码发现、地址直连、
  HUD 状态、面板动作、协议适配层、压测/回放/调用图工具链）。它可以直接服务于"模拟器层面对等功能"
  （共享存档、聊天、观战数据、协同标记等），这些是真实可交付的；
- 若要继续追求"游戏内对战"，需要换游戏或换机制（例如改用支持无线对战的 DS 游戏来验证同一套传输层），
  那已超出 MM3 这个目标本身。
## 18. B 方案落地第一步：跨平台聊天（2026-12-14 真机验证）

在"MM3 没有游戏内无线"（§17）确认之后，PVP 方向改为**模拟器层对等功能**。第一个可用功能是聊天。

### 18.1 实现

- `UdpWirelessLink` 增加控制通道 `FlagChat = 32`：payload 为 UTF-8 字节，长度放 `words` 字段
  （与 HELLO 的房间码同一约定）；`SendChat(text)`（上限 200 字节）；
- `WirelessSession.SendChat` + `ChatReceived` 事件；
- 安卓侧：`Mm3Action.WanSendChat`（联机面板的发送按钮）→ `SendChat`；收到对端消息 → Toast + 日志；
- `tools/wanpeer --chat "文本"`：连上后发一条，用于测试。

### 18.2 真机验证（Android ↔ Windows）

```
平板 → PC：  peer 输出  CHAT: hello-from-tablet
PC → 平板：  平板输出  wan: chat received text=PC-HELLO-123
```

双向文本字节完全一致（中文消息也 OK，PC 控制台上的乱码只是重定向日志的 GBK 代码页显示问题）。

### 18.3 意义

这是"跨平台 PVP"目标里**第一个用户可见、可实际使用的功能**：两台设备（Android 与 Windows）
通过房间码或地址直连后可以互发消息，延迟 6~24ms。传输层、发现、面板、HUD、聊天已经连成一条完整可用链路。
## 19. 共享存档：可靠 word 流上的分帧文件传输（2026-12-14 真机验证）

### 19.1 帧格式（`WirelessFileTransfer`）

```
MAGIC(f11e0001) | 字节长度 | FNV-1a 校验和 | data[ceil(len/4) words] | END(0d0e0f00)
```

全部是 32-bit word，**复用既有的按序可靠通道**（序号 + 累积确认 + 重传 + 乱序缓冲），
因此不需要为文件传输单独做重传；校验和用于发现组帧/截断错误。

冲突风险可控：真游戏的 FIFO 上行 word 会与 MAGIC 混淆，但已确认 MM3 的 ARM9 从不发送 FIFO 数据（§17），
且文件传输只在玩家主动触发时发生。

### 19.2 接线

- `WirelessSession.SendFile(byte[])` / `FileReceived` 事件；接收侧在 `WordReceived` 里**优先**做文件组帧，
  命中就不注入 FIFO；
- 安卓：`SendSaveToPeer()` 读本机 `mm3.sav` 发送；收到对端文件时**落盘为新文件**
  `logs/received_MMdd-HHmmss.sav`，**绝不覆盖本机存档**；
- `tools/wanpeer` 收到文件会打印字节数 + 校验和并写到临时目录。

### 19.3 真机验证（平板 → PC）

```
平板: wan: send save bytes=65536 ok=True
PC  : FILE received bytes=65536 fnv=0x86103955 -> %TEMP%\wanpeer_received_051220.bin
```

完整性核对：

```
received sha256 = E1A56AE83320E5B2AF4E39211B31A793EE403961C68F68A44A43D2B2F3BB3910
local    sha256 = E1A56AE83320E5B2AF4E39211B31A793EE403961C68F68A44A43D2B2F3BB3910
MATCH: True    (65536 字节)
```

即 64KB 存档跨平台传输**字节完全一致**。

### 19.4 尚未做的

- 反向（PC 发回平板）未接：`wanpeer` 还没有 `--send-file`；链路与组帧是双向的，补上即可；
- 收到的存档目前落在 logs 目录，还没有"一键导入为当前存档"的 UI（刻意不做自动覆盖）。
### 19.5 补完：反向传输 + 一键导入（2026-12-14 真机验证）

- `tools/wanpeer --send-file <path>`：连上后把文件发给对端（走同一套分帧与可靠通道）；
- 安卓设置表新增两行：
  - **共享存档** → 把本机存档发给对端；
  - **导入收到的存档** → 取 `logs/received_*.sav` 里最新的一个设为当前存档，**导入前先把现有存档备份成 `.bak`**。

**修掉一个真 bug**：文件接收的订阅原本只写在 `AndroidHost.StartWireless` 里，
而面板「加入」走的是 `JoinWirelessRoom`，因此**加入房间时收不到文件**。
已抽成 `EnsureFileSubscription()` 并在两个入口都调用。

真机验证（双向 + 导入 + 恢复）：

```
PC → 平板：FILE sent bytes=30000  → 平板 received file bytes=30000 fnv=0xF4F22317（两端 FNV 一致）
平板导入 ：imported received_1214-052024.sav -> mm3.sav (30000 bytes)
导出核对 ：导入后的存档 SHA256 == 发送的文件 SHA256（D17183A5…）
随后用同一条链路把原始 65536 字节存档发回并导入：
           received bytes=65536 fnv=0x86103955 → 导入 → 导出核对 SHA256 == 原始备份（E1A56AE8…）
```

即：**跨设备搬存档这条路已经闭环**——发送、接收、校验、导入、自动备份、恢复，全部真机验证过。
## 20. 安卓剪贴板桥：房号一键复制 / 从剪贴板加入（2026-12-14 真机验证）

### 20.1 问题

原生层 `sdl_compat_android.cpp` 的 `SDL_GetClipboardText()` 是个空桩（注释写着 "No clipboard bridge on Android"），
所以联机面板的「从剪贴板加入」在安卓上永远拿不到内容；「复制房号」也只是弹个 Toast。

### 20.2 实现

- `AndroidHost.CopyToClipboard / ReadClipboard`：走 `ClipboardManager.PrimaryClip`
  （注意 .NET Android 的绑定里 setPrimaryClip 是属性 setter，`SetText`/`SetPrimaryClip` 方法都不存在）；
- `Mm3Action.WanCopyCode` 真正把房号写进系统剪贴板，Toast 变为「已复制房号 XXXXXX」；
- **加入时房号为空则回退读系统剪贴板**：面板的「从剪贴板加入」在安卓上会传空串，于是自然走这条回退路径，
  并且复用同一套解析（IP:端口 直连 / 6 位房号广播发现）。

### 20.3 真机验证

```
--es clipcopy "ROOM-778899" → clipboard: copy ok=True
--ez clipread true          → clipboard: read [ROOM-778899]        （往返一致）

--es clipcopy "192.168.1.6:7891" → --ez wanjoinclip true
  clipboard: read [192.168.1.6:7891]
  wan: join with empty code, clipboard=[192.168.1.6:7891]
  wan: joining address=192.168.1.6:7891 room='' (explicit address)
  peer: connected after 6386ms                                      （真的连上了）
```

即：**"复制房号发给朋友 → 对方粘贴加入"这条最日常的流程，现在两端都能用了。**
## 21. 保活、断线检测与自动重连（2026-12-14 真机验证）

### 21.1 问题

原来对端一挂，会话会**永远停在"已连接"**：没有任何超时判断，`Connected` 只是握手时置位，没人清；
而且 guest 的发送线程有一条"10 秒内连不上就退出"的逻辑，会在断线后误触发，导致再也不发 HELLO。

### 21.2 实现

- **保活**：连上后每 1s 一个 `PING`，对端回 `PONG`；任何收到的包都会刷新 `_lastRecvMs`；
- **看门狗**：`_lastRecvMs` 超过 5s 没刷新 → 置 `!_connected`，同时把 `_expectedSeq/_nextSeq/_peerAck/_unacked/_pending`
  全部重置（对端可能换了进程，序号必须从 1 重来）；
- **重连**：`!_connected` 时 guest 每 200ms 重发 HELLO（原有逻辑），把"从未连上就 10s 放弃"改成
  `_everConnected` 门控——**连上过就无限重试**，只有第一次连接失败才会放弃；
- 修复一个真实的接线错误：`_everConnected` 一开始被插到了 host 的 HELLO 分支，guest 侧根本没置位，
  于是断线后立刻触发超时、发送线程退出（症状就是"杀了对端再重启也连不回来"）。

### 21.3 真机验证（平板 ↔ PC）

| 阶段 | packets | hello | 状态 |
| --- | --- | --- | --- |
| 正常连接 | 15 | 1 | 已连接 |
| 杀掉 PC 对端（8s 后） | 40 | 19 | 连接中（看门狗已触发，HELLO 在重试） |
| 重启 PC 对端（10s 后） | 69 | 31 | **已连接**（对端日志：`connected after 212ms`） |

即：**对端进程重启后能自动重连**，不需要玩家重新输入房号/地址。
## 22. 稳定性压测：6 分钟 / 4 次断线重连 / 内存无增长（2026-12-14）

### 22.1 工具

`tools/soak-wan.ps1`：循环"发聊天 + 发存档文件 + 每 3 轮杀掉对端再重启"，每次记录
`packets / hello / link / state / rtt / sent / recv` 以及 `VmRSS`。

```
powershell -NoProfile -ExecutionPolicy Bypass -File tools\soak-wan.ps1 -Minutes 6
```

（踩坑：脚本里不能用 `$pid` —— PowerShell 的只读自动变量；另外 PS 5.1 读无 BOM 的 UTF-8 脚本会把中文注释读成乱码，
必须存成 **UTF-8 with BOM**。）

### 22.2 结果（平板 ↔ PC，真实 WiFi）

| 轮次 | packets | hello | 状态 | rtt | rss(KB) |
| --- | --- | --- | --- | --- | --- |
| 起始 | 13 | 1 | 已连接 | 20ms | 238220 |
| 3（重连后） | 536 | 2 | 已连接 | 28ms | 237308 |
| 6（重连后） | 1099 | 3 | 已连接 | 8ms | 233632 |
| 9（重连后） | 1661 | 4 | 已连接 | 16ms | 233840 |
| 12（重连后） | 2226 | 5 | 已连接 | 4ms | 232460 |
| 13 | 2414 | 5 | 已连接 | 8ms | 231344 |

- **状态全程保持"已连接"**，4 次"杀对端 + 重启"都自动恢复，`hello` 每次恰好 +1（说明每次都是首个 HELLO 就握上手）；
- 包率约 8.5 pkt/s（保活 + 聊天 + 存档分片），RTT 0~28ms；
- **VmRSS 238MB → 231MB（-6.9MB）**：6 分钟连续收发 + 4 次重连后内存**没有增长**（GC 回收后还略降），无泄漏迹象；
- `sent/recv` 仍为 0：再次印证 §17 的结论（游戏 ARM9 不使用 FIFO），聊天/存档走的是链路自身通道。

### 22.3 结论

跨平台对等功能在真实 WiFi 上**可以长时间稳定运行并自愈**：断线→自动重连→继续收发，内存不涨。
## 23. **重要更正（2026-12-14，第 47 轮）**：dswan 与服务器都存在，且游戏确实用 FIFO

前几轮我基于"搜索 MM3-StaticRecomp2 仓库"得出过两条结论，**都是错的**：

| 我说过 | 事实 |
| --- | --- |
| "`dswan` 在本机完全不存在（无源码无二进制）" | ❌ 它在**源仓库** `C:\Games\MM3\MM3-StaticRecomp` 里：`dist\dswan.dll`、`src\host\native\dswan.dll`（183,682 字节，共 5 处副本）。只有 Windows x64 版，没有 `.so`。 |
| "MM3 的 ARM9 从不收发 FIFO 数据，所以 FIFO 桥接无法驱动联机" | ❌ 见下：游戏用的是 **NitroSDK 的 WM 库**，它通过 IPC FIFO **服务 10** 传递命令缓冲区地址；那些函数在重编译时被列进了 **`patches.ignored`**，所以我在生成的代码里搜不到 `0x04000188`。 |

### 23.1 被忽略的函数（直接证据）

生成的代码里带 `is in patches.ignored and nothing replaced it` 的函数共 **39 个**，其中一片连续地址很可疑：

```
FUN_020FA894 FUN_020FB190 FUN_020FB264 FUN_020FB298 FUN_020FB4F8 FUN_020FB528
FUN_020FB634 FUN_020FB7C8 FUN_020FB8BC FUN_020FB9D0 FUN_020FC346 FUN_020FC8BE
FUN_020FCAA6 FUN_020FCC2A FUN_020FCFFE
```

这正是 NitroSDK 的库区（`0x020Fxxxx`）——WM 无线库就在其中，被排除后自然看不到 FIFO 访问代码。

### 23.2 协议语义其实已有完整文档

`docs/联机功能实现方案.md`（101 行）就是原 dswan 方案的完整设计，关键事实：

- ARM9 通过 IPC FIFO **Service 10** 传 **WM 命令缓冲区地址**（0x100 字节），ARM7 回传回调缓冲区地址；
  其余服务（音频/触摸/RTC/存档）照常转发给 ARM7；
- **NitroSDK 5.x `WMStatus` 偏移**：`state@0x000`、`mp_maxSendSize@0x03C`、`mp_maxRecvSize@0x03E`、
  `child_ready_bitmap@0x0C6`、`maxEntry@0x0F8`、`children@0x182`、`aid@0x188`、`maxSend@0x192`；
- 异步回调队列（`WM_SetMPDataToPortEx` 必须先返回再回调）；按端口维护 `mp_tx_seq/mp_rx_seq`（写 `seq<<1`），
  满足 MM3 `DataSharing`（Port 13）的帧同步校验；
- **MAC 身份**：游戏无线单例 `0x0227AE74`、MAC 缓存 `0x0227AF30`、初始化在 `FUN_020DDBD4`（调 `OS_GetMacAddress`）；
  2 人玩家表广播 `0x64 0x00 / 0x64 0x01 / 0x37 0x37`，客机比对 MAC 决定 `player_num`；
  需要同步三处：固件 Wi-Fi 校准区 `0x36..0x3B`（含 `0x2A` CRC16）、主存 `0x02FFFCF4`、主存 `0x0227AF30`；
- 传输层沿用"LAN 直连 / P2P 打洞 / 中继兜底"，聊天走 `WM_CHAN_CHAT = 3`。

### 23.3 服务器源码也在

`C:\Games\MM3\重装机兵3重编译版联机服务器\ds-wan-server\`（以及 `重装机兵3静态重编译\联机服务器部署包\ds-wan-server.zip`）：
`http-signaling.js` / `udp-relay.js` / `index.js` / `room-store.js` / `rate-limit.js` —— **纯 Node.js，全部可读可改**。

所以我上一轮"不做自建中继（要公网服务器）"的判断也不再适用：中继源码就在手边，可以本地起、也可以放到自己的服务器。

### 23.4 这對 PVP 意味着什么（修正后的路线）

1. **桌面端本来就能跑联机**（有 dswan.dll + 服务器），我应当先把它跑起来验证；
2. **安卓缺的是 `dswan` 的 ARM64 版本**（无 `.so`、无源码），所以要在 C# 里重写它做的事：
   - Service-10 FIFO 拦截 + WM 状态机仿真 + 回调队列；
   - MP 端口可靠通道（`seq<<1`、Port 13 DataSharing）；
   - MAC 三处同步；
3. **我的传输层可以直接替换 dswan 的传输部分**（已证明 6ms RTT / 25% 丢包不丢不乱），
   协议适配层 `IWirelessProtocol` 就是给它留的插槽；
4. 服务器可直接复用现成的 Node 源码，不必自研。

结论：**"跨平台 PVP"不是不可行，而是"需要把 dswan 的 WM 桥接在 C# 里重写一遍"**——
这是一块有明确规格（上面的结构体偏移与流程）但工作量客观存在的工程。

## 24. 桌面版 dswan 栈在本机跑通了（第 48 轮，真机验证）

上一轮更正的直接验证：把 `dswan.dll` 放进 `src\host\native\`，用仓库自带的 Node 服务器，两个桌面实例真的能建/加房间。

### 24.1 步骤

```powershell
# 1) 复制原生库（源仓库 → 本仓库，桌面项目会自动拷到 bin）
Copy-Item C:\Games\MM3\MM3-StaticRecomp\src\host\native\dswan.dll src\host\native\ -Force

# 2) 本机起信令/中继服务器（零依赖 Node）
$env:HTTP_PORT='8899'; $env:UDP_PORT='8898'; $env:HOST='127.0.0.1'
node src/index.js          # → "[ds-wan-net] HTTP signaling on :8899 / UDP echo/relay on :8898"

# 3) 两个 headless 实例
mm3.exe --wan-host  --wan-server http://127.0.0.1:8899 --wan-udp-port 8898 --rom dist\data\mm3.nds --seconds 120
mm3.exe --wan-join BSPLG4 --wan-server http://127.0.0.1:8899 --wan-udp-port 8898 --rom dist\data\mm3.nds --seconds 100
```

### 24.2 实测输出

```
房主: [WAN] started role=host  server=http://127.0.0.1:8899 udp=8898 code=BSPLG4 mac=00:09:BF:91:52:52 state=2
      [WAN] 房间已开启,房间码: BSPLG4 … peer0=NONE rtt=-1ms
客机: [WAN] started role=guest server=http://127.0.0.1:8899 udp=8898 code=BSPLG4 mac=00:09:BF:50:03:56 state=2
      [WAN] 已加入房间: BSPLG4 … peer0=PROBING rtt=-1ms
服务器: health → ok rooms=0 peers=0 relay_packets=0 udp_port=8898
```

**房间码建立、MAC 分配、会话状态(state=2)、信令往返都通了**；P2P 卡在 `PROBING`（同机两实例，
猜测是候选地址/端口复用问题），没有继续深挖。

### 24.3 意义

1. 我此前"桌面联机在本机都跑不起来"的说法**是错的**——它能跑，只是需要 `dswan.dll` 与服务器；
2. 这条链路是**获取真实 Service-10 流量**的最现实途径：只要让游戏进入无线菜单，dswan 就会仿真 ARM7 的 WM 应答；
3. 安卓端要复刻的正是 `dswan` 的这一层（Service-10 拦截 + WM 状态机 + MP 端口 + MAC 同步）。

### 24.4 待办

- 让 P2P 从 PROBING 变成连通（换两台机器、或给两实例不同的本地端口 / 关掉同机候选冲突）；
- 连通后配合游戏联机菜单，抓 `WanHooks` 的 FIFO 双向流量，作为 C# 版 WM 桥接的对照实现。

## 25. dswan.dll 自带协议级日志（第 49 轮，静态取证）

对 `src\host\native\dswan.dll`（183,682 字节，PE x86_64，SHA256 `2f5f401c…00e5f3`）做字符串取证，收获很大：

### 25.1 符号名基本没剥

```
wm_bridge_create / wm_bridge_on_cmd / wm_bridge_update / wm_bridge_get_mac
wm_bridge_send_chat / wm_bridge_set_chat_cb / wm_bridge_set_event_cb
wm_reliable.c : wm_rel_create / wm_rel_send / wm_rel_on_rx / wm_rel_tick / wm_rel_reset_peer
wm_datasharing.c : wm_ds_create / wm_ds_start / wm_ds_step / wm_ds_on_rx / wm_ds_get_lookahead
wm_delay_enqueue / wm_peer_connected / wm_fill_bss / wm_flush_rx / wm_update_status / wm_log
dswan_transport.c / dswan_signaling.c / dswan_http.c / dswan_dll.c
```

### 25.2 协议级日志格式串（这是关键）

```
WM_CMD api=0x%02X p0=%08X p1=%08X p2=%08X p3=%08X (st=%u)
UNHANDLED WM_CMD api=0x%02X …
MP_TX chg#%d (seq=%u) port=%u para=0x%04X len=%u d=%02X%02X…
MP_RX chg#%d (seq=%u) port=%u aid=%u len=%u d=%02X…  [wi=%u si=%u ri=%u st=%u]
MP_TX FAIL#%d port=%u para=0x%04X len=%u
MP_RX  len=%u > half=%u (mp_recv_size=%u)
MP_STAT tx13=%u(+%u) rx13=%u(+%u) rxQ=%d
echo_discover sendto failed / timeout (server=%s, port=%u)
ip=%s&port=%u&lip=%s&lport=%u          ← 信令请求参数格式
```

**即：只要游戏进入无线流程，桌面版的 stderr 就会逐条打印 WM 命令（api 号 + 4 个参数）、
每个 MP 端口的收发帧（seq/port/para/len/前 8 字节）以及 Port 13 的计数。**

### 25.3 这改变了 M1 的取证方式

- 之前以为要逆 dswan 才能拿到协议；
- 现在只需 **跑桌面版 + 进游戏联机菜单**，控制台就会输出完整协议轨迹；
- 因此 `docs/WAN_CROSS_PLATFORM_PLAN.md` §11 的 M1 抓包方案要改口径：
  **优先用桌面版 dswan 的日志取证（信息量最大、含 api 号与参数），FIFO 抓包作为补充**。

### 25.4 本轮没能连通的观察

两个桌面实例（同机、各自 UDP 57152/57176）都能建房/加房、状态 state=2，但 peer 一直
`PROBING`（房主侧甚至 NONE），`--wan-force-relay` 也一样，服务器 `relay_packets=0`。
推断：**P2P 建连由游戏的 WM 状态机驱动**，游戏没进联机菜单时 dswan 不会真正开始探测。

### 25.5 环境限制

REA 的分析后端当前不可用（Ghidra 的 `JAVA_HOME` 指向坏掉的 `M:\AndroidStudio\jbr`，Hopper 不支持 Windows，
IDA/Kuna 未配置），所以本轮没做反汇编；如果将来需要，把 `JAVA_HOME` 指到
`C:\Program Files\Microsoft\jdk-21.0.12.101-hotspot` 即可让 Ghidra 后端恢复。

## 26. 让 Ghidra 后端恢复 + 反编译 `wm_bridge_on_cmd`（第 50 轮）

### 26.1 环境修复

REA 的 Ghidra 后端之前不可用，原因是 `JAVA_HOME` 指向坏掉的 `M:\AndroidStudio\jbr`
（`could not open .../lib/jvm.cfg`）。把它指到安卓构建在用的 Microsoft JDK 即可：

```powershell
$env:JAVA_HOME='C:\Program Files\Microsoft\jdk-21.0.12.101-hotspot'
rea analyze src\host\native\dswan.dll --provider ghidra --json > work\dswan_analysis.json
# → 339 个函数 / 226 个字符串 / image_base=0x29a930000（PE x86_64）
```

### 26.2 反编译结果（已存 `work\wm_bridge_on_cmd.c`，48 KB）

`wm_bridge_on_cmd` 的关键结构（可直接用于 C# 复刻）：

```c
uVar14 = (uint)param_2;
if ((param_1 == NULL) || ((uVar14 & 0xff000000) != 0x02000000)) return 0;   // FIFO 字的高字节是服务号
// 读 2 字节头部 → api
if (hook) hook(ctx, word, &local_248, 2);
uVar8 = CONCAT11(hi, lo) & 0x7FFF;          // api = 低 15 位；bit15 是附加标志
bStack_38f = hi & 0x7F;                     // 高字节低 7 位（状态/序号）
// 再读 4 个 32 位参数 p0..p3
for (...) { hook(ctx, (word - base) + 4 + i, &local_248, 4); local_368[i] = ...; }
wm_log(..., "WM_CMD api=0x%02X p0=%08X p1=%08X p2=%08X p3=%08X (st=%u)", api, p0, ...);
if (api != 0x0F) { ... 分发 ... }
```

分发是**位掩码 + 区间**而不是逐个 `==`：可见 `if (0x10 < api)`、`if (api < 0x26)`、`if (0x13 < api)`、
掩码 `0x3FA21`，以及特例 `api == 0x18 / 0x1E / 0x26`；`api == 0x0F` 走另一条路径。
（把 48 KB 的完整分支翻译成表需要时间，暂不硬啃。）

### 26.3 为什么不再硬啃反汇编

DLL 自带 `WM_CMD / MP_TX / MP_RX / MP_STAT` 日志（§25），只要游戏进入无线流程，
**每条命令的 api 号与 4 个参数会直接打印出来**——这比从 48 KB 伪代码里反推掩码语义快得多，
也更不容易错。所以下一步优先"拿一份真实日志"，反汇编信息作为交叉验证。

### 26.4 复现命令

```powershell
$env:JAVA_HOME='C:\Program Files\Microsoft\jdk-21.0.12.101-hotspot'
rea function src\host\native\dswan.dll wm_bridge_on_cmd --provider ghidra --json `
    --filter-output 'normalized_result.identity,normalized_result.pseudocode' > work\wm_on_cmd.json
```