using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SIV.Application.Interfaces;
using SIV.UI.Services;
using System.Collections.ObjectModel;

namespace SIV.UI.ViewModels;

public partial class GameSelectorViewModel : ViewModelBase, IDisposable
{
    private readonly IGCServiceFactory _gcFactory;
    private readonly Action<uint> _onGameSelected;
    private CancellationTokenSource? _loadCts = new();
    private bool _disposed;

    [ObservableProperty]
    private ObservableCollection<GameViewModel> _games = [];

    [ObservableProperty]
    private GameViewModel? _selectedGame;

    public override string Title => "Select Game";

    public GameSelectorViewModel(IGCServiceFactory gcFactory, Action<uint> onGameSelected)
    {
        _gcFactory = gcFactory;
        _onGameSelected = onGameSelected;
        LoadGames();
        if (_loadCts is not null)
            _ = LoadItemCountsAsync(_loadCts.Token);
    }

    private void LoadGames()
    {
        Games.Clear();
        foreach (var def in _gcFactory.SupportedGames)
        {
            Games.Add(new GameViewModel(def));
        }

        if (Games.Count == 1)
            SelectedGame = Games[0];
    }

    private async Task LoadItemCountsAsync(CancellationToken ct)
    {
        foreach (var game in Games)
        {
            if (_disposed || ct.IsCancellationRequested)
                return;

            game.IsLoadingCount = true;
            try
            {
                var def = _gcFactory.SupportedGames.FirstOrDefault(d => d.AppId == game.AppId);
                if (def is null)
                    continue;

                var service = _gcFactory.Create(def);
                var count = await service.GetInventoryCountAsync(ct);
                if (!_disposed && !ct.IsCancellationRequested)
                    game.ItemCount = count;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
            }
            finally
            {
                game.IsLoadingCount = false;
            }
        }
    }

    partial void OnSelectedGameChanged(GameViewModel? value)
    {
        SelectGameCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSelectGame))]
    private void SelectGame()
    {
        if (SelectedGame is null)
            return;

        CtsHelper.CancelAndDispose(ref _loadCts);
        _onGameSelected(SelectedGame.AppId);
    }

    private bool CanSelectGame() => SelectedGame is not null;

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CtsHelper.CancelAndDispose(ref _loadCts);
        GC.SuppressFinalize(this);
    }
}
