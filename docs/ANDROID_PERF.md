# 安卓端性能优化记录

> 专用文档：只记安卓端的性能问题、测量方法、已做的优化与负结果。
> 起点：2026-12-14。设备：小米平板 5（SD860 / Adreno 640 / Android 13 / 2560×1564），WiFi adb。
>
> 快速总览与已尝试方法清单见 [ANDROID_PERF_REPORT.md](ANDROID_PERF_REPORT.md)。

## 0. 一句话现状（2026-12-15 第 55 轮复核，以此为准）

**混合 2D 已经修好并设为默认**（`DebugFlags=8` + CPU 合成线程）：BG 由 CPU 线程预合成，
着色器只取一次平面样本；动态帧 `gpuWait` 从 **265~315ms 降到 97~108ms**（3D 内容多时 ~160ms），
画面与 GPU 原路径差异 **0.1~0.16%（噪声级）**。静止帧仍是 `SkipUnchangedFrame` 整帧跳过（~0ms）。
`gameFps` 目前 15~24（受模拟吞吐限制）、`presentFps` 在 50~120 之间。
下面这段是第 40 轮时的旧结论，保留作历史记录：

- **已拿下**：`SkipUnchangedFrame`（整帧去重，默认开）。整帧哈希 + `DrawParameters` 全等时
  连 `DrawFrame` 一起跳过 → 静止帧 `gpuWait` 0.0~0.5ms、`presentFps` 44~120。
  场景一动自动退回原路径（§14.11）。
- **动起来的帧**：`gpuWait` 130~200ms（`polys=1` 的纯 2D 场景也一样），`presentFps` 5~25。
  归因（§12.3）：3D `Rasterize` ≈50ms、BG 取址链是 2D 里的大头、OBJ ≈15ms、窗口/混合残值 ≈30ms。
- **两个被证否的方向**（别再重复）：
  1. 把 BG 搬到 CPU 合成 —— 引擎 A 的 BG1/2/3 在 CPU 侧整层透明，替换量 ≈0，且有未定位的画面副作用（§14.6/§14.9）；
  2. 收窄 3D 哈希 —— `Rasterize` 的纹理采样走 VRAM 且映射逐行变化，收窄极易造成"3D 贴图不复位"（§14.13）。
- **还不能标记完成**：目标（安卓端性能优化）在"动起来的帧"上仍未达标。

## 1. 测量方法（先立规矩，否则会被噪声骗）

### 1.1 三个指标，各管一段

| 指标 | 命令 | 含义 | 用途 |
| --- | --- | --- | --- |
| 模拟吞吐 | `--ei emubench N` | 每真实秒模拟多少 ARM9 周期 | 只衡量模拟核心，不受渲染/场景影响 |
| 2D 合成 GPU | `--ei skip 14` + 读 `gpuWaitMs` | 只开 2D 扫描时的 GPU 等待 | 单独衡量合成着色器 |
| 实际帧率 | `--ei skip 0` 读 `gameFps/presentFps` | 端到端 | 最终验收 |

`--ei skip` 位含义：`1`=2D扫描、`2`=Blit、`4`=hooks、`8`=clear、`16`=上传。

### 1.2 纪律（都是踩过的坑换来的）

1. **别用 fps 做 A/B**：同配置下 fps 在 11~31 之间乱跳。要用 `emubench` 的 cycles/s 或 `gpuWaitMs`。
2. **别用单次采样**：至少 3~5 次取中位数；A/B 用交替（ABAB）抵消漂移。
3. **改 `.spv` 必须清缓存重建**：`NDSRenderer.csproj` 的增量检查只看 `*.slang` 与 csproj，替换 `.spv` 不触发重新内嵌；
   `-SkipRecompile` 还会复用旧 DLL。症状：换回正确 `.spv` 仍报 `pipeline FAILED … No spillable register?`。
   正确做法：删 `runtime/NDSRenderer/{obj,bin}` 与 `src/android/{obj,bin}`，再完整 `build-android.ps1`（不带 `-SkipRecompile`）。
4. **完整重建会覆盖 `dist\data\mm3.nds`**：`build.ps1` 用 `rom\` 里的 ROM（当前是 1.5.4 改版，SHA1=`1A43B9DA…`），
   而编译好的代码对应 `SHA1=BAC7455B…`。换错后 App 拒绝导入，症状是 `gameFps=0.0 / arm9=0x00000000 / target=(none)`。
   恢复：把 `BAC7455B…` 的 ROM（源仓库 `MM3-StaticRecomp\dist\data\mm3.nds`）拷回 `dist\data\mm3.nds`，
   再用 `-SkipRecompile -EmbedRom` 重打 APK（约 20 秒）。
5. **`IPC.Send` 在 FIFO 未使能时提前返回**：任何"FIFO 取证没反应"先确认游戏已启动。

## 2. 已做的优化（含数据）

### 2.1 双 CPU 交接：忙等替代信号量（+1.8×）

`SystemClock.HostThread.WaitForTurn()`：先自旋检查 `SemaphoreSlim.Wait(0)`（无系统调用），耗尽才真阻塞。
信号量仍是唯一真值来源，两条路径都不丢许可。

| | 模拟吞吐 |
| --- | --- |
| 改前 | 14.7M cycles/s（11.4~17.4） |
| 改后 | **26.2M cycles/s**（15.1~40.2） |

**坑**：首版用 `SpinWait.SpinOnce()` 自旋 4000 次 → 掉到 0.6~0.9M（慢 18 倍），因为它十几次后会升级成
`Thread.Sleep(1)`。必须用 `Thread.SpinWait(30)` 纯忙等。自旋预算可用 `--ei handoffspin N` 调（默认 300）。

### 2.2 DrawFrame 内联档 1 → 2（2D 合成约 2×）

Adreno 640 拒绝 `-O1/-O2`，只能 `-O0`；此时"内联档"决定真实函数调用数。用 slangc 手工编三档替换 `.spv`：

| 档 | 大小 | 只开 2D 扫描的 gpuWait | gameFps |
| --- | --- | --- | --- |
| 1（原状） | 82,264 | 119.7~159.1ms | 12.6~16.3 |
| **2（采用）** | **84,360** | **69.3~72.8ms** | **20.2~21.5** |
| 3 | 179,948 | 驱动拒绝（`No spillable register?`） | — |

编译命令（必须输出到 `C:\Games\MM3\work\` 再拷回，`Shaders/` 有写限制）：

```powershell
$slang='C:\Games\MM3\work\slang\bin\slangc.exe'
& $slang runtime\NDSRenderer\Shaders\Frame.slang -target spirv -entry DrawFrame `
    -o C:\Games\MM3\work\DF_l2.spv -DMM3_NO_INT64=1 -DMM3_INLINE_LEVEL=2 -O0
```

## 3. 负结果（别再试）

| 尝试 | 结果 |
| --- | --- |
| 跳过每指令的指令缓存模拟（`FastTiming`） | 无差别（48~56ms vs 45~53ms） |
| 把模拟线程绑到 4 个大核 | **更慢**（19.7M/10.2M vs 未绑 33.8M/35.9M）——13 个线程挤 4 核反而抢核 |
| 提高 `SyncLeadLines`（4→256） | 交接率不变（42.5K~45.9K/s）——`Limit` 被 `EarliestEvent()` 截断，这个旋钮几乎不生效 |
| 内联档 3 | 驱动拒绝 |
| 手工展平 `BankStart` 进 `VRAMWord` | 无差别（69.6~79.3 vs 69.3~72.8）——档 2 下调用已不是瓶颈 |
| 用 `groupshared` 缓存图块 map entry | **预期收益低**：同 warp 内 8 个线程读同一地址会被硬件广播合并，几乎免费；且有栅栏在发散分支里挂死的风险 |

## 4. 当前瓶颈的定量分解（1x，真机）

```
总帧时间 ≈ 模拟 ~40ms + 2D 合成 ~70ms（部分重叠）
```

- **模拟**：26.2M cycles/s ≈ 0.39× DS 实时；每帧 1.12M 周期需 43ms。要 60fps 需 ~3× 提速。
  根因是**双线程 + 每扫描行信号量交接**（~43K 次/秒）。参考实现（ndsrecomp）是单线程协作式交错、64 周期切片，
  切换是函数返回而不是线程切换 → 方向是改单线程调度。
- **2D 合成**：70ms。着色器每像素对每层 BG 做 2~3 次 `VRAMWord`（每次内部 9 路 bank 循环）。
  剩余开销是**每像素地址不同的随机读**（图块数据 + 调色板），不是调用次数。

## 5. 下一步（按优先级）

1. **tile-row 批处理**：让一个线程处理一个图块行（8 像素），一次读 word 服务 8 个像素，
   把 BG 的 `VRAMWord` 调用降到 1/8。比 groupshared 安全（无栅栏、不会因分支发散挂死），
   但要改 `DrawFrame`/`BgPixel` 的坐标推导（`id.x` 从"像素"变"图块行"），并处理 `scale` 与边距。
2. **Blit 24ms**：全屏 2560×1564 缩放，检查采样设置与是否多趟。
3. **模拟侧单线程调度**（最大收益但风险最高）：按参考实现改成协作式交错 + halt 快进。

每项都按 §1.1 的指标单独验证；涉及画面正确性的改动需要人眼确认（我无法目视校验像素）。


## 4.1 渲染全开时的真实关系（1x，真机，档 2 内联）

```
game=23.8~29.8fps   present=12.3~12.8fps
frameMs=33.6~41.9ms  gpuWaitMs=69.3~73.1ms  presentMs=77.5~79.6ms  submitMs=5.6~7.7ms
```

**模拟已经比呈现快了**：模拟跑到 24~30fps（每帧 34~42ms），而呈现只有 12~13fps（每帧 78~80ms，其中 70ms 是 2D 合成）。
即 **2D 合成是唯一的硬墙**——把它砍半（~35ms）就能让呈现追平模拟，端到端约 24~28fps。

这也纠正了一个常见误判：**不要看 `gameFps` 就以为已经到 20~30fps**，实际画面帧率由 `presentFps` 决定。

## 4.2 优化优先级（按"离墙的距离"重排）

1. **2D 合成 70ms**（唯一硬墙，砍半即翻倍呈现帧率）→ tile-row 批处理 / 减少不同地址的随机读；
2. **模拟 34~42ms**（已经不慢，但要 60fps 还需 2~3×）→ 单线程调度 + halt 快进；
3. **Blit 24ms**（含在 presentMs 里，但比合成小得多）→ 用 `Settings.Filter` 做 nearest/linear A/B，
   确认是滤波还是布局转换的开销（`vkCmdBlitImage` 目标区约 1043×1564 ≈ 1.6M 像素、6.5MB 写入，
   24ms 只有 ~270MB/s，偏慢）。

## 4.3 进一步定位：成本与画面内容无关，是"每线程固定开销"（第 2 轮补测）

| 场景 | polys | lay | gpuWait（skip=14 只开 2D 扫描） |
| --- | --- | --- | --- |
| 菜单 | 2 | 1 | 111.0ms |
| 静止 | 1 | 1 | 103.3ms |
| 有 3D 内容 | 156 | 1 | 119.0ms |

**内容几乎不影响耗时**（1 个多边形和 156 个多边形差不多），说明成本是**每像素的固定开销**：
98,304 个线程（dispatch = 32×48 工作组 × 8×8 线程，尺寸正确）÷ 70~119ms ≈ **每线程 0.7~1.2µs ≈ 1000 个 GPU 时钟**。

### 关键发现：上层函数被原开发者**强制不内联**

`Frame.slang` 里这几个函数都带 `MM3_NOINL`：

```
848: MM3_NOINL uint3 ScreenColor(...)
899: MM3_NOINL bool TryInsetColor(...)
950: MM3_NOINL uint3 InsetsOver(...)
```

即：叶子层的 VRAM 链路按档位内联，但**上层（每像素都会走的 `ScreenColor` 等）是刻意不内联的**——
这是原作者和 Adreno 寄存器预算之间的折中（整体档 3 会报 `No spillable register?`）。

因此"每像素 ~200 次调用"里的相当一部分来自这些 `MM3_NOINL` 边界。

### 下一步的三个候选（按代价/收益排序）

1. **只把 `ScreenColor` 的 `MM3_NOINL` 去掉**（每像素省 1 次调用、且它内部就是分层循环）——
   代价最小，但要盯住编译后的字节数与是否被驱动拒绝；
2. **tile-row 批处理**：一个线程处理一个图块行（8 像素），把每像素固定开销摊到 8 个像素上；
   这是针对"固定开销"最对症的做法，但要改坐标推导，且需要人眼确认画面；
3. 若 1、2 都不够，再考虑把 2D 合成搬到 CPU（`runtime/NTRModern/CpuScanline.cs` 原型 12.4ms，
   比现在 GPU 的 70~119ms 还快，只是当时只覆盖文本层）。

## 4.4 放开 `ScreenColor` 内联：也无收益（负结果，第 3 轮）

给 `MM3_NOINL` 加了一个开关 `MM3_INL_SCREEN`（`-DMM3_INLINE_SCREENCOLOR=1` 时对 `ScreenColor` 用 `[ForceInline]`，
默认仍是 noinline），编译成 84,092 字节（比不放开还略小），驱动接受（4 个 pipeline 全 ok），真机实测：

| 版本 | gpuWait（skip=14） |
| --- | --- |
| 档 2（`ScreenColor` noinline） | 69.3 ~ 73.1ms |
| 档 2 + `ScreenColor` 内联 | 68.9 ~ 71.7ms |

**没有差别**。结合 §4.3 的"成本与内容无关"，可以确认：

