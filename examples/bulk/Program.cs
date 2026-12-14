using System.Net.Http.Json;
using System.Text.Json;

var token = Environment.GetEnvironmentVariable("IPFLY_TOKEN")
    ?? throw new InvalidOperationException("Set IPFLY_TOKEN");
using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
var url = "https://ipfly.world/api?bulk=true&format=array&fields=ip,country_code2&meta=true"
    + "&token=" + Uri.EscapeDataString(token);
var body = new { ips = new[] { "8.8.8.8", "2001:4860:4860::8888" } };
using var response = await http.PostAsJsonAsync(url, body);
if (!response.IsSuccessStatusCode)
{
    Console.Error.WriteLine($"IPFly HTTP {(int)response.StatusCode}");
    return 1;
}
var batch = await response.Content.ReadFromJsonAsync<JsonElement>();
foreach (var row in batch.GetProperty("results").EnumerateArray())
{
    var result = row.TryGetProperty("error", out _) ? "Lookup failed"
        : row.TryGetProperty("country_code2", out var code) ? code.GetString() : "Unknown";
    Console.WriteLine($"{row.GetProperty("ip")} {result}");
}
return 0;
