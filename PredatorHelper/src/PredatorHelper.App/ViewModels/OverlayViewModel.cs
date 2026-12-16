using System.Globalization;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Services;

namespace PredatorHelper.App.ViewModels;

/// <summary>
/// The in-game overlay's readings: mode, CPU, GPU, memory, fans and the frame rate of the game in front. Sensors are
/// read only while the overlay is shown (it holds a telemetry lease then), and the NVIDIA GPU is read only when it's
/// already awake, so a hidden overlay costs nothing.
/// </summary>
public sealed class OverlayViewModel : ViewModelBase, IDisposable
{
    private readonly AppRuntimeHost _host;
    private readonly Func<int?> _foregroundProcessId;
    private readonly Func<MemoryUsage?> _readMemory;
    private readonly Action<Action> _marshalToUi;
    private IDisposable? _lease;
    private bool _disposed;
    private bool _fpsUnavailable;

    private ThermalMode _mode = ThermalMode.Balanced;
    private string _modeText = "Balanced";
    private string _scenarioText = string.Empty;
    private int? _cpuTempC;
    private int? _gpuTempC;
    private string _cpuTempText = "--";
    private string _cpuDetailText = string.Empty;
    private string _gpuTempText = "--";
    private string _gpuDetailText = string.Empty;
    private string _memoryText = "--";
    private string _fansText = "--";
    private string _fpsText = "--";
    private bool _showFps = true;
    private double _cardOpacity = GlobalHardwareConfig.DefaultOverlayOpacityPercent / 100.0;
    private OverlayCorner _corner = OverlayCorner.TopLeft;

    public OverlayViewModel(
        AppRuntimeHost host,
        Func<int?> foregroundProcessId,
        Func<MemoryUsage?>? readMemory = null,
        Action<Action>? marshalToUi = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _foregroundProcessId = foregroundProcessId ?? throw new ArgumentNullException(nameof(foregroundProcessId));
        _readMemory = readMemory ?? SystemMemory.Read;
        _marshalToUi = UiMarshal.Resolve(marshalToUi);
        ApplySettings(_host.CurrentConfig.Global);
    }

    public bool IsActive => _lease is not null;

    public ThermalMode Mode { get => _mode; private set => SetProperty(ref _mode, value); }
    public string ModeText { get => _modeText; private set => SetProperty(ref _modeText, value); }
    public string ScenarioText { get => _scenarioText; private set => SetProperty(ref _scenarioText, value); }
    public int? CpuTempC { get => _cpuTempC; private set => SetProperty(ref _cpuTempC, value); }
    public int? GpuTempC { get => _gpuTempC; private set => SetProperty(ref _gpuTempC, value); }
    public string CpuTempText { get => _cpuTempText; private set => SetProperty(ref _cpuTempText, value); }
    public string CpuDetailText { get => _cpuDetailText; private set => SetProperty(ref _cpuDetailText, value); }
    public string GpuTempText { get => _gpuTempText; private set => SetProperty(ref _gpuTempText, value); }
    public string GpuDetailText { get => _gpuDetailText; private set => SetProperty(ref _gpuDetailText, value); }
    public string MemoryText { get => _memoryText; private set => SetProperty(ref _memoryText, value); }
    public string FansText { get => _fansText; private set => SetProperty(ref _fansText, value); }
    public string FpsText { get => _fpsText; private set => SetProperty(ref _fpsText, value); }
    public bool ShowFps { get => _showFps; private set => SetProperty(ref _showFps, value); }
    public double CardOpacity { get => _cardOpacity; private set => SetProperty(ref _cardOpacity, value); }
    public OverlayCorner Corner { get => _corner; private set => SetProperty(ref _corner, value); }

    /// <summary>Starts the readings the overlay shows. Call when it becomes visible.</summary>
    public void Activate()
    {
        if (_disposed || _lease is not null)
        {
            return;
        }

        _fpsUnavailable = false;
        _lease = _host.RequestTelemetryDetail(TelemetryDetail.LiveSensors);
        _host.TelemetryUpdated += OnTelemetryUpdated;
        _host.ConfigChanged += OnConfigChanged;
        ApplySettings(_host.CurrentConfig.Global);
        ApplySnapshot(_host.CurrentTelemetry);
        Refresh();
    }

    /// <summary>Stops every reading, including frame counting. Call when the overlay is hidden.</summary>
    public void Deactivate()
    {
        if (_lease is null)
        {
            return;
        }

        _host.TelemetryUpdated -= OnTelemetryUpdated;
        _host.ConfigChanged -= OnConfigChanged;
        _lease.Dispose();
        _lease = null;
        _host.FrameRate.Stop();
    }

