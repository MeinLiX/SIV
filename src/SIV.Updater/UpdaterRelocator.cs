using System.Diagnostics;

namespace SIV.Updater;

internal static class UpdaterRelocator
{
    private static readonly TimeSpan DefaultStaleWorkAge = TimeSpan.FromHours(1);

    internal static string RelocateAndStart(
        UpdaterOptions options,
        string workDir,
        UpdaterLogger logger,
        string? currentExePath = null,
        Func<ProcessStartInfo, Process?>? startProcess = null,
        int? currentPid = null)
    {
        logger.Log("Relocating updater to user work directory...");

        var exePath = currentExePath ?? Environment.ProcessPath
            ?? throw new InvalidOperationException("Cannot determine current executable path.");

        var relocDir = Path.Combine(workDir, $"reloc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(relocDir);

        var tempExe = Path.Combine(relocDir, Path.GetFileName(exePath));
        File.Copy(exePath, tempExe, overwrite: true);

        var relocateStartInfo = new ProcessStartInfo
        {
            FileName = tempExe,
            WorkingDirectory = relocDir,
            UseShellExecute = false
        };

        foreach (var arg in UpdaterOptions.BuildRelocatedArguments(options, currentPid ?? Environment.ProcessId))
            relocateStartInfo.ArgumentList.Add(arg);

        // Dispose log writer BEFORE spawning child so no file handle is held across relocation.
        logger.Dispose();

        var launcher = startProcess ?? Process.Start;
        using var child = launcher(relocateStartInfo);
        if (child is null)
            throw new InvalidOperationException($"Failed to launch relocated updater '{tempExe}'.");

        return tempExe;
    }

    internal static void CleanupStaleWorkEntries(
        string workDir,
        TimeSpan? maxAge = null,
        string? currentExeDir = null,
        DateTime? utcNow = null)
    {
        try
        {
            if (!Directory.Exists(workDir))
                return;

            var exeDir = currentExeDir ?? Path.GetDirectoryName(Environment.ProcessPath);
            var normalizedExeDir = string.IsNullOrEmpty(exeDir) ? null : Path.GetFullPath(exeDir);
            var cutoff = (utcNow ?? DateTime.UtcNow) - (maxAge ?? DefaultStaleWorkAge);

            foreach (var dir in Directory.GetDirectories(workDir, "reloc-*"))
            {
                if (normalizedExeDir is not null
                    && string.Equals(Path.GetFullPath(dir), normalizedExeDir, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                    ReleaseInstaller.TryDeleteDirectory(dir);
            }

            foreach (var file in Directory.GetFiles(workDir, "update-*.zip"))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                    ReleaseInstaller.TryDeleteFile(file);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
