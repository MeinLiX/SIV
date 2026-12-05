using System.Globalization;

namespace SIV.Infrastructure.Update;

/// <summary>
/// SemVer 2.0 version parser and comparer supporting optional <c>v</c> prefix, 4th revision segment,
/// prerelease precedence, and ignored build metadata (<c>+...</c>).
/// </summary>
public readonly record struct SemVer(int Major, int Minor, int Patch, int Revision, string? Prerelease)
    : IComparable<SemVer>
{
    public static bool TryCompare(string? remote, string? local, out int comparison)
    {
        comparison = 0;
        if (!TryParse(remote, out var r) || !TryParse(local, out var l))
            return false;

        comparison = r.CompareTo(l);
        return true;
    }

    public static bool TryParse(string? value, out SemVer parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim().TrimStart('v', 'V');
        var plusIdx = trimmed.IndexOf('+');
        if (plusIdx >= 0)
            trimmed = trimmed[..plusIdx];

        string? prerelease = null;
        var dashIdx = trimmed.IndexOf('-');
        if (dashIdx >= 0)
        {
            prerelease = trimmed[(dashIdx + 1)..];
            trimmed = trimmed[..dashIdx];
        }

        if (!Version.TryParse(trimmed, out var core))
            return false;

        parsed = new SemVer(
            core.Major,
            Math.Max(0, core.Minor),
            Math.Max(0, core.Build),
            Math.Max(0, core.Revision),
            string.IsNullOrWhiteSpace(prerelease) ? null : prerelease);
        return true;
    }

    public int CompareTo(SemVer other)
    {
        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;
        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;
        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;
        cmp = Revision.CompareTo(other.Revision);
        if (cmp != 0) return cmp;

        if (Prerelease is null && other.Prerelease is null) return 0;
        if (Prerelease is null) return 1;       // 1.0.0 > 1.0.0-beta
        if (other.Prerelease is null) return -1; // 1.0.0-beta < 1.0.0

        var aParts = Prerelease.Split('.');
        var bParts = other.Prerelease.Split('.');
        var minLen = Math.Min(aParts.Length, bParts.Length);
        for (var i = 0; i < minLen; i++)
        {
            // SemVer 2.0: numeric identifiers consist ONLY of ASCII digits (no signs, culture-invariant).
            var aNum = int.TryParse(aParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var ai);
            var bNum = int.TryParse(bParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var bi);

            if (aNum && bNum)
                cmp = ai.CompareTo(bi);
            else if (aNum != bNum)
                cmp = aNum ? -1 : 1; // SemVer 2.0: numeric identifiers have lower precedence than non-numeric
            else
                cmp = string.CompareOrdinal(aParts[i], bParts[i]);

            if (cmp != 0) return cmp;
        }

        return aParts.Length.CompareTo(bParts.Length);
    }

    public static bool operator <(SemVer left, SemVer right) => left.CompareTo(right) < 0;
    public static bool operator <=(SemVer left, SemVer right) => left.CompareTo(right) <= 0;
    public static bool operator >(SemVer left, SemVer right) => left.CompareTo(right) > 0;
    public static bool operator >=(SemVer left, SemVer right) => left.CompareTo(right) >= 0;
}
