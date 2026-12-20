<#
.SYNOPSIS
    Builds Android libdswan.so (ds-wan-net C client + WM bridge) for arm64-v8a and x86_64.

.DESCRIPTION
    ds-wan-net is the C networking stack used by the desktop host through dswan.dll
    (flat C ABI, 16 dswan_mm3_* exports). This script cross-compiles the exact same
    sources into libdswan.so with the Android NDK (r27/r28, API 28, clang, no libcurl).

    Sources are vendored under android/dswan/client and android/dswan/wm.
    The only Android-specific code change is the BSD-socket HTTP/1.1 client in
    client/src/dswan_http.c (Android has no curl(1) binary).

    Outputs:
      android/dswan/build/arm64-v8a/libdswan.so   (phones / real devices)
      android/dswan/build/x86_64/libdswan.so      (mm3test emulator)

    Each build is verified with the NDK's llvm-nm: all dswan_mm3_* symbols must be
    exported, and there must be no dependency on popen/system/curl.

.PARAMETER Abi
    ABI(s) to build. Default: both arm64-v8a and x86_64.

.PARAMETER NdkPath
    Explicit Android NDK directory (e.g. ...\Sdk\ndk\28.2.13676358). If omitted the
    script searches ANDROID_NDK_HOME / ANDROID_HOME / ANDROID_SDK_ROOT / the default
    per-user Android SDK location and picks the newest r27/r28 installation.

.PARAMETER ApiLevel
    Android API level passed to clang's target triple. Default 28.

.PARAMETER Configuration
    Release (default, -O2) or Debug (-O0 -g).

.PARAMETER Clean
    Remove the per-ABI output directories before building.

.EXAMPLE
    pwsh -File android\dswan\build-dswan.ps1

.EXAMPLE
    pwsh -File android\dswan\build-dswan.ps1 -Abi arm64-v8a -Clean
#>
[CmdletBinding()]
param(
    [ValidateSet("arm64-v8a", "x86_64")]
    [string[]]$Abi = @("arm64-v8a", "x86_64"),

    [string]$NdkPath = "",

    [ValidateRange(24, 35)]
    [int]$ApiLevel = 28,

    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    [switch]$Clean
)

$ErrorActionPreference = "Stop"
$here = $PSScriptRoot

# ---------------------------------------------------------------- source list
$sources = @(
    "client\src\dswan_http.c",
    "client\src\dswan_signaling.c",
    "client\src\dswan_transport.c",
    "wm\src\wm_bridge.c",
    "wm\src\wm_reliable.c",
    "wm\src\wm_datasharing.c",
    "wm\src\dswan_dll.c"
)
$includeDirs = @("client\include", "wm\include")

foreach ($rel in $sources + $includeDirs) {
    $full = Join-Path $here $rel
    if (-not (Test-Path -LiteralPath $full)) {
        throw "Vendored ds-wan-net source missing: $full"
    }
}

# ---------------------------------------------------------------- NDK lookup
function Test-NdkDir {
    param([string]$Dir)
    if ([string]::IsNullOrWhiteSpace($Dir) -or -not (Test-Path -LiteralPath $Dir)) { return $false }
    $prebuilt = Join-Path $Dir "toolchains\llvm\prebuilt"
    if (-not (Test-Path -LiteralPath $prebuilt)) { return $false }
    $clang = Get-ChildItem -LiteralPath $prebuilt -Directory -ErrorAction SilentlyContinue |
        ForEach-Object { Join-Path $_.FullName "bin\clang.exe" } |
        Where-Object { Test-Path -LiteralPath $_ } |
        Select-Object -First 1
    return [bool]$clang
}

