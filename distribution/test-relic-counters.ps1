# Exercise the shipped game getters without starting Godot or playing audio.
# Run in a fresh PowerShell process for each game branch.
param([Parameter(Mandatory)][string]$GameDir, [Parameter(Mandatory)][string]$Adapter)
$ErrorActionPreference = 'Stop'
foreach ($name in 'GodotSharp','0Harmony','sts2') {
    [void][Reflection.Assembly]::LoadFrom((Join-Path $GameDir "$name.dll"))
}
$mod = [Reflection.Assembly]::LoadFrom((Resolve-Path $Adapter).Path)
$flags = [Reflection.BindingFlags]'Instance,NonPublic,Public'
$static = [Reflection.BindingFlags]'Static,NonPublic'
$gate = $mod.GetType('AlphaDefectAdvisor.RelicCounterWait',$true).GetMethod('Any',$static)
$view = $mod.GetType('SpireHost.Driver.RunContext',$true).GetMethod('PlayersForView',$static)
function Blank([Type]$type) { [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($type) }
function SetField($obj,$name,$value) { $obj.GetType().GetField($name,$flags).SetValue($obj,$value) }
$party = [MegaCrit.Sts2.Core.Entities.Players.Player[]]::new(5)
for ($i=0; $i -lt $party.Length; $i++) {
    $party[$i] = Blank $party.GetType().GetElementType()
    SetField $party[$i] '_relics' ([Collections.Generic.List[MegaCrit.Sts2.Core.Models.RelicModel]]::new())
}
function Check([bool]$expected,[string]$stage,[int]$seat=0) {
    $argsForView = [object[]]::new(2)
    $argsForView[0]=$party
    $argsForView[1]=$seat
    $players=$view.Invoke($null,$argsForView)
    if ($gate.Invoke($null,(,$players)) -ne $expected) { throw "Wrong wait decision at $stage" }
}
Check $false 'empty inventory'
$club = Blank ([MegaCrit.Sts2.Core.Models.Relics.IronClub])
$nun = Blank ([MegaCrit.Sts2.Core.Models.Relics.Nunchaku])
$party[0].Relics.Add($club)
$party[4].Relics.Add($nun)
SetField $club '_cardsPlayed' 4
SetField $club '_isActivating' $true
if ($club.DisplayAmount -ne 4) { throw 'Expected transient 4' }
1..40 | ForEach-Object { Check $true "same visible 4, poll $_" }
SetField $nun '_isActivating' $true
SetField $nun '_attacksPlayed' 10
if ($nun.DisplayAmount -ne 10) { throw 'Expected transient 10' }
Check $true 'overlapping animations' 4
SetField $club '_isActivating' $false
if ($club.DisplayAmount -ne 0) { throw 'Expected settled 0' }
Check $false 'unencoded fifth player does not delay seat zero'
Check $true 'fifth player still sees their own animation' 4
SetField $nun '_isActivating' $false
Check $false 'both finished' 4
SetField $club '_isActivating' $true
SetField $club '_cardsPlayed' 5
Check $true 'another card during the flash' 4
SetField $club '_isActivating' $false
Check $false 'ready immediately after flash' 4
if ($club.DisplayAmount -ne 1) { throw 'Real progress after the flash must be preserved' }
'PASS transient 4/10, repeated polls, overlapping activations, seat filtering, settled 0 and 1'
