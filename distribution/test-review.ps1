# Verify persisted comparison semantics without opening a game or touching any save.
param([string] $Adapter="$PSScriptRoot/../bin/Release/net9.0/AlphaDefectAdvisor.dll")
$ErrorActionPreference='Stop'
$asm=[Reflection.Assembly]::LoadFrom((Resolve-Path $Adapter).Path)
$type=$asm.GetType('AlphaDefectAdvisor.ReviewRow',$true)
function Check($scores,$pick,$auto,$count,$match) {
    $json=@{Act=1;Floor=2;Group='cards';Topic='';Model='test';Auto=$auto;Selected=$pick;Win=$null
            Options=@($scores|ForEach-Object {@{Name="card";Score=$_}})}|ConvertTo-Json -Depth 5
    $r=[System.Text.Json.JsonSerializer]::Deserialize($json,$type,[System.Text.Json.JsonSerializerOptions]::Default)
    if ($r.Counted -ne $count -or $r.Match -ne $match) {throw "Unexpected comparison $json"}
    $out=[System.Text.Json.JsonSerializer]::Serialize($r,$type,[System.Text.Json.JsonSerializerOptions]::Default)
    if ($out.Contains('"Counted"') -or $out.Contains('"Match"')) {throw 'Derived flags persisted'}
}
Check @(0.9,0.1) 0 $false $true $true
Check @(0.9,0.1) 1 $false $true $false
Check @(0.9,0.1) 0 $true $false $true
Check @(1) 0 $false $false $false
Check @(-1) 0 $false $false $false
Check @(0.45,0.45) 1 $false $true $true
Check @(0.4500001,0.45) 1 $false $true $true
Check @(0.4501,0.45) 1 $false $true $false
Check @(0.8,0.2) 2 $false $false $false
'PASS 9 review checks'
