# android/dswan — ds-wan-net 的 Android 原生移植（`libdswan.so`）

本目录把 PC 端 `dswan.dll` 使用的同一份 ds-wan-net C 源码（`client/` + `wm/`）交叉编译成 Android
原生库 `libdswan.so`，供 MM3 重编译项目 Android 联机移植直接 `dlopen`/链接。导出 ABI 与 PC 端
`dswan.dll` 完全一致（16 个 `dswan_mm3_*` 扁平 C 符号）。

- 上游源码：`C:\Users\WETALWAX\Documents\重装机兵3优化\tool\ds-wan-net\`（`client/`、`wm/`）
- PC 参考构建：`wm/src/dswan_dll.c` 的 flat C ABI（`dswan_mm3_create` 等 16 个函数）
- 构建脚本：[`build-dswan.ps1`](build-dswan.ps1)（NDK clang 交叉编译，无 libcurl 依赖）
- 产物：
  - `build/arm64-v8a/libdswan.so`（真机 / arm64 设备）
  - `build/x86_64/libdswan.so`（x86_64 模拟器）

## 1. 目录结构

```
android/dswan/
  README.md                      本文件
  build-dswan.ps1                构建脚本（arm64-v8a + x86_64，自带导出符号/依赖校验）
  client/include/*.h             vendored ds-wan-net client 头（与上游逐字节一致）
  client/src/dswan_http.c        vendored + Android BSD socket HTTP/1.1 客户端（见 §2）
  client/src/dswan_signaling.c   vendored（与上游一致）
  client/src/dswan_transport.c   vendored + 1 行 `#include <netdb.h>`（见 §2）
  wm/include/*.h, wm/src/*.c     vendored WM 桥（wm_bridge / wm_reliable / wm_datasharing / dswan_dll，均与上游一致）
  build/<abi>/libdswan.so        构建产物
  build/<abi>/build-info.txt     工具链/大小/sha256/导出符号/未定义符号记录
  build/<abi>/symbols.txt        llvm-nm -D --defined-only 的 16 个导出符号
  tests/                         主机端与模拟器端测试（见 §4）
```

## 2. 相对上游的改动（只有 2 个文件，其余 11 个 vendored 文件逐字节相同）

### 2.1 `client/src/dswan_http.c`

上游在非 Windows 平台用 `popen("curl ...")` 调外部 `curl` 命令；Android 没有 `curl(1)`，因此新增
**纯 BSD socket 的 HTTP/1.1 客户端**，编译分支为：

```c
#if defined(_WIN32) && !defined(DSWAN_HTTP_USE_BSD)
    /* 上游 WinHTTP 分支，原样保留 */
#elif defined(__ANDROID__) || defined(DSWAN_HTTP_USE_BSD)
    /* Android 移植：BSD socket HTTP/1.1 客户端（约 760 行） */
#else
    /* 上游 POSIX popen(curl) 分支，原样保留（非 Android POSIX 仍可用） */
#endif
```

- 仅支持 `http://`；`https://` 直接返回 `-1`（并写 `last_error`）。支持 URL 中的 host、`:port`、
  path/query、IPv6 字面量 `[::1]`；`#fragment` 被忽略；CR/LF 注入被拒绝。
- 解析 `getaddrinfo(AF_UNSPEC)` 结果（逐个地址尝试，含 IPv6），非阻塞 `connect` + `select` +
  `SO_ERROR`，带 `timeout_ms` 总期限；`MSG_NOSIGNAL`（Android 上等效于不触发 `SIGPIPE`）。
- 响应：跳过 `1xx`；`HEAD`/`204`/`304` 无 body；支持 `Content-Length`、`Transfer-Encoding: chunked`
  （含扩展与 trailer）、以及 close-delimited；不跟随 `3xx` 重定向；每次请求 `Connection: close`。
- 线程安全：函数内无共享可变状态（只用栈/堆上本次请求的上下文），可被信令线程与游戏主线程并发调用。
- 主机测试开关：定义 `DSWAN_HTTP_USE_BSD` 时，Windows/MinGW 也编进同一份 BSD 实现，用于在主机上做
  真实 HTTP 对照测试（`-DDSWAN_HTTP_USE_BSD`）。