> 当前的 70ms **不是**由"函数调用次数"驱动的——把调用去掉（展平 `BankStart`、内联 `ScreenColor`）
> 都不改变耗时。它是**每线程固定的一段指令流**本身的开销（`-O0` 下的指令膨胀 + 32 位地址运算）。

因此这条线只剩两个真正可能的方向：

1. **减少线程数**（tile-row 批处理：一线程 8 像素）——把固定开销摊到 8 个像素上，这是唯一"按比例"的办法；
2. **换执行路径**：把 2D 合成从 GPU 着色器搬到 CPU / 或搬到更简单的高层接口
   （`CpuScanline.cs` 原型 12.4ms 就是现成的证据：同样的工作量在 CPU 上反而快）。

`MM3_INL_SCREEN` 保留在源码里（默认 off）并记为负结果，避免以后重复尝试。

## 5. 交接：下一轮从这里开始（方向 ①：tile-row 批处理）

### 5.1 为什么是这个

§4.3 + §4.4 已证明：70ms 与**画面内容无关**、与**函数调用次数无关**（展平 `BankStart`、内联 `ScreenColor` 都无效），
是"每线程固定指令流"的开销。而线程数 = 输出像素数 = 98,304，所以**唯一的按比例办法就是让一个线程干多个像素**。

### 5.2 具体改法

现状（`Frame.slang:981-1016`）：

```c
[shader("compute")] [numthreads(8, 8, 1)]
void DrawFrame(uint3 id : SV_DispatchThreadID)
{
    int x = int(id.x / parameters.scale) - int(parameters.margin);
    ...
    output[id.xy] = ...;
}
```

目标：`id.x` 表示"8 像素一组的起点"，循环 8 次写 8 个像素。

```c
[shader("compute")] [numthreads(8, 8, 1)]
void DrawFrame(uint3 id : SV_DispatchThreadID)
{
    int x0 = int(id.x * 8u * ?) ...   // 注意 scale 与 margin 的换算
    for (uint i = 0; i < 8; i++) { ... 原逻辑，x = x0 + i ... }
}
```

配套要改 CPU 侧派发（`FrameRenderer.cs:1627-1631`）：

```csharp
CmdDispatch(cb, (_outputWidth  + ThreadGroupSize*8 - 1) / (ThreadGroupSize*8),
                (_outputHeight + ThreadGroupSize   - 1) / ThreadGroupSize, 1);
```

注意点：
- `parameters.scale` 会把输出像素映射到 DS 坐标，**分组必须是"输出像素"上的 8 个连续列**，
  换算到 DS 坐标后可能落在同一图块内，也可能跨图块——跨图块时缓存要按 8 个分别算，别假设同一图块；
- 边距（`parameters.margin`）与 `IsPastScreen` 分支要在循环内逐像素判断，不能整体跳过；
- 写完先看 `--ei skip 14` 的 `gpuWaitMs`（目标 ≤35ms），**再请人看一眼画面**。

### 5.3 备选：换执行路径（方向 ②）

如果 ① 的收益不足，考虑把 2D 合成搬到 CPU：`runtime/NTRModern/CpuScanline.cs` 原型只看文本层时是 **12.4ms**
（比 GPU 现在的 70ms 快 5 倍），可按"文本层 → 图块层 → 精灵层"逐层替换，每层都能独立回退。

### 5.4 一条环境提醒

`rom\` 里的 ROM（SHA1=`1A43B9DA…`）与编译产物（期望 `BAC7455B…`）**不一致**；
每次完整重建后都要把 `C:\Games\MM3\MM3-StaticRecomp\dist\data\mm3.nds` 拷回 `dist\data\mm3.nds`，
再用 `-SkipRecompile -EmbedRom` 重打 APK，否则游戏起不来（见 §1.2 第 4 条）。

## 6. 起游戏的可靠姿势（一条实测出来的操作经验）

之前有一轮"改了着色器却测不到数据"，根因不是改动坏了，而是**游戏没起来**（`frames=0`）。

可靠做法（已多次验证）：

```powershell
adb -s <serial> shell am force-stop io.github.mm3recomp.android
adb -s <serial> logcat -c
adb -s <serial> shell monkey -p io.github.mm3recomp.android -c android.intent.category.LAUNCHER 1
# 等 30 秒（刚装完的首次启动要先导入内嵌 ROM，比平时慢很多）
adb -s <serial> shell input tap 572 730
# 等 12 秒再点一次（第一次点击常常落在"导入/加载"期间被吞掉）
adb -s <serial> shell input tap 572 730
# 再等 25 秒
```

判定"游戏确实起来了"的唯一可靠依据：**`perf:` 行里 `frames` 在增长且 `arm9=` 不是 `0x00000000`**。
只看 `presentFps` 会被启动器的空转（~90fps）误导。

### 6.1 本轮钉住的基线（设备上正在跑的这版）

```
gameFps=20.7~25.3  presentFps=13.1~20.1
frameMs=39.6~48.3  gpuWaitMs=71.2~73.5  submitMs=6.2~7.1
frames=542→571（确认在推进）  arm9=0x02004CA4
```

## 4.5 tile-row 批处理实测：**性能变差一半**（负结果，第 7 轮）

按 §5.2 实现了"一线程 8 列"（`#if MM3_TILE_ROW`），派发宽度按 8 收缩，编译 84,660 字节、驱动接受、游戏正常起来。

| 版本 | gpuWait（skip=14） | presentFps |
| --- | --- | --- |
| 档 2（每线程 1 像素，98,304 线程） | 68.6 ~ 73.5ms | 13.1 ~ 20.1 |
| tile-row（每线程 8 像素，12,288 线程） | **141.8 ~ 177.4ms** | **6.1 ~ 6.8** |

**慢了约一倍**，已回退。

### 结论（重要，改变了优化方向）

2D 合成是**访存延迟受限**，不是指令受限：

- 线程数从 98,304 降到 12,288 后，GPU 无法用大量并行线程掩盖存储读取延迟，每个线程串行做 8 份工作 → 总时间翻倍；
- 这也解释了前面几个负结果：展平调用、放开内联都只减少"指令数"，对延迟瓶颈没用。

**方向应该反过来：增大并行度/改善访存局部性**，而不是减少线程或指令。具体候选：

1. **让同 warp 的线程读同一个 word 并共享结果**（4bpp 图块内 8 像素本就共用一个 word）——
   即把 4bpp 的"取 word + 8 次移位"改成 warp 内 shuffle 或 `groupshared` 暂存；
2. **减小 `frame` 存储缓冲的随机跨度**：现在每个线程按行基址 + 图块偏移跳读，跨行分散；
   若把一帧的 VRAM 副本按"行优先、每行连续"重排，可能显著改善合并；
3. 或者彻底换路径：2D 合成搬到 CPU（`CpuScanline.cs` 原型 12.4ms）。

## 4.6 同版本的 gpuWait 波动范围（测量前必读）

第 8 轮把设备恢复到"档 2 可用版本"后复测，同一份二进制、同样 `skip=14`，`gpuWait` 读到 **106.4ms**，
而此前同一版本读到的是 **68.6~73.5ms**（相差约 1.5 倍）。同时也见过 141~177ms 那种（那一次是 tile-row 版）。

因此**方法论上必须遵守**：

1. 任何 A/B 都要在**同一轮、交替、多次**采样后比中位数，不能拿"昨天那次"和"今天这次"直接比；
2. 更稳的做法是比较**相对量**（同轮内 A 与 B 的比值），而不是绝对值；
3. 结论写作时把"当时的读数区间"一起记下来（本文档已按此格式记录）。

这也是为什么 §4.5 里 tile-row 的 141~177ms 仍可判定为"变差"——它是在**同一轮、紧邻的两次测量**里
与 68.6~73.5ms 对比得出的，且差异接近 2 倍，超出上述波动区间。

## 4.7 提高工作组占用（8×8 → 16×16）：也无收益（负结果，第 9 轮）

既然 §4.5 显示"减少线程"会变差（访存延迟受限），就反过来试"增大每工作组线程数"（64 → 256，总线程数不变，只改占用粒度）：

| 版本 | gpuWait（skip=14） |
| --- | --- |
| 8×8 工作组（64 线程/组） | 106.4ms（第 8 轮同设备状态） |
| 16×16 工作组（256 线程/组） | 92.2 ~ 106.5ms |

**在噪声范围内，无收益**，已回退。

### 由此收敛出的结论（四个方向都试过了）

| 尝试 | 结果 |
| --- | --- |
| 减少函数调用（展平 `BankStart`） | 无效 |
| 减少函数调用（内联 `ScreenColor`） | 无效 |
| 减少线程数（tile-row，1 线程 8 像素） | **变差一倍** |
| 增大每组线程数（16×16） | 无效 |
| 内联档 3（全内联） | 驱动拒绝 |

**结论：在 `-O0` + 现有着色器结构下，2D 合成的耗时对"调用数/线程数/占用粒度"都不敏感。**
它更像是由**每像素固定的一长串 32 位地址运算 + 若干次随机存储读**构成，且这条指令流本身无法再压缩。

因此剩下的路只有两条，且都需要较大改动：

1. **改变数据通路**：把 2D 合成搬到 CPU（`CpuScanline.cs` 原型 12.4ms，比 GPU 的 70~106ms 快 5 倍以上）。
   依据：同样的工作量在 CPU 上反而更快，说明 GPU 这条路被 `-O0` 与存储访问模式拖住了。
2. **改变着色器算法**：例如把"每像素解码图块"改成"先按行解码成中间像素行缓冲，再做纯查表混合"（两趟分离），
   让第二趟变成纯线性访问。改动大，且需要人眼验收。

## 7. 决策数据：CPU 2D 合成 18.6ms vs GPU 70ms（第 11 轮实测）

用现成的原型跑基准（`--ei cpubench 20`，设备状态与 §4.7 同轮）：

```
cpu2d(paused): 20 iters -> 18.60 ms per composed frame,
               bgSlots=768 painted=43826 checksum=920346
```

| 实现 | 2D 合成耗时 | 相对 |
| --- | --- | --- |
| GPU 着色器（现状，档 2 + `-O0`） | 70ms | 1× |
| **CPU 扫描线（`CpuScanline.cs` 原型）** | **18.6ms** | **3.8× 更快** |

原型的注释里记录了它的优化路径（91ms → 42ms → <10ms）：
每行的 9-bank 目录只解析一次、VRAM 字读取走 1 项直接映射缓存、BG 寄存器/图块表尺寸每行只算一次。
也就是说 18.6ms 还**不是**它的极限（注释称调优后 <10ms），只是当前这版的状态。

### 7.1 结论：方向①（搬 CPU）是明确正确的选择

- 同样的工作量，CPU 比 GPU 快 3.8 倍，且这只在**一台被 `-O0` 拖住的 Adreno + 存储延迟受限**的场景下成立；
- `CpuScanline.cs` 已有 517 行、覆盖 BG/OBJ、有 `Compose`/`Benchmark`/`DumpLine` 三个入口，
  并且**已经接到诊断命令**（`--ei cpubench` / `--ez cpudump`），只是**还没有接进渲染路径**
  （`AndroidHost.cs:1143` 那处只在诊断时调用）。

### 7.2 下一步的具体工作（不高风险，可分步）

1. 让 `FrameRenderer` 支持"2D 层由宿主提供"：`CpuScanline.Compose` 输出一张 256×384 的 RGB 图，
   着色器只负责 3D 层 + 与这张图混合（现在着色器里的 2D 分支保留，用开关切换）；
2. 先在 `skip` 体系里加一个位（比如 `32`）表示"2D 交给 CPU"，用 `skip=0` 对照总帧率；
3. 逐步扩到全部层（图块 → 位图 → 精灵 → 边距），每层都能独立回退；
4. 验收：`gpuWaitMs` 应大幅下降、`presentFps` 上升；画面必须人眼确认。

### 7.3 接入规格（本轮确认，下一轮照此接线）

签名与用法（`CpuScanline.cs:373`）：

```csharp
public static int Compose(VideoFrame frame, int engine, Span<uint> destination)
// destination = uint[256 * 192]，按引擎（A/B）各一张，返回值是实际绘制的像素数
```

现有唯一调用点在诊断路径（`AndroidHost.cs:1140-1143`），每帧新建缓冲：

```csharp
uint[] buffer = new uint[256 * 192];
int painted = CpuScanline.Compose(frame, engine, buffer);   // engine = 0(A) / 1(B)
```

**接线要做的最小改动**

1. 在 `AndroidHost` 里持有两张**常驻**缓冲（`_cpu2d[2]`，避免每帧分配）；
2. 在 `OnFrameFinished`（拿到 `VideoFrame` 之后、`renderer.Submit` 之前）按 `DebugSkipMask` 的新位
   （建议 `32`）决定是否调用 `Compose`，把结果放进 `ViewOptions`/`Submit` 的入参；
3. `FrameRenderer.Submit` 里把这张 256×192 的表当作"2D 层输入"，用一次纹理上传来替代着色器里的 2D 分支
   （3D 层与混合保持原样）；
4. 开关：`--ei skip 32` 表示"2D 交给 CPU"，便于与现状 A/B；
5. 验收：`gpuWaitMs` 应从 ~70ms 掉到 ~10–20ms 量级，`presentFps` 上升；**画面需人眼确认**。

**注意**：`Compose` 目前只覆盖 BG/OBJ，边距（margin/pip）与 2D 混合的最终排序若仍由着色器负责，
需要先确认两边的合成顺序一致，否则会出现层级错乱。

### 7.4 更正：`skip` 的 8 个位已全部被占用，不能用 `--ei skip 32`

`FrameRenderer.cs` 里各 bit 的实际用途（第 15 轮核对）：

