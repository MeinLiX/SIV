using System.Text.Json;

namespace SIV.Updater;

internal static class ReleaseManifestValidator
{
    internal const string ManifestFileName = "siv-release-manifest.json";
    internal const string ExpectedRuntimeIdentifier = "win-x64";

    internal static async Task<ReleaseManifest?> LoadAsync(string stageDir, CancellationToken ct = default)
    {
        var manifestPath = Path.Combine(stageDir, ManifestFileName);
        if (!File.Exists(manifestPath))
            return null;

        await using var stream = File.OpenRead(manifestPath);
        return await JsonSerializer.DeserializeAsync(stream, UpdaterJsonContext.Default.ReleaseManifest, ct);
    }

    internal static void EnsureRequiredReleaseFiles(string stageDir)
    {
        var requiredFiles = new[]
        {
            "SIV.exe",
            Path.Combine("runtime", "SIV.App.exe"),
            Path.Combine("runtime", "updater", "SIV.Updater.exe"),
        };

        foreach (var relativePath in requiredFiles)
        {
            var fullPath = Path.Combine(stageDir, relativePath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Required release file is missing: '{relativePath}'.", fullPath);
        }
    }

    internal static async Task ValidateStagedAsync(
        string stageDir,
        ReleaseManifest manifest,
        Action<string> log,
        CancellationToken ct = default)
    {
        if (manifest.Format != 1)
            throw new InvalidOperationException($"Unsupported release manifest format '{manifest.Format}'.");

        if (!string.Equals(manifest.RuntimeIdentifier, ExpectedRuntimeIdentifier, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Unsupported runtime identifier '{manifest.RuntimeIdentifier}' in release manifest.");
        }

        if (manifest.Files.Count == 0)
            throw new InvalidOperationException("Release manifest does not contain any files.");

        var stageRoot = ReleaseInstaller.AppendDirectorySeparator(Path.GetFullPath(stageDir));
        var expectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in manifest.Files)
        {
            if (string.IsNullOrWhiteSpace(file.Path))
                throw new InvalidOperationException("Release manifest contains an empty path entry.");

            if (file.Path.Contains(':') || file.Path.Contains('\0'))
                throw new InvalidOperationException($"Release manifest contains an invalid path: '{file.Path}'.");

            if (!UpdateDownloader.IsValidSha256Hex(file.Sha256))
                throw new InvalidOperationException($"Release manifest contains an invalid SHA-256 hash for '{file.Path}'.");

            var normalizedRelativePath = ReleaseInstaller.NormalizeRelativePath(file.Path);
            if (!expectedFiles.Add(normalizedRelativePath))
                throw new InvalidOperationException($"Duplicate file '{normalizedRelativePath}' in release manifest.");

            var fullPath = Path.GetFullPath(Path.Combine(stageDir, normalizedRelativePath));
            if (!fullPath.StartsWith(stageRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Release manifest path escapes staging directory: '{file.Path}'.");

            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Manifest file '{normalizedRelativePath}' is missing from the staged release.", fullPath);

            var info = new FileInfo(fullPath);
            if (info.Length != file.Size)
            {
                throw new InvalidOperationException(
                    $"Manifest size mismatch for '{normalizedRelativePath}'. Expected {file.Size}, got {info.Length}.");
            }

            var actualHash = await UpdateDownloader.ComputeSha256Async(fullPath, ct);
            if (!string.Equals(actualHash, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Manifest hash mismatch for '{normalizedRelativePath}'. Expected '{file.Sha256}', got '{actualHash}'.");
            }
        }

        var actualFiles = Directory
            .GetFiles(stageDir, "*", SearchOption.AllDirectories)
            .Select(path => ReleaseInstaller.NormalizeRelativePath(Path.GetRelativePath(stageDir, path)))
            .Where(path => !path.Equals(ManifestFileName, StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!actualFiles.SetEquals(expectedFiles))
        {
            var extraFiles = actualFiles.Except(expectedFiles, StringComparer.OrdinalIgnoreCase).OrderBy(path => path).ToArray();
            var missingFiles = expectedFiles.Except(actualFiles, StringComparer.OrdinalIgnoreCase).OrderBy(path => path).ToArray();

            throw new InvalidOperationException(
                $"Staged release does not match the manifest. Missing: [{string.Join(", ", missingFiles)}]. Extra: [{string.Join(", ", extraFiles)}].");
        }

        log($"Validated {manifest.Files.Count} files against the release manifest.");
    }

    internal static async Task ValidateInstalledAsync(
        string appDir,
        ReleaseManifest manifest,
        Func<string, bool> isPreservedPath,
        Action<string> log,
        CancellationToken ct = default)
    {
        var appRoot = ReleaseInstaller.AppendDirectorySeparator(Path.GetFullPath(appDir));

        foreach (var file in manifest.Files)
        {
            var relativePath = ReleaseInstaller.NormalizeRelativePath(file.Path);
            if (isPreservedPath(relativePath))
                continue;

            var fullPath = Path.GetFullPath(Path.Combine(appDir, relativePath));
            if (!fullPath.StartsWith(appRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Installed manifest path escapes app directory: '{file.Path}'.");

            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Installed file '{relativePath}' is missing after update.", fullPath);

            var info = new FileInfo(fullPath);
            if (info.Length != file.Size)
            {
                throw new InvalidOperationException(
                    $"Installed file size mismatch for '{relativePath}'. Expected {file.Size}, got {info.Length}.");
            }

            var actualHash = await UpdateDownloader.ComputeSha256Async(fullPath, ct);
            if (!string.Equals(actualHash, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Installed file hash mismatch for '{relativePath}'. Expected '{file.Sha256}', got '{actualHash}'.");
            }
        }

        log("Validated installed release files after in-place synchronization.");
    }
}