- **bionic 修复**：原重试宏只认 `EAGAIN || EWOULDBLOCK || EINTR`。Windows Winsock 上
  `WSAEINPROGRESS == WSAEWOULDBLOCK`，所以主机端一直没暴露；bionic 上 `EINPROGRESS`(115) 与
  `EWOULDBLOCK` 不同值，非阻塞 `connect` 第一次 `send` 返回 `EINPROGRESS` 被误判为致命错误
  （logcat: `dswan_http: connect failed for host "ffzsws.top" port 8787 (err=115)`）。
  已在重试宏中加入 `EINPROGRESS`（`dswan_http.c` 约 235–240 行），主机与 Android 模拟器均验证通过。

### 2.2 `client/src/dswan_transport.c`

POSIX 分支补 1 行 `#include <netdb.h>`（bionic 不再通过其它头文件间接带入 `getaddrinfo`/`freeaddrinfo`
声明）。该文件其余 POSIX 分支（`pthread`、`select`、`clock_gettime`、`getaddrinfo`、`getifaddrs`、
`inet_pton`、`getsockopt` 等）在 Android API 28+ 上直接可用，未改动。

## 3. 构建

要求：Windows PowerShell 5.1 或 PowerShell 7；Android NDK r27/r28（本机用 `28.2.13676358`，
默认自动在 `ANDROID_NDK_HOME` / `ANDROID_HOME` / `ANDROID_SDK_ROOT` / `%LOCALAPPDATA%\Android\Sdk\ndk`
中找最新的 r27/r28；也可 `-NdkPath` 显式指定）。

```powershell
# 在仓库根或任意目录（注意本机 PATH 里没有 pwsh，用 Windows PowerShell 直接调用脚本即可）
& .\android\dswan\build-dswan.ps1                 # 同时构建 arm64-v8a + x86_64（Release, -O2）
& .\android\dswan\build-dswan.ps1 -Abi x86_64     # 只构建一个 ABI
& .\android\dswan\build-dswan.ps1 -Abi arm64-v8a -Clean
& .\android\dswan\build-dswan.ps1 -NdkPath 'C:\Users\WETALWAX\AppData\Local\Android\Sdk\ndk\28.2.13676358' -ApiLevel 28
```

脚本做的事：对每个 ABI 用 NDK 自带 `clang.exe --target=<abi>-linux-android28` 编译 8 个源文件
（`client/src/dswan_transport.c`、`dswan_signaling.c`、`dswan_http.c`、`wm/src/wm_bridge.c`、
`wm_reliable.c`、`wm_datasharing.c`、`dswan_dll.c`，链接 `-llog -ldl -lm`），
编译参数含 `-O2 -DNDEBUG -fvisibility=hidden -fPIC -shared -Wl,-z,max-page-size=16384 -Wl,-soname,libdswan.so`；
随后用 NDK `llvm-nm -D` 校验 16 个 `dswan_mm3_*` 全部导出、且未定义符号中不含 `popen`/`system`/`curl`
等（仅 libc/liblog/libdl 的 `pthread_*`、`socket`、`connect`、`getaddrinfo`、`getifaddrs`、`select`、
`__android_log_print` 等），并写 `build-info.txt` / `symbols.txt`。

### 3.1 当前定稿产物（2026-12-19 23:13，之后源码未再改动）

| ABI | 路径 | 大小 | sha256 |
|---|---|---|---|
| arm64-v8a | `build/arm64-v8a/libdswan.so` | 71208 B | `c1feff8daa6b02f559e39bc29cd0b0077bf05e2bc19b7bd823446ed53b67dd3a` |
| x86_64 | `build/x86_64/libdswan.so` | 76752 B | `909776940e5f0b405f3658dab2457816b6a29e3b9fdd2023c1b5f5c1c26c8c82` |

- ELF64 shared object，`SONAME=libdswan.so`，`DT_NEEDED` 仅 `liblog.so`、`libdl.so`、`libc.so`；
  `PT_LOAD` 段对齐 `0x4000`（16 KB page，兼容 Android 15+ 16KB page 设备）。
