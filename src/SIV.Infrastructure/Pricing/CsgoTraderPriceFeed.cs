using Microsoft.Extensions.Logging;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Infrastructure.Caching;
using SIV.Infrastructure.Http;
using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Json;

namespace SIV.Infrastructure.Pricing;

/// <summary>
/// Optional, fail-safe CS2 bulk Steam Market price feed backed by CSGOTrader's
/// public <c>steam.json</c> snapshot (updated ~every 8h, keyless, compressed).
/// Uses <see cref="ConditionalHttpFileCache"/> for compressed <c>.json.gz</c> caching,
/// ETag/IMS 304 revalidation (reusing in-RAM prices with zero disk I/O), legacy <c>.json</c> fallback,
/// and streaming JSON parsing. Never throws on network/parse failures.
/// </summary>
public sealed class CsgoTraderPriceFeed : IDisposable
{
    public const string SourceName = "csgotrader_steam";
    public const int Cs2AppId = 730;
    public const string FeedUrl = "https://prices.csgotrader.app/latest/steam.json";
    internal const string CacheFileName = "csgotrader_steam.json";
    private const long MaxFeedResponseBytes = 50L * 1024 * 1024;
    private const int StreamBufferSize = 65_536;

    private static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromHours(6);

    private readonly string _cacheDirectory;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly ConditionalHttpFileCache _fileCache;
    private readonly bool _ownsFileCache;
    private readonly ILogger<CsgoTraderPriceFeed> _logger;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _cacheTtl;
    private readonly SemaphoreSlim _loadLock = new(1, 1);

    private volatile Dictionary<string, decimal>? _prices;
    private long _loadedAtUtcTicks;
    private int _disposed;

    public CsgoTraderPriceFeed(string cacheDirectory, ILogger<CsgoTraderPriceFeed> logger)
        : this(cacheDirectory, CreateHttpClient(), ownsHttpClient: true, fileCache: null, logger, utcNow: null, cacheTtl: null)
    {
    }

    public CsgoTraderPriceFeed(
        IAppPaths paths,
        SivHttpClientFactory httpFactory,
        ConditionalHttpFileCache fileCache,
        ILogger<CsgoTraderPriceFeed> logger)
        : this(
            (paths ?? throw new ArgumentNullException(nameof(paths))).CacheDir,
            (httpFactory ?? throw new ArgumentNullException(nameof(httpFactory))).DefaultClient,
            ownsHttpClient: false,
            fileCache ?? throw new ArgumentNullException(nameof(fileCache)),
            logger ?? throw new ArgumentNullException(nameof(logger)),
            utcNow: null,
            cacheTtl: null)
    {
    }

    public CsgoTraderPriceFeed(
        string cacheDirectory,
        HttpClient httpClient,
        ILogger<CsgoTraderPriceFeed> logger,
        Func<DateTime>? utcNow = null,
        TimeSpan? cacheTtl = null)
        : this(cacheDirectory, httpClient, ownsHttpClient: false, fileCache: null, logger, utcNow, cacheTtl)
    {
    }

