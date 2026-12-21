# tools/android-wan — PC 侧 dswan 对端 harness 与线上服务器实测

> 结论时间：2026-12-19（Asia/Shanghai）。所有"实测"均来自本目录 `logs\` 下的原始输出；
> 源码结论均标注了文件与行号。本目录之外没有改动任何 `src/`、`android/` 文件。

## 2026-12-20 更新：新服务器入口 + 安卓端可编辑服务器地址 / 房间码输入框

1. **线上入口改为 `https://mm3.ffzsws.top:2053`**（旧 `http://ffzsws.top:8787` 已下线）。默认值同步到
   `src/host/WanMultiplayer.cs`（`DefaultServerUrl` / `LegacyDefaultServerUrl`）、`src/host/Settings.cs`、
   `src/android/AndroidSettings.cs`、`src/ui/src/mm3_ui_api.cpp`、`src/ui/src/wan_window.cpp`（含 4 语言帮助文案）。
   `android.ini` / PC `settings.ini` 里仍存着旧默认值 `http://ffzsws.top:8787` 时，读取会自动迁移到新地址；用户自己改过的其它地址保持不动。
2. **HTTPS 支持**：`dswan_http.c` 的 Android BSD 分支（bionic）只有明文 socket 实现，不支持 TLS，对 `https://` 会直接返回失败。
   新增第 17 个导出 `dswan_mm3_set_http_callback` + `dswan_mm3_http_request(...)` 回调：原生库遇到 `https://` 时把
   method/url/body 交给宿主，由 `WanMultiplayer` 的 .NET `HttpClient` 完成请求（`http://` 仍走原生 socket，行为不变）。
   回调由 `dswan_transport.c` 的收发线程/主线程同步调用，C# 侧用 `Task.Run(...).GetAwaiter().GetResult()` 桥接；
   事件回调里再触发 `WanHost/WanJoin` 时，因为信令在 `ThreadPool` 线程上跑，也不会与 UI 线程互相等待。
3. **安卓端「服务器地址」可编辑**：`wan_window.cpp` 在 `__ANDROID__` 下把该行改成可点击项，点击 emit `MM3_ACT_WAN_EDIT_SERVER (36)`；
   `AndroidUi.OnAction` → `AndroidHost.ShowWanServerDialog()` 弹原生 `AlertDialog + EditText`（预填当前地址），
   确定后 `TryNormalizeWanServerUrl` 校验（补 `http://`、仅 http/https、≤100 字符）、写 `android.ini`、Toast 提示，
   并置 dirty 让 `AndroidUi.Update` 重新推给原生面板。PC 端保持原来的行内输入不变。
4. **安卓端新增「输入房间码加入」按钮**：`wan_window.cpp` 在 `__ANDROID__` 下多一个按钮，emit `MM3_ACT_WAN_JOIN_PROMPT (37)`；
   `AndroidHost.ShowWanJoinDialog()` 弹原生输入框（剪贴板里已有合法 6 位码时预填），确定后 `ExtractRoomCode` 校验，
   再 `Task.Run(() => WanJoin(code))` 入房（避免在 UI 线程同步请求信令）。原「粘贴剪贴板房间码加入」保留。
5. 重新打包（2026-12-20）：
   - `dist\android\mm3-android-x86_64-release.apk`（`libdswan.so` 77136 B sha256 `c26e8ebd…`、`libmm3_ui.so` 8746640 B）
   - `dist\android\mm3-android-arm64-v8a-release.apk`（`libdswan.so` 71592 B sha256 `d0012f47…`、`libmm3_ui.so` 8656008 B）
   - 构建：`android\build-android.ps1 -Abi <abi> -SkipRecompile -EmbedRom -EmbedFirmware -KeepEmbedded -Configuration Release -Clean`
     （先 `android\dswan\build-dswan.ps1 -Abi <abi> -Clean` 重编 `libdswan.so`；改过 `wan_window.cpp` 必须带 `-Clean` 才会重编 `libmm3_ui.so`）。

> 注：以下 §0–§10 为 2026-12-19 首次实测记录（当时线上入口为 `http://ffzsws.top:8787`，已下线），
> 其中的旧地址仅作历史对照；当前入口与用法以上面这段 2026-12-20 更新为准。

## 0. 目录内容

| 路径 | 说明 |
| --- | --- |
| `pc-dswan-peer\Program.cs` / `pc-dswan-peer.csproj` | PC 侧 dswan.dll 对端 harness（C# net10 控制台，P/Invoke 真实 `dswan.dll`） |
| `pc-dswan-peer\bin\Release\net10.0\pc-dswan-peer.exe` | 已构建 harness（可直接运行） |
| `bin\dswan_cli.exe` | **用当前源码重编**的 `dswan_cli.exe`（见 §4，原预编译版已过期） |
| `run-cli-e2e.ps1` | 双 `dswan_cli.exe` 对线上服务器的三种链路场景自动实测 |
| `run-harness-e2e.ps1` | 双 `pc-dswan-peer.exe`（真实 dswan.dll）直连 / 强制中继自动实测 |
| `logs\cli-*`、`logs\cli-e2e-summary.json` | CLI 实测原始输出与汇总 |
| `logs\h2h-*`、`logs\harness-e2e-summary.json` | harness 实测原始输出与汇总 |
| `logs\mix-*` | harness ↔ CLI 仅传输层互通验证（见 §5.5） |

线上服务器：`http://ffzsws.top:8787`，UDP `8788`。`ffzsws.top` 在本机**只有 AAAA 记录**
（`240e:304:298a:3900:3cb9:63a0:4664:2f4`，无 A 记录）——IPv6 必须可用。实测时 `/health` 为
`ok rooms=0 peers=0 relay_packets=564 udp_port=8788`，`/rooms?v=mm3-ntrmodern-1.0` 为 `none`。

---

## 1. HTTP 信令 API 表（源码：`ds-wan-net\server\src\http-signaling.js`）

- 默认端口 8787；所有响应 `text/plain; charset=utf-8`，行尾 `\n`；**写操作全部 POST，参数放 URL query**。
- 房间码 6 位，字符集 `ABCDEFGHJKLMNPQRSTUVWXYZ23456789`（无 0/O/1/I）；Host peer_id 固定 `0`，
  Guest 分配 `1..7`（每房最多 8 人）；30 秒无心跳自动清理；`v` 必须**完全匹配**。