- 导出符号（16 个，`T`）：`dswan_mm3_create`、`dswan_mm3_destroy`、`dswan_mm3_get_mac`、
  `dswan_mm3_host_start`、`dswan_mm3_guest_join`、`dswan_mm3_on_arm9_fifo`、`dswan_mm3_update`、
  `dswan_mm3_get_code`、`dswan_mm3_get_state`、`dswan_mm3_get_peer_link`、`dswan_mm3_get_peer_rtt`、
  `dswan_mm3_link_name`、`dswan_mm3_set_chat_cb`、`dswan_mm3_set_event_cb`、`dswan_mm3_send_chat`、
  `dswan_mm3_last_error`。逐 ABI 明细见 `build/<abi>/symbols.txt` 与 `build-info.txt`。

> 如果重新运行构建脚本，sha256 可能因时间戳/路径嵌入而改变；当前定稿以上表为准。

## 4. 测试

所有测试位于 `tests/`，日志与产物在 `tests/out/`（`*.exe`/`*.android.x86_64` 为可执行文件，日志为 UTF-8）。

| 测试 | 位置 | 说明 |
|---|---|---|
| 本地 HTTP 夹具 | `tests/http_fixture_server.cjs` | 纯 Node 原始 socket 服务器，按请求头 `X-Test-Case` 返回各类响应 |
| HTTP 客户端测试 | `tests/http_test.c` | 覆盖 URL/方法/头部/各 body 模式/超时/大响应/并发；同一份 C 代码编到 MinGW 与 Android |
| HTTP 主机脚本 | `tests/run-host-http-test.ps1` | 启动夹具 + 编译运行 `http_test.exe`（本地 + 远程） |
| ABI 端到端（主机） | `tests/abi_e2e_host.c` | 同进程两个句柄（host+guest）走真实信令服务器建房/加入/链路/RTT/聊天/事件/销毁 |
| ABI 端到端（Android） | 同 `abi_e2e_host.c` | 用 NDK clang 编到 `tests/out/abi_e2e_host.android.x86_64`，`adb push` 到模拟器运行 |
| NAT 对照探针 | `tests/rawload.c` | 不依赖本库的最小阻塞 socket 客户端，用于定位模拟器 10.0.2.2 并发丢字节问题 |

### 4.1 主机（Windows/MinGW gcc，`-DDSWAN_HTTP_USE_BSD`）

- `tests\run-host-http-test.ps1` → `SUMMARY pass=58 fail=0`（本地夹具全项 + `[::1]:18988` IPv6 +
  8 线程×15 并发 + 远程 `http://ffzsws.top:8787` 的 `/health`、`/rooms?v=mm3-ntrmodern-1.0`、
  未知路由 404、`POST /join?code=ZZZZZZ`→404 `error room`、`GET /join`→405 `error method`、
  `POST /heartbeat`→404、`/health`×5 延迟约 31 ms）。日志：`tests/out/http_test.log`。
- `tests\out\abi_e2e_host.exe http://ffzsws.top:8787 mm3-ntrmodern-1.0 8788` →
  `SUMMARY pass=24 fail=0 soft_ok=6 soft_warn=1`。唯一 soft warn 是共享服务器上“销毁后 /health 的
  rooms 回到基线”因其它客户端同时在线的房间而差 1（自己的房号 CRKL92 已从 `/rooms` 消失、旧房号
  `/join` 返回 404 `error room`，故为共享服务器噪声）。日志：`tests/out/abi_e2e_host.log`。
  主要证据：`host_start` rc=0（46 ms，state=2，code=CRKL92）；`guest_join` rc=0（47 ms，state=2）；
  链路 31 ms 内 guest→host=`LAN_DIRECT(2)`、host→guest=`P2P_DIRECT(3)`（peer 1）；RTT 31/31 ms；
  chat 双向送达；`on_arm9_fifo(0x400A)`→1、`0x1F`→0、NULL→0；销毁 guest 后 host 收到
  `WM_EV_GUEST_LEFT(2)`；销毁 host 后 `/rooms` 不再含房号。
