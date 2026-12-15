using System.Diagnostics;

namespace PredatorHelper.Core.Hardware.Wmi;

/// <summary>Reports presses of the laptop's Mode key.</summary>
public interface IModeKeySource : IDisposable
{
    event Action? ModeKeyPressed;

    HardwareResult Start();
}

/// <summary>
/// Watches Acer's <c>APGeEvent</c> WMI event for the Mode key. The firmware only reports the press
/// (EventDetail <c>07 05 01 …</c> on the PHN16-71) and leaves the mode alone; Acer's services pick and set
/// the next mode. With them stopped the key does nothing unless someone handles this event.
/// </summary>
public sealed class AcerModeKeyWatcher : IModeKeySource
{
    /// <summary>EventDetail byte 0: a gaming key (acer-wmi on Linux calls it WMID_GAMING_TURBO_KEY_EVENT).</summary>
    public const byte GamingKeyEvent = 0x07;

    /// <summary>EventDetail byte 1: which gaming key. 0x05 is the Mode key.</summary>
    public const byte ModeKeyNumber = 0x05;

    private readonly AcerHotkeyWatcher _watcher;

    public AcerModeKeyWatcher(IWmiTransport transport)
    {
        _watcher = new AcerHotkeyWatcher(transport);
        _watcher.HotkeyReceived += OnHotkeyReceived;
    }

    public event Action? ModeKeyPressed;

    public HardwareResult Start() => _watcher.Start();

    public void Dispose()
    {
        _watcher.HotkeyReceived -= OnHotkeyReceived;
        _watcher.Dispose();
    }

    public static bool IsModeKeyPress(AcerHotkeyEvent evt) =>
        string.Equals(evt.SourceClass, AcerHotkeyWatcher.ApGeEventClass, StringComparison.Ordinal) &&
        evt.EventDetail is { Length: >= 2 } detail &&
        detail[0] == GamingKeyEvent &&
        detail[1] == ModeKeyNumber;

    private void OnHotkeyReceived(AcerHotkeyEvent evt)
    {
        if (IsModeKeyPress(evt))
        {
            ModeKeyPressed?.Invoke();
        }
    }
}

/// <summary>Tells whether Acer's own software would act on a Mode key press.</summary>
public static class AcerModeKeyHandler
{
    /// <summary>
    /// AcerHardwareService receives the key's WMI event and passes it to AcerAgentService, which picks the next mode
    /// (from PredatorSense's Mode Cycle Switching / Turbo On/Off setting) and has AcerHardwareService set it.
    /// The key only works through Acer's software when both are running.
    /// </summary>
    public static readonly IReadOnlyList<string> ProcessNames = ["AcerHardwareService", "AcerAgentService"];

    public static bool IsRunning()
    {
        foreach (string name in ProcessNames)
        {
            if (!IsProcessRunning(name))
            {
                return false;
            }
        }

        return true;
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
