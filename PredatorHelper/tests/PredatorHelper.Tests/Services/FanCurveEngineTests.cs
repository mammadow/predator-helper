using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Wmi;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.Services;

public sealed class FanCurveEngineTests
{
    private sealed record FanBehaviorCall(FanChannel Mask, FanMode CpuMode, FanMode GpuMode);
    private sealed record FanSpeedCall(byte FanIndex, byte Percent);

    private sealed class FakeAcerGamingWmi : IAcerGamingWmi
    {
        public List<string> CallLog { get; } = [];
        public List<FanBehaviorCall> FanBehaviorCalls { get; } = [];
        public List<FanSpeedCall> FanSpeedCalls { get; } = [];
        public int ThermalReadCount { get; private set; }

        public ThermalSnapshot NextSnapshot { get; set; } = new(45, 42, 38, 1800, 1700);
        public HardwareResult<ThermalSnapshot>? SnapshotOverrideResult { get; set; }
        public HardwareResult SetFanBehaviorResult { get; set; } = HardwareResult.Ok();
        public HardwareResult SetFanSpeedResult { get; set; } = HardwareResult.Ok();
        public Func<byte, byte, HardwareResult>? SetFanSpeedHandler { get; set; }
        public bool ThrowOnDisposeBehavior { get; set; }

        public HardwareResult<ThermalMode> GetThermalMode() => throw new NotSupportedException();
        public HardwareResult SetThermalMode(ThermalMode mode) => throw new NotSupportedException();
        public HardwareResult<ulong> GetSupportedProfilesRaw() => throw new NotSupportedException();
        public HardwareResult<FanBehaviorState> GetFanBehavior(FanChannel mask = FanChannel.Both) => throw new NotSupportedException();

        public HardwareResult SetFanBehavior(FanChannel mask, FanMode cpuMode, FanMode gpuMode)
        {
            CallLog.Add($"SetFanBehavior({mask},{cpuMode},{gpuMode})");
            FanBehaviorCalls.Add(new FanBehaviorCall(mask, cpuMode, gpuMode));
            if (ThrowOnDisposeBehavior)
            {
                throw new InvalidOperationException("Simulated WMI failure.");
            }

            return SetFanBehaviorResult;
        }

        public HardwareResult SetFanSpeed(byte fanIndex, byte percent)
        {
            CallLog.Add($"SetFanSpeed({fanIndex},{percent})");
            FanSpeedCalls.Add(new FanSpeedCall(fanIndex, percent));
            return SetFanSpeedHandler is not null
                ? SetFanSpeedHandler(fanIndex, percent)
                : SetFanSpeedResult;
        }

        public HardwareResult SetFanSpeed(FanIndex fan, byte percent) => SetFanSpeed((byte)fan, percent);
        public HardwareResult<ulong> GetSupportedSensorsMask() => throw new NotSupportedException();
        public HardwareResult<ushort> ReadSensorRaw(byte sensorId) => throw new NotSupportedException();

        public HardwareResult<ThermalSnapshot> ReadThermalSnapshot()
        {
            ThermalReadCount++;
            CallLog.Add("ReadThermalSnapshot()");
            return SnapshotOverrideResult ?? HardwareResult<ThermalSnapshot>.Ok(NextSnapshot);
        }

        public HardwareResult SetKeyboardZoneColors(KeyboardZones zones) => throw new NotSupportedException();
        public HardwareResult<RgbColor> GetKeyboardZoneColor(byte zoneMask) => throw new NotSupportedException();
        public HardwareResult SetKeyboardPulsarEffect(PulsarEffectConfig config) => throw new NotSupportedException();
        public HardwareResult<byte[]> GetKeyboardPulsarEffectRaw() => throw new NotSupportedException();
        public HardwareResult<byte> GetMiscSettingRaw(byte settingId) => throw new NotSupportedException();
        public HardwareResult SetMiscSettingRaw(byte settingId, byte value) => throw new NotSupportedException();
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private readonly List<FakeTimer> _timers = [];
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state, dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            long target = _ticks + delta.Ticks;
            while (true)
            {
                FakeTimer? nextDue = null;
                long earliestTick = long.MaxValue;

                foreach (FakeTimer timer in _timers)
                {
                    if (!timer.Disposed && timer.NextFireTick.HasValue && timer.NextFireTick.Value <= target && timer.NextFireTick.Value < earliestTick)
                    {
                        earliestTick = timer.NextFireTick.Value;
                        nextDue = timer;
                    }
                }

                if (nextDue is null)
                {
                    break;
                }

                _ticks = earliestTick;
                nextDue.Fire();
            }

            _ticks = target;
        }

        public void FireCallbackDirect(int timerIndex)
        {
            if ((uint)timerIndex >= (uint)_timers.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(timerIndex));
            }

