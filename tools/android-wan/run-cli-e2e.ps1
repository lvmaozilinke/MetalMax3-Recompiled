#requires -Version 5.1
<#
  run-cli-e2e.ps1 -- drive two dswan_cli.exe peers against the live signaling server.

  NOTE: The prebuilt ..\tool\ds-wan-net\client\build\dswan_cli.exe (2026-12-12 11:11)
  is STALE relative to dswan_transport.c (17:40) and fails with "dswan_create failed" on
  IPv6-only ffzsws.top. This script defaults to bin\dswan_cli.exe which is rebuilt from the
  same current source with MinGW gcc (see README). Do not overwrite the original build.

  Scenarios:
    default     : no flags          -> same-LAN local endpoint should win (LAN_DIRECT)
    block-lan   : --block-lan       -> public endpoint only (P2P_DIRECT if hairpin works)
    force-relay : --force-relay     -> both sides forced through UDP relay (RELAY)

  Outputs logs\cli-<scenario>-{host,guest}.{out,err,txt} and logs\cli-<scenario>.code.txt.
  Each peer is launched through a small .cmd wrapper so the real exit code can be captured
  reliably (Start-Process -PassThru -RedirectStandardOutput loses ExitCode on PS 5.1).
#>
param(
    [string]$Cli = (Join-Path $PSScriptRoot 'bin\dswan_cli.exe'),
    [string]$Server = 'http://ffzsws.top:8787',
    [int]$Udp = 8788,
    [string]$Version = 'mm3-ntrmodern-1.0',
    [int]$Count = 30,
    [int]$TimeoutMs = 15000,
    [string[]]$Scenarios = @('default', 'block-lan', 'force-relay')
)

$ErrorActionPreference = 'Stop'
$logDir = Join-Path $PSScriptRoot 'logs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
if (-not (Test-Path -LiteralPath $Cli)) { throw "dswan_cli not found: $Cli" }
$Cli = (Resolve-Path -LiteralPath $Cli).Path

function Get-TextOrEmpty {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return '' }
    $c = Get-Content -LiteralPath $Path -Raw -ErrorAction SilentlyContinue
    if ($null -eq $c) { return '' }
    return [string]$c
}

function Get-IntOrNull {
    param([string]$Path)
    $t = (Get-TextOrEmpty -Path $Path).Trim()
    if ($t -match '^-?\d+$') { return [int]$t }
    return $null
}

function Start-WrappedCli {
    param([string]$Tag, [string[]]$CliArgs, [string]$Out, [string]$Err, [string]$ExitFile)
    $wrapper = Join-Path $logDir "$Tag.cmd"
    $argLine = ($CliArgs | ForEach-Object {
        if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ }
    }) -join ' '
    $body = "@echo off`r`n`"$Cli`" $argLine > `"$Out`" 2> `"$Err`"`r`necho %ERRORLEVEL% > `"$ExitFile`"`r`n"
    Set-Content -LiteralPath $wrapper -Value $body -Encoding ASCII
    return Start-Process -FilePath 'cmd.exe' -ArgumentList @('/c', "`"$wrapper`"") -PassThru -WindowStyle Hidden
}

