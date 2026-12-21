# Android 60fps 架构级审计（ANDROID_ARCH_AUDIT）

> 依据：当前工作区源码（commit `0b30078` 之后，未修改）与小米平板 5（SD860/Adreno 640/Android 13）
> 2026-12-15 12:44~12:50 的实机日志。仅记录代码与实测能证实的内容；推测会明确标注。

---

## 1. 模拟吞吐与线程拓扑（`gameFps` 14~21 根因线索）

### 1.1 进程里实际存在的自定义线程

`/proc/30205/task`（游戏运行中）里的自定义线程：

| 线程名(comm) | 数量 | 创建位置 | 职责 | 调度设置 |
|---|---|---|---|---|
| `Game` | 1 | `runtime/LibRecomp/Game.cs:153` `Game.Start` | 执行 `Boot.Run(...)`；其后 `SystemClock.Run` 创建 CPU 线程并等待 | 名字在 `CpuAffinity.EmulationThreadNames` 里；**仅当收到 diag 广播时**才被 `CpuAffinity.Apply` 钉到大核 4~7、`setpriority(-8)` |
| `ARM9` / `ARM7` | 当前 12 个（4+8） | `runtime/NTRModern/SystemClock.cs:443-446`、`CreateThread`(148-154)；客体内线程由 `runtime/LibRecomp/Threads.cs:50` `ContinueAt` 按需 `CreateThread` | 每个都是**真实 OS 线程**（16MB 托管栈，`SystemClock.cs:76-78`）；一个代表一个被模拟 CPU/NDS 线程；靠 `SemaphoreSlim Running` 轮转 | 同上（仅广播时 `Apply`） |
| `mm3-present` | 1 | `src/android/AndroidHost.cs:1099` `StartPresentLoop` | `PresentLoop`：循环 `renderer.Present(w,h)` + `PollInput` + UI 更新 + 每秒 perf 日志 | 默认优先级/亲和性；无 sleep，靠 `Present` 内的 `WaitForGPU`/`Swapchain.TryAcquire` 阻塞 |
| `mm3-cpu2d` | 1 | `src/android/AndroidHost.cs:936-939` `EnsureCpu2dWorker` | `Cpu2dWorkerLoop`：等 `AutoResetEvent`，收到最新帧后调 `CpuScanline.ComposeBgPlanes` 生成双引擎 BG 平面 | **`System.Threading.ThreadPriority.Lowest` + 钉小核 0~3**（`CpuAffinity.PinThreadToSmallCores`，`src/android/CpuAffinity.cs:219`） |
| `mm3-audio` | 1 | `src/android/AndroidAudioOut.cs:75` | `Pump`：把环形缓冲写入 `AudioTrack`（会阻塞在系统音频里，故独立线程） | 默认；模拟线程侧 `Write()`(第80行) 只进 ring buffer，**从不阻塞** |
| `mm3-vk-init` | 1(一次性) | `src/android/AndroidHost.cs:560` | 建 renderer/Vulkan 初始化，完成后退出 | 默认 |
| `mm3-bundle` | 1(一次性) | `src/android/MainActivity.cs:394-409` | 解包内嵌 ROM/固件存档到 files | 默认 |

**"13 个线程"** = `Game` + 4×`ARM9` + 8×`ARM7`（该数字随客体内线程数变化；`CpuAffinity` 日志里一次正好列出 13 个）。  
除自定义线程外，进程里还有 CLR/Android 框架线程（实测）：`RenderThread`、`AudioTrack`、`binder:30205_*`、`Signal Catcher`、`Jit thread pool`、`HeapTaskDaemon`、`SGen worker`、`Finalizer*`、`Timer-0/1`、`.NET Timer`、`.NET TP Gate/.NET TP Worker`、`hwuiTask*` 等。

**冷启动亲和性注意点**：`ApplyCpuAffinity()` 只在 `src/android/MainActivity.cs:771-773`（`DiagReceiver.OnReceive` 的一个无条件块，任何 diag 广播都会触发）和 `--ez cpupin true`（765-768）里调用。正常冷启动**不会**把 `Game/ARM9/ARM7` 钉到大核；只有收到过诊断广播后才生效。`mm3-cpu2d` 的钉小核是在线程启动时自己做的，始终生效。

### 1.2 ARM9/ARM7 调度与同步

- 入口：`runtime/LibRecomp/Game.cs:161` `Boot.Run(...)` → `runtime/NTRModern/SystemClock.cs:120` `Run(arm9, arm7)`。
  `Run` 用 `CreateThread` 给 ARM9/ARM7 各建一个 `HostThread`（`SystemClock.cs:128-129`），`CountdownEvent` 等待两个 CPU 结束（126-138）。
- 主循环不是轮询：重编译代码每个基本块开头生成
  `if (Scheduler.Cycles >= Scheduler.NextEvent) Recomp.HandleEvents(ctx, pc);`（`build/recompiled/ARM9/funcs_*.cs`，ARM9 共 11,454 处），
  `Recomp.HandleEvents` 最终到 `runtime/LibRecomp/CPU.cs:66-73` `CPU.HandleEvents` → `SystemClock.Synchronize(Processor)`。
- `SystemClock.Synchronize`（`SystemClock.cs:199-221`）：先 `RunDueEvents()`，若 `Cycles < Limit(self)` 继续跑；否则 `HandOff(self)`（若对端未停）。
  `Limit(self) = min(EarliestEvent(), CyclesOf(other) + MaxLead)`（348-352）。
  `MaxLead = Video.CyclesPerLine * max(1, SyncLeadLines)`（70）。`SyncLeadLines` 默认 1，`AndroidHost` 启动设成 **4**（`AndroidHost.cs:154-155`）：
  `CyclesPerLine = 355×6×2 = 4260`，即最多领先 4 行 = 17,040 周期。
- **每次交接的原语**：`HostThread.Running` 是 `SemaphoreSlim(0)`（`SystemClock.cs:440`）。
  `HandOff`（326-333）：`Interlocked.Increment(ref Video.SyncHandOffs)` → `other.Running.Release()` → `current.WaitForTurn()`。
  `WaitForTurn`（455-473）：`HandoffSpin` 默认 **0**（434，之前的忙等结论已作废），所以**默认直接 `SemaphoreSlim.Wait()`（内核阻塞/唤醒）**。
  `ResumeThreadAndWait`（156-164）用于 ND thread 切换，同一套信号量。
