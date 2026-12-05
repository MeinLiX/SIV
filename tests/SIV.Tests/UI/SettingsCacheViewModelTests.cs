using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Domain.Enums;
using SIV.UI.Services;
using SIV.UI.ViewModels;
using Xunit;

namespace SIV.Tests.UI;

public class SettingsCacheViewModelTests
{
    [Fact]
    public async Task SettingsViewModel_LoadsAndFormatsCacheStats_AndClearsScopes()
    {
        var settings = new FakeSettings();
        var nav = new NavigationService();
        var cache = new FakeCacheManagementService
        {
            Stats = new CacheStatsDto(
                Icons: new CacheAreaStats(120, 2 * 1024 * 1024),
                Prices: new CacheAreaStats(500, 512 * 1024),
                Metadata: new CacheAreaStats(3, 128 * 1024))
        };

        var vm = new SettingsViewModel(settings, nav, cache);
        await WaitUntilAsync(() => vm.CacheStatsSummary.Contains("Total:", StringComparison.Ordinal));

        Assert.True(vm.HasCacheManagement);
        Assert.Contains("120 icons (2.0 MB)", vm.IconCacheStatsText);
        Assert.Contains("500 prices (512.0 KB)", vm.PriceCacheStatsText);
        Assert.Contains("3 files (128.0 KB)", vm.MetadataCacheStatsText);
        Assert.Contains("2.6 MB", vm.CacheStatsSummary);

        // Clear Icons
        await vm.ClearIconCacheCommand.ExecuteAsync(null);
        Assert.Contains(CacheScope.Icons, cache.ClearedScopes);
        Assert.Equal("Icon cache cleared", vm.CacheActionStatusText);
        Assert.Equal("0 icons (0 B)", vm.IconCacheStatsText);

        // Clear Prices
        await vm.ClearPriceCacheCommand.ExecuteAsync(null);
        Assert.Contains(CacheScope.Prices, cache.ClearedScopes);
        Assert.Equal("Price cache cleared", vm.CacheActionStatusText);
        Assert.Equal("0 prices (0 B)", vm.PriceCacheStatsText);

        // Clear All
        await vm.ClearAllCachesCommand.ExecuteAsync(null);
        Assert.Contains(CacheScope.All, cache.ClearedScopes);
        Assert.Equal("All caches cleared", vm.CacheActionStatusText);
        Assert.Contains("Total: 0 B", vm.CacheStatsSummary);
    }

    [Fact]
    public async Task SettingsViewModel_AttachCacheManagement_EnablesCommandsAndHandlesErrors()
    {
        var settings = new FakeSettings();
        var nav = new NavigationService();
        var vm = new SettingsViewModel(settings, nav);

        Assert.False(vm.HasCacheManagement);
        Assert.Equal("Unavailable", vm.CacheStatsSummary);
        Assert.False(vm.ClearIconCacheCommand.CanExecute(null));
        Assert.False(vm.ClearPriceCacheCommand.CanExecute(null));
        Assert.False(vm.ClearAllCachesCommand.CanExecute(null));

        var cache = new FakeCacheManagementService { ThrowOnClear = true };
        vm.AttachCacheManagement(cache);
        await WaitUntilAsync(() => vm.CacheStatsSummary.Contains("Total:", StringComparison.Ordinal));

        Assert.True(vm.HasCacheManagement);
        Assert.True(vm.ClearIconCacheCommand.CanExecute(null));

        await vm.ClearAllCachesCommand.ExecuteAsync(null);
        Assert.True(vm.HasError);
        Assert.Equal("Clear failed", vm.ErrorMessage);
        Assert.False(vm.IsCacheOperationRunning);
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(-5, "0 B")]
    [InlineData(512, "512 B")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(2_621_440, "2.5 MB")]
    [InlineData(1_610_612_736, "1.50 GB")]
    public void FormatBytes_FormatsExpectedUnits(long bytes, string expected)
    {
        Assert.Equal(expected, SettingsViewModel.FormatBytes(bytes));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
            await Task.Delay(15);
    }

    private sealed class FakeCacheManagementService : ICacheManagementService
    {
        private Action<CacheScope>? _cacheCleared;

        public CacheStatsDto Stats { get; set; } = new(
            new CacheAreaStats(0, 0),
            new CacheAreaStats(0, 0),
            new CacheAreaStats(0, 0));

        public bool ThrowOnClear { get; set; }
        public List<CacheScope> ClearedScopes { get; } = [];

        public event Action<CacheScope>? CacheCleared
        {
            add => _cacheCleared += value;
            remove => _cacheCleared -= value;
        }

        public Task<CacheStatsDto> GetStatsAsync(CancellationToken ct = default)
            => Task.FromResult(Stats);

        public Task ClearAsync(CacheScope scope, CancellationToken ct = default)
        {
            if (ThrowOnClear)
                throw new IOException("Clear failed");

            ClearedScopes.Add(scope);
            Stats = scope switch
            {
                CacheScope.Icons => Stats with { Icons = new CacheAreaStats(0, 0) },
                CacheScope.Prices => Stats with { Prices = new CacheAreaStats(0, 0) },
                CacheScope.Metadata => Stats with { Metadata = new CacheAreaStats(0, 0) },
                _ => new CacheStatsDto(new CacheAreaStats(0, 0), new CacheAreaStats(0, 0), new CacheAreaStats(0, 0))
            };
            _cacheCleared?.Invoke(scope);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSettings : ISettingsService
    {
        public int PriceCacheDurationHours { get; set; } = 12;
        public int PriceRequestDelayMs { get; set; } = 2500;
        public int PriceMaxConcurrency { get; set; } = 1;
        public int PriceMaxConsecutiveFailures { get; set; } = 3;
        public int PriceRetryDelaySeconds { get; set; } = 10;
        public bool UseBulkPriceFeed { get; set; } = true;
        public AppTheme Theme { get; set; } = AppTheme.Dark;
        public bool EnableIconCache { get; set; } = true;
        public string UpdateRepoUrl { get; set; } = string.Empty;
        public OpenLinkIn OpenLinkIn { get; set; } = OpenLinkIn.Browser;
        public bool ShowUpdateButton { get; set; } = true;
        public Task SaveAsync() => Task.CompletedTask;
        public Task LoadAsync() => Task.CompletedTask;
    }
}
