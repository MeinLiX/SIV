using SIV.Application.DTOs;

namespace SIV.Application.Interfaces;

/// <summary>
/// Coordinates cache inspection and invalidation across icon, price, and metadata caches.
/// </summary>
public interface ICacheManagementService
{
    event Action<CacheScope>? CacheCleared;

    Task<CacheStatsDto> GetStatsAsync(CancellationToken ct = default);
    Task ClearAsync(CacheScope scope, CancellationToken ct = default);
}
