using System.Diagnostics;
using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace SIV.Updater;

internal static class Program
{
    static async Task<int> Main(string[] args)
    {
        var updaterBaseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SIV", "updater");
        var logDir = Path.Combine(updaterBaseDir, "logs");
        var workDir = Path.Combine(updaterBaseDir, "work");

        using var logger = UpdaterLogger.Create(logDir);

        string? tempZip = null;
        string? stageDir = null;

        try
        {
            Directory.CreateDirectory(workDir);
            Directory.SetCurrentDirectory(workDir);
            UpdaterRelocator.CleanupStaleWorkEntries(workDir);

            if (!UpdaterOptions.TryParse(args, out var options, out var parseError) || options is null)
            {
                logger.Log($"ERROR: {parseError}");
                return 1;
            }

            if (!options.Relocated)
            {
                UpdaterRelocator.RelocateAndStart(options, workDir, logger);
                return 0;
            }

            var appDir = ReleaseInstaller.NormalizeAppDirectory(options.AppDir);
            var appParentDir = Directory.GetParent(appDir)?.FullName
                ?? throw new InvalidOperationException($"Cannot determine parent directory for '{appDir}'.");

            ReleaseInstaller.EnsureDirectoryWriteAccess(appParentDir);
            ProcessGuard.LogProtectedInstallLocation(appDir, logger.Log);

            if (Directory.Exists(appDir)
                && Directory.EnumerateFileSystemEntries(appDir).Any()
                && !ProcessGuard.HasSivInstallMarker(appDir))
            {
                throw new InvalidOperationException(
                    $"Refusing to update '{appDir}': directory does not contain an existing SIV installation marker.");
            }

            if (options.WaitForPid is { } originalUpdaterPid)
            {
                logger.Log($"Waiting for original updater process (PID {originalUpdaterPid}) to exit...");
                ProcessGuard.WaitForProcessExit(
                    originalUpdaterPid,
                    TimeSpan.FromSeconds(30),
                    "original updater process",
                    expectedDir: appDir,
                    expectedExeName: "SIV.Updater.exe",
                    logger.Log);
                await Task.Delay(1000);
            }

            if (options.AppPid is { } pid)
            {
                logger.Log($"Waiting for main app (PID {pid}) to exit...");
                ProcessGuard.WaitForProcessExit(
                    pid,
                    TimeSpan.FromSeconds(30),
                    "main app",
                    expectedDir: appDir,
                    expectedExeName: null,
                    logger.Log);

                logger.Log("Waiting for file handles to be released...");
                await Task.Delay(3000);
            }

            ProcessGuard.EnsureInstalledAppProcessesStopped(appDir, logger.Log);

            logger.Log($"Downloading update from: {options.DownloadUrl}");
            tempZip = Path.Combine(workDir, $"update-{Guid.NewGuid():N}.zip");
            await UpdateDownloader.DownloadFileWithRetriesAsync(options.DownloadUrl, tempZip, workDir, logger.Log);

            logger.Log("Verifying release archive SHA-256 hash...");
            var actualHash = await UpdateDownloader.ComputeSha256Async(tempZip);
            if (!string.Equals(actualHash, options.ExpectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Release archive hash mismatch. Expected '{options.ExpectedHash}', got '{actualHash}'.");
            }

            logger.Log("Release archive hash verified.");

            stageDir = ReleaseInstaller.CreateSiblingWorkspacePath(appParentDir, Path.GetFileName(appDir), ".stage");
            Directory.CreateDirectory(stageDir);
            logger.Log($"Extracting update to staging directory: {stageDir}");

            ArchiveExtractor.ExtractZipSafely(tempZip, stageDir);
            ArchiveExtractor.RemoveZoneIdentifiers(stageDir);

            ReleaseManifestValidator.EnsureRequiredReleaseFiles(stageDir);

            var releaseManifest = await ReleaseManifestValidator.LoadAsync(stageDir)
                ?? throw new InvalidOperationException(
                    $"Required release manifest '{ReleaseManifestValidator.ManifestFileName}' is missing or invalid.");
            await ReleaseManifestValidator.ValidateStagedAsync(stageDir, releaseManifest, logger.Log);

            ReleaseInstaller.PreserveInstalledUpdaterPayload(appDir, stageDir, logger.Log);

            var stageSize = ReleaseInstaller.GetDirectorySize(stageDir);
            logger.Log($"Prepared staged release ({stageSize / 1024 / 1024} MB).");
            ReleaseInstaller.EnsureSufficientDiskSpace(
                appParentDir,
                stageSize + ReleaseInstaller.DiskSpaceSafetyMarginBytes,
                logger.Log);

            logger.Log($"Installing update to: {appDir}");
            await ReleaseInstaller.InstallWithRollbackAsync(appDir, stageDir, releaseManifest, logger.Log);

            var (launcherExe, workingDirectory) = ReleaseInstaller.ResolveLaunchTarget(appDir);
            if (launcherExe is not null)
            {
                logger.Log($"Launching updated app: {launcherExe}");
                using var launched = Process.Start(new ProcessStartInfo
                {
                    FileName = launcherExe,
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = false
                });
            }
            else
            {
                logger.Log("WARNING: No executable found to launch after update!");
            }

            logger.Log("Update completed successfully.");
            return 0;
        }
        catch (Exception ex)
        {
            logger.Log($"FATAL: {ex}");
            return 1;
        }
        finally
        {
            ReleaseInstaller.TryDeleteFile(tempZip);
            ReleaseInstaller.TryDeleteDirectory(stageDir);
        }
    }
}