- 下文 `<self>` 指 `ip=<公网IP>&port=<公网UDP端口>&lip=<内网IP|->&lport=<内网端口|0>`。

| 方法 + 路径 | 成功 200 响应（纯文本行） | 主要错误 |
| --- | --- | --- |
| `GET /health` | `ok rooms=<N> peers=<M> relay_packets=<K> udp_port=<P>` | — |
| `POST /create?<self>&v=<ver>[&public=1][&name=<名称>]` | `code <XXXXXX>`<br>`token <host_token>`<br>`peer_id 0`<br>`relay_port <udp_port>` | 400 `error addr`；503 `error full`；429 `error rate_limit`；405 `error method` |
| `POST /join?code=<XXXXXX>&<self>&v=<ver>` | `token <peer_token>`<br>`peer_id <1..7>`<br>`relay_port <udp_port>`<br>`host <pub_ip> <pub_port> <loc_ip_or_-> <loc_port_or_0>` | 404 `error room`；409 `error version` / `error full`；400 `error addr`；429 |
| `POST /heartbeat?code=<XXXXXX>&token=<token>` | Host：每在线 Guest 一行 `peer <id> <ip> <port> <lip|-> <lport|0>`，无则 `none`<br>Guest：`host <ip> <port> <lip|-> <lport|0>` | 404 `error room`；403 `error auth` |
| `POST /leave?code=<XXXXXX>&token=<token>` | `ok`（Host 调用=关闭整间房并清中继映射；Guest 调用=移除该 Guest） | 404 `error room`；403 `error auth` |
| `GET /rooms?v=<ver>` | 每行 `room <code> <peers>/<8> <name>`；无结果 `none`（**公开大厅**，见 §2） | 405 `error method`；429 `error rate_limit` |

要点（`http-signaling.js`）：
- `/create` 的 `public=1` 与 `name` 都是可选扩展（L260-266, L280-285）；不传时房间私有、名称 `"Room"`，响应与旧版完全一致。
- `/rooms` 只返回 `public=1`、未满、Host 存活、且 `v` 完全匹配的房间（L429-452）。**不传 `v` 或版本不符 → `none`**（实测确认）。
- `name` 过滤控制字符、最长 32（L265）；公开列表里的 `<peers>` 是当前人数（含 Host），`<max>` 是 8。

实测的 `/rooms` 公开大厅流程（本任务直接 curl/Invoke-WebRequest，临时房间随后已 `leave`）：
```
POST /create?ip=198.51.100.77&port=45678&lip=-&lport=0&v=lobby-probe-2312&public=1&name=ProbeRoom
  → 200  code 4EFE7R / token cce9... / peer_id 0 / relay_port 8788
GET /rooms?v=lobby-probe-2312   → room 4EFE7R 1/8 ProbeRoom
GET /rooms?v=other-version      → none
GET /rooms                      → none
POST /leave?code=4EFE7R&token=… → ok
GET /rooms?v=lobby-probe-2312   → none
```
即：**部署中的服务器已经实现了公开大厅列表**；但 PC 与 Android 客户端都没有使用它（见 §7.1）。

---

## 2. UDP 协议与打洞 / 中继流程（`ds-wan-net\docs\PROTOCOL.md` §3–§4）

所有 UDP 报文：`"DSWN"`(4) + `type`(1) + `version=1`(1)，网络字节序。

| type | 名称 | 方向 | 结构（偏移） |
| --- | --- | --- | --- |
| `0x01` | ECHO_REQ | Client→Server | 6: nonce(u32 BE)，总长 10 |
| `0x02` | ECHO_RESP | Server→Client | 6: nonce；10: mapped_ipv4(4)；14: mapped_port(u16 BE)，总长 16 |
| `0x10` | RELAY_HELLO | Client→Server | 6: room_code(6 ASCII)；12: peer_id；13: flags(0)；14: token 前 8 字节 ASCII，总长 22 |
| `0x11` | RELAY_ACK | Server→Client | 6: room_code；12: peer_id；13: status(0 ok / 1 room_not_found / 2 auth_failed)，总长 14 |
| `0x12` | RELAY_DATA | Client↔Server | 6: room_code；12: src_peer_id；13: dst_peer_id（`0xFF`=广播除自己外全员）；14: payload（N≤1400，整包≤1414，超长静默丢弃） |
| `0x20` | P2P_PING | Client↔Client 直连 | 6: 8 字节发送时间戳(ms)；14: src_peer_id；15: flags |
| `0x21` | P2P_PONG | Client↔Client 直连 | 回显时间戳 + 本端 peer_id |
| `0x30` | GAME_DATA | Client↔Client 或包在 RELAY_DATA 内 | 6: src_peer_id；7: channel；8..: payload |

客户端流程（`PROTOCOL.md` §4，实测链路表现与之一致）：
1. 启动时向服务器 UDP 端口发 `ECHO_REQ`，拿公网映射 `pub_ip:pub_port`；同时取本机内网 `loc_ip:loc_port`。
2. HTTP `/create` 或 `/join` 交换地址（Host 从 `/heartbeat` 的 `peer ...` 行得知 Guest 地址）。
3. 拿到对端地址后每 250ms 同时向对端 `loc`、`pub` 发 `P2P_PING`，并周期性向服务器发 `RELAY_HELLO` 预注册中继。
4. 选路优先级：收到 `loc` 的 PONG → `LAN_DIRECT`；收到 `pub` 的 PONG → `P2P_DIRECT`；
   >2500ms 无直连 PONG（或直连连续 4000ms 无包）→ `RELAY`；中继模式下仍每 5s 试直连，成功可平滑升级。
5. 业务帧走 `GAME_DATA`：直连时直接发，中继时作为 `RELAY_DATA` 的 payload 由服务器转发（服务器不解析内容）。

