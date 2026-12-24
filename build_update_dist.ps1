<#
.SYNOPSIS
    一键更新并编译到 dist，保留 dist\data 下的配置/高清包/ROM/固件/存档。

.DESCRIPTION
    可双击“一键编译到dist.bat”使用，也可以从命令行运行：
      .\build_update_dist.ps1
      .\build_update_dist.ps1 -ForceRecomp
      .\build_update_dist.ps1 -SyncHd
      .\build_update_dist.ps1 -Run

    行为：
      * 如果 mm3.exe 正在运行，会等待你关闭游戏后再继续；
      * 自动判断是否需要重编译 ARM9/ARM7（build\recompiled 缺失、recomp 配置/补丁/
        NDSRecomp 源文件比生成结果新时，自动加 -ForceRecomp）；
      * 自动在 src\ui 源文件变化时重编译原生 UI，并校验自定义金手指导出；
      * 通过 build.ps1 编译并发布到 dist，覆盖旧的运行库/程序；
      * 保留 dist\data\settings.ini、saves（含固件/存档/即时存档槽）、cheats、
        texturepack（含 battle_3d 高清包）和 mm3.nds；
      * 如果 dist 是全新的，自动补默认配置、固件与高清包（能找到的话）；
      * 最后检查关键二进制与 mm3_ui.dll 导出。
