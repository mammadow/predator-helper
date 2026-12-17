using System.Text.Json;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.Tests.Hardware.System;

public sealed class AcerServiceManagerTests : IDisposable
{
    private readonly string _tempDir;

    public AcerServiceManagerTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "PredatorHelperTests_" + Guid.NewGuid().ToString("N"));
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
            // Best-effort cleanup of temp test directory.
        }
    }

    [Fact]
    public void DisableAcerBloatware_BacksUpOriginals_DisablesOnlyAcerGroup_NeverTouchesOptionalThirdParty()
    {
        var backend = FakeServiceControlBackend.CreateWithAllServicesAutoRunning();
        var manager = new AcerServiceManager(backend);
        string backupPath = Path.Combine(_tempDir, "service-backup.json");

        HardwareResult result = manager.DisableAcerBloatware(backupPath);

        Assert.True(result.IsOk, result.Message);
        Assert.True(File.Exists(backupPath));

        foreach (string acerService in AcerServiceManager.AcerBloatwareServices)
        {
            ServiceEntryStatus status = backend.GetService(acerService);
            Assert.Equal("Stopped", status.State);
            Assert.Equal("disabled", status.StartType);
            Assert.Contains(acerService, backend.StoppedServices);
        }

        Assert.False(backend.IsScheduledTaskEnabled(@"\PredatorSenseLauncher"));

        foreach (string proc in AcerServiceManager.AcerBloatwareProcesses)
        {
            Assert.Contains(proc, backend.KilledProcesses);
        }

        string json = File.ReadAllText(backupPath);
        ServiceBackupRecord? backup = JsonSerializer.Deserialize<ServiceBackupRecord>(json);
        Assert.NotNull(backup);
        Assert.Equal(AcerServiceManager.AcerBloatwareServices.Length, backup!.ServiceStartTypes.Count);
        foreach (string acerService in AcerServiceManager.AcerBloatwareServices)
        {
            Assert.Equal("auto", backup.ServiceStartTypes[acerService]);
        }

        Assert.True(backup.TaskEnabledStates[@"\PredatorSenseLauncher"]);

        foreach (string optionalService in AcerServiceManager.OptionalThirdPartyServices)
        {
            ServiceEntryStatus status = backend.GetService(optionalService);
            Assert.Equal("Running", status.State);
            Assert.Equal("auto", status.StartType);
            Assert.DoesNotContain(optionalService, backend.StoppedServices);
            Assert.DoesNotContain(optionalService, backend.StartTypeChanges);
        }
    }

    [Fact]
    public void DisableAcerBloatware_CalledTwice_PreservesOriginalBackupFile()
    {
        var backend = FakeServiceControlBackend.CreateWithAllServicesAutoRunning();
        var manager = new AcerServiceManager(backend);
        string backupPath = Path.Combine(_tempDir, "service-backup.json");

        HardwareResult first = manager.DisableAcerBloatware(backupPath);
        Assert.True(first.IsOk, first.Message);

        HardwareResult second = manager.DisableAcerBloatware(backupPath);
        Assert.True(second.IsOk, second.Message);

        string json = File.ReadAllText(backupPath);
        ServiceBackupRecord? backup = JsonSerializer.Deserialize<ServiceBackupRecord>(json);
        Assert.NotNull(backup);
        foreach (string acerService in AcerServiceManager.AcerBloatwareServices)
        {
            Assert.Equal("auto", backup!.ServiceStartTypes[acerService]);
        }

        Assert.True(backup!.TaskEnabledStates[@"\PredatorSenseLauncher"]);

        HardwareResult restore = manager.RestoreAcerBloatware(backupPath);
        Assert.True(restore.IsOk, restore.Message);

        foreach (string acerService in AcerServiceManager.AcerBloatwareServices)
        {
            ServiceEntryStatus status = backend.GetService(acerService);
            Assert.Equal("auto", status.StartType);
            Assert.Equal("Running", status.State);
            Assert.Contains(acerService, backend.StartedServices);
        }

        Assert.True(backend.IsScheduledTaskEnabled(@"\PredatorSenseLauncher"));
    }

    [Theory]
    [InlineData("AASSvc")]
    [InlineData("Spooler")]
    [InlineData("inpoutx64")]
    [InlineData("KillerNetworkService")]
    [InlineData("")]
    public void SetOptionalServiceEnabled_RejectsUnknownOrAcerBloatwareService(string serviceName)
    {
        var backend = FakeServiceControlBackend.CreateWithAllServicesAutoRunning();
        var manager = new AcerServiceManager(backend);

        HardwareResult disableResult = manager.SetOptionalServiceEnabled(serviceName, enabled: false);
        HardwareResult enableResult = manager.SetOptionalServiceEnabled(serviceName, enabled: true);

        Assert.Equal(HardwareStatus.InvalidArgument, disableResult.Status);
        Assert.Equal(HardwareStatus.InvalidArgument, enableResult.Status);
        Assert.Empty(backend.StoppedServices);
        Assert.Empty(backend.StartedServices);
        Assert.Empty(backend.StartTypeChanges);
    }

    [Fact]
    public void OptionalThirdPartyServices_UsesVerifiedKillerServiceNameWithSpaces()
    {
        Assert.Contains("Killer Network Service", AcerServiceManager.OptionalThirdPartyServices);
        Assert.DoesNotContain("KillerNetworkService", AcerServiceManager.OptionalThirdPartyServices);
    }

    [Fact]
    public void SetOptionalServiceEnabled_TogglesValidOptionalService()
    {
        var backend = FakeServiceControlBackend.CreateWithAllServicesAutoRunning();
        var manager = new AcerServiceManager(backend);

        HardwareResult disableResult = manager.SetOptionalServiceEnabled("Killer Network Service", enabled: false);
        Assert.True(disableResult.IsOk, disableResult.Message);
        Assert.Equal("Stopped", backend.GetService("Killer Network Service").State);
        Assert.Equal("disabled", backend.GetService("Killer Network Service").StartType);

        HardwareResult enableResult = manager.SetOptionalServiceEnabled("Killer Network Service", enabled: true);
        Assert.True(enableResult.IsOk, enableResult.Message);
        Assert.Equal("Running", backend.GetService("Killer Network Service").State);
        Assert.Equal("auto", backend.GetService("Killer Network Service").StartType);
    }

    [Fact]
    public void BackupInpoutDriver_CopiesSystemDriverWhenPresent_AndReturnsUnavailableWhenMissing()
    {
        const string systemDriverPath = @"C:\Windows\System32\drivers\inpoutx64.sys";
        string destinationPath = Path.Combine(_tempDir, "backups", "inpoutx64.sys");

        var missingBackend = new FakeServiceControlBackend();
        var missingManager = new AcerServiceManager(missingBackend);

        HardwareResult missingResult = missingManager.BackupInpoutDriver(destinationPath);
        Assert.Equal(HardwareStatus.Unavailable, missingResult.Status);
        Assert.Empty(missingBackend.CopiedFiles);

        var presentBackend = new FakeServiceControlBackend();
        presentBackend.Files.Add(systemDriverPath);
        var presentManager = new AcerServiceManager(presentBackend);

        HardwareResult presentResult = presentManager.BackupInpoutDriver(destinationPath);
        Assert.True(presentResult.IsOk, presentResult.Message);
        Assert.Single(presentBackend.CopiedFiles);
        Assert.Equal((systemDriverPath, destinationPath), presentBackend.CopiedFiles[0]);
    }

    [Fact]
    public void GetStatusSnapshot_QueriesAcerOptionalAndInpoutDriverGroups()
    {
        var backend = FakeServiceControlBackend.CreateWithAllServicesAutoRunning();
        backend.SetService("inpoutx64", ServiceGroup.EcDriver, exists: true, state: "Running", startType: "demand");
        var manager = new AcerServiceManager(backend);

        IReadOnlyList<ServiceEntryStatus> snapshot = manager.GetStatusSnapshot();

        int expectedCount =
            AcerServiceManager.AcerBloatwareServices.Length +
            AcerServiceManager.OptionalThirdPartyServices.Length +
            1;
        Assert.Equal(expectedCount, snapshot.Count);

        foreach (string acer in AcerServiceManager.AcerBloatwareServices)
        {
            Assert.Contains(snapshot, s => s.Name == acer && s.Group == ServiceGroup.AcerBloatware);
        }

        foreach (string optional in AcerServiceManager.OptionalThirdPartyServices)
        {
            Assert.Contains(snapshot, s => s.Name == optional && s.Group == ServiceGroup.OptionalThirdParty);
        }

        Assert.Contains(snapshot, s => s.Name == "inpoutx64" && s.Group == ServiceGroup.EcDriver && s.Exists);
    }

    [Fact]
    public void HasConflictingAcerServicesRunning_DetectsOnlyConflictingServices()
    {
        var backend = new FakeServiceControlBackend();
        foreach (string svc in AcerServiceManager.AcerBloatwareServices)
        {
            backend.SetService(svc, ServiceGroup.AcerBloatware, exists: true, state: "Stopped", startType: "disabled");
        }

        var manager = new AcerServiceManager(backend);
        Assert.False(manager.HasConflictingAcerServicesRunning());

        // Non-conflicting Acer service running should still return false.
        backend.SetService("ASMSvc", ServiceGroup.AcerBloatware, exists: true, state: "Running", startType: "auto");
        Assert.False(manager.HasConflictingAcerServicesRunning());

        // Conflicting services: AASSvc, AcerLightingService, AcerCCAgentSvis.
        backend.SetService("AcerLightingService", ServiceGroup.AcerBloatware, exists: true, state: "Running", startType: "auto");
        Assert.True(manager.HasConflictingAcerServicesRunning());
    }

    [Fact]
    public void RestoreAcerBloatware_ReturnsUnavailableWhenBackupFileMissing()
    {
        var backend = FakeServiceControlBackend.CreateWithAllServicesAutoRunning();
        var manager = new AcerServiceManager(backend);
        string missingBackup = Path.Combine(_tempDir, "does-not-exist.json");

        HardwareResult result = manager.RestoreAcerBloatware(missingBackup);

        Assert.Equal(HardwareStatus.Unavailable, result.Status);
    }

    [Fact]
    public void DisableAcerBloatware_SkipsMissingServices_AndPropagatesAccessDenied()
    {
        var partialBackend = new FakeServiceControlBackend();
        partialBackend.SetService("AASSvc", ServiceGroup.AcerBloatware, exists: true, state: "Running", startType: "auto");
        var partialManager = new AcerServiceManager(partialBackend);
        string partialBackup = Path.Combine(_tempDir, "partial-backup.json");

        HardwareResult partialResult = partialManager.DisableAcerBloatware(partialBackup);
        Assert.True(partialResult.IsOk, partialResult.Message);
        Assert.Equal("Stopped", partialBackend.GetService("AASSvc").State);
        Assert.Equal("disabled", partialBackend.GetService("AASSvc").StartType);

        var deniedBackend = FakeServiceControlBackend.CreateWithAllServicesAutoRunning();
        deniedBackend.AccessDeniedOnStop = true;
        var deniedManager = new AcerServiceManager(deniedBackend);
        string deniedBackup = Path.Combine(_tempDir, "denied-backup.json");

        HardwareResult deniedResult = deniedManager.DisableAcerBloatware(deniedBackup);
        Assert.Equal(HardwareStatus.AccessDenied, deniedResult.Status);
    }

    [Fact]
    public void DisableAcerBloatware_WhenQueryServiceHitsAccessDenied_FailsWithoutCreatingBackupFile()
    {
        var backend = FakeServiceControlBackend.CreateWithAllServicesAutoRunning();
        backend.SetService("AASSvc", ServiceGroup.AcerBloatware, exists: true, state: "AccessDenied", startType: "unknown");
        var manager = new AcerServiceManager(backend);
        string backupPath = Path.Combine(_tempDir, "non-elevated-backup.json");

        HardwareResult result = manager.DisableAcerBloatware(backupPath);

        Assert.Equal(HardwareStatus.AccessDenied, result.Status);
        Assert.False(File.Exists(backupPath));
        Assert.Empty(backend.StoppedServices);
        Assert.Empty(backend.StartTypeChanges);
    }

    [Fact]
    public void RestoreAcerBloatware_DemandAndDisabledServices_SetStartTypeWithoutStarting()
    {
        var backend = new FakeServiceControlBackend();
        backend.SetService("AASSvc", ServiceGroup.AcerBloatware, exists: true, state: "Stopped", startType: "disabled");
        backend.SetService("ASMSvc", ServiceGroup.AcerBloatware, exists: true, state: "Stopped", startType: "disabled");
        backend.SetService("AcerLightingService", ServiceGroup.AcerBloatware, exists: true, state: "Stopped", startType: "disabled");

        var backupRecord = new ServiceBackupRecord(
            DateTimeOffset.UtcNow,
            new Dictionary<string, string>
            {
                ["AASSvc"] = "auto",
                ["ASMSvc"] = "demand",
                ["AcerLightingService"] = "disabled",
            },
            new Dictionary<string, bool>());

        string backupPath = Path.Combine(_tempDir, "restore-mixed.json");
        File.WriteAllText(backupPath, JsonSerializer.Serialize(backupRecord));

        var manager = new AcerServiceManager(backend);
        HardwareResult result = manager.RestoreAcerBloatware(backupPath);

        Assert.True(result.IsOk, result.Message);
        Assert.Equal("auto", backend.GetService("AASSvc").StartType);
        Assert.Equal("demand", backend.GetService("ASMSvc").StartType);
        Assert.Equal("disabled", backend.GetService("AcerLightingService").StartType);

        Assert.Single(backend.StartedServices);
        Assert.Contains("AASSvc", backend.StartedServices);
        Assert.DoesNotContain("ASMSvc", backend.StartedServices);
        Assert.DoesNotContain("AcerLightingService", backend.StartedServices);
    }

    [Theory]
    [InlineData("{not-valid-json")]
    [InlineData("null")]
    public void RestoreAcerBloatware_CorruptOrNullJson_ReturnsInvalidArgument(string rawJson)
    {
        var backend = FakeServiceControlBackend.CreateWithAllServicesAutoRunning();
        var manager = new AcerServiceManager(backend);
        string backupPath = Path.Combine(_tempDir, "corrupt-backup.json");
        File.WriteAllText(backupPath, rawJson);

        HardwareResult result = manager.RestoreAcerBloatware(backupPath);

        Assert.Equal(HardwareStatus.InvalidArgument, result.Status);
        Assert.Empty(backend.StartTypeChanges);
        Assert.Empty(backend.StartedServices);
    }

    [Fact]
    public void SetOptionalServiceEnabled_WhenAllowListedServiceNotInstalled_ReturnsUnavailable()
    {
        var backend = new FakeServiceControlBackend();
        var manager = new AcerServiceManager(backend);

        HardwareResult enableResult = manager.SetOptionalServiceEnabled("Killer Network Service", enabled: true);
        HardwareResult disableResult = manager.SetOptionalServiceEnabled("Killer Network Service", enabled: false);

        Assert.Equal(HardwareStatus.Unavailable, enableResult.Status);
        Assert.Equal(HardwareStatus.Unavailable, disableResult.Status);
        Assert.Empty(backend.StartTypeChanges);
        Assert.Empty(backend.StartedServices);
        Assert.Empty(backend.StoppedServices);
    }

    [Fact]
    public void WindowsServiceControlBackend_HandlesInvalidCopyPathAndMissingScheduledTaskCleanly()
    {
        var realBackend = new WindowsServiceControlBackend();
        string sourceFile = Path.Combine(_tempDir, "source.bin");
        File.WriteAllText(sourceFile, "test");

        HardwareResult invalidCopy = realBackend.CopyFile(sourceFile, Path.Combine(_tempDir, "bad\0dest.bin"));
        Assert.Equal(HardwareStatus.InvalidArgument, invalidCopy.Status);

        const string missingTask = @"\__PredatorHelper_NonExistent_Task__";
        Assert.False(realBackend.IsScheduledTaskEnabled(missingTask));
        HardwareResult missingTaskResult = realBackend.SetScheduledTaskEnabled(missingTask, enabled: false);
        Assert.Equal(HardwareStatus.Unavailable, missingTaskResult.Status);
    }

    [Fact]
    public void WindowsServiceControlBackend_RunsScFromSystem32()
    {
        string path = WindowsServiceControlBackend.ServiceControlExePath;

        Assert.True(Path.IsPathFullyQualified(path));
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.System), Path.GetDirectoryName(path), ignoreCase: true);
        Assert.Equal("sc.exe", Path.GetFileName(path), ignoreCase: true);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void RestoreAndRegisterInpoutDriver_CopiesBackupDriver_AndRegistersAutoKernelService()
    {
        var backend = new FakeServiceControlBackend();
        string backupPath = Path.Combine(_tempDir, "drivers", "inpoutx64.sys");
        backend.Files.Add(backupPath);
        var manager = new AcerServiceManager(backend);

        HardwareResult missing = manager.RestoreAndRegisterInpoutDriver(Path.Combine(_tempDir, "missing.sys"));
        Assert.Equal(HardwareStatus.Unavailable, missing.Status);

        HardwareResult restored = manager.RestoreAndRegisterInpoutDriver(backupPath);
        Assert.True(restored.IsOk, restored.Message);
        Assert.Contains((backupPath, AcerServiceManager.InpoutDriverPath), backend.CopiedFiles);
        Assert.Contains((AcerServiceManager.EcDriverServiceName, AcerServiceManager.InpoutDriverPath), backend.RegisteredKernelDrivers);
    }

    private sealed class FakeServiceControlBackend : IServiceControlBackend
    {
        private readonly Dictionary<string, ServiceEntryStatus> _services = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, bool> _tasks = new(StringComparer.OrdinalIgnoreCase);

        public bool AccessDeniedOnStop { get; set; }

        public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> StoppedServices { get; } = new();
        public List<string> StartedServices { get; } = new();
        public List<string> StartTypeChanges { get; } = new();
        public List<string> KilledProcesses { get; } = new();
        public List<(string Source, string Destination)> CopiedFiles { get; } = new();
        public List<(string ServiceName, string DriverPath)> RegisteredKernelDrivers { get; } = new();

        public static FakeServiceControlBackend CreateWithAllServicesAutoRunning()
        {
            var backend = new FakeServiceControlBackend();
            foreach (string svc in AcerServiceManager.AcerBloatwareServices)
            {
                backend.SetService(svc, ServiceGroup.AcerBloatware, exists: true, state: "Running", startType: "auto");
            }

            foreach (string svc in AcerServiceManager.OptionalThirdPartyServices)
            {
                backend.SetService(svc, ServiceGroup.OptionalThirdParty, exists: true, state: "Running", startType: "auto");
            }

            foreach (string task in AcerServiceManager.AcerBloatwareTasks)
            {
                backend._tasks[task] = true;
            }

            return backend;
        }

        public void SetService(string name, ServiceGroup group, bool exists, string state, string startType)
        {
            _services[name] = new ServiceEntryStatus(name, group, exists, state, startType);
        }

        public ServiceEntryStatus GetService(string name) => _services[name];

        public ServiceEntryStatus QueryService(string serviceName, ServiceGroup group)
        {
            if (_services.TryGetValue(serviceName, out ServiceEntryStatus status))
            {
                return status with { Group = group };
            }

            return new ServiceEntryStatus(serviceName, group, Exists: false, State: "NotInstalled", StartType: "unknown");
        }

        public HardwareResult StopService(string serviceName)
        {
            if (AccessDeniedOnStop)
            {
                return HardwareResult.Fail(HardwareStatus.AccessDenied, $"Access denied stopping {serviceName}.");
            }

            if (!_services.TryGetValue(serviceName, out ServiceEntryStatus status) || !status.Exists)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, $"Service {serviceName} not found.");
            }

            StoppedServices.Add(serviceName);
            _services[serviceName] = status with { State = "Stopped" };
            return HardwareResult.Ok();
        }

        public HardwareResult StartService(string serviceName)
        {
            if (!_services.TryGetValue(serviceName, out ServiceEntryStatus status) || !status.Exists)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, $"Service {serviceName} not found.");
            }

            StartedServices.Add(serviceName);
            _services[serviceName] = status with { State = "Running" };
            return HardwareResult.Ok();
        }

        public HardwareResult SetServiceStartType(string serviceName, string startType)
        {
            if (!_services.TryGetValue(serviceName, out ServiceEntryStatus status) || !status.Exists)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, $"Service {serviceName} not found.");
            }

            StartTypeChanges.Add(serviceName);
            _services[serviceName] = status with { StartType = startType };
            return HardwareResult.Ok();
        }

        public bool IsScheduledTaskEnabled(string taskName) =>
            _tasks.TryGetValue(taskName, out bool enabled) && enabled;

        public HardwareResult SetScheduledTaskEnabled(string taskName, bool enabled)
        {
            if (!_tasks.ContainsKey(taskName))
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, $"Task {taskName} not found.");
            }

            _tasks[taskName] = enabled;
            return HardwareResult.Ok();
        }

        public int KillProcessesByName(string processName)
        {
            KilledProcesses.Add(processName);
            return 1;
        }

        public bool FileExists(string path) => Files.Contains(path);

        public HardwareResult CopyFile(string source, string destination)
        {
            if (!Files.Contains(source))
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, $"Source missing: {source}");
            }

            CopiedFiles.Add((source, destination));
            return HardwareResult.Ok();
        }

        public HardwareResult RegisterKernelDriverService(string serviceName, string driverPath)
        {
            RegisteredKernelDrivers.Add((serviceName, driverPath));
            _services[serviceName] = new ServiceEntryStatus(serviceName, ServiceGroup.EcDriver, Exists: true, State: "Running", StartType: "auto");
            return HardwareResult.Ok();
        }
    }
}