实测链路：
- 同机双进程默认 → `P2P_DIRECT`（短暂）→ 升级为 `LAN_DIRECT`，RTT 约 0–32ms（多为 16/31）。
- 双方 `--block-lan` → `P2P_DIRECT`，RTT 15–31ms（公网 hairpin 生效）。
- 双方 `--force-relay` / `--relay` → 稳定 `RELAY`，`get_peer_rtt` 恒 `-1`（中继不测量直连 RTT）。

---

## 3. dswan.dll ABI 与"源码同版"核对

- 使用中的 DLL：`src\host\native\dswan.dll`（183,682 字节，2026-12-12 17:47:12，
  SHA-256 `2F5F401CF55752B83230032B4F0F216851EB555A839C157D9B169B3E2B00E5F3`）。
  `dist\dswan.dll`、`dist\release-v1.0.0\pkg\dswan.dll` 等副本 SHA-256 全部相同。
- 源码在 `C:\Users\WETALWAX\Documents\重装机兵3优化\tool\ds-wan-net\wm\src\`：
  `dswan_dll.c`（17:41:15）、`wm_bridge.c`（17:40:44）等，比 DLL 早约 6 分钟，时间顺序一致。
- `dumpbin /EXPORTS` 得到 **16 个导出**，与 `wm\src\dswan_dll.c` 的 `DSWAN_API` 定义逐项一致：
  `dswan_mm3_create`、`destroy`、`get_mac`、`host_start`、`guest_join`、`on_arm9_fifo`、`update`、
  `get_code`、`get_state`、`get_peer_link`、`get_peer_rtt`、`link_name`、`set_chat_cb`、`set_event_cb`、
  `send_chat`、`last_error`（无 `dswan_dll.h`，声明只在 `dswan_dll.c`）。
- 行为一致：harness 按 `src\host\WanMultiplayer.cs` 的调用顺序（固定 4MB 主存 →
  `dswan_mm3_create(server, udp, version, forceRelay, mainRam, fifoCb, logCb, user)` →
  `set_chat_cb`/`set_event_cb` → `host_start` 或 `guest_join(code)` → 每 ~5ms `update`）驱动真实 DLL，
  对线上服务器建房/加入/聊天/中继全部成功（§5）。DLL 内置双栈解析可直连 IPv6-only 的 `ffzsws.top`
  （`dswan_transport.c` 注释："双栈解析：ffzsws.top 这类只有 AAAA 记录的主机也能连上"）。
- 注：`C:\Games\MM3\MM3-StaticRecomp2\src\host\native\` 下只有 DLL，没有 WM 源码；源码在上面的
  `ds-wan-net` 目录。本任务未重新编译 `dswan.dll`，只做导出表/哈希/行为核对。

---

## 4. 原 `dswan_cli.exe` 过期问题与重编

`ds-wan-net\client\build\dswan_cli.exe`（158,501 字节，2026-12-12 11:11:36，
SHA-256 `EDA8C596…`）**比 `dswan_transport.c`（17:40）旧**，对 `ffzsws.top` 实测直接报
`dswan_create failed`（`cli_host.err.txt` / `cli_guest.err.txt` 为早期失败记录）。
按 `client\Makefile` 用 MinGW gcc 从当前源码重编到本目录（不覆盖原 build）：

```powershell
# 在 C:\Users\WETALWAX\Documents\重装机兵3优化\tool\ds-wan-net\client 下
gcc -std=c11 -Wall -Wextra -O2 -Iinclude src/dswan_http.c src/dswan_signaling.c `
    src/dswan_transport.c tools/dswan_cli.c `
    -o C:\Games\MM3\MM3-StaticRecomp2\tools\android-wan\bin\dswan_cli.exe `
    -lws2_32 -liphlpapi -lwinhttp
```
重编产物：`tools\android-wan\bin\dswan_cli.exe`（165,262 字节，
SHA-256 `F7174852DE26F97ECA49E43554164498589E880405CBBFA09BC915EE376AE566`）。

CLI 用法：
```
dswan_cli.exe --mode host|guest [--server URL] [--udp-port PORT]
              [--code CODE] [--code-file PATH] [--version V]
              [--count N] [--timeout-ms MS] [--force-relay] [--block-lan]
              [--delay-ms MS] [--loss-pct 0-100]
```
- Host：建房 → 写 code 文件 → 收到 `PING:<seq>` 回 `PONG:<seq>`；Guest：轮询 code 文件 → 加入 → 按最小缺失序号重发。
- **CLI 只测 PING/PONG 数据面，不注册聊天/事件回调**，所以 CLI 不能测聊天（聊天用 harness，§5）。
- 一个已记录的"现象"：Host 的 `SUMMARY` 偶尔显示 `link=NONE rtt=-1`——这是 Guest 收齐 PONG 后先销毁、
  `dswan_get_peer_link` 对已清除 peer 返回 NONE 的时序假象；Guest 侧同轮显示 `LAN_DIRECT rtt=31`，
  且 Host 的 `LINK` 行/每 1s TICK 显示过真实链路。不是丢包或链路失败。

### CLI 三场景实测（`logs\cli-e2e-summary.json`，`count=30`，`timeout=15000`，全部 exit=0）

| 场景 | 参数 | Host SUMMARY | Guest SUMMARY | wall |
| --- | --- | --- | --- | --- |
| default | 无 | `sent=30 recv=30 link=NONE rtt=-1`（时序，见上） | `sent=30 recv=30 link=LAN_DIRECT rtt=31` | ~4.5s |
| block-lan | 双方 `--block-lan` | 同上 | `sent=30 recv=30 link=P2P_DIRECT rtt=31` | ~4.3s |
| force-relay | 双方 `--force-relay` | `sent=30 recv=30 link=RELAY rtt=-1` | `sent=30 recv=30 link=RELAY rtt=-1` | ~4.3s |

复现：`powershell -NoProfile -ExecutionPolicy Bypass -File .\run-cli-e2e.ps1`
（注意：PS 5.1 下 `Start-Process -PassThru` 同时重定向 stdout/stderr 时 `ExitCode` 为空，脚本用
临时 `.cmd` 包一层并 `echo %ERRORLEVEL% > exit.txt` 取退出码；`%ERRORLEVEL%` 后必须有空格再 `>`）。

---

