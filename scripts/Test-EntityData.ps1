# Run in a clean PowerShell 7.6+ process after the full Release build.
$ErrorActionPreference = 'Stop'
$bin = Join-Path $PSScriptRoot '../GameHelper/bin/Release/net10.0-windows/win-x64'
$null = [Reflection.Assembly]::LoadFrom((Resolve-Path "$bin/GameOffsets.dll").Path)
$asm = [Reflection.Assembly]::LoadFrom((Resolve-Path "$bin/GameHelper.dll").Path)
$trial = $asm.GetType('GameHelper.Plugin.Trial.TrialData',$true)
foreach ($row in (Get-Content "$PSScriptRoot/../GameHelper/Data/WorldAreaNames.tsv")) {
    $id,$name = $row -split "\t",2
    if ($trial::IsTrialArea($id) -ne ($name -eq 'Trial of the Sekhemas')) { throw "Area mismatch $id" }
}
if ($trial::IsTrialArea('') -or $trial::IsTrialArea('Sanctum_Fake')) { throw 'Invalid area' }
$type = $asm.GetType('GameHelper.Plugin.EntityData',$true)
$instance = [Activator]::CreateInstance($type,$true)
$flags = [Reflection.BindingFlags]'NonPublic,Instance,Static'
$begin = $type.GetMethod('BeginFrame',$flags)
$find = $type.GetMethod('Lookup',$flags)
$map = [Activator]::CreateInstance($find.GetParameters()[0].ParameterType)
$keyType,$entityType = $map.GetType().GetGenericArguments()
$key = [Activator]::CreateInstance($keyType)
$key.id = 123
$entity = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($entityType)
$entityType.GetProperty('Id').SetValue($entity,[uint32]123)
$null = $map.TryAdd($key,$entity)
if (![object]::ReferenceEquals($entity,$find.Invoke($null,@($map,[uint32]123)))) { throw 'ID lookup' }
if ($null -ne $find.Invoke($null,@($map,[uint32]124))) { throw 'Missing ID' }
function Assert-EntityCount([int]$frame,[long]$processId,[string]$area,[int]$expected) {
    $null = $begin.Invoke($instance,@($frame,$processId,[IntPtr]1,$area,$map))
    if ($type.GetField('awake',$flags).GetValue($instance).Count -ne $expected) { throw "Frame $frame" }
}
Assert-EntityCount 1 10 A 1
$map.Clear()
Assert-EntityCount 1 10 A 1
Assert-EntityCount 2 10 A 0
$null = $map.TryAdd($key,$entity)
Assert-EntityCount 2 10 B 1
$map.Clear()
Assert-EntityCount 2 11 B 0
Write-Output 'PASS trial area list, ID lookup, shared frame, frame/area/process invalidation'
