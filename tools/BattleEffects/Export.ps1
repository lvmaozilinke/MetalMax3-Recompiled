param([string]$Rom = "$PSScriptRoot/../../dist/data/mm3.nds",
      [string]$Output = "$PSScriptRoot/../../build/battle-effects-v2")
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Files.ps1')
if (-not (Test-MmfxRom $Rom)) { throw 'Expected MM3 Chinese merged ROM' }
if (Test-Path -LiteralPath $Output) { throw 'Choose a new -Output directory to preserve existing edits' }
$r = [IO.BinaryReader]::new([IO.File]::OpenRead((Resolve-Path -LiteralPath $Rom).Path))
function Read-RomDirectory([int]$id, [string]$prefix) {
    $r.BaseStream.Position = $fnt + 8 * $id
    $offset = $r.ReadUInt32()
    $file = $r.ReadUInt16()
    $r.BaseStream.Position = $fnt + $offset
    while ($tag = $r.ReadByte()) {
        $name = [Text.Encoding]::ASCII.GetString($r.ReadBytes($tag -band 127))
        if ($tag -band 128) {
            $child = $r.ReadUInt16() -band 4095
            $resume = $r.BaseStream.Position
            Read-RomDirectory $child "$prefix$name/"
            $r.BaseStream.Position = $resume
        } else {
            if ($prefix -like 'Battle/*') { [pscustomobject]@{Path="$prefix$name"; Id=$file} }
            $file++
        }
    }
}
try {
    $r.BaseStream.Position = 64
    $fnt = $r.ReadUInt32()
    $r.BaseStream.Position = 72
    $fat = $r.ReadUInt32()
    $rows = foreach ($entry in Read-RomDirectory 0 '') {
        if ($entry.Path -notmatch '^Battle/(effect(/tex)?|PC(/BPC[0-9]+)?)/pack_data\.pak$') { continue }
        $r.BaseStream.Position = $fat + 8 * $entry.Id
        $start = $r.ReadUInt32()
        $end = $r.ReadUInt32()
        $r.BaseStream.Position = $start
        $d = $r.ReadBytes($end - $start)
        $dir = $entry.Path.Substring(0,$entry.Path.LastIndexOf('/'))
        $dest = [IO.Directory]::CreateDirectory((Join-Path $Output $dir)).FullName
        $count = [BitConverter]::ToUInt16($d,0)
        $table = [BitConverter]::ToUInt16($d,2)
        [IO.File]::WriteAllBytes((Join-Path $dest "index.pak"),[byte[]]$d[0..($table+8*$count-1)])
        for ($i=0; $i -lt $count; $i++) {
            $size = [BitConverter]::ToUInt32($d,$table+8*$i)
            $pos = [BitConverter]::ToUInt32($d,$table+8*$i+4)
            if ($pos+$size -gt $d.Length) { throw "Bad member $i in $dir" }
            $bytes = [byte[]]::new($size)
            [Array]::Copy($d,$pos,$bytes,0,$size)
            $file = '{0:D3}.bin' -f $i
            [IO.File]::WriteAllBytes((Join-Path $dest $file),$bytes)
            [pscustomobject]@{File="$dir/$file"; Archive=$entry.Path; Index=$i; RomOffset=$start+$pos; Size=$size; Header=[BitConverter]::ToString($bytes,0,[math]::Min(16,$size))}
        }
    }
} finally { $r.Dispose() }

$rows | Export-Csv (Join-Path $Output "manifest.csv") -NoTypeInformation -Encoding UTF8