$ndk = $null
if (-not [string]::IsNullOrWhiteSpace($NdkPath)) {
    if (-not (Test-NdkDir $NdkPath)) { throw "Not a usable Android NDK (clang.exe not found): $NdkPath" }
    $ndk = (Resolve-Path -LiteralPath $NdkPath).Path
}
else {
    $roots = @()
    if ($env:ANDROID_NDK_HOME) { $roots += $env:ANDROID_NDK_HOME }
    if ($env:ANDROID_NDK_ROOT) { $roots += $env:ANDROID_NDK_ROOT }
    $sdkCandidates = @()
    if ($env:ANDROID_HOME) { $sdkCandidates += $env:ANDROID_HOME }
    if ($env:ANDROID_SDK_ROOT) { $sdkCandidates += $env:ANDROID_SDK_ROOT }
    if ($env:LOCALAPPDATA) { $sdkCandidates += (Join-Path $env:LOCALAPPDATA "Android\Sdk") }
    foreach ($sdk in $sdkCandidates) {
        $ndkRoot = Join-Path $sdk "ndk"
        if (Test-Path -LiteralPath $ndkRoot) {
            $roots += (Get-ChildItem -LiteralPath $ndkRoot -Directory -ErrorAction SilentlyContinue |
                Sort-Object { try { [version]($_.Name -replace "[^0-9.]", "") } catch { [version]"0.0" } } -Descending |
                Where-Object { $_.Name -match "^(27|28)\." } |
                ForEach-Object { $_.FullName })
        }
    }
    $roots += ($roots | Where-Object { $_ -match "ndk" -and (Test-Path -LiteralPath $_) })
    foreach ($cand in ($roots | Select-Object -Unique)) {
        if (Test-NdkDir $cand) { $ndk = (Resolve-Path -LiteralPath $cand).Path; break }
    }
    if (-not $ndk) {
        $fallbackRoot = Join-Path $env:LOCALAPPDATA "Android\Sdk\ndk"
        if (Test-Path -LiteralPath $fallbackRoot) {
            $ndk = Get-ChildItem -LiteralPath $fallbackRoot -Directory |
                Sort-Object { try { [version]($_.Name -replace "[^0-9.]", "") } catch { [version]"0.0" } } -Descending |
                Where-Object { Test-NdkDir $_.FullName } |
                Select-Object -First 1 -ExpandProperty FullName
        }
    }
}
if (-not $ndk) {
    throw "Android NDK r27/r28 not found. Pass -NdkPath 'C:\Users\<you>\AppData\Local\Android\Sdk\ndk\28.2.13676358' or set ANDROID_NDK_HOME."
}

$prebuiltRoot = Join-Path $ndk "toolchains\llvm\prebuilt"
$prebuilt = Get-ChildItem -LiteralPath $prebuiltRoot -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName "bin\clang.exe") } |
    Select-Object -First 1 -ExpandProperty FullName
if (-not $prebuilt) { throw "clang.exe not found under $prebuiltRoot" }
$clang = Join-Path $prebuilt "bin\clang.exe"
$llvmNm = Join-Path $prebuilt "bin\llvm-nm.exe"
$llvmReadelf = Join-Path $prebuilt "bin\llvm-readelf.exe"

# ---------------------------------------------------------------- constants
$expectedExports = @(
    "dswan_mm3_create",
    "dswan_mm3_destroy",
    "dswan_mm3_get_mac",
    "dswan_mm3_host_start",
    "dswan_mm3_guest_join",
    "dswan_mm3_on_arm9_fifo",
    "dswan_mm3_update",
    "dswan_mm3_get_code",
    "dswan_mm3_get_state",
    "dswan_mm3_get_peer_link",
    "dswan_mm3_get_peer_rtt",
    "dswan_mm3_link_name",
    "dswan_mm3_set_chat_cb",
    "dswan_mm3_set_event_cb",
    "dswan_mm3_send_chat",
    "dswan_mm3_last_error",
    "dswan_mm3_set_http_hook"
)
$targetByAbi = @{
    "arm64-v8a" = "aarch64-linux-android$ApiLevel"
    "x86_64"    = "x86_64-linux-android$ApiLevel"
}

$buildRoot = Join-Path $here "build"
$ndkVersion = Split-Path -Leaf $ndk

# Windows PowerShell 5.1 turns native stderr into a terminating error when
# $ErrorActionPreference is Stop, even with 2>&1. Run native tools with a local
# Continue preference and capture both streams as plain strings.
function Invoke-NativeTool {
    param([string]$Exe, [string[]]$Arguments)
    $oldEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $raw = & $Exe @Arguments 2>&1
        $rc = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $oldEap
    }
    $lines = @($raw | ForEach-Object { "$_" })
    return @{ Output = $lines; ExitCode = $rc }
}

Write-Host "=== libdswan.so build ==="
Write-Host "  NDK          : $ndk"
Write-Host "  clang        : $clang"
Write-Host "  Configuration: $Configuration (API $ApiLevel)"
Write-Host "  Output root  : $buildRoot"

