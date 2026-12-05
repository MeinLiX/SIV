using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Serilog;
using SIV.App.Converters;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Enums;
using SIV.UI.ViewModels;

namespace SIV.App;

public partial class App : Microsoft.UI.Xaml.Application
{
    private static ICacheManagementService? _cacheManagement;
    private static int _shutdownStarted;

    public static ServiceProvider Services { get; private set; } = null!;
    public static Window MainWindow { get; private set; } = null!;

    public App()
    {
        this.InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Services = ServiceCollectionExtensions.ConfigureServices();
        UnhandledException += OnUnhandledException;

        _cacheManagement = Services.GetService<ICacheManagementService>();
        if (_cacheManagement is not null)
            _cacheManagement.CacheCleared += OnCacheCleared;

        MainWindow = new MainWindow
        {
            Title = "SIV — Steam Inventory Viewer"
        };

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app", "siv_icon.ico");
        if (File.Exists(iconPath))
            MainWindow.AppWindow.SetIcon(iconPath);

        ApplyTheme(Services.GetRequiredService<ISettingsService>().Theme);

        var mainVm = Services.GetRequiredService<MainViewModel>();
        ((MainWindow)MainWindow).Initialize(mainVm);

        MainWindow.Activate();
    }

    public static void Shutdown()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
            return;

        try
        {
            if (_cacheManagement is not null)
            {
                _cacheManagement.CacheCleared -= OnCacheCleared;
                _cacheManagement = null;
            }

            StringToImageSourceConverter.ClearCache();
            Services?.Dispose();
            Log.CloseAndFlush();
        }
        finally
        {
            Environment.Exit(0);
        }
    }

    public static ElementTheme CurrentTheme { get; private set; } = ElementTheme.Default;
    public static event Action<ElementTheme>? ThemeChanged;

    public static void ApplyTheme(AppTheme theme)
    {
        var elementTheme = theme switch
        {
            AppTheme.Dark => ElementTheme.Dark,
            AppTheme.Light => ElementTheme.Light,
            _ => ElementTheme.Default
        };

        CurrentTheme = elementTheme;

        if (MainWindow.Content is FrameworkElement root)
        {
            root.RequestedTheme = elementTheme;
        }

        ThemeChanged?.Invoke(elementTheme);
    }

    private static void OnCacheCleared(CacheScope scope)
    {
        if (scope is CacheScope.Icons or CacheScope.All)
            StringToImageSourceConverter.ClearCache();
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        if (e.Exception is not null)
        {
            Log.Error(e.Exception, "Unhandled UI exception. Message={Message}", e.Message);
        }
        else
        {
            Log.Error("Unhandled UI exception without exception payload. Message={Message}", e.Message);
        }
    }
}
