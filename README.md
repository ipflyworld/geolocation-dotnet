# IPFly C# and .NET SDK · IP geolocation API

Look up IP location, currency and network data with [IPFly](https://ipfly.world/) from C#. Call the async client from ASP.NET Core or a worker. The example reads a two-letter country code from a `JsonElement` and sets a five-second cancellation deadline.

**.NET 6+ · HttpClient · System.Text.Json**

[SDK guide](https://ipfly.world/sdk/dotnet) · [C# source](IPFlyClient.cs) · [Download](https://ipfly.world/libs/dotnet-sdk/IPFlyClient.cs) · [API reference](https://ipfly.world/documentation) · [All five SDKs](https://github.com/ipflyworld/geolocation-api#choose-your-integration)

[Quick example](#add-a-cancellable-country-lookup) · [Batch and bulk](#batch-and-bulk-lookups) · [API methods](#api) · [Errors](#error-handling)

## Install from NuGet

Run the command in your C# project to install [IPFly](https://www.nuget.org/packages/IPFly) for .NET 6 or later.

```bash
dotnet add package IPFly
```

The [lookup example](#add-a-cancellable-country-lookup) uses the same `IPFly` namespace for both installation methods. Choose one method per project.

### Build from source

Run `dotnet pack IPFly.csproj -c Release -o ./artifacts` from a checkout to create the package. From another project, install it with `dotnet add package IPFly --source /absolute/path/to/artifacts`. The library targets .NET 6 and later.

### Standalone download

```bash
curl -fsSL https://ipfly.world/libs/dotnet-sdk/IPFlyClient.cs -o IPFlyClient.cs
```

To use the standalone source file, run the download command inside a C# project. Save the example as `Program.cs` with implicit usings enabled. To start from an empty folder, run `dotnet new console` first. The sample projects in this repository target .NET 8.

[Create a key](https://ipfly.world/billing/) and set `IPFLY_TOKEN` in the server environment. Never put the key in a browser bundle, mobile app or committed file. The API uses a query parameter for authentication. Keep request URLs, callback arguments and raw exceptions out of logs.

## Add a cancellable country lookup

```csharp
using System;
using System.Linq;
using System.Threading;
using IPFly;

var token = Environment.GetEnvironmentVariable("IPFLY_TOKEN")
    ?? throw new InvalidOperationException("Set IPFLY_TOKEN");
using var client = new IPFlyClient(token);
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
try
{
    var data = await client.LookupAsync(args.FirstOrDefault() ?? "8.8.8.8", ct: deadline.Token);
    Console.WriteLine(data.TryGetProperty("country_code2", out var code)
        ? code.GetString() ?? "Unknown" : "Unknown");
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Lookup cancelled");
    Environment.ExitCode = 1;
}
catch (IPFlyException error)
{
    Console.Error.WriteLine($"Lookup failed ({error.Status?.ToString() ?? error.Code})");
    Environment.ExitCode = 1;
}
```

Replace `8.8.8.8` with a public IPv4 address or try `2001:4860:4860::8888` for IPv6. Without an IP, the API looks up the caller's outbound address. For visitor geolocation, pass the IP your application obtains through its trusted proxy configuration.

> [!TIP]
> **SaaS integration**
>
> In ASP.NET Core pass `ct: httpContext.RequestAborted` to `LookupAsync`. Reuse a configured client and supply an `HttpClient` through `IPFlyClientOptions` if the application already manages HTTP connections.

## Batch and bulk lookups

| Task | Approach |
| --- | --- |
| Reuse the SDK cache and handle results in input order | `await client.BatchLookupAsync(ips, concurrency: 4)` runs individual lookups with bounded concurrency. |
| Enrich up to 100 distinct IPs per HTTP request | [Bulk example](examples/bulk/Program.cs) sends JSON to `POST /api?bulk=true` and handles errors per row. |
| Add network risk signals | `await client.LookupAsync(ip, new LookupOptions { Include = "security" })` requests optional data on eligible plans. Check for a missing `security` object before reading VPN or proxy flags. |

### Run from a clone

Build with `dotnet build examples/lookup` and `dotnet build examples/bulk`. The lookup project references the SDK source directly. The bulk project uses only the .NET HTTP and JSON libraries.

```bash
dotnet run --project examples/lookup
dotnet run --project examples/bulk
```

[Single IP example](examples/lookup/Program.cs) · [Bulk POST example](examples/bulk/Program.cs) · [Configuration](#configuration-reference) · [Error handling](#error-handling)

Both examples use your IPFly quota. A batch of 20 successful addresses uses 20 lookups even if a filter returns only five rows. Check `successful` and `matched` separately. Pause on HTTP 429 and review your usage before resuming.

### Customize the REST response

The [bulk example](examples/bulk/Program.cs) uses `fields=ip,country_code2`, `format=array` and `meta=true`. Edit its **HTTP query** to try the following options. The SDK's client methods have their own documented option sets.

| Goal | REST query parameters |
| --- | --- |
| Get a local time zone and currency | `fields=time_zone.name,currency.code` |
| Omit a hostname and keep empty coordinate keys | `exclude=hostname&mask=latitude,longitude` |
| Export a flat report | `fields=ip,city,currency.code&flat=true&compact=true` |
| Keep US rows in a batch | `fields=ip,country_code2&match=country_code2:US` |

With `flat=true`, read `currency.code` as one literal key. Without it, read `code` inside `currency`. Field selection depends on the plan. Treat IP location as approximate and let users override inferred defaults.

[Bulk API](https://ipfly.world/documentation#bulk) · [IP to location fields](https://ipfly.world/documentation#response-filtering) · [ASN and company data](https://ipfly.world/documentation#field-groups) · [Status codes](https://ipfly.world/documentation#errors)

## Configuration reference

Passed as the second constructor argument: `new IPFlyClient(token, new IPFlyClientOptions { ... })`.

| Property | Type | Default | Description |
|---|---|---|---|
| `BaseUrl` | `string` | `https://ipfly.world/api` | Override to point at your own backend proxy. |
| `Include` | `string?` | `null` | Default `include` value sent with every request (e.g. `"security"`). Overridable per call. |
| `Timeout` | `TimeSpan` | `8s` | Per-request timeout. |
| `Retries` | `int` | `2` | Retry attempts for network errors and `5xx` responses. `4xx` is never retried. |
| `RetryDelay` | `TimeSpan` | `300ms` | Base delay for exponential backoff; jitter is added automatically. |
| `RateLimit` | `double` | `0` (unlimited) | Max requests/second this client will issue. |
| `Concurrency` | `int` | `6` | Default max parallel requests for `BatchLookupAsync`. |
| `Cache` | `CacheOptions` | see below | Response cache settings. |
| `HttpClient` | `HttpClient?` | `null` | Supply your own (e.g. from `IHttpClientFactory`) — **recommended** in ASP.NET Core. If omitted, the SDK creates and owns one, disposed when the client is disposed. |
| `Debug` | `bool` | `false` | Write internal lifecycle events to `Console.Error` in development only. |
| `OnRequest` | `Action<string?, string>?` | `null` | Receives the IP and a URL with the token masked. |
| `OnResponse` | `Action<string?, JsonElement, bool>?` | `null` | Fired after a successful lookup: `(ip, data, fromCache)`. |
| `OnError` | `Action<string?, IPFlyException>?` | `null` | Fired when a lookup ultimately fails: `(ip, error)`. |
| `OnCacheHit` | `Action<string?, JsonElement>?` | `null` | Fired when a cached response is served instead of a network call: `(ip, data)`. |

### `CacheOptions`

| Property | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `true` | Set `false` to disable caching entirely. |
| `Ttl` | `TimeSpan` | `5 minutes` | How long a cached response stays valid. |
| `MaxSize` | `int` | `500` | Max cached entries before least-recently-used entries are evicted. |
| `Storage` | `CacheStorage` | `Memory` | `Memory` or `File` — see below. |
| `Path` | `string` | temp dir | File path used when `Storage` is `File`. |

**A .NET-specific note:** unlike PHP (where each web request is usually a fresh process, so an in-memory cache is useless across requests without something like APCu), a typical ASP.NET Core app runs as one long-lived process. That means the default `Memory` storage **already behaves like a shared cache across requests** — you generally don't need anything extra for a single-instance deployment. For multi-instance deployments behind a load balancer, implement `ICacheStore` yourself over a distributed cache (Redis, `IDistributedCache`, etc.) and pass it in — see [Extending the cache](#extending-the-cache).

```csharp
var client = new IPFlyClient(Environment.GetEnvironmentVariable("IPFLY_TOKEN")!, new IPFlyClientOptions
{
    Cache = new CacheOptions { Storage = CacheStorage.File, Ttl = TimeSpan.FromHours(1) },
});
```

---

## API

### `LookupAsync(string? ip = null, LookupOptions? options = null, CancellationToken ct = default)`
Look up a single IP. Pass `null` (or omit) to geolocate the caller.

```csharp
await client.LookupAsync("1.1.1.1", new LookupOptions
{
    Include = "security", // overrides the client-level Include for this call only
    SkipCache = true,      // force a fresh network request, bypassing the cache
    Timeout = TimeSpan.FromSeconds(3), // override the client's default timeout for this call
});
```
Returns a `Task<JsonElement>`. Throws `IPFlyException` on failure.

### `LookupSelfAsync(LookupOptions? options = null, CancellationToken ct = default)`
Shorthand for `LookupAsync(null, options, ct)` — geolocates the caller's own IP.

### `BatchLookupAsync(IEnumerable<string> ips, int? concurrency = null, LookupOptions? options = null, CancellationToken ct = default)`
Looks up many IPs with bounded concurrency (`SemaphoreSlim`, sized by `concurrency` or the client default). This call **never throws** for an individual failure — it returns `IReadOnlyList<BatchResult>` in the same order as `ips`:

```csharp
var results = await client.BatchLookupAsync(new[] { "8.8.8.8", "1.1.1.1", "not-an-ip" });
foreach (var r in results)
{
    if (r.Ok)
        Console.WriteLine($"{r.Ip} -> {r.Data!.Value.GetProperty("city").GetString()}");
    else
        Console.WriteLine($"{r.Ip} failed: {r.Error!.Code}");
}
```

`BatchResult` is a small class: `Ip` (`string`), `Ok` (`bool`), `Data` (`JsonElement?`), `Error` (`IPFlyException?`).

### `ClearCache()`
Empties the response cache immediately.

### `CacheStats()`
Returns a `(bool Enabled, int Size, double TtlSeconds, int MaxSize)` tuple — useful for logging or a health-check endpoint.

### `IPFlyClient.IsValidIp(string ip)`
Static helper — validates an IPv4 or IPv6 string (via `IPAddress.TryParse`) without making a request.

```csharp
IPFlyClient.IsValidIp("8.8.8.8");               // true
IPFlyClient.IsValidIp("2001:4860:4860::8888");  // true
IPFlyClient.IsValidIp("not-an-ip");             // false
```

### `Dispose()`
Disposes the internally created `HttpClient` — a no-op if you supplied your own via `IPFlyClientOptions.HttpClient` (you own its lifetime in that case).

---

## Response shape

Successful lookups return a `JsonElement` with the same structure the IPFly API returns, unchanged — see the [IPFly API docs](https://ipfly.world/documentation) for the full field reference. Your plan determines ASN and company data access. Request optional security signals with `include=security`.

```csharp
var data = await client.LookupAsync("8.8.8.8", new LookupOptions { Include = "security" });

string? city = data.TryGetProperty("city", out var c) ? c.GetString() : null;
string? country = data.TryGetProperty("country_name", out var name) ? name.GetString() : null;
bool? isVpn = data.TryGetProperty("security", out var security)
    && security.ValueKind == System.Text.Json.JsonValueKind.Object
    && security.TryGetProperty("is_vpn", out var vpn)
    && vpn.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False ? vpn.GetBoolean() : null;
string? asnName = data.TryGetProperty("asn", out var asn)
    && asn.ValueKind == System.Text.Json.JsonValueKind.Object
    && asn.TryGetProperty("name", out var org) ? org.GetString() : null;
```

> `JsonElement.GetProperty` throws if the property is missing. Use `TryGetProperty` for optional fields (e.g. `state_prov`, `zipcode`), which are plan- and location-dependent.

---

## Error handling

All failures throw `IPFlyException`, an `Exception` subclass with:

| Member | Description |
|---|---|
| `Message` | Human-readable description. |
| `Status` | `int?` — HTTP status code, if the request reached the server (`null` for network/timeout errors). |
| `Code` | `string` — machine-readable code, see table below. |
| `Cause` | `object?` — the underlying exception or decoded response body, when available. |

| `Code` | Meaning |
|---|---|
| `MISSING_TOKEN` | No token was supplied when creating the client. |
| `INVALID_IP` | The IP string failed local validation before any request was sent. |
| `TIMEOUT` | The request exceeded the configured timeout. |
| `NETWORK_ERROR` | The request failed before a response was received (DNS, connection refused, etc). |
| `HTTP_ERROR` / server-provided code | The API responded with a non-2xx status. Check `Status` (403 indicates an access problem, 429 indicates a usage limit). |
| `BAD_RESPONSE` | The server responded but the body wasn't valid JSON. |

```csharp
try
{
    await client.LookupAsync("8.8.8.8");
}
catch (IPFlyException err)
{
    if (err.Code == "TIMEOUT")
    {
        // retry later, log, fall back to a default
    }
    else if (err.Status == 403)
    {
        // check token and access restrictions — surface a config error, don't retry
    }
    logger.LogWarning("IPFly lookup failed with {Code}", err.Code);
}
```

---

## Performance notes

- **Use `IHttpClientFactory`.** Pass your own `HttpClient` via `IPFlyClientOptions.HttpClient` in ASP.NET Core (`services.AddHttpClient()` + inject a client) rather than letting the SDK create its own — this is the standard .NET guidance to avoid socket exhaustion from creating many short-lived `HttpClient` instances.
- **Caching** avoids re-querying the same IP within the TTL window. Because a .NET web app is normally one long-lived process, the default in-memory cache already behaves like a shared cache across requests — no extra backend needed for a single instance.
- **De-duplication**: if two requests call `LookupAsync("1.2.3.4")` concurrently, only one HTTP request goes out; both `await` the same underlying `Task`.
- **Rate limiting** is a courtesy limiter on the client side — it smooths bursts so you don't blow through your plan's requests/second in a tight loop.
- **Retries** only apply to transient failures (network errors, timeouts, `5xx`). A 4xx response fails fast since retrying won't fix a bad token or a private IP.

### Extending the cache

For a multi-instance deployment behind a load balancer, implement `ICacheStore` over whatever distributed cache you already use:

```csharp
public sealed class RedisCacheStore : IPFly.ICacheStore
{
    // Wrap StackExchange.Redis (or IDistributedCache) here, serializing
    // CacheEntry with System.Text.Json the same way FileCacheStore does.
    public IPFly.CacheEntry? Get(string key) => throw new NotImplementedException();
    public void Set(string key, IPFly.CacheEntry entry) => throw new NotImplementedException();
    public void Delete(string key) => throw new NotImplementedException();
    public IReadOnlyList<string> Keys() => throw new NotImplementedException();
    public int Size() => throw new NotImplementedException();
    public void Clear() => throw new NotImplementedException();
}
```
`CacheManager` is internal, so wire a custom store in by adapting the `ICacheStore` interface in your own composition — or simply fork the file if you want `CacheManager` to accept an `ICacheStore` directly (it's a small change to `IPFlyClientOptions`/`IPFlyClient`'s constructor if you need it).

---

## Examples

For public routes, configure trusted proxies, rate limits and access controls before deployment. Keep cache files outside the web root. Return only the fields needed by your UI.

### ASP.NET Core minimal API proxy (keep the token server-side)

```csharp
// Program.cs
using IPFly;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHttpClient();
builder.Services.AddSingleton(sp => new IPFlyClient(
    builder.Configuration["IPFly:Token"]!,
    new IPFlyClientOptions
    {
        HttpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient("ipfly"),
        Cache = new CacheOptions { Ttl = TimeSpan.FromMinutes(10) },
    }));

var app = builder.Build();

app.MapGet("/api/geo", async (HttpContext ctx, IPFlyClient client) =>
{
    var ip = ctx.Connection.RemoteIpAddress?.ToString();
    if (ip is null) return Results.BadRequest();
    try
    {
        var data = await client.LookupAsync(ip, ct: ctx.RequestAborted);
        return Results.Json(new { country = data.TryGetProperty("country_code2", out var code) ? code.GetString() : null });
    }
    catch (IPFlyException err)
    {
        return Results.Json(new { error = err.Code }, statusCode: err.Status ?? 502);
    }
});

app.Run();
```

Your frontend (a SPA, a mobile app, Blazor WebAssembly, etc.) calls `/api/geo` on your own server — the IPFly token stays in this process and is never sent to the client.

### Bulk-enriching a list of IPs

```csharp
using IPFly;

using var client = new IPFlyClient(Environment.GetEnvironmentVariable("IPFLY_TOKEN")!);

var ips = await File.ReadAllLinesAsync("visitors.txt");
var results = await client.BatchLookupAsync(ips, concurrency: 8);

foreach (var r in results)
{
    Console.WriteLine(r.Ok
        ? $"{r.Ip} -> {r.Data!.Value.GetProperty("country_name").GetString()}"
        : $"{r.Ip} -> error: {r.Error!.Code}");
}
```

> `IPFlyClient` implements `IDisposable` (not `IAsyncDisposable`), so a plain `using` is what disposes it — only needed when you let the SDK create its own internal `HttpClient` rather than supplying one yourself.

---

## License

[MIT](LICENSE)
