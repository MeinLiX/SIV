using System.Diagnostics;

namespace SIV.Updater;

internal static class ProcessGuard
{
    internal static bool HasSivInstallMarker(string appDir)
    {
        return File.Exists(Path.Combine(appDir, "SIV.exe"))
            || File.Exists(Path.Combine(appDir, "runtime", "SIV.App.exe"))
            || File.Exists(Path.Combine(appDir, "SIV.App.exe"))
            || File.Exists(Path.Combine(appDir, ReleaseManifestValidator.ManifestFileName));
    }

    internal static bool IsProtectedInstallLocation(string appDir)
    {
        var protectedRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        }
        .Where(path => !string.IsNullOrWhiteSpace(path))
        .Select(path => ReleaseInstaller.AppendDirectorySeparator(Path.GetFullPath(path)))
        .ToArray();

        var normalizedAppDir = ReleaseInstaller.AppendDirectorySeparator(Path.GetFullPath(appDir));
        return protectedRoots.Any(root => normalizedAppDir.StartsWith(root, StringComparison.OrdinalIgnoreCase));
    }

    internal static void LogProtectedInstallLocation(string appDir, Action<string> log)
    {
        if (IsProtectedInstallLocation(appDir))
            log("WARNING: SIV is installed under Program Files. Updates may fail without elevated permissions.");
    }

    internal static bool IsExpectedProcessPath(string? processPath, string expectedDir, string? expectedExeName)
    {
        if (string.IsNullOrWhiteSpace(processPath))
            return false;

        var fullProcessPath = Path.GetFullPath(processPath);
        var normalizedDir = ReleaseInstaller.AppendDirectorySeparator(Path.GetFullPath(expectedDir));
        if (!fullProcessPath.StartsWith(normalizedDir, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrEmpty(expectedExeName))
        {
            return string.Equals(
                Path.GetFileName(fullProcessPath),
                expectedExeName,
                StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    internal static void WaitForProcessExit(
        int pid,
        TimeSpan timeout,
        string description,
        string expectedDir,
        string? expectedExeName,
        Action<string> log)
    {
        if (pid <= 0 || pid == Environment.ProcessId)
            return;

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited)
            {
                log($"{description} already exited.");
                return;
            }

            // Verify image path BEFORE waiting so a recycled PID cannot stall the updater for 30s.
            var initialPath = TryGetProcessPath(proc);
            if (!IsExpectedProcessPath(initialPath, expectedDir, expectedExeName))
            {
                log($"Skipping wait for PID {pid} ({description}): executable path could not be verified under '{expectedDir}'.");
                return;
            }

            if (proc.WaitForExit(timeout))
                return;

            // Re-verify before terminating to defend against PID reuse race.
            var currentPath = TryGetProcessPath(proc);
            if (!IsExpectedProcessPath(currentPath, expectedDir, expectedExeName))
            {
                log($"WARNING: Refusing to kill PID {pid} ({description}) because its executable path could not be verified under '{expectedDir}'.");
                return;
            }

            log($"WARNING: {description} did not exit within {timeout.TotalSeconds:F0} seconds. Attempting to kill verified process...");
            try
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(5000);
            }
            catch
            {
                // Best effort.
            }
        }
        catch (ArgumentException)
        {
            log($"{description} already exited.");
        }
        catch (InvalidOperationException)
        {
            log($"{description} already exited.");
        }
    }

    internal static void EnsureInstalledAppProcessesStopped(string appDir, Action<string> log)
    {
        var trackedExecutables = new[]
        {
            Path.GetFullPath(Path.Combine(appDir, "SIV.exe")),
            Path.GetFullPath(Path.Combine(appDir, "runtime", "SIV.App.exe")),
            Path.GetFullPath(Path.Combine(appDir, "SIV.App.exe")),
        };

        var seenPids = new HashSet<int>();

        foreach (var executablePath in trackedExecutables)
        {
            var processName = Path.GetFileNameWithoutExtension(executablePath);
            if (string.IsNullOrWhiteSpace(processName))
                continue;

            foreach (var process in Process.GetProcessesByName(processName))
            {
                using (process)
                {
                    if (!seenPids.Add(process.Id) || process.Id == Environment.ProcessId)
                        continue;

                    var processPath = TryGetProcessPath(process);
                    if (string.IsNullOrWhiteSpace(processPath))
                        continue;

                    if (!string.Equals(
                            Path.GetFullPath(processPath),
                            executablePath,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    log($"Detected running installed process '{Path.GetFileName(processPath)}' (PID {process.Id}). Attempting to stop it...");

                    try
                    {
                        if (!process.WaitForExit(1000))
                        {
                            process.Kill(entireProcessTree: true);
                            process.WaitForExit(5000);
                        }
                    }
                    catch (Exception ex)
                    {
                        log($"WARNING: Failed to stop process PID {process.Id}: {ex.Message}");
                    }
                }
            }
        }

        log("Verified that no installed SIV app processes are still running.");
    }

    private static string? TryGetProcessPath(Process process)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }
}
