using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;

namespace PredatorHelper.Core.Hardware.System;

/// <summary>The laptop model and the BIOS it runs, for the Live Update card.</summary>
public sealed record FirmwareInfo(string Model, string BiosVendor, string BiosVersion, DateOnly? BiosDate)
{
    /// <summary>"V1.20 (2024-05-17)", or just the version when the date is unknown.</summary>
    public string BiosText =>
        BiosDate is { } date
            ? $"{Display(BiosVersion)} ({date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)})"
            : Display(BiosVersion);

    private static string Display(string value) => string.IsNullOrWhiteSpace(value) ? "unknown" : value.Trim();
}

public interface IFirmwareInfoReader
{
    HardwareResult<FirmwareInfo> Read();
}

/// <summary>Used where the BIOS isn't read (tests).</summary>
public sealed class UnavailableFirmwareInfoReader : IFirmwareInfoReader
{
    public static UnavailableFirmwareInfoReader Instance { get; } = new();

    public HardwareResult<FirmwareInfo> Read() =>
        HardwareResult<FirmwareInfo>.Fail(HardwareStatus.Unavailable, "The BIOS version wasn't read.");
}

/// <summary>
/// Reads <c>Win32_ComputerSystem.Model</c> and <c>Win32_BIOS</c> (vendor, version, release date) from
/// <c>root\cimv2</c>. Plain SMBIOS reads; PredatorHelper never flashes firmware or installs drivers.
/// </summary>
public sealed class WmiFirmwareInfoReader : IFirmwareInfoReader
{
    public static WmiFirmwareInfoReader Instance { get; } = new();

    public HardwareResult<FirmwareInfo> Read()
    {
        try
        {
            var scope = new ManagementScope(@"root\cimv2");
            scope.Connect();
            string model = ReadFirst(scope, "Win32_ComputerSystem", "Model");
            string vendor = ReadFirst(scope, "Win32_BIOS", "Manufacturer");
            string version = ReadFirst(scope, "Win32_BIOS", "SMBIOSBIOSVersion");
            DateOnly? date = ParseCimDate(ReadFirst(scope, "Win32_BIOS", "ReleaseDate"));
            return HardwareResult<FirmwareInfo>.Ok(new FirmwareInfo(model, vendor, version, date));
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return HardwareResult<FirmwareInfo>.Fail(HardwareStatus.Unavailable, $"Couldn't read the BIOS version: {ex.Message}");
        }
    }

    /// <summary>The date part of a CIM_DATETIME such as <c>20240517000000.000000+000</c>.</summary>
    public static DateOnly? ParseCimDate(string? value) =>
        value is { Length: >= 8 } &&
        DateOnly.TryParseExact(value[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly date)
            ? date
            : null;

    private static string ReadFirst(ManagementScope scope, string className, string property)
    {
        using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery($"SELECT {property} FROM {className}"));
        using ManagementObjectCollection results = searcher.Get();
        foreach (ManagementBaseObject item in results)
        {
            using (item)
            {
                string? value = item[property]?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(value))
                {
                    return value;
                }
            }
        }

        return string.Empty;
    }
}
