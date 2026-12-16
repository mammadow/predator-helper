namespace PredatorHelper.Core.Hardware.System;

public sealed record LogonTaskDefinition(
    string TaskPath,
    string ExecutablePath,
    string Arguments,
    bool RunHighestLevel);

/// <summary>The program a registered task starts: its first Exec action.</summary>
public sealed record LogonTaskAction(string ExecutablePath, string Arguments);

public interface ITaskSchedulerBackend
{
    HardwareResult<bool> TaskExists(string taskPath);

    /// <summary>The task's first Exec action; <c>Ok(null)</c> when the task doesn't exist or has none.</summary>
    HardwareResult<LogonTaskAction?> GetTaskAction(string taskPath);

    HardwareResult RegisterLogonTask(LogonTaskDefinition definition);
    HardwareResult DeleteTask(string taskPath);
}
