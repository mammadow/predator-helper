using PredatorHelper.Core.Services.Rgb;

namespace PredatorHelper.Core.Hardware.System;

public interface IScreenAmbientSampler : IDisposable
{
    bool IsActive { get; }
    HardwareResult Start();
    void Stop();
    ScreenColumnColors GetLatestColors();
}