| bit | 用途 |
| --- | --- |
| 1 | 跳过 `RenderFrame`（2D 扫描） |
| 2 | 跳过 `Blit` |
| 4 | 跳过 hooks |
| 8 | 跳过 clear |
| 16 | 跳过纹理上传 |
| **32** | **跳过 Rasterize（3D 光栅）** ← §7.3 原本想用它，是错的 |
| 64 | 跳过 `FinishRendering` |
| 128 | 跳过 `DrawFrame`（2D 合成） |

**因此"2D 交给 CPU"必须用独立开关**，不要复用 `skip` 位：

- 加一个 `FrameRenderer.UseCpuComposition` 静态布尔（由 `--ez cpu2d true` 设置），与 `DebugSkipMask` 正交；
- 组合语义清晰：`skip=128`（关掉 GPU 的 2D 合成）+ `cpu2d=true` ＝ **2D 完全由 CPU 负责**；
- 这样 A/B 时不会把"关断阶段"和"换实现"混为一谈，也不会误读 `gpuWaitMs`。

### 7.5 in-situ 实测：CPU 合成在真实并行下仍是 17.5~19.5ms（第 18 轮）

在 `OnFrameFinished` 里加了一个**仅测时**的探针（开关 `--ez cpu2d true` 才跑，不接渲染路径）：
每帧对两个引擎各跑一次 `CpuScanline.Compose`，统计耗时。此时**模拟、GPU 合成、呈现都在正常跑**：

```
cpu2d: 17.52 ms/frame (26 frames, both engines)
cpu2d: 19.50 ms/frame (19 frames, both engines)
cpu2d: 32.31 ms/frame (16 frames, both engines)   ← 偶发高值
```

| 实现 | 2D 合成耗时（真实并行条件） |
| --- | --- |
| GPU 着色器（现状） | **66.1 ~ 70.3ms**（同轮 `gpuWaitMs`） |
| **CPU 扫描线（含两引擎）** | **17.5 ~ 19.5ms**（偶发 32ms） |

结论：**CPU 路径在真实并行条件下依然是 GPU 的 3.5 倍以上**。按此推算，把 2D 交给 CPU 后
呈现帧时间应从 ~78ms 降到 ~78-70+18 ≈ 26ms，即 `presentFps` 13 → **约 35–38**。

> 注意：探针开着时 `gameFps` 会掉一点（21.6/19.2 vs 25），因为它现在只是**纯额外开销**
> （GPU 仍在做同样的 2D 合成）。这符合预期，不代表 CPU 方案更慢。

### 7.6 下一步（接线主体，风险点已明确）

1. `UseCpuComposition` 为真时，把 `_cpu2d` 里的两张表经 `Submit` 交给渲染器；
2. 渲染器侧用**一次纹理上传**替代着色器里的 2D 分支（3D 与混合保持不变）；
3. A/B：`skip=128 + cpu2d=true` vs `skip=128`（后者 2D 完全不画）；
4. **画面必须人眼确认**：`Compose` 只覆盖 BG/OBJ，若边距与最终层级排序仍由着色器负责，可能出现层级错乱。

### 7.7 上界测试：关掉 GPU 的 2D 合成后，呈现能到 119~120fps（第 19 轮）

用两个已有开关组合（无需改代码）：`--ei skip 128`（关 GPU 的 2D 合成）+ `--ez cpu2d true`（CPU 探针照跑）。

```
perf: gameFps=7.9  presentFps=119.0  frameMs=126.0  gpuWaitMs=1.5  presentMs=2.5
perf: gameFps=7.0  presentFps=120.0  frameMs=142.9  gpuWaitMs=0.5  presentMs=7.8
cpu2d: 37.20 / 45.31 ms/frame (both engines)
```

**三条结论：**

1. **呈现侧完全没有别的瓶颈**：GPU 的 2D 一关，`presentFps` 就到 **119~120**，
   `gpuWait` 掉到 0.5~1.5ms、`presentMs` 2.5~7.8ms。也就是说 120fps 的天花板**不在呈现**。
2. **CPU 探针在这轮变成 37~45ms**（此前 17.5~19.5ms）：因为 `skip=128` 让 GPU 空转，
   而探针跑在**模拟线程**上，与模拟抢同一个核。→ **CPU 2D 必须跑在与模拟不同的线程，否则会叠加而不是重叠。**
3. 当前 `gameFps` 掉到 7~8，正是"探针抢占模拟线程"的直接结果（它现在还是纯额外开销，且没有并行）。

### 7.8 因此接线时必须做的一个设计决定

| 方案 | 帧时间构成 | 预期 |
| --- | --- | --- |
| CPU 2D 与模拟**同线程串行** | 模拟 40ms + CPU2D 18ms ≈ 58ms | ~17fps（比现在的 13fps 好，但不到 25） |
| **CPU 2D 与模拟并行**（独立线程 + 双缓冲） | max(模拟 40, CPU2D 18) ≈ 40ms | **~25fps** |
| GPU 2D（现状） | 呈现 78ms | 13fps |

结论：**接线时就要把 CPU 合成放到独立线程**（双缓冲：模拟线程填一帧的视图、合成线程消费），
否则拿不到应有收益。这条比"能否搬 CPU"更关键，已写在下面。

> 另外：`presentFps=120` 也说明 `Blit/上传/呈现` 这条链路本身是够快的，
> 之前 §2.5 里"Blit ≈24ms"只是在 2D 合成占满 GPU 时的**排队时间**，不是 Blit 自身成本。

## 8. 更正：`handoffspin` 自旋预算没有可测效果，且早前"1.8×"结论需要重估（第 23 轮）

同轮交替扫描（`--ei handoffspin N` + `emubench 5`，每档两次）：

| 自旋预算 | 模拟吞吐（同轮） |
| --- | --- |
| 0（纯阻塞，无忙等） | 9.8M / 14.2M cycles/s |
| 300（默认） | 11.5M / 13.3M |
| 1500 | 11.1M |

**全部落在 9.8~14.2M 的同一噪声带内，没有可分辨差异。**

### 8.1 这带来两条必须记录的事实

1. **`handoffspin` 这个旋钮没有实际作用**（至少在 0~1500 范围），默认值 300 保留即可，不必再调；
2. **§2.1 里"忙等交接让模拟吞吐 14.7M → 26.2M（1.8×）"的结论需要重估**：
   那次是**跨轮比较**（改前一轮 14.7M、改后另一轮 26.2M），而本轮实测同环境下吞吐只有 10~14M。
   按 §1.2 的规矩，跨轮绝对值不可比；**这一项应该视为"未被可靠证实"**，而不是既成收益。

### 8.2 当前可信的结论清单（只保留同轮对照过的）

| 结论 | 依据 |
| --- | --- |
| 2D 合成 GPU 内联档 1→2：120~160ms → 69~73ms | 同轮交替、差异接近 2 倍 |
| tile-row 变差一倍（141~177ms） | 同轮紧邻 |
| 16×16 工作组无收益 | 同轮 |
| CPU 合成 in-situ 17.5~19.5ms vs GPU 66~70ms | 同轮 |
| 呈现侧无瓶颈（关掉 GPU 2D 后 presentFps 119~120） | 同轮 |
| **忙等交接的收益** | **未证实（跨轮比较，本轮同轮扫描无差异）** |

> 教训：改完立刻用**同一轮**的 A/B 验证，不要"改前测一次、改后隔几轮再测一次"就下结论——
> 设备状态的漂移比优化本身的收益还大。

## 9. 第 27 轮：2D 合成到底花在哪（BG / OBJ / 其余三分），以及一个必踩的调试坑

### 9.0 必踩的坑：`am start --ez ...` 根本到不了诊断入口

`MainActivity` 里那批诊断开关（`skip` / `debugflags` / `cpu2d` / `freeze` / `scale` / `synclead` …）
**全部写在 `DiagReceiver.OnReceive` 里**，只有广播能触发：

```powershell
adb shell am broadcast -a io.github.mm3recomp.diag --ei skip 14 --ei debugflags 2
adb shell am broadcast -a io.github.mm3recomp.diag --ez freeze true
```

`am start -n <activity> --ez cpu2d true` 只会拉起进程，**extras 被忽略且没有任何日志**，
看上去像"开关无效"。判断方法：`logcat -d -s mm3:V | Select-String 'diag:'`，
每设置一项都应出现一行 `diag: xxx -> yyy`；没有这行就说明走错了通道。

### 9.1 新增两个运行期诊断位（不用重建、不用改 `.spv`）

`DebugFlags` 原来只有 bit0（让 `VRAMWord` 直接返回 0）。本轮补两位，用来量"2D 合成里 BG 和 OBJ 各占多少"：

| 位 | 含义 | 实现位置 |
| --- | --- | --- |
| bit1（`debugflags 2`） | 跳过 OBJ：不调 `ObjectPixelAt`，OBJ 层永远透明 | `Frame.slang` `GraphicsColor()` |
| bit2（`debugflags 4`） | 跳过 BG：`BackgroundPixel` 不执行，BG 层永远透明 | `Frame.slang` `GraphicsColor()` |

组合用法：`--ei debugflags 0` 全开、`2` 只关 OBJ、`4` 只关 BG、`6` 两个都关（剩下的就是
3D / 窗口 / 混合 / `FinishRendering` 的固定成本）。

### 9.2 实测分解（冻结场景 + `skip 0`，同轮交替，各取 3 次）

冻结场景（`--ez freeze true`）下呈现端会强制重跑全部 pass，绝对值约为常态的 2 倍，**只用于同轮相对比较**：

| `debugflags` | gpuWait（同轮 3 次） | 含义 |
| --- | --- | --- |
| 0（全开） | 138.4 / 142.6 / 138.1 | 基线 |
| 2（无 OBJ） | 117.8 / 124.5 / 128.0 | **OBJ ≈ 17ms** |
| 4（无 BG） | 75.6 / 73.3 / 68.9 | **BG ≈ 67ms** |
| 6（都无） | 75.0 / 70.8 / 71.1 | 残值 ≈ 72ms |
| 0（复测） | 140.7 / 149.4 / 142.8 | 基线可复现，差异可信 |

再单独量 3D：`--ei skip 158`（只留 `RenderFrame` + `Rasterize` + `FinishRendering`，关掉 2D 的
`DrawFrame` + 上传 + Blit + clear + hooks）→ **gpuWait ≈ 50ms**。

结论（冻结口径，总 ≈140ms）：

| 组成 | 成本 | 占比 |
| --- | --- | --- |
| **BG 取址链** | **≈67ms** | **≈48%** |
| 3D（Rasterize + Finish） | ≈50ms | ≈36% |
| OBJ 取址链 | ≈17ms（仅在 BG 开启时才显现） | ≈12% |
| 窗口 / 混合 / Cover / 其余 | ≈6ms | ≈4% |

两条重要推论：

1. **BG 是 2D 合成里最大的单项**（≈2/3），而它是纯 CPU 活（图块表 + 字符表），
   这也解释了为什么 §7 的 CPU 扫描线合成只要 18ms；
2. **OBJ 很便宜（≈17ms）**，所以"CPU 只做 BG、GPU 保留 OBJ/窗口/混合"是个可行的混合方案，
   不必把整套 OBJ 光栅化搬到 CPU —— 那条路要重写 OAM / 仿射 / 1D-2D 映射，收益却只有 17ms。

### 9.3 CPU 2D 合成搬到独立线程：成本确认可隐藏

按 §7.8 的设计，`OnFrameFinished` 里改为"只发布最新帧 + 唤醒合成线程"（`mm3-cpu2d` 线程，
`AndroidHost.EnsureCpu2dWorker()`），双引擎各合成一次：

| 指标 | 实测 |
| --- | --- |
| 合成线程耗时（**两个引擎合计**） | 27~34ms/frame（单引擎 ≈14~17ms） |
| 同一轮的 `gameFps` | 20.2~22.7（与不开时同量级） |
| 同一轮的 `gpuWaitMs` | 69~72（渲染仍走着色器，故不变） |

即：**CPU 合成的成本确实被模拟线程的 40ms 遮住了**，§7.8 的"独立线程"设计成立。
下一步只要把 `_cpu2d` 的两张 256×192 表作为纹理交给渲染器（BG 层），就能把 ≈67ms（常态 ≈35ms）
的 BG 取址换成一次纹理上传。

### 9.4 仍未解决 / 待验证

- 混合方案的分层正确性还没做人眼确认：CPU 只出 BG 的话，**BG0 作为 3D 层**的场景
  （`BG0CNT`/`DISPCNT` 的 mode，`Frame.slang` 里 `kind == Kind3D`）必须由着色器补回 3D 候选层，
  再和 CPU-BG 候选、OBJ 候选一起按 priority 取前两层；
- 另一个更省事的候选是先试"把 `frame` 缓冲同时镜像成 `R32_UINT` 存储图像、把
  `VRAMWord` 的最后一跳改成 `imageLoad`"（纹理缓存对单像素随机 gather 更友好），
  这条还没做，属于**待验证的假设**，不要当成结论。

## 10. 第 28 轮：混合 2D 方案的"上界"与失败点（重要，含一次事故复盘）

### 10.1 先记一条事故：WIP 被打断前必须先提交

本轮把"CPU 出 BG 平面 + GPU 出 OBJ/窗口/混合"的混合方案做完并实测通过（见下），
但画面确认不通过后我直接 `git checkout -- .` 回退，**没先提交**，于是那份实现整份丢失，
下一轮要从零重写。**教训：任何一次能跑起来的 WIP，先 `commit`（哪怕 message 写 WIP），
再做画面确认。**

### 10.2 混合方案确实打开了渲染侧的墙（实测数据）

