# 一键抓取 dswan 的协议级日志（WM_CMD / MP_TX / MP_RX / MP_STAT）。
#
# 用法:
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\capture-wan.ps1 -Seconds 180 -Host
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\capture-wan.ps1 -Seconds 120 -Join ABC123
#
# 说明:
#   * 脚本会启动本地 ds-wan 服务器（Node，零依赖）与桌面版 mm3.exe；
#   * 游戏自带无线流程（进联机菜单）时，dswan 会逐条打印 WM 命令与 MP 收发帧；
#   * 结束时把协议行抽到 work\wan-trace-<时间>.log，并输出 api 号直方图。
#   * 没有 WM 活动时只会留下 [WAN] 会话行——这是正常的（游戏还没进无线流程）。
param(
    [int]$Seconds = 120,
    [switch]$AsHost,
    [string]$Join = "",
    [switch]$ForceRelay,
    [int]$HttpPort = 8899,
    [int]$UdpPort = 8898,
    [string]$Rom = "dist\data\mm3.nds",
    [string]$ServerDir = "C:\Games\MM3\重装机兵3重编译版联机服务器\ds-wan-server",
    [string]$Exe = "src\host\bin\Release\net10.0\mm3.exe"
)

$ErrorActionPreference = "Continue"
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo

if (-not (Test-Path $Exe)) { throw "找不到 $Exe，先构建桌面版：dotnet build src\host\mm3.csproj -c Release" }
if (-not (Test-Path $Rom)) { throw "找不到 ROM: $Rom" }
if (-not (Test-Path (Join-Path $ServerDir "src\index.js"))) { throw "找不到服务器源码目录: $ServerDir" }

$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$raw = "C:\Games\MM3\work\wan-raw-$stamp.log"
$trace = "C:\Games\MM3\work\wan-trace-$stamp.log"

# 1) 服务器（HTTP 信令 + UDP echo/relay）
$env:HTTP_PORT = "$HttpPort"
$env:UDP_PORT = "$UdpPort"
$env:HOST = "127.0.0.1"
$srvLog = "C:\Games\MM3\work\wan-srv-$stamp.log"
Start-Process -FilePath "node" -ArgumentList @("src/index.js") -WorkingDirectory $ServerDir -WindowStyle Hidden `
    -RedirectStandardOutput $srvLog -RedirectStandardError "$srvLog.err"
Start-Sleep -Seconds 3

try {
    $health = (Invoke-WebRequest "http://127.0.0.1:$HttpPort/health" -UseBasicParsing -TimeoutSec 5).Content
} catch {
    throw "本地服务器没起来（http://127.0.0.1:$HttpPort/health）：$($_.Exception.Message)"
}
Write-Host "server: $health"

# 2) 客户端
$cliArgs = @("--rom", $Rom, "--seconds", "$($Seconds + 20)",
          "--wan-server", "http://127.0.0.1:$HttpPort", "--wan-udp-port", "$UdpPort")
if ($AsHost) { $cliArgs += "--wan-host" }
elseif ($Join -ne "") { $cliArgs += "--wan-join"; $cliArgs += $Join }
else { throw "要么 -Host，要么 -Join <房间码>" }
if ($ForceRelay) { $cliArgs += "--wan-force-relay" }

Write-Host "client: $(if ($AsHost) { 'host' } else { "join $Join" }) for $Seconds s"
$proc = Start-Process -FilePath $Exe -ArgumentList $cliArgs -WorkingDirectory $repo -WindowStyle Hidden `
    -RedirectStandardOutput "$raw.out" -RedirectStandardError $raw -PassThru
$clientPid = $proc.Id

# 3) 等待（期间用户可进游戏联机菜单）
Start-Sleep -Seconds $Seconds
if ($clientPid) { Stop-Process -Id $clientPid -Force -ErrorAction SilentlyContinue }
Start-Sleep -Seconds 2

# 4) 抽取协议行
$patterns = 'WM_CMD|UNHANDLED WM_CMD|MP_TX|MP_RX|MP_STAT|\[WAN\]|echo_discover|wm_bridge'
$lines = @([System.IO.File]::ReadAllLines($raw, (New-Object System.Text.UTF8Encoding($false))) -match $patterns)
[System.IO.File]::WriteAllLines($trace, [string[]]$lines, (New-Object System.Text.UTF8Encoding($false)))

# 5) 统计
$apiHits = @{}
foreach ($line in $lines) {
    if ($line -match 'WM_CMD api=0x([0-9A-Fa-f]{2})') {
        $key = $Matches[1].ToUpperInvariant()
        $apiHits[$key] = 1 + ($apiHits[$key] -as [int])
    }
}

Write-Host ""
Write-Host "trace  : $trace  ($($lines.Count) lines)"
Write-Host "server : $srvLog"
if ($apiHits.Count -eq 0) {
    Write-Host "WM api : (无) —— 游戏还没进入无线流程；进联机菜单后重跑本脚本即可。"
} else {
    Write-Host "WM api :"
    $apiHits.GetEnumerator() | Sort-Object -Property { [int]("0x" + $_.Key) } | ForEach-Object {
        Write-Host ("  0x{0} × {1}" -f $_.Key, $_.Value)
    }
}
Get-Process -Name node -ErrorAction SilentlyContinue |
    Where-Object { $_.StartTime -gt (Get-Date).AddMinutes(-30) } | Stop-Process -Force -ErrorAction SilentlyContinue
