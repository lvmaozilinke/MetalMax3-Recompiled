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
    # 旧版补丁已有 ActiveCheatFlags，但可能缺少战斗副职业的调用点。
    function Test-BattleSubjobHooks {
        $source = Join-Path $recompOut 'ARM9\funcs_76.cs'
        if (-not (Test-Path -LiteralPath $source)) { return $false }
        $code = [IO.File]::ReadAllText($source)
        foreach ($hook in 'SwitchPage', 'BuildList', 'Maximum', 'Selected') {
            if (-not $code.Contains("SoldierTrialHooks.${hook}?.Invoke(")) { return $false }
        }
        return $true
    }
    if (-not $ForceRecomp -and (Test-Path $arm9Sentinel) -and -not (Test-BattleSubjobHooks)) {
        Write-Host "[2/4] Missing battle subjob hooks. Regenerating ARM9 and ARM7."
        $ForceRecomp = $true
    }
    if ($ForceRecomp -or -not (Test-Path $arm9Sentinel) -or -not (Test-Path $arm7Sentinel)) {
        Write-Host "[2/4] Preparing ROM overlays (BLZ decompression)..."
        & $dotnet run --project (Join-Path $PSScriptRoot 'tools\RomPrep\RomPrep.csproj') -c Release -- "$RomPath" "$romForRecomp"
        if ($LASTEXITCODE -ne 0) { throw "RomPrep failed." }

        Write-Host "[3/4] Running NDSRecomp for ARM9 & ARM7..."
        & $dotnet build (Join-Path $PSScriptRoot 'tools\NDSRecomp\NDSRecomp.csproj') -c Release
        if ($LASTEXITCODE -ne 0) { throw "Building NDSRecomp failed." }
        $recompDll = Join-Path $PSScriptRoot 'tools\NDSRecomp\bin\Release\net10.0\NDSRecomp.dll'

        # 合并符号表可能来自旧工作区。小游戏模块的边界始终取仓库版本，保留合并版独有段。
        $baseMap = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'recomp\mm3_arm9_with_ov.xmap'))
        $mergedPath = Join-Path $buildDir 'mm3_merged.xmap'
        $symbols = $baseMap
        if (Test-Path $mergedPath) {
            $merged = [IO.File]::ReadAllText($mergedPath)
            $start = $merged.IndexOf('# .ov1')
            $end = $merged.LastIndexOf('(ov3.o)') + '(ov3.o)'.Length
            if ($start -lt 0 -or $end -le $start) { throw 'Unknown merged overlay symbol layout.' }
            $symbols = $merged.Substring(0,$start) + $baseMap.Substring($baseMap.IndexOf('# .ov1')).TrimEnd() + $merged.Substring($end)
        }
        [IO.File]::WriteAllText((Join-Path $buildDir 'mm3_arm9_with_ov.xmap'), $symbols, [Text.UTF8Encoding]::new($false))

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

    if (-not (Test-BattleSubjobHooks)) {
        throw "Missing SoldierTrialHooks in ARM9/funcs_76.cs. Check tools/CheatPatches/arm9_cheats.patch before publishing."
    }

    # 4. 与一键发布共用工具链和产物检查，避免回落到默认的 NMake 生成器。
    Write-Host "[4/4] Building Release host -> dist\mm3.exe..."
    . (Join-Path $PSScriptRoot 'tools\NativeUiBuild.ps1')
    if (Test-UiBuildRequired $PSScriptRoot) {
        Invoke-UiBuild $PSScriptRoot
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
        & $dotnet publish $hostProj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o $distDir
        $publishOk = ($LASTEXITCODE -eq 0)
    }
    if (-not $publishOk) {
        Write-Warning "Host publish 多次在 ReadyToRun 阶段失败，回退为 PublishReadyToRun=false 再发布（功能不变，仅启动优化关闭）。"
        & $dotnet publish $hostProj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o $distDir -p:PublishReadyToRun=false
        if ($LASTEXITCODE -ne 0) { throw "Host publish failed (ReadyToRun retries and PublishReadyToRun=false fallback both failed)." }
    }
    Copy-Item $RomPath (Join-Path $distData 'mm3.nds') -Force

    # 4.5 外置图片素材包（仅在本地源码目录存在对应图片时复制到 dist\data\resources\，仓库本身不提交图片）
    $assetMaps = @(
        @{ Src = (Join-Path $PSScriptRoot 'src\resources\ui\images\icons\shared'); Dst = (Join-Path $distData 'resources\static\icons') },
        @{ Src = (Join-Path $PSScriptRoot 'src\resources\ui\images');       Dst = (Join-Path $distData 'resources\images') },
        @{ Src = (Join-Path $PSScriptRoot 'src\resources\ui\images\prompts');      Dst = (Join-Path $distData 'resources\prompts') }
    )
    foreach ($m in $assetMaps) {
        if (Test-Path $m.Src) {
            $pngs = @(Get-ChildItem -Path $m.Src -Filter '*.png' -File -ErrorAction SilentlyContinue)
            if ($pngs.Count -gt 0) {
                New-Item -ItemType Directory -Force -Path $m.Dst | Out-Null
                foreach ($p in $pngs) {
                    Copy-Item -LiteralPath $p.FullName -Destination (Join-Path $m.Dst $p.Name) -Force
                }
                Write-Host "  [Assets] 已复制 $($pngs.Count) 个图片到 $($m.Dst)"
            }
        }
    }
    $sellCursorSrc = Join-Path $PSScriptRoot 'src\resources\ui\images\cursors\sell_cursor.png'
    if (Test-Path $sellCursorSrc) {
        $dstIcons = Join-Path $distData 'resources\static\icons'
        New-Item -ItemType Directory -Force -Path $dstIcons | Out-Null
        Copy-Item -LiteralPath $sellCursorSrc -Destination (Join-Path $dstIcons 'sell_cursor.png') -Force
    }

    # 5. 原生 UI / SDL3 / MinGW 运行时统一放到 dist\lib\，保持 dist 根目录只有 mm3.exe 和文件夹。
    $distLib = Join-Path $distDir 'lib'
    $distLog = Join-Path $distDir 'log'
    New-Item -ItemType Directory -Force -Path $distLib, $distLog | Out-Null
    foreach ($ui in @(
        (Join-Path $PSScriptRoot 'src\ui\build\out\mm3_ui.dll'),
        (Join-Path $PSScriptRoot 'src\ui\build-mingw\out\libmm3_ui.dll'))) {
        if (Test-Path $ui) {
            Copy-Item $ui (Join-Path $distLib 'mm3_ui.dll') -Force
            break
        }
    }
    foreach ($sdl in @(
        (Join-Path $PSScriptRoot 'src\ui\build\_deps\sdl3-build\SDL3.dll'),
        (Join-Path $PSScriptRoot 'src\ui\build-mingw\_deps\sdl3-build\SDL3.dll'))) {
        if (Test-Path $sdl) {
            Copy-Item $sdl (Join-Path $distLib 'SDL3.dll') -Force
            break
        }
    }
    $gcc = Get-Command gcc -ErrorAction SilentlyContinue
    if (-not $gcc -and (Test-Path 'D:\tools\mingw64\bin\gcc.exe')) {
        $gcc = Get-Command 'D:\tools\mingw64\bin\gcc.exe'
    }
    if ($gcc) {
        $gccDir = Split-Path $gcc.Source -Parent
        foreach ($dll in 'libgcc_s_seh-1.dll', 'libstdc++-6.dll', 'libwinpthread-1.dll') {
            $runtimeDll = Join-Path $gccDir $dll
            if (Test-Path $runtimeDll) {
                Copy-Item $runtimeDll (Join-Path $distLib $dll) -Force
            }
        }
    }

    # 6. 归类并清理 dist 根目录遗留的散落文件（旧版自包含 DLL / PDB / 日志 / 报告 / 测试脚本）
    Get-ChildItem $distDir -File -ErrorAction SilentlyContinue | Where-Object {
        $_.Name -like 'perf_report*.txt' -or $_.Name -in 'perf_spikes.log', 'perf_diag.log'
    } | ForEach-Object {
        Move-Item -LiteralPath $_.FullName -Destination (Join-Path $distLog $_.Name) -Force
    }
    $rootTheme = Join-Path $distDir 'theme.css'
    $dataTheme = Join-Path $distData 'theme.css'
    if (Test-Path $rootTheme) {
        if (-not (Test-Path $dataTheme)) { Copy-Item $rootTheme $dataTheme -Force }
        Remove-Item $rootTheme -Force -ErrorAction SilentlyContinue
    }
    Get-ChildItem $distDir -File -ErrorAction SilentlyContinue | Where-Object {
        $_.Name -ne 'mm3.exe' -and $_.Extension -notin '.html' -and (
            $_.Extension -in '.dll', '.pdb', '.xml' -or
            $_.Name -like '*.bak-*' -or
            $_.Name -in 'createdump.exe', 'mm3.deps.json', 'mm3.runtimeconfig.json' -or
            $_.Name -like 'test_fast_*.bat'
        )
    } | Remove-Item -Force -ErrorAction SilentlyContinue
    foreach ($sat in 'cs', 'de', 'es', 'fr', 'it', 'ja', 'ko', 'pl', 'pt-BR', 'ru', 'tr', 'zh-Hans', 'zh-Hant', 'runtimes') {
        $satDir = Join-Path $distDir $sat
        if (Test-Path $satDir) { Remove-Item -LiteralPath $satDir -Recurse -Force -ErrorAction SilentlyContinue }
    }

    Write-Host ""
    Write-Host "Build succeeded: $(Join-Path $distDir 'mm3.exe')"
    if ($Run) {
        & (Join-Path $distDir 'mm3.exe')
    }
} finally {
    Pop-Location
}
