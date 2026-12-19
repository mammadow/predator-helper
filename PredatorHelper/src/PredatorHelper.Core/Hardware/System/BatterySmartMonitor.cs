using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;

namespace PredatorHelper.Core.Hardware.System;

public readonly record struct BatteryTelemetry(
    int? Percent,
    bool? OnAcPower,
    int? DesignCapacityMwh,
    int? FullChargeCapacityMwh,
    double? WearPercent,
    int? CycleCount,
    int? ChargeRateMw,
    int? DischargeRateMw);

/// <param name="WearPercent">The drive's "percentage used" of its rated life; it can pass 100.</param>
public readonly record struct NvmeSmartSummary(
    string Model,
    string DeviceId,
    bool Healthy,
    int? TemperatureC,
    int? WearPercent)
{
    /// <summary>Life left, 100 minus <see cref="WearPercent"/> and never below 0, as CrystalDiskInfo's health shows it.</summary>
    public int? HealthPercent => WearPercent is int used ? Math.Max(0, 100 - used) : null;
}

public sealed class BatterySmartMonitor
{
    private const string RootWmiScope = @"root\wmi";
    private const string RootCimV2Scope = @"root\cimv2";
    private const string RootStorageScope = @"root\Microsoft\Windows\Storage";
    private const ushort BusTypeNvme = 17;
    private const ushort HealthStatusHealthy = 0;

    private const int HResultAccessDenied = unchecked((int)0x80070005);
    private const int HResultWbemAccessDenied = unchecked((int)0x80041003);

    public static double? ComputeWearPercent(int designMwh, int fullChargeMwh)
    {
        if (designMwh <= 0 || fullChargeMwh < 0)
        {
            return null;
        }

        if (fullChargeMwh >= designMwh)
        {
            return 0.0;
        }

        double wear = ((double)(designMwh - fullChargeMwh) * 100.0) / designMwh;
        return Math.Clamp(wear, 0.0, 100.0);
    }

