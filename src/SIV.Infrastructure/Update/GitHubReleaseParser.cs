using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SIV.Infrastructure.Update;

/// <summary>
/// Parses GitHub release asset metadata, selects the matching Windows deployment archive,
/// and validates/extracts SHA-256 digests from release metadata or <c>SHA256SUMS.txt</c>.
/// </summary>
public static class GitHubReleaseParser
{
    public const string FallbackRuntimeIdentifier = "win-x64";
    public const string ChecksumsAssetName = "SHA256SUMS.txt";

    public static string GetRuntimeIdentifier(Architecture architecture) => architecture switch
    {
        Architecture.Arm64 => "win-arm64",
        Architecture.X86 => "win-x86",
        _ => FallbackRuntimeIdentifier
    };

    public static bool IsValidSha256Hex(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash) || hash.Length != 64)
            return false;

        foreach (var c in hash)
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }

        return true;
    }

    public static JsonElement? SelectReleaseAsset(
        JsonElement assets,
        string preferredDeploymentType,
        string runtimeIdentifier,
        ILogger? logger = null)
    {
        var allZips = assets
            .EnumerateArray()
            .Where(asset =>
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                return name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            })
            .ToList();

        var candidates = allZips
            .Where(asset =>
            {
                var name = asset.GetProperty("name").GetString() ?? string.Empty;
                return name.Contains(runtimeIdentifier, StringComparison.OrdinalIgnoreCase);
            })
            .ToList();

        // On Windows ARM64, fall back to win-x64 assets when no native win-arm64 package is published.
        if (candidates.Count == 0 && !runtimeIdentifier.Equals(FallbackRuntimeIdentifier, StringComparison.OrdinalIgnoreCase))
        {
            candidates = allZips
                .Where(asset =>
                {
                    var name = asset.GetProperty("name").GetString() ?? string.Empty;
                    return name.Contains(FallbackRuntimeIdentifier, StringComparison.OrdinalIgnoreCase);
                })
                .ToList();

            if (candidates.Count > 0)
            {
                logger?.LogInformation(
                    "No {RuntimeIdentifier} release asset found. Falling back to {FallbackRid}.",
                    runtimeIdentifier,
                    FallbackRuntimeIdentifier);
            }
        }

        if (candidates.Count == 0)
            return null;

        var preferred = candidates.FirstOrDefault(asset =>
        {
            var name = asset.GetProperty("name").GetString() ?? string.Empty;
            return name.Contains(preferredDeploymentType, StringComparison.OrdinalIgnoreCase);
        });

        if (preferred.ValueKind != JsonValueKind.Undefined)
            return preferred;

        var selfContainedFallback = candidates.FirstOrDefault(asset =>
        {
            var name = asset.GetProperty("name").GetString() ?? string.Empty;
            return name.Contains("self-contained", StringComparison.OrdinalIgnoreCase);
        });

        if (selfContainedFallback.ValueKind != JsonValueKind.Undefined)
        {
            logger?.LogInformation(
                "Preferred deployment type {DeploymentType} is not available. Falling back to self-contained asset.",
                preferredDeploymentType);
            return selfContainedFallback;
        }

        return candidates[0];
    }

    public static string GetExpectedHash(JsonElement asset, ILogger? logger = null)
    {
        if (asset.TryGetProperty("digest", out var digest))
        {
            var hash = digest.GetString() ?? string.Empty;
            const string prefix = "sha256:";
            return hash.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? hash[prefix.Length..]
                : hash;
        }

        var assetName = asset.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "<unknown>" : "<unknown>";
        logger?.LogWarning("No digest found in release asset {AssetName}", assetName);
        return string.Empty;
    }

    public static string? FindChecksumsAssetUrl(JsonElement assets, string checksumsAssetName = ChecksumsAssetName)
    {
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (string.Equals(name, checksumsAssetName, StringComparison.OrdinalIgnoreCase))
                return asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
        }

        return null;
    }

    public static string? ParseSha256SumsForAsset(string checksumsText, string assetName)
    {
        if (string.IsNullOrWhiteSpace(checksumsText) || string.IsNullOrWhiteSpace(assetName))
            return null;

        foreach (var rawLine in checksumsText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var sepIdx = line.IndexOfAny([' ', '\t']);
            if (sepIdx <= 0)
                continue;

            var hash = line[..sepIdx].Trim();
            var filePart = line[(sepIdx + 1)..].Trim().TrimStart('*');
            var fileName = Path.GetFileName(filePart.Replace('\\', '/'));

            if (string.Equals(fileName, assetName, StringComparison.OrdinalIgnoreCase) && IsValidSha256Hex(hash))
                return hash.ToLowerInvariant();
        }

        return null;
    }
}
