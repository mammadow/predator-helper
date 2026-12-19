using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Services;

namespace PredatorHelper.App.ViewModels;

/// <param name="LifeText">Life left, for example "93% health" (100 minus the drive's percentage used).</param>
public sealed record NvmeDriveItem(string Model, string DeviceId, bool IsHealthy, string HealthText, string TempText, string LifeText);

public sealed class MonitoringViewModel : ViewModelBase, IDisposable, IConfirmingViewModel
{
    public const int MaxHistorySamples = 60;

    private readonly AppRuntimeHost _host;
    private readonly Action<Action> _marshalToUi;
    private readonly List<double> _cpuTempHistory = [];
    private readonly List<double> _gpuTempHistory = [];
    private bool _disposed;
    private readonly IDisposable _telemetryLease;

    private string _cpuTempText = "-- °C";
    private string _cpuClockText = "-- MHz";
    private string _cpuUsageText = "--%";
    private string _gpuNameText = "NVIDIA GeForce RTX";
    private string _gpuTempText = "-- °C";
    private string _gpuClockText = "-- MHz";
    private string _gpuUtilText = "--%";
    private string _gpuWattsText = "N/A";
    private string _fanRpmText = "CPU -- RPM · GPU -- RPM";
    private string _appWorkingSetText = "-- MB";

    private string _batteryPercentText = "--%";
    private string _batteryAcText = "Unknown";
    private string _batteryCapacityText = "-- / -- mWh";
    private string _batteryWearText = "--%";
    private string _batteryCycleCountText = "--";
    private string _batteryRateText = "--";

    private BatteryCalibrationPhase _calibrationPhase = BatteryCalibrationPhase.Idle;
    private string _calibrationStatusText = "Idle";
    private PointCollection _cpuTempSparkline = [];
    private PointCollection _gpuTempSparkline = [];

    public MonitoringViewModel(AppRuntimeHost host, Action<Action>? marshalToUi = null, Action? toggleOverlay = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _marshalToUi = UiMarshal.Resolve(marshalToUi);
        ToggleOverlayCommand = new RelayCommand(() => toggleOverlay?.Invoke(), () => toggleOverlay is not null);

        StartCalibrationCommand = new RelayCommand(() =>
        {
            if (UserPrompt.Ask(Confirm, new ConfirmationRequest(
                    "Start battery calibration?",
                    "The firmware will charge to 100%, drain to near empty, then charge again. This takes several hours "
                    + "and the laptop must stay plugged in. Keep working normally; you can cancel at any time.",
                    "Start calibration")))
            {
                _ = StartCalibration();
            }
        });
        CancelCalibrationCommand = new RelayCommand(() => _ = CancelCalibration());
        PollCalibrationCommand = new RelayCommand(PollCalibration);

        Cleanup = new QuickCleanupViewModel(_host.QuickCleanup, () => Confirm, _marshalToUi);
        LiveUpdate = new LiveUpdateViewModel(_host.FirmwareInfo, _marshalToUi);

        _host.TelemetryUpdated += OnTelemetryUpdated;
        _telemetryLease = _host.RequestTelemetryDetail(TelemetryDetail.LiveSensors | TelemetryDetail.StorageHealth);

        ApplySnapshot(_host.CurrentTelemetry);
        SyncCalibrationStatus(_host.BatteryCalibration.CurrentStatus);
        _ = Cleanup.MeasureAsync();
        _ = LiveUpdate.LoadAsync();
    }

    public Func<ConfirmationRequest, bool>? Confirm { get; set; }

    public ObservableCollection<NvmeDriveItem> NvmeDrives { get; } = [];

    /// <summary>The Quick cleanup card.</summary>
    public QuickCleanupViewModel Cleanup { get; }

    /// <summary>The BIOS version and where to get updates (PredatorSense's Live Update, read-only).</summary>
    public LiveUpdateViewModel LiveUpdate { get; }

    /// <summary>Shows or hides the in-game overlay, the same as Ctrl + Predator key.</summary>
    public RelayCommand ToggleOverlayCommand { get; }
    public RelayCommand StartCalibrationCommand { get; }
    public RelayCommand CancelCalibrationCommand { get; }
    public RelayCommand PollCalibrationCommand { get; }

    /// <summary>CPU package power needs a kernel driver to read, which PredatorHelper doesn't install.</summary>
    public string CpuWattsText => "Not available";
    public string CpuTempText { get => _cpuTempText; private set => SetProperty(ref _cpuTempText, value); }
    public string CpuClockText { get => _cpuClockText; private set => SetProperty(ref _cpuClockText, value); }
    public string CpuUsageText { get => _cpuUsageText; private set => SetProperty(ref _cpuUsageText, value); }

