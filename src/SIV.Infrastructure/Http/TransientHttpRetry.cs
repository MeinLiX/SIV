using System.Net;

namespace SIV.Infrastructure.Http;

/// <summary>
/// Lightweight exponential-backoff-with-jitter retry helper for transient HTTP and network failures.
/// </summary>
public static class TransientHttpRetry
{
    private static readonly TimeSpan DefaultBaseDelay = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan DefaultMaxDelay = TimeSpan.FromSeconds(10);

    public static bool IsTransientStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    public static bool IsTransientException(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: null } => true,
        HttpRequestException { StatusCode: { } code } => IsTransientStatusCode(code),
        TimeoutException => true,
        IOException => true,
        _ => false
    };

    public static async Task<T> ExecuteAsync<T>(
        Func<int, CancellationToken, Task<T>> operation,
        Func<Exception, bool>? shouldRetry = null,
        int maxAttempts = 3,
        TimeSpan? baseDelay = null,
        TimeSpan? maxDelay = null,
        Func<double>? nextRandom = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);

        var retryPredicate = shouldRetry ?? IsTransientException;
        var initialDelay = baseDelay ?? DefaultBaseDelay;
        var ceilingDelay = maxDelay ?? DefaultMaxDelay;
        var rand = nextRandom ?? (static () => Random.Shared.NextDouble());
        var wait = delayAsync ?? (static (delay, token) => Task.Delay(delay, token));

        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                return await operation(attempt, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts && retryPredicate(ex))
            {
                var delay = ComputeBackoffDelay(attempt, initialDelay, ceilingDelay, rand());
                if (delay > TimeSpan.Zero)
                    await wait(delay, ct).ConfigureAwait(false);
            }
        }
    }

    public static TimeSpan ComputeBackoffDelay(int attempt, TimeSpan baseDelay, TimeSpan maxDelay, double randomUnit)
    {
        var expFactor = Math.Pow(2, Math.Max(0, attempt - 1));
        var rawMs = Math.Min(maxDelay.TotalMilliseconds, baseDelay.TotalMilliseconds * expFactor);
        var jitter = 0.75 + (Math.Clamp(randomUnit, 0.0, 1.0) * 0.5); // +/- 25%
        var jitteredMs = Math.Clamp(rawMs * jitter, 0.0, maxDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(jitteredMs);
    }
}
