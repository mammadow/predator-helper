using System.ComponentModel;
using System.Diagnostics;

namespace PredatorHelper.Core.Services;

public sealed class WindowsProcessSnapshotProvider : IProcessSnapshotProvider
{
    public static string NormalizeExecutableName(string? nameOrPath)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath))
        {
            return string.Empty;
        }

        string trimmed = nameOrPath.Trim().Trim('"').Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.Empty;
        }

        string fileName = Path.GetFileName(trimmed);
        if (string.IsNullOrEmpty(fileName))
        {
            return string.Empty;
        }

        return fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^4]
            : fileName;
    }

    public IReadOnlySet<string> GetRunningProcessNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Process[] processes = Process.GetProcesses();

        foreach (Process process in processes)
        {
            try
            {
                string normalized = NormalizeExecutableName(process.ProcessName);
                if (!string.IsNullOrEmpty(normalized))
                {
                    names.Add(normalized);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // Process exited or is inaccessible during snapshot enumeration.
            }
            finally
            {
                process.Dispose();
            }
        }

        return names;
    }
}
