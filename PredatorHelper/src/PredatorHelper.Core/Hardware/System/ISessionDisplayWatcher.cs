namespace PredatorHelper.Core.Hardware.System;

public interface ISessionDisplayWatcher : IDisposable
{
    bool IsSessionLocked { get; }
    bool IsDisplayOff { get; }
    event Action<bool>? SessionLockChanged;
    event Action<bool>? DisplayPowerChanged;
}
