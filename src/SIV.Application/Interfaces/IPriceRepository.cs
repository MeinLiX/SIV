using SIV.Application.DTOs;
using SIV.Domain.Entities;

namespace SIV.Application.Interfaces;

public interface IPriceRepository
{
    Task<Price?> GetPriceAsync(string marketHashName, CancellationToken ct = default);
    Task<IReadOnlyList<Price>> GetPricesByNamesAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default);
    Task UpsertPriceAsync(Price price, CancellationToken ct = default);
    Task UpsertPricesAsync(IReadOnlyList<Price> prices, CancellationToken ct = default);

    Task<int> PruneOlderThanAsync(DateTime cutoffUtc, CancellationToken ct = default) => Task.FromResult(0);
    Task<int> ClearAllAsync(CancellationToken ct = default) => Task.FromResult(0);
    Task<CacheAreaStats> GetStatsAsync(CancellationToken ct = default) => Task.FromResult(new CacheAreaStats(0, 0));
}
