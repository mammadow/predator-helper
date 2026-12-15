using System.Management;
using System.Runtime.InteropServices;

namespace PredatorHelper.Core.Hardware.System;

/// <summary>
/// Reads <c>Win32_ComputerSystem.Manufacturer/Model</c> and <c>Win32_BIOS.SMBIOSBIOSVersion</c>
/// from <c>root\cimv2</c>. These are plain SMBIOS reads; nothing is written.
/// </summary>
public sealed class WmiSystemIdentityReader : ISystemIdentityReader
{
    private const string CimV2Scope = @"root\cimv2";
    private const int HResultAccessDenied = unchecked((int)0x80070005);
    private const int HResultWbemAccessDenied = unchecked((int)0x80041003);

    public HardwareResult<SystemIdentity> Read()
    {
        try
        {
            var scope = new ManagementScope(CimV2Scope);
            scope.Connect();

            string manufacturer = ReadFirstString(scope, "Win32_ComputerSystem", "Manufacturer");
            string model = ReadFirstString(scope, "Win32_ComputerSystem", "Model");
            string biosVersion = ReadFirstString(scope, "Win32_BIOS", "SMBIOSBIOSVersion");

            return HardwareResult<SystemIdentity>.Ok(new SystemIdentity(manufacturer, model, biosVersion));
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            return HardwareResult<SystemIdentity>.Fail(
                HardwareStatus.AccessDenied,
                $"Access denied reading the system model: {ex.Message}");
        }
        catch (Exception ex) when (ex is ManagementException or COMException or PlatformNotSupportedException)
        {
            return HardwareResult<SystemIdentity>.Fail(
                HardwareStatus.Unavailable,
                $"Could not read the system model: {ex.Message}");
        }
    }

    private static string ReadFirstString(ManagementScope scope, string className, string propertyName)
    {
        using var searcher = new ManagementObjectSearcher(
            scope,
            new ObjectQuery($"SELECT {propertyName} FROM {className}"));
        using ManagementObjectCollection results = searcher.Get();
        foreach (ManagementBaseObject item in results)
        {
            using (item)
            {
                string? value = item[propertyName]?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(value))
                {
                    return value;
                }
            }
        }

        return string.Empty;
    }

    private static bool IsAccessDenied(Exception ex) =>
        ex is UnauthorizedAccessException ||
        (ex is ManagementException mex && mex.ErrorCode == ManagementStatus.AccessDenied) ||
        (ex is COMException cex && cex.HResult is HResultAccessDenied or HResultWbemAccessDenied);
}
