namespace SIV.Infrastructure.Pricing;

public sealed class AdaptiveRateLimiter
{
    private readonly int _minDelayMs;
    private readonly int _maxDelayMs;
    private readonly int _decreaseStepMs;
    private readonly object _gate = new();

    private double _currentDelayMs;
    private DateTime _nextSlotUtc = DateTime.UtcNow;

    public AdaptiveRateLimiter(int initialDelayMs, int minDelayMs, int maxDelayMs, int decreaseStepMs = 50)
    {
        _minDelayMs = Math.Max(1, minDelayMs);
        _maxDelayMs = Math.Max(_minDelayMs, maxDelayMs);
        _decreaseStepMs = Math.Max(1, decreaseStepMs);
        _currentDelayMs = Math.Clamp(initialDelayMs, _minDelayMs, _maxDelayMs);
    }

    public int CurrentDelayMs
    {
        get { lock (_gate) return (int)_currentDelayMs; }
    }

    /// <summary>
    /// Reserves the next request slot and waits until it is due.
    /// Multiple workers can call this concurrently: each gets its own scheduled
    /// start time and waits independently — the lock is held only for microseconds.
    /// </summary>
    public async Task WaitAsync(CancellationToken ct)
    {
        TimeSpan waitTime;
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            double delay = _currentDelayMs;

            if (_nextSlotUtc <= now)
            {
                // No backlog — start immediately and schedule the next slot.
                waitTime = TimeSpan.Zero;
                _nextSlotUtc = now.AddMilliseconds(delay);
            }
            else
            {
                // Queue behind the last reserved slot.
                waitTime = _nextSlotUtc - now;
                _nextSlotUtc = _nextSlotUtc.AddMilliseconds(delay);
            }
        }
        // Wait OUTSIDE the lock so other workers can reserve their slots concurrently.
        if (waitTime > TimeSpan.Zero)
            await Task.Delay(waitTime, ct).ConfigureAwait(false);
    }

    /// <summary>A request succeeded — speed up slightly.</summary>
    public void ReportSuccess()
    {
        lock (_gate)
            _currentDelayMs = Math.Max(_minDelayMs, _currentDelayMs - _decreaseStepMs);
    }

    /// <summary>Steam returned HTTP 429 — back off hard.</summary>
    public void ReportThrottled()
    {
        lock (_gate)
            _currentDelayMs = Math.Min(_maxDelayMs, Math.Max(_currentDelayMs * 2, _minDelayMs * 2));
    }

    /// <summary>A transient/non-throttle error — back off modestly.</summary>
    public void ReportError()
    {
        lock (_gate)
            _currentDelayMs = Math.Min(_maxDelayMs, _currentDelayMs + _decreaseStepMs * 2);
    }
}
