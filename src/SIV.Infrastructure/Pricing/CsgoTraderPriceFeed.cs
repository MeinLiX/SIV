using Microsoft.Extensions.Logging;
using System.Net;
using System.Text.Json;

namespace SIV.Infrastructure.Pricing;

/// <summary>
/// Optional, fail-safe CS2 bulk Steam Market price feed backed by CSGOTrader's
/// public <c>steam.json</c> snapshot (updated ~every 8h, keyless, compressed).
/// Never throws on network/parse failures — silently falls back to local cache or empty.
/// </summary>
public sealed class CsgoTraderPriceFeed : IDisposable
{
    public const string SourceName = "csgotrader_steam";
    public const int Cs2AppId = 730;
    public const string FeedUrl = "https://prices.csgotrader.app/latest/steam.json";
    private const long MaxFeedResponseBytes = 50L * 1024 * 1024;

    private static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromHours(6);

    private readonly string _cacheFilePath;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly ILogger<CsgoTraderPriceFeed> _logger;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _cacheTtl;
    private readonly SemaphoreSlim _loadLock = new(1, 1);

    private volatile Dictionary<string, decimal>? _prices;
    private long _loadedAtUtcTicks;

    public CsgoTraderPriceFeed(string cacheDirectory, ILogger<CsgoTraderPriceFeed> logger)
        : this(cacheDirectory, CreateHttpClient(), ownsHttpClient: true, logger, utcNow: null, cacheTtl: null)
    {
    }

    public CsgoTraderPriceFeed(
        string cacheDirectory,
        HttpClient httpClient,
        ILogger<CsgoTraderPriceFeed> logger,
        Func<DateTime>? utcNow = null,
        TimeSpan? cacheTtl = null)
        : this(cacheDirectory, httpClient, ownsHttpClient: false, logger, utcNow, cacheTtl)
    {
    }

    private CsgoTraderPriceFeed(
        string cacheDirectory,
        HttpClient httpClient,
        bool ownsHttpClient,
        ILogger<CsgoTraderPriceFeed> logger,
        Func<DateTime>? utcNow,
        TimeSpan? cacheTtl)
    {
        _cacheFilePath = Path.Combine(cacheDirectory, "csgotrader_steam.json");
        _http = httpClient;
        _ownsHttpClient = ownsHttpClient;
        _logger = logger;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
    }

    public bool IsLoaded => _prices is { Count: > 0 };

    public DateTime LoadedAtUtc => new(Interlocked.Read(ref _loadedAtUtcTicks), DateTimeKind.Utc);

    public int ItemCount => _prices?.Count ?? 0;

    public bool TryGetPrice(string marketHashName, out decimal price, out DateTime updatedAtUtc)
    {
        var map = _prices;
        if (map is not null && map.TryGetValue(marketHashName, out price) && price > 0)
        {
            var ticks = Interlocked.Read(ref _loadedAtUtcTicks);
            updatedAtUtc = ticks > 0 ? new DateTime(ticks, DateTimeKind.Utc) : _utcNow();
            return true;
        }

        price = 0;
        updatedAtUtc = default;
        return false;
    }