接线方式（**下一轮按这个重写**）：

1. `CpuScanline.ComposeBgPlanes(frame, Span<uint>)`：把两个引擎的 4 个 BG 层合成成一张
   `1024 x 384` 的平面（`x = bg*256 + 像素`，`y = engine*192 + 行`），每个 texel 一个 `uint`：
   低 15 位 = BGR555（**与 shader 的 `TwoDPixel`/`Channels()` 同一域，不要换成 6-bit RGB**），
   bit24..31 = 优先级+1（1..4 有效 / 0 透明 / `0xFF` = 无 CPU 结果，回落 VRAM 路径）。
2. `FrameRenderer`：`R32_UINT` 存储图像（binding 4）+ host-visible 中转缓冲，
   `SubmitCpuBgPlanes(ReadOnlySpan<uint>)` 拷进中转，`RunShader()` 开头 `CmdCopyBufferToImage` 上传。
3. `Frame.slang` 的 `BackgroundPixel()` 开头加快速路径：`debugFlags bit3(=8)` 打开、且
   `kind == KindText`、`0 <= x < 256`、`line < 192`、未开马赛克时，取一次图像样本返回；
   否则落到原路径。仿射/位图/边距列/马赛克全部保持原样。
4. 合成线程（`mm3-cpu2d`，见 §9.3）写双缓冲，发布时交换数组引用 + 版本号；
   模拟线程只在版本号变化时才拷一次。

实测（同轮，游戏内场景）：

| 指标 | GPU 2D（基线） | 混合方案 |
| --- | --- | --- |
| `gpuWaitMs` | 63~75 | **0.0~0.1** |
| `presentMs` | 72~82 | 0.8~18 |
| `presentFps` | **12.9** | **44~79** |
| `gameFps` | 20~22 | 14~18 |
| `submitMs` | 6~8 | 15~18 |

结论：**渲染侧的墙确实被推平了（present 12.9 → ~70）**；但代价是
① 合成线程每帧 28~35ms 抢核、② `SubmitCpuBgPlanes` 每帧 1.5MB 拷进 coherent 内存，
两项合起来让 `gameFps` 反而从 20~22 掉到 14~18。这两条都有明确的解法，见 §10.4。

### 10.3 失败点：CPU 侧的 BG 保真度不够（画面明显异常，用户确认不可接受）

`CpuScanline` 是"文字模式 BG"的最小实现，和 shader 的 `TextBackgroundPixel` 比至少缺两块：

1. **256 色 BG 的扩展调色板没实现**（`runtime/NTRModern/CpuScanline.cs` 的
   `PaintBackgroundLine()` 里 256 色分支直接 `s_palette[index]`）。
   shader 的 `TileColor256()` 是：`DISPCNT bit30` 打开时，用
   `ExtendedPaletteColor(line, EngineABGExtendedPalette + engine, slot*0x1000 + palette*256 + index)`，
   其中 `palette = entry >> 12`、`slot = bg < 2 && (BGxCNT & 0x2000) != 0 ? bg + 2 : bg`。
   DS 上大量游戏（含 MM3 的部分场景）走的就是这条，**猜错调色板 = 整片颜色错**，
   这极可能就是"画面明显坏了"的主因。
2. **马赛克没实现**：快速路径里已用 `BGxCNT bit6` 把开马赛克的 BG 挡回原路径，所以只会少效果、不会错色。

### 10.4 下一轮的最短路径（按顺序）

1. 先修 `CpuScanline` 的 256 色扩展调色板（§10.3 第 1 条），用
   `--ei cpubench 20` 看 `checksum` 变化，再用 §10.2 的接线打开混合方案做画面确认；
2. 把 `SubmitCpuBgPlanes` 的 1.5MB 拷贝从模拟线程挪走：让合成线程**直接写**渲染器
   双缓冲的中转映射内存（`MapMemory` 拿到的指针），模拟线程只做一次"提交版本"；
3. 合成线程压到小核或把 `PreparePalette` 按引擎缓存（现在每行都重取 256 条调色板 =
   每帧约 4.9 万次 VRAM 读，很可能是 28~35ms 里的大头）；
4. 以上都做完，`gameFps` 才有望回到 20~22 并把 `presentFps` 保持在高位。

> 注意区分两件事：**present 侧早就不是瓶颈了**（§7.7、§10.2 都是这个结论），
> 现在真正的墙是**模拟吞吐**（§4：双线程每扫描行信号量交接）。混合方案只是把
> "呈现 78ms" 这条墙换成 "模拟 40ms + 合成抢核" 这条墙。

## 11. 第 29 轮：混合方案终于跑通（画面正确 + gpuWait 归零），只剩 CPU 合成 40~48ms

### 11.1 画面"明显坏了"的真正根因：图块块基址算错

旧合成器（"按图块跨度"那套）里屏幕块基址写的是
`blockY*0x800 + blockX*0x1000`（= `(blockY + blockX*2)*0x800`），
而着色器 `TextBackgroundPixel()` 是

```
block = (size == 3) ? blockY*2 + blockX : blockX + blockY;
entry = VRAM16(screenBase + block*0x800 + (((y>>3)&31)*32 + ((x>>3)&31))*2)
```

两者**对 size==3 是 X/Y 互换，对 size 1/2 是多块布局错位**。只要地图 BG 大于 256×256
（MM3 的地图基本都大于），整片图块就会错位 —— 这就是连续两轮"画面明显坏了"的主因；
§10.3 记的 256 色扩展调色板只是次要问题（也确实存在，已修）。

**做法**：把 `Frame.slang` 的 `BackgroundKind` / `CharacterBase` / `ScreenBase` /
`TileColor256` / `TextBackgroundPixel` 逐行移植到 `CpuScanline`，`ComposeBgPlanes`
直接调这些移植函数。这样"与着色器一致"是**由构造保证**的，不用再靠猜。

### 11.2 逐字移植版：画面正确，但太慢

| 版本 | cpu2d 线程（两引擎合计） | 同轮 A/B `gpuWaitMs` |
| --- | --- | --- |
| 逐像素 + 不走上文那套缓存 | **75~131ms** | flags=0 125~166 / flags=8 108~112 |

画面确认：**用户确认"这次画面对了"**。剩下的纯粹是速度问题。

### 11.3 改回"按图块跨度 + 每行预取"（保留修好的公式）

- 每行每 BG 只算一次：`characterBase/screenBase/size/palette256/scroll/mapY/blockY/extendedSlot`；
- 主调色板 256 条按行预取（`PreparePalette`），替掉逐像素 VRAM 取色；
- 每个图块的 8 个像素共享一次图块表读取，字符行只读 1~2 个字。

| 版本 | cpu2d 线程 | 同轮 A/B `gpuWaitMs` | 备注 |
| --- | --- | --- | --- |
| 11.2 逐像素 | 75~131ms | 125~166 / 108~112 | 画面已确认正确 |
| **11.3 图块跨度** | **40~48ms** | **80~133 / 0.0~0.1** | 快速路径完全生效 |

**`gpuWaitMs` 归零**（同轮 flags=0 是 80~133ms）——渲染侧彻底不是瓶颈了。

### 11.4 当前状态与下一步

现在整帧时间 ≈ `submitMs 15 + 合成抢核`，`gameFps 17~18`（基线 20~22、`presentFps 12~13`）。
合成的 40~48ms 仍然是净亏，下一步按收益排序：

1. **把 9-bank 目录按行解析一次**：现在每个 VRAM 字都要走 9 路 `BankStart` + `VideoMemoryWord`，
   这是 40~48ms 的主项。着色器自己就是这么做的（`PrepareVram` 把 `g_vramCnt/g_vramLayout/
   g_vramCopiesBase` 按行缓存），`CpuScanline` 也有现成的 `PrepareLine` + `VramWordCached`，
   **接上去即可**（每行开头调 `PrepareLine`，取址改用 `VramWordCached`）；
2. 把 1.5MB 平面拷贝从模拟线程挪到合成线程（直接写渲染器的双缓冲映射内存）；
3. 合成线程绑到小核，避免和大核上的模拟抢核；
4. 再谈 `gameFps` 能不能回到 20~22 —— 之后真正的墙又回到**模拟吞吐**（§4）。

### 11.5 逐位缓存版实测 + 一个新结论：3D 背景场景里 BG 已经不是大头

把 9-bank 目录改成"每行解析一次"（`PrepareLine` + `VramWordCached`，与着色器 `PrepareVram` 同构）后：

| 版本 | cpu2d 线程 | 同轮 `gpuWaitMs` |
| --- | --- | --- |
| 11.3 图块跨度（无缓存） | 40~48ms | flags=0 80~133 / flags=8 0.0~0.1（纯 2D 场景） |
| **11.5 + 每行 9-bank 缓存** | **34~43ms** | 纯 2D 场景 0.0；3D 背景场景 62~66 |

顺带加了每帧的 BG 类型诊断（`cpu2d(thread)` 日志尾部）：

```
cpu2d(thread): 34.51 ms/frame ... dispA=0x08 dispB=0x00 kindsA=5/1/1/1 kindsB=1/0/0/0
                                 (1=text 2=affine 3=ext 4=large 5=3D)
```

MM3 主场景的实际配置是 **`DISPCNT bit3 = 1` → 引擎 A 的 BG0 是 3D 层**，BG1/2/3 是文字 BG，
引擎 B 只有 BG0 一层文字。也就是：

- 文字 BG 部分已经被混合方案吃掉了（纯 2D 场景 `gpuWait` 归零可证）；
- **剩下的 62~66ms 是 3D 那一侧**（`Rasterize` + `FinishRendering`）。`polys` 只有 1 也照样 60+ms，
  说明成本来自那两个 pass 的**全屏/全缓冲后处理**（`FinishRendering` 要处理
  `6 * 256*192` 个字的 color/depth/attribute 层），而不是多边形数量。

**所以下一个大目标从"BG"换成"3D 的 Rasterize + FinishRendering"**，量法照旧：
`--ei skip 158`（只留 `RenderFrame`+`Rasterize`+`FinishRendering`）在当前场景直接读 `gpuWaitMs`。

## 12. 第 30 轮：混合方案真正生效（gpuWait 砍掉 40~47%），瓶颈明确变成 3D

### 12.1 最关键的一个 bug：`BgPlaneInvalid` 的语义用错了位置

平面里 `0xFF000000` 的含义是"**这一层**这一帧没有 CPU 数据，请回落 VRAM 路径"，是**按层**的。
但之前的实现是整行先铺 `BgPlaneInvalid` 再画像素 —— 于是文字层里**大量本来透明的像素**
也被当成"没有 CPU 数据"，逐像素回落到整条 VRAM 取址链，快速路径几乎白做
（实测只省 12~15ms，让人误以为"图像/buffer 读取本身很贵"）。

正确做法：

```csharp
destination.Slice(rowBase, BgPlaneWidth).Clear();          // 0 = 该层该像素透明（有效结果）
for (bg in 0..3)
    if (该层没开 || BackgroundKind != KindText)
        destination.Slice(rowBase + bg * 256, 256).Fill(BgPlaneInvalid);   // 整层标"无 CPU 数据"
```

改完之后同一场景的效果（同轮交替，各 3 次）：

| 场景 | flags=0（GPU 2D） | flags=8（混合） | 降幅 |
| --- | --- | --- | --- |
| 2D 地图（`polys=1`） | 73~77ms | **41~46ms** | **≈40%** |
| 3D 内容多（`polys≈220`） | 149~155ms | **76~85ms** | **≈47%** |

同时 `cpu2d(thread)` 掉到 **15.4ms/帧**（之前 34~48ms —— 之前的数字里含大量
"被模拟线程抢核"的等待），`gameFps` 从 22 涨到 **38.7~40.0**。

### 12.2 平面容器：storage image → StorageBuffer

把 BG 平面从 `R32_UINT` 存储图像 + `imageLoad` 换成 `StructuredBuffer<uint>` +
`bgPlanes[(engine*192+行)*1024 + bg*256 + x]`。理由：同一个 warp 的相邻片元读相邻字，
buffer 读是天然合并访问。**注意：单独换容器收益很小（≈几 ms），真正的收益来自 §12.1 的语义修正。**

### 12.3 剩下的钱花在哪（混合开启后的同轮归因）

| 项 | 关闭方式 | 省下的 `gpuWait` |
| --- | --- | --- |
| **3D `Rasterize`** | `debugflags 24`（8+16） | 87~102 → **35~44ms**，即 **≈50ms** |
| OBJ | `debugflags 10`（8+2） | ≈15ms |
| BG | `debugflags 12`（8+4） | ≈10ms（混合已吃掉大部分） |
| 残值（窗口/混合/Cover） | — | ≈25~35ms |

**结论：现在的第一瓶颈是 3D 的 `Rasterize`（≈50ms），第二是 2D 残值（≈30ms）。**
另外两个新诊断位已加好：`debugflags 16` = `Rasterize` 直接返回、`debugflags 32` =
`FinishRendering` 直接返回（在 `Rasterize.slang` 两个入口的开头，push constant 决定、全组一致，
不会造成屏障分歧）。实测在本机场景里 `FinishRendering` 基本是 0，`Rasterize` 才是大头。

> 注意 `presentFps` 仍是 12.6：`gameFps` 已经 40，说明**模拟不再是瓶颈，是 GPU 端还在花 60~90ms**。
> 下一步必须把 `Rasterize` 打下来，画面帧率才会真的上去。

### 12.4 往 3D 里再切一刀：宽屏和两侧 Margin 窗口

又加了一个诊断位：`debugflags 64`（bit6）= **两侧 Margin 窗口的 `Rasterize` 直接返回，只留主窗口**
（`parameters.window != ScreenWindow` 时 return；`window` 在 push constant 里，全组一致，
不会造成屏障分歧）。