- 主机侧限制：MinGW 构建的 `dswan_transport.c` 走 `_WIN32`(Winsock) 分支；POSIX 分支（pthread/select/
  getifaddrs）只在 Android 模拟器上实测。

### 4.2 Android x86_64 模拟器（Android 14 / API 34，bionic；最终 x86_64 `.so`）

```powershell
adb push android\dswan\build\x86_64\libdswan.so /data/local/tmp/dswan-e2e/libdswan.so
adb push android\dswan\tests\out\abi_e2e_host.android.x86_64 /data/local/tmp/dswan-e2e/abi_e2e
adb push android\dswan\tests\out\http_test.android.x86_64 /data/local/tmp/dswan-e2e/http_test
adb shell 'cd /data/local/tmp/dswan-e2e && chmod 755 abi_e2e http_test && LD_LIBRARY_PATH=. ./abi_e2e http://ffzsws.top:8787 mm3-ntrmodern-1.0 8788'
```

- **真实线上服务器 `http://ffzsws.top:8787`**（直接 IPv6 到服务器，无 adb reverse）：
  `abi_e2e` → `SUMMARY pass=24 fail=0 soft_ok=7 soft_warn=0`（`tests/out/abi_e2e_android_x86_64_live.log`）。
  证据：`GET /rooms?v=mm3-ntrmodern-1.0` → 200 `none\n`；`/health` → 200
  `ok rooms=0 peers=0 relay_packets=564 udp_port=8788\n`；`dswan_mm3_create` host 33 ms / guest 32 ms；
  `host_start` rc=0（42 ms，state=2，code=MJN7LV）；`/health` rooms=1 peers=1；`/rooms` 仍 `none`
  （私有房不在公共大厅暴露）；`guest_join` rc=0（40 ms，state=2）；22 ms 内链路 guest→host
  `LAN_DIRECT(2)` / host→guest `P2P_DIRECT(3)`（peer 1）；RTT 44/50 ms；chat 双向送达；
  `on_arm9_fifo(0x400A)`→1、`0x1F`→0、NULL→0；销毁 guest 后 host 收到 `WM_EV_GUEST_LEFT(2)`；
  销毁 host 后 `/health` rooms=0、旧房号 `/join`→404 `error room`、`/rooms` 为 `none`。
- 本地服务器端到端（`http://10.0.2.2:29787`，模拟器→宿主机 slirp）：`pass=24 fail=0 soft_ok=7`
  （`tests/out/abi_e2e_android_x86_64_local.log`）。
- Android `http_test`（本地夹具经 `adb reverse tcp:18987 tcp:18987` 走 `127.0.0.1:18987`，远程走
  `http://ffzsws.top:8787`）：`SUMMARY pass=56 fail=0`，exit 0（`tests/out/http_test_android_x86_64.log`）。
  含 chunked、close-delimited、HEAD/204、截断/超长保护、超时、keep-open、IPv6、8 线程×15 并发，
  以及远程 `/health`×5（33/28/31/28/29 ms，avg 29 ms）、`/rooms`→`none`、未知路由 404、
  `POST /join?code=ZZZZZZ`→404 `error room`、`GET /join`→405 `error method`、
  `POST /heartbeat` 无效房→404。
- 备注（模拟器 slirp NAT 的已知假象）：用 `10.0.2.2` 做 8 线程×15 的并发 HTTP 时，偶尔个别响应在
  Content-Length 处少最后 1 字节（`hello worl`）；用不依赖本库的 `rawload.c` 最小阻塞客户端同样复现，
  而改走 `adb reverse`（`127.0.0.1`）后 160/160 全对 → 是模拟器 slirp NAT 并发路径的问题，不是
  `dswan_http.c` 的缺陷。ds-wan 信令是串行单请求，不受影响。相关日志：
  `http_test_android_x86_64_slirp_nat.log`、`http_test_android_x86_64_reverse.log`（后者因本地
  ds-wan 测试服务器默认 `HTTP_RATE_LIMIT_PER_MIN=120`/IP 被并发压测打满而出现 `429 error rate_limit`；
  用 `HTTP_RATE_LIMIT_PER_MIN=0` 重启测试服务器后正常）。
