using System.Diagnostics;
using System.IO;

namespace PredatorHelper.App.Infrastructure;

/// <summary>Opens web pages in the user's browser.</summary>
public static class ShellLauncher
{
    /// <summary>
    /// PredatorHelper runs elevated, and a browser started directly from it would run elevated
    /// too. Handing the URL to Explorer opens it in the user's normal, non-elevated browser.
    /// </summary>
    public static bool TryOpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        try
        {
            ProcessStartInfo startInfo = Environment.IsPrivilegedProcess
                ? new ProcessStartInfo(
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                    $"\"{uri.AbsoluteUri}\"")
                {
                    UseShellExecute = false,
                }
                : new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true };

            Process.Start(startInfo)?.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            CrashLog.Write("Open link", ex, url);
            return false;
        }
    }

    /// <summary>The Settings pages PredatorHelper links to.</summary>
    public static readonly IReadOnlySet<string> SettingsPages = new HashSet<string>(StringComparer.Ordinal)
    {
        "windowsupdate",
        "windowsupdate-optionalupdates",
    };

    /// <summary>Opens a page of the Settings app (one of <see cref="SettingsPages"/>), through Explorer when elevated.</summary>
    public static bool TryOpenSettings(string page)
    {
        if (!SettingsPages.Contains(page))
        {
            return false;
        }

        string uri = "ms-settings:" + page;
        try
        {
            ProcessStartInfo startInfo = Environment.IsPrivilegedProcess
                ? new ProcessStartInfo(
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                    uri)
                {
                    UseShellExecute = false,
                }
                : new ProcessStartInfo(uri) { UseShellExecute = true };

            Process.Start(startInfo)?.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            CrashLog.Write("Open Settings", ex, uri);
            return false;
        }
    }
}
