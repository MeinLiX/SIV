using Microsoft.Extensions.Logging.Abstractions;
using SIV.Application.Interfaces;
using SIV.Domain.Enums;
using SIV.Infrastructure.Update;
using System.Net;
using System.Reflection;
using System.Text;
using Xunit;

namespace SIV.Tests.Security;

public class UpdateSecurityTests
{
    private const string ValidSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData("https://github.com/MeinLiX/SIV", true, "MeinLiX", "SIV")]
    [InlineData("https://github.com/MeinLiX/SIV.git", true, "MeinLiX", "SIV")]
    [InlineData("http://github.com/MeinLiX/SIV", false, "", "")]
    [InlineData("file:///C:/Windows/System32/cmd.exe", false, "", "")]
    [InlineData("https://evil.com/MeinLiX/SIV", false, "", "")]
    [InlineData("https://github.com/MeinLiX/SIV/extra", false, "", "")]
    [InlineData("https://github.com/MeinLiX/SIV?foo=1", false, "", "")]
    [InlineData("https://github.com:8443/MeinLiX/SIV", false, "", "")]
    [InlineData("https://user@github.com/MeinLiX/SIV", false, "", "")]
    [InlineData("https://github.com/../etc", false, "", "")]
    public void TryParseGitHubRepoUrl_EnforcesStrictHttpsGitHubOwnerRepo(
        string url, bool expectedValid, string expectedOwner, string expectedRepo)
    {
        var method = typeof(GitHubUpdateService).GetMethod("TryParseGitHubRepoUrl", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);

        object?[] args = [url, "", ""];
        var ok = (bool)method!.Invoke(null, args)!;

        Assert.Equal(expectedValid, ok);
        if (expectedValid)
        {
            Assert.Equal(expectedOwner, (string)args[1]!);
            Assert.Equal(expectedRepo, (string)args[2]!);
        }
    }

    [Theory]
    [InlineData("https://github.com/MeinLiX/SIV/releases/download/v2.0.0/SIV.zip", true)]
    [InlineData("https://api.github.com/repos/MeinLiX/SIV/releases/latest", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/123", true)]
    [InlineData("https://release-assets.githubusercontent.com/asset.zip", true)]
    [InlineData("https://github-releases.githubusercontent.com/asset.zip", true)]
    [InlineData("http://github.com/MeinLiX/SIV/releases/download/v2.0.0/SIV.zip", false)]
    [InlineData("https://evil.com/SIV.zip", false)]
    [InlineData("https://github.com.evil.com/SIV.zip", false)]
    [InlineData("https://github.com:8443/SIV.zip", false)]
    [InlineData("https://user:pass@github.com/SIV.zip", false)]
    public void IsAllowedUpdateUrl_EnforcesHttpsAndGitHubHostAllowlist(string url, bool expected)
    {
        var method = typeof(GitHubUpdateService).GetMethod("IsAllowedUpdateUrl", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);

        object?[] args = [url, null];
        var ok = (bool)method!.Invoke(null, args)!;
        Assert.Equal(expected, ok);
    }

    [Theory]
    [InlineData(ValidSha256, true)]
    [InlineData("ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789", true)]
    [InlineData("short", false)]
    [InlineData("", false)]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz", false)]
    public void IsValidSha256Hex_Validates64HexCharacters(string hash, bool expected)
    {
        var method = typeof(GitHubUpdateService).GetMethod("IsValidSha256Hex", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        Assert.Equal(expected, (bool)method!.Invoke(null, [hash])!);
    }

    [Fact]
    public async Task CheckForUpdateAsync_BlocksUntrustedRedirectAndFailClosedWithoutHash()
    {
        // 1. Cross-host redirect to evil.com must be blocked
        var redirectHandler = new StubHttpHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://evil.com/malicious-release.json");
            return resp;
        });
        using (var http = new HttpClient(redirectHandler))
        using (var svc = new GitHubUpdateService(http, new FakeSettings(), NullLogger<GitHubUpdateService>.Instance))
        {
            Assert.Null(await svc.CheckForUpdateAsync());
        }

        // 2. Untrusted browser_download_url must be rejected
        var evilAssetJson = $$"""
        {
            "tag_name": "v99.0.0",
            "body": "Release notes",
            "assets": [
                {
                    "name": "SIV-win-x64-framework-dependent.zip",
                    "browser_download_url": "https://evil.com/SIV-win-x64-framework-dependent.zip",
                    "digest": "sha256:{{ValidSha256}}"
                }
            ]
        }
        """;
        using (var http = new HttpClient(new StubHttpHandler(_ => JsonOk(evilAssetJson))))
        using (var svc = new GitHubUpdateService(http, new FakeSettings(), NullLogger<GitHubUpdateService>.Instance))
        {
            Assert.Null(await svc.CheckForUpdateAsync());
        }

        // 3. Missing digest AND no SHA256SUMS.txt must fail closed (return null)
        var noHashJson = """
        {
            "tag_name": "v99.0.0",
            "body": "Release notes",
            "assets": [
                {
                    "name": "SIV-win-x64-framework-dependent.zip",
                    "browser_download_url": "https://github.com/MeinLiX/SIV/releases/download/v99.0.0/SIV-win-x64-framework-dependent.zip"
                }
            ]
        }
        """;
        using (var http = new HttpClient(new StubHttpHandler(_ => JsonOk(noHashJson))))
        using (var svc = new GitHubUpdateService(http, new FakeSettings(), NullLogger<GitHubUpdateService>.Instance))
        {
            Assert.Null(await svc.CheckForUpdateAsync());
        }
    }

    [Fact]
    public async Task CheckForUpdateAsync_ResolvesHashFromSha256SumsAssetFallback()
    {
        var releaseJson = """
        {
            "tag_name": "v99.0.0",
            "body": "Notes",
            "assets": [
                {
                    "name": "SIV-win-x64-framework-dependent.zip",
                    "browser_download_url": "https://github.com/MeinLiX/SIV/releases/download/v99.0.0/SIV-win-x64-framework-dependent.zip"
                },
                {
                    "name": "SHA256SUMS.txt",
                    "browser_download_url": "https://github.com/MeinLiX/SIV/releases/download/v99.0.0/SHA256SUMS.txt"
                }
            ]
        }
        """;

        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{ValidSha256}  SIV-win-x64-framework-dependent.zip\n", Encoding.UTF8, "text/plain")
                };
            }

            return JsonOk(releaseJson);
        });

        using var http = new HttpClient(handler);
        using var svc = new GitHubUpdateService(http, new FakeSettings(), NullLogger<GitHubUpdateService>.Instance);

        var info = await svc.CheckForUpdateAsync();
        Assert.NotNull(info);
        Assert.Equal("99.0.0", info.NewVersion);
        Assert.Equal(ValidSha256, info.ExpectedHash);
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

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
        public string UpdateRepoUrl { get; set; } = "https://github.com/MeinLiX/SIV";
        public OpenLinkIn OpenLinkIn { get; set; } = OpenLinkIn.Browser;
        public bool ShowUpdateButton { get; set; } = true;
        public Task SaveAsync() => Task.CompletedTask;
        public Task LoadAsync() => Task.CompletedTask;
    }
}
