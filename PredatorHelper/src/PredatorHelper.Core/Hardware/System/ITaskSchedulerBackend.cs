namespace PredatorHelper.Core.Hardware.System;

public sealed record LogonTaskDefinition(
    string TaskPath,
    string ExecutablePath,
    string Arguments,
    bool RunHighestLevel);

public interface ITaskSchedulerBackend
{
    HardwareResult<bool> TaskExists(string taskPath);
    HardwareResult RegisterLogonTask(LogonTaskDefinition definition);
    HardwareResult DeleteTask(string taskPath);
}
