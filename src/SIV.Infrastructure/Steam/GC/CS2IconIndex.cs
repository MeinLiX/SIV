using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Application.Validation;
using SIV.Infrastructure.Caching;
using SIV.Infrastructure.Http;
using SIV.Infrastructure.Storage;
using System.Buffers;
using System.Text.Json;

namespace SIV.Infrastructure.Steam.GC;

/// <summary>
/// Cached lookup index mapping CS2 economy image paths (e.g. <c>econ/stickers/...</c>,
/// <c>econ/default_generated/weapon_ak47_cu_ak47_cobra_light</c>, <c>econ/weapon_cases/...</c>)
/// to official Steam CDN icon URLs.
/// Uses <see cref="ConditionalHttpFileCache"/> for compressed <c>.json.gz</c> storage,
/// HTTP <c>ETag</c>/304 revalidation, legacy <c>.json</c> fallback, and streaming JSON parsing.
/// </summary>
public sealed class CS2IconIndex : IDisposable
{
    private const string DefaultSourceUrl =
        "https://raw.githubusercontent.com/ByMykel/counter-strike-image-tracker/main/static/images.json";
    internal const string CacheFileName = "cs2_images.json";
    private const long MaxResponseBytes = 25 * 1024 * 1024;
    private const int StreamBufferSize = 65_536;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(7);

    private static readonly HttpClient SharedHttp = SivHttpClientFactory.CreateClient(
        allowAutoRedirect: true,
        userAgent: SivHttpClientFactory.SivUserAgent,
        timeout: TimeSpan.FromSeconds(20),
        maxConnectionsPerServer: 4,
        preferHttp2: true);

    private readonly string _cacheDir;
    private readonly HttpClient _http;
    private readonly ConditionalHttpFileCache _fileCache;
    private readonly bool _ownsFileCache;
    private readonly ILogger<CS2IconIndex> _logger;
    private readonly Func<DateTime> _utcNow;
    private readonly SemaphoreSlim _loadLock = new(1, 1);

    private volatile Dictionary<string, string>? _iconsByPath;
    private int _backgroundRefreshInFlight;
    private int _disposed;

    public CS2IconIndex()
        : this(
            new AppDataPaths().CacheDir,
            SharedHttp,
            fileCache: null,
            NullLogger<CS2IconIndex>.Instance,
            static () => DateTime.UtcNow)
    {
    }

    public CS2IconIndex(
        IAppPaths paths,
        SivHttpClientFactory httpFactory,
        ConditionalHttpFileCache fileCache,
        ILogger<CS2IconIndex> logger)
        : this(
            (paths ?? throw new ArgumentNullException(nameof(paths))).CacheDir,
            (httpFactory ?? throw new ArgumentNullException(nameof(httpFactory))).DefaultClient,
            fileCache ?? throw new ArgumentNullException(nameof(fileCache)),
            logger ?? throw new ArgumentNullException(nameof(logger)),
            static () => DateTime.UtcNow)
    {
    }

    // Preserved signature for CS2ItemsGameSchemaTests reflection coverage.
    internal CS2IconIndex(string cacheDir, HttpClient? httpClient = null, Func<DateTime>? utcNow = null)
        : this(
            cacheDir,
            httpClient ?? SharedHttp,
            fileCache: null,
            NullLogger<CS2IconIndex>.Instance,
            utcNow ?? (static () => DateTime.UtcNow))
    {
    }

    private CS2IconIndex(
        string cacheDir,
        HttpClient httpClient,
        ConditionalHttpFileCache? fileCache,
        ILogger<CS2IconIndex> logger,
        Func<DateTime> utcNow)
    {
        _cacheDir = cacheDir;
        _http = httpClient;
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
        _utcNow = utcNow;
    }

    public bool IsLoaded => _iconsByPath is { Count: > 0 };

    public int EntryCount => _iconsByPath?.Count ?? 0;

