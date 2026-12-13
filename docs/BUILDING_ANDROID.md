# 构建与部署 Android 版（arm64-v8a）

本文对应实施方案 [`ANDROID_PORT_PLAN.md`](ANDROID_PORT_PLAN.md)。覆盖：环境准备、一键构建、手动分步构建、真机部署、`adb logcat` 排错、已知限制。

> **BYOR（自备 ROM）**：本仓库不分发任何 ROM/BIOS/固件，也不分发自 ROM 重编译生成的代码。
> APK 必须由**你自己**在本机用**你自己的 ROM** 构建。详见方案 §5。

---

## 1. 环境要求

| 组件 | 版本要求 | 本机已验证版本 | 检查命令 |
| --- | --- | --- | --- |
| .NET SDK | **10.0.x** | 10.0.400 | `dotnet --version` |
| .NET `android` workload | 与 SDK 匹配 | `android 36.1.69/10.0.100` | `dotnet workload list` |
| Android SDK Platform | API 28+（推荐 34+） | platforms 30–37 | `sdkmanager --list_installed` |
| Android Build-Tools | 34+ | 30.0.2 – 37.0.0 | 同上 |
| Android NDK | **r27 或 r28** | `27.2.12479018` | `ls $ANDROID_HOME/ndk` |
| CMake（SDK 附带） | 3.22+ | `Sdk/cmake/3.22.1` | `cmake --version` |
| JDK | 17–21 | Microsoft OpenJDK `21.0.12.101-hotspot` | `java -version` |

### 1.1 安装

```powershell
# .NET 10 SDK（若尚未安装）
winget install Microsoft.DotNet.SDK.10

# Android workload
dotnet workload install android

# Android SDK 组件（若尚未安装；sdkmanager 在 %ANDROID_HOME%\cmdline-tools\latest\bin）
sdkmanager "platforms;android-36" "build-tools;36.0.0" "ndk;27.2.12479018" "cmake;3.22.1" "platform-tools"
```

### 1.2 环境变量

```powershell
$env:ANDROID_HOME = "$env:LOCALAPPDATA\Android\Sdk"   # 必须指向 SDK 根目录
# JAVA_HOME 推荐指向 Microsoft OpenJDK：
$env:JAVA_HOME    = "C:\Program Files\Microsoft\jdk-21.0.12.101-hotspot"
```

> ⚠️ **常见坑**：`JAVA_HOME` 可能指向已移动的 Android Studio 自带 JBR（本机就出现过 `M:\AndroidStudio\jbr` 失效）。
> `android\build-android.ps1` 会自动优先选择 `C:\Program Files\Microsoft\jdk-*`，可绕过该问题。

### 1.3 原生依赖（RmlUi 6.3 / FreeType 2.14.3）

Android 原生 UI 层需要两份**宽松许可**的第三方源码，它们**不入库**（`.gitignore` 已忽略 `.deps/`）：

| 依赖 | 许可 | 期望位置（默认） | 覆盖变量 |
| --- | --- | --- | --- |
| RmlUi **6.3** | MIT | `.deps/rmlui-6.3/` | `-DMM3_RMLUI_DIR=<path>` |
| FreeType **2.14.3** | FTL | `.deps/freetype-2.14.3/` | `-DMM3_FREETYPE_DIR=<path>` |

来源（任选其一）：

```bash
# 有网：直接下 tag 对应的 tarball（注意 github.com 的 git 协议在部分网络下不可用，codeload 可用）
curl -L -o .deps/rmlui.tar.gz   https://codeload.github.com/mikke89/RmlUi/tar.gz/refs/tags/6.3
curl -L -o .deps/ft.tar.gz      https://codeload.github.com/freetype/freetype/tar.gz/refs/tags/VER-2-14-3
mkdir -p .deps && tar xzf .deps/rmlui.tar.gz -C .deps && mv .deps/RmlUi-6.3 .deps/rmlui-6.3
tar xzf .deps/ft.tar.gz -C .deps && mv .deps/freetype-VER-2-14-3 .deps/freetype-2.14.3
```

```powershell
# 无网 / 已有本地副本：直接用 -DMM3_RMLUI_DIR / -DMM3_FREETYPE_DIR 指向任意目录
```

> 版本必须与桌面端 `src/ui/CMakeLists.txt` 锁定的版本一致（RmlUi `6.3`、FreeType `VER-2-14-3`），
> 否则 UI 的 C++ API 可能不匹配。

---

## 2. 一键构建（推荐）

