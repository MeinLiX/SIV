using Microsoft.Extensions.Logging;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Enums;
using SteamKit2;
using SteamKit2.Authentication;

namespace SIV.Infrastructure.Steam;

public sealed class AuthService : IAuthService, IDisposable
{
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LogonTimeout = TimeSpan.FromSeconds(30);

    private readonly SteamConnectionService _connection;
    private readonly IAccountSessionStorage _accountStorage;
    private readonly SteamWebSession _webSession;
    private readonly ILogger<AuthService> _logger;
    private readonly object _logonLock = new();
    private TaskCompletionSource<SteamUser.LoggedOnCallback>? _logonTcs;
    private int _disposed;

    public bool IsLoggedIn => _connection.IsLoggedIn;
    public string? CurrentSteamId => _connection.SteamId?.Render();

    public AuthService(
        SteamConnectionService connection,
        IAccountSessionStorage accountStorage,
        SteamWebSession webSession,
        ILogger<AuthService> logger)
    {
        _connection = connection;
        _accountStorage = accountStorage;
        _webSession = webSession;
        _logger = logger;
        _connection.LoggedOn += OnLoggedOn;
        _connection.Disconnected += OnDisconnected;
    }

    public async Task<AuthResult> LoginAsync(string username, string password, string? twoFactorCode, CancellationToken ct = default)
    {
        try
        {
            _logger.LogInformation("Login attempt for user {Username}", username);

            if (!_connection.IsConnected)
            {
                var connTask = WaitForConnectionAsync(ct);
                _connection.Start();
                await connTask.ConfigureAwait(false);
            }

            var authSession = await _connection.Client.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails
            {
                Username = username,
                Password = password,
                GuardData = twoFactorCode,
                Authenticator = new UserFormAuthenticator(twoFactorCode),
                IsPersistentSession = true
            }).ConfigureAwait(false);

            var pollResult = await authSession.PollingWaitForResultAsync(ct).ConfigureAwait(false);

            var logonTcs = BeginLogonWait();
            _connection.User.LogOn(CreateLogOnDetails(pollResult.AccountName, pollResult.RefreshToken));

            var logonResult = await WaitForLogonAsync(logonTcs, LogonTimeout, ct).ConfigureAwait(false);

            if (logonResult.Result == EResult.OK)
            {
                _logger.LogInformation("Login successful for {Username}, SteamID: {SteamId}", pollResult.AccountName, _connection.SteamId);
                _webSession.SetRefreshToken(pollResult.RefreshToken, pollResult.AccountName);
                await SaveAccountSessionAsync(pollResult.AccountName, pollResult.RefreshToken, ct).ConfigureAwait(false);
                return new AuthResult(AuthResultType.Success);
            }

            return logonResult.Result switch
            {
                EResult.AccountLoginDeniedNeedTwoFactor => new AuthResult(AuthResultType.MobileAuthRequired, "Mobile authenticator code required"),
                EResult.AccountLogonDenied => new AuthResult(AuthResultType.SteamGuardRequired, "Steam Guard code required"),
                EResult.InvalidPassword => new AuthResult(AuthResultType.InvalidCredentials, "Invalid credentials"),
                EResult.RateLimitExceeded => new AuthResult(AuthResultType.RateLimited, "Rate limited, try later"),
                _ => new AuthResult(AuthResultType.Failed, logonResult.Result.ToString())
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new AuthResult(AuthResultType.Failed, "Login cancelled");
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            _logger.LogError(ex, "Steam credential authentication timed out");
            return new AuthResult(AuthResultType.Failed, "Connection to Steam timed out — please try again");
        }
        catch (AuthenticationException ex)
        {
            _logger.LogError(ex, "Steam credential authentication failed");
            return new AuthResult(AuthResultType.Failed, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Steam credential logon interrupted");
            return new AuthResult(AuthResultType.Failed, ex.Message);
        }
    }

    public async Task<AuthResult> LoginViaQrAsync(Action<string> onChallengeUrlChanged, CancellationToken ct = default)
    {
        try
        {
            _logger.LogInformation("Starting QR code authentication");

            if (!_connection.IsConnected)
            {
                var connTask = WaitForConnectionAsync(ct);
                _connection.Start();
                await connTask.ConfigureAwait(false);
            }

            var authSession = await _connection.Client.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails
            {
                IsPersistentSession = true
            }).ConfigureAwait(false);

            void HandleChallengeUrlChanged()
            {
                if (ct.IsCancellationRequested)
                    return;

                try
                {
                    onChallengeUrlChanged(authSession.ChallengeURL);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "QR challenge URL callback threw");
                }
            }

            HandleChallengeUrlChanged();
            authSession.ChallengeURLChanged += HandleChallengeUrlChanged;
            AuthPollResult pollResult;
            try
            {
                pollResult = await authSession.PollingWaitForResultAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                authSession.ChallengeURLChanged -= HandleChallengeUrlChanged;
            }

            var logonTcs = BeginLogonWait();
            _connection.User.LogOn(CreateLogOnDetails(pollResult.AccountName, pollResult.RefreshToken));

            var logonResult = await WaitForLogonAsync(logonTcs, LogonTimeout, ct).ConfigureAwait(false);

            if (logonResult.Result == EResult.OK)
            {
                _logger.LogInformation("QR login successful for {Username}, SteamID: {SteamId}", pollResult.AccountName, _connection.SteamId);
                _webSession.SetRefreshToken(pollResult.RefreshToken, pollResult.AccountName);
                await SaveAccountSessionAsync(pollResult.AccountName, pollResult.RefreshToken, ct).ConfigureAwait(false);
                return new AuthResult(AuthResultType.Success);
            }

            return new AuthResult(AuthResultType.Failed, logonResult.Result.ToString());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new AuthResult(AuthResultType.Failed, "QR login cancelled");
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            _logger.LogError(ex, "QR authentication timed out");
            return new AuthResult(AuthResultType.Failed, "Connection to Steam timed out — please try again");
        }
        catch (AuthenticationException ex)
        {
            _logger.LogError(ex, "QR authentication failed");
            return new AuthResult(AuthResultType.Failed, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Steam QR logon interrupted");
            return new AuthResult(AuthResultType.Failed, ex.Message);
        }
    }

