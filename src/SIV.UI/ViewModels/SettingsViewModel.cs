using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SIV.Application.Interfaces;
using SIV.Domain.Enums;
using SIV.UI.Services;
using SIV.UI.Utilities;

namespace SIV.UI.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private readonly ISettingsService _settings;
    private readonly INavigationService _navigation;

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

    public SettingsViewModel(ISettingsService settings, INavigationService navigation)
    {
        _settings = settings;
        _navigation = navigation;
        LoadSettings();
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
}
