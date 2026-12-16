using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace GameHelper.Utils;

public static class PoeNinjaRequests
{
    public static DateTimeOffset RetryAt => MarketData.PoeNinjaRequests.RetryAt;
    public static Task<HttpResponseMessage?> GetAsync(HttpClient client, string url, CancellationToken token = default)
        => MarketData.PoeNinjaRequests.GetAsync(client, url, token);
}
