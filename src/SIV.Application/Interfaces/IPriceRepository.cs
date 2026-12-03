using SIV.Domain.Entities;

namespace SIV.Application.Interfaces;

public interface IPriceRepository
{
    Task<Price?> GetPriceAsync(string marketHashName, CancellationToken ct = default);
    Task<IReadOnlyList<Price>> GetPricesByNamesAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default);
    Task UpsertPriceAsync(Price price, CancellationToken ct = default);
    Task UpsertPricesAsync(IReadOnlyList<Price> prices, CancellationToken ct = default);
}
