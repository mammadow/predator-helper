using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PredatorHelper.Core.Hardware.Ec;

public sealed class InpoutPortIo : IPortIo
{
    public const string DevicePath = @"\\.\inpoutx64";
    public const string IsaMutexName = @"Global\Access_ISABUS.HTP.Method";
    public const uint IoctlReadPortUchar = 0x9C402004u;
    public const uint IoctlWritePortUchar = 0x9C402008u;

    private const uint GenericRead = 0x80000000u;
    private const uint GenericWrite = 0x40000000u;
    private const uint FileShareRead = 0x00000001u;
    private const uint FileShareWrite = 0x00000002u;
    private const uint OpenExisting = 3u;

    private const int ErrorAccessDenied = 5;
    private const uint MutexSynchronize = 0x00100000u;

    private const uint WaitObject0 = 0x00000000u;
    private const uint WaitAbandoned = 0x00000080u;
    private const uint WaitTimeout = 0x00000102u;

    private readonly object _gate = new();
    private SafeFileHandle? _deviceHandle;
    private SafeWaitHandle? _isaMutexHandle;
    private int _disposed;

    public bool IsAvailable
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            SafeFileHandle? handle = Volatile.Read(ref _deviceHandle);
            return handle is { IsInvalid: false, IsClosed: false };
        }
    }

    public HardwareResult Open()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_deviceHandle is { IsInvalid: false, IsClosed: false })
            {
                return HardwareResult.Ok();
            }

            SafeFileHandle deviceHandle = NativeMethods.CreateFileW(
                DevicePath,
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);

            if (deviceHandle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                deviceHandle.Dispose();

                return err == ErrorAccessDenied
                    ? HardwareResult.Fail(
                        HardwareStatus.AccessDenied,
                        $"Access denied opening '{DevicePath}' (Win32 error {err}). Run as Administrator.")
                    : HardwareResult.Fail(
                        HardwareStatus.Unavailable,
                        $"Cannot open '{DevicePath}' (Win32 error {err}). Ensure the inpoutx64 driver is installed and running.");
            }

            SafeWaitHandle? mutexHandle = NativeMethods.CreateMutexW(IntPtr.Zero, false, IsaMutexName);
            if (mutexHandle.IsInvalid)
            {
                mutexHandle.Dispose();
                mutexHandle = NativeMethods.OpenMutexW(MutexSynchronize, false, IsaMutexName);
                if (mutexHandle.IsInvalid)
                {
                    int openErr = Marshal.GetLastWin32Error();
                    mutexHandle.Dispose();
                    mutexHandle = null;

                    if (openErr == ErrorAccessDenied)
                    {
                        deviceHandle.Dispose();
                        return HardwareResult.Fail(
                            HardwareStatus.AccessDenied,
                            $"Access denied opening Super I/O mutex '{IsaMutexName}' (Win32 error {openErr}). Run as Administrator.");
                    }
                }
            }

            Volatile.Write(ref _isaMutexHandle, mutexHandle);
            Volatile.Write(ref _deviceHandle, deviceHandle);
            return HardwareResult.Ok();
        }
    }

    public byte ReadPort(ushort port)
    {
        SafeFileHandle handle = GetOpenDeviceHandle();
        Span<byte> inBuffer = [(byte)(port & 0xFF), (byte)(port >> 8)];
        byte value = 0;

        unsafe
        {
            fixed (byte* pIn = inBuffer)
            {
                if (!NativeMethods.DeviceIoControl(
                        handle,
                        IoctlReadPortUchar,
                        pIn,
                        2,
                        &value,
                        1,
                        out uint bytesReturned,
                        IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, $"inpoutx64 port read 0x{port:X4} failed (Win32 error {err}).");
                }

                if (bytesReturned == 0)
                {
                    throw new IOException($"inpoutx64 port read 0x{port:X4} returned 0 bytes.");
                }
            }
        }

        return value;
    }

    public void WritePort(ushort port, byte value)
    {
        SafeFileHandle handle = GetOpenDeviceHandle();
        Span<byte> inBuffer = [(byte)(port & 0xFF), (byte)(port >> 8), value];

        unsafe
        {
            fixed (byte* pIn = inBuffer)
            {
                if (!NativeMethods.DeviceIoControl(
                        handle,
                        IoctlWritePortUchar,
                        pIn,
                        3,
                        null,
                        0,
                        out _,
                        IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, $"inpoutx64 port write 0x{port:X4} failed (Win32 error {err}).");
                }
            }
        }
    }

    public IDisposable AcquireBusLock(TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Bus lock timeout must be non-negative or Timeout.InfiniteTimeSpan.");
        }

        _ = GetOpenDeviceHandle();

        SafeWaitHandle? mutexHandle = Volatile.Read(ref _isaMutexHandle);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (mutexHandle is null || mutexHandle.IsInvalid || mutexHandle.IsClosed)
        {
            return NoopDisposable.Instance;
        }

        uint timeoutMs = timeout == Timeout.InfiniteTimeSpan
            ? uint.MaxValue
            : (uint)Math.Clamp((long)Math.Ceiling(timeout.TotalMilliseconds), 0, int.MaxValue);

        bool addedRef = false;
        try
        {
            mutexHandle.DangerousAddRef(ref addedRef);
            uint waitResult = NativeMethods.WaitForSingleObject(mutexHandle.DangerousGetHandle(), timeoutMs);
            if (waitResult == WaitObject0 || waitResult == WaitAbandoned)
            {
                // Ownership of addedRef transfers to BusLockGuard.
                return new BusLockGuard(mutexHandle);
            }

            mutexHandle.DangerousRelease();
            addedRef = false;

            if (waitResult == WaitTimeout)
            {
                throw new TimeoutException(
                    $"Timed out after {timeoutMs} ms waiting for Super I/O mutex '{IsaMutexName}'.");
            }

            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(
                err,
                $"WaitForSingleObject on '{IsaMutexName}' failed with status 0x{waitResult:X8} (Win32 error {err}).");
        }
        catch
        {
            if (addedRef)
            {
                mutexHandle.DangerousRelease();
            }

            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            SafeFileHandle? deviceHandle = Volatile.Read(ref _deviceHandle);
            Volatile.Write(ref _deviceHandle, null);
            deviceHandle?.Dispose();

            SafeWaitHandle? mutexHandle = Volatile.Read(ref _isaMutexHandle);
            Volatile.Write(ref _isaMutexHandle, null);
            mutexHandle?.Dispose();
        }
    }

    private SafeFileHandle GetOpenDeviceHandle()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        SafeFileHandle? handle = Volatile.Read(ref _deviceHandle);
        if (handle is null || handle.IsInvalid || handle.IsClosed)
        {
            throw new InvalidOperationException("InpoutPortIo is not open. Call Open() first.");
        }

        return handle;
    }

    private sealed class BusLockGuard(SafeWaitHandle mutexHandle) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            try
            {
                NativeMethods.ReleaseMutex(mutexHandle.DangerousGetHandle());
            }
            finally
            {
                mutexHandle.DangerousRelease();
            }
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();

        public void Dispose()
        {
        }
    }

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
        public static extern unsafe bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            byte* lpInBuffer,
            uint nInBufferSize,
            byte* lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeWaitHandle CreateMutexW(
            IntPtr lpMutexAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInitialOwner,
            string lpName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeWaitHandle OpenMutexW(
            uint dwDesiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
            string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ReleaseMutex(IntPtr hMutex);
    }
}
