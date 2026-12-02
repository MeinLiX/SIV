using System.Diagnostics;
using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace SIV.Launcher;

internal static class Program
{
    static int Main()
    {
        var runtimeDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "runtime"));
        var appExe = Path.GetFullPath(Path.Combine(runtimeDir, "SIV.App.exe"));

        if (!File.Exists(appExe))
            return 1;

        var process = Process.Start(new ProcessStartInfo
        {
            FileName = appExe,
            WorkingDirectory = runtimeDir,
            UseShellExecute = false
        });

        return process is not null ? 0 : 1;
    }
}
