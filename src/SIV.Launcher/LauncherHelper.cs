using System.Diagnostics;

namespace SIV.Launcher;

internal static class LauncherHelper
{
    internal static (string RuntimeDir, string AppExePath) ResolvePaths(string baseDirectory)
    {
        var runtimeDir = Path.GetFullPath(Path.Combine(baseDirectory, "runtime"));
        var appExePath = Path.GetFullPath(Path.Combine(runtimeDir, "SIV.App.exe"));
        return (runtimeDir, appExePath);
    }

    internal static ProcessStartInfo BuildStartInfo(string baseDirectory, IReadOnlyList<string> args)
    {
        var (runtimeDir, appExePath) = ResolvePaths(baseDirectory);

        var startInfo = new ProcessStartInfo
        {
            FileName = appExePath,
            WorkingDirectory = runtimeDir,
            UseShellExecute = false
        };

        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        return startInfo;
    }

    internal static string FormatMissingRuntimeMessage(string appExePath) =>
        $"Could not find '{appExePath}'.\n\nPlease make sure SIV.exe remains in the extracted SIV folder alongside the 'runtime' directory.";

    internal static string FormatLaunchErrorMessage(string appExePath, Exception ex) =>
        $"Failed to launch '{appExePath}'.\n\n{ex.Message}";
}
