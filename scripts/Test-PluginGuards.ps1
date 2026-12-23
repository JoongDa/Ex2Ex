# Run after building the full solution with PowerShell 7.6 or later.
param([string]$Bin = "$PSScriptRoot/../GameHelper/bin/Release/net10.0-windows/win-x64")
$ErrorActionPreference = 'Stop'
$b = (Resolve-Path -LiteralPath $Bin).Path
$temp = [IO.Directory]::CreateTempSubdirectory("Ex2Ex-PluginTests-")
$root = $temp.FullName
try {
    $null = New-Item -ItemType Directory "$root/Plugins/Demo","$root/Launcher"
    Copy-Item "$PSScriptRoot/../Launcher/RetiredPlugins.txt" "$root/Launcher"
    $test = "$root/Plugins/Demo/Demo.cs"
    $guard = "$PSScriptRoot/Test-PluginArchitecture.ps1"
    Set-Content "$root/GameOverlay.sln" 'Demo'
    Set-Content $test 'using GameOffsets.Objects.Components;
class Demo {
    int ScreenOffset = 12;
    string label = "pointer + 0x155";
    // [FieldOffset(0x88)]
    void Test() { var p = entity.Address; Core.Process.TryRead(p + Core.Offsets.Slot, out int data); }
}'
    & $guard -Root $root
    foreach ($line in @(
        'int x = entity.Address + 0x170;', 'const int ScanStartOffset = 0x20;',
        '[FieldOffset(16)] int Item;', 'var x = ui.Children[14];',
        'var x = Follow(ui, 1, 2, 3);', 'var x = ScanPattern("A0");',
        'void Test(){ ReadMemory<int>(p + 128); }'
    )) {
        Set-Content $test "class Demo { $line }"
        try {
            & $guard -Root $root
            throw "Missed violation: $line"
        } catch {
            if ($_.Exception.Message -notmatch 'Demo.cs:1') { throw }
        }
    }
    Set-Content $test 'class Demo {}'
    Set-Content "$root/GameOverlay.sln" 'Project("id") = "QuickStash", "Plugins\QuickStash\QuickStash.csproj", "id"'
    try {
        & $guard -Root $root
        throw 'Retired project was accepted'
    } catch {
        if ($_.Exception.Message -notmatch 'Retired plugin project:') { throw }
    }

    $flags = [Reflection.BindingFlags]'NonPublic,Static'
    $names = 'QuickStash','PluginUpdater','Other','HighlightedItems'
    foreach ($dll in 'Ex2Ex.dll','Ex2Ex.Launcher.dll') {
        $assembly = [Reflection.Assembly]::LoadFrom("$b/$dll")
        $type = $assembly.GetType('Ex2Ex.Maintenance.RetiredPlugins',$true)
        foreach ($name in $names) {
            $listed = $type.GetMethod('Contains',$flags).Invoke($null,@($name))
            if ($listed -ne ($name -in 'QuickStash','PluginUpdater')) { throw "Unexpected status: $name" }
        }
    }
    foreach ($name in $names) {
        $null = New-Item -ItemType Directory "$root/Plugins/$name/config" -Force
        foreach ($file in "$name.dll","config/settings.json","OtherData.dll") {
            Set-Content "$root/Plugins/$name/$file" sample
        }
    }
    $clean = $type.GetMethod('Clean',$flags)
    $clean.Invoke($null,@($root))
    $clean.Invoke($null,@($root))
    foreach ($name in $names) {
        if ((Test-Path "$root/Plugins/$name/$name.dll") -ne ($name -in 'Other','HighlightedItems')) {
            throw "Unexpected cleanup result: $name"
        }
        foreach ($file in "config/settings.json","OtherData.dll") {
            if (!(Test-Path "$root/Plugins/$name/$file")) { throw "Lost $name/$file" }
        }
    }
    Write-Host 'Plugin guard and cleanup tests passed.'
} finally {
    if ($temp.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        $temp.Name.StartsWith('Ex2Ex-PluginTests-')) { $temp.Delete($true) }
}
