namespace SIV.Updater;

internal static class ReleaseInstaller
{
    internal const int FileSystemRetryMaxAttempts = 15;
    internal static readonly TimeSpan FileSystemRetryDelay = TimeSpan.FromSeconds(2);
    internal const long DiskSpaceSafetyMarginBytes = 128L * 1024 * 1024;
    internal const string PreservedUpdaterRelativePath = "runtime/updater";

    internal static string NormalizeAppDirectory(string appDir)
    {
        var full = Path.GetFullPath(appDir);
        var trimmed = Path.TrimEndingDirectorySeparator(full);
        return string.IsNullOrEmpty(trimmed) ? full : trimmed;
    }

    internal static string NormalizeRelativePath(string path) =>
        path.Replace('\\', '/').TrimStart('/');

    internal static bool IsPreservedRelativePath(string relativePath)
    {
        var normalized = NormalizeRelativePath(relativePath);
        return normalized.Equals(PreservedUpdaterRelativePath, StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(PreservedUpdaterRelativePath + "/", StringComparison.OrdinalIgnoreCase);
    }

    internal static string AppendDirectorySeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;

    internal static string CreateSiblingWorkspacePath(string parentDirectory, string appFolderName, string suffix)
    {
        var safeFolderName = string.IsNullOrWhiteSpace(appFolderName) ? "SIV" : appFolderName;
        return Path.Combine(parentDirectory, $"{safeFolderName}{suffix}-{Guid.NewGuid():N}");
    }

    internal static long GetDirectorySize(string directory)
    {
        if (!Directory.Exists(directory))
            return 0;

        long totalBytes = 0;
        foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
            totalBytes += new FileInfo(file).Length;

        return totalBytes;
    }

    internal static void EnsureDirectoryWriteAccess(string directory)
    {
        Directory.CreateDirectory(directory);

        var probePath = Path.Combine(directory, $".siv-update-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using var stream = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.WriteByte(0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Updater does not have write access to '{directory}'. Install SIV into a user-writable directory or run it with elevated permissions.",
                ex);
        }
        finally
        {
            TryDeleteFile(probePath);
        }
    }

    internal static void EnsureSufficientDiskSpace(string path, long requiredBytes, Action<string>? log = null)
    {
        if (requiredBytes <= 0)
            return;

        string? root;
        try
        {
            root = Path.GetPathRoot(Path.GetFullPath(path));
        }
        catch (Exception ex)
        {
            log?.Invoke($"WARNING: Unable to determine drive root for '{path}' ({ex.Message}); skipping disk space check.");
            return;
        }

        // UNC shares (\\server\share) and non-drive roots are not supported by DriveInfo.
        if (string.IsNullOrWhiteSpace(root)
            || root.StartsWith(@"\\", StringComparison.Ordinal)
            || root.Length < 2
            || !char.IsAsciiLetter(root[0])
            || root[1] != ':')
        {
            log?.Invoke($"Skipping disk space check for non-local path root '{root ?? path}'.");
            return;
        }

        DriveInfo drive;
        long availableFreeSpace;
        try
        {
            drive = new DriveInfo(root);
            availableFreeSpace = drive.AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or DriveNotFoundException or IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"WARNING: Unable to query free disk space on '{root}' ({ex.Message}); continuing.");
            return;
        }

