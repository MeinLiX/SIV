using Microsoft.Extensions.Logging;
using SIV.Application.DTOs;
using SIV.Infrastructure.Storage;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SIV.Infrastructure.Caching;

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(HttpCacheMetadata))]
internal sealed partial class HttpCacheMetadataJsonContext : JsonSerializerContext;

internal sealed class HttpCacheMetadata
{
    public string? ETag { get; set; }
    public DateTime? LastModifiedUtc { get; set; }
    public DateTime FetchedAtUtc { get; set; }
}

public enum ConditionalFetchOutcome
{
    Failed,
    NotModified,
    Downloaded
}

public readonly record struct CachedFileReadResult<T>(
    bool Found,
    bool IsFresh,
    DateTime TimestampUtc,
    T? Value) where T : class;

public readonly record struct ConditionalFetchResult<T>(
    ConditionalFetchOutcome Outcome,
    T? Value,
    DateTime TimestampUtc) where T : class;

/// <summary>
/// Shared conditional HTTP file cache supporting <c>ETag</c>/<c>If-None-Match</c>,
/// <c>If-Modified-Since</c>, <c>.meta.json</c> sidecars, transparent <c>.gz</c> disk compression
/// with legacy uncompressed fallback, per-file single-flight coalescing, atomic writes, and bounded reads.
/// </summary>
public sealed class ConditionalHttpFileCache : IDisposable
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public static string GetCompressedPath(string cacheDir, string baseFileName)
        => Path.Combine(cacheDir, baseFileName + ".gz");

    public static string GetLegacyPlainPath(string cacheDir, string baseFileName)
        => Path.Combine(cacheDir, baseFileName);

    public static string GetMetadataPath(string cacheDir, string baseFileName)
        => Path.Combine(cacheDir, baseFileName + ".meta.json");

    public static async Task<CachedFileReadResult<T>> TryReadCachedAsync<T>(
        string cacheDir,
        string baseFileName,
        Func<Stream, CancellationToken, Task<T?>> parser,
        TimeSpan ttl,
        Func<DateTime>? utcNow = null,
        ILogger? logger = null,
        CancellationToken ct = default) where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseFileName);
        ArgumentNullException.ThrowIfNull(parser);

        var (activePath, isGzip) = ResolveExistingDataPath(cacheDir, baseFileName);
        if (activePath is null)
            return default;

        var now = utcNow?.Invoke() ?? DateTime.UtcNow;
        var timestampUtc = ResolveTimestampUtc(cacheDir, baseFileName, activePath);
        var isFresh = ttl == TimeSpan.MaxValue || (now - timestampUtc) < ttl;

        try
        {
            var value = await ReadAndParseFileAsync(activePath, isGzip, parser, ct).ConfigureAwait(false);
            if (value is null)
                return default;

            return new CachedFileReadResult<T>(Found: true, IsFresh: isFresh, TimestampUtc: timestampUtc, Value: value);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Failed to read cached file {Path}", activePath);
            return default;
        }
    }

    public async Task<ConditionalFetchResult<T>> FetchAndCacheAsync<T>(
        HttpClient http,
        string url,
        string cacheDir,
        string baseFileName,
        long maxBytes,
        Func<Stream, CancellationToken, Task<T?>> parser,
        bool hasExistingInMemoryValue = false,
        Func<T?>? getInMemoryValue = null,
        Action<HttpRequestMessage>? configureRequest = null,
        Func<DateTime>? utcNow = null,
        ILogger? logger = null,
        CancellationToken ct = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseFileName);
        ArgumentNullException.ThrowIfNull(parser);

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var gate = GetLockForKey(cacheDir, baseFileName);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = utcNow?.Invoke() ?? DateTime.UtcNow;
            var (existingPath, existingIsGzip) = ResolveExistingDataPath(cacheDir, baseFileName);
            var existingMeta = existingPath is not null ? TryReadMetadata(GetMetadataPath(cacheDir, baseFileName)) : null;

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            configureRequest?.Invoke(request);

            if (existingPath is not null)
            {
                if (!string.IsNullOrWhiteSpace(existingMeta?.ETag))
                    request.Headers.TryAddWithoutValidation("If-None-Match", existingMeta.ETag);

                var imsUtc = existingMeta?.LastModifiedUtc is { } lm && lm > DateTime.MinValue
                    ? lm
                    : existingMeta?.FetchedAtUtc is { } fa && fa > DateTime.MinValue
                        ? fa
                        : File.GetLastWriteTimeUtc(existingPath);
                request.Headers.IfModifiedSince = new DateTimeOffset(DateTime.SpecifyKind(imsUtc, DateTimeKind.Utc), TimeSpan.Zero);
            }

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotModified && existingPath is not null)
            {
                var refreshedMeta = new HttpCacheMetadata
                {
                    ETag = response.Headers.ETag?.ToString() ?? existingMeta?.ETag,
                    LastModifiedUtc = response.Content.Headers.LastModified?.UtcDateTime ?? existingMeta?.LastModifiedUtc,
                    FetchedAtUtc = now
                };
                await TryWriteMetadataAsync(GetMetadataPath(cacheDir, baseFileName), refreshedMeta, logger, ct)
                    .ConfigureAwait(false);
                TryTouchLastWriteTimeUtc(existingPath, now);

                if (hasExistingInMemoryValue && getInMemoryValue is not null)
                {
                    var existingInMem = getInMemoryValue();
                    if (existingInMem is not null)
                        return new ConditionalFetchResult<T>(ConditionalFetchOutcome.NotModified, existingInMem, now);
                }

                var fromDisk = await ReadAndParseFileAsync(existingPath, existingIsGzip, parser, ct)
                    .ConfigureAwait(false);
                if (fromDisk is not null)
                    return new ConditionalFetchResult<T>(ConditionalFetchOutcome.NotModified, fromDisk, now);

                return default;
            }

            if (!response.IsSuccessStatusCode)
            {
                logger?.LogDebug("Conditional cache fetch for {File} returned HTTP {Status}", baseFileName, response.StatusCode);
                return default;
            }

            var bytes = await BoundedHttpReader.ReadBytesAsync(response.Content, maxBytes, ct).ConfigureAwait(false);
            if (bytes.Length == 0)
                return default;

            T? parsed;
            using (var ms = new MemoryStream(bytes, writable: false))
            {
                parsed = await parser(ms, ct).ConfigureAwait(false);
            }

            if (parsed is null)
                return default;

            var gzPath = GetCompressedPath(cacheDir, baseFileName);
            var plainPath = GetLegacyPlainPath(cacheDir, baseFileName);
            var metaPath = GetMetadataPath(cacheDir, baseFileName);

            try
            {
                await AtomicFileWriter.WriteGzipBytesAsync(gzPath, bytes, CompressionLevel.Fastest, ct)
                    .ConfigureAwait(false);

                var newMeta = new HttpCacheMetadata
                {
                    ETag = response.Headers.ETag?.ToString(),
                    LastModifiedUtc = response.Content.Headers.LastModified?.UtcDateTime,
                    FetchedAtUtc = now
                };
                await TryWriteMetadataAsync(metaPath, newMeta, logger, ct).ConfigureAwait(false);

                // Clean up superseded uncompressed legacy cache file to reclaim disk space.
                if (File.Exists(plainPath))
                    AtomicFileWriter.TryDeleteFile(plainPath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogDebug(ex, "Failed to persist compressed cache for {File}", baseFileName);
            }

            return new ConditionalFetchResult<T>(ConditionalFetchOutcome.Downloaded, parsed, now);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Conditional cache fetch failed for {File} ({Url})", baseFileName, url);
            return default;
        }
        finally
        {
            gate.Release();
        }
    }

    public static void DeleteEntry(string cacheDir, string baseFileName)
    {
        if (string.IsNullOrWhiteSpace(cacheDir) || string.IsNullOrWhiteSpace(baseFileName))
            return;

        AtomicFileWriter.TryDeleteFile(GetCompressedPath(cacheDir, baseFileName));
        AtomicFileWriter.TryDeleteFile(GetLegacyPlainPath(cacheDir, baseFileName));
        AtomicFileWriter.TryDeleteFile(GetMetadataPath(cacheDir, baseFileName));
    }

    public static CacheAreaStats GetEntryStats(string cacheDir, string baseFileName)
    {
        if (string.IsNullOrWhiteSpace(cacheDir) || string.IsNullOrWhiteSpace(baseFileName))
            return new CacheAreaStats(0, 0);

        var gzPath = GetCompressedPath(cacheDir, baseFileName);
        var plainPath = GetLegacyPlainPath(cacheDir, baseFileName);
        var metaPath = GetMetadataPath(cacheDir, baseFileName);

        var count = 0;
        long bytes = 0;

        if (TryGetFileLength(gzPath, out var gzLen))
        {
            count++;
            bytes += gzLen;
        }

        if (TryGetFileLength(plainPath, out var plainLen))
        {
            count++;
            bytes += plainLen;
        }

        if (TryGetFileLength(metaPath, out var metaLen))
            bytes += metaLen;

        return new CacheAreaStats(count, bytes);
    }

    public static (string? Path, bool IsGzip) ResolveExistingDataPath(string cacheDir, string baseFileName)
    {
        var gzPath = GetCompressedPath(cacheDir, baseFileName);
        if (File.Exists(gzPath))
            return (gzPath, true);

        var plainPath = GetLegacyPlainPath(cacheDir, baseFileName);
        if (File.Exists(plainPath))
            return (plainPath, false);

        return (null, false);
    }

    private static DateTime ResolveTimestampUtc(string cacheDir, string baseFileName, string activePath)
    {
        var meta = TryReadMetadata(GetMetadataPath(cacheDir, baseFileName));
        if (meta is not null && meta.FetchedAtUtc > DateTime.MinValue)
            return DateTime.SpecifyKind(meta.FetchedAtUtc, DateTimeKind.Utc);

        return File.GetLastWriteTimeUtc(activePath);
    }

    private static async Task<T?> ReadAndParseFileAsync<T>(
        string filePath,
        bool isGzip,
        Func<Stream, CancellationToken, Task<T?>> parser,
        CancellationToken ct) where T : class
    {
        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 16_384,
            useAsync: true);

        if (isGzip)
        {
            await using var gz = new GZipStream(fs, CompressionMode.Decompress, leaveOpen: false);
            return await parser(gz, ct).ConfigureAwait(false);
        }

        return await parser(fs, ct).ConfigureAwait(false);
    }

    private static HttpCacheMetadata? TryReadMetadata(string metaPath)
    {
        try
        {
            if (!File.Exists(metaPath))
                return null;

            var json = File.ReadAllText(metaPath);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            return JsonSerializer.Deserialize(json, HttpCacheMetadataJsonContext.Default.HttpCacheMetadata);
        }
        catch
        {
            return null;
        }
    }

    private static async Task TryWriteMetadataAsync(
        string metaPath,
        HttpCacheMetadata metadata,
        ILogger? logger,
        CancellationToken ct)
    {
        try
        {
            var json = JsonSerializer.Serialize(metadata, HttpCacheMetadataJsonContext.Default.HttpCacheMetadata);
            await AtomicFileWriter.WriteAllTextAsync(metaPath, json, ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogDebug(ex, "Failed to write HTTP cache metadata sidecar {Path}", metaPath);
        }
    }

    private static void TryTouchLastWriteTimeUtc(string path, DateTime utcNow)
    {
        try
        {
            if (File.Exists(path))
                File.SetLastWriteTimeUtc(path, utcNow);
        }
        catch
        {
        }
    }

    private static bool TryGetFileLength(string path, out long length)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists)
            {
                length = info.Length;
                return true;
            }
        }
        catch
        {
        }

        length = 0;
        return false;
    }

    private SemaphoreSlim GetLockForKey(string cacheDir, string baseFileName)
    {
        var key = Path.GetFullPath(Path.Combine(cacheDir, baseFileName));
        return _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        foreach (var gate in _locks.Values)
            gate.Dispose();
        _locks.Clear();
    }
}
