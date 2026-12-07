using PredatorHelper.Core.Services.Rgb;

namespace PredatorHelper.Core.Hardware.System;

public interface ITypingActivitySource : IDisposable
{
    bool IsActive { get; }
    HardwareResult Start();
    void Stop();
    TypingPulseSnapshot GetSnapshot();
}
