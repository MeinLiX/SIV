namespace SIV.Application.DTOs;

public enum CacheScope
{
    Icons,
    Prices,
    Metadata,
    All
}

public sealed record CacheAreaStats(int EntryCount, long SizeBytes);

public sealed record CacheStatsDto(
    CacheAreaStats Icons,
    CacheAreaStats Prices,
    CacheAreaStats Metadata)
{
    public long TotalSizeBytes => Icons.SizeBytes + Prices.SizeBytes + Metadata.SizeBytes;
}
