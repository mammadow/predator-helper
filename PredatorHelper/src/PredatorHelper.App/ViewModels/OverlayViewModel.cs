using System.Globalization;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Services;

namespace PredatorHelper.App.ViewModels;

/// <summary>One SSD on the overlay: its temperature and a short name, for example "54°" and "Micron 3400".</summary>
public sealed record OverlaySsdRow(string TempText, int? TempC, string Name);

/// <summary>
/// The in-game overlay's readings: mode, CPU, GPU, memory, fans, optionally the SSDs, and the frame rate of the game in
/// front. Sensors are read only while the overlay is shown (it holds a telemetry lease then; the SSDs get one of their
/// own while they're turned on), and the NVIDIA GPU is read only when it's already awake, so a hidden overlay costs
/// nothing.
/// </summary>
public sealed class OverlayViewModel : ViewModelBase, IDisposable
{
    private readonly AppRuntimeHost _host;
    private readonly Func<int?> _foregroundProcessId;
    private readonly Func<MemoryUsage?> _readMemory;
    private readonly Action<Action> _marshalToUi;
    private IDisposable? _lease;
    private IDisposable? _storageLease;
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
    private double? _fps;
    private string _frameText = "--";
    private string _batteryText = string.Empty;
    private bool _showBattery;
    private OverlayLayout _layout = OverlayLayout.Full;
    private double _scale = 1.0;
    private bool _showFps = true;
    private bool _showSsd;
    private IReadOnlyList<OverlaySsdRow> _ssdRows = [];
    private string _ssdHottestText = "--";
    private int? _ssdHottestC;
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

    /// <summary>The frame rate as a number, for its colour; null when there's none.</summary>
    public double? Fps { get => _fps; private set => SetProperty(ref _fps, value); }

    /// <summary>Average frame time and the 1% low, for example "7.1 ms · 1% low 118".</summary>
    public string FrameText { get => _frameText; private set => SetProperty(ref _frameText, value); }

    /// <summary>Charge and drain while on battery, for example "64% · 42 W".</summary>
    public string BatteryText { get => _batteryText; private set => SetProperty(ref _batteryText, value); }

    /// <summary>The battery row shows only while the laptop runs on battery.</summary>
    public bool ShowBattery { get => _showBattery; private set => SetProperty(ref _showBattery, value); }

    public OverlayLayout Layout
    {
        get => _layout;
        private set
        {
            if (SetProperty(ref _layout, value))
            {
                OnPropertyChanged(nameof(IsCompact));
            }
        }
    }

    public bool IsCompact => Layout == OverlayLayout.Compact;

    /// <summary>How much bigger or smaller than normal the card is drawn.</summary>
    public double Scale { get => _scale; private set => SetProperty(ref _scale, value); }
    public bool ShowFps { get => _showFps; private set => SetProperty(ref _showFps, value); }

    /// <summary>Whether the SSD rows show; their temperatures are read every 4 s while they do.</summary>
    public bool ShowSsd { get => _showSsd; private set => SetProperty(ref _showSsd, value); }

    /// <summary>One row per NVMe drive for the full card; empty while <see cref="ShowSsd"/> is off.</summary>
    public IReadOnlyList<OverlaySsdRow> SsdRows { get => _ssdRows; private set => SetProperty(ref _ssdRows, value); }

    /// <summary>The hottest drive's temperature, for the compact strip.</summary>
    public string SsdHottestText { get => _ssdHottestText; private set => SetProperty(ref _ssdHottestText, value); }
    public int? SsdHottestC { get => _ssdHottestC; private set => SetProperty(ref _ssdHottestC, value); }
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
        _storageLease?.Dispose();
        _storageLease = null;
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

