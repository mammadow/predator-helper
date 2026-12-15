using System.Runtime.InteropServices;

namespace PredatorHelper.Core.Hardware.Gpu;

public enum GpuPowerState
{
    /// <summary>No NVIDIA GPU was found, or Windows didn't report its power state.</summary>
    Unknown,

    /// <summary>The GPU is powered on (D0).</summary>
    Active,

    /// <summary>The GPU is powered down (D1–D3), as it is on Optimus when nothing is using it.</summary>
    Asleep,
}

public interface IGpuPowerStateReader
{
    /// <summary>Reads the NVIDIA GPU's power state without waking it.</summary>
    GpuPowerState Read();
}

/// <summary>Used where no real GPU is present (simulation, tests): always unknown, so callers fall back to reading NVAPI.</summary>
public sealed class UnknownGpuPowerStateReader : IGpuPowerStateReader
{
    public static readonly UnknownGpuPowerStateReader Instance = new();

    public GpuPowerState Read() => GpuPowerState.Unknown;
}

/// <summary>
/// Reads the NVIDIA display adapter's current device power state from Windows' PnP manager
/// (<c>DEVPKEY_Device_PowerData</c>, the "Power data" shown in Device Manager). That is a property of the
/// device node, so asking for it never touches the GPU. NVAPI telemetry calls, by contrast, power the
/// GPU up from D3 on every call, which on battery keeps it from sleeping.
/// </summary>
public sealed class PnpGpuPowerStateReader : IGpuPowerStateReader
{
    private const string NvidiaVendorTag = "VEN_10DE";
    private const int RediscoverIntervalMs = 60_000;

    private static readonly Guid DisplayClassGuid = new("4d36e968-e325-11ce-bfc1-08002be10318");

    private readonly object _sync = new();
    private uint _devInst;
    private long _nextDiscoveryTick;

    public GpuPowerState Read()
    {
        lock (_sync)
        {
            if (_devInst == 0 && !TryDiscover())
            {
                return GpuPowerState.Unknown;
            }

            GpuPowerState? state = TryReadPowerState(_devInst);
            if (state is null)
            {
                // The device node went away (driver reinstall, GPU mode switch). Look it up again next time.
                _devInst = 0;
                _nextDiscoveryTick = 0;
                return GpuPowerState.Unknown;
            }

            return state.Value;
        }
    }

    private bool TryDiscover()
    {
        long now = Environment.TickCount64;
        if (now < _nextDiscoveryTick)
        {
            return false;
        }

        _nextDiscoveryTick = now + RediscoverIntervalMs;
        _devInst = FindNvidiaDisplayDevInst();
        return _devInst != 0;
    }

    private static uint FindNvidiaDisplayDevInst()
    {
        Guid classGuid = DisplayClassGuid;
        IntPtr set = NativeMethods.SetupDiGetClassDevsW(ref classGuid, null, IntPtr.Zero, NativeMethods.DigcfPresent);
        if (set == NativeMethods.InvalidHandleValue)
        {
            return 0;
        }

        try
        {
            var info = new NativeMethods.SpDevinfoData { CbSize = (uint)Marshal.SizeOf<NativeMethods.SpDevinfoData>() };
            char[] idBuffer = new char[512];
            for (uint index = 0; NativeMethods.SetupDiEnumDeviceInfo(set, index, ref info); index++)
            {
                if (NativeMethods.CM_Get_Device_IDW(info.DevInst, idBuffer, (uint)idBuffer.Length, 0) != NativeMethods.CrSuccess)
                {
                    continue;
                }

                string instanceId = new string(idBuffer).TrimEnd('\0');
                if (instanceId.Contains(NvidiaVendorTag, StringComparison.OrdinalIgnoreCase))
                {
                    return info.DevInst;
                }
            }

            return 0;
        }
        finally
        {
            _ = NativeMethods.SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static GpuPowerState? TryReadPowerState(uint devInst)
    {
        // CM_POWER_DATA: PD_Size (4 bytes), then PD_MostRecentPowerState (DEVICE_POWER_STATE, 4 bytes), ...
        byte[] buffer = new byte[64];
        uint size = (uint)buffer.Length;
        var key = NativeMethods.DevpkeyDevicePowerData;
        uint result = NativeMethods.CM_Get_DevNode_PropertyW(devInst, ref key, out _, buffer, ref size, 0);
        if (result != NativeMethods.CrSuccess)
        {
            return result is NativeMethods.CrNoSuchDevnode or NativeMethods.CrInvalidDevnode ? null : GpuPowerState.Unknown;
        }

        if (size < 8)
        {
            return GpuPowerState.Unknown;
        }

        return MapDevicePowerState(BitConverter.ToUInt32(buffer, 4));
    }

    /// <summary>Maps a DEVICE_POWER_STATE value (1 = D0 … 4 = D3).</summary>
    public static GpuPowerState MapDevicePowerState(uint devicePowerState) => devicePowerState switch
    {
        1 => GpuPowerState.Active,
        2 or 3 or 4 => GpuPowerState.Asleep,
        _ => GpuPowerState.Unknown,
    };

    private static class NativeMethods
    {
        public const uint DigcfPresent = 0x00000002;
        public const uint CrSuccess = 0x00000000;
        public const uint CrInvalidDevnode = 0x00000005;
        public const uint CrNoSuchDevnode = 0x0000000D;
        public static readonly IntPtr InvalidHandleValue = new(-1);

        // DEVPKEY_Device_PowerData {a45c254e-df1c-4efd-8020-67d146a850e0}, 32
        public static readonly DevPropKey DevpkeyDevicePowerData = new()
        {
            FmtId = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
            Pid = 32,
        };

        [StructLayout(LayoutKind.Sequential)]
        public struct DevPropKey
        {
            public Guid FmtId;
            public uint Pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SpDevinfoData
        {
            public uint CbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SpDevinfoData deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern uint CM_Get_Device_IDW(uint devInst, char[] buffer, uint bufferLen, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern uint CM_Get_DevNode_PropertyW(
            uint devInst,
            ref DevPropKey propertyKey,
            out uint propertyType,
            byte[] propertyBuffer,
            ref uint propertyBufferSize,
            uint flags);
    }
}