    public HardwareResult<BatteryTelemetry> ReadBatteryTelemetry()
    {
        int? percent = null;
        bool? onAcPower = null;
        int? designMwh = null;
        int? fullChargeMwh = null;
        int? cycleCount = null;
        int? chargeRateMw = null;
        int? dischargeRateMw = null;
        int? remainingCapacityMwh = null;
        bool hasAnyBatteryData = false;
        bool sawAccessDenied = false;

        if (NativeMethods.GetSystemPowerStatus(out SystemPowerStatus powerStatus))
        {
            if (powerStatus.ACLineStatus == 0)
            {
                onAcPower = false;
            }
            else if (powerStatus.ACLineStatus == 1)
            {
                onAcPower = true;
            }

            if ((powerStatus.BatteryFlag & 128) == 0 && powerStatus.BatteryLifePercent <= 100)
            {
                percent = powerStatus.BatteryLifePercent;
                hasAnyBatteryData = true;
            }
        }

        TryReadFirstInstance(
            RootCimV2Scope,
            "Win32_Battery",
            obj =>
            {
                hasAnyBatteryData = true;
                percent ??= TryReadInt32(obj["EstimatedChargeRemaining"]);
                if (onAcPower is null && TryReadInt32(obj["BatteryStatus"]) is int status)
                {
                    onAcPower = status is 2 or 6 or 7 or 8 or 9;
                }
            },
            ref sawAccessDenied);

        TryReadFirstInstance(
            RootWmiScope,
            "BatteryStaticData",
            obj =>
            {
                hasAnyBatteryData = true;
                designMwh = TryReadCapacityOrRate(obj["DesignedCapacity"]);
            },
            ref sawAccessDenied);

        TryReadFirstInstance(
            RootWmiScope,
            "BatteryFullChargedCapacity",
            obj =>
            {
                hasAnyBatteryData = true;
                fullChargeMwh = TryReadCapacityOrRate(obj["FullChargedCapacity"]);
            },
            ref sawAccessDenied);

        TryReadFirstInstance(
            RootWmiScope,
            "BatteryCycleCount",
            obj =>
            {
                hasAnyBatteryData = true;
                cycleCount = TryReadCapacityOrRate(obj["CycleCount"]);
            },
            ref sawAccessDenied);

        TryReadFirstInstance(
            RootWmiScope,
            "BatteryStatus",
            obj =>
            {
                hasAnyBatteryData = true;
                if (obj["PowerOnline"] is bool powerOnline)
                {
                    onAcPower = powerOnline;
                }

                remainingCapacityMwh = TryReadCapacityOrRate(obj["RemainingCapacity"]);
                chargeRateMw = TryReadCapacityOrRate(obj["ChargeRate"]);
                dischargeRateMw = TryReadCapacityOrRate(obj["DischargeRate"]);
            },
            ref sawAccessDenied);

        if (!hasAnyBatteryData)
        {
            return sawAccessDenied
                ? HardwareResult<BatteryTelemetry>.Fail(
                    HardwareStatus.AccessDenied,
                    "Access denied reading battery WMI telemetry.")
                : HardwareResult<BatteryTelemetry>.Fail(
                    HardwareStatus.Unavailable,
                    "No system battery detected.");
        }

        if (percent is null &&
            remainingCapacityMwh is int rem &&
            fullChargeMwh is int full &&
            full > 0)
        {
            percent = Math.Clamp((int)Math.Round((rem * 100.0) / full, MidpointRounding.AwayFromZero), 0, 100);
        }

        double? wearPercent = designMwh is int design && fullChargeMwh is int fullCap
            ? ComputeWearPercent(design, fullCap)
            : null;

        return HardwareResult<BatteryTelemetry>.Ok(new BatteryTelemetry(
            Percent: percent,
            OnAcPower: onAcPower,
            DesignCapacityMwh: designMwh,
            FullChargeCapacityMwh: fullChargeMwh,
            WearPercent: wearPercent,
            CycleCount: cycleCount,
            ChargeRateMw: chargeRateMw,
            DischargeRateMw: dischargeRateMw));
    }

    /// <summary>
    /// Charge level and AC state from <c>GetSystemPowerStatus</c> only. It makes no WMI queries, so it is cheap
    /// enough for every background tick; capacity, wear, cycle count and rates need <see cref="ReadBatteryTelemetry"/>.
    /// </summary>
    public HardwareResult<BatteryTelemetry> ReadBatteryBasic()
    {
        if (!NativeMethods.GetSystemPowerStatus(out SystemPowerStatus powerStatus))
        {
            return HardwareResult<BatteryTelemetry>.Fail(HardwareStatus.Unavailable, "GetSystemPowerStatus failed.");
        }

        // BatteryFlag 128 = no system battery, 255 = status unknown.
        if ((powerStatus.BatteryFlag & 128) != 0 || powerStatus.BatteryLifePercent > 100)
        {
            return HardwareResult<BatteryTelemetry>.Fail(HardwareStatus.Unavailable, "Windows didn't report a battery charge level.");
        }

        bool? onAcPower = powerStatus.ACLineStatus switch
        {
            0 => false,
            1 => true,
            _ => null,
        };

        return HardwareResult<BatteryTelemetry>.Ok(new BatteryTelemetry(
            Percent: powerStatus.BatteryLifePercent,
            OnAcPower: onAcPower,
            DesignCapacityMwh: null,
            FullChargeCapacityMwh: null,
            WearPercent: null,
            CycleCount: null,
            ChargeRateMw: null,
            DischargeRateMw: null));
    }

