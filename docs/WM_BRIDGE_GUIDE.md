# MM3 WM 无线桥接实现指南

> 目标：在 Android（以及任何非 Windows 平台）上复刻 `dswan.dll` 所做的事——让 MM3 的游戏内联机跑起来。
> 本文只写**已核实的事实**与**明确的待确认项**，不写猜测。
> 最后更新：第 57 轮（2026-12-14）。

## 1. 现状一句话

**数据面已就绪，语义面缺一份真实轨迹。** 所有能提前做的准备（帧编解码、结构体视图、IPC 接线、
扫描工具、取流脚本、反编译参考）都已完成并真机验证；剩下的每一步都需要一次真实的 WM 交互。

## 2. 已确认的事实（附证据位置）

### 2.1 游戏如何联机

- MM3 用 **NitroSDK 5.x 的 WM 无线库**；ARM9 不直接碰 Wi-Fi 硬件。
- ARM9 → ARM7 通过 **IPC FIFO 服务 10** 传递 **WM 命令缓冲区地址**（0x100 字节）；
  ARM7 回传回调缓冲区地址。其余服务（音频/触摸/RTC/存档）照常转发。
- 证据：`docs/联机功能实现方案.md`（原 dswan 方案）+ 39 个 `patches.ignored` 函数里有
  `0x020FA894..0x020FCFFE` 一片 NitroSDK 库区（`docs/WAN_CROSS_PLATFORM_PLAN.md` §23）。

### 2.2 命令帧格式（反编译确认）

`dswan.dll` 的 `wm_bridge_on_cmd`（`docs/WAN_CROSS_PLATFORM_PLAN.md` §26）：

```
word0: bit31..24 = 0x02（FIFO 服务号）
       bit15     = 附加标志
       bit14..0  = api 号
       bit22..16 = 状态/序号
word1..4: p0..p3
```

一帧固定 5 个 word。C# 实现：`runtime/NTRModern/Wireless/Mm3WirelessProtocol.cs`（自检通过）。

### 2.3 `WMStatus` 偏移（NitroSDK 5.x）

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

C# 实现：`runtime/NTRModern/Wireless/WmStatusView.cs`（自检通过）。

### 2.4 无线单例与 MAC

- 单例对象**从 `0x0227AE74` 开始**；`FUN_020DDBD4` 是它的构造函数
  （`build/recompiled/ARM9/funcs_123.cs:1300`）：先 `FUN_020D5D20(this)` 构造，
  再把 **vtable `0x020D5C6D`** 写进第一格，最后 `FUN_0201AA80(this, vtable, 0x0227AE68)`。
- **MAC 缓存在 `0x0227AF30`**（= 单例 +0xBC），真机读出 `00 09 BF 4C …`，与固件 MAC 同前缀。
- 玩家编号判定：2 人玩家表广播 `0x64 0x00 / 0x64 0x01 / 0x37 0x37` 阶段，
  客机比对槽位 MAC 与本机缓存决定 `player_num`。

### 2.5 子系统是惰性初始化的（三层证据）

| 层面 | 现象 |
| --- | --- |
| 命令层 | 不进联机菜单时 ARM9 侧 FIFO 没有任何 WM 命令 |
| 结构体层 | 全主存扫不到合理 `WMStatus`（命中全是常量表巧合） |
| 单例层 | `[0x0227AE74]` 仍是旧值、vtable 未写入 → 构造函数未运行 |

即：**玩家不进联机菜单，整个无线子系统不存在。**

### 2.6 传输层（已完成，可复用）

纯 C# 跨平台实现，与游戏无关：`runtime/NTRModern/Wireless/UdpWirelessLink.cs`。

- 房间码握手、序号 + 累积确认 + 120ms 重传 + 乱序缓冲、事件驱动发送；
- 局域网 RTT 6ms、抖动 0.1ms；**25%/40%/60%/80% 丢包下 0 丢包 0 乱序**；
- 断线自动重连（5s 看门狗）、6/15 分钟压测内存不增；
- 上层已有：聊天、共享存档、房号复制/粘贴、HUD。

