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
}
