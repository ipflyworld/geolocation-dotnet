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