## 5. PC 侧 dswan.dll 对端 harness：`pc-dswan-peer`

### 5.1 构建与运行

```powershell
cd C:\Games\MM3\MM3-StaticRecomp2\tools\android-wan
dotnet build -c Release .\pc-dswan-peer\pc-dswan-peer.csproj   # 已验证 0 warning / 0 error
.\pc-dswan-peer\bin\Release\net10.0\pc-dswan-peer.exe --help   # 或看 Program.cs 顶部注释
```
- 默认自动加载 `C:\Games\MM3\MM3-StaticRecomp2\src\host\native\dswan.dll`；`--dll PATH` 可指定。
- 固定分配 4 MiB 主存（`0x400000`），注册 FIFO/log/chat/event 回调，主线程每 ~5ms 调 `dswan_mm3_update`。
- 它**不运行游戏**：只驱动 dswan 的传输 + wm_bridge 聊天/事件层，不实现 MM3 游戏内 WM 握手。

### 5.2 选项（摘要）

```
pc-dswan-peer --host [--seconds 60] [--chat "hi"] [--relay] [--code-file PATH]
pc-dswan-peer --join CODE [--seconds 30] [--chat "hi"] [--relay]
pc-dswan-peer --join --code-file PATH ...      # 等 host 写 code 文件
```
| 选项 | 默认 | 说明 |
| --- | --- | --- |
| `--server URL` | `http://ffzsws.top:8787` | 信令服务器 |
| `--udp PORT` | `8788` | 服务器 UDP 端口 |
| `--version V` | `mm3-ntrmodern-1.0` | 必须与对端一致（`WanMultiplayer.cs:41` 常量） |
| `--relay` | 关 | `force_relay=1`，强制中继 |
| `--name NICK` | `PC-Harness` | 聊天 sender 名 |
| `--chat TEXT` | `hello from PC-<role>` | 链路建立后发送的聊天文本 |
| `--chat-interval-ms N` | 2000 | 聊天发送间隔（实测脚本用 600） |
| `--chat-delay-ms N` | 500 | 链路 up 后首条聊天延迟 |
| `--chat-count N` | 0 | 最多发 N 条（0=无限） |
| `--no-chat` / `--echo-chat` | — | 不发聊天 / 收到后回 `ECHO:<text>` |
| `--no-chat-seq` | 关 | 不追加 ` #<n>` 序号 |
| `--seconds N` | 25 | READY 后运行时长 |
| `--code-file PATH` | — | host 写 / guest 读 6 位房码（供脚本串联） |
| `--code-wait-ms N` | 15000 | guest 等 code 文件最长时间 |
| `--require-peer` | 关 | 没达到 ≥PROBING/直连/RELAY 则 exit 3 |
| `--require-chat-recv N` | 关 | 收到聊天不足 N 条则 exit 3 |
| `--summary-ms N` / `--no-summary` | 1000 | TICK 周期 / 关闭周期 TICK |

输出（每行带 `[ 123ms]` 前缀，UTF-8）：
```
CREATE OK dll=... sha256=...
MAC 00:09:BF:...
READY role=host|guest code=XXXXXX elapsed_ms=...
STATE NEW -> READY
LINK peer=1 link=LAN_DIRECT rtt_ms=16 (up)        # 链路变化时打印
LINK_UP peer=1 link=... rtt_ms=...
CHAT_RECV peer=1 name="PC-Harness" text="..." n=1
SEND_CHAT seq=1 rc=1 text="..."                    # rc=1 成功；-1 失败（无链路）
EVENT type=2 name=GuestLeft peer=1 n=1
TICK t_ms=... state=READY code=... link[1]=LAN_DIRECT/16ms chats_sent=... chats_recv=... events=... fifo=0
SUMMARY role=host state=READY ready=1 code=... ever_peer=1 links_seen=P2P_DIRECT,LAN_DIRECT last_link=... last_rtt_ms=... chats_sent=... chats_recv=... events=... fifo=0
```
退出码：0 正常；1 用法/创建/启动/code 文件失败；2 链路/状态 ERROR；3 未满足 `--require-*`；130 中断。

### 5.3 一键实测（`run-harness-e2e.ps1`）

```powershell
cd C:\Games\MM3\MM3-StaticRecomp2\tools\android-wan
powershell -NoProfile -ExecutionPolicy Bypass -File .\run-harness-e2e.ps1
# 输出 logs\h2h-*、logs\h2h-relay-*、logs\harness-e2e-summary.json；两场景 exit 0 时脚本 exit 0
```
脚本行为：host `--seconds 10 --chat "hello from PC harness host" --chat-interval-ms 600 --echo-chat`；
guest 0.5s 后 `--join --code-file ... --seconds 7 --chat "hello from PC harness guest" --chat-interval-ms 600`；
双方 `--require-peer --require-chat-recv 1`。`relay` 场景双方加 `--relay`。

### 5.4 实测结果（2026-12-19 23:15，`logs\harness-e2e-summary.json`）

| 场景 | 房码 | Host | Guest |
| --- | --- | --- | --- |
| default | `HZTKVQ` | `links_seen=P2P_DIRECT,LAN_DIRECT`，`chats_sent=15 chats_recv=11 events=2`；P2P→LAN，RTT 0–31ms | `links_seen=LAN_DIRECT last_rtt_ms=16`，`chats_sent=11 chats_recv=22 events=0` |
| relay | `TL5FVY` | `links_seen=RELAY last_rtt_ms=-1`，`chats_sent=14 chats_recv=11 events=2` | `links_seen=RELAY last_rtt_ms=-1`，`chats_sent=11 chats_recv=21 events=0` |

- default：Host 收到 Guest 的 11 条聊天并各回 1 条 `ECHO:`；Guest 收到 Host 的 11 条 + 自己 11 条的 ECHO = 22 条。中文 UTF-8 聊天此前一轮同样通过。
- relay：链路稳定 `RELAY`；Host/Guest 双向聊天全部送达（Host 收 11 条，Guest 收 11 条 Host + 10 条 ECHO = 21）。
- `chats_sent` 是**尝试次数**：Guest 在 7.1s 退出后，Host 还会继续尝试发送直到 10.1s（`rc=-1`），所以 Host 的
  `chats_sent` 大于实际成功条数（实际成功 11 条）。`chats_recv` 为真实收到的条数。
