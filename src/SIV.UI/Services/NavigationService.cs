using SIV.UI.ViewModels;

namespace SIV.UI.Services;

public sealed class NavigationService : INavigationService, IDisposable
{
    private readonly Stack<ViewModelBase> _history = new();

    public ViewModelBase? CurrentView { get; private set; }
    public bool CanGoBack => _history.Count > 0;

    public event Action? NavigationChanged;

    public void NavigateTo(ViewModelBase viewModel)
    {
        if (CurrentView is not null)
            _history.Push(CurrentView);

        CurrentView = viewModel;
        NavigationChanged?.Invoke();
    }

    public void GoBack()
    {
        if (_history.Count == 0) return;

        var leaving = CurrentView;
        CurrentView = _history.Pop();
        NavigationChanged?.Invoke();

        if (leaving is IDisposable disposable && !ReferenceEquals(leaving, CurrentView))
            disposable.Dispose();
    }

    public void ClearHistory()
    {
        ClearAndDisposeAll(notify: true);
    }

    public void Dispose()
    {
        NavigationChanged = null;
        ClearAndDisposeAll(notify: false);
    }

    private void ClearAndDisposeAll(bool notify)
    {
        var toDispose = new List<IDisposable>();
        if (CurrentView is IDisposable currentDisposable)
            toDispose.Add(currentDisposable);

        while (_history.Count > 0)
        {
            if (_history.Pop() is IDisposable histDisposable)
                toDispose.Add(histDisposable);
        }

        CurrentView = null;
        if (notify)
            NavigationChanged?.Invoke();

        foreach (var d in toDispose)
            d.Dispose();
    }
}