        ReadFrames();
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
            string gpuPower = snap.Gpu?.PowerWatts is double watts && watts > 0
                ? string.Create(CultureInfo.InvariantCulture, $" · {watts:0} W")
                : string.Empty;
            GpuDetailText = $"{gpuLoad} · {FormatClock(snap.Gpu?.CoreClockMhz)}{gpuPower}";
        }

        ShowBattery = snap.Battery is { OnAcPower: false };
        BatteryText = ShowBattery ? FormatBattery(snap.Battery!.Value) : string.Empty;

        FansText = thermal is { } fans
            ? $"{fans.CpuFanRpm?.ToString(CultureInfo.InvariantCulture) ?? "--"} · {fans.GpuFanRpm?.ToString(CultureInfo.InvariantCulture) ?? "--"} RPM"
            : "--";

        ApplySsds(snap.NvmeDrives);
    }

    /// <summary>
    /// A drive model cut to its first two words, so it fits beside the temperature: "Micron_3400_MTFDKBA1T0TFH" gives
    /// "Micron 3400" and "Samsung SSD 990 PRO 1TB" gives "Samsung 990".
    /// </summary>
    internal static string ShortDriveName(string? model)
    {
        string[] words = (model ?? string.Empty)
            .Replace('_', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(w => !w.Equals("SSD", StringComparison.OrdinalIgnoreCase) && !w.StartsWith('('))
            .Take(2)
            .ToArray();
        return words.Length > 0 ? string.Join(' ', words) : "SSD";
    }

    internal static OverlaySsdRow ToSsdRow(NvmeSmartSummary drive)
    {
        string name = ShortDriveName(drive.Model);
        return new OverlaySsdRow(
            drive.TemperatureC is int t ? $"{t}°" : "--",
            drive.TemperatureC,
            drive.Healthy ? name : $"{name} · warning");
    }

    /// <summary>"64% · 42 W" from the battery's charge and discharge rate.</summary>
    internal static string FormatBattery(BatteryTelemetry battery)
    {
        string percent = battery.Percent is int p ? $"{p}%" : "--%";
        return battery.DischargeRateMw is int mw && mw > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{percent} · {mw / 1000.0:0} W")
            : percent;
    }

    /// <summary>"7.1 ms · 1% low 118", or just the frame time until enough frames for a 1% low have been seen.</summary>
    internal static string FormatFrames(FrameStats stats)
    {
        string time = string.Create(CultureInfo.InvariantCulture, $"{stats.FrameTimeMs:0.0} ms");
        return stats.OnePercentLowFps is double low
            ? string.Create(CultureInfo.InvariantCulture, $"{time} · 1% low {low:0}")
            : time;
    }

    internal static double ScaleFor(OverlaySize size) => size switch
    {
        OverlaySize.Small => 0.85,
        OverlaySize.Large => 1.25,
        _ => 1.0,
    };

    private const double Gib = 1024.0 * 1024 * 1024;

    private void ReadFrames()
    {
        FrameStats? stats = null;
        if (!ShowFps)
        {
            FpsText = string.Empty;
        }
        else if (_fpsUnavailable)
        {
            FpsText = "n/a";
        }
        else if (!_host.FrameRate.IsRunning && !_host.FrameRate.Start().IsOk)
        {
            // Counting needs administrator rights; don't retry every second, only the next time the overlay opens.
            _fpsUnavailable = true;
            FpsText = "n/a";
        }
        else
        {
            stats = _foregroundProcessId() is int pid ? _host.FrameRate.GetFrameStats(pid) : null;
            FpsText = stats is { } s ? string.Create(CultureInfo.InvariantCulture, $"{s.FramesPerSecond:0}") : "--";
        }

        Fps = stats?.FramesPerSecond;
        FrameText = stats is { } frames ? FormatFrames(frames) : "--";
    }

    private void ApplySettings(GlobalHardwareConfig global)
    {
        CardOpacity = Math.Clamp(global.OverlayOpacityPercent, GlobalHardwareConfig.MinOverlayOpacityPercent, 100) / 100.0;
        Corner = global.OverlayCorner;
        ShowFps = global.OverlayShowFps;
        Layout = global.OverlayLayout;
        Scale = ScaleFor(global.OverlaySize);
        if (!ShowFps)
        {
            _host.FrameRate.Stop();
            FpsText = string.Empty;
            Fps = null;
            FrameText = "--";
        }

        bool showSsd = global.OverlayShowSsd;
        if (showSsd != ShowSsd)
        {
            ShowSsd = showSsd;
            ApplySsds(_host.CurrentTelemetry.NvmeDrives);
        }

        // SSD health is read only while something shows it, so hold that lease only while the rows are on.
        if (_lease is not null && showSsd && _storageLease is null)
        {
            _storageLease = _host.RequestTelemetryDetail(TelemetryDetail.StorageHealth);
        }
        else if (!showSsd && _storageLease is not null)
        {
            _storageLease.Dispose();
            _storageLease = null;
        }
    }

    private void ApplySsds(IReadOnlyList<NvmeSmartSummary>? drives)
    {
        IReadOnlyList<OverlaySsdRow> rows = !ShowSsd
            ? []
            : drives is { Count: > 0 }
                ? [.. drives.Select(ToSsdRow)]
                : [new OverlaySsdRow("--", null, string.Empty)];

        // Telemetry arrives every second; only hand the card new rows when something on them changed.
        if (!rows.SequenceEqual(SsdRows))
        {
            SsdRows = rows;
        }

        SsdHottestC = rows.Max(r => r.TempC);
        SsdHottestText = SsdHottestC is int hottest ? $"{hottest}°" : "--";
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
