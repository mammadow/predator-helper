using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PredatorHelper.Core.Hardware.System;

public sealed class WindowsPowerPlanWatcher : IPowerPlanWatcher
{
    internal const uint WmDestroy = 0x0002;
    internal const uint WmClose = 0x0010;
    internal const uint WmQuit = 0x0012;
    internal const uint WmPowerBroadcast = 0x0218;

    internal const nint PbtApmSuspend = 0x0004;
    internal const nint PbtApmPowerStatusChange = 0x000A;
    internal const nint PbtApmResumeAutomatic = 0x0012;
    internal const nint PbtPowerSettingChange = 0x8013;

    internal static readonly Guid GuidAcDcPowerSource = new("5D3E9A59-E9D5-4B00-A6BD-FF34FF516548");

    private const uint DeviceNotifyWindowHandle = 0x00000000u;
    private const uint PoAc = 0u;
    private const uint PoDc = 1u;
    private const uint PoHot = 2u;

    private const int ErrorAccessDenied = 5;
    private static readonly nint HwndMessage = new(-3);

    private readonly Func<bool?> _readAcPowerStatus;
    private readonly bool _useLiveQueryWhenStopped;
    private readonly object _gate = new();
    private readonly object _stateGate = new();

    private Thread? _thread;
    private nint _hwnd;
    private uint _nativeThreadId;
    private nint _suspendResumeNotifyHandle;
    private nint _powerSettingNotifyHandle;
    private bool _started;
    private bool _isOnAcPower;
    private int _disposed;

    public WindowsPowerPlanWatcher()
        : this(ReadAcPowerStatusFromOs, useLiveQueryWhenStopped: true)
    {
    }

    internal WindowsPowerPlanWatcher(Func<bool?> readAcPowerStatus, bool useLiveQueryWhenStopped = false)
    {
        ArgumentNullException.ThrowIfNull(readAcPowerStatus);
        _readAcPowerStatus = readAcPowerStatus;
        _useLiveQueryWhenStopped = useLiveQueryWhenStopped;
        _isOnAcPower = _readAcPowerStatus() ?? true;
    }

    public bool IsOnAcPower
    {
        get
        {
            if (_useLiveQueryWhenStopped &&
                Volatile.Read(ref _disposed) == 0 &&
                !Volatile.Read(ref _started))
            {
                bool? live = _readAcPowerStatus();
                lock (_stateGate)
                {
                    if (!Volatile.Read(ref _started) && live.HasValue)
                    {
                        _isOnAcPower = live.Value;
                    }

                    return _isOnAcPower;
                }
            }

            lock (_stateGate)
            {
                return _isOnAcPower;
            }
        }
    }

    internal nint WindowHandle => Volatile.Read(ref _hwnd);

    public event Action<bool>? PowerSourceChanged;
    public event Action? SystemSuspending;
    public event Action? SystemResumed;

