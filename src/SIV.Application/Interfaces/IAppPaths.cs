namespace SIV.Application.Interfaces;

/// <summary>
/// Centralizes all SIV local application data, cache, database, log, and token paths.
/// </summary>
public interface IAppPaths
{
    string RootDir { get; }
    string CacheDir { get; }
    string IconCacheDir { get; }
    string DatabasePath { get; }
    string LogsDir { get; }
    string SettingsPath { get; }
    string TokensDir { get; }
    string AccountsManifestPath { get; }
}