```powershell
# 你的 ROM 放在 .\rom\ 或显式传入
.\android\build-android.ps1 -RomPath 'D:\roms\mm3.nds'

# 构建 + 直接安装到已连接设备
.\android\build-android.ps1 -RomPath 'D:\roms\mm3.nds' -Install

# 只重建 APK（重编译产物与原生库已存在）
.\android\build-android.ps1 -SkipRecompile -SkipNative

# Release 包
.\android\build-android.ps1 -Configuration Release
```

脚本三步：

1. **重编译**：调用仓库根 `build.ps1`，用你的 ROM 生成 `build/recompiled/ARM9|ARM7/**.cs`（与桌面端完全同一份产物）。
2. **原生库**：用 NDK 交叉编译 `android/native` → `libmm3_ui.so`（`arm64-v8a`，16 KB 页对齐，已 strip）。
3. **APK**：`dotnet build src/android/mm3.android.csproj`，签名 APK 复制到 `dist/android/`。

产物：

```
dist\android\mm3-android-arm64-v8a-debug.apk
```

### 2.1 内嵌 ROM / 固件 / 存档（**仅本机测试**）

默认 APK **不含任何 ROM**，首次运行需手动「导入 ROM」。若只是自己在本机测试、想省掉导入这一步，可显式加参数把**你自己的**数据打进包里：

```powershell
.\android\build-android.ps1 -SkipRecompile -SkipNative `
    -EmbedRom -EmbedFirmware -EmbedSave -Configuration Release
```

| 参数 | 内容 | 默认来源 |
| --- | --- | --- |
| `-EmbedRom` | ROM → `assets/rom/mm3.nds`，首启自动校验并装入 | `dist\data\mm3.nds` 或 `-RomPath` |
| `-EmbedFirmware` | 固件 → `assets/saves/mm3.DS.firmware`（使 `Model.DS` 生效） | `dist\data\saves\*.firmware` 或 `-FirmwarePath` |
| `-EmbedSave` | 存档 → `assets/saves/mm3.sav`（续用桌面进度） | `dist\data\saves\mm3.sav` 或 `-SavePath` |

> ⚠️ **合规**：这样打出的 APK 含版权游戏数据（你 dump 的 ROM/固件）。**只能留在你自己的设备上，绝不可分发或提交**。
> 相应目录 `src/android/Assets/` 已加入 `.gitignore`，脚本构建完成后会自动删除暂存副本（`-KeepEmbedded` 可保留）。
>
> 切换内嵌/非内嵌构建时建议加 `-Clean`，避免 aapt2 资源缓存残留。

---

## 3. 手动分步构建

### 3.1 重编译（生成游戏代码）

```powershell
.\build.ps1 -RomPath 'D:\roms\mm3.nds'
```

确认 `build\recompiled\ARM9\func_table.cs` 与 `build\recompiled\ARM7\func_table.cs` 存在。

### 3.2 交叉编译原生 UI 层

```powershell
$ndk = "$env:ANDROID_HOME\ndk\27.2.12479018"
$cmake = "$env:ANDROID_HOME\cmake\3.22.1\bin\cmake.exe"

& $cmake -G Ninja -S android\native -B android\native\build-arm64 `
    "-DCMAKE_TOOLCHAIN_FILE=$ndk\build\cmake\android.toolchain.cmake" `
    -DANDROID_ABI=arm64-v8a -DANDROID_PLATFORM=android-28 -DANDROID_STL=c++_static `
    -DCMAKE_BUILD_TYPE=Release

& $cmake --build android\native\build-arm64 -j 8
```

产物：`android\native\build-arm64\out\libmm3_ui.so`

自检（应输出 `Machine: AArch64`，且 `DT_NEEDED` 只有 `libm/libdl/libc`）：

```powershell
& "$ndk\toolchains\llvm\prebuilt\windows-x86_64\bin\llvm-readelf.exe" -h android\native\build-arm64\out\libmm3_ui.so
& "$ndk\toolchains\llvm\prebuilt\windows-x86_64\bin\llvm-readelf.exe" -d android\native\build-arm64\out\libmm3_ui.so
```

### 3.3 构建 APK

```powershell
$env:JAVA_HOME = "C:\Program Files\Microsoft\jdk-21.0.12.101-hotspot"
dotnet build src\android\mm3.android.csproj -c Debug
```

产物：`src\android\bin\Debug\net10.0-android\io.github.mm3recomp.android-Signed.apk`

### 3.4 模拟器（x86_64 ABI）

真机是 arm64，但本机模拟器是 x86_64，因此需要额外构建 x86_64 原生库：

```powershell
& $cmake -G Ninja -S android\native -B android\native\build-x64 `
    "-DCMAKE_TOOLCHAIN_FILE=$ndk\build\cmake\android.toolchain.cmake" `
    -DANDROID_ABI=x86_64 -DANDROID_PLATFORM=android-28 -DANDROID_STL=c++_static -DCMAKE_BUILD_TYPE=Release
& $cmake --build android\native\build-x64 -j 8
```

