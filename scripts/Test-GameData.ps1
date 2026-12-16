#requires -Version 7.6
param([string]$Tables)
$ErrorActionPreference = 'Stop'
$bin = (Resolve-Path "$PSScriptRoot/../GameHelper/bin/Release/net10.0-windows/win-x64").Path
$temp = [IO.Directory]::CreateTempSubdirectory('gamedata-test-').FullName
$old = [AppContext]::GetData('APP_CONTEXT_BASE_DIRECTORY')
try {
    Copy-Item -LiteralPath "$bin/GameData" -Destination $temp -Recurse
    [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$temp)
    $null = [Reflection.Assembly]::LoadFrom("$bin/GameHelper.dll")
    $db = [GameHelper.GameData.ModDatabase]
    $flags = [Reflection.BindingFlags]'Static,NonPublic'
    if ($db.GetField('Cache',$flags).GetValue($null) -ne (Join-Path $temp 'configs/GameData')) { throw 'Fixture path' }
    if ($db::Waystone('MapMonsterDamageAsFire3').Id -ne 'MapMonsterDamageAsFire' -or
        !$db::Equipment.Ready -or $db::AllJewelMods.Count -lt 600 -or $db::AllTabletMods.Count -lt 80) { throw 'Bundled data' }
    Write-Output 'PASS bundled maps, tablets, jewels and equipment'
    if ($Tables) {
        $source = (Resolve-Path $Tables).Path
        $method = $db.GetMethod('Update',$flags)
        function Invoke-GameDataUpdate([bool]$force) {
            $null = $method.Invoke($null,[object[]]@($source,$force)).GetAwaiter().GetResult()
        }
        $watch = $db.GetMethod('WatchConnections',$flags)
        $pending = $db.GetField('pending',$flags)
        $previousSource = $env:GH_POE2_DATA
        try {
            $env:GH_POE2_DATA = $null
            $events = $watch.Invoke($null,$null)
            $initial = $pending.GetValue($null)
            $null = $events.MoveNext()
            if ($pending.GetValue($null) -ne $initial) { throw 'Unexpected check before attach' }
            $env:GH_POE2_DATA = $source
            $null = $events.MoveNext()
            $startup = $pending.GetValue($null)
            if ($startup -eq $initial) { throw 'Missing startup check' }
            $null = $events.MoveNext()
            $reconnect = $pending.GetValue($null)
            if ($reconnect -eq $startup) { throw 'Reconnect dropped during generation' }
            $null = $reconnect.GetAwaiter().GetResult()
            if ($db::Status -ne 'Current') { throw $db::Status }
            $offline = $watch.Invoke($null,$null)
            $null = $offline.MoveNext()
            $early = $pending.GetValue($null)
            $null = $offline.MoveNext()
            if ($early -eq $reconnect -or $pending.GetValue($null) -ne $early) { throw 'Offline startup duplicated' }
            $null = $early.GetAwaiter().GetResult()
            Write-Output 'PASS startup, queued reconnect and offline startup deduplication'
        } finally { $env:GH_POE2_DATA = $previousSource }
        $dir = Join-Path $temp 'configs/GameData'
        $first = Get-Content "$dir/current" -Raw
        if (!$db::Find('MapMonsterDamageAsFire1') -or $db::Jewel('Jewel_Sapphire_of_Ailing_Suffix').GameIds -notcontains 'JewelAilmentChance') { throw 'Generated IDs' }
        if ((@($db::Unresolved([string[]]@('MapMonsterDamageAsFire','MissingId'),6)) -join ',') -ne 'MissingId') { throw 'Filter diagnostics' }
        Invoke-GameDataUpdate $false
        if ($first -ne (Get-Content "$dir/current" -Raw)) { throw 'Unchanged version regenerated' }
        Invoke-GameDataUpdate $true
        $second = Get-Content "$dir/current" -Raw
        if ($first -eq $second -or (Get-Content "$dir/previous" -Raw) -ne $first) { throw 'Backup' }
        Set-Content "$dir/$second/Tablet.json" '[]'
        $snapshot = $db.GetMethod('Restore',$flags).Invoke($null,$null)
        if ($snapshot.Version -ne $db::Version -or $snapshot.Tablets.Count -lt 80) { throw 'Failed rollback' }
        $bad = New-Item -ItemType Directory "$temp/invalid"
        $rejected = $false
        try { $method.Invoke($null,[object[]]@($bad.FullName,$true)).GetAwaiter().GetResult() }
        catch { $rejected = $true }
        if (!$rejected -or (Get-Content "$dir/current" -Raw) -ne $second) { throw 'Invalid update published' }
        Write-Output 'PASS exact IDs, unchanged version, rebuild, checksum rollback, failure isolation'
    }
} finally {
    [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$old)
}
