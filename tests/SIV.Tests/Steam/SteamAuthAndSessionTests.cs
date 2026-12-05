using Microsoft.Extensions.Logging.Abstractions;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Enums;
using SIV.Infrastructure.Steam;
using SIV.Infrastructure.Steam.GC;
using SteamKit2;
using System.Reflection;
using Xunit;

namespace SIV.Tests.Steam;

public class SteamAuthAndSessionTests
{
    [Fact]
    public async Task AuthService_RestoreAccountSessionAsync_HandlesMissingAccountAndCancellationWithoutThrowing()
    {
        var storage = new InMemoryAccountStorage();
        using var conn = new SteamConnectionService();
        using var webSession = new SteamWebSession(conn, NullLogger<SteamWebSession>.Instance, storage);
        using var auth = new AuthService(conn, storage, webSession, NullLogger<AuthService>.Instance);

        var missing = await auth.RestoreAccountSessionAsync("unknown_user");
        Assert.Equal(AuthResultType.Failed, missing.Type);
        Assert.NotNull(missing.Message);
        Assert.Contains("No saved session", missing.Message);

        await storage.SaveAccountAsync(
            new SavedAccount("alice", "STEAM_0:1:123", "Alice", string.Empty, DateTime.UtcNow),
            "refresh-token-1");

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var cancelled = await auth.RestoreAccountSessionAsync("alice", cts.Token);
        Assert.Equal(AuthResultType.Failed, cancelled.Type);
        Assert.NotNull(cancelled.Message);
        Assert.Contains("cancelled", cancelled.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AuthService_WaitForLogon_TimesOutFailsOnDisconnectAndCancelsSupersededWaiter()
    {
        var storage = new InMemoryAccountStorage();
        using var conn = new SteamConnectionService();
        using var webSession = new SteamWebSession(conn, NullLogger<SteamWebSession>.Instance, storage);
        using var auth = new AuthService(conn, storage, webSession, NullLogger<AuthService>.Instance);

        var waitMethod = typeof(AuthService).GetMethod(
            "WaitForLogonWithTimeoutAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(waitMethod);

        var raiseDisconnect = typeof(SteamConnectionService).GetMethod(
            "RaiseDisconnectedForTest",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(raiseDisconnect);

        // 1. Timeout must fail cleanly instead of hanging forever.
        var timeoutTask = (Task<SteamUser.LoggedOnCallback>)waitMethod!.Invoke(auth, [TimeSpan.FromMilliseconds(40), CancellationToken.None])!;
        await Assert.ThrowsAsync<TimeoutException>(() => timeoutTask);

        // 2. Disconnect must fail pending logon immediately.
        var disconnectTask = (Task<SteamUser.LoggedOnCallback>)waitMethod.Invoke(auth, [TimeSpan.FromSeconds(30), CancellationToken.None])!;
        raiseDisconnect!.Invoke(conn, [EResult.NoConnection]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => disconnectTask.WaitAsync(TimeSpan.FromSeconds(2)));

        // 3. Concurrent second logon supersedes first waiter cleanly instead of stranding it.
        var firstTask = (Task<SteamUser.LoggedOnCallback>)waitMethod.Invoke(auth, [TimeSpan.FromSeconds(30), CancellationToken.None])!;
        var secondTask = (Task<SteamUser.LoggedOnCallback>)waitMethod.Invoke(auth, [TimeSpan.FromMilliseconds(40), CancellationToken.None])!;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstTask.WaitAsync(TimeSpan.FromSeconds(2)));
        await Assert.ThrowsAsync<TimeoutException>(() => secondTask);
    }

    [Fact]
    public async Task SteamWebSession_SynchronizesCookieMutationsAndPersistsRotatedRefreshToken()
    {
        var storage = new InMemoryAccountStorage();
        await storage.SaveAccountAsync(
            new SavedAccount("alice", "STEAM_0:1:42", "Alice Display", "https://avatars.steamstatic.com/abc_full.jpg", DateTime.UtcNow.AddDays(-1)),
            "old-refresh-token");

        using var conn = new SteamConnectionService();
        using var webSession = new SteamWebSession(conn, NullLogger<SteamWebSession>.Instance, storage);

        var applyCookies = typeof(SteamWebSession).GetMethod("ApplyCookies", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var getCookieCount = typeof(SteamWebSession).GetMethod("GetActiveCookieCount", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var persistRotated = typeof(SteamWebSession).GetMethod("PersistRotatedRefreshTokenAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Stress concurrent ApplyCookies + Clear across threads (must not throw on CookieContainer).
        var workers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 50; i++)
            {
                applyCookies.Invoke(webSession, [76561198000000000UL, $"jwt-{i}"]);
                _ = (int)getCookieCount.Invoke(webSession, null)!;
                webSession.Clear();
            }
        }));
        await Task.WhenAll(workers);

        applyCookies.Invoke(webSession, [76561198000000000UL, "jwt-final"]);
        Assert.Equal(3, (int)getCookieCount.Invoke(webSession, null)!);
        webSession.Clear();
        Assert.Equal(0, (int)getCookieCount.Invoke(webSession, null)!);

        // Verify rotated refresh token is persisted while preserving account profile metadata.
        await (Task)persistRotated.Invoke(webSession, ["alice", "new-rotated-refresh-token"])!;
        Assert.Equal("new-rotated-refresh-token", await storage.GetRefreshTokenAsync("alice"));
        var saved = (await storage.GetSavedAccountsAsync()).Single();
        Assert.Equal("Alice Display", saved.DisplayName);
        Assert.Equal("https://avatars.steamstatic.com/abc_full.jpg", saved.AvatarUrl);
    }

    [Fact]
    public void GCServiceFactory_DisposesCachedServiceOnDisconnectAndCreatesFreshServiceAfterReset()
    {
        using var conn = new SteamConnectionService();
        using var webSession = new SteamWebSession(conn, NullLogger<SteamWebSession>.Instance);
        var cs2 = new CS2GameDefinition();
        using var factory = new GCServiceFactory(conn, webSession, [cs2], NullLoggerFactory.Instance, []);

        var first = factory.Create(cs2);
        Assert.Same(first, factory.Create(cs2));

        var raiseDisconnect = typeof(SteamConnectionService).GetMethod(
            "RaiseDisconnectedForTest",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        raiseDisconnect.Invoke(conn, [EResult.NoConnection]);

        var second = factory.Create(cs2);
        Assert.NotSame(first, second);
    }

    private sealed class InMemoryAccountStorage : IAccountSessionStorage
    {
        private readonly Dictionary<string, (SavedAccount Account, string Token)> _entries = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyList<SavedAccount>> GetSavedAccountsAsync()
            => Task.FromResult<IReadOnlyList<SavedAccount>>(_entries.Values.Select(v => v.Account).ToList());

        public Task SaveAccountAsync(SavedAccount account, string refreshToken)
        {
            _entries[account.AccountName] = (account, refreshToken);
            return Task.CompletedTask;
        }

        public Task<string?> GetRefreshTokenAsync(string accountName)
            => Task.FromResult(_entries.TryGetValue(accountName, out var entry) ? entry.Token : null);

        public Task RemoveAccountAsync(string accountName)
        {
            _entries.Remove(accountName);
            return Task.CompletedTask;
        }
    }
}
