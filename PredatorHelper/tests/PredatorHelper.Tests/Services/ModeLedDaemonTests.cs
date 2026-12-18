using System.ComponentModel;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.Services;

public sealed class ModeLedDaemonTests
{
    private sealed class FakeIt5570EcClient : IIt5570EcClient
    {
        private readonly object _gate = new();

        public bool IsAvailable { get; set; } = true;
        public int ConsecutiveBusErrors { get; set; }
        public ThermalMode? CurrentEcMode { get; set; } = ThermalMode.Balanced;
        public Exception? ReadModeException { get; set; }
        public HardwareResult NextSequenceResult { get; set; } = HardwareResult.Ok();
        public Func<IReadOnlyList<SmbusStep>, bool, HardwareResult>? SequenceHandler { get; set; }
        public Action? OnReadMode { get; set; }

        public int ReadModeCount { get; private set; }
        public List<(IReadOnlyList<SmbusStep> Steps, bool WaitQuietWindow)> Sequences { get; } = [];

        public HardwareResult Initialize() =>
            IsAvailable
                ? HardwareResult.Ok()
                : HardwareResult.Fail(HardwareStatus.Unavailable, "Unavailable");

        public byte ReadXram(ushort addr) => 0;

        public ThermalMode? ReadCurrentEcMode()
        {
            lock (_gate)
            {
                ReadModeCount++;
            }

            OnReadMode?.Invoke();

            if (ReadModeException is not null)
            {
                throw ReadModeException;
            }

            return CurrentEcMode;
        }

        public (byte FanA, byte FanB) ReadFanPwmDuty() => (0, 0);

        public void WriteSmbusDRegister(ushort addr, byte value)
        {
        }

        public HardwareResult RunLightingSequence(IReadOnlyList<SmbusStep> steps, bool waitQuietWindow = true)
        {
            SmbusStep[] copy = steps.ToArray();
            lock (_gate)
            {
                Sequences.Add((copy, waitQuietWindow));
            }

            return SequenceHandler is not null
                ? SequenceHandler(copy, waitQuietWindow)
                : NextSequenceResult;
        }

        public void ClearSequences()
        {
            lock (_gate)
            {
                Sequences.Clear();
            }
        }

        public IReadOnlyList<(IReadOnlyList<SmbusStep> Steps, bool WaitQuietWindow)> SnapshotSequences()
        {
            lock (_gate)
            {
                return Sequences.ToArray();
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<FakeTimer> _timers = [];
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Volatile.Read(ref _ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_lock)
            {
                var timer = new FakeTimer(this, callback, state, dueTime, period);
                _timers.Add(timer);
                return timer;
            }
        }

        public void Advance(TimeSpan delta)
        {
            long target = Volatile.Read(ref _ticks) + delta.Ticks;
            while (true)
            {
                FakeTimer? nextDue = null;
                long earliestTick = long.MaxValue;

                lock (_lock)
                {
                    foreach (FakeTimer timer in _timers)
                    {
                        if (!timer.Disposed &&
                            timer.NextFireTick.HasValue &&
                            timer.NextFireTick.Value <= target &&
                            timer.NextFireTick.Value < earliestTick)
                        {
                            earliestTick = timer.NextFireTick.Value;
                            nextDue = timer;
                        }
                    }

                    if (nextDue is not null)
                    {
                        Volatile.Write(ref _ticks, earliestTick);
                        nextDue.ScheduleNextLocked(earliestTick);
                    }
                }

                if (nextDue is null)
                {
                    break;
                }

                nextDue.InvokeCallback();
            }

            Volatile.Write(ref _ticks, target);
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
                NextFireTick = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : Volatile.Read(ref _owner._ticks) + dueTime.Ticks;
            }

            public long? NextFireTick { get; private set; }
            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._lock)
                {
                    if (Disposed)
                    {
                        return false;
                    }

                    _period = period;
                    NextFireTick = dueTime == Timeout.InfiniteTimeSpan
                        ? null
                        : Volatile.Read(ref _owner._ticks) + dueTime.Ticks;
                    return true;
                }
            }

            public void ScheduleNextLocked(long firedAtTick)
            {
                if (Disposed)
                {
                    return;
                }

                NextFireTick = _period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero
                    ? null
                    : firedAtTick + _period.Ticks;
            }

            public void InvokeCallback()
            {
                bool shouldInvoke;
                lock (_owner._lock)
                {
                    shouldInvoke = !Disposed;
                }

                if (shouldInvoke)
                {
                    _callback(_state);
                }
            }

