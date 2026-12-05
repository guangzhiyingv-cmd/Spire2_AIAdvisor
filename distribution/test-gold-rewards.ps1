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
