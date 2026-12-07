namespace PredatorHelper.Core.Hardware.System;

public interface IPowerPlanWatcher : IDisposable
{
    bool IsOnAcPower { get; }
    event Action<bool>? PowerSourceChanged;
    event Action? SystemSuspending;
    event Action? SystemResumed;
}
