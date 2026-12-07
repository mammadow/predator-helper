using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PredatorHelper.Core.Hardware.System;

public static class RawInputParser
{
    public const ushort RiKeyMake = 0x0000;
    public const ushort RiKeyBreak = 0x0001;
    public const ushort RiKeyE0 = 0x0002;
    public const ushort RiKeyE1 = 0x0004;

    public static RawInputKeyEvent? ParseKeyboardRawInput(
        ushort makeCode,
        ushort flags,
        ushort vKey,
        DateTimeOffset timestamp)
    {
        if ((flags & RiKeyBreak) != 0)
        {
            return null;
        }

        return new RawInputKeyEvent(
            RawInputEventKind.Keyboard,
            makeCode,
            flags,
            vKey,
            RawHidBytes: null,
            timestamp);
    }

    public static bool TryMatchPredatorKey(
        RawInputKeyEvent evt,
        ushort configuredMakeCode,
        ushort configuredFlags)
    {
        if (evt.Kind != RawInputEventKind.Keyboard)
        {
            return false;
        }

        if ((evt.Flags & RiKeyBreak) != 0 || (configuredFlags & RiKeyBreak) != 0)
        {
            return false;
        }

        return evt.MakeCode == configuredMakeCode && evt.Flags == configuredFlags;
    }
}

public sealed class RawInputHotkeyListener : IRawInputHotkeyListener
{
    private const uint WmDestroy = 0x0002;
    private const uint WmClose = 0x0010;
    private const uint WmQuit = 0x0012;
    private const uint WmInput = 0x00FF;

    private const uint RidInput = 0x10000003u;
    private const uint RimTypeKeyboard = 1;
    private const uint RimTypeHid = 2;

    private const uint RidevRemove = 0x00000001u;
    private const uint RidevInputSink = 0x00000100u;
    private const uint RidiDeviceInfo = 0x2000000Bu;

    private const ushort HidUsagePageGenericDesktop = 0x0001;
    private const ushort HidUsageGenericKeyboard = 0x0006;
    private const ushort HidUsagePageConsumer = 0x000C;
    private const ushort HidUsageConsumerControl = 0x0001;
    private const ushort HidUsagePageVendor = 0xFF00;

    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorAccessDenied = 5;

    private static readonly nint HwndMessage = new(-3);

    private readonly object _gate = new();
    private Thread? _thread;
    private nint _hwnd;
    private uint _nativeThreadId;
    private List<RAWINPUTDEVICE>? _registeredDevices;
    private bool _started;
    private int _disposed;

