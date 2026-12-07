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

    private const int ErrorAccessDenied = 5;
    private static readonly nint HwndMessage = new(-3);

    private readonly Func<bool?> _readAcPowerStatus;
    private readonly bool _useLiveQueryWhenStopped;
    private readonly object _gate = new();
    private readonly object _stateGate = new();

    private Thread? _thread;
    private nint _hwnd;
    private uint _nativeThreadId;
    private bool _started;
    private int _isOnAcPower;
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
        _isOnAcPower = (_readAcPowerStatus() ?? true) ? 1 : 0;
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
                if (live.HasValue)
                {
                    Volatile.Write(ref _isOnAcPower, live.Value ? 1 : 0);
                }
            }

            return Volatile.Read(ref _isOnAcPower) != 0;
        }
    }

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

            using var ready = new ManualResetEventSlim(false);
            HardwareResult startResult = HardwareResult.Fail(
                HardwareStatus.Unavailable,
                "Power plan watcher thread failed to initialize.");

            var thread = new Thread(() => RunMessageLoop(ready, result => startResult = result))
            {
                IsBackground = true,
                Name = "PredatorHelper.WindowsPowerPlanWatcher",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            if (!ready.Wait(TimeSpan.FromSeconds(5)))
            {
                SignalThreadShutdown(Volatile.Read(ref _hwnd), Volatile.Read(ref _nativeThreadId), thread);
                Volatile.Write(ref _hwnd, 0);
                Volatile.Write(ref _nativeThreadId, 0);
                return HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "Timed out starting Windows power plan watcher.");
            }

            if (!startResult.IsOk)
            {
                if (Thread.CurrentThread.ManagedThreadId != thread.ManagedThreadId)
                {
                    _ = thread.Join(TimeSpan.FromSeconds(2));
                }

                Volatile.Write(ref _hwnd, 0);
                Volatile.Write(ref _nativeThreadId, 0);
                return startResult;
            }

            _thread = thread;
            Volatile.Write(ref _started, true);
            return HardwareResult.Ok();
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

    internal bool ProcessPowerBroadcastMessage(nint wParam)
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

    private bool TryRefreshAcPowerStatus(out bool currentStatus)
    {
        bool? observed = _readAcPowerStatus();
        lock (_stateGate)
        {
            bool previous = Volatile.Read(ref _isOnAcPower) != 0;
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

            Volatile.Write(ref _isOnAcPower, currentStatus ? 1 : 0);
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

    private void RunMessageLoop(ManualResetEventSlim ready, Action<HardwareResult> setStartResult)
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
                setStartResult(FailFromWin32("RegisterClassExW", err));
                ready.Set();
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
                setStartResult(FailFromWin32("CreateWindowExW(HWND_MESSAGE)", err));
                ready.Set();
                signaled = true;
                return;
            }

            Volatile.Write(ref _nativeThreadId, NativeMethods.GetCurrentThreadId());
            Volatile.Write(ref _hwnd, hwnd);

            _ = TryRefreshAcPowerStatus(out _);
            setStartResult(HardwareResult.Ok());
            ready.Set();
            signaled = true;

            while (Volatile.Read(ref _disposed) == 0)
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
                setStartResult(HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "Power plan watcher message thread exited during startup."));
                ready.Set();
            }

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

    private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case WmPowerBroadcast:
                try
                {
                    if (ProcessPowerBroadcastMessage(wParam))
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
    }
}
