# PowerShell 7. The permission tests inspect the exact Windows request without elevating.
param([Parameter(Mandatory)][string]$GameDir,
      [string]$Adapter="$PSScriptRoot/../bin/Release/net9.0/AlphaDefectAdvisor.dll")
$ErrorActionPreference='Stop'
foreach ($name in 'GodotSharp','0Harmony','sts2') {
    [void][Reflection.Assembly]::LoadFrom((Join-Path $GameDir "$name.dll"))
}
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path $Adapter).Path)
$pin=$assembly.GetType('AlphaDefectAdvisor.RewardCheckpoint',$true).GetMethod('Pin',[Reflection.BindingFlags]'NonPublic,Static')
$consent=$assembly.GetType('AlphaDefectAdvisor.CacheConsent',$true)
$root=[IO.Path]::Combine([IO.Path]::GetTempPath(),'AdvisorPin-'+[guid]::NewGuid().ToString('N'))
$slot=Join-Path $root 'current_run.save'
$primary=Join-Path $root '中文 缓存'
$fallback=Join-Path $root 'local'
$coords=[ValueTuple[int,int][]]@([ValueTuple[int,int]]::new(2,3))
$run=@{start_time=42;current_act_index=0;players=@(@{gold=99});visited_map_coords=@(@{col=2;row=3})
    pre_finished_room=@{is_pre_finished=$true;encounter_id='ENCOUNTER.TEST'}}
function WriteRun { [IO.File]::WriteAllText($slot,($run|ConvertTo-Json -Compress -Depth 8)) }
function Pin { $pin.Invoke($null,@([string]$slot,[string[]]@($primary,$fallback),[long]42,0,$coords,'ENCOUNTER.TEST')) }
function Reject {
    try { $null=Pin } catch [System.Management.Automation.MethodInvocationException] {return}
    throw 'Accepted an unrelated or unverifiable checkpoint'
}
[void][IO.Directory]::CreateDirectory($root)
try {
    WriteRun
    $first=Pin
    $original=[IO.File]::ReadAllBytes($slot)
    $hash=(Get-FileHash $slot).Hash
    if ((Get-FileHash $first).Hash -ne $hash -or (Pin) -ne $first) {throw 'readback/reuse'}
    $legacy=Join-Path (Split-Path $first) 'untouched.save'
    [IO.File]::WriteAllText($legacy,'legacy')
    $run.players[0].gold=150;WriteRun
    [IO.File]::WriteAllText("$first.tmp",'interrupted')
    if ((Pin) -ne $first -or (Get-FileHash $first).Hash -ne (Get-FileHash $slot).Hash) {throw 'replacement'}
    for ($i=0;$i -lt 100;$i++) {
        $run.players[0].gold=$i;WriteRun
        if ((Pin) -ne $first) {throw 'unexpected destination'}
    }
    if (@(Get-ChildItem $primary -File -Recurse).Count -ne 2 -or
        [IO.File]::ReadAllText($legacy) -ne 'legacy') {throw 'unbounded retention or unrelated cleanup'}
    $before=(Get-FileHash $first).Hash
    if ($IsWindows) {
        $lock=[IO.File]::Open($first,'Open','Read','Read')
        try {
            [IO.File]::WriteAllBytes($slot,$original)
            # Force a different valid submission while the old copy cannot be replaced.
            $run.players[0].gold=321;WriteRun
            $backup=Pin
            if (!$backup.StartsWith($fallback) -or (Get-FileHash $first).Hash -ne $before) {throw 'locked primary'}
            $other=[IO.File]::Open($backup,'Open','Read','Read')
            try {
                $run.players[0].gold=322;WriteRun;Reject
                if ((Get-FileHash $first).Hash -ne $before) {throw 'previous checkpoint lost'}
            } finally {$other.Dispose()}
        } finally {$lock.Dispose()}
        if ((Pin) -ne $first -or (Test-Path $backup)) {throw 'fallback not retired'}
    }
    $otherSlot=Join-Path $root 'other-profile.save'
    [IO.File]::WriteAllBytes($otherSlot,$original)
    $otherPin=$pin.Invoke($null,@([string]$otherSlot,[string[]]@($primary,$fallback),[long]42,0,$coords,'ENCOUNTER.TEST'))
    if ($otherPin -eq $first -or !(Test-Path $first)) {throw 'slot collision'}
    $run.start_time=99;WriteRun;Reject;$run.start_time=42
    $run.current_act_index=1;WriteRun;Reject;$run.current_act_index=0
    $run.visited_map_coords[0].row=8;WriteRun;Reject;$run.visited_map_coords[0].row=3
    $run.players+=@{gold=0};WriteRun;Reject;$run.players=@(@{gold=99})
    $run.pre_finished_room.is_pre_finished=$false;WriteRun;Reject;$run.pre_finished_room.is_pre_finished=$true
    $run.pre_finished_room.encounter_id='ENCOUNTER.OTHER';WriteRun;Reject
    $run.pre_finished_room.encounter_id='ENCOUNTER.TEST';WriteRun
    [IO.File]::WriteAllBytes($slot,$original)
    [IO.File]::WriteAllText($first,'broken')
    if ((Pin) -ne $first -or (Get-FileHash $first).Hash -ne $hash) {throw 'repair damaged copy'}
    [IO.File]::WriteAllText($slot,'incomplete');Reject
    if ((Get-FileHash $first).Hash -ne $hash -or (Get-FileHash $otherPin).Hash -ne $hash) {throw 'lost copy'}
    'PASS 100 rotations, interrupted staging, reuse, locked files, fallback cleanup, slot isolation, bad input, preservation'
    if ($IsWindows) {
        $sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        $cmd=$consent.GetMethod('Grant',[Reflection.BindingFlags]'NonPublic,Static').Invoke($null,@([string]$primary,[string]$sid))
        if (!$cmd.UseShellExecute -or $cmd.Verb -ne 'runas' -or
            $cmd.FileName -ne (Join-Path ([Environment]::SystemDirectory) 'icacls.exe') -or
            ($cmd.ArgumentList -join '|') -ne "$primary|/grant|*$($sid):(OI)(CI)M|/L") {throw 'grant scope'}
        $safe=$consent.GetMethod('SafeDirectory',[Reflection.BindingFlags]'NonPublic,Static')
        if (!$safe.Invoke($null,@([string]$primary)) -or $safe.Invoke($null,@('relative'))) {throw 'path guard'}
        $link=Join-Path $root 'redirect'
        [void](New-Item -ItemType Junction -Path $link -Target $primary)
        try {if ($safe.Invoke($null,@([string]$link))) {throw 'accepted a junction'}}
        finally {[IO.Directory]::Delete($link)}
        'PASS Windows request scope, current SID, local directory and junction checks (no UAC invoked)'
    }
} finally {
    $actual=(Resolve-Path -LiteralPath $root).Path
    if ($actual -eq $root -and (Split-Path $actual -Leaf) -match '^AdvisorPin-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}
