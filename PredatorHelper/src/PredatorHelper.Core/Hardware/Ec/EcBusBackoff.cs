namespace PredatorHelper.Core.Hardware.Ec;

/// <summary>
/// How long a software lighting loop waits after failed SMBus-D writes: nothing after a success, then
/// 50 ms doubling per consecutive error up to 2 s. The error count is the EC client's, shared by every
/// loop on the bus, so the keyboard and the Mode button back off together.
/// </summary>
public static class EcBusBackoff
{
    private const int BaseBackoffMs = 50;
    private const int MaxBackoffMs = 2000;

    public static TimeSpan For(int consecutiveBusErrors)
    {
        if (consecutiveBusErrors <= 0)
        {
            return TimeSpan.Zero;
        }

        int shift = Math.Min(consecutiveBusErrors - 1, 10);
        int delayMs = Math.Min(BaseBackoffMs << shift, MaxBackoffMs);
        return TimeSpan.FromMilliseconds(delayMs);
    }
}
