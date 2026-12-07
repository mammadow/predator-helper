using System.Runtime.InteropServices;
using System.Text;

namespace PredatorHelper.Core.Hardware.Gpu;

public readonly record struct GpuClockOffset(int CoreMhz, int MemoryMhz)
{
    public static readonly GpuClockOffset Stock = new(0, 0);
    public static readonly GpuClockOffset PredatorTurbo = new(100, 200);
}

public readonly record struct GpuTelemetry(
    string Name,
    int? TemperatureC,
    int? UtilizationPercent,
    int? CoreClockMhz,
    int? MemoryClockMhz,
    double? PowerWatts);

public interface INvApiController : IDisposable
{
    const int MinCoreOffsetMhz = -200;
    const int MaxCoreOffsetMhz = 250;
    const int MinMemOffsetMhz = -500;
    const int MaxMemOffsetMhz = 500;

    bool IsAvailable { get; }
    HardwareResult<GpuTelemetry> ReadTelemetry();
    HardwareResult<GpuClockOffset> GetClockOffsets();
    HardwareResult SetClockOffsets(GpuClockOffset offset);
    HardwareResult ResetClockOffsets();
}

public sealed unsafe class NvApiController : INvApiController
{
    public const string DefaultDllPath = "nvapi64.dll";

    private const uint FnInitialize = 0x0150E828u;
    private const uint FnUnload = 0xD22BDD7Eu;
    private const uint FnEnumPhysicalGpus = 0xE5AC921Fu;
    private const uint FnGpuGetFullName = 0xCEEE8E9Fu;
    private const uint FnGpuGetThermalSettings = 0xE3640A56u;
    internal const uint FnGpuGetDynamicPstatesInfoEx = 0x60DED2EDu;
    private const uint FnGpuGetAllClockFrequencies = 0xDCB616C3u;
    private const uint FnGpuGetPstates20 = 0x6FF81213u;
    private const uint FnGpuSetPstates20 = 0x0F4DAE6Bu;

    private const int MaxPhysicalGpus = 64;
    private const int ShortStringMax = 64;
    private const uint ThermalTargetGpu = 1u;
    private const uint ThermalTargetAll = 15u;
    private const uint ClockTypeCurrentFreq = 0u;
    private const uint PublicClockGraphics = 0u;
    private const uint PublicClockMemory = 4u;
    private const uint PstateIdP0 = 0u;

    private const int NvApiOk = 0;
    private const int NvApiLibraryNotFound = -2;
    private const int NvApiNoImplementation = -3;
    private const int NvApiInvalidArgument = -5;
    private const int NvApiNvidiaDeviceNotFound = -6;
    private const int NvApiInvalidHandle = -8;
    private const int NvApiIncompatibleStructVersion = -9;
    private const int NvApiHandleInvalidated = -10;
    private const int NvApiNotSupported = -104;

    private readonly object _sync = new();
    private IntPtr _libraryHandle;
    private IntPtr _gpuHandle;
    private bool _nvapiInitialized;
    private bool _available;
    private int _disposed;

    private delegate* unmanaged[Cdecl]<int> _fnInitialize;
    private delegate* unmanaged[Cdecl]<int> _fnUnload;
    private delegate* unmanaged[Cdecl]<IntPtr*, int*, int> _fnEnumPhysicalGpus;
    private delegate* unmanaged[Cdecl]<IntPtr, byte*, int> _fnGpuGetFullName;
    private delegate* unmanaged[Cdecl]<IntPtr, uint, NvGpuThermalSettingsV2*, int> _fnGpuGetThermalSettings;
    private delegate* unmanaged[Cdecl]<IntPtr, NvGpuDynamicPstatesInfoEx*, int> _fnGpuGetDynamicPstatesInfoEx;
    private delegate* unmanaged[Cdecl]<IntPtr, NvGpuClockFrequenciesV2*, int> _fnGpuGetAllClockFrequencies;
    private delegate* unmanaged[Cdecl]<IntPtr, NvGpuPerfPstates20InfoV2*, int> _fnGpuGetPstates20;
    private delegate* unmanaged[Cdecl]<IntPtr, NvGpuPerfPstates20InfoV2*, int> _fnGpuSetPstates20;

