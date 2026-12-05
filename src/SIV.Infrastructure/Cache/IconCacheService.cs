using Microsoft.Extensions.Logging;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Application.Validation;
using SIV.Infrastructure.Http;
using SIV.Infrastructure.Storage;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace SIV.Infrastructure.Cache;

public sealed class IconCacheService : IIconCacheService, IDisposable
{
    private const int DownloadConcurrency = 6;
    private const long DefaultMaxCacheBytes = 256L * 1024 * 1024; // 256 MB
    private const long MaxIconDownloadBytes = 5L * 1024 * 1024;    // 5 MB
    private const int DefaultMaxCacheFiles = 10_000;
    private const int EvictionCheckInterval = 100;
    private const int MaxQueuedDownloads = 2_000;
    private const int MaxMissingUrls = 10_000;

    private readonly string _cacheDir;
    private readonly ISettingsService _settings;
    private readonly ILogger<IconCacheService> _logger;
    private readonly long _maxCacheBytes;
    private readonly int _maxCacheFiles;
    private readonly bool _ownsHttpClient;
    private readonly HttpClient _http;

    // In-memory indexes so UI-thread misses never run File.Exists or repeated SHA256.
    private readonly ConcurrentDictionary<string, string> _urlToPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _missingUrls = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _existingFileNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _lastAccessTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _queued = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<string> _channel = Channel.CreateBounded<string>(
        new BoundedChannelOptions(MaxQueuedDownloads)
        {
            SingleReader = false,
            FullMode = BoundedChannelFullMode.DropWrite
        });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task[] _workers;

    private int _writesSinceEviction;
    private int _evictionRunning;
    private int _disposed;

    public bool IsEnabled => _settings.EnableIconCache;

    public IconCacheService(
        IAppPaths paths,
        ISettingsService settings,
        SivHttpClientFactory httpFactory,
        ILogger<IconCacheService> logger)
        : this(
            (paths ?? throw new ArgumentNullException(nameof(paths))).IconCacheDir,
            settings,
            logger,
            (httpFactory ?? throw new ArgumentNullException(nameof(httpFactory))).NoRedirectClient,
            ownsHttpClient: false,
            DefaultMaxCacheBytes,
            DefaultMaxCacheFiles)
    {
    }

    public IconCacheService(string appDataPath, ISettingsService settings, ILogger<IconCacheService> logger)
        : this(appDataPath, settings, logger, httpClient: null, DefaultMaxCacheBytes, DefaultMaxCacheFiles)
    {
    }

    // Preserved internal signature for IconCacheAndStorageAndUpdateTests reflection coverage.
    internal IconCacheService(
        string appDataPath,
        ISettingsService settings,
        ILogger<IconCacheService> logger,
        HttpClient? httpClient,
        long maxCacheBytes = DefaultMaxCacheBytes,
        int maxCacheFiles = DefaultMaxCacheFiles)
        : this(
            Path.Combine(appDataPath, "cache_assets"),
            settings,
            logger,
            httpClient ?? CreateDedicatedHttpClient(),
            ownsHttpClient: httpClient is null,
            maxCacheBytes,
            maxCacheFiles)
    {
    }

    private IconCacheService(
        string cacheDir,
        ISettingsService settings,
        ILogger<IconCacheService> logger,
        HttpClient httpClient,
        bool ownsHttpClient,
        long maxCacheBytes,
        int maxCacheFiles)
    {
        _cacheDir = cacheDir;
        _settings = settings;
        _logger = logger;
        _http = httpClient;
        _ownsHttpClient = ownsHttpClient;
        _maxCacheBytes = maxCacheBytes;
        _maxCacheFiles = maxCacheFiles;

        InitializeCacheDirectory();

        var workerCt = _cts.Token;
        _workers = new Task[DownloadConcurrency];
        for (var i = 0; i < DownloadConcurrency; i++)
            _workers[i] = Task.Run(() => ProcessDownloadsAsync(workerCt));
    }

    public string? GetCachedPath(string httpUrl)
    {
        if (!IsEnabled
            || Volatile.Read(ref _disposed) != 0
            || !IsAllowedIconUrl(httpUrl))
            return null;

        if (_urlToPath.TryGetValue(httpUrl, out var cachedPath))
        {
            if (File.Exists(cachedPath))
            {
                _lastAccessTicks[Path.GetFileName(cachedPath)] = DateTime.UtcNow.Ticks;
                return cachedPath;
            }

            // Self-heal if cached icon was deleted externally on disk.
            RemoveStaleEntry(httpUrl, Path.GetFileName(cachedPath));
            return null;
        }

        if (_missingUrls.ContainsKey(httpUrl))
            return null;

        var fileName = ComputeFileName(httpUrl);
        if (_existingFileNames.ContainsKey(fileName))
        {
            var fullPath = Path.Combine(_cacheDir, fileName);
            if (File.Exists(fullPath))
            {
                _urlToPath.TryAdd(httpUrl, fullPath);
                _lastAccessTicks[fileName] = DateTime.UtcNow.Ticks;
                return fullPath;
            }

            RemoveStaleEntry(httpUrl, fileName);
            return null;
        }

        RecordMissingUrl(httpUrl);
        return null;
    }

