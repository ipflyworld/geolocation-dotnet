// IPFly SDK for .NET
// ===================
//
// A dependency-free C# client for the IPFly IP Geolocation API
// (https://ipfly.world). Targets .NET 6+ (works on .NET 6/7/8/9).
//
// Features
// --------
// - Zero third-party dependencies -- System.Net.Http and System.Text.Json
//   from the BCL only
// - TTL + LRU response caching: in-memory (the default -- and since a
//   .NET web app is normally one long-lived process, this already
//   behaves like a shared cache across requests, unlike PHP-FPM) or a
//   shared JSON file for persistence across process restarts
// - Automatic retry with exponential backoff + jitter (network errors,
//   timeouts, and 5xx responses only; 4xx is never retried)
// - In-flight request de-duplication via ConcurrentDictionary<string,
//   Lazy<Task<...>>> -- two callers awaiting the same IP at the same
//   moment share one HTTP request
// - Client-side rate limiting (token bucket)
// - BatchLookupAsync with bounded concurrency via SemaphoreSlim
// - A typed IPFlyException with Status and Code
// - Fully async (Task-based), with CancellationToken support throughout
// - Plays nicely with IHttpClientFactory / dependency injection
//
// Security note
// -------------
// Keep your API token server-side. This SDK is meant to run in a
// backend process (an API, a worker, a console app) -- never embed a
// raw token in a WPF/MAUI/Blazor WebAssembly client or any code that
// ships to end users. If you need geolocation results in a client-side
// app, proxy the request through your own backend, or restrict the
// token's allowed origins/IPs in your IPFly dashboard.
//
// (c) IPFly SDK contributors -- MIT License

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace IPFly
{
    /// <summary>Raised for any failed IPFly lookup.</summary>
    public sealed class IPFlyException : Exception
    {
        /// <summary>HTTP status code, if the request reached the server (null for network/timeout errors).</summary>
        public int? Status { get; }

        /// <summary>Machine-readable code -- see the README's error table.</summary>
        public string Code { get; }

        /// <summary>The underlying exception or decoded response body, when available.</summary>
        public object? Cause { get; }

        public IPFlyException(string message, int? status = null, string code = "UNKNOWN", object? cause = null, Exception? inner = null)
            : base(message, inner)
        {
            Status = status;
            Code = code;
            Cause = cause;
        }
    }

    /// <summary>One entry of a <see cref="IPFlyClient.BatchLookupAsync"/> result list.</summary>
    public sealed class BatchResult
    {
        public string Ip { get; }
        public bool Ok { get; }
        public JsonElement? Data { get; }
        public IPFlyException? Error { get; }

        public BatchResult(string ip, bool ok, JsonElement? data = null, IPFlyException? error = null)
        {
            Ip = ip;
            Ok = ok;
            Data = data;
            Error = error;
        }
    }

    /// <summary>Per-call overrides for <see cref="IPFlyClient.LookupAsync"/>.</summary>
    public sealed class LookupOptions
    {
        /// <summary>Overrides the client-level Include for this call only.</summary>
        public string? Include { get; set; }

        /// <summary>Force a fresh network request, bypassing the cache.</summary>
        public bool SkipCache { get; set; }

        /// <summary>Override the client's default timeout for this call.</summary>
        public TimeSpan? Timeout { get; set; }
    }

    public enum CacheStorage
    {
        /// <summary>In-process memory. In a normal long-lived .NET web app this is
        /// already effectively shared across requests.</summary>
        Memory,

        /// <summary>A shared JSON file on disk, persisted across process restarts.</summary>
        File,
    }

    public sealed class CacheOptions
    {
        public bool Enabled { get; set; } = true;
        public TimeSpan Ttl { get; set; } = TimeSpan.FromMinutes(5);
        public int MaxSize { get; set; } = 500;
        public CacheStorage Storage { get; set; } = CacheStorage.Memory;

        /// <summary>File path used when <see cref="Storage"/> is <see cref="CacheStorage.File"/>.</summary>
        public string Path { get; set; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ipfly_cache.json");
    }

    /// <summary>
    /// Pluggable cache backend. Implement this yourself to plug in a
    /// distributed cache (e.g. a thin wrapper over IDistributedCache /
    /// Redis) for multi-instance deployments.
    /// </summary>
    public interface ICacheStore
    {
        CacheEntry? Get(string key);
        void Set(string key, CacheEntry entry);
        void Delete(string key);
        IReadOnlyList<string> Keys();
        int Size();
        void Clear();
    }

    public sealed class CacheEntry
    {
        [JsonPropertyName("value")]
        public JsonElement Value { get; set; }

        [JsonPropertyName("storedAt")]
        public double StoredAt { get; set; }
    }

    internal sealed class MemoryCacheStore : ICacheStore
    {
        private readonly object _lock = new();
        // Dictionary preserves insertion order for .NET's purposes well enough
        // for our LRU-touch-by-reinsert strategy.
        private readonly Dictionary<string, CacheEntry> _data = new();

        public CacheEntry? Get(string key)
        {
            lock (_lock)
            {
                return _data.TryGetValue(key, out var v) ? v : null;
            }
        }

        public void Set(string key, CacheEntry entry)
        {
            lock (_lock)
            {
                _data.Remove(key); // re-insert at the end (LRU touch)
                _data[key] = entry;
            }
        }

        public void Delete(string key)
        {
            lock (_lock) { _data.Remove(key); }
        }

        public IReadOnlyList<string> Keys()
        {
            lock (_lock) { return _data.Keys.ToList(); }
        }

        public int Size()
        {
            lock (_lock) { return _data.Count; }
        }

        public void Clear()
        {
            lock (_lock) { _data.Clear(); }
        }
    }

    /// <summary>
    /// A JSON-file-backed cache for persistence across process restarts.
    /// Rewrites the whole file on every Set() -- fine for low/medium
    /// traffic single-instance apps; for multi-instance deployments,
    /// implement <see cref="ICacheStore"/> over a distributed cache instead.
    /// </summary>
    internal sealed class FileCacheStore : ICacheStore
    {
        private readonly string _path;
        private readonly object _lock = new();

        public FileCacheStore(string path)
        {
            _path = path;
            if (!System.IO.File.Exists(_path))
            {
                Write(new Dictionary<string, CacheEntry>());
            }
        }

        private Dictionary<string, CacheEntry> Read()
        {
            try
            {
                var json = System.IO.File.ReadAllText(_path);
                return JsonSerializer.Deserialize<Dictionary<string, CacheEntry>>(json)
                       ?? new Dictionary<string, CacheEntry>();
            }
            catch (Exception)
            {
                return new Dictionary<string, CacheEntry>();
            }
        }

        private void Write(Dictionary<string, CacheEntry> data)
        {
            var tmp = _path + ".tmp." + Environment.ProcessId;
            System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(data));
            System.IO.File.Delete(_path);
            System.IO.File.Move(tmp, _path);
        }

        public CacheEntry? Get(string key)
        {
            lock (_lock)
            {
                var data = Read();
                return data.TryGetValue(key, out var v) ? v : null;
            }
        }

        public void Set(string key, CacheEntry entry)
        {
            lock (_lock)
            {
                var data = Read();
                data.Remove(key);
                data[key] = entry;
                Write(data);
            }
        }

        public void Delete(string key)
        {
            lock (_lock)
            {
                var data = Read();
                data.Remove(key);
                Write(data);
            }
        }

        public IReadOnlyList<string> Keys()
        {
            lock (_lock) { return Read().Keys.ToList(); }
        }

        public int Size()
        {
            lock (_lock) { return Read().Count; }
        }

        public void Clear()
        {
            lock (_lock) { Write(new Dictionary<string, CacheEntry>()); }
        }
    }

    internal sealed class CacheManager
    {
        private readonly CacheOptions _options;
        private readonly ICacheStore _store;

        public CacheManager(CacheOptions options)
        {
            _options = options;
            _store = options.Storage == CacheStorage.File
                ? new FileCacheStore(options.Path)
                : new MemoryCacheStore();
        }

        public JsonElement? Get(string key)
        {
            if (!_options.Enabled) return null;
            var entry = _store.Get(key);
            if (entry is null) return null;
            var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 - entry.StoredAt;
            if (age > _options.Ttl.TotalSeconds)
            {
                _store.Delete(key);
                return null;
            }
            return entry.Value;
        }

        public void Set(string key, JsonElement value)
        {
            if (!_options.Enabled) return;
            EvictIfNeeded();
            _store.Set(key, new CacheEntry
            {
                Value = value,
                StoredAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            });
        }

        private void EvictIfNeeded()
        {
            if (_store.Size() < _options.MaxSize) return;
            var keys = _store.Keys();
            var toEvict = keys.Take(Math.Max(1, keys.Count - _options.MaxSize + 1));
            foreach (var k in toEvict) _store.Delete(k);
        }

        public void Clear() => _store.Clear();

        public (bool Enabled, int Size, double TtlSeconds, int MaxSize) Stats()
            => (_options.Enabled, _store.Size(), _options.Ttl.TotalSeconds, _options.MaxSize);
    }

    /// <summary>A simple async token-bucket rate limiter.</summary>
    internal sealed class RateLimiter
    {
        private readonly double? _capacity;
        private double _tokens;
        private DateTime _lastRefill;
        private readonly object _lock = new();

        public RateLimiter(double maxPerSecond)
        {
            _capacity = maxPerSecond > 0 ? maxPerSecond : (double?)null;
            _tokens = _capacity ?? 0;
            _lastRefill = DateTime.UtcNow;
        }

        public async Task AcquireAsync(CancellationToken ct)
        {
            if (_capacity is null) return;
            while (true)
            {
                lock (_lock)
                {
                    var now = DateTime.UtcNow;
                    var elapsed = (now - _lastRefill).TotalSeconds;
                    _tokens = Math.Min(_capacity.Value, _tokens + elapsed * _capacity.Value);
                    _lastRefill = now;
                    if (_tokens >= 1)
                    {
                        _tokens -= 1;
                        return;
                    }
                }
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
    }

    public sealed class IPFlyClientOptions
    {
        public string BaseUrl { get; set; } = "https://ipfly.world/api";
        public string? Include { get; set; }
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(8);
        public int Retries { get; set; } = 2;
        public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(300);
        public double RateLimit { get; set; } = 0; // requests/second, 0 = unlimited
        public int Concurrency { get; set; } = 6;
        public CacheOptions Cache { get; set; } = new();
        public bool Debug { get; set; }

        /// <summary>
        /// Supply your own HttpClient -- strongly recommended in ASP.NET Core
        /// via IHttpClientFactory, to avoid socket exhaustion from creating
        /// many short-lived clients. If omitted, the SDK creates and owns one.
        /// </summary>
        public HttpClient? HttpClient { get; set; }

        public Action<string?, string>? OnRequest { get; set; }
        public Action<string?, JsonElement, bool>? OnResponse { get; set; }
        public Action<string?, IPFlyException>? OnError { get; set; }
        public Action<string?, JsonElement>? OnCacheHit { get; set; }
    }

    /// <summary>A client for the IPFly IP Geolocation API.</summary>
    public sealed class IPFlyClient : IDisposable
    {
        private readonly string _token;
        private readonly IPFlyClientOptions _opts;
        private readonly HttpClient _http;
        private readonly bool _ownsHttpClient;
        private readonly CacheManager _cache;
        private readonly RateLimiter _limiter;
        private readonly ConcurrentDictionary<string, Lazy<Task<JsonElement>>> _pending = new();
        private readonly Random _random = new();
        private bool _disposed;

        public IPFlyClient(string token, IPFlyClientOptions? options = null)
        {
            if (string.IsNullOrEmpty(token))
            {
                throw new IPFlyException("IPFly: a token is required to create a client.", null, "MISSING_TOKEN");
            }

            _token = token;
            _opts = options ?? new IPFlyClientOptions();

            if (_opts.HttpClient is not null)
            {
                _http = _opts.HttpClient;
                _ownsHttpClient = false;
            }
            else
            {
                _http = new HttpClient();
                _ownsHttpClient = true;
            }

            _cache = new CacheManager(_opts.Cache);
            _limiter = new RateLimiter(_opts.RateLimit);
        }

        /// <summary>Validate an IPv4 or IPv6 address string without making a request.</summary>
        public static bool IsValidIp(string ip)
            => !string.IsNullOrEmpty(ip) && IPAddress.TryParse(ip, out _);

        private void Log(string message)
        {
            if (_opts.Debug) Console.Error.WriteLine($"[IPFly] {message}");
        }

        private static string CacheKey(string? ip, string? include) => $"{ip ?? "__self__"}|{include ?? ""}";

        private double JitteredBackoff(int attempt)
        {
            var baseMs = _opts.RetryDelay.TotalMilliseconds;
            var exp = baseMs * Math.Pow(2, attempt);
            var jitter = _random.NextDouble() * baseMs;
            return Math.Min(exp + jitter, 30_000); // cap at 30s
        }

        /// <summary>
        /// Look up a single IP. Pass null (or omit) to geolocate the caller.
        /// </summary>
        /// <exception cref="IPFlyException">On validation failure, network
        /// failure, or a non-2xx API response (after retries are exhausted).</exception>
        public async Task<JsonElement> LookupAsync(string? ip = null, LookupOptions? options = null, CancellationToken ct = default)
        {
            options ??= new LookupOptions();

            if (ip is not null && !IsValidIp(ip))
            {
                throw new IPFlyException($"IPFly: \"{ip}\" is not a valid IPv4/IPv6 address.", null, "INVALID_IP");
            }

            var include = options.Include ?? _opts.Include;
            var key = CacheKey(ip, include);

            if (!options.SkipCache)
            {
                var cached = _cache.Get(key);
                if (cached is not null)
                {
                    Log($"cache hit {key}");
                    _opts.OnCacheHit?.Invoke(ip, cached.Value);
                    return cached.Value;
                }
            }

            // In-flight de-duplication: concurrent callers for the same key
            // share one underlying Task via Lazy<Task<T>>.
            var lazy = _pending.GetOrAdd(key, _ => new Lazy<Task<JsonElement>>(
                () => PerformAsync(ip, include, options.Timeout, ct),
                LazyThreadSafetyMode.ExecutionAndPublication));

            try
            {
                return await lazy.Value.ConfigureAwait(false);
            }
            finally
            {
                _pending.TryRemove(new KeyValuePair<string, Lazy<Task<JsonElement>>>(key, lazy));
            }
        }

        /// <summary>Shorthand for LookupAsync(null, ...) -- geolocates the caller's own IP.</summary>
        public Task<JsonElement> LookupSelfAsync(LookupOptions? options = null, CancellationToken ct = default)
            => LookupAsync(null, options, ct);

        private async Task<JsonElement> PerformAsync(string? ip, string? include, TimeSpan? timeoutOverride, CancellationToken ct)
        {
            await _limiter.AcquireAsync(ct).ConfigureAwait(false);
            try
            {
                var data = await RequestWithRetryAsync(ip, include, timeoutOverride, 0, ct).ConfigureAwait(false);
                _cache.Set(CacheKey(ip, include), data);
                _opts.OnResponse?.Invoke(ip, data, false);
                return data;
            }
            catch (IPFlyException err)
            {
                _opts.OnError?.Invoke(ip, err);
                throw;
            }
        }

        /// <summary>
        /// Look up many IPs with bounded concurrency via SemaphoreSlim. Never
        /// throws for an individual failure -- each item in the returned list
        /// is a <see cref="BatchResult"/>, in the same order as <paramref name="ips"/>.
        /// </summary>
        public async Task<IReadOnlyList<BatchResult>> BatchLookupAsync(
            IEnumerable<string> ips,
            int? concurrency = null,
            LookupOptions? options = null,
            CancellationToken ct = default)
        {
            var list = ips as IList<string> ?? ips.ToList();
            if (list.Count == 0) return Array.Empty<BatchResult>();

            var poolSize = Math.Max(1, Math.Min(concurrency ?? _opts.Concurrency, list.Count));
            using var semaphore = new SemaphoreSlim(poolSize, poolSize);
            var results = new BatchResult[list.Count];

            var tasks = list.Select(async (ip, index) =>
            {
                await semaphore.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var data = await LookupAsync(ip, options, ct).ConfigureAwait(false);
                    results[index] = new BatchResult(ip, true, data);
                }
                catch (IPFlyException err)
                {
                    results[index] = new BatchResult(ip, false, null, err);
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
            return results;
        }

        /// <summary>Empties the response cache immediately.</summary>
        public void ClearCache() => _cache.Clear();

        /// <summary>Returns (Enabled, Size, TtlSeconds, MaxSize) -- useful for logging or a health check.</summary>
        public (bool Enabled, int Size, double TtlSeconds, int MaxSize) CacheStats() => _cache.Stats();

        private string BuildUrl(string? ip, string? include)
        {
            var sb = new StringBuilder(_opts.BaseUrl);
            sb.Append("?token=").Append(Uri.EscapeDataString(_token));
            if (!string.IsNullOrEmpty(ip)) sb.Append("&ip=").Append(Uri.EscapeDataString(ip));
            if (!string.IsNullOrEmpty(include)) sb.Append("&include=").Append(Uri.EscapeDataString(include));
            return sb.ToString();
        }

        private async Task<JsonElement> RequestWithRetryAsync(string? ip, string? include, TimeSpan? timeoutOverride, int attempt, CancellationToken ct)
        {
            try
            {
                return await DoRequestAsync(ip, include, timeoutOverride, ct).ConfigureAwait(false);
            }
            catch (IPFlyException err)
            {
                var retriable = err.Code is "NETWORK_ERROR" or "TIMEOUT" || (err.Status.HasValue && err.Status.Value >= 500);
                if (retriable && attempt < _opts.Retries)
                {
                    var delayMs = JitteredBackoff(attempt);
                    Log($"retrying {ip} attempt {attempt + 1} after {delayMs:F0}ms");
                    await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct).ConfigureAwait(false);
                    return await RequestWithRetryAsync(ip, include, timeoutOverride, attempt + 1, ct).ConfigureAwait(false);
                }
                throw;
            }
        }

        private async Task<JsonElement> DoRequestAsync(string? ip, string? include, TimeSpan? timeoutOverride, CancellationToken ct)
        {
            var url = BuildUrl(ip, include);
            if (_opts.Debug || _opts.OnRequest != null)
            {
                var safeUrl = url.Replace("?token=" + Uri.EscapeDataString(_token), "?token=***");
                Log($"request {safeUrl}");
                _opts.OnRequest?.Invoke(ip, safeUrl);
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutOverride ?? _opts.Timeout);

            HttpStatusCode status;
            string raw;
            try
            {
                using var response = await _http.GetAsync(url, cts.Token).ConfigureAwait(false);
                status = response.StatusCode;
                raw = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                // Our own timeout fired, not an external cancellation request.
                throw new IPFlyException("IPFly: request timed out.", null, "TIMEOUT", null, ex);
            }
            catch (HttpRequestException ex)
            {
                throw new IPFlyException($"IPFly: network error -- {ex.Message}", null, "NETWORK_ERROR", null, ex);
            }

            JsonElement body;
            try
            {
                body = JsonSerializer.Deserialize<JsonElement>(raw);
            }
            catch (JsonException ex)
            {
                throw new IPFlyException("IPFly: response was not valid JSON.", (int)status, "BAD_RESPONSE", raw, ex);
            }

            if ((int)status < 200 || (int)status >= 300)
            {
                string? message = null;
                string? code = null;

                if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var errField))
                {
                    if (errField.ValueKind == JsonValueKind.String)
                    {
                        message = errField.GetString();
                    }
                    else if (errField.ValueKind == JsonValueKind.Object)
                    {
                        if (errField.TryGetProperty("message", out var m)) message = m.GetString();
                        if (errField.TryGetProperty("code", out var c)) code = c.GetString();
                    }
                }
                if (message is null && body.ValueKind == JsonValueKind.Object && body.TryGetProperty("message", out var topMsg))
                {
                    message = topMsg.GetString();
                }
                if (code is null && body.ValueKind == JsonValueKind.Object && body.TryGetProperty("code", out var topCode))
                {
                    code = topCode.GetString();
                }

                message ??= $"IPFly request failed with status {(int)status}";
                code ??= "HTTP_ERROR";

                throw new IPFlyException(message, (int)status, code, body);
            }

            return body;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_ownsHttpClient) _http.Dispose();
        }
    }
}
