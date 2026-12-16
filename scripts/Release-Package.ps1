param([Parameter(Mandatory)][version]$Version,[string]$Previous,[string]$Destination = 'dist',[string]$Root = '.')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$bin = (Resolve-Path "$Root/GameHelper/bin/Release/net10.0-windows/win-x64").Path
$required = @('GameHelper.exe','GameHelper.dll','Launcher.exe','Launcher.dll','GameOffsets.dll','MarketData.dll',
    'Launcher.runtimeconfig.json','GameHelper.runtimeconfig.json','GameData/Tools/node_modules/pathofexile-dat/package.json',
    'GameData/Seed/Waystone.json','GameData/Seed/Tablet.json','GameData/Seed/jewel_mod_ranges.json','GameData/Seed/equipment_affix_tiers.json')
$plugins = foreach ($line in Get-Content GameOverlay.sln) {
    if ($line -match '= "([^"]+)", "Plugins\\.+\.csproj"' -and $Matches[1] -ne 'MarketData') { $Matches[1] }
}
if (!$plugins) { throw 'No plugin projects' }
foreach ($name in $plugins) { $required += "Plugins/$name/$name.dll" }
foreach ($file in $required) {
    if (!(Test-Path -LiteralPath "$bin/$file" -PathType Leaf)) { throw "Missing $file" }
}
foreach ($file in 'GameHelper.exe','GameHelper.dll') {
    $actual = [version][Diagnostics.FileVersionInfo]::GetVersionInfo("$bin/$file").FileVersion
    if ($actual.ToString(3) -ne "$Version") { throw "Launcher version mismatch $file $actual" }
}
$null = New-Item -ItemType Directory -Force $Destination
$zip = Join-Path $Destination "GameHelper2_v$Version.zip"
$archive = [IO.Compression.ZipFile]::Open($zip,'Create')
try {
    foreach ($file in (Get-ChildItem $bin -File -Recurse -Force)) {
        $relative = [IO.Path]::GetRelativePath($bin,$file.FullName).Replace('\','/')
        if ($relative -match '(^|/)(configs?|logs?|cache|__pycache__|\.git)(/|$)|\.(pdb|log|pyc|dmp)$|(^|/)(\.env.*|settings\.txt|price_cache\.json|\.package-lock\.json)$') { continue }
        if ($relative -match '^Plugins/([^/]+)/' -and $plugins -notcontains $Matches[1]) { throw "Unexpected plugin $relative" }
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,$file.FullName,"GameHelper/$relative")
    }
} finally { $archive.Dispose() }
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    $entries = @{}
    foreach ($entry in $archive.Entries) { $entries.Add($entry.FullName,$entry.Length) }
    foreach ($file in $required) {
        if ($entries["GameHelper/$file"] -le 0) { throw "Invalid archive entry $file" }
    }
    if (@($archive.Entries | Where-Object Name -eq GameHelper.exe).Count -ne 1) { throw 'Ambiguous payload' }
} finally { $archive.Dispose() }
$sha = (Get-FileHash $zip -Algorithm SHA256).Hash
$range = if ($Previous) { "$Previous..HEAD" } else { 'HEAD' }
$commits = @(git log --no-merges --format='%h %s' $range)
$notes = @("## GameHelper2 v$Version", '', "Windows x64 · .NET 10 · $($plugins.Count) plugins", '',
    'Extract the archive and run GameHelper\Launcher.exe. Automatic affix database generation requires Python 3.10+ and Node.js 22.14+.', '',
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
if ($Previous) { $notes += "[View all changes](https://github.com/JoongDa/GameHelper2/compare/$Previous...v$Version)" }
$notes += "SHA-256  $sha"
$notes | Set-Content "$Destination/notes.md" -Encoding utf8NoBOM
Write-Host "Verified $zip ($($plugins.Count) plugins) SHA256=$sha"
