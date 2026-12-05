using System.Net;
using System.Security.Cryptography;
using System.Text;
using SIV.Updater;
using Xunit;

namespace SIV.Tests.Updater;

public sealed class UpdateDownloaderTests : IDisposable
{
    private readonly string _tempDir;

    public UpdateDownloaderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "siv-updater-dl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Theory]
    [InlineData("https://github.com/MeinLiX/SIV/releases/download/v2.0.0/SIV.zip", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/123", true)]
    [InlineData("https://release-assets.githubusercontent.com/asset.zip", true)]
    [InlineData("https://github-releases.githubusercontent.com/asset.zip", true)]
    [InlineData("https://api.github.com/repos/MeinLiX/SIV/releases/latest", true)]
    [InlineData("http://github.com/MeinLiX/SIV/releases/download/v2.0.0/SIV.zip", false)]
    [InlineData("https://evil.com/SIV.zip", false)]
    [InlineData("https://github.com.evil.com/SIV.zip", false)]
    [InlineData("https://github.com:8443/SIV.zip", false)]
    [InlineData("https://user:pass@github.com/SIV.zip", false)]
    [InlineData("", false)]
    public void IsAllowedDownloadUrl_EnforcesStrictGitHubHttpsAllowlist(string url, bool expected)
    {
        Assert.Equal(expected, UpdateDownloader.IsAllowedDownloadUrl(url, out _));
    }

    [Fact]
    public async Task DownloadFileWithRetriesAsync_FollowsValidatedGitHubRedirectAndComputesSha256()
    {
        var payload = Encoding.UTF8.GetBytes("valid-siv-release-archive-bytes");
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(payload));
        var dest = Path.Combine(_tempDir, "update.zip");
        var calls = 0;

        using var handler = new StubHttpHandler(req =>
        {
            calls++;
            if (req.RequestUri!.Host == "github.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://objects.githubusercontent.com/release/SIV.zip");
                return redirect;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
        });

        await UpdateDownloader.DownloadFileWithRetriesAsync(
            "https://github.com/MeinLiX/SIV/releases/download/v2.0.0/SIV.zip",
            dest,
            _tempDir,
            _ => { },
            customHandler: handler,
            retryDelay: TimeSpan.Zero,
            writeConsoleProgress: false);

        Assert.Equal(2, calls);
        Assert.Equal(payload, await File.ReadAllBytesAsync(dest));
        Assert.Equal(expectedHash, await UpdateDownloader.ComputeSha256Async(dest));
    }

    [Theory]
    [InlineData("https://evil.com/payload.zip")]
    [InlineData("http://objects.githubusercontent.com/downgrade.zip")]
    public async Task DownloadFileWithRetriesAsync_BlocksUntrustedOrHttpRedirectWithoutRetrying(string redirectTarget)
    {
        var dest = Path.Combine(_tempDir, "blocked.zip");
        var calls = 0;

        using var handler = new StubHttpHandler(_ =>
        {
            calls++;
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri(redirectTarget);
            return redirect;
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpdateDownloader.DownloadFileWithRetriesAsync(
                "https://github.com/MeinLiX/SIV/releases/download/v2.0.0/SIV.zip",
                dest,
                _tempDir,
                _ => { },
                customHandler: handler,
                retryDelay: TimeSpan.Zero,
                writeConsoleProgress: false));

        Assert.Contains("Blocked update redirect", ex.Message);
        Assert.Equal(1, calls);
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public async Task DownloadFileWithRetriesAsync_BlocksExcessiveRedirects()
    {
        var dest = Path.Combine(_tempDir, "loop.zip");
        var hop = 0;

        using var handler = new StubHttpHandler(_ =>
        {
            hop++;
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri($"https://github.com/MeinLiX/SIV/hop-{hop}");
            return redirect;
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpdateDownloader.DownloadFileWithRetriesAsync(
                "https://github.com/MeinLiX/SIV/releases/download/v2.0.0/SIV.zip",
                dest,
                _tempDir,
                _ => { },
                customHandler: handler,
                retryDelay: TimeSpan.Zero,
                writeConsoleProgress: false));

        Assert.Contains("maximum redirect limit", ex.Message);
        Assert.Equal(UpdateDownloader.MaxRedirects + 1, hop);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task DownloadFileWithRetriesAsync_DoesNotRetryPermanentClientErrors(HttpStatusCode statusCode)
    {
        var dest = Path.Combine(_tempDir, "notfound.zip");
        var calls = 0;

        using var handler = new StubHttpHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(statusCode);
        });

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            UpdateDownloader.DownloadFileWithRetriesAsync(
                "https://github.com/MeinLiX/SIV/releases/download/v2.0.0/SIV.zip",
                dest,
                _tempDir,
                _ => { },
                customHandler: handler,
                retryDelay: TimeSpan.Zero,
                writeConsoleProgress: false));

        Assert.Equal(1, calls);
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public async Task DownloadFileWithRetriesAsync_RetriesTransientServerErrorAndSucceeds()
    {
        var dest = Path.Combine(_tempDir, "retried.zip");
        var calls = 0;

        using var handler = new StubHttpHandler(_ =>
        {
            calls++;
            if (calls == 1)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("ok-on-retry"u8.ToArray())
            };
        });

        await UpdateDownloader.DownloadFileWithRetriesAsync(
            "https://github.com/MeinLiX/SIV/releases/download/v2.0.0/SIV.zip",
            dest,
            _tempDir,
            _ => { },
            customHandler: handler,
            retryDelay: TimeSpan.Zero,
            writeConsoleProgress: false);

        Assert.Equal(2, calls);
        Assert.Equal("ok-on-retry", await File.ReadAllTextAsync(dest));
    }

    [Fact]
    public async Task DownloadFileWithRetriesAsync_EnforcesMaxDownloadBytesOnHeaderAndStream()
    {
        var dest = Path.Combine(_tempDir, "oversized.zip");
        var oversized = new byte[1024];

        // 1. Declared Content-Length exceeds limit
        using (var headerHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(oversized)
        }))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UpdateDownloader.DownloadFileWithRetriesAsync(
                    "https://github.com/MeinLiX/SIV/releases/download/v2.0.0/SIV.zip",
                    dest,
                    _tempDir,
                    _ => { },
                    customHandler: headerHandler,
                    maxDownloadBytes: 512,
                    retryDelay: TimeSpan.Zero,
                    writeConsoleProgress: false));

            Assert.False(File.Exists(dest));
        }

        // 2. Chunked stream without Content-Length exceeds limit mid-stream
        using (var streamHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekableReadStream(oversized))
        }))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UpdateDownloader.DownloadFileWithRetriesAsync(
                    "https://github.com/MeinLiX/SIV/releases/download/v2.0.0/SIV.zip",
                    dest,
                    _tempDir,
                    _ => { },
                    customHandler: streamHandler,
                    maxDownloadBytes: 512,
                    retryDelay: TimeSpan.Zero,
                    writeConsoleProgress: false));

            Assert.Contains("exceeded maximum allowed size", ex.Message);
            Assert.False(File.Exists(dest));
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class NonSeekableReadStream(byte[] data) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = data.Length - _offset;
            if (remaining <= 0) return 0;
            var toCopy = Math.Min(remaining, count);
            Buffer.BlockCopy(data, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