- **每帧交接规模（实测）**：`handoffs` 字段（`Video.SyncHandOffs`）在 12:46 的日志中，7.03 秒增长 157,750 次 ≈ **22.4K 次/秒**；同期 `frames` 增 69（9.8fps）→ **约 2,280 次/帧**，即 263 行/帧下约 **8.7 次/行**（不只是行边界交接；`Halt`/`CatchUp`/事件、阻塞等也会进出 `HandOff`）。当前 `gameFps` 8~11，一帧只有 1,120,380 个模拟周期（`LineCycles×263`），却要付出约 2,280 次跨线程交接、每块入口的 `Synchronize` 调用与 `EarliestEvent()` 扫描 —— 这是模拟吞吐的主要成本。
- `EarliestEvent()`（381-390）线性扫描全部 `Events`；`Events` 由 12 个静态 `SystemClock.CreateEvent`（Video 3 个、Timers、Sound、SPI、GameCard、Geometry、Wifi 等）组成，每帧千次以上被调用。

### 1.3 改成"单线程协作式调度"的硬阻塞点

1. **OS 线程+栈即执行模型**：`SystemClock.HostThread` 用 `new Thread(..., StackSize=16MB)`；每个 NDS 线程是独立 OS 线程。
   线程切换是"抛 `ThreadTerminated` 跨栈退出 → 另一个线程被信号量唤醒"，`Threads.ContinueAt`（`Threads.cs:33-67`）还负责 `CreateThread`/`DestroyThread`（`Thread.Join`）。
   若改单线程协作，需要纤维/ucontext 或把重编译函数改写成可让出状态机；现有 `RecompContext`/`Functions.RunFrom` 是按真实调用栈设计的。
2. **默认阻塞式交接**：`HandoffSpin=0` → `SemaphoreSlim.Wait()` 是阻塞；单线程内不能 `Wait()`。
3. **`Video.StartLine` 内同步做大量工作**（`runtime/NTRModern/Video.cs:185-219`）：
   `FrameFinished?.Invoke(Frame)` 在 CPU 线程里**同步**→ `AndroidHost.OnFrameFinished` 里直接做 `SubmitCpuBgPlanes(1.5MB memcpy)` + `renderer.Submit(...)`（实测 `submitMs` 13~22ms）；同处还有 `FramePacer.WaitForNextFrame()`（`runtime/NTRModern/FramePacer.cs:92-139`，会 `Thread.Sleep(1)`+自旋到 60Hz）和 `Frame.CaptureMemory()`。
   这些是"在模拟线程里阻塞/耗时"的点，单线程协作需要把它们移到调度循环外或改成可让出。
4. **模拟线程里按需阻塞的音频/IO**：`AndroidAudioOut.Write` 不阻塞（只进 ring，注释明确 "Never blocks"），阻塞写 `AudioTrack` 在 `mm3-audio` 线程；存档 `Flush` 在 `Game.Run` 末尾。所以**音频不是硬阻塞**，真正的硬点是上面 1~3。
5. **没有 `[ThreadStatic]`/Thread 局部状态依赖**（grep 无 `[ThreadStatic]`；线程身份靠 `SystemClock.Current[processor]` 静态数组），对协作化有利。

### 1.4 热循环分配与跨语言调用

- 重编译指令路径是纯 C# 方法调用，**无逐指令 P/Invoke**。每块有 `if (Scheduler.Cycles >= Scheduler.NextEvent) Recomp.HandleEvents(...)`（每次条件比较 + 事件检查）。
- **每帧托管分配**（次要但存在）：`FrameRenderer.Submit` 调 `YSorting.Sort`（`runtime/NDSRenderer/YSorting.cs:9-16`）使用 LINQ `Select/Where/OrderBy/ToList` 生成多个 `List` 和**每个多边形一个 `SortedPolygon` record（引用对象）**（219 个/帧在当前场景）；`SortPolygons` 高分辨率路径还有 LINQ 链（`FrameRenderer.cs:844-860`）。规模约千级对象/秒，不是主因但会造成 GC 间歇抖动。
- CPU 2D 合成侧（`CpuScanline.ComposeBgPlanes`）只用预分配静态数组/span，**不逐帧分配**（除了每秒一条日志字符串）。
- 跨语言大头只在 Vulkan/Swapchain/AudioTrack（present/audio 线程），不进入 ARM9/ARM7 指令热路径。

---

## 2. `submitMs` 与帧提交流水线

### 2.1 从新帧到 Present 的调用链

```
ARM/other CPU thread
  Video.StartLine (runtime/NTRModern/Video.cs:185)
    Frame.CaptureMemory()                                        (207)
    FrameFinished?.Invoke(Frame)                                 (208)
      AndroidHost.OnFrameFinished (src/android/AndroidHost.cs:993, 订阅于 172)
        if UseCpuComposition && (DebugFlags & 8):
            EnsureCpu2dWorker(); _cpu2dPending = frame; _cpu2dSignal.Set()   (1025-1035)
        submitStart = Stopwatch.GetTimestamp()                   (1045)
        renderer.SubmitCpuBgPlanes(bgPlanes)   [1.5MB CPU memcpy] (1051-1056 → FrameRenderer.cs:2219)
        renderer.Submit(frame, ..., options)   [pack _frame, sort] (1058 → FrameRenderer.cs:437)
        RecordSubmitTiming(submitStart)                          (1059)
    FramePacer.WaitForNextFrame()                                (209)
mm3-present thread (AndroidHost.PresentLoop, 1103-...)
  renderer.Present(w,h)                                          (1124 → FrameRenderer.cs:548)
    WaitForGPU(): vkWaitForFences(单 _fence)                     (561 → 2313)
    _swapchain.TryAcquire(...)                                   (565)
    BeginRecording / ClearTarget
    RenderFrame()                                                (580 → 942)
      PrepareInterpolatedFrame() [可选 GX 插值重放]
      TryUpload()                    [在 present 线程!]          (949 → 1640)
        lock(_submittedLock){ 若无新帧 return; copy _frame→_staging; Update3DChangeState(size) }
        CmdCopyBuffer(staging→_frameBuffer) + barrier            (1680-1692)
      EnsureOutput(...)
      if uploaded/outputChanged/DebugForceRender:
        RunShader(params, outputChanged)                         (971 → 1696)
          UploadBgPlanes(): CmdCopyBuffer(_bgPlaneStaging→_bgPlaneBuffer) (1698 → 2231)
          CmdDispatch Rasterize × windows (skip 32 跳过)           (1728-1735)
          RenderingBarrier; CmdDispatch FinishRendering × windows  (1740+)
          CmdDispatch DrawFrame (skip 128 跳过)                    (1748+)
          FillMargins(可选)
          output barrier → TransferSrcOptimal
    Blit(target, destination)       // vkCmdBlitImage，不是 graphics pipeline (585 → 1161)
    DrawHooks (RmlUi native UI, 582=skip 4)
    EndRecording; SubmitCommands(acquired, rendered)             (597-598 → 2329)
    _swapchain.Present(index)                                    (600)
```