#>
param(
    [switch]$ForceRecomp,
    [switch]$SyncHd,
    [switch]$Run,
    [switch]$NoPause
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dist = Join-Path $root 'dist'
$dataDir = Join-Path $dist 'data'
$buildDir = Join-Path $root 'build'
$preserveDir = Join-Path $buildDir '_dist_preserve'
$bundledPython = 'C:\Users\WETALWAX\.dsh\dsh-runtimes\dsh-primary-runtime\dependencies\python\python.exe'
$dswanSrc = Join-Path $root 'src\host\native\dswan.dll'

function Write-Step([string]$msg) {
    Write-Host ""
    Write-Host "==> $msg" -ForegroundColor Cyan
}

function Find-Python {
    $cmd = Get-Command python -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $cmd = Get-Command py -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    if (Test-Path $bundledPython) { return $bundledPython }
    return $null
}

function Test-UiExport([string]$path) {
    if (-not (Test-Path $path)) { return $false }
    try {
        $bytes = [System.IO.File]::ReadAllBytes($path)
        $text = [System.Text.Encoding]::ASCII.GetString($bytes)
        return $text.Contains('mm3_ui_set_custom_cheats_text')
    } catch {
        return $false
    }
}

function Get-UiSourceNewest {
    $uiDir = Join-Path $root 'src\ui'
    $files = @()
    foreach ($sub in @('src', 'cmake', 'res')) {
        $p = Join-Path $uiDir $sub
        if (Test-Path $p) {
            $files += @(Get-ChildItem $p -Recurse -File -ErrorAction SilentlyContinue)
        }
    }
    $cmakeLists = Join-Path $uiDir 'CMakeLists.txt'
    if (Test-Path $cmakeLists) { $files += @(Get-Item $cmakeLists) }
    if ($files.Count -eq 0) { return [datetime]::MinValue }
    return ($files | Measure-Object -Property LastWriteTime -Maximum).Maximum
}

function Invoke-UiBuild {
    $uiDir = Join-Path $root 'src\ui'
    $uiBuild = Join-Path $uiDir 'build'
    $uiOut = Join-Path $uiBuild 'out\mm3_ui.dll'

    $cmake = $null
    $vsCmake = Get-ChildItem 'C:\Program Files\Microsoft Visual Studio' -Recurse -File -Filter 'cmake.exe' -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match 'CMake\\bin\\cmake\.exe$' } | Select-Object -First 1
    if ($vsCmake) { $cmake = $vsCmake.FullName }
    if (-not $cmake) {
        $cmd = Get-Command cmake -ErrorAction SilentlyContinue
        if ($cmd) { $cmake = $cmd.Source }
    }
    if (-not $cmake) { throw "未找到 cmake；无法重编译原生 UI（mm3_ui.dll）。" }

    $vcvars = Get-ChildItem 'C:\Program Files\Microsoft Visual Studio' -Recurse -File -Filter 'vcvars64.bat' -ErrorAction SilentlyContinue |
        Select-Object -First 1
    Write-Host "  cmake: $cmake"
    if ($vcvars) { Write-Host "  vcvars: $($vcvars.FullName)" }

    $configure = "`"$cmake`" -S `"$uiDir`" -B `"$uiBuild`" -DCMAKE_BUILD_TYPE=Release"
    $build = "`"$cmake`" --build `"$uiBuild`" --config Release -j 8"
    if ($vcvars) {
        $cmdLine = "call `"$($vcvars.FullName)`" >nul && $configure && $build"
        & cmd.exe /c $cmdLine
    } else {
        # 便携 MinGW 环境没有 nmake。显式指定生成器及编译器，避免继承旧缓存。
        $toolBin = 'D:/tools/mingw64/bin'
        if (Test-Path (Join-Path $toolBin 'g++.exe')) { $env:Path = "$toolBin;$env:Path" }
        $gcc = Get-Command gcc.exe -ErrorAction SilentlyContinue
        $gxx = Get-Command g++.exe -ErrorAction SilentlyContinue
        $ninja = Get-Command ninja.exe -ErrorAction SilentlyContinue
        if (!$gcc -or !$gxx -or !$ninja) { throw '原生 UI 构建需要 Visual Studio C++ 工具链，或 PATH 中的 MinGW GCC 和 Ninja。' }
        $uiBuild = Join-Path $uiDir 'build-mingw-ninja'
        $uiOut = Join-Path $uiBuild 'out/mm3_ui.dll'
        Write-Host "  Ninja + MinGW: $($gxx.Source)"
        & $cmake -S $uiDir -B $uiBuild -G Ninja -DCMAKE_BUILD_TYPE=Release "-DCMAKE_C_COMPILER=$($gcc.Source)" "-DCMAKE_CXX_COMPILER=$($gxx.Source)" "-DCMAKE_MAKE_PROGRAM=$($ninja.Source)"
        if ($LASTEXITCODE -ne 0) { throw 'UI CMake configure failed (MinGW + Ninja).' }
        & $cmake --build $uiBuild --config Release -j 8
        if ($LASTEXITCODE -ne 0) { throw '原生 UI 编译失败（MinGW + Ninja）。' }
        # 发布流程仍使用 src/ui/build 下的标准产物位置。
        $publishUi = Join-Path $uiDir 'build/out'
        $publishSdl = Join-Path $uiDir 'build/_deps/sdl3-build'
        New-Item -ItemType Directory -Force $publishUi,$publishSdl | Out-Null
        Copy-Item -LiteralPath $uiOut -Destination $publishUi -Force
        Copy-Item -LiteralPath (Join-Path $uiBuild '_deps/sdl3-build/SDL3.dll') -Destination $publishSdl -Force
    }
    if ($LASTEXITCODE -ne 0) { throw "原生 UI 编译失败（mm3_ui.dll）。" }
    if (-not (Test-Path $uiOut)) { throw "UI 编译后没有找到 $uiOut" }
    if (-not (Test-UiExport $uiOut)) {
        throw "新编译的 mm3_ui.dll 仍缺少 mm3_ui_set_custom_cheats_text 导出，请检查 src\ui。"
    }
    Write-Host "  原生 UI 已更新: $uiOut ($((Get-Item $uiOut).Length) 字节)"
}

function Test-NeedsRecomp {
    $arm9 = Join-Path $buildDir 'recompiled\ARM9\func_table.cs'
    $arm7 = Join-Path $buildDir 'recompiled\ARM7\func_table.cs'
    if (-not (Test-Path $arm9) -or -not (Test-Path $arm7)) {
        return "build\recompiled 不存在（首次构建或已被清理）"
    }
    # 注意：NDSRecomp 对未变化的文件不会重写，func_table.cs 可能仍是很早的时间；
    # 应使用 build\recompiled 下最新的生成文件（含已应用的金手指补丁）作为基准。
    $generated = Get-ChildItem (Join-Path $buildDir 'recompiled') -Recurse -File -Filter '*.cs' -ErrorAction SilentlyContinue
    if (-not $generated -or $generated.Count -eq 0) {
        return "build\recompiled 为空"
    }
    $ref = ($generated | Measure-Object -Property LastWriteTime -Maximum).Maximum
    $refFile = ($generated | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
    $inputDirs = @(
        'build.ps1',
        'recomp',
        'tools\CheatPatches',
        'tools\ExternalPatches',
        'tools\NDSRecomp',
        'tools\RomPrep',
        'src\recompiled_lib',
        'src\recompiled_lib_arm7'
    )
    $newest = $null
    $newestFile = $null
    foreach ($d in $inputDirs) {
        $p = Join-Path $root $d
        if (-not (Test-Path $p)) { continue }
        $files = if (Test-Path $p -PathType Leaf) {
            @(Get-Item $p)
        } else {
            Get-ChildItem $p -Recurse -File -ErrorAction SilentlyContinue |
                Where-Object { $_.FullName -notmatch '\\bin\\|\\obj\\' }
        }
        foreach ($f in $files) {
            if ($f.LastWriteTime -gt $ref -and (-not $newest -or $f.LastWriteTime -gt $newest)) {
                $newest = $f.LastWriteTime
                $newestFile = $f.FullName
            }
        }
    }
    $marker = Join-Path $buildDir 'recompiled\ARM9\funcs_101.cs'
    $cheatPatch = Join-Path $root 'tools\CheatPatches\arm9_cheats.patch'
    if ((Test-Path $cheatPatch) -and (Test-Path $marker)) {
        if ((Get-Item $cheatPatch).LastWriteTime -gt (Get-Item $marker).LastWriteTime) {
            return "金手指补丁比生成的 ARM9 代码新：$cheatPatch"
        }
    }
    if ($newestFile) {
        return "输入文件比 build\recompiled 新（基准 $refFile）：$newestFile"
    }
    return $null
}

# ---------------------------------------------------------------------------
# 0. 等待游戏退出，避免 DLL 被占用
# ---------------------------------------------------------------------------
$distExe = Join-Path $dist 'mm3.exe'
function Get-DistGameProcess {
    Get-Process mm3 -ErrorAction SilentlyContinue | Where-Object {
        try { $_.Path -and ([IO.Path]::GetFullPath($_.Path) -ieq [IO.Path]::GetFullPath($distExe)) } catch { $false }
    }
}
$proc = @(Get-DistGameProcess)
if ($proc.Count -gt 0) {
    Write-Host "检测到 Metal Max 3 正在运行 (PID $($proc.Id -join ', '))。"
    Write-Host "请关闭游戏窗口，脚本会自动继续..." -ForegroundColor Yellow
    while (@(Get-DistGameProcess).Count -gt 0) { Start-Sleep -Seconds 2 }
    Write-Host "游戏已退出，继续。"
}

# ---------------------------------------------------------------------------
# 0.5 校验仓库内提交的 dswan.dll（广域网联机原生库，构建固定使用这一份）
# ---------------------------------------------------------------------------
Write-Step "检查广域网联机原生库 dswan.dll"
if (-not (Test-Path $dswanSrc)) {
    throw "仓库内缺少 src\host\native\dswan.dll（广域网联机原生库）。请重新拉取仓库或恢复该文件。"
}
Write-Host "  源: $dswanSrc ($((Get-Item $dswanSrc).Length) 字节)"

# ---------------------------------------------------------------------------
# 1. 确定 ROM / 保留数据
# ---------------------------------------------------------------------------
Write-Step "检查 ROM 与需要保留的 dist 数据"
$distRom = Join-Path $dataDir 'mm3.nds'
$romSource = $null
if (Test-Path $distRom) {
    $romSource = $distRom
    Write-Host "  ROM: 使用 dist\data\mm3.nds（保留）"
} else {
    $cand = Get-ChildItem (Join-Path $root 'rom') -Filter '*.nds' -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -notlike '*_for_recomp.nds' } | Select-Object -First 1
    if ($cand) {
        $romSource = $cand.FullName
        Write-Host "  ROM: 使用 $romSource"
    }
}
if (-not $romSource) {
    throw "没有找到 ROM：请把 .nds 放到 $root\rom\，或先保留 dist\data\mm3.nds。"
}

New-Item -ItemType Directory -Force -Path $buildDir, $dataDir | Out-Null

# 作者在游戏里按 F12 录制/更新的下屏聚焦布局保存在 settings.ini。
# 发布前把它同步到仓库内的随包默认配置，保证重新打包后新预设不会丢失。
$overlaySettingsPath = Join-Path $dataDir 'settings.ini'
if (Test-Path $overlaySettingsPath) {
    $overlayLine = Get-Content $overlaySettingsPath -Encoding UTF8 |
        Where-Object { $_ -match '^display\.overlay_layouts\s*=\s*(.*)$' } | Select-Object -First 1
    if ($overlayLine -and $overlayLine -match '^display\.overlay_layouts\s*=\s*(.*)$') {
        $overlayValue = $Matches[1].Trim()
        if ($overlayValue -match '^v\d+;') {
            $repoOverlayFile = Join-Path $root 'config\overlay_layouts.txt'
            $oldOverlayValue = if (Test-Path $repoOverlayFile) { [IO.File]::ReadAllText($repoOverlayFile).Trim() } else { '' }
            if ($oldOverlayValue -ne $overlayValue) {
                New-Item -ItemType Directory -Force -Path (Split-Path $repoOverlayFile -Parent) | Out-Null
                [IO.File]::WriteAllText($repoOverlayFile, $overlayValue + "`n", [Text.UTF8Encoding]::new($false))
                Write-Host "  已同步 F12 叠加窗口布局到随包默认配置: config\overlay_layouts.txt"
            }
        }
    }
}

