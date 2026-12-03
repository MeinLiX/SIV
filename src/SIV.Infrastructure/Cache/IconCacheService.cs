using Microsoft.Extensions.Logging;
using SIV.Application.Interfaces;
using System.Collections.Concurrent;
using System.Net;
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

    private readonly string _cacheDir;
    private readonly ISettingsService _settings;
    private readonly ILogger<IconCacheService> _logger;
    private readonly long _maxCacheBytes;
    private readonly int _maxCacheFiles;
    private readonly bool _ownsHttpClient;
    private readonly HttpClient _http;

    // In-memory indexes so UI-thread GetCachedPath never runs File.Exists or repeated SHA256.
    private readonly ConcurrentDictionary<string, string> _urlToPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _missingUrls = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _existingFileNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _queued = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<string> _channel = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = false });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task[] _workers;

    private int _writesSinceEviction;
    private int _evictionRunning;
    private int _disposed;

    public bool IsEnabled => _settings.EnableIconCache;

    public IconCacheService(string appDataPath, ISettingsService settings, ILogger<IconCacheService> logger)
        : this(appDataPath, settings, logger, httpClient: null, DefaultMaxCacheBytes, DefaultMaxCacheFiles)
    {
    }

    internal IconCacheService(
        string appDataPath,
        ISettingsService settings,
        ILogger<IconCacheService> logger,
        HttpClient? httpClient,
        long maxCacheBytes = DefaultMaxCacheBytes,
        int maxCacheFiles = DefaultMaxCacheFiles)
    {
        _cacheDir = Path.Combine(appDataPath, "cache_assets");
        _settings = settings;
        _logger = logger;
        _maxCacheBytes = maxCacheBytes;
        _maxCacheFiles = maxCacheFiles;

        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                AutomaticDecompression = DecompressionMethods.All,
                MaxConnectionsPerServer = DownloadConcurrency
            };
            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            _ownsHttpClient = true;
        }

        InitializeCacheDirectory();

        _workers = new Task[DownloadConcurrency];
        for (var i = 0; i < DownloadConcurrency; i++)
            _workers[i] = Task.Run(() => ProcessDownloadsAsync(_cts.Token));
    }

    public string? GetCachedPath(string httpUrl)
    {
        if (!IsEnabled
            || Volatile.Read(ref _disposed) != 0
            || !IsAllowedIconUrl(httpUrl))
            return null;

        if (_urlToPath.TryGetValue(httpUrl, out var cachedPath))
            return cachedPath;

        if (_missingUrls.ContainsKey(httpUrl))
            return null;

        var fileName = ComputeFileName(httpUrl);
        if (_existingFileNames.ContainsKey(fileName))
        {
            var fullPath = Path.Combine(_cacheDir, fileName);
            _urlToPath.TryAdd(httpUrl, fullPath);
            return fullPath;
        }

        _missingUrls.TryAdd(httpUrl, 0);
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

        _channel.Writer.TryWrite(httpUrl);
    }

    internal static bool IsAllowedIconUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        var host = uri.Host;
        return host.Equals("steamstatic.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("steamcdn-a.akamaihd.net", StringComparison.OrdinalIgnoreCase);
    }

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
            var existingCount = 0;

            foreach (var entry in Directory.EnumerateFiles(_cacheDir))
            {
                var name = Path.GetFileName(entry);
                if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    _existingFileNames.TryAdd(name, 0);
                    existingCount++;
                }
                else if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(entry);
                }
            }

            if (existingCount > _maxCacheFiles)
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

                if (_existingFileNames.ContainsKey(fileName))
                {
                    _urlToPath[url] = filePath;
                    _missingUrls.TryRemove(url, out _);
                    continue;
                }

                string? tempPath = null;
                try
                {
                    using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        _queued.TryRemove(url, out _);
                        continue;
                    }

                    var bytes = await BoundedHttpReader.ReadBytesAsync(response.Content, MaxIconDownloadBytes, ct).ConfigureAwait(false);
                    if (bytes.Length == 0 || !IsValidImagePayload(bytes))
                    {
                        _queued.TryRemove(url, out _);
                        continue;
                    }

                    tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
                    await File.WriteAllBytesAsync(tempPath, bytes, ct).ConfigureAwait(false);
                    File.Move(tempPath, filePath, overwrite: true);
                    tempPath = null;

                    _existingFileNames.TryAdd(fileName, 0);
                    _urlToPath[url] = filePath;
                    _missingUrls.TryRemove(url, out _);

                    if (Interlocked.Increment(ref _writesSinceEviction) >= EvictionCheckInterval)
                    {
                        Interlocked.Exchange(ref _writesSinceEviction, 0);
                        TriggerBackgroundEviction();
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    if (tempPath is not null)
                        TryDeleteFile(tempPath);
                    break;
                }
                catch (Exception ex)
                {
                    if (tempPath is not null)
                        TryDeleteFile(tempPath);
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

        _ = Task.Run(() =>
        {
            try
            {
                EvictIfNeeded(_cts.Token);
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

        var files = new List<(string FullPath, string Name, long Length, DateTime LastWriteUtc)>();
        long totalBytes = 0;

        foreach (var path in Directory.EnumerateFiles(_cacheDir, "*.png"))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    continue;
                files.Add((path, info.Name, info.Length, info.LastWriteTimeUtc));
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
        files.Sort((a, b) => a.LastWriteUtc.CompareTo(b.LastWriteUtc));

        var evictedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remainingFiles = files.Count;

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (remainingFiles <= targetFiles && totalBytes <= targetBytes)
                break;

            if (TryDeleteFile(file.FullPath))
            {
                totalBytes -= file.Length;
                remainingFiles--;
                _existingFileNames.TryRemove(file.Name, out _);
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

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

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
