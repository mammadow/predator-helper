using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PredatorHelper.Core.Hardware.System;

/// <summary>What PredatorHelper uses from an NVMe drive's SMART / Health Information log (log page 02h).</summary>
/// <param name="CriticalWarning">Byte 0 of the log: one bit per warning, 0 when there is none.</param>
/// <param name="TemperatureC">The composite temperature, or null when the drive doesn't report one.</param>
/// <param name="PercentageUsed">The drive's own estimate of its life used. It can pass 100.</param>
public readonly record struct NvmeHealthLog(byte CriticalWarning, int? TemperatureC, byte PercentageUsed)
{
    // Bit 1 means the temperature is past a threshold right now, which the temperature already shows. The other bits
    // (spare below threshold, reliability degraded, read-only, backup failed, PMR read-only) are about the drive itself.
    private const byte TemperatureWarningBit = 0x02;

    /// <summary>True when the drive reports a problem with itself, not just a high temperature.</summary>
    public bool HasHealthWarning => (CriticalWarning & ~TemperatureWarningBit) != 0;
}

/// <summary>
/// Reads the SMART / Health Information log straight from an NVMe drive (<c>IOCTL_STORAGE_QUERY_PROPERTY</c> with
/// <c>StorageDeviceProtocolSpecificProperty</c>). This needs no admin rights and the values are live. Windows' own
/// <c>MSFT_StorageReliabilityCounter</c> reported a fixed 60 °C and 0 % wear for both drives of a PHN16-71
/// (2026-12-19), while their logs read 38–46 °C / 7 % and 30 °C / 1 %.
/// </summary>
public static class NvmeHealthLogReader
{
    /// <summary>Size of the SMART / Health Information log page.</summary>
    public const int LogSize = 512;

    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const int StorageDeviceProtocolSpecificProperty = 50;
    private const int PropertyStandardQuery = 0;
    private const int ProtocolTypeNvme = 3;
    private const int NvmeDataTypeLogPage = 2;
    private const int SmartHealthLogId = 2;

    // STORAGE_PROPERTY_QUERY up to AdditionalParameters, then STORAGE_PROTOCOL_SPECIFIC_DATA.
    private const int QueryHeaderSize = 8;
    private const int ProtocolSpecificDataSize = 40;

    // STORAGE_PROTOCOL_DATA_DESCRIPTOR: Version, Size, then STORAGE_PROTOCOL_SPECIFIC_DATA.
    private const int DescriptorHeaderSize = 8;
    private const int DescriptorSize = DescriptorHeaderSize + ProtocolSpecificDataSize;

    internal const int BufferSize = QueryHeaderSize + ProtocolSpecificDataSize + LogSize;

    private const uint FileShareReadWrite = 0x1 | 0x2;
    private const uint OpenExisting = 3;
    private const int ErrorAccessDenied = 5;

    // A composite temperature outside this range is a reporting fault, not a reading.
    private const int MinPlausibleC = -40;
    private const int MaxPlausibleC = 150;

    /// <summary>Reads the log of <c>\\.\PhysicalDrive<paramref name="diskNumber"/></c>.</summary>
    public static HardwareResult<NvmeHealthLog> Read(int diskNumber)
    {
        if (diskNumber < 0)
        {
            return HardwareResult<NvmeHealthLog>.Fail(HardwareStatus.InvalidArgument, $"Invalid disk number {diskNumber}.");
        }

        // No access rights are needed for a property query, so this works without elevation.
        using SafeFileHandle handle = NativeMethods.CreateFileW(
            $@"\\.\PhysicalDrive{diskNumber}",
            0,
            FileShareReadWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return FailFromWin32($"Opening disk {diskNumber}", Marshal.GetLastWin32Error());
        }

        byte[] buffer = BuildQuery();
        if (!NativeMethods.DeviceIoControl(
                handle,
                IoctlStorageQueryProperty,
                buffer,
                buffer.Length,
                buffer,
                buffer.Length,
                out int returned,
                IntPtr.Zero))
        {
            return FailFromWin32($"Reading the health log of disk {diskNumber}", Marshal.GetLastWin32Error());
        }

        return TryParseResponse(buffer.AsSpan(0, Math.Clamp(returned, 0, buffer.Length)), out NvmeHealthLog log)
            ? HardwareResult<NvmeHealthLog>.Ok(log)
            : HardwareResult<NvmeHealthLog>.Fail(
                HardwareStatus.TransportError,
                $"Disk {diskNumber} returned no usable health log.");
    }