    public NvApiController(string dllPath = DefaultDllPath)
    {
        if (string.IsNullOrWhiteSpace(dllPath))
        {
            return;
        }

        if (!NativeLibrary.TryLoad(dllPath, out IntPtr libHandle))
        {
            return;
        }

        _libraryHandle = libHandle;

        if (!NativeLibrary.TryGetExport(libHandle, "nvapi_QueryInterface", out IntPtr queryPtr) ||
            queryPtr == IntPtr.Zero)
        {
            CleanupNativeState();
            return;
        }

        var queryInterface = (delegate* unmanaged[Cdecl]<uint, IntPtr>)queryPtr;

        _fnInitialize = (delegate* unmanaged[Cdecl]<int>)queryInterface(FnInitialize);
        _fnUnload = (delegate* unmanaged[Cdecl]<int>)queryInterface(FnUnload);
        _fnEnumPhysicalGpus = (delegate* unmanaged[Cdecl]<IntPtr*, int*, int>)queryInterface(FnEnumPhysicalGpus);
        _fnGpuGetFullName = (delegate* unmanaged[Cdecl]<IntPtr, byte*, int>)queryInterface(FnGpuGetFullName);
        _fnGpuGetThermalSettings = (delegate* unmanaged[Cdecl]<IntPtr, uint, NvGpuThermalSettingsV2*, int>)queryInterface(FnGpuGetThermalSettings);
        _fnGpuGetDynamicPstatesInfoEx = (delegate* unmanaged[Cdecl]<IntPtr, NvGpuDynamicPstatesInfoEx*, int>)queryInterface(FnGpuGetDynamicPstatesInfoEx);
        _fnGpuGetAllClockFrequencies = (delegate* unmanaged[Cdecl]<IntPtr, NvGpuClockFrequenciesV2*, int>)queryInterface(FnGpuGetAllClockFrequencies);
        _fnGpuGetPstates20 = (delegate* unmanaged[Cdecl]<IntPtr, NvGpuPerfPstates20InfoV2*, int>)queryInterface(FnGpuGetPstates20);
        _fnGpuSetPstates20 = (delegate* unmanaged[Cdecl]<IntPtr, NvGpuPerfPstates20InfoV2*, int>)queryInterface(FnGpuSetPstates20);

        if (_fnInitialize is null || _fnEnumPhysicalGpus is null)
        {
            CleanupNativeState();
            return;
        }

        if (_fnInitialize() != NvApiOk)
        {
            CleanupNativeState();
            return;
        }

        _nvapiInitialized = true;

        IntPtr* gpuHandles = stackalloc IntPtr[MaxPhysicalGpus];
        int gpuCount = 0;
        if (_fnEnumPhysicalGpus(gpuHandles, &gpuCount) != NvApiOk || gpuCount <= 0 || gpuHandles[0] == IntPtr.Zero)
        {
            CleanupNativeState();
            return;
        }

        _gpuHandle = gpuHandles[0];
        _available = true;
    }

