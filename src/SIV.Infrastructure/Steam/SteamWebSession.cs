using Microsoft.Extensions.Logging;
using SteamKit2;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace SIV.Infrastructure.Steam;

public sealed class SteamWebSession : IDisposable
{
    private const string CommunityHost = "steamcommunity.com";
    private static readonly Uri CommunityUri = new($"https://{CommunityHost}");
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36 Edg/149.0.0.0";

    private sealed record SessionToken(string AccessToken, DateTime ExpiresUtc);

    private readonly SteamConnectionService _connection;
    private readonly ILogger<SteamWebSession> _logger;
    private readonly CookieContainer _cookies = new();
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly string _sessionId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));

    private volatile string? _refreshToken;
    private volatile SessionToken? _token;

    public SteamWebSession(SteamConnectionService connection, ILogger<SteamWebSession> logger)
    {
        _connection = connection;
        _logger = logger;

        var handler = new SocketsHttpHandler
        {
            CookieContainer = _cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = 4
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");

        _connection.LoggedOff += Clear;
        _connection.Disconnected += OnDisconnected;
    }

    /// <summary>Shared authenticated client for Steam Community requests.</summary>
    public HttpClient Client => _http;

    public bool IsAuthenticated
    {
        get
        {
            var token = _token;
            return token is not null && DateTime.UtcNow.AddMinutes(5) < token.ExpiresUtc;
        }
    }

    /// <summary>
    /// Provides the refresh token captured during login so the web session can mint
    /// short-lived web access tokens on demand. Called by the auth flow after a successful logon.
    /// </summary>
    public void SetRefreshToken(string refreshToken)
    {
        if (string.IsNullOrEmpty(refreshToken))
            return;

        _refreshToken = refreshToken;
        _token = null;
        ExpireCookies();
    }

    public void Clear()
    {
        _refreshToken = null;
        _token = null;
        ExpireCookies();
    }

    /// <summary>
    /// Ensures a valid <c>steamLoginSecure</c> cookie is present on <see cref="Client"/>.
    /// Returns <see langword="false"/> when no authenticated session is available, in which case
    /// callers may still proceed unauthenticated (subject to anonymous rate limits).
    /// </summary>
    public async Task<bool> EnsureAuthenticatedAsync(CancellationToken ct = default)
    {
        if (IsAuthenticated)
            return true;

        var refreshToken = _refreshToken;
        var steamId = _connection.SteamId;
        if (refreshToken is null || steamId is null || !_connection.IsLoggedIn)
            return false;

        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsAuthenticated)
                return true;

            refreshToken = _refreshToken;
            steamId = _connection.SteamId;
            if (refreshToken is null || steamId is null || !_connection.IsLoggedIn)
                return false;

            var result = await _connection.Client.Authentication
                .GenerateAccessTokenForAppAsync(steamId, refreshToken)
                .WaitAsync(ct)
                .ConfigureAwait(false);

            if (string.IsNullOrEmpty(result.AccessToken))
                return false;

            // Steam may rotate the refresh token; keep the freshest one for this session.
            if (!string.IsNullOrEmpty(result.RefreshToken))
                _refreshToken = result.RefreshToken;

            var expiresUtc = ReadJwtExpiry(result.AccessToken) ?? DateTime.UtcNow.AddMinutes(15);
            _token = new SessionToken(result.AccessToken, expiresUtc);

            ApplyCookies(steamId.ConvertToUInt64(), result.AccessToken);
            _logger.LogInformation(
                "Steam web session authenticated (token valid until {Expiry:u})", expiresUtc);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to establish an authenticated Steam web session");
            return false;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private void ApplyCookies(ulong steamId64, string accessToken)
    {
        // The cookie value must use the literal separator "||" — CookieContainer sends the value
        // verbatim, so pre-encoding to "%7C%7C" would produce double-encoded garbage on the wire.
        SetCookie("steamLoginSecure", $"{steamId64}||{accessToken}");
        SetCookie("sessionid", _sessionId);
        SetCookie("Steam_Language", "english");
    }

    private void SetCookie(string name, string value)
    {
        _cookies.Add(new Cookie(name, value, "/", CommunityHost) { Secure = true });
    }

    private void ExpireCookies()
    {
        foreach (Cookie cookie in _cookies.GetCookies(CommunityUri))
        {
            cookie.Value = string.Empty;
            cookie.Expired = true;
        }
    }

    private void OnDisconnected(EResult _) => Clear();

    private static DateTime? ReadJwtExpiry(string jwt)
    {
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2)
                return null;

            using var doc = JsonDocument.Parse(Base64UrlDecode(parts[1]));
            if (doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var unix))
                return DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
        }
        catch
        {
            // Malformed token payload — fall back to a conservative default expiry.
        }

        return null;
    }

    private static byte[] Base64UrlDecode(string input)
    {
        var s = input.Replace('-', '+').Replace('_', '/');
        s += (s.Length % 4) switch { 2 => "==", 3 => "=", _ => string.Empty };
        return Convert.FromBase64String(s);
    }

    public void Dispose()
    {
        _connection.LoggedOff -= Clear;
        _connection.Disconnected -= OnDisconnected;
        Clear();
        _http.Dispose();
        _refreshLock.Dispose();
    }
}
