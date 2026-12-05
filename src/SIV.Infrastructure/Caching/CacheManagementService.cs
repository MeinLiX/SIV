using Microsoft.Extensions.Logging;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Infrastructure.Pricing;
using SIV.Infrastructure.Steam.GC;
using SIV.Infrastructure.Storage;

namespace SIV.Infrastructure.Caching;

/// <summary>
/// Coordinates cache statistics and synchronized disk + in-memory clearing across
/// icon cache, SQLite/bulk price caches, and CS2 metadata caches.
/// </summary>
public sealed class CacheManagementService : ICacheManagementService
{
    private readonly IAppPaths _paths;
    private readonly IIconCacheService _iconCache;
    private readonly IPriceRepository _priceRepository;
    private readonly CsgoTraderPriceFeed _bulkPriceFeed;
    private readonly CS2IconIndex _iconIndex;
    private readonly ILogger<CacheManagementService> _logger;

    public event Action<CacheScope>? CacheCleared;

    public CacheManagementService(
        IAppPaths paths,
        IIconCacheService iconCache,
        IPriceRepository priceRepository,
        CsgoTraderPriceFeed bulkPriceFeed,
        CS2IconIndex iconIndex,
        ILogger<CacheManagementService> logger)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _iconCache = iconCache ?? throw new ArgumentNullException(nameof(iconCache));
        _priceRepository = priceRepository ?? throw new ArgumentNullException(nameof(priceRepository));
        _bulkPriceFeed = bulkPriceFeed ?? throw new ArgumentNullException(nameof(bulkPriceFeed));
        _iconIndex = iconIndex ?? throw new ArgumentNullException(nameof(iconIndex));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<CacheStatsDto> GetStatsAsync(CancellationToken ct = default)
    {
        var icons = await _iconCache.GetStatsAsync(ct).ConfigureAwait(false);
        var priceDb = await _priceRepository.GetStatsAsync(ct).ConfigureAwait(false);
        var bulkFeed = _bulkPriceFeed.GetStats();
        var prices = new CacheAreaStats(priceDb.EntryCount, priceDb.SizeBytes + bulkFeed.SizeBytes);
        var metadata = ComputeMetadataStats(_paths.CacheDir);

        return new CacheStatsDto(icons, prices, metadata);
    }

    public async Task ClearAsync(CacheScope scope, CancellationToken ct = default)
    {
        _logger.LogInformation("Clearing cache scope {Scope}", scope);

        if (scope is CacheScope.Icons or CacheScope.All)
        {
            await _iconCache.ClearAsync(ct).ConfigureAwait(false);
        }

        if (scope is CacheScope.Prices or CacheScope.All)
        {
            await _priceRepository.ClearAllAsync(ct).ConfigureAwait(false);
            await _bulkPriceFeed.ClearAsync(ct).ConfigureAwait(false);
        }

        if (scope is CacheScope.Metadata or CacheScope.All)
        {
            await _iconIndex.ClearAsync(ct).ConfigureAwait(false);
            ClearOtherMetadataFiles(_paths.CacheDir);
        }

        NotifyCacheCleared(scope);
    }

    private static CacheAreaStats ComputeMetadataStats(string cacheDir)
    {
        if (string.IsNullOrWhiteSpace(cacheDir) || !Directory.Exists(cacheDir))
            return new CacheAreaStats(0, 0);

        var count = 0;
        long totalBytes = 0;

        try
        {
            foreach (var path in Directory.EnumerateFiles(cacheDir))
            {
                var name = Path.GetFileName(path);
                if (name.StartsWith("csgotrader_steam.", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists)
                        continue;

                    totalBytes += info.Length;
                    if (!name.EndsWith(".meta.json", StringComparison.OrdinalIgnoreCase))
                        count++;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return new CacheAreaStats(count, totalBytes);
    }

    private static void ClearOtherMetadataFiles(string cacheDir)
    {
        if (string.IsNullOrWhiteSpace(cacheDir) || !Directory.Exists(cacheDir))
            return;

        try
        {
            foreach (var path in Directory.EnumerateFiles(cacheDir))
            {
                var name = Path.GetFileName(path);
                if (name.StartsWith("csgo_english.txt", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("steam.inf", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("cs2_images.json", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    AtomicFileWriter.TryDeleteFile(path);
                }
            }
        }
        catch
        {
        }
    }

    private void NotifyCacheCleared(CacheScope scope)
    {
        var handlers = CacheCleared;
        if (handlers is null)
            return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<CacheScope>)handler)(scope);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "CacheCleared subscriber threw for scope {Scope}", scope);
            }
        }
    }
}
