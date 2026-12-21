param([switch]$LocalBuild, [string]$Requested = '', [string]$Output = $env:GITHUB_OUTPUT)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$pattern = '^v(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$'
$client = ([xml](Get-Content GameHelper/GameHelper.csproj -Raw)).SelectSingleNode('//ClientPatch').InnerText
if ($client -cnotmatch '^[0-9]+[.][0-9]+[.][0-9]+[a-z]*$') { throw 'Invalid client patch' }
$tags = git tag --merged HEAD --list 'v*'
$previous = $tags | Where-Object { $_ -cmatch $pattern } | Sort-Object { [version]$_.Substring(1) } -Descending | Select-Object -First 1
$lastClient = '1.0.0c' # Migration from numeric-only releases through v3.0.12.
if ($previous) {
    $base = [version]$previous.Substring(1)
    $project = [xml]((git show "${previous}:GameHelper/GameHelper.csproj") -join [Environment]::NewLine)
    $patchNode = $project.SelectSingleNode('//ClientPatch')
    if ($patchNode) { $lastClient = $patchNode.InnerText }
} else {
    $base = [version]'3.0.12'
}
$changed = $client -cne $lastClient
$head = git rev-parse HEAD
if ($previous -and (git rev-list -1 $previous) -eq $head -and $patchNode -and !$changed -and $LocalBuild) {
    return $previous.Substring(1)
}
if ($Requested) {
    $tag = 'v' + ($Requested.Trim() -creplace '^v','')
    if ($tag -cnotmatch $pattern -or [version]$tag.Substring(1) -le $base) { throw "Expected a version greater than $base" }
} else {
    if (!$LocalBuild -and $previous -and (git rev-list -1 $previous) -eq $head) {
        "skip=true" >> $Output
        Write-Host "Already released $previous"
        return
    }
    $tag = if ($changed) { "v$($base.Major).$($base.Minor+1).0" }
           else { "v$($base.Major).$($base.Minor).$($base.Build+1)" }
}
$version = $tag.Substring(1)
if (([version]$version).Major -gt 65534 -or ([version]$version).Minor -gt 65534 -or ([version]$version).Build -gt 65534) { throw 'Version exceeds assembly limits' }
if ($changed -and ([version]$version).Build -ne 0) { throw 'A new client patch starts at 0' }
if ($LocalBuild) { return $version }
"display=$client.$(([version]$version).Build)" >> $Output
"version=$version" >> $Output
"tag=$tag" >> $Output
"previous=$previous" >> $Output
Write-Host "$previous -> $tag"
