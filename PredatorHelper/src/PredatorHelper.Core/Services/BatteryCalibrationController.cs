using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;

namespace PredatorHelper.Core.Services;

public enum BatteryCalibrationPhase
{
    Idle,
    ActiveInFirmware,
    Completed,
    Cancelled,
    Failed,
}

public sealed record BatteryCalibrationStatus(
    BatteryCalibrationPhase Phase,
    bool PreviousChargeLimit80,
    int? BatteryPercent,
    bool? OnAcPower,
    string? Message);

public sealed class BatteryCalibrationController : IDisposable
{
    private static readonly BatterySmartMonitor DefaultBatteryMonitor = new();

    private readonly IAcerBatteryWmi _batteryWmi;
    private readonly Func<HardwareResult<BatteryTelemetry>> _readBatteryTelemetry;
    private readonly object _sync = new();

    private BatteryCalibrationStatus _currentStatus = new(
        BatteryCalibrationPhase.Idle,
        PreviousChargeLimit80: false,
        BatteryPercent: null,
        OnAcPower: null,
        Message: null);

    private bool _observedFirmwareActive;
    private int _disposed;

    public BatteryCalibrationController(
        IAcerBatteryWmi batteryWmi,
        Func<HardwareResult<BatteryTelemetry>>? readBatteryTelemetry = null)
    {
        ArgumentNullException.ThrowIfNull(batteryWmi);
        _batteryWmi = batteryWmi;
        _readBatteryTelemetry = readBatteryTelemetry ?? DefaultBatteryMonitor.ReadBatteryTelemetry;
    }

    public BatteryCalibrationStatus CurrentStatus => Volatile.Read(ref _currentStatus);