    public void QueueForCaching(string httpUrl)
    {
        if (!IsEnabled
            || Volatile.Read(ref _disposed) != 0
            || !IsAllowedIconUrl(httpUrl))
            return;

        if (_urlToPath.ContainsKey(httpUrl))
            return;

        if (!_queued.TryAdd(httpUrl, 0))
            return;

        if (!_channel.Writer.TryWrite(httpUrl))
            _queued.TryRemove(httpUrl, out _);
    }

    public void InvalidateUrl(string httpUrl)
    {
        if (string.IsNullOrWhiteSpace(httpUrl))
            return;

        var fileName = ComputeFileName(httpUrl);
        _urlToPath.TryRemove(httpUrl, out _);
        _missingUrls.TryRemove(httpUrl, out _);
        _queued.TryRemove(httpUrl, out _);

        var fullPath = Path.Combine(_cacheDir, fileName);
        if (!File.Exists(fullPath))
        {
            _existingFileNames.TryRemove(fileName, out _);
            _lastAccessTicks.TryRemove(fileName, out _);
        }
    }

    public Task ClearAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            while (_channel.Reader.TryRead(out _))
            {
            }

            _urlToPath.Clear();
            _missingUrls.Clear();
            _existingFileNames.Clear();
            _lastAccessTicks.Clear();
            _queued.Clear();
            Interlocked.Exchange(ref _writesSinceEviction, 0);

            if (!Directory.Exists(_cacheDir))
                return;

