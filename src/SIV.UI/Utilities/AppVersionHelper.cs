using System.Reflection;

namespace SIV.UI.Utilities;

public static class AppVersionHelper
{
    public static string CurrentVersion { get; } = GetVersion(Assembly.GetEntryAssembly());

    public static string GetVersion(Assembly? assembly)
    {
        var raw = assembly
            ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        if (string.IsNullOrWhiteSpace(raw))
            return "0.0.0";

        var plusIndex = raw.IndexOf('+');
        var clean = plusIndex >= 0 ? raw[..plusIndex] : raw;
        return string.IsNullOrWhiteSpace(clean) ? "0.0.0" : clean;
    }
}
