namespace PredatorHelper.Core.Hardware.System;

public interface IWindowsKeyFilter : IDisposable
{
    bool IsLocked { get; }
    HardwareResult SetLocked(bool locked);
}
