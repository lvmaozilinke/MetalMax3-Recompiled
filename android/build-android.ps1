<#
.SYNOPSIS
    Builds the Android (arm64-v8a) APK of Metal Max 3 from your own .nds ROM.

.DESCRIPTION
    Bring-your-own-ROM build chain (docs/ANDROID_PORT_PLAN.md §5.2):
      1. Recompile the game from YOUR ROM into build\recompiled  (reuses build.ps1)
      2. Cross-compile the native UI layer (RmlUi 6.3 + FreeType) with the Android NDK
      3. Build the .NET for Android app and produce a signed APK

    The APK contains only the runtime and UI. It never contains a ROM, BIOS or recompiled game code that
    someone else generated — the recompiled code is derived from your own ROM, on your own machine.

.PARAMETER RomPath
    Path to your Metal Max 3 .nds ROM. Defaults to the first *.nds in .\rom.

.PARAMETER Abi
    Android ABI to build. arm64-v8a (default, every modern phone) or x86_64 (emulator only).

.PARAMETER Configuration
    Debug or Release.

.PARAMETER SkipRecompile
    Reuse an existing build\recompiled tree instead of re-running NDSRecomp.

.PARAMETER SkipNative
    Reuse an existing android\native\build-<abi>\out\libmm3_ui.so.

.PARAMETER Install
    After building, install the APK on the connected device with adb.

.PARAMETER EmbedRom
    LOCAL TEST ONLY. Copies your ROM into the APK so the app needs no manual import.
    The resulting APK contains copyrighted game data: keep it on your own device, never distribute it.
    Nothing is committed (src/android/Assets is gitignored) and the staging copies are deleted afterwards.

.PARAMETER EmbedFirmware
    LOCAL TEST ONLY. Bundles the DS firmware dump so the game runs in Model.DS instead of the synthesised DSLite.

.PARAMETER EmbedSave
    LOCAL TEST ONLY. Bundles an existing .sav so you can continue from your desktop progress.

.PARAMETER EmbedHd
    Bundles the battle HD texture pack (data/texturepack/battle_3d) into the APK and unpacks it to
    filesDir/texturepack/battle_3d on first launch. The package's default is HD enabled; the plain
    (no-HD) package does not contain the pack and keeps HD off by default.

.PARAMETER HdSourcePath
    Source folder of the battle HD texture pack (contains manifest.json + hd/). Defaults to
    ..\MM3-StaticRecomp\dist\data\texturepack\battle_3d.

.PARAMETER OutputName
    File name of the produced APK inside dist\android. Defaults to mm3-android-<abi>-<config>[-hd].apk.

.PARAMETER KeepEmbedded
    Keep src/android/Assets staged after the build (faster repeated local builds; still gitignored).

.EXAMPLE
    .\android\build-android.ps1 -RomPath 'D:\roms\mm3.nds'

.EXAMPLE
    .\android\build-android.ps1 -EmbedRom -EmbedFirmware -EmbedSave -Configuration Release
