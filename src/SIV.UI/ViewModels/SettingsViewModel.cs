using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Enums;
using SIV.UI.Services;
using SIV.UI.Utilities;

namespace SIV.UI.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private readonly ISettingsService _settings;
    private readonly INavigationService _navigation;
    private ICacheManagementService? _cacheManagement;

    [ObservableProperty]
    private int _priceCacheDurationHours;

    [ObservableProperty]
    private int _priceRequestDelayMs;

    [ObservableProperty]
    private int _priceMaxConcurrency;

    [ObservableProperty]
    private int _priceMaxConsecutiveFailures;

    [ObservableProperty]
    private int _priceRetryDelaySeconds;

    [ObservableProperty]
    private bool _useBulkPriceFeed;

    [ObservableProperty]
    private int _selectedThemeIndex;

    [ObservableProperty]
    private bool _enableIconCache;

    [ObservableProperty]
    private int _selectedOpenLinkInIndex;

    [ObservableProperty]
    private bool _showUpdateButton;

    [ObservableProperty]
    private string _updateStatusText = "Checking...";

    [ObservableProperty]
    private bool _hasChanges;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ClearIconCacheCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearPriceCacheCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearAllCachesCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCacheStatsCommand))]
    private bool _isCacheOperationRunning;

    [ObservableProperty]
    private string _cacheStatsSummary = "Calculating...";

    [ObservableProperty]
    private string _iconCacheStatsText = string.Empty;

    [ObservableProperty]
    private string _priceCacheStatsText = string.Empty;

    [ObservableProperty]
    private string _metadataCacheStatsText = string.Empty;

    [ObservableProperty]
    private string _cacheActionStatusText = string.Empty;

    public bool HasCacheManagement => _cacheManagement is not null;

    public string CurrentVersion { get; } = AppVersionHelper.CurrentVersion;

    public string VersionDescription => $"Version {CurrentVersion}";

    public string GitHubUrl => _settings.UpdateRepoUrl;
    public AppTheme SavedTheme => _settings.Theme;

    /// <summary>
    /// Called by the Page after creation to inject live update state from MainViewModel.
    /// </summary>
    public void SetUpdateInfo(bool updateAvailable, string? newVersion)
    {
        if (updateAvailable && !string.IsNullOrEmpty(newVersion))
            UpdateStatusText = $"Update available: v{newVersion}";
        else
            UpdateStatusText = "You are up to date";
        OnPropertyChanged(nameof(UpdateInfoSeverity));
    }

    public int UpdateInfoSeverity =>
        UpdateStatusText.StartsWith("Update available", StringComparison.Ordinal) ? 0 : 1;

    public override string Title => "Settings";

    public SettingsViewModel(
        ISettingsService settings,
        INavigationService navigation,
        ICacheManagementService? cacheManagement = null)
    {
        _settings = settings;
        _navigation = navigation;
        _cacheManagement = cacheManagement;
        LoadSettings();

        if (_cacheManagement is not null)
            _ = RefreshCacheStatsAsync();
        else
            CacheStatsSummary = "Unavailable";
    }

    public void AttachCacheManagement(ICacheManagementService cacheManagement)
    {
        ArgumentNullException.ThrowIfNull(cacheManagement);
        if (_cacheManagement is not null)
            return;

        _cacheManagement = cacheManagement;
        OnPropertyChanged(nameof(HasCacheManagement));
        ClearIconCacheCommand.NotifyCanExecuteChanged();
        ClearPriceCacheCommand.NotifyCanExecuteChanged();
        ClearAllCachesCommand.NotifyCanExecuteChanged();
        RefreshCacheStatsCommand.NotifyCanExecuteChanged();
        _ = RefreshCacheStatsAsync();
    }

    private void LoadSettings()
    {
        PriceCacheDurationHours = _settings.PriceCacheDurationHours;
        PriceRequestDelayMs = _settings.PriceRequestDelayMs;
        PriceMaxConcurrency = _settings.PriceMaxConcurrency;
        PriceMaxConsecutiveFailures = _settings.PriceMaxConsecutiveFailures;
        PriceRetryDelaySeconds = _settings.PriceRetryDelaySeconds;
        UseBulkPriceFeed = _settings.UseBulkPriceFeed;
        SelectedThemeIndex = (int)_settings.Theme;
        EnableIconCache = _settings.EnableIconCache;
        ShowUpdateButton = _settings.ShowUpdateButton;
        SelectedOpenLinkInIndex = (int)_settings.OpenLinkIn;
        HasChanges = false;
    }

    partial void OnHasChangesChanged(bool value) => SaveCommand.NotifyCanExecuteChanged();
    partial void OnPriceCacheDurationHoursChanged(int value) => HasChanges = true;
    partial void OnPriceRequestDelayMsChanged(int value) => HasChanges = true;
    partial void OnPriceMaxConcurrencyChanged(int value) => HasChanges = true;
    partial void OnPriceMaxConsecutiveFailuresChanged(int value) => HasChanges = true;
    partial void OnPriceRetryDelaySecondsChanged(int value) => HasChanges = true;
    partial void OnUseBulkPriceFeedChanged(bool value) => HasChanges = true;
    partial void OnSelectedThemeIndexChanged(int value) => HasChanges = true;
    partial void OnEnableIconCacheChanged(bool value) => HasChanges = true;
    partial void OnShowUpdateButtonChanged(bool value) => HasChanges = true;
    partial void OnSelectedOpenLinkInIndexChanged(int value) => HasChanges = true;

    public Action? OnSaved { get; set; }

    private bool CanSave() => HasChanges;

    private bool CanRunCacheOperation() => _cacheManagement is not null && !IsCacheOperationRunning;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        PriceCacheDurationHours = Math.Clamp(PriceCacheDurationHours, 1, 168);
        PriceRequestDelayMs = Math.Clamp(PriceRequestDelayMs, 200, 30000);
        PriceMaxConcurrency = Math.Clamp(PriceMaxConcurrency, 1, 16);
        PriceMaxConsecutiveFailures = Math.Clamp(PriceMaxConsecutiveFailures, 1, 20);
        PriceRetryDelaySeconds = Math.Clamp(PriceRetryDelaySeconds, 1, 120);

        var theme = Enum.IsDefined((AppTheme)SelectedThemeIndex)
            ? (AppTheme)SelectedThemeIndex
            : _settings.Theme;
        SelectedThemeIndex = (int)theme;

        var openLinkIn = Enum.IsDefined((OpenLinkIn)SelectedOpenLinkInIndex)
            ? (OpenLinkIn)SelectedOpenLinkInIndex
            : _settings.OpenLinkIn;
        SelectedOpenLinkInIndex = (int)openLinkIn;

        _settings.PriceCacheDurationHours = PriceCacheDurationHours;
        _settings.PriceRequestDelayMs = PriceRequestDelayMs;
        _settings.PriceMaxConcurrency = PriceMaxConcurrency;
        _settings.PriceMaxConsecutiveFailures = PriceMaxConsecutiveFailures;
        _settings.PriceRetryDelaySeconds = PriceRetryDelaySeconds;
        _settings.UseBulkPriceFeed = UseBulkPriceFeed;
        _settings.Theme = theme;
        _settings.EnableIconCache = EnableIconCache;
        _settings.ShowUpdateButton = ShowUpdateButton;
        _settings.OpenLinkIn = openLinkIn;
        await _settings.SaveAsync();
        HasChanges = false;
        StatusText = "Settings saved";
        OnSaved?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(CanRunCacheOperation))]
    public async Task RefreshCacheStatsAsync(CancellationToken ct = default)
    {
        if (_cacheManagement is null)
        {
            CacheStatsSummary = "Unavailable";
            return;
        }

        try
        {
            var stats = await _cacheManagement.GetStatsAsync(ct);
            IconCacheStatsText = $"{stats.Icons.EntryCount} icons ({FormatBytes(stats.Icons.SizeBytes)})";
            PriceCacheStatsText = $"{stats.Prices.EntryCount} prices ({FormatBytes(stats.Prices.SizeBytes)})";
            MetadataCacheStatsText = $"{stats.Metadata.EntryCount} files ({FormatBytes(stats.Metadata.SizeBytes)})";
            CacheStatsSummary = $"Total: {FormatBytes(stats.TotalSizeBytes)} — Icons: {IconCacheStatsText} · Prices: {PriceCacheStatsText} · Metadata: {MetadataCacheStatsText}";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            CacheStatsSummary = "Unable to read cache stats";
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunCacheOperation))]
    private Task ClearIconCacheAsync(CancellationToken ct)
        => ClearCacheScopeAsync(CacheScope.Icons, "Icon cache cleared", ct);

    [RelayCommand(CanExecute = nameof(CanRunCacheOperation))]
    private Task ClearPriceCacheAsync(CancellationToken ct)
        => ClearCacheScopeAsync(CacheScope.Prices, "Price cache cleared", ct);

    [RelayCommand(CanExecute = nameof(CanRunCacheOperation))]
    private Task ClearAllCachesAsync(CancellationToken ct)
        => ClearCacheScopeAsync(CacheScope.All, "All caches cleared", ct);

    private async Task ClearCacheScopeAsync(CacheScope scope, string successMessage, CancellationToken ct)
    {
        if (_cacheManagement is null || IsCacheOperationRunning)
            return;

        IsCacheOperationRunning = true;
        ErrorMessage = null;
        CacheActionStatusText = string.Empty;

        try
        {
            await _cacheManagement.ClearAsync(scope, ct);
            await RefreshCacheStatsAsync(ct);
            CacheActionStatusText = successMessage;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsCacheOperationRunning = false;
        }
    }

    [RelayCommand]
    private void Reset()
    {
        LoadSettings();
        StatusText = "Settings reset";
    }

    [RelayCommand]
    private void GoBack()
    {
        _navigation.GoBack();
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
            return "0 B";
        if (bytes < 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        if (bytes < 1024L * 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F1} KB");
        if (bytes < 1024L * 1024 * 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F1} MB");
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB");
    }
}