# 备份小型配置/存档/金手指（不复制大体积 texturepack；build.ps1 不会动它）
if (Test-Path $preserveDir) { Remove-Item -Recurse -Force $preserveDir }
New-Item -ItemType Directory -Force -Path $preserveDir | Out-Null
foreach ($item in @('settings.ini', 'saves', 'cheats')) {
    $src = Join-Path $dataDir $item
    if (Test-Path $src) {
        Copy-Item $src (Join-Path $preserveDir $item) -Recurse -Force
    }
}
$hadHdPack = Test-Path (Join-Path $dataDir 'texturepack\battle_3d\manifest.json')
Write-Host "  保留: settings.ini / saves / cheats / texturepack；现有战斗高清包: $(if ($hadHdPack) { '有' } else { '无' })"

# 如果 dist 缺少默认配置/固件/高清包，尝试补上（已有则绝不覆盖）
$defaultSettings = Join-Path $root '..\素材整理\DSH解包\发布文档\默认settings.ini'
if (-not (Test-Path (Join-Path $dataDir 'settings.ini')) -and (Test-Path $defaultSettings)) {
    Copy-Item $defaultSettings (Join-Path $dataDir 'settings.ini') -Force
    Write-Host "  已补默认配置: $defaultSettings"
}

$firmware = Join-Path $dataDir 'saves\mm3.ds.firmware'
if (-not (Test-Path $firmware)) {
    $fwCandidates = @(
        (Join-Path $root '..\MetalMax3-Recompiled-1.8.0-win-x64\data\saves\mm3.ds.firmware'),
        (Join-Path $root '..\重装机兵3静态重编译\mm3.ds.firmware')
    )
    foreach ($fw in $fwCandidates) {
        if (Test-Path $fw) {
            New-Item -ItemType Directory -Force -Path (Split-Path $firmware -Parent) | Out-Null
            Copy-Item $fw $firmware -Force
            Write-Host "  已补固件: $fw"
            break
        }
    }
}

