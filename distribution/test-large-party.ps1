# Isolated encoder test. Uses synthetic players and the game's empty combat history.
param(
    [Parameter(Mandatory)] [string] $GameDir,
    [string] $Adapter = "$PSScriptRoot/../bin/Release/net9.0/AlphaDefectAdvisor.dll"
)
$ErrorActionPreference = 'Stop'
foreach ($name in 'GodotSharp', '0Harmony', 'sts2') {
    [void][Reflection.Assembly]::LoadFrom((Join-Path $GameDir "$name.dll"))
}
$mod = [Reflection.Assembly]::LoadFrom((Resolve-Path $Adapter).Path)
$flags = [Reflection.BindingFlags]'Instance,NonPublic,Public'
$runType = [MegaCrit.Sts2.Core.Runs.RunState]
$playerType = [MegaCrit.Sts2.Core.Entities.Players.Player]
$contextType = $mod.GetType('SpireHost.Driver.RunContext', $true)
$encoderType = $mod.GetType('SpireHost.Obs.Encoding.ObsEncoder', $true)
$encoder = [Activator]::CreateInstance($encoderType, [object[]]@($null,$null))
$select = $contextType.GetMethod('SelectView',$flags)
$reverse = $contextType.GetMethod('GameSeat',$flags)
$seatOf = $encoderType.GetMethod('SeatOf',$flags)
$cases = 0
foreach ($size in 1,2,3,4,5,6,8,12) {
    $run = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($runType)
    $players = [Collections.Generic.List[MegaCrit.Sts2.Core.Entities.Players.Player]]::new()
    for ($i=0; $i -lt $size; $i++) {
        $player = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($playerType)
        $playerType.GetField('<NetId>k__BackingField',$flags).SetValue($player,[uint64]($i+10))
        $players.Add($player)
    }
    $original = $players.ToArray()
    $runType.GetField('_players',$flags).SetValue($run,$players)
    $ctx = [Activator]::CreateInstance($contextType,[object[]]@($run))
    for ($local=0; $local -lt $size; $local++) {
        $seat = $select.Invoke($ctx,@($run.GetPlayerSlotIndex($players[$local])))
        $view = $contextType.GetProperty('ModelPlayers',$flags).GetValue($ctx)
        if ($view.Count -ne [Math]::Min(4,$size) -or ![object]::ReferenceEquals($view[$seat],$original[$local])) {
            throw "Wrong viewer for size=$size local=$local"
        }
        $targets = @($contextType.GetMethod('MendTargets',$flags).Invoke($ctx,@($seat)) | ForEach-Object { $_ })
        if ($targets.Count -ne $view.Count-1 -or ($targets | Sort-Object -Unique).Count -ne $targets.Count) {
            throw "Missing or duplicate MEND target for size=$size local=$local"
        }
        foreach ($target in $targets) {
            if ($target -lt 0 -or $target -ge $view.Count -or $target -eq $seat -or
                $reverse.Invoke($ctx,@([int]$target)) -eq $local) { throw 'Invalid MEND target' }
        }
        $encoderType.GetMethod('Begin',$flags).Invoke($encoder,@($ctx,$null))
        if ($encoderType.GetField('_nSeats',$flags).GetValue($encoder) -ne $view.Count) { throw 'Wrong encoded seat count' }
        # This is the actual encoder method which threw "more than 4 seats".
        $encoderType.GetMethod('CountHistory',$flags).Invoke($encoder,@())
        for ($i=0; $i -lt $size; $i++) {
            if (![object]::ReferenceEquals($run.Players[$i],$original[$i])) { throw 'Game roster changed' }
            $mapped = $seatOf.Invoke($encoder,@($original[$i]))
            $expected = if ($i -eq $local) { [Math]::Min(3,$local) }
                elseif ($i -lt 3 -or ($i -eq 3 -and $local -lt 4)) { $i } else { -1 }
            if ($mapped -ne $expected) { throw "Incorrect seat for player $i" }
            if ($mapped -ge 0 -and $reverse.Invoke($ctx,@($mapped)) -ne $i) { throw 'Incorrect game index' }
        }
        $cases++
    }
}
"Passed $cases player views, including the original combat history check"