### 2.2 `SkipUnchangedFrame` 哈希

- 位置：`FrameRenderer.Update3DChangeState(int size)`（`FrameRenderer.cs:1581-1604`），在 **present 线程**、
  `TryUpload()` 的 `_submittedLock` 内（1665）同步执行。
- 算法：FNV-1a 64-bit（`14695981039346656037UL` / `1099511628211UL`），遍历 `_frame` 前 `size` 字节，**按 uint 字**（`MemoryMarshal.Cast<byte,uint>`）逐字 `hash=(hash^w)*prime`；`SkipJitterWords` 默认 false（每行 21/60 字跳过是实验开关）。
- `size = _frameSize =` 帧快照总字节（`Submit` 509 行）：行数据 `192*70*4=53,760` + LayoutOfLine 768 + ObjectLines 6,144 + Supplied 32 + MarginTiles 12,288 + MarginWindows 3,072 + Insets 148 + 渲染头 20 + 控制寄存器 144 + 4 + Layouts 1,320 + **VRAM Copies 660KiB=675,840** + 多边形区（当前 polys≈219 → 219*55*4 ≈ 48,180；margin=0 无第二列表）≈ **0.80MB（约 20 万个 uint）**。
- 结果：`_frameUnchanged = (hash == _lastFrameHash) && !_hdTexturesDirty`（1602）。`_lastFrameHash` 初值 0，重建缓冲时复位（`CreateBuffers` 中 `_lastFrameHash=0; _frameUnchanged=false`）。
- 判定在 `RunShader` 1729 行：`skipEverything = SkipUnchangedFrame && _frameUnchanged && _outputValid && _lastDrawParameters.Equals(parameters)`；命中时只做 display barrier 后 return，**Rasterize/Finish/DrawFrame 全部跳过**（渲染结果复用上一次 output 图像）。

### 2.3 `SubmitCpuBgPlanes` 的 1.5MB

- 数据源：`AndroidHost._cpu2dPlanesA/_cpu2dPlanesB`，各 `uint[1024*384]` = **1,572,864 字节 (1.5 MiB)**；布局由 `CpuScanline.ComposeBgPlanes` 写成
  `index = (engine*192 + line)*1024 + bg*256 + x`，每个 uint：
  低 15 位 = BGR555（和 shader `Channels()` 同域），bit24..31 = `priority+1`（0=透明，0xFF=无 CPU 结果回落），即 **CPU 已打包好，没有格式转换**。
- 在模拟线程（`AndroidHost.OnFrameFinished` 1051-1056）：`var bgVersion=PublishedBgPlanesVersion; if(bit3 && version != submitted && planes!=null) renderer.SubmitCpuBgPlanes(planes)`。
  `FrameRenderer.SubmitCpuBgPlanes`（2219-2228）：`planes[..BgPlaneWords].CopyTo(new Span<uint>(_bgPlaneStaging, BgPlaneWords)); _bgPlaneDirty=true;` —— **一次 CPU memcpy 到 host-visible coherent 映射内存（`_bgPlaneStaging`）**。
- 在 present 线程 `RunShader` 开头 `UploadBgPlanes()`（2231-2252）：`CmdCopyBuffer(_commandBuffer, _bgPlaneStagingBuffer, _bgPlaneBuffer, ...)` + barrier → **第二次拷贝是 GPU 队列内的 buffer→buffer 传输**（1.5MB）。
- **风险（审计发现）**：`SubmitCpuBgPlanes` 与 `UploadBgPlanes` 之间**没有任何锁/同步**（`_bgPlaneDirty` 非原子；staging 是同一块映射内存），模拟线程下一次 memcpy 可与 present 线程正在录制的 `vkCmdCopyBuffer` 的源数据重叠。`_cpu2dPublishLock` 只保护数组指针/版本号，不保护 staging。

### 2.4 GPU 同步模型与三个时间字段

- **单帧串行（1 frame in flight）**：只有一个 `_commandBuffer`、一个 `_fence`；`Present()` 开头 `WaitForGPU()`（`vkWaitForFences` 等 `_fence`）后才 `BeginRecording`，然后录所有 compute/blit/hooks，`SubmitCommands` 用 `vkQueueSubmit(..., _fence)`，`_swapchain.Present` 用 `_rendered` 信号量。**没有多帧飞行/双命令缓冲**；CPU（present thread）在录下一帧前阻塞等待上一帧 GPU 完成。
- 精确计时（`FrameRenderer.cs:548-608`）：
  - `perfStart` = `Present()` 入口；`WaitForGPU()` + `ApplyPendingScale3D()` 后 `perfWaitEnd`；
    **`gpuWaitMs` (`LastWaitGpuMs`) = (perfWaitEnd - perfStart)**，即"等上一帧 fence 完成"的时间（不是本帧 GPU 总耗时，且**是最后一帧的瞬时值**，不是平均）。
  - `LastPresentCallMs` = 仅 `_swapchain.Present(index)`（`vkQueuePresentKHR`）调用耗时。
  - **`presentMs` (`LastPresentMs`) = Present 入口到 swapchain.Present 返回**，包含 WaitForGPU、Acquire、Clear、RenderFrame（TryUpload+全部 dispatch）、Blit、hooks、EndRecording、SubmitCommands、Present 调用。
  - `submitMs` 在 `AndroidHost` 侧（`RecordSubmitTiming` 860-871 / `TakeSubmitTiming` 874-882）：从 OnFrameFinished 的 `submitStart` 到 `renderer.Submit` 返回后，**不对应 GPU 提交**；包含 `SubmitCpuBgPlanes` 的 1.5MB 拷贝 + `FrameRenderer.Submit` 的打包（行拷贝 53.8KB、`FindObjectLines`、布局/660KiB Copies/多边形拷贝、GC 分配、GX hook）。`intervalMs` 为相邻两次 `RecordSubmitTiming` 的间隔均值。
  - 注意：`gpuWaitMs`/`presentMs`/`presentCallMs` 都是 `Last*`（最后一次 Present），perf 行每秒一条，**单点采样噪声大**（实测同一场景会 0~74ms 跳）。
