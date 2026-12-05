using Microsoft.Extensions.Logging;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Infrastructure.Http;
using SteamKit2;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace SIV.Infrastructure.Steam;

public sealed class SteamWebSession : IDisposable
{
    private const string CommunityHost = "steamcommunity.com";
    private static readonly Uri CommunityUri = new($"https://{CommunityHost}");

    private sealed record SessionToken(string AccessToken, DateTime ExpiresUtc);

    private readonly SteamConnectionService _connection;
    private readonly ILogger<SteamWebSession> _logger;
    private readonly IAccountSessionStorage? _accountStorage;
    private readonly CookieContainer _cookies = new();
    private readonly object _cookieLock = new();
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly string _sessionId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));

    private volatile string? _accountName;
    private volatile string? _refreshToken;
    private volatile SessionToken? _token;
    private int _disposed;

    public SteamWebSession(
        SteamConnectionService connection,
        ILogger<SteamWebSession> logger,
        IAccountSessionStorage? accountStorage = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _accountStorage = accountStorage;

        _http = SivHttpClientFactory.CreateClient(
            allowAutoRedirect: true,
            userAgent: SivHttpClientFactory.BrowserUserAgent,
            timeout: TimeSpan.FromSeconds(20),
            maxConnectionsPerServer: 4,
            preferHttp2: true,
            acceptLanguage: "en-US,en;q=0.9",
            cookieContainer: _cookies);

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
    public void SetRefreshToken(string refreshToken, string? accountName = null)
    {
        if (string.IsNullOrEmpty(refreshToken))
            return;

        _refreshToken = refreshToken;
        if (!string.IsNullOrWhiteSpace(accountName))
            _accountName = accountName;
        _token = null;
        ExpireCookies();
    }

    public void Clear()
    {
        _refreshToken = null;
        _accountName = null;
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
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        if (IsAuthenticated)
            return true;

        var refreshToken = _refreshToken;
        var steamId = _connection.SteamId;
        if (refreshToken is null || steamId is null || !_connection.IsLoggedIn)
            return false;

        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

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

            // Steam may rotate the refresh token; keep the freshest one and persist it for future restarts.
            if (!string.IsNullOrEmpty(result.RefreshToken)
                && !string.Equals(result.RefreshToken, refreshToken, StringComparison.Ordinal))
            {
                _refreshToken = result.RefreshToken;
                var accountName = _accountName;
                if (!string.IsNullOrWhiteSpace(accountName))
                    await PersistRotatedRefreshTokenAsync(accountName, result.RefreshToken).ConfigureAwait(false);
            }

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

    internal async Task PersistRotatedRefreshTokenAsync(string accountName, string rotatedRefreshToken)
    {
        if (_accountStorage is null || string.IsNullOrWhiteSpace(accountName) || string.IsNullOrEmpty(rotatedRefreshToken))
            return;

        try
        {
            var savedAccounts = await _accountStorage.GetSavedAccountsAsync().ConfigureAwait(false);
            var existing = savedAccounts.FirstOrDefault(
                a => a.AccountName.Equals(accountName, StringComparison.OrdinalIgnoreCase));

            var updated = existing is not null
                ? existing with { LastLogin = DateTime.UtcNow }
                : new SavedAccount(
                    accountName,
                    _connection.SteamId?.Render() ?? string.Empty,
                    _connection.PersonaName ?? accountName,
                    string.Empty,
                    DateTime.UtcNow);

            await _accountStorage.SaveAccountAsync(updated, rotatedRefreshToken).ConfigureAwait(false);
            _logger.LogDebug("Persisted rotated Steam refresh token for {AccountName}", accountName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist rotated Steam refresh token for {AccountName}", accountName);
        }
    }

    internal void ApplyCookies(ulong steamId64, string accessToken)
    {
        lock (_cookieLock)
        {
            // The cookie value must use the literal separator "||" — CookieContainer sends the value
            // verbatim, so pre-encoding to "%7C%7C" would produce double-encoded garbage on the wire.
            SetCookieLocked("steamLoginSecure", $"{steamId64}||{accessToken}");
            SetCookieLocked("sessionid", _sessionId);
            SetCookieLocked("Steam_Language", "english");
        }
    }

    internal int GetActiveCookieCount()
    {
        lock (_cookieLock)
        {
            var count = 0;
            foreach (Cookie cookie in _cookies.GetCookies(CommunityUri))
            {
                if (!cookie.Expired && !string.IsNullOrEmpty(cookie.Value))
                    count++;
            }
            return count;
        }
    }

    private void SetCookieLocked(string name, string value)
    {
        _cookies.Add(new Cookie(name, value, "/", CommunityHost) { Secure = true });
    }

    private void ExpireCookies()
    {
        lock (_cookieLock)
        {
            foreach (Cookie cookie in _cookies.GetCookies(CommunityUri))
            {
                cookie.Value = string.Empty;
                cookie.Expired = true;
            }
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _connection.LoggedOff -= Clear;
        _connection.Disconnected -= OnDisconnected;
        Clear();
        _http.Dispose();
        _refreshLock.Dispose();
    }
}
