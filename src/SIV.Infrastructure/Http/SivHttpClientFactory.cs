using System.Net;

namespace SIV.Infrastructure.Http;

/// <summary>
/// Centralized DI-managed factory for SIV's <see cref="HttpClient"/> instances with uniform
/// <see cref="SocketsHttpHandler"/> connection pooling, DNS refresh (<c>PooledConnectionLifetime</c>),
/// decompression, and User-Agent configuration.
/// </summary>
public sealed class SivHttpClientFactory : IDisposable
{
    public const string SivUserAgent = "SIV/2.0";
    public const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36 Edg/149.0.0.0";

    public static readonly TimeSpan DefaultPooledConnectionLifetime = TimeSpan.FromMinutes(10);

    private readonly Lazy<HttpClient> _defaultClient;
    private readonly Lazy<HttpClient> _noRedirectClient;
    private readonly Lazy<HttpClient> _steamMarketClient;
    private int _disposed;

    public SivHttpClientFactory()
    {
        _defaultClient = new Lazy<HttpClient>(
            static () => CreateClient(
                allowAutoRedirect: true,
                userAgent: SivUserAgent,
                timeout: TimeSpan.FromSeconds(20),
                maxConnectionsPerServer: 6,
                preferHttp2: true),
            LazyThreadSafetyMode.ExecutionAndPublication);

        _noRedirectClient = new Lazy<HttpClient>(
            static () => CreateClient(
                allowAutoRedirect: false,
                userAgent: SivUserAgent,
                timeout: TimeSpan.FromSeconds(30),
                maxConnectionsPerServer: 6,
                preferHttp2: false),
            LazyThreadSafetyMode.ExecutionAndPublication);

        _steamMarketClient = new Lazy<HttpClient>(
            static () => CreateClient(
                allowAutoRedirect: true,
                userAgent: BrowserUserAgent,
                timeout: TimeSpan.FromSeconds(15),
                maxConnectionsPerServer: 2,
                preferHttp2: true,
                acceptLanguage: "en-US,en;q=0.9"),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public HttpClient DefaultClient
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _defaultClient.Value;
        }
    }

    public HttpClient NoRedirectClient
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _noRedirectClient.Value;
        }
    }

    public HttpClient SteamMarketClient
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _steamMarketClient.Value;
        }
    }

    public static HttpClient CreateClient(
        bool allowAutoRedirect = true,
        string? userAgent = SivUserAgent,
        TimeSpan? timeout = null,
        int maxConnectionsPerServer = 6,
        bool preferHttp2 = true,
        string? acceptLanguage = null,
        CookieContainer? cookieContainer = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = allowAutoRedirect,
            UseCookies = cookieContainer is not null,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = DefaultPooledConnectionLifetime,
            MaxConnectionsPerServer = Math.Max(1, maxConnectionsPerServer)
        };

        if (cookieContainer is not null)
            handler.CookieContainer = cookieContainer;

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(20)
        };

        if (preferHttp2)
        {
            client.DefaultRequestVersion = HttpVersion.Version20;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher;
        }

        if (!string.IsNullOrWhiteSpace(userAgent))
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);

        if (!string.IsNullOrWhiteSpace(acceptLanguage))
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", acceptLanguage);

        return client;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_defaultClient.IsValueCreated)
            _defaultClient.Value.Dispose();

        if (_noRedirectClient.IsValueCreated)
            _noRedirectClient.Value.Dispose();

        if (_steamMarketClient.IsValueCreated)
            _steamMarketClient.Value.Dispose();
    }
}
