# PowerShell 7.5+. Exercise the compact reader in memory, without a game profile.
param([string]$Adapter="$PSScriptRoot/../bin/Release/net9.0/AlphaDefectAdvisor.dll")
$ErrorActionPreference='Stop'
$asm=[Reflection.Assembly]::LoadFrom((Resolve-Path $Adapter).Path)
$extract=$asm.GetType('AlphaDefectAdvisor.RuntimeArchive',$true).GetMethod('Extract',[Reflection.BindingFlags]'Static,NonPublic')
$root=Join-Path ([IO.Path]::GetTempPath()) ('AdvisorArchive-'+[guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
function Check([string]$name,[long]$size,[int]$count,[bool]$accept,[bool]$link=$false) {
    $out=Join-Path $root ([guid]::NewGuid().ToString('N'))
    $data=[IO.MemoryStream]::new()
    $data.Write([Text.Encoding]::ASCII.GetBytes('SCTARBR1'))
    $data.Write([BitConverter]::GetBytes($size))
    $data.Write([BitConverter]::GetBytes($count))
    $br=[IO.Compression.BrotliStream]::new($data,[IO.Compression.CompressionLevel]::Fastest,$true)
    $tar=[System.Formats.Tar.TarWriter]::new($br)
    $entry=[System.Formats.Tar.UstarTarEntry]::new($(if($link){'SymbolicLink'}else{'RegularFile'}),$name)
    if ($link) {$entry.LinkName='../escape'} else {$entry.DataStream=[IO.MemoryStream]::new([byte[]](1,2,3))}
    $tar.WriteEntry($entry)
    $tar.Dispose()
    $ok=$true
    try {$extract.Invoke($null,@($data,[string]$out))}
    catch [System.Management.Automation.MethodInvocationException] {
        if ($_.Exception.GetBaseException() -isnot [IO.InvalidDataException]) {throw}
        $ok=$false
    } finally {$data.Dispose()}
    if ($accept -ne $ok) {throw "unexpected extraction result for $name ($size/$count)"}
    if ($ok -and ([IO.File]::ReadAllBytes((Join-Path $out $name)) -join ',') -ne '1,2,3') {throw 'wrong content'}
}
try {
    Check 'python/Lib/test.py' 3 1 $true
    Check '../escape' 3 1 $false
    Check 'python/..\escape' 3 1 $false
    Check 'python/test:stream' 3 1 $false
    Check 'python/link' 0 1 $false $true
    Check 'python/short' 4 1 $false
    Check 'python/long' 2 1 $false
    Check 'python/missing' 3 2 $false
    Check 'python/extra' 3 0 $false
    if (Test-Path "$root/escape") {throw 'escaped extraction directory'}
    'PASS compact archive round trip, path/link rejection, length and count checks'
} finally {
    $actual=(Resolve-Path -LiteralPath $root).Path
    if ($actual -eq $root -and (Split-Path $actual -Leaf) -match '^AdvisorArchive-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}
