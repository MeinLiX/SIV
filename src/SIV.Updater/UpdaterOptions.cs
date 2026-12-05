using System.Globalization;

namespace SIV.Updater;

internal sealed record UpdaterOptions(
    string AppDir,
    string DownloadUrl,
    string ExpectedHash,
    int? AppPid,
    int? WaitForPid,
    bool Relocated,
    string? LogFile)
{
    private static readonly HashSet<string> KnownFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--app-dir",
        "--download-url",
        "--expected-hash",
        "--app-pid",
        "--wait-for-pid",
        "--log-file",
        "--relocated"
    };

    internal static bool TryParse(string[] args, out UpdaterOptions? options, out string? error)
    {
        options = null;
        error = null;

        string? appDir = null;
        string? downloadUrl = null;
        string? expectedHash = null;
        string? appPidRaw = null;
        string? waitForPidRaw = null;
        string? logFile = null;
        var relocated = false;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (string.Equals(token, "--relocated", StringComparison.OrdinalIgnoreCase))
            {
                relocated = true;
                continue;
            }

            if (string.Equals(token, "--app-dir", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadFlagValue(args, ref i, "--app-dir", out appDir, out error))
                    return false;
            }
            else if (string.Equals(token, "--download-url", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadFlagValue(args, ref i, "--download-url", out downloadUrl, out error))
                    return false;
            }
            else if (string.Equals(token, "--expected-hash", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadFlagValue(args, ref i, "--expected-hash", out expectedHash, out error))
                    return false;
            }
            else if (string.Equals(token, "--app-pid", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadFlagValue(args, ref i, "--app-pid", out appPidRaw, out error))
                    return false;
            }
            else if (string.Equals(token, "--wait-for-pid", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadFlagValue(args, ref i, "--wait-for-pid", out waitForPidRaw, out error))
                    return false;
            }
            else if (string.Equals(token, "--log-file", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadFlagValue(args, ref i, "--log-file", out logFile, out error))
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(appDir) || string.IsNullOrWhiteSpace(downloadUrl) || string.IsNullOrWhiteSpace(expectedHash))
        {
            error = "Required arguments: --app-dir <path> --download-url <url> --expected-hash <sha256> (Optional: --app-pid <pid>)";
            return false;
        }

        if (!UpdateDownloader.IsAllowedDownloadUrl(downloadUrl, out _))
        {
            error = "Download URL must be an HTTPS URL on an allowed GitHub host.";
            return false;
        }

        if (!UpdateDownloader.IsValidSha256Hex(expectedHash))
        {
            error = "--expected-hash must be a valid 64-character SHA-256 hex digest.";
            return false;
        }

        int? appPid = null;
        if (appPidRaw is not null)
        {
            if (!TryParsePositiveInt(appPidRaw, out var parsedAppPid))
            {
                error = $"Invalid --app-pid value '{appPidRaw}'. Expected a positive integer.";
                return false;
            }

            appPid = parsedAppPid;
        }

        int? waitForPid = null;
        if (waitForPidRaw is not null)
        {
            if (!TryParsePositiveInt(waitForPidRaw, out var parsedWaitPid))
            {
                error = $"Invalid --wait-for-pid value '{waitForPidRaw}'. Expected a positive integer.";
                return false;
            }

            waitForPid = parsedWaitPid;
        }

        options = new UpdaterOptions(
            appDir.Trim(),
            downloadUrl.Trim(),
            expectedHash.Trim(),
            appPid,
            waitForPid,
            relocated,
            string.IsNullOrWhiteSpace(logFile) ? null : logFile.Trim());
        return true;
    }

    internal static IReadOnlyList<string> BuildRelocatedArguments(UpdaterOptions options, int currentPid)
    {
        var list = new List<string>(12)
        {
            "--app-dir", options.AppDir,
            "--download-url", options.DownloadUrl,
            "--expected-hash", options.ExpectedHash
        };

        if (options.AppPid is { } appPid)
        {
            list.Add("--app-pid");
            list.Add(appPid.ToString(CultureInfo.InvariantCulture));
        }

        list.Add("--wait-for-pid");
        list.Add(currentPid.ToString(CultureInfo.InvariantCulture));
        list.Add("--relocated");

        return list;
    }

    private static bool TryReadFlagValue(string[] args, ref int index, string flagName, out string value, out string? error)
    {
        value = string.Empty;
        error = null;

        if (index + 1 >= args.Length)
        {
            error = $"Missing value for argument '{flagName}'.";
            return false;
        }

        var next = args[index + 1];
        if (string.IsNullOrWhiteSpace(next) || KnownFlags.Contains(next))
        {
            error = $"Missing value for argument '{flagName}' (got '{next}').";
            return false;
        }

        index++;
        value = next;
        return true;
    }

    private static bool TryParsePositiveInt(string raw, out int value) =>
        int.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;
}
