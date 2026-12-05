namespace SIV.Infrastructure.Http;

/// <summary>
/// Parses HTTP <c>Retry-After</c> response headers (both delta-seconds and HTTP-date forms).
/// </summary>
public static class RetryAfterParser
{
    public static TimeSpan? Parse(HttpResponseMessage response, Func<DateTimeOffset>? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(response);

        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is null)
            return null;

        if (retryAfter.Delta is { } delta && delta > TimeSpan.Zero)
            return delta;

        if (retryAfter.Date is { } date)
        {
            var now = utcNow?.Invoke() ?? DateTimeOffset.UtcNow;
            var diff = date - now;
            if (diff > TimeSpan.Zero)
                return diff;
        }

        return null;
    }
}
