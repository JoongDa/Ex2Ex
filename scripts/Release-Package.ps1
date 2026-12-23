param([Parameter(Mandatory)][version]$Version,[string]$Previous,[string]$Destination = 'dist',[string]$Root = '.')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$bin = (Resolve-Path "$Root/GameHelper/bin/Release/net10.0-windows/win-x64").Path
$required = @('Ex2Ex.exe','Ex2Ex.dll','Ex2Ex.Launcher.exe','Ex2Ex.Launcher.dll','GameOffsets.dll','MarketData.dll',
    'Ex2Ex.Launcher.runtimeconfig.json','Ex2Ex.runtimeconfig.json','GameData/Tools/node_modules/pathofexile-dat/package.json',
    'GameData/Seed/Waystone.json','GameData/Seed/Tablet.json','GameData/Seed/jewel_mod_ranges.json','GameData/Seed/equipment_affix_tiers.json')
# PobWorker runs under PoBCompare and is not a standalone plugin.
foreach ($file in 'PobWorker.exe','PobWorker.dll','PobWorker.deps.json','PobWorker.runtimeconfig.json','compare.lua','gear.lua') {
    $required += "Plugins/PoBCompare/Worker/$file"
}
$retired = Get-Content -LiteralPath "$PSScriptRoot/../Launcher/RetiredPlugins.txt"
function Assert-ActivePayload([string]$path) {
    $parts = $path.Replace('\','/').Split('/')
    if (($parts[0] -eq 'Plugins' -and $parts[1] -in $retired) -or
        ($path -match '\.(dll|exe)$' -and [IO.Path]::GetFileNameWithoutExtension($path) -in $retired)) {
        throw "Retired plugin in payload: $path"
    }
}
$plugins = foreach ($line in Get-Content GameOverlay.sln) {
    if ($line -match '= "([^"]+)", "Plugins\\.+\.csproj"' -and $Matches[1] -notin 'MarketData','PobWorker') { $Matches[1] }
}
if (!$plugins) { throw 'No plugin projects' }
foreach ($name in $plugins) {
    Assert-ActivePayload "Plugins/$name/$name.dll"
    $required += "Plugins/$name/$name.dll"
}
foreach ($file in $required) {
    if (!(Test-Path -LiteralPath "$bin/$file" -PathType Leaf)) { throw "Missing $file" }
}
foreach ($file in 'Ex2Ex.exe','Ex2Ex.dll') {
    $actual = [version][Diagnostics.FileVersionInfo]::GetVersionInfo("$bin/$file").FileVersion
    if ($actual.ToString(3) -ne "$Version") { throw "Launcher version mismatch $file $actual" }
}
$null = New-Item -ItemType Directory -Force $Destination
$zip = Join-Path $Destination "Ex2Ex_v$Version.zip"
$archive = [IO.Compression.ZipFile]::Open($zip,'Create')
try {
    foreach ($file in (Get-ChildItem $bin -File -Recurse -Force)) {
        $relative = [IO.Path]::GetRelativePath($bin,$file.FullName).Replace('\','/')
        if ($relative -match '(^|/)(configs?|logs?|cache|__pycache__|\.git)(/|$)|\.(pdb|log|pyc|dmp)$|(^|/)(\.env.*|settings\.txt|price_cache\.json|\.package-lock\.json)$') { continue }
        if ($relative -match '^(GameHelper|Launcher)\.(exe|dll|deps\.json|runtimeconfig\.json|xml)$') { continue }
        Assert-ActivePayload $relative
        if ($relative -match '^Plugins/([^/]+)/' -and $plugins -notcontains $Matches[1]) { throw "Unexpected plugin $relative" }
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,$file.FullName,"Ex2Ex/$relative")
    }
} finally { $archive.Dispose() }
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    $entries = @{}
    foreach ($entry in $archive.Entries) {
        Assert-ActivePayload ($entry.FullName -replace '^Ex2Ex/', '')
        $entries.Add($entry.FullName,$entry.Length)
    }
    foreach ($file in $required) {
        if ($entries["Ex2Ex/$file"] -le 0) { throw "Invalid archive entry $file" }
    }
    if (@($archive.Entries | Where-Object Name -eq Ex2Ex.exe).Count -ne 1) { throw 'Ambiguous payload' }
} finally { $archive.Dispose() }
$sha = (Get-FileHash $zip -Algorithm SHA256).Hash
$range = if ($Previous) { "$Previous..HEAD" } else { 'HEAD' }
$commits = @(git log --no-merges --format='%h %s' $range)
$display = [Diagnostics.FileVersionInfo]::GetVersionInfo("$bin/Ex2Ex.dll").ProductVersion
$notes = @("## Ex2Ex v$display", '', "Windows x64 · .NET 10 · $($plugins.Count) plugins", '',
    'If you are upgrading from GameHelper2, download this ZIP manually and follow the migration instructions in the README.', '',
    'Extract the archive and run Ex2Ex\Ex2Ex.Launcher.exe. Automatic affix database generation requires Python 3.10+ and Node.js 22.14+.', '',
    "### Changes")
$files = @(git log --format= --name-only $range)
if ($files -match '^GameHelper/') { $notes += '- Updated the core and shared data services.' }
if ($files -match '^GameOffsets/') { $notes += '- Updated game data structures.' }
$changed = $plugins | Where-Object { $files -match "^Plugins/$_/" }
if ($changed) { $notes += "- Updated plugins: $($changed -join ', ')." }
if ($files -match '^\.github/workflows/release.yml') { $notes += '- Updated automated packaging and publishing.' }
$notes += '### Recent commits'
$notes += $commits | Select-Object -First 30 | ForEach-Object {
    if ($_ -match '[\p{IsCJKUnifiedIdeographs}]') {
        '- See commit ' + $_.Split(' ')[0]
    } else {
        '- ' + $_.Substring(0,[Math]::Min(240,$_.Length)).Replace('@','＠')
    }
}
if ($Previous) { $notes += "[View all changes](https://github.com/JoongDa/Ex2Ex/compare/$Previous...v$Version)" }
$notes += '[Join the Ex2Ex Discord](https://discord.gg/dJTVnu6wBS) for release announcements and support.'
$notes += "SHA-256  $sha"
$notes | Set-Content "$Destination/notes.md" -Encoding utf8NoBOM
Write-Host "Verified $zip ($($plugins.Count) plugins) SHA256=$sha"