    public string GpuNameText { get => _gpuNameText; private set => SetProperty(ref _gpuNameText, value); }
    public string GpuTempText { get => _gpuTempText; private set => SetProperty(ref _gpuTempText, value); }
    public string GpuClockText { get => _gpuClockText; private set => SetProperty(ref _gpuClockText, value); }
    public string GpuUtilText { get => _gpuUtilText; private set => SetProperty(ref _gpuUtilText, value); }
    public string GpuWattsText { get => _gpuWattsText; private set => SetProperty(ref _gpuWattsText, value); }
    public string FanRpmText { get => _fanRpmText; private set => SetProperty(ref _fanRpmText, value); }
    public string AppWorkingSetText { get => _appWorkingSetText; private set => SetProperty(ref _appWorkingSetText, value); }

    public string BatteryPercentText { get => _batteryPercentText; private set => SetProperty(ref _batteryPercentText, value); }
    public string BatteryAcText { get => _batteryAcText; private set => SetProperty(ref _batteryAcText, value); }
    public string BatteryCapacityText { get => _batteryCapacityText; private set => SetProperty(ref _batteryCapacityText, value); }
    public string BatteryWearText { get => _batteryWearText; private set => SetProperty(ref _batteryWearText, value); }
    public string BatteryCycleCountText { get => _batteryCycleCountText; private set => SetProperty(ref _batteryCycleCountText, value); }
    public string BatteryRateText { get => _batteryRateText; private set => SetProperty(ref _batteryRateText, value); }

    public BatteryCalibrationPhase CalibrationPhase
    {
        get => _calibrationPhase;
        private set
        {
            if (SetProperty(ref _calibrationPhase, value))
            {
                OnPropertyChanged(nameof(CanStartCalibration));
                OnPropertyChanged(nameof(CanCancelCalibration));
            }
        }
    }

    public bool CanStartCalibration => _calibrationPhase != BatteryCalibrationPhase.ActiveInFirmware;
    public bool CanCancelCalibration => _calibrationPhase == BatteryCalibrationPhase.ActiveInFirmware;

    public string CalibrationStatusText
    {
        get => _calibrationStatusText;
        private set => SetProperty(ref _calibrationStatusText, value);
    }

    public PointCollection CpuTempSparkline
    {
        get => _cpuTempSparkline;
        private set => SetProperty(ref _cpuTempSparkline, value);
    }

    public PointCollection GpuTempSparkline
    {
        get => _gpuTempSparkline;
        private set => SetProperty(ref _gpuTempSparkline, value);
    }

