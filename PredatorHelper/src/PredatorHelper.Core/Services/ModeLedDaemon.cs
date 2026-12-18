using System.ComponentModel;
using System.Diagnostics;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;

namespace PredatorHelper.Core.Services;

public interface IModeLedDaemon : IDisposable
{
    static readonly TimeSpan DefaultSettleDelay = TimeSpan.FromMilliseconds(200);

    // A preset this daemon writes plays the whole preset flash, so software keyboard frames stay off the EC until
    // it's over.
    static readonly TimeSpan DefaultRgbYieldDuration = PresetFlash.Duration;

    bool IsEnabled { get; }
    event Action<TimeSpan>? HardwareFlashTriggered;

    /// <summary>
    /// Raised as soon as a poll sees a thermal mode change the app didn't make (the Mode button, another program),
    /// before the settle delay. The EC is already playing its preset flash by then.
    /// </summary>
    event Action<ThermalMode>? ExternalModeObserved { add { } remove { } }

    void UpdateRules(IReadOnlyDictionary<ThermalMode, ModeLedRule> rules, bool restoreStockOnExit);
    void BeginAppModeTransition(ThermalMode mode) { }
    void OnModeKeyPressed() { }
    void OnSystemSuspending() { }
    void OnSystemResumed() { }
    Task<HardwareResult> ApplyForModeAsync(ThermalMode mode, bool waitSettleDelay, CancellationToken ct = default);
    Task<HardwareResult> PollOnceAsync(CancellationToken ct = default);
    HardwareResult RestoreStock();
}

public sealed class ModeLedDaemon : IModeLedDaemon
{
    public static readonly TimeSpan DefaultSettleDelay = IModeLedDaemon.DefaultSettleDelay;
    public static readonly TimeSpan DefaultRgbYieldDuration = IModeLedDaemon.DefaultRgbYieldDuration;
    // How often the EC mode byte is checked for a change made outside the app (Mode button, other tools).
    // 250 ms still catches a press well inside the firmware's own LED flash, with 4 wakeups a second instead of 10.
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan DefaultDisposeLockTimeout = TimeSpan.FromSeconds(5);
    private const byte PresetMask = 0x7F;

    // A preset write (opcode 0xCD, sent by the EC itself whenever the thermal mode is set, even to the mode
    // it already has) plays a flash of about 1.5 s that ends by putting the preset colour back, so a colour
    // written during it is lost. Colour writes wait this long after the flash starts.
    internal static readonly TimeSpan FirmwareFlashDuration = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DeferredWriteRetryDelay = TimeSpan.FromMilliseconds(500);
    private const int DeferredWriteAttempts = 3;

    private readonly IIt5570EcClient _ecClient;
    private readonly ModeLedController _controller;
    private readonly ModeLedCycleRunner _cycleRunner;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _settleDelay;
    private readonly TimeSpan _rgbYieldDuration;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _disposeLockTimeout;
    private readonly SemaphoreSlim _smbusLock = new(1, 1);
    private readonly object _stateSync = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private Dictionary<ThermalMode, ModeLedRule> _rules = [];
    private bool _restoreStockOnExit;
    private ThermalMode? _lastEcReadMode;
    private ThermalMode? _lastHandledMode;
    private ThermalMode? _pendingMode;
    private ThermalMode? _expectedAppMode;
    private CancellationTokenSource? _pendingSettleCts;
    private long _applyGeneration;
    private int _suspended;

    // What the Mode LED shows, as far as this daemon knows. On every mode change the EC itself writes the
    // new mode's stock preset (with its flash), and at startup or after resume the LED is assumed to show
    // the stock preset too, so a mode not seen yet counts as "stock preset". The effect state survives mode changes: whether the
    // EC's preset write stops breathing or cycling isn't known, so a non-static effect is always undone
    // explicitly (that write doesn't flash). A custom colour (page F281) lasts until the next preset write,
    // so a mode change, or any preset this daemon sends, puts the LED back on a preset. That includes
    // software cycle frames that land during the flash: its end paints the preset over them.
    private ThermalMode? _ledMode;
    private byte _ledPreset;
    private bool _ledShowsCustomColor;
    private bool _ledEffectNonStatic;

    // Timestamps of _timeProvider (0 = none): when the last known preset flash ends, and when a flash that
    // may be playing would end (the LED's state was unknown at startup or resume), so a custom colour is
    // written at once and again after that time. Also the mode the app last set and when: setting the thermal
    // mode flashes even when the mode doesn't change.
    private long _flashEndsAt;
    private long _possibleFlashEndsAt;
    private (ThermalMode Mode, long At)? _appSetMode;