- Guest 退出时 Host 收到 `EVENT type=2 name=GuestLeft peer=1` **两次**（重复事件，值得后续留意）；Host 退出时 Guest 未打印 HostLeft（因 Host 后退出）。
- Host 无 `GuestJoined` 事件；事件 0/2 只来自 `GuestLeft`。

### 5.5 harness ↔ CLI 仅传输层互通（`logs\mix-*`）

| 组合 | 结果 |
| --- | --- |
| harness Host + CLI Guest | harness 看到 `P2P_DIRECT rtt=0 → LAN_DIRECT rtt=16`；CLI Guest 报 `guest timeout recv=0/5 link=LAN_DIRECT`；CLI 退出后 harness 见 LINK NONE |
| CLI Host + harness Guest | harness Guest 看到 `LAN_DIRECT rtt=32→16`，拿到房码 `W7U5CC`；CLI Host 报 `host timeout recv=0/5` |

结论：两者**信令 + 打洞/直连传输层互通**；但 dswan.dll 只导出 `wm_bridge` 路径，没有 raw data 回调，
CLI 的 PING/PONG 是应用层包，harness 不模拟游戏主存协议，所以 `recv=0`。wm 聊天 CLI 也不解析。
**做 Android↔PC 的传输/聊天 E2E 用 harness 对 Android 的 `libdswan` 同层实现；不要拿 dswan_cli 当聊天对端。**

---

## 6. PC ↔ Android 联调

### 6.1 传输层 / 聊天 E2E（harness 当 PC 对端）

1. PC 先开房并等待（或让 Android 开房、PC 加入）：
   ```powershell
   cd C:\Games\MM3\MM3-StaticRecomp2\tools\android-wan
   .\pc-dswan-peer\bin\Release\net10.0\pc-dswan-peer.exe --host --seconds 90 `
       --chat "hello from PC harness" --chat-interval-ms 1000 --echo-chat --require-peer
   ```
   从输出取 `READY role=host code=XXXXXX`。
2. Android 用**同一服务器 `http://ffzsws.top:8787`、UDP `8788`、协议版本 `mm3-ntrmodern-1.0`** 加入该 6 位码
   （Android 入口以 lead 的实现为准）；Android 若开房，则 PC 用 `--join CODE` 或 `--join --code-file PATH`。
3. 观察 PC 输出：`LINK ... link=LAN_DIRECT|P2P_DIRECT|RELAY rtt_ms=...`、`CHAT_RECV peer=... name="..." text="..."`；
   Android 应收到 PC 的 `hello from PC harness #N` 并看到 `ECHO:` 回包。PC 会持续发到 `--seconds` 结束。
4. 若要强制中继，双方都加 `--relay`（Android 侧选强制中继/Force Relay）。RELAY 下 `rtt_ms=-1` 是正常。
5. 若 Android 是房主、PC 是客机，PC 用 `--join CODE`（或 `--join --code-file PATH`，等 host 写码）。

注意：`pc-dswan-peer --host` 不会 ACK 游戏内 `CTRL_JOIN_REQ`（`wm_bridge.c:579` 要求 `wm->state` 为
`WM_ST_PARENT`/`WM_ST_MP_PARENT`，只有真实游戏进原生联机菜单才进入该状态；`wm_on_join_req` 第 625 行同样有门禁）。
所以 **harness 只用于传输/聊天层验证**；真游戏配对必须用 PC 版 `mm3.exe` 对 Android。

### 6.2 真游戏 PC ↔ Android 联调（来自源码/产物，本任务未实际启动游戏）

PC 可执行：`C:\Games\MM3\MM3-StaticRecomp2\dist\mm3.exe`（162,304 字节，2026-12-19 16:47；
与 `src\host\bin\Release\net10.0\win-x64\mm3.exe` 同时间）。数据目录 `dist\data\`：
`mm3.nds`（66,713,600 字节）、`saves\mm3.sav`（65,536 字节）、`settings.ini`、`cheats\`。
`_dataFolder = Path.Combine(AppContext.BaseDirectory, "data")`（`Program.cs:532`），所以**从 dist 目录启动**或给绝对路径。

Host（先开，拿到房码后给客机）：
```powershell
cd C:\Games\MM3\MM3-StaticRecomp2
.\dist\mm3.exe --rom .\dist\data\mm3.nds --window --autostart `
    --wan-host --wan-server http://ffzsws.top:8787 --wan-udp-port 8788 2> .\wan-host.log
```
Guest（房码换成 Host 显示的 6 位）：
```powershell
cd C:\Games\MM3\MM3-StaticRecomp2
.\dist\mm3.exe --rom .\dist\data\mm3.nds --window --autostart `
    --wan-join XXXXXX --wan-server http://ffzsws.top:8787 --wan-udp-port 8788 2> .\wan-guest.log
