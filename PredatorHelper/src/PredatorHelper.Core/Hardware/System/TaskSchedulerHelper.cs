namespace PredatorHelper.Core.Hardware.System;

public sealed class TaskSchedulerHelper
{
    public const string DefaultTaskPath = @"\PredatorHelper\PredatorHelperAutoStart";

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

        var definition = new LogonTaskDefinition(
            TaskPath: _taskPath,
            ExecutablePath: fullPath,
            Arguments: arguments ?? string.Empty,
            RunHighestLevel: true);

        return _backend.RegisterLogonTask(definition);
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
