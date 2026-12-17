using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;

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
        ProcessRunResult result = RunCommand(ServiceControlExePath, ["config", serviceName, "start=", normalized]);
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

        try
        {
            return WithScheduledTask(taskName, static task => (bool)task.Enabled);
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

        try
        {
            WithScheduledTask(taskName, task =>
            {
                task.Enabled = enabled;
                return true;
            });
            return HardwareResult.Ok();
        }
        catch (Exception ex)
        {
            return MapScheduledTaskException(ex, taskName);
        }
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
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, ex.Message);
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

    public HardwareResult RegisterKernelDriverService(string serviceName, string driverPath)
    {
        if (string.IsNullOrWhiteSpace(serviceName) || string.IsNullOrWhiteSpace(driverPath))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Service name and driver path are required.");
        }

        string fullDriverPath;
        try
        {
            fullDriverPath = Path.GetFullPath(driverPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, ex.Message);
        }

        if (!File.Exists(fullDriverPath))
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, $"Driver file not found: {fullDriverPath}");
        }

        const uint ScManagerAccess = 0x0003; // SC_MANAGER_CONNECT | SC_MANAGER_CREATE_SERVICE
        const uint ServiceAllAccess = 0xF01FF;
        const uint ServiceKernelDriver = 0x00000001;
        const uint ServiceAutoStart = 0x00000002;
        const uint ServiceErrorNormal = 0x00000001;
        const int ErrorServiceExists = 1073;

        nint scm = ScmNative.OpenSCManagerW(null, null, ScManagerAccess);
        if (scm == 0)
        {
            int err = Marshal.GetLastWin32Error();
            return err == Win32ErrorAccessDenied
                ? HardwareResult.Fail(HardwareStatus.AccessDenied, $"Access denied opening Service Control Manager (Win32 {err}).")
                : HardwareResult.Fail(HardwareStatus.Unavailable, $"OpenSCManagerW failed (Win32 {err}).");
        }

        nint service = 0;
        try
        {
            service = ScmNative.CreateServiceW(
                scm,
                serviceName,
                serviceName,
                ServiceAllAccess,
                ServiceKernelDriver,
                ServiceAutoStart,
                ServiceErrorNormal,
                fullDriverPath,
                null,
                nint.Zero,
                null,
                null,
                null);

            if (service == 0)
            {
                int createErr = Marshal.GetLastWin32Error();
                if (createErr == Win32ErrorAccessDenied)
                {
                    return HardwareResult.Fail(HardwareStatus.AccessDenied, $"Access denied creating driver service '{serviceName}'.");
                }

                if (createErr != ErrorServiceExists)
                {
                    return HardwareResult.Fail(HardwareStatus.TransportError, $"CreateServiceW failed for '{serviceName}' (Win32 {createErr}).");
                }

                service = ScmNative.OpenServiceW(scm, serviceName, ServiceAllAccess);
                if (service == 0)
                {
                    int openErr = Marshal.GetLastWin32Error();
                    return openErr == Win32ErrorAccessDenied
                        ? HardwareResult.Fail(HardwareStatus.AccessDenied, $"Access denied opening driver service '{serviceName}'.")
                        : HardwareResult.Fail(HardwareStatus.Unavailable, $"OpenServiceW failed for '{serviceName}' (Win32 {openErr}).");
                }

                if (!ScmNative.ChangeServiceConfigW(
                        service,
                        ServiceKernelDriver,
                        ServiceAutoStart,
                        ServiceErrorNormal,
                        fullDriverPath,
                        null,
                        nint.Zero,
                        null,
                        null,
                        null,
                        null))
                {
                    int cfgErr = Marshal.GetLastWin32Error();
                    return cfgErr == Win32ErrorAccessDenied
                        ? HardwareResult.Fail(HardwareStatus.AccessDenied, $"Access denied configuring driver service '{serviceName}'.")
                        : HardwareResult.Fail(HardwareStatus.TransportError, $"ChangeServiceConfigW failed for '{serviceName}' (Win32 {cfgErr}).");
                }
            }
        }
        finally
        {
            if (service != 0)
            {
                _ = ScmNative.CloseServiceHandle(service);
            }

            _ = ScmNative.CloseServiceHandle(scm);
        }

        return StartService(serviceName);
    }

    private static partial class ScmNative
    {
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern nint OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern nint CreateServiceW(
            nint hSCManager,
            string lpServiceName,
            string lpDisplayName,
            uint dwDesiredAccess,
            uint dwServiceType,
            uint dwStartType,
            uint dwErrorControl,
            string lpBinaryPathName,
            string? lpLoadOrderGroup,
            nint lpdwTagId,
            string? lpDependencies,
            string? lpServiceStartName,
            string? lpPassword);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern nint OpenServiceW(nint hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool ChangeServiceConfigW(
            nint hService,
            uint dwServiceType,
            uint dwStartType,
            uint dwErrorControl,
            string? lpBinaryPathName,
            string? lpLoadOrderGroup,
            nint lpdwTagId,
            string? lpDependencies,
            string? lpServiceStartName,
            string? lpPassword,
            string? lpDisplayName);

        [DllImport("advapi32.dll", SetLastError = true)]
        internal static extern bool CloseServiceHandle(nint hSCObject);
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

    private static T WithScheduledTask<T>(string taskName, Func<dynamic, T> action)
    {
        Type? schedulerType = Type.GetTypeFromProgID("Schedule.Service");
        if (schedulerType is null)
        {
            throw new PlatformNotSupportedException("Task Scheduler COM class 'Schedule.Service' is unavailable.");
        }

        object? serviceObj = null;
        object? rootFolderObj = null;
        object? taskObj = null;

        try
        {
            serviceObj = Activator.CreateInstance(schedulerType)
                ?? throw new COMException("Failed to instantiate 'Schedule.Service'.");
            dynamic service = serviceObj;
            service.Connect();

            rootFolderObj = service.GetFolder(@"\");
            if (rootFolderObj is null)
            {
                throw new DirectoryNotFoundException(@"Root Task Scheduler folder '\' was not found.");
            }

            dynamic rootFolder = rootFolderObj;
            taskObj = rootFolder.GetTask(taskName);
            if (taskObj is null)
            {
                throw new FileNotFoundException($"Scheduled task '{taskName}' was not found.");
            }

            dynamic task = taskObj;
            return action(task);
        }
        finally
        {
            ReleaseComObject(taskObj);
            ReleaseComObject(rootFolderObj);
            ReleaseComObject(serviceObj);
        }
    }

    private static void ReleaseComObject(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            Marshal.FinalReleaseComObject(comObject);
        }
    }

    private static HardwareResult MapScheduledTaskException(Exception ex, string taskName)
    {
        Exception actual = ex;
        while (actual is TargetInvocationException tie && tie.InnerException is not null)
        {
            actual = tie.InnerException;
        }

        const int hresultAccessDenied = unchecked((int)0x80070005);
        const int hresultFileNotFound = unchecked((int)0x80070002);
        const int hresultPathNotFound = unchecked((int)0x80070003);
        const int hresultInvalidArg = unchecked((int)0x80070057);

        if (actual is UnauthorizedAccessException ||
            (actual is COMException cexDenied && cexDenied.HResult == hresultAccessDenied))
        {
            return HardwareResult.Fail(
                HardwareStatus.AccessDenied,
                $"Access denied changing scheduled task '{taskName}': {actual.Message}");
        }

        if (actual is FileNotFoundException or DirectoryNotFoundException ||
            (actual is COMException cexMissing &&
             (cexMissing.HResult == hresultFileNotFound || cexMissing.HResult == hresultPathNotFound)))
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                $"Scheduled task '{taskName}' not found: {actual.Message}");
        }

        if (actual is PlatformNotSupportedException)
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, actual.Message);
        }

        if (actual is ArgumentException ||
            (actual is COMException cexArg && cexArg.HResult == hresultInvalidArg))
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"Invalid scheduled task name '{taskName}': {actual.Message}");
        }

        return HardwareResult.Fail(
            HardwareStatus.TransportError,
            $"Failed changing scheduled task '{taskName}': {actual.Message}");
    }

    /// <summary>
    /// The full path, because a bare "sc.exe" is looked up in the app's folder and the current folder
    /// before System32, and this runs as administrator.
    /// </summary>
    internal static string ServiceControlExePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "sc.exe");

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
            var outputGate = new object();

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (outputGate)
                    {
                        stdout.AppendLine(e.Data);
                    }
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (outputGate)
                    {
                        stderr.AppendLine(e.Data);
                    }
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

                try
                {
                    process.CancelOutputRead();
                }
                catch
                {
                    // Ignore if async read already stopped.
                }

                try
                {
                    process.CancelErrorRead();
                }
                catch
                {
                    // Ignore if async read already stopped.
                }

                string timedOutStdOut;
                lock (outputGate)
                {
                    timedOutStdOut = stdout.ToString();
                }

                return new ProcessRunResult(-1, timedOutStdOut, $"{fileName} timed out.");
            }

            // Ensure async stdout/stderr callbacks have flushed.
            process.WaitForExit();
            lock (outputGate)
            {
                return new ProcessRunResult(process.ExitCode, stdout.ToString(), stderr.ToString());
            }
        }
        catch (Exception ex)
        {
            return new ProcessRunResult(-1, string.Empty, ex.Message);
        }
    }

    private readonly record struct ProcessRunResult(int ExitCode, string StdOut, string StdErr);
}
