<#
.SYNOPSIS
    Builds Metal Max 3 Static Recompilation from your own .nds ROM into dist\mm3.exe.
#>
param(
    [string]$RomPath = "",
    [switch]$ForceRecomp,
    [switch]$Run
)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    # 1. Locate .NET 10 SDK
    # 机器上可能同时存在多个 dotnet：系统目录只有运行时，真正带 10.x SDK 的安装在
    # 别的目录（例如 D:\dotnet）。必须挑真正带 10.x SDK 的那一个，并同步设置
    # DOTNET_ROOT/PATH，否则子进程（RomPrep 等）仍会解析到没有 SDK 的 dotnet。
    $dotnet = $null
    $dotnetRoots = @()
    if ($env:DOTNET_ROOT) { $dotnetRoots += $env:DOTNET_ROOT }
    $dotnetRoots += 'D:\dotnet'
    $dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($dotnetCmd -and $dotnetCmd.Source) {
        $dotnetRoots += (Split-Path $dotnetCmd.Source -Parent)
    }
    foreach ($root in ($dotnetRoots | Where-Object { $_ } | Select-Object -Unique)) {
        $candidate = Join-Path $root 'dotnet.exe'
        if (-not (Test-Path $candidate)) { continue }
        $sdks = @(& $candidate --list-sdks 2>$null)
        if ($sdks | Where-Object { $_ -match '^10\.' }) {
            $dotnet = $candidate
            $env:DOTNET_ROOT = $root
            if (($env:PATH -split ';') -notcontains $root) { $env:PATH = "$root;$env:PATH" }
            break
        }
    }
    if (-not $dotnet) {
        throw ".NET 10 SDK was not found. Install .NET 10 SDK first, or set DOTNET_ROOT to the directory containing the 10.x SDK."
    }
    Write-Host "Using .NET SDK: $dotnet"

    # 2. Locate user's .nds ROM
    if ([string]::IsNullOrWhiteSpace($RomPath)) {
        $found = Get-ChildItem -Path (Join-Path $PSScriptRoot 'rom') -Filter '*.nds' -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -notlike '*_for_recomp.nds' } |
            Select-Object -First 1
        if ($found) { $RomPath = $found.FullName }
    }
    if ([string]::IsNullOrWhiteSpace($RomPath) -or -not (Test-Path $RomPath)) {
        throw "No .nds ROM found. Place your Metal Max 3 .nds ROM in the 'rom\' folder (or pass -RomPath <path>)."
    }
    $RomPath = (Resolve-Path $RomPath).Path
    Write-Host "[1/4] Using ROM: $RomPath"

    $buildDir = Join-Path $PSScriptRoot 'build'
    $recompOut = Join-Path $buildDir 'recompiled'
    $romForRecomp = Join-Path $buildDir 'mm3_for_recomp.nds'
    New-Item -ItemType Directory -Force -Path $buildDir, $recompOut | Out-Null

    # 3. Decompress ARM9 overlays & run NDSRecomp when needed
    $arm9Sentinel = Join-Path $recompOut 'ARM9\func_table.cs'
    $arm7Sentinel = Join-Path $recompOut 'ARM7\func_table.cs'
    if ($ForceRecomp -or -not (Test-Path $arm9Sentinel) -or -not (Test-Path $arm7Sentinel)) {
        Write-Host "[2/4] Preparing ROM overlays (BLZ decompression)..."
        & $dotnet run --project (Join-Path $PSScriptRoot 'tools\RomPrep\RomPrep.csproj') -c Release -- "$RomPath" "$romForRecomp"
        if ($LASTEXITCODE -ne 0) { throw "RomPrep failed." }

        Write-Host "[3/4] Running NDSRecomp for ARM9 & ARM7..."
        & $dotnet build (Join-Path $PSScriptRoot 'tools\NDSRecomp\NDSRecomp.csproj') -c Release
        if ($LASTEXITCODE -ne 0) { throw "Building NDSRecomp failed." }
        $recompDll = Join-Path $PSScriptRoot 'tools\NDSRecomp\bin\Release\net10.0\NDSRecomp.dll'

        Copy-Item (Join-Path $PSScriptRoot 'build\mm3_merged.xmap') (Join-Path $buildDir 'mm3_arm9_with_ov.xmap') -Force -ErrorAction SilentlyContinue
        if (-not (Test-Path (Join-Path $buildDir 'mm3_arm9_with_ov.xmap'))) {
            Copy-Item (Join-Path $PSScriptRoot 'recomp\mm3_arm9_with_ov.xmap') (Join-Path $buildDir 'mm3_arm9_with_ov.xmap') -Force
        }
        Copy-Item (Join-Path $PSScriptRoot 'recomp\mm3_arm7.xmap') (Join-Path $buildDir 'mm3_arm7.xmap') -Force

        $arm9Toml = @"
[input]
rom_file_path = "$($romForRecomp -replace '\\', '/')"
symbols_file_path = "mm3_arm9_with_ov.xmap"
processor = "ARM9"
output_func_path = "recompiled/ARM9"
returns_twice_funcs = ["FUN_020036F8"]
noreturn_funcs = ["EXT_FUN_01F20338"]

[patches]
stubs = []
ignored = [
  "FUN_01FF997C",
  "FUN_01FF9B90",
  "FUN_02000004",
  "FUN_02000008",
  "FUN_0200000C",
  "FUN_02030C80",
  "FUN_02030D38",
  "FUN_020313C8",
  "FUN_020E6D4E",
  "FUN_020EF9B0",
  "FUN_020FA894",
  "FUN_020FB190",
  "FUN_020FB264",
  "FUN_020FB298",
  "FUN_020FB4F8",
  "FUN_020FB528",
  "FUN_020FB634",
  "FUN_020FB7C8",
  "FUN_020FB8BC",
  "FUN_020FB9D0",
  "FUN_020FC346",
  "FUN_020FC8BE",
  "FUN_020FCAA6",
  "FUN_020FCC2A",
  "FUN_020FCFFE",
  "OV0_FUN_02280990",
  "OV0_FUN_02280F38",
  "OV0_FUN_02281238",
  "OV0_FUN_02281A48",
  "OV0_FUN_02281F08",
  "OV2_FUN_02280FE6",
]

[[patches.instruction]]
func = "FUN_02080DE0"
address = 0x02082862
value = 0xF002

[[patches.instruction]]
func = "FUN_02080DE0"
address = 0x02082864
value = 0xFE67

[[patches.hook]]
func = "FUN_02080DE0"
before_address = 0x02082862
text = """
uint savedR3 = ctx.R3;
ctx.R0 = 1u;
Funcs.FUN_020F91C0(ctx);
ctx.R3 = savedR3;
"""

[[patches.hook]]
func = "EXT_FUN_01F20002"
before_address = 0x01F20160
text = """
// 斜向移动时若 Y 轴有进展而 X 轴被挡，原补丁会保留旧状态 1（先垂直后水平）。
// 这样下一帧最后一次水平请求仍会被墙挡住，相机和行走动画不会推进。
// 根据本帧实际位移把状态改回 0（先水平后垂直），让成功的垂直请求收尾。
if (Memory.Peek<uint>(ctx.R5 + 0x7Cu) != Memory.Peek<uint>(0x01F201C8u) &&
    Memory.Peek<uint>(ctx.R5 + 0x74u) == Memory.Peek<uint>(0x01F201C4u))
{
    Memory.Write32(0x01F201C0u, 0u);
}
return;
"""

[[patches.hook]]
func = "FUN_020C2718"
before_address = 0x020C2780
text = """
if ((ctx.R3 & ~1u) == 0x020C2AF6u) goto L_020C2AF6;
"""

[[patches.hook]]
func = "FUN_02032B14"
before_address = 0x02032B14
text = """
NTRModern.NativeMovementAnimationHooks.ObserveAnimationModeSet(ctx.R0, ctx.R1);
"""

[[patches.hook]]
func = "FUN_0202CC0C"
before_address = 0x0202CC0C
text = """
NTRModern.NativeMovementAnimationHooks.BeforeAnimationUpdate(ctx.R0);
"""

[[patches.hook]]
func = "FUN_02065CBC"
before_address = 0x02065CC8
text = """
if (NTRModern.NativeEncounterHooks.PrepareRequestedParty is { } prepareParty &&
    Memory.Peek<uint>(ctx.R4 + 0x2Cu) == 0 && Memory.Peek<uint>(ctx.R4 + 0x30u) == 0 &&
    Memory.Peek<uint>(ctx.R4 + 0x58u) != 0 && prepareParty())
{
    ctx.R0 = 1u;
    goto L_02066A94;
}
"""

[[patches.hook]]
func = "FUN_01FFC804"
before_address = 0x01FFC81A
text = """
// 常规调用由 FUN_02080DE0 的返回位置接管。即时存档恢复可能直接进入这段尾部。
if (Recomp.DriverMode && Recomp.DriverDepth == 0)
{
    Recomp.DriverNextPc = ctx.R3;
    ctx.WriteCPSR((ctx.CPSR & ~0x20u) | ((ctx.R3 & 1u) << 5), 0xFF);
}
return;
"""

[[patches.hook]]
func = "FUN_02080DE0"
before_address = 0x02081352
text = """
if ((ctx.R3 & ~1u) == 0x02081372u)
{
    ctx.R14 = 0x02081377u;
    Funcs.FUN_0207929C(ctx);
    goto L_02081376;
}
"""
"@

        # 合并版（1.5.4 Plan A）专用补丁只在符号表里确实存在这些符号时启用。
        # 基础底包 ROM 没有重定位后的 0x01F2xxxx 段，启用会让 NDSRecomp 以
        # “The config names functions that do not exist” 直接失败。
        $arm9Symbols = Join-Path $buildDir 'mm3_arm9_with_ov.xmap'
        $hasMergedSymbols = Select-String -Path $arm9Symbols -Pattern 'EXT_FUN_01F20002|EXT_FUN_01F20338' -Quiet
        if (-not $hasMergedSymbols) {
            Write-Host "  (基础底包 ROM:跳过仅合并版可用的 EXT_FUN_01F2xxxx / FUN_01FFC804 / 八方向 补丁)"
            $arm9Toml = $arm9Toml -replace '(?m)^noreturn_funcs = \["EXT_FUN_01F20338"\]\r?$', 'noreturn_funcs = []'
            $arm9Toml = $arm9Toml -replace '(?s)\[\[patches\.hook\]\]\r?\nfunc = "EXT_FUN_01F20002"\r?\nbefore_address = 0x01F20160\r?\ntext = """\r?\n.*?\r?\n"""\r?\n\r?\n', ''
            $arm9Toml = $arm9Toml -replace '(?s)\[\[patches\.hook\]\]\r?\nfunc = "FUN_01FFC804"\r?\nbefore_address = 0x01FFC81A\r?\ntext = """\r?\n.*?\r?\n"""\r?\n\r?\n', ''
            # 八方向补丁依赖 1.5.4 合并版新增的 FUN_020F91C0;基础底包没有该符号,必须整组去掉。
            $arm9Toml = $arm9Toml -replace '(?s)\[\[patches\.instruction\]\]\r?\nfunc = "FUN_02080DE0"\r?\naddress = 0x02082862\r?\nvalue = 0xF002\r?\n\r?\n\[\[patches\.instruction\]\]\r?\nfunc = "FUN_02080DE0"\r?\naddress = 0x02082864\r?\nvalue = 0xFE67\r?\n\r?\n\[\[patches\.hook\]\]\r?\nfunc = "FUN_02080DE0"\r?\nbefore_address = 0x02082862\r?\ntext = """\r?\n.*?\r?\n"""\r?\n\r?\n', ''
            $arm9Toml = $arm9Toml -replace '(?s)\[\[patches\.hook\]\]\r?\nfunc = "FUN_02080DE0"\r?\nbefore_address = 0x02081352\r?\ntext = """\r?\n.*?\r?\n"""\r?\n\r?\n', ''
        }

        $arm7Toml = @"
[input]
rom_file_path = "$($RomPath -replace '\\', '/')"
symbols_file_path = "mm3_arm7.xmap"
processor = "ARM7"
output_func_path = "recompiled/ARM7"
returns_twice_funcs = ["FUN_037FCC18"]

[patches]
stubs = []
ignored = [
  "FUN_027E6070",
  "FUN_027E610C",
  "FUN_027EE338",
  "FUN_027EFC94",
  "FUN_027F49C4",
  "FUN_027F4D86",
  "FUN_037F8D24",
  "FUN_037FB004",
]
"@
        Set-Content -Path (Join-Path $buildDir 'arm9.toml') -Value $arm9Toml -Encoding UTF8
        Set-Content -Path (Join-Path $buildDir 'arm7.toml') -Value $arm7Toml -Encoding UTF8

        Push-Location $buildDir
        try {
            & $dotnet exec $recompDll arm9.toml
            if ($LASTEXITCODE -ne 0) { throw "NDSRecomp ARM9 failed." }
            & $dotnet exec $recompDll arm7.toml
            if ($LASTEXITCODE -ne 0) { throw "NDSRecomp ARM7 failed." }
        } finally {
            Pop-Location
        }
    } else {
        Write-Host "[2/4] Recompiled C# sources already exist in build\recompiled (use -ForceRecomp to regenerate)."
        Write-Host "[3/4] Skipping NDSRecomp."
    }

    # 3.5 ARM9 金手指分支补丁:NDSRecomp 生成器本身不带这些分支,必须由补丁在生成后注入。
    #     补丁对应 src/host/Cheats.cs 里「ARM9 补丁类」位掩码(读取 WanHooks.ActiveCheatFlags)。
    #     没有这一步,UI 里勾选金手指只对 RAM 类生效,ARM9 补丁类(按住 B 必遇敌等)全部无效。
    $cheatPatch = Join-Path $PSScriptRoot 'tools\CheatPatches\arm9_cheats.patch'
    $cheatMarker = Join-Path $recompOut 'ARM9\funcs_101.cs'
    if ((Test-Path $cheatPatch) -and (Test-Path $cheatMarker)) {
        if (Select-String -Path $cheatMarker -Pattern 'ActiveCheatFlags' -SimpleMatch -Quiet) {
            Write-Host "[3/4] ARM9 cheat patch already applied."
        } else {
            Write-Host "[3/4] Applying ARM9 cheat patch -> $cheatPatch"
            $gitCmd = Get-Command git -ErrorAction SilentlyContinue
            if (-not $gitCmd) {
                throw "git was not found on PATH, but it is required to apply the ARM9 cheat patch ($cheatPatch)."
            }
            # 注意:git apply 在仓库子目录里会按仓库根解析补丁路径,跳过当前目录之外的目标,
            # 所以必须回到仓库根并用 --directory 指向 build/recompiled(否则会静默 Skipped)。
            $recompRel = $recompOut.Substring($PSScriptRoot.Length).TrimStart('\', '/').Replace('\', '/')
            # 补丁文件在 Windows 检出时可能被 core.autocrlf 转成 CRLF,而生成的 C# 是 LF;
            # git apply 对 CRLF 补丁 + LF 文件会直接失败,这里统一生成一份 LF 临时补丁再应用。
            $cheatPatchLf = Join-Path $buildDir 'arm9_cheats_lf.patch'
            $utf8NoBom = New-Object System.Text.UTF8Encoding -ArgumentList $false
            $patchText = [System.IO.File]::ReadAllText($cheatPatch).Replace("`r`n", "`n")
            [System.IO.File]::WriteAllText($cheatPatchLf, $patchText, $utf8NoBom)
            Push-Location $PSScriptRoot
            try {
                & git -c core.autocrlf=false apply -p1 --directory=$recompRel --whitespace=nowarn $cheatPatchLf
                if ($LASTEXITCODE -ne 0) { throw "Applying ARM9 cheat patch failed: $cheatPatch" }
            } finally {
                Pop-Location
                Remove-Item -LiteralPath $cheatPatchLf -Force -ErrorAction SilentlyContinue
            }
            if (-not (Select-String -Path $cheatMarker -Pattern 'ActiveCheatFlags' -SimpleMatch -Quiet)) {
                throw "ARM9 cheat patch was applied but no ActiveCheatFlags branch was found in $cheatMarker."
            }
            Write-Host "[3/4] ARM9 cheat patch applied (57 ActiveCheatFlags branches)."
        }
    } else {
        Write-Warning "ARM9 cheat patch or generated marker not found; ARM9 cheat flags will be ineffective."
    }

    # 4. Build standalone SDL3 + RmlUi native UI module (if cmake available) and host executable -> dist\mm3.exe
    Write-Host "[4/4] Building Release host -> dist\mm3.exe..."
    $uiDir = Join-Path $PSScriptRoot 'src\ui'
    $uiBuild = Join-Path $uiDir 'build'
    $uiDll = Join-Path $uiBuild 'out\mm3_ui.dll'
    $uiSourceFiles = @()
    foreach ($d in @('src', 'cmake', 'res')) {
        $p = Join-Path $uiDir $d
        if (Test-Path $p) {
            $uiSourceFiles += @(Get-ChildItem $p -Recurse -File -ErrorAction SilentlyContinue)
        }
    }
    $uiCmake = Join-Path $uiDir 'CMakeLists.txt'
    if (Test-Path $uiCmake) { $uiSourceFiles += @(Get-Item $uiCmake) }
    $uiNewest = if ($uiSourceFiles.Count -gt 0) {
        ($uiSourceFiles | Measure-Object -Property LastWriteTime -Maximum).Maximum
    } else { [datetime]::MinValue }
    # 原生 UI 必须先于宿主打包：源文件比 DLL 新时也要重建，避免新宿主调用旧 mm3_ui.dll 缺少的导出函数
    # （例如自定义金手指的 mm3_ui_set_custom_cheats_text）。
    $needUiBuild = (-not (Test-Path $uiDll)) -or ($uiNewest -gt (Get-Item $uiDll).LastWriteTime)
    if ($needUiBuild) {
        $cmakeCmd = Get-Command cmake -ErrorAction SilentlyContinue
        if (-not $cmakeCmd) {
            $vsCmake = Get-ChildItem 'C:\Program Files\Microsoft Visual Studio' -Recurse -File -Filter 'cmake.exe' -ErrorAction SilentlyContinue |
                Where-Object { $_.FullName -match 'CMake\\bin\\cmake.exe$' } | Select-Object -First 1
            if ($vsCmake) { $cmakeCmd = $vsCmake.FullName }
        }
        if ($cmakeCmd) {
            $oldCC = $env:CC; $oldCXX = $env:CXX
            $env:CC = $null; $env:CXX = $null
            try {
                Write-Host "       Rebuilding native UI (mm3_ui.dll is missing or older than src/ui)..."
                & cmake -S $uiDir -B $uiBuild -DCMAKE_BUILD_TYPE=Release
                if ($LASTEXITCODE -ne 0) { throw "UI CMake configure failed." }
                & cmake --build $uiBuild --config Release -j 8
                if ($LASTEXITCODE -ne 0) { throw "UI build failed." }
            } finally {
                $env:CC = $oldCC; $env:CXX = $oldCXX
            }
        } else {
            Write-Warning "mm3_ui.dll is missing or older than src/ui, but cmake was not found; native UI may be stale."
        }
    }

    $hostProj = Join-Path $PSScriptRoot 'src\host\mm3.csproj'
    $distDir = Join-Path $PSScriptRoot 'dist'
    $distData = Join-Path $distDir 'data'
    New-Item -ItemType Directory -Force -Path $distDir, $distData | Out-Null
    # ReadyToRun(crossgen2) 偶发退出码 5 / NETSDK1096：先清理 R2R 中间产物重试，多次失败后自动回退为不启用 ReadyToRun。
    $publishOk = $false
    for ($attempt = 1; $attempt -le 3 -and -not $publishOk; $attempt++) {
        if ($attempt -gt 1) {
            Write-Warning "Host publish（ReadyToRun/crossgen2）失败，清理 R2R 缓存后重试 $attempt/3..."
            $r2rDir = Join-Path $PSScriptRoot 'src\host\obj\Release\net10.0\win-x64\R2R'
            if (Test-Path $r2rDir) {
                Get-ChildItem $r2rDir -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
            }
        }
        & $dotnet publish $hostProj -c Release -r win-x64 --no-self-contained -o $distDir
        $publishOk = ($LASTEXITCODE -eq 0)
    }
    if (-not $publishOk) {
        Write-Warning "Host publish 多次在 ReadyToRun 阶段失败，回退为 PublishReadyToRun=false 再发布（功能不变，仅启动优化关闭）。"
        & $dotnet publish $hostProj -c Release -r win-x64 --no-self-contained -o $distDir -p:PublishReadyToRun=false
        if ($LASTEXITCODE -ne 0) { throw "Host publish failed (ReadyToRun retries and PublishReadyToRun=false fallback both failed)." }
    }
    Copy-Item $RomPath (Join-Path $distData 'mm3.nds') -Force

    # 5. 原生 UI / SDL3 / MinGW 运行时:MSVC 产物在 src/ui/build/out(名为 mm3_ui.dll),
    #    MinGW 便携产物在 src/ui/build-mingw/out(带 lib 前缀),这里统一成 dist 下可直接加载的文件名。
    foreach ($ui in @(
        (Join-Path $PSScriptRoot 'src\ui\build\out\mm3_ui.dll'),
        (Join-Path $PSScriptRoot 'src\ui\build-mingw\out\libmm3_ui.dll'))) {
        if (Test-Path $ui) {
            Copy-Item $ui (Join-Path $distDir 'mm3_ui.dll') -Force
            break
        }
    }
    foreach ($sdl in @(
        (Join-Path $PSScriptRoot 'src\ui\build\_deps\sdl3-build\SDL3.dll'),
        (Join-Path $PSScriptRoot 'src\ui\build-mingw\_deps\sdl3-build\SDL3.dll'))) {
        if (Test-Path $sdl) {
            Copy-Item $sdl (Join-Path $distDir 'SDL3.dll') -Force
            break
        }
    }
    $gcc = Get-Command gcc -ErrorAction SilentlyContinue
    if ($gcc) {
        $gccDir = Split-Path $gcc.Source -Parent
        foreach ($dll in 'libgcc_s_seh-1.dll', 'libstdc++-6.dll', 'libwinpthread-1.dll') {
            $runtimeDll = Join-Path $gccDir $dll
            if (Test-Path $runtimeDll) {
                Copy-Item $runtimeDll (Join-Path $distDir $dll) -Force
            }
        }
    }

    Write-Host ""
    Write-Host "Build succeeded: $(Join-Path $distDir 'mm3.exe')"
    if ($Run) {
        & (Join-Path $distDir 'mm3.exe')
    }
} finally {
    Pop-Location
}