    public HardwareResult Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_started)
            {
                return HardwareResult.Ok();
            }

            var attempt = new StartAttemptState();
            var thread = new Thread(() => RunMessageLoop(attempt))
            {
                IsBackground = true,
                Name = "PredatorHelper.WindowsPowerPlanWatcher",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            try
            {
                if (!attempt.Ready.Wait(TimeSpan.FromSeconds(5)))
                {
                    Interlocked.Exchange(ref attempt.Aborted, 1);
                    SignalThreadShutdown(Volatile.Read(ref _hwnd), Volatile.Read(ref _nativeThreadId), thread);
                    Volatile.Write(ref _hwnd, 0);
                    Volatile.Write(ref _nativeThreadId, 0);
                    return HardwareResult.Fail(
                        HardwareStatus.Unavailable,
                        "Timed out starting Windows power plan watcher.");
                }

                if (!attempt.Result.IsOk)
                {
                    if (Thread.CurrentThread.ManagedThreadId != thread.ManagedThreadId)
                    {
                        _ = thread.Join(TimeSpan.FromSeconds(2));
                    }

                    Volatile.Write(ref _hwnd, 0);
                    Volatile.Write(ref _nativeThreadId, 0);
                    return attempt.Result;
                }

                _thread = thread;
                Volatile.Write(ref _started, true);
                return HardwareResult.Ok();
            }
            finally
            {
                attempt.DisposeReady();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Thread? thread;
        nint hwnd;
        uint nativeThreadId;

        lock (_gate)
        {
            thread = _thread;
            hwnd = _hwnd;
            nativeThreadId = _nativeThreadId;
            _thread = null;
            _hwnd = 0;
            _nativeThreadId = 0;
            Volatile.Write(ref _started, false);
        }

        if (thread is not null)
        {
            SignalThreadShutdown(hwnd, nativeThreadId, thread);
        }
    }

    internal bool ProcessPowerBroadcastMessage(nint wParam, nint lParam = 0)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        switch (wParam)
        {
            case PbtApmPowerStatusChange:
                if (TryRefreshAcPowerStatus(out bool newAcStatus))
                {
                    PowerSourceChanged?.Invoke(newAcStatus);
                }

                return true;

            case PbtPowerSettingChange:
                if (TryHandlePowerSettingChange(lParam, out bool parsedSettingAc))
                {
                    if (TryApplyObservedAcPowerStatus(parsedSettingAc, out bool updatedAcStatus))
                    {
                        PowerSourceChanged?.Invoke(updatedAcStatus);
                    }

                    return true;
                }

                return false;

            case PbtApmSuspend:
                SystemSuspending?.Invoke();
                return true;

            case PbtApmResumeAutomatic:
                bool changedDuringSleep = TryRefreshAcPowerStatus(out bool resumedAcStatus);
                SystemResumed?.Invoke();
                if (changedDuringSleep && Volatile.Read(ref _disposed) == 0)
                {
                    PowerSourceChanged?.Invoke(resumedAcStatus);
                }

                return true;

            default:
                return false;
        }
    }

    internal static bool? ParseAcDcPowerSourceValue(uint dataValue) => dataValue switch
    {
        PoAc => true,
        PoDc or PoHot => false,
        _ => null,
    };

    private bool TryHandlePowerSettingChange(nint lParam, out bool isOnAcPower)
    {
        isOnAcPower = false;
        if (lParam == 0)
        {
            bool? fallback = _readAcPowerStatus();
            if (fallback.HasValue)
            {
                isOnAcPower = fallback.Value;
            }

            return true;
        }

        PowerBroadcastSettingHeader header = Marshal.PtrToStructure<PowerBroadcastSettingHeader>(lParam);
        if (header.PowerSetting != GuidAcDcPowerSource)
        {
            return false;
        }

        if (header.DataLength >= sizeof(uint))
        {
            int headerSize = Marshal.SizeOf<PowerBroadcastSettingHeader>();
            uint rawValue = unchecked((uint)Marshal.ReadInt32(lParam, headerSize));
            bool? parsed = ParseAcDcPowerSourceValue(rawValue);
            if (parsed.HasValue)
            {
                isOnAcPower = parsed.Value;
                return true;
            }
        }

        bool? osFallback = _readAcPowerStatus();
        if (osFallback.HasValue)
        {
            isOnAcPower = osFallback.Value;
        }

        return true;
    }

    private bool TryRefreshAcPowerStatus(out bool currentStatus) =>
        TryApplyObservedAcPowerStatus(_readAcPowerStatus(), out currentStatus);

    private bool TryApplyObservedAcPowerStatus(bool? observed, out bool currentStatus)
    {
        lock (_stateGate)
        {
            bool previous = _isOnAcPower;
            if (!observed.HasValue)
            {
                currentStatus = previous;
                return false;
            }

            currentStatus = observed.Value;
            if (currentStatus == previous)
            {
                return false;
            }

            _isOnAcPower = currentStatus;
            return true;
        }
    }

    private static bool? ReadAcPowerStatusFromOs()
    {
        if (!NativeMethods.GetSystemPowerStatus(out SystemPowerStatus status))
        {
            return null;
        }

        return status.ACLineStatus switch
        {
            0 => false,
            1 => true,
            _ => null,
        };
    }

    private static void SignalThreadShutdown(nint hwnd, uint nativeThreadId, Thread thread)
    {
        if (hwnd != 0)
        {
            _ = NativeMethods.PostMessageW(hwnd, WmClose, 0, 0);
        }

        if (Thread.CurrentThread.ManagedThreadId == thread.ManagedThreadId)
        {
            return;
        }

        if (thread.Join(TimeSpan.FromSeconds(2)))
        {
            return;
        }

        if (nativeThreadId != 0)
        {
            _ = NativeMethods.PostThreadMessageW(nativeThreadId, WmQuit, 0, 0);
        }

        _ = thread.Join(TimeSpan.FromSeconds(2));
    }

    private void RunMessageLoop(StartAttemptState attempt)
    {
        nint hInstance = NativeMethods.GetModuleHandleW(null);
        string className = $"PredatorHelper_PowerWatcher_{Guid.NewGuid():N}";
        WndProcDelegate wndProc = WndProc;
        nint wndProcPtr = Marshal.GetFunctionPointerForDelegate(wndProc);
        nint hwnd = 0;
        bool classRegistered = false;
        bool signaled = false;

        try
        {
            if (IsAttemptCancelled(attempt))
            {
                attempt.Result = HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "Windows power plan watcher start was aborted.");
                attempt.TrySetReady();
                signaled = true;
                return;
            }

            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = wndProcPtr,
                hInstance = hInstance,
                lpszClassName = className,
            };

            if (NativeMethods.RegisterClassExW(ref wc) == 0)
            {
                int err = Marshal.GetLastWin32Error();
                attempt.Result = FailFromWin32("RegisterClassExW", err);
                attempt.TrySetReady();
                signaled = true;
                return;
            }

            classRegistered = true;

            hwnd = NativeMethods.CreateWindowExW(
                0,
                className,
                "PredatorHelperPowerBroadcastSink",
                0,
                0,
                0,
                0,
                0,
                HwndMessage,
                0,
                hInstance,
                0);

            if (hwnd == 0)
            {
                int err = Marshal.GetLastWin32Error();
                attempt.Result = FailFromWin32("CreateWindowExW(HWND_MESSAGE)", err);
                attempt.TrySetReady();
                signaled = true;
                return;
            }

            nint suspendResumeHandle = NativeMethods.RegisterSuspendResumeNotification(
                hwnd,
                DeviceNotifyWindowHandle);
            if (suspendResumeHandle == 0)
            {
                int err = Marshal.GetLastWin32Error();
                attempt.Result = FailFromWin32("RegisterSuspendResumeNotification", err);
                attempt.TrySetReady();
                signaled = true;
                return;
            }

            Volatile.Write(ref _suspendResumeNotifyHandle, suspendResumeHandle);

            Guid acDcGuid = GuidAcDcPowerSource;
            nint powerSettingHandle = NativeMethods.RegisterPowerSettingNotification(
                hwnd,
                ref acDcGuid,
                DeviceNotifyWindowHandle);
            if (powerSettingHandle == 0)
            {
                int err = Marshal.GetLastWin32Error();
                attempt.Result = FailFromWin32("RegisterPowerSettingNotification", err);
                attempt.TrySetReady();
                signaled = true;
                return;
            }

            Volatile.Write(ref _powerSettingNotifyHandle, powerSettingHandle);

            if (IsAttemptCancelled(attempt))
            {
                attempt.Result = HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "Windows power plan watcher start was aborted.");
                attempt.TrySetReady();
                signaled = true;
                return;
            }

            Volatile.Write(ref _nativeThreadId, NativeMethods.GetCurrentThreadId());
            Volatile.Write(ref _hwnd, hwnd);

            _ = TryRefreshAcPowerStatus(out _);

            if (IsAttemptCancelled(attempt))
            {
                attempt.Result = HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "Windows power plan watcher start was aborted.");
                attempt.TrySetReady();
                signaled = true;
                return;
            }

            attempt.Result = HardwareResult.Ok();
            attempt.TrySetReady();
            signaled = true;

            while (!IsAttemptCancelled(attempt))
            {
                int msgResult = NativeMethods.GetMessageW(out MSG msg, 0, 0, 0);
                if (msgResult <= 0)
                {
                    break;
                }

                _ = NativeMethods.TranslateMessage(ref msg);
                _ = NativeMethods.DispatchMessageW(ref msg);
            }
        }
        finally
        {
            if (!signaled)
            {
                attempt.Result = HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "Power plan watcher message thread exited during startup.");
                attempt.TrySetReady();
            }

            UnregisterPowerNotifications();

            if (hwnd != 0 && NativeMethods.IsWindow(hwnd))
            {
                _ = NativeMethods.DestroyWindow(hwnd);
            }

            if (classRegistered)
            {
                _ = NativeMethods.UnregisterClassW(className, hInstance);
            }

            Volatile.Write(ref _hwnd, 0);
            Volatile.Write(ref _nativeThreadId, 0);
            GC.KeepAlive(wndProc);
        }
    }

    private bool IsAttemptCancelled(StartAttemptState attempt) =>
        Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref attempt.Aborted) != 0;

    private void UnregisterPowerNotifications()
    {
        nint powerSettingHandle = Interlocked.Exchange(ref _powerSettingNotifyHandle, 0);
        if (powerSettingHandle != 0)
        {
            _ = NativeMethods.UnregisterPowerSettingNotification(powerSettingHandle);
        }

        nint suspendResumeHandle = Interlocked.Exchange(ref _suspendResumeNotifyHandle, 0);
        if (suspendResumeHandle != 0)
        {
            _ = NativeMethods.UnregisterSuspendResumeNotification(suspendResumeHandle);
        }
    }

    private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case WmPowerBroadcast:
                try
                {
                    if (ProcessPowerBroadcastMessage(wParam, lParam))
                    {
                        return 1;
                    }
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"WindowsPowerPlanWatcher WM_POWERBROADCAST error: {ex.Message}");
                }

                return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);

            case WmClose:
                UnregisterPowerNotifications();
                _ = NativeMethods.DestroyWindow(hwnd);
                return 0;

            case WmDestroy:
                NativeMethods.PostQuitMessage(0);
                return 0;

            default:
                return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    private static HardwareResult FailFromWin32(string operation, int win32Error)
    {
        string detail = new Win32Exception(win32Error).Message;
        HardwareStatus status = win32Error == ErrorAccessDenied
            ? HardwareStatus.AccessDenied
            : HardwareStatus.Unavailable;

        return HardwareResult.Fail(
            status,
            $"{operation} failed (Win32 error {win32Error}: {detail}).",
            unchecked((uint)win32Error));
    }

    private sealed class StartAttemptState
    {
        private int _readyDisposed;

        public ManualResetEventSlim Ready { get; } = new(false);
        public int Aborted;
        public HardwareResult Result = HardwareResult.Fail(
            HardwareStatus.Unavailable,
            "Power plan watcher thread failed to initialize.");

        public void TrySetReady()
        {
            if (Volatile.Read(ref _readyDisposed) != 0)
            {
                return;
            }

            try
            {
                Ready.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void DisposeReady()
        {
            if (Interlocked.Exchange(ref _readyDisposed, 1) == 0)
            {
                Ready.Dispose();
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerBroadcastSettingHeader
    {
        public Guid PowerSetting;
        public uint DataLength;
    }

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

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern nint GetModuleHandleW(string? lpModuleName);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnregisterClassW(string lpClassName, nint hInstance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern nint CreateWindowExW(
            uint dwExStyle,
            string lpClassName,
            string lpWindowName,
            uint dwStyle,
            int X,
            int Y,
            int nWidth,
            int nHeight,
            nint hWndParent,
            nint hMenu,
            nint hInstance,
            nint lpParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindow(nint hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyWindow(nint hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern nint DispatchMessageW(ref MSG lpMsg);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostThreadMessageW(uint idThread, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        public static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern nint RegisterSuspendResumeNotification(nint hRecipient, uint Flags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnregisterSuspendResumeNotification(nint Handle);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern nint RegisterPowerSettingNotification(
            nint hRecipient,
            ref Guid PowerSettingGuid,
            uint Flags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnregisterPowerSettingNotification(nint Handle);
    }
}