    public async Task<AuthResult> RestoreAccountSessionAsync(string accountName, CancellationToken ct = default)
    {
        try
        {
            var refreshToken = await _accountStorage.GetRefreshTokenAsync(accountName).ConfigureAwait(false);

            if (refreshToken is null)
                return new AuthResult(AuthResultType.Failed, "No saved session for this account");

            if (!_connection.IsConnected)
            {
                var connTask = WaitForConnectionAsync(ct);
                _connection.Start();
                await connTask.ConfigureAwait(false);
            }

            var logonTcs = BeginLogonWait();
            _connection.User.LogOn(CreateLogOnDetails(accountName, refreshToken));

            var result = await WaitForLogonAsync(logonTcs, LogonTimeout, ct).ConfigureAwait(false);

            if (result.Result == EResult.OK)
            {
                _webSession.SetRefreshToken(refreshToken, accountName);
                await SaveAccountSessionAsync(accountName, refreshToken, ct).ConfigureAwait(false);
                return new AuthResult(AuthResultType.Success);
            }

            return new AuthResult(AuthResultType.Failed, result.Result.ToString());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new AuthResult(AuthResultType.Failed, "Login cancelled");
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            _logger.LogError(ex, "Session restore timed out for {AccountName}", accountName);
            return new AuthResult(AuthResultType.Failed, "Connection to Steam timed out — please try again");
        }
        catch (AuthenticationException ex)
        {
            _logger.LogError(ex, "Session restore authentication failed for {AccountName}", accountName);
            return new AuthResult(AuthResultType.Failed, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Session restore interrupted for {AccountName}", accountName);
            return new AuthResult(AuthResultType.Failed, ex.Message);
        }
    }

    public Task<IReadOnlyList<SavedAccount>> GetSavedAccountsAsync()
        => _accountStorage.GetSavedAccountsAsync();

    public Task RemoveAccountAsync(string accountName)
        => _accountStorage.RemoveAccountAsync(accountName);

    public Task LogoutAsync()
    {
        CancelPendingLogon();
        _webSession.Clear();
        _connection.User.LogOff();
        _connection.Stop();
        return Task.CompletedTask;
    }

    private async Task SaveAccountSessionAsync(string accountName, string refreshToken, CancellationToken ct = default)
    {
        var profile = await FetchProfileAsync(ct).ConfigureAwait(false);
        var steamId = _connection.SteamId?.Render() ?? string.Empty;
        var account = new SavedAccount(
            accountName,
            steamId,
            profile?.DisplayName ?? accountName,
            profile?.AvatarUrl ?? string.Empty,
            DateTime.UtcNow);
        await _accountStorage.SaveAccountAsync(account, refreshToken).ConfigureAwait(false);
    }

    public async Task<SteamPlayerProfile?> FetchProfileAsync(CancellationToken ct = default)
    {
        if (_connection.SteamId is null)
            return null;

        if (string.IsNullOrEmpty(_connection.PersonaName))
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Handler()
            {
                if (!string.IsNullOrEmpty(_connection.PersonaName))
                    tcs.TrySetResult();
            }

            _connection.PersonaStateUpdated += Handler;
            try
            {
                if (string.IsNullOrEmpty(_connection.PersonaName))
                {
                    try
                    {
                        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                    }
                }
            }
            finally
            {
                _connection.PersonaStateUpdated -= Handler;
            }
        }

        var name = _connection.PersonaName;
        if (string.IsNullOrWhiteSpace(name))
            return null;

        string avatarUrl = string.Empty;
        var hash = _connection.AvatarHash;
        if (hash is { Length: > 0 } && !Array.TrueForAll(hash, b => b == 0))
        {
            var hex = Convert.ToHexString(hash).ToLowerInvariant();
            avatarUrl = $"https://avatars.steamstatic.com/{hex}_full.jpg";
        }

        return new SteamPlayerProfile(name, avatarUrl);
    }

