using System.Diagnostics;
using SIV.Updater;
using Xunit;

namespace SIV.Tests.Updater;

public sealed class UpdaterOptionsAndLoggerTests : IDisposable
{
    private const string ValidHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string ValidUrl = "https://github.com/MeinLiX/SIV/releases/download/v2.0.0/SIV-v2.0.0-win-x64-self-contained.zip";

    private readonly string _tempDir;

    public UpdaterOptionsAndLoggerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "siv-updater-opts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void TryParse_ValidArguments_ParsesAllFields()
    {
        string[] args =
        [
            "--APP-DIR", @"C:\Apps\SIV",
            "--download-url", ValidUrl,
            "--expected-hash", ValidHash,
            "--app-pid", "1234",
            "--wait-for-pid", "5678",
            "--relocated"
        ];

        var ok = UpdaterOptions.TryParse(args, out var options, out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.NotNull(options);
        Assert.Equal(@"C:\Apps\SIV", options.AppDir);
        Assert.Equal(ValidUrl, options.DownloadUrl);
        Assert.Equal(ValidHash, options.ExpectedHash);
        Assert.Equal(1234, options.AppPid);
        Assert.Equal(5678, options.WaitForPid);
        Assert.True(options.Relocated);
    }

    public static TheoryData<string[]> InvalidArgumentCases => new()
    {
        new[] { "--app-dir", @"C:\Apps\SIV", "--download-url", ValidUrl },
        new[] { "--app-dir", "--download-url", ValidUrl, "--expected-hash", ValidHash },
        new[] { "--app-dir", @"C:\Apps\SIV", "--download-url", ValidUrl, "--expected-hash", ValidHash, "--app-pid", "--relocated" },
        new[] { "--app-dir", @"C:\Apps\SIV", "--download-url", ValidUrl, "--expected-hash", ValidHash, "--app-pid", "0" },
        new[] { "--app-dir", @"C:\Apps\SIV", "--download-url", ValidUrl, "--expected-hash", ValidHash, "--app-pid", "not-a-number" },
        new[] { "--app-dir", @"C:\Apps\SIV", "--download-url", ValidUrl, "--expected-hash", ValidHash, "--wait-for-pid", "-5" },
        new[] { "--app-dir", @"C:\Apps\SIV", "--download-url", "http://github.com/MeinLiX/SIV/releases/download/v2.0.0/SIV.zip", "--expected-hash", ValidHash },
        new[] { "--app-dir", @"C:\Apps\SIV", "--download-url", "https://evil.example/SIV.zip", "--expected-hash", ValidHash },
        new[] { "--app-dir", @"C:\Apps\SIV", "--download-url", ValidUrl, "--expected-hash", "short-hash" }
    };

    [Theory]
    [MemberData(nameof(InvalidArgumentCases))]
    public void TryParse_InvalidOrMalformedArguments_FailsClosed(string[] args)
    {
        var ok = UpdaterOptions.TryParse(args, out var options, out var error);

        Assert.False(ok);
        Assert.Null(options);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void BuildRelocatedArguments_StripsPriorWaitForPidAndAddsSingleFreshSet()
    {
        var options = new UpdaterOptions(
            @"C:\Apps\SIV",
            ValidUrl,
            ValidHash,
            AppPid: 42,
            WaitForPid: 999,
            Relocated: false,
            LogFile: null);

        var relocated = UpdaterOptions.BuildRelocatedArguments(options, currentPid: 7777);

        Assert.Single(relocated, a => a == "--wait-for-pid");
        Assert.Single(relocated, a => a == "--relocated");
        Assert.True(UpdaterOptions.TryParse([.. relocated], out var reparsed, out var error));
        Assert.Null(error);
        Assert.NotNull(reparsed);
        Assert.Equal(42, reparsed.AppPid);
        Assert.Equal(7777, reparsed.WaitForPid);
        Assert.True(reparsed.Relocated);
    }

    [Fact]
    public void UpdaterLogger_ConcurrentLoggersInSameMillisecond_DoNotCollideAndPruneOldLogs()
    {
        var logDir = Path.Combine(_tempDir, "logs");
        var fixedTime = new DateTime(2026, 12, 5, 12, 0, 0, 500, DateTimeKind.Utc);

        using var logger1 = UpdaterLogger.Create(logDir, processId: 1001, utcNow: fixedTime, maxRetainedLogs: 10, writeToConsole: false);
        using var logger2 = UpdaterLogger.Create(logDir, processId: 1001, utcNow: fixedTime, maxRetainedLogs: 10, writeToConsole: false);

        Assert.NotNull(logger1.LogFilePath);
        Assert.NotNull(logger2.LogFilePath);
        Assert.NotEqual(logger1.LogFilePath, logger2.LogFilePath);

        logger1.Log("parent log line");
        logger2.Log("child log line");

        logger1.Dispose();
        logger2.Dispose();

        Assert.Contains("parent log line", File.ReadAllText(logger1.LogFilePath!));
        Assert.Contains("child log line", File.ReadAllText(logger2.LogFilePath!));

        // Seed extra old log files and verify PruneOldLogs keeps maxRetained - 1 before next creation.
        for (var i = 0; i < 6; i++)
        {
            var p = Path.Combine(logDir, $"updater-2025-01-0{i + 1}_00-00-00-000-{i}.log");
            File.WriteAllText(p, "old");
            File.SetLastWriteTimeUtc(p, new DateTime(2025, 1, i + 1, 0, 0, 0, DateTimeKind.Utc));
        }

        UpdaterLogger.PruneOldLogs(logDir, maxRetained: 3);
        var remaining = Directory.GetFiles(logDir, "updater-*.log");
        Assert.Equal(2, remaining.Length);
    }

    [Fact]
    public void RelocateAndStart_CopiesExeDisposesLoggerBeforeLaunchAndThrowsOnNullProcess()
    {
        var workDir = Path.Combine(_tempDir, "work");
        var logDir = Path.Combine(_tempDir, "logs");
        Directory.CreateDirectory(workDir);

        var fakeExe = Path.Combine(_tempDir, "SIV.Updater.exe");
        File.WriteAllText(fakeExe, "fake-exe-payload");

        var options = new UpdaterOptions(@"C:\Apps\SIV", ValidUrl, ValidHash, AppPid: 100, WaitForPid: null, Relocated: false, LogFile: null);

        using var logger = UpdaterLogger.Create(logDir, processId: 2002, writeToConsole: false);
        var logPath = logger.LogFilePath!;

        ProcessStartInfo? capturedStartInfo = null;
        var logWasReleasedBeforeStart = false;

        var ex = Assert.Throws<InvalidOperationException>(() =>
            UpdaterRelocator.RelocateAndStart(
                options,
                workDir,
                logger,
                currentExePath: fakeExe,
                startProcess: psi =>
                {
                    capturedStartInfo = psi;
                    // Verify log file is no longer locked exclusively by parent logger.
                    using var stream = new FileStream(logPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    logWasReleasedBeforeStart = stream.CanWrite;
                    return null;
                },
                currentPid: 2002));

        Assert.Contains("Failed to launch relocated updater", ex.Message);
        Assert.True(logWasReleasedBeforeStart);
        Assert.NotNull(capturedStartInfo);
        Assert.True(File.Exists(capturedStartInfo.FileName));
        Assert.Contains("--relocated", capturedStartInfo.ArgumentList);
        Assert.Contains("--wait-for-pid", capturedStartInfo.ArgumentList);
        Assert.Contains("2002", capturedStartInfo.ArgumentList);
    }

    [Fact]
    public void CleanupStaleWorkEntries_RemovesOnlyStaleEntriesAndPreservesCurrentExeDir()
    {
        var workDir = Path.Combine(_tempDir, "work");
        var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
        var staleTime = now.AddHours(-2);
        var freshTime = now.AddMinutes(-10);

        var staleReloc = Path.Combine(workDir, "reloc-stale");
        var currentReloc = Path.Combine(workDir, "reloc-current");
        var freshReloc = Path.Combine(workDir, "reloc-fresh");
        Directory.CreateDirectory(staleReloc);
        Directory.CreateDirectory(currentReloc);
        Directory.CreateDirectory(freshReloc);
        Directory.SetLastWriteTimeUtc(staleReloc, staleTime);
        Directory.SetLastWriteTimeUtc(currentReloc, staleTime);
        Directory.SetLastWriteTimeUtc(freshReloc, freshTime);

        var staleZip = Path.Combine(workDir, "update-stale.zip");
        var freshZip = Path.Combine(workDir, "update-fresh.zip");
        File.WriteAllText(staleZip, "old");
        File.WriteAllText(freshZip, "new");
        File.SetLastWriteTimeUtc(staleZip, staleTime);
        File.SetLastWriteTimeUtc(freshZip, freshTime);

        UpdaterRelocator.CleanupStaleWorkEntries(workDir, TimeSpan.FromHours(1), currentExeDir: currentReloc, utcNow: now);

        Assert.False(Directory.Exists(staleReloc));
        Assert.True(Directory.Exists(currentReloc));
        Assert.True(Directory.Exists(freshReloc));
        Assert.False(File.Exists(staleZip));
        Assert.True(File.Exists(freshZip));
    }
}
