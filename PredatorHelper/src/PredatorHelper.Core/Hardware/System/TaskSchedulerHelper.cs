namespace PredatorHelper.Core.Hardware.System;

public sealed class TaskSchedulerHelper
{
    public const string DefaultTaskPath = @"\PredatorHelper\PredatorHelperAutoStart";

    /// <summary>
    /// Native program shipped next to PredatorHelper.exe. The logon task runs it instead of the app: it
    /// starts the app without the user's .NET environment variables (DOTNET_STARTUP_HOOKS,
    /// CORECLR_PROFILER_PATH, ...), which would otherwise load code into the elevated process.
    /// </summary>
    public const string LauncherFileName = "PredatorHelperLauncher.exe";

    private readonly ITaskSchedulerBackend _backend;
    private readonly string _taskPath;
    private readonly Func<string, bool> _fileExists;

    public TaskSchedulerHelper()
        : this(new ComTaskSchedulerBackend(), DefaultTaskPath, File.Exists)
    {
    }

    public TaskSchedulerHelper(ITaskSchedulerBackend backend, string taskPath = DefaultTaskPath)
        : this(backend, taskPath, File.Exists)
    {
    }

    internal TaskSchedulerHelper(
        ITaskSchedulerBackend backend,
        string taskPath,
        Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskPath);
        ArgumentNullException.ThrowIfNull(fileExists);

        _backend = backend;
        _taskPath = taskPath;
        _fileExists = fileExists;
    }

    public HardwareResult<bool> IsAutoStartEnabled() =>
        _backend.TaskExists(_taskPath);

    public HardwareResult EnableAutoStart(string executablePath, string arguments = "--minimized")
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                "Executable path cannot be empty.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(executablePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"Invalid executable path '{executablePath}': {ex.Message}");
        }

        if (!_fileExists(fullPath))
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                $"Executable not found at '{fullPath}'.");
        }

        return Register(LaunchTargetFor(fullPath), arguments ?? string.Empty);
    }

    /// <summary>
    /// The program the task should start for <paramref name="fullExecutablePath"/>: the launcher next
    /// to it, or the exe itself when there is no launcher (a local build that didn't make one).
    /// </summary>
    public string LaunchTargetFor(string fullExecutablePath)
    {
        string? directory = Path.GetDirectoryName(fullExecutablePath);
        if (directory is null)
        {
            return fullExecutablePath;
        }

        string launcher = Path.Combine(directory, LauncherFileName);
        return _fileExists(launcher) ? launcher : fullExecutablePath;
    }

    /// <summary>
    /// Versions before the launcher registered PredatorHelper.exe itself. If the task still starts this
    /// copy's exe and the launcher is next to it, re-registers the task to start the launcher with the
    /// same arguments. Tasks that start anything else are left alone, so running a second copy from
    /// another folder never moves Start with Windows to that folder. Returns true if it changed the task.
    /// </summary>
    public HardwareResult<bool> MoveAutoStartToLauncher(string executablePath)
    {
        if (!TryGetFullPath(executablePath, out string fullPath))
        {
            return HardwareResult<bool>.Fail(HardwareStatus.InvalidArgument, $"Invalid executable path '{executablePath}'.");
        }

        string launcher = LaunchTargetFor(fullPath);
        if (string.Equals(launcher, fullPath, StringComparison.OrdinalIgnoreCase))
        {
            return HardwareResult<bool>.Ok(false);
        }

        HardwareResult<LogonTaskAction?> current = _backend.GetTaskAction(_taskPath);
        if (!current.IsOk)
        {
            return HardwareResult<bool>.Fail(current.Status, current.Message, current.FirmwareCode);
        }

        if (current.Value is not { } action
            || !TryGetFullPath(action.ExecutablePath, out string registered)
            || !string.Equals(registered, fullPath, StringComparison.OrdinalIgnoreCase))
        {
            return HardwareResult<bool>.Ok(false);
        }

        HardwareResult moved = Register(launcher, action.Arguments);
        return moved.IsOk
            ? HardwareResult<bool>.Ok(true)
            : HardwareResult<bool>.Fail(moved.Status, moved.Message, moved.FirmwareCode);
    }

    private HardwareResult Register(string executablePath, string arguments) =>
        _backend.RegisterLogonTask(new LogonTaskDefinition(
            TaskPath: _taskPath,
            ExecutablePath: executablePath,
            Arguments: arguments,
            RunHighestLevel: true));

    private static bool TryGetFullPath(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            fullPath = Path.GetFullPath(path);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public HardwareResult DisableAutoStart()
    {
        HardwareResult result = _backend.DeleteTask(_taskPath);
        if (result.Status == HardwareStatus.Unavailable)
        {
            return HardwareResult.Ok();
        }

        return result;
    }
}
