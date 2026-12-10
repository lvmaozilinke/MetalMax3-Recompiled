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
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnet) {
        throw ".NET 10 SDK was not found on PATH. Install .NET 10 SDK first."
    }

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
        & dotnet run --project (Join-Path $PSScriptRoot 'tools\RomPrep\RomPrep.csproj') -c Release -- "$RomPath" "$romForRecomp"
        if ($LASTEXITCODE -ne 0) { throw "RomPrep failed." }

        Write-Host "[3/4] Running NDSRecomp for ARM9 & ARM7..."
        & dotnet build (Join-Path $PSScriptRoot 'tools\NDSRecomp\NDSRecomp.csproj') -c Release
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
text = "return;"

[[patches.hook]]
func = "FUN_020C2718"
before_address = 0x020C2780
text = """
if ((ctx.R3 & ~1u) == 0x020C2AF6u) goto L_020C2AF6;
"""

[[patches.hook]]
func = "FUN_01FFC804"
before_address = 0x01FFC81A
text = "return;"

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
            & dotnet exec $recompDll arm9.toml
            if ($LASTEXITCODE -ne 0) { throw "NDSRecomp ARM9 failed." }
            & dotnet exec $recompDll arm7.toml
            if ($LASTEXITCODE -ne 0) { throw "NDSRecomp ARM7 failed." }
        } finally {
            Pop-Location
        }
    } else {
        Write-Host "[2/4] Recompiled C# sources already exist in build\recompiled (use -ForceRecomp to regenerate)."
        Write-Host "[3/4] Skipping NDSRecomp."
    }

    # 4. Build standalone SDL3 + RmlUi native UI module (if cmake available) and host executable -> dist\mm3.exe
    Write-Host "[4/4] Building Release host -> dist\mm3.exe..."
    $uiDir = Join-Path $PSScriptRoot 'src\ui'
    $uiBuild = Join-Path $uiDir 'build'
    $uiDll = Join-Path $uiBuild 'out\mm3_ui.dll'
    if (-not (Test-Path $uiDll)) {
        $cmakeCmd = Get-Command cmake -ErrorAction SilentlyContinue
        if ($cmakeCmd) {
            $oldCC = $env:CC; $oldCXX = $env:CXX
            $env:CC = $null; $env:CXX = $null
            try {
                & cmake -S $uiDir -B $uiBuild -DCMAKE_BUILD_TYPE=Release
                if ($LASTEXITCODE -ne 0) { throw "UI CMake configure failed." }
                & cmake --build $uiBuild --config Release -j 8
                if ($LASTEXITCODE -ne 0) { throw "UI build failed." }
            } finally {
                $env:CC = $oldCC; $env:CXX = $oldCXX
            }
        }
    }

    $hostProj = Join-Path $PSScriptRoot 'src\host\mm3.csproj'
    $distDir = Join-Path $PSScriptRoot 'dist'
    $distData = Join-Path $distDir 'data'
    New-Item -ItemType Directory -Force -Path $distDir, $distData | Out-Null
    & dotnet publish $hostProj -c Release -r win-x64 --no-self-contained -o $distDir
    if ($LASTEXITCODE -ne 0) { throw "Host publish (ReadyToRun) failed." }
    Copy-Item $RomPath (Join-Path $distData 'mm3.nds') -Force

    Write-Host ""
    Write-Host "Build succeeded: $(Join-Path $distDir 'mm3.exe')"
    if ($Run) {
        & (Join-Path $distDir 'mm3.exe')
    }
} finally {
    Pop-Location
}
