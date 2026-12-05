using System.IO.Compression;
using System.Text;

namespace SIV.Infrastructure.Storage;

/// <summary>
/// Shared crash-safe atomic file persistence (write unique sibling temp file, then atomic replace via <see cref="File.Move(string, string, bool)"/>).
/// </summary>
public static class AtomicFileWriter
{
    public static async Task WriteAllTextAsync(
        string targetPath,
        string content,
        Encoding? encoding = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        EnsureParentDirectory(targetPath);
        string? tempPath = CreateTempPath(targetPath);
        try
        {
            if (encoding is null)
                await File.WriteAllTextAsync(tempPath, content, ct).ConfigureAwait(false);
            else
                await File.WriteAllTextAsync(tempPath, content, encoding, ct).ConfigureAwait(false);

            File.Move(tempPath, targetPath, overwrite: true);
            tempPath = null;
        }
        finally
        {
            if (tempPath is not null)
                TryDeleteFile(tempPath);
        }
    }

    public static void WriteAllText(string targetPath, string content, Encoding? encoding = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        EnsureParentDirectory(targetPath);
        string? tempPath = CreateTempPath(targetPath);
        try
        {
            if (encoding is null)
                File.WriteAllText(tempPath, content);
            else
                File.WriteAllText(tempPath, content, encoding);

            File.Move(tempPath, targetPath, overwrite: true);
            tempPath = null;
        }
        finally
        {
            if (tempPath is not null)
                TryDeleteFile(tempPath);
        }
    }

    public static async Task WriteAllBytesAsync(
        string targetPath,
        ReadOnlyMemory<byte> bytes,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        EnsureParentDirectory(targetPath);
        string? tempPath = CreateTempPath(targetPath);
        try
        {
            await File.WriteAllBytesAsync(tempPath, bytes, ct).ConfigureAwait(false);
            File.Move(tempPath, targetPath, overwrite: true);
            tempPath = null;
        }
        finally
        {
            if (tempPath is not null)
                TryDeleteFile(tempPath);
        }
    }

    public static void WriteAllBytes(string targetPath, byte[] bytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        EnsureParentDirectory(targetPath);
        string? tempPath = CreateTempPath(targetPath);
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, targetPath, overwrite: true);
            tempPath = null;
        }
        finally
        {
            if (tempPath is not null)
                TryDeleteFile(tempPath);
        }
    }

    public static async Task WriteGzipBytesAsync(
        string targetPath,
        ReadOnlyMemory<byte> uncompressedBytes,
        CompressionLevel compressionLevel = CompressionLevel.Fastest,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        EnsureParentDirectory(targetPath);
        string? tempPath = CreateTempPath(targetPath);
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 16384, useAsync: true))
            await using (var gz = new GZipStream(fs, compressionLevel, leaveOpen: false))
            {
                await gz.WriteAsync(uncompressedBytes, ct).ConfigureAwait(false);
            }

            File.Move(tempPath, targetPath, overwrite: true);
            tempPath = null;
        }
        finally
        {
            if (tempPath is not null)
                TryDeleteFile(tempPath);
        }
    }

    public static bool TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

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

    public static int CleanupStaleTempFiles(string directoryPath, TimeSpan? minAge = null)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return 0;

        var removed = 0;
        var cutoffUtc = minAge.HasValue ? DateTime.UtcNow - minAge.Value : DateTime.MaxValue;

        try
        {
            foreach (var path in Directory.EnumerateFiles(directoryPath, "*.tmp"))
            {
                try
                {
                    if (minAge.HasValue && File.GetLastWriteTimeUtc(path) > cutoffUtc)
                        continue;

                    if (TryDeleteFile(path))
                        removed++;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return removed;
    }

    private static void EnsureParentDirectory(string targetPath)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }

    private static string CreateTempPath(string targetPath)
        => $"{targetPath}.{Guid.NewGuid():N}.tmp";
}
