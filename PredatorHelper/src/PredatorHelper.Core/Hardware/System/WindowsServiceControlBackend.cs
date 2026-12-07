using System.ComponentModel;
using System.Diagnostics;
using System.ServiceProcess;
using System.Text;
using System.Xml.Linq;

namespace PredatorHelper.Core.Hardware.System;

public sealed class WindowsServiceControlBackend : IServiceControlBackend
{
    private const int Win32ErrorAccessDenied = 5;
    private const int Win32ErrorServiceDoesNotExist = 1060;
    private static readonly TimeSpan ServiceOperationTimeout = TimeSpan.FromSeconds(15);

    public ServiceEntryStatus QueryService(string serviceName, ServiceGroup group)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return new ServiceEntryStatus(serviceName ?? string.Empty, group, Exists: false, State: "Invalid", StartType: "unknown");
        }

        try
        {
            using var sc = new ServiceController(serviceName);
            string state = sc.Status.ToString();
            string startType = MapStartMode(sc.StartType);
            return new ServiceEntryStatus(serviceName, group, Exists: true, State: state, StartType: startType);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            int? errorCode = ExtractWin32ErrorCode(ex);
            if (errorCode == Win32ErrorAccessDenied)
            {
                return new ServiceEntryStatus(serviceName, group, Exists: true, State: "AccessDenied", StartType: "unknown");
            }

            return new ServiceEntryStatus(serviceName, group, Exists: false, State: "NotInstalled", StartType: "unknown");
        }
    }

    public HardwareResult StopService(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Service name cannot be empty.");
        }

        try
        {
            using var sc = new ServiceController(serviceName);
            ServiceControllerStatus status = sc.Status;
            if (status == ServiceControllerStatus.Stopped)
            {
                return HardwareResult.Ok();
            }

            if (status != ServiceControllerStatus.StopPending)
            {
                sc.Stop();
            }

            sc.WaitForStatus(ServiceControllerStatus.Stopped, ServiceOperationTimeout);
            return HardwareResult.Ok();
        }
        catch (Exception ex)
        {
            return MapServiceException(ex, $"Failed to stop service '{serviceName}'");
        }
    }

    public HardwareResult StartService(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Service name cannot be empty.");
        }

        try
        {
            using var sc = new ServiceController(serviceName);
            ServiceControllerStatus status = sc.Status;
            if (status == ServiceControllerStatus.Running)
            {
                return HardwareResult.Ok();
            }

            if (status != ServiceControllerStatus.StartPending)
            {
                sc.Start();
            }

            sc.WaitForStatus(ServiceControllerStatus.Running, ServiceOperationTimeout);
            return HardwareResult.Ok();
        }
        catch (Exception ex)
        {
            return MapServiceException(ex, $"Failed to start service '{serviceName}'");
        }
    }

    public HardwareResult SetServiceStartType(string serviceName, string startType)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Service name cannot be empty.");
        }

        string? normalized = NormalizeStartType(startType);
        if (normalized is null)
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"Unsupported start type '{startType}'. Expected auto, demand, or disabled.");
        }

        // sc.exe requires a space between "start=" and the value.
        ProcessRunResult result = RunCommand("sc.exe", ["config", serviceName, "start=", normalized]);
        if (result.ExitCode == 0)
        {
            return HardwareResult.Ok();
        }

        string combined = CombineOutput(result);
        if (result.ExitCode == Win32ErrorAccessDenied ||
            combined.Contains("Access is denied", StringComparison.OrdinalIgnoreCase))
        {
            return HardwareResult.Fail(HardwareStatus.AccessDenied, $"Access denied configuring '{serviceName}': {combined}");
        }

        if (result.ExitCode == Win32ErrorServiceDoesNotExist ||
            combined.Contains("1060", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, $"Service '{serviceName}' not found: {combined}");
        }

        return HardwareResult.Fail(
            HardwareStatus.TransportError,
            $"sc.exe config failed for '{serviceName}' (exit {result.ExitCode}): {combined}");
    }

    public bool IsScheduledTaskEnabled(string taskName)
    {
        if (string.IsNullOrWhiteSpace(taskName))
        {
            return false;
        }

        ProcessRunResult result = RunCommand("schtasks.exe", ["/Query", "/TN", taskName, "/XML"]);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
        {
            return false;
        }

        try
        {
            XDocument doc = XDocument.Parse(result.StdOut);
            XElement? settingsElement = doc.Root?
                .Elements()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "Settings", StringComparison.OrdinalIgnoreCase));
            XElement? enabledElement = settingsElement?
                .Elements()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "Enabled", StringComparison.OrdinalIgnoreCase));

            if (enabledElement is not null &&
                bool.TryParse(enabledElement.Value.Trim(), out bool parsed))
            {
                return parsed;
            }

            // Task Scheduler XML defaults <Enabled> to true when omitted.
            return true;
        }
        catch
        {
            return false;
        }
    }

    public HardwareResult SetScheduledTaskEnabled(string taskName, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(taskName))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Task name cannot be empty.");
        }

        string flag = enabled ? "/ENABLE" : "/DISABLE";
        ProcessRunResult result = RunCommand("schtasks.exe", ["/Change", "/TN", taskName, flag]);
        if (result.ExitCode == 0)
        {
            return HardwareResult.Ok();
        }

        string combined = CombineOutput(result);
        if (combined.Contains("Access is denied", StringComparison.OrdinalIgnoreCase))
        {
            return HardwareResult.Fail(HardwareStatus.AccessDenied, $"Access denied changing scheduled task '{taskName}': {combined}");
        }

        if (combined.Contains("cannot find", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, $"Scheduled task '{taskName}' not found: {combined}");
        }

        return HardwareResult.Fail(
            HardwareStatus.TransportError,
            $"schtasks.exe failed for '{taskName}' (exit {result.ExitCode}): {combined}");
    }

    public int KillProcessesByName(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return 0;
        }

        int killed = 0;
        Process[] processes = Process.GetProcessesByName(processName);
        foreach (Process process in processes)
        {
            using (process)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                        process.WaitForExit(3000);
                        killed++;
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Process already exited or cannot be terminated from current privilege level.
                }
            }
        }

        return killed;
    }

    public bool FileExists(string path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    public HardwareResult CopyFile(string source, string destination)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(destination))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Source and destination paths are required.");
        }

        if (!File.Exists(source))
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, $"Source file not found: {source}");
        }

        try
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(destination));
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.Copy(source, destination, overwrite: true);
            return HardwareResult.Ok();
        }
        catch (UnauthorizedAccessException ex)
        {
            return HardwareResult.Fail(HardwareStatus.AccessDenied, ex.Message);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, ex.Message);
        }
        catch (IOException ex)
        {
            return HardwareResult.Fail(HardwareStatus.TransportError, ex.Message);
        }
    }

    private static string? NormalizeStartType(string startType)
    {
        if (string.IsNullOrWhiteSpace(startType))
        {
            return null;
        }

        return startType.Trim().ToLowerInvariant() switch
        {
            "auto" => "auto",
            "demand" => "demand",
            "disabled" => "disabled",
            _ => null,
        };
    }

    private static string MapStartMode(ServiceStartMode mode) => mode switch
    {
        ServiceStartMode.Automatic => "auto",
        ServiceStartMode.Manual => "demand",
        ServiceStartMode.Disabled => "disabled",
        ServiceStartMode.Boot => "boot",
        ServiceStartMode.System => "system",
        _ => "unknown",
    };

    private static int? ExtractWin32ErrorCode(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is Win32Exception w32)
            {
                return w32.NativeErrorCode;
            }
        }

        return null;
    }

    private static HardwareResult MapServiceException(Exception ex, string prefix)
    {
        if (ex is global::System.ServiceProcess.TimeoutException)
        {
            return HardwareResult.Fail(HardwareStatus.TransportError, $"{prefix}: timed out waiting for service transition.");
        }

        int? errorCode = ExtractWin32ErrorCode(ex);
        if (errorCode == Win32ErrorAccessDenied || ex is UnauthorizedAccessException)
        {
            return HardwareResult.Fail(HardwareStatus.AccessDenied, $"{prefix}: {ex.Message}");
        }

        if (errorCode == Win32ErrorServiceDoesNotExist)
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, $"{prefix}: {ex.Message}");
        }

        return HardwareResult.Fail(HardwareStatus.TransportError, $"{prefix}: {ex.Message}");
    }

    private static string CombineOutput(ProcessRunResult result)
    {
        string stdOut = result.StdOut.Trim();
        string stdErr = result.StdErr.Trim();
        if (string.IsNullOrEmpty(stdErr))
        {
            return stdOut;
        }

        if (string.IsNullOrEmpty(stdOut))
        {
            return stdErr;
        }

        return $"{stdOut} | {stdErr}";
    }

    private static ProcessRunResult RunCommand(string fileName, IReadOnlyList<string> arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            foreach (string arg in arguments)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = new Process { StartInfo = startInfo };
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    stdout.AppendLine(e.Data);
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    stderr.AppendLine(e.Data);
                }
            };

            if (!process.Start())
            {
                return new ProcessRunResult(-1, string.Empty, $"Failed to start {fileName}");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            if (!process.WaitForExit((int)ServiceOperationTimeout.TotalMilliseconds))
            {
                try
                {
                    process.Kill();
                }
                catch
                {
                    // Ignore kill failures on timeout.
                }

                return new ProcessRunResult(-1, stdout.ToString(), $"{fileName} timed out.");
            }

            // Ensure async stdout/stderr callbacks have flushed.
            process.WaitForExit();
            return new ProcessRunResult(process.ExitCode, stdout.ToString(), stderr.ToString());
        }
        catch (Exception ex)
        {
            return new ProcessRunResult(-1, string.Empty, ex.Message);
        }
    }

    private readonly record struct ProcessRunResult(int ExitCode, string StdOut, string StdErr);
}
