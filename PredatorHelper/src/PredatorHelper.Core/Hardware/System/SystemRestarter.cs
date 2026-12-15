using System.ComponentModel;
using System.Diagnostics;

namespace PredatorHelper.Core.Hardware.System;

/// <summary>Restarts Windows. Behind an interface so tests and <c>--simulate</c> never reboot the machine.</summary>
public interface ISystemRestarter
{
    HardwareResult RestartNow();
}

/// <summary>Asks Windows for a normal restart (apps get the usual chance to close) via <c>shutdown.exe /r</c>.</summary>
public sealed class WindowsSystemRestarter : ISystemRestarter
{
    public HardwareResult RestartNow()
    {
        try
        {
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "shutdown.exe");
            using Process? process = Process.Start(new ProcessStartInfo(exe, "/r /t 0")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });

            if (process is null)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, "shutdown.exe did not start.");
            }

            if (process.WaitForExit(10_000) && process.ExitCode != 0)
            {
                return HardwareResult.Fail(HardwareStatus.AccessDenied, $"shutdown.exe failed with exit code {process.ExitCode}.");
            }

            return HardwareResult.Ok();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, ex.Message);
        }
    }
}

/// <summary>Records restart requests instead of restarting. Used by <c>--simulate</c>.</summary>
public sealed class NoOpSystemRestarter : ISystemRestarter
{
    public int RestartRequests { get; private set; }

    public HardwareResult RestartNow()
    {
        RestartRequests++;
        return HardwareResult.Ok();
    }
}