同轮实测（混合开启，`--ez cpu2d true`）：

| flags | `gpuWaitMs` |
| --- | --- |
| 8（混合，三窗口全跑） | 33 / 34 / 42 / 41 / 42 |
| 72（8+64，只跑主窗口） | 0.2 / 0.1 / 43 / 57 / 55 |

读数噪声很大（切换瞬间会有 0.1~0.5 的"没有等待"和 43~57 的"追帧"两种状态），
但方向是清楚的：**宽屏的两侧 Margin 窗口吃掉 3D 里相当大一块**。
原因也很直观：`Rasterize` 是 `[numthreads(256,1,1)]`，**一个 256 线程组正好覆盖一整条扫描线**，
而两侧窗口各自只有 `margin3D`（约 40 列）是可见的 —— 组内既有有效也有无效 lane，
于是**整组都不能早退**（`activePixel` 只能屏蔽，`GroupMemoryBarrierWithGroupSync` 还在），
结果为了一共 25% 的列多付了两遍接近全屏的固定开销。

**下一轮的正确解法（按代价排序）**：

1. **把 `Rasterize` 的工作组改小**（例如 `numthreads(64,1,1)`，C# 侧 x 方向 dispatch 改成
   `Width3D/64*scale3D`，`wgXStart = gid.x * 64`）。这样 Margin 窗口里**完全落在 margin 外的组
   可以整组早退**，两侧窗口的成本会随"可见列比例"线性下降。注意 `Rasterize` 里 Stage B 是按
   `tid` 对应像素的，改成 64 线程要给每个线程安排 4 个像素（这一步是整个改动的难点）；
2. 或者给两侧 Margin 窗口单独编一个窄工作组版本的入口（多一个 pipeline，改动更局部）；
3. 短期可验证的上界就是 `debugflags 64`：它代表"两侧窗口完全免费"时能拿到的帧时间。

## 13. 第 32 轮：跳过"3D 输入没变"的帧（presentFps 10~12 → 32~68）

### 13.1 先否掉一个假设

用 `debugflags 72`（两侧 Margin 窗口的 `Rasterize` 直接返回）在**冻结场景**做同轮 A/B：

| flags | `presentMs` |
| --- | --- |
| 8（三窗口） | 78.7 / 146.6 / 80.8 / 71.5 / 83.0 / 77.5 / 90.0 / 89.1 / 89.2 / 90.0 / 82.5 / 75.6 |
| 72（只主窗口） | 79.6 / 75.8 / 85.4 / 78.7 / 81.0 / 73.7 / 81.2 / 77.0 / 81.4 / 79.4 / 92.6 / 78.3 |

**没有可分辨差异** —— 上一轮在 `gpuWait` 上看到的"两侧窗口很贵"是测法噪声
（`gpuWait` 在"这一帧没有新内容"时会读到 0.0，和真实成本混在一起）。
**所以别为 Margin 窗口做工作组重构。**

### 13.2 真正的收益：3D 输入整帧没变就整段跳过

`Rasterize` + `FinishRendering` 的**全部输入**都来自每帧上传的那块帧缓冲
（VRAM 快照 + 寄存器 + 多边形 + 渲染头）。所以：

```csharp
// TryUpload():每帧对整帧缓冲做一次 FNV-1a（660KB ≈ 0.3ms）
_frameUnchanged = hash == _lastFrameHash && !_hdTexturesDirty;
// RunShader():输入没变就不派发 Rasterize / FinishRendering，
// rendering 缓冲里还是上一帧的结果，DrawFrame 照常读它。
foreach (uint window in skip3D ? [] : windows) { ... }
```

开关：`FrameRenderer.SkipUnchanged3D`（**默认开**），运行期可用
`am broadcast -a io.github.mm3recomp.diag --ez skip3d false` 关掉做对照。

同轮实测（混合开启，同一场景）：

| 状态 | `presentFps` | `gpuWaitMs` |
| --- | --- | --- |
| 关（每帧都重画 3D） | 10~12 | 74~83 |
| **开（默认）** | **32~68** | 0（未变帧）/ 30~54（变化帧） |

即 MM3 的场景里**大量帧的 3D 输入完全一样**（静止的 3D 背景），这 50ms 现在整段省掉。

### 13.3 现在的瓶颈：`submitMs` 14~17ms（模拟线程上的 1.5MB 平面拷贝）

`presentFps` 已经 32~68，但 `gameFps` 只有 12~19，`intervalMs ≈ 65`，`submitMs 14~17`。
下一步（收益明确、改动局部）：

1. 把 `SubmitCpuBgPlanes` 的 1.5MB 拷贝从**模拟线程**挪到**合成线程**：
   渲染器开两块 host-visible 映射缓冲，合成线程直接写"后缓冲"，写完交换，
   模拟线程只做一次"提交这一块"的标记；
2. 合成线程再压低优先级/绑小核（它现在在 15~42ms 之间波动）；
3. 之后才轮到"窗口/混合/Cover 那 ~30ms 残值"。

## 14. 更正（第 33 轮）：§12 的"混合方案收益"是**假的**，别再引用

### 14.1 现象

给平面加了"整行没画出一个像素就回落"的保护并打出计数后，稳定看到：

```
cpu2d(thread): 39.02 ms/frame ... kindsA=5/1/1/1 kindsB=1/0/0/0
W cpu2d: 576 行/层没有 CPU 结果，已回落 VRAM
```

**576 = 192 行 × 3 层** —— 也就是引擎 A 的 BG1/BG2/BG3（全是文字 BG）**每个像素都没画出来**。
它们回落之后，混合方案等于什么都没替换，`gpuWait` 回到 59~63ms（与不开混合同量级）。

### 14.2 结论：§12 那张表不能用

§12 里 `flags=8` 那个"−40~47%"是在**没有回落保护**的前提下测出来的：
那版把"没画出来的像素"当成"整层透明"，于是**这 3 层在 GPU 侧被整个吃掉**——
画面缺层、`gpuWait` 当然变小。这不是优化，是渲染被裁掉了。
用户侧的现象也吻合：标题界面下屏不显示、右侧 ABXY 按钮消失。

**所以：混合方案目前没有任何可信收益，默认关闭（本来也只在 `--ez cpu2d true` 时启用）。**

### 14.3 下一步必须先查的（不是性能问题，是正确性问题）

引擎 A 的 BG1/BG2/BG3 在 CPU 侧全透明，而着色器画得好好的。逐字移植的代码在
`TextPixel()` 里，最可能的差异点：

1. `CharacterBase/ScreenBase` 对引擎 A 的 `DISPCNT>>24 / >>27` 叠加（MM3 很可能用了这两个域）；
2. `VramWordCached` 只返回**第一个命中 bank**，而着色器 `VRAMWord` 是 9 个 bank **按位或**；
3. `PrepareLine` 的 bank 目录缓存键（`(frame, line)`）与本函数的行循环是否一致。

**排查方法（便宜且确定）**：加一个诊断，对同一行同一像素分别用
CPU 移植版与"直接调 `VideoMemoryWord` 逐字复算"两条路径取值，打印不一致的第一个像素
（x, bg, 期望/实际）。不要再用"画面看起来对不对"来当调试验证 —— 这一轮就是被它骗了。

### 14.4 补充验证结果（第 34 轮）：自比对通过，但**混合方案仍然是画面问题的元凶**

加了两件事：

1. `--ez cpudump true` → `CpuScanline.ComparePlaneAgainstExact()`：把"按图块跨度"的平面结果与
   逐像素精确版 `TextPixel()` 逐点比对（2 引擎 × 3 行 × 4 层 × 256 像素）。
   结果 **`checked=3072 mismatches=0`** —— 两条 CPU 实现完全一致。
2. 把图块表/字符取址从 `VramWordCached`（只返回第一个命中 bank）换成
   `VramWordUncached`（和着色器 `VRAMWord` 一样对 9 个 bank 按位或）：
   "576 行/层没有 CPU 结果"的数量**不变** —— 不是 bank 缓存/多 bank 合并的问题。

然后做了一次决定性的画面复核：**显式 `--ez skip3d false`（关掉静态 3D 跳过）+ 混合开启**，
结果用户侧仍然是"下屏不显示、右侧 ABXY 按钮消失"。

**所以：§14.2 的结论成立 —— 混合方案（`debugFlags bit3`）在当前实现下会吃掉画面内容，
必须先当作正确性 bug 处理，不能用来算收益。默认关闭。**

两条 CPU 路径一致却仍然错，说明错误在**两边共享的假设**里，最可能是：

1. `BackgroundPixel()` 的快速路径在**边距列 / Insets / Cover 层**这些
   "非标准 `(line, engine, x)` 组合"的调用点上取平面取错了行/引擎
   （`TryInsetColor(uint(pixel.y), engine, pixel.x, …)` 就是这种调用）；
2. 或者着色器里 `line`/`engine` 与平面布局 `(engine*192 + 行)` 的对应关系在**下屏**不成立。

**下一步的做法（不要再靠肉眼）**：给快速路径加一个"自证"诊断 —— 在着色器里同时算
快速路径与原始 VRAM 路径，不一致时把 `(window, line, engine, bg, x, fast, slow)` 写到
`rendering` 缓冲的保留区，由 C# 读回并打印前若干条不一致。这样一次运行就能定位到
具体调用点的参数规律，不用猜。

### 14.5 第 35 轮：`SkipUnchanged3D` 的一个真实缺陷 + 它只在静态场景有用

**缺陷（已修）**：`_lastFrameHash` / `_frameUnchanged` 在帧缓冲重建（分辨率变化、
swapchain 重建、首次 `CreateBuffers`）后没有复位。重建后 `rendering` 是空的，
如果新一帧的内容哈希恰好等于重建前的哈希，就会跳过 3D —— 表现正是"3D 背景整块不见"。
修法：`CreateBuffers()` 末尾 `_lastFrameHash = 0; _frameUnchanged = false;`。

**scene 依赖（实测）**：在 3D 内容每帧都在动的场景（`polys 219~228`）里开 `skip3d`，
`gpuWait` 仍是 148~158ms —— **没有任何收益**，因为哈希每帧都变。它只在"3D 输入整帧不变"
的场景（标题界面、暂停菜单、静止地图）**才**有效，那时 `presentFps` 能到 32~68。

**所以它保持默认关闭**（`FrameRenderer.SkipUnchanged3D = false`），作为场景相关的可选优化；
要验证就用 `--ez skip3d true`。**启用的前提是先把 §14.4 的混合方案正确性问题解决**，
否则两种缺层现象会混在一起，分不清是谁造成的（第 33 轮就是在这里绕了一圈）。

### 14.6 第 36 轮：着色器自证跑出来了，结论很干脆 —— 混合方案**停用**

按 §14.4 的方案加了着色器内自证（`--ez bgdiag true`，`debugFlags bit7 = 128`）：
`BackgroundPixel()` 同时算快速路径与原路径，不一致就 `InterlockedAdd` 往
`diagRecords`（绑定点 5，256 字，每条 8 字：window/line/engine/bg/x/fast/slow/kind）写一条，
**并且返回原路径结果**（开着诊断时画面一定是对的）；`--ez bgdump true` 读回并打印。

跑了 8 秒实机：**`bgdiag: count=0`（零不一致）**。加上 CPU 侧自比对 3072 像素零差异，
说明**平面数据与着色器取址都是对的**。

但用户侧仍然报告"下屏不显示、右侧 ABXY 消失"。两者放在一起只能得出一个结论：
**"逐像素相等"解释不了画面差异，混合方案里还藏着别的副作用，而我在当前预算内定位不了它。**

同时这一轮也确认了它的**实际替换量接近于零**：`576 行/层回落` 说明引擎 A 的 BG1/2/3
在 CPU 侧整层透明（自证因此对这几层根本没有覆盖），只有引擎 B 的 BG0 真正走了快速路径。

**决定（本轮已落实）**：

```slang
// Frame.slang:BackgroundPixel()
if ((parameters.debugFlags & 8u) == 0) return BackgroundPixelSlow(...);
// bit3 打开时也仍然只在"自证一致"的情况下才用快速路径，且默认不再打开 bit3
```

即：**混合方案停用**（`debugFlags bit3` 不再默认打开，也不建议打开）；
诊断设施（`bgPlanes` 绑定 4、`diagRecords` 绑定 5、`bgdiag`/`bgdump`/`cpudump`）全部保留，
等真正搞清楚"为什么逐像素相等画面却变"再接。

### 14.7 这一条线到这里的净结果（避免后来人重复劳动）

| 尝试 | 结论 |
| --- | --- |
| CPU 扫描线只做 BG、GPU 留 OBJ/窗口/混合 | **不可用**：CPU 侧 BG1/2/3 整层透明，替换量≈0，且有未定位的画面副作用 |
| 平面容器 image → StructuredBuffer | 单独无收益 |
| `BgPlaneInvalid` 语义（按层 vs 按像素） | 按层的版本**会把整层吃掉**，已有"整行无像素→回落"保护 |
| CPU 合成器逐字移植着色器文本 BG 路径 | **正确性是对的**（用户确认过一次、自比对零差异），保留这套实现 |
| 两条 CPU 实现自比对 / 着色器自证 | 都通过，说明数据链路没问题；问题在别处 |

**如果下一轮还要继续这条线**，第一件事不是改代码，而是**用屏幕录像/截图确认"缺"到底是什么**：
是下屏整块黑、还是只有 2D 层缺失、还是 UI 覆盖层没合成。三种情况指向完全不同的位置。

### 14.8 截图取证的两个坑（第 37 轮踩到的，别再踩）