    private CsgoTraderPriceFeed(
        string cacheDirectory,
        HttpClient httpClient,
        bool ownsHttpClient,
        ConditionalHttpFileCache? fileCache,
        ILogger<CsgoTraderPriceFeed> logger,
        Func<DateTime>? utcNow,
        TimeSpan? cacheTtl)
    {
        _cacheDirectory = cacheDirectory;
        _http = httpClient;
        _ownsHttpClient = ownsHttpClient;
        if (fileCache is not null)
        {
            _fileCache = fileCache;
            _ownsFileCache = false;
        }
        else
        {
            _fileCache = new ConditionalHttpFileCache();
            _ownsFileCache = true;
        }

        _logger = logger;
        _utcNow = utcNow ?? (static () => DateTime.UtcNow);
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
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        var now = _utcNow();
        if (_prices is { Count: > 0 } && (now - LoadedAtUtc) < _cacheTtl)
            return true;

        await _loadLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            now = _utcNow();
            if (_prices is { Count: > 0 } && (now - LoadedAtUtc) < _cacheTtl)
                return true;

            // 1. Cold start: check local disk cache first (avoids redundant network downloads across restarts
            //    and avoids a second disk decompression if the cache is stale and revalidation returns 304/error).
            CachedFileReadResult<Dictionary<string, decimal>> staleDiskCandidate = default;
            if (_prices is null)
            {
                var diskRead = await ConditionalHttpFileCache.TryReadCachedAsync(
                    _cacheDirectory,
                    CacheFileName,
                    ParseSteamJsonStreamAsync,
                    _cacheTtl,
                    _utcNow,
                    _logger,
                    ct).ConfigureAwait(false);

                if (diskRead.Found && diskRead.Value is { Count: > 0 })
                {
                    if (diskRead.IsFresh)
                    {
                        _prices = diskRead.Value;
                        Interlocked.Exchange(ref _loadedAtUtcTicks, diskRead.TimestampUtc.Ticks);
                        _logger.LogInformation("Loaded {Count} CS2 bulk prices from disk cache", diskRead.Value.Count);
                        return true;
                    }

                    staleDiskCandidate = diskRead;
                }
            }

            var inMemoryCandidate = _prices ?? staleDiskCandidate.Value;

            // 2. Conditional HTTP fetch (ETag + If-Modified-Since); on 304, reuse already-parsed prices with 0 disk I/O.
            var fetch = await _fileCache.FetchAndCacheAsync(
                _http,
                FeedUrl,
                _cacheDirectory,
                CacheFileName,
                MaxFeedResponseBytes,
                ParseSteamJsonStreamAsync,
                hasExistingInMemoryValue: inMemoryCandidate is { Count: > 0 },
                getInMemoryValue: () => inMemoryCandidate,
                configureRequest: static req =>
                {
                    req.Version = HttpVersion.Version20;
                    req.VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher;
                    req.Headers.TryAddWithoutValidation("Accept", "application/json");
                },
                _utcNow,
                _logger,
                ct).ConfigureAwait(false);

            if (fetch.Outcome is ConditionalFetchOutcome.Downloaded or ConditionalFetchOutcome.NotModified
                && fetch.Value is { Count: > 0 })
            {
                _prices = fetch.Value;
                Interlocked.Exchange(ref _loadedAtUtcTicks, fetch.TimestampUtc.Ticks);
                _logger.LogInformation(
                    "CS2 bulk prices updated ({Outcome}, {Count} items)",
                    fetch.Outcome,
                    fetch.Value.Count);
                return true;
            }

            // 3. Fallback to already-loaded in-RAM prices or already-read stale disk cache if offline / download failed.
            if (_prices is { Count: > 0 })
                return true;

            if (staleDiskCandidate.Found && staleDiskCandidate.Value is { Count: > 0 })
            {
                _prices = staleDiskCandidate.Value;
                Interlocked.Exchange(ref _loadedAtUtcTicks, staleDiskCandidate.TimestampUtc.Ticks);
                _logger.LogInformation("Loaded {Count} CS2 bulk prices from stale disk cache", staleDiskCandidate.Value.Count);
                return true;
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

    public async Task ClearAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        await _loadLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _prices = null;
            Interlocked.Exchange(ref _loadedAtUtcTicks, 0);
            ConditionalHttpFileCache.DeleteEntry(_cacheDirectory, CacheFileName);
        }
        finally
        {
            _loadLock.Release();
        }
    }

    public CacheAreaStats GetStats()
        => ConditionalHttpFileCache.GetEntryStats(_cacheDirectory, CacheFileName);

    /// <summary>
    /// Parses CSGOTrader <c>steam.json</c> payload (<c>{ "Item Name": { "last_24h": 1.23, "last_7d": ..., "last_30d": ..., "last_90d": ... } }</c>).
    /// Picks the freshest positive average in priority order: last_24h -&gt; last_7d -&gt; last_30d -&gt; last_90d -&gt; price.
    /// </summary>
    public static Dictionary<string, decimal> ParseSteamJson(ReadOnlyMemory<byte> utf8Json)
    {
        if (utf8Json.IsEmpty)
            return new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        using var ms = new MemoryStream(utf8Json.ToArray(), writable: false);
        return ParseSteamJsonStream(ms);
    }

    public static Dictionary<string, decimal> ParseSteamJson(string json)
        => string.IsNullOrWhiteSpace(json)
            ? new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
            : ParseSteamJson(Encoding.UTF8.GetBytes(json));

    private static Task<Dictionary<string, decimal>?> ParseSteamJsonStreamAsync(Stream utf8Stream, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var map = ParseSteamJsonStream(utf8Stream, ct);
        return Task.FromResult<Dictionary<string, decimal>?>(map.Count > 0 ? map : null);
    }

