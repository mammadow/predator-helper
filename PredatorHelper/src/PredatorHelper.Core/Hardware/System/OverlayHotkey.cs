using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PredatorHelper.Core.Hardware.System;

/// <summary>
/// Ctrl + Predator key opens the in-game overlay, as in PredatorSense. Acer's AcerHardwareService decides the same
/// way: it reads the six modifier keys when the Predator key arrives and treats the press as the overlay key only
/// when Ctrl is the one held down.
/// </summary>
public static class OverlayHotkey
{
    private const int VkLeftShift = 0xA0;
    private const int VkRightShift = 0xA1;
    private const int VkLeftControl = 0xA2;
    private const int VkRightControl = 0xA3;
    private const int VkLeftAlt = 0xA4;
    private const int VkRightAlt = 0xA5;

    /// <param name="isKeyDown">Whether the key with this virtual-key code is held down right now.</param>
    public static bool IsOverlayChord(Func<int, bool> isKeyDown)
    {
        ArgumentNullException.ThrowIfNull(isKeyDown);
        bool ctrl = isKeyDown(VkLeftControl) || isKeyDown(VkRightControl);
        bool other = isKeyDown(VkLeftShift) || isKeyDown(VkRightShift) || isKeyDown(VkLeftAlt) || isKeyDown(VkRightAlt);
        return ctrl && !other;
    }

    /// <summary>The physical key state, as GetAsyncKeyState reports it.</summary>
    public static bool IsKeyDownNow(int virtualKey) => (NativeMethods.GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    private static class NativeMethods
    {
        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);
    }
}

/// <summary>Acer's own overlay (PredatorSense's SenseOverlay), which opens on the same key while Acer's service runs.</summary>
public static class AcerOverlay
{
    /// <summary>
    /// True when Ctrl + Predator key already opens PredatorSense's overlay: AcerHardwareService is running and
    /// PredatorSense's launcher, which it starts with <c>/widget</c>, is installed.
    /// </summary>
    public static bool OpensOnHotkey()
    {
        string launcher = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "PredatorSense", "Prerequisites", "PredatorSenseLauncher.exe");
        return File.Exists(launcher) && IsProcessRunning("AcerHardwareService");
    }

    private static bool IsProcessRunning(string name)
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(name);
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        foreach (Process process in processes)
        {
            process.Dispose();
        }

        return processes.Length > 0;
    }
}

public readonly record struct MemoryUsage(ulong TotalBytes, ulong AvailableBytes)
{
    public ulong UsedBytes => TotalBytes > AvailableBytes ? TotalBytes - AvailableBytes : 0;
}

public static class SystemMemory
{
    public static MemoryUsage? Read()
    {
        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return NativeMethods.GlobalMemoryStatusEx(ref status)
            ? new MemoryUsage(status.ullTotalPhys, status.ullAvailPhys)
            : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);
    }
}

/// <summary>The window the user is looking at, which is the game while one is in front.</summary>
public static class ForegroundWindow
{
    public static nint Handle() => NativeMethods.GetForegroundWindow();

    /// <summary>The id of the process that owns the foreground window, or null when there's none.</summary>
    public static int? ProcessId()
    {
        nint hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == 0)
        {
            return null;
        }

        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == 0 ? null : (int)pid;
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll")]
        public static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
    }
}