想用"截图 + 像素统计"来客观判断"缺了什么"（不靠肉眼），结果卡在取图这一步：

1. **`adb exec-out screencap -p > x.png` 在 PowerShell 里会把 PNG 写坏**：
   `>` 是文本重定向（默认 UTF-16LE），得到的是 14~17MB 的垃圾文件，
   `System.Drawing.Image.FromFile()` 直接报"内存不足"。
   **正确做法**：
   ```powershell
   adb shell screencap -p /sdcard/x.png
   adb pull /sdcard/x.png C:\Games\MM3\work\shots\x.png
   ```
2. **冻结场景也不保证两帧完全一致**：`--ez freeze true` 只把模拟线程停住，
   应用自己的 UI 覆盖层/光标还在动，所以两次 `screencap` 的哈希必然不同
   （实测同一状态下 `a.png` 与 `c.png` 哈希就不同）。要比对必须按"区域统计"比，
   不能比整图哈希。

下一轮用 pull 取图 + 分区（上屏/下屏/左右边距）平均亮度与直方图比对，
就能客观回答"下屏到底是黑的、还是只有 2D 层缺失"。

### 14.9 客观取证结果（第 38 轮）：当前版本的画面**没有缺**

按 §14.8 的正确姿势取图（`screencap -p /sdcard/x.png` + `adb pull`，2560×1600 有效 PNG），
对同一场景做"混合关 / 混合开"两张图的客观比对：

| 图 | 上 1/3 | 中 1/3 | 下 1/3 |
| --- | --- | --- | --- |
| `p1`（`cpu2d false, debugflags 0`） | mean=92.2 dark=1% | mean=95.2 dark=0% | mean=95.5 dark=0% |
| `p3`（`cpu2d true, debugflags 8`） | mean=92.2 dark=1% | mean=95.2 dark=0% | mean=95.5 dark=0% |

再按 8 像素网格做逐点比对：**64000 个采样点里只有 38 个不同（0.06%），最大通道差 523**
（那 38 个点是动画/光标的抖动）。

**结论：当前这版（带"整行无像素就回落"保护 + 自证门控）开不开混合方案，画面统计上完全一致，
没有"下屏整块黑"或"整层缺失"。** 之前几轮反馈的"缺下屏/缺按钮"对应的是更早的构建
（没有回落保护、且 `SkipUnchanged3D` 默认打开的那两版）。

所以：

- "缺层"这条线**可以结案**：不是当前的渲染路径问题；若再现，先按 §14.8 取图，
  看三个分区统计有没有垮掉，再谈代码。
- 混合方案仍然**不值得开**（`576 行/层回落` → 实际替换量≈0，且开 bit3 会**多算一遍**原路径，
  纯粹更慢）。它现在的价值只是"自证诊断的载体"。
### 14.10 第 39 轮：整帧去重（`SkipUnchangedFrame`，默认关，尚未实测）

思路与 `SkipUnchanged3D` 一致、但范围更大：**输入（整帧哈希）与绘制参数（`DrawParameters` 逐字段相等）
都没变时，连 `DrawFrame` 也一起跳过** —— `output` 图像里还是上一次合成的结果，
后面照常 blit 到 swapchain。同输入同参数 ⇒ 同输出。

实现要点（`FrameRenderer.RunShader()` 开头）：

```csharp
bool skip3D = SkipUnchanged3D && _frameUnchanged;
bool skipEverything = skip3D && SkipUnchangedFrame && _outputValid && _lastDrawParameters.Equals(parameters);
if (skipEverything)
{
    Barrier(_output, General, TransferSrcOptimal, ShaderWrite, TransferRead, Compute, Transfer);
    return;                       // 不派发 Rasterize / Finish / DrawFrame
}
_lastDrawParameters = parameters;
```

`_outputValid` 在输出图像重建时复位（`CreateOutput`/`DestroyOutput`），
避免"新图像 + 哈希恰好相同"导致空图。开关：`--ez skipframe true`。

**状态：实现了、编译通过、装在设备上，但还没测到数** ——
这一轮测的时候游戏没进（`logcat` 里连 `perf:` 都没有），所以没有 `presentFps/gpuWait`。
下一轮第一件事：进游戏后按 `skipframe=false / true` 交替采样，看在静止场景
（菜单、暂停、静止地图）能不能把 `gpuWait` 打到 0；动起来的场景预期无变化（哈希每帧都变）。
### 14.11 第 40 轮：整帧去重实测成功，**已默认开启**

同轮 A/B（游戏内，`polys=1`，切开关后各取 3 条）：

| 开关 | `presentFps` / `gpuWaitMs` |
| --- | --- |
| `skipframe=false` | 6.9/134、6.5/174、5.1/193（以及 11.2/193、4.8/202） |
| **`skipframe=true`** | **44.1/0.0、58.2/0.0、71.0/0.2** |

画面静止的那些帧整段跳过 `Rasterize + Finish + DrawFrame`，`gpuWait` 直接归零；
场景一动就退回原路径（哈希每帧都变），数值立刻回到 130~200ms。默认开启后再看：

```
gameFps=16.0 presentFps=120.0 gpuWaitMs=0.5 presentMs=8.5   <- 静止
gameFps=20.6 presentFps=25.1 gpuWaitMs=150.4                <- 在动
```

**结论**：`SkipUnchangedFrame` 默认开（`= true`），且**不再依赖** `SkipUnchanged3D`
（整帧跳过本身就包含 3D，`skipEverything` 里已去掉 `skip3D &&`）。
`SkipUnchanged3D` 仍是可选（默认关）。

安全性论证：跳过条件是"整帧哈希相同 **且** `DrawParameters` 逐字段相同 **且** 输出图像已渲染过
（`_outputValid`）"，即同输入同参数 ⇒ 同输出；输出图像重建时 `_outputValid` 复位，
避免"新图像 + 哈希恰好相同"产生空图（上一轮 `SkipUnchanged3D` 的缺陷就是这一类）。
**仍待一次人眼确认**：静止画面是否真的没有卡住/残留。
**人眼确认结果（第 40 轮末）**：用户确认"**下屏恢复正常了**"，整帧去重默认开保留。
但仍反馈"帧数很低"—— 因为**场景在动的那些帧**仍然是原路径：`gpuWait` 130~200ms。
也就是说整帧去重只解决了"静止帧"，**动起来的帧一点没省**，这正是下一步唯一的主战场。

### 14.12 下一步（把"在动的帧"打下来）

`polys=1`、`lay=1` 的纯 2D 场景 `gpuWait` 就有 130~200ms，而 §12.3 的归因显示其中：
3D `Rasterize` ≈50ms、BG 取址≈大头、OBJ ≈15ms、残值≈30ms。
在"CPU 只做 BG"这条线被证明替换量≈0（§14.9）之后，能动的只剩两条：

1. **让 `Rasterize` 在"3D 输入没变但 2D 变了"的帧也跳过** —— 现在的 `SkipUnchanged3D` 用的是
   **整帧**哈希，2D 一变就跟着重画 3D。把哈希范围收窄成"3D 相关的部分"
   （多边形区 + 渲染头 + DISP3DCNT 这些），就能在"3D 静止、2D 在动"的常见场景里省掉那 50ms。
   **这是当前性价比最高的一步**，而且哈希范围收窄的风险可控（就是要保证把 3D 用到的输入全圈进去）。
2. 之后再回到 BG：GPU 侧的内联/分块/occupancy 都试过了（§3 六条负结果），
   剩下的是"把 BG 的逐像素取址改成按图块批处理"的大改 —— 代价高、且有 §4.5 那次"变差一倍"的前车之鉴。
### 14.13 为什么"收窄 3D 哈希"不能想当然地做（第 41 轮结论：先别动）

§14.12 的第 1 条（把 `SkipUnchanged3D` 的哈希从整帧收窄到"3D 相关部分"）本来是性价比最高的一步，
但先做了一次"3D 到底读哪些输入"的核对，发现**没有想象中那么好切**：

`Rasterize.slang` 的纹理采样最终都走 VRAM：

```slang
uint TextureByte(uint address)  { return VRAM8(0, Texture, address); }
uint TextureHalf(uint address)  { return VRAM16(0, Texture, address); }
uint TexturePaletteColor(...)   { return VRAM16(0, TexturePalette, address); }
```

也就是说 3D 的输入除了「渲染头 + 多边形 + `DISP3DCNT` 等寄存器」之外，
还包括**当前映射成 `Texture` / `TexturePalette` 的那几个 VRAM bank 的内容**，
而这些 bank 的映射关系是**逐行**由 `VRAMCNT` 决定的（`BankStart()` 的 9 路表）。

所以要正确地收窄，哈希必须覆盖：
1. 渲染头（`RenderingOffset` 起 `RenderingHeaderWords` 个字）；
2. 多边形区（`_polygonsOffset` 起 `_polygonBytes`）；
3. **每一行**里被映射为 `Texture` / `TexturePalette` 的 bank 内容（按该行的 bank 目录去算地址）；
4. `hdTextures` 缓冲（已有 `_hdTexturesDirty` 兜底）。

第 3 条一旦做错，就是"3D 贴图变得不复位"这种极难复现的花屏，收益却只是省掉 50ms 的重画。
**在本轮预算内没有条件把它做对并验证，所以先不做**，把结论留在这里：
下一轮要动它，必须先把"逐行 Texture bank 地址集合"算出来并写进哈希，
并且用 `--ez freeze true` + 旋转/缩放 3D 视角做逐帧截图比对来验证没有卡住。
### 14.14 整帧去重在游戏内的实际命中率（第 42 轮实测）

连续取 40 条 `perf:` 采样，统计 `gpuWaitMs < 1.0`（= 命中去重）的比例：

```
samples=40  dedup_hits=12 (30%)
非命中帧: gpuWaitMs ≈ 240~246ms（同一场景）
```

**结论：整帧去重在真实游玩中只命中约 30% 的帧。** 剩下 70% 的帧仍要付 240ms 左右。

这也解释了"静止时 presentFps 120、一动就只有 4~14"的手感：
去重是个"补丁"，不是解法。**下一轮真正要动的还是那 240ms 本身**，而它的归因已经很清楚：
3D `Rasterize` ≈50ms + 2D `DrawFrame`（BG 取址为主）≈150ms + 其余 ≈40ms。

另一个值得查的方向（成本低）：**为什么去重只命中 30%** —— 整帧快照里很可能包含每帧都会变、
但**不影响画面**的字（VBlank/计数器/时间戳类寄存器）。如果能把这些"易变但无关"的字排除，
命中率可能大幅上升，等于把 240ms 的帧也变成 0.0ms。做法：对同一场景连续采样两帧的快照，
逐字 diff 出"每帧必变"的字，再逐个确认它是否真的影响 2D/3D 输出（用 freeze + 截图比对验证）。
**这是当前性价比最高的一步**，比 §14.13 的逐行 Texture bank 哈希风险低得多。
### 14.15 帧快照逐字 diff 的实测结果（第 43 轮）——去重命中率低的原因清楚了

加了 `--ez framediff true`（`FrameRenderer.ReportFrameDiff()` 抓连续两帧快照逐字 diff）：

```
framediff: 778/188440 words changed:
 21(0xF->0x0) 60(0x400F->0x0) 91(0xF->0x0) 130(0x400F->0x0) 161(0xF->0x0) 200(0x400F->0x0) ...
```

三个事实：

1. **每帧只有 0.4% 的字在变**（778 / 188,440），其余 99.6% 完全一样；
2. 变化的字**每行两个，下标固定**：`21, 60, 91, 130, 161, 200, …`（步长 39/31 交替，
   和 `WordsPerLine = 70` 对齐）→ 落在每行快照里的**同一批寄存器槽位**；
3. 变化的值是 **`0xF ↔ 0x0`** 与 **`0x400F ↔ 0x0`** —— 不是数据在动，而是
   **"有值 / 被清成 0" 在交替**。

这三点合起来说明：去重只命中 30% **不是哈希太严**，而是这些寄存器确实每帧在变
（很可能对应亮度/淡入淡出一类的 BLD 寄存器，`0xF`/`0x400F` 是它们的系数位）。
所以 §14.14 里"排除易变但无关的字"这条路**大概率走不通** —— 这些字看起来是**有关的**。

**接下来的正确做法**：先把这两处寄存器**定位到具体名字**（每行 70 字 → 212 字节，
用 `Common.slang` 里的寄存器偏移表反查 `21*4=0x54`、`60` 相对引擎 B 基址 `0x6C`），
再判断它们是否真的影响当前帧的可见输出：
- 若无关（比如只是状态位）→ 排除它们，去重命中率会大幅上升；
- 若有关（BLDY 这种）→ **放弃这个方向**，回去打那 240ms 本身。
### 14.16 第 44 轮：试着把抖动字排除出哈希（`SkipJitterWords`，实验，**默认关**）

实现：`Update3DChangeState()` 里对 `i < VisibleLines * WordsPerLine` 的字，
跳过 `i % WordsPerLine == 21` 与 `== 60` 这两个槽位（即 §14.15 里实测每帧抖动的那两个）。
开关：`--ez skipjitter true`。

同轮交替采样（各 8 条 `perf:`）：

| `skipjitter` | 去重命中 | 平均 `gpuWait` |
| --- | --- | --- |
| false | 3/8 | 53ms |
| true | 6/8 | 1ms |
| false | 7/8 | 0ms |
| true | 4/8 | 77ms |

**这组数据不能下结论** —— 场景本身在"静止/在动"之间来回切，
采样窗口内的场景状态不一致（第二组 false 也是 7/8 命中、0ms）。
要用它必须固定场景（`freeze`）后交替开关各取多次，而本轮预算不够。

