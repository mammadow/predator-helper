using System.IO;
using System.Text;

namespace PredatorHelper.App.Infrastructure;

/// <summary>
/// Best-effort crash/diagnostic log under %LocalAppData%\PredatorHelper\logs so unhandled
/// exceptions leave a trace instead of the tray icon silently disappearing.
/// </summary>
public static class CrashLog
{
    private const long MaxLogBytes = 512 * 1024;
    private static readonly object Sync = new();

    public static string LogDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PredatorHelper",
        "logs");

    public static string LogFilePath => Path.Combine(LogDirectory, "PredatorHelper.log");

    public static void Write(string source, Exception? exception, string? message = null)
    {
        try
        {
            var sb = new StringBuilder();
            sb.Append('[').Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz")).Append("] ");
            sb.Append(source);
            if (!string.IsNullOrWhiteSpace(message))
            {
                sb.Append(": ").Append(message);
            }

            sb.AppendLine();
            if (exception is not null)
            {
                sb.AppendLine(exception.ToString());
            }

            lock (Sync)
            {
                Directory.CreateDirectory(LogDirectory);
                string path = LogFilePath;
                var info = new FileInfo(path);
                if (info.Exists && info.Length > MaxLogBytes)
                {
                    string rotated = Path.Combine(LogDirectory, "PredatorHelper.previous.log");
                    File.Copy(path, rotated, overwrite: true);
                    File.Delete(path);
                }

                File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never throw from crash handlers.
        }
    }
}