            _timers[timerIndex].InvokeCallbackDirect();
        }

        private sealed class FakeTimer : ITimer
        {
            private readonly FakeTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private TimeSpan _period;

            public FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                _period = period;
                NextFireTick = dueTime == Timeout.InfiniteTimeSpan ? null : _owner._ticks + dueTime.Ticks;
            }

            public long? NextFireTick { get; private set; }
            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (Disposed)
                {
                    return false;
                }

                _period = period;
                NextFireTick = dueTime == Timeout.InfiniteTimeSpan ? null : _owner._ticks + dueTime.Ticks;
                return true;
            }

            public void Fire()
            {
                if (Disposed)
                {
                    return;
                }

                NextFireTick = _period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero
                    ? null
                    : _owner._ticks + _period.Ticks;

                _callback(_state);
            }

            public void InvokeCallbackDirect() => _callback(_state);

            public void Dispose()
            {
                Disposed = true;
                NextFireTick = null;
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static FanCurveConfig CreateLinearTestCurve(
        int hysteresisC = 2,
        int minStepPercent = 2,
        int cpuEmergencyTempC = 95,
        int gpuEmergencyTempC = 86) =>
        new(
            CpuPoints:
            [
                new FanCurvePoint(40, 20),
                new FanCurvePoint(60, 60),
                new FanCurvePoint(80, 100),
            ],
            GpuPoints:
            [
                new FanCurvePoint(40, 20),
                new FanCurvePoint(60, 60),
                new FanCurvePoint(80, 100),
            ],
            HysteresisC: hysteresisC,
            MinStepPercent: minStepPercent,
            CpuEmergencyTempC: cpuEmergencyTempC,
            GpuEmergencyTempC: gpuEmergencyTempC);

    [Fact]
    public void EvaluateRawPercent_InterpolatesLinearlyAndClampsOutOfRange()
    {
        // Unsorted points intentionally supplied to verify sorting by TempC.
        List<FanCurvePoint> points =
        [
            new(80, 100),
            new(40, 20),
            new(60, 60),
        ];

        Assert.Equal(20, FanCurveEvaluator.EvaluateRawPercent(points, 25));
        Assert.Equal(20, FanCurveEvaluator.EvaluateRawPercent(points, 40));
        Assert.Equal(40, FanCurveEvaluator.EvaluateRawPercent(points, 50));
        Assert.Equal(60, FanCurveEvaluator.EvaluateRawPercent(points, 60));
        Assert.Equal(80, FanCurveEvaluator.EvaluateRawPercent(points, 70));
        Assert.Equal(100, FanCurveEvaluator.EvaluateRawPercent(points, 80));
        Assert.Equal(100, FanCurveEvaluator.EvaluateRawPercent(points, 99));

        // Clamping out-of-range speed percentages to 0..100 and midpoint rounding.
        List<FanCurvePoint> outOfRangeSpeeds =
        [
            new(30, -25),
            new(70, 125),
        ];
        Assert.Equal(0, FanCurveEvaluator.EvaluateRawPercent(outOfRangeSpeeds, 20));
        Assert.Equal(50, FanCurveEvaluator.EvaluateRawPercent(outOfRangeSpeeds, 50));
        Assert.Equal(100, FanCurveEvaluator.EvaluateRawPercent(outOfRangeSpeeds, 90));

        // Single-point curve clamps everywhere to that point's speed.
        List<FanCurvePoint> singlePoint = [new(55, 65)];
        Assert.Equal(65, FanCurveEvaluator.EvaluateRawPercent(singlePoint, 30));
        Assert.Equal(65, FanCurveEvaluator.EvaluateRawPercent(singlePoint, 55));
        Assert.Equal(65, FanCurveEvaluator.EvaluateRawPercent(singlePoint, 90));

        // Duplicate TempC points do not divide by zero.
        List<FanCurvePoint> duplicateTemps =
        [
            new(40, 20),
            new(60, 40),
            new(60, 60),
            new(80, 100),
        ];
        Assert.Equal(80, FanCurveEvaluator.EvaluateRawPercent(duplicateTemps, 70));

        Assert.Throws<ArgumentNullException>(() => FanCurveEvaluator.EvaluateRawPercent(null!, 50));
        Assert.Throws<ArgumentException>(() => FanCurveEvaluator.EvaluateRawPercent([], 50));
    }

    [Fact]
    public void ApplyHysteresisAndDeadband_RampsUpImmediately_HoldsUntilHysteresisDropOnCooling()
    {
        // Slope: 1% per 1 C (40->40%, 80->80%) to cleanly test 1% deadband and 1 C cooling jitter.
        List<FanCurvePoint> onePercentPerDegree =
        [
            new(40, 40),
            new(80, 80),
        ];

        // First evaluation applies immediately.
        Assert.Equal(60, FanCurveEvaluator.ApplyHysteresisAndDeadband(
            onePercentPerDegree, currentTempC: 60, lastAppliedTempC: null, lastAppliedPercent: null, hysteresisC: 2, minStepPercent: 2));

        // Rising by 1% (< minStepPercent=2) is suppressed by deadband.
        Assert.Equal(60, FanCurveEvaluator.ApplyHysteresisAndDeadband(
            onePercentPerDegree, currentTempC: 61, lastAppliedTempC: 60, lastAppliedPercent: 60, hysteresisC: 2, minStepPercent: 2));

        // Rising by 2% (>= minStepPercent=2) ramps up immediately.
        Assert.Equal(62, FanCurveEvaluator.ApplyHysteresisAndDeadband(
            onePercentPerDegree, currentTempC: 62, lastAppliedTempC: 60, lastAppliedPercent: 60, hysteresisC: 2, minStepPercent: 2));

        // Cooling by 1 C (< hysteresisC=2) holds previous speed even on a steep curve (2% per 1 C).
        List<FanCurvePoint> steepCurve =
        [
            new(40, 20),
            new(80, 100),
        ];
        Assert.Equal(60, FanCurveEvaluator.ApplyHysteresisAndDeadband(
            steepCurve, currentTempC: 59, lastAppliedTempC: 60, lastAppliedPercent: 60, hysteresisC: 2, minStepPercent: 2));

        // Cooling by 2 C (>= hysteresisC=2) and step 4% (>= minStepPercent=2) ramps down.
        Assert.Equal(56, FanCurveEvaluator.ApplyHysteresisAndDeadband(
            steepCurve, currentTempC: 58, lastAppliedTempC: 60, lastAppliedPercent: 60, hysteresisC: 2, minStepPercent: 2));

        // Cooling by >= hysteresisC on a 1%/C curve where delta is only 1% (< minStepPercent=2) still holds.
        List<FanCurvePoint> gentleStepCurve =
        [
            new(40, 40),
            new(58, 59), // 2 C drop (60 -> 58) lowers target by only 1% (60% -> 59%)
            new(60, 60),
        ];
        Assert.Equal(60, FanCurveEvaluator.ApplyHysteresisAndDeadband(
            gentleStepCurve, currentTempC: 58, lastAppliedTempC: 60, lastAppliedPercent: 60, hysteresisC: 2, minStepPercent: 2));

        // Engine-level integration check: 1 C cooling jitter and 1% change emit zero SetFanSpeed WMI writes.
        var wmi = new FakeAcerGamingWmi();
        using var engine = new FanCurveEngine(wmi);
        var curve = new FanCurveConfig(
            CpuPoints: onePercentPerDegree,
            GpuPoints: steepCurve,
            HysteresisC: 2,
            MinStepPercent: 2);

        Assert.True(engine.SetCustomCurve(curve).IsOk);
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: 60, GpuTempC: 60, SystemTempC: 40, CpuFanRpm: 2000, GpuFanRpm: 2000);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Equal(2, wmi.FanSpeedCalls.Count);
        Assert.Equal(new FanSpeedCall((byte)FanIndex.Cpu, 60), wmi.FanSpeedCalls[0]);
        Assert.Equal(new FanSpeedCall((byte)FanIndex.Gpu, 60), wmi.FanSpeedCalls[1]);

        wmi.FanSpeedCalls.Clear();
        // CPU rises +1 C (+1% < minStepPercent=2), GPU cools -1 C (-2% but < hysteresisC=2) -> zero WMI writes.
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: 61, GpuTempC: 59, SystemTempC: 40, CpuFanRpm: 2000, GpuFanRpm: 2000);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Empty(wmi.FanSpeedCalls);
        Assert.Equal(new FanControlState(FanMode.Custom, 60, 60, EmergencyOverrideActive: false), engine.CurrentState);
    }

    [Fact]
    public void TickOnce_FixedSpeeds_ForceMaxOnOverheat_AndRestoreFixedSpeedsAfterCooling()
    {
        var wmi = new FakeAcerGamingWmi();
        using var engine = new FanCurveEngine(wmi);
        Assert.True(engine.SetManual(30, 35).IsOk);

        // Normal temperatures: fixed speeds stay, no extra writes.
        wmi.FanBehaviorCalls.Clear();
        wmi.FanSpeedCalls.Clear();
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: 80, GpuTempC: 70, SystemTempC: 40, CpuFanRpm: 2000, GpuFanRpm: 2000);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Empty(wmi.FanBehaviorCalls);
        Assert.Empty(wmi.FanSpeedCalls);

        // CPU hits the emergency limit: both fans go to Max.
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: FanCurveEngine.ManualEmergencyCpuTempC, GpuTempC: 70, SystemTempC: 40, CpuFanRpm: 2000, GpuFanRpm: 2000);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Contains(new FanBehaviorCall(FanChannel.Both, FanMode.Max, FanMode.Max), wmi.FanBehaviorCalls);
        Assert.True(engine.CurrentState.EmergencyOverrideActive);

        // Still inside the recovery band: stays at Max.
        wmi.FanBehaviorCalls.Clear();
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: FanCurveEngine.ManualEmergencyCpuTempC - 2, GpuTempC: 70, SystemTempC: 40, CpuFanRpm: 4000, GpuFanRpm: 4000);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Empty(wmi.FanBehaviorCalls);
        Assert.True(engine.CurrentState.EmergencyOverrideActive);

        // Cooled down: the user's fixed speeds come back.
        wmi.FanSpeedCalls.Clear();
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: 75, GpuTempC: 65, SystemTempC: 40, CpuFanRpm: 4000, GpuFanRpm: 4000);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Contains(new FanBehaviorCall(FanChannel.Both, FanMode.Custom, FanMode.Custom), wmi.FanBehaviorCalls);
        Assert.Contains(new FanSpeedCall((byte)FanIndex.Cpu, 30), wmi.FanSpeedCalls);
        Assert.Contains(new FanSpeedCall((byte)FanIndex.Gpu, 35), wmi.FanSpeedCalls);
        Assert.Equal(new FanControlState(FanMode.Custom, 30, 35, EmergencyOverrideActive: false), engine.CurrentState);
    }

    [Fact]
    public void TickOnce_ForcesMaxWhenCpuReaches95OrGpuReaches86_AndRecoversBelowHysteresis()
    {
        var wmi = new FakeAcerGamingWmi();
        using var engine = new FanCurveEngine(wmi);
        FanCurveConfig curve = CreateLinearTestCurve(hysteresisC: 2, minStepPercent: 2, cpuEmergencyTempC: 95, gpuEmergencyTempC: 86);

        Assert.True(engine.SetCustomCurve(curve).IsOk);
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: 60, GpuTempC: 55, SystemTempC: 42, CpuFanRpm: 2200, GpuFanRpm: 2000);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Equal(FanMode.Custom, engine.CurrentState.Mode);
        Assert.False(engine.CurrentState.EmergencyOverrideActive);

        // 1. CPU hits 95 C -> force Max immediately.
        wmi.FanBehaviorCalls.Clear();
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: 95, GpuTempC: 60, SystemTempC: 50, CpuFanRpm: 4500, GpuFanRpm: 2200);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Contains(new FanBehaviorCall(FanChannel.Both, FanMode.Max, FanMode.Max), wmi.FanBehaviorCalls);
        Assert.Equal(FanMode.Max, engine.CurrentState.Mode);
        Assert.True(engine.CurrentState.EmergencyOverrideActive);

        // Cooling to 94 C and 93 C (not yet below 95 - 2 = 93) stays in emergency Max without re-issuing WMI.
        wmi.FanBehaviorCalls.Clear();
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: 94, GpuTempC: 60, SystemTempC: 48, CpuFanRpm: 5000, GpuFanRpm: 4800);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Empty(wmi.FanBehaviorCalls);
        Assert.True(engine.CurrentState.EmergencyOverrideActive);

        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: 93, GpuTempC: 60, SystemTempC: 47, CpuFanRpm: 5000, GpuFanRpm: 4800);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Empty(wmi.FanBehaviorCalls);
        Assert.True(engine.CurrentState.EmergencyOverrideActive);

        // Cooling below 95 - 2 (92 C) restores Custom curve and applies curve speeds.
        wmi.FanSpeedCalls.Clear();
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: 92, GpuTempC: 60, SystemTempC: 46, CpuFanRpm: 4900, GpuFanRpm: 3000);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Contains(new FanBehaviorCall(FanChannel.Both, FanMode.Custom, FanMode.Custom), wmi.FanBehaviorCalls);
        Assert.Equal(FanMode.Custom, engine.CurrentState.Mode);
        Assert.False(engine.CurrentState.EmergencyOverrideActive);
        Assert.Equal(100, engine.CurrentState.AppliedCpuPercent);
        Assert.Equal(60, engine.CurrentState.AppliedGpuPercent);

        // 2. GPU hits 86 C -> force Max immediately.
        wmi.FanBehaviorCalls.Clear();
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: 70, GpuTempC: 86, SystemTempC: 50, CpuFanRpm: 3500, GpuFanRpm: 4500);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Contains(new FanBehaviorCall(FanChannel.Both, FanMode.Max, FanMode.Max), wmi.FanBehaviorCalls);
        Assert.Equal(FanMode.Max, engine.CurrentState.Mode);
        Assert.True(engine.CurrentState.EmergencyOverrideActive);

        // GPU at 84 C (not below 86 - 2 = 84) remains in emergency override.
        wmi.FanBehaviorCalls.Clear();
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: 70, GpuTempC: 84, SystemTempC: 48, CpuFanRpm: 5000, GpuFanRpm: 5000);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Empty(wmi.FanBehaviorCalls);
        Assert.True(engine.CurrentState.EmergencyOverrideActive);

        // GPU cools below 86 - 2 (83 C) -> restores Custom curve.
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: 70, GpuTempC: 83, SystemTempC: 46, CpuFanRpm: 4000, GpuFanRpm: 4000);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Contains(new FanBehaviorCall(FanChannel.Both, FanMode.Custom, FanMode.Custom), wmi.FanBehaviorCalls);
        Assert.Equal(FanMode.Custom, engine.CurrentState.Mode);
        Assert.False(engine.CurrentState.EmergencyOverrideActive);
    }

    [Fact]
    public void OnSystemSuspending_AndDispose_AlwaysRestoreBiosAuto()
    {
        // 1. Suspend & resume from Manual(40, 40)
        var wmiManual = new FakeAcerGamingWmi();
        using (var engine = new FanCurveEngine(wmiManual))
        {
            Assert.True(engine.SetManual(40, 40).IsOk);
            Assert.Equal(new FanControlState(FanMode.Custom, 40, 40, EmergencyOverrideActive: false), engine.CurrentState);

            wmiManual.FanBehaviorCalls.Clear();
            wmiManual.FanSpeedCalls.Clear();
            Assert.True(engine.OnSystemSuspending().IsOk);
            Assert.Equal([new FanBehaviorCall(FanChannel.Both, FanMode.Auto, FanMode.Auto)], wmiManual.FanBehaviorCalls);
            Assert.Equal(new FanControlState(FanMode.Auto, null, null, EmergencyOverrideActive: false), engine.CurrentState);

            // While suspended, TickOnce does not touch hardware.
            Assert.True(engine.TickOnce().IsOk);
            Assert.Equal(0, wmiManual.ThermalReadCount);

            // Resume restores Manual(40, 40).
            wmiManual.FanBehaviorCalls.Clear();
            wmiManual.FanSpeedCalls.Clear();
            Assert.True(engine.OnSystemResumed().IsOk);
            Assert.Equal([new FanBehaviorCall(FanChannel.Both, FanMode.Custom, FanMode.Custom)], wmiManual.FanBehaviorCalls);
            Assert.Equal(
                [new FanSpeedCall((byte)FanIndex.Cpu, 40), new FanSpeedCall((byte)FanIndex.Gpu, 40)],
                wmiManual.FanSpeedCalls);
            Assert.Equal(new FanControlState(FanMode.Custom, 40, 40, EmergencyOverrideActive: false), engine.CurrentState);

            wmiManual.FanBehaviorCalls.Clear();
        }

        // Dispose from Manual(40, 40) restored Auto.
        Assert.Contains(new FanBehaviorCall(FanChannel.Both, FanMode.Auto, FanMode.Auto), wmiManual.FanBehaviorCalls);

        // 2. Suspend, resume, and Dispose from CustomCurve
        var wmiCustom = new FakeAcerGamingWmi();
        var engineCustom = new FanCurveEngine(wmiCustom);
        FanCurveConfig curve = CreateLinearTestCurve();
        Assert.True(engineCustom.SetCustomCurve(curve).IsOk);
        wmiCustom.NextSnapshot = new ThermalSnapshot(50, 50, 40, 2000, 2000);
        Assert.True(engineCustom.TickOnce().IsOk);

        wmiCustom.FanBehaviorCalls.Clear();
        Assert.True(engineCustom.OnSystemSuspending().IsOk);
        Assert.Equal([new FanBehaviorCall(FanChannel.Both, FanMode.Auto, FanMode.Auto)], wmiCustom.FanBehaviorCalls);
        Assert.Equal(FanMode.Auto, engineCustom.CurrentState.Mode);

        // TickOnce stays paused during suspend.
        int readsBeforeSuspendTick = wmiCustom.ThermalReadCount;
        Assert.True(engineCustom.TickOnce().IsOk);
        Assert.Equal(readsBeforeSuspendTick, wmiCustom.ThermalReadCount);

        // Resume restores Custom curve and resumes TickOnce evaluation.
        wmiCustom.FanBehaviorCalls.Clear();
        Assert.True(engineCustom.OnSystemResumed().IsOk);
        Assert.Equal([new FanBehaviorCall(FanChannel.Both, FanMode.Custom, FanMode.Custom)], wmiCustom.FanBehaviorCalls);
        Assert.True(engineCustom.TickOnce().IsOk);
        Assert.Equal(readsBeforeSuspendTick + 1, wmiCustom.ThermalReadCount);

        // Dispose unconditionally restores Auto (and second Dispose is a no-op).
        wmiCustom.FanBehaviorCalls.Clear();
        engineCustom.Dispose();
        Assert.Equal([new FanBehaviorCall(FanChannel.Both, FanMode.Auto, FanMode.Auto)], wmiCustom.FanBehaviorCalls);
        Assert.Equal(FanMode.Auto, engineCustom.CurrentState.Mode);

        wmiCustom.FanBehaviorCalls.Clear();
        engineCustom.Dispose();
        Assert.Empty(wmiCustom.FanBehaviorCalls);
    }

    [Fact]
    public void SetModes_ValidateInputs_AndEmergencyRestoreAutoResetsToAuto()
    {
        var wmi = new FakeAcerGamingWmi();
        using var engine = new FanCurveEngine(wmi);

        Assert.Equal(HardwareStatus.InvalidArgument, engine.SetManual(-1, 50).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, engine.SetManual(50, 101).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, engine.SetCustomCurve(null!).Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            engine.SetCustomCurve(new FanCurveConfig([], [new FanCurvePoint(50, 50)])).Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            engine.SetCustomCurve(CreateLinearTestCurve(hysteresisC: -1)).Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            engine.SetCustomCurve(CreateLinearTestCurve(minStepPercent: -1)).Status);
        Assert.Empty(wmi.FanBehaviorCalls);

        Assert.True(engine.SetMax().IsOk);
        Assert.Equal(new FanControlState(FanMode.Max, null, null, EmergencyOverrideActive: false), engine.CurrentState);

        Assert.True(engine.SetManual(35, 75).IsOk);
        Assert.Equal(new FanControlState(FanMode.Custom, 35, 75, EmergencyOverrideActive: false), engine.CurrentState);

        Assert.True(engine.EmergencyRestoreAuto().IsOk);
        Assert.Equal(new FanControlState(FanMode.Auto, null, null, EmergencyOverrideActive: false), engine.CurrentState);
        Assert.Equal(new FanBehaviorCall(FanChannel.Both, FanMode.Auto, FanMode.Auto), wmi.FanBehaviorCalls[^1]);
    }

    [Fact]
    public void StartBackgroundLoop_DrivesTickOnceViaTimeProvider_AndStopsCleanly()
    {
        var wmi = new FakeAcerGamingWmi();
        var timeProvider = new FakeTimeProvider();
        using var engine = new FanCurveEngine(wmi, timeProvider, TimeSpan.FromSeconds(2));

        Assert.True(engine.SetCustomCurve(CreateLinearTestCurve()).IsOk);
        wmi.NextSnapshot = new ThermalSnapshot(50, 60, 40, 2000, 2200);

        engine.StartBackgroundLoop();
        Assert.Equal(0, wmi.ThermalReadCount);

        timeProvider.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, wmi.ThermalReadCount);
        Assert.Equal(40, engine.CurrentState.AppliedCpuPercent);
        Assert.Equal(60, engine.CurrentState.AppliedGpuPercent);

        wmi.NextSnapshot = new ThermalSnapshot(70, 60, 42, 2600, 2200);
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(2, wmi.ThermalReadCount);
        Assert.Equal(80, engine.CurrentState.AppliedCpuPercent);

        engine.StopBackgroundLoop();
        timeProvider.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(2, wmi.ThermalReadCount);
    }

    [Fact]
    public void TickOnce_DoesNotClearEmergencyOnSensorLoss_AndRetriesWhenWmiFails()
    {
        var wmi = new FakeAcerGamingWmi();
        using var engine = new FanCurveEngine(wmi);
        Assert.True(engine.SetCustomCurve(CreateLinearTestCurve()).IsOk);

        // Enter CPU emergency while GPU sensor is null.
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: 95, GpuTempC: null, SystemTempC: 50, CpuFanRpm: 4500, GpuFanRpm: null);
        Assert.True(engine.TickOnce().IsOk);
        Assert.True(engine.CurrentState.EmergencyOverrideActive);

        // If CPU sensor transiently becomes null, remain fail-safe in emergency override.
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: null, GpuTempC: null, SystemTempC: 50, CpuFanRpm: 4500, GpuFanRpm: null);
        Assert.True(engine.TickOnce().IsOk);
        Assert.True(engine.CurrentState.EmergencyOverrideActive);

        // Once CPU cools below 95 - 2, recover even while GPU remains null.
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: 70, GpuTempC: null, SystemTempC: 45, CpuFanRpm: 3000, GpuFanRpm: null);
        Assert.True(engine.TickOnce().IsOk);
        Assert.False(engine.CurrentState.EmergencyOverrideActive);
        Assert.Equal(80, engine.CurrentState.AppliedCpuPercent);

        // Transient SetFanSpeed failure does not advance applied state so next tick retries.
        wmi.SetFanSpeedResult = HardwareResult.Fail(HardwareStatus.BusError, "Busy");
        wmi.NextSnapshot = new ThermalSnapshot(CpuTempC: 75, GpuTempC: null, SystemTempC: 46, CpuFanRpm: 3100, GpuFanRpm: null);
        HardwareResult failRes = engine.TickOnce();
        Assert.False(failRes.IsOk);
        Assert.Equal(80, engine.CurrentState.AppliedCpuPercent);

        wmi.SetFanSpeedResult = HardwareResult.Ok();
        Assert.True(engine.TickOnce().IsOk);
        Assert.Equal(90, engine.CurrentState.AppliedCpuPercent);
    }

    [Fact]
    public void Dispose_SwallowsWmiExceptionsDuringEmergencyRestore()
    {
        var wmi = new FakeAcerGamingWmi();
        var engine = new FanCurveEngine(wmi);
        Assert.True(engine.SetManual(40, 40).IsOk);

        wmi.ThrowOnDisposeBehavior = true;
        engine.Dispose();

        Assert.Contains(new FanBehaviorCall(FanChannel.Both, FanMode.Auto, FanMode.Auto), wmi.FanBehaviorCalls);
        Assert.Equal(new FanControlState(FanMode.Auto, null, null, EmergencyOverrideActive: false), engine.CurrentState);
    }

    [Fact]
    public void EvaluateRawPercent_RoundsHalfAwayFromZero_AndClampsNegativeTempRanges()
    {
        // 20.5 -> 21 and 22.5 -> 23 (MidpointRounding.AwayFromZero rather than ToEven).
        Assert.Equal(21, FanCurveEvaluator.EvaluateRawPercent([new(40, 20), new(42, 21)], 41));
        Assert.Equal(23, FanCurveEvaluator.EvaluateRawPercent([new(40, 22), new(42, 23)], 41));

        // Negative temperature clamping and interpolation.
        List<FanCurvePoint> negativeTempCurve =
        [
            new(-20, 10),
            new(0, 30),
        ];
        Assert.Equal(10, FanCurveEvaluator.EvaluateRawPercent(negativeTempCurve, -35));
        Assert.Equal(20, FanCurveEvaluator.EvaluateRawPercent(negativeTempCurve, -10));
        Assert.Equal(30, FanCurveEvaluator.EvaluateRawPercent(negativeTempCurve, 15));

        // Large SpeedPercent difference does not overflow 32-bit int subtraction before double promotion.
        List<FanCurvePoint> extremeSpeedSpan =
        [
            new(0, -1_000_000_000),
            new(100, 1_200_000_000),
        ];
        Assert.Equal(100, FanCurveEvaluator.EvaluateRawPercent(extremeSpeedSpan, 50));
    }

    [Fact]
    public void TickOnce_HoldsOnCoolingBelowHysteresis_AndStepsDownOnceHysteresisMet()
    {
        var wmi = new FakeAcerGamingWmi();
        using var engine = new FanCurveEngine(wmi);
        FanCurveConfig curve = CreateLinearTestCurve(hysteresisC: 2, minStepPercent: 2);
        Assert.True(engine.SetCustomCurve(curve).IsOk);

        wmi.NextSnapshot = new ThermalSnapshot(70, 70, 45, 3200, 3200);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Equal(new FanControlState(FanMode.Custom, 80, 80, EmergencyOverrideActive: false), engine.CurrentState);

        // 1 C drop (< hysteresisC=2) holds 80% with zero WMI writes.
        wmi.FanSpeedCalls.Clear();
        wmi.NextSnapshot = new ThermalSnapshot(69, 69, 44, 3200, 3200);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Empty(wmi.FanSpeedCalls);
        Assert.Equal(new FanControlState(FanMode.Custom, 80, 80, EmergencyOverrideActive: false), engine.CurrentState);

        // 2 C drop (>= hysteresisC=2 and 4% step >= minStepPercent=2) steps both fans down to 76%.
        wmi.NextSnapshot = new ThermalSnapshot(68, 68, 44, 3000, 3000);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Equal(
            [new FanSpeedCall((byte)FanIndex.Cpu, 76), new FanSpeedCall((byte)FanIndex.Gpu, 76)],
            wmi.FanSpeedCalls);
        Assert.Equal(new FanControlState(FanMode.Custom, 76, 76, EmergencyOverrideActive: false), engine.CurrentState);
    }

    [Fact]
    public void OnSystemResumed_WhenWmiFails_PreservesPreSuspendStateForRetry_AndPausesTickOnce()
    {
        // 1. CustomCurve wake retry
        var wmiCustom = new FakeAcerGamingWmi();
        using var customEngine = new FanCurveEngine(wmiCustom);
        Assert.True(customEngine.SetCustomCurve(CreateLinearTestCurve()).IsOk);
        Assert.True(customEngine.OnSystemSuspending().IsOk);

        wmiCustom.SetFanBehaviorResult = HardwareResult.Fail(HardwareStatus.BusError, "Wake transient failure");
        HardwareResult failedResume = customEngine.OnSystemResumed();
        Assert.False(failedResume.IsOk);
        Assert.Equal(FanMode.Auto, customEngine.CurrentState.Mode);

        // TickOnce must stay paused while hardware is still in Auto after failed resume.
        int readsDuringPause = wmiCustom.ThermalReadCount;
        Assert.True(customEngine.TickOnce().IsOk);
        Assert.Equal(readsDuringPause, wmiCustom.ThermalReadCount);

        // Retry succeeds and restores Custom curve + resumes TickOnce.
        wmiCustom.SetFanBehaviorResult = HardwareResult.Ok();
        Assert.True(customEngine.OnSystemResumed().IsOk);
        Assert.Equal(FanMode.Custom, customEngine.CurrentState.Mode);
        Assert.True(customEngine.TickOnce().IsOk);
        Assert.Equal(readsDuringPause + 1, wmiCustom.ThermalReadCount);

        // 2. Manual mode partial failure on resume allows clean retry.
        var wmiManual = new FakeAcerGamingWmi();
        using var manualEngine = new FanCurveEngine(wmiManual);
        Assert.True(manualEngine.SetManual(40, 55).IsOk);
        Assert.True(manualEngine.OnSystemSuspending().IsOk);

        wmiManual.SetFanSpeedResult = HardwareResult.Fail(HardwareStatus.BusError, "Speed write failed on wake");
        Assert.False(manualEngine.OnSystemResumed().IsOk);

        wmiManual.SetFanSpeedResult = HardwareResult.Ok();
        wmiManual.FanSpeedCalls.Clear();
        Assert.True(manualEngine.OnSystemResumed().IsOk);
        Assert.Equal(
            [new FanSpeedCall((byte)FanIndex.Cpu, 40), new FanSpeedCall((byte)FanIndex.Gpu, 55)],
            wmiManual.FanSpeedCalls);
        Assert.Equal(new FanControlState(FanMode.Custom, 40, 55, EmergencyOverrideActive: false), manualEngine.CurrentState);
    }

    [Fact]
    public void SetManual_OnPartialSetFanSpeedFailure_ClearsEmergencyAndCurveStateTruthfully()
    {
        // A. From emergency override (Mode=Max, EmergencyOverrideActive=true):
        //    SetFanBehavior(Custom) succeeds, then SetFanSpeed(Cpu) fails.
        var wmi = new FakeAcerGamingWmi();
        using var engine = new FanCurveEngine(wmi);
        Assert.True(engine.SetCustomCurve(CreateLinearTestCurve()).IsOk);

        wmi.NextSnapshot = new ThermalSnapshot(95, 60, 48, 4500, 2200);
        Assert.True(engine.TickOnce().IsOk);
        Assert.True(engine.CurrentState.EmergencyOverrideActive);
        Assert.Equal(FanMode.Max, engine.CurrentState.Mode);

        wmi.SetFanSpeedResult = HardwareResult.Fail(HardwareStatus.BusError, "CPU speed write rejected");
        HardwareResult partialCpuFail = engine.SetManual(45, 55);
        Assert.False(partialCpuFail.IsOk);
        Assert.Equal(new FanControlState(FanMode.Custom, null, null, EmergencyOverrideActive: false), engine.CurrentState);

        // Subsequent TickOnce must not fall back to the cleared curve or emergency Max state.
        int readsAfterPartialFail = wmi.ThermalReadCount;
        wmi.SetFanSpeedResult = HardwareResult.Ok();
        wmi.FanSpeedCalls.Clear();
        Assert.True(engine.TickOnce().IsOk);
        Assert.Equal(readsAfterPartialFail, wmi.ThermalReadCount);
        Assert.Empty(wmi.FanSpeedCalls);

        // B. From active CustomCurve: Cpu succeeds (45%) and Gpu fails -> CurrentState reflects 45/null and curve stays cleared.
        Assert.True(engine.SetCustomCurve(CreateLinearTestCurve()).IsOk);
        wmi.NextSnapshot = new ThermalSnapshot(60, 60, 42, 2400, 2400);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Equal(60, engine.CurrentState.AppliedCpuPercent);

        wmi.SetFanSpeedHandler = (fanIndex, _) =>
            fanIndex == (byte)FanIndex.Gpu
                ? HardwareResult.Fail(HardwareStatus.BusError, "GPU speed write rejected")
                : HardwareResult.Ok();

        HardwareResult partialGpuFail = engine.SetManual(45, 55);
        Assert.False(partialGpuFail.IsOk);
        Assert.Equal(new FanControlState(FanMode.Custom, 45, null, EmergencyOverrideActive: false), engine.CurrentState);

        int readsAfterGpuFail = wmi.ThermalReadCount;
        Assert.True(engine.TickOnce().IsOk);
        Assert.Equal(readsAfterGpuFail, wmi.ThermalReadCount);
    }

    [Fact]
    public void OnSystemSuspending_AndEmergencyRestoreAuto_KeepStateHonestOnWmiFailure()
    {
        var wmi = new FakeAcerGamingWmi();
        using var engine = new FanCurveEngine(wmi);
        Assert.True(engine.SetCustomCurve(CreateLinearTestCurve()).IsOk);
        wmi.NextSnapshot = new ThermalSnapshot(60, 60, 42, 2400, 2400);
        Assert.True(engine.TickOnce().IsOk);

        // If SetFanBehavior(Auto) fails during suspend, TickOnce pauses but CurrentState does not falsely claim Auto.
        wmi.SetFanBehaviorResult = HardwareResult.Fail(HardwareStatus.TransportError, "WMI failed");
        HardwareResult suspendFail = engine.OnSystemSuspending();
        Assert.False(suspendFail.IsOk);
        Assert.Equal(FanMode.Custom, engine.CurrentState.Mode);

        int readsBeforeTick = wmi.ThermalReadCount;
        Assert.True(engine.TickOnce().IsOk);
        Assert.Equal(readsBeforeTick, wmi.ThermalReadCount);

        // Same for EmergencyRestoreAuto failure: stops curve writes, keeps state honest until retry succeeds.
        wmi.SetFanBehaviorResult = HardwareResult.Ok();
        Assert.True(engine.OnSystemResumed().IsOk);
        Assert.True(engine.TickOnce().IsOk);
        Assert.Equal(new FanControlState(FanMode.Custom, 60, 60, EmergencyOverrideActive: false), engine.CurrentState);

        wmi.SetFanBehaviorResult = HardwareResult.Fail(HardwareStatus.TransportError, "WMI failed");
        HardwareResult restoreFail = engine.EmergencyRestoreAuto();
        Assert.False(restoreFail.IsOk);
        Assert.Equal(FanMode.Custom, engine.CurrentState.Mode);

        readsBeforeTick = wmi.ThermalReadCount;
        Assert.True(engine.TickOnce().IsOk);
        Assert.Equal(readsBeforeTick, wmi.ThermalReadCount);

        wmi.SetFanBehaviorResult = HardwareResult.Ok();
        Assert.True(engine.EmergencyRestoreAuto().IsOk);
        Assert.Equal(new FanControlState(FanMode.Auto, null, null, EmergencyOverrideActive: false), engine.CurrentState);
    }

    [Fact]
    public void SetCustomCurve_RejectsInvalidEmergencyThresholds()
    {
        var wmi = new FakeAcerGamingWmi();
        using var engine = new FanCurveEngine(wmi);

        Assert.Equal(HardwareStatus.InvalidArgument, engine.SetCustomCurve(CreateLinearTestCurve(cpuEmergencyTempC: 59)).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, engine.SetCustomCurve(CreateLinearTestCurve(cpuEmergencyTempC: 106)).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, engine.SetCustomCurve(CreateLinearTestCurve(gpuEmergencyTempC: 59)).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, engine.SetCustomCurve(CreateLinearTestCurve(gpuEmergencyTempC: 106)).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, engine.SetCustomCurve(CreateLinearTestCurve(hysteresisC: 60, cpuEmergencyTempC: 60)).Status);
        Assert.Empty(wmi.FanBehaviorCalls);
    }

    [Fact]
    public void StopBackgroundLoop_IgnoresStaleQueuedTimerCallback()
    {
        var wmi = new FakeAcerGamingWmi();
        var timeProvider = new FakeTimeProvider();
        using var engine = new FanCurveEngine(wmi, timeProvider, TimeSpan.FromSeconds(2));

        Assert.True(engine.SetCustomCurve(CreateLinearTestCurve()).IsOk);
        wmi.NextSnapshot = new ThermalSnapshot(60, 60, 42, 2400, 2400);

        engine.StartBackgroundLoop();
        engine.StopBackgroundLoop();

        // Simulate a ThreadPool callback from the stopped timer generation firing after StopBackgroundLoop().
        timeProvider.FireCallbackDirect(0);
        Assert.Equal(0, wmi.ThermalReadCount);

        // Even after restarting a new loop generation, a stale callback from timer 0 is still ignored.
        engine.StartBackgroundLoop();
        timeProvider.FireCallbackDirect(0);
        Assert.Equal(0, wmi.ThermalReadCount);

        timeProvider.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, wmi.ThermalReadCount);
    }
}