    /// <summary>
    /// NVMe drives with their health, temperature and wear. Temperature and wear come from each drive's own health log
    /// (<see cref="NvmeHealthLogReader"/>); Windows' reliability counters are only the fallback, as they can be fixed,
    /// wrong values (60 °C and 0 % for both drives of a PHN16-71).
    /// </summary>
    public HardwareResult<IReadOnlyList<NvmeSmartSummary>> ReadNvmeHealth()
    {
        try
        {
            var scope = new ManagementScope(RootStorageScope);
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT FriendlyName, DeviceId, BusType, HealthStatus, ObjectId FROM MSFT_PhysicalDisk"));
            using ManagementObjectCollection disks = searcher.Get();

            var results = new List<NvmeSmartSummary>();
            Dictionary<string, ReliabilitySample>? reliabilityByDeviceId = null;
            foreach (ManagementBaseObject item in disks)
            {
                using (item)
                {
                    int? busType = TryReadInt32(item["BusType"]);
                    if (busType != BusTypeNvme)
                    {
                        continue;
                    }

                    string model = (item["FriendlyName"]?.ToString() ?? string.Empty).Trim();
                    if (model.Length == 0)
                    {
                        model = "NVMe Drive";
                    }

                    string deviceId = (item["DeviceId"]?.ToString() ?? string.Empty).Trim();
                    int? healthStatus = TryReadInt32(item["HealthStatus"]);
                    bool healthy = healthStatus is null || healthStatus == HealthStatusHealthy;

                    int? tempC = null;
                    int? wearPercent = null;

                    // A local disk's DeviceId is its disk number (\\.\PhysicalDriveN).
                    if (TryReadHealthLog(deviceId, out NvmeHealthLog log))
                    {
                        tempC = log.TemperatureC;
                        wearPercent = log.PercentageUsed;
                        healthy &= !log.HasHealthWarning;
                    }
                    else
                    {
                        reliabilityByDeviceId ??= TryReadReliabilityCounters();
                        if (reliabilityByDeviceId.TryGetValue(deviceId, out ReliabilitySample sample))
                        {
                            tempC = sample.TemperatureC;
                            wearPercent = sample.WearPercent;
                        }
                        else if (item is ManagementObject diskObj)
                        {
                            (tempC, wearPercent) = TryReadAssociatedReliability(diskObj);
                        }
                    }

                    results.Add(new NvmeSmartSummary(
                        Model: model,
                        DeviceId: deviceId,
                        Healthy: healthy,
                        TemperatureC: tempC,
                        WearPercent: wearPercent));
                }
            }

            return HardwareResult<IReadOnlyList<NvmeSmartSummary>>.Ok(results);
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            return HardwareResult<IReadOnlyList<NvmeSmartSummary>>.Fail(
                HardwareStatus.AccessDenied,
                $"Access denied querying NVMe health: {ex.Message}");
        }
        catch (Exception ex) when (IsUnavailableOrTransport(ex))
        {
            return TryReadFallbackDiskDriveHealth(ex);
        }
    }

    /// <summary>
    /// <paramref name="drives"/> from <see cref="ReadNvmeHealth"/> with temperature and wear read again from each
    /// drive's health log, without the WMI query: that's one request to each drive, cheap enough to repeat every few
    /// seconds while a window shows the temperatures. A drive whose log can't be read keeps its last values, and a
    /// drive the log now flags turns unhealthy.
    /// </summary>
    public static IReadOnlyList<NvmeSmartSummary> RefreshNvmeTemperatures(IReadOnlyList<NvmeSmartSummary> drives) =>
        RefreshNvmeTemperatures(drives, NvmeHealthLogReader.Read);

    internal static IReadOnlyList<NvmeSmartSummary> RefreshNvmeTemperatures(
        IReadOnlyList<NvmeSmartSummary> drives,
        Func<int, HardwareResult<NvmeHealthLog>> readLog)
    {
        ArgumentNullException.ThrowIfNull(drives);
        ArgumentNullException.ThrowIfNull(readLog);

        var refreshed = new NvmeSmartSummary[drives.Count];
        for (int i = 0; i < drives.Count; i++)
        {
            NvmeSmartSummary drive = drives[i];
            refreshed[i] = TryParseDiskNumber(drive.DeviceId ?? string.Empty, out int disk) &&
                           readLog(disk) is { IsOk: true } read
                ? drive with
                {
                    TemperatureC = read.Value.TemperatureC,
                    WearPercent = read.Value.PercentageUsed,
                    Healthy = drive.Healthy && !read.Value.HasHealthWarning,
                }
                : drive;
        }

        return refreshed;
    }

