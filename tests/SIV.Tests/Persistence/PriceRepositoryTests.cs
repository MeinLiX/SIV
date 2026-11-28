using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SIV.Domain.Entities;
using SIV.Infrastructure.Persistence;
using Xunit;

namespace SIV.Tests.Persistence;

public class PriceRepositoryTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly TestDbContextFactory _factory;
    private readonly PriceRepository _repository;

    public PriceRepositoryTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<SivDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(new SqlitePragmaInterceptor())
            .Options;

        _factory = new TestDbContextFactory(options);
        using var db = _factory.CreateDbContext();
        SivDbContext.ConfigureDatabase(db);

        _repository = new PriceRepository(_factory);
    }

    public void Dispose()
    {
        _connection.Dispose();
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
    public async Task ConfigureDatabase_EnablesWalModeAndMigratesLegacyPricesTable()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "siv-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "legacy.db");

        try
        {
            // Simulate a legacy database lacking RequestUrl and IsUnavailable columns
            await using (var rawConn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await rawConn.OpenAsync();
                await using var create = rawConn.CreateCommand();
                create.CommandText = """
                    CREATE TABLE Prices (
                        Id INTEGER NOT NULL CONSTRAINT PK_Prices PRIMARY KEY AUTOINCREMENT,
                        MarketHashName TEXT NOT NULL,
                        PriceUSD REAL NULL,
                        Source TEXT NOT NULL,
                        UpdatedAt TEXT NOT NULL
                    );
                    """;
                await create.ExecuteNonQueryAsync();
            }

            var options = new DbContextOptionsBuilder<SivDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .AddInterceptors(new SqlitePragmaInterceptor())
                .Options;

            await using (var db = new SivDbContext(options))
            {
                SivDbContext.ConfigureDatabase(db);

                var conn = db.Database.GetDbConnection();
                await using var journalCmd = conn.CreateCommand();
                journalCmd.CommandText = "PRAGMA journal_mode;";
                var journalMode = (string?)await journalCmd.ExecuteScalarAsync();
                Assert.Equal("wal", journalMode, ignoreCase: true);

                var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                await using var colsCmd = conn.CreateCommand();
                colsCmd.CommandText = "PRAGMA table_info(Prices);";
                await using var reader = await colsCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    columns.Add(reader.GetString(1));

                Assert.Contains("RequestUrl", columns);
                Assert.Contains("IsUnavailable", columns);
            }

            SqliteConnection.ClearAllPools();
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class TestDbContextFactory(DbContextOptions<SivDbContext> options) : IDbContextFactory<SivDbContext>
    {
        public SivDbContext CreateDbContext() => new(options);
    }
}
