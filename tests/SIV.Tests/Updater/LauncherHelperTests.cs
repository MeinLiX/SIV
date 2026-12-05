using SIV.Launcher;
using Xunit;

namespace SIV.Tests.Updater;

public sealed class LauncherHelperTests
{
    [Fact]
    public void ResolvePaths_CombinesBaseDirectoryWithRuntimeAppExe()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "siv-launcher-test");
        var (runtimeDir, appExePath) = LauncherHelper.ResolvePaths(baseDir);

        Assert.Equal(Path.GetFullPath(Path.Combine(baseDir, "runtime")), runtimeDir);
        Assert.Equal(Path.GetFullPath(Path.Combine(baseDir, "runtime", "SIV.App.exe")), appExePath);
    }

    [Fact]
    public void BuildStartInfo_SetsWorkingDirectoryNoShellExecuteAndForwardsArgumentsVerbatim()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "siv-launcher-test");
        string[] args = ["--flag", "value with spaces", "\"quoted\""];

        var startInfo = LauncherHelper.BuildStartInfo(baseDir, args);

        Assert.False(startInfo.UseShellExecute);
        Assert.Equal(Path.GetFullPath(Path.Combine(baseDir, "runtime")), startInfo.WorkingDirectory);
        Assert.Equal(Path.GetFullPath(Path.Combine(baseDir, "runtime", "SIV.App.exe")), startInfo.FileName);
        Assert.Equal(args, startInfo.ArgumentList);
    }

    [Fact]
    public void ErrorMessages_IncludeExpectedExecutablePathAndExceptionDetails()
    {
        const string exePath = @"C:\Apps\SIV\runtime\SIV.App.exe";

        var missing = LauncherHelper.FormatMissingRuntimeMessage(exePath);
        Assert.Contains(exePath, missing);
        Assert.Contains("runtime", missing);

        var failed = LauncherHelper.FormatLaunchErrorMessage(exePath, new InvalidOperationException("Access denied"));
        Assert.Contains(exePath, failed);
        Assert.Contains("Access denied", failed);
    }
}
