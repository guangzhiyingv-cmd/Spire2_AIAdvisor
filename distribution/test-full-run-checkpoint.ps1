# Pass a single-player game checkpoint. Only the isolated copy below is changed.
param([Parameter(Mandatory)][string]$Adapter,[Parameter(Mandatory)][string]$Sample)
$ErrorActionPreference='Stop'
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path $Adapter).Path)
$type=$assembly.GetType('AlphaDefectAdvisor.PendingCheckpoint',$true)
$flags=[Reflection.BindingFlags]'NonPublic,Instance'
$ctor=$type.GetConstructors($flags)[0]
$bytes=[IO.File]::ReadAllBytes((Resolve-Path $Sample).Path)
$data=[Text.Encoding]::UTF8.GetString($bytes)|ConvertFrom-Json
if($data.players.Count -ne 1 -or !$data.start_time){throw 'Need a solo run sample'}
$route=[ValueTuple[int,int][]]@($data.visited_map_coords|ForEach-Object{[ValueTuple[int,int]]::new($_.col,$_.row)})
$dir=[IO.Directory]::CreateTempSubdirectory('AdvisorFullRun-')
$path=Join-Path $dir.FullName 'current_run.save'
$roots=[string[]]@("$dir/cache","$dir/local")
function OpenJournal { $ctor.Invoke(@([string]$path,[string[]]$roots,[Action[string]]{param($line) Write-Verbose $line})) }
function Recover { $type.GetMethod('Recover',$flags).Invoke((OpenJournal),@($null,$false,$false)) }
function Seed {
    $ok=$type.GetMethod('SeedPilot',$flags).Invoke((OpenJournal),@([long]$data.start_time,[int]$data.current_act_index,$route))
    if(!$ok){throw 'Could not seed the checked checkpoint'}
}
try {
    [IO.File]::WriteAllBytes($path,$bytes)
    Seed
    $original=(Get-FileHash $path).Hash
    if((Recover).State -ne 'None'){throw 'Healthy checkpoint was replaced'}
    $json=[Text.Encoding]::UTF8.GetString($bytes).TrimEnd()
    $partial=[Text.Encoding]::UTF8.GetBytes($json.Substring(0,$json.Length-1))
    [IO.File]::WriteAllBytes($path,$partial)
    if((Recover).State -ne 'Restored' -or (Get-FileHash $path).Hash -ne $original){throw 'Truncation recovery failed'}
    if((Get-FileHash "$path.advisor-previous").Hash -ne [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($partial))){throw 'Original not preserved'}
    $other=[Text.Encoding]::UTF8.GetBytes($json+" ")
    if([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($other)) -eq $original){$other=[Text.Encoding]::UTF8.GetBytes($json+"  ")}
    [IO.File]::WriteAllBytes($path,$other)
    if((Recover).State -ne 'None' -or (Get-FileHash $path).Hash -eq $original){throw 'Intact external change overwritten'}
    [IO.File]::WriteAllBytes($path,$bytes)
    Seed
    [IO.File]::WriteAllBytes($path,[byte[]]$bytes[0..31])
    if((Recover).State -ne 'Conflict' -or (Get-Item $path).Length -ne 32){throw 'Ambiguous damage was overwritten'}
    "PASS compiled full-run recovery, byte comparison, external save and conflict ($($bytes.Length) bytes)"
} finally {
    if($dir.Parent.FullName.TrimEnd('\','/') -eq [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\','/') -and $dir.Name.StartsWith('AdvisorFullRun-')){
        Remove-Item -LiteralPath $dir.FullName -Recurse -Force
    }
}