**因此 `SkipJitterWords` 保持默认关。** 还欠两件事才能定论：
1. 固定场景下的同轮 A/B（`freeze true` + 交替 `skipjitter`），确认命中率真的提升；
2. **人眼确认亮度过渡/淡入淡出没有被冻住** —— 槽位 21 落在引擎 A 的 `0x54`，
   按 DS 寄存器表那是 `BLDY`（主亮度衰减系数），`0x400F↔0x0` 的抖动如果真是它在变，
   排除它就会把"渐亮/渐暗"冻住。这是这条路上最大的风险点。
### 14.17 测量陷阱：`freeze` 不能用来测整帧去重（第 45 轮）

想在固定场景下做 `skipjitter` 的同轮 A/B，用了 `--ez freeze true`，结果**三种设置全是 0/5 命中**：

```
skipjitter=false hits=0/5
skipjitter=true  hits=0/5
（重复三轮，完全一致）
```

原因是 `freeze` 的语义就是"把模拟线程停住、**并强制呈现端每帧重跑全部 pass**"（§1.1 里
`DebugForceRender` 的用途），它**绕过的正是整帧去重要跳过的那些 pass** —— 于是去重永远不命中。

**所以测整帧去重（`SkipUnchangedFrame` / `SkipJitterWords`）必须用"自然静止的场景"**：
标题界面、暂停菜单、打开对话/物品栏不动的时候。不能用 `freeze`，那不叫固定场景，叫关掉被测路径。
### 14.18 结论：`SkipJitterWords` 无效，这条线关掉（第 46 轮）

`freeze` 不能用来测（§14.17），改用**长窗口同轮对比**（各 45 秒、各 40 条 `perf:` 采样，
场景混合相近）：

| `skipjitter` | 去重命中 | 平均 `gpuWait` |
| --- | --- | --- |
| false | 14/40（35%） | 149ms |
| true | 16/40（40%） | 139ms |

**35% → 40%、149ms → 139ms，落在噪声范围内 —— 排除那两个抖动槽位并不能让去重明显多命中。**

原因也说得通：§14.15 里那 778 个变化字里，抖动槽位只占每行 2 个（384 行 = 768 个 ≈ 全部），
但它们**本身就随画面在变**（不是无关噪声）；把它们排除之后，剩下的字照样会让哈希变。

**所以"提高整帧去重命中率"这条线到此为止**，`SkipJitterWords` 保持默认关、不再维护。
`SkipUnchangedFrame` 维持现状（抓到 30~40% 的静止帧就是它的上限，这已经很有价值）。

**接下来只剩一条路**：直接打那 130~240ms 本身。归因早就清楚（3D `Rasterize` ≈50ms，
BG 取址链是 2D 大头，OBJ ≈15ms，残值 ≈30ms），可选手段也都试过了（§3 六条负结果、
§14.6 CPU 合成否掉）。剩下唯一没走的是**把 BG 的逐像素取址改成按图块批处理（compute + groupshared）**——
代价大、且 §4.5 有"tile-row 变差一倍"的前车之鉴，需要一次完整预算并配严格 A/B。
## 15. 剩下唯一一条路的**施工图**（下一轮照这个做，别再绕）

目标：把 `DrawFrame` 里 BG 的**逐像素随机取址**改成**按图块批量取址**。
这是唯一还没试过的方向（§3 的六条负结果都是"改内联/占用/调用数"，没有一条改过取址结构）。

### 15.1 现状（要改的就是这三处）

1. `Frame.slang` 入口 `[shader("compute")] [numthreads(8,8,1)] void DrawFrame(uint3 id)`：
   **一个线程 = 一个输出像素**，函数体从 `int x = int(id.x / parameters.scale) - int(parameters.margin);` 开始；
2. `GraphicsColor(line, engine, x, ...)` → 按 priority 循环 4 个 BG，
   每个 BG 命中时调用 `BackgroundPixel(line, engine, bg, kind, x)`；
3. `BackgroundPixel` → `TextBackgroundPixel(line, engine, bg, pixel)`：
   **每像素**读一次图块表条目（`VRAM16(screenBase + ...)`）+ 一次字符数据（`VRAM8`）。

也就是说，同一个 8×8 图块的 8 个像素会**各读一次同一张图块表条目** —— 这就是 8 倍冗余。

### 15.2 改法（两步，先做第一步就能量收益）

**第一步（低风险，先做）**：`DrawFrame` 改成"一个线程负责一整块 8×8 图块"，
把现有函数体（1004~1036 行）包成一圈 `for (int ty = 0; ty < 8; ty++) for (int tx = 0; tx < 8; tx++)`，
内部用 `id.x * 8 + tx` / `id.y * 8 + ty` 计算原坐标；
C# 侧 `FrameRenderer.RunShader()` 把 DrawFrame 的 `CmdDispatch` 从
`(_outputWidth + 7) / 8, (_outputHeight + 7) / 8` 改成 `((_outputWidth + 63) / 64, ...)`。

- 收益来源：每次线程启动只做一次 `PrepareVram(line)`、一次寄存器/参数读取，行内常量复用 8 次；
- 风险低：像素→输出的映射没变，只是换了个线程来做；
- **预期收益不确定**（可能 10~30%，也可能 0），必须同轮 A/B。

**第二步（真正的 8 倍）**：把 `TextBackgroundPixel` 拆成"按行取图块条目 + 按像素取字符字节"：
在 `GraphicsColor` 里对每个命中的 BG 先算一次 `entry`（用行首像素的 x），
再对 8 个像素复用同一个 `entry`（注意 `tileX` 翻转、图块边界、`mapX` 跨 tile 的情况）。
这一步才真正消掉 8 倍冗余，但要把 `BackgroundPixel` 的签名扩成"接受预先算好的 span 信息"，
**改动面比第一步大，务必在第一步量过之后再决定**。

### 15.3 必须先设好的护栏（否则又会重演"画面坏了/收益是假的"）

1. **任何改动都不能默认开**：加一个 push-constant 位（比如 `debugFlags bit8 = 256`）切换新路径，
   默认走老路径；
2. **验证三件套**（本文件已经有的工具，直接复用）：
   - 同轮 A/B：`gpuWaitMs` / `presentFps`（§1.1）；
   - 客观画面比对：`screencap -p /sdcard/x.png` + `adb pull` + 分区统计/网格 diff（§14.8/§14.9），
     **默认路径 vs 新路径**各截一张，差异必须落在动画噪声量级（参考值：0.06%）；
   - 若新路径依赖平面数据，还要过 `--ez bgdiag true` 的自证（§14.6）。
3. **提交纪律**：能跑起来就先 commit（第 28 轮丢过一整份实现，见 §10.1）。

### 15.4 如果第一步也量不出收益

那就说明 2D 的 130~240ms **不是"每次取址的开销"，而是"每个像素的固定成本"**（和 §4.3 的结论一致：
成本与画面内容无关）。那种情况下这条路也走不通，**安卓端的性能就停在这里**，
应该转而向用户说明现状（静止帧 120fps / 动帧 4~14fps），而不是继续消耗轮次。
### 15.5 施工图第一步已落地（第 48 轮，**未实测**）

`Frame.slang`：把 `DrawFrame` 的函数体原样搬进 `MM3_NOINL void DrawFramePixel(uint2 outPixel)`
（内部仍用 `uint3 id = uint3(outPixel, 0)`，所以 `id.xy` 那些语句一行没改），
新的 `DrawFrame` 只做分派：

```slang
if ((parameters.debugFlags & 256u) != 0)      // bit8
{
    uint2 base = id.xy * 8u;
    for (uint ty = 0; ty < 8; ty++)
        for (uint tx = 0; tx < 8; tx++)
            DrawFramePixel(base + uint2(tx, ty));
    return;
}
DrawFramePixel(id.xy);
```

`FrameRenderer.RunShader()`：dispatch 跟着变
`uint drawTile = (parameters.DebugFlags & 256u) != 0 ? 8u : 1u; drawGroup = ThreadGroupSize * drawTile;`
→ 开 bit8 时按 `/64` 派发，关着时与原行为完全一致。

**状态：编译通过、装上设备、**默认关（bit8 不开）**，但没取到数** ——
这一轮测的时候游戏没进去（`logcat` 里没有 `perf:` 行），四次采样全是 `samples=0`。

下一轮第一件事：进游戏后 `--ei debugflags 0` / `--ei debugflags 256` 交替各取 ≥8 条
`perf:`（避开 `freeze`，理由见 §14.17），看 `gpuWaitMs` 有没有变化。
- 有显著下降 → 继续第二步（把图块条目提到行级复用，真正的 8 倍）；
- 无变化 → 按 §15.4 收口：说明 2D 的 130~240ms 是"每像素固定成本"，这条路也走不通。
### 15.6 第 49 轮实况：按施工图动手，**把渲染管线搞坏了**（已回退）

按 §15.2 第一步把 `DrawFrame` 的函数体抽成 `MM3_NOINL void DrawFramePixel(uint2 outPixel)`，
新 `DrawFrame` 只做分派（bit8 时循环 8x8、否则直调一次）。能编译、能装，但装到设备后：

- 进程活着（`pidof` 正常），**SurfaceView `fps: 0`**；
- **`logcat` 里一条 `mm3` 日志都没有** —— 渲染管线根本没起来；
- 没有任何 `perf:` 行，四次采样全 `samples=0`。

回退 `Frame.slang` + `DrawFrame_NoInt64.spv` 到 `19a8369` 后重新构建安装，立刻恢复：
`presentFps=87.9 / 103.8 / 104.2`、`gpuWaitMs=3.3~6.9`。

**两条要记住的教训**：

1. **"能编译 + 能安装 + 进程活着"不等于管线起来了。** 判据是：`logcat -s mm3:V` 里
   有没有 `perf:` 行、`logcat -t 400 | grep ag0dbg-accresp` 里的 SurfaceView `fps` 是不是 0。
   `fps:0` + 无 `mm3` 日志 = 管线创建失败（或入口根本跑不到），不是"游戏没进去"。
2. **§15.3 的"能跑就先 commit"救回了一次**：坏版本已入库，回退只用了两条命令。

**下一轮重开这条路的最小复现（必须先做，别再跳）**：

- 第一步只把函数体抽成 `DrawFramePixel`，`DrawFrame` **只调用一次** `DrawFramePixel(id.xy)`，
  **不加循环、不加 bit8 分支** —— 行为与基线逐像素等价。若这样也 `fps:0`，
  说明问题在"抽函数 + `MM3_NOINL` 嵌套调用"本身（`-O0` 下的栈/寄存器），
  那就改成**复制一份函数体**而不是抽函数。
- 只有这一步通过（有 `perf:` 行、画面正常、指标与基线同量级）之后，才允许加循环。
### 15.7 最小复现的结论：**“把函数体抽成独立函数”这件事本身就会搞坏管线**（第 50 轮）

严格按最小复现做：`DrawFrame` 的函数体原样搬进 `MM3_NOINL void DrawFramePixel(uint2 outPixel)`，
入口**只调用一次** `DrawFramePixel(id.xy)`，**不加循环、不加 bit8 分支**，逐像素与基线等价。
`slangc` 编译通过（87,596 字节），装到设备后：

- 进程活着（`pidof` 正常）；
- **SurfaceView `fps: 0`**；
- **`logcat -s mm3:V` 里一条 `perf:` 都没有**。

回退 `Frame.slang` + `DrawFrame_NoInt64.spv` 到 `19a8369` 重新构建安装，立刻恢复
（`presentFps=105.0 / 96.5`、`gpuWaitMs=3.2~3.6`）。

**结论：不是循环的问题、也不是分支的问题 —— 是"给这个入口再加一层非内联调用"本身。**
Adreno + `-O0` + 这个入口本来就贴着寄存器/栈上限（§2.2 里 `-O1` 就被拒过），
再套一层 `MM3_NOINL` 调用就直接创建管线失败。

**所以 §15 的施工图必须改**：
- 不要"抽函数"，要试就**复制一份函数体**（`DrawFrameTiled` 里把那段代码再写一遍，
  各自 `[shader("compute")]` 各自独立）；
- 或者干脆**换一个独立的 entry point**（比如 `DrawFrameTiled`），C# 侧按需绑定不同 pipeline，
  这样两条路径的 SPIR-V 各自独立，互不叠加调用深度。

这也解释了第 48 轮那次为什么坏 —— 同一个原因。
### 15.8 第 52 轮：独立 entry point 也崩 —— **这条路彻底关掉**

按 §15.7 的修正方案实现：`Frame.slang` 里用**复制函数体**的方式新增独立入口 `DrawFrameTiled`
（`[numthreads(8,8,1)]`，一个线程做整块 8x8），单独编成 `DrawFrameTiled_NoInt64.spv`（88,136 字节），
csproj 加 `ShaderEntry`，`FrameRenderer` 里单独建管线（`try/catch` 包住，失败只记日志）
并在 `debugFlags bit8` 时绑定它（默认关，主路径不受影响）。

结果：装到设备后 **SurfaceView `fps: 0`、`logcat` 里一条 `mm3` 都没有，pid 每次都变** ——
这是**原生崩溃/进程重启**的特征（托管异常会被 `catch` 住并记日志，不会连早期日志都没有）。
回退 `NDSRenderer.csproj`、`FrameRenderer.cs` 和那个新 `.spv`，重新构建安装后立刻恢复
（`presentFps=108.3 / 94.4`、`gpuWaitMs=3.2~3.7`）。

**三次尝试、三种方式，全部崩在同一个地方**：