        if (availableFreeSpace < requiredBytes)
        {
            throw new InvalidOperationException(
                $"Not enough free disk space on '{root}'. Required {requiredBytes / 1024 / 1024} MB, available {availableFreeSpace / 1024 / 1024} MB.");
        }
    }

    internal static void PreserveInstalledUpdaterPayload(string appDir, string stageDir, Action<string> log)
    {
        var currentUpdaterDir = Path.Combine(appDir, "runtime", "updater");
        if (!Directory.Exists(currentUpdaterDir))
            return;

        var stagedUpdaterDir = Path.Combine(stageDir, "runtime", "updater");
        TryDeleteDirectory(stagedUpdaterDir);
        Directory.CreateDirectory(stagedUpdaterDir);
        CopyDirectoryContents(currentUpdaterDir, stagedUpdaterDir);
        log("Preserved the installed updater payload. Release updater files were ignored for this update.");
    }

    internal static async Task InstallWithRollbackAsync(
        string appDir,
        string stagedDir,
        ReleaseManifest manifest,
        Action<string> log,
        int maxRetries = FileSystemRetryMaxAttempts,
        TimeSpan? retryDelay = null,
        Action<string, string>? copyFileOverride = null,
        CancellationToken ct = default)
    {
        var normalizedAppDir = NormalizeAppDirectory(appDir);
        var appParentDir = Directory.GetParent(normalizedAppDir)?.FullName
            ?? throw new InvalidOperationException($"Cannot determine parent directory for '{normalizedAppDir}'.");

        Directory.CreateDirectory(normalizedAppDir);

        var backupDir = CreateSiblingWorkspacePath(appParentDir, Path.GetFileName(normalizedAppDir), ".backup");
        Directory.CreateDirectory(backupDir);

        var effectiveDelay = retryDelay ?? FileSystemRetryDelay;
        var copyFile = copyFileOverride ?? (static (src, dst) =>
        {
            ClearReadOnlyAttribute(dst);
            File.Copy(src, dst, overwrite: true);
        });

        var backedUpFiles = new List<string>();
        var appliedFiles = new List<string>();
        var createdDirectories = new List<string>();

        try
        {
            var existingFiles = Directory
                .GetFiles(normalizedAppDir, "*", SearchOption.AllDirectories)
                .Select(path => NormalizeRelativePath(Path.GetRelativePath(normalizedAppDir, path)))
                .Where(path => !IsPreservedRelativePath(path))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var stagedFiles = Directory
                .GetFiles(stagedDir, "*", SearchOption.AllDirectories)
                .Select(path => NormalizeRelativePath(Path.GetRelativePath(stagedDir, path)))
                .Where(path => !IsPreservedRelativePath(path))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var stagedDirectories = Directory
                .GetDirectories(stagedDir, "*", SearchOption.AllDirectories)
                .Select(path => NormalizeRelativePath(Path.GetRelativePath(stagedDir, path)))
                .Where(path => !IsPreservedRelativePath(path))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Phase 1: Move existing non-preserved files into sibling backup directory (same-volume rename).
            foreach (var relativeFile in existingFiles)
            {
                var sourceFile = Path.Combine(normalizedAppDir, relativeFile);
                var backupFile = Path.Combine(backupDir, relativeFile);
                var backupParent = Path.GetDirectoryName(backupFile);
                if (!string.IsNullOrEmpty(backupParent))
                    Directory.CreateDirectory(backupParent);

                await RetryFileSystemOperationAsync(
                    $"backup '{relativeFile}'",
                    () =>
                    {
                        ClearReadOnlyAttribute(sourceFile);
                        File.Move(sourceFile, backupFile, overwrite: true);
                    },
                    log,
                    maxRetries,
                    effectiveDelay,
                    ct);

                backedUpFiles.Add(relativeFile);
            }

            // Phase 2: Create staged directories (recording newly created ones for rollback cleanup).
            foreach (var relativeDirectory in stagedDirectories.OrderBy(path => path.Length).ThenBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                var destinationDirectory = Path.Combine(normalizedAppDir, relativeDirectory);
                if (!Directory.Exists(destinationDirectory))
                {
                    Directory.CreateDirectory(destinationDirectory);
                    createdDirectories.Add(relativeDirectory);
                }
            }

            // Phase 3: Apply staged files into appDir.
            foreach (var relativeFile in stagedFiles)
            {
                var sourceFile = Path.Combine(stagedDir, relativeFile);
                var destinationFile = Path.Combine(normalizedAppDir, relativeFile);
                var destinationParent = Path.GetDirectoryName(destinationFile);
                if (!string.IsNullOrEmpty(destinationParent) && !Directory.Exists(destinationParent))
                    Directory.CreateDirectory(destinationParent);

                appliedFiles.Add(relativeFile);

                await RetryFileSystemOperationAsync(
                    $"copy '{relativeFile}'",
                    () => copyFile(sourceFile, destinationFile),
                    log,
                    maxRetries,
                    effectiveDelay,
                    ct);
            }

            // Phase 4: Remove now-empty stale directories.
            var installedDirectories = Directory
                .GetDirectories(normalizedAppDir, "*", SearchOption.AllDirectories)
                .Select(path => NormalizeRelativePath(Path.GetRelativePath(normalizedAppDir, path)))
                .Where(path => !IsPreservedRelativePath(path))
                .OrderByDescending(path => path.Length)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (var relativeDirectory in installedDirectories)
            {
                var fullPath = Path.Combine(normalizedAppDir, relativeDirectory);
                if (Directory.Exists(fullPath)
                    && !Directory.EnumerateFileSystemEntries(fullPath).Any()
                    && !stagedDirectories.Contains(relativeDirectory))
                {
                    await RetryFileSystemOperationAsync(
                        $"delete stale directory '{relativeDirectory}'",
                        () => Directory.Delete(fullPath, recursive: false),
                        log,
                        maxRetries,
                        effectiveDelay,
                        ct);
                }
            }

            // Phase 5: Validate all installed non-preserved files against manifest before discarding backup.
            await ReleaseManifestValidator.ValidateInstalledAsync(
                normalizedAppDir,
                manifest,
                IsPreservedRelativePath,
                log,
                ct);

            TryDeleteDirectory(backupDir);
        }
        catch (Exception ex)
        {
            log($"ERROR: Update installation failed ({ex.Message}). Rolling back to previous installation...");
            var rollbackSucceeded = await RollbackAsync(
                normalizedAppDir,
                backupDir,
                appliedFiles,
                backedUpFiles,
                createdDirectories,
                log,
                maxRetries,
                effectiveDelay);

            if (rollbackSucceeded)
            {
                TryDeleteDirectory(backupDir);
                log("Rollback completed successfully; previous installation restored.");
            }
            else
            {
                log($"WARNING: Rollback was incomplete. Original files remain preserved in '{backupDir}'.");
            }

            throw;
        }
    }

    internal static (string? ExecutablePath, string WorkingDirectory) ResolveLaunchTarget(string appDir)
    {
        var launcherExe = Path.Combine(appDir, "SIV.exe");
        if (File.Exists(launcherExe))
            return (launcherExe, appDir);

        var runtimeExe = Path.Combine(appDir, "runtime", "SIV.App.exe");
        if (File.Exists(runtimeExe))
            return (runtimeExe, Path.GetDirectoryName(runtimeExe)!);

        var rootAppExe = Path.Combine(appDir, "SIV.App.exe");
        if (File.Exists(rootAppExe))
            return (rootAppExe, appDir);

        return (null, appDir);
    }

    internal static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        try
        {
            ClearReadOnlyAttribute(path);
            File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    internal static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return;

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static async Task<bool> RollbackAsync(
        string appDir,
        string backupDir,
        List<string> appliedFiles,
        List<string> backedUpFiles,
        List<string> createdDirectories,
        Action<string> log,
        int maxRetries,
        TimeSpan retryDelay)
    {
        var allSucceeded = true;

        foreach (var relativeFile in appliedFiles)
        {
            var installedPath = Path.Combine(appDir, relativeFile);
            if (!File.Exists(installedPath))
                continue;

            try
            {
                await RetryFileSystemOperationAsync(
                    $"rollback delete '{relativeFile}'",
                    () =>
                    {
                        ClearReadOnlyAttribute(installedPath);
                        File.Delete(installedPath);
                    },
                    log,
                    maxRetries,
                    retryDelay,
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                allSucceeded = false;
                log($"WARNING: Rollback failed to remove '{relativeFile}': {ex.Message}");
            }
        }

        foreach (var relativeFile in backedUpFiles)
        {
            var backupPath = Path.Combine(backupDir, relativeFile);
            var originalPath = Path.Combine(appDir, relativeFile);
            if (!File.Exists(backupPath))
                continue;

            try
            {
                var parent = Path.GetDirectoryName(originalPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                await RetryFileSystemOperationAsync(
                    $"rollback restore '{relativeFile}'",
                    () =>
                    {
                        ClearReadOnlyAttribute(originalPath);
                        File.Move(backupPath, originalPath, overwrite: true);
                    },
                    log,
                    maxRetries,
                    retryDelay,
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                allSucceeded = false;
                log($"WARNING: Rollback failed to restore '{relativeFile}': {ex.Message}");
            }
        }

        foreach (var relativeDirectory in createdDirectories.OrderByDescending(path => path.Length))
        {
            var fullPath = Path.Combine(appDir, relativeDirectory);
            try
            {
                if (Directory.Exists(fullPath) && !Directory.EnumerateFileSystemEntries(fullPath).Any())
                    Directory.Delete(fullPath, recursive: false);
            }
            catch
            {
                // Best-effort empty directory cleanup.
            }
        }

        return allSucceeded;
    }

    private static async Task RetryFileSystemOperationAsync(
        string operationName,
        Action operation,
        Action<string> log,
        int maxAttempts,
        TimeSpan retryDelay,
        CancellationToken ct)
    {
        Exception? lastError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                operation();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError = ex;
                if (attempt == maxAttempts)
                    break;

                log($"{operationName} failed on attempt {attempt}/{maxAttempts}: {ex.Message}");
                if (retryDelay > TimeSpan.Zero)
                    await Task.Delay(retryDelay, ct);
            }
        }

        throw new InvalidOperationException($"Failed to {operationName}.", lastError);
    }

    private static void CopyDirectoryContents(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);

        foreach (var dir in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDir, dir);
            Directory.CreateDirectory(Path.Combine(destinationDir, relative));
        }

        foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDir, file);
            var destinationFile = Path.Combine(destinationDir, relative);
            var parent = Path.GetDirectoryName(destinationFile);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            File.Copy(file, destinationFile, overwrite: true);
        }
    }

    private static void ClearReadOnlyAttribute(string path)
    {
        try
        {
            if (!File.Exists(path))
                return;

            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch
        {
            // Best effort.
        }
    }
}