function Invoke-CliPair {
    param([string]$Name, [string[]]$ExtraHost, [string[]]$ExtraGuest)

    $codeFile = Join-Path $logDir "cli-$Name.code.txt"
    $hOut = Join-Path $logDir "cli-$Name-host.out.txt"
    $hErr = Join-Path $logDir "cli-$Name-host.err.txt"
    $gOut = Join-Path $logDir "cli-$Name-guest.out.txt"
    $gErr = Join-Path $logDir "cli-$Name-guest.err.txt"
    $hExitFile = Join-Path $logDir "cli-$Name-host.exit.txt"
    $gExitFile = Join-Path $logDir "cli-$Name-guest.exit.txt"
    foreach ($f in @($codeFile, $hOut, $hErr, $gOut, $gErr, $hExitFile, $gExitFile)) {
        Remove-Item -LiteralPath $f -ErrorAction SilentlyContinue
    }

    $common = @('--server', $Server, '--udp-port', "$Udp", '--version', $Version, '--code-file', $codeFile, '--count', "$Count", '--timeout-ms', "$TimeoutMs")
    $hArgs = @('--mode', 'host') + $common + $ExtraHost
    $gArgs = @('--mode', 'guest') + $common + $ExtraGuest

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $h = Start-WrappedCli -Tag "cli-$Name-host" -CliArgs $hArgs -Out $hOut -Err $hErr -ExitFile $hExitFile
    Start-Sleep -Milliseconds 400
    $g = Start-WrappedCli -Tag "cli-$Name-guest" -CliArgs $gArgs -Out $gOut -Err $gErr -ExitFile $gExitFile
    $limit = $TimeoutMs + 10000
    if (-not $h.WaitForExit($limit)) { try { $h.Kill() } catch {} }
    if (-not $g.WaitForExit($limit)) { try { $g.Kill() } catch {} }
    $h.WaitForExit(); $g.WaitForExit()
    $sw.Stop()

    $hOutText = Get-TextOrEmpty -Path $hOut
    $gOutText = Get-TextOrEmpty -Path $gOut
    $hErrText = Get-TextOrEmpty -Path $hErr
    $gErrText = Get-TextOrEmpty -Path $gErr
    $hExit = Get-IntOrNull -Path $hExitFile
    $gExit = Get-IntOrNull -Path $gExitFile

    $hSummary = (@($hOutText -split "`r?`n") | Where-Object { $_ -match '^SUMMARY ' } | Select-Object -Last 1)
    $gSummary = (@($gOutText -split "`r?`n") | Where-Object { $_ -match '^SUMMARY ' } | Select-Object -Last 1)
    $hSummary = [string]$hSummary
    $gSummary = [string]$gSummary

    Write-Host ""
    Write-Host "=== $Name  (wall $([math]::Round($sw.Elapsed.TotalSeconds,2))s) ==="
    Write-Host "  host  exit=$hExit  $hSummary"
    Write-Host "  guest exit=$gExit  $gSummary"
    if ($hErrText.Trim()) { Write-Host "  host stderr: $($hErrText.Trim())" }
    if ($gErrText.Trim()) { Write-Host "  guest stderr: $($gErrText.Trim())" }
    if (-not $hSummary) { Write-Host "  host stdout: $($hOutText.Trim())" }
    if (-not $gSummary) { Write-Host "  guest stdout: $($gOutText.Trim())" }

    return [pscustomobject]@{
        Scenario = $Name
        HostExit = $hExit
        GuestExit = $gExit
        HostSummary = $hSummary
        GuestSummary = $gSummary
        HostErr = $hErrText.Trim()
        GuestErr = $gErrText.Trim()
        Logs = @($hOut, $hErr, $gOut, $gErr, $codeFile)
        Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 2)
    }
}

$results = @()
foreach ($s in $Scenarios) {
    switch ($s) {
        'default'     { $results += Invoke-CliPair -Name 'default'     -ExtraHost @()              -ExtraGuest @() }
        'block-lan'   { $results += Invoke-CliPair -Name 'blocklan'    -ExtraHost @('--block-lan') -ExtraGuest @('--block-lan') }
        'force-relay' { $results += Invoke-CliPair -Name 'forcerelay' -ExtraHost @('--force-relay') -ExtraGuest @('--force-relay') }
        default       { throw "unknown scenario $s" }
    }
}

$summaryPath = Join-Path $logDir 'cli-e2e-summary.json'
$results | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $summaryPath -Encoding utf8
Write-Host ""
Write-Host "Summary JSON -> $summaryPath"
Write-Host "--- /health after ---"
& curl.exe -sS --max-time 8 "$Server/health"
Write-Host ""
Write-Host "--- /rooms?v=$Version after ---"
& curl.exe -sS --max-time 8 "$Server/rooms?v=$Version"
Write-Host ""