```
可选 `--wan-force-relay`（仅本次运行生效，不写 settings）；强制中继时两端都加。

启动/联调注意事项（均来自 `src\host\Program.cs`）：
- **WAN 在 `StartEmulation()` 成功之后才启动**（L944-947，`s_wanStartAttempted` 只执行一次）。
  `--autostart` 会让启动器跳过（临时把 native `SkipLauncher=1`，L673-690）并立即 `StartEmulation()`；
  否则游戏停在启动器，需要用户在 UI 里点开始后 WAN 才会建房/加入。
- `--seconds N` 且不带 `--window` 会 `headless=true`（L523）——没有窗口，不能操作游戏内联机菜单，只适合自动启动/日志验证；
  要实际玩/操作原生菜单**不要传 `--seconds`**，或同时传 `--window`。
- 成功日志（stderr）：Host `[WAN] 房间已开启,房间码: XXXXXX (server=..., udp=8788, relay=0) ...`；
  Guest `[WAN] 已加入房间: XXXXXX (...)`；失败只打 `[WAN] 启动失败: ...` + 游戏内 Toast，不退出单机。
  脚本里等待/解析 `wan-host.log` 的 `房间码: ([A-Z0-9]{6})` 即可自动化拿码。
- 拿到房码/入房成功只是传输层就绪。**之后必须在游戏里进入 MM3 原生「通信联机」菜单**：
  Host 选「主机」等待，Guest 选「搜索主机」完成配对（`src\ui\src\wan_window.cpp:327-355` 的 UI 文案明确要求）。
  联机期间金手指会被强制停用（`Program.cs:1290-1295`），断开后恢复。
- 版本：`mm3-ntrmodern-1.0` 必须与 Android 一致（`WanMultiplayer.cs:41`），否则 `/join` 返回 409 `error version`。
- 网络：`ffzsws.top` 当前只有 AAAA；PC 与 Android 两端都要有 IPv6 出口（或换有 A 记录的服务器地址）。
  若跨网/对称 NAT 直连失败会自动切 RELAY；也可直接 `--wan-force-relay` 求稳。
- 存档/进度：`--slot-load N` / `--slot-save N`（L459-468）是存档槽；`--state-load N`/`--state-save N`（L488-496, L534-556）
  与 `--load-state PATH`（L469-487）是即时存档。要走到"通信联机"菜单需要相应游戏进度；
  建议先在 PC 手动走到该菜单后用 `--state-save`/`--load-state` 固化（同版本/同设置），或准备已到该进度的 `.sav`。
  `--autostart` 的 Toast 说明它"已加载所选 .sav 存档并启动游戏"（L961-967）。
- 双开 PC 注意：`data/` 相对 exe 目录；两份实例共用同一 `dist\data` 会争用 `settings.ini`/`saves\mm3.sav`，
  要双 PC 测试请复制两份 `dist` 目录分别运行。PC↔Android 只需一个 PC 实例，不涉及。
- 窗口/自动化：`--window` 强制窗口。仓库 `tools\` 下没有现成的 PC 输入自动化工具（仅 `tools\desmume\auto_bisect.py`）；
  可用 CUA / Windows SendInput / AutoHotkey 对窗口发键鼠；更稳的做法是即时存档定位到联机菜单。
  不要用无窗口的 headless 模式期待点菜单。本任务未启动 PC 游戏本体，避免与 lead 的 `mm3test` 模拟器争资源。
- 另：`TryStartWan` 只在 `Game.Start` 成功后调一次；游戏内重启/回启动器不会自动重开 WAN，需要重新 `--wan-host/--wan-join` 或 UI 手动操作。

---

## 7. "服务器对战 / 公开大厅"核查与评估

### 7.1 现状（源码 + 实测）

1. **服务器**：只有「房间信令 + UDP 反射/中继」，**没有任何对战逻辑/匹配/权威状态**。`/rooms` 公开大厅列表
   （`public=1` 房间）已在部署服务器上工作（§2 实测）。中继只透明转发 `RELAY_DATA` 的 payload。
2. **PC UI**：`src\ui\src\wan_window.cpp` / `.hpp` **没有公开房间列表/大厅 UI**，也没有任何 `lobby/room list/rooms`
   相关代码（全 `src` 搜索 0 命中）。窗口只有：会话状态/6 位房码/链路/RTT、昵称、服务器地址、UDP 端口、
   快捷预设服务器、自动/强制中继、聊天输入、`创建房间 (做房主)`、`粘贴剪贴板房间码加入`、`复制当前房间码`、`离开房间`
   （`wan_window.cpp:189-360`）。`wan_window.hpp` 注释："纯 UI 视图 + 动作派发，网络实现完全由宿主(C#)负责；
   所有连接状态均通过 Mm3DebugTelemetry 的 wan_* 字段回读"。
3. **PC 传输**：`dswan_signaling.c` 的 create URL 只拼 `ip/port/lip/lport/v`（L139-142），**从不带 `public=1`/`name`**；
   `dswan_mm3_create` ABI 也没有 public/name 参数（`dswan_dll.c:93`）。Android 的 `android\dswan\client\src\dswan_signaling.c`
   同样没有（L139-142, L199）。全量 grep `public=|&name=|/rooms` 在 PC 与 Android 客户端源码中 0 命中。
   → **目前所有客户端建的都是私有房，`/rooms` 永远是 `none`；公开大厅形同未启用。**
4. **现有玩法**：房间码建房/加入（可聊天）→ 进游戏原生「通信联机」菜单配对。所谓"加入服务器对战"当前实际含义
   只是"用 6 位码通过服务器信令建立 P2P/中继通道，然后由游戏主机侧（房主）跑原生联机协议"；**没有"点列表加入陌生人对战"的入口**。
5. **文档口径不一致（需 lead 注意）**：`docs\后续计划\广域网联机设计与当前进度.md`（更新 12-12/13）称 wm_bridge
   真机联调阶段 1–5 已解决、阶段 6 对战数据交换进行中；而 `docs\WAN_STATUS.md`（12-14，第 68 轮）与 `docs\INDEX.md`
   更正后的总结称原桌面 dswan 联机"实际上是模拟器自建的对等功能（房号+聊天+对等 word 通道）"，游戏内 PVP 未打通，
   `docs\WM_BRIDGE_GUIDE.md` 称"数据面已就绪，语义面缺一份真实轨迹"。因此"服务器对战"能力评估应以实际真机联调结果为准；
   在游戏内配对未稳定前，做公开大厅 UI 的收益有限。

### 7.2 加公开大厅的代价与方案

- **服务器：0 改动**（`public=1`、`name`、`GET /rooms?v=` 已上线可用）。仅需注意 `/rooms` 有 rate limit（429）。
- **客户端传输（必需）**：要让房间出现在 `/rooms`，`/create` 必须带 `public=1&name=...`。
  - PC：改 `ds-wan-net\wm\src\` 下 `dswan_signaling.c` / `dswan_transport.c` / `dswan_dll.c`（给 create 加参数或
    从环境变量/新 API 取），重编 `dswan.dll`。ABI 扩展需同步 `src\host\WanMultiplayer.cs` 的 P/Invoke。
  - Android：改 `android\dswan\client\src\` 的同一套 C 传输并重编 `android\dswan\build\*\libdswan.so`（现有 arm64-v8a/x86_64 产物）。
- **UI（做完整"大厅列表"才有）**：
  - 桌面 UI 是 `src\ui\src\wan_window.cpp` 编进 `mm3_ui.dll`；Android 的原生 UI 通过
    `android\native\CMakeLists.txt` 直接编译同一个 `src\ui`（`libmm3_ui.so`，已有 `android\native\build-arm64\out\libmm3_ui.so`）。
    所以改 `wan_window.cpp` 需要**同时重编 PC `mm3_ui.dll` 与 Android `libmm3_ui.so`**（按 AGENTS.md 的 MSVC/Ninja 注意事项）。
  - 还需要新增：大厅行数据模型/刷新按钮、`MM3_ACT_WAN_*` 动作（如刷新列表、点行加入）、宿主 C# 侧用 HTTP GET `/rooms?v=...`
    轮询并回填 telemetry、点击行复用现有 `wan_join(code)` 路径；Android 还要过 JNI/telemetry 桥。
- **分级方案**：
  1. **最小可用（不改 UI，约半天内）**：传输层给 create 加 `public=1&name=昵称/房名` 并重编两端 lib；用
     `curl /rooms?v=mm3-ntrmodern-1.0`（或本目录 harness/脚本）查看列表，再手动把 6 位码填进现有"加入"。
     能验证"公开房可发现"，但游戏内仍无列表。
  2. **完整游戏内大厅（中等偏大，跨 PC+Android）**：上述 + `wan_window.cpp` 大厅列表/刷新/点击加入 + 宿主 C# 轮询与动作 +
     重编 `mm3_ui.dll` 与 `libmm3_ui.so` + 双端真机回归。建议等游戏内 WM 配对稳定后再做。
  3. 保持现状：只把服务器 `/rooms` 当运维/调试接口，不改客户端。
- **结论**：服务器端"公开大厅"已具备；客户端没有用起来，且"公开大厅 ≠ 服务器对战"——服务器仍只是信令/中继，
  真正的对战是房主游戏实例主持的原生联机。要"加入服务器对战/公开列表"必须改客户端（传输参数 + C++ UI + 双端重编）；
  当前不建议优先做，先把真游戏 PC↔Android 配对打通，再用方案 1 低成本验证公开房发现。

---

## 8. 复现命令速查

```powershell
# 线上状态
curl.exe -sS http://ffzsws.top:8787/health
curl.exe -sS "http://ffzsws.top:8787/rooms?v=mm3-ntrmodern-1.0"

