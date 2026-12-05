using Microsoft.Extensions.Logging;
using System.Net;

namespace SIV.Infrastructure.Http;

/// <summary>
/// Sends HTTP GET requests while manually following redirects and validating every hop
/// against a caller-supplied URL allowlist (preventing SSRF or HTTPS downgrade via redirects).
/// </summary>
public static class ValidatedRedirectSender
{
    public const int DefaultMaxRedirects = 5;

    public static async Task<HttpResponseMessage?> SendGetAsync(
        HttpClient http,
        string initialUrl,
        Func<string?, Uri?> validateUrl,
        Action<HttpRequestMessage>? configureRequest = null,
        int maxRedirects = DefaultMaxRedirects,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseHeadersRead,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(validateUrl);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRedirects);

        var currentUri = validateUrl(initialUrl);
        if (currentUri is null)
            return null;

        for (var hop = 0; hop <= maxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            configureRequest?.Invoke(request);

            var response = await http.SendAsync(request, completionOption, ct).ConfigureAwait(false);
            if (!IsRedirectStatusCode(response.StatusCode))
                return response;

            var location = response.Headers.Location;
            response.Dispose();

            if (location is null || hop == maxRedirects)
            {
                logger?.LogWarning("Rejected HTTP redirect (missing Location header or exceeded max {MaxRedirects} hops)", maxRedirects);
                return null;
            }

            var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            var validatedNext = validateUrl(nextUri.AbsoluteUri);
            if (validatedNext is null)
            {
                logger?.LogWarning("Blocked HTTP redirect to untrusted host or non-HTTPS URI");
                return null;
            }

            currentUri = validatedNext;
        }

        return null;
    }

    public static bool IsRedirectStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;
}
