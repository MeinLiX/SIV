using System.IO.Compression;

namespace SIV.Updater;

internal static class ArchiveExtractor
{
    internal const long MaxExtractedBytes = 1024L * 1024 * 1024; // 1 GB
    internal const int MaxZipEntries = 5_000;

    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    internal static void ExtractZipSafely(
        string zipPath,
        string destinationRoot,
        int maxEntries = MaxZipEntries,
        long maxExtractedBytes = MaxExtractedBytes)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationRoot));
        if (Directory.Exists(fullRoot) && IsReparsePoint(fullRoot))
        {
            throw new InvalidOperationException(
                $"Refusing to extract update archive into reparse point directory '{fullRoot}'.");
        }

        Directory.CreateDirectory(fullRoot);
        var rootWithSeparator = ReleaseInstaller.AppendDirectorySeparator(fullRoot);

        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > maxEntries)
        {
            throw new InvalidOperationException(
                $"Update archive contains too many entries ({archive.Entries.Count} > {maxEntries}).");
        }

        long totalExtractedBytes = 0;
        var buffer = new byte[81920];
        var seenFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.FullName))
                continue;

            ValidateZipEntrySafety(entry);

            var normalizedEntryPath = entry.FullName.Replace('\\', '/');
            var destinationPath = Path.GetFullPath(Path.Combine(fullRoot, normalizedEntryPath));
            if (!destinationPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"The update archive contains a path traversal entry: '{entry.FullName}'.");
            }

            // Directory entry
            if (normalizedEntryPath.EndsWith('/'))
            {
                EnsureDirectorySafe(fullRoot, destinationPath);
                continue;
            }

            var relativeDest = Path.GetRelativePath(fullRoot, destinationPath);
            if (!seenFilePaths.Add(relativeDest))
            {
                throw new InvalidOperationException(
                    $"Update archive contains a duplicate or case-colliding file entry: '{entry.FullName}'.");
            }

            if (entry.Length < 0 || totalExtractedBytes + entry.Length > maxExtractedBytes)
            {
                throw new InvalidOperationException(
                    $"Update archive exceeds maximum allowed uncompressed size ({maxExtractedBytes} bytes).");
            }

            var parentDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(parentDir))
                EnsureDirectorySafe(fullRoot, parentDir);

            using var entryStream = entry.Open();
            using var outStream = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);

            int read;
            while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                totalExtractedBytes += read;
                if (totalExtractedBytes > maxExtractedBytes)
                {
                    throw new InvalidOperationException(
                        $"Update archive extraction exceeded maximum allowed uncompressed size ({maxExtractedBytes} bytes).");
                }

                outStream.Write(buffer, 0, read);
            }
        }
    }

    internal static void RemoveZoneIdentifiers(string directory)
    {
        if (!Directory.Exists(directory))
            return;

        foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
        {
            var zoneFile = file + ":Zone.Identifier";
            try
            {
                if (File.Exists(zoneFile))
                    File.Delete(zoneFile);
            }
            catch
            {
                // Best-effort Mark-of-the-Web cleanup.
            }
        }
    }

    private static void ValidateZipEntrySafety(ZipArchiveEntry entry)
    {
        var raw = entry.FullName;

        // Block symlinks (Unix S_IFLNK = 0xA000) and all non-file/non-directory Unix special nodes (FIFO/device/socket).
        var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
        if (unixMode == 0xA000)
            throw new InvalidOperationException($"Update archive contains a symbolic link entry: '{raw}'.");

        if (unixMode != 0 && unixMode != 0x8000 && unixMode != 0x4000)
            throw new InvalidOperationException($"Update archive contains an unsupported special file entry: '{raw}'.");

        // Block NTFS Alternate Data Streams, drive letters, and null characters.
        if (raw.Contains(':') || raw.Contains('\0'))
            throw new InvalidOperationException($"Update archive contains an invalid character in entry path: '{raw}'.");

        var normalized = raw.Replace('\\', '/');
        if (normalized.StartsWith('/'))
            throw new InvalidOperationException($"Update archive contains a rooted entry path: '{raw}'.");

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (segment is "." or "..")
                throw new InvalidOperationException($"Update archive contains a traversal segment: '{raw}'.");

            // Windows silently strips trailing dots and spaces, which can cause path collisions or bypasses.
            if (segment.EndsWith('.') || segment.EndsWith(' '))
                throw new InvalidOperationException($"Update archive contains a trailing dot or space in path segment: '{raw}'.");

            var baseName = segment.Split('.')[0].TrimEnd();
            if (ReservedWindowsDeviceNames.Contains(baseName))
                throw new InvalidOperationException($"Update archive contains a reserved Windows device name: '{raw}'.");
        }
    }

    private static void EnsureDirectorySafe(string fullRoot, string targetDirectory)
    {
        var fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        if (string.Equals(fullTarget, fullRoot, StringComparison.OrdinalIgnoreCase))
            return;

        var relative = Path.GetRelativePath(fullRoot, fullTarget);
        var current = fullRoot;

        foreach (var segment in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (Directory.Exists(current))
            {
                if (IsReparsePoint(current))
                {
                    throw new InvalidOperationException(
                        $"Refusing to extract update archive through reparse point directory '{current}'.");
                }
            }
            else
            {
                Directory.CreateDirectory(current);
            }
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }
}
