# Run in a fresh PowerShell 7.5+ process for each adapter. Only synthetic files are written.
param(
    [string] $Adapter = "$PSScriptRoot/../bin/Release/net9.0/AlphaDefectAdvisor.dll",
    [string] $Sample
)
$ErrorActionPreference = 'Stop'
$mod = [Reflection.Assembly]::LoadFrom((Resolve-Path $Adapter).Path)
$node = $mod.GetType('AlphaDefectAdvisor.SaveNode', $true)
$tracker = $mod.GetType('AlphaDefectAdvisor.SaveProgress', $true)
$p = [Activator]::CreateInstance($tracker)
function Assert-State($warn, $ok) {
    if ($p.Warning -ne $warn -or $p.Confirmed -ne $ok) {
        throw "Unexpected state at $($p.Current): warning=$($p.Warning), confirmed=$($p.Confirmed)"
    }
}
$a = [Activator]::CreateInstance($node, [object[]]@([long]123,0,1,3,0))
$b = [Activator]::CreateInstance($node, [object[]]@([long]123,0,2,4,1))
$c = [Activator]::CreateInstance($node, [object[]]@([long]123,0,3,4,2))
$nextAct = [Activator]::CreateInstance($node, [object[]]@([long]123,1,1,3,0))
$otherRun = [Activator]::CreateInstance($node, [object[]]@([long]456,0,1,3,0))
$tmp = [IO.Path]::GetTempFileName()
try {
    [IO.File]::WriteAllText($tmp, '{"start_time":123,"current_act_index":0,"visited_map_coords":[{"col":3,"row":0},{"col":4,"row":1}]}')
    $hash = (Get-FileHash $tmp).Hash
    if ($node::Read($tmp).Item1 -ne $b -or (Get-FileHash $tmp).Hash -ne $hash) { throw 'Save read failed' }
    foreach ($bad in '{', '{}', '{"visited_map_coords":[]}') {
        [IO.File]::WriteAllText($tmp, $bad)
        if ($null -ne $node::Read($tmp).Item1) { throw 'Invalid file accepted' }
    }
} finally { [IO.File]::Delete($tmp) }
if ($null -ne $node::Read($tmp).Item1) { throw 'Missing file accepted' }
if ($Sample -and $null -eq $node::Read((Resolve-Path $Sample).Path).Item1) { throw 'Sample did not parse' }

$null = $p.Enter($a)
$p.Check($otherRun,$true)
Assert-State $false $false
if ($p.Enter($a)) { throw 'Repeated room counted twice' }
$p.Check($null,$true)
Assert-State $false $false
$null = $p.Enter($b)
$p.Check($null,$false)
Assert-State $false $false
$p.Check($null,$true)
Assert-State $true $false
$p.Check($b,$true)
Assert-State $false $true
$null = $p.Enter($c)
$p.Check($b,$true)
Assert-State $false $false
$null = $p.Enter($nextAct)
$p.Check($b,$true)
Assert-State $true $false
$p.Check($c,$true)
Assert-State $false $false
$p.Check($nextAct,$true)
Assert-State $false $true
$null = $p.Enter($a)
$p.Check($null,$true)
Assert-State $false $false
$null = $p.Enter($b)
$p.Check([Activator]::CreateInstance($node, [object[]]@([long]123,0,2,5,1)),$true)
Assert-State $true $false
$null = $p.Enter($otherRun)
Assert-State $false $false
'Save monitor tests passed'
