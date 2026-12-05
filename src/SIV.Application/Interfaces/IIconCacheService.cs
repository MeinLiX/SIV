using SIV.Application.DTOs;

namespace SIV.Application.Interfaces;

public interface IIconCacheService
{
    bool IsEnabled { get; }
    string? GetCachedPath(string httpUrl);
    void QueueForCaching(string httpUrl);

    void InvalidateUrl(string httpUrl) { }
    Task ClearAsync(CancellationToken ct = default) => Task.CompletedTask;
    Task<CacheAreaStats> GetStatsAsync(CancellationToken ct = default) => Task.FromResult(new CacheAreaStats(0, 0));
}
