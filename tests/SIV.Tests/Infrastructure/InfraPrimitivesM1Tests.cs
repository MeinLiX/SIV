using Microsoft.Extensions.Logging.Abstractions;
using SIV.Application.Interfaces;
using SIV.Application.Validation;
using SIV.Domain.Enums;
using SIV.Infrastructure;
using SIV.Infrastructure.Http;
using SIV.Infrastructure.Settings;
using SIV.Infrastructure.Storage;
using SIV.Infrastructure.Update;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Xunit;

namespace SIV.Tests.Infrastructure;

public sealed class InfraPrimitivesM1Tests : IDisposable
{
    private const string ValidSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly string _tempDir;

    public InfraPrimitivesM1Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "siv-infra-m1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Theory]
    [InlineData("https://avatars.steamstatic.com/abc_full.jpg", true)]
    [InlineData("https://community.fastly.steamstatic.com/economy/image/abc", true)]
    [InlineData("https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/730/icon.jpg", true)]
    [InlineData("http://community.fastly.steamstatic.com/economy/image/abc", false)]
    [InlineData("https://steamstatic.com/economy/image/abc", false)]
    [InlineData("https://.steamstatic.com/economy/image/abc", false)]
    [InlineData("https://a..b.steamstatic.com/economy/image/abc", false)]
    [InlineData("https://community.fastly.steamstatic.com:8443/economy/image/abc", false)]
    [InlineData("https://user@community.fastly.steamstatic.com/economy/image/abc", false)]
    [InlineData("https://steamstatic.com.evil.com/economy/image/abc", false)]
    [InlineData("file:///C:/Windows/win.ini", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SteamCdnUrl_IsAllowed_EnforcesStrictHttpsAllowlist(string? url, bool expected)
    {
        Assert.Equal(expected, SteamCdnUrl.IsAllowed(url));
        Assert.Equal(expected, SteamCdnUrl.TryValidate(url, out var uri));
        if (expected)
            Assert.NotNull(uri);
        else
            Assert.Null(uri);
    }

    [Fact]
    public void SteamCdnUrl_NormalizeIconUrl_HandlesHashesAndRejectsTraversal()
    {
        Assert.Equal(
            "https://community.fastly.steamstatic.com/economy/image/abc123/256x256",
            SteamCdnUrl.NormalizeIconUrl("abc123", "256x256"));
        Assert.Equal(
            "https://community.fastly.steamstatic.com/economy/image/abc123/360fx360f",
            SteamCdnUrl.NormalizeIconUrl("https://community.fastly.steamstatic.com/economy/image/abc123/360fx360f/", "256x256"));
        Assert.Equal(string.Empty, SteamCdnUrl.NormalizeIconUrl("../../etc/passwd", "256x256"));
        Assert.Equal(string.Empty, SteamCdnUrl.NormalizeIconUrl("econ/tools/casket", "256x256"));
        Assert.Equal(string.Empty, SteamCdnUrl.NormalizeIconUrl("https://evil.com/icon.png", "256x256"));
    }

    [Theory]
    [InlineData("https://github.com/MeinLiX/SIV", true, "MeinLiX", "SIV")]
    [InlineData("https://github.com/MeinLiX/SIV.git", true, "MeinLiX", "SIV")]
    [InlineData("https://github.com/foo..bar/SIV", false, "", "")]
    [InlineData("https://github.com/-leading/SIV", false, "", "")]
    [InlineData("https://github.com/.leading/SIV", false, "", "")]
    [InlineData("https://github.com/owner/repo?q=1", false, "", "")]
    [InlineData("https://github.com/owner/repo#frag", false, "", "")]
    [InlineData("https://github.com:8443/owner/repo", false, "", "")]
    [InlineData("https://user@github.com/owner/repo", false, "", "")]
    [InlineData("http://github.com/owner/repo", false, "", "")]
    [InlineData("https://evil.com/owner/repo", false, "", "")]
    public void GitHubRepoUrl_TryParse_EnforcesCanonicalRules(
        string url, bool expectedValid, string expectedOwner, string expectedRepo)
    {
        var ok = GitHubRepoUrl.TryParse(url, out var owner, out var repo);
        Assert.Equal(expectedValid, ok);
        Assert.Equal(expectedValid, GitHubRepoUrl.IsValid(url));

        if (expectedValid)
        {
            Assert.Equal(expectedOwner, owner);
            Assert.Equal(expectedRepo, repo);
            Assert.True(GitHubRepoUrl.TryNormalize(url, out var normalized));
            Assert.Equal($"https://github.com/{expectedOwner}/{expectedRepo}", normalized);
        }
        else
        {
            Assert.Equal(GitHubRepoUrl.DefaultRepoUrl, GitHubRepoUrl.Sanitize(url));
        }
    }

    [Fact]
    public void GitHubRepoUrl_RejectsOverlongSegments()
    {
        var tooLong = "https://github.com/" + new string('a', 101) + "/repo";
        Assert.False(GitHubRepoUrl.IsValid(tooLong));
    }

    [Fact]
    public void AppDataPaths_MapsAllSubpathsUnderCustomRoot()
    {
        var paths = new AppDataPaths(_tempDir);

        Assert.Equal(_tempDir, paths.RootDir);
        Assert.Equal(Path.Combine(_tempDir, "cache"), paths.CacheDir);
        Assert.Equal(Path.Combine(_tempDir, "cache_assets"), paths.IconCacheDir);
        Assert.Equal(Path.Combine(_tempDir, "siv.db"), paths.DatabasePath);
        Assert.Equal(Path.Combine(_tempDir, "logs"), paths.LogsDir);
        Assert.Equal(Path.Combine(_tempDir, "settings.json"), paths.SettingsPath);
        Assert.Equal(Path.Combine(_tempDir, "tokens"), paths.TokensDir);
        Assert.Equal(Path.Combine(_tempDir, "accounts.json"), paths.AccountsManifestPath);
    }

    [Fact]
    public async Task AtomicFileWriter_WritesTextBytesAndGzipWithoutStrayTempFiles()
    {
        var textPath = Path.Combine(_tempDir, "nested", "sample.txt");
        await AtomicFileWriter.WriteAllTextAsync(textPath, "hello atomic");
        Assert.Equal("hello atomic", await File.ReadAllTextAsync(textPath));

        var binPath = Path.Combine(_tempDir, "nested", "sample.bin");
        byte[] raw = [1, 2, 3, 4, 5, 6];
        await AtomicFileWriter.WriteAllBytesAsync(binPath, raw);
        Assert.Equal(raw, await File.ReadAllBytesAsync(binPath));

        var gzPath = Path.Combine(_tempDir, "nested", "sample.json.gz");
        var payload = Encoding.UTF8.GetBytes("""{"ok":true,"items":[1,2,3]}""");
        await AtomicFileWriter.WriteGzipBytesAsync(gzPath, payload);

        await using (var fs = File.OpenRead(gzPath))
        await using (var gz = new GZipStream(fs, CompressionMode.Decompress))
        using (var sr = new StreamReader(gz, Encoding.UTF8))
        {
            Assert.Equal("""{"ok":true,"items":[1,2,3]}""", await sr.ReadToEndAsync());
        }

        Assert.Empty(Directory.GetFiles(Path.Combine(_tempDir, "nested"), "*.tmp"));

        var staleTmp = Path.Combine(_tempDir, "nested", "orphan.tmp");
        await File.WriteAllTextAsync(staleTmp, "junk");
        var removed = AtomicFileWriter.CleanupStaleTempFiles(Path.Combine(_tempDir, "nested"));
        Assert.Equal(1, removed);
        Assert.False(File.Exists(staleTmp));
    }

    [Fact]
    public async Task BoundedHttpReader_EnforcesMaxBytesOnReadAndTryRead()
    {
        using var smallContent = new StringContent("12345", Encoding.UTF8);
        Assert.Equal("12345", await BoundedHttpReader.ReadStringAsync(smallContent, 10));

        using var oversized1 = new StringContent("12345678901", Encoding.UTF8);
        await Assert.ThrowsAsync<InvalidDataException>(() => BoundedHttpReader.ReadBytesAsync(oversized1, 10));

        using var oversized2 = new StringContent("12345678901", Encoding.UTF8);
        Assert.Null(await BoundedHttpReader.TryReadStringAsync(oversized2, 10));
    }

    [Fact]
    public async Task ValidatedRedirectSender_FollowsAllowedRedirectsAndBlocksUntrustedOrLoopingHops()
    {
        var visited = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            visited.Add(url);

            if (url == "https://github.com/start")
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("/step2", UriKind.Relative);
                return r;
            }

            if (url == "https://github.com/step2")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };

            if (url == "https://github.com/evil-redirect")
            {
                var r = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                r.Headers.Location = new Uri("https://evil.example/payload");
                return r;
            }

            if (url == "https://github.com/loop")
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://github.com/loop");
                return r;
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        static Uri? ValidateGitHub(string? u) =>
            Uri.TryCreate(u, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                ? uri
                : null;

        using var okResp = await ValidatedRedirectSender.SendGetAsync(http, "https://github.com/start", ValidateGitHub);
        Assert.NotNull(okResp);
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        Assert.Equal(["https://github.com/start", "https://github.com/step2"], visited);

        using var blockedResp = await ValidatedRedirectSender.SendGetAsync(http, "https://github.com/evil-redirect", ValidateGitHub);
        Assert.Null(blockedResp);

        using var loopResp = await ValidatedRedirectSender.SendGetAsync(http, "https://github.com/loop", ValidateGitHub, maxRedirects: 2);
        Assert.Null(loopResp);
    }

    [Fact]
    public void RetryAfterParser_HandlesDeltaAndHttpDate()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        using var deltaResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        deltaResp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(42));
        Assert.Equal(TimeSpan.FromSeconds(42), RetryAfterParser.Parse(deltaResp, () => now));

