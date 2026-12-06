# Run once per game version in a fresh PowerShell 7.5+ process after building.
param(
    [Parameter(Mandatory)] [string] $GameDir,
    [string] $Adapter = "$PSScriptRoot/../bin/Release/net9.0/AlphaDefectAdvisor.dll"
)
$ErrorActionPreference = 'Stop'
foreach ($name in 'GodotSharp', '0Harmony', 'sts2') {
    [void][Reflection.Assembly]::LoadFrom((Join-Path $GameDir "$name.dll"))
}
$mod = [Reflection.Assembly]::LoadFrom((Resolve-Path $Adapter).Path)
$pick = $mod.GetType('AlphaDefectAdvisor.Controller').GetMethod('GoldIndex', [Reflection.BindingFlags]'Static,NonPublic')
# Only type identity matters. No game scene or reward initialization is needed.
$gold = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([MegaCrit.Sts2.Core.Rewards.GoldReward])
function Add-Choice($decision, $kind, $target) {
    $choice = [Sts2Headless.Choice]::new('30金币', $null)
    $choice.Kind = $kind
    $choice.A = $target
    $decision.Choices.Add($choice)
}
function Check($decision, $expected) {
    $actual = $pick.Invoke($null, @($decision))
    if ($actual -ne $expected) { throw "Expected [$expected], got [$actual]" }
}
$rewards = [Sts2Headless.Decision]::new('Rewards')
Add-Choice $rewards Leave $null
Add-Choice $rewards TakeReward ([object]::new())
Check $rewards $null
Add-Choice $rewards TakeReward $gold
Add-Choice $rewards TakeReward $gold
Check $rewards 2
$rewards.Choices.RemoveAt(2)
Check $rewards 2
$rewards.Choices.RemoveAt(2)
Check $rewards $null
$rewards.Choices.Clear()
Add-Choice $rewards TakeReward $gold
Check $rewards 0
$gold.ParentRewardSet = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($gold.GetType().GetProperty('ParentRewardSet').PropertyType)
Check $rewards $null
$gold.ParentRewardSet = $null
Add-Choice $rewards Leave $null
Check $rewards 0
foreach ($kind in 'Event', 'Shop', 'CardReward') {
    $other = [Sts2Headless.Decision]::new($kind)
    Add-Choice $other TakeReward $gold
    Check $other $null
}
'Gold reward priority tests passed'

# A disabled button can still be resolving. The controller consults the set,
# so the pending reward must keep its place until SuccessfullySelected is true.
$next = $mod.GetType('AlphaDefectAdvisor.Screens').GetMethod('NextCombatReward', [Reflection.BindingFlags]'Static,NonPublic')
$relic = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([MegaCrit.Sts2.Core.Rewards.RelicReward])
$card = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([MegaCrit.Sts2.Core.Rewards.CardReward])
$second = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($gold.GetType())
$items = [MegaCrit.Sts2.Core.Rewards.Reward[]]@($card,$relic,$gold,$second)
function ExpectNext($expected, [bool]$takeGold=$true, [bool]$takeRelics=$true) {
    $argsForCall = [object[]]::new(3)
    $argsForCall[0]=$items
    $argsForCall[1]=$takeGold
    $argsForCall[2]=$takeRelics
    if (![object]::ReferenceEquals($expected,$next.Invoke($null,$argsForCall))) {
        throw 'Wrong automatic reward or cards released too early'
    }
}
$completed = [MegaCrit.Sts2.Core.Rewards.Reward].GetProperty('SuccessfullySelected')
ExpectNext $gold
ExpectNext $gold
ExpectNext $relic $false $true
ExpectNext $null $false $false
$completed.SetValue($gold,$true)
ExpectNext $second
$completed.SetValue($second,$true)
ExpectNext $relic
ExpectNext $null $true $false
$relic.ParentRewardSet = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($relic.GetType().GetProperty('ParentRewardSet').PropertyType)
ExpectNext $null
$relic.ParentRewardSet = $null
$completed.SetValue($relic,$true)
ExpectNext $null
'PASS gold before relics, multiple payouts, completion, opt-outs and linked choices'
