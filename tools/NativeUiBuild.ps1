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

function Get-UiSourceNewest([string]$root) {
    $uiDir = Join-Path $root 'src\ui'
    $files = @()
    foreach ($sub in @('src', 'cmake', 'res')) {
        $p = Join-Path $uiDir $sub
        if (Test-Path $p) {
            $files += @(Get-ChildItem $p -Recurse -File -ErrorAction SilentlyContinue | Where-Object { $_.Extension -ne '.md' })
        }
    }
    $cmakeLists = Join-Path $uiDir 'CMakeLists.txt'
    if (Test-Path $cmakeLists) { $files += @(Get-Item $cmakeLists) }
    if ($files.Count -eq 0) { return [datetime]::MinValue }
    return ($files | Measure-Object -Property LastWriteTime -Maximum).Maximum
}

function Invoke-UiBuild([string]$root) {
    $uiDir = Join-Path $root 'src\ui'
    $uiBuild = Join-Path $uiDir 'build'
    $uiOut = Join-Path $uiBuild 'out\mm3_ui.dll'

    # 优先定位带 x64 编译器的 VS（含 Insiders），避免递归查找不存在的 VS 目录。
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    $vsRoot = $null
    if (Test-Path -LiteralPath $vswhere) {
        $vsRoot = & $vswhere -latest -prerelease -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    }
    $vcvars = $null
    $cmake = $null
    if ($vsRoot) {
        $vcvars = Get-Item -LiteralPath (Join-Path $vsRoot 'VC\Auxiliary\Build\vcvars64.bat') -ErrorAction SilentlyContinue
        $candidate = Join-Path $vsRoot 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'
        if (Test-Path -LiteralPath $candidate) { $cmake = $candidate }
    }
    $toolBin = 'D:\tools\mingw64\bin'
    if (-not $cmake) {
        $cmd = Get-Command cmake.exe -ErrorAction SilentlyContinue
        if ($cmd) { $cmake = $cmd.Source }
        elseif (Test-Path "$toolBin\cmake.exe") { $cmake = "$toolBin\cmake.exe" }
        else { throw '未找到 CMake，无法重编译原生 UI。' }
    }
    Write-Host "  cmake: $cmake"
    if ($vcvars) { Write-Host "  vcvars: $($vcvars.FullName)" }

    $configure = "`"$cmake`" -S `"$uiDir`" -B `"$uiBuild`" -DCMAKE_BUILD_TYPE=Release"
    $build = "`"$cmake`" --build `"$uiBuild`" --config Release -j 8"
    if ($vcvars) {
        $cmdLine = "call `"$($vcvars.FullName)`" >nul && $configure && $build"
        & cmd.exe /c $cmdLine
    } else {
        # 便携 MinGW 环境没有 nmake。显式指定生成器及编译器，避免继承旧缓存。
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

# 两个发布入口都检查标准目录。Ninja 无需重新链接时保留 DLL 原有时间戳。
function Test-UiBuildRequired([string]$root) {
    $dir = Join-Path $root 'src\ui\build'
    $dll = Join-Path $dir 'out\mm3_ui.dll'
    return (-not (Test-UiExport $dll)) -or
           (-not (Test-Path (Join-Path $dir '_deps\sdl3-build\SDL3.dll'))) -or
           ((Get-UiSourceNewest $root) -gt (Get-Item $dll).LastWriteTime)
}
