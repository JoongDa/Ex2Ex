#requires -Version 7.2
param([string]$Root = (Join-Path $PSScriptRoot '..'))
$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path -LiteralPath $Root).Path
$retired = @(Get-Content -LiteralPath "$Root/Launcher/RetiredPlugins.txt")
if (!$retired.Count -or ($retired -notmatch '^[A-Za-z][A-Za-z0-9_]*$')) { throw 'Invalid retired plugin list' }
$issues = [Collections.Generic.List[string]]::new()
foreach ($line in Get-Content -LiteralPath "$Root/GameOverlay.sln") {
    if ($line -match '= "([^"]+)", "Plugins[\\/]([^\\/]+)[\\/].*\.csproj"' -and
        ($Matches[1] -in $retired -or $Matches[2] -in $retired)) {
        $issues.Add("Retired plugin project: $line")
    }
}

# Parse C# syntax with the Roslyn assemblies shipped with PowerShell. Comments,
# literals, Win32 input layouts and references to core-owned offsets are allowed.
Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.dll","$PSHOME/Microsoft.CodeAnalysis.CSharp.dll"
$rules = [ordered]@{
    'Game layout in plugin' = '\bFieldOffset(?:Attribute)?\s*\('
    'Local game offset' = '\b(?:(?!\w*(?:Screen|Label|Graph|Pixel|Text|Icon|Position|Window|Bar)[XY]?Offset\s*=\s*\d+\s*;)\w*(?:Offset|Stride|PointerChain|UiPath|SignaturePattern)|(?:Address|Memory|Game)Pattern)\s*=\s*(?:0x[\da-f]+|[1-9]\d*\s*;|(?:new\s+(?:int|byte)?\s*\[\s*\]\s*)?[\{\[]\s*\d)'
    'Literal pointer arithmetic' = '\b(?:\w*(?:Address|Addr|Pointer|Ptr)|ptr|address|(?:entity|item|ui|panel)Base)\s*[-+]\s*(?:0x[\da-f]+|\d+)\b|\bIntPtr\.(?:Add|Subtract)\s*\([^,]+,\s*\d'
    'Literal memory read' = '\b(?:ReadProcessMemory|TryReadMemory|ReadMemory|TryRead|Read)(?:<[^>]+>)?\s*\([^;]*?[-+]\s*\d'
    'Local UI path' = '\b(?:GetChildAtIndex|GetChildFromIndices|GetChildByIndex|Follow)\s*\(\s*(?:[^,;]+,\s*)?\d|\b(?:Children|Childrens|GameUi|UiRoot|InventoryPanel|StashElement)\s*\[\s*\d'
    'Local memory scan' = '\b(?:ScanPattern|FindPattern|PatternScan|ScanSignature|FindSignature)\s*\('
}
$candidate = $rules.Values -join '|'
$count = 0
foreach ($file in Get-ChildItem -LiteralPath "$Root/Plugins" -Recurse -File -Filter '*.cs') {
    if ([IO.Path]::GetRelativePath($Root,$file.FullName) -match '[\\/](bin|obj|node_modules)[\\/]') { continue }
    $count++
    $source = [IO.File]::ReadAllText($file.FullName)
    if ($source -notmatch $candidate) { continue }
    $tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($source)
    foreach ($node in $tree.GetRoot().DescendantNodes()) {
        if ($node.GetType().Name -notin 'FieldDeclarationSyntax','AttributeSyntax','InvocationExpressionSyntax','ElementAccessExpressionSyntax','BinaryExpressionSyntax','LocalDeclarationStatementSyntax','AssignmentExpressionSyntax') { continue }
        $code = $node.ToString()
        if ($code -notmatch $candidate) { continue }
        $code = ($node.DescendantTokens() | ForEach-Object {
            if (([Microsoft.CodeAnalysis.CSharp.SyntaxKind]$_.RawKind).ToString() -match 'StringLiteralToken|InterpolatedStringTextToken|CharacterLiteralToken') { '""' }
            else { $_.Text }
        }) -join ' '
        $code = $code -replace '\s*([.<>])\s*','$1'
        foreach ($rule in $rules.Keys) {
            if ($code -notmatch $rules[$rule]) { continue }
            if ($rule -eq 'Game layout in plugin' -and $node.GetType().Name -ne 'AttributeSyntax') { continue }
            if ($rule -eq 'Game layout in plugin' -and $source -match 'DllImport\("user32\.dll"\)' -and
                $node.Parent.Parent.Parent.Identifier.Text -eq 'Input') { continue }
            $lineNo = $node.GetLocation().GetLineSpan().StartLinePosition.Line + 1
            $issues.Add("$($file.FullName):$lineNo $rule")
            break
        }
    }
}
if (!$count) { throw 'No plugin sources found' }
if ($issues.Count) { throw ($issues | Sort-Object -Unique | Out-String) }
Write-Host "Plugin architecture checks passed ($count C# files)."