    public event Action<RawInputKeyEvent>? InputReceived;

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
                Name = "PredatorHelper.RawInputHotkeyListener",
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
                        "Timed out starting Raw Input hotkey listener.");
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
                _started = true;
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
            _started = false;
        }

        if (thread is not null)
        {
            SignalThreadShutdown(hwnd, nativeThreadId, thread);
        }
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
        string className = $"PredatorHelper_RawInput_{Guid.NewGuid():N}";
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
                    "Raw Input hotkey listener start was aborted.");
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
                "PredatorHelperRawInputSink",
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

            if (IsAttemptCancelled(attempt))
            {
                attempt.Result = HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "Raw Input hotkey listener start was aborted.");
                attempt.TrySetReady();
                signaled = true;
                return;
            }

            if (!TryRegisterDevices(hwnd, out List<RAWINPUTDEVICE> registered, out HardwareResult regFailure))
            {
                attempt.Result = regFailure;
                attempt.TrySetReady();
                signaled = true;
                return;
            }

            _registeredDevices = registered;

            if (IsAttemptCancelled(attempt))
            {
                attempt.Result = HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "Raw Input hotkey listener start was aborted.");
                attempt.TrySetReady();
                signaled = true;
                return;
            }

            Volatile.Write(ref _nativeThreadId, NativeMethods.GetCurrentThreadId());
            Interlocked.Exchange(ref _hwnd, hwnd);

            if (IsAttemptCancelled(attempt))
            {
                attempt.Result = HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "Raw Input hotkey listener start was aborted.");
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
                    "Raw Input message thread exited during startup.");
                attempt.TrySetReady();
            }

            UnregisterCurrentDevices();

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

    private static bool TryRegisterDevices(
        nint hwnd,
        out List<RAWINPUTDEVICE> registered,
        out HardwareResult failure)
    {
        registered = [];
        failure = HardwareResult.Ok();

        uint structSize = (uint)Marshal.SizeOf<RAWINPUTDEVICE>();
        var keyboard = new RAWINPUTDEVICE
        {
            usUsagePage = HidUsagePageGenericDesktop,
            usUsage = HidUsageGenericKeyboard,
            dwFlags = RidevInputSink,
            hwndTarget = hwnd,
        };
        var consumer = new RAWINPUTDEVICE
        {
            usUsagePage = HidUsagePageConsumer,
            usUsage = HidUsageConsumerControl,
            dwFlags = RidevInputSink,
            hwndTarget = hwnd,
        };

        var desired = new List<RAWINPUTDEVICE> { keyboard, consumer };
        foreach ((ushort usagePage, ushort usage) in DiscoverVendorHidUsages())
        {
            desired.Add(new RAWINPUTDEVICE
            {
                usUsagePage = usagePage,
                usUsage = usage,
                dwFlags = RidevInputSink,
                hwndTarget = hwnd,
            });
        }

        RAWINPUTDEVICE[] batch = [.. desired];
        if (NativeMethods.RegisterRawInputDevices(batch, (uint)batch.Length, structSize))
        {
            registered.AddRange(batch);
            return true;
        }

        // Fall back to registering Keyboard as required and Consumer / Vendor HID as best-effort
        // so an optional or restricted TLC never blocks standard keyboard capture.
        if (!NativeMethods.RegisterRawInputDevices([keyboard], 1, structSize))
        {
            int err = Marshal.GetLastWin32Error();
            failure = FailFromWin32("RegisterRawInputDevices(Keyboard)", err);
            return false;
        }

        registered.Add(keyboard);

        for (int i = 1; i < desired.Count; i++)
        {
            RAWINPUTDEVICE optional = desired[i];
            if (NativeMethods.RegisterRawInputDevices([optional], 1, structSize))
            {
                registered.Add(optional);
            }
        }

        return true;
    }

    private static IReadOnlyList<(ushort UsagePage, ushort Usage)> DiscoverVendorHidUsages()
    {
        uint listStructSize = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();
        RAWINPUTDEVICELIST[]? devices = null;
        uint acquired = 0;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint count = 0;
            if (NativeMethods.GetRawInputDeviceList(null, ref count, listStructSize) != 0 || count == 0)
            {
                return [];
            }

            devices = new RAWINPUTDEVICELIST[count];
            acquired = NativeMethods.GetRawInputDeviceList(devices, ref count, listStructSize);
            if (acquired != uint.MaxValue)
            {
                break;
            }

            if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
            {
                return [];
            }

            devices = null;
        }

        if (devices is null || acquired == uint.MaxValue)
        {
            return [];
        }

        var usages = new HashSet<(ushort UsagePage, ushort Usage)>();
        uint infoSize = (uint)Marshal.SizeOf<RID_DEVICE_INFO>();
        int limit = (int)Math.Min(acquired, (uint)devices.Length);

        for (int i = 0; i < limit; i++)
        {
            if (devices[i].dwType != RimTypeHid)
            {
                continue;
            }

            var info = new RID_DEVICE_INFO { cbSize = infoSize };
            uint cbSize = infoSize;
            uint res = NativeMethods.GetRawInputDeviceInfoW(
                devices[i].hDevice,
                RidiDeviceInfo,
                ref info,
                ref cbSize);

            if (res == uint.MaxValue || res == 0)
            {
                continue;
            }

            if (info.dwType == RimTypeHid && info.hid.usUsagePage == HidUsagePageVendor)
            {
                usages.Add((info.hid.usUsagePage, info.hid.usUsage));
            }
        }

        return usages.ToArray();
    }

    private void UnregisterCurrentDevices()
    {
        List<RAWINPUTDEVICE>? registered = _registeredDevices;
        if (registered is null || registered.Count == 0)
        {
            return;
        }

        _registeredDevices = null;
        var removals = new RAWINPUTDEVICE[registered.Count];
        for (int i = 0; i < registered.Count; i++)
        {
            removals[i] = new RAWINPUTDEVICE
            {
                usUsagePage = registered[i].usUsagePage,
                usUsage = registered[i].usUsage,
                dwFlags = RidevRemove,
                hwndTarget = 0,
            };
        }

        _ = NativeMethods.RegisterRawInputDevices(
            removals,
            (uint)removals.Length,
            (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
    }

    private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case WmInput:
                try
                {
                    HandleWmInput(lParam);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"RawInputHotkeyListener WM_INPUT error: {ex.Message}");
                }

                return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);

            case WmClose:
                UnregisterCurrentDevices();
                _ = NativeMethods.DestroyWindow(hwnd);
                return 0;

            case WmDestroy:
                NativeMethods.PostQuitMessage(0);
                return 0;

            default:
                return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    private unsafe void HandleWmInput(nint lParam)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        uint headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        uint size = 0;
        if (NativeMethods.GetRawInputData(lParam, RidInput, null, ref size, headerSize) != 0 ||
            size < headerSize ||
            size > 64 * 1024)
        {
            return;
        }

        byte[]? rented = size <= 256 ? null : new byte[size];
        Span<byte> buffer = size <= 256 ? stackalloc byte[(int)size] : rented;

        uint bytesRead;
        fixed (byte* pData = buffer)
        {
            bytesRead = NativeMethods.GetRawInputData(lParam, RidInput, pData, ref size, headerSize);
        }

        if (bytesRead == uint.MaxValue || bytesRead < headerSize)
        {
            return;
        }

        RAWINPUTHEADER header = MemoryMarshal.Read<RAWINPUTHEADER>(buffer);
        ReadOnlySpan<byte> payload = buffer[(int)headerSize..(int)bytesRead];
        DateTimeOffset timestamp = DateTimeOffset.UtcNow;

        if (header.dwType == RimTypeKeyboard)
        {
            if (payload.Length < Marshal.SizeOf<RAWKEYBOARD>())
            {
                return;
            }

            RAWKEYBOARD kb = MemoryMarshal.Read<RAWKEYBOARD>(payload);
            RawInputKeyEvent? parsed = RawInputParser.ParseKeyboardRawInput(
                kb.MakeCode,
                kb.Flags,
                kb.VKey,
                timestamp);

            if (parsed.HasValue && Volatile.Read(ref _disposed) == 0)
            {
                InputReceived?.Invoke(parsed.Value);
            }
        }
        else if (header.dwType == RimTypeHid)
        {
            if (payload.Length < 8)
            {
                return;
            }

            uint dwSizeHid = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
            uint dwCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..8]);
            ulong totalBytes = (ulong)dwSizeHid * dwCount;
            ReadOnlySpan<byte> hidData = payload[8..];

            if (totalBytes == 0 || totalBytes > (ulong)hidData.Length)
            {
                return;
            }

            byte[] rawBytes = hidData[..(int)totalBytes].ToArray();
            if (Volatile.Read(ref _disposed) == 0)
            {
                InputReceived?.Invoke(new RawInputKeyEvent(
                    RawInputEventKind.Hid,
                    MakeCode: 0,
                    Flags: 0,
                    VKey: 0,
                    rawBytes,
                    timestamp));
            }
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
            "Raw Input hotkey thread failed to initialize.");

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
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public nint hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICELIST
    {
        public nint hDevice;
        public uint dwType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public nint hDevice;
        public nuint wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWKEYBOARD
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint ExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RID_DEVICE_INFO_MOUSE
    {
        public uint dwId;
        public uint dwNumberOfButtons;
        public uint dwSampleRate;
        public int fHasHorizontalWheel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RID_DEVICE_INFO_KEYBOARD
    {
        public uint dwType;
        public uint dwSubType;
        public uint dwKeyboardMode;
        public uint dwNumberOfFunctionKeys;
        public uint dwNumberOfIndicators;
        public uint dwNumberOfKeysTotal;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RID_DEVICE_INFO_HID
    {
        public uint dwVendorId;
        public uint dwProductId;
        public uint dwVersionNumber;
        public ushort usUsagePage;
        public ushort usUsage;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct RID_DEVICE_INFO
    {
        [FieldOffset(0)]
        public uint cbSize;

        [FieldOffset(4)]
        public uint dwType;

        [FieldOffset(8)]
        public RID_DEVICE_INFO_MOUSE mouse;

        [FieldOffset(8)]
        public RID_DEVICE_INFO_KEYBOARD keyboard;

        [FieldOffset(8)]
        public RID_DEVICE_INFO_HID hid;
    }

    private static class NativeMethods
    {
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
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool RegisterRawInputDevices(
            [In] RAWINPUTDEVICE[] pRawInputDevices,
            uint uiNumDevices,
            uint cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern unsafe uint GetRawInputData(
            nint hRawInput,
            uint uiCommand,
            byte* pData,
            ref uint pcbSize,
            uint cbSizeHeader);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetRawInputDeviceList(
            [Out] RAWINPUTDEVICELIST[]? pRawInputDeviceList,
            ref uint puiNumDevices,
            uint cbSize);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint GetRawInputDeviceInfoW(
            nint hDevice,
            uint uiCommand,
            ref RID_DEVICE_INFO pData,
            ref uint pcbSize);
    }
}
