namespace SIV.Application.DTOs;

public sealed record RateLimitStatus(
    bool IsRateLimited,
    DateTime? CooldownUntilUtc,
    int ConsecutiveThrottles,
    int CurrentDelayMs,
    string? Message);
