#requires -Version 5.1
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script:Utf8 = New-Object Text.UTF8Encoding($false)
$script:Updater = Join-Path $PSScriptRoot 'Sync-Core.ps1'
$script:TestRoot = Join-Path (Split-Path -Parent $PSScriptRoot) ('.plugin-sync/tests/' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($script:TestRoot) | Out-Null
$script:Passed = 0

function Save-Text([string]$Path, [string]$Text) {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path)) | Out-Null
    [IO.File]::WriteAllText($Path, $Text, $script:Utf8)
}
function Git([string]$Repo, [string[]]$GitArgs) {
    $result = & git.exe -c core.hooksPath=NUL -C $Repo @GitArgs 2>$null
    if ($LASTEXITCODE -ne 0) { throw "Fixture git failed: $($GitArgs -join ' ')" }
    return ($result -join "`n").Trim()
}
function Commit([string]$Repo) {
    Git $Repo @('add', '-A') | Out-Null
    Git $Repo @('commit', '-qm', 'Fixture') | Out-Null
    return Git $Repo @('rev-parse', 'HEAD')
}
function Init-Repo([string]$Path) {
    [IO.Directory]::CreateDirectory($Path) | Out-Null
    Git $Path @('init', '-q', '-b', 'main') | Out-Null
    Git $Path @('config', 'user.name', 'Test') | Out-Null
    Git $Path @('config', 'user.email', 'test@localhost') | Out-Null
    Git $Path @('config', 'core.autocrlf', 'false') | Out-Null
}
function Assert($Condition, [string]$Message) {
    if (-not $Condition) { throw "ASSERTION FAILED: $Message" }
}
function Read([string]$Path) { return [IO.File]::ReadAllText($Path) }
function New-Fixture([string]$Name) {
    $dir = Join-Path $script:TestRoot ($Name + ' space')
    $core = Join-Path $dir 'core'
    $local = Join-Path $dir ('local ' + [char]0x6D4B + [char]0x8BD5)
    Init-Repo $core
    Save-Text (Join-Path $core '.gitignore') ".plugin-sync/`n"
    Save-Text (Join-Path $core 'GameOverlay.sln') "Microsoft Visual Studio Solution File, Format Version 12.00`n# Visual Studio Version 17`nGlobal`nEndGlobal`n"
    $lines = @(1..30 | ForEach-Object { "line $_" }) -join "`n"
    Save-Text (Join-Path $core 'shared.txt') ($lines + "`n")
    Save-Text (Join-Path $core 'Plugins/Bundled/plugin.txt') "bundled base`n"
    $coreBase = Commit $core
    [IO.Directory]::CreateDirectory($local) | Out-Null
    Git $local @('-c', 'core.autocrlf=false', 'clone', '-q', '--local', '--no-hardlinks', '--', $core, '.') | Out-Null
    Git $local @('config', 'user.name', 'Test') | Out-Null
    Git $local @('config', 'user.email', 'test@localhost') | Out-Null
    Git $local @('config', 'core.autocrlf', 'false') | Out-Null
    Save-Text (Join-Path $local 'Plugins/CraftingHelper/own.txt') 'owned local plugin'
    $manifest = [ordered]@{
        version = 1
        core = [ordered]@{ name = 'Core'; repository = $core; branch = 'main'; commit = $coreBase }
    }
    Save-Text (Join-Path $local 'core-sync.json') ($manifest | ConvertTo-Json -Depth 10)
    $localHead = Commit $local
    return [pscustomobject]@{ Root = $local; Core = $core; CoreBase = $coreBase; Head = $localHead }
}
function Run-Updater($Fixture, [string[]]$Options = @(), [int]$Expected = 0) {
    $output = & powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File $script:Updater -RepositoryRoot $Fixture.Root @Options
    $code = $LASTEXITCODE
    if ($code -ne $Expected) { throw "Expected exit $Expected, got $code.`n$($output -join "`n")" }
    return $output -join "`n"
}
function Latest-Report($Fixture) {
    $file = Get-ChildItem -LiteralPath (Join-Path $Fixture.Root '.plugin-sync/runs') -Directory |
        Sort-Object CreationTimeUtc -Descending | Select-Object -First 1
    return Get-Content -LiteralPath (Join-Path $file.FullName 'report.json') -Raw -Encoding UTF8 | ConvertFrom-Json
}
function Test-Case([string]$Name, [scriptblock]$Body) {
    Write-Host "TEST $Name"
    & $Body
    $script:Passed++
    Write-Host "PASS $Name"
}

Test-Case 'Core only preserves bundled and local plugins' {
    $f = New-Fixture 'core-only'
    Save-Text (Join-Path $f.Core 'Plugins/Bundled/plugin.txt') 'upstream change'
    Save-Text (Join-Path $f.Core 'Plugins/RitualHelper/new.txt') 'excluded'
    Save-Text (Join-Path $f.Core 'GameHelper/core.txt') 'core update'
    Commit $f.Core | Out-Null
    Run-Updater $f | Out-Null
    Assert ((Latest-Report $f).sources.Count -eq 1) 'only core should be checked'
    Assert ((Read (Join-Path $f.Root 'GameHelper/core.txt')) -eq 'core update') 'core should update'
    Assert ((Read (Join-Path $f.Root 'Plugins/Bundled/plugin.txt')).Trim() -eq 'bundled base') 'bundled plugins stay local'

    Assert (-not (Test-Path (Join-Path $f.Root 'Plugins/RitualHelper'))) 'removed plugins stay removed'
    Run-Updater $f @('-RestoreLatest') | Out-Null
    Assert (-not (Test-Path (Join-Path $f.Root 'GameHelper/core.txt'))) 'restore removes new core files'
    Assert ((Git $f.Root @('rev-parse', 'HEAD')) -eq $f.Head) 'restore preserves HEAD'
}

Test-Case 'Preserve staged edits and reapply idempotently' {
    $f = New-Fixture 'merge'
    Save-Text (Join-Path $f.Root 'shared.txt') ((Read (Join-Path $f.Root 'shared.txt')).Replace('line 1' + "`n", 'local core' + "`n"))
    Git $f.Root @('add', 'shared.txt') | Out-Null
    Save-Text (Join-Path $f.Core 'shared.txt') ((Read (Join-Path $f.Core 'shared.txt')).Replace('line 25', 'upstream core'))
    Commit $f.Core | Out-Null
    Run-Updater $f | Out-Null
    $text = Read (Join-Path $f.Root 'shared.txt')
    Assert ($text -match 'local core' -and $text -match 'upstream core') 'both edits survive'
    Run-Updater $f | Out-Null
    Assert ((Latest-Report $f).status -eq 'current') 'second update must be a no-op'
}

Test-Case 'Core conflict aborts the entire update' {
    $f = New-Fixture 'core-conflict'
    Save-Text (Join-Path $f.Root 'shared.txt') 'local core conflict'
    Save-Text (Join-Path $f.Core 'shared.txt') 'remote core conflict'
    Commit $f.Core | Out-Null
    $manifestBefore = Read (Join-Path $f.Root 'core-sync.json')
    Run-Updater $f @() 1 | Out-Null
    Assert ((Read (Join-Path $f.Root 'shared.txt')) -eq 'local core conflict') 'core must stay local'
    Assert ((Read (Join-Path $f.Root 'core-sync.json')) -eq $manifestBefore) 'core failure must not advance any baseline'
}

Test-Case 'Build failure leaves source and baselines untouched' {
    $f = New-Fixture 'build-failure'
    Save-Text (Join-Path $f.Core 'shared.txt') 'build must not apply this'
    Save-Text (Join-Path $f.Core 'GameOverlay.sln') 'invalid solution'
    Commit $f.Core | Out-Null
    $sourceBefore = Read (Join-Path $f.Root 'shared.txt')
    $manifestBefore = Read (Join-Path $f.Root 'core-sync.json')
    Run-Updater $f @() 1 | Out-Null
    Assert ((Read (Join-Path $f.Root 'shared.txt')) -eq $sourceBefore) 'failed build must not apply source'
    Assert ((Read (Join-Path $f.Root 'core-sync.json')) -eq $manifestBefore) 'failed build must not advance baseline'
}

Test-Case 'Check-only changes neither source nor baselines' {
    $f = New-Fixture 'check'
    Save-Text (Join-Path $f.Core 'shared.txt') 'available update'
    Commit $f.Core | Out-Null
    $sourceBefore = Read (Join-Path $f.Root 'shared.txt')
    $manifestBefore = Read (Join-Path $f.Root 'core-sync.json')
    Run-Updater $f @('-CheckOnly') | Out-Null
    Assert ((Read (Join-Path $f.Root 'shared.txt')) -eq $sourceBefore) 'check must not apply source'
    Assert ((Read (Join-Path $f.Root 'core-sync.json')) -eq $manifestBefore) 'check must not advance baseline'
    Assert ((Latest-Report $f).sources[0].status -eq 'ready') 'check must find update'
}

Test-Case 'Rewritten upstream history is not silently merged' {
    $f = New-Fixture 'rewritten'
    Git $f.Core @('checkout', '-q', '--orphan', 'replacement') | Out-Null
    Save-Text (Join-Path $f.Core 'plugin.txt') 'unrelated replacement'
    Commit $f.Core | Out-Null
    Git $f.Core @('branch', '-f', 'main', 'HEAD') | Out-Null
    Run-Updater $f @() 1 | Out-Null
    Assert ((Latest-Report $f).sources[0].message -match 'rewritten') 'rewritten history must be reported'
}

Write-Host "All $script:Passed integration tests passed. Fixtures: $script:TestRoot"
