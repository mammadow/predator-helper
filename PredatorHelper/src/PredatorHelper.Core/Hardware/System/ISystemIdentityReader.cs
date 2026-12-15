namespace PredatorHelper.Core.Hardware.System;

/// <summary>Manufacturer, model and BIOS version as the firmware reports them through SMBIOS.</summary>
public sealed record SystemIdentity(string Manufacturer, string Model, string BiosVersion)
{
    /// <summary>
    /// Key for remembering a per-machine decision. It includes the BIOS version, so a BIOS update
    /// counts as different hardware and is checked again.
    /// </summary>
    public string Id => $"{Manufacturer.Trim()} | {Model.Trim()} | {BiosVersion.Trim()}";

    public override string ToString() =>
        $"{Display(Manufacturer)} {Display(Model)} (BIOS {Display(BiosVersion)})";

    private static string Display(string value) =>
        string.IsNullOrWhiteSpace(value) ? "?" : value.Trim();
}

/// <summary>
/// Reads which machine PredatorHelper runs on. Read-only: implementations must never touch
/// Acer WMI, the EC or anything else that changes hardware state.
/// </summary>
public interface ISystemIdentityReader
{
    HardwareResult<SystemIdentity> Read();
}