    /// <summary>The query for the SMART / Health Information log, with room for the reply in the same buffer.</summary>
    internal static byte[] BuildQuery()
    {
        byte[] buffer = new byte[BufferSize];
        Span<byte> span = buffer;
        BinaryPrimitives.WriteInt32LittleEndian(span[0..], StorageDeviceProtocolSpecificProperty);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], PropertyStandardQuery);

        Span<byte> data = span[QueryHeaderSize..];
        BinaryPrimitives.WriteInt32LittleEndian(data[0..], ProtocolTypeNvme);
        BinaryPrimitives.WriteInt32LittleEndian(data[4..], NvmeDataTypeLogPage);
        BinaryPrimitives.WriteInt32LittleEndian(data[8..], SmartHealthLogId);
        BinaryPrimitives.WriteInt32LittleEndian(data[12..], 0);
        BinaryPrimitives.WriteInt32LittleEndian(data[16..], ProtocolSpecificDataSize);
        BinaryPrimitives.WriteInt32LittleEndian(data[20..], LogSize);
        return buffer;
    }

    /// <summary>Finds the log in a STORAGE_PROTOCOL_DATA_DESCRIPTOR reply and parses it.</summary>
    internal static bool TryParseResponse(ReadOnlySpan<byte> reply, out NvmeHealthLog log)
    {
        log = default;
        if (reply.Length < DescriptorSize)
        {
            return false;
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(reply[0..]);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(reply[4..]);
        if (version != DescriptorSize || size != DescriptorSize)
        {
            return false;
        }

        // The data offset counts from the start of STORAGE_PROTOCOL_SPECIFIC_DATA.
        ReadOnlySpan<byte> data = reply[DescriptorHeaderSize..];
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(data[20..]);
        if (offset < ProtocolSpecificDataSize ||
            length < LogSize ||
            data.Length < LogSize ||
            offset > (uint)(data.Length - LogSize))
        {
            return false;
        }

        return TryParseLog(data.Slice((int)offset, LogSize), out log);
    }

    /// <summary>Parses a 512-byte SMART / Health Information log.</summary>
    internal static bool TryParseLog(ReadOnlySpan<byte> page, out NvmeHealthLog log)
    {
        log = default;
        if (page.Length < LogSize)
        {
            return false;
        }

        // Bytes 1–2: composite temperature in kelvin, 0 when not reported.
        ushort kelvin = BinaryPrimitives.ReadUInt16LittleEndian(page[1..]);
        int? celsius = kelvin == 0 ? null : kelvin - 273;
        if (celsius is < MinPlausibleC or > MaxPlausibleC)
        {
            celsius = null;
        }

        log = new NvmeHealthLog(CriticalWarning: page[0], TemperatureC: celsius, PercentageUsed: page[5]);
        return true;
    }

    private static HardwareResult<NvmeHealthLog> FailFromWin32(string what, int error) =>
        HardwareResult<NvmeHealthLog>.Fail(
            error == ErrorAccessDenied ? HardwareStatus.AccessDenied : HardwareStatus.Unavailable,
            $"{what} failed (Win32 error {error}).");

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            byte[] lpInBuffer,
            int nInBufferSize,
            byte[] lpOutBuffer,
            int nOutBufferSize,
            out int lpBytesReturned,
            IntPtr lpOverlapped);
    }
}
