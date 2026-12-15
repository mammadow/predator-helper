using System.Runtime.InteropServices;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.Tests.Services.Rgb;

public sealed class SessionDisplayWatcherTests
{
    private const uint WmWtsSessionChange = 0x02B1;
    private const uint WmPowerBroadcast = 0x0218;
    private const nint WtsSessionLock = 0x7;
    private const nint WtsSessionUnlock = 0x8;
    private const nint PbtPowerSettingChange = 0x8013;

    private static readonly Guid GuidConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    [Fact]
    public void WindowsSessionDisplayWatcher_ReceivesSessionLockAndUnlockViaRealHwndMessage()
    {
        using var watcher = new WindowsSessionDisplayWatcher();
        var lockEvents = new List<bool>();
        watcher.SessionLockChanged += locked => lockEvents.Add(locked);

        HardwareResult startRes = watcher.Start();
        Assert.True(startRes.IsOk, startRes.Message);
        Assert.NotEqual(0, watcher.WindowHandle);
        Assert.False(watcher.IsSessionLocked);

        nint rLock = Win32Native.SendMessageW(watcher.WindowHandle, WmWtsSessionChange, WtsSessionLock, 1);
        Assert.Equal(0, rLock);
        Assert.True(watcher.IsSessionLocked);
        Assert.Equal([true], lockEvents);

        // Duplicate lock notification does not emit duplicate event.
        _ = Win32Native.SendMessageW(watcher.WindowHandle, WmWtsSessionChange, WtsSessionLock, 1);
        Assert.Equal([true], lockEvents);

        nint rUnlock = Win32Native.SendMessageW(watcher.WindowHandle, WmWtsSessionChange, WtsSessionUnlock, 1);
        Assert.Equal(0, rUnlock);
        Assert.False(watcher.IsSessionLocked);
        Assert.Equal([true, false], lockEvents);

        watcher.Dispose();
        Assert.Equal(0, watcher.WindowHandle);
    }

    [Fact]
    public void WindowsSessionDisplayWatcher_ReceivesDisplayPowerSettingChangeViaRealHwndMessage()
    {
        using var watcher = new WindowsSessionDisplayWatcher();
        var displayEvents = new List<bool>();
        watcher.DisplayPowerChanged += isOff => displayEvents.Add(isOff);

        HardwareResult startRes = watcher.Start();
        Assert.True(startRes.IsOk, startRes.Message);

        // Registering makes Windows report the real screen state, which is "off" if the screen has timed out
        // while the tests run. Start from a known "on" state instead.
        nint onPtr = AllocPowerSettingBuffer(GuidConsoleDisplayState, dataLength: 4, dataValue: 1);
        try
        {
            _ = Win32Native.SendMessageW(watcher.WindowHandle, WmPowerBroadcast, PbtPowerSettingChange, onPtr);
        }
        finally
        {
            Marshal.FreeHGlobal(onPtr);
        }

        Assert.False(watcher.IsDisplayOff);
        displayEvents.Clear();

        // Display Off (0)
        nint offPtr = AllocPowerSettingBuffer(GuidConsoleDisplayState, dataLength: 4, dataValue: 0);
        try
        {
            nint rOff = Win32Native.SendMessageW(watcher.WindowHandle, WmPowerBroadcast, PbtPowerSettingChange, offPtr);
            Assert.Equal((nint)1, rOff);
            Assert.True(watcher.IsDisplayOff);
            Assert.Equal([true], displayEvents);
        }
        finally
        {
            Marshal.FreeHGlobal(offPtr);
        }

        // Unrelated GUID is ignored without changing state.
        nint otherPtr = AllocPowerSettingBuffer(Guid.NewGuid(), dataLength: 4, dataValue: 1);
        try
        {
            nint rOther = Win32Native.SendMessageW(watcher.WindowHandle, WmPowerBroadcast, PbtPowerSettingChange, otherPtr);
            Assert.Equal((nint)1, rOther); // DefWindowProcW returns TRUE (1) for WM_POWERBROADCAST
            Assert.True(watcher.IsDisplayOff);
            Assert.Equal([true], displayEvents);
        }
        finally
        {
            Marshal.FreeHGlobal(otherPtr);
        }

        // Display Dimmed (2) -> active (IsDisplayOff = false)
        nint dimPtr = AllocPowerSettingBuffer(GuidConsoleDisplayState, dataLength: 4, dataValue: 2);
        try
        {
            nint rDim = Win32Native.SendMessageW(watcher.WindowHandle, WmPowerBroadcast, PbtPowerSettingChange, dimPtr);
            Assert.Equal((nint)1, rDim);
            Assert.False(watcher.IsDisplayOff);
            Assert.Equal([true, false], displayEvents);
        }
        finally
        {
            Marshal.FreeHGlobal(dimPtr);
        }

        // Short DataLength or null lParam handled safely without changing state.
        nint shortPtr = AllocPowerSettingBuffer(GuidConsoleDisplayState, dataLength: 2, dataValue: 0);
        try
        {
            _ = Win32Native.SendMessageW(watcher.WindowHandle, WmPowerBroadcast, PbtPowerSettingChange, shortPtr);
            _ = Win32Native.SendMessageW(watcher.WindowHandle, WmPowerBroadcast, PbtPowerSettingChange, 0);
            Assert.False(watcher.IsDisplayOff);
            Assert.Equal([true, false], displayEvents);
        }
        finally
        {
            Marshal.FreeHGlobal(shortPtr);
        }
    }

    private static nint AllocPowerSettingBuffer(Guid settingGuid, uint dataLength, uint dataValue)
    {
        int totalSize = Marshal.SizeOf<PowerBroadcastSettingHeader>() + sizeof(uint);
        nint ptr = Marshal.AllocHGlobal(totalSize);
        var header = new PowerBroadcastSettingHeader
        {
            PowerSetting = settingGuid,
            DataLength = dataLength,
        };
        Marshal.StructureToPtr(header, ptr, fDeleteOld: false);
        Marshal.WriteInt32(ptr, Marshal.SizeOf<PowerBroadcastSettingHeader>(), unchecked((int)dataValue));
        return ptr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerBroadcastSettingHeader
    {
        public Guid PowerSetting;
        public uint DataLength;
    }

    private static partial class Win32Native
    {
        [DllImport("user32.dll")]
        internal static extern nint SendMessageW(nint hWnd, uint msg, nint wParam, nint lParam);
    }
}
