using System.Reflection;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;
using PredatorHelper.Core.Services;
using PredatorHelper.Core.Services.Rgb;

namespace PredatorHelper.Tests.Services;

public sealed class TaskSchedulerAndIntegrationTests : IDisposable
{
    private readonly string _tempDir;

    public TaskSchedulerAndIntegrationTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "PredatorHelperTask7Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private string CreateDummyExecutable(string fileName = "PredatorHelper.App.exe")
    {
        string path = Path.Combine(_tempDir, fileName);
        File.WriteAllText(path, "dummy-pe");
        return path;
    }

    // -------------------------------------------------------------------------
    // Fake ITaskSchedulerBackend for TaskSchedulerHelper unit tests
    // -------------------------------------------------------------------------

    private sealed class FakeTaskSchedulerBackend : ITaskSchedulerBackend
    {
        private readonly Dictionary<string, LogonTaskDefinition> _tasks = new(StringComparer.OrdinalIgnoreCase);

        public List<string> TaskExistsCalls { get; } = [];
        public List<LogonTaskDefinition> RegisterCalls { get; } = [];
        public List<string> DeleteCalls { get; } = [];

        public HardwareResult<bool>? TaskExistsOverride { get; set; }
        public HardwareResult<LogonTaskAction?>? GetActionOverride { get; set; }
        public HardwareResult? RegisterOverride { get; set; }
        public HardwareResult? DeleteOverride { get; set; }

        public HardwareResult<LogonTaskAction?> GetTaskAction(string taskPath)
        {
            if (GetActionOverride.HasValue)
            {
                return GetActionOverride.Value;
            }

            return HardwareResult<LogonTaskAction?>.Ok(
                _tasks.TryGetValue(taskPath, out LogonTaskDefinition? task) ? new LogonTaskAction(task.ExecutablePath, task.Arguments) : null);
        }

        public HardwareResult<bool> TaskExists(string taskPath)
        {
            TaskExistsCalls.Add(taskPath);
            if (TaskExistsOverride.HasValue)
            {
                return TaskExistsOverride.Value;
            }

            return HardwareResult<bool>.Ok(_tasks.ContainsKey(taskPath));
        }

        public HardwareResult RegisterLogonTask(LogonTaskDefinition definition)
        {
            RegisterCalls.Add(definition);
            if (RegisterOverride.HasValue)
            {
                return RegisterOverride.Value;
            }

            _tasks[definition.TaskPath] = definition;
            return HardwareResult.Ok();
        }

        public HardwareResult DeleteTask(string taskPath)
        {
            DeleteCalls.Add(taskPath);
            if (DeleteOverride.HasValue)
            {
                return DeleteOverride.Value;
            }

            if (!_tasks.Remove(taskPath))
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, $"Scheduled task '{taskPath}' does not exist.");
            }