# 2. 可选：同步战斗高清素材包
$python = Find-Python
$workspace = Join-Path $root '..\素材整理\DSH解包'
if ($SyncHd) {
    Write-Step "同步战斗高清素材包（07_sync_scene_hd.py）"
    $sync = Join-Path $workspace 'scripts\07_sync_scene_hd.py'
    if (-not (Test-Path $sync)) { throw "找不到 $sync" }
    if (-not $python) { throw "找不到 python，无法执行 07_sync_scene_hd.py" }
    & $python $sync
    if ($LASTEXITCODE -ne 0) { throw "07_sync_scene_hd.py 执行失败。" }
}

# 3. 原生 UI：缺失、源文件更新、或 dist 旧 UI 缺导出时重编
Write-Step "检查原生 UI (mm3_ui.dll)"
$uiBuild = Join-Path $root 'src\ui\build'
$uiOut = Join-Path $uiBuild 'out\mm3_ui.dll'
$uiNewest = Get-UiSourceNewest
$distUi = Join-Path $dist 'mm3_ui.dll'
# 工作区首次打包可以复用 dist 中仍与当前 UI 源码匹配的完整原生产物。
$distSdl = Join-Path $dist 'SDL3.dll'
if ((-not (Test-Path $uiOut)) -and (Test-UiExport $distUi) -and
    (Test-Path $distSdl) -and ((Get-Item $distUi).LastWriteTime -ge $uiNewest)) {
    $publishUi = Join-Path $uiBuild 'out'
    $publishSdl = Join-Path $uiBuild '_deps/sdl3-build'
    New-Item -ItemType Directory -Force $publishUi,$publishSdl | Out-Null
    Copy-Item -LiteralPath $distUi -Destination $publishUi
    Copy-Item -LiteralPath $distSdl -Destination $publishSdl
    Write-Host '  已复用 dist 中的最新原生 UI 和 SDL3。'
}
$needUi = (-not (Test-Path $uiOut)) -or
          ($uiNewest -gt (Get-Item $uiOut).LastWriteTime) -or
          (-not (Test-UiExport $uiOut)) -or
          (-not (Test-UiExport $distUi))
