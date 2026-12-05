using Microsoft.UI.Xaml;
using SIV.UI.ViewModels;

namespace SIV.App.Pages;

public sealed partial class CasketDetailWindow : Window
{
    private static readonly HashSet<CasketDetailWindow> OpenWindows = [];
    private Action<ElementTheme>? _themeChangedHandler;

    public CasketDetailViewModel ViewModel { get; }

    public CasketDetailWindow(CasketDetailViewModel viewModel)
    {
        ViewModel = viewModel;
        this.InitializeComponent();
        Bindings.Update();
        CasketDescriptionText.Visibility = ViewModel.HasCasketDescription
            ? Visibility.Visible
            : Visibility.Collapsed;

        Title = viewModel.CasketName;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragRegion);

        NativeWindowMethods.ConfigurePresenter(this);
        NativeWindowMethods.SetWindowSize(this, 960, 720);
        NativeWindowMethods.SetMinWindowSize(this, 700, 500);
        SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();

        if (Content is FrameworkElement root)
        {
            root.RequestedTheme = App.CurrentTheme;
            _themeChangedHandler = theme => root.RequestedTheme = theme;
            App.ThemeChanged += _themeChangedHandler;
        }

        OpenWindows.Add(this);
        Closed += CasketDetailWindow_Closed;
        ContentFrame.Navigate(typeof(CasketContentPage), viewModel);

        if (viewModel.TotalItemCount == 0)
            _ = LoadInitialContentsAsync(viewModel);
    }

    private static async Task LoadInitialContentsAsync(CasketDetailViewModel vm)
    {
        try
        {
            await vm.LoadContentsAsync(forceRefresh: false);
        }
        catch
        {
            // Errors and cancellation are already surfaced on CasketDetailViewModel.
        }
    }

    public static void CloseAll()
    {
        foreach (var window in OpenWindows.ToArray())
        {
            try
            {
                window.Close();
            }
            catch
            {
            }
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
        => Close();

    private void CasketDetailWindow_Closed(object sender, WindowEventArgs args)
    {
        OpenWindows.Remove(this);
        Closed -= CasketDetailWindow_Closed;

        if (_themeChangedHandler is not null)
        {
            App.ThemeChanged -= _themeChangedHandler;
            _themeChangedHandler = null;
        }

        NativeWindowMethods.RemoveMinWindowSize(this);
        ViewModel.Dispose();
    }
}
