using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SIV.Application.Interfaces;
using SIV.Infrastructure.Caching;
using SIV.Infrastructure.Http;
using SIV.Infrastructure.Storage;

namespace SIV.Infrastructure.Steam.GC;

/// <summary>
/// Manages cached CS2 remote schema assets (<c>csgo_english.txt.gz</c> localization and <c>steam.inf</c> client version)
/// backed by <see cref="ConditionalHttpFileCache"/> (ETag/304 + transparent <c>.gz</c> + legacy plain fallback)
/// with in-memory <c>ClientVersion</c> caching so GC hello retries avoid synchronous disk I/O.
/// </summary>
public sealed class CS2SchemaAssetCache : IDisposable
{
    internal const string LocalizationFileName = "csgo_english.txt";
    internal const string SteamInfFileName = "steam.inf";

    private const string LocalizationUrl =
        "https://raw.githubusercontent.com/SteamDatabase/GameTracking-CS2/refs/heads/master/game/csgo/pak01_dir/resource/csgo_english.txt";
    private const string SteamInfUrl =
        "https://raw.githubusercontent.com/SteamDatabase/GameTracking-CS2/refs/heads/master/game/csgo/steam.inf";
    private const long MaxLocalizationResponseBytes = 30L * 1024 * 1024;
    private const long MaxSteamInfResponseBytes = 16 * 1024;
    private static readonly TimeSpan CacheMaxAge = TimeSpan.FromHours(24);

    private static readonly Lazy<CS2SchemaAssetCache> SharedFallback = new(
        static () => new CS2SchemaAssetCache(
            new AppDataPaths().CacheDir,
            SivHttpClientFactory.CreateClient(
                allowAutoRedirect: true,
                userAgent: SivHttpClientFactory.SivUserAgent,
                timeout: TimeSpan.FromSeconds(20),
                maxConnectionsPerServer: 4,
                preferHttp2: true),
            ownsHttpClient: false,
            fileCache: null,
            NullLogger.Instance,
            static () => DateTime.UtcNow),
        LazyThreadSafetyMode.ExecutionAndPublication);

    internal static CS2SchemaAssetCache Shared => SharedFallback.Value;

    private readonly string _cacheDir;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly ConditionalHttpFileCache _fileCache;
    private readonly bool _ownsFileCache;
    private readonly ILogger _logger;
    private readonly Func<DateTime> _utcNow;

    private int _localizationRefreshInFlight;
    private int _steamInfRefreshInFlight;
    private long _cachedClientVersion; // 0 = unset
    private long _cachedClientVersionCheckedTicks;
    private int _disposed;

    public CS2SchemaAssetCache(
        IAppPaths paths,
        SivHttpClientFactory httpFactory,
        ConditionalHttpFileCache fileCache,
        ILogger logger)
        : this(
            (paths ?? throw new ArgumentNullException(nameof(paths))).CacheDir,
            (httpFactory ?? throw new ArgumentNullException(nameof(httpFactory))).DefaultClient,
            ownsHttpClient: false,
            fileCache ?? throw new ArgumentNullException(nameof(fileCache)),
            logger ?? NullLogger.Instance,
            static () => DateTime.UtcNow)
    {
    }

    public CS2SchemaAssetCache(
        string cacheDir,
        HttpClient httpClient,
        ConditionalHttpFileCache? fileCache = null,
        ILogger? logger = null,
        Func<DateTime>? utcNow = null)
        : this(cacheDir, httpClient, ownsHttpClient: false, fileCache, logger ?? NullLogger.Instance, utcNow ?? (static () => DateTime.UtcNow))
    {
    }

    private CS2SchemaAssetCache(
        string cacheDir,
        HttpClient httpClient,
        bool ownsHttpClient,
        ConditionalHttpFileCache? fileCache,
        ILogger logger,
        Func<DateTime> utcNow)
    {
        _cacheDir = cacheDir;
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
        _utcNow = utcNow;
    }

    public string? ResolveCachedLocalizationPath(bool allowBackgroundRefresh, Action<string>? onLocalizationUpdated)
    {
        var (activePath, _) = ConditionalHttpFileCache.ResolveExistingDataPath(_cacheDir, LocalizationFileName);
        var hasValidCache = activePath is not null && CS2LocalizationLoader.IsValidLocalizationFile(activePath);

        if (hasValidCache && activePath is not null)
        {
            if (allowBackgroundRefresh && IsFileStale(activePath))
                TriggerBackgroundLocalizationRefresh(onLocalizationUpdated);

            return activePath;
        }

        if (allowBackgroundRefresh)
            TriggerBackgroundLocalizationRefresh(onLocalizationUpdated);

        return null;
    }

