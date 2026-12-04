using SIV.Infrastructure.Pricing;
using System.Net;
using System.Text.Json;

namespace SIV.Infrastructure.Steam.GC;

/// <summary>
/// Cached lookup index mapping CS2 economy image paths (e.g. <c>econ/stickers/...</c>,
/// <c>econ/default_generated/weapon_ak47_cu_ak47_cobra_light</c>, <c>econ/weapon_cases/...</c>)
/// to official Steam CDN icon URLs.
/// Eliminates Steam Market scraping for storage units, stickers, skins, and container drops.
/// </summary>
internal sealed class CS2IconIndex
{
    private const string DefaultSourceUrl =
        "https://raw.githubusercontent.com/ByMykel/counter-strike-image-tracker/main/static/images.json";
    private const string CacheFileName = "cs2_images.json";
    private const long MaxResponseBytes = 25 * 1024 * 1024;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(7);

    private static readonly HttpClient SharedHttp = CreateSharedHttpClient();

    private readonly string _cacheDir;
    private readonly HttpClient _http;
    private readonly Func<DateTime> _utcNow;
    private readonly SemaphoreSlim _loadLock = new(1, 1);

    private volatile IReadOnlyDictionary<string, string>? _iconsByPath;
    private int _backgroundRefreshInFlight;

    public CS2IconIndex()
        : this(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SIV", "cache"),
            SharedHttp,
            static () => DateTime.UtcNow)
    {
    }

    internal CS2IconIndex(string cacheDir, HttpClient? httpClient = null, Func<DateTime>? utcNow = null)
    {
        _cacheDir = cacheDir;
        _http = httpClient ?? SharedHttp;
        _utcNow = utcNow ?? (static () => DateTime.UtcNow);
    }

    public bool IsLoaded => _iconsByPath is { Count: > 0 };

    public void WarmUpInBackground()
    {
        if (IsLoaded)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await EnsureLoadedAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        });
    }

    public async Task EnsureLoadedAsync(CancellationToken ct = default)
    {
        if (IsLoaded)
            return;

        await _loadLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsLoaded)
                return;

            var cachePath = Path.Combine(_cacheDir, CacheFileName);
            if (TryLoadFromDisk(cachePath, out var diskMap, out var isStale))
            {
                _iconsByPath = diskMap;
                if (isStale)
                    TriggerBackgroundRefresh(cachePath);
                return;
            }

            var downloaded = await DownloadAndCacheAsync(cachePath, ct).ConfigureAwait(false);
            if (downloaded is { Count: > 0 })
                _iconsByPath = downloaded;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    public bool TryGetIconUrl(string? econPath, out string url)
    {
        url = string.Empty;
        var map = _iconsByPath;
        if (map is null || string.IsNullOrWhiteSpace(econPath))
            return false;

        var normalized = NormalizeEconPath(econPath);
        if (string.IsNullOrEmpty(normalized))
            return false;

        if (map.TryGetValue(normalized, out var direct))
        {
            url = direct;
            return true;
        }

        if (!normalized.StartsWith("econ/", StringComparison.OrdinalIgnoreCase)
            && map.TryGetValue("econ/" + normalized, out var prefixed))
        {
            url = prefixed;
            return true;
        }

        return false;
    }

    public bool TryGetStickerIconUrl(string? stickerMaterial, out string url)
    {
        url = string.Empty;
        if (string.IsNullOrWhiteSpace(stickerMaterial))
            return false;

        var normalized = NormalizeEconPath(stickerMaterial);
        if (TryGetIconUrl(normalized, out url))
            return true;

        if (!normalized.StartsWith("econ/stickers/", StringComparison.OrdinalIgnoreCase))
        {
            var candidate = normalized.StartsWith("stickers/", StringComparison.OrdinalIgnoreCase)
                ? "econ/" + normalized
                : "econ/stickers/" + normalized;

            if (TryGetIconUrl(candidate, out url))
                return true;
        }

        return false;
    }

    public bool TryGetWeaponSkinIconUrl(string? weaponEntityName, string? paintInternalName, out string url)
    {
        url = string.Empty;
        var map = _iconsByPath;
        if (map is null
            || string.IsNullOrWhiteSpace(weaponEntityName)
            || string.IsNullOrWhiteSpace(paintInternalName))
            return false;

        var baseKey = $"econ/default_generated/{weaponEntityName.Trim()}_{paintInternalName.Trim()}";
        if (map.TryGetValue(baseKey + "_light", out var light))
        {
            url = light;
            return true;
        }
        if (map.TryGetValue(baseKey + "_medium", out var medium))
        {
            url = medium;
            return true;
        }
        if (map.TryGetValue(baseKey + "_heavy", out var heavy))
        {
            url = heavy;
            return true;
        }

        return false;
    }

    private bool TryLoadFromDisk(string cachePath, out Dictionary<string, string> map, out bool isStale)
    {
        map = [];
        isStale = false;

        try
        {
            if (!File.Exists(cachePath))
                return false;

            var age = _utcNow() - File.GetLastWriteTimeUtc(cachePath);
            isStale = age >= CacheTtl;

            var bytes = File.ReadAllBytes(cachePath);
            if (bytes.Length == 0 || bytes.Length > MaxResponseBytes)
                return false;

            map = ParseImagesJson(bytes);
            return map.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private void TriggerBackgroundRefresh(string cachePath)
    {
        if (Interlocked.CompareExchange(ref _backgroundRefreshInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                var downloaded = await DownloadAndCacheAsync(cachePath, CancellationToken.None).ConfigureAwait(false);
                if (downloaded is { Count: > 0 })
                    _iconsByPath = downloaded;
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _backgroundRefreshInFlight, 0);
            }
        });
    }

    private async Task<Dictionary<string, string>?> DownloadAndCacheAsync(string cachePath, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(DefaultSourceUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            var bytes = await BoundedHttpReader.ReadBytesAsync(response.Content, MaxResponseBytes, ct)
                .ConfigureAwait(false);
            if (bytes is null || bytes.Length == 0)
                return null;

            var parsed = ParseImagesJson(bytes);
            if (parsed.Count == 0)
                return null;

            TrySaveDiskCache(cachePath, bytes);
            return parsed;
        }
        catch
        {
            return null;
        }
    }

    private static void TrySaveDiskCache(string cachePath, byte[] bytes)
    {
        var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var dir = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, cachePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    internal static Dictionary<string, string> ParseImagesJson(ReadOnlySpan<byte> utf8Json)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            return result;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                break;

            if (reader.TokenType != JsonTokenType.PropertyName)
                continue;

            var key = reader.GetString();
            if (!reader.Read())
                break;

            if (reader.TokenType == JsonTokenType.String)
            {
                var url = reader.GetString();
                if (!string.IsNullOrWhiteSpace(key) && IsAllowedSteamCdnUrl(url))
                    result[NormalizeEconPath(key)] = url!;
            }
            else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                reader.Skip();
            }
        }

        return result;
    }

    private static string NormalizeEconPath(string path)
    {
        var trimmed = path.Trim().Replace('\\', '/').TrimStart('/');
        if (trimmed.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return trimmed;
    }

    private static bool IsAllowedSteamCdnUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
            return false;

        var host = uri.Host;
        return host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("steamcdn-a.akamaihd.net", StringComparison.OrdinalIgnoreCase);
    }

    private static HttpClient CreateSharedHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SIV/1.1");
        return client;
    }
}