    public bool IsAvailable => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _available);

    public HardwareResult<GpuTelemetry> ReadTelemetry()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_available || _gpuHandle == IntPtr.Zero)
            {
                return HardwareResult<GpuTelemetry>.Fail(
                    HardwareStatus.Unavailable,
                    "NVAPI is unavailable or no NVIDIA physical GPU was found.");
            }

            string? name = TryReadGpuName();
            int? tempC = TryReadTemperatureC();
            int? utilPct = TryReadUtilizationPercent();
            (int? coreClockMhz, int? memClockMhz) = TryReadClocksMhz();

            if (name is null && tempC is null && utilPct is null && coreClockMhz is null && memClockMhz is null)
            {
                return HardwareResult<GpuTelemetry>.Fail(
                    HardwareStatus.Unavailable,
                    "Failed to query GPU telemetry from NVAPI.");
            }

            return HardwareResult<GpuTelemetry>.Ok(new GpuTelemetry(
                Name: name ?? "NVIDIA GPU",
                TemperatureC: tempC,
                UtilizationPercent: utilPct,
                CoreClockMhz: coreClockMhz,
                MemoryClockMhz: memClockMhz,
                PowerWatts: null));
        }
    }

    public HardwareResult<GpuClockOffset> GetClockOffsets()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_available || _gpuHandle == IntPtr.Zero || _fnGpuGetPstates20 is null)
            {
                return HardwareResult<GpuClockOffset>.Fail(
                    HardwareStatus.Unavailable,
                    "NVAPI P-state 2.0 interface is unavailable.");
            }

            NvGpuPerfPstates20InfoV2 info = default;
            info.Version = BuildVersion(2u, sizeof(NvGpuPerfPstates20InfoV2));

            int status = _fnGpuGetPstates20(_gpuHandle, &info);
            if (status != NvApiOk)
            {
                return HardwareResult<GpuClockOffset>.Fail(
                    MapNvApiStatus(status),
                    $"NvAPI_GPU_GetPstates20 failed with status {status}.",
                    unchecked((uint)status));
            }

            int pstateCount = (int)Math.Min(info.NumPstates, 16u);
            int clockCount = (int)Math.Min(info.NumClocks, 8u);
            if (pstateCount == 0 || clockCount == 0)
            {
                return HardwareResult<GpuClockOffset>.Fail(
                    HardwareStatus.Unavailable,
                    "NVAPI returned no P-states or clock domains.");
            }

            ReadOnlySpan<NvGpuPstate20Entry> pstates = MemoryMarshal.CreateReadOnlySpan(ref info.Pstate0, 16);
            int pstateIndex = -1;
            for (int i = 0; i < pstateCount; i++)
            {
                if (pstates[i].PstateId == PstateIdP0)
                {
                    pstateIndex = i;
                    break;
                }
            }

            if (pstateIndex < 0)
            {
                pstateIndex = 0;
            }

            NvGpuPstate20Entry selected = pstates[pstateIndex];
            ReadOnlySpan<NvGpuPstate20ClockEntryV1> clocks = MemoryMarshal.CreateReadOnlySpan(ref selected.Clock0, 8);

            int coreMhz = 0;
            int memMhz = 0;
            bool foundDomain = false;
            for (int c = 0; c < clockCount; c++)
            {
                if (clocks[c].DomainId == PublicClockGraphics)
                {
                    coreMhz = clocks[c].FreqDeltaKhz.Value / 1000;
                    foundDomain = true;
                }
                else if (clocks[c].DomainId == PublicClockMemory)
                {
                    memMhz = clocks[c].FreqDeltaKhz.Value / 1000;
                    foundDomain = true;
                }
            }

            if (!foundDomain)
            {
                return HardwareResult<GpuClockOffset>.Fail(
                    HardwareStatus.Unavailable,
                    "NVAPI P-states 2.0 did not expose Graphics or Memory clock domains.");
            }

            return HardwareResult<GpuClockOffset>.Ok(new GpuClockOffset(coreMhz, memMhz));
        }
    }

    public HardwareResult SetClockOffsets(GpuClockOffset offset)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (offset.CoreMhz < INvApiController.MinCoreOffsetMhz ||
            offset.CoreMhz > INvApiController.MaxCoreOffsetMhz)
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"GPU core clock offset {offset.CoreMhz} MHz is outside safe bounds [{INvApiController.MinCoreOffsetMhz}..{INvApiController.MaxCoreOffsetMhz}] MHz.");
        }

        if (offset.MemoryMhz < INvApiController.MinMemOffsetMhz ||
            offset.MemoryMhz > INvApiController.MaxMemOffsetMhz)
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"GPU memory clock offset {offset.MemoryMhz} MHz is outside safe bounds [{INvApiController.MinMemOffsetMhz}..{INvApiController.MaxMemOffsetMhz}] MHz.");
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_available || _gpuHandle == IntPtr.Zero || _fnGpuSetPstates20 is null)
            {
                return HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "NVAPI P-state 2.0 interface is unavailable.");
            }

            NvGpuPerfPstates20InfoV2 setInfo = default;
            setInfo.Version = BuildVersion(2u, sizeof(NvGpuPerfPstates20InfoV2));
            setInfo.NumPstates = 1;
            setInfo.NumClocks = 2;
            setInfo.Pstate0.PstateId = PstateIdP0;
            setInfo.Pstate0.Clock0.DomainId = PublicClockGraphics;
            setInfo.Pstate0.Clock0.FreqDeltaKhz.Value = offset.CoreMhz * 1000;
            setInfo.Pstate0.Clock1.DomainId = PublicClockMemory;
            setInfo.Pstate0.Clock1.FreqDeltaKhz.Value = offset.MemoryMhz * 1000;

            int status = _fnGpuSetPstates20(_gpuHandle, &setInfo);
            return status == NvApiOk
                ? HardwareResult.Ok()
                : HardwareResult.Fail(
                    MapNvApiStatus(status),
                    $"NvAPI_GPU_SetPstates20 failed with status {status}.",
                    unchecked((uint)status));
        }
    }

    public HardwareResult ResetClockOffsets() => SetClockOffsets(GpuClockOffset.Stock);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_sync)
        {
            CleanupNativeState();
        }
    }

    private string? TryReadGpuName()
    {
        if (_fnGpuGetFullName is null)
        {
            return null;
        }

        byte* nameBuf = stackalloc byte[ShortStringMax];
        if (_fnGpuGetFullName(_gpuHandle, nameBuf) != NvApiOk)
        {
            return null;
        }

        int len = 0;
        while (len < ShortStringMax && nameBuf[len] != 0)
        {
            len++;
        }

        return len == 0 ? null : Encoding.ASCII.GetString(nameBuf, len).Trim();
    }

    private int? TryReadTemperatureC()
    {
        if (_fnGpuGetThermalSettings is null)
        {
            return null;
        }

        NvGpuThermalSettingsV2 thermal = default;
        thermal.Version = BuildVersion(2u, sizeof(NvGpuThermalSettingsV2));

        int status = _fnGpuGetThermalSettings(_gpuHandle, ThermalTargetAll, &thermal);
        if (status != NvApiOk || thermal.Count == 0)
        {
            thermal = default;
            thermal.Version = BuildVersion(2u, sizeof(NvGpuThermalSettingsV2));
            status = _fnGpuGetThermalSettings(_gpuHandle, 0u, &thermal);
            if (status != NvApiOk || thermal.Count == 0)
            {
                return null;
            }
        }

        int count = (int)Math.Min(thermal.Count, 3u);
        ReadOnlySpan<NvSensorThermalInfo> sensors = MemoryMarshal.CreateReadOnlySpan(ref thermal.Sensor0, 3);
        for (int i = 0; i < count; i++)
        {
            if (sensors[i].Target == ThermalTargetGpu)
            {
                return sensors[i].CurrentTemp;
            }
        }

        return sensors[0].CurrentTemp;
    }

    private int? TryReadUtilizationPercent()
    {
        if (_fnGpuGetDynamicPstatesInfoEx is null)
        {
            return null;
        }

        NvGpuDynamicPstatesInfoEx pstates = default;
        pstates.Version = DynamicPstatesInfoExVersion;

        if (_fnGpuGetDynamicPstatesInfoEx(_gpuHandle, &pstates) != NvApiOk)
        {
            return null;
        }

        return ExtractUtilizationPercent(in pstates);
    }

    private (int? CoreMhz, int? MemoryMhz) TryReadClocksMhz()
    {
        if (_fnGpuGetAllClockFrequencies is null)
        {
            return (null, null);
        }

        NvGpuClockFrequenciesV2 clocks = default;
        clocks.Version = BuildVersion(2u, sizeof(NvGpuClockFrequenciesV2));
        clocks.ClockType = ClockTypeCurrentFreq;

        if (_fnGpuGetAllClockFrequencies(_gpuHandle, &clocks) != NvApiOk)
        {
            return (null, null);
        }

        int? coreMhz = (clocks.Domains[PublicClockGraphics * 2] & 1u) != 0
            ? (int)(clocks.Domains[PublicClockGraphics * 2 + 1] / 1000u)
            : null;
        int? memMhz = (clocks.Domains[PublicClockMemory * 2] & 1u) != 0
            ? (int)(clocks.Domains[PublicClockMemory * 2 + 1] / 1000u)
            : null;

        return (coreMhz, memMhz);
    }

    private void CleanupNativeState()
    {
        _available = false;
        _gpuHandle = IntPtr.Zero;

        if (_nvapiInitialized && _fnUnload is not null)
        {
            try
            {
                _fnUnload();
            }
            catch
            {
            }
        }

        _nvapiInitialized = false;
        _fnInitialize = null;
        _fnUnload = null;
        _fnEnumPhysicalGpus = null;
        _fnGpuGetFullName = null;
        _fnGpuGetThermalSettings = null;
        _fnGpuGetDynamicPstatesInfoEx = null;
        _fnGpuGetAllClockFrequencies = null;
        _fnGpuGetPstates20 = null;
        _fnGpuSetPstates20 = null;

        if (_libraryHandle != IntPtr.Zero)
        {
            NativeLibrary.Free(_libraryHandle);
            _libraryHandle = IntPtr.Zero;
        }
    }

    internal static uint DynamicPstatesInfoExVersion => BuildVersion(1u, sizeof(NvGpuDynamicPstatesInfoEx));

    internal static int? ExtractUtilizationPercent(in NvGpuDynamicPstatesInfoEx pstates) =>
        (pstates.Domain0.Present & 1u) != 0
            ? (int)Math.Clamp(pstates.Domain0.Percentage, 0u, 100u)
            : null;

    private static uint BuildVersion(uint structVersion, int sizeBytes) =>
        (structVersion << 16) | (uint)sizeBytes;

    private static HardwareStatus MapNvApiStatus(int status) => status switch
    {
        NvApiInvalidArgument => HardwareStatus.InvalidArgument,
        NvApiLibraryNotFound
            or NvApiNoImplementation
            or NvApiNvidiaDeviceNotFound
            or NvApiNotSupported => HardwareStatus.Unavailable,
        NvApiInvalidHandle
            or NvApiIncompatibleStructVersion
            or NvApiHandleInvalidated => HardwareStatus.TransportError,
        _ => HardwareStatus.RejectedByFirmware,
    };

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvSensorThermalInfo
    {
        public uint Controller;
        public int DefaultMinTemp;
        public int DefaultMaxTemp;
        public int CurrentTemp;
        public uint Target;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvGpuThermalSettingsV2
    {
        public uint Version;
        public uint Count;
        public NvSensorThermalInfo Sensor0;
        public NvSensorThermalInfo Sensor1;
        public NvSensorThermalInfo Sensor2;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct NvGpuUtilizationDomain
    {
        public uint Present;
        public uint Percentage;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct NvGpuDynamicPstatesInfoEx
    {
        public uint Version;
        public uint Flags;
        public NvGpuUtilizationDomain Domain0;
        public NvGpuUtilizationDomain Domain1;
        public NvGpuUtilizationDomain Domain2;
        public NvGpuUtilizationDomain Domain3;
        public NvGpuUtilizationDomain Domain4;
        public NvGpuUtilizationDomain Domain5;
        public NvGpuUtilizationDomain Domain6;
        public NvGpuUtilizationDomain Domain7;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvGpuClockFrequenciesV2
    {
        public uint Version;
        public uint ClockType;
        public fixed uint Domains[64];
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvGpuPerfPstate20ParamDelta
    {
        public int Value;
        public int Min;
        public int Max;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvGpuPstate20ClockEntryV1
    {
        public uint DomainId;
        public uint TypeId;
        public uint Flags;
        public NvGpuPerfPstate20ParamDelta FreqDeltaKhz;
        public uint Data0;
        public uint Data1;
        public uint Data2;
        public uint Data3;
        public uint Data4;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvGpuPstate20BaseVoltageEntryV1
    {
        public uint DomainId;
        public uint Flags;
        public uint VoltUv;
        public NvGpuPerfPstate20ParamDelta VoltDeltaUv;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvGpuPstate20Entry
    {
        public uint PstateId;
        public uint Flags;
        public NvGpuPstate20ClockEntryV1 Clock0;
        public NvGpuPstate20ClockEntryV1 Clock1;
        public NvGpuPstate20ClockEntryV1 Clock2;
        public NvGpuPstate20ClockEntryV1 Clock3;
        public NvGpuPstate20ClockEntryV1 Clock4;
        public NvGpuPstate20ClockEntryV1 Clock5;
        public NvGpuPstate20ClockEntryV1 Clock6;
        public NvGpuPstate20ClockEntryV1 Clock7;
        public NvGpuPstate20BaseVoltageEntryV1 BaseVoltage0;
        public NvGpuPstate20BaseVoltageEntryV1 BaseVoltage1;
        public NvGpuPstate20BaseVoltageEntryV1 BaseVoltage2;
        public NvGpuPstate20BaseVoltageEntryV1 BaseVoltage3;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvGpuPerfPstates20InfoV2
    {
        public uint Version;
        public uint Flags;
        public uint NumPstates;
        public uint NumClocks;
        public uint NumBaseVoltages;
        public NvGpuPstate20Entry Pstate0;
        public NvGpuPstate20Entry Pstate1;
        public NvGpuPstate20Entry Pstate2;
        public NvGpuPstate20Entry Pstate3;
        public NvGpuPstate20Entry Pstate4;
        public NvGpuPstate20Entry Pstate5;
        public NvGpuPstate20Entry Pstate6;
        public NvGpuPstate20Entry Pstate7;
        public NvGpuPstate20Entry Pstate8;
        public NvGpuPstate20Entry Pstate9;
        public NvGpuPstate20Entry Pstate10;
        public NvGpuPstate20Entry Pstate11;
        public NvGpuPstate20Entry Pstate12;
        public NvGpuPstate20Entry Pstate13;
        public NvGpuPstate20Entry Pstate14;
        public NvGpuPstate20Entry Pstate15;
        public uint OvNumVoltages;
        public NvGpuPstate20BaseVoltageEntryV1 OvVoltage0;
        public NvGpuPstate20BaseVoltageEntryV1 OvVoltage1;
        public NvGpuPstate20BaseVoltageEntryV1 OvVoltage2;
        public NvGpuPstate20BaseVoltageEntryV1 OvVoltage3;
    }
}
