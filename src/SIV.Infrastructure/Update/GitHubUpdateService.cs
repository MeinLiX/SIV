using Microsoft.Extensions.Logging;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Application.Validation;
using SIV.Infrastructure.Http;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SIV.Infrastructure.Update;

public sealed class GitHubUpdateService : IUpdateService, IDisposable
{
    private const string UpdateCheckerUserAgent = "SIV-UpdateChecker/2.0";
    private const int MaxRedirects = ValidatedRedirectSender.DefaultMaxRedirects;
    private const int MaxApiResponseBytes = 2 * 1024 * 1024; // 2 MB
    private const int MaxChecksumsResponseBytes = 64 * 1024; // 64 KB

    private static readonly HashSet<string> AllowedUpdateHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    };

    private sealed record CachedReleaseCheck(string ApiUrl, string ETag, UpdateInfo? Result);

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly ISettingsService _settings;
    private readonly ILogger<GitHubUpdateService> _logger;
    private volatile CachedReleaseCheck? _lastCheck;

    public GitHubUpdateService(ISettingsService settings, ILogger<GitHubUpdateService> logger)
        : this(CreateDedicatedHttpClient(), ownsHttpClient: true, settings, logger)
    {
    }

    public GitHubUpdateService(SivHttpClientFactory httpFactory, ISettingsService settings, ILogger<GitHubUpdateService> logger)
        : this((httpFactory ?? throw new ArgumentNullException(nameof(httpFactory))).NoRedirectClient, ownsHttpClient: false, settings, logger)
    {
    }

    public GitHubUpdateService(HttpClient http, ISettingsService settings, ILogger<GitHubUpdateService> logger)
        : this(http ?? throw new ArgumentNullException(nameof(http)), ownsHttpClient: false, settings, logger)
    {
    }

    private GitHubUpdateService(HttpClient http, bool ownsHttpClient, ISettingsService settings, ILogger<GitHubUpdateService> logger)
    {
        _http = http;
        _ownsHttpClient = ownsHttpClient;
        _settings = settings;
        _logger = logger;
    }

    public async Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default)
    {
        try
        {
            var currentVersion = GetCurrentVersion();
            _logger.LogInformation("Checking for updates. Current version: {Version}", currentVersion);

            var repoUrl = string.IsNullOrWhiteSpace(_settings.UpdateRepoUrl)
                ? GitHubRepoUrl.DefaultRepoUrl
                : _settings.UpdateRepoUrl;

            if (!TryParseGitHubRepoUrl(repoUrl, out var owner, out var repo))
            {
                _logger.LogWarning("Rejected invalid or non-GitHub update repo URL");
                return null;
            }

            var apiUrl = $"https://api.github.com/repos/{owner}/{repo}/releases/latest";
            var previousCheck = _lastCheck;
            var cachedEtag = previousCheck is not null
                && string.Equals(previousCheck.ApiUrl, apiUrl, StringComparison.OrdinalIgnoreCase)
                ? previousCheck.ETag
                : null;

            using var response = await SendWithValidatedRedirectsAsync(
                apiUrl,
                acceptHeader: "application/vnd.github+json",
                ifNoneMatch: cachedEtag,
                ct).ConfigureAwait(false);

            if (response is null)
            {
                _logger.LogWarning("GitHub API request was blocked or returned no response");
                return null;
            }

            if (response.StatusCode == HttpStatusCode.NotModified && cachedEtag is not null && previousCheck is not null)
            {
                _logger.LogDebug("GitHub releases API returned 304 Not Modified for {ApiUrl}", apiUrl);
                return previousCheck.Result;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("GitHub API returned {Status}", response.StatusCode);
                return null;
            }

            var responseEtag = response.Headers.ETag?.ToString();
            var json = await BoundedHttpReader.TryReadStringAsync(response.Content, MaxApiResponseBytes, ct)
                .ConfigureAwait(false);
            if (json is null)
            {
                _logger.LogWarning("GitHub API response exceeded {MaxBytes} byte limit", MaxApiResponseBytes);
                return null;
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("tag_name", out var tagProp))
            {
                _logger.LogWarning("GitHub release payload missing tag_name");
                return null;
            }

            var tagName = tagProp.GetString()?.TrimStart('v', 'V') ?? "0.0.0";
            var releaseNotes = root.TryGetProperty("body", out var bodyProp)
                ? bodyProp.GetString() ?? string.Empty
                : string.Empty;

            if (!TryCompareSemVer(tagName, currentVersion, out var comparison))
            {
                _logger.LogWarning("Could not parse versions. Remote: {Remote}, Local: {Local}", tagName, currentVersion);
                return null;
            }

            if (comparison <= 0)
            {
                _logger.LogInformation("App is up to date (remote: {Remote})", tagName);
                UpdateCachedCheck(apiUrl, responseEtag, result: null);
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

            var selectedAsset = GitHubReleaseParser.SelectReleaseAsset(assets, preferredDeploymentType, runtimeIdentifier, _logger);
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

            var assetName = selectedAsset.Value.TryGetProperty("name", out var assetNameProp)
                ? assetNameProp.GetString() ?? "<unknown>"
                : "<unknown>";
            _logger.LogInformation("Selected update asset: {AssetName}", assetName);

            var expectedHash = GitHubReleaseParser.GetExpectedHash(selectedAsset.Value, _logger);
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

            var updateInfo = new UpdateInfo(tagName, currentVersion, downloadUrl!, expectedHash, releaseNotes);
            UpdateCachedCheck(apiUrl, responseEtag, updateInfo);
            return updateInfo;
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
        startInfo.ArgumentList.Add(pid.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--app-dir");
        startInfo.ArgumentList.Add(appDir);
        startInfo.ArgumentList.Add("--download-url");
        startInfo.ArgumentList.Add(update.DownloadUrl);
        startInfo.ArgumentList.Add("--expected-hash");
        startInfo.ArgumentList.Add(update.ExpectedHash);

        using var process = Process.Start(startInfo);
        if (process is null)
            _logger.LogError("Failed to start updater process at {Path}", updaterPath);
    }

    internal static bool TryParseGitHubRepoUrl(string? repoUrl, out string owner, out string repo)
        => GitHubRepoUrl.TryParse(repoUrl, out owner, out repo);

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
        => GitHubReleaseParser.IsValidSha256Hex(hash);

    internal static string? ParseSha256SumsForAsset(string checksumsText, string assetName)
        => GitHubReleaseParser.ParseSha256SumsForAsset(checksumsText, assetName);

    internal static string GetRuntimeIdentifier(Architecture architecture)
        => GitHubReleaseParser.GetRuntimeIdentifier(architecture);

    internal static bool TryCompareSemVer(string remote, string local, out int comparison)
        => SemVer.TryCompare(remote, local, out comparison);

    private void UpdateCachedCheck(string apiUrl, string? etag, UpdateInfo? result)
    {
        if (!string.IsNullOrWhiteSpace(etag))
            _lastCheck = new CachedReleaseCheck(apiUrl, etag, result);
    }

    private Task<HttpResponseMessage?> SendWithValidatedRedirectsAsync(
        string initialUrl,
        string? acceptHeader,
        string? ifNoneMatch,
        CancellationToken ct)
    {
        var needsPerRequestUserAgent = _http.DefaultRequestHeaders.UserAgent.Count == 0;

        return ValidatedRedirectSender.SendGetAsync(
            _http,
            initialUrl,
            static url => IsAllowedUpdateUrl(url, out var uri) ? uri : null,
            request =>
            {
                if (needsPerRequestUserAgent)
                    request.Headers.UserAgent.ParseAdd(UpdateCheckerUserAgent);

                if (!string.IsNullOrEmpty(acceptHeader))
                    request.Headers.Accept.ParseAdd(acceptHeader);

                if (!string.IsNullOrWhiteSpace(ifNoneMatch))
                    request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
            },
            maxRedirects: MaxRedirects,
            logger: _logger,
            ct: ct);
    }

    private async Task<string?> TryFetchHashFromChecksumsAssetAsync(JsonElement assets, string targetAssetName, CancellationToken ct)
    {
        var checksumsUrl = GitHubReleaseParser.FindChecksumsAssetUrl(assets);
        if (!IsAllowedUpdateUrl(checksumsUrl, out _))
            return null;

        using var response = await SendWithValidatedRedirectsAsync(
            checksumsUrl!,
            acceptHeader: "text/plain",
            ifNoneMatch: null,
            ct).ConfigureAwait(false);
        if (response is null || !response.IsSuccessStatusCode)
            return null;

        var content = await BoundedHttpReader.TryReadStringAsync(response.Content, MaxChecksumsResponseBytes, ct)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(content))
            return null;

        return ParseSha256SumsForAsset(content, targetAssetName);
    }

    private static HttpClient CreateDedicatedHttpClient()
        => SivHttpClientFactory.CreateClient(
            allowAutoRedirect: false,
            userAgent: UpdateCheckerUserAgent,
            timeout: TimeSpan.FromSeconds(30),
            maxConnectionsPerServer: 2,
            preferHttp2: false);

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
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
