using SIV.Application.DTOs;
using SIV.Application.Interfaces;

namespace SIV.UI.Services;

public sealed class RateLimitMonitor : IDisposable
{
    private readonly IPricingService? _pricingService;
    private readonly UiThreadDispatcher _dispatcher;
    private readonly Action<bool, string> _onStateChanged;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _tickInterval;
    private readonly bool _runCountdownWithoutContext;

    private CancellationTokenSource? _countdownCts;
    private bool _disposed;

    public RateLimitMonitor(
        IPricingService? pricingService,
        UiThreadDispatcher dispatcher,
        Action<bool, string> onStateChanged,
        Func<DateTime>? utcNow = null,
        TimeSpan? tickInterval = null,
        bool runCountdownWithoutContext = false)
    {
        _pricingService = pricingService;
        _dispatcher = dispatcher;
        _onStateChanged = onStateChanged;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _tickInterval = tickInterval ?? TimeSpan.FromSeconds(1);
        _runCountdownWithoutContext = runCountdownWithoutContext;

        if (_pricingService is not null)
        {
            _pricingService.OnRateLimitStateChanged += HandleRateLimitStateChanged;
            ApplyStatus(_pricingService.CurrentRateLimitStatus);
        }
    }

    public static string FormatMessage(RateLimitStatus status, DateTime? utcNow = null)
    {
        if (status.CooldownUntilUtc is { } untilUtc)
        {
            var seconds = (int)Math.Ceiling((untilUtc - (utcNow ?? DateTime.UtcNow)).TotalSeconds);
            if (seconds > 0)
                return $"Steam Market rate limit reached — pausing requests for {seconds}s";
        }

        return string.IsNullOrWhiteSpace(status.Message)
            ? "Steam Market rate limit reached — requests temporarily paused"
            : status.Message;
    }

    private void HandleRateLimitStateChanged(RateLimitStatus status)
    {
        if (_disposed)
            return;

        _dispatcher.Post(() =>
        {
            if (!_disposed)
                ApplyStatus(status);
        });
    }

    private void ApplyStatus(RateLimitStatus status)
    {
        CtsHelper.CancelAndDispose(ref _countdownCts);

        if (!status.IsRateLimited)
        {
            _onStateChanged(false, string.Empty);
            return;
        }

        var now = _utcNow();
        _onStateChanged(true, FormatMessage(status, now));

        if (status.CooldownUntilUtc is { } untilUtc
            && untilUtc > now
            && (_dispatcher.HasContext || _runCountdownWithoutContext))
        {
            var cts = CtsHelper.Replace(ref _countdownCts);
            _ = RunCountdownAsync(status, cts);
        }
    }

    private async Task RunCountdownAsync(RateLimitStatus status, CancellationTokenSource cts)
    {
        try
        {
            using var timer = new PeriodicTimer(_tickInterval);
            while (!_disposed && !cts.IsCancellationRequested && status.CooldownUntilUtc is { } untilUtc)
            {
                if (!await timer.WaitForNextTickAsync(cts.Token))
                    break;

                if (_disposed || cts.IsCancellationRequested)
                    break;

                var now = _utcNow();
                if (untilUtc - now <= TimeSpan.Zero)
                {
                    _dispatcher.Post(() =>
                    {
                        if (!_disposed && !cts.IsCancellationRequested)
                            _onStateChanged(false, string.Empty);
                    });
                    return;
                }

                var message = FormatMessage(status, now);
                _dispatcher.Post(() =>
                {
                    if (!_disposed && !cts.IsCancellationRequested)
                        _onStateChanged(true, message);
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            CtsHelper.TryDisposeIfCurrent(ref _countdownCts, cts);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        if (_pricingService is not null)
            _pricingService.OnRateLimitStateChanged -= HandleRateLimitStateChanged;

        CtsHelper.CancelAndDispose(ref _countdownCts);
    }
}
