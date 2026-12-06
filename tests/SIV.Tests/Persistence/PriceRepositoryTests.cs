using Microsoft.Data.Sqlite;
using SIV.Domain.Entities;
using SIV.Infrastructure.Persistence;
using Xunit;

namespace SIV.Tests.Persistence;

public sealed class PriceRepositoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly PriceRepository _repository;

    public PriceRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "siv-price-repo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "prices.db");

        _repository = new PriceRepository(_dbPath);
        _repository.Initialize();
    }

    public void Dispose()
    {
        _repository.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task UpsertPriceAsync_InsertsAndUpdatesAllFieldsIncludingRequestUrlAndIsUnavailable()
    {
        var initialTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        await _repository.UpsertPriceAsync(new Price
        {
            MarketHashName = "AK-47 | Redline (Field-Tested)",
            PriceUSD = 18.50m,
            Source = "steam_priceoverview",
            RequestUrl = "https://steamcommunity.com/market/priceoverview/?appid=730&market_hash_name=AK-47",
            UpdatedAt = initialTime,
            IsUnavailable = false
        });

        var loaded = await _repository.GetPriceAsync("AK-47 | Redline (Field-Tested)");
        Assert.NotNull(loaded);
        Assert.Equal(18.50m, loaded.PriceUSD);
        Assert.Equal("steam_priceoverview", loaded.Source);
        Assert.Equal("https://steamcommunity.com/market/priceoverview/?appid=730&market_hash_name=AK-47", loaded.RequestUrl);
        Assert.False(loaded.IsUnavailable);

        var updatedTime = initialTime.AddHours(2);
        await _repository.UpsertPriceAsync(new Price
        {
            MarketHashName = "AK-47 | Redline (Field-Tested)",
            PriceUSD = 0m,
            Source = "steam_not_listed",
            RequestUrl = "https://steamcommunity.com/market/priceoverview/?updated=1",
            UpdatedAt = updatedTime,
            IsUnavailable = true
        });

        var reloaded = await _repository.GetPriceAsync("AK-47 | Redline (Field-Tested)");
        Assert.NotNull(reloaded);
        Assert.Equal(0m, reloaded.PriceUSD);
        Assert.Equal("steam_not_listed", reloaded.Source);
        Assert.Equal("https://steamcommunity.com/market/priceoverview/?updated=1", reloaded.RequestUrl);
        Assert.Equal(updatedTime, reloaded.UpdatedAt);
        Assert.True(reloaded.IsUnavailable);
    }

    [Fact]
    public async Task UpsertPricesAsync_BatchesInsertUpdateAndDeduplicatesWithinBatch()
    {
        var t0 = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        await _repository.UpsertPriceAsync(new Price
        {
            MarketHashName = "Existing Item",
            PriceUSD = 1.00m,
            Source = "old",
            RequestUrl = "old-url",
            UpdatedAt = t0
        });

        var t1 = t0.AddHours(1);
        var batch = new List<Price>
        {
            new() { MarketHashName = "Existing Item", PriceUSD = 2.50m, Source = "new", RequestUrl = "new-url", UpdatedAt = t1 },
            new() { MarketHashName = "Duplicate Item", PriceUSD = 5.00m, Source = "first", RequestUrl = "url-1", UpdatedAt = t0 },
            new() { MarketHashName = "Duplicate Item", PriceUSD = 7.25m, Source = "second", RequestUrl = "url-2", UpdatedAt = t1 },
            new() { MarketHashName = "Unlisted Item", PriceUSD = 0m, Source = "steam", RequestUrl = "url-3", UpdatedAt = t1, IsUnavailable = true },
            new() { MarketHashName = "", PriceUSD = 99m, Source = "ignored", UpdatedAt = t1 }
        };

        await _repository.UpsertPricesAsync(batch);

        var fetched = await _repository.GetPricesByNamesAsync(["Existing Item", "Duplicate Item", "Unlisted Item", "Missing"]);
        Assert.Equal(3, fetched.Count);

        var map = fetched.ToDictionary(p => p.MarketHashName);
        Assert.Equal(2.50m, map["Existing Item"].PriceUSD);
        Assert.Equal("new-url", map["Existing Item"].RequestUrl);
        Assert.Equal(7.25m, map["Duplicate Item"].PriceUSD);
        Assert.Equal("second", map["Duplicate Item"].Source);
        Assert.Equal("url-2", map["Duplicate Item"].RequestUrl);
        Assert.True(map["Unlisted Item"].IsUnavailable);
        Assert.Equal(0m, map["Unlisted Item"].PriceUSD);
    }

    [Fact]
    public async Task GetPricesByNamesAsync_ChunksOver500Names_AndReturnsAllMatches()
    {
        const int total = 1250;
        var now = DateTime.UtcNow;
        var prices = Enumerable.Range(0, total)
            .Select(i => new Price
            {
                MarketHashName = $"Item #{i:D4}",
                PriceUSD = i * 0.10m,
                Source = "bulk",
                RequestUrl = $"https://example.test/{i}",
                UpdatedAt = now
            })
            .ToList();

        await _repository.UpsertPricesAsync(prices);

        var queryNames = prices.Select(p => p.MarketHashName)
            .Concat(["Item #0000", "", "NonExistent"])
            .ToList();

        var results = await _repository.GetPricesByNamesAsync(queryNames);
        Assert.Equal(total, results.Count);
        Assert.Equal(124.90m, results.First(p => p.MarketHashName == "Item #1249").PriceUSD);
    }

    [Fact]
    public async Task Initialize_EnablesWalModeMigratesLegacyPricesTableAndReadsEfCoreTimestamps()
    {
        var legacyDbPath = Path.Combine(_tempDir, "legacy.db");

        // Simulate a legacy EF Core SQLite database lacking RequestUrl and IsUnavailable columns.
        // Pooling=False ensures rawConn closes cleanly before migration and checkConn reads fresh
        // on-disk header state instead of reusing rawConn's cached pre-migration pager journal mode.
        var unpooledConnectionString = $"Data Source={legacyDbPath};Pooling=False";
        await using (var rawConn = new SqliteConnection(unpooledConnectionString))
        {
            await rawConn.OpenAsync();
            await using var create = rawConn.CreateCommand();
            create.CommandText = """
                CREATE TABLE Prices (
                    Id INTEGER NOT NULL CONSTRAINT PK_Prices PRIMARY KEY AUTOINCREMENT,
                    MarketHashName TEXT NOT NULL,
                    PriceUSD REAL NOT NULL,
                    Source TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );
                CREATE UNIQUE INDEX IX_Prices_MarketHashName ON Prices (MarketHashName);
                INSERT INTO Prices (MarketHashName, PriceUSD, Source, UpdatedAt)
                VALUES ('Legacy Case', 1.75, 'steam_market', '2026-01-15 08:30:00');
                """;
            await create.ExecuteNonQueryAsync();
        }

        using var legacyRepo = new PriceRepository(legacyDbPath);
        legacyRepo.Initialize();

        await using (var checkConn = new SqliteConnection(unpooledConnectionString))
        {
            await checkConn.OpenAsync();
            await using var journalCmd = checkConn.CreateCommand();
            journalCmd.CommandText = "PRAGMA journal_mode;";
            var journalMode = (string?)await journalCmd.ExecuteScalarAsync();
            Assert.Equal("wal", journalMode, ignoreCase: true);

            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var colsCmd = checkConn.CreateCommand();
            colsCmd.CommandText = "PRAGMA table_info(Prices);";
            await using var reader = await colsCmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                columns.Add(reader.GetString(1));

            Assert.Contains("RequestUrl", columns);
            Assert.Contains("IsUnavailable", columns);
        }

        var legacyRow = await legacyRepo.GetPriceAsync("Legacy Case");
        Assert.NotNull(legacyRow);
        Assert.Equal(1.75m, legacyRow.PriceUSD);
        Assert.Equal(new DateTime(2026, 1, 15, 8, 30, 0, DateTimeKind.Utc), legacyRow.UpdatedAt);
        Assert.False(legacyRow.IsUnavailable);
    }
}
