using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using SIV.App.Converters;
using SIV.Application.Interfaces;
using SIV.Domain.Games;
using SIV.Infrastructure.Cache;
using SIV.Infrastructure.Persistence;
using SIV.Infrastructure.Pricing;
using SIV.Infrastructure.Security;
using SIV.Infrastructure.Settings;
using SIV.Infrastructure.Steam;
using SIV.Infrastructure.Steam.GC;
using SIV.Infrastructure.Update;
using SIV.UI.Services;
using SIV.UI.ViewModels;

namespace SIV.App;

public static class ServiceCollectionExtensions
{
    private const long LogFileSizeLimitBytes = 10_485_760;

    public static ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        var appDataPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SIV");
        Directory.CreateDirectory(appDataPath);
        var dbPath = Path.Combine(appDataPath, "siv.db");
        var logPath = Path.Combine(appDataPath, "logs", "siv-.log");
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);

#if DEBUG
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .WriteTo.Debug(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .WriteTo.File(logPath, rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7, fileSizeLimitBytes: LogFileSizeLimitBytes, rollOnFileSizeLimit: true)
            .CreateLogger();
#else
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Error()
            .WriteTo.File(logPath, rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7, fileSizeLimitBytes: LogFileSizeLimitBytes, rollOnFileSizeLimit: true)
            .CreateLogger();
#endif

        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddSerilog(dispose: true);
        });

        var priceRepository = new PriceRepository($"Data Source={dbPath}");
        priceRepository.Initialize();
        services.AddSingleton<IPriceRepository>(priceRepository);

        services.AddSingleton<SteamConnectionService>();
        services.AddSingleton<SteamWebSession>();
        services.AddSingleton<IAccountSessionStorage, AccountSessionStorage>();
        services.AddSingleton<IAuthService, AuthService>();

        services.AddSingleton<IGameDefinition, CS2GameDefinition>();
        services.AddSingleton<IItemDefinitionProvider, CS2ItemDefinitionProvider>();
        services.AddSingleton<IGCServiceFactory, GCServiceFactory>();
        services.AddSingleton<IInventoryService, InventoryService>();

        services.AddSingleton<ISteamMarketRateLimiter>(sp =>
            new AdaptiveRateLimiter(sp.GetRequiredService<ISettingsService>()));
        services.AddSingleton(sp =>
            new CsgoTraderPriceFeed(Path.Combine(appDataPath, "cache"),
                sp.GetRequiredService<ILogger<CsgoTraderPriceFeed>>()));
        services.AddSingleton<IPriceProvider, SteamMarketPriceProvider>();
        services.AddSingleton<IPricingService, PricingService>();

        var settingsService = new JsonSettingsService(appDataPath);
        settingsService.Load();
        services.AddSingleton<ISettingsService>(settingsService);

        services.AddSingleton<IIconCacheService>(sp =>
            new IconCacheService(appDataPath, sp.GetRequiredService<ISettingsService>(),
                sp.GetRequiredService<ILogger<IconCacheService>>()));

        services.AddSingleton<INavigationService, NavigationService>();

        services.AddSingleton<IUpdateService, GitHubUpdateService>();

        services.AddTransient<MainViewModel>();

        var provider = services.BuildServiceProvider();

        StringToImageSourceConverter.IconCache = provider.GetRequiredService<IIconCacheService>();

        return provider;
    }
}