    public static IReadOnlyList<(double X, double Y)> ComputeSparklineCoordinates(
        IReadOnlyList<double> samples,
        double width,
        double height,
        double minVal,
        double maxVal)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count == 0 || width <= 0 || height <= 0)
        {
            return [];
        }

        double span = Math.Max(1e-6, maxVal - minVal);
        var coords = new List<(double X, double Y)>(samples.Count);

        for (int i = 0; i < samples.Count; i++)
        {
            double normX = samples.Count == 1 ? 1.0 : i / (double)(samples.Count - 1);
            double normY = Math.Clamp((samples[i] - minVal) / span, 0.0, 1.0);
            coords.Add((normX * width, (1.0 - normY) * height));
        }

        return coords;
    }

    public static PointCollection BuildSparklinePoints(
        IReadOnlyList<double> samples,
        double width,
        double height,
        double minVal = 30,
        double maxVal = 100)
    {
        IReadOnlyList<(double X, double Y)> coords = ComputeSparklineCoordinates(samples, width, height, minVal, maxVal);
        var collection = new PointCollection(coords.Count);
        foreach ((double x, double y) in coords)
        {
            collection.Add(new Point(x, y));
        }

        collection.Freeze();
        return collection;
    }

    public HardwareResult StartCalibration()
    {
        HardwareResult res = _host.StartBatteryCalibration();
        SyncCalibrationStatus(_host.BatteryCalibration.CurrentStatus, res.IsOk ? null : res.Message);
        return res;
    }

    public HardwareResult CancelCalibration()
    {
        HardwareResult res = _host.CancelBatteryCalibration();
        SyncCalibrationStatus(_host.BatteryCalibration.CurrentStatus, res.IsOk ? null : res.Message);
        return res;
    }

    public void PollCalibration()
    {
        HardwareResult<BatteryCalibrationStatus> poll = _host.PollBatteryCalibration();
        SyncCalibrationStatus(poll.IsOk && poll.Value is not null ? poll.Value : _host.BatteryCalibration.CurrentStatus, poll.IsOk ? null : poll.Message);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.TelemetryUpdated -= OnTelemetryUpdated;
        _telemetryLease.Dispose();
        Cleanup.Dispose();
    }

    private void OnTelemetryUpdated(LiveHardwareSnapshot snap) => _marshalToUi(() =>
    {
        if (!_disposed)
        {
            ApplySnapshot(snap);
            SyncCalibrationStatus(_host.BatteryCalibration.CurrentStatus);
        }
    });

    private void ApplySnapshot(LiveHardwareSnapshot snap)
    {
        if (snap.Thermal is { } thermal)
        {
            CpuTempText = thermal.CpuTempC is int ct ? $"{ct} °C" : "-- °C";
            FanRpmText = $"CPU {thermal.CpuFanRpm?.ToString() ?? "--"} RPM · GPU {thermal.GpuFanRpm?.ToString() ?? "--"} RPM";

            if (thermal.CpuTempC is int ctVal)
            {
                PushSample(_cpuTempHistory, ctVal);
                CpuTempSparkline = BuildSparklinePoints(_cpuTempHistory, 360, 70, 30, 100);
            }
        }

        if (snap.Cpu is { } cpu)
        {
            CpuClockText = cpu.EffectiveClockMhz is int mhz ? $"{mhz} MHz" : "-- MHz";
            CpuUsageText = cpu.UsagePercent is double pct ? $"{pct.ToString("0.0", CultureInfo.InvariantCulture)}%" : "--%";
        }

        if (snap.Gpu is { } gpu)
        {
            GpuNameText = string.IsNullOrWhiteSpace(gpu.Name) ? "NVIDIA GeForce RTX" : gpu.Name;
            GpuTempText = gpu.TemperatureC is int gt ? $"{gt} °C" : "-- °C";
            GpuClockText = gpu.CoreClockMhz is int gc ? $"{gc} MHz" : "-- MHz";
            GpuUtilText = gpu.UtilizationPercent is int gu ? $"{gu}%" : "--%";
            GpuWattsText = gpu.PowerWatts is double pw ? $"{pw.ToString("0.0", CultureInfo.InvariantCulture)} W" : "N/A";

            if (gpu.TemperatureC is int gtVal)
            {
                PushSample(_gpuTempHistory, gtVal);
                GpuTempSparkline = BuildSparklinePoints(_gpuTempHistory, 360, 70, 30, 100);
            }
        }
        else
        {
            if (snap.GpuAsleep)
            {
                // Reading the GPU would wake it, so it is left alone while it sleeps (as PredatorSense does).
                GpuClockText = "Asleep";
                GpuUtilText = "0%";
                GpuWattsText = "N/A";
            }

            if (snap.Thermal is { GpuTempC: int fallbackGt })
            {
                GpuTempText = $"{fallbackGt} °C";
                PushSample(_gpuTempHistory, fallbackGt);
                GpuTempSparkline = BuildSparklinePoints(_gpuTempHistory, 360, 70, 30, 100);
            }
        }

        AppWorkingSetText = $"{snap.WorkingSetMb.ToString("0.0", CultureInfo.InvariantCulture)} MB";

        if (snap.Battery is { } bat)
        {
            BatteryPercentText = bat.Percent is int bp ? $"{bp}%" : "--%";
            BatteryAcText = bat.OnAcPower switch
            {
                true => "Plugged in",
                false => "On battery",
                null => "Unknown",
            };
            BatteryCapacityText = bat.FullChargeCapacityMwh is int full && bat.DesignCapacityMwh is int design
                ? $"{full.ToString("N0", CultureInfo.InvariantCulture)} / {design.ToString("N0", CultureInfo.InvariantCulture)} mWh"
                : "-- / -- mWh";
            BatteryWearText = bat.WearPercent is double w ? $"{w.ToString("0.0", CultureInfo.InvariantCulture)}%" : "--%";
            BatteryCycleCountText = bat.CycleCount is int cy ? cy.ToString() : "--";
            // Watts with a sign read faster than raw milliwatts and fit the narrow metric column.
            BatteryRateText = bat.ChargeRateMw is int cr && cr > 0
                ? $"+{(cr / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)} W"
                : bat.DischargeRateMw is int dr && dr > 0
                    ? $"−{(dr / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)} W"
                    : "Idle";
        }

        NvmeDrives.Clear();
        foreach (NvmeSmartSummary d in snap.NvmeDrives)
        {
            NvmeDrives.Add(new NvmeDriveItem(
                d.Model,
                d.DeviceId,
                d.Healthy,
                d.Healthy ? "Healthy" : "Warning",
                d.TemperatureC is int t ? $"{t} °C" : "-- °C",
                d.HealthPercent is int health ? $"{health}% health" : "--% health"));
        }
    }

    private void SyncCalibrationStatus(BatteryCalibrationStatus status, string? overrideError = null)
    {
        CalibrationPhase = status.Phase;
        CalibrationStatusText = overrideError ?? status.Message ?? $"Phase: {status.Phase}";
    }

    private static void PushSample(List<double> history, double value)
    {
        history.Add(value);
        if (history.Count > MaxHistorySamples)
        {
            history.RemoveAt(0);
        }
    }
}
