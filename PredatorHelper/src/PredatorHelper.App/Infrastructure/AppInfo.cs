using System.Reflection;

namespace PredatorHelper.App.Infrastructure;

/// <summary>
/// Version details for the tray menu and the log, so bug reports say exactly which build ran.
/// </summary>
public static class AppInfo
{
    /// <summary>Full version from the build, for example <c>1.2.0+3b5ef8b0c…</c>.</summary>
    public static string InformationalVersion { get; } = ReadInformationalVersion();

    /// <summary>Short form for people, for example <c>1.2.0 (3b5ef8b)</c> or <c>1.2.0-dev</c>.</summary>
    public static string DisplayVersion { get; } = FormatDisplayVersion(InformationalVersion);

    internal static string FormatDisplayVersion(string informationalVersion)
    {
        string value = informationalVersion.Trim();
        int plus = value.IndexOf('+');
        if (plus < 0)
        {
            return value;
        }

        string version = value[..plus];
        string commit = value[(plus + 1)..];
        if (commit.Length > 7)
        {
            commit = commit[..7];
        }

        return commit.Length == 0 ? version : $"{version} ({commit})";
    }

    private static string ReadInformationalVersion()
    {
        Assembly assembly = typeof(AppInfo).Assembly;
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            return informational;
        }

        return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }
}
