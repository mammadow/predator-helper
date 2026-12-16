using System.Reflection;
using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;

namespace PredatorHelper.Core.Hardware.System;

public sealed class ComTaskSchedulerBackend : ITaskSchedulerBackend
{
    private const string ScheduleServiceProgId = "Schedule.Service";
    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonInteractiveToken = 3;
    private const int TaskRunLevelLua = 0;
    private const int TaskRunLevelHighest = 1;
    private const int TaskTriggerLogon = 9;
    private const int TaskActionExec = 0;

    private const int HResultAccessDenied = unchecked((int)0x80070005);
    private const int HResultFileNotFound = unchecked((int)0x80070002);
    private const int HResultPathNotFound = unchecked((int)0x80070003);
    private const int HResultInvalidArgument = unchecked((int)0x80070057);
    private const int HResultAlreadyExists = unchecked((int)0x800700B7);

    private static readonly char[] InvalidSegmentChars = Path.GetInvalidFileNameChars();
    private static readonly XNamespace TaskXmlNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private readonly Func<object?> _serviceFactory;
    private readonly Func<object, bool> _isComObject;
    private readonly Action<object> _finalReleaseComObject;

    public ComTaskSchedulerBackend()
        : this(
            CreateDefaultComService,
            Marshal.IsComObject,
            static obj => Marshal.FinalReleaseComObject(obj))
    {
    }

    internal ComTaskSchedulerBackend(
        Func<object?> serviceFactory,
        Func<object, bool> isComObject,
        Action<object> finalReleaseComObject)
    {
        ArgumentNullException.ThrowIfNull(serviceFactory);
        ArgumentNullException.ThrowIfNull(isComObject);
        ArgumentNullException.ThrowIfNull(finalReleaseComObject);

        _serviceFactory = serviceFactory;
        _isComObject = isComObject;
        _finalReleaseComObject = finalReleaseComObject;
    }

    public HardwareResult<bool> TaskExists(string taskPath)
    {
        return WithTargetFolder(
            taskPath,
            operation: $"query scheduled task '{taskPath}'",
            createMissingFolders: false,
            treatNotFoundAsOkFalse: true,
            action: (_, targetFolder, taskName) =>
            {
                object? taskObj = null;
                try
                {
                    taskObj = targetFolder.GetTask(taskName);
                    return taskObj is not null;
                }
                finally
                {
                    ReleaseComObject(taskObj);
                }
            });
    }

    public HardwareResult<LogonTaskAction?> GetTaskAction(string taskPath)
    {
        LogonTaskAction? found = null;
        HardwareResult<bool> result = WithTargetFolder(
            taskPath,
            operation: $"read scheduled task '{taskPath}'",
            createMissingFolders: false,
            treatNotFoundAsOkFalse: true,
            action: (_, targetFolder, taskName) =>
            {
                object? taskObj = null;
                try
                {
                    taskObj = targetFolder.GetTask(taskName);
                    if (taskObj is null)
                    {
                        return false;
                    }

                    // The task's XML has the actions without walking the 1-based COM action collection.
                    dynamic task = taskObj;
                    string? xml = task.Xml;
                    found = ParseFirstExecAction(xml);
                    return found is not null;
                }
                finally
                {
                    ReleaseComObject(taskObj);
                }
            });

        return result.IsOk
            ? HardwareResult<LogonTaskAction?>.Ok(found)
            : HardwareResult<LogonTaskAction?>.Fail(result.Status, result.Message, result.FirmwareCode);
    }

    /// <summary>First <c>&lt;Exec&gt;</c> action in a task's XML, or null if it has none or the XML is unreadable.</summary>
    internal static LogonTaskAction? ParseFirstExecAction(string? taskXml)
    {
        if (string.IsNullOrWhiteSpace(taskXml))
        {
            return null;
        }

        XElement? exec;
        try
        {
            exec = XDocument.Parse(taskXml).Root?.Element(TaskXmlNamespace + "Actions")?.Element(TaskXmlNamespace + "Exec");
        }
        catch (XmlException)
        {
            return null;
        }

        string? command = exec?.Element(TaskXmlNamespace + "Command")?.Value.Trim().Trim('"');
        if (exec is null || string.IsNullOrEmpty(command))
        {
            return null;
        }

        return new LogonTaskAction(command, exec.Element(TaskXmlNamespace + "Arguments")?.Value ?? string.Empty);
    }

    public HardwareResult RegisterLogonTask(LogonTaskDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        if (string.IsNullOrWhiteSpace(definition.ExecutablePath))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Executable path cannot be empty.");
        }

        string fullPath;
        string? workingDirectory;
        try
        {
            fullPath = Path.GetFullPath(definition.ExecutablePath);
            workingDirectory = Path.GetDirectoryName(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"Invalid executable path '{definition.ExecutablePath}': {ex.Message}");
        }