    internal Task<SteamUser.LoggedOnCallback> WaitForLogonWithTimeoutAsync(TimeSpan timeout, CancellationToken ct)
    {
        var tcs = BeginLogonWait();
        return WaitForLogonAsync(tcs, timeout, ct);
    }

    private TaskCompletionSource<SteamUser.LoggedOnCallback> BeginLogonWait()
    {
        var tcs = new TaskCompletionSource<SteamUser.LoggedOnCallback>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<SteamUser.LoggedOnCallback>? previous;
        lock (_logonLock)
        {
            previous = _logonTcs;
            _logonTcs = tcs;
        }

        // Cancel any superseded logon waiter so concurrent logins never hang indefinitely.
        previous?.TrySetCanceled();
        return tcs;
    }

    private async Task<SteamUser.LoggedOnCallback> WaitForLogonAsync(
        TaskCompletionSource<SteamUser.LoggedOnCallback> tcs,
        TimeSpan timeout,
        CancellationToken ct)
    {
        try
        {
            return await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_logonLock)
            {
                if (ReferenceEquals(_logonTcs, tcs))
                    _logonTcs = null;
            }
        }
    }

    private void CancelPendingLogon()
    {
        TaskCompletionSource<SteamUser.LoggedOnCallback>? pending;
        lock (_logonLock)
        {
            pending = _logonTcs;
            _logonTcs = null;
        }

        pending?.TrySetCanceled();
    }

    private void OnLoggedOn(SteamUser.LoggedOnCallback cb)
    {
        TaskCompletionSource<SteamUser.LoggedOnCallback>? pending;
        lock (_logonLock)
        {
            pending = _logonTcs;
            _logonTcs = null;
        }

        pending?.TrySetResult(cb);
    }

    private void OnDisconnected(EResult result)
    {
        TaskCompletionSource<SteamUser.LoggedOnCallback>? pending;
        lock (_logonLock)
        {
            pending = _logonTcs;
            _logonTcs = null;
        }

        pending?.TrySetException(new InvalidOperationException($"Disconnected from Steam before login completed ({result})."));
    }

    private async Task WaitForConnectionAsync(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler() => tcs.TrySetResult();
        _connection.Connected += Handler;
        try
        {
            if (_connection.IsConnected)
                return;

            await tcs.Task.WaitAsync(ConnectionTimeout, ct).ConfigureAwait(false);
        }
        finally
        {
            _connection.Connected -= Handler;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _connection.LoggedOn -= OnLoggedOn;
        _connection.Disconnected -= OnDisconnected;
        CancelPendingLogon();
    }

    private static SteamUser.LogOnDetails CreateLogOnDetails(string accountName, string refreshToken)
        => new()
        {
            Username = accountName,
            AccessToken = refreshToken,
            ShouldRememberPassword = true,
            ClientLanguage = "english",
            MachineName = Environment.MachineName
        };
}

file sealed class UserFormAuthenticator : IAuthenticator
{
    private readonly string? _code;

    public UserFormAuthenticator(string? code) => _code = code;

    public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect)
        => Task.FromResult(_code ?? string.Empty);

    public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect)
        => Task.FromResult(_code ?? string.Empty);

    public Task<bool> AcceptDeviceConfirmationAsync()
        => Task.FromResult(true);
}