            foreach (var path in Directory.EnumerateFiles(_cacheDir))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    AtomicFileWriter.TryDeleteFile(path);
                }
            }
        }, ct);
    }

    public Task<CacheAreaStats> GetStatsAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            if (!Directory.Exists(_cacheDir))
                return new CacheAreaStats(0, 0);

            var count = 0;
            long totalBytes = 0;
            foreach (var path in Directory.EnumerateFiles(_cacheDir, "*.png"))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists)
                        continue;
                    count++;
                    totalBytes += info.Length;
                }
                catch
                {
                }
            }

            return new CacheAreaStats(count, totalBytes);
        }, ct);
    }

    internal static bool IsAllowedIconUrl(string? url)
        => SteamCdnUrl.IsAllowed(url);

    internal static bool IsValidImagePayload(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 4)
            return false;

        // PNG: 89 50 4E 47
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return true;

        // JPEG: FF D8 FF
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return true;

        // GIF87a / GIF89a
        if (bytes.Length >= 6
            && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F'
            && bytes[3] == (byte)'8' && (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') && bytes[5] == (byte)'a')
            return true;

        // WEBP: RIFF....WEBP
        if (bytes.Length >= 12
            && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            return true;

        return false;
    }

    private void InitializeCacheDirectory()
    {
        try
        {
            Directory.CreateDirectory(_cacheDir);
            AtomicFileWriter.CleanupStaleTempFiles(_cacheDir);

            var existingCount = 0;
            long existingBytes = 0;

            foreach (var entry in Directory.EnumerateFiles(_cacheDir, "*.png"))
            {
                try
                {
                    var info = new FileInfo(entry);
                    if (!info.Exists)
                        continue;

                    _existingFileNames.TryAdd(info.Name, 0);
                    _lastAccessTicks.TryAdd(info.Name, info.LastWriteTimeUtc.Ticks);
                    existingCount++;
                    existingBytes += info.Length;
                }
                catch
                {
                }
            }

            if (existingCount > _maxCacheFiles || existingBytes > _maxCacheBytes)
                TriggerBackgroundEviction();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to initialize icon cache directory {CacheDir}", _cacheDir);
        }
    }

    private async Task ProcessDownloadsAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var url in _channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var fileName = ComputeFileName(url);
                var filePath = Path.Combine(_cacheDir, fileName);

                if (_existingFileNames.ContainsKey(fileName) && File.Exists(filePath))
                {
                    _urlToPath[url] = filePath;
                    _lastAccessTicks[fileName] = DateTime.UtcNow.Ticks;
                    _missingUrls.TryRemove(url, out _);
                    _queued.TryRemove(url, out _);
                    continue;
                }

                try
                {
                    using var response = await ValidatedRedirectSender.SendGetAsync(
                        _http,
                        url,
                        static candidate => SteamCdnUrl.TryValidate(candidate, out var uri) ? uri : null,
                        maxRedirects: ValidatedRedirectSender.DefaultMaxRedirects,
                        logger: _logger,
                        ct: ct).ConfigureAwait(false);

                    if (response is null || !response.IsSuccessStatusCode)
                    {
                        _queued.TryRemove(url, out _);
                        continue;
                    }

                    var bytes = await BoundedHttpReader.ReadBytesAsync(response.Content, MaxIconDownloadBytes, ct)
                        .ConfigureAwait(false);
                    if (bytes.Length == 0 || !IsValidImagePayload(bytes))
                    {
                        _queued.TryRemove(url, out _);
                        continue;
                    }

                    await AtomicFileWriter.WriteAllBytesAsync(filePath, bytes, ct).ConfigureAwait(false);

                    _existingFileNames.TryAdd(fileName, 0);
                    _lastAccessTicks[fileName] = DateTime.UtcNow.Ticks;
                    _urlToPath[url] = filePath;
                    _missingUrls.TryRemove(url, out _);
                    _queued.TryRemove(url, out _);

                    if (Interlocked.Increment(ref _writesSinceEviction) >= EvictionCheckInterval)
                    {
                        Interlocked.Exchange(ref _writesSinceEviction, 0);
                        TriggerBackgroundEviction();
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _queued.TryRemove(url, out _);
                    _logger.LogDebug(ex, "Failed to cache icon: {Url}", url);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void TriggerBackgroundEviction()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (Interlocked.CompareExchange(ref _evictionRunning, 1, 0) != 0)
            return;

        CancellationToken ct;
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.Exchange(ref _evictionRunning, 0);
                return;
            }
            ct = _cts.Token;
        }
        catch (ObjectDisposedException)
        {
            Interlocked.Exchange(ref _evictionRunning, 0);
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                EvictIfNeeded(ct);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Icon cache eviction failed");
            }
            finally
            {
                Interlocked.Exchange(ref _evictionRunning, 0);
            }
        });
    }

    internal void EvictIfNeeded(CancellationToken ct = default)
    {
        if (!Directory.Exists(_cacheDir))
            return;

        var files = new List<(string FullPath, string Name, long Length, long LruTicks)>();
        long totalBytes = 0;

        foreach (var path in Directory.EnumerateFiles(_cacheDir, "*.png"))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    continue;

                var diskTicks = info.LastWriteTimeUtc.Ticks;
                var lruTicks = _lastAccessTicks.TryGetValue(info.Name, out var accessTicks)
                    ? Math.Max(diskTicks, accessTicks)
                    : diskTicks;

                files.Add((path, info.Name, info.Length, lruTicks));
                totalBytes += info.Length;
            }
            catch
            {
            }
        }

        if (files.Count <= _maxCacheFiles && totalBytes <= _maxCacheBytes)
            return;

        var targetBytes = (long)(_maxCacheBytes * 0.8);
        var targetFiles = (int)(_maxCacheFiles * 0.8);
        files.Sort((a, b) => a.LruTicks.CompareTo(b.LruTicks));

        var evictedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remainingFiles = files.Count;

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (remainingFiles <= targetFiles && totalBytes <= targetBytes)
                break;

            if (AtomicFileWriter.TryDeleteFile(file.FullPath))
            {
                totalBytes -= file.Length;
                remainingFiles--;
                _existingFileNames.TryRemove(file.Name, out _);
                _lastAccessTicks.TryRemove(file.Name, out _);
                evictedNames.Add(file.Name);
            }
        }

        if (evictedNames.Count > 0)
        {
            foreach (var kvp in _urlToPath)
            {
                var fileName = Path.GetFileName(kvp.Value);
                if (evictedNames.Contains(fileName))
                {
                    _urlToPath.TryRemove(kvp.Key, out _);
                    _queued.TryRemove(kvp.Key, out _);
                }
            }
        }
    }

    internal static string ComputeFileName(string url)
    {
        Span<byte> hash = stackalloc byte[32];
        var maxByteCount = Encoding.UTF8.GetMaxByteCount(url.Length);
        if (maxByteCount <= 512)
        {
            Span<byte> utf8 = stackalloc byte[maxByteCount];
            var written = Encoding.UTF8.GetBytes(url, utf8);
            SHA256.HashData(utf8[..written], hash);
        }
        else
        {
            SHA256.HashData(Encoding.UTF8.GetBytes(url), hash);
        }

        return $"{Convert.ToHexStringLower(hash)}.png";
    }

    private void RemoveStaleEntry(string httpUrl, string fileName)
    {
        _urlToPath.TryRemove(httpUrl, out _);
        _existingFileNames.TryRemove(fileName, out _);
        _lastAccessTicks.TryRemove(fileName, out _);
        _queued.TryRemove(httpUrl, out _);
    }

    private void RecordMissingUrl(string httpUrl)
    {
        if (_missingUrls.Count >= MaxMissingUrls)
            _missingUrls.Clear();

        _missingUrls.TryAdd(httpUrl, 0);
    }

    private static HttpClient CreateDedicatedHttpClient()
        => SivHttpClientFactory.CreateClient(
            allowAutoRedirect: false,
            userAgent: SivHttpClientFactory.SivUserAgent,
            timeout: TimeSpan.FromSeconds(30),
            maxConnectionsPerServer: DownloadConcurrency,
            preferHttp2: false);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _channel.Writer.TryComplete();
        _cts.Cancel();

        try
        {
            Task.WaitAll(_workers, TimeSpan.FromSeconds(2));
        }
        catch
        {
        }

        if (_ownsHttpClient)
            _http.Dispose();

        _cts.Dispose();
    }
}
