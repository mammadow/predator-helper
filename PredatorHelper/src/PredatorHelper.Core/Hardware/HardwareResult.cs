namespace PredatorHelper.Core.Hardware;

public enum HardwareStatus
{
    Ok,
    AccessDenied,
    Unavailable,
    RejectedByFirmware,
    BusError,
    InvalidArgument,
    TransportError,
}

public readonly record struct HardwareResult(
    HardwareStatus Status,
    string? Message = null,
    uint FirmwareCode = 0)
{
    public bool IsOk => Status == HardwareStatus.Ok;

    public static HardwareResult Ok() => new(HardwareStatus.Ok);

    public static HardwareResult Fail(
        HardwareStatus status,
        string? message = null,
        uint firmwareCode = 0) => new(status, message, firmwareCode);
}

public readonly record struct HardwareResult<T>(
    HardwareStatus Status,
    T? Value,
    string? Message = null,
    uint FirmwareCode = 0)
{
    public bool IsOk => Status == HardwareStatus.Ok;

    public static HardwareResult<T> Ok(T value) => new(HardwareStatus.Ok, value);

    public static HardwareResult<T> Fail(
        HardwareStatus status,
        string? message = null,
        uint firmwareCode = 0) => new(status, default, message, firmwareCode);
}
