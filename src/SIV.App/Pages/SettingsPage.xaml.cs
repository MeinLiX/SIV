using System.Diagnostics.CodeAnalysis;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SIV.App.Converters;
using SIV.Application.Interfaces;
using SIV.Application.Validation;
using SIV.Domain.Enums;
using SIV.UI.ViewModels;

namespace SIV.App.Pages;

public sealed partial class SettingsPage : Page
{
    private bool _isDialogOpen;

    public SettingsViewModel ViewModel { get; private set; } = null!;

    public SettingsPage()
    {
        this.InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is SettingsViewModel vm)
        {
            if (ViewModel is not null)
            {
                ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
                ViewModel.OnSaved = null;
            }

            ViewModel = vm;
            if (App.Services?.GetService<ICacheManagementService>() is { } cacheManagement)
                ViewModel.AttachCacheManagement(cacheManagement);

            ViewModel.PropertyChanged += ViewModel_PropertyChanged;
            ViewModel.OnSaved = ShowPostSaveDialog;
            Bindings.Update();
            UpdateUpdateInfoBarSeverity();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        if (ViewModel is not null)
        {
            App.ApplyTheme(ViewModel.SavedTheme);
            ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
            ViewModel.OnSaved = null;
        }
    }

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.SelectedThemeIndex))
        {
            if (Enum.IsDefined((AppTheme)ViewModel.SelectedThemeIndex))
                App.ApplyTheme((AppTheme)ViewModel.SelectedThemeIndex);
        }
        else if (e.PropertyName == nameof(SettingsViewModel.UpdateInfoSeverity))
        {
            UpdateUpdateInfoBarSeverity();
        }
    }

    private void UpdateUpdateInfoBarSeverity()
    {
        UpdateInfoBar.Severity = ViewModel.UpdateInfoSeverity == 1
            ? InfoBarSeverity.Success
            : InfoBarSeverity.Informational;
    }

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "WinUI XAML event handler must be an instance method.")]
    private void NumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (double.IsNaN(args.NewValue))
        {
            sender.Value = double.IsNaN(args.OldValue) ? sender.Minimum : args.OldValue;
        }
    }

    private void SettingsNav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
        {
            GeneralSection.Visibility = tag == "General" ? Visibility.Visible : Visibility.Collapsed;
            PricingSection.Visibility = tag == "Pricing" ? Visibility.Visible : Visibility.Collapsed;
            AboutSection.Visibility = tag == "About" ? Visibility.Visible : Visibility.Collapsed;
            ActionBar.Visibility = tag == "About" ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void ErrorBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        ViewModel?.ClearError();
    }

    private async void ShowPostSaveDialog()
    {
        try
        {
            if (App.MainWindow is MainWindow mw)
                mw.UpdateToolbar();

            if (ViewModel is not null && !ViewModel.EnableIconCache)
                StringToImageSourceConverter.ClearCache();

            if (_isDialogOpen || XamlRoot is null)
                return;

            _isDialogOpen = true;
            var dialog = new ContentDialog
            {
                Title = "Settings saved",
                Content = "Would you like to go back or continue editing?",
                PrimaryButtonText = "Go Back",
                CloseButtonText = "Stay",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot
            };

            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary && ViewModel is not null)
            {
                ViewModel.GoBackCommand.Execute(null);
            }
        }
        catch
        {
            // Prevent unhandled async void exceptions during page teardown or ContentDialog re-entrancy.
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private void OpenGitHub_Click(object sender, RoutedEventArgs e)
    {
        var url = ViewModel?.GitHubUrl;
        if (!GitHubRepoUrl.TryNormalize(url, out var safeUrl))
            return;

        try
        {
            using var _ = Process.Start(new ProcessStartInfo(safeUrl) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        var appDataPath = App.Services?.GetService<IAppPaths>()?.RootDir
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SIV");
        if (!Directory.Exists(appDataPath))
            return;

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add(appDataPath);
            using var _ = Process.Start(startInfo);
        }
        catch
        {
        }
    }
}