#>
param(
    [string]$RomPath = "",
    [ValidateSet("arm64-v8a", "x86_64")]
    [string]$Abi = "arm64-v8a",
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",
    [switch]$SkipRecompile,
    [switch]$SkipNative,
    [switch]$Install,
    [switch]$EmbedRom,
    [switch]$EmbedFirmware,
    [switch]$EmbedSave,
    [switch]$EmbedHd,
    [string]$HdSourcePath = "",
    [string]$OutputName = "",
    [string]$FirmwarePath = "",
    [string]$SavePath = "",
    [switch]$KeepEmbedded,
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$assetsDir = Join-Path $repo 'src\android\Assets'
Push-Location $repo
try {
    # ---------------------------------------------------------------- 0. toolchain checks
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw ".NET SDK not found on PATH. Install the .NET 10 SDK."
    }

    $sdks = & dotnet --list-sdks
    if (-not ($sdks -match '^10\.')) {
        throw ".NET 10 SDK is required. Installed:`n$($sdks -join "`n")"
    }

    $workloads = & dotnet workload list 2>&1
    if (-not ($workloads -match 'android')) {
        throw "The .NET 'android' workload is not installed. Run: dotnet workload install android"
    }

    # JAVA_HOME is frequently stale (pointing at a moved Android Studio). Prefer the Microsoft OpenJDK that
    # ships with the .NET Android workload, then fall back to whatever is configured.
    # Force an array: a single match would otherwise be a string and $jdkCandidates[0] would be 'C'.
    $jdkCandidates = @(
        @(
            (Get-ChildItem 'C:\Program Files\Microsoft\jdk-*' -Directory -ErrorAction SilentlyContinue |
                Sort-Object Name -Descending | Select-Object -First 1).FullName
            (Get-ChildItem 'C:\Program Files\Android\jdk\*' -Directory -ErrorAction SilentlyContinue |
                Sort-Object Name -Descending | Select-Object -First 1).FullName
        ) | Where-Object { $_ -and (Test-Path (Join-Path $_ 'bin\java.exe')) }
    )

    if ($jdkCandidates.Count -gt 0) {
        $env:JAVA_HOME = $jdkCandidates[0]
        Write-Host "[0/3] JAVA_HOME -> $env:JAVA_HOME"
    }
    elseif (-not $env:JAVA_HOME -or -not (Test-Path (Join-Path $env:JAVA_HOME 'bin\java.exe'))) {
        throw "No usable JDK found. Install Microsoft OpenJDK 17+ or set JAVA_HOME."
    }

    $sdkRoot = if ($env:ANDROID_HOME) { $env:ANDROID_HOME }
               elseif ($env:ANDROID_SDK_ROOT) { $env:ANDROID_SDK_ROOT }
               elseif (Test-Path "$env:LOCALAPPDATA\Android\Sdk") { "$env:LOCALAPPDATA\Android\Sdk" }
               else { throw "Android SDK not found. Set ANDROID_HOME." }
    Write-Host "      Android SDK -> $sdkRoot"

    $ndk = Get-ChildItem (Join-Path $sdkRoot 'ndk') -Directory -ErrorAction SilentlyContinue |
        Sort-Object { [version]($_.Name -replace '[^0-9.]', '' -replace '\.$','') } -Descending |
        Where-Object { $_.Name -match '^(27|28)\.' } | Select-Object -First 1
    if (-not $ndk) {
        throw "Android NDK r27/r28 not found under $sdkRoot\ndk. Install it with: sdkmanager `"ndk;27.2.12479018`""
    }
    Write-Host "      NDK         -> $($ndk.FullName)"

    $cmake = Join-Path $sdkRoot 'cmake\3.22.1\bin\cmake.exe'
    if (-not (Test-Path $cmake)) {
        $cmakeCmd = Get-Command cmake -ErrorAction SilentlyContinue
        if (-not $cmakeCmd) {
            throw "CMake not found. Install the SDK cmake package: sdkmanager `"cmake;3.22.1`""
        }
        $cmake = $cmakeCmd.Source
    }
    # Ninja is not always on PATH (Visual Studio / SDK shells add it themselves); the SDK cmake package ships one
    # next to cmake.exe, so point the Ninja generator at it explicitly.
    $ninja = Join-Path (Split-Path $cmake) 'ninja.exe'
    if (-not (Test-Path $ninja)) {
        $ninjaCmd = Get-Command ninja -ErrorAction SilentlyContinue
        if (-not $ninjaCmd -or -not (Test-Path $ninjaCmd.Source)) {
            throw "Ninja not found next to CMake ($cmake). Install the SDK cmake package: sdkmanager `"cmake;3.22.1`""
        }
        $ninja = $ninjaCmd.Source
    }

    # ---------------------------------------------------------------- 1. recompile from user ROM
    if (-not $SkipRecompile) {
        Write-Host "[1/3] Recompiling the game from your ROM (build.ps1) ..."
        $romArg = if ([string]::IsNullOrWhiteSpace($RomPath)) { @() } else { @('-RomPath', $RomPath) }
        & (Join-Path $repo 'build.ps1') @romArg
        if ($LASTEXITCODE -ne 0) { throw "build.ps1 failed." }
    }
    elseif (-not (Test-Path (Join-Path $repo 'build\recompiled\ARM9\func_table.cs'))) {
        throw "-SkipRecompile was given but build\recompiled is missing. Run without it first."
    }

    # Verify ARM9 recompiled cache contains all required SoldierTrialHooks calls before packaging.
    $arm9Dir = Join-Path $repo 'build\recompiled\ARM9'
    $requiredArm9Hooks = @(
        @{ File = 'funcs_74.cs'; Pattern = 'SoldierTrialHooks\.HasPassive' },
        @{ File = 'funcs_76.cs'; Pattern = 'SoldierTrialHooks\.HasPassive' },
        @{ File = 'funcs_76.cs'; Pattern = 'SoldierTrialHooks\.SwitchPage' },
        @{ File = 'funcs_76.cs'; Pattern = 'SoldierTrialHooks\.BuildList' },
        @{ File = 'funcs_76.cs'; Pattern = 'SoldierTrialHooks\.Maximum' },
        @{ File = 'funcs_76.cs'; Pattern = 'SoldierTrialHooks\.Selected' }
    )
    foreach ($chk in $requiredArm9Hooks) {
        $fp = Join-Path $arm9Dir $chk.File
        if (-not (Test-Path $fp) -or -not (Select-String -Path $fp -Pattern $chk.Pattern -Quiet)) {
            throw "build\recompiled\ARM9\$($chk.File) is missing $($chk.Pattern)! Re-run without -SkipRecompile to regenerate ARM9."
        }
    }
    if (-not $EmbedHd -and (Test-Path (Join-Path $assetsDir 'texturepack\battle_3d'))) {
        Write-Warning "Leftover HD pack found in '$assetsDir' while -EmbedHd is not set; cleaning it to avoid bloating the APK."
        Remove-Item (Join-Path $assetsDir 'texturepack\battle_3d'), (Join-Path $assetsDir 'texturepack\world_3d') -Recurse -Force -ErrorAction SilentlyContinue
    }

    # ---------------------------------------------------------------- 2. native UI cross-compile
    $nativeDir = Join-Path $repo 'android\native'
    # Native output directories use the historical names build-arm64 / build-x64; mm3.android.csproj references
    # build-x64 for x86_64 (NOT build-x86_64). Keep this mapping in sync with the csproj.
    $nativeAbiDir = if ($Abi -eq 'x86_64') { 'x64' } else { 'arm64' }
    $nativeBuild = Join-Path $nativeDir ("build-" + $nativeAbiDir)
    $nativeSo = Join-Path $nativeBuild 'out\libmm3_ui.so'
    if (-not $SkipNative) {
        Write-Host "[2/3] Cross-compiling native UI (RmlUi + FreeType) for $Abi ..."
        & $cmake -G Ninja -S $nativeDir -B $nativeBuild `
            "-DCMAKE_TOOLCHAIN_FILE=$($ndk.FullName)\build\cmake\android.toolchain.cmake" `
            "-DCMAKE_MAKE_PROGRAM=$ninja" `
            "-DANDROID_ABI=$Abi" `
            "-DANDROID_PLATFORM=android-28" `
            "-DANDROID_STL=c++_static" `
            "-DCMAKE_BUILD_TYPE=Release"
        if ($LASTEXITCODE -ne 0) { throw "CMake configure failed." }

        & $cmake --build $nativeBuild -j 8
        if ($LASTEXITCODE -ne 0) { throw "Native UI build failed." }
    }
    if (-not (Test-Path $nativeSo)) {
        throw "Native library missing: $nativeSo"
    }
    Write-Host "      libmm3_ui.so -> $nativeSo"

    # ---------------------------------------------------------------- 2.1 WAN native library (dswan)
    # libdswan.so is the shared WAN transport (same source / ABI as the desktop dswan.dll). It is referenced by
    # mm3.android.csproj as an AndroidNativeLibrary; every APK intended for WAN must carry the matching ABI.
    $dswanSo = Join-Path $repo ("android\dswan\build\{0}\libdswan.so" -f $Abi)
    if (-not (Test-Path $dswanSo)) {
        throw "libdswan.so for $Abi is missing: $dswanSo. Build it first (see android/dswan/README.md) or pass the right -Abi."
    }
    Write-Host "      libdswan.so -> $dswanSo"

    # ---------------------------------------------------------------- 2.5 optional local-only bundled content
    if ($EmbedRom -or $EmbedFirmware -or $EmbedSave -or $EmbedHd) {
        Write-Host "[2.5/3] Staging bundled content (LOCAL TEST ONLY) ..."

        if (Test-Path $assetsDir) { Remove-Item $assetsDir -Recurse -Force }
        New-Item -ItemType Directory -Force -Path (Join-Path $assetsDir 'rom'), (Join-Path $assetsDir 'saves') | Out-Null

        if ($EmbedRom) {
            $srcRom = if (-not [string]::IsNullOrWhiteSpace($RomPath)) { $RomPath }
                      else { Join-Path $repo 'dist\data\mm3.nds' }
            if (-not (Test-Path $srcRom)) { throw "-EmbedRom: ROM not found at '$srcRom'. Pass -RomPath." }
            Copy-Item $srcRom (Join-Path $assetsDir 'rom\mm3.nds') -Force
            $hash = (Get-FileHash (Join-Path $assetsDir 'rom\mm3.nds') -Algorithm SHA1).Hash
            Write-Host "      ROM      -> $hash"
            if ($hash -ne 'BAC7455BFDB8F350E3F36E6CC7DAAB0E035847E0') {
                Write-Warning "This ROM does not match the build's expected SHA-1; the app will refuse to import it."
            }
        }

        if ($EmbedFirmware) {
            $srcFw = if (-not [string]::IsNullOrWhiteSpace($FirmwarePath)) { $FirmwarePath }
                     else {
                         $candidate = Get-ChildItem (Join-Path $repo 'dist\data\saves') -Filter '*.firmware' -ErrorAction SilentlyContinue |
                             Select-Object -First 1
                         if ($candidate) { $candidate.FullName }
                     }
            if (-not $srcFw -or -not (Test-Path $srcFw)) {
                throw "-EmbedFirmware: no firmware dump found. Pass -FirmwarePath <path to a .firmware>."
            }
            Copy-Item $srcFw (Join-Path $assetsDir 'saves\mm3.DS.firmware') -Force
            Write-Host "      Firmware -> $srcFw"
        }

        if ($EmbedSave) {
            $srcSave = if (-not [string]::IsNullOrWhiteSpace($SavePath)) { $SavePath }
                       else { Join-Path $repo 'dist\data\saves\mm3.sav' }
            if (-not (Test-Path $srcSave)) { throw "-EmbedSave: no save found at '$srcSave'. Pass -SavePath." }
            Copy-Item $srcSave (Join-Path $assetsDir 'saves\mm3.sav') -Force
            Write-Host "      Save     -> $srcSave"
        }

        if ($EmbedHd) {
            $srcHd = if (-not [string]::IsNullOrWhiteSpace($HdSourcePath)) { $HdSourcePath }
                     else { Join-Path (Split-Path -Parent $repo) 'MM3-StaticRecomp\dist\data\texturepack\battle_3d' }
            $srcHdManifest = Join-Path $srcHd 'manifest.json'
            $srcHdFiles = Join-Path $srcHd 'hd'
            if (-not (Test-Path $srcHdManifest) -or -not (Test-Path $srcHdFiles)) {
                throw "-EmbedHd: HD pack not found at '$srcHd' (need manifest.json and hd\). Pass -HdSourcePath."
            }
            $hdDest = Join-Path $assetsDir 'texturepack\battle_3d'
            New-Item -ItemType Directory -Force -Path (Join-Path $hdDest 'hd') | Out-Null
            Copy-Item $srcHdManifest (Join-Path $hdDest 'manifest.json') -Force
            Copy-Item (Join-Path $srcHdFiles '*') (Join-Path $hdDest 'hd') -Force
            $hdCount = (Get-ChildItem (Join-Path $hdDest 'hd') -File | Measure-Object).Count
            Write-Host "      HD pack  -> $srcHd ($hdCount files)"
            if ($hdCount -lt 1) { throw "-EmbedHd: no texture files copied from '$srcHdFiles'." }

            # A2-FIELD 大世界远景高清包与 battle_3d 同级，存在时一并打入 APK 并由宿主解包到 filesDir/texturepack/world_3d。
            $worldSrc = Join-Path (Split-Path -Parent $srcHd) 'world_3d'
            $worldManifest = Join-Path $worldSrc 'manifest.json'
            $worldFiles = Join-Path $worldSrc 'hd'
            if ((Test-Path $worldManifest) -and (Test-Path $worldFiles)) {
                $worldDest = Join-Path $assetsDir 'texturepack\world_3d'
                New-Item -ItemType Directory -Force -Path (Join-Path $worldDest 'hd') | Out-Null
                Copy-Item $worldManifest (Join-Path $worldDest 'manifest.json') -Force
                Copy-Item (Join-Path $worldFiles '*') (Join-Path $worldDest 'hd') -Force
                $worldCount = (Get-ChildItem (Join-Path $worldDest 'hd') -File | Measure-Object).Count
                Write-Host "      World HD -> $worldSrc ($worldCount files)"
            }
            else {
                Write-Warning "world_3d HD pack not found next to '$srcHd'; the APK will only contain battle_3d."
            }
        }

        Write-Warning "This APK embeds copyrighted game data from your own dump. Keep it on your own device; do not distribute it."
    }

    # ---------------------------------------------------------------- 3. APK
    Write-Host "[3/3] Building the Android APK ($Configuration) ..."
    $proj = Join-Path $repo 'src\android\mm3.android.csproj'
    if ($Clean) {
        & dotnet clean $proj -c $Configuration | Out-Null
        Remove-Item (Join-Path $repo "src\android\obj\$Configuration") -Recurse -Force -ErrorAction SilentlyContinue
    }
    $buildStart = Get-Date
    $buildArgs = @('build', $proj, '-c', $Configuration)
    if ($EmbedHd) {
        # 含高清素材包的版本默认开启「战斗高清背景」（AndroidSettings.HdBattleBg 默认值）。
        $buildArgs += '-p:HdPackDefault=true'
    }
    & dotnet @buildArgs
    if ($LASTEXITCODE -ne 0) { throw "Android build failed." }

    # The bin folder is shared by all ABIs: only accept a *Signed.apk produced by THIS build so a stale arm64 APK
    # can never be copied out as the x86_64 artifact when the build was up to date.
    $apk = Get-ChildItem (Join-Path $repo "src\android\bin\$Configuration\net10.0-android") -Filter '*Signed.apk' |
        Where-Object { $_.LastWriteTime -ge $buildStart.AddSeconds(-2) } |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $apk) {
        throw "APK was not refreshed by this build (no *Signed.apk newer than $($buildStart.ToString('HH:mm:ss'))). Re-run with -Clean."
    }

    $outDir = Join-Path $repo 'dist\android'
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
    $targetName = if (-not [string]::IsNullOrWhiteSpace($OutputName)) {
        $OutputName
    } else {
        ("mm3-android-{0}-{1}{2}.apk" -f $Abi, $Configuration.ToLowerInvariant(), $(if ($EmbedHd) { '-hd' } else { '' }))
    }
    $target = Join-Path $outDir $targetName
    Copy-Item $apk.FullName $target -Force

    # Verify final signed APK actually carries SoldierTrialHooks inside lib/<abi>/libassembly-store.so.
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $storeEntryName = "lib/$Abi/libassembly-store.so"
    $zip = [System.IO.Compression.ZipFile]::OpenRead($target)
    try {
        $storeEntry = $zip.GetEntry($storeEntryName)
        if (-not $storeEntry) {
            throw "APK is missing '$storeEntryName'; cannot verify compiled hooks."
        }
        $ms = New-Object System.IO.MemoryStream
        try {
            $stream = $storeEntry.Open()
            try { $stream.CopyTo($ms) } finally { $stream.Dispose() }
            $storeText = [System.Text.Encoding]::Latin1.GetString($ms.ToArray())
            foreach ($sym in @('SoldierTrialHooks', 'SwitchPage', 'BuildList', 'Maximum')) {
                if (-not $storeText.Contains($sym)) {
                    throw "APK '$storeEntryName' is missing symbol '$sym'! Aborting to prevent shipping a stale mm3_recompiled.dll."
                }
            }
        }
        finally { $ms.Dispose() }
    }
    finally { $zip.Dispose() }

    Write-Host ""
    Write-Host "APK: $target ($([math]::Round($apk.Length / 1MB, 1)) MB)"
    Write-Host "Verify: $storeEntryName contains SoldierTrialHooks (OK)"

    if ($Install) {
        $adb = Join-Path $sdkRoot 'platform-tools\adb.exe'
        if (-not (Test-Path $adb)) { throw "adb not found at $adb" }
        & $adb install -r $target
        if ($LASTEXITCODE -ne 0) { throw "adb install failed." }
        Write-Host "Installed. Follow the log with:"
        Write-Host "  `"$adb`" logcat -s mm3:* MonoDroid:* AndroidRuntime:*"
    }
}
finally {
    # Never leave staged ROM/firmware/save copies lying around, unless explicitly asked to keep them.
    if (-not $KeepEmbedded -and (Test-Path $assetsDir)) {
        Remove-Item $assetsDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    Pop-Location
}