- **`FrameRenderer.Submit` 的锁作用域 bug（审计发现）**：`FrameRenderer.cs:439-442`：
  ```csharp
  long entryTicks = Stopwatch.GetTimestamp();
  lock (_submittedLock)
      SubmitLockWaitTicks = Stopwatch.GetTimestamp() - entryTicks;   // 锁只包了这行
  {   // ← 大块打包代码在这里，不在 lock 内
  ```
  `Submit`（模拟线程写 `_frame`、设置 `_hasNewFrame`）与 `TryUpload`（present 线程读 `_frame`、`_hasNewFrame`）并未互斥；`stL` 也只量了锁的获取时间。这是现存数据竞争，应在审计后优先修（把 `{` 移到 lock 块里，或改用双缓冲 `_frame`）。

---

## 3. 混合 2D 现状：`DrawFrame` 与 `mm3-cpu2d`

当前默认 `DebugFlags=8`（`AndroidHost` 静态构造：`FrameRenderer.DebugFlags=8; UseCpuComposition=true`）。

### 3.1 默认配置下 `DrawFrame` 实际还在执行的路径（`runtime/NDSRenderer/Shaders/Frame.slang`）

入口 `DrawFrame`（`Frame.slang:930`，`[numthreads(8,8,1)]`，`output` 大小 `256×384`）：
1. 计算 `x,y,line,engine,pixel3D`；`PrepareVram(line)`（`Common.slang::PrepareVram`，按行缓存 9-bank 目录）。
2. `ScreenColor`（已并入 `DrawFrame` 入口，原 `Frame.slang` 函数已删除）：
   `POWCNT1` 的 `BothLCDsEnable`/`EnginePower`、`DISPCNT displayMode`（0=White，2=VRAMDisplayColor，0x80=White，否则 `GraphicsColor`），最后 `ApplyMasterBrightness`。
3. `GraphicsColor`（`Frame.slang:699`）：
   - OBJ：`dispcnt & 0x1000` 时 `ObjectPixelAt(line,engine,x,line,isBelowJoin,false)`（`Frame.slang:399`）；`isBelowJoin` 时还会取另一引擎 `Lines-1` 行的 OBJ 合并。窗口 `WindowControl`（`Frame.slang:615`附近）决定 OBJ 可见。
   - `LayerPixel top`：有 `CoverPixel` 或 `TwoDPixel(PaletteColor(...0), LayerBackdrop)`。
   - 双重循环 `for (priority=0; priority<4 && found<2; priority++)`：
     - OBJ 若 `object.priority == priority`，取 top/under（最多 2 层）。
     - `for (bg=0; bg<4 && found<2; bg++)`：`kind = BackgroundKind(line,engine,bg)`（`Frame.slang:202`，switch + 读 DISPCNT）；
       若 BG 使能、window 允许、kind 有效且 `(BGxCNT&3)==priority`，则：
       * `kind == Kind3D` → `RenderedPixel(line,x,pixel3D)`（`Frame.slang:615`，读 `rendering[window*WindowSize3D()+Output3D()+y*Width3D()+col]`）；
       * 否则 `color = BackgroundPixel(line,engine,bg,kind,x)`（`Frame.slang:224`）。
   - 混合：读取 `BLDCNT`（主亮度/目标/效果）、`BLDALPHA`、`BLDY`、`MASTER_BRIGHT`，按 3D alpha、半透明 OBJ、窗口 `WindowEffects`、brighten/darken/blend 计算。
4. 最后 `InsetsOver`（已并入 `DrawFrame` 入口）：遍历 `InsetCountWord` 的 inset 列表，调用 `TryInsetColor`。
5. `output[id.xy] = float4(color/63,1)`。

**哪些 BG 走 CPU 平面、哪些回落 GPU**（`BackgroundPixel`，`Frame.slang:224-260`）：
快速路径条件全部满足才读平面：
`DebugFlags bit3(8)` 且 `kind == KindText` 且 `0<=x<256` 且 `line<192` 且 `(BGxCNT & 0x40)==0`（未开马赛克）；
读 `bgPlanes[(engine*192+line)*1024 + bg*256 + x]`，若 `alpha != 0xFF` 则直接返回（0=透明，否则 15-bit 颜色）。
否则（或平面 alpha==0xFF）走原 `BackgroundPixel` 慢路径（文字 tile 采样或 `AffineBackgroundPixel`）。
因此**回落 GPU 的 BG**：所有非 `KindText`（`KindAffine`/`KindExtended`/`KindLarge`；`Kind3D` 走 `RenderedPixel`）、开了马赛克(bit6)的层、`x` 在边距列（`x<0 || x>=256`）、CPU 平面标为 0xFF 的层（`CpuScanline.ComposeBgPlanes` 只把 `BackgroundKind != KindText` 或未使能的层填 `BgPlaneInvalid`；文字层不再因 painted==0 标无效，`CpuScanline.cs:885` 已删）。16 色/256 色、扩展调色板（`TileColor256`）、翻转、滚动都已在 CPU 平面内处理。

