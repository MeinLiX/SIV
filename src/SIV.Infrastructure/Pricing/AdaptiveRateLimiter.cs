using SIV.Application.DTOs;
using SIV.Application.Interfaces;

namespace SIV.Infrastructure.Pricing;

public sealed class AdaptiveRateLimiter : ISteamMarketRateLimiter, IDisposable
{
    private static readonly int[] CooldownStepsSeconds = [30, 60, 180, 300];
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(30);

    private readonly object _gate = new();
    private readonly ISettingsService? _settings;
    private readonly int _decreaseStepMs;
    private readonly double _jitterFraction;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<double> _nextRandom;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    private int _minDelayMs;
    private int _maxDelayMs;
    private double _currentDelayMs;
    private DateTime _nextSlotUtc;
    private DateTime _blockedUntilUtc = DateTime.MinValue;
    private int _consecutiveThrottles;
    private bool _isRateLimited;
    private int _disposed;

    public event Action<RateLimitStatus>? OnRateLimitStateChanged;

    public AdaptiveRateLimiter(ISettingsService settings)
        : this(
            initialDelayMs: Math.Clamp((settings ?? throw new ArgumentNullException(nameof(settings))).PriceRequestDelayMs, 200, 30000),
            minDelayMs: Math.Clamp(settings.PriceRequestDelayMs, 200, 30000),
            maxDelayMs: Math.Max(30000, Math.Clamp(settings.PriceRequestDelayMs, 200, 30000) * 2))
    {
        _settings = settings;
        _settings.SettingsChanged += OnSettingsChanged;
    }

    public AdaptiveRateLimiter(
        int initialDelayMs,
        int minDelayMs,
        int maxDelayMs,
        int decreaseStepMs = 50,
        double jitterFraction = 0.25,
        Func<DateTime>? utcNow = null,
        Func<double>? nextRandom = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _utcNow = utcNow ?? (static () => DateTime.UtcNow);
        _nextRandom = nextRandom ?? (static () => Random.Shared.NextDouble());
        _delayAsync = delayAsync ?? (static (ts, token) => Task.Delay(ts, token));
        _minDelayMs = Math.Max(1, minDelayMs);
        _maxDelayMs = Math.Max(_minDelayMs, maxDelayMs);
        _decreaseStepMs = Math.Max(1, decreaseStepMs);
        _jitterFraction = Math.Clamp(jitterFraction, 0.0, 0.5);
        _currentDelayMs = Math.Clamp(initialDelayMs, _minDelayMs, _maxDelayMs);
        _nextSlotUtc = _utcNow();
    }

    public int CurrentDelayMs
    {
        get { lock (_gate) return (int)_currentDelayMs; }
    }

    public bool IsCircuitOpen
    {
        get { lock (_gate) return _blockedUntilUtc > _utcNow(); }
    }

    public DateTime? BlockedUntilUtc
    {
        get
        {
            lock (_gate)
                return _blockedUntilUtc > _utcNow() ? _blockedUntilUtc : null;
        }
    }

    public RateLimitStatus CurrentStatus
    {
        get
        {
            lock (_gate)
            {
                var now = _utcNow();
                var open = _blockedUntilUtc > now;
                return BuildStatusLocked(open, open ? _blockedUntilUtc : null);
            }
        }
    }

    public void Configure(int baseDelayMs, int minDelayMs, int maxDelayMs)
    {
        lock (_gate)
        {
            _minDelayMs = Math.Max(1, minDelayMs);
            _maxDelayMs = Math.Max(_minDelayMs, maxDelayMs);
            _currentDelayMs = Math.Clamp(baseDelayMs, _minDelayMs, _maxDelayMs);
        }
    }

    /// <summary>
    /// Waits for any active 429 circuit-breaker cooldown and then reserves the next jittered request slot.
    /// If the circuit breaker trips while a caller is waiting on a pre-reserved slot, it re-checks
    /// after waking and waits out the full cooldown before proceeding.
    /// </summary>
    public async Task WaitAsync(CancellationToken ct = default)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            TimeSpan waitTime;
            bool waitedForCircuit;
            RateLimitStatus? clearedStatus = null;

