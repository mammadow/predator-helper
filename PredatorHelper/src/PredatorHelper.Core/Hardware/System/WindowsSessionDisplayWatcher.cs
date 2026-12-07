using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PredatorHelper.Core.Hardware.System;

public sealed class WindowsSessionDisplayWatcher : ISessionDisplayWatcher
{
    private const uint WmClose = 0x0010;
    private const uint WmDestroy = 0x0002;
    private const uint WmQuit = 0x0012;
    private const uint WmPowerBroadcast = 0x0218;
    private const uint WmWtsSessionChange = 0x02B1;

    private const nint PbtPowerSettingChange = 0x8013;
    private const nint WtsSessionLock = 0x7;
    private const nint WtsSessionUnlock = 0x8;
    private const uint NotifyForThisSession = 0;
    private const uint DeviceNotifyWindowHandle = 0;

    private const uint ConsoleDisplayOff = 0;
    private const uint ConsoleDisplayOn = 1;
    private const uint ConsoleDisplayDimmed = 2;

    private const int ErrorAccessDenied = 5;
    private static readonly nint HwndMessage = new(-3);
    private static readonly Guid GuidConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    private readonly object _lifecycleGate = new();
    private readonly object _stateGate = new();

    private Thread? _thread;
    private nint _hwnd;
    private uint _nativeThreadId;
    private nint _displayNotifyHandle;
    private int _wtsRegistered;
    private bool _started;
    private bool _isSessionLocked;
    private bool _isDisplayOff;
    private int _disposed;

    public bool IsSessionLocked
    {
        get
        {
            lock (_stateGate)
            {
                return _isSessionLocked;
            }
        }
    }

    public bool IsDisplayOff
    {
        get
        {
            lock (_stateGate)
            {
                return _isDisplayOff;
            }
        }
    }

    public event Action<bool>? SessionLockChanged;
    public event Action<bool>? DisplayPowerChanged;

    internal nint WindowHandle => Volatile.Read(ref _hwnd);

