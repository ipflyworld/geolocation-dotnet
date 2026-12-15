using System.Net;
using IPFly;

static void Check(bool passed, string name)
{
    if (!passed) throw new Exception("Failed: " + name);
    Console.WriteLine("PASS " + name);
}

Check(IPFlyClient.IsValidIp("2001:db8::1") && !IPFlyClient.IsValidIp("invalid"), "IP validation");
using var http = new HttpClient(new Fixture());
var urls = new System.Collections.Concurrent.ConcurrentQueue<string>();
using var client = new IPFlyClient("fixture+key", new IPFlyClientOptions {
    HttpClient = http, OnRequest = (_, url) => urls.Enqueue(url)
});
var data = await client.LookupAsync("192.0.2.1");
Check(data.GetProperty("country_code2").GetString() == "US", "lookup");
await client.LookupAsync("192.0.2.1");
Check(urls.Count == 1 && urls.First().EndsWith("?token=***&ip=192.0.2.1"), "cache and masked hook");
var batch = await client.BatchLookupAsync(new[] { "2001:db8::1", "invalid", "192.0.2.9" });
Check(batch[0].Ok && batch[1].Error?.Code == "INVALID_IP" &&
      batch[2].Error?.Status == 429 && urls.Count == 3, "ordered batch and individual errors");
using var cts = new CancellationTokenSource();
cts.Cancel();
try
{
    await client.LookupAsync("192.0.2.3", ct: cts.Token);
    throw new Exception("Expected cancellation");
}
catch (OperationCanceledException) { Console.WriteLine("PASS cancellation"); }

sealed class Fixture : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var url = request.RequestUri!.AbsoluteUri;
        if (!url.StartsWith("https://ipfly.world/api?token=fixture%2Bkey&ip="))
            throw new Exception("Unexpected query");
        var limited = url.EndsWith("ip=192.0.2.9");
        return Task.FromResult(new HttpResponseMessage(limited ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK)
        {
            Content = new StringContent(limited ? "{\"error\":\"Rate limit\"}" : "{\"country_code2\":\"US\"}")
        });
    }
}
