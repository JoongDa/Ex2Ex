# Run with PowerShell on .NET 10+ after the Release build.
$ErrorActionPreference = 'Stop'
$dll = Join-Path $PSScriptRoot '../GameHelper/bin/Release/net10.0-windows/win-x64/GameHelper.dll'
$asm=[Reflection.Assembly]::LoadFrom((Resolve-Path $dll).Path)
$t=$asm.GetType('GameHelper.Plugin.FrameMemo`2',$true).MakeGenericType([string],[string])
$flags=[Reflection.BindingFlags]'Instance,NonPublic,Public'
$memo=[Activator]::CreateInstance($t,$flags,$null,@(500),$null)
function Assert-CacheResult([string]$key,[int]$frame,[long]$now,[bool]$expected) {
 $values=[object[]]@($key,$frame,$now,$null)
 $ok=$t.GetMethod('TryGet',$flags).Invoke($memo,$values)
 if ($ok -ne $expected -or ($ok -and $values[3] -ne 'snapshot') -or (!$ok -and $null -ne $values[3])) {throw "Unexpected cache result for $key $frame $now"}
}
function Set-TestSnapshot {
 $t.GetMethod('Store',$flags).Invoke($memo,@('A',1,1000L,'snapshot'))
}
Assert-CacheResult A 1 1000 $false
Set-TestSnapshot
Assert-CacheResult A 1 1000 $true
Assert-CacheResult A 2 1499 $true
Assert-CacheResult A 3 1500 $false
Set-TestSnapshot
Assert-CacheResult B 2 1010 $false
Assert-CacheResult A 2 1011 $false
Set-TestSnapshot
Assert-CacheResult A 3 1100 $false
Set-TestSnapshot
$t.GetMethod('Clear',$flags).Invoke($memo,$null)
Assert-CacheResult A 2 1010 $false
'8 cache assertions passed'
