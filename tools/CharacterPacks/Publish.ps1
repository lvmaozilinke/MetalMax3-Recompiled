param([string]$Destination,[string]$Rom)
$ErrorActionPreference = "Stop"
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
if (!$python) { throw 'MMCHAR requires Python 3 and Pillow' }
& $python (Join-Path $PSScriptRoot 'build_editor.py') $Rom (Join-Path $Destination 'MMCHAR.html')
if ($LASTEXITCODE -ne 0) { throw 'MMCHAR export failed' }
[IO.Directory]::CreateDirectory((Join-Path $Destination 'data\character_packs')) | Out-Null
