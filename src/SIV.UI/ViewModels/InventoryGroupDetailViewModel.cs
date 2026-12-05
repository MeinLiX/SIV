using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.UI.Services;
using System.Collections.ObjectModel;

namespace SIV.UI.ViewModels;

public partial class InventoryGroupDetailViewModel : ViewModelBase
{
    private readonly INavigationService _navigation;
    private readonly Func<InventoryItemViewModel, CancellationToken, Task>? _openCasketItemAsync;
    private readonly ICasketWindowService? _casketWindowService;

    [ObservableProperty]
    private string _groupName = string.Empty;

    [ObservableProperty]
    private ObservableCollection<InventoryItemViewModel> _items = [];

    public override string Title => GroupName;

    public InventoryGroupDetailViewModel(
        string groupName,
        IReadOnlyList<InventoryItem> items,
        INavigationService navigation,
        IItemDefinitionProvider? itemDefs = null)
    {
        _navigation = navigation;
        GroupName = groupName;

        var iconByDefIndex = InventoryItemViewModelFactory.BuildIconMap(items);

        Items = new ObservableCollection<InventoryItemViewModel>(items.Select(i =>
            InventoryItemViewModelFactory.CreateViewModel(i, itemDefs, iconByDefIndex)));
    }

    public InventoryGroupDetailViewModel(
        string groupName,
        IReadOnlyList<InventoryItemViewModel> existingItems,
        INavigationService navigation,
        Func<InventoryItemViewModel, CancellationToken, Task>? openCasketItemAsync = null,
        ICasketWindowService? casketWindowService = null)
    {
        _navigation = navigation;
        _openCasketItemAsync = openCasketItemAsync;
        _casketWindowService = casketWindowService;
        GroupName = groupName;
        Items = new ObservableCollection<InventoryItemViewModel>(existingItems);
    }

    [RelayCommand]
    private async Task OpenCasketItemAsync(InventoryItemViewModel item, CancellationToken ct)
    {
        if (!item.IsCasket)
            return;

        if (_casketWindowService?.TryActivateExisting(item.Id) == true)
            return;

        if (_openCasketItemAsync is null)
            return;

        ErrorMessage = null;
        try
        {
            await _openCasketItemAsync(item, ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void GoBack()
    {
        _navigation.GoBack();
    }
}
