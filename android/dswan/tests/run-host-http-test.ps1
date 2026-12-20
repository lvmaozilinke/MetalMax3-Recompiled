<#
.SYNOPSIS
    Host test for the Android BSD-socket HTTP client in android/dswan/client/src/dswan_http.c.

.DESCRIPTION
    Compiles the *vendored Android source* (same dswan_http.c as the .so) with
    MinGW-w64 gcc and -DDSWAN_HTTP_USE_BSD so that the Android/BSD branch is
    exercised on Windows, then runs:
      1. an in-process concurrency test (8 threads x 15 mixed requests) and
      2. ~40 protocol / error-path tests against a local raw-socket fixture server
         (http_fixture_server.cjs), followed by
      3. live HTTP tests against the real ds-wan-net signaling server
         http://ffzsws.top:8787 (GET /health, /rooms?v=..., 404, POST /join...).
    The fixture server is started and stopped by this script; the live tests are
    read-only / invalid-code requests and do not create game rooms.

    Requires: gcc (MinGW-w64), node. No Ninja / MSVC needed.

.PARAMETER Remote
    Base URL of the live signaling server. Default http://ffzsws.top:8787.

.PARAMETER NoRemote
    Skip the live-server tests (local fixture + concurrency only).

.PARAMETER Port
    Base port for the local fixture server (IPv4 127.0.0.1:<Port>, IPv6 [::1]:<Port+1>).
    Default 18987.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File android\dswan\tests\run-host-http-test.ps1
#>
[CmdletBinding()]
param(
    [string]$Remote = "http://ffzsws.top:8787",
    [switch]$NoRemote,
    [int]$Port = 18987,
    [string]$Gcc = ""
)

$ErrorActionPreference = "Stop"
$here = $PSScriptRoot
$root = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $here))  # repo root
$outDir = Join-Path $here "out"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

function Invoke-Capture {
    param([string]$Exe, [string[]]$Arguments)
    $old = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $raw = & $Exe @Arguments 2>&1
        $rc = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $old
    }
    return @{ Output = @($raw | ForEach-Object { "$_" }); ExitCode = $rc }
}

# ------------------------------------------------------------ locate gcc / node
if (-not $Gcc) {
    $cmd = Get-Command gcc.exe -ErrorAction SilentlyContinue
    if ($cmd) { $Gcc = $cmd.Source }
    elseif (Test-Path "C:\msys64\mingw64\bin\gcc.exe") { $Gcc = "C:\msys64\mingw64\bin\gcc.exe" }
    elseif (Test-Path "C:\msys64\ucrt64\bin\gcc.exe") { $Gcc = "C:\msys64\ucrt64\bin\gcc.exe" }
}
if (-not $Gcc -or -not (Test-Path -LiteralPath $Gcc)) { throw "MinGW gcc not found; pass -Gcc <path>." }
$node = (Get-Command node.exe -ErrorAction SilentlyContinue).Source
if (-not $node) { throw "node.exe not found on PATH." }

$exe = Join-Path $outDir "http_test.exe"
$gccArgs = @(
    "-O2", "-std=c11", "-Wall", "-Wextra", "-Wno-unused-parameter",
    "-DDSWAN_HTTP_USE_BSD",
    "-I$(Join-Path $root 'android\dswan\client\include')",
    (Join-Path $root 'android\dswan\client\src\dswan_http.c'),
    (Join-Path $here "http_test.c"),
    "-lws2_32", "-o", $exe
)

Write-Host "== building host test (MinGW gcc, -DDSWAN_HTTP_USE_BSD) =="
Write-Host "gcc: $Gcc"
if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe -Force }
$cc = Invoke-Capture -Exe $Gcc -Arguments $gccArgs
if ($cc.Output.Count -gt 0) { $cc.Output | ForEach-Object { Write-Host "  $_" } }
if ($cc.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $exe)) {
    throw "host test compile failed (gcc exit=$($cc.ExitCode))"
}
Write-Host "built: $exe"

# ------------------------------------------------------------ start fixture
$fixtureStdout = Join-Path $outDir "fixture.stdout.log"
$fixtureStderr = Join-Path $outDir "fixture.stderr.log"
$reqLog = Join-Path $outDir "fixture.requests.jsonl"
foreach ($f in @($fixtureStdout, $fixtureStderr, $reqLog)) {
    if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Force }
}
$serverScript = Join-Path $here "http_fixture_server.cjs"
$proc = Start-Process -FilePath $node -ArgumentList @("`"$serverScript`"", "$Port", "`"$reqLog`"") `
    -RedirectStandardOutput $fixtureStdout -RedirectStandardError $fixtureStderr -PassThru -WindowStyle Hidden

$port6 = $null
$readyDeadline = (Get-Date).AddSeconds(8)
try {
    while ((Get-Date) -lt $readyDeadline) {
        Start-Sleep -Milliseconds 150
        if ($proc.HasExited) { break }
        if (Test-Path -LiteralPath $fixtureStdout) {
            $txt = Get-Content -LiteralPath $fixtureStdout -Raw -ErrorAction SilentlyContinue
            if ($txt -match "READY6\s+(\d+|none)") {
                if ($Matches[1] -ne "none") { $port6 = [int]$Matches[1] }
            }
            if ($txt -match "READY\s+$Port") { break }
        }
    }
    $fixtureTxt = if (Test-Path -LiteralPath $fixtureStdout) { Get-Content -LiteralPath $fixtureStdout -Raw } else { "" }
    if ($fixtureTxt -notmatch "READY\s+$Port") {
        $errTxt = if (Test-Path -LiteralPath $fixtureStderr) { Get-Content -LiteralPath $fixtureStderr -Raw } else { "" }
        throw "fixture server did not become ready. stdout=[$fixtureTxt] stderr=[$errTxt]"
    }
    Write-Host "fixture server ready on 127.0.0.1:$Port (pid $($proc.Id))$(if($port6){" and [::1]:$port6"})"

    # ------------------------------------------------------------ run harness
    $hargs = @("http://127.0.0.1:$Port")
    if (-not $NoRemote) { $hargs += $Remote } else { $hargs += "-" }
    if ($port6) { $hargs += "http://[::1]:$port6" } else { $hargs += "-" }

    Write-Host ""
    $res = Invoke-Capture -Exe $exe -Arguments $hargs
    $testLog = Join-Path $outDir "http_test.log"
    $res.Output | Set-Content -LiteralPath $testLog -Encoding UTF8
    $res.Output | ForEach-Object { Write-Host $_ }
    Write-Host ""
    Write-Host "harness exit code: $($res.ExitCode)  (log: $testLog)"
    if ($res.ExitCode -ne 0) { exit $res.ExitCode }
}
finally {
    if ($proc -and -not $proc.HasExited) {
        try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch { }
    }
}
