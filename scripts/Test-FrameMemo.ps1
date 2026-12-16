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

# Sparse closed-backpack reads use a fixed frame token while retaining a hard deadline.
$memo = [Activator]::CreateInstance($t,$flags,$null,@(500),$null)
$t.GetMethod('Store',$flags).Invoke($memo,@('A',0,1000L,'snapshot'))
Assert-CacheResult A 0 1499 $true
Assert-CacheResult A 0 1500 $false
$memo = [Activator]::CreateInstance($t,$flags,$null,@(150),$null)
Set-TestSnapshot
Assert-CacheResult A 2 1149 $true
Assert-CacheResult A 3 1150 $false
Set-TestSnapshot
Assert-CacheResult B 2 1001 $false

$service = $asm.GetType('GameHelper.Plugin.GameItemData',$true)
$reader = [Activator]::CreateInstance($service,$true)
$prepare = $service.GetMethod('PrepareStash',$flags)
$until = $service.GetField('stashUntil',$flags)
function Assert-StashDeadline([long]$now,[long]$cell,[long]$expected) {
    $null = $prepare.Invoke($reader,[object[]]@([IntPtr[]]@([IntPtr]$cell),$now))
    if ($until.GetValue($reader) -ne $expected) { throw "Stale stash deadline at $now" }
}
Assert-StashDeadline 1000 10 1150
Assert-StashDeadline 1149 10 1150
Assert-StashDeadline 1150 10 1300
Assert-StashDeadline 1151 20 1301
$source = $asm.GetType('GameHelper.Plugin.ItemSource',$true)
$invalidate = $service.GetMethod('Invalidate',$flags)
$null = $invalidate.Invoke($reader,@([Enum]::Parse($source,'Backpack')))
Assert-StashDeadline 1152 20 1301
$null = $invalidate.Invoke($reader,@([Enum]::Parse($source,'Stash')))
Assert-StashDeadline 1153 20 1303
'11 inventory and stash cache assertions passed'