`mm3.android.csproj` 会在 `build-x64\out\libmm3_ui.so` 存在时自动把它按 `x86_64` 打包。

---

## 4. 部署与运行

### 4.1 安装

```powershell
$adb = "$env:ANDROID_HOME\platform-tools\adb.exe"
& $adb devices                       # 确认设备已授权
& $adb install -r dist\android\mm3-android-arm64-v8a-debug.apk
```

模拟器启动（本机 AVD 名 `mm3test`，API 34 / x86_64）：

```powershell
& "$env:ANDROID_HOME\emulator\emulator.exe" -avd mm3test -gpu swiftshader_indirect -no-snapshot
```

### 4.2 首次运行

1. App 启动后显示工具栏：**导入 ROM / 开始 / 布局**。
2. 点「导入 ROM」→ 系统文件选择器（SAF）→ 选你的 `.nds`。
   - ROM 会被复制到应用私有目录 `filesDir/rom/mm3.nds` 并校验 SHA-1。
   - 校验失败会 Toast 提示具体原因（不是 NDS / 不是本作 / 版本不符）。
3. 点「开始」启动游戏。
4. 下屏区域（画面下方那颗屏）用手指点击/拖动 = NDS 触控笔。
5. 虚拟摇杆/按键默认显示；插入手柄或用实体按键操作后自动隐藏。
6. 「布局」按钮在 上下分屏 / 仅上屏 / 仅下屏 / 自动3D / 左右分屏 / 角落小窗 之间循环。
7. 「设置」按钮打开 Android 原生设置面板：布局、交换上下屏、内部画质(1–4x)、缩放滤镜、PiP 角落/尺寸/外侧、
   两侧边距、音量、静音，以及导出存档 / 导出日志 / 截图（均落到 `Download/mm3save/`）。
   > 桌面端的 RmlUi 富 UI 仍是桌面专属：它依赖窗口/事件后端，移植到 Android 需要一层 SDL 表面桩
   > (已枚举：23 个函数 / 14 类事件 / 19 个 scancode / 22 个手柄常量 / 1 处 PNG 解码) 并交叉编译 GLAD+VMA。
   > 见 `ANDROID_PORT_PLAN.md` §8.3。

存档位置（应用私有，卸载即丢，建议定期导出）：

```
/data/data/io.github.mm3recomp.android/files/saves/mm3.sav
```

---

## 5. `adb logcat` 排错

App 的日志同时写入 logcat（tag `mm3`）和 `filesDir/logs/mm3.log`。

```powershell
$adb = "$env:ANDROID_HOME\platform-tools\adb.exe"

# 只看我们的日志（推荐）
& $adb logcat -s mm3:V

# 带上 Mono/.NET 运行时与崩溃日志
& $adb logcat -s mm3:V MonoDroid:V AndroidRuntime:E DEBUG:V

# 清空后重启再抓
& $adb logcat -c
& $adb shell am force-stop io.github.mm3recomp.android
& $adb shell am start -n io.github.mm3recomp.android/crc64...MainActivity
```

导出应用私有日志（Debug 包可直接 run-as）：

```powershell
& $adb shell run-as io.github.mm3recomp.android cat files/logs/mm3.log > mm3.log
```

### 5.1 关键日志行

| 日志 | 含义 |
| --- | --- |
| `Android host init: data=...` | 路径初始化完成（应为 `/data/user/0/...`） |
| `Surface available WxH (window=0x...)` | `ANativeWindow` 取到，准备创建 Vulkan 表面 |
| `Renderer creation failed` | Vulkan 表面/设备创建失败，详见堆栈 |
| `vkCreateAndroidSurfaceKHR is unavailable` | 设备未暴露 `VK_KHR_android_surface`（模拟器 GPU 配置问题） |
| `MISSING_FUNC 0xXXXXXXXX jump/lookup` | 游戏跳到了未重编译的地址（反馈闭环，可回填 xmap） |
| `GAME ERROR: ...` | 模拟器内部错误 |
| `Present failed` | 交换链问题（多半是 surface 生命周期） |

### 5.2 常见故障对照