**OBJ 遍历/采样**：
- CPU 侧 `FrameRenderer.FindObjectLines`（`FrameRenderer.cs:805-835`）在 `Submit` 时对每行每引擎遍历 128 个 OAM 对象，只按 Y 包围判断写入 `objectLines`（每行每引擎 4 个 uint 位图，`ObjectGroups=128/32`）。
- shader `ObjectPixelAt`（`Frame.slang:399`）只遍历该行位图里置位的组（`ObjectsOnLine(line,engine,group)`），按 rank=`((attribute2>>10)&3)*128+n` 找最低 rank 的可见对象；`ObjectTexel` 采样 4bpp/8bpp/16bpp 等（`TextureLookup` 在 `Rasterize.slang:762`，OBJ 在 `Frame.slang` 中用 VRAM 读取）。
- 所以**不是每像素遍历 128 个 OAM**，已有按行位图预筛选；CPU `st2=SubmitObjectLinesTicks` 约 0.5~1.3ms/帧（当前日志）。

**为什么冻结菜单 27~31ms / 7 文字层战斗 ~100ms？——实测修正**：
在 12:50 的同一冻结场景（`polys=219`、`kindsA=5/1/1/1`、`kindsB=1/1/1/1`，即 **7 个使能的文字层**）做的同轮 A/B：
| 配置 | gpuWait 中位数 | 原始值(ms) | polys |
|---|---|---|---|
| baseline (debugflags 8) | 69.5ms | 68 70 72 68 70 | 219 |
| 跳 OBJ (10) | 67.9 | 70 65 68 66 71 68 | 219 |
| 跳 BG (12) | 68.6 | 69 72 61 68 70 | 219 |
| 跳 Margin (72) | 72.9 | 73 68 74 73 73 | 219 |
| 跳 3D Rasterize (8 + skip 32) | 29.7 | 30 27 30 31 30 25 | 219 |
| 跳 2D DrawFrame (8 + skip 128) | 40.2 | 41 40 38 40 | 219 |
即此场景 GPU 总 ~70ms ≈ **Rasterize ~40ms + DrawFrame ~29ms**；OBJ≈1.6ms、BG≈1ms、Margin≈0（margin=0 本来只有 1 个窗口）。
7 个文字层**没有**把 DrawFrame 抬到 100ms（DrawFrame 仍约 29ms，和菜单 27~31ms 同量级）。原因是（代码上）：
- `GraphicsColor` 的优先级循环有 `found < 2` 提前结束，且文字层在 CPU 平面命中时是一次 buffer 读 + alpha 判断就返回；
- 之前日志里 100~160ms 的 `gpuWaitMs` 是**动态场景、单点瞬时采样**，同时包含 Rasterize (~40ms) + 其他瞬时/排队/降频波动，不能归因给 7 层文字。
**最可能的放大点**：`GraphicsColor` 每像素的 `BackgroundKind` 调用 + `Register(BGxCNT)` 读取（即使快速路径命中也要先判 kind/优先级/窗口），以及 `ScreenColor/GraphicsColor/InsetsOver` 的固定每像素工作；这些是非文字层数无关的固定成本。7 层场景下若部分层为 affine/extended/mosaic，会走慢路径显著增加（本场景 kinds 全是 1/text，没有触发）。

### 3.2 `mm3-cpu2d`

- 语言：**C#**（`runtime/NTRModern/CpuScanline.cs`），托管 JIT。
- 结构：单线程 `Cpu2dWorkerLoop`（`AndroidHost.cs:946`）→ `CpuScanline.ComposeBgPlanes(frame, Span<uint>)`（`CpuScanline.cs:768`）；
  **按扫描线 + 按图块跨度（tile span，8 像素/次）**，不是逐像素：每行每引擎先 `PrepareLine`（9-bank `s_bankStarts` 缓存，`:175`）、`PreparePalette`（256 条预取，`:269`），对每个 enabled 文字 BG 每次取 8 像素共享的图块表 `entry` + 字符行字；16 色/256 色/扩展调色板/翻转/滚动/块大小按 `TextBackgroundPixel` 逻辑移植（另有 `TextPixel` 用于自比对）；
  每行开始 `destination.Slice(rowBase, 1024).Clear()`；读 VRAM 走 `VramWordCached`（`:195`，9 bank 循环 + 4 路直接映射 `s_copyBuffers`/`CopyOffsetFor`）与 `Vram16`；输出 `.uint[]` 双缓冲（A/B）发布。
- 线程数：1（无并行双引擎）。内存：`VideoFrame.Copies`（660KiB）按行布局取副本；`CpuScanline` 自身静态缓存；与模拟线程共享 `VideoFrame` 读。
- 为何小核上两引擎 36~45ms（实测重场景可到 43~59ms）：单线程顺序做 2×192 行；每行清 1024 uint（共 1.5MB 写/帧）、调色板 256 次 VideoMemoryWord × 2 引擎 ×192 行 ≈ 9.8 万次/帧；每个图块 span 取 entry/字符行要经 `VramWordCached` 的 9-bank 扫描（每字最多 9 次 `BankStart` 查表）；`PrepareLine` 每行把 4 area×9 bank 的 `BankStart` 重算一次（每帧 2×192×36 次）；JIT 托管代码 + 小核 1.78GHz，比大核慢约 2~3×。当前重场景（7 层）CPU 日志 43~59ms/帧（11~14 帧/秒合成）。
- 与 GPU 的对接：`AndroidHost.OnFrameFinished` 把最新 `frame` 发布到 `_cpu2dPending`；worker 完成后在 `_cpu2dPublishLock` 下交换 `_cpu2dPublished` 指针并 `++_cpu2dVersion`；模拟线程在 `SubmitCpuBgPlanes` 用版本号判断是否拷贝。`CpuScanline` 有 `--ez cpudump true`（`ComparePlaneAgainstExact`）做 CPU 平面 vs 精确版自比对（当前与 GPU 画面 diff 0.1~0.16%）。

### 3.3 着色器/管线清单（`runtime/NDSRenderer/Shaders/` + `NDSRenderer.csproj:27-36`）

