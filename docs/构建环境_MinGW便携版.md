# 免管理员构建环境（便携 CMake + MinGW，用于 `src/ui/mm3_ui.dll`）

本机没有 Visual Studio，也没有管理员权限。实测下面这套**纯便携、免安装、免管理员**的工具链可以
完整编译 `src/ui` 的 `mm3_ui.dll`，并让 `dist/mm3.exe` 以窗口模式正常启动。

## 1. 已安装位置

| 工具 | 路径 | 版本 |
| --- | --- | --- |
| .NET 10 SDK | `D:\dotnet` | 10.0.405 |
| CMake（便携 zip） | `D:\tools\cmake\bin\cmake.exe` | 4.5.1 |
| MinGW-w64 GCC（winlibs 便携 zip） | `D:\tools\mingw64` | GCC 16.2.0 (UCRT, posix, seh) |
| Git | `C:\Program Files\Git\cmd` | 系统自带 |

CMake 配置/构建会通过 `FetchContent` 从 GitHub 拉取并编译 SDL3 3.4.18、FreeType 2.14.3、RmlUi 6.3，
所以**首次配置需要外网**（本机走系统代理 `http://127.0.0.1:10808`），耗时约 10 分钟。

## 2. 一条龙命令（PowerShell）

```powershell
$env:Path = "D:\dotnet;D:\tools\mingw64\bin;D:\tools\cmake\bin;C:\Program Files\Git\cmd;" + $env:Path

# 首次配置（只需一次）
cmake -S src\ui -B src\ui\build-mingw -G "MinGW Makefiles" -DCMAKE_BUILD_TYPE=Release `
      -DCMAKE_C_COMPILER=D:/tools/mingw64/bin/gcc.exe `
      -DCMAKE_CXX_COMPILER=D:/tools/mingw64/bin/g++.exe

# 编译
cmake --build src\ui\build-mingw --config Release -j 8
```

产物：

- `src/ui/build-mingw/out/libmm3_ui.dll`（MinGW 默认带 `lib` 前缀）
- `src/ui/build-mingw/_deps/sdl3-build/SDL3.dll`

`build.ps1` 的发布步骤会自动把它改名为 `dist/mm3_ui.dll`，并复制 `SDL3.dll` 与
`libgcc_s_seh-1.dll` / `libstdc++-6.dll` / `libwinpthread-1.dll`。

## 3. 和 MSVC 流程的差异

- MSVC 产物在 `src/ui/build/out/mm3_ui.dll`，没有 `lib` 前缀；`build.ps1` 两个路径都会找。
- MinGW 版 `mm3_ui.dll` 依赖上面三个 GCC 运行时 DLL，必须和 exe 放在同一目录（`build.ps1` 已处理）。
- 若以后装了 VS Build Tools（需要管理员 UAC），仍可按原 `AGENTS.md` 的 MSVC 流程构建，二者互不影响。

## 4. 注意

- `src/ui/build-mingw/` 已在 `.gitignore` 中忽略，构建产物不进仓库。
- 中文字符串依赖 `/utf-8`（MSVC）或源码 UTF-8（GCC）均可正常显示。
- 若 `cmake` 不在 PATH，`build.ps1` 会跳过 UI 构建；此时 `dist` 里不会带 `mm3_ui.dll`，窗口模式无法启动。