        using var futureDateResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        futureDateResp.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(75));
        Assert.Equal(TimeSpan.FromSeconds(75), RetryAfterParser.Parse(futureDateResp, () => now));

        using var pastDateResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        pastDateResp.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(-10));
        Assert.Null(RetryAfterParser.Parse(pastDateResp, () => now));
    }

    [Fact]
    public async Task TransientHttpRetry_RetriesTransientErrorsAndFailsFastOnNonTransient()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();

        var result = await TransientHttpRetry.ExecuteAsync<string>(
            (attempt, _) =>
            {
                attempts = attempt;
                if (attempt < 3)
                    throw new HttpRequestException("Upstream 503", null, HttpStatusCode.ServiceUnavailable);
                return Task.FromResult("recovered");
            },
            maxAttempts: 3,
            baseDelay: TimeSpan.FromMilliseconds(100),
            nextRandom: () => 0.5,
            delayAsync: (d, _) => { delays.Add(d); return Task.CompletedTask; });

        Assert.Equal("recovered", result);
        Assert.Equal(3, attempts);
        Assert.Equal([TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200)], delays);

        var badReqAttempts = 0;
        await Assert.ThrowsAsync<HttpRequestException>(() => TransientHttpRetry.ExecuteAsync<string>(
            (attempt, _) =>
            {
                badReqAttempts = attempt;
                throw new HttpRequestException("Bad request", null, HttpStatusCode.BadRequest);
            },
            maxAttempts: 3,
            delayAsync: (_, _) => Task.CompletedTask));
        Assert.Equal(1, badReqAttempts);
    }

    [Fact]
    public void SivHttpClientFactory_ProvidesNamedClientsAndRejectsUseAfterDispose()
    {
        var factory = new SivHttpClientFactory();
        Assert.NotNull(factory.DefaultClient);
        Assert.NotNull(factory.NoRedirectClient);
        Assert.NotNull(factory.SteamMarketClient);

        factory.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = factory.DefaultClient);
    }

    [Theory]
    [InlineData("1.0.1", "1.0.0", 1)]
    [InlineData("1.0.0", "1.0.0-beta.1", 1)]
    [InlineData("1.0.0-beta.10", "1.0.0-beta.2", 1)]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha.beta", -1)]
    [InlineData("1.0.0--1", "1.0.0-1", 1)] // SemVer 2.0: "-1" is non-numeric, numeric "1" < non-numeric "-1"
    [InlineData("v1.2.3+build.45", "1.2.3", 0)]
    public void SemVer_TryCompare_HandlesInvariantPrecedence(string remote, string local, int expectedSign)
    {
        Assert.True(SemVer.TryCompare(remote, local, out var cmp));
        Assert.Equal(expectedSign, Math.Sign(cmp));
    }

    [Fact]
    public async Task GitHubUpdateService_UsesETag304AndDoesNotMutateInjectedHttpClient()
    {
        var calls = 0;
        string? observedIfNoneMatch = null;
        string? observedRequestUserAgent = null;

        var releaseJson = $$"""
        {
            "tag_name": "v99.0.0",
            "body": "Release notes",
            "assets": [
                {
                    "name": "SIV-win-x64-framework-dependent.zip",
                    "browser_download_url": "https://github.com/MeinLiX/SIV/releases/download/v99.0.0/SIV-win-x64-framework-dependent.zip",
                    "digest": "sha256:{{ValidSha256}}"
                }
            ]
        }
        """;

        var handler = new StubHttpHandler(req =>
        {
            calls++;
            observedRequestUserAgent = req.Headers.UserAgent.ToString();
            if (req.Headers.TryGetValues("If-None-Match", out var vals))
                observedIfNoneMatch = vals.FirstOrDefault();

            if (calls == 1)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json")
                };
                resp.Headers.ETag = new EntityTagHeaderValue("\"release-etag-1\"", isWeak: true);
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.NotModified);
        });

        using var http = new HttpClient(handler);
        using var settings = new JsonSettingsService(_tempDir);
        using var svc = new GitHubUpdateService(http, settings, NullLogger<GitHubUpdateService>.Instance);

        var first = await svc.CheckForUpdateAsync();
        Assert.NotNull(first);
        Assert.Equal("99.0.0", first.NewVersion);
        Assert.Empty(http.DefaultRequestHeaders.UserAgent); // Injected HttpClient MUST NOT be mutated
        Assert.NotNull(observedRequestUserAgent);
        Assert.Contains("SIV-UpdateChecker", observedRequestUserAgent);

        var second = await svc.CheckForUpdateAsync();
        Assert.NotNull(second);
        Assert.Equal("99.0.0", second.NewVersion);
        Assert.Equal("W/\"release-etag-1\"", observedIfNoneMatch);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task JsonSettingsService_ClampsTamperedValuesRejectsTraversalAndRaisesSettingsChanged()
    {
        var path = Path.Combine(_tempDir, "settings.json");
        await File.WriteAllTextAsync(path, """
            {
                "PriceCacheDurationHours": -5,
                "PriceRequestDelayMs": 10,
                "PriceMaxConcurrency": 999,
                "PriceMaxConsecutiveFailures": 0,
                "PriceRetryDelaySeconds": 500,
                "UpdateRepoUrl": "https://github.com/foo..bar/SIV"
            }
            """);

        using var svc = new JsonSettingsService(new AppDataPaths(_tempDir));
        await svc.LoadAsync();

        Assert.Equal(1, svc.PriceCacheDurationHours);
        Assert.Equal(200, svc.PriceRequestDelayMs);
        Assert.Equal(16, svc.PriceMaxConcurrency);
        Assert.Equal(1, svc.PriceMaxConsecutiveFailures);
        Assert.Equal(120, svc.PriceRetryDelaySeconds);
        Assert.Equal(JsonSettingsService.DefaultUpdateRepoUrl, svc.UpdateRepoUrl);

        var changedCount = 0;
        svc.SettingsChanged += () => throw new InvalidOperationException("subscriber error must not break save");
        svc.SettingsChanged += () => changedCount++;

        svc.PriceRequestDelayMs = 50; // below min -> clamped on SaveAsync
        await svc.SaveAsync();

        Assert.Equal(200, svc.PriceRequestDelayMs);
        Assert.Equal(1, changedCount);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
