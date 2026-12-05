using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using SIV.App.Converters;
using SIV.App.Services;
using SIV.Application.Interfaces;
using SIV.Domain.Games;
using SIV.Infrastructure.Cache;
using SIV.Infrastructure.Caching;
using SIV.Infrastructure.Http;
using SIV.Infrastructure.Persistence;
using SIV.Infrastructure.Pricing;
using SIV.Infrastructure.Security;
using SIV.Infrastructure.Settings;
using SIV.Infrastructure.Steam;
using SIV.Infrastructure.Steam.GC;
using SIV.Infrastructure.Storage;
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

        var appPaths = new AppDataPaths();
        appPaths.EnsureBaseDirectories();
        var logPath = Path.Combine(appPaths.LogsDir, "siv-.log");

#if DEBUG
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}", formatProvider: CultureInfo.InvariantCulture)
            .WriteTo.Debug(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}", formatProvider: CultureInfo.InvariantCulture)
            .WriteTo.File(logPath, formatProvider: CultureInfo.InvariantCulture, rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7, fileSizeLimitBytes: LogFileSizeLimitBytes, rollOnFileSizeLimit: true)
            .CreateLogger();
#else
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Error()
            .WriteTo.File(logPath, formatProvider: CultureInfo.InvariantCulture, rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7, fileSizeLimitBytes: LogFileSizeLimitBytes, rollOnFileSizeLimit: true)
            .CreateLogger();
#endif

        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddSerilog(dispose: true);
        });

        services.AddSingleton<IAppPaths>(appPaths);
        services.AddSingleton<SivHttpClientFactory>();
        services.AddSingleton<ConditionalHttpFileCache>();

        services.AddSingleton<JsonSettingsService>(sp =>
        {
            var settings = new JsonSettingsService(sp.GetRequiredService<IAppPaths>());
            settings.Load();
            return settings;
        });
        services.AddSingleton<ISettingsService>(sp => sp.GetRequiredService<JsonSettingsService>());

        services.AddSingleton<PriceRepository>(sp =>
        {
            var repo = new PriceRepository(sp.GetRequiredService<IAppPaths>());
            repo.Initialize();
            return repo;
        });
        services.AddSingleton<IPriceRepository>(sp => sp.GetRequiredService<PriceRepository>());

        services.AddSingleton<SteamConnectionService>();
        services.AddSingleton<SteamWebSession>();
        services.AddSingleton<IAccountSessionStorage, AccountSessionStorage>();
        services.AddSingleton<IAuthService, AuthService>();

        services.AddSingleton<IGameDefinition, CS2GameDefinition>();
        services.AddSingleton<CS2IconIndex>();
        services.AddSingleton<IItemDefinitionProvider, CS2ItemDefinitionProvider>();
        services.AddSingleton<IGCServiceFactory, GCServiceFactory>();
        services.AddSingleton<IInventoryService, InventoryService>();

        services.AddSingleton<ISteamMarketRateLimiter, AdaptiveRateLimiter>();
        services.AddSingleton<CsgoTraderPriceFeed>(sp =>
            new CsgoTraderPriceFeed(
                sp.GetRequiredService<IAppPaths>(),
                sp.GetRequiredService<SivHttpClientFactory>(),
                sp.GetRequiredService<ConditionalHttpFileCache>(),
                sp.GetRequiredService<ILogger<CsgoTraderPriceFeed>>()));
        services.AddSingleton<IPriceProvider, SteamMarketPriceProvider>();
        services.AddSingleton<IPricingService, PricingService>();

        services.AddSingleton<IIconCacheService, IconCacheService>();
        services.AddSingleton<ICacheManagementService, CacheManagementService>();

        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<ICasketWindowService, CasketWindowService>();

        services.AddSingleton<IUpdateService, GitHubUpdateService>();

        services.AddTransient<MainViewModel>();

        var provider = services.BuildServiceProvider();

        StringToImageSourceConverter.IconCache = provider.GetRequiredService<IIconCacheService>();

        return provider;
    }
}
