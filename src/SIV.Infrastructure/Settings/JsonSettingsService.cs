using SIV.Application.Interfaces;
using SIV.Domain.Enums;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SIV.Infrastructure.Settings;

public sealed class JsonSettingsService : ISettingsService
{
    private readonly string _filePath;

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

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public JsonSettingsService(string appDataPath)
    {
        _filePath = Path.Combine(appDataPath, "settings.json");
    }

    public async Task SaveAsync()
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (dir is not null) Directory.CreateDirectory(dir);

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

        var json = JsonSerializer.Serialize(data, _jsonOptions);
        var tmpPath = _filePath + ".tmp";
        await File.WriteAllTextAsync(tmpPath, json).ConfigureAwait(false);
        File.Move(tmpPath, _filePath, overwrite: true);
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
        var data = JsonSerializer.Deserialize<SettingsData>(json, _jsonOptions);
        if (data is null) return;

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

    private sealed class SettingsData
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
    }
}
