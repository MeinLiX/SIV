using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using SIV.App.Pages;
using SIV.Application.Interfaces;
using SIV.UI.Utilities;
using SIV.UI.ViewModels;

namespace SIV.App;

public sealed partial class MainWindow : Window
{
    private MainViewModel? _viewModel;
    private string? _lastAvatarUrl;

    public MainWindow()
    {
        this.InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        NativeWindowMethods.ConfigurePresenter(this, maximizable: true);
        NativeWindowMethods.SetWindowSize(this, 1100, 750);
        NativeWindowMethods.SetMinWindowSize(this, 900, 600);
        SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();

        Closed += MainWindow_Closed;
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        CloseSecondaryWindows();
        App.Shutdown();
    }

    public void Initialize(MainViewModel viewModel)
    {
        _viewModel = viewModel;

        _viewModel.RequestAppExit += () =>
        {
            DispatcherQueue.TryEnqueue(App.Shutdown);
        };

        _viewModel.LoggedOut += () =>
        {
            DispatcherQueue.TryEnqueue(CloseSecondaryWindows);
        };

        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.CurrentView))
            {
                var target = _viewModel.CurrentView;
                if (DispatcherQueue.HasThreadAccess)
                {
                    NavigateToView(target);
                }
                else
                {
                    DispatcherQueue.TryEnqueue(() => NavigateToView(target));
                }
                UpdateToolbar();
            }
            else if (e.PropertyName is nameof(MainViewModel.IsLoggedIn)
                     or nameof(MainViewModel.PlayerName)
                     or nameof(MainViewModel.PlayerAvatarUrl)
                     or nameof(MainViewModel.UpdateAvailable)
                     or nameof(MainViewModel.UpdateVersion)
                     or nameof(MainViewModel.CurrentVersion))
            {
                UpdateToolbar();
            }
        };

        NavigateToView(_viewModel.CurrentView);
        UpdateToolbar();
    }

    private static void CloseSecondaryWindows()
    {
        if (App.Services?.GetService<ICasketWindowService>() is { } casketWindows)
            casketWindows.CloseAll();
        else
            CasketDetailWindow.CloseAll();
    }

    private void NavigateToView(ViewModelBase? vm)
    {
        if (vm is null) return;

        var pageType = vm switch
        {
            AccountPickerViewModel => typeof(AccountPickerPage),
            LoginViewModel => typeof(LoginPage),
            GameSelectorViewModel => typeof(GameSelectorPage),
            InventoryViewModel => typeof(InventoryPage),
            CasketDetailViewModel => typeof(CasketContentPage),
            InventoryGroupDetailViewModel => typeof(InventoryGroupDetailPage),
            PreviewViewModel => typeof(PreviewPage),
            SettingsViewModel => typeof(SettingsPage),
            _ => null
        };

        if (pageType is not null)
        {
            ContentFrame.Navigate(pageType, vm);
            ContentFrame.BackStack.Clear();
        }
    }

    public void UpdateToolbar()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var loggedIn = _viewModel?.IsLoggedIn ?? false;

            ProfileButton.Visibility = loggedIn ? Visibility.Visible : Visibility.Collapsed;

            var current = _viewModel?.CurrentVersion ?? "";
            VersionText.Text = string.IsNullOrEmpty(current) ? "" : $"v{current}";

            var updateAvailable = _viewModel?.UpdateAvailable ?? false;
            var showUpdateButton = _viewModel?.ShowUpdateButton ?? false;
            UpdateButton.Visibility = (updateAvailable && showUpdateButton) ? Visibility.Visible : Visibility.Collapsed;
            if (updateAvailable)
                UpdateButtonText.Text = $"Update to v{_viewModel?.UpdateVersion}";

            if (loggedIn && _viewModel is not null)
            {
                PlayerNameText.Text = _viewModel.PlayerName;

                var avatarUrl = _viewModel.PlayerAvatarUrl;
                if (!string.Equals(_lastAvatarUrl, avatarUrl, StringComparison.Ordinal))
                {
                    _lastAvatarUrl = avatarUrl;
                    if (SteamIconUrl.IsAllowedSteamCdnUrl(avatarUrl))
                    {
                        try
                        {
                            AvatarImage.Source = new BitmapImage(new System.Uri(avatarUrl))
                            {
                                DecodePixelType = DecodePixelType.Logical,
                                DecodePixelWidth = 32
                            };
                        }
                        catch
                        {
                            AvatarImage.Source = null;
                        }
                    }
                    else
                    {
                        AvatarImage.Source = null;
                    }
                }
            }
            else if (_lastAvatarUrl is not null)
            {
                _lastAvatarUrl = null;
                AvatarImage.Source = null;
            }
        });
    }

    private void ChangeGameButton_Click(object sender, RoutedEventArgs e)
        => _viewModel?.NavigateToGameSelectorCommand.Execute(null);

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
        => _viewModel?.NavigateToSettingsCommand.Execute(null);

    private void UpdateButton_Click(object sender, RoutedEventArgs e)
        => _viewModel?.InstallUpdateCommand.Execute(null);

    private void LogoutButton_Click(object sender, RoutedEventArgs e)
        => _viewModel?.LogoutCommand.Execute(null);

    private void CloseButton_Click(object sender, RoutedEventArgs e)
        => Close();
}