            public void Dispose()
            {
                lock (_owner._lock)
                {
                    Disposed = true;
                    NextFireTick = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public async Task PollOnceAsync_OnModeChange_WaitsSettleDelay_AppliesPresetAndEffect_AndSignalsTwoSecondFlashYield()
    {
        var fakeEc = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Balanced };
        var fakeTime = new FakeTimeProvider();
        using var daemon = new ModeLedDaemon(fakeEc, fakeTime);

        var rules = new Dictionary<ThermalMode, ModeLedRule>
        {
            [ThermalMode.Balanced] = new(3, ModeLedEffect.Static, 0),
            [ThermalMode.Turbo] = new(7, ModeLedEffect.Breathing, 4),
        };
        daemon.UpdateRules(rules, restoreStockOnExit: false);

        var flashYields = new List<TimeSpan>();
        daemon.HardwareFlashTriggered += duration => flashYields.Add(duration);

        // Initial poll records baseline mode without flashing.
        HardwareResult initialPoll = await daemon.PollOnceAsync();
        Assert.True(initialPoll.IsOk);
        Assert.Empty(fakeEc.SnapshotSequences());
        Assert.Empty(flashYields);

        // EC 0x0554 switches from Balanced to Turbo.
        fakeEc.CurrentEcMode = ThermalMode.Turbo;
        Task<HardwareResult> changePollTask = daemon.PollOnceAsync();

        // Must not send SMBus writes before the 200 ms settle window elapses.
        fakeTime.Advance(TimeSpan.FromMilliseconds(199));
        Assert.Empty(fakeEc.SnapshotSequences());
        Assert.Empty(flashYields);
        Assert.False(changePollTask.IsCompleted);

        // At 200 ms settle completion, applies Preset(7) + Breathing(4) and signals a yield for the whole 2 s flash.
        fakeTime.Advance(TimeSpan.FromMilliseconds(1));
        HardwareResult changeResult = await changePollTask;
        Assert.True(changeResult.IsOk);

        IReadOnlyList<(IReadOnlyList<SmbusStep> Steps, bool WaitQuietWindow)> sequences = fakeEc.SnapshotSequences();
        Assert.Equal(2, sequences.Count);

        Assert.True(sequences[0].WaitQuietWindow);
        Assert.Equal(4, sequences[0].Steps.Count);
        AssertWriteWord(sequences[0].Steps[0], 0x00, 0xFC81);
        AssertBlockWrite(sequences[0].Steps[1], 0x03, [7]);
        AssertWriteWord(sequences[0].Steps[2], 0x00, 0xE080);
        AssertWriteByte(sequences[0].Steps[3], 0x01, 0xCD);

        Assert.True(sequences[1].WaitQuietWindow);
        Assert.Equal(4, sequences[1].Steps.Count);
        AssertWriteWord(sequences[1].Steps[0], 0x00, 0xFD81);
        AssertBlockWrite(sequences[1].Steps[1], 0x03, [0x01, 4]);
        AssertWriteWord(sequences[1].Steps[2], 0x00, 0xE080);
        AssertWriteByte(sequences[1].Steps[3], 0x01, 0xA1);

        TimeSpan yield = Assert.Single(flashYields);
        Assert.Equal(TimeSpan.FromSeconds(2), yield);
        Assert.Equal(IModeLedDaemon.DefaultSettleDelay, TimeSpan.FromMilliseconds(200));
        Assert.Equal(IModeLedDaemon.DefaultRgbYieldDuration, PresetFlash.Duration);
    }

    [Fact]
    public async Task PollOnceAsync_WhenModeUnchanged_DoesNotResendFlash()
    {
        var fakeEc = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Balanced };
        var fakeTime = new FakeTimeProvider();
        using var daemon = new ModeLedDaemon(fakeEc, fakeTime);

        daemon.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Balanced] = new(7, ModeLedEffect.Cycle, 3),
            },
            restoreStockOnExit: false);

        int flashCount = 0;
        daemon.HardwareFlashTriggered += _ => flashCount++;

        Assert.True((await daemon.PollOnceAsync()).IsOk);
        Assert.True((await daemon.PollOnceAsync()).IsOk);
        Assert.True((await daemon.PollOnceAsync()).IsOk);

        Assert.Empty(fakeEc.SnapshotSequences());
        Assert.Equal(0, flashCount);

        // Even after explicitly applying Balanced, subsequent unchanged polls send zero writes.
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        Assert.Equal(2, fakeEc.SnapshotSequences().Count);
        Assert.Equal(1, flashCount);

        fakeEc.ClearSequences();
        Assert.True((await daemon.PollOnceAsync()).IsOk);
        Assert.True((await daemon.PollOnceAsync()).IsOk);

        Assert.Empty(fakeEc.SnapshotSequences());
        Assert.Equal(1, flashCount);
    }

    [Fact]
    public void Dispose_WhenRestoreStockOnExitEnabled_CallsRestoreStock()
    {
        // 1. restoreStockOnExit == true -> sends stock preset for current EC mode.
        var ecEnabled = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Turbo };
        var daemonEnabled = new ModeLedDaemon(ecEnabled, new FakeTimeProvider());
        daemonEnabled.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Turbo] = new(7, ModeLedEffect.Breathing, 5),
            },
            restoreStockOnExit: true);

        Assert.True(daemonEnabled.IsEnabled);
        daemonEnabled.Dispose();
        Assert.False(daemonEnabled.IsEnabled);

        (IReadOnlyList<SmbusStep> steps, bool waitQuiet) = Assert.Single(ecEnabled.SnapshotSequences());
        Assert.True(waitQuiet);
        Assert.Equal(4, steps.Count);
        AssertWriteWord(steps[0], 0x00, 0xFC81);
        AssertBlockWrite(steps[1], 0x03, [ThermalModeMap.ToStockLedCode(ThermalMode.Turbo)]);
        AssertWriteWord(steps[2], 0x00, 0xE080);
        AssertWriteByte(steps[3], 0x01, 0xCD);

        // Second Dispose is a no-op.
        daemonEnabled.Dispose();
        Assert.Single(ecEnabled.SnapshotSequences());

        // 2. restoreStockOnExit == false -> skips stock restore on Dispose.
        var ecDisabled = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Turbo };
        var daemonDisabled = new ModeLedDaemon(ecDisabled, new FakeTimeProvider());
        daemonDisabled.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Turbo] = new(7, ModeLedEffect.Breathing, 5),
            },
            restoreStockOnExit: false);

        daemonDisabled.Dispose();
        Assert.Empty(ecDisabled.SnapshotSequences());
    }

    [Fact]
    public async Task ApplyForModeAsync_WhenEcUnavailable_ReturnsUnavailableWithoutThrowing()
    {
        var fakeEc = new FakeIt5570EcClient { IsAvailable = false };
        var fakeTime = new FakeTimeProvider();
        using var daemon = new ModeLedDaemon(fakeEc, fakeTime);

        daemon.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Turbo] = new(7, ModeLedEffect.Breathing, 4),
            },
            restoreStockOnExit: true);

        Assert.False(daemon.IsEnabled);

        HardwareResult applyResult = await daemon.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: true);
        HardwareResult pollResult = await daemon.PollOnceAsync();
        HardwareResult restoreResult = daemon.RestoreStock();

        Assert.Equal(HardwareStatus.Unavailable, applyResult.Status);
        Assert.Equal(HardwareStatus.Unavailable, pollResult.Status);
        Assert.Equal(HardwareStatus.Unavailable, restoreResult.Status);
        Assert.Empty(fakeEc.SnapshotSequences());
    }

    [Fact]
    public async Task ApplyForModeAsync_WhenRapidOverlappingModeSwitches_CancelsStaleSettleAndAppliesOnlyLatest()
    {
        var fakeEc = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Balanced };
        var fakeTime = new FakeTimeProvider();
        using var daemon = new ModeLedDaemon(fakeEc, fakeTime);

        daemon.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Performance] = new(6, ModeLedEffect.Static, 0),
                [ThermalMode.Turbo] = new(86, ModeLedEffect.Cycle, 9),
            },
            restoreStockOnExit: false);

        var yields = new List<TimeSpan>();
        daemon.HardwareFlashTriggered += d => yields.Add(d);

        // Start Performance settle timer at t = 0.
        Task<HardwareResult> firstTask = daemon.ApplyForModeAsync(ThermalMode.Performance, waitSettleDelay: true);

        // At t = 100 ms, rapidly switch to Turbo (cancels stale Performance settle).
        fakeTime.Advance(TimeSpan.FromMilliseconds(100));
        Task<HardwareResult> secondTask = daemon.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: true);

        HardwareResult firstResult = await firstTask;
        Assert.True(firstResult.IsOk);
        Assert.Empty(fakeEc.SnapshotSequences());

        // At t = 200 ms (where stale Performance timer would have fired), nothing is sent.
        fakeTime.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Empty(fakeEc.SnapshotSequences());
        Assert.False(secondTask.IsCompleted);

        // At t = 300 ms (200 ms after Turbo request), only Turbo preset + Cycle(9) execute.
        fakeTime.Advance(TimeSpan.FromMilliseconds(100));
        HardwareResult secondResult = await secondTask;
        Assert.True(secondResult.IsOk);

        IReadOnlyList<(IReadOnlyList<SmbusStep> Steps, bool WaitQuietWindow)> sequences = fakeEc.SnapshotSequences();
        Assert.Equal(2, sequences.Count);
        AssertBlockWrite(sequences[0].Steps[1], 0x03, [86]);
        AssertBlockWrite(sequences[1].Steps[1], 0x03, [0x01, 9]);
        AssertWriteByte(sequences[1].Steps[3], 0x01, (byte)ModeLedEffect.Cycle);
        Assert.Single(yields, IModeLedDaemon.DefaultRgbYieldDuration);
    }

    [Fact]
    public async Task PollOnceAsync_WhenEcDriftsBackToStockAfterApply_ReappliesRuleAfterSettleDelay()
    {
        var fakeEc = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Balanced };
        var fakeTime = new FakeTimeProvider();
        using var daemon = new ModeLedDaemon(fakeEc, fakeTime);

        daemon.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Balanced] = new(37, ModeLedEffect.Breathing, 2),
                [ThermalMode.Turbo] = new(7, ModeLedEffect.Static, 0),
            },
            restoreStockOnExit: false);

        // ScenarioEngine applies Turbo immediately.
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: false)).IsOk);
        fakeEc.ClearSequences();

        // Poll seeing Turbo matches last applied mode -> zero writes.
        fakeEc.CurrentEcMode = ThermalMode.Turbo;
        Assert.True((await daemon.PollOnceAsync()).IsOk);
        Assert.Empty(fakeEc.SnapshotSequences());

        // EC 0x0554 drifts back to Balanced -> PollOnceAsync waits 200 ms and applies Balanced rule.
        fakeEc.CurrentEcMode = ThermalMode.Balanced;
        Task<HardwareResult> driftPoll = daemon.PollOnceAsync();

        fakeTime.Advance(TimeSpan.FromMilliseconds(199));
        Assert.Empty(fakeEc.SnapshotSequences());

        fakeTime.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True((await driftPoll).IsOk);

        IReadOnlyList<(IReadOnlyList<SmbusStep> Steps, bool WaitQuietWindow)> sequences = fakeEc.SnapshotSequences();
        Assert.Equal(2, sequences.Count);
        AssertBlockWrite(sequences[0].Steps[1], 0x03, [37]);
        AssertBlockWrite(sequences[1].Steps[1], 0x03, [0x01, 2]);
        AssertWriteByte(sequences[1].Steps[3], 0x01, (byte)ModeLedEffect.Breathing);
    }

    [Fact]
    public async Task PollOnceAsync_WhenEcReadThrowsOrReturnsUnknown_MapsErrorsGracefullyAndPreservesBaseline()
    {
        var fakeEc = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Balanced };
        var fakeTime = new FakeTimeProvider();
        using var daemon = new ModeLedDaemon(fakeEc, fakeTime);

        daemon.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Balanced] = new(7, ModeLedEffect.Static, 0),
            },
            restoreStockOnExit: false);

        // Establish Balanced baseline.
        Assert.True((await daemon.PollOnceAsync()).IsOk);

        fakeEc.ReadModeException = new TimeoutException("ISA lock timeout");
        Assert.Equal(HardwareStatus.BusError, (await daemon.PollOnceAsync()).Status);

        fakeEc.ReadModeException = new Win32Exception(5, "Access denied");
        Assert.Equal(HardwareStatus.TransportError, (await daemon.PollOnceAsync()).Status);

        fakeEc.ReadModeException = new InvalidOperationException("Not initialized");
        Assert.Equal(HardwareStatus.Unavailable, (await daemon.PollOnceAsync()).Status);

        fakeEc.ReadModeException = null;
        fakeEc.CurrentEcMode = null;
        Assert.Equal(HardwareStatus.Unavailable, (await daemon.PollOnceAsync()).Status);

        // Recovering back to Balanced must NOT trigger a spurious flash since baseline stayed Balanced.
        fakeEc.CurrentEcMode = ThermalMode.Balanced;
        Assert.True((await daemon.PollOnceAsync()).IsOk);
        Assert.Empty(fakeEc.SnapshotSequences());
    }

    [Fact]
    public async Task ApplyForModeAsync_HandlesPresetFailure_EffectFailure_MissingRule_AndCancellation()
    {
        var fakeEc = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Balanced };
        var fakeTime = new FakeTimeProvider();
        using var daemon = new ModeLedDaemon(fakeEc, fakeTime);

        int flashCount = 0;
        daemon.HardwareFlashTriggered += _ => flashCount++;

        // 1. Preset failure must not send ApplyEffect or fire flash yield.
        daemon.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Turbo] = new(7, ModeLedEffect.Breathing, 4),
            },
            restoreStockOnExit: false);
        fakeEc.NextSequenceResult = HardwareResult.Fail(HardwareStatus.BusError, "Bus busy");

        HardwareResult presetFail = await daemon.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: false);
        Assert.Equal(HardwareStatus.BusError, presetFail.Status);
        Assert.Single(fakeEc.SnapshotSequences());
        Assert.Equal(0, flashCount);

        // 2. Preset succeeds but effect is invalid -> flash yield still fires because 0xCD already ran.
        fakeEc.ClearSequences();
        fakeEc.NextSequenceResult = HardwareResult.Ok();
        daemon.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Turbo] = new(7, (ModeLedEffect)0xFF, 4),
            },
            restoreStockOnExit: false);

        HardwareResult effectFail = await daemon.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: false);
        Assert.Equal(HardwareStatus.InvalidArgument, effectFail.Status);
        Assert.Single(fakeEc.SnapshotSequences());
        Assert.Equal(1, flashCount);

        // 3. Mode without a configured rule sends zero SMBus writes and cancels stale pending Turbo timer.
        fakeEc.ClearSequences();
        daemon.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Turbo] = new(7, ModeLedEffect.Static, 0),
            },
            restoreStockOnExit: false);

        Task<HardwareResult> pendingTurbo = daemon.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: true);
        HardwareResult missingRuleResult = await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: true);
        Assert.True(missingRuleResult.IsOk);
        Assert.True((await pendingTurbo).IsOk);
        fakeTime.Advance(TimeSpan.FromMilliseconds(300));
        Assert.Empty(fakeEc.SnapshotSequences());

        // 4. Caller CancellationToken cancels cleanly without writing SMBus.
        using var cts = new CancellationTokenSource();
        Task<HardwareResult> cancelledTask = daemon.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: true, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledTask);
        fakeTime.Advance(TimeSpan.FromMilliseconds(300));
        Assert.Empty(fakeEc.SnapshotSequences());
    }

    [Fact]
    public void Dispose_WhenRestoreStockThrowsOrEcErrors_SwallowsErrorsCleanly()
    {
        var fakeEc = new FakeIt5570EcClient
        {
            CurrentEcMode = ThermalMode.Performance,
            ReadModeException = new TimeoutException("Simulated EC read failure on shutdown"),
        };

        var daemon = new ModeLedDaemon(fakeEc, new FakeTimeProvider());
        daemon.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Performance] = new(6, ModeLedEffect.Static, 0),
            },
            restoreStockOnExit: true);

        Exception? ex = Record.Exception(() => daemon.Dispose());
        Assert.Null(ex);
        Assert.False(daemon.IsEnabled);

        // Also test when sequence throws IOException directly.
        var fakeEc2 = new FakeIt5570EcClient
        {
            CurrentEcMode = ThermalMode.Performance,
            SequenceHandler = (_, _) => throw new IOException("Simulated driver failure"),
        };
        var daemon2 = new ModeLedDaemon(fakeEc2, new FakeTimeProvider());
        daemon2.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Performance] = new(6, ModeLedEffect.Static, 0),
            },
            restoreStockOnExit: true);

        Assert.Null(Record.Exception(() => daemon2.Dispose()));
    }

    [Fact]
    public async Task BackgroundLoop_PollsViaTimeProvider_AndStopsCleanlyOnDispose()
    {
        var baselineReadTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turboReadTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeEc = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Balanced };
        var fakeTime = new FakeTimeProvider();
        using var daemon = new ModeLedDaemon(
            fakeEc,
            fakeTime,
            pollInterval: TimeSpan.FromMilliseconds(100));

        daemon.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Turbo] = new(7, ModeLedEffect.Breathing, 4),
            },
            restoreStockOnExit: false);

        var flashTcs = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        daemon.HardwareFlashTriggered += duration => flashTcs.TrySetResult(duration);

        fakeEc.OnReadMode = () =>
        {
            if (fakeEc.ReadModeCount == 1)
            {
                baselineReadTcs.TrySetResult();
            }
            else if (fakeEc.ReadModeCount >= 2)
            {
                turboReadTcs.TrySetResult();
            }
        };

        daemon.StartBackgroundLoop();

        // First poll interval establishes Balanced baseline.
        fakeTime.Advance(TimeSpan.FromMilliseconds(100));
        await baselineReadTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(fakeEc.SnapshotSequences());

        // Switch EC mode to Turbo; second poll starts 200 ms settle delay.
        fakeEc.CurrentEcMode = ThermalMode.Turbo;
        fakeTime.Advance(TimeSpan.FromMilliseconds(100));
        await turboReadTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        fakeTime.Advance(TimeSpan.FromMilliseconds(200));
        TimeSpan yield = await flashTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(IModeLedDaemon.DefaultRgbYieldDuration, yield);
        Assert.Equal(2, fakeEc.SnapshotSequences().Count);

        daemon.StopBackgroundLoop();
        int readsAtStop = fakeEc.ReadModeCount;
        fakeTime.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(readsAtStop, fakeEc.ReadModeCount);
    }

    [Fact]
    public async Task RestoreStock_PreventsPollOnceFromImmediatelyReapplyingCustomRule_AndClampsPresetAndSpeed()
    {
        var fakeEc = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Turbo };
        var fakeTime = new FakeTimeProvider();
        using var daemon = new ModeLedDaemon(fakeEc, fakeTime);

        daemon.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Turbo] = new(0x87, ModeLedEffect.Cycle, 25),
            },
            restoreStockOnExit: false);

        // Apply Turbo rule with out-of-range bit7 preset and speed > 9; controller masks/clamps cleanly.
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: false)).IsOk);
        IReadOnlyList<(IReadOnlyList<SmbusStep> Steps, bool WaitQuietWindow)> applied = fakeEc.SnapshotSequences();
        Assert.Equal(2, applied.Count);
        AssertBlockWrite(applied[0].Steps[1], 0x03, [7]);
        AssertBlockWrite(applied[1].Steps[1], 0x03, [0x01, 9]);

        // Explicit RestoreStock sends stock preset (5) and prevents subsequent unchanged polls from re-flashing.
        fakeEc.ClearSequences();
        int yieldCount = 0;
        daemon.HardwareFlashTriggered += _ => yieldCount++;

        HardwareResult restoreResult = daemon.RestoreStock();
        Assert.True(restoreResult.IsOk);
        Assert.Equal(1, yieldCount);
        (IReadOnlyList<SmbusStep> restoreSteps, _) = Assert.Single(fakeEc.SnapshotSequences());
        AssertBlockWrite(restoreSteps[1], 0x03, [ThermalModeMap.ToStockLedCode(ThermalMode.Turbo)]);

        fakeEc.ClearSequences();
        Assert.True((await daemon.PollOnceAsync()).IsOk);
        Assert.Empty(fakeEc.SnapshotSequences());
    }

    [Fact]
    public async Task Dispose_WhenSmbusLockTimesOut_SkipsRestoreStock()
    {
        using var enteredSmbus = new ManualResetEventSlim(false);
        using var releaseSmbus = new ManualResetEventSlim(false);
        int callCount = 0;

        var fakeEc = new FakeIt5570EcClient
        {
            CurrentEcMode = ThermalMode.Turbo,
            SequenceHandler = (_, _) =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    enteredSmbus.Set();
                    Assert.True(releaseSmbus.Wait(TimeSpan.FromSeconds(5)));
                }

                return HardwareResult.Ok();
            },
        };

        var fakeTime = new FakeTimeProvider();
        var daemon = new ModeLedDaemon(
            fakeEc,
            fakeTime,
            settleDelay: null,
            rgbYieldDuration: null,
            pollInterval: null,
            disposeLockTimeout: TimeSpan.Zero);

        daemon.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Turbo] = new(7, ModeLedEffect.Static, 0),
            },
            restoreStockOnExit: true);

        int flashCount = 0;
        daemon.HardwareFlashTriggered += _ => flashCount++;

        Task<HardwareResult> inFlight = Task.Run(
            () => daemon.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: false));
        Assert.True(enteredSmbus.Wait(TimeSpan.FromSeconds(5)));

        // SMBus lock is held by inFlight, so Dispose times out immediately and skips RestoreStockCore.
        daemon.Dispose();
        Assert.False(daemon.IsEnabled);
        Assert.Equal(0, fakeEc.ReadModeCount);
        Assert.Single(fakeEc.SnapshotSequences());

        releaseSmbus.Set();
        HardwareResult inFlightResult = await inFlight;
        Assert.True(inFlightResult.IsOk);
        Assert.Equal(0, fakeEc.ReadModeCount);
        Assert.Equal(2, fakeEc.SnapshotSequences().Count);
        Assert.Equal(0, flashCount);
    }

    [Fact]
    public async Task Dispose_StopsBackgroundTimerTicks()
    {
        var firstReadTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeEc = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Balanced };
        fakeEc.OnReadMode = () => firstReadTcs.TrySetResult();

        var fakeTime = new FakeTimeProvider();
        var daemon = new ModeLedDaemon(
            fakeEc,
            fakeTime,
            pollInterval: TimeSpan.FromMilliseconds(100));

        daemon.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Balanced] = new(3, ModeLedEffect.Static, 0),
            },
            restoreStockOnExit: false);

        daemon.StartBackgroundLoop();
        fakeTime.Advance(TimeSpan.FromMilliseconds(100));
        await firstReadTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        daemon.Dispose();
        int readsAtDispose = fakeEc.ReadModeCount;

        fakeTime.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(readsAtDispose, fakeEc.ReadModeCount);
    }

    [Fact]
    public async Task ApplyForModeAsync_WhenApplyPresetRejectedByFirmware_SuppressesHardwareFlashTriggered()
    {
        var fakeEc = new FakeIt5570EcClient
        {
            CurrentEcMode = ThermalMode.Balanced,
            NextSequenceResult = HardwareResult.Fail(HardwareStatus.RejectedByFirmware, "Preset rejected", 0x05u),
        };
        var fakeTime = new FakeTimeProvider();
        using var daemon = new ModeLedDaemon(fakeEc, fakeTime);

        daemon.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Turbo] = new(7, ModeLedEffect.Breathing, 4),
            },
            restoreStockOnExit: false);

        int flashCount = 0;
        daemon.HardwareFlashTriggered += _ => flashCount++;

        HardwareResult result = await daemon.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: false);

        Assert.Equal(HardwareStatus.RejectedByFirmware, result.Status);
        Assert.Equal(0x05u, result.FirmwareCode);
        Assert.Single(fakeEc.SnapshotSequences());
        Assert.Equal(0, flashCount);
    }

    [Fact]
    public async Task PollOnceAsync_WhenExternalEcModeChanges_FiresExternalModeObserved_WhileApplyForModeDoesNot()
    {
        var fakeEc = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Balanced };
        var fakeTime = new FakeTimeProvider();
        using var daemon = new ModeLedDaemon(fakeEc, fakeTime, settleDelay: TimeSpan.Zero);

        daemon.UpdateRules(
            new Dictionary<ThermalMode, ModeLedRule>
            {
                [ThermalMode.Balanced] = new(3, ModeLedEffect.Static, 0),
                [ThermalMode.Turbo] = new(7, ModeLedEffect.Breathing, 2),
            },
            restoreStockOnExit: false);

        var observedModes = new List<ThermalMode>();
        daemon.ExternalModeObserved += mode => observedModes.Add(mode);

        // App-driven ApplyForModeAsync must NOT fire ExternalModeObserved.
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        Assert.Empty(observedModes);

        // Unchanged poll does not fire.
        Assert.True((await daemon.PollOnceAsync()).IsOk);
        Assert.Empty(observedModes);

        // Simulated physical Mode button press shifts EC 0x0554 -> Turbo.
        fakeEc.CurrentEcMode = ThermalMode.Turbo;
        Assert.True((await daemon.PollOnceAsync()).IsOk);
        Assert.Equal([ThermalMode.Turbo], observedModes);

        // App-initiated transition reserved via BeginAppModeTransition must NOT fire ExternalModeObserved,
        // and OnSystemSuspending pauses PollOnceAsync EC reads until OnSystemResumed.
        daemon.BeginAppModeTransition(ThermalMode.Performance);
        fakeEc.CurrentEcMode = ThermalMode.Performance;
        Assert.True((await daemon.PollOnceAsync()).IsOk);
        Assert.Equal([ThermalMode.Turbo], observedModes);

        daemon.OnSystemSuspending();
        int readsAtSuspend = fakeEc.ReadModeCount;
        fakeEc.CurrentEcMode = ThermalMode.Quiet;
        HardwareResult suspendPoll = await daemon.PollOnceAsync();
        Assert.False(suspendPoll.IsOk);
        Assert.Equal(readsAtSuspend, fakeEc.ReadModeCount);

        daemon.OnSystemResumed();
        Assert.True((await daemon.PollOnceAsync()).IsOk);
        Assert.Equal([ThermalMode.Turbo, ThermalMode.Quiet], observedModes);
    }

    [Fact]
    public async Task ApplyForModeAsync_StockRules_SendNoFlash_ButYieldForTheFirmwaresOwnFlash()
    {
        var fakeEc = new FakeIt5570EcClient();
        using var daemon = new ModeLedDaemon(fakeEc, new FakeTimeProvider());
        daemon.UpdateRules(AppConfig.CreateDefaultModeLedRules(), restoreStockOnExit: false);
        var yields = new List<TimeSpan>();
        daemon.HardwareFlashTriggered += yields.Add;

        // Startup, then a config save in the same mode: the LED already shows the stock preset.
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        Assert.Empty(fakeEc.SnapshotSequences());
        Assert.Empty(yields);

        // A mode change: the EC wrote the new stock preset, and flashed, by itself.
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Performance, waitSettleDelay: false)).IsOk);
        Assert.Empty(fakeEc.SnapshotSequences());
        Assert.Equal(IModeLedDaemon.DefaultRgbYieldDuration, Assert.Single(yields));
    }

    [Fact]
    public async Task ApplyForModeAsync_CustomPreset_IsSentEachTime_AndUndoneOnceWhenTheRuleGoesBackToStock()
    {
        var fakeEc = new FakeIt5570EcClient();
        using var daemon = new ModeLedDaemon(fakeEc, new FakeTimeProvider());
        Dictionary<ThermalMode, ModeLedRule> rules = AppConfig.CreateDefaultModeLedRules();
        rules[ThermalMode.Balanced] = new ModeLedRule(7, ModeLedEffect.Static, 0);
        daemon.UpdateRules(rules, restoreStockOnExit: false);

        // A custom colour always needs 0xCD: the firmware may have put its stock preset back.
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        IReadOnlyList<(IReadOnlyList<SmbusStep> Steps, bool WaitQuietWindow)> sequences = fakeEc.SnapshotSequences();
        Assert.Equal(4, sequences.Count);
        AssertBlockWrite(sequences[0].Steps[1], 0x03, [7]);
        AssertWriteByte(sequences[0].Steps[3], 0x01, 0xCD);
        AssertWriteByte(sequences[1].Steps[3], 0x01, (byte)ModeLedEffect.Static);
        fakeEc.ClearSequences();

        // Back to the stock colour: one preset write puts cyan back, then nothing more.
        rules[ThermalMode.Balanced] = new ModeLedRule(ThermalModeMap.ToStockLedCode(ThermalMode.Balanced), ModeLedEffect.Static, 0);
        daemon.UpdateRules(rules, restoreStockOnExit: false);
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        sequences = fakeEc.SnapshotSequences();
        Assert.Equal(2, sequences.Count);
        AssertBlockWrite(sequences[0].Steps[1], 0x03, [3]);
        AssertWriteByte(sequences[0].Steps[3], 0x01, 0xCD);
        fakeEc.ClearSequences();

        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        Assert.Empty(fakeEc.SnapshotSequences());
    }

    [Fact]
    public async Task ApplyForModeAsync_EffectOnTheStockColour_SendsOnlyTheFlashFreeEffect_AndStopsItOnce()
    {
        var fakeEc = new FakeIt5570EcClient();
        using var daemon = new ModeLedDaemon(fakeEc, new FakeTimeProvider());
        Dictionary<ThermalMode, ModeLedRule> rules = AppConfig.CreateDefaultModeLedRules();
        rules[ThermalMode.Balanced] = new ModeLedRule(3, ModeLedEffect.Breathing, 2);
        daemon.UpdateRules(rules, restoreStockOnExit: false);

        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        (IReadOnlyList<SmbusStep> Steps, bool _) only = Assert.Single(fakeEc.SnapshotSequences());
        AssertBlockWrite(only.Steps[1], 0x03, [0x01, 2]);
        AssertWriteByte(only.Steps[3], 0x01, (byte)ModeLedEffect.Breathing);
        fakeEc.ClearSequences();

        // Quiet is stock and static. Whether the mode change stopped the breathing isn't known, so stop it.
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Quiet, waitSettleDelay: false)).IsOk);
        only = Assert.Single(fakeEc.SnapshotSequences());
        AssertWriteByte(only.Steps[3], 0x01, (byte)ModeLedEffect.Static);
        fakeEc.ClearSequences();

        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Eco, waitSettleDelay: false)).IsOk);
        Assert.Empty(fakeEc.SnapshotSequences());
    }

    [Fact]
    public async Task ApplyForModeAsync_CustomColour_IsSentWithoutAPreset_EveryTime()
    {
        var fakeEc = new FakeIt5570EcClient();
        var fakeTime = new FakeTimeProvider();
        using var daemon = new ModeLedDaemon(fakeEc, fakeTime);
        Dictionary<ThermalMode, ModeLedRule> rules = AppConfig.CreateDefaultModeLedRules();
        rules[ThermalMode.Balanced] = new ModeLedRule(3, ModeLedEffect.Static, 0, new RgbColor(0xFF, 0x40, 0x00), 70, ModeLedSource.CustomColor);
        daemon.UpdateRules(rules, restoreStockOnExit: false);
        var yields = new List<TimeSpan>();
        daemon.HardwareFlashTriggered += yields.Add;

        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        Assert.Equal(2, fakeEc.SnapshotSequences().Count);

        IReadOnlyList<(IReadOnlyList<SmbusStep> Steps, bool WaitQuietWindow)> sequences = fakeEc.SnapshotSequences();
        foreach ((IReadOnlyList<SmbusStep> steps, bool waitQuiet) in sequences)
        {
            Assert.True(waitQuiet);
            Assert.Equal(6, steps.Count);
            AssertWriteWord(steps[0], 0x00, 0xF281);
            AssertBlockWrite(steps[1], 0x03, [0xFF, 0x40, 0x00]);
            AssertWriteWord(steps[2], 0x00, 0xF881);
            AssertBlockWrite(steps[3], 0x03, [70]);
            AssertWriteWord(steps[4], 0x00, 0xE080);
            AssertWriteByte(steps[5], 0x01, 0xA0);
        }

        // What the LED showed at startup isn't known, and a flash may have been playing: written once more
        // when it would be over, then only on each apply.
        fakeTime.Advance(TimeSpan.FromMilliseconds(1990));
        Assert.Equal(2, fakeEc.SnapshotSequences().Count);
        fakeTime.Advance(TimeSpan.FromMilliseconds(10));
        await daemon.DeferredWriteTask;
        Assert.Equal(3, fakeEc.SnapshotSequences().Count);
        fakeTime.Advance(TimeSpan.FromSeconds(5));
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        fakeTime.Advance(TimeSpan.FromSeconds(5));
        await daemon.DeferredWriteTask;
        Assert.Equal(4, fakeEc.SnapshotSequences().Count);

        // No 0xCD was sent and the mode didn't change, so nothing flashed.
        Assert.Empty(yields);
    }

    [Fact]
    public async Task ApplyForModeAsync_CustomColour_WhenTheAppSetsTheMode_EvenTheSameOne_WaitsForTheFlash()
    {
        var fakeEc = new FakeIt5570EcClient();
        var fakeTime = new FakeTimeProvider();
        using var daemon = new ModeLedDaemon(fakeEc, fakeTime);
        Dictionary<ThermalMode, ModeLedRule> rules = AppConfig.CreateDefaultModeLedRules();
        rules[ThermalMode.Balanced] = new ModeLedRule(3, ModeLedEffect.Static, 0, new RgbColor(0x10, 0x20, 0x30), 100, ModeLedSource.CustomColor);
        daemon.UpdateRules(rules, restoreStockOnExit: false);

        // Setting the thermal mode makes the EC flash its preset, even at startup and even to the same mode
        // (seen on camera), so a colour written right away would be lost.
        for (int round = 0; round < 2; round++)
        {
            fakeEc.ClearSequences();
            daemon.BeginAppModeTransition(ThermalMode.Balanced);
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            fakeTime.Advance(FirmwareFlash - TimeSpan.FromMilliseconds(10));
            Assert.Empty(fakeEc.SnapshotSequences());
            fakeTime.Advance(TimeSpan.FromMilliseconds(10));
            await daemon.DeferredWriteTask;
            (IReadOnlyList<SmbusStep> steps, bool _) = Assert.Single(fakeEc.SnapshotSequences());
            AssertBlockWrite(steps[1], 0x03, [0x10, 0x20, 0x30]);
            fakeTime.Advance(TimeSpan.FromSeconds(3));
        }

        // A rule edit sets no mode, so it's written at once.
        fakeEc.ClearSequences();
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        Assert.Single(fakeEc.SnapshotSequences());
    }

    [Fact]
    public async Task PollOnceAsync_CustomColour_IsReappliedAfterTheEcsOwnPresetOnAModeChange()
    {
        var fakeEc = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Balanced };
        var fakeTime = new FakeTimeProvider();
        using var daemon = new ModeLedDaemon(fakeEc, fakeTime);
        Dictionary<ThermalMode, ModeLedRule> rules = AppConfig.CreateDefaultModeLedRules();
        rules[ThermalMode.Turbo] = new ModeLedRule(5, ModeLedEffect.Breathing, 3, new RgbColor(0x00, 0x20, 0xFF), 100, ModeLedSource.CustomColor);
        daemon.UpdateRules(rules, restoreStockOnExit: false);
        var yields = new List<TimeSpan>();
        daemon.HardwareFlashTriggered += yields.Add;

        // Startup applies the current mode (stock Balanced: nothing to send), then polling starts.
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        Assert.True((await daemon.PollOnceAsync()).IsOk);
        Assert.Empty(fakeEc.SnapshotSequences());

        fakeTime.Advance(TimeSpan.FromSeconds(3));

        // The Mode key switched to Turbo; the EC wrote Turbo's stock preset (with its flash) by itself. That
        // flash ends by putting the preset back, so the colour waits until 2 s after the change was seen.
        fakeEc.CurrentEcMode = ThermalMode.Turbo;
        Task<HardwareResult> poll = daemon.PollOnceAsync();
        fakeTime.Advance(IModeLedDaemon.DefaultSettleDelay);
        Assert.True((await poll).IsOk);
        Assert.Equal(IModeLedDaemon.DefaultRgbYieldDuration, Assert.Single(yields));
        fakeTime.Advance(FirmwareFlash - IModeLedDaemon.DefaultSettleDelay - TimeSpan.FromMilliseconds(10));
        Assert.Empty(fakeEc.SnapshotSequences());
        fakeTime.Advance(TimeSpan.FromMilliseconds(10));
        await daemon.DeferredWriteTask;

        (IReadOnlyList<SmbusStep> steps, bool _) = Assert.Single(fakeEc.SnapshotSequences());
        Assert.Equal(8, steps.Count);
        AssertWriteWord(steps[0], 0x00, 0xF281);
        AssertBlockWrite(steps[1], 0x03, [0x00, 0x20, 0xFF]);
        AssertWriteWord(steps[2], 0x00, 0xF881);
        AssertBlockWrite(steps[3], 0x03, [100]);
        AssertWriteWord(steps[4], 0x00, 0xFD81);
        AssertBlockWrite(steps[5], 0x03, [0x01, 3]);
        AssertWriteWord(steps[6], 0x00, 0xE080);
        AssertWriteByte(steps[7], 0x01, 0xA1);
        Assert.Single(yields);
        fakeEc.ClearSequences();

        // Back to Balanced (stock, static): the EC's preset already shows cyan; only the breathing is stopped.
        fakeEc.CurrentEcMode = ThermalMode.Balanced;
        poll = daemon.PollOnceAsync();
        fakeTime.Advance(IModeLedDaemon.DefaultSettleDelay);
        Assert.True((await poll).IsOk);
        (steps, _) = Assert.Single(fakeEc.SnapshotSequences());
        AssertWriteWord(steps[0], 0x00, 0xFD81);
        AssertWriteByte(steps[3], 0x01, (byte)ModeLedEffect.Static);
    }

    [Fact]
    public async Task ApplyForModeAsync_FromCustomColourBackToThePreset_SendsThePresetOnce()
    {
        var fakeEc = new FakeIt5570EcClient();
        using var daemon = new ModeLedDaemon(fakeEc, new FakeTimeProvider());
        Dictionary<ThermalMode, ModeLedRule> rules = AppConfig.CreateDefaultModeLedRules();
        rules[ThermalMode.Balanced] = new ModeLedRule(3, ModeLedEffect.Static, 0, new RgbColor(0x80, 0x00, 0x80), 40, ModeLedSource.CustomColor);
        daemon.UpdateRules(rules, restoreStockOnExit: false);
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        fakeEc.ClearSequences();

        var yields = new List<TimeSpan>();
        daemon.HardwareFlashTriggered += yields.Add;

        // The stock cyan is a preset, and only 0xCD puts a preset colour back over a custom one.
        rules[ThermalMode.Balanced] = new ModeLedRule(3, ModeLedEffect.Static, 0);
        daemon.UpdateRules(rules, restoreStockOnExit: false);
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        IReadOnlyList<(IReadOnlyList<SmbusStep> Steps, bool WaitQuietWindow)> sequences = fakeEc.SnapshotSequences();
        Assert.Equal(2, sequences.Count);
        AssertBlockWrite(sequences[0].Steps[1], 0x03, [3]);
        AssertWriteByte(sequences[0].Steps[3], 0x01, 0xCD);
        AssertWriteByte(sequences[1].Steps[3], 0x01, (byte)ModeLedEffect.Static);
        Assert.Single(yields);
        fakeEc.ClearSequences();

        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        Assert.Empty(fakeEc.SnapshotSequences());
    }

    [Fact]
    public async Task ApplyForModeAsync_CustomColourFailure_LeavesTheModeUnhandled_SoTheNextPollRetries()
    {
        var fakeEc = new FakeIt5570EcClient
        {
            CurrentEcMode = ThermalMode.Balanced,
            NextSequenceResult = HardwareResult.Fail(HardwareStatus.BusError, "NAK"),
        };
        var fakeTime = new FakeTimeProvider();
        using var daemon = new ModeLedDaemon(fakeEc, fakeTime);
        Dictionary<ThermalMode, ModeLedRule> rules = AppConfig.CreateDefaultModeLedRules();
        rules[ThermalMode.Turbo] = new ModeLedRule(5, ModeLedEffect.Static, 0, new RgbColor(0xFF, 0, 0), 100, ModeLedSource.CustomColor);
        daemon.UpdateRules(rules, restoreStockOnExit: false);
        Assert.True((await daemon.PollOnceAsync()).IsOk);

        fakeEc.CurrentEcMode = ThermalMode.Turbo;
        Task<HardwareResult> poll = daemon.PollOnceAsync();
        fakeTime.Advance(IModeLedDaemon.DefaultSettleDelay);
        Assert.Equal(HardwareStatus.BusError, (await poll).Status);

        fakeEc.NextSequenceResult = HardwareResult.Ok();
        fakeEc.ClearSequences();
        poll = daemon.PollOnceAsync();
        fakeTime.Advance(IModeLedDaemon.DefaultSettleDelay);
        Assert.True((await poll).IsOk);
        (IReadOnlyList<SmbusStep> steps, bool _) = Assert.Single(fakeEc.SnapshotSequences());
        AssertWriteWord(steps[0], 0x00, 0xF281);
    }

    private static readonly TimeSpan FirmwareFlash = TimeSpan.FromSeconds(2);

    private static (ModeLedDaemon Daemon, FakeIt5570EcClient Ec, FakeTimeProvider Time, Dictionary<ThermalMode, ModeLedRule> Rules) KnownStateRig()
    {
        // Startup applied stock Balanced and any flash it may have caused is long over.
        var fakeEc = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Balanced };
        var fakeTime = new FakeTimeProvider();
        var daemon = new ModeLedDaemon(fakeEc, fakeTime);
        Dictionary<ThermalMode, ModeLedRule> rules = AppConfig.CreateDefaultModeLedRules();
        daemon.UpdateRules(rules, restoreStockOnExit: false);
        Assert.True(daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false).GetAwaiter().GetResult().IsOk);
        Assert.True(daemon.PollOnceAsync().GetAwaiter().GetResult().IsOk);
        fakeTime.Advance(TimeSpan.FromSeconds(3));
        Assert.Empty(fakeEc.SnapshotSequences());
        return (daemon, fakeEc, fakeTime, rules);
    }

    private static int ColourWrites(FakeIt5570EcClient ec) =>
        ec.SnapshotSequences().Count(s => s.Steps[0].WordOrByte == 0xF281);

    [Fact]
    public async Task CustomColour_WaitingForTheFlash_FailedWriteIsRetried()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, Dictionary<ThermalMode, ModeLedRule> rules) = KnownStateRig();
        using (daemon)
        {
            rules[ThermalMode.Turbo] = new ModeLedRule(5, CustomColor: new RgbColor(0xFF, 0, 0), Source: ModeLedSource.CustomColor);
            daemon.UpdateRules(rules, restoreStockOnExit: false);
            int attempts = 0;
            ec.SequenceHandler = (_, _) => ++attempts == 1 ? HardwareResult.Fail(HardwareStatus.BusError, "NAK") : HardwareResult.Ok();

            daemon.BeginAppModeTransition(ThermalMode.Turbo);
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: false)).IsOk);
            Assert.Equal(0, ColourWrites(ec));

            // The write resumes on the thread pool, so time moves in small steps until the retry lands.
            time.Advance(FirmwareFlash);
            Assert.True(SpinWait.SpinUntil(() => ColourWrites(ec) == 1, TimeSpan.FromSeconds(5)));
            long failedAt = time.GetTimestamp();
            for (int step = 0; step < 100 && ColourWrites(ec) < 2; step++)
            {
                time.Advance(TimeSpan.FromMilliseconds(50));
                SpinWait.SpinUntil(() => ColourWrites(ec) == 2, TimeSpan.FromMilliseconds(20));
            }

            await daemon.DeferredWriteTask;
            Assert.Equal(2, ColourWrites(ec));
            Assert.True(time.GetElapsedTime(failedAt) >= TimeSpan.FromMilliseconds(500), "The retry waits 500 ms.");

            time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(2, ColourWrites(ec));
        }
    }

    [Fact]
    public async Task CustomColour_RightAfterAPresetOfOurs_WaitsForThatFlashToEnd()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, Dictionary<ThermalMode, ModeLedRule> rules) = KnownStateRig();
        using (daemon)
        {
            rules[ThermalMode.Balanced] = new ModeLedRule(7);
            daemon.UpdateRules(rules, restoreStockOnExit: false);
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            Assert.True(SentPreset(ec));
            ec.ClearSequences();
            time.Advance(TimeSpan.FromMilliseconds(500));

            rules[ThermalMode.Balanced] = new ModeLedRule(7, CustomColor: new RgbColor(0, 0xFF, 0), Source: ModeLedSource.CustomColor);
            daemon.UpdateRules(rules, restoreStockOnExit: false);
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            time.Advance(TimeSpan.FromMilliseconds(1490));
            Assert.Empty(ec.SnapshotSequences());
            time.Advance(TimeSpan.FromMilliseconds(10));
            await daemon.DeferredWriteTask;
            Assert.Equal(1, ColourWrites(ec));
        }
    }

    [Fact]
    public async Task CustomColour_WaitingForTheFlash_IsDroppedWhenTheModeChangesAgain()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, Dictionary<ThermalMode, ModeLedRule> rules) = KnownStateRig();
        using (daemon)
        {
            rules[ThermalMode.Turbo] = new ModeLedRule(5, CustomColor: new RgbColor(0xFF, 0, 0), Source: ModeLedSource.CustomColor);
            daemon.UpdateRules(rules, restoreStockOnExit: false);

            ec.CurrentEcMode = ThermalMode.Turbo;
            Task<HardwareResult> poll = daemon.PollOnceAsync();
            time.Advance(IModeLedDaemon.DefaultSettleDelay);
            Assert.True((await poll).IsOk);
            Task pending = daemon.DeferredWriteTask;
            Assert.False(pending.IsCompleted);

            // Back to Balanced before Turbo's flash is over: the red is for the wrong mode now.
            time.Advance(TimeSpan.FromMilliseconds(800));
            daemon.BeginAppModeTransition(ThermalMode.Balanced);
            ec.CurrentEcMode = ThermalMode.Balanced;
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            time.Advance(TimeSpan.FromSeconds(5));
            await pending;
            Assert.Equal(0, ColourWrites(ec));
        }
    }

    [Fact]
    public async Task CustomColour_WaitingForTheFlash_IsDroppedWhenTheRuleChanges()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, Dictionary<ThermalMode, ModeLedRule> rules) = KnownStateRig();
        using (daemon)
        {
            rules[ThermalMode.Turbo] = new ModeLedRule(5, CustomColor: new RgbColor(0xFF, 0, 0), Source: ModeLedSource.CustomColor);
            daemon.UpdateRules(rules, restoreStockOnExit: false);
            daemon.BeginAppModeTransition(ThermalMode.Turbo);
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: false)).IsOk);
            Task pending = daemon.DeferredWriteTask;

            // Turbo goes back to its stock preset while the EC's flash is still restoring it: nothing to send.
            rules[ThermalMode.Turbo] = new ModeLedRule(ThermalModeMap.ToStockLedCode(ThermalMode.Turbo));
            daemon.UpdateRules(rules, restoreStockOnExit: false);
            time.Advance(TimeSpan.FromMilliseconds(400));
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: false)).IsOk);
            time.Advance(TimeSpan.FromSeconds(5));
            await pending;
            Assert.Empty(ec.SnapshotSequences());
        }
    }

    private static readonly RgbColor CycleRed = new(0xFF, 0, 0);
    private static readonly RgbColor CycleBlue = new(0, 0, 0xFF);

    private static ModeLedRule CycleRule(bool fade, byte brightness = 50, int timePerColorMs = 1000) =>
        new(
            PresetCode: 3,
            CustomBrightness: brightness,
            Source: ModeLedSource.ColorCycle,
            CycleColors: [CycleRed, CycleBlue],
            CycleTimePerColorMs: timePerColorMs,
            CycleFade: fade);

    private static (ModeLedDaemon Daemon, FakeIt5570EcClient Ec, FakeTimeProvider Time, Dictionary<ThermalMode, ModeLedRule> Rules) CycleRig(
        ModeLedRule balancedRule)
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient fakeEc, FakeTimeProvider fakeTime, Dictionary<ThermalMode, ModeLedRule> rules) = KnownStateRig();
        rules[ThermalMode.Balanced] = balancedRule;
        daemon.UpdateRules(rules, restoreStockOnExit: false);
        return (daemon, fakeEc, fakeTime, rules);
    }

    private static List<RgbColor> CycleFrames(FakeIt5570EcClient ec) =>
        ec.SnapshotSequences()
            .Where(s => !s.WaitQuietWindow && s.Steps.Count == 4 && s.Steps[0].WordOrByte == 0xF281)
            .Select(s => new RgbColor(s.Steps[1].BlockData![0], s.Steps[1].BlockData![1], s.Steps[1].BlockData![2]))
            .ToList();

    private static bool SentPreset(FakeIt5570EcClient ec) =>
        ec.SnapshotSequences().Any(s => s.Steps.Any(step => step.Kind == SmbusStepKind.WriteByte && step.WordOrByte == 0xCD));

    [Fact]
    public async Task ColorCycle_StartsWithBrightnessAndTheFirstColour_ThenWritesAFrameOnlyWhenTheColourChanges()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, _) = CycleRig(CycleRule(fade: false));
        using (daemon)
        {
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);

            (IReadOnlyList<SmbusStep> start, bool startWaitsQuiet) = Assert.Single(ec.SnapshotSequences());
            Assert.True(startWaitsQuiet);
            AssertWriteWord(start[0], 0x00, 0xF281);
            AssertBlockWrite(start[1], 0x03, [0xFF, 0, 0]);
            AssertBlockWrite(start[3], 0x03, [50]);
            AssertWriteByte(start[5], 0x01, 0xA0);

            // Step mode: red holds for a second, so 15 frame ticks write nothing.
            time.Advance(TimeSpan.FromMilliseconds(990));
            Assert.Single(ec.SnapshotSequences());

            time.Advance(TimeSpan.FromMilliseconds(80));
            Assert.Equal([CycleBlue], CycleFrames(ec));

            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal([CycleBlue, CycleRed], CycleFrames(ec));
            Assert.False(SentPreset(ec));
        }
    }

    [Fact]
    public async Task ColorCycle_Fade_WritesAboutFifteenFramesASecond()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, _) = CycleRig(CycleRule(fade: true, timePerColorMs: 2000));
        using (daemon)
        {
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            time.Advance(TimeSpan.FromSeconds(1));

            List<RgbColor> frames = CycleFrames(ec);
            Assert.InRange(frames.Count, 14, 16);
            Assert.All(frames, f => Assert.Equal(0, f.G));
            Assert.True(frames[^1].B > frames[0].B, "The fade moves from red towards blue.");
        }
    }

    [Fact]
    public async Task ColorCycle_ReappliedUnchanged_RefreshesBrightnessAndKeepsItsTiming()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, _) = CycleRig(CycleRule(fade: false));
        using (daemon)
        {
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            time.Advance(TimeSpan.FromMilliseconds(1500));
            ec.ClearSequences();

            // A config save re-applies the mode: brightness and the colour showing now, no restart from red.
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            (IReadOnlyList<SmbusStep> refresh, _) = Assert.Single(ec.SnapshotSequences());
            AssertBlockWrite(refresh[1], 0x03, [0, 0, 0xFF]);
            AssertBlockWrite(refresh[3], 0x03, [50]);

            time.Advance(TimeSpan.FromMilliseconds(560));
            Assert.Equal([CycleRed], CycleFrames(ec));
        }
    }

    [Fact]
    public async Task ColorCycle_SwitchedToThePresetInTheSameMode_StopsAndPutsThePresetBack()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, Dictionary<ThermalMode, ModeLedRule> rules) =
            CycleRig(CycleRule(fade: true));
        using (daemon)
        {
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            time.Advance(TimeSpan.FromMilliseconds(300));
            ec.ClearSequences();

            rules[ThermalMode.Balanced] = rules[ThermalMode.Balanced] with { Source = ModeLedSource.Preset };
            daemon.UpdateRules(rules, restoreStockOnExit: false);
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            Assert.True(SentPreset(ec));
            ec.ClearSequences();

            time.Advance(TimeSpan.FromSeconds(3));
            Assert.Empty(ec.SnapshotSequences());
        }
    }

    [Fact]
    public async Task ColorCycle_AppModeChange_StopsBeforeTheEcsPreset_SoAStockModeNeedsNoExtraFlash()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, _) = CycleRig(CycleRule(fade: true));
        using (daemon)
        {
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            time.Advance(TimeSpan.FromMilliseconds(300));

            daemon.BeginAppModeTransition(ThermalMode.Turbo);
            ec.ClearSequences();
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Empty(ec.SnapshotSequences());

            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: false)).IsOk);
            Assert.Empty(ec.SnapshotSequences());
        }
    }

    [Fact]
    public async Task ColorCycle_ModeChangeSeenByPolling_StopsTheFrames_AndLeavesTheEcsPreset()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, _) = CycleRig(CycleRule(fade: true));
        using (daemon)
        {
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            time.Advance(TimeSpan.FromMilliseconds(300));

            // Acer's own service switched to Turbo. Frames went on until the poll saw it, but the EC's flash ends
            // by putting Turbo's preset back over them, so no 0xCD of ours (and no second flash) is needed.
            ec.CurrentEcMode = ThermalMode.Turbo;
            Task<HardwareResult> poll = daemon.PollOnceAsync();
            ec.ClearSequences();
            time.Advance(IModeLedDaemon.DefaultSettleDelay);
            Assert.True((await poll).IsOk);
            time.Advance(TimeSpan.FromSeconds(3));
            await daemon.DeferredWriteTask;

            Assert.Empty(ec.SnapshotSequences());
        }
    }

    [Fact]
    public async Task ColorCycle_AfterAModeChange_StartsOnlyOnceTheEcsFlashIsOver()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, Dictionary<ThermalMode, ModeLedRule> rules) =
            CycleRig(new ModeLedRule(ThermalModeMap.ToStockLedCode(ThermalMode.Balanced)));
        using (daemon)
        {
            rules[ThermalMode.Turbo] = CycleRule(fade: false);
            daemon.UpdateRules(rules, restoreStockOnExit: false);

            daemon.BeginAppModeTransition(ThermalMode.Turbo);
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: false)).IsOk);
            time.Advance(FirmwareFlash - TimeSpan.FromMilliseconds(10));
            Assert.Empty(ec.SnapshotSequences());

            time.Advance(TimeSpan.FromMilliseconds(10));
            await daemon.DeferredWriteTask;
            (IReadOnlyList<SmbusStep> start, bool _) = Assert.Single(ec.SnapshotSequences());
            AssertBlockWrite(start[1], 0x03, [0xFF, 0, 0]);
            AssertBlockWrite(start[3], 0x03, [50]);

            // The cycle runs from its start, not from the mode change.
            time.Advance(TimeSpan.FromMilliseconds(1070));
            Assert.Equal([CycleBlue], CycleFrames(ec));
        }
    }

    [Fact]
    public async Task ColorCycle_AppSetsTheSameMode_StopsBeforeTheFlash_AndStartsAgainOnceItIsOver()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, _) = CycleRig(CycleRule(fade: true));
        using (daemon)
        {
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            time.Advance(TimeSpan.FromMilliseconds(300));
            Assert.NotEmpty(CycleFrames(ec));

            // A scenario re-applies Balanced: the EC flashes anyway, so no frame may go out until it's over.
            daemon.BeginAppModeTransition(ThermalMode.Balanced);
            ec.ClearSequences();
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            time.Advance(FirmwareFlash - TimeSpan.FromMilliseconds(10));
            Assert.Empty(ec.SnapshotSequences());

            time.Advance(TimeSpan.FromMilliseconds(10));
            await daemon.DeferredWriteTask;
            (IReadOnlyList<SmbusStep> start, bool _) = Assert.Single(ec.SnapshotSequences());
            AssertBlockWrite(start[1], 0x03, [0xFF, 0, 0]);
            AssertBlockWrite(start[3], 0x03, [50]);
            time.Advance(TimeSpan.FromMilliseconds(300));
            Assert.NotEmpty(CycleFrames(ec));
        }
    }

    [Fact]
    public async Task ColorCycle_StoppedForAModeSetThatNoApplyFollows_StartsAgainOnlyIfTheEcKeptTheMode()
    {
        foreach (bool modeSetWorked in new[] { false, true })
        {
            (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, _) = CycleRig(CycleRule(fade: true));
            using (daemon)
            {
                Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
                time.Advance(TimeSpan.FromMilliseconds(300));

                // The app starts a switch to Turbo, then either the WMI call fails (the EC stays on Balanced)
                // or it works but the LED apply hasn't come yet.
                daemon.BeginAppModeTransition(ThermalMode.Turbo);
                if (modeSetWorked)
                {
                    ec.CurrentEcMode = ThermalMode.Turbo;
                }

                ec.ClearSequences();
                time.Advance(FirmwareFlash - TimeSpan.FromMilliseconds(10));
                Assert.Empty(ec.SnapshotSequences());
                time.Advance(TimeSpan.FromMilliseconds(10));
                await daemon.DeferredWriteTask;
                time.Advance(TimeSpan.FromMilliseconds(300));

                if (modeSetWorked)
                {
                    // Balanced's cycle must not paint over Turbo's preset.
                    Assert.Empty(ec.SnapshotSequences());
                }
                else
                {
                    AssertBlockWrite(ec.SnapshotSequences()[0].Steps[1], 0x03, [0xFF, 0, 0]);
                    Assert.NotEmpty(CycleFrames(ec));
                }
            }
        }
    }

    [Fact]
    public async Task ColorCycle_ModeKeyPress_StopsAtOnce_AndStartsAgainIfTheModeStays()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, _) = CycleRig(CycleRule(fade: true));
        using (daemon)
        {
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            time.Advance(TimeSpan.FromMilliseconds(300));
            Assert.NotEmpty(CycleFrames(ec));

            // Acer's agent may set the next mode (and the EC flash) about 450 ms after the press, before a poll
            // could see it, so no frame may go out from the press on.
            daemon.OnModeKeyPressed();
            ec.ClearSequences();
            time.Advance(PresetFlash.AfterModeKeyPress - TimeSpan.FromMilliseconds(10));
            Assert.Empty(ec.SnapshotSequences());

            // Nothing changed the mode, so the cycle comes back once the press's hold is over.
            time.Advance(TimeSpan.FromMilliseconds(10));
            await daemon.DeferredWriteTask;
            time.Advance(TimeSpan.FromMilliseconds(300));
            AssertBlockWrite(ec.SnapshotSequences()[0].Steps[1], 0x03, [0xFF, 0, 0]);
            Assert.NotEmpty(CycleFrames(ec));
        }
    }

    [Fact]
    public async Task ColorCycle_ModeKeyPressThatChangesTheMode_DoesNotStartTheOldCycleAgain()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, _) = CycleRig(CycleRule(fade: true));
        using (daemon)
        {
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            time.Advance(TimeSpan.FromMilliseconds(300));

            daemon.OnModeKeyPressed();
            ec.CurrentEcMode = ThermalMode.Turbo;
            ec.ClearSequences();
            time.Advance(PresetFlash.AfterModeKeyPress);
            await daemon.DeferredWriteTask;
            time.Advance(TimeSpan.FromMilliseconds(300));

            // Balanced's cycle must not paint over Turbo's preset; Turbo's own apply handles the LED.
            Assert.Empty(ec.SnapshotSequences());
        }
    }

    [Fact]
    public async Task ColorCycle_FailedFrame_IsSkipped_AndTheSharedBackoffHoldsTheNextOnes()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, _) = CycleRig(CycleRule(fade: true, timePerColorMs: 2000));
        using (daemon)
        {
            Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
            ec.ClearSequences();

            ec.NextSequenceResult = HardwareResult.Fail(HardwareStatus.BusError, "collision");
            ec.ConsecutiveBusErrors = 3;
            time.Advance(TimeSpan.FromMilliseconds(70));
            Assert.Single(CycleFrames(ec));

            // 3 errors in a row: 200 ms backoff, so the next two ticks write nothing.
            time.Advance(TimeSpan.FromMilliseconds(132));
            Assert.Single(CycleFrames(ec));

            // The failed frame was at 66 ms, so the tick at 264 ms is still held and the one at 330 ms writes.
            ec.NextSequenceResult = HardwareResult.Ok();
            ec.ConsecutiveBusErrors = 0;
            time.Advance(TimeSpan.FromMilliseconds(70));
            Assert.Single(CycleFrames(ec));
            time.Advance(TimeSpan.FromMilliseconds(70));
            Assert.Equal(2, CycleFrames(ec).Count);
        }
    }

    [Fact]
    public async Task ColorCycle_OnExit_LeavesTheFirstColour_OrTheStockPresetWhenRestoring()
    {
        (ModeLedDaemon daemon, FakeIt5570EcClient ec, FakeTimeProvider time, Dictionary<ThermalMode, ModeLedRule> rules) =
            CycleRig(CycleRule(fade: true));
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        time.Advance(TimeSpan.FromMilliseconds(500));
        ec.ClearSequences();
        daemon.Dispose();
        Assert.Equal([CycleRed], CycleFrames(ec));
        Assert.False(SentPreset(ec));

        (daemon, ec, time, rules) = CycleRig(CycleRule(fade: true));
        daemon.UpdateRules(rules, restoreStockOnExit: true);
        Assert.True((await daemon.ApplyForModeAsync(ThermalMode.Balanced, waitSettleDelay: false)).IsOk);
        time.Advance(TimeSpan.FromMilliseconds(500));
        ec.ClearSequences();
        daemon.Dispose();
        Assert.Empty(CycleFrames(ec));
        Assert.True(SentPreset(ec));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Empty(CycleFrames(ec));
    }

    private static void AssertWriteWord(SmbusStep step, byte command, ushort word)
    {
        Assert.Equal(SmbusStepKind.WriteWord, step.Kind);
        Assert.Equal(command, step.Command);
        Assert.Equal(word, step.WordOrByte);
        Assert.Null(step.BlockData);
    }

    private static void AssertWriteByte(SmbusStep step, byte command, byte value)
    {
        Assert.Equal(SmbusStepKind.WriteByte, step.Kind);
        Assert.Equal(command, step.Command);
        Assert.Equal(value, step.WordOrByte);
        Assert.Null(step.BlockData);
    }

    private static void AssertBlockWrite(SmbusStep step, byte command, byte[] expectedData)
    {
        Assert.Equal(SmbusStepKind.BlockWrite, step.Kind);
        Assert.Equal(command, step.Command);
        Assert.Equal(expectedData, step.BlockData);
    }
}
