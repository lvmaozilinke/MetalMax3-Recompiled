# 联机自检一键回归：触发安卓端的 --ez wantest，收集各子项结果并给出通过/失败汇总。
#
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\wan-selftest.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\wan-selftest.ps1 -Restart    # 先重启 app 再测
#
# 退出码：全部通过 = 0，有失败 = 1，环境问题 = 2。
param(
    [string]$Serial = "192.168.1.8:43117",
    [string]$Adb = "C:\Users\WETALWAX\AppData\Local\Android\Sdk\platform-tools\adb.exe",
    [string]$Package = "io.github.mm3recomp.android",
    [switch]$Restart,
    [int]$WaitSeconds = 12
)

$ErrorActionPreference = "Continue"
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo

if (-not (Test-Path $Adb)) { Write-Host "adb 不存在: $Adb"; exit 2 }

$devices = & $Adb devices 2>&1
if (-not ($devices -match [regex]::Escape($Serial))) {
    Write-Host "找不到设备 $Serial（adb devices 里没有）"
    exit 2
}

if ($Restart) {
    Write-Host "重启 app…"
    & $Adb -s $Serial shell am force-stop $Package 2>&1 | Out-Null
    Start-Sleep -Seconds 1
    & $Adb -s $Serial shell monkey -p $Package -c android.intent.category.LAUNCHER 1 2>&1 | Out-Null
    Start-Sleep -Seconds 18
}

$appPid = (& $Adb -s $Serial shell pidof $Package 2>&1).Trim()
if (-not $appPid) {
    Write-Host "app 没在运行（package=$Package）。加 -Restart 或手动启动。"
    exit 2
}

Write-Host "触发自检…"
& $Adb -s $Serial logcat -c 2>&1 | Out-Null
& $Adb -s $Serial shell am broadcast -a io.github.mm3recomp.diag --ez wantest true 2>&1 | Out-Null
Start-Sleep -Seconds $WaitSeconds

$raw = & $Adb -s $Serial logcat -d --pid=$appPid 2>&1
$lines = @($raw | Where-Object { $_ -match 'wantest:' })

if ($lines.Count -eq 0) {
    Write-Host "没收到任何 wantest 输出（可能没等到，或广播没送达）"
    exit 1
}

# 解析每行：wantest: <名字> ok=<True|False> <细节>
$results = @()
foreach ($line in $lines) {
    $text = ($line -split ':\s+', 2)[1]
    if (-not $text) { continue }
    $ok = $false
    if ($text -match 'ok=(True|False)') { $ok = $Matches[1] -eq 'True' }
    $name = 'unknown'
    if ($text -match 'wantest:\s*([^o]*?)\s*ok=') { $name = $Matches[1].Trim() }
    if (-not $name -or $name -eq 'unknown') {
        if ($text -match 'wantest:\s*([a-z ]+?)\s*ok=') { $name = $Matches[1].Trim() }
    }
    if (-not $name -or $name -eq 'unknown') { $name = $text.Substring(0, [Math]::Min(20, $text.Length)) }
    $results += [pscustomobject]@{ Name = $name; Ok = $ok; Detail = $text }
}

Write-Host ""
Write-Host "自检结果:"
$fail = 0
foreach ($r in $results) {
    $mark = if ($r.Ok) { "[PASS]" } else { "[FAIL]"; }
    if (-not $r.Ok) { $fail++ }
    Write-Host ("  {0} {1}" -f $mark, $r.Detail)
}

Write-Host ""
if ($fail -eq 0) {
    Write-Host "全部通过（$($results.Count) 项）"
    exit 0
} else {
    Write-Host "有 $fail 项失败（共 $($results.Count) 项）"
    exit 1
}