            lock (_gate)
            {
                var now = _utcNow();
                if (_blockedUntilUtc > now)
                {
                    waitTime = _blockedUntilUtc - now;
                    waitedForCircuit = true;
                }
                else
                {
                    if (_isRateLimited)
                    {
                        _isRateLimited = false;
                        clearedStatus = BuildStatusLocked(false, null);
                    }

                    waitedForCircuit = false;
                    var jitterFactor = 1.0 + ((_nextRandom() * 2.0 - 1.0) * _jitterFraction);
                    var delayMs = Math.Max(1.0, _currentDelayMs * jitterFactor);

                    if (_nextSlotUtc <= now)
                    {
                        waitTime = TimeSpan.Zero;
                        _nextSlotUtc = now.AddMilliseconds(delayMs);
                    }
                    else
                    {
                        waitTime = _nextSlotUtc - now;
                        _nextSlotUtc = _nextSlotUtc.AddMilliseconds(delayMs);
                    }
                }
            }

            if (clearedStatus is not null)
                NotifyStateChanged(clearedStatus);

            if (waitTime > TimeSpan.Zero)
                await _delayAsync(waitTime, ct).ConfigureAwait(false);

            if (waitedForCircuit)
                continue;

            // Ensure no other worker tripped the circuit breaker while we waited for our slot.
            if (!IsCircuitOpen)
                return;
        }
    }

    /// <summary>A request succeeded — reset throttle streak and speed up slightly toward min delay.</summary>
    public void ReportSuccess()
    {
        RateLimitStatus? clearedStatus = null;
        lock (_gate)
        {
            _consecutiveThrottles = 0;
            _currentDelayMs = Math.Max(_minDelayMs, _currentDelayMs - _decreaseStepMs);
            if (_isRateLimited && _blockedUntilUtc <= _utcNow())
            {
                _isRateLimited = false;
                clearedStatus = BuildStatusLocked(false, null);
            }
        }

        if (clearedStatus is not null)
            NotifyStateChanged(clearedStatus);
    }

    /// <summary>
    /// Steam returned HTTP 429 — trip the global circuit breaker using Retry-After (if present)
    /// or exponential backoff (30s -> 60s -> 180s -> 300s) and push scheduled slots past the cooldown.
    /// </summary>
    public void ReportThrottled(TimeSpan? retryAfter = null)
    {
        RateLimitStatus status;
        lock (_gate)
        {
            var now = _utcNow();
            _consecutiveThrottles++;
            _currentDelayMs = Math.Min(_maxDelayMs, Math.Max(_currentDelayMs * 2, _minDelayMs * 2));

            TimeSpan cooldown;
            if (retryAfter is { } ra && ra > TimeSpan.Zero)
            {
                cooldown = ra > MaxRetryAfter ? MaxRetryAfter : ra;
            }
            else
            {
                var stepIndex = Math.Min(_consecutiveThrottles - 1, CooldownStepsSeconds.Length - 1);
                cooldown = TimeSpan.FromSeconds(CooldownStepsSeconds[stepIndex]);
            }

            var candidateUntil = now + cooldown;
            if (candidateUntil > _blockedUntilUtc)
                _blockedUntilUtc = candidateUntil;

            if (_nextSlotUtc < _blockedUntilUtc)
                _nextSlotUtc = _blockedUntilUtc;

            _isRateLimited = true;
            status = BuildStatusLocked(true, _blockedUntilUtc);
        }

        NotifyStateChanged(status);
    }

    /// <summary>A transient/non-throttle error — back off modestly without tripping the circuit breaker.</summary>
    public void ReportError()
    {
        lock (_gate)
            _currentDelayMs = Math.Min(_maxDelayMs, _currentDelayMs + _decreaseStepMs * 2);
    }

    private void OnSettingsChanged()
    {
        if (_settings is null || Volatile.Read(ref _disposed) != 0)
            return;

        var configuredDelay = Math.Clamp(_settings.PriceRequestDelayMs, 200, 30000);
        Configure(configuredDelay, configuredDelay, Math.Max(30000, configuredDelay * 2));
    }

    private RateLimitStatus BuildStatusLocked(bool isRateLimited, DateTime? cooldownUntilUtc)
    {
        string? message = null;
        if (isRateLimited && cooldownUntilUtc.HasValue)
        {
            var remainingSeconds = Math.Max(1, (int)Math.Ceiling((cooldownUntilUtc.Value - _utcNow()).TotalSeconds));
            message = $"Steam Market rate limited — resuming in {remainingSeconds}s";
        }

        return new RateLimitStatus(
            isRateLimited,
            cooldownUntilUtc,
            _consecutiveThrottles,
            (int)_currentDelayMs,
            message);
    }

    private void NotifyStateChanged(RateLimitStatus status)
    {
        var handlers = OnRateLimitStateChanged;
        if (handlers is null)
            return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<RateLimitStatus>)handler)(status);
            }
            catch
            {
                // Never let a UI subscriber exception break rate-limiter state transitions.
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_settings is not null)
            _settings.SettingsChanged -= OnSettingsChanged;
    }
}
