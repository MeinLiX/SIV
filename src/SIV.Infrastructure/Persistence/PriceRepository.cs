using Microsoft.EntityFrameworkCore;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.Domain.Enums;

namespace SIV.Infrastructure.Persistence;

public sealed class PriceRepository : IPriceRepository
{
    private const int SqliteInClauseChunkSize = 500;
    private readonly IDbContextFactory<SivDbContext> _dbFactory;

    public PriceRepository(IDbContextFactory<SivDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<Price?> GetPriceAsync(string marketHashName, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Prices
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.MarketHashName == marketHashName, ct)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Price>> GetPricesByNamesAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
    {
        if (marketHashNames.Count == 0)
            return [];

        var distinct = marketHashNames
            .Where(n => !string.IsNullOrEmpty(n))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (distinct.Length == 0)
            return [];

        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        if (distinct.Length <= SqliteInClauseChunkSize)
        {
            return await db.Prices
                .AsNoTracking()
                .Where(p => distinct.Contains(p.MarketHashName))
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }

        var results = new List<Price>(distinct.Length);
        for (var offset = 0; offset < distinct.Length; offset += SqliteInClauseChunkSize)
        {
            var length = Math.Min(SqliteInClauseChunkSize, distinct.Length - offset);
            var chunk = distinct.AsSpan(offset, length).ToArray();
            var batch = await db.Prices
                .AsNoTracking()
                .Where(p => chunk.Contains(p.MarketHashName))
                .ToListAsync(ct)
                .ConfigureAwait(false);
            results.AddRange(batch);
        }

        return results;
    }

    public async Task UpsertPriceAsync(Price price, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var existing = await db.Prices
            .FirstOrDefaultAsync(p => p.MarketHashName == price.MarketHashName, ct)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            existing.PriceUSD = price.PriceUSD;
            existing.Source = price.Source;
            existing.RequestUrl = price.RequestUrl;
            existing.UpdatedAt = price.UpdatedAt;
            existing.IsUnavailable = price.IsUnavailable;
        }
        else
        {
            db.Prices.Add(price);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task UpsertPricesAsync(IReadOnlyList<Price> prices, CancellationToken ct = default)
    {
        if (prices.Count == 0)
            return;

        // Deduplicate within the batch, keeping the latest entry per MarketHashName.
        var byName = new Dictionary<string, Price>(prices.Count, StringComparer.Ordinal);
        foreach (var price in prices)
        {
            if (!string.IsNullOrEmpty(price.MarketHashName))
                byName[price.MarketHashName] = price;
        }

        if (byName.Count == 0)
            return;

        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        var names = byName.Keys.ToArray();
        var existingMap = new Dictionary<string, Price>(names.Length, StringComparer.Ordinal);

        for (var offset = 0; offset < names.Length; offset += SqliteInClauseChunkSize)
        {
            var length = Math.Min(SqliteInClauseChunkSize, names.Length - offset);
            var chunk = names.AsSpan(offset, length).ToArray();
            var existingChunk = await db.Prices
                .Where(p => chunk.Contains(p.MarketHashName))
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var row in existingChunk)
                existingMap[row.MarketHashName] = row;
        }

        var toInsert = new List<Price>();
        foreach (var incoming in byName.Values)
        {
            if (existingMap.TryGetValue(incoming.MarketHashName, out var existing))
            {
                existing.PriceUSD = incoming.PriceUSD;
                existing.Source = incoming.Source;
                existing.RequestUrl = incoming.RequestUrl;
                existing.UpdatedAt = incoming.UpdatedAt;
                existing.IsUnavailable = incoming.IsUnavailable;
            }
            else
            {
                toInsert.Add(incoming);
            }
        }

        if (toInsert.Count > 0)
            db.Prices.AddRange(toInsert);

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<PriceFetchSession?> GetActiveSessionAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.PriceFetchSessions
            .AsNoTracking()
            .Where(s => s.Status == SessionStatus.InProgress || s.Status == SessionStatus.Paused)
            .OrderByDescending(s => s.StartedAt)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<PriceFetchSession> CreateSessionAsync(PriceFetchSession session, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.PriceFetchSessions.Add(session);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return session;
    }

    public async Task UpdateSessionAsync(PriceFetchSession session, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.PriceFetchSessions.Update(session);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task AddQueueItemsAsync(IEnumerable<PriceFetchQueueItem> items, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.PriceFetchQueue.AddRange(items);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PriceFetchQueueItem>> GetPendingQueueItemsAsync(int sessionId, int batchSize, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.PriceFetchQueue
            .AsNoTracking()
            .Where(q => q.SessionId == sessionId && q.Status == FetchItemStatus.Pending)
            .OrderBy(q => q.Id)
            .Take(batchSize)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task UpdateQueueItemAsync(PriceFetchQueueItem item, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.PriceFetchQueue.Update(item);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> GetQueueCountByStatusAsync(int sessionId, FetchItemStatus status, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.PriceFetchQueue
            .CountAsync(q => q.SessionId == sessionId && q.Status == status, ct)
            .ConfigureAwait(false);
    }
}