# CLI 三场景（默认 default, block-lan, force-relay）
cd C:\Games\MM3\MM3-StaticRecomp2\tools\android-wan
powershell -NoProfile -ExecutionPolicy Bypass -File .\run-cli-e2e.ps1

# harness 两场景（default, relay）
powershell -NoProfile -ExecutionPolicy Bypass -File .\run-harness-e2e.ps1

# harness 手动双端示例
$exe = '.\pc-dswan-peer\bin\Release\net10.0\pc-dswan-peer.exe'
Start-Process $exe -ArgumentList '--host','--seconds','30','--code-file','.\logs\demo.code.txt','--echo-chat'
Start-Sleep -Seconds 2
Start-Process $exe -ArgumentList '--join','--code-file','.\logs\demo.code.txt','--seconds','15','--chat','hi from guest'
# 强制中继：两边都加 --relay；--chat "中文聊天" 亦可（UTF-8）
```

## 9. Android 实机（模拟器）端到端验证记录（2026-12-20）

环境：AVD `mm3test`（Android 14 / API 34，x86_64，`-gpu host`），APK `dist\android\mm3-android-x86_64-release.apk`（含 `libdswan.so` 与含 `wan_window.cpp` 修复的 `libmm3_ui.so`）。线上服务器 `http://ffzsws.top:8787` / UDP 8788 / 协议 `mm3-ntrmodern-1.0`。

### 9.1 进入联机窗口（游戏运行中）

`Back`(keyevent 4) → 侧抽屉「打开游戏内菜单」→ 顶部菜单条「联机」→「广域网联机」窗口（联机状态 / 玩家昵称 / 服务器 / UDP 端口 / 传输模式 / 创建房间 / 粘贴剪贴板房间码加入 / 复制当前房间码 / 断开离开 / 聊天）。

### 9.2 「粘贴剪贴板房间码加入」在 Android 上的修复

原 `src/ui/src/wan_window.cpp` 的 `do_join_from_clipboard()` 依赖 `SDL_GetClipboardText()`，而 Android 的 SDL 兼容层无剪贴板（返回 null），按钮永远只弹「剪贴板为空」。修复：`#ifdef __ANDROID__` 时，当房间码无效就发出 `MM3_ACT_WAN_JOIN`（path 为空、保留 force-relay 参数），由 `AndroidHost.WanJoin("")` 兜底读取 Android 剪贴板（`ReadClipboard()`）并校验；PC 路径保持原提示不变。Android 侧另有「复制当前房间码」写入剪贴板。

模拟器无 `cmd clipboard`，用 `tools\android-wan\cliphelper\ClipSet.java` 注入剪贴板：

```powershell
adb -s emulator-5554 push tools\android-wan\cliphelper\ClipSet.dex /data/local/tmp/clipset.dex
adb -s emulator-5554 shell "CLASSPATH=/data/local/tmp/clipset.dex app_process /system/bin ClipSet 7NLLNE"
# 输出: ClipSet: clipboard <- [7NLLNE]
adb -s emulator-5554 shell input tap 745 802   # 「粘贴剪贴板房间码加入」
```

### 9.3 实测结果（PC 对端 = `pc-dswan-peer` harness）