| 现象 | 可能原因 | 处理 |
| --- | --- | --- |
| `dotnet build` 报找不到 `net10.0-android` | 没装 android workload | `dotnet workload install android` |
| 报 `XARB1000` / `Android SDK directory not found` | `ANDROID_HOME` 未设置 | 设 `ANDROID_HOME`，重启终端 |
| `java.lang.NoClassDefFoundError` / JDK 相关 | `JAVA_HOME` 指向坏路径 | 指向 `C:\Program Files\Microsoft\jdk-21.*` |
| CMake 报 `No CMAKE_C_COMPILER` | 未传 `-DCMAKE_TOOLCHAIN_FILE` | 按 §3.2 传 NDK toolchain |
| CMake 报 `Compatibility with CMake < 3.5` | 用了 CMake 4.x | 用 `Sdk/cmake/3.22.1` 的 cmake |
| `libmm3_ui.so` 未打进 APK | `AndroidNativeLibrary` 路径不对 | 确认 `build-arm64/out/libmm3_ui.so` 存在再 build |
| 安装后闪退 | 见 `AndroidRuntime:E` | 抓完整 logcat |
| 画面黑屏但日志正常 | 设备 Vulkan 缺 `shaderInt64` | 见方案 §7.2（降级着色器变体） |
| 无声音 | AudioTrack 初始化失败 | 日志 `AudioTrack failed to initialise` |

---

## 6. 与桌面版的关系

| 项 | 桌面 | Android |
| --- | --- | --- |
| 入口 | `src/host/Program.cs`（SDL3） | `src/android/MainActivity.cs`（托管 Activity） |
| 窗口/表面 | `SDL_Vulkan_CreateSurface` | `ANativeWindow` + `vkCreateAndroidSurfaceKHR` |
| 输入 | SDL 键盘/鼠标/手柄 | Android 触摸/`KeyEvent`/`MotionEvent` |
| 音频 | SDL3 push stream | `AudioTrack` + 环形缓冲 |
| UI | RmlUi（`mm3_ui.dll`） | RmlUi（`libmm3_ui.so`，同一套 C ABI，增量 Android 后端） |
| 游戏代码 | `build/recompiled` → `mm3_recompiled.dll` | 同一份源码 → 编入 APK |
| 补丁 | `Program.Patches.cs` | **同一份文件**（方案 §6.3） |

**PC 端不受影响**：桌面构建命令 (`build.ps1` / `dotnet publish -r win-x64`) 与运行路径未改变。
渲染器新增的 `INativeContext` 参数是可选参数，桌面传 `null`，行为与之前一致。

---

## 7. 已知限制（截至本次实现）

如实标注，不夸大：

1. **已在两台真机验证通过**：
   - OnePlus PJZ110（Adreno 750 / Android 17）：画面方向、左右分屏、虚拟按键、存档导出正常，约 58 fps（原生 int64 着色器）。
   - Xiaomi Pad 5（Adreno 640 / Android 13）：无 `shaderInt64`，走 `-O0` 降级着色器（`Rasterize_NoInt64` / `DrawFrame_NoInt64`），约 47 fps。
2. **模拟器未验证**：本机 x86_64 AVD 缺少 hypervisor 驱动。
3. **RmlUi 完整 Android 后端未接入**：原生菜单仍是桌面专属；Android 用原生工具栏 + 虚拟按键替代。
4. **第二屏/HDMI 输出**未实现。
5. Android 侧暂不支持桌面端的「战斗镜头缩放」微调（`Program.Patches.cs` 中已用 `#if !ANDROID` 隔离）。
6. **`SyncLeadLines = 4`** 是 Android 默认值（桌面为 1）。它放宽了两个被模拟 CPU 的同步粒度以换取帧率（每帧握手 ~6100 → ~1760 次）。若遇到时序相关的怪异行为，可把它调回 1 复现桌面级时序。
7. **ARM9 热路径原生化（`NativeFastPatches`）已在安卓启用**（2026-12-13 起与桌面共用同一实现），启动日志会出现 `[FASTPATCH] installed: FUN_01FF9A60`。想 A/B 对比可设环境变量 `MM3_DISABLE_FAST_PATCHES=1` 回退。
8. **联机（dswan）与剪贴板粘贴在安卓不可用**：宿主侧 `WanMultiplayer.cs` 未加入安卓工程，`SDL_GetClipboardText()` 在安卓返回 `nullptr`，所以联机面板的房号粘贴是空操作。
9. **战斗状态相关表现（下屏拆分等）** 依赖主线移植过来的战斗锁存，属于"代码已就位、尚未目视确认"，进/出战斗时可用 `adb logcat | findstr BATTLE` 观察。

---

## 8. 许可证

- 新增的 Android 代码沿用仓库许可证。
- 交叉编译进 `libmm3_ui.so` 的第三方库：**RmlUi 6.3（MIT）**、**FreeType 2.14.3（FTL）**。
  分发 APK 时需随附这两份许可文本（见 `NOTICE.md`）。
- **禁止**把任何 ROM、BIOS、固件或重编译产物放入仓库/发布包。
