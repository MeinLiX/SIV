using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.UI.Services;
using SIV.UI.Utilities;
using System.Collections.ObjectModel;
using System.Globalization;

namespace SIV.UI.ViewModels;

public partial class PreviewViewModel : ViewModelBase, IDisposable
{
    private readonly IItemDefinitionProvider _provider;
    private readonly IGCServiceFactory _gcFactory;
    private readonly uint _appId;
    private readonly INavigationService _navigation;
    private CancellationTokenSource? _iconFetchCts;
    private uint _lastFetchedDefIndex;
    private int _lastFetchedPaintIndex = -1;
    private bool _suppressSelectionUpdates;
    private bool _disposed;

    [ObservableProperty]
    private ObservableCollection<WeaponInfo> _weapons = [];

    [ObservableProperty]
    private WeaponInfo? _selectedWeapon;

    [ObservableProperty]
    private ObservableCollection<PaintKitInfo> _paintKits = [];

    [ObservableProperty]
    private PaintKitInfo? _selectedPaintKit;

    [ObservableProperty]
    private double _wear = 0.15;

    public string WearText => Wear.ToString("F4", CultureInfo.InvariantCulture);

    [ObservableProperty]
    private int _seed;

    [ObservableProperty]
    private string _previewName = string.Empty;

    [ObservableProperty]
    private string _previewIconUrl = string.Empty;

    [ObservableProperty]
    private string _exteriorText = string.Empty;

    [ObservableProperty]
    private string _exteriorColor = string.Empty;

    [ObservableProperty]
    private string _searchWeaponText = string.Empty;

    [ObservableProperty]
    private string _searchSkinText = string.Empty;

    [ObservableProperty]
    private ObservableCollection<WeaponInfo> _filteredWeapons = [];

    [ObservableProperty]
    private ObservableCollection<PaintKitInfo> _filteredPaintKits = [];

    [ObservableProperty]
    private bool _isLoadingIcon;

    public bool ShowIconNotAvailable => string.IsNullOrEmpty(PreviewIconUrl) && !IsLoadingIcon && SelectedPaintKit is not null;
    public bool HasExteriorText => !string.IsNullOrEmpty(ExteriorText);

    partial void OnIsLoadingIconChanged(bool value) => OnPropertyChanged(nameof(ShowIconNotAvailable));
    partial void OnPreviewIconUrlChanged(string value) => OnPropertyChanged(nameof(ShowIconNotAvailable));
    partial void OnExteriorTextChanged(string value) => OnPropertyChanged(nameof(HasExteriorText));

    public override string Title => "Preview";

    public PreviewViewModel(IItemDefinitionProvider provider, IGCServiceFactory gcFactory, uint appId, INavigationService navigation)
    {
        _provider = provider;
        _gcFactory = gcFactory;
        _appId = appId;
        _navigation = navigation;

        var weapons = provider.GetSkinnableWeapons();
        Weapons = new ObservableCollection<WeaponInfo>(weapons);
        FilteredWeapons = new ObservableCollection<WeaponInfo>(weapons);
    }

    partial void OnSelectedWeaponChanged(WeaponInfo? value)
    {
        if (value is null)
        {
            _suppressSelectionUpdates = true;
            try
            {
                PaintKits.Clear();
                FilteredPaintKits.Clear();
                SearchSkinText = string.Empty;
                SelectedPaintKit = null;
            }
            finally
            {
                _suppressSelectionUpdates = false;
            }

            OnPropertyChanged(nameof(ShowIconNotAvailable));
            _ = UpdatePreviewAsync();
            return;
        }

        var kits = _provider.GetPaintKitsForWeapon(value.DefIndex);
        _suppressSelectionUpdates = true;
        try
        {
            PaintKits = new ObservableCollection<PaintKitInfo>(kits);
            SearchSkinText = string.Empty;
            FilteredPaintKits = new ObservableCollection<PaintKitInfo>(kits);
            SelectedPaintKit = null;
        }
        finally
        {
            _suppressSelectionUpdates = false;
        }

        OnPropertyChanged(nameof(ShowIconNotAvailable));
        _ = UpdatePreviewAsync();
    }

    partial void OnSelectedPaintKitChanged(PaintKitInfo? value)
    {
        OnPropertyChanged(nameof(ShowIconNotAvailable));
        if (!_suppressSelectionUpdates)
            _ = UpdatePreviewAsync(forceIconLookup: true);
    }

    partial void OnWearChanged(double value)
    {
        OnPropertyChanged(nameof(WearText));
        UpdateMetadataOnly();
    }

    partial void OnSeedChanged(int value) => UpdateMetadataOnly();

