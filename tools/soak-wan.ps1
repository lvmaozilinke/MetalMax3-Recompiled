# 联机稳定性压测:循环"聊天 + 文件 + 定期断线重连"，记录计数与内存漂移。
# 用法: pwsh -File tools/soak-wan.ps1 -Minutes 6
param(
    [int]$Minutes = 6,
    [int]$Port = 7951,
    [string]$Room = "SOAK",
    [string]$HostIp = "192.168.1.6",
    [string]$Serial = "192.168.1.8:43117",
    [string]$Adb = "C:\Users\WETALWAX\AppData\Local\Android\Sdk\platform-tools\adb.exe"
)

$ErrorActionPreference = "Continue"
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo

function Start-Peer([string]$log) {
    Get-Process -Name wanpeer -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 300
    Start-Process -FilePath "dotnet" -ArgumentList @(
        "run", "--project", "tools\wanpeer\wanpeer.csproj", "-c", "Release", "--no-build", "--",
        "host", "$Port", $Room
    ) -WorkingDirectory $repo -WindowStyle Hidden -RedirectStandardOutput $log -RedirectStandardError "$log.err"
}

function Get-Rss {
    $appPid = (& $Adb -s $Serial shell pidof io.github.mm3recomp.android 2>&1).Trim()
    if (-not $appPid) { return -1 }
    $line = (& $Adb -s $Serial shell "cat /proc/$appPid/status 2>/dev/null | grep VmRSS" 2>&1) -join ""
    if ($line -match "VmRSS:\s+(\d+)") { return [int]$Matches[1] }
    return -1
}

function Get-Report {
    $appPid = (& $Adb -s $Serial shell pidof io.github.mm3recomp.android 2>&1).Trim()
    if (-not $appPid) { return "app dead" }
    & $Adb -s $Serial logcat -c 2>&1 | Out-Null
    & $Adb -s $Serial shell am broadcast -a io.github.mm3recomp.diag --ez wanreport true 2>&1 | Out-Null
    Start-Sleep -Milliseconds 900
    $line = (& $Adb -s $Serial logcat -d --pid=$appPid 2>&1 | Select-String -Pattern "wan: packets=" | Select-Object -Last 1).Line
    if ($line -match "packets=(\d+) hello=(\d+) link=(\S+) active=(\S+) state=(\S+) room=(\S*) rtt=(\d+)ms sent=(\d+) received=(\d+)") {
        return "packets=$($Matches[1]) hello=$($Matches[2]) link=$($Matches[3]) state=$($Matches[5]) rtt=$($Matches[7]) sent=$($Matches[8]) recv=$($Matches[9])"
    }
    return "no report"
}

Write-Host "=== soak start: $Minutes min, port $Port, room $Room ==="
$rssStart = Get-Rss
Write-Host "rss start: $rssStart KB"

Start-Peer "C:\Games\MM3\work\soak-peer.log"
Start-Sleep -Seconds 4
& $Adb -s $Serial shell am broadcast -a io.github.mm3recomp.diag --ez wanstop true 2>&1 | Out-Null
Start-Sleep -Milliseconds 400
& $Adb -s $Serial shell am broadcast -a io.github.mm3recomp.diag --es wanjoin "${HostIp}:${Port}" 2>&1 | Out-Null
Start-Sleep -Seconds 5
Write-Host "after join: $(Get-Report)"

$deadline = (Get-Date).AddMinutes($Minutes)
$round = 0
$filePath = "C:\Games\MM3\work\soak-payload.bin"
if (-not (Test-Path $filePath)) {
    $bytes = New-Object byte[] 20000
    (New-Object Random 7).NextBytes($bytes)
    [System.IO.File]::WriteAllBytes($filePath, $bytes)
}

while ((Get-Date) -lt $deadline) {
    $round++
    & $Adb -s $Serial shell am broadcast -a io.github.mm3recomp.diag --es wanchat "soak-$round" 2>&1 | Out-Null
    Start-Sleep -Seconds 2
    & $Adb -s $Serial shell am broadcast -a io.github.mm3recomp.diag --ez wansave true 2>&1 | Out-Null
    Start-Sleep -Seconds 2

    if ($round % 3 -eq 0) {
        Write-Host "[$round] reconnect cycle…"
        Start-Peer "C:\Games\MM3\work\soak-peer-$round.log"
        Start-Sleep -Seconds 8
    }

    $rss = Get-Rss
    Write-Host ("[{0}] {1} rss={2}KB" -f $round, (Get-Report), $rss)

    if ((Get-Date).AddSeconds(20) -ge $deadline) { break }
    Start-Sleep -Seconds 20
}

$rssEnd = Get-Rss
Write-Host "=== soak end ==="
Write-Host "rss start=$rssStart KB  end=$rssEnd KB  drift=$(($rssEnd - $rssStart)) KB over $Minutes min"
Write-Host "final: $(Get-Report)"
Get-Process -Name wanpeer -ErrorAction SilentlyContinue | Stop-Process -Force
& $Adb -s $Serial shell am broadcast -a io.github.mm3recomp.diag --ez wanstop true 2>&1 | Out-Null
