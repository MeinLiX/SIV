using Microsoft.Extensions.Logging;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SIV.Infrastructure.Update;

public sealed partial class GitHubUpdateService : IUpdateService, IDisposable
{
    private const string DefaultRepoUrl = "https://github.com/MeinLiX/SIV";
    private const string FallbackRuntimeIdentifier = "win-x64";
    private const int MaxRedirects = 5;
    private const int MaxApiResponseBytes = 2 * 1024 * 1024; // 2 MB
    private const int MaxChecksumsResponseBytes = 64 * 1024; // 64 KB
    private const string ChecksumsAssetName = "SHA256SUMS.txt";

    private static readonly HashSet<string> AllowedUpdateHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    };

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly ISettingsService _settings;
    private readonly ILogger<GitHubUpdateService> _logger;

    public GitHubUpdateService(ISettingsService settings, ILogger<GitHubUpdateService> logger)
        : this(CreateDedicatedHttpClient(), ownsHttpClient: true, settings, logger)
    {
    }

    public GitHubUpdateService(HttpClient http, ISettingsService settings, ILogger<GitHubUpdateService> logger)
        : this(http, ownsHttpClient: false, settings, logger)
    {
    }

    private GitHubUpdateService(HttpClient http, bool ownsHttpClient, ISettingsService settings, ILogger<GitHubUpdateService> logger)
    {
        _http = http;
        _ownsHttpClient = ownsHttpClient;
        _settings = settings;
        _logger = logger;

        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("SIV-UpdateChecker/2.0");
    }

    public async Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default)
    {
        try
        {
            var currentVersion = GetCurrentVersion();
            _logger.LogInformation("Checking for updates. Current version: {Version}", currentVersion);

            var repoUrl = string.IsNullOrWhiteSpace(_settings.UpdateRepoUrl)
                ? DefaultRepoUrl
                : _settings.UpdateRepoUrl;

            if (!TryParseGitHubRepoUrl(repoUrl, out var owner, out var repo))
            {
                _logger.LogWarning("Rejected invalid or non-GitHub update repo URL");
                return null;
            }

            var apiUrl = $"https://api.github.com/repos/{owner}/{repo}/releases/latest";

            using var response = await SendWithValidatedRedirectsAsync(
                apiUrl,
                acceptHeader: "application/vnd.github+json",
                ct).ConfigureAwait(false);

            if (response is null || !response.IsSuccessStatusCode)
            {
                _logger.LogWarning("GitHub API returned {Status}", response?.StatusCode);
                return null;
            }

            var json = await ReadStringWithLimitAsync(response.Content, MaxApiResponseBytes, ct).ConfigureAwait(false);
            if (json is null)
            {
                _logger.LogWarning("GitHub API response exceeded {MaxBytes} byte limit", MaxApiResponseBytes);
                return null;
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tagName = root.GetProperty("tag_name").GetString()?.TrimStart('v') ?? "0.0.0";
            var releaseNotes = root.TryGetProperty("body", out var bodyProp)
                ? bodyProp.GetString() ?? ""
                : "";

            if (!TryCompareSemVer(tagName, currentVersion, out var comparison))
            {
                _logger.LogWarning("Could not parse versions. Remote: {Remote}, Local: {Local}", tagName, currentVersion);
                return null;
            }

            if (comparison <= 0)
            {
                _logger.LogInformation("App is up to date (remote: {Remote})", tagName);
                return null;
            }

            _logger.LogInformation("Update available: {Remote} > {Local}", tagName, currentVersion);

            var isSelfContained = File.Exists(Path.Combine(AppContext.BaseDirectory, "coreclr.dll"));
            var preferredDeploymentType = isSelfContained ? "self-contained" : "framework-dependent";
            var runtimeIdentifier = GetRuntimeIdentifier(RuntimeInformation.ProcessArchitecture);

            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            {
                _logger.LogWarning("Release {Version} does not contain any assets", tagName);
                return null;
            }

            var selectedAsset = SelectReleaseAsset(assets, preferredDeploymentType, runtimeIdentifier);
            if (selectedAsset is null)
            {
                _logger.LogWarning(
                    "No matching asset found for runtime {RuntimeIdentifier} and preferred deployment {DeploymentType}",
                    runtimeIdentifier,
                    preferredDeploymentType);
                return null;
            }

            var downloadUrl = selectedAsset.Value.TryGetProperty("browser_download_url", out var urlProp)
                ? urlProp.GetString()
                : null;
            if (!IsAllowedUpdateUrl(downloadUrl, out _))
            {
                _logger.LogWarning("Rejected release asset with missing or untrusted download URL");
                return null;
            }

            var assetName = selectedAsset.Value.GetProperty("name").GetString() ?? "<unknown>";
            _logger.LogInformation("Selected update asset: {AssetName}", assetName);

            var expectedHash = GetExpectedHash(selectedAsset.Value);
            if (!IsValidSha256Hex(expectedHash))
            {
                expectedHash = await TryFetchHashFromChecksumsAssetAsync(assets, assetName, ct).ConfigureAwait(false)
                    ?? string.Empty;
            }

            if (!IsValidSha256Hex(expectedHash))
            {
                _logger.LogWarning("Release asset {AssetName} has no valid SHA-256 hash; refusing unverified update", assetName);
                return null;
            }

            return new UpdateInfo(tagName, currentVersion, downloadUrl!, expectedHash, releaseNotes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to check for updates");
            return null;
        }
    }

    public void LaunchUpdater(UpdateInfo update)
    {
        if (!IsAllowedUpdateUrl(update.DownloadUrl, out _))
        {
            _logger.LogError("Refusing to launch updater with untrusted download URL");
            return;
        }

        if (!IsValidSha256Hex(update.ExpectedHash))
        {
            _logger.LogError("Refusing to launch updater without a valid SHA-256 hash");
            return;
        }

        var updaterPath = Path.Combine(AppContext.BaseDirectory, "updater", "SIV.Updater.exe");
        if (!File.Exists(updaterPath))
        {
            _logger.LogError("Updater not found at {Path}", updaterPath);
            return;
        }

        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var appDir = Path.GetFileName(baseDir).Equals("runtime", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(baseDir)!
            : baseDir;
        var pid = Environment.ProcessId;

        _logger.LogInformation("Launching updater for version {Version}", update.NewVersion);

        var startInfo = new ProcessStartInfo
        {
            FileName = updaterPath,
            UseShellExecute = false
        };

        startInfo.ArgumentList.Add("--app-pid");
        startInfo.ArgumentList.Add(pid.ToString());
        startInfo.ArgumentList.Add("--app-dir");
        startInfo.ArgumentList.Add(appDir);
        startInfo.ArgumentList.Add("--download-url");
        startInfo.ArgumentList.Add(update.DownloadUrl);
        startInfo.ArgumentList.Add("--expected-hash");
        startInfo.ArgumentList.Add(update.ExpectedHash);

        Process.Start(startInfo);
    }

    internal static bool TryParseGitHubRepoUrl(string? repoUrl, out string owner, out string repo)
    {
        owner = string.Empty;
        repo = string.Empty;

        if (string.IsNullOrWhiteSpace(repoUrl))
            return false;

        if (!Uri.TryCreate(repoUrl.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2)
            return false;

        var rawOwner = segments[0];
        var rawRepo = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? segments[1][..^4]
            : segments[1];

        if (!IsSafeGitHubSegment(rawOwner) || !IsSafeGitHubSegment(rawRepo))
            return false;

        owner = rawOwner;
        repo = rawRepo;
        return true;
    }

    internal static bool IsAllowedUpdateUrl(string? url, out Uri? parsedUri)
    {
        parsedUri = null;
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !AllowedUpdateHosts.Contains(uri.Host))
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

    private static bool IsSafeGitHubSegment(string segment)
    {
        if (string.IsNullOrEmpty(segment)
            || segment == "."
            || segment == ".."
            || segment.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        return GitHubSegmentRegex().IsMatch(segment);
    }

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9._-]{0,99})$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex GitHubSegmentRegex();

    private async Task<HttpResponseMessage?> SendWithValidatedRedirectsAsync(
        string initialUrl,
        string? acceptHeader,
        CancellationToken ct)
    {
        if (!IsAllowedUpdateUrl(initialUrl, out var currentUri) || currentUri is null)
            return null;

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            if (!string.IsNullOrEmpty(acceptHeader))
                request.Headers.Accept.ParseAdd(acceptHeader);

            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (!IsRedirectStatusCode(response.StatusCode))
                return response;

            var location = response.Headers.Location;
            response.Dispose();

            if (location is null || hop == MaxRedirects)
            {
                _logger.LogWarning("Rejected update redirect (missing location or max hops exceeded)");
                return null;
            }

            var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            if (!IsAllowedUpdateUrl(nextUri.AbsoluteUri, out var validatedNext) || validatedNext is null)
            {
                _logger.LogWarning("Blocked update redirect to untrusted host or non-HTTPS URI");
                return null;
            }

            currentUri = validatedNext;
        }

        return null;
    }

    private static bool IsRedirectStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static async Task<string?> ReadStringWithLimitAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } len && len > maxBytes)
            return null;

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        var totalRead = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            totalRead += read;
            if (totalRead > maxBytes)
                return null;

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private async Task<string?> TryFetchHashFromChecksumsAssetAsync(JsonElement assets, string targetAssetName, CancellationToken ct)
    {
        string? checksumsUrl = null;
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (string.Equals(name, ChecksumsAssetName, StringComparison.OrdinalIgnoreCase))
            {
                checksumsUrl = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                break;
            }
        }

        if (!IsAllowedUpdateUrl(checksumsUrl, out _))
            return null;

        using var response = await SendWithValidatedRedirectsAsync(checksumsUrl!, acceptHeader: "text/plain", ct)
            .ConfigureAwait(false);
        if (response is null || !response.IsSuccessStatusCode)
            return null;

        var content = await ReadStringWithLimitAsync(response.Content, MaxChecksumsResponseBytes, ct)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(content))
            return null;

        return ParseSha256SumsForAsset(content, targetAssetName);
    }

    internal static string? ParseSha256SumsForAsset(string checksumsText, string assetName)
    {
        foreach (var rawLine in checksumsText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var sepIdx = line.IndexOfAny([' ', '\t']);
            if (sepIdx <= 0)
                continue;

            var hash = line[..sepIdx].Trim();
            var filePart = line[(sepIdx + 1)..].Trim().TrimStart('*');
            var fileName = Path.GetFileName(filePart.Replace('\\', '/'));

            if (string.Equals(fileName, assetName, StringComparison.OrdinalIgnoreCase) && IsValidSha256Hex(hash))
                return hash.ToLowerInvariant();
        }

        return null;
    }

    private static HttpClient CreateDedicatedHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SIV-UpdateChecker/2.0");
        return client;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
    }

    internal static string GetRuntimeIdentifier(Architecture architecture) => architecture switch
    {
        Architecture.Arm64 => "win-arm64",
        Architecture.X86 => "win-x86",
        _ => FallbackRuntimeIdentifier
    };

    internal static bool TryCompareSemVer(string remote, string local, out int comparison)
    {
        comparison = 0;
        if (!TryParseSemVer(remote, out var r) || !TryParseSemVer(local, out var l))
            return false;

        comparison = r.CompareTo(l);
        return true;
    }

    private static bool TryParseSemVer(string value, out SemVer parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim().TrimStart('v', 'V');
        var plusIdx = trimmed.IndexOf('+');
        if (plusIdx >= 0)
            trimmed = trimmed[..plusIdx];

        string? prerelease = null;
        var dashIdx = trimmed.IndexOf('-');
        if (dashIdx >= 0)
        {
            prerelease = trimmed[(dashIdx + 1)..];
            trimmed = trimmed[..dashIdx];
        }

        if (!Version.TryParse(trimmed, out var core))
            return false;

        parsed = new SemVer(
            core.Major,
            Math.Max(0, core.Minor),
            Math.Max(0, core.Build),
            Math.Max(0, core.Revision),
            string.IsNullOrWhiteSpace(prerelease) ? null : prerelease);
        return true;
    }

    private readonly record struct SemVer(int Major, int Minor, int Patch, int Revision, string? Prerelease) : IComparable<SemVer>
    {
        public int CompareTo(SemVer other)
        {
            var cmp = Major.CompareTo(other.Major);
            if (cmp != 0) return cmp;
            cmp = Minor.CompareTo(other.Minor);
            if (cmp != 0) return cmp;
            cmp = Patch.CompareTo(other.Patch);
            if (cmp != 0) return cmp;
            cmp = Revision.CompareTo(other.Revision);
            if (cmp != 0) return cmp;

            if (Prerelease is null && other.Prerelease is null) return 0;
            if (Prerelease is null) return 1;       // 1.0.0 > 1.0.0-beta
            if (other.Prerelease is null) return -1; // 1.0.0-beta < 1.0.0

            var aParts = Prerelease.Split('.');
            var bParts = other.Prerelease.Split('.');
            var minLen = Math.Min(aParts.Length, bParts.Length);
            for (var i = 0; i < minLen; i++)
            {
                var aNum = int.TryParse(aParts[i], out var ai);
                var bNum = int.TryParse(bParts[i], out var bi);

                if (aNum && bNum)
                    cmp = ai.CompareTo(bi);
                else if (aNum != bNum)
                    cmp = aNum ? -1 : 1; // SemVer 2.0: numeric identifiers have lower precedence than non-numeric
                else
                    cmp = string.CompareOrdinal(aParts[i], bParts[i]);

                if (cmp != 0) return cmp;
            }

            return aParts.Length.CompareTo(bParts.Length);
        }
    }

    private JsonElement? SelectReleaseAsset(JsonElement assets, string preferredDeploymentType, string runtimeIdentifier)
    {
        var allZips = assets
            .EnumerateArray()
            .Where(asset =>
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                return name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            })
            .ToList();

        var candidates = allZips
            .Where(asset =>
            {
                var name = asset.GetProperty("name").GetString() ?? string.Empty;
                return name.Contains(runtimeIdentifier, StringComparison.OrdinalIgnoreCase);
            })
            .ToList();

        // On Windows ARM64, fall back to win-x64 assets when no native win-arm64 package is published.
        if (candidates.Count == 0 && !runtimeIdentifier.Equals(FallbackRuntimeIdentifier, StringComparison.OrdinalIgnoreCase))
        {
            candidates = allZips
                .Where(asset =>
                {
                    var name = asset.GetProperty("name").GetString() ?? string.Empty;
                    return name.Contains(FallbackRuntimeIdentifier, StringComparison.OrdinalIgnoreCase);
                })
                .ToList();

            if (candidates.Count > 0)
            {
                _logger.LogInformation(
                    "No {RuntimeIdentifier} release asset found. Falling back to {FallbackRid}.",
                    runtimeIdentifier,
                    FallbackRuntimeIdentifier);
            }
        }

        if (candidates.Count == 0)
            return null;

        var preferred = candidates.FirstOrDefault(asset =>
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            return name.Contains(preferredDeploymentType, StringComparison.OrdinalIgnoreCase);
        });

        if (preferred.ValueKind != JsonValueKind.Undefined)
            return preferred;

        var selfContainedFallback = candidates.FirstOrDefault(asset =>
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            return name.Contains("self-contained", StringComparison.OrdinalIgnoreCase);
        });

        if (selfContainedFallback.ValueKind != JsonValueKind.Undefined)
        {
            _logger.LogInformation(
                "Preferred deployment type {DeploymentType} is not available. Falling back to self-contained asset.",
                preferredDeploymentType);
            return selfContainedFallback;
        }

        return candidates[0];
    }

    private string GetExpectedHash(JsonElement asset)
    {
        if (asset.TryGetProperty("digest", out var digest))
        {
            var hash = digest.GetString() ?? "";
            const string prefix = "sha256:";
            return hash.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? hash[prefix.Length..]
                : hash;
        }

        var assetName = asset.GetProperty("name").GetString() ?? "<unknown>";
        _logger.LogWarning("No digest found in release asset {AssetName}", assetName);
        return string.Empty;
    }

    private static string GetCurrentVersion()
    {
        return Assembly.GetEntryAssembly()
            ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
            ?.Split('+')[0]
            ?? "0.0.0";
    }
}
