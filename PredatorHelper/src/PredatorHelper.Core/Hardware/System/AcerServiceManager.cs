using System.Text.Json;

namespace PredatorHelper.Core.Hardware.System;

public sealed record ServiceBackupRecord(
    DateTimeOffset CreatedUtc,
    Dictionary<string, string> ServiceStartTypes,
    Dictionary<string, bool> TaskEnabledStates);

public sealed class AcerServiceManager
{
    public const string InpoutDriverPath = @"C:\Windows\System32\drivers\inpoutx64.sys";
    public const string EcDriverServiceName = "inpoutx64";

    public static string DefaultBackupJsonPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PredatorHelper",
        "service-backup.json");

    public static string DefaultInpoutBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "PredatorHelper",
        "drivers",
        "inpoutx64.sys");

    public static readonly string[] AcerBloatwareServices =
    [
        "AASSvc",
        "ASMSvc",
        "AcerLightingService",
        "AcerCCAgentSvis",
        "AcerQAAgentSvis",
        "AcerDIAgentSvis",
        "AcerServiceSvc",
        "AcerDeviceEnablingServiceV2",
    ];

    public static readonly string[] AcerBloatwareTasks =
    [
        @"\PredatorSenseLauncher",
    ];

    public static readonly string[] AcerBloatwareProcesses =
    [
        "PredatorSense",
        "ACCStd",
        "ACCUserPS",
        "AQAUserPS",
        "OpenRGB",
    ];

    public static readonly string[] OptionalThirdPartyServices =
    [
        "AcerARTAIMMXService",
        "AcerARTAIMMXDriverService",
        "AcerPixyService",
        "DtsApo4Service",
        "Killer Network Service",
        "KAPSService",
        "KNDBWM",
    ];

    private static readonly string[] ConflictingAcerServices =
    [
        "AASSvc",
        "AcerLightingService",
        "AcerCCAgentSvis",
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly IServiceControlBackend _backend;

    public AcerServiceManager()
        : this(new WindowsServiceControlBackend())
    {
    }

    public AcerServiceManager(IServiceControlBackend backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    public IReadOnlyList<ServiceEntryStatus> GetStatusSnapshot()
    {
        var results = new List<ServiceEntryStatus>(
            AcerBloatwareServices.Length + OptionalThirdPartyServices.Length + 1);

        foreach (string serviceName in AcerBloatwareServices)
        {
            results.Add(_backend.QueryService(serviceName, ServiceGroup.AcerBloatware));
        }

        foreach (string serviceName in OptionalThirdPartyServices)
        {
            results.Add(_backend.QueryService(serviceName, ServiceGroup.OptionalThirdParty));
        }

        results.Add(_backend.QueryService(EcDriverServiceName, ServiceGroup.EcDriver));
        return results;
    }

    public bool HasConflictingAcerServicesRunning()
    {
        foreach (string serviceName in ConflictingAcerServices)
        {
            ServiceEntryStatus status = _backend.QueryService(serviceName, ServiceGroup.AcerBloatware);
            if (status.Exists && string.Equals(status.State, "Running", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public HardwareResult DisableAcerBloatware(string backupJsonPath)
    {
        if (string.IsNullOrWhiteSpace(backupJsonPath))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Backup JSON path cannot be empty.");
        }

        HardwareResult backupResult = EnsureBackupCreated(backupJsonPath);
        if (!backupResult.IsOk)
        {
            return backupResult;
        }

        foreach (string serviceName in AcerBloatwareServices)
        {
            ServiceEntryStatus status = _backend.QueryService(serviceName, ServiceGroup.AcerBloatware);
            if (!status.Exists)
            {
                continue;
            }

            HardwareResult stopResult = _backend.StopService(serviceName);
            if (!stopResult.IsOk && stopResult.Status != HardwareStatus.Unavailable)
            {
                return stopResult;
            }

            HardwareResult startTypeResult = _backend.SetServiceStartType(serviceName, "disabled");
            if (!startTypeResult.IsOk && startTypeResult.Status != HardwareStatus.Unavailable)
            {
                return startTypeResult;
            }
        }

        foreach (string taskName in AcerBloatwareTasks)
        {
            HardwareResult taskResult = _backend.SetScheduledTaskEnabled(taskName, enabled: false);
            if (!taskResult.IsOk && taskResult.Status != HardwareStatus.Unavailable)
            {
                return taskResult;
            }
        }

        foreach (string processName in AcerBloatwareProcesses)
        {
            _backend.KillProcessesByName(processName);
        }

        return HardwareResult.Ok();
    }

    public HardwareResult RestoreAcerBloatware(string backupJsonPath)
    {
        if (string.IsNullOrWhiteSpace(backupJsonPath))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Backup JSON path cannot be empty.");
        }

        if (!File.Exists(backupJsonPath))
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, $"Backup file not found: {backupJsonPath}");
        }

        ServiceBackupRecord? record;
        try
        {
            string json = File.ReadAllText(backupJsonPath);
            record = JsonSerializer.Deserialize<ServiceBackupRecord>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, $"Invalid backup JSON: {ex.Message}");
        }
        catch (IOException ex)
        {
            return HardwareResult.Fail(HardwareStatus.TransportError, $"Failed to read backup file: {ex.Message}");
        }

        if (record is null)
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Backup file deserialized to null.");
        }

        if (record.ServiceStartTypes is not null)
        {
            foreach ((string serviceName, string startType) in record.ServiceStartTypes)
            {
                if (!AcerBloatwareServices.Contains(serviceName, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!IsConfigurableStartType(startType))
                {
                    continue;
                }

                string normalizedStartType = startType.Trim().ToLowerInvariant();
                HardwareResult startTypeResult = _backend.SetServiceStartType(serviceName, normalizedStartType);
                if (!startTypeResult.IsOk && startTypeResult.Status != HardwareStatus.Unavailable)
                {
                    return startTypeResult;
                }

                if (string.Equals(normalizedStartType, "auto", StringComparison.OrdinalIgnoreCase))
                {
                    HardwareResult startResult = _backend.StartService(serviceName);
                    if (!startResult.IsOk && startResult.Status != HardwareStatus.Unavailable)
                    {
                        return startResult;
                    }
                }
            }
        }

        if (record.TaskEnabledStates is not null)
        {
            foreach ((string taskName, bool wasEnabled) in record.TaskEnabledStates)
            {
                if (!AcerBloatwareTasks.Contains(taskName, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                HardwareResult taskResult = _backend.SetScheduledTaskEnabled(taskName, wasEnabled);
                if (!taskResult.IsOk && taskResult.Status != HardwareStatus.Unavailable)
                {
                    return taskResult;
                }
            }
        }

        return HardwareResult.Ok();
    }

    public HardwareResult SetOptionalServiceEnabled(string serviceName, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Service name cannot be empty.");
        }

        string? canonicalName = OptionalThirdPartyServices.FirstOrDefault(
            s => string.Equals(s, serviceName, StringComparison.OrdinalIgnoreCase));

        if (canonicalName is null)
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"Service '{serviceName}' is not in the OptionalThirdPartyServices allow-list.");
        }

        ServiceEntryStatus status = _backend.QueryService(canonicalName, ServiceGroup.OptionalThirdParty);
        if (!status.Exists)
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, $"Service '{canonicalName}' is not installed.");
        }

        if (enabled)
        {
            HardwareResult startTypeResult = _backend.SetServiceStartType(canonicalName, "auto");
            if (!startTypeResult.IsOk)
            {
                return startTypeResult;
            }

            return _backend.StartService(canonicalName);
        }

        HardwareResult stopResult = _backend.StopService(canonicalName);
        if (!stopResult.IsOk)
        {
            return stopResult;
        }

        return _backend.SetServiceStartType(canonicalName, "disabled");
    }

    public HardwareResult BackupInpoutDriver(string destinationPath)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Destination path cannot be empty.");
        }

        if (!_backend.FileExists(InpoutDriverPath))
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                $"inpoutx64 driver not found at '{InpoutDriverPath}'.");
        }

        return _backend.CopyFile(InpoutDriverPath, destinationPath);
    }

    public HardwareResult RestoreAndRegisterInpoutDriver(string backupPath)
    {
        if (string.IsNullOrWhiteSpace(backupPath))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Backup path cannot be empty.");
        }

        if (!_backend.FileExists(backupPath))
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                $"Backed-up inpoutx64 driver not found at '{backupPath}'.");
        }

        HardwareResult copyResult = _backend.CopyFile(backupPath, InpoutDriverPath);
        if (!copyResult.IsOk)
        {
            return copyResult;
        }

        return _backend.RegisterKernelDriverService(EcDriverServiceName, InpoutDriverPath);
    }

    private HardwareResult EnsureBackupCreated(string backupJsonPath)
    {
        if (File.Exists(backupJsonPath))
        {
            return HardwareResult.Ok();
        }

        var serviceStartTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string serviceName in AcerBloatwareServices)
        {
            ServiceEntryStatus status = _backend.QueryService(serviceName, ServiceGroup.AcerBloatware);
            if (string.Equals(status.State, "AccessDenied", StringComparison.OrdinalIgnoreCase))
            {
                return HardwareResult.Fail(
                    HardwareStatus.AccessDenied,
                    $"Access denied querying service '{serviceName}' before creating backup.");
            }

            if (status.Exists && IsConfigurableStartType(status.StartType))
            {
                serviceStartTypes[serviceName] = status.StartType.Trim().ToLowerInvariant();
            }
        }

        var taskEnabledStates = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (string taskName in AcerBloatwareTasks)
        {
            taskEnabledStates[taskName] = _backend.IsScheduledTaskEnabled(taskName);
        }

        var record = new ServiceBackupRecord(
            DateTimeOffset.UtcNow,
            serviceStartTypes,
            taskEnabledStates);

        string fullPath = Path.GetFullPath(backupJsonPath);
        string? directory = Path.GetDirectoryName(fullPath);
        string tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonSerializer.Serialize(record, JsonOptions);
            File.WriteAllText(tempPath, json);

            // Never overwrite an existing backup created concurrently or prior to this call.
            if (File.Exists(fullPath))
            {
                TryDeleteFile(tempPath);
                return HardwareResult.Ok();
            }

            File.Move(tempPath, fullPath, overwrite: false);
            return HardwareResult.Ok();
        }
        catch (IOException) when (File.Exists(fullPath))
        {
            TryDeleteFile(tempPath);
            return HardwareResult.Ok();
        }
        catch (UnauthorizedAccessException ex)
        {
            TryDeleteFile(tempPath);
            return HardwareResult.Fail(HardwareStatus.AccessDenied, $"Access denied writing backup '{fullPath}': {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            TryDeleteFile(tempPath);
            return HardwareResult.Fail(HardwareStatus.TransportError, $"Failed to write backup '{fullPath}': {ex.Message}");
        }
    }

    private static bool IsConfigurableStartType(string? startType) =>
        !string.IsNullOrWhiteSpace(startType) &&
        (string.Equals(startType.Trim(), "auto", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(startType.Trim(), "demand", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(startType.Trim(), "disabled", StringComparison.OrdinalIgnoreCase));

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
