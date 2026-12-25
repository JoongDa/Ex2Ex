#requires -Version 7.6
$ErrorActionPreference = 'Stop'
$bin = Join-Path $PSScriptRoot '../GameHelper/bin/Release/net10.0-windows/win-x64'
$null = [Reflection.Assembly]::LoadFrom((Resolve-Path "$bin/MarketData.dll").Path)
if ([MarketData.NinjaLeagues]::DefaultTtlHours -ne 12) { throw 'League list TTL' }

Add-Type -TypeDefinition @"
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
public sealed class MarketFixtureHandler : HttpMessageHandler
{
    public int Calls;
    public readonly TaskCompletionSource<bool> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Interlocked.Increment(ref Calls);
        await Ready.Task.WaitAsync(token);
        var status = request.RequestUri.AbsolutePath == "/limit" ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK;
        return new HttpResponseMessage(status) { Content = new StringContent("{}") };
    }
}
"@
$handler = [MarketFixtureHandler]::new()
$client = [Net.Http.HttpClient]::new($handler)
$cancel = [Threading.CancellationTokenSource]::new()
try {
    $url = 'https://fixture.invalid/data?league=A'
    $one = [MarketData.PoeNinjaRequests]::GetJsonAsync($client,$url,$cancel.Token)
    $two = [MarketData.PoeNinjaRequests]::GetJsonAsync($client,$url)
    $cancel.Cancel()
    $handler.Ready.SetResult($true)
    if ($two.GetAwaiter().GetResult() -ne '{}' -or !$one.IsCanceled) { throw 'Cancellation leaked' }
    $null = [MarketData.PoeNinjaRequests]::GetJsonAsync($client,$url).GetAwaiter().GetResult()
    if ($handler.Calls -ne 1) { throw 'Duplicate calls' }
    $null = [MarketData.PoeNinjaRequests]::GetJsonAsync($client,'https://fixture.invalid/data?league=B').GetAwaiter().GetResult()
    if ($handler.Calls -ne 2) { throw 'URL isolation failed' }
    $null = [MarketData.PoeNinjaRequests]::GetJsonAsync($client,'https://fixture.invalid/limit').GetAwaiter().GetResult()
    $null = [MarketData.PoeNinjaRequests]::GetJsonAsync($client,'https://fixture.invalid/blocked').GetAwaiter().GetResult()
    if ($handler.Calls -ne 3 -or [MarketData.PoeNinjaRequests]::RetryAt -le [DateTimeOffset]::UtcNow) { throw 'Backoff failed' }
} finally {
    $cancel.Dispose()
    $client.Dispose()
}
# Run in a clean pwsh process. Redirect all market files to an isolated fixture.
$root = [IO.Directory]::CreateTempSubdirectory('market-fixture-').FullName
$previous = [AppContext]::GetData('APP_CONTEXT_BASE_DIRECTORY')
try {
    [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$root)
    $dir = Join-Path $root 'configs/MarketData'
    $null = New-Item -Type Directory -Path $dir
    $now = [DateTime]::UtcNow.ToString('o')
    @{FetchedUtc=$now;Leagues=@(
        @{Name='Standard';Indexed=$true}
        @{Name='HC Test';Indexed=$true;Hardcore=$true}
        @{Name='Test';Indexed=$true}
    )} | ConvertTo-Json -Depth 5 | Set-Content "$dir/leagues.json"
    @{CacheVersion=5;PriceSource=1;League='Test';LastFetchUtc=$now;ChaosPerDivine=20;ChaosPerExalted=0.25
      FlatPricesChaos=@{testorb=2;expeditionlogbook=1;olrothssaga=3;voranassaga=4;medvedssaga=5;uhtredssaga=6};PathBasenameToItemName=@{arttest='Test Orb'}
    } | ConvertTo-Json -Depth 5 | Set-Content "$dir/prices.json"
    $flags = [Reflection.BindingFlags]'Static,NonPublic'
    $market = [MarketData.Market]
    if ($market.GetField('DirectoryPath',$flags).GetValue($null) -ne $dir) { throw 'Fixture path mismatch' }
    # Simulate an ongoing request so this fixture never starts a real price download.
    $busy = $market.GetField('isFetching',$flags)
    $busy.SetValue($null,$true)
    $market::Initialize()
    if ($market::League -ne 'Test' -or !$market::Automatic) { throw 'Indexed league selection' }
    $books = @{Expedition2Logbook=1; Expedition2LogbookOlroth=3; Expedition2LogbookVorana=4;
               Expedition2LogbookMedved=5; Expedition2LogbookUhtred=6}
    foreach ($id in $books.Keys) {
        $quote = $market::GetPrice('localized', $null, $id, "Metadata/Items/Expedition/$id", $null)
        if ($quote.PriceChaos -ne $books[$id]) { throw "Expedition price mismatch: $id" }
    }
    [double]$value = 0
    if (!$market::TryGetPriceByArtId('ArtTest',[ref]$value) -or $value -ne 8 -or
        $market::GetPrice('Test Orb').PriceChaos -ne 2 -or $market::DivineToExaltedRate -ne 80) { throw 'Shared prices' }
    $items = [Newtonsoft.Json.Linq.JObject]::Parse('{"items":[
        {"id":"orb","name":"Orb","image":"OrbArt.png"},
        {"id":"greater-orb","name":"Greater Orb","image":"OrbArt.png"},
        {"id":"gem-12","name":"Gem","image":"GemArt.png"},
        {"id":"gem-16","name":"Gem","image":"GemArt.png"}]}')
    $index = [Collections.Generic.Dictionary[string,string]]::new()
    $null = $market.GetMethod('IndexArt',$flags).Invoke($null,[object[]]@($items,$index))
    if ($index['orbart2'] -ne 'Greater Orb' -or $index['orbart'] -ne 'Orb' -or
        $index['gemart12'] -ne 'Gem 12' -or $index['gemart16'] -ne 'Gem 16') { throw 'Tier or level collision' }
    $market::Select('Standard',1,30)
    if ($market::GetPrice('Test Orb') -or $market::LoadedItemCount -ne 0 -or
        (Test-Path "$dir/prices.json") -or $market::Automatic) { throw 'Stale price after switch' }
    $market::Tick()
    if ($market::League -ne 'Standard') { throw 'Manual choice lost' }
    $market::Select($null,0,30)
    if ($market::League -ne 'Test' -or $market::Source -ne 0) { throw 'Automatic mode' }
    $busy.SetValue($null,$false)
} finally {
    [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$previous)
}
Write-Output 'PASS tier and gem level indexes, shared quote, art ID, rate, automatic and manual leagues, cache eviction, TTL, request reuse, cancellation and HTTP 429'
