namespace PredatorHelper.Core.Hardware.System;

public enum ServiceGroup
{
    AcerBloatware,
    OptionalThirdParty,
    EcDriver,
}

public readonly record struct ServiceEntryStatus(
    string Name,
    ServiceGroup Group,
    bool Exists,
    string State,
    string StartType);

public interface IServiceControlBackend
{
    ServiceEntryStatus QueryService(string serviceName, ServiceGroup group);

    HardwareResult StopService(string serviceName);

    HardwareResult StartService(string serviceName);

    HardwareResult SetServiceStartType(string serviceName, string startType);

    bool IsScheduledTaskEnabled(string taskName);

    HardwareResult SetScheduledTaskEnabled(string taskName, bool enabled);

    int KillProcessesByName(string processName);

    bool FileExists(string path);

    HardwareResult CopyFile(string source, string destination);

    HardwareResult RegisterKernelDriverService(string serviceName, string driverPath) =>
        HardwareResult.Fail(HardwareStatus.Unavailable, "Kernel driver registration is not supported by this backend.");
}
