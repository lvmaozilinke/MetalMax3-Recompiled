# Windows PowerShell may not expose Get-FileHash when launched by the batch wrapper.
function Get-MmfxDigest([string]$Path, [switch]$Rom) {
    $stream = [IO.File]::OpenRead((Resolve-Path -LiteralPath $Path).ProviderPath)
    try {
        $algorithm = if ($Rom) { [Security.Cryptography.SHA1]::Create() } else { [Security.Cryptography.SHA256]::Create() }
        try { return [BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-', '') }
        finally { $algorithm.Dispose() }
    } finally { $stream.Dispose() }
}

function Test-MmfxRom([string]$Path) {
    return (Get-MmfxDigest -Path $Path -Rom) -eq 'BAC7455BFDB8F350E3F36E6CC7DAAB0E035847E0'
}