            return HardwareResult.Ok();
        }
    }

    // -------------------------------------------------------------------------
    // Public fake COM graph so dynamic binder in PredatorHelper.Core can invoke it
    // -------------------------------------------------------------------------

    public abstract class FakeComObjectBase
    {
        public string Role { get; }

        protected FakeComObjectBase(string role)
        {
            Role = role;
        }
    }

    public sealed class FakeScheduleService : FakeComObjectBase
    {
        public FakeScheduleService() : base("service")
        {
            RootFolder = new FakeTaskFolder(@"\");
        }

        public FakeTaskFolder RootFolder { get; }
        public bool Connected { get; private set; }
        public Exception? ConnectException { get; set; }
        public Exception? GetRootFolderException { get; set; }
        public Exception? NewTaskException { get; set; }
        public List<FakeTaskDefinition> CreatedDefinitions { get; } = [];

        public void Connect()
        {
            if (ConnectException is not null)
            {
                throw ConnectException;
            }

            Connected = true;
        }

        public FakeTaskFolder GetFolder(string path)
        {
            if (GetRootFolderException is not null)
            {
                throw GetRootFolderException;
            }

            if (string.Equals(path, @"\", StringComparison.Ordinal))
            {
                return RootFolder;
            }

            throw new COMException($"Folder '{path}' not found.", unchecked((int)0x80070003));
        }

        public FakeTaskDefinition NewTask(int flags)
        {
            if (NewTaskException is not null)
            {
                throw NewTaskException;
            }

            var def = new FakeTaskDefinition();
            CreatedDefinitions.Add(def);
            return def;
        }
    }

    public sealed class FakeTaskFolder : FakeComObjectBase
    {
        public FakeTaskFolder(string name) : base($"folder:{name}")
        {
            Name = name;
        }

        public string Name { get; }
        public Dictionary<string, FakeTaskFolder> SubFolders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, (FakeTaskDefinition Definition, int Flags, int LogonType, FakeRegisteredTask Task)> Tasks { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public List<string> CreatedFolderNames { get; } = [];
        public Exception? GetFolderException { get; set; }
        public Exception? CreateFolderException { get; set; }
        public Func<string, object?, FakeTaskFolder>? CreateFolderHandler { get; set; }
        public Exception? GetTaskException { get; set; }
        public Exception? RegisterException { get; set; }
        public Exception? DeleteException { get; set; }

        public FakeTaskFolder GetFolder(string name)
        {
            if (GetFolderException is not null)
            {
                throw GetFolderException;
            }

            if (SubFolders.TryGetValue(name, out FakeTaskFolder? folder))
            {
                return folder;
            }

            throw new COMException($"Folder '{name}' not found.", unchecked((int)0x80070002));
        }

        public FakeTaskFolder CreateFolder(string name, object? sddl)
        {
            if (CreateFolderHandler is not null)
            {
                return CreateFolderHandler(name, sddl);
            }

            if (CreateFolderException is not null)
            {
                throw CreateFolderException;
            }

            if (SubFolders.ContainsKey(name))
            {
                throw new COMException($"Folder '{name}' already exists.", unchecked((int)0x800700B7));
            }

            var folder = new FakeTaskFolder(name);
            SubFolders[name] = folder;
            CreatedFolderNames.Add(name);
            return folder;
        }

        public FakeRegisteredTask GetTask(string name)
        {
            if (GetTaskException is not null)
            {
                throw GetTaskException;
            }

            if (Tasks.TryGetValue(name, out var entry))
            {
                return entry.Task;
            }

            throw new COMException($"Task '{name}' not found.", unchecked((int)0x80070002));
        }

        public FakeRegisteredTask RegisterTaskDefinition(
            string path,
            FakeTaskDefinition definition,
            int flags,
            object? userId,
            object? password,
            int logonType,
            object? sddl)
        {
            if (RegisterException is not null)
            {
                throw RegisterException;
            }

            var registered = new FakeRegisteredTask(path, definition, flags, userId, password, logonType, sddl);
            Tasks[path] = (definition, flags, logonType, registered);
            return registered;
        }

        public void DeleteTask(string name, int flags)
        {
            if (DeleteException is not null)
            {
                throw DeleteException;
            }

            if (!Tasks.Remove(name))
            {
                throw new COMException($"Task '{name}' not found.", unchecked((int)0x80070002));
            }
        }
    }

    public sealed class FakeTaskDefinition : FakeComObjectBase
    {
        public FakeTaskDefinition() : base("taskDef")
        {
        }

        public FakeTaskSettings Settings { get; } = new();
        public FakeTaskPrincipal Principal { get; } = new();
        public FakeTriggerCollection Triggers { get; } = new();
        public FakeActionCollection Actions { get; } = new();
    }

    public sealed class FakeTaskSettings : FakeComObjectBase
    {
        public FakeTaskSettings() : base("settings")
        {
        }

        public bool Enabled { get; set; }
        public bool DisallowStartIfOnBatteries { get; set; } = true;
        public bool StopIfGoingOnBatteries { get; set; } = true;
        public string ExecutionTimeLimit { get; set; } = "PT72H";
    }

    public sealed class FakeTaskPrincipal : FakeComObjectBase
    {
        public FakeTaskPrincipal() : base("principal")
        {
        }

        public int LogonType { get; set; }
        public int RunLevel { get; set; }
    }

    public sealed class FakeTriggerCollection : FakeComObjectBase
    {
        public FakeTriggerCollection() : base("triggers")
        {
        }

        public List<FakeLogonTrigger> Items { get; } = [];

        public FakeLogonTrigger Create(int type)
        {
            var trigger = new FakeLogonTrigger(type);
            Items.Add(trigger);
            return trigger;
        }
    }

    public sealed class FakeLogonTrigger : FakeComObjectBase
    {
        public FakeLogonTrigger(int type) : base("trigger")
        {
            Type = type;
        }

        public int Type { get; }
        public bool Enabled { get; set; }
    }

    public sealed class FakeActionCollection : FakeComObjectBase
    {
        public FakeActionCollection() : base("actions")
        {
        }

        public List<FakeExecAction> Items { get; } = [];

        public FakeExecAction Create(int type)
        {
            var action = new FakeExecAction(type);
            Items.Add(action);
            return action;
        }
    }

    public sealed class FakeExecAction : FakeComObjectBase
    {
        public FakeExecAction(int type) : base("action")
        {
            Type = type;
        }

        public int Type { get; }
        public string Path { get; set; } = string.Empty;
        public string Arguments { get; set; } = string.Empty;
        public string WorkingDirectory { get; set; } = string.Empty;
    }

    public sealed class FakeRegisteredTask : FakeComObjectBase
    {
        public FakeRegisteredTask(
            string name,
            FakeTaskDefinition definition,
            int flags,
            object? userId,
            object? password,
            int logonType,
            object? sddl)
            : base("registeredTask")
        {
            Name = name;
            Definition = definition;
            Flags = flags;
            UserId = userId;
            Password = password;
            LogonType = logonType;
            Sddl = sddl;
        }

        public string Name { get; }
        public FakeTaskDefinition Definition { get; }

        /// <summary>Like IRegisteredTask.Xml: the definition as Task Scheduler XML (actions only).</summary>
        public string Xml
        {
            get
            {
                XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
                return new XDocument(
                    new XElement(ns + "Task",
                        new XAttribute("version", "1.2"),
                        new XElement(ns + "Actions",
                            Definition.Actions.Items.Select(a => new XElement(ns + "Exec",
                                new XElement(ns + "Command", a.Path),
                                new XElement(ns + "Arguments", a.Arguments),
                                new XElement(ns + "WorkingDirectory", a.WorkingDirectory))))))
                    .ToString();
            }
        }

        public int Flags { get; }
        public object? UserId { get; }
        public object? Password { get; }
        public int LogonType { get; }
        public object? Sddl { get; }
    }

    // -------------------------------------------------------------------------
    // Task 7 Unit Tests: TaskSchedulerHelper & ComTaskSchedulerBackend
    // -------------------------------------------------------------------------

    [Fact]
    public void TaskSchedulerHelper_EnableAndDisable_RegistersHighestLogonTask_AndPropagatesAccessDenied()
    {
        var backend = new FakeTaskSchedulerBackend();
        var helper = new TaskSchedulerHelper(backend);
        string exePath = CreateDummyExecutable("PredatorHelper.exe");

        HardwareResult<bool> initialCheck = helper.IsAutoStartEnabled();
        Assert.True(initialCheck.IsOk);
        Assert.False(initialCheck.Value);

        HardwareResult enableResult = helper.EnableAutoStart(exePath);
        Assert.True(enableResult.IsOk, enableResult.Message);

        LogonTaskDefinition registered = Assert.Single(backend.RegisterCalls);
        Assert.Equal(TaskSchedulerHelper.DefaultTaskPath, registered.TaskPath);
        Assert.Equal(@"\PredatorHelper\PredatorHelperAutoStart", registered.TaskPath);
        Assert.Equal(Path.GetFullPath(exePath), registered.ExecutablePath);
        Assert.Equal("--minimized", registered.Arguments);
        Assert.True(registered.RunHighestLevel);

        HardwareResult<bool> enabledCheck = helper.IsAutoStartEnabled();
        Assert.True(enabledCheck.IsOk);
        Assert.True(enabledCheck.Value);

        HardwareResult disableExisting = helper.DisableAutoStart();
        Assert.True(disableExisting.IsOk, disableExisting.Message);
        Assert.False(helper.IsAutoStartEnabled().Value);

        // Missing task (Unavailable) on DisableAutoStart must be idempotent Ok.
        HardwareResult disableMissing = helper.DisableAutoStart();
        Assert.True(disableMissing.IsOk, disableMissing.Message);

        // 0x80070005 AccessDenied must propagate cleanly on enable, disable, and query.
        backend.RegisterOverride = HardwareResult.Fail(HardwareStatus.AccessDenied, "COM 0x80070005");
        HardwareResult deniedEnable = helper.EnableAutoStart(exePath);
        Assert.Equal(HardwareStatus.AccessDenied, deniedEnable.Status);

        backend.DeleteOverride = HardwareResult.Fail(HardwareStatus.AccessDenied, "COM 0x80070005");
        HardwareResult deniedDisable = helper.DisableAutoStart();
        Assert.Equal(HardwareStatus.AccessDenied, deniedDisable.Status);

        backend.TaskExistsOverride = HardwareResult<bool>.Fail(HardwareStatus.AccessDenied, "COM 0x80070005");
        HardwareResult<bool> deniedQuery = helper.IsAutoStartEnabled();
        Assert.Equal(HardwareStatus.AccessDenied, deniedQuery.Status);
    }

    [Fact]
    public void TaskSchedulerHelper_ValidatesExecutablePath_BeforeCallingBackend()
    {
        var backend = new FakeTaskSchedulerBackend();
        var helper = new TaskSchedulerHelper(backend);

        HardwareResult emptyRes = helper.EnableAutoStart("   ");
        Assert.Equal(HardwareStatus.InvalidArgument, emptyRes.Status);
        Assert.Empty(backend.RegisterCalls);

        string missingExe = Path.Combine(_tempDir, "does-not-exist.exe");
        HardwareResult missingRes = helper.EnableAutoStart(missingExe);
        Assert.Equal(HardwareStatus.Unavailable, missingRes.Status);
        Assert.Empty(backend.RegisterCalls);
    }

    [Fact]
    public void TaskSchedulerHelper_EnableAutoStart_RegistersTheLauncherWhenItIsNextToTheExe()
    {
        var backend = new FakeTaskSchedulerBackend();
        var helper = new TaskSchedulerHelper(backend);
        string exePath = CreateDummyExecutable("PredatorHelper.exe");

        // No launcher (a local build): the task starts the exe itself.
        Assert.True(helper.EnableAutoStart(exePath).IsOk);
        Assert.Equal(Path.GetFullPath(exePath), backend.RegisterCalls[^1].ExecutablePath);

        string launcherPath = CreateDummyExecutable(TaskSchedulerHelper.LauncherFileName);
        HardwareResult result = helper.EnableAutoStart(exePath);

        Assert.True(result.IsOk, result.Message);
        LogonTaskDefinition registered = backend.RegisterCalls[^1];
        Assert.Equal(Path.GetFullPath(launcherPath), registered.ExecutablePath);
        Assert.Equal("--minimized", registered.Arguments);
        Assert.True(registered.RunHighestLevel);
        Assert.Equal(Path.GetFullPath(launcherPath), helper.LaunchTargetFor(Path.GetFullPath(exePath)));
    }

    [Fact]
    public void TaskSchedulerHelper_MoveAutoStartToLauncher_MovesOnlyATaskThatStartsThisExe()
    {
        string exePath = Path.GetFullPath(CreateDummyExecutable("PredatorHelper.exe"));
        string launcherPath = Path.GetFullPath(Path.Combine(_tempDir, TaskSchedulerHelper.LauncherFileName));

        // No launcher next to the exe: nothing to move to, and the task isn't even read.
        var backend = new FakeTaskSchedulerBackend();
        var helper = new TaskSchedulerHelper(backend);
        backend.RegisterLogonTask(new LogonTaskDefinition(TaskSchedulerHelper.DefaultTaskPath, exePath, "--minimized", true));
        backend.GetActionOverride = HardwareResult<LogonTaskAction?>.Fail(HardwareStatus.AccessDenied, "should not be read");
        Assert.Equal(HardwareResult<bool>.Ok(false), helper.MoveAutoStartToLauncher(exePath));
        backend.GetActionOverride = null;

        CreateDummyExecutable(TaskSchedulerHelper.LauncherFileName);

        // An old task for this copy moves to the launcher and keeps its arguments.
        backend.RegisterCalls.Clear();
        backend.RegisterLogonTask(new LogonTaskDefinition(TaskSchedulerHelper.DefaultTaskPath, exePath.ToUpperInvariant(), "--minimized --x", true));
        HardwareResult<bool> moved = helper.MoveAutoStartToLauncher(exePath);
        Assert.True(moved.IsOk, moved.Message);
        Assert.True(moved.Value);
        LogonTaskDefinition registered = backend.RegisterCalls[^1];
        Assert.Equal(launcherPath, registered.ExecutablePath);
        Assert.Equal("--minimized --x", registered.Arguments);
        Assert.True(registered.RunHighestLevel);
        Assert.Equal(TaskSchedulerHelper.DefaultTaskPath, registered.TaskPath);

        // Already on the launcher: left alone.
        backend.RegisterCalls.Clear();
        Assert.Equal(HardwareResult<bool>.Ok(false), helper.MoveAutoStartToLauncher(exePath));
        Assert.Empty(backend.RegisterCalls);

        // A task for another copy (say, one in Program Files while this one runs from Downloads): left alone.
        backend.RegisterLogonTask(new LogonTaskDefinition(TaskSchedulerHelper.DefaultTaskPath, @"C:\Program Files\PredatorHelper\PredatorHelper.exe", "--minimized", true));
        backend.RegisterCalls.Clear();
        Assert.Equal(HardwareResult<bool>.Ok(false), helper.MoveAutoStartToLauncher(exePath));
        Assert.Empty(backend.RegisterCalls);

        // No task, or an unreadable path in it: nothing to do.
        backend.DeleteTask(TaskSchedulerHelper.DefaultTaskPath);
        Assert.Equal(HardwareResult<bool>.Ok(false), helper.MoveAutoStartToLauncher(exePath));
        backend.GetActionOverride = HardwareResult<LogonTaskAction?>.Ok(new LogonTaskAction("\0bad", string.Empty));
        Assert.Equal(HardwareResult<bool>.Ok(false), helper.MoveAutoStartToLauncher(exePath));
        Assert.Empty(backend.RegisterCalls);

        // Failures reading or re-registering the task are reported.
        backend.GetActionOverride = HardwareResult<LogonTaskAction?>.Fail(HardwareStatus.AccessDenied, "COM 0x80070005");
        Assert.Equal(HardwareStatus.AccessDenied, helper.MoveAutoStartToLauncher(exePath).Status);
        backend.GetActionOverride = HardwareResult<LogonTaskAction?>.Ok(new LogonTaskAction(exePath, "--minimized"));
        backend.RegisterOverride = HardwareResult.Fail(HardwareStatus.AccessDenied, "COM 0x80070005");
        Assert.Equal(HardwareStatus.AccessDenied, helper.MoveAutoStartToLauncher(exePath).Status);

        Assert.Equal(HardwareStatus.InvalidArgument, helper.MoveAutoStartToLauncher("  ").Status);
    }

    [Fact]
    public void ComTaskSchedulerBackend_GetTaskAction_ReadsTheRegisteredExecAction()
    {
        var fakeService = new FakeScheduleService();
        var backend = new ComTaskSchedulerBackend(
            serviceFactory: () => fakeService,
            isComObject: _ => false,
            finalReleaseComObject: _ => { });
        string exePath = CreateDummyExecutable("PredatorHelperLauncher.exe");

        Assert.Equal(HardwareResult<LogonTaskAction?>.Ok(null), backend.GetTaskAction(TaskSchedulerHelper.DefaultTaskPath));

        Assert.True(backend.RegisterLogonTask(new LogonTaskDefinition(TaskSchedulerHelper.DefaultTaskPath, exePath, "--minimized", true)).IsOk);
        HardwareResult<LogonTaskAction?> read = backend.GetTaskAction(TaskSchedulerHelper.DefaultTaskPath);
        Assert.True(read.IsOk, read.Message);
        Assert.Equal(new LogonTaskAction(Path.GetFullPath(exePath), "--minimized"), read.Value);

        Assert.Equal(HardwareResult<LogonTaskAction?>.Ok(null), backend.GetTaskAction(@"\PredatorHelper\Missing"));

        fakeService.RootFolder.SubFolders["PredatorHelper"].GetTaskException = new COMException("denied", unchecked((int)0x80070005));
        Assert.Equal(HardwareStatus.AccessDenied, backend.GetTaskAction(TaskSchedulerHelper.DefaultTaskPath).Status);
    }

    [Fact]
    public void ComTaskSchedulerBackend_ParseFirstExecAction_HandlesRealTaskXml()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Principals><Principal id="Author"><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Actions Context="Author">
                <ComHandler><ClassId>{00000000-0000-0000-0000-000000000000}</ClassId></ComHandler>
                <Exec>
                  <Command>"C:\Program Files\PredatorHelper\PredatorHelper.exe"</Command>
                  <Arguments>--minimized</Arguments>
                  <WorkingDirectory>C:\Program Files\PredatorHelper</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;

        Assert.Equal(
            new LogonTaskAction(@"C:\Program Files\PredatorHelper\PredatorHelper.exe", "--minimized"),
            ComTaskSchedulerBackend.ParseFirstExecAction(xml));

        string noArguments = xml.Replace("<Arguments>--minimized</Arguments>", string.Empty);
        Assert.Equal(string.Empty, ComTaskSchedulerBackend.ParseFirstExecAction(noArguments)!.Arguments);

        Assert.Null(ComTaskSchedulerBackend.ParseFirstExecAction(null));
        Assert.Null(ComTaskSchedulerBackend.ParseFirstExecAction("<Task"));
        Assert.Null(ComTaskSchedulerBackend.ParseFirstExecAction(
            "<Task xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Actions><ComHandler /></Actions></Task>"));
    }

    [Fact]
    public void ComTaskSchedulerBackend_RegistersLogonTask_CreatesMissingFolders_AndReleasesAllComObjectsEvenOnFailure()
    {
        var fakeService = new FakeScheduleService();
        var releasedObjects = new List<object>();

        var backend = new ComTaskSchedulerBackend(
            serviceFactory: () => fakeService,
            isComObject: static obj => obj is FakeComObjectBase,
            finalReleaseComObject: obj =>
            {
                releasedObjects.Add(obj);
                if (obj is FakeExecAction or FakeTaskSettings)
                {
                    throw new COMException("Simulated RCW release failure.", unchecked((int)0x80004005));
                }
            });

        string exePath = CreateDummyExecutable("PredatorHelper.App.exe");
        var definition = new LogonTaskDefinition(
            TaskPath: @"\PredatorHelper\PredatorHelperAutoStart",
            ExecutablePath: exePath,
            Arguments: "--minimized",
            RunHighestLevel: true);

        HardwareResult registerRes = backend.RegisterLogonTask(definition);
        Assert.True(registerRes.IsOk, registerRes.Message);
        Assert.True(fakeService.Connected);
        Assert.Equal(["PredatorHelper"], fakeService.RootFolder.CreatedFolderNames);

        FakeTaskFolder appFolder = fakeService.RootFolder.SubFolders["PredatorHelper"];
        Assert.True(appFolder.Tasks.TryGetValue("PredatorHelperAutoStart", out var registeredEntry));
        Assert.Equal(6, registeredEntry.Flags);
        Assert.Equal(3, registeredEntry.LogonType);

        FakeTaskDefinition taskDef = registeredEntry.Definition;
        Assert.True(taskDef.Settings.Enabled);
        Assert.False(taskDef.Settings.DisallowStartIfOnBatteries);
        Assert.False(taskDef.Settings.StopIfGoingOnBatteries);
        Assert.Equal("PT0S", taskDef.Settings.ExecutionTimeLimit);
        Assert.Equal(3, taskDef.Principal.LogonType);
        Assert.Equal(1, taskDef.Principal.RunLevel);

        FakeLogonTrigger trigger = Assert.Single(taskDef.Triggers.Items);
        Assert.Equal(9, trigger.Type);
        Assert.True(trigger.Enabled);

        FakeExecAction action = Assert.Single(taskDef.Actions.Items);
        Assert.Equal(0, action.Type);
        Assert.Equal(exePath, action.Path);
        Assert.Equal("--minimized", action.Arguments);
        Assert.Equal(Path.GetDirectoryName(exePath), action.WorkingDirectory);

        Assert.Null(registeredEntry.Task.UserId);
        Assert.Null(registeredEntry.Task.Password);
        Assert.Null(registeredEntry.Task.Sddl);

        // Even when action and settings release throw, all 11 COM objects must be released.
        Assert.Contains(registeredEntry.Task, releasedObjects);
        Assert.Contains(action, releasedObjects);
        Assert.Contains(taskDef.Actions, releasedObjects);
        Assert.Contains(trigger, releasedObjects);
        Assert.Contains(taskDef.Triggers, releasedObjects);
        Assert.Contains(taskDef.Principal, releasedObjects);
        Assert.Contains(taskDef.Settings, releasedObjects);
        Assert.Contains(taskDef, releasedObjects);
        Assert.Contains(appFolder, releasedObjects);
        Assert.Contains(fakeService.RootFolder, releasedObjects);
        Assert.Contains(fakeService, releasedObjects);

        releasedObjects.Clear();
        HardwareResult<bool> existsRes = backend.TaskExists(@"\PredatorHelper\PredatorHelperAutoStart");
        Assert.True(existsRes.IsOk);
        Assert.True(existsRes.Value);
        Assert.Contains(registeredEntry.Task, releasedObjects);
        Assert.Contains(appFolder, releasedObjects);
        Assert.Contains(fakeService.RootFolder, releasedObjects);
        Assert.Contains(fakeService, releasedObjects);

        releasedObjects.Clear();
        HardwareResult deleteRes = backend.DeleteTask(@"\PredatorHelper\PredatorHelperAutoStart");
        Assert.True(deleteRes.IsOk, deleteRes.Message);
        Assert.Contains(appFolder, releasedObjects);
        Assert.Contains(fakeService.RootFolder, releasedObjects);
        Assert.Contains(fakeService, releasedObjects);

        HardwareResult<bool> existsAfterDelete = backend.TaskExists(@"\PredatorHelper\PredatorHelperAutoStart");
        Assert.True(existsAfterDelete.IsOk);
        Assert.False(existsAfterDelete.Value);

        // Re-registering inside an existing nested folder (\A\B\Task) reuses existing folders and handles RunHighestLevel=false.
        releasedObjects.Clear();
        var nestedResult = backend.RegisterLogonTask(new LogonTaskDefinition(
            TaskPath: @"\Suite\SubFolder\ChildTask",
            ExecutablePath: exePath,
            Arguments: string.Empty,
            RunHighestLevel: false));
        Assert.True(nestedResult.IsOk, nestedResult.Message);
        FakeTaskFolder suiteFolder = fakeService.RootFolder.SubFolders["Suite"];
        FakeTaskFolder subFolder = suiteFolder.SubFolders["SubFolder"];
        Assert.Equal(0, subFolder.Tasks["ChildTask"].Definition.Principal.RunLevel);
        Assert.Equal(string.Empty, subFolder.Tasks["ChildTask"].Definition.Actions.Items[0].Arguments);
        Assert.Contains(suiteFolder, releasedObjects);
        Assert.Contains(subFolder, releasedObjects);

        // Updating an existing task in an existing folder must not call CreateFolder again.
        suiteFolder.CreatedFolderNames.Clear();
        subFolder.CreatedFolderNames.Clear();
        Assert.True(backend.RegisterLogonTask(new LogonTaskDefinition(
            TaskPath: @"\Suite\SubFolder\ChildTask",
            ExecutablePath: exePath,
            Arguments: "--updated",
            RunHighestLevel: true)).IsOk);
        Assert.Empty(suiteFolder.CreatedFolderNames);
        Assert.Equal("--updated", subFolder.Tasks["ChildTask"].Definition.Actions.Items[0].Arguments);

        // Root-level task (\RootTask) registers directly under root folder without double-releasing rootFolder.
        releasedObjects.Clear();
        Assert.True(backend.RegisterLogonTask(new LogonTaskDefinition(
            TaskPath: @"\RootTask",
            ExecutablePath: exePath,
            Arguments: "--root",
            RunHighestLevel: true)).IsOk);
        Assert.True(fakeService.RootFolder.Tasks.ContainsKey("RootTask"));
        Assert.Equal(1, releasedObjects.Count(obj => ReferenceEquals(obj, fakeService.RootFolder)));
    }

    [Fact]
    public void ComTaskSchedulerBackend_MapsComHResults_AndUnavailableService_Cleanly()
    {
        var released = new List<object>();

        ComTaskSchedulerBackend CreateBackend(FakeScheduleService svc) => new(
            serviceFactory: () => svc,
            isComObject: static obj => obj is FakeComObjectBase,
            finalReleaseComObject: obj => released.Add(obj));

        // 1. 0x80070005 (direct or TargetInvocationException-wrapped) -> AccessDenied.
        var deniedService = new FakeScheduleService
        {
            ConnectException = new TargetInvocationException(
                new COMException("Access is denied.", unchecked((int)0x80070005))),
        };
        var deniedBackend = CreateBackend(deniedService);
        var helper = new TaskSchedulerHelper(deniedBackend);

        string exePath = CreateDummyExecutable("App.exe");
        Assert.Equal(HardwareStatus.AccessDenied, helper.EnableAutoStart(exePath).Status);
        Assert.Contains(deniedService, released);

        Assert.Equal(HardwareStatus.AccessDenied, helper.IsAutoStartEnabled().Status);
        Assert.Equal(HardwareStatus.AccessDenied, helper.DisableAutoStart().Status);

        // 2. 0x80070003 (path not found) on folder -> TaskExists returns false, DeleteTask returns Unavailable.
        var missingPathService = new FakeScheduleService();
        missingPathService.RootFolder.GetFolderException = new COMException("Path not found.", unchecked((int)0x80070003));
        var missingPathHelper = new TaskSchedulerHelper(CreateBackend(missingPathService));

        HardwareResult<bool> missingExists = missingPathHelper.IsAutoStartEnabled();
        Assert.True(missingExists.IsOk);
        Assert.False(missingExists.Value);
        Assert.Equal(HardwareStatus.Unavailable, CreateBackend(missingPathService).DeleteTask(TaskSchedulerHelper.DefaultTaskPath).Status);
        Assert.True(missingPathHelper.DisableAutoStart().IsOk);

        // 3. 0x80070057 -> InvalidArgument; malformed task paths -> InvalidArgument without activating COM.
        var badArgService = new FakeScheduleService
        {
            NewTaskException = new COMException("Invalid parameter.", unchecked((int)0x80070057)),
        };
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            CreateBackend(badArgService).RegisterLogonTask(
                new LogonTaskDefinition(@"\PredatorHelper\Task", exePath, "--minimized", false)).Status);

        bool factoryInvoked = false;
        var pathCheckBackend = new ComTaskSchedulerBackend(
            serviceFactory: () =>
            {
                factoryInvoked = true;
                return new FakeScheduleService();
            },
            isComObject: static obj => obj is FakeComObjectBase,
            finalReleaseComObject: static _ => { });

        Assert.Equal(HardwareStatus.InvalidArgument, pathCheckBackend.TaskExists("").Status);
        Assert.Equal(HardwareStatus.InvalidArgument, pathCheckBackend.TaskExists(@"\").Status);
        Assert.Equal(HardwareStatus.InvalidArgument, pathCheckBackend.TaskExists(@"\PredatorHelper\").Status);
        Assert.Equal(HardwareStatus.InvalidArgument, pathCheckBackend.TaskExists(@"\PredatorHelper\\Task").Status);
        Assert.Equal(HardwareStatus.InvalidArgument, pathCheckBackend.DeleteTask(@"\..\Task").Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            pathCheckBackend.RegisterLogonTask(new LogonTaskDefinition(@"\PredatorHelper\Task", "   ", "", true)).Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            pathCheckBackend.RegisterLogonTask(new LogonTaskDefinition(@"\PredatorHelper\Task", "bad\0path.exe", "", true)).Status);
        Assert.False(factoryInvoked);

        // 4. Missing ProgID / null factory -> Unavailable.
        var unavailableBackend = new ComTaskSchedulerBackend(
            serviceFactory: () => null,
            isComObject: static _ => false,
            finalReleaseComObject: static _ => { });
        Assert.Equal(HardwareStatus.Unavailable, unavailableBackend.TaskExists(TaskSchedulerHelper.DefaultTaskPath).Status);
        Assert.Equal(
            HardwareStatus.Unavailable,
            unavailableBackend.RegisterLogonTask(new LogonTaskDefinition(@"\PredatorHelper\Task", exePath, "", true)).Status);
        Assert.Equal(HardwareStatus.Unavailable, unavailableBackend.DeleteTask(TaskSchedulerHelper.DefaultTaskPath).Status);
    }

    [Fact]
    public void ComTaskSchedulerBackend_HandlesCreateFolderRace_ClrExceptions_AndRelativeExecutablePath()
    {
        var released = new List<object>();

        ComTaskSchedulerBackend CreateBackend(FakeScheduleService svc) => new(
            serviceFactory: () => svc,
            isComObject: static obj => obj is FakeComObjectBase,
            finalReleaseComObject: obj => released.Add(obj));

        // 1. 0x800700B7 concurrent CreateFolder retry + relative executable path normalization.
        var raceService = new FakeScheduleService();
        FakeTaskFolder? concurrentlyCreatedFolder = null;
        raceService.RootFolder.CreateFolderHandler = (name, _) =>
        {
            concurrentlyCreatedFolder = new FakeTaskFolder(name);
            raceService.RootFolder.SubFolders[name] = concurrentlyCreatedFolder;
            throw new COMException($"Folder '{name}' already exists.", unchecked((int)0x800700B7));
        };

        string relativeExe = Path.Combine("relative-sub", "PredatorHelper.App.exe");
        string expectedFullPath = Path.GetFullPath(relativeExe);
        string? expectedWorkingDir = Path.GetDirectoryName(expectedFullPath);

        HardwareResult raceRegisterResult = CreateBackend(raceService).RegisterLogonTask(new LogonTaskDefinition(
            TaskPath: @"\PredatorHelper\PredatorHelperAutoStart",
            ExecutablePath: relativeExe,
            Arguments: "--minimized",
            RunHighestLevel: true));
        Assert.True(raceRegisterResult.IsOk, raceRegisterResult.Message);
        Assert.NotNull(concurrentlyCreatedFolder);
        Assert.True(concurrentlyCreatedFolder!.Tasks.TryGetValue("PredatorHelperAutoStart", out var registered));
        Assert.Equal(expectedFullPath, registered.Definition.Actions.Items[0].Path);
        Assert.Equal(expectedWorkingDir, registered.Definition.Actions.Items[0].WorkingDirectory);
        Assert.Contains(concurrentlyCreatedFolder, released);

        // 2. CLR-projected UnauthorizedAccessException -> AccessDenied across Register, TaskExists, and DeleteTask.
        string exePath = CreateDummyExecutable("ClrException.exe");
        var unauthorizedService = new FakeScheduleService();
        unauthorizedService.RootFolder.SubFolders["PredatorHelper"] = new FakeTaskFolder("PredatorHelper")
        {
            RegisterException = new UnauthorizedAccessException("CLR access denied on register."),
            GetTaskException = new UnauthorizedAccessException("CLR access denied on query."),
            DeleteException = new UnauthorizedAccessException("CLR access denied on delete."),
        };
        var unauthorizedBackend = CreateBackend(unauthorizedService);
        Assert.Equal(
            HardwareStatus.AccessDenied,
            unauthorizedBackend.RegisterLogonTask(new LogonTaskDefinition(
                TaskSchedulerHelper.DefaultTaskPath,
                exePath,
                "--minimized",
                true)).Status);
        Assert.Equal(HardwareStatus.AccessDenied, unauthorizedBackend.TaskExists(TaskSchedulerHelper.DefaultTaskPath).Status);
        Assert.Equal(HardwareStatus.AccessDenied, unauthorizedBackend.DeleteTask(TaskSchedulerHelper.DefaultTaskPath).Status);

        // 3. CLR-projected FileNotFoundException -> TaskExists returns Ok(false); Register & DeleteTask return Unavailable.
        var fileNotFoundService = new FakeScheduleService();
        fileNotFoundService.RootFolder.SubFolders["PredatorHelper"] = new FakeTaskFolder("PredatorHelper")
        {
            GetTaskException = new FileNotFoundException("Task file not found."),
            RegisterException = new FileNotFoundException("Target task folder vanished."),
            DeleteException = new FileNotFoundException("Task file not found."),
        };
        var fileNotFoundBackend = CreateBackend(fileNotFoundService);
        HardwareResult<bool> missingExists = fileNotFoundBackend.TaskExists(TaskSchedulerHelper.DefaultTaskPath);
        Assert.True(missingExists.IsOk);
        Assert.False(missingExists.Value);
        Assert.Equal(
            HardwareStatus.Unavailable,
            fileNotFoundBackend.RegisterLogonTask(new LogonTaskDefinition(
                TaskSchedulerHelper.DefaultTaskPath,
                exePath,
                "--minimized",
                true)).Status);
        Assert.Equal(HardwareStatus.Unavailable, fileNotFoundBackend.DeleteTask(TaskSchedulerHelper.DefaultTaskPath).Status);
    }

    // -------------------------------------------------------------------------
    // Headless Milestone 2 Integration Fakes (zero hardware/WMI/EC/hooks/sleep)
    // -------------------------------------------------------------------------

    private sealed class FakeTimeProvider : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<FakeTimer> _timers = [];
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Volatile.Read(ref _ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_lock)
            {
                var timer = new FakeTimer(this, callback, state, dueTime, period);
                _timers.Add(timer);
                return timer;
            }
        }

        public void Advance(TimeSpan delta)
        {
            long target = Volatile.Read(ref _ticks) + delta.Ticks;
            while (true)
            {
                FakeTimer? nextDue = null;
                long earliestTick = long.MaxValue;

                lock (_lock)
                {
                    foreach (FakeTimer timer in _timers)
                    {
                        if (!timer.Disposed &&
                            timer.NextFireTick.HasValue &&
                            timer.NextFireTick.Value <= target &&
                            timer.NextFireTick.Value < earliestTick)
                        {
                            earliestTick = timer.NextFireTick.Value;
                            nextDue = timer;
                        }
                    }

                    if (nextDue is not null)
                    {
                        Volatile.Write(ref _ticks, earliestTick);
                        nextDue.ScheduleNextLocked(earliestTick);
                    }
                }

                if (nextDue is null)
                {
                    break;
                }

                nextDue.InvokeCallback();
            }

            Volatile.Write(ref _ticks, target);
        }

        private sealed class FakeTimer : ITimer
        {
            private readonly FakeTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private TimeSpan _period;

            public FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                _period = period;
                NextFireTick = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : Volatile.Read(ref _owner._ticks) + dueTime.Ticks;
            }

            public long? NextFireTick { get; private set; }
            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._lock)
                {
                    if (Disposed)
                    {
                        return false;
                    }

                    _period = period;
                    NextFireTick = dueTime == Timeout.InfiniteTimeSpan
                        ? null
                        : Volatile.Read(ref _owner._ticks) + dueTime.Ticks;
                    return true;
                }
            }

            public void ScheduleNextLocked(long firedAtTick)
            {
                if (Disposed)
                {
                    return;
                }

                NextFireTick = _period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero
                    ? null
                    : firedAtTick + _period.Ticks;
            }

            public void InvokeCallback()
            {
                bool shouldInvoke;
                lock (_owner._lock)
                {
                    shouldInvoke = !Disposed;
                }

                if (shouldInvoke)
                {
                    _callback(_state);
                }
            }

            public void Dispose()
            {
                lock (_owner._lock)
                {
                    Disposed = true;
                    NextFireTick = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class StatefulFakeWmiTransport : IWmiTransport
    {
        public ThermalMode CurrentThermalMode { get; private set; } = ThermalMode.Balanced;
        public List<ThermalMode> ThermalModeWrites { get; } = [];
        public FanMode CpuFanMode { get; private set; } = FanMode.Auto;
        public FanMode GpuFanMode { get; private set; } = FanMode.Auto;
        public List<(FanChannel Mask, FanMode Cpu, FanMode Gpu)> FanBehaviorWrites { get; } = [];
        public byte CpuFanPercent { get; private set; }
        public byte GpuFanPercent { get; private set; }
        public List<(byte FanIndex, byte Percent)> FanSpeedWrites { get; } = [];

        public ushort CpuTempC { get; set; } = 50;
        public ushort GpuTempC { get; set; } = 48;
        public ushort SystemTempC { get; set; } = 40;
        public ushort CpuRpm { get; set; } = 2100;
        public ushort GpuRpm { get; set; } = 2000;

        public bool ChargeLimitSupported { get; set; } = true;
        public bool ChargeLimitEnabled { get; set; } = true;
        public bool CalibrationSupported { get; set; } = true;
        public bool CalibrationActive { get; set; }
        public List<(byte Mask, bool Enabled)> BatteryControlWrites { get; } = [];

        public HardwareResult<WmiMethodOutput> InvokeInstanceMethod(
            string className,
            string methodName,
            IReadOnlyDictionary<string, object> inputs)
        {
            if (string.Equals(className, AcerGamingWmi.WmiClassName, StringComparison.Ordinal))
            {
                return HandleGamingMethod(methodName, inputs);
            }

            if (string.Equals(className, AcerBatteryWmi.WmiClassName, StringComparison.Ordinal))
            {
                return HandleBatteryMethod(methodName, inputs);
            }

            return HardwareResult<WmiMethodOutput>.Fail(
                HardwareStatus.Unavailable,
                $"Unexpected WMI class '{className}'.");
        }

        public HardwareResult<IDisposable> SubscribeEvent(string className, Action<byte[]> onEventDetail) =>
            HardwareResult<IDisposable>.Fail(HardwareStatus.Unavailable, "Not used in headless integration tests.");

        private HardwareResult<WmiMethodOutput> HandleGamingMethod(
            string methodName,
            IReadOnlyDictionary<string, object> inputs)
        {
            ulong gmInput = Convert.ToUInt64(inputs["gmInput"]);

            switch (methodName)
            {
                case "SetGamingMiscSetting":
                {
                    byte settingId = (byte)(gmInput & 0xFF);
                    byte value = (byte)((gmInput >> 8) & 0xFF);
                    if (settingId == AcerGamingMiscIds.PlatformProfile)
                    {
                        ThermalMode? mapped = ThermalModeMap.FromWmiValue(value);
                        if (mapped is null)
                        {
                            return OkUInt64(1UL);
                        }

                        CurrentThermalMode = mapped.Value;
                        ThermalModeWrites.Add(mapped.Value);
                    }

                    return OkUInt64(0UL);
                }

                case "GetGamingMiscSetting":
                {
                    byte settingId = (byte)(gmInput & 0xFF);
                    if (settingId == AcerGamingMiscIds.PlatformProfile)
                    {
                        ulong val = (ulong)ThermalModeMap.ToWmiValue(CurrentThermalMode) << 8;
                        return OkUInt64(val);
                    }

                    return OkUInt64(0UL);
                }

                case "SetGamingFanBehavior":
                {
                    var mask = (FanChannel)(ushort)(gmInput & 0xFFFF);
                    var cpu = (FanMode)(byte)((gmInput >> 16) & 0x3);
                    var gpu = (FanMode)(byte)((gmInput >> 22) & 0x3);
                    if ((mask & FanChannel.Cpu) != 0)
                    {
                        CpuFanMode = cpu;
                    }

                    if ((mask & FanChannel.Gpu) != 0)
                    {
                        GpuFanMode = gpu;
                    }

                    FanBehaviorWrites.Add((mask, cpu, gpu));
                    return OkUInt64(0UL);
                }

                case "GetGamingFanBehavior":
                {
                    ulong raw = ((ulong)(byte)CpuFanMode << 8) | ((ulong)(byte)GpuFanMode << 14);
                    return OkUInt64(raw);
                }

                case "SetGamingFanSpeed":
                {
                    byte fanIndex = (byte)(gmInput & 0xFF);
                    byte percent = (byte)((gmInput >> 8) & 0xFF);
                    if (fanIndex == (byte)FanIndex.Cpu)
                    {
                        CpuFanPercent = percent;
                    }
                    else if (fanIndex == (byte)FanIndex.Gpu)
                    {
                        GpuFanPercent = percent;
                    }

                    FanSpeedWrites.Add((fanIndex, percent));
                    return OkUInt64(0UL);
                }

                case "GetGamingSysInfo":
                {
                    byte sensorId = (byte)((gmInput >> 8) & 0xFF);
                    ushort reading = sensorId switch
                    {
                        0x01 => CpuTempC,
                        0x02 => CpuRpm,
                        0x03 => SystemTempC,
                        0x06 => GpuRpm,
                        0x0A => GpuTempC,
                        _ => 0,
                    };
                    return OkUInt64((ulong)reading << 8);
                }

                default:
                    return HardwareResult<WmiMethodOutput>.Fail(
                        HardwareStatus.Unavailable,
                        $"Unhandled AcerGamingFunction method '{methodName}'.");
            }
        }

        private HardwareResult<WmiMethodOutput> HandleBatteryMethod(
            string methodName,
            IReadOnlyDictionary<string, object> inputs)
        {
            switch (methodName)
            {
                case "GetBatteryHealthControlStatus":
                {
                    byte list = (byte)((ChargeLimitSupported ? 0x01 : 0x00) | (CalibrationSupported ? 0x02 : 0x00));
                    byte status = (byte)((ChargeLimitEnabled ? 0x01 : 0x00) | (CalibrationActive ? 0x02 : 0x00));
                    return HardwareResult<WmiMethodOutput>.Ok(new WmiMethodOutput(
                        new Dictionary<string, object?>
                        {
                            ["uReturn"] = 0u,
                            ["uFunctionList"] = list,
                            ["uFunctionStatus"] = new byte[] { status, 0x00 },
                        }));
                }

                case "SetBatteryHealthControl":
                {
                    byte mask = Convert.ToByte(inputs["uFunctionMask"]);
                    bool enabled = Convert.ToByte(inputs["uFunctionStatus"]) != 0;
                    BatteryControlWrites.Add((mask, enabled));

                    if ((mask & 0x01) != 0)
                    {
                        ChargeLimitEnabled = enabled;
                    }

                    if ((mask & 0x02) != 0)
                    {
                        CalibrationActive = enabled;
                        if (enabled)
                        {
                            // Mirror PHN16-71 firmware clearing the 80% cap during calibration.
                            ChargeLimitEnabled = false;
                        }
                    }

                    return HardwareResult<WmiMethodOutput>.Ok(new WmiMethodOutput(
                        new Dictionary<string, object?>
                        {
                            ["uReturn"] = 0u,
                        }));
                }

                default:
                    return HardwareResult<WmiMethodOutput>.Fail(
                        HardwareStatus.Unavailable,
                        $"Unhandled BatteryControl method '{methodName}'.");
            }
        }

        private static HardwareResult<WmiMethodOutput> OkUInt64(ulong value) =>
            HardwareResult<WmiMethodOutput>.Ok(new WmiMethodOutput(
                new Dictionary<string, object?> { ["gmOutput"] = value }));
    }

    private sealed record EcCommand(byte? PresetCode, ModeLedEffect? Effect, byte? Speed);

    private sealed class FakeIt5570EcClient : IIt5570EcClient
    {
        public bool IsAvailable { get; set; } = true;
        public int ConsecutiveBusErrors => 0;
        public ThermalMode? CurrentEcMode { get; set; } = ThermalMode.Balanced;
        public List<EcCommand> AppliedCommands { get; } = [];
        public List<IReadOnlyList<SmbusStep>> RawSequences { get; } = [];

        public HardwareResult Initialize() =>
            IsAvailable ? HardwareResult.Ok() : HardwareResult.Fail(HardwareStatus.Unavailable, "Unavailable");

        public byte ReadXram(ushort addr) => 0;
        public ThermalMode? ReadCurrentEcMode() => CurrentEcMode;
        public (byte FanA, byte FanB) ReadFanPwmDuty() => (0, 0);
        public void WriteSmbusDRegister(ushort addr, byte value) { }

        public HardwareResult RunLightingSequence(IReadOnlyList<SmbusStep> steps, bool waitQuietWindow = true)
        {
            if (!IsAvailable)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, "EC unavailable.");
            }

            RawSequences.Add(steps.ToArray());

            if (steps.Count == 4 && steps[3].Kind == SmbusStepKind.WriteByte)
            {
                byte opcode = (byte)steps[3].WordOrByte;
                byte[]? data = steps[1].BlockData;
                if (opcode == 0xCD && data is { Length: >= 1 })
                {
                    AppliedCommands.Add(new EcCommand(data[0], null, null));
                }
                else if (Enum.IsDefined((ModeLedEffect)opcode) && data is { Length: >= 2 })
                {
                    AppliedCommands.Add(new EcCommand(null, (ModeLedEffect)opcode, data[1]));
                }
            }

            return HardwareResult.Ok();
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeNvApiController : INvApiController
    {
        public bool IsAvailable { get; set; } = true;
        public GpuClockOffset CurrentOffset { get; private set; } = GpuClockOffset.Stock;
        public List<GpuClockOffset> SetCalls { get; } = [];
        public int ResetCalls { get; private set; }

        public HardwareResult<GpuTelemetry> ReadTelemetry() =>
            HardwareResult<GpuTelemetry>.Ok(new GpuTelemetry("RTX 4070", 52, 20, 1500, 7000, 45.0));

        public HardwareResult<GpuClockOffset> GetClockOffsets() =>
            HardwareResult<GpuClockOffset>.Ok(CurrentOffset);

        public HardwareResult SetClockOffsets(GpuClockOffset offset)
        {
            CurrentOffset = offset;
            SetCalls.Add(offset);
            return HardwareResult.Ok();
        }

        public HardwareResult ResetClockOffsets()
        {
            ResetCalls++;
            CurrentOffset = GpuClockOffset.Stock;
            SetCalls.Add(GpuClockOffset.Stock);
            return HardwareResult.Ok();
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeDisplayController : IDisplayController
    {
        public int? CurrentRefreshRate { get; private set; } = 165;
        public List<int> SetRefreshRateCalls { get; } = [];
        public List<BlueLightLevel> SetBlueLightCalls { get; } = [];
        public int RestoreGammaRampCount { get; private set; }

        public IReadOnlyList<int> GetSupportedRefreshRates() => [60, 165];
        public int? GetCurrentRefreshRate() => CurrentRefreshRate;

        public HardwareResult SetRefreshRate(int hz)
        {
            CurrentRefreshRate = hz;
            SetRefreshRateCalls.Add(hz);
            return HardwareResult.Ok();
        }

        public HardwareResult SetBlueLightLevel(BlueLightLevel level)
        {
            SetBlueLightCalls.Add(level);
            return HardwareResult.Ok();
        }

        public HardwareResult RestoreGammaRamp()
        {
            RestoreGammaRampCount++;
            return HardwareResult.Ok();
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakePowerPlanWatcher : IPowerPlanWatcher
    {
        public bool IsOnAcPower { get; set; } = true;
        public event Action<bool>? PowerSourceChanged;
        public event Action? SystemSuspending;
        public event Action? SystemResumed;

        public void RaisePowerSourceChanged(bool onAcPower)
        {
            IsOnAcPower = onAcPower;
            PowerSourceChanged?.Invoke(onAcPower);
        }

        public void RaiseSystemSuspending() => SystemSuspending?.Invoke();
        public void RaiseSystemResumed() => SystemResumed?.Invoke();

        public void Dispose()
        {
        }
    }

    private sealed class FakeProcessSnapshotProvider : IProcessSnapshotProvider
    {
        public HashSet<string> Running { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlySet<string> GetRunningProcessNames() =>
            new HashSet<string>(Running, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class FakeKeyboardHookNative : IKeyboardHookNative
    {
        private nint _nextHandle = new(0x5000);

        public int SetHookCount { get; private set; }
        public int UnhookCount { get; private set; }
        public int CallNextHookCount { get; private set; }
        public LowLevelKeyboardProc? CapturedProc { get; private set; }

        public nint SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, out int win32Error)
        {
            SetHookCount++;
            CapturedProc = lpfn;
            win32Error = 0;
            nint handle = _nextHandle;
            _nextHandle = new nint(_nextHandle.ToInt64() + 1);
            return handle;
        }

        public bool UnhookWindowsHookEx(nint hhk)
        {
            UnhookCount++;
            return true;
        }

        public nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam)
        {
            CallNextHookCount++;
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStructLayout
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
    }

    private static nint InvokeHookCallback(LowLevelKeyboardProc proc, nint wParam, int vkCode, uint flags = 0)
    {
        var data = new KbdLlHookStructLayout
        {
            vkCode = (uint)vkCode,
            flags = flags,
        };

        nint ptr = Marshal.AllocHGlobal(Marshal.SizeOf<KbdLlHookStructLayout>());
        try
        {
            Marshal.StructureToPtr(data, ptr, fDeleteOld: false);
            return proc(0, wParam, ptr);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    // -------------------------------------------------------------------------
    // Headless End-to-End Integration Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task HeadlessIntegration_GameLaunchSwitchesToGamingScenario_BatteryUnplugDropsTurboAndOc_SuspendRestoresAutoFans()
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        var store = new AppConfigStore(configPath);
        AppConfig defaults = AppConfig.CreateDefault();

        var customGamingCurve = new FanCurveConfig(
            CpuPoints:
            [
                new FanCurvePoint(40, 25),
                new FanCurvePoint(60, 50),
                new FanCurvePoint(80, 85),
                new FanCurvePoint(92, 100),
            ],
            GpuPoints:
            [
                new FanCurvePoint(40, 20),
                new FanCurvePoint(60, 45),
                new FanCurvePoint(75, 80),
                new FanCurvePoint(84, 100),
            ],
            HysteresisC: 2,
            MinStepPercent: 2,
            CpuEmergencyTempC: 95,
            GpuEmergencyTempC: 86);

        var updatedRules = new Dictionary<ThermalMode, ModeLedRule>(defaults.Global.ModeLedRules)
        {
            [ThermalMode.Turbo] = new ModeLedRule(PresetCode: 7, Effect: ModeLedEffect.Breathing, EffectSpeed: 4),
            [ThermalMode.Performance] = new ModeLedRule(PresetCode: 6, Effect: ModeLedEffect.Static, EffectSpeed: 0),
        };

        var gamingScenario = defaults.Scenarios[1] with
        {
            AcMode = ThermalMode.Turbo,
            DcMode = ThermalMode.Performance,
            FanMode = FanMode.Custom,
            CustomFanCurve = customGamingCurve,
            RefreshRateOverrideHz = 165,
            LockWindowsKey = true,
            LinkedExecutables = ["eldenring.exe"],
        };

        AppConfig savedConfig = defaults with
        {
            Global = defaults.Global with
            {
                BatteryChargeLimit80 = true,
                BlueLight = BlueLightLevel.Low,
                Auto60HzOnBattery = true,
                ShowModeOsd = true,
                RestoreStockModeLedOnExit = true,
                ModeLedRules = updatedRules,
            },
            Scenarios = [defaults.Scenarios[0], gamingScenario, defaults.Scenarios[2]],
        };

        Assert.True(store.Save(savedConfig).IsOk);
        ConfigLoadResult reloaded = new AppConfigStore(configPath).Load();
        Assert.False(reloaded.RecoveredFromCorruption);

        var wmiTransport = new StatefulFakeWmiTransport { ChargeLimitEnabled = false };
        var gamingWmi = new AcerGamingWmi(wmiTransport);
        var batteryWmi = new AcerBatteryWmi(wmiTransport);
        var fakeEc = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Balanced };
        var fakeNvApi = new FakeNvApiController();
        var fakeDisplay = new FakeDisplayController();
        var fakePower = new FakePowerPlanWatcher { IsOnAcPower = true };
        var fakeProcesses = new FakeProcessSnapshotProvider();
        var fakeHookNative = new FakeKeyboardHookNative();
        var fakeTime = new FakeTimeProvider();

        using var fanEngine = new FanCurveEngine(gamingWmi, fakeTime, TimeSpan.FromSeconds(2));
        using var modeLedDaemon = new ModeLedDaemon(fakeEc, fakeTime);
        using var winKeyFilter = new WindowsKeyFilter(fakeHookNative);
        using var scenarioEngine = new ScenarioEngine(
            gamingWmi,
            fakeNvApi,
            fakeDisplay,
            fanEngine,
            modeLedDaemon,
            fakePower,
            fakeProcesses,
            winKeyFilter,
            batteryWmi);

        var flashYields = new List<TimeSpan>();
        modeLedDaemon.HardwareFlashTriggered += yield => flashYields.Add(yield);

        var osdNotifications = new List<(ThermalMode Mode, string Scenario)>();
        scenarioEngine.ModeNotificationRequested += (mode, name) => osdNotifications.Add((mode, name));

        // 1. Apply loaded config on AC -> Daily Use (Balanced, 0/0 OC, WinLock off, 80% limit enabled).
        HardwareResult initResult = await scenarioEngine.ApplyConfigAsync(reloaded.Config);
        Assert.True(initResult.IsOk, initResult.Message);
        Assert.Equal("daily-use", scenarioEngine.State.ActiveScenarioId);
        Assert.Equal(ThermalMode.Balanced, scenarioEngine.State.ActiveMode);
        Assert.Equal(GpuClockOffset.Stock, scenarioEngine.State.AppliedGpuOc);
        Assert.True(wmiTransport.ChargeLimitEnabled);
        Assert.False(winKeyFilter.IsLocked);
        Assert.Equal([BlueLightLevel.Low], fakeDisplay.SetBlueLightCalls);

        // 2. Game launches -> Gaming scenario (Turbo + +100/+200 OC + custom fan curve + WinLock + Mode-LED + 2 s flash yield).
        fakeProcesses.Running.Add("eldenring");
        fakeEc.CurrentEcMode = ThermalMode.Turbo;
        fanEngine.StartBackgroundLoop();

        HardwareResult launchResult = await scenarioEngine.EvaluateRunningProcessesAsync();
        Assert.True(launchResult.IsOk, launchResult.Message);
        Assert.Equal("gaming", scenarioEngine.State.ActiveScenarioId);
        Assert.True(scenarioEngine.State.IsAutoMatchedScenario);
        Assert.Equal(ThermalMode.Turbo, scenarioEngine.State.ActiveMode);
        Assert.Equal(ThermalMode.Turbo, wmiTransport.CurrentThermalMode);
        Assert.Equal(GpuClockOffset.PredatorTurbo, scenarioEngine.State.AppliedGpuOc);
        Assert.Equal(GpuClockOffset.PredatorTurbo, fakeNvApi.CurrentOffset);
        Assert.Equal(165, fakeDisplay.CurrentRefreshRate);
        Assert.True(winKeyFilter.IsLocked);
        Assert.Equal(1, fakeHookNative.SetHookCount);
        Assert.Equal((nint)1, InvokeHookCallback(fakeHookNative.CapturedProc!, WindowsKeyFilter.WmKeyDown, WindowsKeyFilter.VkLWin));
        Assert.Equal(0, fakeHookNative.CallNextHookCount);
        Assert.Equal((nint)0, InvokeHookCallback(fakeHookNative.CapturedProc!, WindowsKeyFilter.WmKeyDown, 0x41));
        Assert.Equal(1, fakeHookNative.CallNextHookCount);
        Assert.Equal(FanMode.Custom, fanEngine.CurrentState.Mode);
        Assert.Contains(new EcCommand(7, null, null), fakeEc.AppliedCommands);
        Assert.Contains(new EcCommand(null, ModeLedEffect.Breathing, 4), fakeEc.AppliedCommands);
        Assert.Equal(PresetFlash.Duration, flashYields[^1]);
        Assert.Equal((ThermalMode.Turbo, "Gaming"), osdNotifications[^1]);

        // 3. Deterministic FanCurveEngine background tick drives CPU/GPU percentages via AcerGamingWmi,
        //    and CPU 95C triggers emergency FanMode.Max followed by recovery at 90C.
        wmiTransport.CpuTempC = 60;
        wmiTransport.GpuTempC = 60;
        fakeTime.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(50, wmiTransport.CpuFanPercent);
        Assert.Equal(45, wmiTransport.GpuFanPercent);
        Assert.Equal(50, fanEngine.CurrentState.AppliedCpuPercent);
        Assert.Equal(45, fanEngine.CurrentState.AppliedGpuPercent);

        wmiTransport.CpuTempC = 95;
        fakeTime.Advance(TimeSpan.FromSeconds(2));
        Assert.True(fanEngine.CurrentState.EmergencyOverrideActive);
        Assert.Equal(FanMode.Max, fanEngine.CurrentState.Mode);
        Assert.Equal(FanMode.Max, wmiTransport.CpuFanMode);
        Assert.Equal(FanMode.Max, wmiTransport.GpuFanMode);

        wmiTransport.CpuTempC = 80;
        fakeTime.Advance(TimeSpan.FromSeconds(2));
        Assert.False(fanEngine.CurrentState.EmergencyOverrideActive);
        Assert.Equal(FanMode.Custom, fanEngine.CurrentState.Mode);
        Assert.Equal(85, wmiTransport.CpuFanPercent);

        // 4. Manual hotkey/mode override on AC updates thermal mode + Mode-LED while preserving WinLock & 165Hz,
        //    and EC poll detects external mode change with 200ms settle delay.
        HardwareResult manualOverride = await scenarioEngine.ApplyManualThermalModeOverrideAsync(ThermalMode.Performance);
        Assert.True(manualOverride.IsOk, manualOverride.Message);
        Assert.Equal(ThermalMode.Performance, scenarioEngine.State.ActiveMode);
        Assert.Equal(ThermalMode.Performance, scenarioEngine.State.ManualModeOverride);
        Assert.True(winKeyFilter.IsLocked);
        Assert.Equal(165, fakeDisplay.CurrentRefreshRate);

        int flashCountBeforePoll = flashYields.Count;
        fakeEc.CurrentEcMode = ThermalMode.Performance;
        await modeLedDaemon.PollOnceAsync();
        fakeEc.CurrentEcMode = ThermalMode.Balanced;
        Task<HardwareResult> pollTask = modeLedDaemon.PollOnceAsync();
        Assert.Equal(flashCountBeforePoll, flashYields.Count);
        fakeTime.Advance(TimeSpan.FromMilliseconds(200));
        HardwareResult pollRes = await pollTask;
        Assert.True(pollRes.IsOk, pollRes.Message);
        Assert.Equal(flashCountBeforePoll + 1, flashYields.Count);
        Assert.Equal(PresetFlash.Duration, flashYields[^1]);

        Assert.True((await scenarioEngine.ClearManualModeOverrideAsync()).IsOk);
        Assert.Equal(ThermalMode.Turbo, scenarioEngine.State.ActiveMode);

        // 5. Battery unplug -> drops Turbo to DC Performance + resets OC 0/0 + switches display to 60 Hz + rejects Turbo.
        var unpluggedTcs = new TaskCompletionSource<ActiveRuntimeState>(TaskCreationOptions.RunContinuationsAsynchronously);
        void CaptureUnplugState(ActiveRuntimeState s)
        {
            if (!s.IsOnAcPower)
            {
                unpluggedTcs.TrySetResult(s);
            }
        }

        scenarioEngine.StateChanged += CaptureUnplugState;
        fakePower.RaisePowerSourceChanged(false);
        ActiveRuntimeState dcState = await unpluggedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        scenarioEngine.StateChanged -= CaptureUnplugState;

        Assert.False(dcState.IsOnAcPower);
        Assert.Equal(ThermalMode.Performance, dcState.ActiveMode);
        Assert.Equal(ThermalMode.Performance, wmiTransport.CurrentThermalMode);
        Assert.Equal(GpuClockOffset.Stock, dcState.AppliedGpuOc);
        Assert.Equal(GpuClockOffset.Stock, fakeNvApi.CurrentOffset);
        Assert.Equal(60, fakeDisplay.CurrentRefreshRate);
        Assert.Contains(new EcCommand(6, null, null), fakeEc.AppliedCommands);
        Assert.Equal(HardwareStatus.RejectedByFirmware, (await scenarioEngine.ApplyManualThermalModeOverrideAsync(ThermalMode.Turbo)).Status);

        // 6. System suspend -> restores BIOS Auto fans and gamma ramp; resume restores DC curve; game exit unlocks WinKey; dispose cleans up.
        fakePower.RaiseSystemSuspending();
        Assert.Equal(FanMode.Auto, fanEngine.CurrentState.Mode);
        Assert.Equal(FanMode.Auto, wmiTransport.CpuFanMode);
        Assert.Equal(FanMode.Auto, wmiTransport.GpuFanMode);
        Assert.Equal(1, fakeDisplay.RestoreGammaRampCount);

        Assert.True((await scenarioEngine.HandleSystemResumedAsync()).IsOk);

        Assert.Equal(FanMode.Custom, fanEngine.CurrentState.Mode);
        Assert.Equal(60, fakeDisplay.CurrentRefreshRate);

        fakeProcesses.Running.Clear();
        Assert.True((await scenarioEngine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal("daily-use", scenarioEngine.State.ActiveScenarioId);
        Assert.False(scenarioEngine.State.IsAutoMatchedScenario);
        Assert.False(winKeyFilter.IsLocked);
        Assert.Equal(1, fakeHookNative.UnhookCount);
        Assert.Equal(FanMode.Auto, fanEngine.CurrentState.Mode);

        // Dispose all services cleanly; verify ModeLedDaemon restores stock LED and FanCurveEngine stays Auto.
        fakeEc.CurrentEcMode = ThermalMode.Performance;
        fakeEc.AppliedCommands.Clear();
        scenarioEngine.Dispose();
        fanEngine.Dispose();
        modeLedDaemon.Dispose();
        winKeyFilter.Dispose();

        Assert.Equal(FanMode.Auto, wmiTransport.CpuFanMode);
        Assert.Equal(FanMode.Auto, wmiTransport.GpuFanMode);
        Assert.Contains(new EcCommand(ThermalModeMap.ToStockLedCode(ThermalMode.Performance), null, null), fakeEc.AppliedCommands);
        Assert.False(winKeyFilter.IsLocked);
    }

    [Fact]
    public void HeadlessIntegration_BatteryCalibrationLifecycle_Coordinates80LimitAcrossWmiTransport()
    {
        var wmiTransport = new StatefulFakeWmiTransport
        {
            ChargeLimitSupported = true,
            ChargeLimitEnabled = true,
            CalibrationSupported = true,
            CalibrationActive = false,
        };
        var batteryWmi = new AcerBatteryWmi(wmiTransport);
        var fakePower = new FakePowerPlanWatcher { IsOnAcPower = true };

        using var calibration = new BatteryCalibrationController(
            batteryWmi,
            () => HardwareResult<BatteryTelemetry>.Ok(new BatteryTelemetry(
                Percent: 80,
                OnAcPower: fakePower.IsOnAcPower,
                DesignCapacityMwh: 90000,
                FullChargeCapacityMwh: 86000,
                WearPercent: 4.4,
                CycleCount: 18,
                ChargeRateMw: 15000,
                DischargeRateMw: 0)));

        HardwareResult startRes = calibration.StartCalibration();
        Assert.True(startRes.IsOk, startRes.Message);
        Assert.Equal(BatteryCalibrationPhase.ActiveInFirmware, calibration.CurrentStatus.Phase);
        Assert.True(calibration.CurrentStatus.PreviousChargeLimit80);
        Assert.True(wmiTransport.CalibrationActive);
        Assert.False(wmiTransport.ChargeLimitEnabled);

        HardwareResult<BatteryCalibrationStatus> activePoll = calibration.PollStatus();
        Assert.True(activePoll.IsOk);
        Assert.Equal(BatteryCalibrationPhase.ActiveInFirmware, activePoll.Value!.Phase);

        // Firmware completes calibration cycle -> controller must restore prior 80% charge limit over WMI.
        wmiTransport.CalibrationActive = false;
        HardwareResult<BatteryCalibrationStatus> completedPoll = calibration.PollStatus();
        Assert.True(completedPoll.IsOk);
        Assert.Equal(BatteryCalibrationPhase.Completed, completedPoll.Value!.Phase);
        Assert.True(wmiTransport.ChargeLimitEnabled);
        Assert.Contains(((byte)0x01, true), wmiTransport.BatteryControlWrites);

        // Verify AC disconnect mid-calibration aborts and restores 80% charge limit.
        using var abortCalibration = new BatteryCalibrationController(
            batteryWmi,
            () => HardwareResult<BatteryTelemetry>.Ok(new BatteryTelemetry(
                Percent: 60,
                OnAcPower: fakePower.IsOnAcPower,
                DesignCapacityMwh: 90000,
                FullChargeCapacityMwh: 86000,
                WearPercent: 4.4,
                CycleCount: 18,
                ChargeRateMw: 0,
                DischargeRateMw: 20000)));

        Assert.True(abortCalibration.StartCalibration().IsOk);
        Assert.True(abortCalibration.PollStatus().IsOk);
        fakePower.IsOnAcPower = false;

        HardwareResult<BatteryCalibrationStatus> abortedPoll = abortCalibration.PollStatus();
        Assert.True(abortedPoll.IsOk);
        Assert.Equal(BatteryCalibrationPhase.Failed, abortedPoll.Value!.Phase);
        Assert.False(wmiTransport.CalibrationActive);
        Assert.True(wmiTransport.ChargeLimitEnabled);
    }

    private sealed class FakeSessionDisplayWatcher : ISessionDisplayWatcher
    {
        public bool IsSessionLocked { get; private set; }
        public bool IsDisplayOff { get; private set; }
        public event Action<bool>? SessionLockChanged;
        public event Action<bool>? DisplayPowerChanged;

        public void SetSessionLocked(bool locked)
        {
            IsSessionLocked = locked;
            SessionLockChanged?.Invoke(locked);
        }

        public void SetDisplayOff(bool off)
        {
            IsDisplayOff = off;
            DisplayPowerChanged?.Invoke(off);
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task HeadlessIntegration_Milestone3RgbStreaming_CoordinatesScenarioSwitchModeLedYieldAndPauseResume()
    {
        string configPath = Path.Combine(_tempDir, "m3-config.json");
        var store = new AppConfigStore(configPath);
        AppConfig defaults = AppConfig.CreateDefault();

        ScenarioProfile daily = defaults.Scenarios[0];
        ScenarioProfile typingGame = defaults.Scenarios[1] with
        {
            LinkedExecutables = ["hl2.exe"],
            Lighting = new KeyboardLightingConfig(
                ActiveLayer: KeyboardLightingLayer.SoftwareEffect,
                StaticZones: defaults.Scenarios[1].Lighting.StaticZones,
                Pulsar: defaults.Scenarios[1].Lighting.Pulsar,
                SoftwareEffectId: "typing-reactive",
                SoftwareBrightness: 90,
                SoftwareFpsCap: 20,
                PauseSoftwareOnBattery: true,
                SoftwareParameters: SoftwareEffectParameters.CreateDefault()),
        };

        AppConfig savedConfig = defaults with { Scenarios = [daily, typingGame] };
        Assert.True(store.Save(savedConfig).IsOk);
        AppConfig loaded = store.Load().Config;

        var fakeTime = new FakeTimeProvider();
        var wmiTransport = new StatefulFakeWmiTransport();
        var gamingWmi = new AcerGamingWmi(wmiTransport);
        var batteryWmi = new AcerBatteryWmi(wmiTransport);
        var fakeEc = new FakeIt5570EcClient();
        var rgbDriver = new FastKeyboardRgbDriver(fakeEc);
        var fakeNvApi = new FakeNvApiController();
        var fakeDisplay = new FakeDisplayController();
        var fakePower = new FakePowerPlanWatcher { IsOnAcPower = true };
        var fakeProcesses = new FakeProcessSnapshotProvider();
        var winKeyHook = new FakeKeyboardHookNative();
        var typingHook = new FakeKeyboardHookNative();
        using var winKeyFilter = new WindowsKeyFilter(winKeyHook);
        using var typingListener = new TypingActivityListener(typingHook, fakeTime);
        using var sessionWatcher = new FakeSessionDisplayWatcher();
        using var fanEngine = new FanCurveEngine(gamingWmi, fakeTime);
        using var modeLedDaemon = new ModeLedDaemon(
            fakeEc,
            fakeTime,
            settleDelay: TimeSpan.FromMilliseconds(200),
            rgbYieldDuration: TimeSpan.FromMilliseconds(600));
        using var rgbEngine = new RgbAnimationEngine(
            gamingWmi,
            rgbDriver,
            fakeEc,
            modeLedDaemon: modeLedDaemon,
            sessionDisplayWatcher: sessionWatcher,
            typingSource: typingListener,
            timeProvider: fakeTime);

        var renderedFrames = new List<KeyboardZones>();
        rgbEngine.FrameRendered += renderedFrames.Add;

        using var scenarioEngine = new ScenarioEngine(
            gamingWmi,
            fakeNvApi,
            fakeDisplay,
            fanEngine,
            modeLedDaemon,
            fakePower,
            fakeProcesses,
            winKeyFilter,
            batteryWmi,
            rgbEngine);

        // 1. Startup applies Daily Use HardwareStatic via WMI without activating typing hook.
        Assert.True((await scenarioEngine.ApplyConfigAsync(loaded)).IsOk);
        Assert.Equal(KeyboardLightingLayer.HardwareStatic, rgbEngine.CurrentState.ActiveLayer);
        Assert.False(typingListener.IsActive);

        // 2. Game launches -> switches to SoftwareEffect typing-reactive, starts pass-through hook lazily,
        //    and the preset flash of the mode set holds EC keyboard streaming until it is over.
        fakeEc.AppliedCommands.Clear();
        fakeProcesses.Running.Add("hl2.exe");
        Assert.True((await scenarioEngine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal(KeyboardLightingLayer.SoftwareEffect, rgbEngine.CurrentState.ActiveLayer);
        Assert.True(typingListener.IsActive);
        Assert.Equal(1, typingHook.SetHookCount);

        // Trigger a key pulse and confirm strictly pass-through + frame emission.
        Assert.NotNull(typingHook.CapturedProc);
        _ = InvokeHookCallback(typingHook.CapturedProc!, 0x0100, 0x41);
        Assert.Equal(1, typingHook.CallNextHookCount);

        // Simulate an external mode change (e.g., Mode key on AC): frames stay held for 2 s from when the poll sees it.
        fakeEc.CurrentEcMode = ThermalMode.Turbo;
        await modeLedDaemon.PollOnceAsync().WaitAsync(TimeSpan.FromSeconds(2));
        fakeEc.CurrentEcMode = ThermalMode.Performance;
        Task<HardwareResult> pollTask = modeLedDaemon.PollOnceAsync();
        fakeTime.Advance(TimeSpan.FromMilliseconds(200));
        Assert.True((await pollTask.WaitAsync(TimeSpan.FromSeconds(2))).IsOk);

        // Session lock pauses software RGB and stops typing hook immediately; unlock restores it cleanly.
        sessionWatcher.SetSessionLocked(true);
        Assert.True(rgbEngine.CurrentState.IsPaused);
        Assert.False(typingListener.IsActive);
        Assert.Equal(1, typingHook.UnhookCount);

        sessionWatcher.SetSessionLocked(false);
        Assert.False(rgbEngine.CurrentState.IsPaused);
        Assert.True(typingListener.IsActive);

        // Still inside the preset flash (1.7 s after the change was seen): no frames, even after the unlock's repaint.
        int framesBeforeAdvance = renderedFrames.Count;
        fakeTime.Advance(TimeSpan.FromMilliseconds(1500));
        Assert.Equal(framesBeforeAdvance, renderedFrames.Count);

        // Hold expires -> frames resume streaming via EC.
        fakeTime.Advance(TimeSpan.FromMilliseconds(400));
        Assert.True(renderedFrames.Count > framesBeforeAdvance);

        // Battery unplug pauses software RGB and unhooks typing listener cleanly.
        fakePower.RaisePowerSourceChanged(false);
        bool pausedOnBattery = false;
        for (int i = 0; i < 40; i++)
        {
            if (rgbEngine.CurrentState.IsPaused && !typingListener.IsActive)
            {
                pausedOnBattery = true;
                break;
            }

            await Task.Delay(15);
        }

        Assert.True(pausedOnBattery);

        rgbEngine.Dispose();
        scenarioEngine.Dispose();
        fanEngine.Dispose();
        modeLedDaemon.Dispose();
        winKeyFilter.Dispose();
        typingListener.Dispose();
        Assert.False(typingListener.IsActive);
    }
}
