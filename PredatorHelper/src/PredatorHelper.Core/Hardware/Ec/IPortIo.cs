namespace PredatorHelper.Core.Hardware.Ec;

public interface IPortIo : IDisposable
{
    bool IsAvailable { get; }
    HardwareResult Open();
    byte ReadPort(ushort port);
    void WritePort(ushort port, byte value);
    IDisposable AcquireBusLock(TimeSpan timeout);
}
