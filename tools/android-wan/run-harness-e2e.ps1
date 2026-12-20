#requires -Version 5.1
<#
  run-harness-e2e.ps1 -- drive two pc-dswan-peer.exe peers (the real dswan.dll) against
  the live signaling server.

  Scenarios:
    default : no flags     -> LAN_DIRECT (same host, local endpoint) or P2P_DIRECT
    relay   : --relay both -> forced UDP relay (RELAY)

  Each peer is launched through a small .cmd wrapper so stdout/stderr and the real exit
  code can be captured reliably on Windows PowerShell 5.1 (Start-Process -PassThru with
  -RedirectStandardOutput loses ExitCode there).

  Outputs logs\h2h-{host,guest}.{out,err,txt}, logs\h2h.code.txt, and for relay
  logs\h2h-relay-*; writes logs\harness-e2e-summary.json.
#>
param(
    [string]$Exe = (Join-Path $PSScriptRoot 'pc-dswan-peer\bin\Release\net10.0\pc-dswan-peer.exe'),
    [string]$Server = 'http://ffzsws.top:8787',
    [int]$Udp = 8788,
    [string]$Version = 'mm3-ntrmodern-1.0',
    [int]$HostSeconds = 10,
    [int]$GuestSeconds = 7,
    [string[]]$Scenarios = @('default', 'relay')
)

$ErrorActionPreference = 'Stop'
$logDir = Join-Path $PSScriptRoot 'logs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
if (-not (Test-Path -LiteralPath $Exe)) {
    throw "pc-dswan-peer.exe not found: $Exe (run: dotnet build -c Release pc-dswan-peer\pc-dswan-peer.csproj)"
}
$Exe = (Resolve-Path -LiteralPath $Exe).Path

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

function Start-WrappedPeer {
    param([string]$Tag, [string[]]$PeerArgs, [string]$Out, [string]$Err, [string]$ExitFile)
    $wrapper = Join-Path $logDir "$Tag.cmd"
    $argLine = ($PeerArgs | ForEach-Object {
        if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ }
    }) -join ' '
    $body = "@echo off`r`n`"$Exe`" $argLine > `"$Out`" 2> `"$Err`"`r`necho %ERRORLEVEL% > `"$ExitFile`"`r`n"
    Set-Content -LiteralPath $wrapper -Value $body -Encoding ASCII
    return Start-Process -FilePath 'cmd.exe' -ArgumentList @('/c', "`"$wrapper`"") -PassThru -WindowStyle Hidden
}

function Invoke-HarnessPair {
    param([string]$Name, [string[]]$Extra)

    $codeFile = Join-Path $logDir "h2h$Name.code.txt"
    $hOut = Join-Path $logDir "h2h$Name-host.out.txt"
    $hErr = Join-Path $logDir "h2h$Name-host.err.txt"
    $gOut = Join-Path $logDir "h2h$Name-guest.out.txt"
    $gErr = Join-Path $logDir "h2h$Name-guest.err.txt"
    $hExitFile = Join-Path $logDir "h2h$Name-host.exit.txt"
    $gExitFile = Join-Path $logDir "h2h$Name-guest.exit.txt"
    foreach ($f in @($codeFile, $hOut, $hErr, $gOut, $gErr, $hExitFile, $gExitFile)) {
        Remove-Item -LiteralPath $f -ErrorAction SilentlyContinue
    }

    $common = @('--server', $Server, '--udp', "$Udp", '--version', $Version, '--code-file', $codeFile)
    $hArgs = @('--host') + $common + $Extra + @(
        '--seconds', "$HostSeconds",
        '--chat', 'hello from PC harness host', '--chat-interval-ms', '600', '--echo-chat',
        '--require-peer', '--require-chat-recv', '1')
    $gArgs = @('--join') + $common + $Extra + @(
        '--seconds', "$GuestSeconds",
        '--chat', 'hello from PC harness guest', '--chat-interval-ms', '600',
        '--require-peer', '--require-chat-recv', '1')

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $h = Start-WrappedPeer -Tag "h2h$Name-host" -PeerArgs $hArgs -Out $hOut -Err $hErr -ExitFile $hExitFile
    Start-Sleep -Milliseconds 500
    $g = Start-WrappedPeer -Tag "h2h$Name-guest" -PeerArgs $gArgs -Out $gOut -Err $gErr -ExitFile $gExitFile
    $limit = ($HostSeconds + 15) * 1000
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

    # Harness lines are prefixed with "[  123ms] ", so match the tag anywhere after the prefix.
    $hSummary = [string](@($hOutText -split "`r?`n") | Where-Object { $_ -match '\]\s+SUMMARY ' } | Select-Object -Last 1)
    $gSummary = [string](@($gOutText -split "`r?`n") | Where-Object { $_ -match '\]\s+SUMMARY ' } | Select-Object -Last 1)
    $hLinks = @($hOutText -split "`r?`n" | Where-Object { $_ -match '\]\s+LINK ' } | Select-Object -Unique)
    $gLinks = @($gOutText -split "`r?`n" | Where-Object { $_ -match '\]\s+LINK ' } | Select-Object -Unique)

    Write-Host ""
    Write-Host "=== harness $Name  (wall $([math]::Round($sw.Elapsed.TotalSeconds,2))s) ==="
    Write-Host "  host  exit=$hExit  $hSummary"
    Write-Host "  guest exit=$gExit  $gSummary"
    Write-Host "  host  links: $($hLinks -join ' | ')"
    Write-Host "  guest links: $($gLinks -join ' | ')"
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
        HostLinks = $hLinks
        GuestLinks = $gLinks
        HostErr = $hErrText.Trim()
        GuestErr = $gErrText.Trim()
        Logs = @($hOut, $hErr, $gOut, $gErr, $codeFile)
        Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 2)
    }
}

$results = @()
foreach ($s in $Scenarios) {
    switch ($s) {
        'default' { $results += Invoke-HarnessPair -Name '' -Extra @() }
        'relay'   { $results += Invoke-HarnessPair -Name '-relay' -Extra @('--relay') }
        default   { throw "unknown scenario $s" }
    }
}

$summaryPath = Join-Path $logDir 'harness-e2e-summary.json'
$results | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $summaryPath -Encoding utf8
Write-Host ""
Write-Host "Summary JSON -> $summaryPath"
Write-Host "--- /health after ---"
& curl.exe -sS --max-time 8 "$Server/health"
Write-Host ""
Write-Host "--- /rooms?v=$Version after ---"
& curl.exe -sS --max-time 8 "$Server/rooms?v=$Version"
Write-Host ""

$failed = @($results | Where-Object { $_.HostExit -ne 0 -or $_.GuestExit -ne 0 })
if ($failed.Count -gt 0) { exit 1 }