    /// <summary>Updates what doesn't arrive with telemetry: mode, memory and frame rate. The window calls it every second.</summary>
    public void Refresh()
    {
        if (_disposed)
        {
            return;
        }

        ActiveRuntimeState state = _host.ScenarioEngine.State;
        Mode = state.ActiveMode;
        ModeText = ModeVisuals.GetDisplayName(state.ActiveMode);
        string? scenario = _host.CurrentConfig.Scenarios
            .FirstOrDefault(s => string.Equals(s.Id, state.ActiveScenarioId, StringComparison.OrdinalIgnoreCase))?.Name;
        ScenarioText = string.IsNullOrWhiteSpace(scenario) ? string.Empty : $"· {scenario}";

        MemoryText = _readMemory() is { TotalBytes: > 0 } memory
            ? string.Create(CultureInfo.InvariantCulture, $"{memory.UsedBytes / Gib:0.0} / {memory.TotalBytes / Gib:0} GB")
            : "--";

        FpsText = ShowFps ? ReadFps() : string.Empty;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Deactivate();
        _disposed = true;
    }

    internal static string FormatClock(int? mhz) =>
        mhz is int value && value > 0
            ? value >= 1000
                ? string.Create(CultureInfo.InvariantCulture, $"{value / 1000.0:0.0} GHz")
                : $"{value} MHz"
            : "--";

    internal void ApplySnapshot(LiveHardwareSnapshot snap)
    {
        ThermalSnapshot? thermal = snap.Thermal;
        CpuTempC = thermal?.CpuTempC;
        CpuTempText = CpuTempC is int cpuTemp ? $"{cpuTemp}°" : "--";
        string cpuLoad = snap.Cpu?.UsagePercent is double load ? string.Create(CultureInfo.InvariantCulture, $"{load:0}%") : "--%";
        CpuDetailText = $"{cpuLoad} · {FormatClock(snap.Cpu?.EffectiveClockMhz)}";

        if (snap.GpuAsleep)
        {
            GpuTempC = null;
            GpuTempText = "--";
            GpuDetailText = "asleep";
        }
        else
        {
            GpuTempC = snap.Gpu?.TemperatureC ?? thermal?.GpuTempC;
            GpuTempText = GpuTempC is int t ? $"{t}°" : "--";
            string gpuLoad = snap.Gpu?.UtilizationPercent is int util ? $"{util}%" : "--%";
            GpuDetailText = $"{gpuLoad} · {FormatClock(snap.Gpu?.CoreClockMhz)}";
        }

        FansText = thermal is { } fans
            ? $"{fans.CpuFanRpm?.ToString(CultureInfo.InvariantCulture) ?? "--"} · {fans.GpuFanRpm?.ToString(CultureInfo.InvariantCulture) ?? "--"} RPM"
            : "--";
    }

    private const double Gib = 1024.0 * 1024 * 1024;

    private string ReadFps()
    {
        if (_fpsUnavailable)
        {
            return "n/a";
        }

        if (!_host.FrameRate.IsRunning && !_host.FrameRate.Start().IsOk)
        {
            // Counting needs administrator rights; don't retry every second, only the next time the overlay opens.
            _fpsUnavailable = true;
            return "n/a";
        }

        return _foregroundProcessId() is int pid && _host.FrameRate.GetFramesPerSecond(pid) is double fps
            ? string.Create(CultureInfo.InvariantCulture, $"{fps:0}")
            : "--";
    }

    private void ApplySettings(GlobalHardwareConfig global)
    {
        CardOpacity = Math.Clamp(global.OverlayOpacityPercent, GlobalHardwareConfig.MinOverlayOpacityPercent, 100) / 100.0;
        Corner = global.OverlayCorner;
        ShowFps = global.OverlayShowFps;
        if (!ShowFps)
        {
            _host.FrameRate.Stop();
            FpsText = string.Empty;
        }
    }

    private void OnTelemetryUpdated(LiveHardwareSnapshot snap) => _marshalToUi(() =>
    {
        if (!_disposed && _lease is not null)
        {
            ApplySnapshot(snap);
        }
    });

    private void OnConfigChanged(AppConfig config) => _marshalToUi(() =>
    {
        if (!_disposed && _lease is not null)
        {
            ApplySettings(config.Global);
        }
    });
}
