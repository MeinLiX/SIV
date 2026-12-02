using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SIV.Domain.Enums;
using SIV.UI.ViewModels;
using System.Diagnostics;

namespace SIV.App.Pages;

public sealed partial class SettingsPage : Page
{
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
            ViewModel = vm;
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

    private async void ShowPostSaveDialog()
    {
        if (App.MainWindow is MainWindow mw)
            mw.UpdateToolbar();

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
        if (result == ContentDialogResult.Primary)
        {
            ViewModel.GoBackCommand.Execute(null);
        }
    }

    private void OpenGitHub_Click(object sender, RoutedEventArgs e)
    {
        var url = ViewModel?.GitHubUrl;
        if (!TryValidateGitHubRepoUrl(url, out var safeUrl))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(safeUrl) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        var appDataPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SIV");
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
            Process.Start(startInfo);
        }
        catch
        {
        }
    }

    private static bool TryValidateGitHubRepoUrl(string? rawUrl, out string normalizedUrl)
    {
        normalizedUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(rawUrl))
            return false;

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2)
            return false;

        var owner = segments[0];
        var repo = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? segments[1][..^4]
            : segments[1];

        if (!IsSafeSegment(owner) || !IsSafeSegment(repo))
            return false;

        normalizedUrl = $"https://github.com/{owner}/{repo}";
        return true;
    }

    private static bool IsSafeSegment(string segment)
    {
        if (string.IsNullOrEmpty(segment)
            || segment.Length > 100
            || segment is "." or ".."
            || segment.Contains("..", StringComparison.Ordinal)
            || !char.IsAsciiLetterOrDigit(segment[0]))
        {
            return false;
        }

        foreach (var c in segment)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
                return false;
        }

        return true;
    }
}
