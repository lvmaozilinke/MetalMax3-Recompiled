# Android 端 WM 取证探针：一条命令做完"装解码器 → 录 FIFO → 拉日志 → 出统计 → 判定还缺什么"。
#
# 用法（在这台 PC 上跑，平板连着 adb）：
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\wm-probe.ps1 -Seconds 90
#   运行期间在平板上进游戏的「通信/联机」菜单、创建或搜索房间，停 15~30 秒。
#
# 结束会打印：api 直方图、WMStatus 是否已初始化、以及"六个待确认项"里哪些已经有数据。
param(
    [int]$Seconds = 90,
    [string]$Serial = "192.168.1.8:43117",
    [string]$Adb = "C:\Users\WETALWAX\AppData\Local\Android\Sdk\platform-tools\adb.exe",
    [string]$Package = "io.github.mm3recomp.android"
)

$ErrorActionPreference = "Continue"
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo

if (-not (Test-Path $Adb)) { throw "adb 不存在: $Adb" }

function Send-Diag([string[]]$extra) {
    & $Adb -s $Serial shell am broadcast -a io.github.mm3recomp.diag @extra 2>&1 | Out-Null
}

$appPid0 = (& $Adb -s $Serial shell pidof $Package 2>&1).Trim()
if (-not $appPid0) { throw "app 没在运行（package=$Package）。先启动游戏。" }

$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$trace = "C:\Games\MM3\work\wm-probe-$stamp.log"

Write-Host "1/5 清空 logcat"
& $Adb -s $Serial logcat -c 2>&1 | Out-Null

Write-Host "2/5 装 WM 解码器 + 开始录 FIFO"
Send-Diag @("--ez", "wanwm", "true")
Start-Sleep -Milliseconds 600
Send-Diag @("--ez", "wanfifotap", "true")

Write-Host "3/5 等待 $Seconds 秒 —— 现在请在平板上进入「通信/联机」菜单并创建/搜索房间"
Start-Sleep -Seconds $Seconds

Write-Host "4/5 停止录制"
Send-Diag @("--ez", "wanfifotap", "true")
Start-Sleep -Seconds 1
Send-Diag @("--ez", "wmdump", "true")
Start-Sleep -Seconds 2

Write-Host "5/5 收集日志"
$appPid = (& $Adb -s $Serial shell pidof $Package 2>&1).Trim()
$raw = & $Adb -s $Serial logcat -d --pid=$appPid 2>&1
$lines = @($raw | Where-Object { $_ -match 'wm: (up|down) api=|WM decoder installed|wm: status scan|wm: singleton window|fifo tap' })
[System.IO.File]::WriteAllLines($trace, [string[]]$lines, (New-Object System.Text.UTF8Encoding($false)))

# ---- 统计 ----
$apiUp = @{}
$apiDown = @{}
foreach ($line in $lines) {
    if ($line -match 'wm: up api=0x([0-9A-Fa-f]{2})') { $k = $Matches[1].ToUpperInvariant(); $apiUp[$k] = 1 + ($apiUp[$k] -as [int]) }
    elseif ($line -match 'wm: down api=0x([0-9A-Fa-f]{2})') { $k = $Matches[1].ToUpperInvariant(); $apiDown[$k] = 1 + ($apiDown[$k] -as [int]) }
}
# 全主存扫描的命中大多是常量表巧合（§12 已验证），判定 WMStatus 只认"单例窗口"的命中。
$globalLine = @($lines | Where-Object { $_ -match 'wm: status scan hits=(\d+)' } | Select-Object -Last 1)
$globalHits = if ($globalLine -and $globalLine[0] -match 'hits=(\d+)') { [int]$Matches[1] } else { -1 }
$windowLine = @($lines | Where-Object { $_ -match 'wm: singleton window hits=(\d+)' } | Select-Object -Last 1)
$windowHits = if ($windowLine -and $windowLine[0] -match 'hits=(\d+)') { [int]$Matches[1] } else { -1 }
$scanHits = $windowHits

Write-Host ""
Write-Host "trace : $trace ($($lines.Count) lines)"
Write-Host "扫描 : 全主存 hit=$globalHits / 单例窗口 hit=$windowHits"
if ($apiUp.Count -eq 0 -and $apiDown.Count -eq 0) {
    Write-Host "WM 命令: 无"
} else {
    Write-Host "WM 命令(上行):"
    $apiUp.GetEnumerator() | Sort-Object { [int]("0x" + $_.Key) } | ForEach-Object { Write-Host ("  0x{0} x {1}" -f $_.Key, $_.Value) }
    Write-Host "WM 命令(下行):"
    $apiDown.GetEnumerator() | Sort-Object { [int]("0x" + $_.Key) } | ForEach-Object { Write-Host ("  0x{0} x {1}" -f $_.Key, $_.Value) }
}

# ---- 六个待确认项的判定 ----
$haveCommands = ($apiUp.Count + $apiDown.Count) -gt 0
$haveStatus = $scanHits -gt 0

Write-Host ""
Write-Host "待确认项判定:"
$items = @(
    @{ n = 1; name = "api 号 -> 语义表"; ok = $haveCommands; hint = "需要 WM 命令序列" },
    @{ n = 2; name = "state 的六个值"; ok = ($haveCommands -and $haveStatus); hint = "需要命令序列 + WMStatus 可读" },
    @{ n = 3; name = "WMStatus 基址"; ok = $haveStatus; hint = "wmdump 扫描要有命中" },
    @{ n = 4; name = "MP 端口线格式"; ok = ($lines | Where-Object { $_ -match 'MP_TX|MP_RX' }).Count -gt 0; hint = "需要出现 MP_TX/MP_RX 日志" },
    @{ n = 5; name = "握手时序"; ok = $haveCommands; hint = "需要完整命令序列" },
    @{ n = 6; name = "children 表 / 玩家表"; ok = $haveCommands; hint = "需要 0x64/0x37 广播阶段的命令" }
)
foreach ($item in $items) {
    $mark = if ($item.ok) { "[有]" } else { "[缺]" }
    Write-Host ("  {0} {1}. {2}   {3}" -f $mark, $item.n, $item.name, $(if ($item.ok) { "" } else { $item.hint }))
}

Write-Host ""
if (-not $haveCommands) {
    Write-Host "结论: 这次没抓到 WM 命令 —— 说明游戏还没进入无线流程。"
    Write-Host "      请确认在等待期间确实进了「通信/联机」菜单，并重跑本脚本。"
} else {
    Write-Host "结论: 已抓到 WM 命令。把上面的 api 直方图与 trace 路径发回来即可继续实现。"
}
