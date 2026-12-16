param([Parameter(Mandatory)][string]$ReleaseFile)
$ErrorActionPreference = 'Stop'

function Limit-DiscordText([string]$Text, [int]$Limit) {
    if ($Text.Length -le $Limit) { return $Text }
    $end = $Limit - 1
    if ([char]::IsHighSurrogate($Text[$end - 1])) { $end-- }
    return $Text.Substring(0, $end).TrimEnd() + '…'
}

function Send-DiscordRequest($Uri, $Headers, $Body) {
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        $response = Invoke-WebRequest -Method Post -Uri $Uri -Headers $Headers -Body $Body -ContentType 'application/json; charset=utf-8' -TimeoutSec 15 -MaximumRedirection 0 -SkipHttpErrorCheck
        if ($response.StatusCode -eq 200) { return ($response.Content | ConvertFrom-Json) }
        if ($response.StatusCode -ne 429 -or $attempt -eq 3) {
            Write-Warning "Discord returned HTTP $($response.StatusCode)."
            return
        }
        $delay = ($response.Content | ConvertFrom-Json).retry_after
        if ($null -eq $delay) { $delay = @($response.Headers['Retry-After'])[0] }
        if (!$delay -or [double]$delay -gt 20) {
            Write-Warning 'Discord rate limit exceeds the retry window.'
            return
        }
        Start-Sleep -Seconds ([Math]::Ceiling([double]$delay) + 1)
    }
}

$stage = 'notification'
try {
    $release = Get-Content -Raw -LiteralPath $ReleaseFile | ConvertFrom-Json
    if (!$release.id -or !$release.published_at -or $release.draft -or $release.prerelease) { return }
    if ($env:DISCORD_WEBHOOK_URL -notmatch '^https://discord\.com/api/(v[0-9]+/)?webhooks/[0-9]+/[\w.-]+$') {
        Write-Warning 'Discord webhook missing or invalid.'
        return
    }
    $receipt = Join-Path (Split-Path -Parent (Resolve-Path $ReleaseFile).Path) "discord-$($release.id).json"
    if (Test-Path -LiteralPath $receipt) {
        $message = Get-Content -Raw -LiteralPath $receipt | ConvertFrom-Json
        if ($message.crossposted) { return }
    } else {
        $tag = $release.tag_name
        $title = $release.name
        if (!$title) { $title = "Ex2Ex $tag" }
        if (!$title.Contains($tag)) { $title = "$tag · $title" }
        $changes = ($release.body -split '(?m)^### Changes\s*$', 2)[-1]
        $changes = ($changes -split '(?m)^(?:\[View all changes\]|\[Join the Ex2Ex Discord\]|SHA-256 )', 2)[0].Trim()
        $changes = $changes -replace '(?m)^### Recent commits', '**Recent commits**'
        if (!$changes) { $changes = 'See the full release notes on GitHub.' }
        $links = "[Download for Windows x64]($($release.assets[0].browser_download_url))  ·  [Release notes]($($release.html_url))"
        if ($links.Length -gt 1024) { throw 'Links too long' }
        $embed = @{
            author = @{ name = 'Ex2Ex' }
            title = Limit-DiscordText $title 256
            url = $release.html_url
            color = 0x5865F2
            description = Limit-DiscordText $changes 4096
            fields = @(@{ name = 'Windows x64 · ZIP'; value = $links })
            timestamp = ([datetimeoffset]$release.published_at).ToUniversalTime().ToString('o')
            footer = @{ text = 'One Core. Endless Extensions.' }
        }
        $body = @{ embeds = @($embed); allowed_mentions = @{ parse = @() } } | ConvertTo-Json -Depth 8 -Compress
        $message = Send-DiscordRequest "$($env:DISCORD_WEBHOOK_URL)?wait=true" @{} $body
        if (!$message) { return }
        $message | Select-Object id, channel_id | ConvertTo-Json | Set-Content -LiteralPath $receipt
        Write-Host 'Discord release announcement delivered.'
    }
    if (!$env:DISCORD_BOT_TOKEN) { return }
    $stage = 'crosspost'
    if ($message.channel_id -notmatch '^\d+$' -or $message.id -notmatch '^\d+$') { throw 'Invalid receipt' }
    $url = "https://discord.com/api/v10/channels/$($message.channel_id)/messages/$($message.id)/crosspost"
    $result = Send-DiscordRequest $url @{ Authorization = "Bot $env:DISCORD_BOT_TOKEN" } '{}'
    if ($result) {
        @{ crossposted = $true; id = $message.id; channel_id = $message.channel_id } | ConvertTo-Json | Set-Content -LiteralPath $receipt
        Write-Host 'Discord announcement crossposted.'
    }
} catch {
    # Exception text can contain the full webhook URL. A timed-out POST may have succeeded.
    Write-Warning "Discord $stage could not be confirmed. Check the channel before retrying."
}
