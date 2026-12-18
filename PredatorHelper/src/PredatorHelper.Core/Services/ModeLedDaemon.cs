using System.ComponentModel;
using System.Diagnostics;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;

namespace PredatorHelper.Core.Services;

public interface IModeLedDaemon : IDisposable
{
    static readonly TimeSpan DefaultSettleDelay = TimeSpan.FromMilliseconds(200);
    static readonly TimeSpan DefaultRgbYieldDuration = TimeSpan.FromMilliseconds(600);

    bool IsEnabled { get; }
    event Action<TimeSpan>? HardwareFlashTriggered;

    void UpdateRules(IReadOnlyDictionary<ThermalMode, ModeLedRule> rules, bool restoreStockOnExit);
    void BeginAppModeTransition(ThermalMode mode) { }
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
    // so a mode change, or any preset this daemon sends, puts the LED back on a preset.
    private ThermalMode? _ledMode;
    private byte _ledPreset;
    private bool _ledShowsCustomColor;
    private bool _ledEffectNonStatic;

    // True while software cycle frames may have landed after the EC's last preset write. Set when a cycle
    // starts; cleared when the cycle is stopped before the EC writes a preset (an app mode change) or before
    // a write of ours that settles the colour. A mode change seen only by polling keeps it set: frames went on
    // until the poll noticed, so the new mode's stock preset may have been painted over.
    private bool _cycleMayCoverPreset;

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

        bool stopCycle;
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

            stopCycle = _ledMode is not null && _ledMode != mode;
        }

        // Stop the software cycle before the EC writes the new mode's preset, so no frame paints over it.
        if (stopCycle && _cycleRunner.IsRunning)
        {
            _cycleRunner.Stop();
            lock (_stateSync)
            {
                _cycleMayCoverPreset = false;
            }
        }
    }

    public void OnSystemSuspending()
    {
        Volatile.Write(ref _suspended, 1);
        CancelPendingSettle();
        _cycleRunner.Stop();
        lock (_stateSync)
        {
            _cycleMayCoverPreset = false;
        }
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
            // The EC already wrote the new mode's preset; stop the frames now rather than after the settle
            // delay. _cycleMayCoverPreset stays set, so a preset rule for the new mode is written again.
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
        return new ApplyReservation(mode, generation, waitSettleDelay, settleCts, linkedCts);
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

                    plan = PlanLedWritesLocked(reservation.Mode, rule);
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

                if (!plan.SendCycle && _cycleRunner.IsRunning)
                {
                    // Nothing from the cycle may land after the write below.
                    _cycleRunner.Stop();
                }

                if (!plan.SendCycle)
                {
                    lock (_stateSync)
                    {
                        _cycleMayCoverPreset = false;
                    }
                }

                if (plan.SendCycle)
                {
                    // Brightness and the first (or current) colour, then frames in the background.
                    ModeLedCycle cycle = rule.ToCycle()!;
                    result = ExecuteEcCall(() => _cycleRunner.Show(cycle, rule.CustomBrightness));
                    if (!result.IsOk)
                    {
                        AbandonAfterFailedWrite(reservation, result);
                        return result;
                    }

                    lock (_stateSync)
                    {
                        _ledShowsCustomColor = true;
                        _ledEffectNonStatic = false;
                        _cycleMayCoverPreset = true;
                    }

                    MarkHandled(reservation);
                }
                else if (plan.SendColor)
                {
                    // Colour, brightness and effect in one flash-free write.
                    RgbColor color = rule.CustomColor!.Value;
                    result = ExecuteEcCall(() => _controller.ApplyColor(color, rule.CustomBrightness, rule.Effect, rule.EffectSpeed));
                    if (!result.IsOk)
                    {
                        AbandonAfterFailedWrite(reservation, result);
                        return result;
                    }

                    lock (_stateSync)
                    {
                        _ledShowsCustomColor = true;
                        _ledEffectNonStatic = rule.Effect != ModeLedEffect.Static;
                    }

                    MarkHandled(reservation);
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
    /// </summary>
    private LedWritePlan PlanLedWritesLocked(ThermalMode mode, ModeLedRule rule)
    {
        byte stock = ThermalModeMap.ToStockLedCode(mode);
        bool firmwareFlashed = _ledMode is not null && _ledMode != mode;
        if (_ledMode != mode)
        {
            _ledMode = mode;
            _ledPreset = stock;
            _ledShowsCustomColor = _cycleMayCoverPreset;
        }

        if (rule.IsColorCycle)
        {
            return new LedWritePlan(SendCycle: true, SendColor: false, SendPreset: false, SendEffect: false, firmwareFlashed);
        }

        if (rule.IsCustomColor)
        {
            return new LedWritePlan(SendCycle: false, SendColor: true, SendPreset: false, SendEffect: false, firmwareFlashed);
        }

        byte wanted = (byte)(rule.PresetCode & PresetMask);
        bool sendPreset = wanted != stock || _ledPreset != stock || _ledShowsCustomColor;
        bool sendEffect = sendPreset || rule.Effect != ModeLedEffect.Static || _ledEffectNonStatic;
        return new LedWritePlan(SendCycle: false, SendColor: false, sendPreset, sendEffect, firmwareFlashed);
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
                _cycleMayCoverPreset = false;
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

    private readonly record struct LedWritePlan(bool SendCycle, bool SendColor, bool SendPreset, bool SendEffect, bool FirmwareFlashed);

    private sealed record ApplyReservation(
        ThermalMode Mode,
        long Generation,
        bool WaitSettleDelay,
        CancellationTokenSource SettleCts,
        CancellationTokenSource LinkedCts);
}