- 模拟器网络事实：`ping ffzsws.top` 报 unknown host 只是因为 IPv4-only ping；模拟器 `eth0` 有 IPv6
  （`fec0::…/64`），`getaddrinfo(AF_UNSPEC)` 解析到 AAAA 后可直连 `http://ffzsws.top:8787`。

### 4.3 复现主机测试

```powershell
cd android\dswan
& .\tests\run-host-http-test.ps1          # 需要 node 在 PATH；脚本自己起停本地夹具
# 或手工：
C:\msys64\mingw64\bin\gcc.exe -O2 -std=c11 -Wall -Wextra -Wno-unused-parameter -DDSWAN_HTTP_USE_BSD `
  -Iclient\include client\src\dswan_http.c tests\http_test.c -lws2_32 -o tests\out\http_test.exe
C:\msys64\mingw64\bin\gcc.exe -O2 -std=c11 -Wall -Wextra -Wno-unused-parameter -DDSWAN_HTTP_USE_BSD `
  -Iclient\include -Iwm\include client\src\dswan_transport.c client\src\dswan_signaling.c client\src\dswan_http.c `
  wm\src\wm_bridge.c wm\src\wm_reliable.c wm\src\wm_datasharing.c wm\src\dswan_dll.c tests\abi_e2e_host.c `
  -lws2_32 -liphlpapi -o tests\out\abi_e2e_host.exe
```

## 5. 已知限制 / 风险

1. **arm64-v8a 仅交叉编译 + ELF 静态检查**（符号、段对齐、依赖、无 popen/system/curl），未在 arm64
   真机上运行；x86_64 已在 API 34 模拟器上全量实测（含线上服务器）。两 ABI 源码完全相同，仅目标三元组不同。
2. **只支持 `http://`**：`https://` 返回 -1（`last_error` 有记录）。线上信令服务器须用
   `http://ffzsws.top:8787`。无 TLS、无 HTTP 代理、不跟随 3xx 重定向、不做连接复用（每次请求新建并
   `Connection: close`）。
3. `getaddrinfo()` 的 DNS 解析时间不受 `timeout_ms` 约束（`timeout_ms` 约束连接建立后的网络 I/O）；
   对当前固定域名服务器实测解析很快（端到端 30–50 ms），但离线/DNS 慢时单次请求可能更久。
4. 对端提前关闭（响应体短于 Content-Length）时返回 `200` + 已收到前缀（与上游 curl 行为近似，不视为错误）；
   畸形 chunked 返回 `200` + 已解析前缀；两者均有 2048 字节输出缓冲上限与截断保护。
5. 模拟器 10.0.2.2 的 slirp NAT 在并发 HTTP 下会丢响应尾字节（见 §4.2 备注，独立 raw socket 客户端
   同样复现）；信令串行请求无影响；如做压测请走 `adb reverse` 或直连 IPv6。
6. `dswan_mm3_on_arm9_fifo` 的 WM 业务语义依赖 4 MB 主 RAM 的具体内容：主机 e2e 只验证了零 RAM 下
   `api 0x00 (INITIALIZE)` 被正确处理（返回 1）以及非 tag 10 的 word 返回 0；完整游戏内建房/加入流程
   仍依赖上层打包与真机/模拟器整包验证。
7. 本目录只负责 `.so` 及其构建/测试；APK 打包、`android/build-android.ps1`、Java/Kotlin 侧 JNI 封装由
   其它 agent 负责。`src/**` 未改动，未做 git commit。

## 6. 清理 / 复现注意

- 模拟器测试目录为 `/data/local/tmp/dswan-e2e/`（可 `adb shell rm -rf /data/local/tmp/dswan-e2e` 清理）；
  不要 kill 别人正在运行的 app 进程（例如 lead 的 pid 5552）。
- 本地 ds-wan 测试服务器（`C:\Users\WETALWAX\Documents\重装机兵3优化\tool\ds-wan-net\server\src\index.js`）
  若用于压测，请设 `HTTP_RATE_LIMIT_PER_MIN=0` 或用独立端口，避免 429 `rate_limit`。
- 主机测试需关闭本地 18987/18988 夹具端口占用；脚本会自行拉起/回收夹具进程。
