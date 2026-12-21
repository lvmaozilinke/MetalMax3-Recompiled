# 一键体检：编译（可选）、联机六条自检（设备）、文档一致性、弱网压测，最后给汇总表。
#
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\healthcheck.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\healthcheck.ps1 -Build        # 连编译一起查
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\healthcheck.ps1 -SkipDevice   # 没有设备时
#
# 退出码：全部通过 = 0，有失败 = 1。
param(
    [switch]$Build,
    [switch]$SkipDevice,
    [int]$StressWords = 600,
    [int]$StressLoss = 15,
    [string]$Serial = "192.168.1.8:43117"
)

$ErrorActionPreference = "Continue"
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo

$results = @()
function Add-Result([string]$name, [bool]$ok, [string]$detail) {
    $script:results += [pscustomobject]@{ Name = $name; Ok = $ok; Detail = $detail }
    $mark = if ($ok) { "[OK]  " } else { "[FAIL]" }
    Write-Host ("{0} {1}  {2}" -f $mark, $name, $detail)
}

# 1) 编译（可选）
if ($Build) {
    Write-Host "== 1/4 编译 =="
    foreach ($proj in @("src\host\mm3.csproj", "src\android\mm3.android.csproj", "tools\wanpeer\wanpeer.csproj")) {
        $out = & dotnet build $proj -c Release -v q --nologo 2>&1
        $ok = ($out | Select-String -Pattern '已成功|Build succeeded').Count -gt 0
        Add-Result "build $proj" $ok $(if ($ok) { "ok" } else { (($out | Select-String -Pattern 'error' | Select-Object -First 1).Line) })
    }
} else {
    Write-Host "== 1/4 编译 =="
    Add-Result "build (skipped)" $true "-Build 未指定"
}

# 2) 设备自检
Write-Host "== 2/4 联机自检（设备）=="
if ($SkipDevice) {
    Add-Result "wan-selftest (skipped)" $true "-SkipDevice 指定"
} else {
    $ps = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
    $out = & $ps -NoProfile -ExecutionPolicy Bypass -File "tools\wan-selftest.ps1" -Serial $Serial 2>&1
    $exit = $LASTEXITCODE
    $passed = ($out | Select-String -Pattern '\[PASS\]').Count
    $failed = ($out | Select-String -Pattern '\[FAIL\]').Count
    Add-Result "wan-selftest" ($exit -eq 0) "PASS=$passed FAIL=$failed exit=$exit"
}

# 3) 文档一致性
Write-Host "== 3/4 文档一致性 =="
$ps = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
$docOut = & $ps -NoProfile -ExecutionPolicy Bypass -File "tools\doc-links.ps1" 2>&1
$docExit = $LASTEXITCODE
$summary = ($docOut | Select-String -Pattern '检查完成' | Select-Object -Last 1).Line
Add-Result "doc-links" ($docExit -eq 0) $(if ($summary) { $summary.Trim() } else { "exit=$docExit" })

# 4) 弱网压测（本机回环，不依赖设备）
Write-Host "== 4/4 弱网压测 =="
Get-Process -Name wanpeer -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
$port = 8200 + (Get-Random -Minimum 1 -Maximum 90)
$hLog = "C:\Games\MM3\work\hc_h.log"
$gLog = "C:\Games\MM3\work\hc_g.log"
Start-Process -FilePath "dotnet" -ArgumentList @("run", "--project", "tools\wanpeer\wanpeer.csproj", "-c", "Release", "--no-build", "--",
    "host", "$port", "HC", "--burst", "$StressWords", "--loss", "$StressLoss", "--seconds", "15") `
    -WorkingDirectory $repo -WindowStyle Hidden -RedirectStandardOutput $hLog -RedirectStandardError "$hLog.err"
Start-Sleep -Seconds 2
Start-Process -FilePath "dotnet" -ArgumentList @("run", "--project", "tools\wanpeer\wanpeer.csproj", "-c", "Release", "--no-build", "--",
    "guest", "127.0.0.1", "$port", "HC", "--burst", "$StressWords", "--loss", "$StressLoss", "--seconds", "15") `
    -WorkingDirectory $repo -WindowStyle Hidden -RedirectStandardOutput $gLog -RedirectStandardError "$gLog.err"
Start-Sleep -Seconds 20
Get-Process -Name wanpeer -ErrorAction SilentlyContinue | Stop-Process -Force

$line = (Get-Content $hLog -ErrorAction SilentlyContinue | Select-String -Pattern 'summary' | Select-Object -Last 1).Line
$verdict = (Get-Content $hLog -ErrorAction SilentlyContinue | Select-String -Pattern 'RESULT' | Select-Object -Last 1).Line
$ok = $verdict -match 'PASS'
Add-Result "weaknet stress" $ok $(if ($line) { $line.Trim() } else { "no summary" })

# 汇总
Write-Host ""
Write-Host "==== 体检汇总 ===="
$fail = 0
foreach ($r in $results) {
    if (-not $r.Ok) { $fail++ }
    $mark = if ($r.Ok) { "OK  " } else { "FAIL" }
    Write-Host ("  {0}  {1,-28} {2}" -f $mark, $r.Name, $r.Detail)
}
Write-Host ""
if ($fail -eq 0) {
    Write-Host "全部通过（$($results.Count) 项）"
    exit 0
} else {
    Write-Host "有 $fail 项失败（共 $($results.Count) 项）"
    exit 1
}
