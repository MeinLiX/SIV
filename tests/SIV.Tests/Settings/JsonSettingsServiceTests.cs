using SIV.Domain.Enums;
using SIV.Infrastructure.Settings;
using Xunit;

namespace SIV.Tests.Settings;

public sealed class JsonSettingsServiceTests : IDisposable
{
    private readonly string _tempDir;

    public JsonSettingsServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "siv-settings-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void Defaults_UseSafeSteamMarketPacingAndEnableBulkPriceFeed()
    {
        var svc = new JsonSettingsService(_tempDir);

        Assert.Equal(2500, svc.PriceRequestDelayMs);
        Assert.Equal(1, svc.PriceMaxConcurrency);
        Assert.True(svc.UseBulkPriceFeed);
    }

    [Fact]
    public async Task SaveAsync_WritesAtomicallyAndRoundTripsViaLoadAndLoadAsync()
    {
        var writer = new JsonSettingsService(_tempDir)
        {
            PriceCacheDurationHours = 6,
            PriceRequestDelayMs = 3000,
            PriceMaxConcurrency = 2,
            UseBulkPriceFeed = false,
            Theme = AppTheme.Light,
            OpenLinkIn = OpenLinkIn.SteamApp,
            EnableIconCache = false
        };

        await writer.SaveAsync();

        Assert.True(File.Exists(Path.Combine(_tempDir, "settings.json")));
        Assert.False(File.Exists(Path.Combine(_tempDir, "settings.json.tmp")));

        var syncReader = new JsonSettingsService(_tempDir);
        syncReader.Load();
        Assert.Equal(6, syncReader.PriceCacheDurationHours);
        Assert.Equal(3000, syncReader.PriceRequestDelayMs);
        Assert.Equal(2, syncReader.PriceMaxConcurrency);
        Assert.False(syncReader.UseBulkPriceFeed);
        Assert.Equal(AppTheme.Light, syncReader.Theme);
        Assert.Equal(OpenLinkIn.SteamApp, syncReader.OpenLinkIn);
        Assert.False(syncReader.EnableIconCache);

        var asyncReader = new JsonSettingsService(_tempDir);
        await asyncReader.LoadAsync();
        Assert.Equal(6, asyncReader.PriceCacheDurationHours);
        Assert.False(asyncReader.UseBulkPriceFeed);
    }

    [Fact]
    public void Load_CorruptJson_BacksUpFileAndFallsBackToDefaults()
    {
        var path = Path.Combine(_tempDir, "settings.json");
        File.WriteAllText(path, "{ not valid json !!!");

        var svc = new JsonSettingsService(_tempDir);
        svc.Load();

        Assert.Equal(2500, svc.PriceRequestDelayMs);
        Assert.Equal(1, svc.PriceMaxConcurrency);
        Assert.True(svc.UseBulkPriceFeed);
        Assert.True(File.Exists(path + ".corrupt"));
    }

    [Fact]
    public async Task LoadAsync_CorruptJson_BacksUpFileAndFallsBackToDefaults()
    {
        var path = Path.Combine(_tempDir, "settings.json");
        await File.WriteAllTextAsync(path, "{{broken");

        var svc = new JsonSettingsService(_tempDir);
        await svc.LoadAsync();

        Assert.Equal(2500, svc.PriceRequestDelayMs);
        Assert.True(File.Exists(path + ".corrupt"));
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("http://github.com/MeinLiX/SIV")]
    [InlineData("https://evil.com/MeinLiX/SIV")]
    [InlineData("https://github.com/MeinLiX/SIV/extra")]
    public async Task SaveAndLoad_TamperedUpdateRepoUrl_RevertsToDefault(string tamperedUrl)
    {
        var path = Path.Combine(_tempDir, "settings.json");
        await File.WriteAllTextAsync(path, $$"""{ "UpdateRepoUrl": "{{tamperedUrl}}" }""");

        using var reader = new JsonSettingsService(_tempDir);
        reader.Load();
        Assert.Equal(JsonSettingsService.DefaultUpdateRepoUrl, reader.UpdateRepoUrl);

        reader.UpdateRepoUrl = tamperedUrl;
        await reader.SaveAsync();
        Assert.Equal(JsonSettingsService.DefaultUpdateRepoUrl, reader.UpdateRepoUrl);
    }
}
