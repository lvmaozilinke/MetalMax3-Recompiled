# 文档索引 / 关键结论 / 负结果清单

> 这个仓库跨度很大（静态重编译 + Vulkan 渲染 + 安卓移植 + 联机）。本文件是**入口**：
> 先看这里，再按需跳转。最后更新于第 46 轮（2026-12-14）。

## 1. 三份主文档

| 文档 | 内容 |
| --- | --- |
| [`docs/WAN_STATUS.md`](WAN_STATUS.md) | **一页版现状**：能力、限制、命令、工具、回归记录。想快速了解"现在能干什么"看这份。 |
| [`docs/ANDROID_PORT_PLAN.md`](ANDROID_PORT_PLAN.md) | 安卓移植全过程：渲染管线、性能归因（§16.4.x）、4x/1024×768、CPU 2D 合成原型。 |
| [`docs/WAN_CROSS_PLATFORM_PLAN.md`](WAN_CROSS_PLATFORM_PLAN.md) | 联机全过程：`dswan` 不可用判定、纯 C# 传输层、房间码发现、协议适配层、抓包方案、真实数据。 |
| [`tools/README.md`](../tools/README.md) | `wanpeer` / `fifotap` / `callgraph` / `soak-wan.ps1` 的用法。 |

## 2. 关键结论速查（带证据位置）

| 结论 | 数值/证据 | 出处 |
| --- | --- | --- |
| 120fps 不可达 | DrawFrame 79–90ms、模拟器 35–43ms/帧、二者锁同步 | `WAN_STATUS.md` §3、`ANDROID_PORT_PLAN.md` §16.4.7–16.4.8 |
| VRAM 取址占 DrawFrame 55% | 运行期关断 VRAM 读：107.6 → 48.3ms（同场景） | `ANDROID_PORT_PLAN.md` §16.4.7 |
| Adreno 640 只接受 `-O0` | `-O1`/`-O2`（含 `[noinline]`）全部被驱动拒绝 | `ANDROID_PORT_PLAN.md` §16.4.2 |
| 3D 4x（1024×768）只多花 ~35ms | 3D 1x/2x/4x 实测 gpuWait 67/70~79/99~105ms | `ANDROID_PORT_PLAN.md` §16.4.3 |
| MM3 无游戏内无线 | ARM9 覆盖层仅 4 个且全编译；`IPCFIFOSEND/RECV` 零命中；抓包仅下行信标 | `WAN_CROSS_PLATFORM_PLAN.md` §16–17 |
| 传输层质量 | LAN RTT 6ms、抖动 0.1ms；25%/40%/60%/80% 丢包下仍 0 丢 0 乱序 | `WAN_STATUS.md` §2 / §8 |
| 长时间稳定 | 6 分钟 4 次重连、15 分钟 11 次重连，RSS 不增反降 | `WAN_STATUS.md` §8 |

## 3. **负结果清单（别再试了）**

> 每一项都是实测踩过的坑，重试只会浪费时间。

### 3.1 着色器 / GPU

1. **别指望 Adreno 640 接受 `-O1/-O2`**：无论是否加 `[noinline]` 都被 `vkCreateComputePipelines` 拒绝（ErrorUnknown）。
2. **别再把更多小函数塞进内联档**：SPIR-V 调用数 123→95 后反而慢 6ms（66–70 → 72–75ms）。
3. **别在着色器里做 per-area bank 目录缓存**：`static uint g_areaStarts[9]` 会落到 Private 存储，抵消收益。
4. **别用"短路 VRAMWord 得到 9ms"当结论**：那次同时改了控制流，正确做法是运行期 `debugFlags=1` 只关读取（得 48ms）。

### 3.2 运行时 / 构建

5. **别开 AOT 试图提速**：`RunAOTCompilation=true` 后 APK 68.4→96.5MB，CPU 合成 42.0→41.4ms，模拟器帧率不变。
6. **别用 `Select-Object -First N` 管道调 slangc**：会提前终止进程导致产物为 0 字节。用 `Start-Process -Wait`。
7. **slangc 输出必须先写到 `C:\Games\MM3\work\`**：`runtime/NDSRenderer/Shaders/` 有写权限限制，直接 `-o` 会失败。

### 3.3 联机实现

8. **别用固定 4ms 轮询发送**：3000 word 要 3 秒才发完、RTT p50 197ms。改成事件驱动（信号量唤醒 + 一次排空）后 6ms。
9. **别把"对端提前退出"当成丢包**：压测工具先收齐就退出会把还在等重传的对端掐断，制造出"丢 87%"的假象。
10. **别在结算前不排空**：到点立刻统计会把 in-flight 重传算成 lost（假 FAIL 5.76%），等 3 秒后归零。
11. **别再用 FIFO 桥接去驱动 MM3 联机**：游戏的 ARM9 从不收发 FIFO 数据（见 §2 证据）。

### 3.4 平台细节

12. **`0x04000184` 是 `IPCFIFOCNT`（控制）**，不是接收数据；接收在 `0x04100000`，发送写 `0x04000188`。
13. **.NET Android 的剪贴板**：`ClipboardManager` 没有 `SetText` / `SetPrimaryClip` 方法，用 **`PrimaryClip` 属性 setter**。
14. **命名空间 `MetalMax3.Android` 会遮蔽 `Android.Content`**：写 `global::Android.Content.*`。
15. **PowerShell 脚本**：不能用 `$pid`（只读自动变量）；PS 5.1 读无 BOM 的 UTF-8 脚本会把中文注释读成乱码，存 **UTF-8 with BOM**。
16. **别用 `Get-Content`/`Set-Content` 处理含中文的 UTF-8 源文件**：会按 ANSI 读坏；用编辑工具或 `[System.IO.File]::ReadAllLines` + `UTF8Encoding($false)`。

## 4. 常用调试广播

见 `WAN_STATUS.md` §5（`skip / dump / scale / scale3d / fifotap / cpubench / cpudump / freeze / debugflags /
wanjoin / wanhost / wanstop / wanreport / wanchat / wansave / wanimport / wanjoinclip / clipcopy / clipread /
padinfo / resetdebug`）。

## 5. 子系统回归状态（第 35–45 轮）

| 子系统 | 状态 |
| --- | --- |
| 构建（桌面/安卓/工具） | ✅ |
| 渲染管线 + 性能基线 | ✅ 与历史一致 |
| 联机（传输/聊天/存档/重连） | ✅ |
| 设置持久化 | ✅ |
| 输入路由（UI/手柄/触屏优先级） | ✅ |
| 音频（音量/静音/前后台） | ✅ |
| 生命周期 / 泄漏（5 轮前后台） | ✅ RSS 振荡不增长、线程数稳定 |
