using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SIV.Domain.Entities;
using System.Data.Common;

namespace SIV.Infrastructure.Persistence;

public sealed class SivDbContext : DbContext
{
    public DbSet<Price> Prices => Set<Price>();
    public DbSet<PriceFetchSession> PriceFetchSessions => Set<PriceFetchSession>();
    public DbSet<PriceFetchQueueItem> PriceFetchQueue => Set<PriceFetchQueueItem>();

    public SivDbContext(DbContextOptions<SivDbContext> options) : base(options) { }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Price>(e =>
        {
            e.HasKey(p => p.Id);
            e.HasIndex(p => p.MarketHashName).IsUnique();
            e.Property(p => p.PriceUSD).HasColumnType("REAL");
            e.Property(p => p.RequestUrl).HasDefaultValue(string.Empty);
            e.Property(p => p.IsUnavailable).HasDefaultValue(false);
        });

        modelBuilder.Entity<PriceFetchSession>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.Status).HasConversion<string>();
        });

        modelBuilder.Entity<PriceFetchQueueItem>(e =>
        {
            e.HasKey(q => q.Id);
            e.Property(q => q.Status).HasConversion<string>();
            e.HasIndex(q => new { q.SessionId, q.Status });
        });
    }

    public static void ConfigureDatabase(SivDbContext db)
    {
        db.Database.EnsureCreated();
        db.Database.OpenConnection();
        var conn = db.Database.GetDbConnection();

        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
            pragma.ExecuteNonQuery();
        }

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_info(Prices)";
            using var reader = cmd.ExecuteReader();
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
}

public sealed class SqlitePragmaInterceptor : DbConnectionInterceptor
{
    private const string PragmaSql = "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = PragmaSql;
        cmd.ExecuteNonQuery();
        base.ConnectionOpened(connection, eventData);
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = PragmaSql;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await base.ConnectionOpenedAsync(connection, eventData, cancellationToken).ConfigureAwait(false);
    }
}