    public HardwareResult Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, "WindowsSessionDisplayWatcher has been disposed.");
        }

        lock (_lifecycleGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, "WindowsSessionDisplayWatcher has been disposed.");
            }

            if (_started)
            {
                return HardwareResult.Ok();
            }

            var attempt = new StartAttemptState();
            var thread = new Thread(() => RunMessageLoop(attempt))
            {
                IsBackground = true,
                Name = "PredatorHelper.SessionDisplayWatcher",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            try
            {
                if (!attempt.Ready.Wait(TimeSpan.FromSeconds(5)))
                {
                    Volatile.Write(ref attempt.Aborted, 1);
                    nint earlyHwnd = Volatile.Read(ref _hwnd);
                    uint earlyTid = Volatile.Read(ref _nativeThreadId);
                    SignalThreadShutdown(earlyHwnd, earlyTid, thread);
                    return HardwareResult.Fail(
                        HardwareStatus.Unavailable,
                        "Timed out waiting for session/display watcher window startup.");
                }

                if (!attempt.Result.IsOk)
                {
                    if (Thread.CurrentThread.ManagedThreadId != thread.ManagedThreadId)
                    {
                        _ = thread.Join(TimeSpan.FromSeconds(2));
                    }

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

        lock (_lifecycleGate)
        {
            thread = _thread;
            hwnd = Volatile.Read(ref _hwnd);
            nativeThreadId = Volatile.Read(ref _nativeThreadId);
            _thread = null;
            Volatile.Write(ref _hwnd, 0);
            Volatile.Write(ref _nativeThreadId, 0);
            Volatile.Write(ref _started, false);
        }

        if (thread is not null)
        {
            SignalThreadShutdown(hwnd, nativeThreadId, thread);
        }
    }

    internal bool ProcessWtsSessionChange(nint wParam)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        bool? targetLocked = wParam switch
        {
            WtsSessionLock => true,
            WtsSessionUnlock => false,
            _ => null,
        };

        if (!targetLocked.HasValue)
        {
            return false;
        }

        bool changed = false;
        lock (_stateGate)
        {
            if (_isSessionLocked != targetLocked.Value)
            {
                _isSessionLocked = targetLocked.Value;
                changed = true;
            }
        }

        if (changed)
        {
            SessionLockChanged?.Invoke(targetLocked.Value);
        }

        return true;
    }

    internal bool ProcessPowerBroadcastMessage(nint wParam, nint lParam)
    {
        if (Volatile.Read(ref _disposed) != 0 || wParam != PbtPowerSettingChange || lParam == 0)
        {
            return false;
        }

        PowerBroadcastSettingHeader header = Marshal.PtrToStructure<PowerBroadcastSettingHeader>(lParam);
        if (header.PowerSetting != GuidConsoleDisplayState || header.DataLength < sizeof(uint))
        {
            return false;
        }

        int headerSize = Marshal.SizeOf<PowerBroadcastSettingHeader>();
        uint rawValue = unchecked((uint)Marshal.ReadInt32(lParam, headerSize));
        bool? targetOff = rawValue switch
        {
            ConsoleDisplayOff => true,
            ConsoleDisplayOn or ConsoleDisplayDimmed => false,
            _ => null,
        };

        if (!targetOff.HasValue)
        {
            return false;
        }

        bool changed = false;
        lock (_stateGate)
        {
            if (_isDisplayOff != targetOff.Value)
            {
                _isDisplayOff = targetOff.Value;
                changed = true;
            }
        }

        if (changed)
        {
            DisplayPowerChanged?.Invoke(targetOff.Value);
        }

        return true;
    }

    private void RunMessageLoop(StartAttemptState attempt)
    {
        nint hInstance = NativeMethods.GetModuleHandleW(null);
        string className = $"PredatorHelper_SessionWatcher_{Guid.NewGuid():N}";
        WndProcDelegate wndProc = WndProc;
        nint wndProcPtr = Marshal.GetFunctionPointerForDelegate(wndProc);
        nint hwnd = 0;
        bool classRegistered = false;
        bool signaled = false;

        try
        {
            if (IsAttemptCancelled(attempt))
            {
                attempt.Result = HardwareResult.Fail(HardwareStatus.Unavailable, "Session display watcher start was aborted.");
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
                attempt.Result = FailFromWin32("RegisterClassExW", Marshal.GetLastWin32Error());
                attempt.TrySetReady();
                signaled = true;
                return;
            }

            classRegistered = true;

            hwnd = NativeMethods.CreateWindowExW(
                0,
                className,
                "PredatorHelperSessionDisplaySink",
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
                attempt.Result = FailFromWin32("CreateWindowExW(HWND_MESSAGE)", Marshal.GetLastWin32Error());
                attempt.TrySetReady();
                signaled = true;
                return;
            }

            if (!NativeMethods.WTSRegisterSessionNotification(hwnd, NotifyForThisSession))
            {
                attempt.Result = FailFromWin32("WTSRegisterSessionNotification", Marshal.GetLastWin32Error());
                attempt.TrySetReady();
                signaled = true;
                return;
            }

            Volatile.Write(ref _wtsRegistered, 1);

            Guid displayGuid = GuidConsoleDisplayState;
            nint displayHandle = NativeMethods.RegisterPowerSettingNotification(
                hwnd,
                ref displayGuid,
                DeviceNotifyWindowHandle);
            if (displayHandle == 0)
            {
                attempt.Result = FailFromWin32("RegisterPowerSettingNotification", Marshal.GetLastWin32Error());
                attempt.TrySetReady();
                signaled = true;
                return;
            }

            Volatile.Write(ref _displayNotifyHandle, displayHandle);

            if (IsAttemptCancelled(attempt))
            {
                attempt.Result = HardwareResult.Fail(HardwareStatus.Unavailable, "Session display watcher start was aborted.");
                attempt.TrySetReady();
                signaled = true;
                return;
            }

            Volatile.Write(ref _nativeThreadId, NativeMethods.GetCurrentThreadId());
            Volatile.Write(ref _hwnd, hwnd);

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
                    "Session display watcher thread exited during startup.");
                attempt.TrySetReady();
            }

            UnregisterNotifications(hwnd);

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

    private nint WndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case WmWtsSessionChange:
                try
                {
                    _ = ProcessWtsSessionChange(wParam);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[WindowsSessionDisplayWatcher] WM_WTSSESSION_CHANGE handler error: {ex.Message}");
                }

                return 0;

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
                    Trace.WriteLine($"[WindowsSessionDisplayWatcher] WM_POWERBROADCAST handler error: {ex.Message}");
                }

                break;

            case WmClose:
                UnregisterNotifications(hWnd);
                _ = NativeMethods.DestroyWindow(hWnd);
                return 0;

            case WmDestroy:
                NativeMethods.PostQuitMessage(0);
                return 0;
        }

        return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void UnregisterNotifications(nint hwnd)
    {
        nint displayHandle = Interlocked.Exchange(ref _displayNotifyHandle, 0);
        if (displayHandle != 0)
        {
            _ = NativeMethods.UnregisterPowerSettingNotification(displayHandle);
        }

        if (Interlocked.Exchange(ref _wtsRegistered, 0) != 0 && hwnd != 0)
        {
            _ = NativeMethods.WTSUnRegisterSessionNotification(hwnd);
        }
    }

    private bool IsAttemptCancelled(StartAttemptState attempt) =>
        Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref attempt.Aborted) != 0;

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

    private static HardwareResult FailFromWin32(string operation, int win32Error)
    {
        if (win32Error == 0)
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, $"{operation} failed.");
        }

        string detail = new Win32Exception(win32Error).Message;
        HardwareStatus status = win32Error == ErrorAccessDenied
            ? HardwareStatus.AccessDenied
            : HardwareStatus.Unavailable;
        return HardwareResult.Fail(status, $"{operation} failed (Win32 error {win32Error}: {detail}).", unchecked((uint)win32Error));
    }

    private sealed class StartAttemptState
    {
        private readonly object _readyGate = new();
        private bool _readyDisposed;

        public ManualResetEventSlim Ready { get; } = new(false);
        public int Aborted;
        public HardwareResult Result = HardwareResult.Fail(HardwareStatus.Unavailable, "Not initialized.");

        public void TrySetReady()
        {
            lock (_readyGate)
            {
                if (!_readyDisposed)
                {
                    Ready.Set();
                }
            }
        }

        public void DisposeReady()
        {
            lock (_readyGate)
            {
                if (_readyDisposed)
                {
                    return;
                }

                _readyDisposed = true;
                Ready.Dispose();
            }
        }
    }

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerBroadcastSettingHeader
    {
        public Guid PowerSetting;
        public uint DataLength;
    }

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
        public int X;
        public int Y;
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

    private static partial class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern nint GetModuleHandleW(string? lpModuleName);

        [DllImport("kernel32.dll")]
        internal static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool UnregisterClassW(string lpClassName, nint hInstance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern nint CreateWindowExW(
            uint dwExStyle,
            string lpClassName,
            string lpWindowName,
            uint dwStyle,
            int x,
            int y,
            int nWidth,
            int nHeight,
            nint hWndParent,
            nint hMenu,
            nint hInstance,
            nint lpParam);

        [DllImport("user32.dll")]
        internal static extern bool IsWindow(nint hWnd);

        [DllImport("user32.dll")]
        internal static extern bool DestroyWindow(nint hWnd);

        [DllImport("user32.dll")]
        internal static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        internal static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        internal static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        internal static extern nint DispatchMessageW(ref MSG lpMsg);

        [DllImport("user32.dll")]
        internal static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        internal static extern bool PostThreadMessageW(uint idThread, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        internal static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern nint RegisterPowerSettingNotification(nint hRecipient, ref Guid powerSettingGuid, uint flags);

        [DllImport("user32.dll")]
        internal static extern bool UnregisterPowerSettingNotification(nint handle);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        internal static extern bool WTSRegisterSessionNotification(nint hWnd, uint dwFlags);

        [DllImport("wtsapi32.dll")]
        internal static extern bool WTSUnRegisterSessionNotification(nint hWnd);
    }
}
