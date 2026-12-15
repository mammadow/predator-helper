using System.Diagnostics;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Wmi;

namespace PredatorHelper.Core.Services;

public sealed record FanControlState(
    FanMode Mode,
    int? AppliedCpuPercent,
    int? AppliedGpuPercent,
    bool EmergencyOverrideActive);

public interface IFanCurveEngine : IDisposable
{
    FanControlState CurrentState { get; }
    HardwareResult SetAuto();
    HardwareResult SetMax();
    HardwareResult SetManual(int cpuPercent, int gpuPercent);
    HardwareResult SetCustomCurve(FanCurveConfig curve);
    HardwareResult TickOnce();
    HardwareResult OnSystemSuspending();
    HardwareResult OnSystemResumed();
    HardwareResult EmergencyRestoreAuto();
}

public sealed class FanCurveEngine : IFanCurveEngine
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);

    private readonly IAcerGamingWmi _wmi;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _pollInterval;
    private readonly object _sync = new();

    /// <summary>Lowest fixed fan speed the app will apply; below this the fans can stall under load.</summary>
    public const int MinFixedFanPercent = 20;

    /// <summary>Overheat limits used while fixed (manual) speeds are active; same as the default curve.</summary>
    public const int ManualEmergencyCpuTempC = 95;
    public const int ManualEmergencyGpuTempC = 86;
    public const int ManualEmergencyRecoveryC = 5;

    private FanControlState _currentState = new(FanMode.Auto, null, null, EmergencyOverrideActive: false);
    private FanMode _desiredMode = FanMode.Auto;
    private FanCurveConfig? _activeCurve;
    private int? _manualCpuPercent;
    private int? _manualGpuPercent;

    private int? _lastCpuTempC;
    private int? _lastCpuPercent;
    private int? _lastGpuTempC;
    private int? _lastGpuPercent;

    private bool _emergencyOverrideActive;
    private bool _cpuEmergencyLatched;
    private bool _gpuEmergencyLatched;

    private bool _suspended;
    private FanMode _preSuspendMode = FanMode.Auto;
    private FanCurveConfig? _preSuspendCurve;
    private int? _preSuspendManualCpu;
    private int? _preSuspendManualGpu;

    private TimedThermalSnapshot? _lastThermal;

    private ITimer? _timer;
    private long _loopGeneration;
    private bool _loopActive;
    private int _tickInProgress;
    private int _disposed;

    public FanCurveEngine(
        IAcerGamingWmi wmi,
        TimeProvider? timeProvider = null,
        TimeSpan? pollInterval = null)
    {
        ArgumentNullException.ThrowIfNull(wmi);
        if (pollInterval.HasValue && pollInterval.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(pollInterval), "Poll interval must be positive.");
        }

        _wmi = wmi;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _pollInterval = pollInterval ?? DefaultPollInterval;
    }

    public FanControlState CurrentState => Volatile.Read(ref _currentState);

    /// <summary>
    /// The sensor reading this engine took for its own curve or fixed-speed tick, if it is no older than
    /// <paramref name="maxAge"/>, so other readers can reuse it instead of asking the BIOS again.
    /// </summary>
    public bool TryGetRecentThermalSnapshot(TimeSpan maxAge, out ThermalSnapshot snapshot)
    {
        if (Volatile.Read(ref _lastThermal) is { } last &&
            Environment.TickCount64 - last.ReadAtTickCount64 <= (long)maxAge.TotalMilliseconds)
        {
            snapshot = last.Snapshot;
            return true;
        }

        snapshot = default;
        return false;
    }

    private sealed record TimedThermalSnapshot(ThermalSnapshot Snapshot, long ReadAtTickCount64);

    public HardwareResult SetAuto()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return SetAutoCore();
        }
    }

    public HardwareResult SetMax()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return SetMaxCore();
        }
    }

    public HardwareResult SetManual(int cpuPercent, int gpuPercent)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (cpuPercent is < 0 or > 100 || gpuPercent is < 0 or > 100)
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"Manual fan percentages must be within 0..100 (got CPU={cpuPercent}, GPU={gpuPercent}).");
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return SetManualCore(cpuPercent, gpuPercent);
        }
    }

    public HardwareResult SetCustomCurve(FanCurveConfig curve)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!TryValidateCurve(curve, out string validationError))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, validationError);
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return SetCustomCurveCore(CloneCurve(curve));
        }
    }

    public HardwareResult TickOnce()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, "FanCurveEngine has been disposed.");
        }

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, "FanCurveEngine has been disposed.");
            }

            return TickOnceCore();
        }
    }

    private HardwareResult TickOnceCore()
    {
        if (_suspended || _desiredMode != FanMode.Custom)
        {
            return HardwareResult.Ok();
        }

        if (_activeCurve is null)
        {
            return TickManualCore();
        }

        FanCurveConfig curve = _activeCurve;
        HardwareResult<ThermalSnapshot> snapshotRes = _wmi.ReadThermalSnapshot();
        if (!snapshotRes.IsOk)
        {
            return HardwareResult.Fail(snapshotRes.Status, snapshotRes.Message, snapshotRes.FirmwareCode);
        }

        Volatile.Write(ref _lastThermal, new TimedThermalSnapshot(snapshotRes.Value, Environment.TickCount64));

        ThermalSnapshot snapshot = snapshotRes.Value;
        int hysteresis = Math.Max(0, curve.HysteresisC);
        int cpuRecoverBelow = curve.CpuEmergencyTempC - hysteresis;
        int gpuRecoverBelow = curve.GpuEmergencyTempC - hysteresis;

        bool cpuAtEmergency = snapshot.CpuTempC.HasValue && snapshot.CpuTempC.Value >= curve.CpuEmergencyTempC;
        bool gpuAtEmergency = snapshot.GpuTempC.HasValue && snapshot.GpuTempC.Value >= curve.GpuEmergencyTempC;

        if (_emergencyOverrideActive)
        {
            if (cpuAtEmergency)
            {
                _cpuEmergencyLatched = true;
            }
            else if (snapshot.CpuTempC.HasValue && snapshot.CpuTempC.Value < cpuRecoverBelow)
            {
                _cpuEmergencyLatched = false;
            }

            if (gpuAtEmergency)
            {
                _gpuEmergencyLatched = true;
            }
            else if (snapshot.GpuTempC.HasValue && snapshot.GpuTempC.Value < gpuRecoverBelow)
            {
                _gpuEmergencyLatched = false;
            }

            if (_cpuEmergencyLatched || _gpuEmergencyLatched)
            {
                return HardwareResult.Ok();
            }

            HardwareResult recoverRes = _wmi.SetFanBehavior(FanChannel.Both, FanMode.Custom, FanMode.Custom);
            if (!recoverRes.IsOk)
            {
                return recoverRes;
            }

            _emergencyOverrideActive = false;
            ResetAppliedCurveTracking();
        }
        else if (cpuAtEmergency || gpuAtEmergency)
        {
            HardwareResult maxRes = _wmi.SetFanBehavior(FanChannel.Both, FanMode.Max, FanMode.Max);
            if (!maxRes.IsOk)
            {
                return maxRes;
            }

            _emergencyOverrideActive = true;
            _cpuEmergencyLatched = cpuAtEmergency;
            _gpuEmergencyLatched = gpuAtEmergency;
            ResetAppliedCurveTracking();
            UpdateCurrentState(FanMode.Max, null, null, emergencyOverrideActive: true);
            return HardwareResult.Ok();
        }

        if (!snapshot.CpuTempC.HasValue && !snapshot.GpuTempC.HasValue)
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                "Thermal snapshot did not report CPU or GPU temperature.");
        }

        HardwareResult cpuRes = ApplyCurveChannel(
            FanIndex.Cpu,
            curve.CpuPoints,
            snapshot.CpuTempC,
            ref _lastCpuTempC,
            ref _lastCpuPercent,
            curve.HysteresisC,
            curve.MinStepPercent);

        if (!cpuRes.IsOk)
        {
            UpdateCurrentState(FanMode.Custom, _lastCpuPercent, _lastGpuPercent, emergencyOverrideActive: false);
            return cpuRes;
        }

        HardwareResult gpuRes = ApplyCurveChannel(
            FanIndex.Gpu,
            curve.GpuPoints,
            snapshot.GpuTempC,
            ref _lastGpuTempC,
            ref _lastGpuPercent,
            curve.HysteresisC,
            curve.MinStepPercent);

        UpdateCurrentState(FanMode.Custom, _lastCpuPercent, _lastGpuPercent, emergencyOverrideActive: false);
        return gpuRes;
    }

    /// <summary>
    /// Fixed (manual) speeds get the same overheat protection as curves: at the default emergency
    /// temperatures both fans go to Max, and the fixed speeds come back once temperatures drop.
    /// </summary>
    private HardwareResult TickManualCore()
    {
        if (_manualCpuPercent is not int manualCpu || _manualGpuPercent is not int manualGpu)
        {
            return HardwareResult.Ok();
        }

        HardwareResult<ThermalSnapshot> snapshotRes = _wmi.ReadThermalSnapshot();
        if (!snapshotRes.IsOk)
        {
            return HardwareResult.Fail(snapshotRes.Status, snapshotRes.Message, snapshotRes.FirmwareCode);
        }

        Volatile.Write(ref _lastThermal, new TimedThermalSnapshot(snapshotRes.Value, Environment.TickCount64));

        ThermalSnapshot snapshot = snapshotRes.Value;
        bool cpuAtEmergency = snapshot.CpuTempC is int ct && ct >= ManualEmergencyCpuTempC;
        bool gpuAtEmergency = snapshot.GpuTempC is int gt && gt >= ManualEmergencyGpuTempC;

        if (!_emergencyOverrideActive)
        {
            if (!cpuAtEmergency && !gpuAtEmergency)
            {
                return HardwareResult.Ok();
            }

            HardwareResult maxRes = _wmi.SetFanBehavior(FanChannel.Both, FanMode.Max, FanMode.Max);
            if (!maxRes.IsOk)
            {
                return maxRes;
            }

            _emergencyOverrideActive = true;
            _cpuEmergencyLatched = cpuAtEmergency;
            _gpuEmergencyLatched = gpuAtEmergency;
            UpdateCurrentState(FanMode.Max, null, null, emergencyOverrideActive: true);
            return HardwareResult.Ok();
        }

        if (cpuAtEmergency)
        {
            _cpuEmergencyLatched = true;
        }
        else if (snapshot.CpuTempC is int cpuNow && cpuNow < ManualEmergencyCpuTempC - ManualEmergencyRecoveryC)
        {
            _cpuEmergencyLatched = false;
        }

        if (gpuAtEmergency)
        {
            _gpuEmergencyLatched = true;
        }
        else if (snapshot.GpuTempC is int gpuNow && gpuNow < ManualEmergencyGpuTempC - ManualEmergencyRecoveryC)
        {
            _gpuEmergencyLatched = false;
        }

        if (_cpuEmergencyLatched || _gpuEmergencyLatched)
        {
            return HardwareResult.Ok();
        }

        // Cooled down: go back to the user's fixed speeds.
        HardwareResult restoreRes = SetManualCore(manualCpu, manualGpu);
        if (restoreRes.IsOk)
        {
            _emergencyOverrideActive = false;
        }

        return restoreRes;
    }

    public HardwareResult OnSystemSuspending()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (!_suspended)
            {
                _preSuspendMode = _desiredMode;
                _preSuspendCurve = _activeCurve is null ? null : CloneCurve(_activeCurve);
                _preSuspendManualCpu = _manualCpuPercent;
                _preSuspendManualGpu = _manualGpuPercent;
                _suspended = true;
            }

            HardwareResult result = _wmi.SetFanBehavior(FanChannel.Both, FanMode.Auto, FanMode.Auto);
            if (result.IsOk)
            {
                ResetEmergencyFlags();
                ResetAppliedCurveTracking();
                UpdateCurrentState(FanMode.Auto, null, null, emergencyOverrideActive: false);
            }

            return result;
        }
    }

    public HardwareResult OnSystemResumed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (!_suspended)
            {
                return HardwareResult.Ok();
            }

            return _preSuspendMode switch
            {
                FanMode.Max => SetMaxCore(),
                FanMode.Custom when _preSuspendCurve is not null => SetCustomCurveCore(_preSuspendCurve),
                FanMode.Custom when _preSuspendManualCpu.HasValue && _preSuspendManualGpu.HasValue =>
                    SetManualCore(_preSuspendManualCpu.Value, _preSuspendManualGpu.Value),
                _ => SetAutoCore(),
            };
        }
    }

    public HardwareResult EmergencyRestoreAuto()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return HardwareResult.Ok();
        }

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return HardwareResult.Ok();
            }

            return RestoreAutoCore(forceStateUpdate: false);
        }
    }

    public void StartBackgroundLoop()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_timer is not null)
            {
                return;
            }

            long generation = ++_loopGeneration;
            _loopActive = true;
            _timer = _timeProvider.CreateTimer(OnTimerTick, state: generation, _pollInterval, _pollInterval);
        }
    }

    public void StopBackgroundLoop()
    {
        ITimer? timer;
        lock (_sync)
        {
            timer = _timer;
            _timer = null;
            _loopActive = false;
            _loopGeneration++;
        }

        timer?.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ITimer? timer;
        lock (_sync)
        {
            timer = _timer;
            _timer = null;
            _loopActive = false;
            _loopGeneration++;
        }

        timer?.Dispose();

        lock (_sync)
        {
            try
            {
                _ = RestoreAutoCore(forceStateUpdate: true);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"FanCurveEngine.Dispose failed to restore BIOS Auto fans: {ex.Message}");
            }
        }
    }

    private void OnTimerTick(object? state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is not long callbackGeneration)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _tickInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            lock (_sync)
            {
                if (Volatile.Read(ref _disposed) != 0 ||
                    !_loopActive ||
                    callbackGeneration != _loopGeneration)
                {
                    return;
                }

                _ = TickOnceCore();
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"FanCurveEngine background tick failed: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _tickInProgress, 0);
        }
    }

    private HardwareResult SetAutoCore()
    {
        HardwareResult res = _wmi.SetFanBehavior(FanChannel.Both, FanMode.Auto, FanMode.Auto);
        if (!res.IsOk)
        {
            return res;
        }

        ClearDesiredModeState(FanMode.Auto);
        UpdateCurrentState(FanMode.Auto, null, null, emergencyOverrideActive: false);
        return HardwareResult.Ok();
    }

    private HardwareResult SetMaxCore()
    {
        HardwareResult res = _wmi.SetFanBehavior(FanChannel.Both, FanMode.Max, FanMode.Max);
        if (!res.IsOk)
        {
            return res;
        }

        ClearDesiredModeState(FanMode.Max);
        UpdateCurrentState(FanMode.Max, null, null, emergencyOverrideActive: false);
        return HardwareResult.Ok();
    }

    private HardwareResult SetManualCore(int cpuPercent, int gpuPercent)
    {
        HardwareResult behaviorRes = _wmi.SetFanBehavior(FanChannel.Both, FanMode.Custom, FanMode.Custom);
        if (!behaviorRes.IsOk)
        {
            return behaviorRes;
        }

        _desiredMode = FanMode.Custom;
        _activeCurve = null;
        _manualCpuPercent = null;
        _manualGpuPercent = null;
        ResetEmergencyFlags();
        ResetAppliedCurveTracking();

        HardwareResult cpuRes = _wmi.SetFanSpeed(FanIndex.Cpu, (byte)cpuPercent);
        if (!cpuRes.IsOk)
        {
            UpdateCurrentState(FanMode.Custom, _manualCpuPercent, _manualGpuPercent, emergencyOverrideActive: false);
            return cpuRes;
        }

        _manualCpuPercent = cpuPercent;

        HardwareResult gpuRes = _wmi.SetFanSpeed(FanIndex.Gpu, (byte)gpuPercent);
        if (!gpuRes.IsOk)
        {
            UpdateCurrentState(FanMode.Custom, _manualCpuPercent, _manualGpuPercent, emergencyOverrideActive: false);
            return gpuRes;
        }

        _manualGpuPercent = gpuPercent;
        _suspended = false;
        ClearPreSuspendSnapshot();
        UpdateCurrentState(FanMode.Custom, cpuPercent, gpuPercent, emergencyOverrideActive: false);
        return HardwareResult.Ok();
    }

    private HardwareResult SetCustomCurveCore(FanCurveConfig curve)
    {
        if (!_emergencyOverrideActive)
        {
            HardwareResult behaviorRes = _wmi.SetFanBehavior(FanChannel.Both, FanMode.Custom, FanMode.Custom);
            if (!behaviorRes.IsOk)
            {
                return behaviorRes;
            }
        }

        _suspended = false;
        ClearPreSuspendSnapshot();
        _desiredMode = FanMode.Custom;
        _activeCurve = curve;
        _manualCpuPercent = null;
        _manualGpuPercent = null;
        ResetAppliedCurveTracking();

        if (!_emergencyOverrideActive)
        {
            UpdateCurrentState(FanMode.Custom, null, null, emergencyOverrideActive: false);
        }

        return HardwareResult.Ok();
    }

    private HardwareResult RestoreAutoCore(bool forceStateUpdate)
    {
        _desiredMode = FanMode.Auto;
        _activeCurve = null;
        _manualCpuPercent = null;
        _manualGpuPercent = null;

        HardwareResult res = HardwareResult.Fail(HardwareStatus.TransportError);
        try
        {
            res = _wmi.SetFanBehavior(FanChannel.Both, FanMode.Auto, FanMode.Auto);
        }
        finally
        {
            if (res.IsOk || forceStateUpdate)
            {
                ClearDesiredModeState(FanMode.Auto);
                UpdateCurrentState(FanMode.Auto, null, null, emergencyOverrideActive: false);
            }
        }

        return res;
    }

    private HardwareResult ApplyCurveChannel(
        FanIndex fanIndex,
        IReadOnlyList<FanCurvePoint> points,
        int? currentTempC,
        ref int? lastTempC,
        ref int? lastPercent,
        int hysteresisC,
        int minStepPercent)
    {
        if (!currentTempC.HasValue)
        {
            return HardwareResult.Ok();
        }

        int targetPercent = FanCurveEvaluator.ApplyHysteresisAndDeadband(
            points,
            currentTempC.Value,
            lastTempC,
            lastPercent,
            hysteresisC,
            minStepPercent);

        if (lastPercent.HasValue && targetPercent == lastPercent.Value)
        {
            return HardwareResult.Ok();
        }

        HardwareResult writeRes = _wmi.SetFanSpeed(fanIndex, (byte)Math.Clamp(targetPercent, 0, 100));
        if (!writeRes.IsOk)
        {
            return writeRes;
        }

        lastTempC = currentTempC.Value;
        lastPercent = targetPercent;
        return HardwareResult.Ok();
    }

    private void ClearDesiredModeState(FanMode mode)
    {
        _desiredMode = mode;
        _activeCurve = null;
        _manualCpuPercent = null;
        _manualGpuPercent = null;
        _suspended = false;
        ClearPreSuspendSnapshot();
        ResetEmergencyFlags();
        ResetAppliedCurveTracking();
    }

    private void ClearPreSuspendSnapshot()
    {
        _preSuspendMode = FanMode.Auto;
        _preSuspendCurve = null;
        _preSuspendManualCpu = null;
        _preSuspendManualGpu = null;
    }

    private void ResetEmergencyFlags()
    {
        _emergencyOverrideActive = false;
        _cpuEmergencyLatched = false;
        _gpuEmergencyLatched = false;
    }

    private void ResetAppliedCurveTracking()
    {
        _lastCpuTempC = null;
        _lastCpuPercent = null;
        _lastGpuTempC = null;
        _lastGpuPercent = null;
    }

    private void UpdateCurrentState(
        FanMode mode,
        int? appliedCpuPercent,
        int? appliedGpuPercent,
        bool emergencyOverrideActive)
    {
        Volatile.Write(
            ref _currentState,
            new FanControlState(mode, appliedCpuPercent, appliedGpuPercent, emergencyOverrideActive));
    }

    private static bool TryValidateCurve(FanCurveConfig? curve, out string error)
    {
        if (curve is null)
        {
            error = "Fan curve configuration cannot be null.";
            return false;
        }

        if (curve.CpuPoints is null || curve.CpuPoints.Count == 0 || curve.CpuPoints.Any(static p => p is null))
        {
            error = "Fan curve CpuPoints must contain at least one non-null point.";
            return false;
        }

        if (curve.GpuPoints is null || curve.GpuPoints.Count == 0 || curve.GpuPoints.Any(static p => p is null))
        {
            error = "Fan curve GpuPoints must contain at least one non-null point.";
            return false;
        }

        if (curve.HysteresisC < 0)
        {
            error = $"Fan curve HysteresisC must be non-negative (got {curve.HysteresisC}).";
            return false;
        }

        if (curve.MinStepPercent < 0)
        {
            error = $"Fan curve MinStepPercent must be non-negative (got {curve.MinStepPercent}).";
            return false;
        }

        if (curve.CpuEmergencyTempC is < 60 or > 105)
        {
            error = $"Fan curve CpuEmergencyTempC must be within 60..105 C (got {curve.CpuEmergencyTempC}).";
            return false;
        }

        if (curve.GpuEmergencyTempC is < 60 or > 105)
        {
            error = $"Fan curve GpuEmergencyTempC must be within 60..105 C (got {curve.GpuEmergencyTempC}).";
            return false;
        }

        if (curve.CpuEmergencyTempC <= curve.HysteresisC || curve.GpuEmergencyTempC <= curve.HysteresisC)
        {
            error = $"Fan curve emergency temperatures must exceed HysteresisC ({curve.HysteresisC}).";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static FanCurveConfig CloneCurve(FanCurveConfig curve) =>
        curve with
        {
            CpuPoints = [.. curve.CpuPoints],
            GpuPoints = [.. curve.GpuPoints],
        };
}