| 源文件 | .spv 产物 | 大小(字节) | 入口 / 用途 |
|---|---|---|---|
| `Frame.slang` (+`Common.slang`) | `DrawFrame.spv` | 500,568 | `DrawFrame`，[numthreads(8,8,1)]，桌面 int64 变体 |
| 同上 | `DrawFrame_NoInt64.spv` | **85,436** | `DrawFrame`，Android 用（`-DMM3_NO_INT64=1 -DMM3_INLINE_LEVEL=2 -O0`） |
| `Rasterize.slang` (+`Common.slang`) | `Rasterize.spv` | 312,824 | `Rasterize`，[numthreads(256,1,1)]，桌面 |
| 同上 | `Rasterize_NoInt64.spv` | 91,024 | `Rasterize`，Android（`-DMM3_NO_INT64=1 -DMM3_INLINE_LEVEL=3 -O0`） |
| 同上 | `FinishRendering.spv` | 26,032 | `FinishRendering`，[numthreads(8,8,1)]，两平台共用（无 int64 变体） |
| `FillMargins.comp` | `FillMargins.spv` | 3,496 | `FillMargins`，边距背板（16×16 组，`CmdDispatch((w+15)/16,(h+15)/16)`） |

- 管线选择：`FrameRenderer.cs:296-306`：`Rasterize` vs `Rasterize_NoInt64`、`DrawFrame` vs `DrawFrame_NoInt64`，看 `VulkanDevice.SupportsShaderInt64`；四个主 compute pipeline + `FillMargins`（独立 `_marginPipelineLayout`/`_marginDescriptorSet`）。
- 绑定（`Common.slang`）：binding0 `frame`（StructuredBuffer）、1 `output`（StorageImage RGBA8）、2 `rendering`（RWStructuredBuffer）、3 `hdTextures`（Rasterize 用）、4 `bgPlanes`（StructuredBuffer）、5 `diagRecords`（旧自证，当前 shader 未引用）。
- **Adreno 边界实测**：DrawFrame 85.4KB 可稳定运行；内联档 3 / `-O1` / 加内联小函数到 104KB / 新增 entry 等会被拒、卡死或运行时崩（详见 `docs/ANDROID_PERF.md` §15-16）。

---

## 4. 3D `Rasterize` 接口与硬件光栅化可行性

### 4.1 传入 `Rasterize` 的数据（`FrameRenderer.cs:901-934` `WritePolygons`，`Rasterize.slang:16-57`）

帧缓冲里的多边形记录 **`PolygonWords = 55` 个 uint**：
- header 5 字：
  - `[0] attributes`：低 16 位含 alpha（`(attributes>>16)&0x1F` 在 shader 读取，注意 C# 写入 `attributes` 原样）、flags（`Facing=1<<4, Dot=1<<5, ShadowMask=1<<6, Shadow=1<<7, ShadowMode=3<<4, PolygonID=0x3F<<24`）；
  - `[1] TextureParameters`（纹理格式/参数，`TextureLookup(parameters, paletteBase, s,t,...)`；HD 贴图表按 `vramOfs = (parameters & 0xFFFF)<<3` 匹配）；
  - `[2] PaletteBase`；
  - `[3] vertexCount | flags | topVertex<<8 | bottomVertex<<12`；
  - `[4] bounds`（top 16 位 / bottom 16 位，高分辨率已由 C# 修正）。
- 每个顶点 5 字（`VertexWords=5`）：`[0] screenX(低16有符号)|screenY(高16)`、`[1] depth`、`[2] normalizedW`、`[3] finalColor(R<<0|G<<10|B<<20, 每通道 10bit)`、`[4] S|T`。
- 其他状态：`DISP3DCNT`（`rendering.DISP3DCNT` 存在 header[0] 高16带上 swapParameters，低16在 `Common.slang` `DISP3DCNT()`），`ControlRegisters`（`RenderingEngine.ControlRegistersSize = 0x90`：EDGE_COLOR/ALPHA_TEST_REF/CLEAR_COLOR/CLEAR_DEPTH/CLRIMAGE_OFFSET/FOG_COLOR/FOG_OFFSET/FOG_TABLE/TOON_TABLE，`Rasterize.slang:20-28`），以及 `_hdTexturesBuffer`（binding3，外部 HD 贴图表）。

### 4.2 两个 pass 与输出

- **`Rasterize`**（`Rasterize.slang:1055`，`[numthreads(256,1,1)]`，按行×窗口派发）：
  - Stage A（组内 `tid<64`）：按 64 多边形/批做 Y 剔除 + `SetupSpan`（`CachedSpan` 写在 groupshared `batchSpans`），生成该行多边形 span、颜色/纹理坐标插值端点；`GroupMemoryBarrierWithGroupSync`。
  - Stage B（每线程 1 像素，`tid` 即行内 x）：遍历命中多边形的 span，按 `flags`/`shadow`/`wireframe` 分支做覆盖/边缘/半透明；`PlotTranslucent`（`:982`）更新 `Layers`（`struct Layers{ color[2], depth[2], attributes[2] }`，`:962`），支持逐层 alpha blend、shadow mask、edge/coverage；最后由 256 线程写出 `rendering[ColorLayers()+..., DepthLayers()+..., AttributeLayers()+...]`（`:1418-1425`），每个窗口每像素 2 层（top、bottom）。
  - 纹理：`TextureLookup`（`:762`）+ `HdTextureLookup`（`:692`），VRAM 读走 `Common.slang::VRAM8/16`；Toon 用 `TOON_TABLE`（`:888`），Fog 读 `FOG_TABLE`/`FOG_OFFSET`；`AlphaBlend`/`AlphaTest`/`AntiAliasing`/`EdgeMarking`/`RearPlaneBitmap` 等由 `DISP3DCNT` 控制。
- **`FinishRendering`**（`Rasterize.slang:1517`，`[numthreads(8,8,1)]`）：
  - 对每个内部 3D 像素，读 top/bottom color、attributes（以及 depth 供 edge/fog/AA）：
    edge marking（`EdgeMarking` + attributes 边缘 + 邻域 `TopAttributes`/`TopDepth` 比较）、fog（`FogEnable`/`FogFlag`）、AA（`AntiAliasing` + coverage 与 bottom 混合），写出 **`rendering[Output3D() + pixel] = top`**（`:1604`）。
  - 布局（`Common.slang:69-74`）：`BufferSize3D = Width3D*Lines3D`；`ColorLayers=0`（层 0/1 top/bottom）、`DepthLayers=2*BufferSize`（2 层）、`AttributeLayers=4*BufferSize`（2 层，4/5）、`Output3D=6*BufferSize`（第 6 层）；`LayersPerWindow=7`，`WindowSize3D=7*BufferSize`；`RenderingWindows=3`（Screen/Left/Right 各一份，共 **3×7×256×192×4 = 4,128,768 B ≈3.94MiB**，scale3D=1）。