| 场景 | 结果 |
|---|---|
| Android 房主 `EQQL2A` + PC harness 客机 | `state=READY link=P2P_DIRECT rtt 15–46ms`；PC 发 25 条聊天，Android 全部收到（`wan: chat received ...`） |
| Android 房主 `4XAMCN`，PC 客机快速聊天（1.5s/条 × 23） | 23 条全收到，Android 进程全程存活（35s） |
| Android 客机 `7NLLNE`（**UI 剪贴板加入**）+ PC harness 房主（3s/条聊天） | 入房成功；收到 PC 聊天；Android 经 `--es wanchat` 发聊天，PC `CHAT_RECV` 并回 `ECHO` → 双向聊天 OK。**但入房 18.5s 后 App 发生一次 SIGSEGV（见 9.4）** |
| Android 客机 `UP7CKS`（同一 UI 剪贴板加入路径）+ PC harness 房主（2s/条 × 30） | 入房成功，`LAN_DIRECT (21ms)`，30 条聊天全部收到，70s 全程存活，崩溃未复现（截图 `logs\repro-01-joined.png`：窗口显示「客机 [UP7CKS] · LAN_DIRECT (21ms)」、聊天气泡、状态栏「联机：直连 21 质量极佳」） |

复现命令（harness 房主 + Android UI 客机）：

```powershell
cd C:\Games\MM3\MM3-StaticRecomp2\tools\android-wan
$exe = '.\pc-dswan-peer\bin\Release\net10.0\pc-dswan-peer.exe'
Start-Process $exe -ArgumentList @('--host','--seconds','70','--chat','hello-repro','--chat-interval-ms','2000','--echo-chat','--code-file',(Join-Path (Get-Location) 'logs\repro-host.code.txt'),'--name','PC-Host2') -RedirectStandardOutput 'logs\repro-host.log' -RedirectStandardError 'logs\repro-host.err' -WindowStyle Hidden
# 注意：-ArgumentList 不做引号转义，聊天文本不要带空格，或用自己拼的带引号字符串
# 等 logs\repro-host.code.txt 出现 → ClipSet 该 6 位码 → 点 WAN 窗口的「粘贴剪贴板房间码加入」
```

adb 诊断广播（运行中进程）：`am broadcast -a io.github.mm3recomp.diag --es wanjoin CODE` / `--es wanchat TEXT` / `--ez wanstop true` / `--ez wanhost true` / `--ez wanjoinclip true`；日志 tag `mm3`（`wan:` / `[WAN]`）。

### 9.4 已知问题：RmlUi 偶发崩溃（首次 guest 会话出现 1 次，未复现）

- 现象：16:13:17（入房 18.5s、第 6 条聊天气泡出现约 2.8s 后）SIGSEGV，fault addr 0x0；tombstone `/data/tombstones/tombstone_00`（该 AVD 至今唯一一份）。
- 栈：`Rml::ElementStyle::UpdateDefinition()+778` ← `Element::UpdateProperties` ← `Element::Update`×3 ← `Rml::Context::Update()` ← `ui::host::vk_draw` ← `mm3_ui_vk_draw`；崩溃指令 `movq (%rbx),%rax`（rbx=0），位于 `ElementStyle::UpdateDefinition()` 遍历 `definition->GetProperties().GetCustomProperties()` 处（`C:\Games\MM3\work\rmlui_ref\Source\Core\ElementStyle.cpp:449` 附近），表现为 `definition`（`SharedPtr<const ElementDefinition>`）失效/损坏。
- 背景：当时 WAN 窗口开着、每 3s 一条聊天气泡（`handle_chat_toast` 超过 3 条会移除最旧气泡）、加入成功 toast、状态栏遥测更新同时发生；崩溃后重启 App 以房主/客机多次重试（含 23 条/35s、30 条/70s）均未复现。**尚未定论是 RmlUi 旧有竞态还是本功能引入**；后续如再现，建议抓 `tombstone_*` 并在 `overlay.cpp` 的聊天气泡移除/`update_perf_hud` 的 `SetInnerRML` 路径做压力复现（如把 `kMaxChatBubbles` 临时调小）。
- 规避建议（用户侧）：如遇到联机窗口闪退，重新打开 App 后再加入即可，房间与服务器侧状态不受影响（房主/对端会收到 guest-left）。

### 9.5 尚未验证 / 边界

- **游戏内「通信联机」配对（WM FIFO 桥接）未在模拟器里实际走通**：进度只到标题/取名画面，未推进到原生「通信联机」菜单；但 Android 与 PC 共用同一份 `src/host/WanMultiplayer.cs` + `runtime/NTRModern` 的 `Arm9FifoSendInterceptor`/`WanHooks` 接线 + 同一份 `libdswan.so`（= dswan.dll 同源），所以走的是和 PC 相同的代码路径。`pc-dswan-peer` harness 不响应 `CTRL_JOIN_REQ`，不能在 harness 上验证「游戏内配对」。
- **公开房间大厅 / 服务器观战**：服务器仅提供 `/rooms` 简单列表（无大厅 UI、无观战/房间内观战/服务器托管对战）；当前「服务器对战」= 信令服务器撮合 + 房间码 + UDP 打洞 P2P（失败时中继兜底），然后进游戏原生通信联机菜单。增加公开大厅需改 RmlUi C++ UI + 重编 `libmm3_ui.so`（方案见 §7.2）。
- **arm64 真机**：逻辑与 x86_64 完全相同，arm64 APK 用同一源码编译；本次实测在 x86_64 模拟器完成（模拟器无 arm64 硬件加速/太慢）。

### 9.6 最终构建产物（2026-12-20 00:25 重编）

| APK | 大小 | 时间 | SHA-256 前缀 | 内含原生库（sha256 前 16 位） |
|---|---|---|---|---|
| `dist\android\mm3-android-arm64-v8a-release.apk` | 86,523,312 B | 12-20 00:25:26 | `699842F3F265D330` | arm64: libmm3_ui.so `0A01DD5072FDC346`（8,653,464B，含剪贴板修复）、libdswan.so `C1FEFF8DAA6B02F5`（71,208B）；APK 同时带 x86_64 库 |
| `dist\android\mm3-android-x86_64-release.apk` | 86,515,054 B | 12-20 00:10:27 | `D73F1659D7460511` | x86_64: libmm3_ui.so `EFF110F69372F459`（8,743,936B，含剪贴板修复）、libdswan.so `909776940E5F0B40`（76,752B）；模拟器实测用此包 |

两包均内嵌 ROM/固件/存档（`-EmbedRom -EmbedFirmware -EmbedSave -KeepEmbedded`，本地测试用，含版权数据请勿分发）。arm64 包未在真机实测（模拟器为 x86_64）。