$failed = @()
foreach ($a in $Abi) {
    $outDir = Join-Path $buildRoot $a
    if ($Clean -and (Test-Path -LiteralPath $outDir)) {
        # Only ever delete <android/dswan>/build/<abi>; verify the resolved path first.
        $resolvedOut = (Resolve-Path -LiteralPath $outDir).Path
        $resolvedBuild = (Resolve-Path -LiteralPath $buildRoot).Path
        if (-not $resolvedOut.StartsWith($resolvedBuild + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing to clean unexpected path: $resolvedOut"
        }
        Remove-Item -LiteralPath $resolvedOut -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
    $outSo = Join-Path $outDir "libdswan.so"
    if (Test-Path -LiteralPath $outSo) { Remove-Item -LiteralPath $outSo -Force }

    $target = $targetByAbi[$a]
    $clangArgs = @(
        "--target=$target"
        "-std=c11"
        "-fPIC"
        "-shared"
        "-pthread"
        "-fvisibility=hidden"
        "-Wall"
        "-Wextra"
        "-Wno-unused-parameter"
        "-Wl,-z,max-page-size=16384"
        "-Wl,-soname,libdswan.so"
    )
    if ($Configuration -eq "Release") {
        $clangArgs += @("-O2", "-DNDEBUG")
    } else {
        $clangArgs += @("-O0", "-g", "-DDEBUG")
    }
    foreach ($inc in $includeDirs) {
        $clangArgs += "-I$(Join-Path $here $inc)"
    }
    $clangArgs += ($sources | ForEach-Object { Join-Path $here $_ })
    $clangArgs += @("-llog", "-o", $outSo)

    Write-Host ""
    Write-Host "[$a] compiling ($target) ..."
    $compile = Invoke-NativeTool -Exe $clang -Arguments $clangArgs
    $compileRc = $compile.ExitCode
    if ($compile.Output.Count -gt 0) {
        $compile.Output | ForEach-Object { Write-Host "    $_" }
    }
    if ($compileRc -ne 0 -or -not (Test-Path -LiteralPath $outSo)) {
        Write-Host "[$a] FAILED (clang exit=$compileRc)" -ForegroundColor Red
        $failed += $a
        continue
    }

    # ------------------------------------------------------------ verify exports
    $nmResult = Invoke-NativeTool -Exe $llvmNm -Arguments @("-D", "--defined-only", $outSo)
    $nmOut = $nmResult.Output
    if ($nmResult.ExitCode -ne 0) {
        Write-Host "[$a] FAILED: llvm-nm exited $($nmResult.ExitCode)" -ForegroundColor Red
        $failed += $a
        continue
    }
    $exported = @()
    foreach ($line in $nmOut) {
        if ($line -match "\s([TtDdRrBbWw])\s+(dswan_mm3_[A-Za-z0-9_]+)$") {
            $exported += $Matches[2]
        }
    }
    $exported = $exported | Sort-Object -Unique
    $missing = $expectedExports | Where-Object { $_ -notin $exported }
    $extra = $exported | Where-Object { $_ -notin $expectedExports }

    # Undefined symbols must not include popen/system/curl/pthread_create from libcurl etc.
    $undefResult = Invoke-NativeTool -Exe $llvmNm -Arguments @("-D", "-u", $outSo)
    $undefOut = $undefResult.Output
    $undef = @()
    foreach ($line in $undefOut) {
        if ($line -match "^\s+U\s+(.+)$") { $undef += $Matches[1].Trim() }
    }
    $forbidden = $undef | Where-Object { $_ -match "^(popen|system|execv|execl|fork|curl_|curl_easy_)" }

    $size = (Get-Item -LiteralPath $outSo).Length
    $sha = (Get-FileHash -LiteralPath $outSo -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "[$a] OK  -> $outSo"
    Write-Host ("      size={0} bytes  sha256={1}" -f $size, $sha)
    Write-Host ("      exports: {0} dswan_mm3_* (expected {1}), missing=[{2}], extra=[{3}]" -f `
            $exported.Count, $expectedExports.Count, ($missing -join ","), ($extra -join ","))

    $infoLines = @(
        "abi=$a"
        "target=$target"
        "ndk=$ndkVersion"
        "ndk_path=$ndk"
        "configuration=$Configuration"
        "size=$size"
        "sha256=$sha"
        "exports=$($exported -join ',')"
        "undefined=$($undef -join ',')"
    )
    Set-Content -LiteralPath (Join-Path $outDir "build-info.txt") -Value $infoLines -Encoding ASCII

    if ($missing.Count -gt 0) {
        Write-Host ("[{0}] FAILED: missing exports: {1}" -f $a, ($missing -join ", ")) -ForegroundColor Red
        $failed += $a
        continue
    }
    if ($forbidden.Count -gt 0) {
        Write-Host ("[{0}] FAILED: forbidden undefined symbols: {1}" -f $a, ($forbidden -join ", ")) -ForegroundColor Red
        $failed += $a
        continue
    }
    # Every expected dswan_mm3_* must be a defined text symbol, and nothing else from
    # the library should leak (visible only because -fvisibility=hidden).
    if ($extra.Count -gt 0) {
        Write-Host ("[{0}] NOTE: extra exported symbols: {1}" -f $a, ($extra -join ", ")) -ForegroundColor Yellow
    }
    # Record exported symbol table next to the artifact for review / packaging checks.
    $nmOut | Where-Object { $_ -match "dswan_mm3_| U " } |
        Set-Content -LiteralPath (Join-Path $outDir "symbols.txt") -Encoding ASCII
}

if ($failed.Count -gt 0) {
    throw "libdswan.so build failed for: $($failed -join ', ')"
}
Write-Host ""
Write-Host "All requested ABIs built successfully: $($Abi -join ', ')"