## 3. 待确认项（缺数据，不能猜）

| # | 待确认 | 怎么确认 |
| --- | --- | --- |
| 1 | **api 号 → 语义**表（哪些 api 对应 Init/Scan/Connect/SendMP…） | 抓一份 `WM_CMD api=0x..` 序列 |
| 2 | `state` 的六个值（IDLE/SCAN/PARENT/CHILD/MP_PARENT/MP_CHILD）各是几 | 同上，配合状态变化观察 |
| 3 | `WMStatus` 基址（哪个 api 的哪个参数指向它） | 同上，看参数是否为 0x02xxxxxx 指针 |
| 4 | MP 端口线格式（`wm_reliable` / `wm_datasharing` 的帧头） | `MP_TX/MP_RX` 日志（含 seq/port/para/len/首 8 字节） |
| 5 | 握手时序（谁先发、等什么回应、超时多久） | 完整命令序列 + 时间戳 |
| 6 | `children` 表结构与 2 人玩家表的对应关系 | 同上 + 0x64/0x37 广播时的命令 |

## 4. 解锁方式（唯一的一步）

**让游戏进一次联机菜单**，二选一：

### 4.1 桌面版（信息量最大：带 api 号 + 4 个参数 + MP 收发帧）

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\capture-wan.ps1 -Seconds 240 -AsHost
# 然后在游戏里进「通信/联机」菜单，创建/搜索房间，停 15~30 秒
```

脚本结束会打印 `trace:` 路径与 `WM api:` 直方图。

### 4.2 安卓端（更接近最终目标环境）

```powershell
adb shell am broadcast -a io.github.mm3recomp.diag --ez wanwm true    # 装 WM 解码器
adb shell am broadcast -a io.github.mm3recomp.diag --ez wanfifotap true  # 同时录 FIFO
# 然后进联机菜单；结束后 --ez wanfifotap true 停止，--ez exportlogs true 导出
adb logcat | Select-String 'wm: (up|down) api='
```

解码器已把每个完整命令打成 `wm: up api=0x.. p0=.. p3=.. st=..`（真机已验证逐位正确）。

## 5. 拿到数据后的实现顺序

1. **填语义表**：把 api 号映射成操作（Init / SetParentParam / StartScan / Connect / SendMP / …）；
2. **实现最小状态机**：IDLE → SCAN → PARENT/CHILD → MP_*，用 `WmStatusView` 改主存字段；
3. **MP 端口通道**：按 `MP_TX/MP_RX` 的 seq/port/para 复刻 `wm_reliable` 的重传与 `wm_datasharing` 的帧同步；
4. **MAC 同步**：写固件 `0x36..0x3B`（含 `0x2A` CRC16）、`0x02FFFCF4`、`0x0227AF30`；
5. **接传输层**：`WirelessSession.SendFile`/聊天 已在，MP 数据走同一 `UdpWirelessLink`；
6. **双端验证**：桌面 dswan ↔ 安卓 C# 桥接互通（先各跑各的，再对打）。

## 6. 代码地图

| 文件 | 作用 |
| --- | --- |
| `runtime/NTRModern/Wireless/Mm3WirelessProtocol.cs` | WM 帧编解码 + `IWirelessProtocol` 实现 |
| `runtime/NTRModern/Wireless/WmStatusView.cs` | `WMStatus` 结构体读写 |
| `runtime/NTRModern/Wireless/UdpWirelessLink.cs` | 传输层（可靠有序） |
| `runtime/NTRModern/Wireless/WirelessSession.cs` | 会话/协议插槽/聊天/文件 |
| `runtime/NTRModern/WanHooks.cs` | FIFO 注入、主存、MAC 写入 |
| `src/android/WmStatusScan.cs` | 主存扫描/peek（诊断） |
| `tools/capture-wan.ps1` | 桌面取流 |
| `tools/wanpeer` | 无设备的传输层压测 |