if ($needUi) {
    Invoke-UiBuild
} else {
    Write-Host "  原生 UI 已是最新: $uiOut"
}

# 4. 自动判断是否需要重编译 ARM9/ARM7
Write-Step "检查是否需要重编译 ARM9/ARM7"
$recompReason = $null
if (-not $ForceRecomp) {
    $recompReason = Test-NeedsRecomp
}
$doForceRecomp = $ForceRecomp -or ($null -ne $recompReason)
if ($doForceRecomp) {
    if ($ForceRecomp) {
        Write-Host "  使用 -ForceRecomp 强制重编译。"
    } else {
        Write-Host "  需要重编译: $recompReason"
    }
} else {
    Write-Host "  已有 build\recompiled，跳过 NDSRecomp（需要强制时可传 -ForceRecomp）。"
}

# 5. 调用 build.ps1 构建并发布到 dist
Write-Step "调用 build.ps1 编译并发布到 dist"
$tmpRom = Join-Path $buildDir '_build_input_rom.nds'
$buildRom = $romSource
$usedTmpRom = $false
if ([System.IO.Path]::GetFullPath($romSource) -eq [System.IO.Path]::GetFullPath($distRom)) {
    Copy-Item $romSource $tmpRom -Force
    $buildRom = $tmpRom
    $usedTmpRom = $true
}
try {
    $buildArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $root 'build.ps1'), '-RomPath', $buildRom)
    if ($doForceRecomp) { $buildArgs += '-ForceRecomp' }
    & powershell.exe @buildArgs
    if ($LASTEXITCODE -ne 0) { throw "build.ps1 执行失败（exit $LASTEXITCODE）。" }
} finally {
    if ($usedTmpRom -and (Test-Path $tmpRom)) { Remove-Item -Force $tmpRom -ErrorAction SilentlyContinue }
}

