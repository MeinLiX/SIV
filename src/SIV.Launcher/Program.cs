using System.Diagnostics;
using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace SIV.Launcher;

internal static partial class Program
{
    private const uint MbOk = 0x00000000;
    private const uint MbIconError = 0x00000010;

    static int Main(string[] args)
    {
        var (_, appExe) = LauncherHelper.ResolvePaths(AppContext.BaseDirectory);

        if (!File.Exists(appExe))
        {
            ShowError(LauncherHelper.FormatMissingRuntimeMessage(appExe));
            return 1;
        }

        try
        {
            var startInfo = LauncherHelper.BuildStartInfo(AppContext.BaseDirectory, args);
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                ShowError($"Failed to launch '{appExe}'. The operating system did not create a process.");
                return 1;
            }

            return 0;
        }
        catch (Exception ex)
        {
            ShowError(LauncherHelper.FormatLaunchErrorMessage(appExe, ex));
            return 1;
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint hWnd, string text, string caption, uint type);

    private static void ShowError(string message)
    {
        try
        {
            _ = MessageBoxW(nint.Zero, message, "SIV — Launch Error", MbOk | MbIconError);
        }
        catch
        {
            // Best-effort UI dialog when running in non-interactive sessions.
        }
    }
}