- **喂给 DrawFrame**：`RenderedPixel`（`Frame.slang:615-639`）直接读 `rendering[window*WindowSize3D() + Output3D() + y*Width3D() + column]`；返回 32-bit 打包（低 24 位 BGR 6bit？`GraphicsColor` 里 `uint3(rendered&0x3F,(rendered>>8)&0x3F,(rendered>>16)&0x3F)`，alpha=(rendered>>24)&0x1F）。`GraphicsColor` 的 `kind == Kind3D` 用它与 OBJ/BG 做优先级、混合（`BLDCNT`/`BLDALPHA`/`WindowEffects`）。

### 4.3 现有 Graphics Pipeline 与硬件 3D 可行性

- `NDSRenderer` 里**没有顶点/片元 graphics pipeline**：只有 compute pipelines（上述 4 个）+ `FillMargins`；`Blit` 用 `vkCmdBlitImage`（`FrameRenderer.cs:1161-1350`，含 PiP 裁剪/战斗 HUD 重排），不是 graphics pipeline。
- 原生 UI 层（RmlUi）已有标准 Vulkan graphics pipeline：`src/ui/src/rml_vk_renderer.cpp:435-457` 用 `vkCreateGraphicsPipelines` 建 `mPipeColor`/`mPipeTexture`（`rml_vk_renderer.hpp:127-128`），通过 `IRenderHooks`（`runtime/NDSRenderer/RenderHooks.cs`、`ANDROID` 下 `libmm3_ui.so`）在 `DrawHooks` 里画 overlay。可复用 Vulkan 设备/命令缓冲/图形管线经验，但需自行加 shader 模块/管线/顶点输入。
- **硬件 3D 光栅化可行性评估**：
  - 现行 Rasterize 是 compute 软光栅，覆盖了 DS 3D 的固定功能语义：顶点投影/插值（perspective/affine 由 normalizedW 处理）、纹理格式与调色板、Toon 表、Fog 表、AlphaTest/AlphaBlend、EdgeMarking（需邻域 polygonID/depth）、ShadowMask/Shadow 多边形、dot/wireframe、AA coverage、逐窗口边距裁剪、rear-plane bitmap。硬件 graphics pipeline 不能直接对应这些状态（尤其 shadow/edge/AA/priority 2-layer plot/top-bottom semi-transparent 合成、无 z-buffer 的排序绘制）。
  - 若改用硬件管线，至少需要：自定义顶点/片元 shader 模拟 DS 顶点/纹理/光照模式 + edge/fog/toon 后处理仍留在 compute；同时保留“画家排序 + 每像素双 layer + polygon ID/edge flag”的数据结构。保守做法是保留软件 Rasterize，仅把**多边形 `SetupSpan` 的纯几何部分**或纹理采样搬到 graphics pipeline 收益不确定。
  - 工程量：新增 `GraphicsPipeline` 资源（shader modules、vertex input、descriptor layouts、render pass 兼容、swapchain/offscreen target、syncing）在现有裸 Vulkan API 封装（Silk.NET，`VulkanDevice.cs`）上可行但属于新子系统；RmlUi 的 C++ 管线不能直接复用（不同语言/资源），只能作参考。**审计结论：不存在能直接套用的现成 graphics pipeline；硬件化 3D 是跨模块大改，短期风险高于收益。**

---

## 5. 实机数据（2026-12-15，小米平板 5，pid 30205）

场景：游戏运行中（动态战斗/地图，`polys=219~324`，`kindsA=5/1/1/1`、`kindsB=1/1/1/1`；`DebugFlags=8`、`cpu2d` 默认开、`skipframe` 默认开；margin=0，单窗口）。

### 5.1 默认配置原始日志（12:46:03~12:46:11，节选 7 行 perf + 6 行 cpu2d）

```
cpu2d(thread): 58.71 ms/frame (9 frames, both engines) dispA=0x08 dispB=0x00 kindsA=5/1/1/1 kindsB=1/1/1/1
perf: gameFps=8.2 presentFps=68.2 frameMs=122.2 gpuWaitMs=0.0 presentCallMs=0.3 presentMs=7.9 sortMs=0.9 polys=219 st1=0.4 st2=1.3 st3=0.1 stL=0.0 st4=5.2 cp=661KB lay=2 submitMs=22.1 intervalMs=114.3 target=256x384@x1(cap1,scale3D=1) frames=9782 presents=57900 handoffs=22169258 size=2560x1564 arm9=0x02004CA4 arm7=0x037FB2AA
cpu2d(thread): 57.89 ms/frame (10 frames, both engines) dispA=0x08 dispB=0x00 kindsA=5/1/1/1 kindsB=1/1/1/1
cpu2d(thread): 43.22 ms/frame (12 frames, both engines) ...
perf: gameFps=11.2 presentFps=37.4 frameMs=89.1 gpuWaitMs=3.1 presentCallMs=0.1 presentMs=9.8 sortMs=0.9 polys=219 st1=0.4 st2=1.1 st3=0.1 stL=0.0 st4=4.5 cp=661KB lay=2 submitMs=16.2 intervalMs=92.8 target=256x384@x1(cap1,scale3D=1) frames=9800 presents=57960 handoffs=22208923 size=2560x1564 arm9=0x01FF9800 arm7=0x037FF04C
cpu2d(thread): 53.83 ms/frame (11 frames, both engines) ...
perf: gameFps=10.6 presentFps=43.3 frameMs=94.5 gpuWaitMs=0.0 presentCallMs=0.2 presentMs=7.8 sortMs=0.8 polys=219 st1=0.4 st2=1.3 st3=0.1 stL=0.0 st4=5.2 cp=661KB lay=2 submitMs=18.1 intervalMs=89.6 target=256x384@x1(cap1,scale3D=1) frames=9811 presents=58005 handoffs=22236080 size=2560x1564 arm9=0x02004CA4 arm7=0x037FB2AA
cpu2d(thread): 49.37 ms/frame (11 frames, both engines) ...
perf: gameFps=9.4 presentFps=56.4 frameMs=106.4 gpuWaitMs=0.0 presentCallMs=0.3 presentMs=8.2 sortMs=0.8 polys=219 st1=0.4 st2=1.3 st3=0.1 stL=0.0 st4=6.2 cp=661KB lay=2 submitMs=15.7 intervalMs=102.8 target=256x384@x1(cap1,scale3D=1) frames=9821 presents=58065 handoffs=22259057 size=2560x1564 arm9=0x02004CA4 arm7=0x037FF7B6
perf: gameFps=9.7 presentFps=39.6 frameMs=103.3 gpuWaitMs=0.0 presentCallMs=0.2 presentMs=9.0 sortMs=0.7 polys=219 st1=0.4 st2=1.3 st3=0.1 stL=0.0 st4=5.1 cp=661KB lay=2 submitMs=18.1 intervalMs=110.9 target=256x384@x1(cap1,scale3D=1) frames=9832 presents=58110 handoffs=22282205 size=2560x1564 arm9=0x02001C8C arm7=0x037FE598
perf: gameFps=7.7 presentFps=63.8 frameMs=130.7 gpuWaitMs=0.0 presentCallMs=0.7 presentMs=9.2 sortMs=0.8 polys=219 st1=0.4 st2=1.3 st3=0.1 stL=0.0 st4=5.2 cp=661KB lay=2 submitMs=16.2 intervalMs=126.1 target=256x384@x1(cap1,scale3D=1) frames=9841 presents=58185 handoffs=22305138 size=2560x1564 arm9=0x02004CA4 arm7=0x037FB2AA
perf: gameFps=9.9 presentFps=59.3 frameMs=101.2 gpuWaitMs=0.0 presentCallMs=0.3 presentMs=7.5 sortMs=0.8 polys=219 st1=0.4 st2=2.3 st3=0.2 stL=0.0 st4=5.2 cp=661KB lay=2 submitMs=16.9 intervalMs=102.3 target=256x384@x1(cap1,scale3D=1) frames=9851 presents=58245 handoffs=22327008 size=2560x1564 arm9=0x0201CE88 arm7=0x037FF04C
```
（`cpu2d(thread)` 日志每 ~1s 一条，期间 43~59ms；此处节选。）

