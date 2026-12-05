using System.Text.RegularExpressions;

namespace SIV.Application.Validation;

/// <summary>
/// Canonical strict validator and parser for HTTPS GitHub repository URLs
/// (<c>https://github.com/{owner}/{repo}</c>).
/// </summary>
public static partial class GitHubRepoUrl
{
    public const string DefaultRepoUrl = "https://github.com/MeinLiX/SIV";

    public static bool IsValid(string? repoUrl)
        => TryParse(repoUrl, out _, out _);

    public static bool TryParse(string? repoUrl, out string owner, out string repo)
    {
        owner = string.Empty;
        repo = string.Empty;

        if (string.IsNullOrWhiteSpace(repoUrl))
            return false;

        if (!Uri.TryCreate(repoUrl.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2)
            return false;

        var rawOwner = segments[0];
        var rawRepo = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? segments[1][..^4]
            : segments[1];

        if (!IsSafeSegment(rawOwner) || !IsSafeSegment(rawRepo))
            return false;

        owner = rawOwner;
        repo = rawRepo;
        return true;
    }

    public static bool TryNormalize(string? repoUrl, out string normalizedUrl)
    {
        if (TryParse(repoUrl, out var owner, out var repo))
        {
            normalizedUrl = $"https://github.com/{owner}/{repo}";
            return true;
        }

        normalizedUrl = string.Empty;
        return false;
    }

    public static string Sanitize(string? repoUrl, string fallbackUrl = DefaultRepoUrl)
        => TryParse(repoUrl, out _, out _) ? repoUrl!.Trim() : fallbackUrl;

    private static bool IsSafeSegment(string segment)
    {
        if (string.IsNullOrEmpty(segment)
            || segment is "." or ".."
            || segment.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        return GitHubSegmentRegex().IsMatch(segment);
    }

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9._-]{0,99})$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex GitHubSegmentRegex();
}
