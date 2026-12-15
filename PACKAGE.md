# IPFly for .NET

Use the [IPFly IP geolocation API](https://ipfly.world/documentation) from a C# service or ASP.NET Core application. The client supports IPv4, IPv6, async lookups, caching, cancellation and bounded batch concurrency.

```shell
dotnet add package IPFly
```

Set `IPFLY_TOKEN` on the server with a key from the [dashboard](https://ipfly.world/billing/). Keep the key and request URLs out of logs.

```csharp
using System;
using IPFly;

var token = Environment.GetEnvironmentVariable("IPFLY_TOKEN")
    ?? throw new InvalidOperationException("Set IPFLY_TOKEN");
using var client = new IPFlyClient(token);
var data = await client.LookupAsync("8.8.8.8");
Console.WriteLine(data.TryGetProperty("country_code2", out var code)
    ? code.GetString() : "Unknown");
```

Pass the visitor's public IP from a trusted source. Omitting the address looks up your server's egress IP. Allow users to override inferred locations.

[SDK documentation](https://ipfly.world/sdk/dotnet) · [Examples and source](https://github.com/ipflyworld/geolocation-dotnet) · [Report an issue](https://github.com/ipflyworld/geolocation-dotnet/issues)