    // A colour or cycle start that waits for a flash to end. Bumping the generation drops it; the task is
    // the latest one scheduled, for tests.
    private long _deferredWriteGeneration;
    private Task _deferredWrite = Task.CompletedTask;

    private ITimer? _pollTimer;
    private CancellationTokenSource? _loopCts;
    private long _loopGeneration;
    private bool _loopActive;
    private int _pollInProgress;
    private int _disposed;

    public ModeLedDaemon(
        IIt5570EcClient ecClient,
        TimeProvider? timeProvider = null,
        TimeSpan? settleDelay = null,
        TimeSpan? rgbYieldDuration = null,
        TimeSpan? pollInterval = null)
        : this(
            ecClient,
            timeProvider,
            settleDelay,
            rgbYieldDuration,
            pollInterval,
            DefaultDisposeLockTimeout)
    {
    }

    internal ModeLedDaemon(
        IIt5570EcClient ecClient,
        TimeProvider? timeProvider,
        TimeSpan? settleDelay,
        TimeSpan? rgbYieldDuration,
        TimeSpan? pollInterval,
        TimeSpan disposeLockTimeout)
    {
        ArgumentNullException.ThrowIfNull(ecClient);
        if (settleDelay.HasValue && settleDelay.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(settleDelay), "Settle delay cannot be negative.");
        }