| 第几次 | 做法 | 结果 |
| --- | --- | --- |
| 48 轮 | 抽出 `DrawFramePixel` + 循环 8x8 | `fps:0`，无 mm3 日志 |
| 50 轮 | 只抽出 `DrawFramePixel`、入口调一次（逐像素等价） | `fps:0`，无 mm3 日志 |
| 52 轮 | **复制函数体**成独立 entry `DrawFrameTiled`，另一个 pipeline，默认不绑定 | `fps:0`，pid 反复重启 |

**结论：在当前结构下，任何"再来一份 DrawFrame 家族实现"的做法都会让 Adreno 崩掉**
（很可能是这个入口本来就贴着驱动的寄存器/栈上限，多一份就爆）。**§15 的施工图作废，不要再试。**

**如果以后还要动 2D 合成**，只能换架构 —— 例如把 2D 合成拆成**两个独立 pass**
（先算 BG 到一个中间纹理、再由一个更简单的 pass 合成），让每个 pass 的函数图和寄存器压力都更小。
那是一个新项目级别的工作量，不是"再试一个开关"能解决的。
## 16. 第 54 轮：找到混合方案画面错的真正根因 —— CPU 侧小 bank 编号差 1

### 16.1 根因
`CpuScanline.BankStart()` 里写着 `isSmallBank = bank == 6 || bank == 7`，
而 `Common.slang` 的 `BankStart()` 是小 bank = **BankF(5) / BankG(6)**（BankA..BankI = 0..8）。
差 1 导致所有走小 bank（VRAM 块 F/G）的取址整体错位：CPU 侧读到的图块几乎全透明
（之前看到的"每帧 576 行/层回落"），而 GPU 侧照常画 —— 于是"CPU 平面 == CPU 精确版"
自比对能通过（两边都是错的），但 GPU 画面会被吃掉。之前反复出现的"缺下屏/缺按钮"就是它。
顺带补上了 CPU 侧完全缺失的扩展调色板 area 4..7 的 BankStart case（256 色 BG 会读成黑色）。

### 16.2 另一个让混合"没收益"的 bug
- `BackgroundPixel()` 在 bit3 开着时**无条件先算一遍原路径**（自证遗留下来的 `uint slow = ...`），
  等于开着混合反而更慢；已改成：bit3 时直接走平面，只有 bit7(128) 自证时才额外算原路径。
- `ComposeBgPlanes()` 的"整行 painted==0 就填 BgPlaneInvalid"会把引擎 A BG1/2/3 这些
  **本来就全透明的层**也标成无效，迫使着色器回落整条 VRAM 取址链 —— 前面实测 BG 取址
  占 135ms 的主要就是这些空层的读。已删掉该回落：整行没画就是"透明"这个有效结果。

### 16.3 验证（冻结场景截图 diff）
`freeze=true` + 同场景 `debugflags 0` vs `debugflags 8` 两张截图（screencap + adb pull）：
**8 像素网格逐点 diff(>12) = 0.10%，big(>60) = 0.08%**（噪声量级）。
对比修 bank 之前：19.61% —— 说明修完之后 CPU 平面与 GPU 画面一致。

### 16.4 性能（同场景 A/B）
| 场景 | flags=0 gpuWait | flags=8 gpuWait |
| --- | --- | --- |
| 冻结 | 87/86/195/178 | 77/82/83/152 |
| 正常游玩 | 192/199/263、254/274 | 100/101/99/106/108/107、109/104/108/116/106/103 |

即混合方案在 BG 重的场景让 `gpuWait` 从 ~200-270ms 降到 ~100-115ms（约 2 倍），
其余场景收益小（取决于 BG 层是否真的在画）。
开启方式：`--ez cpu2d true --ei debugflags 8`（尚未设为默认）。
### 16.5 第 55 轮：CPU 合成器提速 + 混合方案设为默认

- `ComposeBgPlanes()` 的跨度循环改回"按行缓存取址"(`VramWordCached`/`Vram16`) 并重新用
  每行预取的调色板表(s_palette)：两引擎合计从 **43~63ms 降到 15~47ms**。
  （之前用 Uncached 是因为还没找到 bank 编号那个 bug；修好以后缓存路径与 GPU 一致。）
- 默认开关（`AndroidHost` 静态构造函数）：`DebugFlags = 8` + `UseCpuComposition = true`；
  `ResetDebugSwitches()` 也复位到 8 而不是 0。
  对照基线仍可运行期关：`am broadcast -a io.github.mm3recomp.diag --ei debugflags 0`
  （关掉 bit3 后 CPU 合成线程也自动停，不会白烧一个核）。
- 复用冻结场景截图 diff 复核（cached CPU 版）：`diff(>12)=0.16%`、`big(>60)=0.15%`，仍为噪声量级。
- 游玩 A/B（动态帧）：`flags=8` gpuWait ≈ 97~108ms，`flags=0` gpuWait ≈ 258~315ms；
  `gameFps` 两者同量级（15~24，受模拟吞吐限制）。即混合方案净赚约 2.5 倍的 GPU 时间。
### 16.6 第 56 轮：三条"继续压 DrawFrame"的尝试都被驱动挡回

在混合 2D 默认开启、动态帧 `gpuWait` 还有 ~100~160ms 的情况下，试了三种不改结构的内联/优化：

1. `-O1` + `-DMM3_OPT_WITH_NOINLINE=1`（让大函数保持 noinline 再让编译器优化）：
   `slangc` 能编（~229KB），但设备端 `vkCreateComputePipelines … ErrorUnknown` 被拒。
   （顺带发现 `Common.slang` 在那个宏分支下漏定义了 `MM3_INL_SCREEN`，编译直接报错，已修。）
2. 只把 `VRAMWord/VRAM8/VRAM16` 从 BIG 降到 MID（inline level 2 下内联它们，不内联 `BankStart`）：
   编出 115KB，设备端管线创建卡住 >1 分钟，进程无响应，回退。
3. 把 `Frame.slang` 里 12 个热点小函数标 `[ForceInline]`
   （PaletteColor/ExtendedPaletteColor/OAM16/ObjectsOnLine/IsPastScreen/SuppliedColumns/
   CharacterBase/ScreenBase/TileColor256/TextBackgroundPixel/BackgroundKind/Channels）：
   编出 104KB，管线创建成功（首次约 70 秒，之后走 pipeline cache 秒开），
   但**一进入游戏进程就退出**（frames=1 后再无日志，pid 消失；两次复现），回退。

**结论：Adreno 640 + 现有 DrawFrame 结构在 inline level 2（87.5KB）已经顶到驱动能接受的边界，
任何再加内联（哪怕只是小函数 / 局部 BIG 函数）都会变成"管线创建失败/卡死"或"运行时崩溃"。**
这三条与 §15.6~§15.8 的"新入口必崩"是同一个约束。**别再在这条路上花轮次。**

另外用 `DebugSkipMask` 做的归因（混合开启，动态帧）：`skip=128`（跳过 DrawFrame）
`gpuWait` 从 ~140ms 掉到 ~40ms，而 `skip=32/64`（Rasterize/Finish）降幅不明显 ——
**剩余的时间里 DrawFrame 本身仍占 ~100ms**，而这 100ms 主要是"每像素固定开销"
（§4.3 的结论），不是某一个可以开关掉的 pass。
### 16.7 第 57 轮：源码合并 BackgroundPixel（少一层调用），保留稳定

Adreno 已不允许再加内联（§16.6），但**可以用源码合并的方式去掉多余的函数边界**：

- 删掉 `BackgroundPixel` 里的自证诊断(bit7/`diagRecords`)分支——它让默认路径多一层引用且
  增加代码量；混合方案已用"CPU 平面 vs GPU 截图 diff 0.1~0.16%"验证过，自证使命完成
  （`--ez bgdiag` 现在不再有作用，CPU 侧的 `--ez cpudump` 自比对还在）。
- 把 `BackgroundPixelSlow` 的函数体直接并进 `BackgroundPixel`（原路径不再是一次额外调用）。
- SPIR-V 从 87,512 → **86,296 字节**（略小），管线创建/运行稳定。
- 冻结场景 A/B：`flags=0` 62~79ms、`flags=8` **28~37ms**（混合命中时约减半）。

注意:`ScreenColor` 等更大的合并没做，因为 §16.6 已经证明代码量一上去驱动就翻脸；
目前 86.3KB 是稳定边界附近的版本。
### 16.8 第 58 轮：再合并 TextBackgroundPixel（每层每像素少一次调用）

`TextBackgroundPixel` 只有 `BackgroundPixel` 一个调用点，把它的函数体并入 `BackgroundPixel`
的 `kind == KindText` 分支（局部变量改名避免与外层参数 `x` 冲突），删掉原函数。
SPIR-V 86,296 → **85,936 字节**；管线创建/运行稳定。
冻结场景 A/B：`flags=0` 69~77ms、`flags=8` 28~37ms（与合并前同量级，说明这一刀省的是
固定调用开销，在 0.1 倍尺度上看不出，但代码更小、更贴近驱动边界）。
截图 diff：0.13%（噪声级）。

**这类"单调用点函数体并入"还能继续做**（`ScreenColor`、`InsetsOver`、`GraphicsColor`
各自也只有一个热调用点），但每次都要重编+装机+进游戏验证管线与稳定性，
且收益会越来越小；当前 85.9KB 仍在稳定边界内。
### 16.9 第 59 轮：合并 ScreenColor 到 DrawFrame 入口（再省一次每像素调用）

`ScreenColor` 的唯一热调用点是 `DrawFrame`（`DrawFrameTiled` 已删除，那是 §15 的遗留死代码）。
把 `ScreenColor` 的函数体并入 `DrawFrame` 入口，删掉函数本身；注意严格保留原语义：
`BothLCDsEnable==0` 返回 Black、`displayMode==0` 返回 White 这两个分支**不经过**
`ApplyMasterBrightness`，其余分支才经过。

SPIR-V 85,936 → **85,708 字节**；管线创建/运行稳定。
冻结场景 A/B（本场景）：
- `flags=0` 63~71ms
- `flags=8` **9~31ms**（多数 27~31）
截图 diff（flags 0 vs 8）：0.15%（噪声级）。
`InsertsOver`/`GraphicsColor` 等还可以按同样方式继续并入，但每次收益已进入个位数毫秒，
且都要重编+装机验证；当前 85.7KB 仍在稳定边界内。
### 16.10 第 60 轮：合并 InsetsOver（再省一次每像素调用）

`InsetsOver` 的唯一调用点在 `DrawFrame`，把它的函数体并入（内部 `engine` 局部改名为
`insetEngine` 避免与外层参数冲突）并删除函数。SPIR-V 85,708 → **85,436 字节**；运行稳定。
冻结场景 A/B：`flags=0` 62~74ms、`flags=8` 27~47ms（多数 27~30）；
截图 diff 0.13%。比 §16.8/§16.9 的收益更小（都在个位数毫秒），说明"每像素固定调用开销"
已经被压得差不多了。**下一次要有量级变化，只能动 DrawFrame 的结构或算法，而不是再并一个函数。**
### 16.11 第 61 轮：单独 ForceInline BackgroundKind —— 能跑但没收益，回退

只给 `BackgroundKind` 一个函数加 `[ForceInline]`（不像 §16.6 那样一次加 12 个）：
SPIR-V 85,436 → 89,532 字节，管线创建成功、进游戏运行稳定（说明"一次只加一个小函数"确实可能过驱动，
不必然崩）。但冻结场景 A/B：`flags=8` 26~31ms（合并前 27~30ms）—— **没有可测收益**，
且离 §16.6 的崩溃边界（104KB）更近。已回退到 85.4KB 的版本。
**结论：单函数强制内联不可靠且收益≈0；继续走"源码合并单调用点函数体"（它同时减小代码量）。**
### 16.12 第 62 轮：把混合平面取样就地展开进 GraphicsColor —— 无收益，回退

把 `GraphicsColor` 的 BG 循环里 `BackgroundPixel()` 调用就地换成"先直接读平面样本，
拿不到再调 `BackgroundPixel`"，试图省掉每层每像素一次调用：
SPIR-V 85,436 → 87,156 字节，管线创建成功、运行稳定，截图 diff 0.16%。
但冻结场景 A/B 反而更差：`flags=8` 35~44ms（改动前 27~30ms），
而同一轮 `flags=0` 也从 62~74 升到 74~84，说明场景本身也在变，**无法证明收益，且相对比值变差**。
已回退到 85.4KB（`3c1db86`）版本。**结论：继续在 DrawFrame 里"就地展开"只会让 SPIR-V 变大、
挤压指令缓存/寄存器，收益不稳定；85.4KB 是当前最平衡的版本。**
### 16.13 第 63 轮：CPU 合成线程钉到小核（A55 0~3）

`mm3-cpu2d` 线程默认亲和性包含大核 4~7，而模拟线程（Game/ARM9/ARM7）本来就被
`CpuAffinity` 钉在 4~7 上 —— 合成线程会和模拟抢核。新增 `CpuAffinity.PinThreadToSmallCores()`：
按 `cpuinfo_max_freq` 直接识别小核（SD860：1.78GHz×4 vs 2.42/2.96GHz×4；不用 `cpu_capacity`
分支——本机读不到值，曾把 8 核全判成大核导致 "no small cores"），在合成线程启动时把
自己的 tid 钉到小核。

实测日志：

```
cpu-affinity(cpu2d): small <- mm3-cpu2d#26305
```

合成耗时仍 ~36~38ms/帧（两引擎，小核上略有上升但远低于模拟帧间隔），
`gameFps` 16~19（与改动前 14~16 同量级偏上）、`presentFps` 120、运行稳定。
**这项是"止损"型优化（不再和模拟抢大核），没有显著加速数字。**