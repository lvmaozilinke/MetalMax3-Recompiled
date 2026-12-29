param(
    [Parameter(Mandatory)][string]$Destination,
    [Parameter(Mandatory)][string]$Rom,
    [switch]$Rebuild
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Files.ps1')
$tools = Split-Path $PSScriptRoot -Parent
$root = Split-Path $tools -Parent
$prebuilt = Join-Path $tools 'MMFX.html'
$target = Join-Path $Destination 'MMFX.html'
$assets = Join-Path $root 'build\battle-effects-v2'
$builder = Join-Path $PSScriptRoot 'build_editor.py'

function Test-MmfxEditor([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
    $page = [IO.File]::ReadAllText($Path)
    return $page.Contains('id="spriteFiles"') -and $page.Contains('id="alsoRoles"') -and
        $page.Contains('data:image/png;base64,') -and -not $page.Contains('/*ACTORS*/[]')
}

$inputs = @(Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object { $_.Extension -in '.html','.js','.py' })
$inputs += Get-Item -LiteralPath (Join-Path $root 'src\host\Experimental\SoldierTrial\Skills.csv'),(Join-Path $tools 'export_battle_3d_tex.py')
$ready = Test-MmfxEditor $prebuilt
$source = $prebuilt
if ($Rebuild -or -not $ready -or ($inputs.LastWriteTimeUtc -gt (Get-Item -LiteralPath $prebuilt).LastWriteTimeUtc)) {
    $python = $null
    $candidates = @(
        (Get-Command python.exe,py.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source)
        (Join-Path $env:USERPROFILE '.cache\codex-runtimes\codex-primary-runtime\dependencies\python\python.exe')
        (Join-Path $env:USERPROFILE '.dsh\dsh-runtimes\dsh-primary-runtime\dependencies\python\python.exe')
    )
    foreach ($exe in $candidates) {
        if ($exe -like '*\Microsoft\WindowsApps\*' -or -not (Test-Path -LiteralPath $exe)) { continue }
        & $exe -c 'import importlib.util,sys; sys.exit(importlib.util.find_spec(sys.argv[1]) is None)' PIL
        if ($LASTEXITCODE -eq 0) { $python = $exe; break }
    }
    if ($python) {
        if (-not (Test-Path -LiteralPath $assets)) {
            & (Join-Path $PSScriptRoot 'Export.ps1') -Rom $Rom -Output $assets
        }
        $source = Join-Path $root 'build\MMFX.html'
        & $python $builder --output $source
        if ($LASTEXITCODE -ne 0) { throw 'MMFX build failed.' }
    } elseif ($ready -and -not $Rebuild) {
        Write-Warning 'Python + Pillow unavailable. Using the bundled MMFX editor.'
    } else {
        throw 'MMFX requires Python 3 + Pillow or a complete tools\MMFX.html.'
    }
}
if (-not (Test-MmfxEditor $source)) { throw "Incomplete MMFX editor: $source" }
New-Item -ItemType Directory -Force -Path (Join-Path $Destination 'data\battle_effects') | Out-Null
Copy-Item -LiteralPath $source -Destination $target -Force
if ((Get-MmfxDigest $source) -ne (Get-MmfxDigest $target)) {
    throw "MMFX verification failed: $target"
}
Write-Host "  MMFX: $source -> $target"
