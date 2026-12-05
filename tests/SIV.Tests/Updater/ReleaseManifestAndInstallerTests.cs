using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIV.Updater;
using Xunit;

namespace SIV.Tests.Updater;

public sealed class ReleaseManifestAndInstallerTests : IDisposable
{
    private readonly string _tempDir;

    public ReleaseManifestAndInstallerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "siv-updater-inst-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task ReleaseManifestValidator_ValidatesMatchingReleaseAndRejectsTampering()
    {
        var stageDir = Path.Combine(_tempDir, "stage-valid");
        var manifest = await CreateReleaseDirectoryAsync(stageDir, new Dictionary<string, string>
        {
            ["SIV.exe"] = "launcher-v2",
            ["runtime/SIV.App.exe"] = "app-v2",
            ["runtime/updater/SIV.Updater.exe"] = "updater-v2"
        });

        ReleaseManifestValidator.EnsureRequiredReleaseFiles(stageDir);
        var loaded = await ReleaseManifestValidator.LoadAsync(stageDir);
        Assert.NotNull(loaded);
        await ReleaseManifestValidator.ValidateStagedAsync(stageDir, loaded, _ => { });

        // Extra untracked file fails validation
        var extraFile = Path.Combine(stageDir, "runtime", "extra.dll");
        await File.WriteAllTextAsync(extraFile, "unexpected");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ReleaseManifestValidator.ValidateStagedAsync(stageDir, manifest, _ => { }));
        File.Delete(extraFile);