    partial void OnSearchWeaponTextChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            FilteredWeapons = new ObservableCollection<WeaponInfo>(Weapons);
            return;
        }

        FilteredWeapons = new ObservableCollection<WeaponInfo>(
            Weapons.Where(w => w.Name.Contains(value, StringComparison.OrdinalIgnoreCase)));
    }

    partial void OnSearchSkinTextChanged(string value)
    {
        if (_suppressSelectionUpdates)
            return;

        if (string.IsNullOrWhiteSpace(value))
        {
            FilteredPaintKits = new ObservableCollection<PaintKitInfo>(PaintKits);
            return;
        }

        FilteredPaintKits = new ObservableCollection<PaintKitInfo>(
            PaintKits.Where(p => p.Name.Contains(value, StringComparison.OrdinalIgnoreCase)));
    }

    // Wear values for fallback market lookups, ordered by listing frequency.
    // GetItemIconPath uses 0.15f internally, so try that first.
    private static readonly float[] FallbackWears = [0.15f, 0.25f, 0.01f, 0.40f, 0.80f];

    private void UpdateMetadataOnly()
    {
        if (SelectedWeapon is null)
            return;

        var paintIndex = SelectedPaintKit?.PaintIndex ?? 0;
        PreviewName = _provider.GetMarketHashName(SelectedWeapon.DefIndex, paintIndex, (float)Wear) ?? string.Empty;
        ExteriorText = paintIndex > 0 ? ExteriorHelper.GetDisplayName((float)Wear) : string.Empty;
        ExteriorColor = paintIndex > 0 ? ExteriorHelper.GetColor((float)Wear) : string.Empty;
    }

    private async Task UpdatePreviewAsync(bool forceIconLookup = false)
    {
        if (_disposed)
            return;

        ErrorMessage = null;

        if (SelectedWeapon is null)
        {
            CtsHelper.CancelAndDispose(ref _iconFetchCts);
            _lastFetchedDefIndex = 0;
            _lastFetchedPaintIndex = -1;
            PreviewName = string.Empty;
            PreviewIconUrl = string.Empty;
            ExteriorText = string.Empty;
            ExteriorColor = string.Empty;
            IsLoadingIcon = false;
            return;
        }

        var defIndex = SelectedWeapon.DefIndex;
        var paintIndex = SelectedPaintKit?.PaintIndex ?? 0;
        UpdateMetadataOnly();

        if (!forceIconLookup && _lastFetchedDefIndex == defIndex && _lastFetchedPaintIndex == paintIndex)
            return;

        CtsHelper.CancelAndDispose(ref _iconFetchCts);
        _lastFetchedDefIndex = defIndex;
        _lastFetchedPaintIndex = paintIndex;

        // Check local icon cache across common wears before hitting network
        var iconHash = _provider.GetItemIconPath(defIndex, paintIndex);
        if (iconHash is null && paintIndex > 0)
        {
            foreach (var fallbackWear in FallbackWears)
            {
                var mhn = _provider.GetMarketHashName(defIndex, paintIndex, fallbackWear);
                if (mhn is null) continue;
                var cached = _provider.ResolveIconHash(mhn);
                if (cached is not null)
                {
                    iconHash = cached;
                    break;
                }
            }
        }

        if (iconHash is not null)
        {
            PreviewIconUrl = SteamIconUrl.Normalize(iconHash, "720x420");
            IsLoadingIcon = false;
            return;
        }

        if (paintIndex == 0)
        {
            PreviewIconUrl = string.Empty;
            IsLoadingIcon = false;
            return;
        }

        IsLoadingIcon = true;
        PreviewIconUrl = string.Empty;

        var cts = CtsHelper.Replace(ref _iconFetchCts);

        try
        {
            var gameDef = _gcFactory.SupportedGames.FirstOrDefault(g => g.AppId == _appId);
            if (gameDef is null)
                return;

            var gcService = _gcFactory.Create(gameDef);

            // Try each exterior until one resolves an icon
            foreach (var fallbackWear in FallbackWears)
            {
                cts.Token.ThrowIfCancellationRequested();

                var mhn = _provider.GetMarketHashName(defIndex, paintIndex, fallbackWear);
                if (mhn is null)
                    continue;

                await gcService.FetchIconsFromMarketAsync([mhn], cts.Token);
                if (_disposed || cts.IsCancellationRequested)
                    return;

                iconHash = _provider.GetItemIconPath(defIndex, paintIndex);
                if (iconHash is not null)
                {
                    PreviewIconUrl = SteamIconUrl.Normalize(iconHash, "720x420");
                    return;
                }

                var resolved = _provider.ResolveIconHash(mhn);
                if (resolved is not null)
                {
                    PreviewIconUrl = SteamIconUrl.Normalize(resolved, "720x420");
                    return;
                }
            }

            PreviewIconUrl = string.Empty;
        }
        catch (OperationCanceledException)
        {
            // Selection changed or navigated back
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                PreviewIconUrl = string.Empty;
                ErrorMessage = ex.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(Volatile.Read(ref _iconFetchCts), cts))
                IsLoadingIcon = false;
            CtsHelper.TryDisposeIfCurrent(ref _iconFetchCts, cts);
        }
    }

    [RelayCommand]
    private void GoBack()
    {
        CtsHelper.CancelAndDispose(ref _iconFetchCts);
        _navigation.GoBack();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CtsHelper.CancelAndDispose(ref _iconFetchCts);
        GC.SuppressFinalize(this);
    }
}
