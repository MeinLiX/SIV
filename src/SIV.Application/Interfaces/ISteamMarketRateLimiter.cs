using SIV.Application.DTOs;

namespace SIV.Application.Interfaces;

public interface ISteamMarketRateLimiter
{
    int CurrentDelayMs { get; }
    bool IsCircuitOpen { get; }
    DateTime? BlockedUntilUtc { get; }
    RateLimitStatus CurrentStatus { get; }

    event Action<RateLimitStatus>? OnRateLimitStateChanged;

    Task WaitAsync(CancellationToken ct = default);
    void ReportSuccess();
    void ReportThrottled(TimeSpan? retryAfter = null);
    void ReportError();
    void Configure(int baseDelayMs, int minDelayMs, int maxDelayMs);
}