    public uint GetCachedClientVersion(uint fallbackVersion, bool allowBackgroundRefresh = true)
    {
        var now = _utcNow();
        var memVersion = Interlocked.Read(ref _cachedClientVersion);
        var memCheckedTicks = Interlocked.Read(ref _cachedClientVersionCheckedTicks);

        if (memVersion > 0 && memCheckedTicks > 0 && (now - new DateTime(memCheckedTicks, DateTimeKind.Utc)) < CacheMaxAge)
            return (uint)memVersion;

        var (activePath, _) = ConditionalHttpFileCache.ResolveExistingDataPath(_cacheDir, SteamInfFileName);
        uint? parsed = activePath is not null ? TryReadClientVersion(activePath) : null;

        if (parsed.HasValue)
        {
            Interlocked.Exchange(ref _cachedClientVersion, parsed.Value);
            Interlocked.Exchange(ref _cachedClientVersionCheckedTicks, now.Ticks);
        }

        if (allowBackgroundRefresh)
        {
            var needsRefresh = parsed is null || activePath is null || IsFileStale(activePath);
            if (needsRefresh)
                TriggerBackgroundSteamInfRefresh();
        }

        return parsed ?? (memVersion > 0 ? (uint)memVersion : fallbackVersion);
    }

    public async Task<bool> RefreshLocalizationAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        var fetch = await _fileCache.FetchAndCacheAsync(
            _http,
            LocalizationUrl,
            _cacheDir,
            LocalizationFileName,
            MaxLocalizationResponseBytes,
            static (stream, token) =>
            {
                token.ThrowIfCancellationRequested();
                // Enforce the exact multi-line BOM/blank-line HTML-rejection scan without allocating the full 5 MB text.
                return Task.FromResult<string?>(CS2LocalizationLoader.IsValidLocalizationStream(stream) ? "ok" : null);
            },
            hasExistingInMemoryValue: true,
            getInMemoryValue: static () => "ok",
            configureRequest: null,
            _utcNow,
            _logger,
            ct).ConfigureAwait(false);

        return fetch.Outcome == ConditionalFetchOutcome.Downloaded && fetch.Value is not null;
    }

    public async Task<uint?> RefreshSteamInfAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return null;

        var fetch = await _fileCache.FetchAndCacheAsync(
            _http,
            SteamInfUrl,
            _cacheDir,
            SteamInfFileName,
            MaxSteamInfResponseBytes,
            static async (stream, token) =>
            {
                token.ThrowIfCancellationRequested();
                using var reader = new StreamReader(stream, leaveOpen: true);
                var text = await reader.ReadToEndAsync(token).ConfigureAwait(false);
                return TryParseClientVersion(text).HasValue ? text : null;
            },
            hasExistingInMemoryValue: Interlocked.Read(ref _cachedClientVersion) > 0,
            getInMemoryValue: () => Interlocked.Read(ref _cachedClientVersion) > 0
                ? $"ClientVersion={Interlocked.Read(ref _cachedClientVersion)}"
                : null,
            configureRequest: null,
            _utcNow,
            _logger,
            ct).ConfigureAwait(false);

        if (fetch.Value is not null && TryParseClientVersion(fetch.Value) is { } version)
        {
            Interlocked.Exchange(ref _cachedClientVersion, version);
            Interlocked.Exchange(ref _cachedClientVersionCheckedTicks, _utcNow().Ticks);
            return version;
        }

        return null;
    }

    internal static uint? TryReadClientVersion(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return null;

            using var reader = CS2SchemaParser.OpenSchemaReader(path);
            while (reader.ReadLine() is { } line)
            {
                if (TryParseClientVersionLine(line, out var version))
                    return version;
            }
        }
        catch
        {
        }

        return null;
    }

    internal static uint? TryParseClientVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            if (TryParseClientVersionLine(line, out var version))
                return version;
        }

        return null;
    }

    private static bool TryParseClientVersionLine(string line, out uint version)
    {
        version = 0;
        var span = line.AsSpan().Trim();
        if (span.StartsWith("ClientVersion=", StringComparison.OrdinalIgnoreCase))
        {
            var valueSpan = span["ClientVersion=".Length..].Trim();
            if (uint.TryParse(valueSpan, out var parsed) && parsed > 0)
            {
                version = parsed;
                return true;
            }
        }

        return false;
    }

    private bool IsFileStale(string path)
    {
        try
        {
            return (_utcNow() - File.GetLastWriteTimeUtc(path)) >= CacheMaxAge;
        }
        catch
        {
            return true;
        }
    }

    private void TriggerBackgroundLocalizationRefresh(Action<string>? onLocalizationUpdated)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (Interlocked.CompareExchange(ref _localizationRefreshInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                var updated = await RefreshLocalizationAsync(CancellationToken.None).ConfigureAwait(false);
                if (updated && onLocalizationUpdated is not null)
                {
                    var (activePath, _) = ConditionalHttpFileCache.ResolveExistingDataPath(_cacheDir, LocalizationFileName);
                    if (activePath is not null)
                        onLocalizationUpdated(activePath);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Background CS2 localization refresh failed");
            }
            finally
            {
                Interlocked.Exchange(ref _localizationRefreshInFlight, 0);
            }
        });
    }

    private void TriggerBackgroundSteamInfRefresh()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (Interlocked.CompareExchange(ref _steamInfRefreshInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshSteamInfAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Background CS2 steam.inf refresh failed");
            }
            finally
            {
                Interlocked.Exchange(ref _steamInfRefreshInFlight, 0);
            }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_ownsHttpClient)
            _http.Dispose();

        if (_ownsFileCache)
            _fileCache.Dispose();
    }
}
