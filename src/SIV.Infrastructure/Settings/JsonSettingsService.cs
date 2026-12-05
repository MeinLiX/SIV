using SIV.Application.Interfaces;
using SIV.Application.Validation;
using SIV.Domain.Enums;
using SIV.Infrastructure.Storage;
using System.Text.Json;
using System.Text.Json.Serialization;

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

public sealed class JsonSettingsService : ISettingsService, IDisposable
{
    public const string DefaultUpdateRepoUrl = GitHubRepoUrl.DefaultRepoUrl;

    private readonly string _filePath;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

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

    public event Action? SettingsChanged;

    public JsonSettingsService(IAppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _filePath = paths.SettingsPath;
    }

    public JsonSettingsService(string appDataPath)
    {
        _filePath = Path.Combine(appDataPath, "settings.json");
    }

    public static bool IsValidGitHubRepoUrl(string? url)
        => GitHubRepoUrl.IsValid(url);

    internal static string SanitizeUpdateRepoUrl(string? url)
        => GitHubRepoUrl.Sanitize(url, DefaultUpdateRepoUrl);

    public async Task SaveAsync()
    {
        await _ioLock.WaitAsync().ConfigureAwait(false);
        try
        {
            NormalizeValues();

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
            await AtomicFileWriter.WriteAllTextAsync(_filePath, json).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }

        NotifySettingsChanged();
    }

    public void Load()
    {
        _ioLock.Wait();
        try
        {
            if (!File.Exists(_filePath))
                return;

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
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task LoadAsync()
    {
        await _ioLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!File.Exists(_filePath))
                return;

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
        finally
        {
            _ioLock.Release();
        }
    }

    private void ApplyJson(string json)
    {
        var data = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.SettingsData);
        if (data is null)
            return;

        PriceCacheDurationHours = data.PriceCacheDurationHours;
        PriceRequestDelayMs = data.PriceRequestDelayMs;
        PriceMaxConcurrency = data.PriceMaxConcurrency;
        PriceMaxConsecutiveFailures = data.PriceMaxConsecutiveFailures;
        PriceRetryDelaySeconds = data.PriceRetryDelaySeconds;
        UseBulkPriceFeed = data.UseBulkPriceFeed;
        Theme = data.Theme;
        EnableIconCache = data.EnableIconCache;
        UpdateRepoUrl = data.UpdateRepoUrl;
        OpenLinkIn = data.OpenLinkIn;
        ShowUpdateButton = data.ShowUpdateButton;

        NormalizeValues();
    }

    private void NormalizeValues()
    {
        PriceCacheDurationHours = Math.Clamp(PriceCacheDurationHours, 1, 168);
        PriceRequestDelayMs = Math.Clamp(PriceRequestDelayMs, 200, 30000);
        PriceMaxConcurrency = Math.Clamp(PriceMaxConcurrency, 1, 16);
        PriceMaxConsecutiveFailures = Math.Clamp(PriceMaxConsecutiveFailures, 1, 20);
        PriceRetryDelaySeconds = Math.Clamp(PriceRetryDelaySeconds, 1, 120);
        Theme = Enum.IsDefined(Theme) ? Theme : AppTheme.Dark;
        OpenLinkIn = Enum.IsDefined(OpenLinkIn) ? OpenLinkIn : OpenLinkIn.Browser;
        UpdateRepoUrl = SanitizeUpdateRepoUrl(UpdateRepoUrl);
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

    private void NotifySettingsChanged()
    {
        var handlers = SettingsChanged;
        if (handlers is null)
            return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action)handler)();
            }
            catch
            {
                // Never let a subscriber exception block remaining subscribers or fail SaveAsync().
            }
        }
    }

    public void Dispose()
    {
        _ioLock.Dispose();
    }
}
