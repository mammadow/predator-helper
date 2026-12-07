using System.Diagnostics;
using System.Runtime.InteropServices;
using PredatorHelper.Core.Services.Rgb;

namespace PredatorHelper.Core.Hardware.System;

public sealed class TypingActivityListener : ITypingActivitySource
{
    private const int HcAction = 0;
    private const nint WmKeyDown = 0x0100;
    private const nint WmSysKeyDown = 0x0104;
    private const uint LlkhfUp = 0x00000080u;

    private readonly IKeyboardHookNative _native;
    private readonly TimeProvider _timeProvider;
    private readonly LowLevelKeyboardProc _hookProc;
    private readonly object _sync = new();
    private readonly long[] _lastZoneTicks = new long[4];

    private nint _hookHandle;
    private int _isActive;
    private int _disposed;

    public TypingActivityListener()
        : this(new WindowsKeyFilter.Win32KeyboardHookNative(), TimeProvider.System)
    {
    }

    public TypingActivityListener(IKeyboardHookNative native, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(native);
        _native = native;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _hookProc = OnLowLevelKeyboardHook;
    }

    public bool IsActive => Volatile.Read(ref _isActive) != 0 && Volatile.Read(ref _disposed) == 0;

    public HardwareResult Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, "TypingActivityListener has been disposed.");
        }

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, "TypingActivityListener has been disposed.");
            }

            if (_hookHandle != 0)
            {
                return HardwareResult.Ok();
            }

            nint handle = _native.SetWindowsHookEx(WindowsKeyFilter.WhKeyboardLl, _hookProc, out int win32Error);
            if (handle == 0)
            {
                return WindowsKeyFilter.FailFromWin32("SetWindowsHookEx(WH_KEYBOARD_LL)", win32Error);
            }

            Volatile.Write(ref _hookHandle, handle);
            Volatile.Write(ref _isActive, 1);
            return HardwareResult.Ok();
        }
    }

    public void Stop()
    {
        nint handleToRelease;
        lock (_sync)
        {
            Volatile.Write(ref _isActive, 0);
            handleToRelease = Interlocked.Exchange(ref _hookHandle, 0);
            ClearZoneTicks();
        }

        if (handleToRelease != 0)
        {
            try
            {
                _ = _native.UnhookWindowsHookEx(handleToRelease);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"TypingActivityListener unhook error: {ex.Message}");
            }
        }
    }

    public TypingPulseSnapshot GetSnapshot()
    {
        if (!IsActive)
        {
            return default;
        }

        return new TypingPulseSnapshot(
            Volatile.Read(ref _lastZoneTicks[0]),
            Volatile.Read(ref _lastZoneTicks[1]),
            Volatile.Read(ref _lastZoneTicks[2]),
            Volatile.Read(ref _lastZoneTicks[3]));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
    }

    public static int MapVirtualKeyToZone(int vkCode) =>
        vkCode switch
        {
            // Zone 0 (Far left): Esc, Tab, CapsLock, LShift/LCtrl/LWin/LAlt, `, 1-3, Q/W/E, A/S/D, Z/X/C
            0x1B or 0x09 or 0x14 or 0xA0 or 0xA2 or 0x5B or 0xA4 or 0xC0 or
            0x31 or 0x32 or 0x33 or
            0x51 or 0x57 or 0x45 or
            0x41 or 0x53 or 0x44 or
            0x5A or 0x58 or 0x43 or
            0x70 or 0x71 or 0x72 => 0,

            // Zone 1 (Center-left): 4-6, R/T, F/G, V/B, F4-F6
            0x34 or 0x35 or 0x36 or
            0x52 or 0x54 or
            0x46 or 0x47 or
            0x56 or 0x42 or
            0x73 or 0x74 or 0x75 => 1,

            // Zone 2 (Center-right): 7-0, -, Y/U/I/O, H/J/K/L, N/M/,, F7-F9, Space/RAlt
            0x37 or 0x38 or 0x39 or 0x30 or 0xBD or
            0x59 or 0x55 or 0x49 or 0x4F or
            0x48 or 0x4A or 0x4B or 0x4C or
            0x4E or 0x4D or 0xBC or
            0x76 or 0x77 or 0x78 or 0x20 or 0xA5 => 2,

            // Zone 3 (Right, arrows, numpad, navigation): everything else
            _ => 3,
        };

    private nint OnLowLevelKeyboardHook(int nCode, nint wParam, nint lParam)
    {
        if (nCode == HcAction &&
            Volatile.Read(ref _isActive) != 0 &&
            Volatile.Read(ref _disposed) == 0 &&
            lParam != 0 &&
            (wParam == WmKeyDown || wParam == WmSysKeyDown))
        {
            var hookData = Marshal.PtrToStructure<WindowsKeyFilter.KbdLlHookStruct>(lParam);
            if ((hookData.flags & LlkhfUp) == 0)
            {
                int zone = MapVirtualKeyToZone(unchecked((int)hookData.vkCode));
                Volatile.Write(ref _lastZoneTicks[zone], _timeProvider.GetTimestamp());
            }
        }

        // Strict pass-through guarantee: never block any keystroke.
        return _native.CallNextHookEx(nint.Zero, nCode, wParam, lParam);
    }

    private void ClearZoneTicks()
    {
        for (int i = 0; i < _lastZoneTicks.Length; i++)
        {
            Volatile.Write(ref _lastZoneTicks[i], 0);
        }
    }
}