        // Tampered file hash fails validation
        await File.WriteAllTextAsync(Path.Combine(stageDir, "SIV.exe"), "launcher-XX");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ReleaseManifestValidator.ValidateStagedAsync(stageDir, manifest, _ => { }));

        // Invalid manifest format / RID / SHA-256 hex fail validation
        var badFormat = new ReleaseManifest { Format = 2, RuntimeIdentifier = "win-x64", Files = manifest.Files };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ReleaseManifestValidator.ValidateStagedAsync(stageDir, badFormat, _ => { }));

        var badRid = new ReleaseManifest { Format = 1, RuntimeIdentifier = "linux-x64", Files = manifest.Files };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ReleaseManifestValidator.ValidateStagedAsync(stageDir, badRid, _ => { }));

        var badHash = new ReleaseManifest
        {
            Format = 1,
            RuntimeIdentifier = "win-x64",
            Files = [new ReleaseManifestFile { Path = "SIV.exe", Size = 11, Sha256 = "not-a-valid-sha256" }]
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ReleaseManifestValidator.ValidateStagedAsync(stageDir, badHash, _ => { }));
    }

    [Fact]
    public void ProcessGuard_ValidatesInstallMarkersAndExpectedProcessPaths()
    {
        var emptyDir = Path.Combine(_tempDir, "empty");
        Directory.CreateDirectory(emptyDir);
        Assert.False(ProcessGuard.HasSivInstallMarker(emptyDir));

        var unrelatedDir = Path.Combine(_tempDir, "unrelated");
        Directory.CreateDirectory(unrelatedDir);
        File.WriteAllText(Path.Combine(unrelatedDir, "readme.txt"), "not siv");
        Assert.False(ProcessGuard.HasSivInstallMarker(unrelatedDir));

        var validDir = Path.Combine(_tempDir, "valid-app");
        Directory.CreateDirectory(Path.Combine(validDir, "runtime"));
        File.WriteAllText(Path.Combine(validDir, "runtime", "SIV.App.exe"), "exe");
        Assert.True(ProcessGuard.HasSivInstallMarker(validDir));

        var appDir = Path.Combine(_tempDir, "SIV");
        var siblingPrefixDir = Path.Combine(_tempDir, "SIV2");
        Assert.True(ProcessGuard.IsExpectedProcessPath(Path.Combine(appDir, "runtime", "SIV.App.exe"), appDir, null));
        Assert.True(ProcessGuard.IsExpectedProcessPath(Path.Combine(appDir, "runtime", "updater", "SIV.Updater.exe"), appDir, "SIV.Updater.exe"));
        Assert.False(ProcessGuard.IsExpectedProcessPath(Path.Combine(appDir, "runtime", "SIV.App.exe"), appDir, "SIV.Updater.exe"));
        Assert.False(ProcessGuard.IsExpectedProcessPath(Path.Combine(siblingPrefixDir, "SIV.exe"), appDir, "SIV.exe"));
        Assert.False(ProcessGuard.IsExpectedProcessPath(null, appDir, null));
    }

    [Fact]
    public async Task InstallWithRollbackAsync_AppliesUpdateRemovesStaleFilesAndPreservesUpdater()
    {
        var appDir = Path.Combine(_tempDir, "SIV-install");
        var stageDir = Path.Combine(_tempDir, "SIV-install.stage-test");

        // Seed existing v1 installation with a stale file, stale empty dir, and preserved updater
        WriteFile(appDir, "SIV.exe", "launcher-v1");
        WriteFile(appDir, "runtime/SIV.App.exe", "app-v1");
        WriteFile(appDir, "runtime/stale.dll", "old-stale");
        WriteFile(appDir, "runtime/old-dir/obsolete.txt", "obsolete");
        WriteFile(appDir, "runtime/updater/SIV.Updater.exe", "installed-updater-v1");

        var manifest = await CreateReleaseDirectoryAsync(stageDir, new Dictionary<string, string>
        {
            ["SIV.exe"] = "launcher-v2",
            ["runtime/SIV.App.exe"] = "app-v2",
            ["runtime/new.dll"] = "brand-new",
            ["runtime/updater/SIV.Updater.exe"] = "release-updater-v2"
        });

        await ReleaseInstaller.InstallWithRollbackAsync(
            appDir,
            stageDir,
            manifest,
            _ => { },
            maxRetries: 2,
            retryDelay: TimeSpan.Zero);

        Assert.Equal("launcher-v2", File.ReadAllText(Path.Combine(appDir, "SIV.exe")));
        Assert.Equal("app-v2", File.ReadAllText(Path.Combine(appDir, "runtime", "SIV.App.exe")));
        Assert.Equal("brand-new", File.ReadAllText(Path.Combine(appDir, "runtime", "new.dll")));
        Assert.Equal("installed-updater-v1", File.ReadAllText(Path.Combine(appDir, "runtime", "updater", "SIV.Updater.exe")));
        Assert.False(File.Exists(Path.Combine(appDir, "runtime", "stale.dll")));
        Assert.False(Directory.Exists(Path.Combine(appDir, "runtime", "old-dir")));
        Assert.Empty(Directory.GetDirectories(_tempDir, "SIV-install.backup-*"));
    }

    [Fact]
    public async Task InstallWithRollbackAsync_RestoresPreviousInstallationOnMidApplyFailure()
    {
        var appDir = Path.Combine(_tempDir, "SIV-rollback");
        var stageDir = Path.Combine(_tempDir, "SIV-rollback.stage-test");

        WriteFile(appDir, "SIV.exe", "launcher-v1");
        WriteFile(appDir, "runtime/SIV.App.exe", "app-v1");
        WriteFile(appDir, "runtime/old.dll", "old-v1");
        WriteFile(appDir, "runtime/updater/SIV.Updater.exe", "preserved-updater");

        var manifest = await CreateReleaseDirectoryAsync(stageDir, new Dictionary<string, string>
        {
            ["SIV.exe"] = "launcher-v2",
            ["runtime/SIV.App.exe"] = "app-v2",
            ["runtime/new-sub/added.dll"] = "added-v2",
            ["runtime/updater/SIV.Updater.exe"] = "release-updater-v2"
        });

        var copyCount = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ReleaseInstaller.InstallWithRollbackAsync(
                appDir,
                stageDir,
                manifest,
                _ => { },
                maxRetries: 1,
                retryDelay: TimeSpan.Zero,
                copyFileOverride: (src, dst) =>
                {
                    copyCount++;
                    if (copyCount == 2)
                        throw new IOException("Simulated AV file lock mid-apply.");
                    File.Copy(src, dst, overwrite: true);
                }));

        // Previous v1 files must be restored byte-for-byte; newly added files/dirs removed; backup cleaned up.
        Assert.Equal("launcher-v1", File.ReadAllText(Path.Combine(appDir, "SIV.exe")));
        Assert.Equal("app-v1", File.ReadAllText(Path.Combine(appDir, "runtime", "SIV.App.exe")));
        Assert.Equal("old-v1", File.ReadAllText(Path.Combine(appDir, "runtime", "old.dll")));
        Assert.Equal("preserved-updater", File.ReadAllText(Path.Combine(appDir, "runtime", "updater", "SIV.Updater.exe")));
        Assert.False(File.Exists(Path.Combine(appDir, "runtime", "new-sub", "added.dll")));
        Assert.False(Directory.Exists(Path.Combine(appDir, "runtime", "new-sub")));
        Assert.Empty(Directory.GetDirectories(_tempDir, "SIV-rollback.backup-*"));
    }

    [Fact]
    public async Task InstallWithRollbackAsync_RestoresPreviousInstallationOnPostInstallValidationFailure()
    {
        var appDir = Path.Combine(_tempDir, "SIV-val-rollback");
        var stageDir = Path.Combine(_tempDir, "SIV-val-rollback.stage-test");

        WriteFile(appDir, "SIV.exe", "launcher-v1");
        WriteFile(appDir, "runtime/SIV.App.exe", "app-v1");
        WriteFile(appDir, "runtime/updater/SIV.Updater.exe", "preserved-updater");

        var manifest = await CreateReleaseDirectoryAsync(stageDir, new Dictionary<string, string>
        {
            ["SIV.exe"] = "launcher-v2",
            ["runtime/SIV.App.exe"] = "app-v2",
            ["runtime/updater/SIV.Updater.exe"] = "release-updater-v2"
        });

        // Write corrupted bytes for SIV.exe so post-install SHA-256 validation fails and triggers rollback.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ReleaseInstaller.InstallWithRollbackAsync(
                appDir,
                stageDir,
                manifest,
                _ => { },
                maxRetries: 1,
                retryDelay: TimeSpan.Zero,
                copyFileOverride: (src, dst) =>
                {
                    if (dst.EndsWith("SIV.exe", StringComparison.OrdinalIgnoreCase))
                        File.WriteAllText(dst, "CORRUPTED!!");
                    else
                        File.Copy(src, dst, overwrite: true);
                }));

        Assert.Equal("launcher-v1", File.ReadAllText(Path.Combine(appDir, "SIV.exe")));
        Assert.Equal("app-v1", File.ReadAllText(Path.Combine(appDir, "runtime", "SIV.App.exe")));
        Assert.Equal("preserved-updater", File.ReadAllText(Path.Combine(appDir, "runtime", "updater", "SIV.Updater.exe")));
        Assert.Empty(Directory.GetDirectories(_tempDir, "SIV-val-rollback.backup-*"));
    }

    [Fact]
    public void EnsureSufficientDiskSpace_SkipsGracefullyOnUncPathAndResolveLaunchTargetPrefersLauncher()
    {
        var logs = new List<string>();
        var ex = Record.Exception(() =>
            ReleaseInstaller.EnsureSufficientDiskSpace(@"\\fileserver\share\SIV", 1024 * 1024, logs.Add));
        Assert.Null(ex);
        Assert.NotEmpty(logs);

        var appDir = Path.Combine(_tempDir, "launch-order");
        Directory.CreateDirectory(appDir);
        Assert.Null(ReleaseInstaller.ResolveLaunchTarget(appDir).ExecutablePath);

        WriteFile(appDir, "SIV.App.exe", "root");
        Assert.EndsWith("SIV.App.exe", ReleaseInstaller.ResolveLaunchTarget(appDir).ExecutablePath!);

        WriteFile(appDir, "runtime/SIV.App.exe", "runtime");
        Assert.Contains("runtime", ReleaseInstaller.ResolveLaunchTarget(appDir).ExecutablePath!);

        WriteFile(appDir, "SIV.exe", "launcher");
        var (exe, wd) = ReleaseInstaller.ResolveLaunchTarget(appDir);
        Assert.Equal(Path.Combine(appDir, "SIV.exe"), exe);
        Assert.Equal(appDir, wd);
    }

    private static void WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static async Task<ReleaseManifest> CreateReleaseDirectoryAsync(string root, Dictionary<string, string> files)
    {
        Directory.CreateDirectory(root);
        var entries = new List<ReleaseManifestFile>();

        foreach (var (relPath, content) in files)
        {
            WriteFile(root, relPath, content);
            var full = Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar));
            var bytes = await File.ReadAllBytesAsync(full);
            entries.Add(new ReleaseManifestFile
            {
                Path = relPath,
                Size = bytes.Length,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes))
            });
        }

        var manifest = new ReleaseManifest
        {
            Format = 1,
            Version = "2.0.0",
            RuntimeIdentifier = "win-x64",
            DeploymentType = "self-contained",
            GeneratedAtUtc = DateTime.UtcNow.ToString("O"),
            Files = entries
        };

        var manifestJson = JsonSerializer.Serialize(manifest, UpdaterJsonContext.Default.ReleaseManifest);
        await File.WriteAllTextAsync(Path.Combine(root, ReleaseManifestValidator.ManifestFileName), manifestJson);
        return manifest;
    }
}