        if (rgbYieldDuration.HasValue && rgbYieldDuration.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(rgbYieldDuration), "RGB yield duration cannot be negative.");
        }

        if (pollInterval.HasValue && pollInterval.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(pollInterval), "Poll interval must be positive.");
        }

        if (disposeLockTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(disposeLockTimeout), "Dispose lock timeout cannot be negative.");
        }

        _ecClient = ecClient;
        _controller = new ModeLedController(ecClient);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cycleRunner = new ModeLedCycleRunner(_controller, ecClient, _timeProvider);
        _settleDelay = settleDelay ?? DefaultSettleDelay;
        _rgbYieldDuration = rgbYieldDuration ?? DefaultRgbYieldDuration;
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _disposeLockTimeout = disposeLockTimeout;
    }

    public bool IsEnabled => Volatile.Read(ref _disposed) == 0 && _ecClient.IsAvailable;

    public event Action<TimeSpan>? HardwareFlashTriggered;
    public event Action<ThermalMode>? ExternalModeObserved;

    public void UpdateRules(IReadOnlyDictionary<ThermalMode, ModeLedRule> rules, bool restoreStockOnExit)
    {
        ArgumentNullException.ThrowIfNull(rules);

        var copy = new Dictionary<ThermalMode, ModeLedRule>(rules.Count);
        foreach ((ThermalMode mode, ModeLedRule? rule) in rules)
        {
            if (!Enum.IsDefined(mode))
            {
                throw new ArgumentOutOfRangeException(nameof(rules), mode, $"Unknown thermal mode '{mode}'.");
            }

            ArgumentNullException.ThrowIfNull(rule);
            copy[mode] = rule;
        }

        lock (_stateSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _rules = copy;
            _restoreStockOnExit = restoreStockOnExit;
        }
    }

    public void BeginAppModeTransition(ThermalMode mode)
    {
        if (!Enum.IsDefined(mode) || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_stateSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _expectedAppMode = mode;
            if (_pendingMode.HasValue && _pendingMode.Value != mode)
            {
                _applyGeneration++;
                CancelPendingSettleLocked();
            }

            // The EC flashes its preset on every mode set, even to the mode it already has. A colour still
            // waiting for an earlier flash would land in this one; the apply that follows plans it again.
            _deferredWriteGeneration++;
            _appSetMode = (mode, _timeProvider.GetTimestamp());
        }

        // The flash's end undoes cycle frames, and writes during the flash are best kept off the bus.
        _cycleRunner.Stop();

        // If no apply follows (the mode set failed, so nothing flashed), put the custom colour or cycle back once a
        // flash would be over, provided the EC still reports the mode the LED shows.
        RewriteCustomLedLaterIfModeStays(FirmwareFlashDuration);
    }

    /// <summary>
    /// A Mode key press. Acer's agent sets the next mode, and the EC plays its flash, about 450 ms after the press,
    /// before the EC poll can see the change, so the colour cycle stops now rather than when the poll notices. If the
    /// mode stays the same, the cycle or custom colour is written again once <see cref="PresetFlash.AfterModeKeyPress"/>
    /// is over; if it changes, the apply for the new mode takes over.
    /// </summary>
    public void OnModeKeyPressed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_stateSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            // A colour still waiting for an earlier flash would land in the one this press starts.
            _deferredWriteGeneration++;
        }

        _cycleRunner.Stop();
        RewriteCustomLedLaterIfModeStays(PresetFlash.AfterModeKeyPress);
    }

    // Puts the current mode's custom colour or cycle back after the delay, unless the EC has left that mode by then
    // or a newer write was planned.
    private void RewriteCustomLedLaterIfModeStays(TimeSpan delay)
    {
        lock (_stateSync)
        {
            if (Volatile.Read(ref _disposed) == 0 &&
                _ledMode is { } ledMode &&
                _rules.TryGetValue(ledMode, out ModeLedRule? rule) &&
                (rule.IsColorCycle || rule.IsCustomColor))
            {
                ScheduleDeferredWrite(ledMode, rule, delay, _deferredWriteGeneration, onlyIfEcShowsMode: true);
            }
        }
    }

    public void OnSystemSuspending()
    {
        Volatile.Write(ref _suspended, 1);
        CancelPendingSettle();
        _cycleRunner.Stop();
    }

    public void OnSystemResumed()
    {
        lock (_stateSync)
        {
            // What the LED shows after resume isn't known; assume the stock preset, as at startup.
            _ledMode = null;
        }

        Volatile.Write(ref _suspended, 0);
    }

    public async Task<HardwareResult> ApplyForModeAsync(
        ThermalMode mode,
        bool waitSettleDelay,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!Enum.IsDefined(mode))
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"Unknown thermal mode '{mode}'.");
        }

        if (Volatile.Read(ref _disposed) != 0 || !_ecClient.IsAvailable)
        {
            CancelPendingSettle();
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                "IT5570 EC client is not available.");
        }

        ApplyReservation? reservation;
        bool noRuleApplied;
        lock (_stateSync)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_ecClient.IsAvailable)
            {
                CancelPendingSettleLocked();
                return HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "IT5570 EC client is not available.");
            }

            reservation = ReserveApplyLocked(mode, waitSettleDelay, ct, out noRuleApplied);
        }

        if (noRuleApplied)
        {
            return HardwareResult.Ok();
        }

        return await ExecuteReservationAsync(reservation!, ct).ConfigureAwait(false);
    }

    public async Task<HardwareResult> PollOnceAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref _disposed) != 0 ||
            Volatile.Read(ref _suspended) != 0 ||
            !_ecClient.IsAvailable)
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                Volatile.Read(ref _suspended) != 0
                    ? "ModeLedDaemon is suspended."
                    : "IT5570 EC client is not available.");
        }

        ApplyReservation? reservation;
        bool noRuleApplied;
        ThermalMode? externalTransitionMode = null;

        using var acquireCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        try
        {
            await _smbusLock.WaitAsync(acquireCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                "ModeLedDaemon has been disposed.");
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0 || !_ecClient.IsAvailable)
            {
                return HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "IT5570 EC client is not available.");
            }

            HardwareResult<ThermalMode> modeResult = ReadCurrentEcModeSafe();
            if (!modeResult.IsOk)
            {
                return HardwareResult.Fail(modeResult.Status, modeResult.Message, modeResult.FirmwareCode);
            }

            ThermalMode observed = modeResult.Value;

            lock (_stateSync)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return HardwareResult.Fail(
                        HardwareStatus.Unavailable,
                        "ModeLedDaemon has been disposed.");
                }

                if (_lastEcReadMode is null && _lastHandledMode is null)
                {
                    _lastEcReadMode = observed;
                    if (_pendingMode is null)
                    {
                        _lastHandledMode = observed;
                    }

                    return HardwareResult.Ok();
                }

                if (_pendingMode.HasValue)
                {
                    if (observed == _pendingMode.Value)
                    {
                        _lastEcReadMode = observed;
                        return HardwareResult.Ok();
                    }

                    if (_lastEcReadMode.HasValue && observed == _lastEcReadMode.Value)
                    {
                        return HardwareResult.Ok();
                    }
                }
                else if (_lastHandledMode.HasValue && observed == _lastHandledMode.Value)
                {
                    _lastEcReadMode = observed;
                    return HardwareResult.Ok();
                }

                if (_expectedAppMode.HasValue && observed == _expectedAppMode.Value)
                {
                    _lastEcReadMode = observed;
                    _lastHandledMode = observed;
                    return HardwareResult.Ok();
                }

                _expectedAppMode = null;
                _lastEcReadMode = observed;
                externalTransitionMode = observed;
                reservation = ReserveApplyLocked(observed, waitSettleDelay: true, ct, out noRuleApplied);
            }
        }
        finally
        {
            _smbusLock.Release();
        }

        if (externalTransitionMode.HasValue && Volatile.Read(ref _disposed) == 0)
        {
            // The EC already wrote the new mode's preset, and its flash undoes any frame; stop sending them
            // now rather than after the settle delay.
            _cycleRunner.Stop();
            ExternalModeObserved?.Invoke(externalTransitionMode.Value);
        }

        if (noRuleApplied)
        {
            return HardwareResult.Ok();
        }

        return await ExecuteReservationAsync(reservation!, ct).ConfigureAwait(false);
    }

    public HardwareResult RestoreStock()
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            Volatile.Read(ref _suspended) != 0 ||
            !_ecClient.IsAvailable)
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                Volatile.Read(ref _suspended) != 0
                    ? "ModeLedDaemon is suspended."
                    : "IT5570 EC client is not available.");
        }

        CancelPendingSettle();

        _smbusLock.Wait();
        bool flashTriggered = false;
        HardwareResult result;
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || !_ecClient.IsAvailable)
            {
                return HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "IT5570 EC client is not available.");
            }

            _cycleRunner.Stop();
            result = RestoreStockCore(out ThermalMode? restoredMode);
            if (result.IsOk && restoredMode.HasValue)
            {
                flashTriggered = true;
                lock (_stateSync)
                {
                    _lastEcReadMode = restoredMode.Value;
                    _lastHandledMode = restoredMode.Value;
                }
            }
        }
        finally
        {
            _smbusLock.Release();
        }

        if (flashTriggered && Volatile.Read(ref _disposed) == 0)
        {
            HardwareFlashTriggered?.Invoke(_rgbYieldDuration);
        }

        return result;
    }

    public void StartBackgroundLoop()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_stateSync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_pollTimer is not null)
            {
                return;
            }

            long generation = ++_loopGeneration;
            _loopActive = true;
            _loopCts = new CancellationTokenSource();
            _pollTimer = _timeProvider.CreateTimer(OnTimerTick, state: generation, _pollInterval, _pollInterval);
        }
    }

    public void StopBackgroundLoop()
    {
        ITimer? timer;
        CancellationTokenSource? loopCts;

        lock (_stateSync)
        {
            timer = _pollTimer;
            loopCts = _loopCts;
            _pollTimer = null;
            _loopCts = null;
            _loopActive = false;
            _loopGeneration++;
        }

        if (loopCts is not null)
        {
            try
            {
                loopCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            loopCts.Dispose();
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
        CancellationTokenSource? loopCts;
        bool shouldRestore;

        lock (_stateSync)
        {
            timer = _pollTimer;
            loopCts = _loopCts;
            _pollTimer = null;
            _loopCts = null;
            _loopActive = false;
            _loopGeneration++;
            shouldRestore = _restoreStockOnExit;
            CancelPendingSettleLocked();
        }

        if (loopCts is not null)
        {
            try
            {
                loopCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            loopCts.Dispose();
        }

        timer?.Dispose();
        ModeLedCycle? cycle = _cycleRunner.Current;
        _cycleRunner.Dispose();

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (!shouldRestore && cycle is not null && _ecClient.IsAvailable)
        {
            // Leave the cycle's first colour rather than whatever frame it stopped on.
            try
            {
                _ = _controller.ApplyColorFrame(cycle.Colors[0]);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"ModeLedDaemon.Dispose failed to settle the Mode LED cycle: {ex.Message}");
            }
        }

        if (shouldRestore)
        {
            bool acquired = false;
            try
            {
                acquired = _smbusLock.Wait(_disposeLockTimeout);
                if (!acquired)
                {
                    Trace.WriteLine("ModeLedDaemon.Dispose timed out waiting for SMBus lock; skipping stock Mode LED restore.");
                }
                else if (_ecClient.IsAvailable)
                {
                    _ = RestoreStockCore(out _);
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"ModeLedDaemon.Dispose failed to restore stock Mode LED: {ex.Message}");
            }
            finally
            {
                if (acquired)
                {
                    _smbusLock.Release();
                }
            }
        }
    }

    private void OnTimerTick(object? state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is not long callbackGeneration)
        {
            return;
        }

        CancellationToken loopToken;
        lock (_stateSync)
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                !_loopActive ||
                callbackGeneration != _loopGeneration ||
                _loopCts is null)
            {
                return;
            }

            loopToken = _loopCts.Token;
        }

        if (Interlocked.CompareExchange(ref _pollInProgress, 1, 0) != 0)
        {
            return;
        }

        _ = RunBackgroundPollAsync(callbackGeneration, loopToken);
    }

    private async Task RunBackgroundPollAsync(long callbackGeneration, CancellationToken loopToken)
    {
        try
        {
            lock (_stateSync)
            {
                if (Volatile.Read(ref _disposed) != 0 ||
                    !_loopActive ||
                    callbackGeneration != _loopGeneration)
                {
                    return;
                }
            }

            _ = await PollOnceAsync(loopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"ModeLedDaemon background poll failed: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _pollInProgress, 0);
        }
    }

    private ApplyReservation? ReserveApplyLocked(
        ThermalMode mode,
        bool waitSettleDelay,
        CancellationToken callerCt,
        out bool noRuleApplied)
    {
        long generation = ++_applyGeneration;
        CancelPendingSettleLocked();
        _expectedAppMode = null;

        if (!_rules.ContainsKey(mode))
        {
            _lastHandledMode = mode;
            noRuleApplied = true;
            return null;
        }

        noRuleApplied = false;
        _pendingMode = mode;

        var settleCts = new CancellationTokenSource();
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            callerCt,
            settleCts.Token,
            _disposeCts.Token);

        _pendingSettleCts = settleCts;
        return new ApplyReservation(mode, generation, waitSettleDelay, _timeProvider.GetTimestamp(), settleCts, linkedCts);
    }

    private void CancelPendingSettle()
    {
        lock (_stateSync)
        {
            _applyGeneration++;
            CancelPendingSettleLocked();
        }
    }

    private void CancelPendingSettleLocked()
    {
        _pendingMode = null;
        _deferredWriteGeneration++;
        CancellationTokenSource? pending = _pendingSettleCts;
        _pendingSettleCts = null;

        if (pending is not null)
        {
            try
            {
                pending.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task<HardwareResult> ExecuteReservationAsync(
        ApplyReservation reservation,
        CancellationToken callerCt)
    {
        bool flashTriggered = false;
        HardwareResult result;

        try
        {
            if (reservation.WaitSettleDelay && _settleDelay > TimeSpan.Zero)
            {
                await Task.Delay(_settleDelay, _timeProvider, reservation.LinkedCts.Token).ConfigureAwait(false);
            }

            await _smbusLock.WaitAsync(reservation.LinkedCts.Token).ConfigureAwait(false);
            try
            {
                ModeLedRule? rule;
                LedWritePlan plan;
                lock (_stateSync)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        return HardwareResult.Fail(
                            HardwareStatus.Unavailable,
                            "ModeLedDaemon has been disposed.");
                    }

                    if (reservation.Generation != _applyGeneration ||
                        reservation.SettleCts.IsCancellationRequested)
                    {
                        return HardwareResult.Ok();
                    }

                    if (!_rules.TryGetValue(reservation.Mode, out rule))
                    {
                        _pendingMode = null;
                        _lastHandledMode = reservation.Mode;
                        return HardwareResult.Ok();
                    }

                    plan = PlanLedWritesLocked(reservation.Mode, rule, reservation.CreatedTimestamp);
                }

                if (!_ecClient.IsAvailable)
                {
                    ClearPendingIfCurrent(reservation.Generation);
                    return HardwareResult.Fail(
                        HardwareStatus.Unavailable,
                        "IT5570 EC client is not available.");
                }

                // The EC's own preset write for a mode change flashed the keyboard, so software effects
                // need to pause and repaint even if nothing more is sent here.
                flashTriggered = plan.FirmwareFlashed;

                if (!(plan.SendCycle && plan.WriteNow) && _cycleRunner.IsRunning)
                {
                    // Nothing from the cycle may land after the write below, or during a flash.
                    _cycleRunner.Stop();
                }

                if (plan.SendCycle || plan.SendColor)
                {
                    if (plan.WriteNow)
                    {
                        result = WriteCustomLed(rule);
                        if (!result.IsOk)
                        {
                            AbandonAfterFailedWrite(reservation, result);
                            return result;
                        }
                    }
                    else
                    {
                        result = HardwareResult.Ok();
                    }

                    MarkHandled(reservation);
                    if (plan.WriteLaterIn > TimeSpan.Zero)
                    {
                        ScheduleDeferredWrite(reservation.Mode, rule, plan.WriteLaterIn, plan.DeferredGeneration);
                    }
                }
                else
                {
                    if (plan.SendPreset)
                    {
                        HardwareResult presetResult = ExecuteEcCall(() => _controller.ApplyPreset(rule.PresetCode));
                        if (!presetResult.IsOk)
                        {
                            AbandonAfterFailedWrite(reservation, presetResult);
                            return presetResult;
                        }

                        // 0xCD succeeded on hardware and triggered the keyboard + button flash.
                        flashTriggered = true;
                        lock (_stateSync)
                        {
                            _ledPreset = (byte)(rule.PresetCode & PresetMask);
                            _ledShowsCustomColor = false;
                            NoteFlashStartedLocked(_timeProvider.GetTimestamp());
                        }
                    }

                    MarkHandled(reservation);

                    if (plan.SendEffect)
                    {
                        result = ExecuteEcCall(() => _controller.ApplyEffect(rule.Effect, rule.EffectSpeed));
                        if (result.IsOk)
                        {
                            lock (_stateSync)
                            {
                                _ledEffectNonStatic = rule.Effect != ModeLedEffect.Static;
                            }
                        }
                    }
                    else
                    {
                        result = HardwareResult.Ok();
                    }
                }
            }
            finally
            {
                _smbusLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            ClearPendingIfCurrent(reservation.Generation);

            if (callerCt.IsCancellationRequested)
            {
                throw;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "ModeLedDaemon has been disposed.");
            }

            return HardwareResult.Ok();
        }
        finally
        {
            lock (_stateSync)
            {
                if (ReferenceEquals(_pendingSettleCts, reservation.SettleCts))
                {
                    _pendingSettleCts = null;
                }
            }

            reservation.LinkedCts.Dispose();
            reservation.SettleCts.Dispose();
        }

        if (flashTriggered && Volatile.Read(ref _disposed) == 0)
        {
            HardwareFlashTriggered?.Invoke(_rgbYieldDuration);
        }

        return result;
    }

    /// <summary>
    /// Decides which writes a rule needs. The preset write (opcode 0xCD) always flashes the button and the
    /// keyboard, so it's skipped when the rule asks for the mode's stock preset and the LED shows it already.
    /// Custom presets are always sent: whether the firmware puts its stock preset back when the app re-sends
    /// the same thermal mode isn't known. A custom colour is always sent for the same reason, and it costs
    /// no flash; leaving it for a preset takes a 0xCD, since nothing else puts a preset colour back. A software
    /// colour cycle is (re)started or refreshed every time, like the custom colour.
    /// <para>
    /// A custom colour or cycle written during a preset flash is lost when the flash ends, so after the app
    /// sets the thermal mode (even to the same mode), a mode change seen by polling (counted from when the
    /// change was seen, which is never before the EC's own 0xCD) or a preset of ours, it waits until the flash
    /// is over. While a flash may be playing but isn't known to be (the LED's state is unknown at startup or
    /// resume), it's written at once and again when that flash would be over.
    /// </para>
    /// </summary>
    private LedWritePlan PlanLedWritesLocked(ThermalMode mode, ModeLedRule rule, long seenAt)
    {
        byte stock = ThermalModeMap.ToStockLedCode(mode);
        long now = _timeProvider.GetTimestamp();
        bool ledStateUnknown = _ledMode is null;
        bool firmwareFlashed = !ledStateUnknown && _ledMode != mode;
        if (_ledMode != mode)
        {
            _ledMode = mode;
            _ledPreset = stock;
            _ledShowsCustomColor = false;
        }

        // The app set this mode just before applying its rule: the EC flashed, even if the mode didn't change.
        bool appSetMode = false;
        if (_appSetMode is { } set && set.Mode == mode)
        {
            appSetMode = _timeProvider.GetElapsedTime(set.At, now) < FirmwareFlashDuration;
            _appSetMode = null;
        }

        if (firmwareFlashed || appSetMode)
        {
            _flashEndsAt = Later(_flashEndsAt, FlashEndFrom(seenAt));
        }
        else if (ledStateUnknown)
        {
            _possibleFlashEndsAt = Later(_possibleFlashEndsAt, FlashEndFrom(seenAt));
        }

        if (rule.IsColorCycle || rule.IsCustomColor)
        {
            TimeSpan flashLeft = TimeUntil(_flashEndsAt, now);
            TimeSpan possibleFlashLeft = TimeUntil(_possibleFlashEndsAt, now);
            bool writeNow = true;
            TimeSpan writeLaterIn = TimeSpan.Zero;
            if (flashLeft > TimeSpan.Zero)
            {
                writeNow = false;
                writeLaterIn = flashLeft;
            }
            else if (possibleFlashLeft > TimeSpan.Zero)
            {
                writeLaterIn = possibleFlashLeft;
            }

            return new LedWritePlan(
                SendCycle: rule.IsColorCycle,
                SendColor: !rule.IsColorCycle,
                SendPreset: false,
                SendEffect: false,
                firmwareFlashed,
                writeNow,
                writeLaterIn,
                _deferredWriteGeneration);
        }

        byte wanted = (byte)(rule.PresetCode & PresetMask);
        bool sendPreset = wanted != stock || _ledPreset != stock || _ledShowsCustomColor;
        bool sendEffect = sendPreset || rule.Effect != ModeLedEffect.Static || _ledEffectNonStatic;
        return new LedWritePlan(SendCycle: false, SendColor: false, sendPreset, sendEffect, firmwareFlashed);
    }

    private void NoteFlashStartedLocked(long startedAt) => _flashEndsAt = Later(_flashEndsAt, FlashEndFrom(startedAt));

    private long FlashEndFrom(long startedAt) =>
        startedAt + (long)(FirmwareFlashDuration.Ticks * (double)_timeProvider.TimestampFrequency / TimeSpan.TicksPerSecond);

    private static long Later(long current, long candidate) => current == 0 || candidate > current ? candidate : current;

    private TimeSpan TimeUntil(long deadline, long now) =>
        deadline == 0 ? TimeSpan.Zero : _timeProvider.GetElapsedTime(now, deadline);

    /// <summary>
    /// Writes a custom colour (with its brightness and effect, in one flash-free write) or starts the colour
    /// cycle (brightness and the first or current colour, then frames in the background). Caller holds the
    /// SMBus lock.
    /// </summary>
    private HardwareResult WriteCustomLed(ModeLedRule rule)
    {
        if (rule.ToCycle() is { } cycle)
        {
            HardwareResult cycleResult = ExecuteEcCall(() => _cycleRunner.Show(cycle, rule.CustomBrightness));
            if (cycleResult.IsOk)
            {
                lock (_stateSync)
                {
                    _ledShowsCustomColor = true;
                    _ledEffectNonStatic = false;
                }
            }

            return cycleResult;
        }

        RgbColor color = rule.CustomColor!.Value;
        HardwareResult result = ExecuteEcCall(() => _controller.ApplyColor(color, rule.CustomBrightness, rule.Effect, rule.EffectSpeed));
        if (result.IsOk)
        {
            lock (_stateSync)
            {
                _ledShowsCustomColor = true;
                _ledEffectNonStatic = rule.Effect != ModeLedEffect.Static;
            }
        }

        return result;
    }

    private void ScheduleDeferredWrite(
        ThermalMode mode,
        ModeLedRule rule,
        TimeSpan delay,
        long generation,
        bool onlyIfEcShowsMode = false)
    {
        lock (_stateSync)
        {
            if (generation != _deferredWriteGeneration || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _deferredWrite = RunDeferredWriteAsync(mode, rule, delay, generation, onlyIfEcShowsMode);
        }
    }

    /// <summary>The latest colour write waiting for a flash to end; completed when there's none.</summary>
    internal Task DeferredWriteTask
    {
        get
        {
            lock (_stateSync)
            {
                return _deferredWrite;
            }
        }
    }

    private async Task RunDeferredWriteAsync(
        ThermalMode mode,
        ModeLedRule rule,
        TimeSpan delay,
        long generation,
        bool onlyIfEcShowsMode)
    {
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                await Task.Delay(delay, _timeProvider, _disposeCts.Token).ConfigureAwait(false);
                await _smbusLock.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
                HardwareResult result;
                try
                {
                    lock (_stateSync)
                    {
                        if (Volatile.Read(ref _disposed) != 0 ||
                            Volatile.Read(ref _suspended) != 0 ||
                            generation != _deferredWriteGeneration ||
                            _ledMode != mode ||
                            !_rules.TryGetValue(mode, out ModeLedRule? current) ||
                            !current.Equals(rule))
                        {
                            return;
                        }
                    }

                    if (!_ecClient.IsAvailable)
                    {
                        return;
                    }

                    if (onlyIfEcShowsMode)
                    {
                        HardwareResult<ThermalMode> ecMode = ReadCurrentEcModeSafe();
                        if (!ecMode.IsOk || ecMode.Value != mode)
                        {
                            // The mode did change (or can't be read); the apply for the new mode handles the LED.
                            return;
                        }
                    }

                    result = WriteCustomLed(rule);
                }
                finally
                {
                    _smbusLock.Release();
                }

                if (result.IsOk)
                {
                    return;
                }

                if (result.Status == HardwareStatus.InvalidArgument || attempt >= DeferredWriteAttempts)
                {
                    Trace.WriteLine($"ModeLedDaemon could not write the Mode LED colour after the flash: {result.Message}");
                    return;
                }

                delay = DeferredWriteRetryDelay;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"ModeLedDaemon deferred Mode LED write failed: {ex.Message}");
        }
    }

    private void MarkHandled(ApplyReservation reservation)
    {
        lock (_stateSync)
        {
            if (reservation.Generation == _applyGeneration)
            {
                _pendingMode = null;
                _lastHandledMode = reservation.Mode;
                _lastEcReadMode = reservation.Mode;
            }
        }
    }

    /// <summary>
    /// After a failed write the mode stays unhandled, so the next poll tries again; a rule the controller
    /// rejects outright would fail the same way every time, so that mode counts as handled.
    /// </summary>
    private void AbandonAfterFailedWrite(ApplyReservation reservation, HardwareResult failure)
    {
        lock (_stateSync)
        {
            if (reservation.Generation == _applyGeneration)
            {
                _pendingMode = null;
                if (failure.Status == HardwareStatus.InvalidArgument)
                {
                    _lastHandledMode = reservation.Mode;
                }
            }
        }
    }

    private void ClearPendingIfCurrent(long generation)
    {
        lock (_stateSync)
        {
            if (generation == _applyGeneration)
            {
                _pendingMode = null;
            }
        }
    }

    private HardwareResult<ThermalMode> ReadCurrentEcModeSafe()
    {
        try
        {
            ThermalMode? mode = _ecClient.ReadCurrentEcMode();
            if (mode is null)
            {
                return HardwareResult<ThermalMode>.Fail(
                    HardwareStatus.Unavailable,
                    "Current EC thermal mode could not be determined.");
            }

            return HardwareResult<ThermalMode>.Ok(mode.Value);
        }
        catch (TimeoutException ex)
        {
            return HardwareResult<ThermalMode>.Fail(
                HardwareStatus.BusError,
                $"Timed out reading current EC thermal mode: {ex.Message}");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            return HardwareResult<ThermalMode>.Fail(
                HardwareStatus.TransportError,
                $"Failed reading current EC thermal mode: {ex.Message}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return HardwareResult<ThermalMode>.Fail(
                HardwareStatus.Unavailable,
                $"IT5570 EC client is not available: {ex.Message}");
        }
    }

    private HardwareResult RestoreStockCore(out ThermalMode? restoredMode)
    {
        restoredMode = null;
        if (!_ecClient.IsAvailable)
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                "IT5570 EC client is not available.");
        }

        HardwareResult<ThermalMode> modeResult = ReadCurrentEcModeSafe();
        if (!modeResult.IsOk)
        {
            return HardwareResult.Fail(modeResult.Status, modeResult.Message, modeResult.FirmwareCode);
        }

        restoredMode = modeResult.Value;
        byte stockCode = ThermalModeMap.ToStockLedCode(modeResult.Value);
        HardwareResult result = ExecuteEcCall(() => _controller.ApplyPreset(stockCode));
        if (result.IsOk)
        {
            lock (_stateSync)
            {
                _ledMode = modeResult.Value;
                _ledPreset = stockCode;
                _ledShowsCustomColor = false;
                NoteFlashStartedLocked(_timeProvider.GetTimestamp());
            }
        }

        return result;
    }

    private static HardwareResult ExecuteEcCall(Func<HardwareResult> action)
    {
        try
        {
            return action();
        }
        catch (TimeoutException ex)
        {
            return HardwareResult.Fail(
                HardwareStatus.BusError,
                $"IT5570 EC operation timed out: {ex.Message}");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            return HardwareResult.Fail(
                HardwareStatus.TransportError,
                $"IT5570 EC transport error: {ex.Message}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                $"IT5570 EC client is not available: {ex.Message}");
        }
    }

    private readonly record struct LedWritePlan(
        bool SendCycle,
        bool SendColor,
        bool SendPreset,
        bool SendEffect,
        bool FirmwareFlashed,
        bool WriteNow = true,
        TimeSpan WriteLaterIn = default,
        long DeferredGeneration = 0);

    private sealed record ApplyReservation(
        ThermalMode Mode,
        long Generation,
        bool WaitSettleDelay,
        long CreatedTimestamp,
        CancellationTokenSource SettleCts,
        CancellationTokenSource LinkedCts);
}
