using Microsoft.Extensions.Logging.Abstractions;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Enums;
using SIV.Infrastructure.Cache;
using SIV.Infrastructure.Security;
using SIV.Infrastructure.Update;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace SIV.Tests.Infrastructure;

public sealed class IconCacheAndStorageAndUpdateTests : IDisposable
{
    private readonly string _tempDir;

    public IconCacheAndStorageAndUpdateTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "siv-infra-m4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task IconCacheService_IndexesExistingFilesCleansStaleTmpAndCachesAtomically()
    {
        var cacheDir = Path.Combine(_tempDir, "cache_assets");
        Directory.CreateDirectory(cacheDir);

        var preCachedUrl = "https://community.fastly.steamstatic.com/economy/image/existing/256x256";
        var preHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(preCachedUrl))) + ".png";
        var prePath = Path.Combine(cacheDir, preHash);
        await File.WriteAllBytesAsync(prePath, [1, 2, 3, 4]);

        var staleTmp = Path.Combine(cacheDir, "leftover.tmp");
        await File.WriteAllBytesAsync(staleTmp, [9, 9]);

        var downloadUrl = "https://community.fastly.steamstatic.com/economy/image/newicon/256x256";
        var badMagicUrl = "https://community.fastly.steamstatic.com/economy/image/notanimage/256x256";
        var evilHostUrl = "https://evil.com/economy/image/bad/256x256";
        var downloadCalls = 0;
        var handler = new StubHttpHandler(req =>
        {
            Interlocked.Increment(ref downloadCalls);
            byte[] payload = req.RequestUri!.AbsoluteUri.Contains("notanimage", StringComparison.Ordinal)
                ? Encoding.UTF8.GetBytes("<html>not an image</html>")
                : [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
        });

        using var http = new HttpClient(handler);
        var settings = new FakeSettings { EnableIconCache = true };

        var ctor = typeof(IconCacheService).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(string), typeof(ISettingsService), typeof(Microsoft.Extensions.Logging.ILogger<IconCacheService>), typeof(HttpClient), typeof(long), typeof(int)]);
        Assert.NotNull(ctor);

        using var cache = (IconCacheService)ctor!.Invoke([_tempDir, settings, NullLogger<IconCacheService>.Instance, http, 1024L * 1024L, 100]);

        // Stale .tmp cleaned up at startup
        Assert.False(File.Exists(staleTmp));

        // Pre-existing file served from in-memory index
        Assert.Equal(prePath, cache.GetCachedPath(preCachedUrl));

        // Non-Steam host is ignored before hitting HTTP
        cache.QueueForCaching(evilHostUrl);

        // Cache miss -> queue (deduped) -> background atomic write (valid PNG magic bytes)
        Assert.Null(cache.GetCachedPath(downloadUrl));
        cache.QueueForCaching(downloadUrl);
        cache.QueueForCaching(downloadUrl); // duplicate should be ignored

        // HTML payload from Steam CDN must be rejected by image magic-byte check
        cache.QueueForCaching(badMagicUrl);

        string? downloadedPath = null;
        var deadline = Environment.TickCount64 + 3000;
        while (downloadedPath is null && Environment.TickCount64 < deadline)
        {
            await Task.Delay(15);
            downloadedPath = cache.GetCachedPath(downloadUrl);
        }

        Assert.NotNull(downloadedPath);
        Assert.True(File.Exists(downloadedPath));
        Assert.Null(cache.GetCachedPath(badMagicUrl));
        Assert.Null(cache.GetCachedPath(evilHostUrl));
        Assert.True(downloadCalls <= 2); // evilHostUrl never hit HTTP; downloadUrl deduped
        Assert.Empty(Directory.GetFiles(cacheDir, "*.tmp"));
    }

    [Fact]
    public void IconCacheService_EvictIfNeeded_RemovesOldestFilesBeyondCap()
    {
        var cacheDir = Path.Combine(_tempDir, "cache_assets");
        Directory.CreateDirectory(cacheDir);

        for (var i = 0; i < 6; i++)
        {
            var path = Path.Combine(cacheDir, $"icon{i}.png");
            File.WriteAllBytes(path, new byte[100]);
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, i, 0, DateTimeKind.Utc));
        }

        var settings = new FakeSettings { EnableIconCache = true };
        var ctor = typeof(IconCacheService).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(string), typeof(ISettingsService), typeof(Microsoft.Extensions.Logging.ILogger<IconCacheService>), typeof(HttpClient), typeof(long), typeof(int)]);
        using var http = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        using var cache = (IconCacheService)ctor!.Invoke([_tempDir, settings, NullLogger<IconCacheService>.Instance, http, 1024L * 1024L, 4]);

        var evict = typeof(IconCacheService).GetMethod("EvictIfNeeded", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(evict);
        evict!.Invoke(cache, [CancellationToken.None]);

        var remaining = Directory.GetFiles(cacheDir, "*.png").Select(Path.GetFileName).OrderBy(n => n).ToList();
        Assert.True(remaining.Count <= 4);
        Assert.Contains("icon5.png", remaining); // newest kept
        Assert.DoesNotContain("icon0.png", remaining); // oldest evicted
    }

    [Fact]
    public async Task AccountSessionStorage_UsesDpapiCleansLegacyKeysRecoversCorruptJsonAndEvictsOldestOver5()
    {
        // Legacy plaintext DataProtection keys directory should be deleted automatically on startup
        var legacyKeysDir = Path.Combine(_tempDir, "keys");
        Directory.CreateDirectory(legacyKeysDir);
        await File.WriteAllTextAsync(Path.Combine(legacyKeysDir, "key-old.xml"), "<key/>");

        var ctor = typeof(AccountSessionStorage).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(string)]);
        Assert.NotNull(ctor);

        using var storage = (AccountSessionStorage)ctor!.Invoke([_tempDir]);
        Assert.False(Directory.Exists(legacyKeysDir));

        // Legacy non-SIV2 DataProtection blobs must safely return null
        var unprotect = typeof(AccountSessionStorage).GetMethod("UnprotectToken", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(unprotect);
        Assert.Null(unprotect!.Invoke(null, [Encoding.UTF8.GetBytes("legacy-aspnet-dp-blob")]));

        // Corrupt manifest should recover cleanly as empty
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "accounts.json"), "{ broken json");
        Assert.Empty(await storage.GetSavedAccountsAsync());

        // Save 6 accounts -> oldest should be evicted, DPAPI roundtrip succeeds
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 1; i <= 6; i++)
        {
            var acc = new SavedAccount($"user{i}", (1000 + i).ToString(CultureInfo.InvariantCulture), $"User {i}", string.Empty, baseTime.AddHours(i));
            await storage.SaveAccountAsync(acc, $"token-{i}");
        }

        var saved = await storage.GetSavedAccountsAsync();
        Assert.Equal(5, saved.Count);
        Assert.DoesNotContain(saved, a => a.AccountName == "user1");
        Assert.Null(await storage.GetRefreshTokenAsync("user1"));
        Assert.Equal("token-6", await storage.GetRefreshTokenAsync("user6"));

        await storage.RemoveAccountAsync("user6");
        Assert.Null(await storage.GetRefreshTokenAsync("user6"));
        Assert.Equal(4, (await storage.GetSavedAccountsAsync()).Count);
    }

    [Theory]
    [InlineData("1.0.1", "1.0.0", 1)]
    [InlineData("1.0.0", "1.0.0-beta.1", 1)]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.1", 1)]
    [InlineData("1.0.0-beta.10", "1.0.0-beta.2", 1)]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha.beta", -1)]
    [InlineData("v1.2.3+build.45", "1.2.3", 0)]
    [InlineData("0.9.9", "1.0.0", -1)]
    public void GitHubUpdateService_TryCompareSemVer_FollowsSemVer2Precedence(string remote, string local, int expectedSign)
    {
        var method = typeof(GitHubUpdateService).GetMethod("TryCompareSemVer", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);

        object?[] args = [remote, local, 0];
        var ok = (bool)method!.Invoke(null, args)!;
        var cmp = (int)args[2]!;

        Assert.True(ok);
        Assert.Equal(expectedSign, Math.Sign(cmp));
    }

    [Theory]
    [InlineData(Architecture.Arm64, "win-arm64")]
    [InlineData(Architecture.X64, "win-x64")]
    [InlineData(Architecture.X86, "win-x86")]
    public void GitHubUpdateService_GetRuntimeIdentifier_MapsArchitecture(Architecture arch, string expectedRid)
    {
        var method = typeof(GitHubUpdateService).GetMethod("GetRuntimeIdentifier", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var actual = (string)method!.Invoke(null, [arch])!;
        Assert.Equal(expectedRid, actual);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class FakeSettings : ISettingsService
    {
        public int PriceCacheDurationHours { get; set; } = 12;
        public int PriceRequestDelayMs { get; set; } = 2500;
        public int PriceMaxConcurrency { get; set; } = 1;
        public int PriceMaxConsecutiveFailures { get; set; } = 3;
        public int PriceRetryDelaySeconds { get; set; } = 10;
        public bool UseBulkPriceFeed { get; set; } = true;
        public AppTheme Theme { get; set; } = AppTheme.Dark;
        public bool EnableIconCache { get; set; } = true;
        public string UpdateRepoUrl { get; set; } = string.Empty;
        public OpenLinkIn OpenLinkIn { get; set; } = OpenLinkIn.Browser;
        public bool ShowUpdateButton { get; set; } = true;
        public Task SaveAsync() => Task.CompletedTask;
        public Task LoadAsync() => Task.CompletedTask;
    }
}
