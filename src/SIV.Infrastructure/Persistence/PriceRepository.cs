using Microsoft.Data.Sqlite;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using System.Globalization;
using System.Text;

namespace SIV.Infrastructure.Persistence;

public sealed class PriceRepository : IPriceRepository
{
    private const int SqliteInClauseChunkSize = 500;
    private const string ConnectionPragmasSql = "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
    private const string UpsertSql = """
        INSERT INTO "Prices" ("MarketHashName", "PriceUSD", "Source", "RequestUrl", "UpdatedAt", "IsUnavailable")
        VALUES ($name, $price, $source, $url, $updatedAt, $isUnavailable)
        ON CONFLICT("MarketHashName") DO UPDATE SET
            "PriceUSD" = excluded."PriceUSD",
            "Source" = excluded."Source",
            "RequestUrl" = excluded."RequestUrl",
            "UpdatedAt" = excluded."UpdatedAt",
            "IsUnavailable" = excluded."IsUnavailable";
        """;

    private readonly string _connectionString;

    static PriceRepository()
    {
        SQLitePCL.Batteries_V2.Init();
    }

    public PriceRepository(string connectionStringOrPath)
    {
        if (string.IsNullOrWhiteSpace(connectionStringOrPath))
            throw new ArgumentException("SQLite connection string or path cannot be empty.", nameof(connectionStringOrPath));

        _connectionString = connectionStringOrPath.Contains('=', StringComparison.Ordinal)
            ? connectionStringOrPath
            : new SqliteConnectionStringBuilder { DataSource = connectionStringOrPath }.ToString();
    }

    public void Initialize()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        ConfigureDatabase(conn);
    }

    public static void ConfigureDatabase(SqliteConnection conn)
    {
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
            pragma.ExecuteNonQuery();
        }

        using (var create = conn.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE IF NOT EXISTS "Prices" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_Prices" PRIMARY KEY AUTOINCREMENT,
                    "MarketHashName" TEXT NOT NULL,
                    "PriceUSD" REAL NOT NULL,
                    "Source" TEXT NOT NULL,
                    "RequestUrl" TEXT NOT NULL DEFAULT '',
                    "UpdatedAt" TEXT NOT NULL,
                    "IsUnavailable" INTEGER NOT NULL DEFAULT 0
                );
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_Prices_MarketHashName" ON "Prices" ("MarketHashName");
                """;
            create.ExecuteNonQuery();
        }

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = conn.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(Prices)";
            using var reader = info.ExecuteReader();
            while (reader.Read())
                columns.Add(reader.GetString(1));
        }

        if (!columns.Contains("RequestUrl"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Prices ADD COLUMN RequestUrl TEXT NOT NULL DEFAULT ''";
            alter.ExecuteNonQuery();
        }

        if (!columns.Contains("IsUnavailable"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Prices ADD COLUMN IsUnavailable INTEGER NOT NULL DEFAULT 0";
            alter.ExecuteNonQuery();
        }
    }

    public async Task<Price?> GetPriceAsync(string marketHashName, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(marketHashName))
            return null;

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT "Id", "MarketHashName", "PriceUSD", "Source", "RequestUrl", "UpdatedAt", "IsUnavailable"
            FROM "Prices"
            WHERE "MarketHashName" = $name
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$name", marketHashName);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadPrice(reader) : null;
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

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        var results = new List<Price>(Math.Min(distinct.Length, 1024));

        for (var offset = 0; offset < distinct.Length; offset += SqliteInClauseChunkSize)
        {
            var length = Math.Min(SqliteInClauseChunkSize, distinct.Length - offset);
            await using var cmd = conn.CreateCommand();
            var sb = new StringBuilder(128 + (length * 6));
            sb.Append("""SELECT "Id", "MarketHashName", "PriceUSD", "Source", "RequestUrl", "UpdatedAt", "IsUnavailable" FROM "Prices" WHERE "MarketHashName" IN (""");

            for (var i = 0; i < length; i++)
            {
                if (i > 0) sb.Append(',');
                var paramName = $"$p{i}";
                sb.Append(paramName);
                cmd.Parameters.AddWithValue(paramName, distinct[offset + i]);
            }

            sb.Append(");");
            cmd.CommandText = sb.ToString();

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                results.Add(ReadPrice(reader));
        }

        return results;
    }

    public async Task UpsertPriceAsync(Price price, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(price.MarketHashName))
            return;

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = CreateUpsertCommand(conn);
        BindPrice(cmd, price);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var cmd = CreateUpsertCommand(conn, tx);

        foreach (var incoming in byName.Values)
        {
            BindPrice(cmd, incoming);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var pragma = conn.CreateCommand();
            pragma.CommandText = ConnectionPragmasSql;
            await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static SqliteCommand CreateUpsertCommand(SqliteConnection conn, SqliteTransaction? tx = null)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = UpsertSql;
        cmd.Parameters.Add("$name", SqliteType.Text);
        cmd.Parameters.Add("$price", SqliteType.Real);
        cmd.Parameters.Add("$source", SqliteType.Text);
        cmd.Parameters.Add("$url", SqliteType.Text);
        cmd.Parameters.Add("$updatedAt", SqliteType.Text);
        cmd.Parameters.Add("$isUnavailable", SqliteType.Integer);
        return cmd;
    }

    private static void BindPrice(SqliteCommand cmd, Price price)
    {
        var utc = price.UpdatedAt.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(price.UpdatedAt, DateTimeKind.Utc)
            : price.UpdatedAt.ToUniversalTime();

        cmd.Parameters["$name"].Value = price.MarketHashName;
        cmd.Parameters["$price"].Value = (double)price.PriceUSD;
        cmd.Parameters["$source"].Value = price.Source ?? string.Empty;
        cmd.Parameters["$url"].Value = price.RequestUrl ?? string.Empty;
        cmd.Parameters["$updatedAt"].Value = utc.ToString("O", CultureInfo.InvariantCulture);
        cmd.Parameters["$isUnavailable"].Value = price.IsUnavailable ? 1 : 0;
    }

    private static Price ReadPrice(SqliteDataReader reader)
    {
        var updatedRaw = reader.GetString(5);
        var updatedAt = DateTime.TryParse(
            updatedRaw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : DateTime.MinValue;

        return new Price
        {
            Id = reader.GetInt32(0),
            MarketHashName = reader.GetString(1),
            PriceUSD = reader.GetDecimal(2),
            Source = reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
            RequestUrl = reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
            UpdatedAt = updatedAt,
            IsUnavailable = !reader.IsDBNull(6) && reader.GetInt32(6) != 0
        };
    }
}