### 5.2 同轮广播 A/B（`am broadcast -a io.github.mm3recomp.diag --ei debugflags X --ei skip Y`）

**(a) 冻结场景（`--ez freeze true`，同一 7 文字层+polys=219 场景；稳态 6 秒，原始 `gpuWaitMs`）：**

| 配置 | 次数 | 中位数 gpuWait | 原始值(ms) | 说明 |
|---|---|---|---|---|
| 基线 `debugflags 8` | 5 | **69.5ms** | 68 70 72 68 70 | 全开 |
| 跳 OBJ `10` | 6 | 67.9 | 70 65 68 66 71 68 | OBJ 成本≈1.6ms |
| 跳 BG `12` | 5 | 68.6 | 69 72 61 68 70 | BG 平面路径后 ≈1ms |
| 跳 Margin `72` | 5 | 72.9 | 73 68 74 73 73 | margin=0，无收益 |
| 跳 3D Rasterize `8 + skip 32` | 6 | **29.7** | 30 27 30 31 30 25 | Rasterize≈40ms |
| 跳 2D DrawFrame `8 + skip 128` | 4 | **40.2** | 41 40 38 40 | DrawFrame≈29ms |

**(b) 非冻结动态场景（同一 6~8 秒窗口；`gpuWaitMs` 是最后一条 Present 的瞬时值，0 很多，因许多 Present 无新 GPU 工作/去重命中；仅作原始记录）：**

| 配置 | 样本数 | 平均 gpuWait | 原始值(ms) | 平均 gameFps | avg presentFps | polys |
|---|---|---|---|---|---|---|
| 基线 `debugflags 8` | 6 | 37.8 | 74 5 0 74 73 2 | 14.8 | 35.8 | 219 |
| 跳 OBJ `10` | 6 | 41.1 | 0 87 89 0 71 0 | 12.6 | 23.1 | 314,324,323,228,219（场景变化） |
| 跳 BG `12` | 7 | 10.0 | 0 0 69 0 0 0 1 | 12.4 | 53.2 | 219 |
| 跳 Margin `72` | 7 | 31.9 | 0 75 0 0 75 74 0 | 16.6 | 32.8 | 219 |
| 跳 Rasterize `8+skip32` | 7 | 10.4 | 0 40 0 33 0 0 0 | 16.7 | 50.9 | 314,338,228,219 |
| 跳 DrawFrame `8+skip128` | 8 | 8.6 | 0 0 1 0 67 0 1 0 | 12.0 | 77.3 | 219 |

> 说明：`gpuWaitMs`/`presentMs` 在 `FrameRenderer.cs:606-607` 是 `Last*` 瞬时值（不是均值），且 `SkipUnchangedFrame` 命中/未渲染的 Present 会给出 0；非冻结场景还有场景切换与帧率抖动，故 (b) 只作原值展示。干净拆账以 (a) 冻结同轮为准。

### 5.3 simpleperf

`/system/bin/simpleperf` 存在（version 1.build.V14.0.8.0.TKXMIXM），但 `simpleperf record -p $(pidof ...)` 报
`E event_selection_set.cpp:687] failed to open perf event file for event_type cpu-cycles: Permission denied`，
**无权限，未取得 CPU 热点**。

### 5.4 实测得到的额外事实

- 当前场景 `handoffs` 7.03s 内 +157,750 ≈ **22.4K/s**；同期 `frames` +69 → **≈2,280 次交接/帧**（263 行/帧 → ≈8.7 次/行）。
- `cpu2d(thread)` 重场景（7 文字层）**43~59ms/帧**，同期 `gameFps 8~11`；`gameFps` 与 `gpuWait` 并不总是单调关联（`gpuWait` 多为 0 的采样里 `gameFps` 也只有 8~11），说明**当前瓶颈已从 GPU 呈现侧转到模拟/CPU 合成侧**（两引擎 CPU 合成 ~50ms + 模拟交接 22K/s）。
- `submitMs` 15.7~22.1ms（`sortMs≈0.8`、`st1 0.4`、`st2 1.1~2.3`、`st3 0.1~0.2`、`st4 4.5~6.2`、`intervalMs` 90~126ms），是模拟线程的额外固定开销。
