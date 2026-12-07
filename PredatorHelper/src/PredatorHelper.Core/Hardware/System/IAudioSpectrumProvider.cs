using PredatorHelper.Core.Services.Rgb;

namespace PredatorHelper.Core.Hardware.System;

public interface IAudioSpectrumProvider : IDisposable
{
    bool IsActive { get; }
    HardwareResult Start();
    void Stop();
    AudioBands GetLatestBands();
}