    internal static Dictionary<string, decimal> ParseSteamJsonStream(Stream utf8Stream, CancellationToken ct = default)
    {
        var result = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        try
        {
            var state = new JsonReaderState(new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            var parserState = new SteamJsonParserState();
            var buffered = 0;
            var isFinalBlock = false;

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                while (!isFinalBlock && buffered < buffer.Length)
                {
                    var read = utf8Stream.Read(buffer, buffered, buffer.Length - buffered);
                    if (read == 0)
                    {
                        isFinalBlock = true;
                        break;
                    }
                    buffered += read;
                }

                if (buffered == 0 && isFinalBlock)
                    break;

                var (consumed, finished) = ProcessSteamJsonChunk(
                    buffer.AsSpan(0, buffered),
                    isFinalBlock,
                    ref state,
                    ref parserState,
                    result);

                if (finished || isFinalBlock)
                    break;

                var leftover = buffered - consumed;
                if (consumed == 0)
                {
                    if (buffer.Length >= MaxFeedResponseBytes)
                        throw new InvalidDataException("Single JSON token in bulk price feed exceeded maximum allowed size.");

                    var larger = ArrayPool<byte>.Shared.Rent(Math.Min(buffer.Length * 2, (int)MaxFeedResponseBytes));
                    Buffer.BlockCopy(buffer, 0, larger, 0, buffered);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                else
                {
                    if (leftover > 0)
                        Buffer.BlockCopy(buffer, consumed, buffer, 0, leftover);
                    buffered = leftover;
                }
            }
        }
        catch (JsonException)
        {
            return new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return result;
    }

    private struct SteamJsonParserState
    {
        public bool Started;
        public int Depth;
        public string? CurrentItemName;
        public PriceFieldSlot CurrentField;
        public decimal? Last24h;
        public decimal? Last7d;
        public decimal? Last30d;
        public decimal? Last90d;
        public decimal? FallbackPrice;

        public void ResetItemSlots()
        {
            CurrentField = PriceFieldSlot.None;
            Last24h = null;
            Last7d = null;
            Last30d = null;
            Last90d = null;
            FallbackPrice = null;
        }
    }

    private enum PriceFieldSlot
    {
        None,
        Last24h,
        Last7d,
        Last30d,
        Last90d,
        Price
    }

    private static (int Consumed, bool Finished) ProcessSteamJsonChunk(
        ReadOnlySpan<byte> span,
        bool isFinalBlock,
        ref JsonReaderState state,
        ref SteamJsonParserState ps,
        Dictionary<string, decimal> result)
    {
        var reader = new Utf8JsonReader(span, isFinalBlock, state);

        while (reader.Read())
        {
            if (!ps.Started)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    state = reader.CurrentState;
                    return ((int)reader.BytesConsumed, true);
                }

                ps.Started = true;
                ps.Depth = 1;
                continue;
            }

            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    ps.Depth++;
                    if (ps.Depth == 2)
                        ps.ResetItemSlots();
                    break;

                case JsonTokenType.EndObject:
                    if (ps.Depth == 2 && !string.IsNullOrWhiteSpace(ps.CurrentItemName))
                    {
                        var best = ps.Last24h ?? ps.Last7d ?? ps.Last30d ?? ps.Last90d ?? ps.FallbackPrice;
                        if (best is > 0)
                            result[ps.CurrentItemName] = best.Value;
                        ps.CurrentItemName = null;
                        ps.ResetItemSlots();
                    }

                    ps.Depth--;
                    if (ps.Depth <= 0)
                    {
                        state = reader.CurrentState;
                        return ((int)reader.BytesConsumed, true);
                    }
                    break;

                case JsonTokenType.StartArray:
                    ps.Depth++;
                    break;

                case JsonTokenType.EndArray:
                    ps.Depth--;
                    break;

                case JsonTokenType.PropertyName:
                    if (ps.Depth == 1)
                    {
                        ps.CurrentItemName = reader.GetString();
                    }
                    else if (ps.Depth == 2)
                    {
                        ps.CurrentField = ClassifyPriceField(ref reader);
                    }
                    break;

                case JsonTokenType.Number:
                    if (ps.Depth == 1)
                    {
                        if (!string.IsNullOrWhiteSpace(ps.CurrentItemName)
                            && reader.TryGetDecimal(out var direct)
                            && direct > 0)
                        {
                            result[ps.CurrentItemName] = direct;
                        }
                        ps.CurrentItemName = null;
                    }
                    else if (ps.Depth == 2 && ps.CurrentField != PriceFieldSlot.None)
                    {
                        if (reader.TryGetDecimal(out var val) && val > 0)
                        {
                            switch (ps.CurrentField)
                            {
                                case PriceFieldSlot.Last24h: ps.Last24h = val; break;
                                case PriceFieldSlot.Last7d: ps.Last7d = val; break;
                                case PriceFieldSlot.Last30d: ps.Last30d = val; break;
                                case PriceFieldSlot.Last90d: ps.Last90d = val; break;
                                case PriceFieldSlot.Price: ps.FallbackPrice = val; break;
                            }
                        }
                        ps.CurrentField = PriceFieldSlot.None;
                    }
                    break;

                default:
                    if (ps.Depth == 1)
                        ps.CurrentItemName = null;
                    else if (ps.Depth == 2)
                        ps.CurrentField = PriceFieldSlot.None;
                    break;
            }
        }

        state = reader.CurrentState;
        return ((int)reader.BytesConsumed, false);
    }

    private static PriceFieldSlot ClassifyPriceField(ref Utf8JsonReader reader)
    {
        if (reader.ValueTextEquals("last_24h"u8)) return PriceFieldSlot.Last24h;
        if (reader.ValueTextEquals("last_7d"u8)) return PriceFieldSlot.Last7d;
        if (reader.ValueTextEquals("last_30d"u8)) return PriceFieldSlot.Last30d;
        if (reader.ValueTextEquals("last_90d"u8)) return PriceFieldSlot.Last90d;
        if (reader.ValueTextEquals("price"u8)) return PriceFieldSlot.Price;
        return PriceFieldSlot.None;
    }

    private static HttpClient CreateHttpClient()
        => SivHttpClientFactory.CreateClient(
            allowAutoRedirect: true,
            userAgent: SivHttpClientFactory.SivUserAgent,
            timeout: TimeSpan.FromSeconds(20),
            maxConnectionsPerServer: 2,
            preferHttp2: true);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_ownsHttpClient)
            _http.Dispose();
        if (_ownsFileCache)
            _fileCache.Dispose();
        _loadLock.Dispose();
    }
}
