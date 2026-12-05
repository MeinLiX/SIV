using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;

namespace SIV.Updater;

internal static class UpdateDownloader
{
    internal const int DownloadRetryMaxAttempts = 3;
    internal static readonly TimeSpan DownloadRetryDelay = TimeSpan.FromSeconds(3);
    internal const long MaxDownloadBytes = 512L * 1024 * 1024; // 512 MB
    internal const int MaxRedirects = 5;
    private static readonly TimeSpan ProgressReportInterval = TimeSpan.FromMilliseconds(250);

    private static readonly HashSet<string> AllowedDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    };

    internal static bool IsAllowedDownloadUrl(string? url, out Uri? parsedUri)
    {
        parsedUri = null;
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !AllowedDownloadHosts.Contains(uri.Host))
        {
            return false;
        }

        parsedUri = uri;
        return true;
    }

    internal static bool IsValidSha256Hex(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash) || hash.Length != 64)
            return false;

        foreach (var c in hash)
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }

        return true;
    }

    internal static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct = default)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexStringLower(hash);
    }

    internal static bool IsTransientDownloadFailure(Exception ex)
    {
        if (ex is IOException or TaskCanceledException)
            return true;

        if (ex is HttpRequestException httpEx)
        {
            if (httpEx.StatusCode is null)
                return true;

            var code = (int)httpEx.StatusCode.Value;
            return httpEx.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                || code >= 500;
        }

        return false;
    }

    internal static async Task DownloadFileWithRetriesAsync(
        string downloadUrl,
        string destinationPath,
        string workDir,
        Action<string> log,
        HttpMessageHandler? customHandler = null,
        long maxDownloadBytes = MaxDownloadBytes,
        TimeSpan? retryDelay = null,
        bool writeConsoleProgress = true,
        CancellationToken ct = default)
    {
        using var ownedHandler = customHandler is null
            ? new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10)
            }
            : null;

        using var http = new HttpClient(customHandler ?? ownedHandler!, disposeHandler: false)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SIV-Updater/2.0");

        var delay = retryDelay ?? DownloadRetryDelay;
        Exception? lastError = null;

        for (var attempt = 1; attempt <= DownloadRetryMaxAttempts; attempt++)
        {
            try
            {
                ReleaseInstaller.TryDeleteFile(destinationPath);

                using var response = await SendWithValidatedRedirectsAsync(http, downloadUrl, ct);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength;
                if (totalBytes.HasValue && totalBytes.Value > maxDownloadBytes)
                {
                    throw new InvalidOperationException(
                        $"Update package exceeds maximum allowed size ({totalBytes.Value} bytes > {maxDownloadBytes} bytes).");
                }

                ReleaseInstaller.EnsureSufficientDiskSpace(
                    workDir,
                    (totalBytes ?? 0) + ReleaseInstaller.DiskSpaceSafetyMarginBytes,
                    log);

                await using var contentStream = await response.Content.ReadAsStreamAsync(ct);
                await using (var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    long downloaded = 0;
                    var progressTimer = Stopwatch.StartNew();
                    var lastReportTicks = 0L;
                    var wroteProgress = false;
                    int bytesRead;

                    while ((bytesRead = await contentStream.ReadAsync(buffer, ct)) > 0)
                    {
                        downloaded += bytesRead;
                        if (downloaded > maxDownloadBytes)
                        {
                            throw new InvalidOperationException(
                                $"Update download exceeded maximum allowed size of {maxDownloadBytes} bytes.");
                        }

                        await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct);

                        if (writeConsoleProgress && totalBytes > 0)
                        {
                            var nowTicks = progressTimer.ElapsedTicks;
                            var elapsedSinceReport = TimeSpan.FromTicks(nowTicks - lastReportTicks);
                            if (elapsedSinceReport >= ProgressReportInterval || downloaded >= totalBytes.Value)
                            {
                                lastReportTicks = nowTicks;
                                wroteProgress = true;
                                var pct = (double)downloaded / totalBytes.Value * 100;
                                Console.Write($"\rDownloading: {pct:F1}% ({downloaded / 1024 / 1024} MB)");
                            }
                        }
                    }

                    if (wroteProgress)
                        Console.WriteLine();

                    log($"Download complete ({downloaded} bytes).");
                }

                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsTransientDownloadFailure(ex) && attempt < DownloadRetryMaxAttempts)
            {
                lastError = ex;
                ReleaseInstaller.TryDeleteFile(destinationPath);
                if (writeConsoleProgress)
                    Console.WriteLine();
                log($"Download attempt {attempt}/{DownloadRetryMaxAttempts} failed: {ex.Message}");
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct);
            }
            catch
            {
                ReleaseInstaller.TryDeleteFile(destinationPath);
                throw;
            }
        }

        throw new InvalidOperationException("Failed to download the update package.", lastError);
    }

    internal static async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(
        HttpClient http,
        string initialUrl,
        CancellationToken ct = default)
    {
        if (!IsAllowedDownloadUrl(initialUrl, out var currentUri) || currentUri is null)
            throw new InvalidOperationException("Download URL is not an allowed HTTPS GitHub URL.");

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

            if (!IsRedirectStatusCode(response.StatusCode))
                return response;

            var location = response.Headers.Location;
            response.Dispose();

            if (location is null)
                throw new InvalidOperationException("Update download redirect is missing a Location header.");

            if (hop == MaxRedirects)
                throw new InvalidOperationException($"Update download exceeded maximum redirect limit ({MaxRedirects}).");

            var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            if (!IsAllowedDownloadUrl(nextUri.AbsoluteUri, out var validatedNext) || validatedNext is null)
            {
                throw new InvalidOperationException(
                    $"Blocked update redirect to untrusted host or non-HTTPS URI: '{nextUri.Scheme}://{nextUri.Host}'.");
            }

            currentUri = validatedNext;
        }

        throw new InvalidOperationException("Failed to resolve update download URL.");
    }

    private static bool IsRedirectStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;
}
