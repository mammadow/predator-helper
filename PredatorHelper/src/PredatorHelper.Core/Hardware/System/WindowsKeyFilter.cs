using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PredatorHelper.Core.Hardware.System;

[UnmanagedFunctionPointer(CallingConvention.StdCall)]
public delegate nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam);

public interface IKeyboardHookNative
{
    nint SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, out int win32Error);
    bool UnhookWindowsHookEx(nint hhk);
    nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);
}

public sealed class WindowsKeyFilter : IWindowsKeyFilter
{
    public const int WhKeyboardLl = 13;
    public const int VkLWin = 0x5B;
    public const int VkRWin = 0x5C;
    public const int VkApps = 0x5D;

    internal const int HcAction = 0;
    internal const nint WmKeyDown = 0x0100;
    internal const nint WmKeyUp = 0x0101;
    internal const nint WmSysKeyDown = 0x0104;
    internal const nint WmSysKeyUp = 0x0105;
    internal const uint LlkhfUp = 0x00000080u;

    private const int ErrorAccessDenied = 5;

    private readonly IKeyboardHookNative _native;
    private readonly LowLevelKeyboardProc _hookProc;
    private readonly object _sync = new();

    private nint _hookHandle;
    private bool _isLocked;
    private bool _hookActive;
    private int _disposed;

    public WindowsKeyFilter()
        : this(new Win32KeyboardHookNative())
    {
    }

    public WindowsKeyFilter(IKeyboardHookNative native)
    {
        ArgumentNullException.ThrowIfNull(native);
        _native = native;
        _hookProc = OnLowLevelKeyboardHook;
    }

    public bool IsLocked => Volatile.Read(ref _isLocked) && Volatile.Read(ref _disposed) == 0;

    public static bool ShouldBlockVirtualKey(int vkCode, bool isLocked) =>
        isLocked && vkCode is VkLWin or VkRWin or VkApps;

    public static bool ShouldBlockKeyboardMessage(
        int nCode,
        nint wParam,
        uint flags,
        int vkCode,
        bool isLocked)
    {
        if (nCode != HcAction || !isLocked)
        {
            return false;
        }

        // Never block key-up transitions (or LLKHF_UP) so keys held across lock transitions never stick.
        if (wParam == WmKeyUp || wParam == WmSysKeyUp || (flags & LlkhfUp) != 0)
        {
            return false;
        }

        bool isKeyDown = wParam == WmKeyDown || wParam == WmSysKeyDown;
        return isKeyDown && ShouldBlockVirtualKey(vkCode, isLocked: true);
    }

    public HardwareResult SetLocked(bool locked)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (locked)
            {
                if (_isLocked && _hookHandle != 0)
                {
                    return HardwareResult.Ok();
                }

                Volatile.Write(ref _hookActive, true);
                nint handle = _native.SetWindowsHookEx(WhKeyboardLl, _hookProc, out int win32Error);

                if (Volatile.Read(ref _disposed) != 0)
                {
                    Volatile.Write(ref _hookActive, false);
                    Volatile.Write(ref _isLocked, false);
                    if (handle != 0)
                    {
                        _ = SafeUnhook(handle);
                    }

                    throw new ObjectDisposedException(nameof(WindowsKeyFilter));
                }

                if (handle == 0)
                {
                    Volatile.Write(ref _hookActive, false);
                    Volatile.Write(ref _isLocked, false);
                    return FailFromWin32("SetWindowsHookEx(WH_KEYBOARD_LL)", win32Error);
                }

                Volatile.Write(ref _hookHandle, handle);
                Volatile.Write(ref _isLocked, true);
                return HardwareResult.Ok();
            }

            Volatile.Write(ref _hookActive, false);
            Volatile.Write(ref _isLocked, false);

            nint activeHandle = _hookHandle;
            Volatile.Write(ref _hookHandle, 0);