        HardwareResult<bool> result = WithTargetFolder(
            definition.TaskPath,
            operation: $"register scheduled task '{definition.TaskPath}'",
            createMissingFolders: true,
            treatNotFoundAsOkFalse: false,
            action: (service, targetFolder, taskName) =>
            {
                object? taskDefObj = null;
                object? settingsObj = null;
                object? principalObj = null;
                object? triggersObj = null;
                object? triggerObj = null;
                object? actionsObj = null;
                object? actionObj = null;
                object? registeredTaskObj = null;

                try
                {
                    taskDefObj = service.NewTask(0)
                        ?? throw new COMException("Schedule.Service.NewTask returned null.");
                    dynamic taskDef = taskDefObj;

                    settingsObj = taskDef.Settings;
                    dynamic settings = settingsObj;
                    settings.Enabled = true;
                    settings.DisallowStartIfOnBatteries = false;
                    settings.StopIfGoingOnBatteries = false;
                    settings.ExecutionTimeLimit = "PT0S";

                    principalObj = taskDef.Principal;
                    dynamic principal = principalObj;
                    principal.LogonType = TaskLogonInteractiveToken;
                    principal.RunLevel = definition.RunHighestLevel ? TaskRunLevelHighest : TaskRunLevelLua;

                    triggersObj = taskDef.Triggers;
                    dynamic triggers = triggersObj;
                    triggerObj = triggers.Create(TaskTriggerLogon);
                    dynamic trigger = triggerObj;
                    trigger.Enabled = true;

                    actionsObj = taskDef.Actions;
                    dynamic actions = actionsObj;
                    actionObj = actions.Create(TaskActionExec);
                    dynamic action = actionObj;
                    action.Path = fullPath;
                    action.Arguments = definition.Arguments ?? string.Empty;

                    if (!string.IsNullOrWhiteSpace(workingDirectory))
                    {
                        action.WorkingDirectory = workingDirectory;
                    }

                    registeredTaskObj = targetFolder.RegisterTaskDefinition(
                        taskName,
                        taskDef,
                        TaskCreateOrUpdate,
                        null,
                        null,
                        TaskLogonInteractiveToken,
                        null);

                    return true;
                }
                finally
                {
                    ReleaseComObject(registeredTaskObj);
                    ReleaseComObject(actionObj);
                    ReleaseComObject(actionsObj);
                    ReleaseComObject(triggerObj);
                    ReleaseComObject(triggersObj);
                    ReleaseComObject(principalObj);
                    ReleaseComObject(settingsObj);
                    ReleaseComObject(taskDefObj);
                }
            });

