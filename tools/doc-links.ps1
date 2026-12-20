# 文档一致性检查：链接是否有效、`file.md §N` 是否指向真实章节、裸 `§N` 是否能自解析。
#
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\doc-links.ps1
#
# 退出码：全部通过 = 0，有问题 = 1。
param(
    [string[]]$Docs = @(
        "docs\INDEX.md",
        "docs\WAN_STATUS.md",
        "docs\WAN_CROSS_PLATFORM_PLAN.md",
        "docs\WM_BRIDGE_GUIDE.md",
        "docs\ANDROID_PORT_PLAN.md",
        "tools\README.md"
    )
)

$ErrorActionPreference = "Continue"
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo

$problems = 0
$checkedLinks = 0
$checkedRefs = 0

function Get-Text([string]$path) {
    return [System.IO.File]::ReadAllText($path, [System.Text.Encoding]::UTF8)
}

function Has-Section([string]$text, [string]$number) {
    return $text -match "(?m)^#{2,3}\s+$number\."
}

foreach ($doc in $Docs) {
    if (-not (Test-Path $doc)) {
        Write-Host "[跳过] 不存在: $doc"
        continue
    }

    $text = Get-Text $doc
    $dir = Split-Path -Parent $doc
    if (-not $dir) { $dir = "." }

    # 1) markdown 相对链接
    foreach ($m in [regex]::Matches($text, '\]\(([^)]+)\)')) {
        $target = $m.Groups[1].Value
        if ($target -match '^https?:' -or $target -match '^#' -or $target -eq '') { continue }
        $path = ($target -replace '#.*$', '')
        $full = Join-Path $dir $path
        $checkedLinks++
        if (-not (Test-Path $full)) {
            Write-Host "[链接失效] $doc -> $target"
            $problems++
        }
    }

    # 2) 跨文档引用 `xxx.md` §N
    foreach ($m in [regex]::Matches($text, '([A-Za-z_][A-Za-z0-9_]*\.md)`?\s*§(\d+)')) {
        $target = $m.Groups[1].Value
        $sec = $m.Groups[2].Value
        $path = Join-Path $dir $target
        if (-not (Test-Path $path)) { $path = Join-Path "docs" $target }
        $checkedRefs++
        if (-not (Test-Path $path)) {
            Write-Host "[引用文件不存在] $doc -> $target §$sec"
            $problems++
            continue
        }
        if (-not (Has-Section (Get-Text $path) $sec)) {
            Write-Host "[引用章节不存在] $doc -> $target §$sec"
            $problems++
        }
    }

    # 3) 裸 §N 自引用（排除已限定为 xxx.md §N 的，以及同一行里已有限定引用的"§2 / §8"写法）
    $ownNumbers = @()
    foreach ($line in ($text -split "`r?`n")) {
        if ($line -match '\.md`?\s*§\d+') { continue }   # 本行已限定到别的文件，后面的 §N 属于它
        foreach ($m in [regex]::Matches($line, '(?<!\.md)(?<!\.md`)\s§(\d+)')) {
            $ownNumbers += $m.Groups[1].Value
        }
    }
    foreach ($n in ($ownNumbers | Sort-Object -Unique)) {
        if (-not (Has-Section $text $n)) {
            Write-Host "[自引用章节不存在] $doc -> §$n"
            $problems++
        }
    }
}

Write-Host ""
Write-Host "检查完成：链接 $checkedLinks 条、跨文档引用 $checkedRefs 条，问题 $problems 条。"
if ($problems -eq 0) { exit 0 } else { exit 1 }
