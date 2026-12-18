namespace PredatorHelper.Core.Hardware;

/// <summary>
/// Keeps the app's two kinds of lighting write apart. The Mode LED is written straight to the EC's SMBus-D host
/// (<see cref="Ec.ModeLedController"/>), which the EC firmware also drives; the keyboard goes over WMI, which makes
/// the firmware drive that same host. Nothing arbitrates between the firmware and a direct write, and a direct
/// write that overlapped firmware traffic left the numpad's blue stuck until a full shutdown (PHN16-71,
/// 2026-12-18). So a direct write holds this gate (and waits for a quiet bus inside it, which also covers the
/// firmware finishing the last WMI frame), and a keyboard frame that finds the gate held is skipped.
/// </summary>
public sealed class LightingBusGate
{
    private readonly object _gate = new();

    /// <summary>Runs a direct EC write, waiting for any keyboard write in progress.</summary>
    public T RunDirect<T>(Func<T> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        lock (_gate)
        {
            return write();
        }
    }

    /// <summary>
    /// Runs a keyboard write unless a direct EC write holds the gate (then returns false and doesn't run it).
    /// <paramref name="wait"/> waits for the gate instead: for one-off writes such as a static colour.
    /// </summary>
    public bool TryRunKeyboard<T>(Func<T> write, out T result, bool wait = false)
    {
        ArgumentNullException.ThrowIfNull(write);
        bool taken = false;
        try
        {
            if (wait)
            {
                Monitor.Enter(_gate, ref taken);
            }
            else
            {
                Monitor.TryEnter(_gate, ref taken);
            }

            if (!taken)
            {
                result = default!;
                return false;
            }

            result = write();
            return true;
        }
        finally
        {
            if (taken)
            {
                Monitor.Exit(_gate);
            }
        }
    }
}