        return result.IsOk
            ? HardwareResult.Ok()
            : HardwareResult.Fail(result.Status, result.Message, result.FirmwareCode);
    }

    public HardwareResult DeleteTask(string taskPath)
    {
        HardwareResult<bool> result = WithTargetFolder(
            taskPath,
            operation: $"delete scheduled task '{taskPath}'",
            createMissingFolders: false,
            treatNotFoundAsOkFalse: false,
            action: (_, targetFolder, taskName) =>
            {
                targetFolder.DeleteTask(taskName, 0);
                return true;
            });

        return result.IsOk
            ? HardwareResult.Ok()
            : HardwareResult.Fail(result.Status, result.Message, result.FirmwareCode);
    }

    private HardwareResult<bool> WithTargetFolder(
        string taskPath,
        string operation,
        bool createMissingFolders,
        bool treatNotFoundAsOkFalse,
        Func<dynamic, dynamic, string, bool> action)
    {
        if (!TryParseTaskPath(taskPath, out string[] folderSegments, out string taskName, out string parseError))
        {
            return HardwareResult<bool>.Fail(HardwareStatus.InvalidArgument, parseError);
        }

        object? serviceObj = null;
        object? rootFolderObj = null;
        var folderChain = new List<object>();

        try
        {
            serviceObj = CreateServiceInstance();
            dynamic service = serviceObj;
            service.Connect();

            rootFolderObj = service.GetFolder(@"\")
                ?? throw new DirectoryNotFoundException(@"Root Task Scheduler folder '\' was not found.");

            dynamic currentFolder = rootFolderObj;
            foreach (string segment in folderSegments)
            {
                object? nextFolder = createMissingFolders
                    ? GetOrCreateFolder(currentFolder, segment)
                    : currentFolder.GetFolder(segment);

                if (nextFolder is null)
                {
                    throw new DirectoryNotFoundException($"Task Scheduler folder '{segment}' was not found.");
                }

                folderChain.Add(nextFolder);
                currentFolder = nextFolder;
            }

            bool value = action(service, currentFolder, taskName);
            return HardwareResult<bool>.Ok(value);
        }
        catch (Exception ex) when (treatNotFoundAsOkFalse && IsNotFoundException(ex))
        {
            return HardwareResult<bool>.Ok(false);
        }
        catch (Exception ex)
        {
            HardwareResult mapped = MapComException(ex, operation);
            return HardwareResult<bool>.Fail(mapped.Status, mapped.Message, mapped.FirmwareCode);
        }
        finally
        {
            ReleaseFolderChain(folderChain);
            ReleaseComObject(rootFolderObj);
            ReleaseComObject(serviceObj);
        }
    }

    private object CreateServiceInstance()
    {
        return _serviceFactory()
            ?? throw new PlatformNotSupportedException($"Task Scheduler COM class '{ScheduleServiceProgId}' is unavailable.");
    }

    private static object CreateDefaultComService()
    {
        Type? schedulerType = Type.GetTypeFromProgID(ScheduleServiceProgId);
        if (schedulerType is null)
        {
            throw new PlatformNotSupportedException($"Task Scheduler COM class '{ScheduleServiceProgId}' is unavailable.");
        }

        return Activator.CreateInstance(schedulerType)
            ?? throw new COMException($"Failed to instantiate '{ScheduleServiceProgId}'.");
    }

    private static object? GetOrCreateFolder(dynamic parentFolder, string segment)
    {
        try
        {
            return parentFolder.GetFolder(segment);
        }
        catch (Exception ex) when (IsNotFoundException(ex))
        {
            try
            {
                return parentFolder.CreateFolder(segment, null);
            }
            catch (Exception createEx) when (IsAlreadyExistsException(createEx))
            {
                return parentFolder.GetFolder(segment);
            }
        }
    }

    private void ReleaseFolderChain(List<object> folderChain)
    {
        for (int i = folderChain.Count - 1; i >= 0; i--)
        {
            ReleaseComObject(folderChain[i]);
        }
    }

    private void ReleaseComObject(object? comObject)
    {
        if (comObject is null)
        {
            return;
        }

        try
        {
            if (_isComObject(comObject))
            {
                _finalReleaseComObject(comObject);
            }
        }
        catch
        {
            // Keep releasing remaining COM objects if one FinalReleaseComObject call fails.
        }
    }

    private static bool TryParseTaskPath(
        string? taskPath,
        out string[] folderSegments,
        out string taskName,
        out string error)
    {
        folderSegments = [];
        taskName = string.Empty;

        if (string.IsNullOrWhiteSpace(taskPath))
        {
            error = "Task path cannot be empty.";
            return false;
        }

        string trimmed = taskPath.Trim();
        if (trimmed.Contains('/', StringComparison.Ordinal))
        {
            error = $"Task path '{taskPath}' must use backslash separators.";
            return false;
        }

        if (trimmed.StartsWith('\\'))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.Length == 0 || trimmed.EndsWith('\\'))
        {
            error = $"Task path '{taskPath}' must end with a non-empty task name.";
            return false;
        }

        string[] segments = trimmed.Split('\\', StringSplitOptions.None);
        for (int i = 0; i < segments.Length; i++)
        {
            string segment = segments[i];
            if (string.IsNullOrWhiteSpace(segment) ||
                segment == "." ||
                segment == ".." ||
                segment.IndexOfAny(InvalidSegmentChars) >= 0)
            {
                error = $"Task path '{taskPath}' contains an invalid path segment '{segment}'.";
                return false;
            }
        }

        taskName = segments[^1];
        folderSegments = segments.Length > 1 ? segments[..^1] : [];
        error = string.Empty;
        return true;
    }

    private static Exception UnwrapException(Exception ex)
    {
        Exception current = ex;
        while (current is TargetInvocationException tie && tie.InnerException is not null)
        {
            current = tie.InnerException;
        }

        return current;
    }

    private static bool IsNotFoundException(Exception ex)
    {
        Exception actual = UnwrapException(ex);
        return actual is FileNotFoundException or DirectoryNotFoundException ||
               (actual is COMException cex &&
                (cex.HResult == HResultFileNotFound || cex.HResult == HResultPathNotFound));
    }

    private static bool IsAlreadyExistsException(Exception ex)
    {
        Exception actual = UnwrapException(ex);
        return actual is COMException cex && cex.HResult == HResultAlreadyExists;
    }

    private static HardwareResult MapComException(Exception ex, string operation)
    {
        Exception actual = UnwrapException(ex);

        if (actual is UnauthorizedAccessException ||
            (actual is COMException cexDenied && cexDenied.HResult == HResultAccessDenied))
        {
            return HardwareResult.Fail(
                HardwareStatus.AccessDenied,
                $"Access denied attempting to {operation}: {actual.Message}",
                unchecked((uint)HResultAccessDenied));
        }

        if (actual is FileNotFoundException or DirectoryNotFoundException ||
            (actual is COMException cexMissing &&
             (cexMissing.HResult == HResultFileNotFound || cexMissing.HResult == HResultPathNotFound)))
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                $"Scheduled task target not found while attempting to {operation}: {actual.Message}",
                unchecked((uint)actual.HResult));
        }

        if (actual is PlatformNotSupportedException)
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, actual.Message);
        }

        if (actual is ArgumentException ||
            (actual is COMException cexArg && cexArg.HResult == HResultInvalidArgument))
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"Invalid argument attempting to {operation}: {actual.Message}",
                unchecked((uint)actual.HResult));
        }

        return HardwareResult.Fail(
            HardwareStatus.TransportError,
            $"Failed to {operation}: {actual.Message}",
            unchecked((uint)actual.HResult));
    }
}