    public HardwareResult StartCalibration()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_currentStatus.Phase == BatteryCalibrationPhase.ActiveInFirmware)
            {
                return HardwareResult.Ok();
            }

            HardwareResult<BatteryHealthState> healthRes = _batteryWmi.GetBatteryHealthStatus();
            if (!healthRes.IsOk)
            {
                _observedFirmwareActive = false;
                PublishStatus(new BatteryCalibrationStatus(
                    BatteryCalibrationPhase.Failed,
                    PreviousChargeLimit80: false,
                    BatteryPercent: null,
                    OnAcPower: null,
                    Message: healthRes.Message));
                return HardwareResult.Fail(healthRes.Status, healthRes.Message, healthRes.FirmwareCode);
            }

            BatteryHealthState health = healthRes.Value;
            bool previousLimit80 = health.ChargeLimitEnabled;

            if (!health.CalibrationSupported)
            {
                const string unsupportedMessage = "Battery calibration is not supported by system firmware.";
                _observedFirmwareActive = false;
                PublishStatus(new BatteryCalibrationStatus(
                    BatteryCalibrationPhase.Failed,
                    PreviousChargeLimit80: previousLimit80,
                    BatteryPercent: null,
                    OnAcPower: null,
                    Message: unsupportedMessage));
                return HardwareResult.Fail(HardwareStatus.Unavailable, unsupportedMessage);
            }

            (int? batteryPercent, bool? onAcPower) = ReadTelemetrySnapshot();

            if (onAcPower == false)
            {
                const string acRequiredMessage = "AC power must be connected to start battery calibration.";
                _observedFirmwareActive = false;
                PublishStatus(new BatteryCalibrationStatus(
                    BatteryCalibrationPhase.Failed,
                    PreviousChargeLimit80: previousLimit80,
                    BatteryPercent: batteryPercent,
                    OnAcPower: false,
                    Message: acRequiredMessage));
                return HardwareResult.Fail(HardwareStatus.RejectedByFirmware, acRequiredMessage);
            }

            HardwareResult startRes = _batteryWmi.SetCalibrationMode(true);
            if (!startRes.IsOk)
            {
                _observedFirmwareActive = false;
                PublishStatus(new BatteryCalibrationStatus(
                    BatteryCalibrationPhase.Failed,
                    PreviousChargeLimit80: previousLimit80,
                    BatteryPercent: batteryPercent,
                    OnAcPower: onAcPower,
                    Message: startRes.Message ?? "Failed to enable firmware battery calibration."));
                return startRes;
            }

            _observedFirmwareActive = health.CalibrationActive;
            PublishStatus(new BatteryCalibrationStatus(
                BatteryCalibrationPhase.ActiveInFirmware,
                PreviousChargeLimit80: previousLimit80,
                BatteryPercent: batteryPercent,
                OnAcPower: onAcPower,
                Message: "Battery calibration is active in firmware."));
            return HardwareResult.Ok();
        }
    }

    public HardwareResult<BatteryCalibrationStatus> PollStatus()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_currentStatus.Phase is BatteryCalibrationPhase.Completed
                or BatteryCalibrationPhase.Cancelled
                or BatteryCalibrationPhase.Failed)
            {
                return HardwareResult<BatteryCalibrationStatus>.Ok(_currentStatus);
            }

            (int? batteryPercent, bool? onAcPower) = ReadTelemetrySnapshot();
            HardwareResult<BatteryHealthState> healthRes = _batteryWmi.GetBatteryHealthStatus();

            if (_currentStatus.Phase == BatteryCalibrationPhase.Idle)
            {
                return PollFromIdle(healthRes, batteryPercent, onAcPower);
            }

            return PollFromActive(healthRes, batteryPercent, onAcPower);
        }
    }

    public HardwareResult CancelCalibration()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_currentStatus.Phase != BatteryCalibrationPhase.ActiveInFirmware)
            {
                return HardwareResult.Ok();
            }

            bool previousLimit80 = _currentStatus.PreviousChargeLimit80;
            HardwareResult disableRes = _batteryWmi.SetCalibrationMode(false);
            HardwareResult? restoreRes = previousLimit80
                ? _batteryWmi.SetChargeLimit(true)
                : null;

            if (!disableRes.IsOk)
            {
                BatteryCalibrationPhase nextPhase =
                    disableRes.Status is HardwareStatus.Unavailable or HardwareStatus.AccessDenied
                        ? BatteryCalibrationPhase.Failed
                        : BatteryCalibrationPhase.ActiveInFirmware;

                if (nextPhase == BatteryCalibrationPhase.Failed)
                {
                    _observedFirmwareActive = false;
                }

                PublishStatus(_currentStatus with
                {
                    Phase = nextPhase,
                    Message = disableRes.Message ?? "Failed to disable firmware battery calibration.",
                });
                return disableRes;
            }

            _observedFirmwareActive = false;

            if (restoreRes is { IsOk: false } restoreFailure)
            {
                string message = $"Battery calibration cancelled, but restoring the 80% charge limit failed: {restoreFailure.Message}";
                PublishStatus(_currentStatus with
                {
                    Phase = BatteryCalibrationPhase.Cancelled,
                    Message = message,
                });
                return HardwareResult.Fail(restoreFailure.Status, message, restoreFailure.FirmwareCode);
            }

            PublishStatus(_currentStatus with
            {
                Phase = BatteryCalibrationPhase.Cancelled,
                Message = previousLimit80
                    ? "Battery calibration cancelled and 80% charge limit restored."
                    : "Battery calibration cancelled.",
            });
            return HardwareResult.Ok();
        }
    }

    public void Dispose()
    {
        _ = Interlocked.Exchange(ref _disposed, 1);
    }

    private HardwareResult<BatteryCalibrationStatus> PollFromIdle(
        HardwareResult<BatteryHealthState> healthRes,
        int? batteryPercent,
        bool? onAcPower)
    {
        if (!healthRes.IsOk)
        {
            return HardwareResult<BatteryCalibrationStatus>.Fail(
                healthRes.Status,
                healthRes.Message,
                healthRes.FirmwareCode);
        }

        BatteryHealthState health = healthRes.Value;
        if (!health.CalibrationSupported)
        {
            return HardwareResult<BatteryCalibrationStatus>.Fail(
                HardwareStatus.Unavailable,
                "Battery calibration is not supported by system firmware.");
        }

        if (health.CalibrationActive)
        {
            _observedFirmwareActive = true;
            PublishStatus(new BatteryCalibrationStatus(
                BatteryCalibrationPhase.ActiveInFirmware,
                PreviousChargeLimit80: health.ChargeLimitEnabled,
                BatteryPercent: batteryPercent,
                OnAcPower: onAcPower,
                Message: "Battery calibration is active in firmware."));
            return HardwareResult<BatteryCalibrationStatus>.Ok(_currentStatus);
        }

        PublishStatus(new BatteryCalibrationStatus(
            BatteryCalibrationPhase.Idle,
            PreviousChargeLimit80: health.ChargeLimitEnabled,
            BatteryPercent: batteryPercent,
            OnAcPower: onAcPower,
            Message: null));
        return HardwareResult<BatteryCalibrationStatus>.Ok(_currentStatus);
    }

    private HardwareResult<BatteryCalibrationStatus> PollFromActive(
        HardwareResult<BatteryHealthState> healthRes,
        int? batteryPercent,
        bool? onAcPower)
    {
        bool previousLimit80 = _currentStatus.PreviousChargeLimit80;

        if (onAcPower == false)
        {
            HardwareResult? abortError = null;
            if (!healthRes.IsOk || healthRes.Value.CalibrationActive)
            {
                HardwareResult disableRes = _batteryWmi.SetCalibrationMode(false);
                if (!disableRes.IsOk)
                {
                    abortError = disableRes;
                }
            }

            if (previousLimit80 && (!healthRes.IsOk || !healthRes.Value.ChargeLimitEnabled))
            {
                HardwareResult restoreRes = _batteryWmi.SetChargeLimit(true);
                if (!restoreRes.IsOk && abortError is null)
                {
                    abortError = restoreRes;
                }
            }

            _observedFirmwareActive = false;

            string abortMessage = abortError is { IsOk: false } err
                ? $"Battery calibration aborted because AC power was disconnected (cleanup error: {err.Message})."
                : "Battery calibration aborted because AC power was disconnected.";

            PublishStatus(new BatteryCalibrationStatus(
                BatteryCalibrationPhase.Failed,
                PreviousChargeLimit80: previousLimit80,
                BatteryPercent: batteryPercent,
                OnAcPower: false,
                Message: abortMessage));

            if (!healthRes.IsOk)
            {
                return HardwareResult<BatteryCalibrationStatus>.Fail(
                    healthRes.Status,
                    healthRes.Message,
                    healthRes.FirmwareCode);
            }

            if (abortError is { IsOk: false } cleanupFailure)
            {
                return HardwareResult<BatteryCalibrationStatus>.Fail(
                    cleanupFailure.Status,
                    abortMessage,
                    cleanupFailure.FirmwareCode);
            }

            return HardwareResult<BatteryCalibrationStatus>.Ok(_currentStatus);
        }

        if (!healthRes.IsOk)
        {
            BatteryCalibrationPhase nextPhase =
                healthRes.Status is HardwareStatus.Unavailable or HardwareStatus.AccessDenied
                    ? BatteryCalibrationPhase.Failed
                    : BatteryCalibrationPhase.ActiveInFirmware;

            if (nextPhase == BatteryCalibrationPhase.Failed)
            {
                _observedFirmwareActive = false;
            }

            PublishStatus(new BatteryCalibrationStatus(
                nextPhase,
                PreviousChargeLimit80: previousLimit80,
                BatteryPercent: batteryPercent,
                OnAcPower: onAcPower,
                Message: healthRes.Message));

            return HardwareResult<BatteryCalibrationStatus>.Fail(
                healthRes.Status,
                healthRes.Message,
                healthRes.FirmwareCode);
        }

        BatteryHealthState health = healthRes.Value;
        if (!health.CalibrationSupported)
        {
            const string unsupportedMessage = "Battery calibration is not supported by system firmware.";
            if (previousLimit80 && !health.ChargeLimitEnabled)
            {
                _ = _batteryWmi.SetChargeLimit(true);
            }

            _observedFirmwareActive = false;
            PublishStatus(new BatteryCalibrationStatus(
                BatteryCalibrationPhase.Failed,
                PreviousChargeLimit80: previousLimit80,
                BatteryPercent: batteryPercent,
                OnAcPower: onAcPower,
                Message: unsupportedMessage));

            return HardwareResult<BatteryCalibrationStatus>.Fail(HardwareStatus.Unavailable, unsupportedMessage);
        }

        if (health.CalibrationActive)
        {
            _observedFirmwareActive = true;
            PublishStatus(new BatteryCalibrationStatus(
                BatteryCalibrationPhase.ActiveInFirmware,
                PreviousChargeLimit80: previousLimit80,
                BatteryPercent: batteryPercent,
                OnAcPower: onAcPower,
                Message: "Battery calibration is active in firmware."));
            return HardwareResult<BatteryCalibrationStatus>.Ok(_currentStatus);
        }

        if (_observedFirmwareActive)
        {
            _observedFirmwareActive = false;

            if (previousLimit80 && !health.ChargeLimitEnabled)
            {
                HardwareResult restoreRes = _batteryWmi.SetChargeLimit(true);
                if (!restoreRes.IsOk)
                {
                    string failureMessage =
                        $"Battery calibration completed, but restoring the 80% charge limit failed: {restoreRes.Message}";
                    PublishStatus(new BatteryCalibrationStatus(
                        BatteryCalibrationPhase.Completed,
                        PreviousChargeLimit80: previousLimit80,
                        BatteryPercent: batteryPercent,
                        OnAcPower: onAcPower,
                        Message: failureMessage));
                    return HardwareResult<BatteryCalibrationStatus>.Fail(
                        restoreRes.Status,
                        failureMessage,
                        restoreRes.FirmwareCode);
                }
            }

            PublishStatus(new BatteryCalibrationStatus(
                BatteryCalibrationPhase.Completed,
                PreviousChargeLimit80: previousLimit80,
                BatteryPercent: batteryPercent,
                OnAcPower: onAcPower,
                Message: previousLimit80
                    ? "Battery calibration completed and 80% charge limit restored."
                    : "Battery calibration completed."));
            return HardwareResult<BatteryCalibrationStatus>.Ok(_currentStatus);
        }

        PublishStatus(new BatteryCalibrationStatus(
            BatteryCalibrationPhase.ActiveInFirmware,
            PreviousChargeLimit80: previousLimit80,
            BatteryPercent: batteryPercent,
            OnAcPower: onAcPower,
            Message: "Waiting for firmware calibration cycle to activate."));
        return HardwareResult<BatteryCalibrationStatus>.Ok(_currentStatus);
    }

    private (int? BatteryPercent, bool? OnAcPower) ReadTelemetrySnapshot()
    {
        HardwareResult<BatteryTelemetry> telemetryRes = _readBatteryTelemetry();
        if (!telemetryRes.IsOk)
        {
            return (null, null);
        }

        return (telemetryRes.Value.Percent, telemetryRes.Value.OnAcPower);
    }

    private void PublishStatus(BatteryCalibrationStatus status) =>
        Volatile.Write(ref _currentStatus, status);
}
