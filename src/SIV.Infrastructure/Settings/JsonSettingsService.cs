using SIV.Application.Interfaces;
using SIV.Domain.Enums;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SIV.Infrastructure.Settings;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(SettingsData))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;

internal sealed class SettingsData
{
    public int PriceCacheDurationHours { get; set; } = 12;
    public int PriceRequestDelayMs { get; set; } = 2500;
    public int PriceMaxConcurrency { get; set; } = 1;
    public int PriceMaxConsecutiveFailures { get; set; } = 3;
    public int PriceRetryDelaySeconds { get; set; } = 10;
    public bool UseBulkPriceFeed { get; set; } = true;
    [JsonConverter(typeof(JsonStringEnumConverter<AppTheme>))]
    public AppTheme Theme { get; set; } = AppTheme.Dark;
    public bool EnableIconCache { get; set; } = true;
    public string UpdateRepoUrl { get; set; } = JsonSettingsService.DefaultUpdateRepoUrl;
    [JsonConverter(typeof(JsonStringEnumConverter<OpenLinkIn>))]
    public OpenLinkIn OpenLinkIn { get; set; } = OpenLinkIn.Browser;
    public bool ShowUpdateButton { get; set; } = true;
}

public sealed partial class JsonSettingsService : ISettingsService, IDisposable
{
    public const string DefaultUpdateRepoUrl = "https://github.com/MeinLiX/SIV";

    private readonly string _filePath;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public int PriceCacheDurationHours { get; set; } = 12;
    public int PriceRequestDelayMs { get; set; } = 2500;
    public int PriceMaxConcurrency { get; set; } = 1;
    public int PriceMaxConsecutiveFailures { get; set; } = 3;
    public int PriceRetryDelaySeconds { get; set; } = 10;
    public bool UseBulkPriceFeed { get; set; } = true;
    public AppTheme Theme { get; set; } = AppTheme.Dark;
    public bool EnableIconCache { get; set; } = true;
    public string UpdateRepoUrl { get; set; } = DefaultUpdateRepoUrl;
    public OpenLinkIn OpenLinkIn { get; set; } = OpenLinkIn.Browser;
    public bool ShowUpdateButton { get; set; } = true;

    [GeneratedRegex(@"^[A-Za-z0-9._-]+$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex GitHubSegmentRegex();

    public JsonSettingsService(string appDataPath)
    {
        _filePath = Path.Combine(appDataPath, "settings.json");
    }

    public static bool IsValidGitHubRepoUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
            return false;

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2)
            return false;

        var owner = segments[0];
        var repo = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? segments[1][..^4]
            : segments[1];

        return !string.IsNullOrEmpty(repo)
            && owner is not ("." or "..")
            && repo is not ("." or "..")
            && GitHubSegmentRegex().IsMatch(owner)
            && GitHubSegmentRegex().IsMatch(repo);
    }

    internal static string SanitizeUpdateRepoUrl(string? url)
        => IsValidGitHubRepoUrl(url) ? url!.Trim() : DefaultUpdateRepoUrl;

    public async Task SaveAsync()
    {
        UpdateRepoUrl = SanitizeUpdateRepoUrl(UpdateRepoUrl);

        var data = new SettingsData
        {
            PriceCacheDurationHours = PriceCacheDurationHours,
            PriceRequestDelayMs = PriceRequestDelayMs,
            PriceMaxConcurrency = PriceMaxConcurrency,
            PriceMaxConsecutiveFailures = PriceMaxConsecutiveFailures,
            PriceRetryDelaySeconds = PriceRetryDelaySeconds,
            UseBulkPriceFeed = UseBulkPriceFeed,
            Theme = Theme,
            EnableIconCache = EnableIconCache,
            UpdateRepoUrl = UpdateRepoUrl,
            OpenLinkIn = OpenLinkIn,
            ShowUpdateButton = ShowUpdateButton
        };

        var json = JsonSerializer.Serialize(data, SettingsJsonContext.Default.SettingsData);

        await _writeLock.WaitAsync().ConfigureAwait(false);
        string? tmpPath = null;
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (dir is not null) Directory.CreateDirectory(dir);

            tmpPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllTextAsync(tmpPath, json).ConfigureAwait(false);
            File.Move(tmpPath, _filePath, overwrite: true);
            tmpPath = null;
        }
        finally
        {
            if (tmpPath is not null)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
            _writeLock.Release();
        }
    }

    public void Load()
    {
        if (!File.Exists(_filePath)) return;

        try
        {
            var json = File.ReadAllText(_filePath);
            ApplyJson(json);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            TryBackupCorruptFile();
        }
    }

    public async Task LoadAsync()
    {
        if (!File.Exists(_filePath)) return;

        try
        {
            var json = await File.ReadAllTextAsync(_filePath).ConfigureAwait(false);
            ApplyJson(json);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            TryBackupCorruptFile();
        }
    }

    private void ApplyJson(string json)
    {
        var data = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.SettingsData);
        if (data is null) return;

        PriceCacheDurationHours = data.PriceCacheDurationHours;
        PriceRequestDelayMs = data.PriceRequestDelayMs;
        PriceMaxConcurrency = data.PriceMaxConcurrency;
        PriceMaxConsecutiveFailures = data.PriceMaxConsecutiveFailures;
        PriceRetryDelaySeconds = data.PriceRetryDelaySeconds;
        UseBulkPriceFeed = data.UseBulkPriceFeed;
        Theme = data.Theme;
        EnableIconCache = data.EnableIconCache;
        UpdateRepoUrl = SanitizeUpdateRepoUrl(data.UpdateRepoUrl);
        OpenLinkIn = data.OpenLinkIn;
        ShowUpdateButton = data.ShowUpdateButton;
    }

    private void TryBackupCorruptFile()
    {
        try
        {
            var backupPath = _filePath + ".corrupt";
            if (File.Exists(_filePath))
                File.Move(_filePath, backupPath, overwrite: true);
        }
        catch
        {
            // Ignore backup errors — fall back to defaults cleanly.
        }
    }

    public void Dispose()
    {
        _writeLock.Dispose();
    }
}
