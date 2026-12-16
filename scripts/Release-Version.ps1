param([string]$Requested = '', [string]$Output = $env:GITHUB_OUTPUT)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$pattern = '^v(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$'
$base = [version]([xml](Get-Content GameHelper/GameHelper.csproj -Raw)).SelectSingleNode('//Version').InnerText
$tags = git tag --list 'v*'
$previous = $tags | Where-Object { $_ -cmatch $pattern } | Sort-Object { [version]$_.Substring(1) } -Descending | Select-Object -First 1
if ($previous -and [version]$previous.Substring(1) -gt $base) { $base = [version]$previous.Substring(1) }
$head = git rev-parse HEAD
if ($Requested) {
    $tag = 'v' + ($Requested.Trim() -creplace '^v','')
    if ($tag -cnotmatch $pattern -or [version]$tag.Substring(1) -le $base) { throw "Expected a version greater than $base" }
} else {
    if ($previous -and (git rev-list -1 $previous) -eq $head) {
        "skip=true" >> $Output
        Write-Host "Already released $previous"
        return
    }
    $tag = "v$($base.Major).$($base.Minor).$($base.Build+1)"
}
$version = $tag.Substring(1)
if (([version]$version).Major -gt 65534 -or ([version]$version).Minor -gt 65534 -or ([version]$version).Build -gt 65534) { throw 'Version exceeds assembly limits' }
"version=$version" >> $Output
"tag=$tag" >> $Output
"previous=$previous" >> $Output
Write-Host "$previous -> $tag"
