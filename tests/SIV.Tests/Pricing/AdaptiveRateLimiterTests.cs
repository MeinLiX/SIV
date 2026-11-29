using SIV.Application.DTOs;
using SIV.Infrastructure.Pricing;
using Xunit;

namespace SIV.Tests.Pricing;

public class AdaptiveRateLimiterTests
{
    [Fact]
    public async Task WaitAsync_AppliesJitterWithinBounds()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var waits = new List<TimeSpan>();
        var randomValues = new Queue<double>([0.0, 1.0, 0.5]); // -25%, +25%, 0%

        var limiter = new AdaptiveRateLimiter(
            initialDelayMs: 2000,
            minDelayMs: 2000,
            maxDelayMs: 30000,
            jitterFraction: 0.25,
            utcNow: () => now,
            nextRandom: () => randomValues.Dequeue(),
            delayAsync: (ts, _) =>
            {
                waits.Add(ts);
                now += ts;
                return Task.CompletedTask;
            });

        // First call fires immediately, reserves next slot at +1500ms (0.75 * 2000)
        await limiter.WaitAsync();
        Assert.Empty(waits);

        // Second call waits 1500ms, reserves next slot at +2500ms (1.25 * 2000)
        await limiter.WaitAsync();
        Assert.Single(waits);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), waits[0]);

        // Third call waits 2500ms
        await limiter.WaitAsync();
        Assert.Equal(2, waits.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(2500), waits[1]);
    }

    [Fact]
    public void ReportThrottled_EscalatesCircuitBreakerCooldownAndEmitsStatus()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var events = new List<RateLimitStatus>();

        var limiter = new AdaptiveRateLimiter(
            initialDelayMs: 2500,
            minDelayMs: 2500,
            maxDelayMs: 30000,
            utcNow: () => now,
            nextRandom: () => 0.5,
            delayAsync: (ts, _) => { now += ts; return Task.CompletedTask; });

        limiter.OnRateLimitStateChanged += events.Add;

        // 1st 429 -> 30s
        limiter.ReportThrottled();
        Assert.True(limiter.IsCircuitOpen);
        Assert.Equal(now.AddSeconds(30), limiter.BlockedUntilUtc);
        Assert.Equal(5000, limiter.CurrentDelayMs);

        // 2nd 429 -> 60s
        limiter.ReportThrottled();
        Assert.Equal(now.AddSeconds(60), limiter.BlockedUntilUtc);
        Assert.Equal(10000, limiter.CurrentDelayMs);

        // 3rd 429 -> 180s
        limiter.ReportThrottled();
        Assert.Equal(now.AddSeconds(180), limiter.BlockedUntilUtc);

        // 4th 429 -> 300s
        limiter.ReportThrottled();
        Assert.Equal(now.AddSeconds(300), limiter.BlockedUntilUtc);

        // 5th 429 -> stays capped at 300s
        limiter.ReportThrottled();
        Assert.Equal(now.AddSeconds(300), limiter.BlockedUntilUtc);

        Assert.Equal(5, events.Count);
        Assert.All(events, e => Assert.True(e.IsRateLimited));
    }

    [Fact]
    public void ReportThrottled_HonorsRetryAfterAndCapsAt30Minutes()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var limiter = new AdaptiveRateLimiter(
            initialDelayMs: 2500,
            minDelayMs: 2500,
            maxDelayMs: 30000,
            utcNow: () => now);

        limiter.ReportThrottled(TimeSpan.FromSeconds(45));
        Assert.Equal(now.AddSeconds(45), limiter.BlockedUntilUtc);

        limiter.ReportThrottled(TimeSpan.FromHours(2));
        Assert.Equal(now.AddMinutes(30), limiter.BlockedUntilUtc);
    }

    [Fact]
    public async Task WaitAsync_WaitsOutCooldownAndClearsRateLimitState()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var events = new List<RateLimitStatus>();
        var waits = new List<TimeSpan>();

        var limiter = new AdaptiveRateLimiter(
            initialDelayMs: 2000,
            minDelayMs: 2000,
            maxDelayMs: 30000,
            utcNow: () => now,
            nextRandom: () => 0.5,
            delayAsync: (ts, _) =>
            {
                waits.Add(ts);
                now += ts;
                return Task.CompletedTask;
            });

        limiter.OnRateLimitStateChanged += events.Add;

        limiter.ReportThrottled(TimeSpan.FromSeconds(30));
        await limiter.WaitAsync();

        Assert.False(limiter.IsCircuitOpen);
        Assert.Contains(waits, w => w == TimeSpan.FromSeconds(30));
        Assert.Equal(2, events.Count);
        Assert.True(events[0].IsRateLimited);
        Assert.False(events[1].IsRateLimited);
    }

    [Fact]
    public async Task WaitAsync_RechecksCircuitBreakerIfTrippedDuringSlotWait()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var waits = new List<TimeSpan>();
        AdaptiveRateLimiter? limiter = null;
        var trippedOnce = false;

        limiter = new AdaptiveRateLimiter(
            initialDelayMs: 2000,
            minDelayMs: 2000,
            maxDelayMs: 30000,
            utcNow: () => now,
            nextRandom: () => 0.5,
            delayAsync: (ts, _) =>
            {
                waits.Add(ts);
                now += ts;
                if (!trippedOnce && ts == TimeSpan.FromMilliseconds(2000))
                {
                    trippedOnce = true;
                    // Another worker hits 429 just as our slot wait completes
                    limiter!.ReportThrottled(TimeSpan.FromSeconds(30));
                }
                return Task.CompletedTask;
            });

        await limiter.WaitAsync(); // immediate, sets nextSlot = +2s
        await limiter.WaitAsync(); // waits 2s -> circuit trips -> MUST also wait 30s!

        Assert.Equal(2, waits.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(2000), waits[0]);
        Assert.Equal(TimeSpan.FromSeconds(30), waits[1]);
    }

    [Fact]
    public void ReportErrorAndSuccess_AdjustDelayWithoutOpeningCircuit()
    {
        var limiter = new AdaptiveRateLimiter(
            initialDelayMs: 2000,
            minDelayMs: 2000,
            maxDelayMs: 30000,
            decreaseStepMs: 100);

        limiter.ReportError();
        Assert.False(limiter.IsCircuitOpen);
        Assert.Equal(2200, limiter.CurrentDelayMs);

        limiter.ReportSuccess();
        Assert.Equal(2100, limiter.CurrentDelayMs);

        limiter.ReportSuccess();
        limiter.ReportSuccess();
        Assert.Equal(2000, limiter.CurrentDelayMs); // clamped at minDelayMs
    }
}