    /// <summary>The disk number in a storage DeviceId ("1") or a Win32_DiskDrive DeviceID (@"\\.\PHYSICALDRIVE1").</summary>
    internal static bool TryParseDiskNumber(string deviceId, out int diskNumber)
    {
        diskNumber = -1;
        string trimmed = deviceId.Trim();
        const string prefix = @"\\.\PHYSICALDRIVE";
        if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[prefix.Length..];
        }

        return trimmed.Length > 0 &&
               trimmed.All(char.IsAsciiDigit) &&
               int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out diskNumber);
    }

    private static bool TryReadHealthLog(string deviceId, out NvmeHealthLog log)
    {
        log = default;
        if (!TryParseDiskNumber(deviceId, out int diskNumber))
        {
            return false;
        }

        HardwareResult<NvmeHealthLog> read = NvmeHealthLogReader.Read(diskNumber);
        if (!read.IsOk)
        {
            return false;
        }

        log = read.Value;
        return true;
    }

    private static HardwareResult<IReadOnlyList<NvmeSmartSummary>> TryReadFallbackDiskDriveHealth(Exception primaryError)
    {
        try
        {
            Dictionary<string, bool> smartPredictFailureByInstance = TryReadFailurePredictStatus();

            var scope = new ManagementScope(RootCimV2Scope);
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT Model, DeviceID, InterfaceType, PNPDeviceID, Status FROM Win32_DiskDrive"));
            using ManagementObjectCollection drives = searcher.Get();

            var results = new List<NvmeSmartSummary>();
            foreach (ManagementBaseObject item in drives)
            {
                using (item)
                {
                    string model = (item["Model"]?.ToString() ?? string.Empty).Trim();
                    string pnp = (item["PNPDeviceID"]?.ToString() ?? string.Empty).Trim();
                    if (!model.Contains("NVMe", StringComparison.OrdinalIgnoreCase) &&
                        !pnp.Contains("NVME", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string deviceId = (item["DeviceID"]?.ToString() ?? string.Empty).Trim();
                    string status = (item["Status"]?.ToString() ?? "OK").Trim();
                    bool healthy = string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase);

                    if (healthy && pnp.Length > 0)
                    {
                        foreach (KeyValuePair<string, bool> kvp in smartPredictFailureByInstance)
                        {
                            if (kvp.Value && kvp.Key.StartsWith(pnp, StringComparison.OrdinalIgnoreCase))
                            {
                                healthy = false;
                                break;
                            }
                        }
                    }

                    int? tempC = null;
                    int? wearPercent = null;
                    if (TryReadHealthLog(deviceId, out NvmeHealthLog log))
                    {
                        tempC = log.TemperatureC;
                        wearPercent = log.PercentageUsed;
                        healthy &= !log.HasHealthWarning;
                    }

                    results.Add(new NvmeSmartSummary(
                        Model: model.Length > 0 ? model : "NVMe Drive",
                        DeviceId: deviceId,
                        Healthy: healthy,
                        TemperatureC: tempC,
                        WearPercent: wearPercent));
                }
            }

            return HardwareResult<IReadOnlyList<NvmeSmartSummary>>.Ok(results);
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            return HardwareResult<IReadOnlyList<NvmeSmartSummary>>.Fail(
                HardwareStatus.AccessDenied,
                $"Access denied querying fallback disk health: {ex.Message}");
        }
        catch (Exception ex) when (IsUnavailableOrTransport(ex))
        {
            return HardwareResult<IReadOnlyList<NvmeSmartSummary>>.Fail(
                HardwareStatus.Unavailable,
                $"NVMe health query failed: {primaryError.Message}");
        }
    }

    private static Dictionary<string, ReliabilitySample> TryReadReliabilityCounters()
    {
        var map = new Dictionary<string, ReliabilitySample>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var scope = new ManagementScope(RootStorageScope);
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT DeviceId, Temperature, Wear FROM MSFT_StorageReliabilityCounter"));
            using ManagementObjectCollection counters = searcher.Get();

            foreach (ManagementBaseObject item in counters)
            {
                using (item)
                {
                    string? deviceId = item["DeviceId"]?.ToString()?.Trim();
                    if (string.IsNullOrEmpty(deviceId))
                    {
                        continue;
                    }

                    int? temp = TryReadInt32(item["Temperature"]);
                    int? wear = TryReadInt32(item["Wear"]);
                    map[deviceId] = new ReliabilitySample(temp, wear);
                }
            }
        }
        catch (Exception ex) when (IsAccessDenied(ex) || IsUnavailableOrTransport(ex))
        {
        }

        return map;
    }

    private static (int? TemperatureC, int? WearPercent) TryReadAssociatedReliability(ManagementObject diskObj)
    {
        try
        {
            using ManagementObjectCollection related = diskObj.GetRelated("MSFT_StorageReliabilityCounter");
            foreach (ManagementBaseObject item in related)
            {
                using (item)
                {
                    return (TryReadInt32(item["Temperature"]), TryReadInt32(item["Wear"]));
                }
            }
        }
        catch (Exception ex) when (IsAccessDenied(ex) || IsUnavailableOrTransport(ex))
        {
        }

        return (null, null);
    }

    private static Dictionary<string, bool> TryReadFailurePredictStatus()
    {
        var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var scope = new ManagementScope(RootWmiScope);
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT InstanceName, PredictFailure FROM MSStorageDriver_FailurePredictStatus"));
            using ManagementObjectCollection items = searcher.Get();

            foreach (ManagementBaseObject item in items)
            {
                using (item)
                {
                    string? instance = item["InstanceName"]?.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(instance) && item["PredictFailure"] is bool predictFailure)
                    {
                        map[instance] = predictFailure;
                    }
                }
            }
        }
        catch (Exception ex) when (IsAccessDenied(ex) || IsUnavailableOrTransport(ex))
        {
        }

        return map;
    }

    private static void TryReadFirstInstance(
        string scopePath,
        string className,
        Action<ManagementBaseObject> onInstance,
        ref bool sawAccessDenied)
    {
        try
        {
            var scope = new ManagementScope(scopePath);
            scope.Connect();

            using var mgmtClass = new ManagementClass(scope, new ManagementPath(className), new ObjectGetOptions());
            using ManagementObjectCollection instances = mgmtClass.GetInstances();
            foreach (ManagementBaseObject instance in instances)
            {
                using (instance)
                {
                    onInstance(instance);
                    break;
                }
            }
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            sawAccessDenied = true;
        }
        catch (Exception ex) when (IsUnavailableOrTransport(ex))
        {
        }
    }

    private static int? TryReadCapacityOrRate(object? raw)
    {
        if (raw is null)
        {
            return null;
        }

        try
        {
            uint val = Convert.ToUInt32(raw, CultureInfo.InvariantCulture);
            if (val == uint.MaxValue || val > int.MaxValue)
            {
                return null;
            }

            return (int)val;
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }

    private static int? TryReadInt32(object? raw)
    {
        if (raw is null)
        {
            return null;
        }

        try
        {
            return Convert.ToInt32(raw, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }

    private static bool IsAccessDenied(Exception ex) =>
        ex is UnauthorizedAccessException ||
        (ex is ManagementException mex && mex.ErrorCode == ManagementStatus.AccessDenied) ||
        (ex is COMException cex && cex.HResult is HResultAccessDenied or HResultWbemAccessDenied);

    private static bool IsUnavailableOrTransport(Exception ex) =>
        ex is ManagementException or COMException or PlatformNotSupportedException;

    private readonly record struct ReliabilitySample(int? TemperatureC, int? WearPercent);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetSystemPowerStatus(out SystemPowerStatus lpSystemPowerStatus);
    }
}