    public void WarmUpInBackground()
    {
        if (IsLoaded || Volatile.Read(ref _disposed) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await EnsureLoadedAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "CS2IconIndex background warmup failed");
            }
        });
    }

    public async Task EnsureLoadedAsync(CancellationToken ct = default)
    {
        if (IsLoaded || Volatile.Read(ref _disposed) != 0)
            return;

        await _loadLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsLoaded || Volatile.Read(ref _disposed) != 0)
                return;

            var cached = await ConditionalHttpFileCache.TryReadCachedAsync(
                _cacheDir,
                CacheFileName,
                ParseImagesStreamAsync,
                CacheTtl,
                _utcNow,
                _logger,
                ct).ConfigureAwait(false);

            if (cached.Found && cached.Value is { Count: > 0 })
            {
                _iconsByPath = cached.Value;
                _logger.LogInformation("Loaded {Count} CS2 icon index entries from disk cache (Fresh={IsFresh})", cached.Value.Count, cached.IsFresh);
                if (!cached.IsFresh)
                    TriggerBackgroundRefresh();
                return;
            }

            var fetch = await _fileCache.FetchAndCacheAsync(
                _http,
                DefaultSourceUrl,
                _cacheDir,
                CacheFileName,
                MaxResponseBytes,
                ParseImagesStreamAsync,
                hasExistingInMemoryValue: false,
                getInMemoryValue: null,
                configureRequest: null,
                _utcNow,
                _logger,
                ct).ConfigureAwait(false);

            if (fetch.Value is { Count: > 0 })
            {
                _iconsByPath = fetch.Value;
                _logger.LogInformation("Fetched {Count} CS2 icon index entries ({Outcome})", fetch.Value.Count, fetch.Outcome);
            }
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
            _iconsByPath = null;
            ConditionalHttpFileCache.DeleteEntry(_cacheDir, CacheFileName);
        }
        finally
        {
            _loadLock.Release();
        }
    }

    public CacheAreaStats GetStats()
        => ConditionalHttpFileCache.GetEntryStats(_cacheDir, CacheFileName);

    public bool TryGetIconUrl(string? econPath, out string url)
    {
        url = string.Empty;
        var map = _iconsByPath;
        if (map is null || string.IsNullOrWhiteSpace(econPath))
            return false;

        var normalized = NormalizeEconPath(econPath);
        if (string.IsNullOrEmpty(normalized))
            return false;

        if (map.TryGetValue(normalized, out var direct))
        {
            url = direct;
            return true;
        }

        if (!normalized.StartsWith("econ/", StringComparison.OrdinalIgnoreCase)
            && map.TryGetValue("econ/" + normalized, out var prefixed))
        {
            url = prefixed;
            return true;
        }

        return false;
    }

    public bool TryGetStickerIconUrl(string? stickerMaterial, out string url)
    {
        url = string.Empty;
        if (string.IsNullOrWhiteSpace(stickerMaterial))
            return false;

        var normalized = NormalizeEconPath(stickerMaterial);
        if (TryGetIconUrl(normalized, out url))
            return true;

        if (!normalized.StartsWith("econ/stickers/", StringComparison.OrdinalIgnoreCase))
        {
            var candidate = normalized.StartsWith("stickers/", StringComparison.OrdinalIgnoreCase)
                ? "econ/" + normalized
                : "econ/stickers/" + normalized;

            if (TryGetIconUrl(candidate, out url))
                return true;
        }

        return false;
    }

    public bool TryGetWeaponSkinIconUrl(string? weaponEntityName, string? paintInternalName, out string url)
    {
        url = string.Empty;
        var map = _iconsByPath;
        if (map is null
            || string.IsNullOrWhiteSpace(weaponEntityName)
            || string.IsNullOrWhiteSpace(paintInternalName))
            return false;

        var baseKey = $"econ/default_generated/{weaponEntityName.Trim()}_{paintInternalName.Trim()}";
        if (map.TryGetValue(baseKey + "_light", out var light))
        {
            url = light;
            return true;
        }
        if (map.TryGetValue(baseKey + "_medium", out var medium))
        {
            url = medium;
            return true;
        }
        if (map.TryGetValue(baseKey + "_heavy", out var heavy))
        {
            url = heavy;
            return true;
        }

        return false;
    }

    private void TriggerBackgroundRefresh()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (Interlocked.CompareExchange(ref _backgroundRefreshInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                var fetch = await _fileCache.FetchAndCacheAsync(
                    _http,
                    DefaultSourceUrl,
                    _cacheDir,
                    CacheFileName,
                    MaxResponseBytes,
                    ParseImagesStreamAsync,
                    hasExistingInMemoryValue: _iconsByPath is { Count: > 0 },
                    getInMemoryValue: () => _iconsByPath,
                    configureRequest: null,
                    _utcNow,
                    _logger,
                    CancellationToken.None).ConfigureAwait(false);

                if (fetch.Outcome == ConditionalFetchOutcome.Downloaded && fetch.Value is { Count: > 0 })
                {
                    _iconsByPath = fetch.Value;
                    _logger.LogInformation("Refreshed CS2 icon index in background ({Count} entries)", fetch.Value.Count);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "CS2IconIndex background refresh failed");
            }
            finally
            {
                Interlocked.Exchange(ref _backgroundRefreshInFlight, 0);
            }
        });
    }

    private static Task<Dictionary<string, string>?> ParseImagesStreamAsync(Stream utf8Stream, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var map = ParseImagesJsonStream(utf8Stream, ct);
        return Task.FromResult<Dictionary<string, string>?>(map.Count > 0 ? map : null);
    }

    internal static Dictionary<string, string> ParseImagesJsonStream(Stream utf8Stream, CancellationToken ct = default)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        try
        {
            var state = new JsonReaderState(new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            var buffered = 0;
            var isFinalBlock = false;
            var started = false;
            string? pendingKey = null;
            var skipDepth = 0;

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

                var (consumed, finished) = ProcessImagesChunk(
                    buffer.AsSpan(0, buffered),
                    isFinalBlock,
                    ref state,
                    ref started,
                    ref pendingKey,
                    ref skipDepth,
                    result);

                if (finished || isFinalBlock)
                    break;

                var leftover = buffered - consumed;
                if (consumed == 0)
                {
                    if (buffer.Length >= MaxResponseBytes)
                        throw new InvalidDataException("Single JSON token in icon index exceeded maximum allowed size.");

                    var larger = ArrayPool<byte>.Shared.Rent(Math.Min(buffer.Length * 2, (int)MaxResponseBytes));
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
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return result;
    }

    private static (int Consumed, bool Finished) ProcessImagesChunk(
        ReadOnlySpan<byte> span,
        bool isFinalBlock,
        ref JsonReaderState state,
        ref bool started,
        ref string? pendingKey,
        ref int skipDepth,
        Dictionary<string, string> result)
    {
        var reader = new Utf8JsonReader(span, isFinalBlock, state);

        while (reader.Read())
        {
            if (!started)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    state = reader.CurrentState;
                    return ((int)reader.BytesConsumed, true);
                }
                started = true;
                continue;
            }

            if (skipDepth > 0)
            {
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    skipDepth++;
                else if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray)
                    skipDepth--;
                continue;
            }

            if (reader.TokenType == JsonTokenType.EndObject)
            {
                state = reader.CurrentState;
                return ((int)reader.BytesConsumed, true);
            }

            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                pendingKey = reader.GetString();
                continue;
            }

            if (reader.TokenType == JsonTokenType.String && pendingKey is not null)
            {
                var url = reader.GetString();
                if (!string.IsNullOrWhiteSpace(pendingKey) && SteamCdnUrl.IsAllowed(url))
                    result[NormalizeEconPath(pendingKey)] = url!;
                pendingKey = null;
            }
            else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                skipDepth = 1;
                pendingKey = null;
            }
            else
            {
                pendingKey = null;
            }
        }

        state = reader.CurrentState;
        return ((int)reader.BytesConsumed, false);
    }

    internal static Dictionary<string, string> ParseImagesJson(ReadOnlySpan<byte> utf8Json)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (utf8Json.IsEmpty)
            return result;

        try
        {
            var state = new JsonReaderState(new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            var started = false;
            string? pendingKey = null;
            var skipDepth = 0;
            ProcessImagesChunk(utf8Json, isFinalBlock: true, ref state, ref started, ref pendingKey, ref skipDepth, result);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        return result;
    }

    private static string NormalizeEconPath(string path)
    {
        var trimmed = path.Trim().Replace('\\', '/').TrimStart('/');
        if (trimmed.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return trimmed;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_ownsFileCache)
            _fileCache.Dispose();

        _loadLock.Dispose();
    }
}