            if (activeHandle != 0 && !_native.UnhookWindowsHookEx(activeHandle))
            {
                return HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "UnhookWindowsHookEx failed while unlocking Windows key filter.");
            }

            return HardwareResult.Ok();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref _hookActive, false);
        Volatile.Write(ref _isLocked, false);

        lock (_sync)
        {
            nint handle = _hookHandle;
            Volatile.Write(ref _hookHandle, 0);

            if (handle != 0)
            {
                _ = SafeUnhook(handle);
            }
        }
    }

    private nint OnLowLevelKeyboardHook(int nCode, nint wParam, nint lParam)
    {
        if (nCode == HcAction &&
            lParam != 0 &&
            Volatile.Read(ref _disposed) == 0 &&
            Volatile.Read(ref _hookActive))
        {
            KbdLlHookStruct info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            if (ShouldBlockKeyboardMessage(nCode, wParam, info.flags, unchecked((int)info.vkCode), isLocked: true))
            {
                return 1;
            }
        }

        return _native.CallNextHookEx(Volatile.Read(ref _hookHandle), nCode, wParam, lParam);
    }

    private bool SafeUnhook(nint handle)
    {
        try
        {
            return _native.UnhookWindowsHookEx(handle);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"WindowsKeyFilter unhook error: {ex.Message}");
            return false;
        }
    }

    private static HardwareResult FailFromWin32(string operation, int win32Error)
    {
        if (win32Error == 0)
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                $"{operation} failed without a Win32 error code.");
        }

        string detail = new Win32Exception(win32Error).Message;
        HardwareStatus status = win32Error == ErrorAccessDenied
            ? HardwareStatus.AccessDenied
            : HardwareStatus.Unavailable;

        return HardwareResult.Fail(
            status,
            $"{operation} failed (Win32 error {win32Error}: {detail}).",
            unchecked((uint)win32Error));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
    }

    private sealed class Win32KeyboardHookNative : IKeyboardHookNative
    {
        private const uint WmQuit = 0x0012;
        private const uint PmNoRemove = 0x0000;
        private const int ErrorOperationAborted = 995;
        private const int ErrorTimeout = 1460;

        private readonly object _hooksSync = new();
        private readonly Dictionary<nint, HookThreadState> _hooks = [];

        public nint SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, out int win32Error)
        {
            ArgumentNullException.ThrowIfNull(lpfn);

            var state = new HookThreadState();
            var thread = new Thread(() => RunHookLoop(idHook, lpfn, state))
            {
                IsBackground = true,
                Name = "PredatorHelper.WindowsKeyFilter",
            };
            thread.SetApartmentState(ApartmentState.STA);
            state.Thread = thread;
            thread.Start();

            try
            {
                if (!state.Ready.Wait(TimeSpan.FromSeconds(5)))
                {
                    Volatile.Write(ref state.Aborted, 1);
                    Volatile.Write(ref state.StopRequested, 1);

                    uint tid = Volatile.Read(ref state.NativeThreadId);
                    if (tid != 0)
                    {
                        _ = NativeMethods.PostThreadMessageW(tid, WmQuit, 0, 0);
                    }

                    win32Error = ErrorTimeout;
                    return 0;
                }

                nint hookHandle = Volatile.Read(ref state.HookHandle);
                if (hookHandle == 0)
                {
                    if (Thread.CurrentThread.ManagedThreadId != thread.ManagedThreadId)
                    {
                        _ = thread.Join(TimeSpan.FromSeconds(2));
                    }

                    win32Error = state.Win32Error;
                    return 0;
                }

                lock (_hooksSync)
                {
                    _hooks[hookHandle] = state;
                }

                win32Error = 0;
                return hookHandle;
            }
            finally
            {
                state.DisposeReady();
            }
        }

        public bool UnhookWindowsHookEx(nint hhk)
        {
            if (hhk == 0)
            {
                return false;
            }

            HookThreadState? state;
            lock (_hooksSync)
            {
                _hooks.Remove(hhk, out state);
            }

            if (state is null)
            {
                return NativeMethods.UnhookWindowsHookEx(hhk);
            }

            Volatile.Write(ref state.StopRequested, 1);

            bool unhooked = true;
            if (Interlocked.Exchange(ref state.Unhooked, 1) == 0)
            {
                unhooked = NativeMethods.UnhookWindowsHookEx(hhk);
            }

            uint tid = Volatile.Read(ref state.NativeThreadId);
            if (tid != 0)
            {
                _ = NativeMethods.PostThreadMessageW(tid, WmQuit, 0, 0);
            }

            if (state.Thread is Thread thread &&
                Thread.CurrentThread.ManagedThreadId != thread.ManagedThreadId)
            {
                _ = thread.Join(TimeSpan.FromSeconds(2));
            }

            return unhooked;
        }

        public nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam) =>
            NativeMethods.CallNextHookEx(hhk, nCode, wParam, lParam);

        private static void RunHookLoop(int idHook, LowLevelKeyboardProc lpfn, HookThreadState state)
        {
            bool signaled = false;

            try
            {
                // Ensure the thread message queue exists before Ready is signaled so WM_QUIT cannot be lost.
                _ = NativeMethods.PeekMessageW(out _, 0, 0, 0, PmNoRemove);
                Volatile.Write(ref state.NativeThreadId, NativeMethods.GetCurrentThreadId());

                if (Volatile.Read(ref state.Aborted) != 0)
                {
                    state.Win32Error = ErrorOperationAborted;
                    state.TrySetReady();
                    signaled = true;
                    return;
                }

                nint procPtr = Marshal.GetFunctionPointerForDelegate(lpfn);
                nint hMod = NativeMethods.GetModuleHandleW(null);
                if (hMod == 0)
                {
                    hMod = NativeMethods.GetModuleHandleW("user32.dll");
                }

                nint hookHandle = NativeMethods.SetWindowsHookExW(idHook, procPtr, hMod, 0);
                if (hookHandle == 0)
                {
                    state.Win32Error = Marshal.GetLastWin32Error();
                    state.TrySetReady();
                    signaled = true;
                    return;
                }

                Volatile.Write(ref state.HookHandle, hookHandle);

                if (Volatile.Read(ref state.Aborted) != 0)
                {
                    if (Interlocked.Exchange(ref state.Unhooked, 1) == 0)
                    {
                        _ = NativeMethods.UnhookWindowsHookEx(hookHandle);
                    }

                    Volatile.Write(ref state.HookHandle, 0);
                    state.Win32Error = ErrorOperationAborted;
                    state.TrySetReady();
                    signaled = true;
                    return;
                }

                state.TrySetReady();
                signaled = true;

                while (Volatile.Read(ref state.StopRequested) == 0)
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
            catch (Exception ex)
            {
                Trace.WriteLine($"WindowsKeyFilter hook loop error: {ex.Message}");
            }
            finally
            {
                if (!signaled)
                {
                    state.TrySetReady();
                }

                nint hookHandle = Volatile.Read(ref state.HookHandle);
                if (hookHandle != 0 && Interlocked.Exchange(ref state.Unhooked, 1) == 0)
                {
                    _ = NativeMethods.UnhookWindowsHookEx(hookHandle);
                }

                GC.KeepAlive(lpfn);
            }
        }

        private sealed class HookThreadState
        {
            private int _readyDisposed;

            public ManualResetEventSlim Ready { get; } = new(false);
            public Thread? Thread;
            public nint HookHandle;
            public uint NativeThreadId;
            public int Win32Error;
            public int Aborted;
            public int StopRequested;
            public int Unhooked;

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

        private static class NativeMethods
        {
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern nint GetModuleHandleW(string? lpModuleName);

            [DllImport("kernel32.dll")]
            public static extern uint GetCurrentThreadId();

            [DllImport("user32.dll", SetLastError = true)]
            public static extern nint SetWindowsHookExW(int idHook, nint lpfn, nint hmod, uint dwThreadId);

            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool UnhookWindowsHookEx(nint hhk);

            [DllImport("user32.dll")]
            public static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool PeekMessageW(
                out MSG lpMsg,
                nint hWnd,
                uint wMsgFilterMin,
                uint wMsgFilterMax,
                uint wRemoveMsg);

            [DllImport("user32.dll", SetLastError = true)]
            public static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool TranslateMessage(ref MSG lpMsg);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            public static extern nint DispatchMessageW(ref MSG lpMsg);

            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool PostThreadMessageW(uint idThread, uint msg, nint wParam, nint lParam);
        }
    }
}