    /// <summary>
    /// Ensures the CS2 bulk price feed is loaded into memory (from fresh disk cache or HTTP download).
    /// Returns <see langword="true"/> if prices are available in memory; never throws on network/parse failures.
    /// </summary>
    public async Task<bool> EnsureLoadedAsync(CancellationToken ct = default)
    {
        var now = _utcNow();
        if (_prices is { Count: > 0 } && (now - LoadedAtUtc) < _cacheTtl)
            return true;

        await _loadLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = _utcNow();
            if (_prices is { Count: > 0 } && (now - LoadedAtUtc) < _cacheTtl)
                return true;

            // 1. Check fresh local disk cache first (avoids redundant network downloads across app restarts).
            if (File.Exists(_cacheFilePath))
            {
                var fileWriteUtc = File.GetLastWriteTimeUtc(_cacheFilePath);
                if ((now - fileWriteUtc) < _cacheTtl)
                {
                    var fromDisk = await TryLoadFromDiskAsync(ct).ConfigureAwait(false);
                    if (fromDisk is { Count: > 0 })
                    {
                        _prices = fromDisk;
                        Interlocked.Exchange(ref _loadedAtUtcTicks, fileWriteUtc.Ticks);
                        _logger.LogInformation("Loaded {Count} CS2 bulk prices from disk cache", fromDisk.Count);
                        return true;
                    }
                }
            }

            // 2. Download fresh compressed snapshot from CSGOTrader (using If-Modified-Since if cached).
            var downloaded = await TryDownloadAndCacheAsync(ct).ConfigureAwait(false);
            if (downloaded is { Count: > 0 })
            {
                _prices = downloaded;
                Interlocked.Exchange(ref _loadedAtUtcTicks, _utcNow().Ticks);
                _logger.LogInformation("Downloaded {Count} CS2 bulk prices from CSGOTrader", downloaded.Count);
                return true;
            }

            // 3. Fallback to stale disk cache if offline / download failed.
            if (File.Exists(_cacheFilePath))
            {
                var stale = await TryLoadFromDiskAsync(ct).ConfigureAwait(false);
                if (stale is { Count: > 0 })
                {
                    _prices = stale;
                    var writeUtc = File.GetLastWriteTimeUtc(_cacheFilePath);
                    Interlocked.Exchange(ref _loadedAtUtcTicks, writeUtc.Ticks);
                    _logger.LogInformation("Loaded {Count} CS2 bulk prices from stale disk cache", stale.Count);
                    return true;
                }
            }

            return _prices is { Count: > 0 };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CSGOTrader bulk price feed failed — falling back to direct Steam Market");
            return _prices is { Count: > 0 };
        }
        finally
        {
            _loadLock.Release();
        }
    }

    private async Task<Dictionary<string, decimal>?> TryDownloadAndCacheAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, FeedUrl)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher
            };
            req.Headers.TryAddWithoutValidation("Accept", "application/json");

            if (File.Exists(_cacheFilePath))
                req.Headers.IfModifiedSince = new DateTimeOffset(File.GetLastWriteTimeUtc(_cacheFilePath), TimeSpan.Zero);

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.NotModified && File.Exists(_cacheFilePath))
            {
                File.SetLastWriteTimeUtc(_cacheFilePath, _utcNow());
                return await TryLoadFromDiskAsync(ct).ConfigureAwait(false);
            }

            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug("CSGOTrader bulk feed returned HTTP {Status}", resp.StatusCode);
                return null;
            }

            var bytes = await BoundedHttpReader.ReadBytesAsync(resp.Content, MaxFeedResponseBytes, ct)
                .ConfigureAwait(false);
            var parsed = ParseSteamJson(bytes);
            if (parsed.Count == 0)
                return null;

            TrySaveDiskCache(bytes);
            return parsed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to download CSGOTrader bulk price feed");
            return null;
        }
    }

    private async Task<Dictionary<string, decimal>?> TryLoadFromDiskAsync(CancellationToken ct)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync(_cacheFilePath, ct).ConfigureAwait(false);
            return ParseSteamJson(bytes);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read CSGOTrader disk cache at {Path}", _cacheFilePath);
            return null;
        }
    }

    private void TrySaveDiskCache(byte[] bytes)
    {
        string? tmpPath = null;
        try
        {
            var dir = Path.GetDirectoryName(_cacheFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            tmpPath = $"{_cacheFilePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(tmpPath, bytes);
            File.Move(tmpPath, _cacheFilePath, overwrite: true);
            tmpPath = null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to persist CSGOTrader disk cache");
        }
        finally
        {
            if (tmpPath is not null)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
        }
    }

    /// <summary>
    /// Parses CSGOTrader <c>steam.json</c> payload (<c>{ "Item Name": { "last_24h": 1.23, "last_7d": ..., "last_30d": ..., "last_90d": ... } }</c>).
    /// Picks the freshest positive average in priority order: last_24h -&gt; last_7d -&gt; last_30d -&gt; last_90d.
    /// </summary>
    public static Dictionary<string, decimal> ParseSteamJson(ReadOnlyMemory<byte> utf8Json)
    {
        var result = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (utf8Json.IsEmpty)
            return result;

        try
        {
            using var doc = JsonDocument.Parse(utf8Json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return result;

            foreach (var entry in doc.RootElement.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(entry.Name))
                    continue;

                var price = ExtractPrice(entry.Value);
                if (price is > 0)
                    result[entry.Name] = price.Value;
            }
        }
        catch (JsonException)
        {
            return new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        }

        return result;
    }

    public static Dictionary<string, decimal> ParseSteamJson(string json)
        => string.IsNullOrWhiteSpace(json)
            ? new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
            : ParseSteamJson(System.Text.Encoding.UTF8.GetBytes(json));

    private static decimal? ExtractPrice(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var direct) && direct > 0)
            return direct;

        if (value.ValueKind != JsonValueKind.Object)
            return null;

        return TryGetPositiveDecimal(value, "last_24h")
            ?? TryGetPositiveDecimal(value, "last_7d")
            ?? TryGetPositiveDecimal(value, "last_30d")
            ?? TryGetPositiveDecimal(value, "last_90d")
            ?? TryGetPositiveDecimal(value, "price");
    }

    private static decimal? TryGetPositiveDecimal(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop))
            return null;

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var val) && val > 0)
            return val;

        return null;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SIV/1.0");
        return client;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
        _loadLock.Dispose();
    }
}
