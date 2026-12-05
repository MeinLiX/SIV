using Microsoft.UI.Windowing;
using SIV.App.Pages;
using SIV.Application.Interfaces;
using SIV.UI.ViewModels;

namespace SIV.App.Services;

public sealed class CasketWindowService : ICasketWindowService
{
    private readonly Dictionary<ulong, CasketDetailWindow> _windowsById = [];
    private readonly HashSet<CasketDetailWindow> _anonymousWindows = [];

    public bool TryActivateExisting(ulong casketId)
    {
        if (casketId == 0 || !_windowsById.TryGetValue(casketId, out var existing))
            return false;

        try
        {
            if (existing.AppWindow.Presenter is OverlappedPresenter presenter
                && presenter.State == OverlappedPresenterState.Minimized)
            {
                presenter.Restore();
            }

            existing.Activate();
            return true;
        }
        catch
        {
            _windowsById.Remove(casketId);
            return false;
        }
    }

    public void OpenCasketWindow(ulong casketId, object viewModel)
    {
        if (viewModel is not CasketDetailViewModel casketVm)
            throw new ArgumentException("Expected a CasketDetailViewModel instance.", nameof(viewModel));

        if (TryActivateExisting(casketId))
            return;

        var window = new CasketDetailWindow(casketVm);

        if (casketId > 0)
            _windowsById[casketId] = window;
        else
            _anonymousWindows.Add(window);

        window.Closed += (_, _) => Unregister(casketId, window);
        window.Activate();
    }

    public void CloseAll()
    {
        var all = _windowsById.Values.Concat(_anonymousWindows).Distinct().ToArray();
        _windowsById.Clear();
        _anonymousWindows.Clear();

        foreach (var window in all)
        {
            try
            {
                window.Close();
            }
            catch
            {
            }
        }

        CasketDetailWindow.CloseAll();
    }

    private void Unregister(ulong casketId, CasketDetailWindow window)
    {
        if (casketId > 0
            && _windowsById.TryGetValue(casketId, out var current)
            && ReferenceEquals(current, window))
        {
            _windowsById.Remove(casketId);
        }

        _anonymousWindows.Remove(window);
    }
}
