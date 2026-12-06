# PowerShell 7 on Windows. Uses the shipped archive and an isolated scratch directory.
param([Parameter(Mandatory)] [string] $Mod,[string] $Adapter="$PSScriptRoot/../bin/Release/net9.0/AlphaDefectAdvisor.dll")
$ErrorActionPreference='Stop'
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path $Adapter).Path)
$runtime=$assembly.GetType('AlphaDefectAdvisor.RuntimeFiles',$true)
$resolve=$runtime.GetMethod('Resolve',[Reflection.BindingFlags]'Static,NonPublic')
$probe=$assembly.GetType('AlphaDefectAdvisor.LocalChecks',$true).GetMethod('Probe',[Reflection.BindingFlags]'Static,NonPublic')
$result=$probe.DeclaringType.GetMethod('Result',[Reflection.BindingFlags]'Static,NonPublic')
$failed=$result.Invoke($null,@('worker.py',[Func[string]]{throw 'missing'}))
if($failed -notmatch '^worker\.py FAILED ' -or $failed.Contains('worker.py OK')){throw "ambiguous check: $failed"}
if($result.Invoke($null,@('worker.py',[Func[string]]{'found'})) -ne 'worker.py OK found'){throw 'success status'}
$archive=Join-Path $Mod 'runtime'
$hash=(Get-Content "$archive.sha256" -Raw).Trim()
$parent=[IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$leaf='AdvisorRuntimeTest-'+[guid]::NewGuid().ToString('N')
$root=Join-Path $parent $leaf
[void][IO.Directory]::CreateDirectory($root)
try {
    $primary=Join-Path $root '中文 路径'
    $local=Join-Path $root '备用'
    $marker=Join-Path $local "$hash.partial/leave.txt"
    [void][IO.Directory]::CreateDirectory((Split-Path $marker))
    [IO.File]::WriteAllText($marker,'preserve')
    [IO.File]::WriteAllText($primary,'simulate blocked primary')
    if($probe.Invoke($null,@([string]$local)) -notmatch 'OK'){throw 'probe'}
    $target=$resolve.Invoke($null,@([string]$primary,[string]$local,[string]$archive,$hash))
    if($target -ne (Join-Path $local $hash) -or (Get-Content $marker) -ne 'preserve'){throw 'fallback'}
    if($resolve.Invoke($null,@([string]$primary,[string]$local,[string]$archive,$hash)) -ne $target){throw 'reuse'}
    Rename-Item -LiteralPath (Join-Path $target 'python/python.exe') -NewName 'missing.exe'
    $repair=$resolve.Invoke($null,@([string]$primary,[string]$local,[string]$archive,$hash))
    if(!(Test-Path "$repair/python/python.exe") -or $repair -eq $target){throw 'incomplete runtime'}
    Rename-Item -LiteralPath (Join-Path $repair 'python/python.exe') -NewName 'held.exe'
    $fresh=$resolve.Invoke($null,@([string]$primary,[string]$local,[string]$archive,$hash))
    if(!(Test-Path "$repair/python/held.exe") -or !(Test-Path "$fresh/python/python.exe")){throw 'old repair slot disturbed'}
    if($resolve.Invoke($null,@([string]$primary,[string]$local,[string]$archive,$hash)) -ne $fresh){throw 'fresh slot not reused'}
    $caught=$false
    try{$resolve.Invoke($null,@([string]$primary,[string]$local,[string]$archive,('0'*64)))}catch{$caught=$_.Exception.ToString().Contains('integrity')}
    if(!$caught){throw 'bad digest accepted'}
    'PASS directory operations, fallback, legacy partial preservation, reuse, incomplete repair, checksum rejection'
} finally {
    $actual=(Resolve-Path -LiteralPath $root).Path
    if($actual -eq [IO.Path]::Combine($parent,$leaf) -and (Split-Path $actual -Leaf) -eq $leaf){
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}