# ---------------------------------------------------------------------------
# 5.5 以仓库提交的 dswan.dll 为准部署到 dist，覆盖可能残留的旧副本
# ---------------------------------------------------------------------------
Write-Step "部署仓库内的 dswan.dll 到 dist"
Copy-Item $dswanSrc (Join-Path $dist 'dswan.dll') -Force
Write-Host "  dswan.dll: $dswanSrc -> dist\dswan.dll"

# 6. 恢复/校验保留的数据
Write-Step "恢复并校验配置/存档/高清包"
foreach ($item in @('settings.ini', 'saves', 'cheats')) {
    $dst = Join-Path $dataDir $item
    $bak = Join-Path $preserveDir $item
    if (-not (Test-Path $dst) -and (Test-Path $bak)) {
        Copy-Item $bak $dst -Recurse -Force
        Write-Host "  已恢复: $item"
    }
}
if (-not (Test-Path (Join-Path $dataDir 'settings.ini')) -and (Test-Path $defaultSettings)) {
    Copy-Item $defaultSettings (Join-Path $dataDir 'settings.ini') -Force
}
if (-not (Test-Path (Join-Path $dataDir 'saves\mm3.ds.firmware'))) {
    Write-Warning "dist\data\saves\mm3.ds.firmware 不存在，首次运行前需要放入固件。"
}
if (-not (Test-Path (Join-Path $dataDir 'texturepack\battle_3d\manifest.json'))) {
    Write-Host "  未找到战斗高清包，尝试从工作区同步..."
    $sync = Join-Path $workspace 'scripts\07_sync_scene_hd.py'
    if ((Test-Path $sync) -and $python) {
        & $python $sync
        if ($LASTEXITCODE -ne 0) { Write-Warning "高清包同步失败；继续使用原版贴图。" }
    } else {
        Write-Warning "无法自动生成战斗高清包；dist 将使用原版贴图。"
    }
}

# 7. 校验关键产物
Write-Step "校验关键产物"
$required = @(
    'mm3.exe', 'mm3.dll', 'NDSRenderer.dll', 'NTRModern.dll', 'LibRecomp.dll',
    'mm3_recompiled.dll', 'mm3_recompiled_arm7.dll', 'mm3_ui.dll', 'SDL3.dll', 'dswan.dll'
)
$missing = @()
foreach ($f in $required) {
    if (-not (Test-Path (Join-Path $dist $f))) { $missing += $f }
}
if ($missing.Count -gt 0) { throw "dist 缺少关键文件: $($missing -join ', ')" }
if (-not (Test-UiExport (Join-Path $dist 'mm3_ui.dll'))) {
    throw "dist\mm3_ui.dll 缺少 mm3_ui_set_custom_cheats_text 导出。"
}
$hdManifest = Join-Path $dataDir 'texturepack\battle_3d\manifest.json'
$hdCount = 0
if (Test-Path $hdManifest) {
    try {
        $m = Get-Content -Raw -Encoding UTF8 $hdManifest | ConvertFrom-Json
        $hdCount = $m.entries.Count
    } catch { $hdCount = -1 }
}
$uiInfo = Get-Item (Join-Path $dist 'mm3_ui.dll')
Write-Host "  dist: $dist"
Write-Host "  mm3_ui.dll: $($uiInfo.Length) 字节 ($($uiInfo.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss')))"
Write-Host "  battle_3d manifest 条目: $hdCount"
Write-Host "  配置: $(if (Test-Path (Join-Path $dataDir 'settings.ini')) { '保留' } else { '缺失' })；存档目录: $(if (Test-Path (Join-Path $dataDir 'saves')) { '保留' } else { '缺失' })"

Write-Host ""
Write-Host "========================================" -ForegroundColor Green
Write-Host "构建完成，已更新到 dist。" -ForegroundColor Green
Write-Host "运行测试: $dist\mm3.exe" -ForegroundColor Green
Write-Host "日志目录: $dist\log" -ForegroundColor Green
Write-Host "========================================" -ForegroundColor Green

if ($Run) {
    Start-Process -FilePath (Join-Path $dist 'mm3.exe') -WorkingDirectory $dist
}
exit 0
