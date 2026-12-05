using SIV.Application.Interfaces;

namespace SIV.Infrastructure.Storage;

/// <summary>
/// Default local application data directory layout for SIV (<c>%LocalAppData%\SIV</c> or custom root for tests).
/// </summary>
public sealed class AppDataPaths : IAppPaths
{
    public string RootDir { get; }
    public string CacheDir { get; }
    public string IconCacheDir { get; }
    public string DatabasePath { get; }
    public string LogsDir { get; }
    public string SettingsPath { get; }
    public string TokensDir { get; }
    public string AccountsManifestPath { get; }

    public AppDataPaths()
        : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SIV"))
    {
    }

    public AppDataPaths(string rootDir)
    {
        if (string.IsNullOrWhiteSpace(rootDir))
            throw new ArgumentException("Root directory path cannot be empty.", nameof(rootDir));

        RootDir = rootDir;
        CacheDir = Path.Combine(rootDir, "cache");
        IconCacheDir = Path.Combine(rootDir, "cache_assets");
        DatabasePath = Path.Combine(rootDir, "siv.db");
        LogsDir = Path.Combine(rootDir, "logs");
        SettingsPath = Path.Combine(rootDir, "settings.json");
        TokensDir = Path.Combine(rootDir, "tokens");
        AccountsManifestPath = Path.Combine(rootDir, "accounts.json");
    }

    public void EnsureBaseDirectories()
    {
        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(LogsDir);
    }
}
