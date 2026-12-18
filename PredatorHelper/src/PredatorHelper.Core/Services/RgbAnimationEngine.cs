using System.Diagnostics;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;
using PredatorHelper.Core.Services.Rgb;

namespace PredatorHelper.Core.Services;

public sealed record RgbEngineState(
    KeyboardLightingLayer ActiveLayer,
    string ActiveEffectId,
    bool IsStreaming,
    bool IsPaused,
    string? PauseReason,
    bool HardwareLayerApplied,
    KeyboardZones CurrentZones);

public interface IRgbAnimationEngine : IDisposable
{
    RgbEngineState CurrentState { get; }
    event Action<KeyboardZones>? FrameRendered;
    event Action<RgbEngineState>? StateChanged;

    HardwareResult ApplyLighting(KeyboardLightingConfig config, bool isOnAcPower);
    HardwareResult OnPowerSourceChanged(bool isOnAcPower);
    void OnSystemSuspending();
    void OnSystemResumed(bool isOnAcPower, bool applyImmediately = true);
    void UpdateLiveTelemetry(ThermalSnapshot? thermal, int? batteryPercent);
    HardwareResult TickOnce();

    /// <summary>
    /// Holds software keyboard frames for <paramref name="duration"/> from now (a hold that ends later stays) and
    /// repaints, with the full static setup, when it ends. Returns once no frame is being written. Used around the
    /// EC's preset flash (<see cref="PresetFlash"/>), while the firmware drives the lighting itself. Hardware layers
    /// aren't held.
    /// </summary>
    void HoldForPresetFlash(TimeSpan duration);
}

/// <summary>
/// Drives the keyboard lighting. Software effects are frames over WMI (<see cref="IAcerGamingWmi.SetKeyboardZoneFrame"/>):
/// the firmware does the bus work itself. Writing the frames straight to the EC's SMBus-D host raced the firmware on
/// that host and corrupted the lighting controller until a full shutdown (PHN16-71, 2026-12-18), so it's not done.
/// </summary>
public sealed class RgbAnimationEngine : IRgbAnimationEngine
{
    // Shortest wait when the hold-end timer fires a little before the hold is over.
    private static readonly TimeSpan MinHoldTimerDue = TimeSpan.FromMilliseconds(1);

    // After a failed frame: the next one waits this long (and repaints in full).
    private static readonly TimeSpan FailedFrameBackoff = TimeSpan.FromSeconds(1);

    private readonly IAcerGamingWmi _gamingWmi;
    private readonly LightingBusGate _lightingGate;
    private readonly IModeLedDaemon? _modeLedDaemon;
    private readonly IModeKeySource? _modeKeySource;
    private readonly ISessionDisplayWatcher? _sessionDisplayWatcher;
    private readonly IAudioSpectrumProvider? _audioProvider;
    private readonly ITypingActivitySource? _typingSource;
    private readonly IScreenAmbientSampler? _screenSampler;
    private readonly RgbEffectRegistry _effectRegistry;
    private readonly TimeProvider _timeProvider;
    private readonly KeyboardColorProfile? _colorProfile;

    private readonly object _applyGate = new();
    private readonly object _sync = new();
    private readonly object _captureSync = new();

    private KeyboardLightingConfig? _activeConfig;
    private bool _isOnAcPower = true;
    private bool _systemSuspended;
    private bool _sessionLocked;
    private bool _displayOff;
    private ThermalSnapshot? _latestThermal;
    private int? _latestBatteryPercent;

    private ITimer? _timer;
    private ITimer? _holdEndTimer;
    private long _loopGeneration;
    private long _flashGeneration;
    private long _startTimestampTicks;

    // No software frame is written before this timestamp: the EC is (or may be) playing its preset flash.
    private long _yieldUntilTicks;
    private long _backoffUntilTicks;
    private bool _forceRepaintAfterYield;
    private KeyboardZones? _lastSentZones;

    // What the last frame sent to the keyboard (after colour correction), for sending only the zones that change.
    private KeyboardZones? _lastSentHardwareZones;
    private bool _lastCaptureWantedAudio;
    private bool _lastCaptureWantedTyping;
    private bool _lastCaptureWantedScreen;

    private RgbEngineState _currentState = new(
        KeyboardLightingLayer.HardwareStatic,
        RgbEffectRegistry.DefaultEffectId,
        IsStreaming: false,
        IsPaused: false,
        PauseReason: null,
        HardwareLayerApplied: false,
        default);

    private int _tickInProgress;
    private int _disposed;

    /// <param name="modeKeySource">
    /// Mode key presses. A press holds frames for <see cref="PresetFlash.AfterModeKeyPress"/>, since Acer's agent may
    /// set the next mode (and the EC flash) shortly after it.
    /// </param>
    /// <param name="lightingGate">
    /// Shared with the Mode LED daemon, whose writes go straight to the EC: keyboard writes never overlap them.
    /// </param>
    public RgbAnimationEngine(
        IAcerGamingWmi gamingWmi,
        IModeLedDaemon? modeLedDaemon = null,
        IModeKeySource? modeKeySource = null,
        ISessionDisplayWatcher? sessionDisplayWatcher = null,
        IAudioSpectrumProvider? audioProvider = null,
        ITypingActivitySource? typingSource = null,
        IScreenAmbientSampler? screenSampler = null,
        RgbEffectRegistry? effectRegistry = null,
        TimeProvider? timeProvider = null,
        KeyboardColorProfile? colorProfile = null,
        LightingBusGate? lightingGate = null)
    {
        ArgumentNullException.ThrowIfNull(gamingWmi);

        _gamingWmi = gamingWmi;
        _lightingGate = lightingGate ?? new LightingBusGate();
        _modeLedDaemon = modeLedDaemon;
        _modeKeySource = modeKeySource;
        _sessionDisplayWatcher = sessionDisplayWatcher;
        _audioProvider = audioProvider;
        _typingSource = typingSource;
        _screenSampler = screenSampler;
        _effectRegistry = effectRegistry ?? RgbEffectRegistry.CreateBuiltIn();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _colorProfile = colorProfile;
        _startTimestampTicks = _timeProvider.GetTimestamp();

        if (_sessionDisplayWatcher is not null)
        {
            _sessionLocked = _sessionDisplayWatcher.IsSessionLocked;
            _displayOff = _sessionDisplayWatcher.IsDisplayOff;
            _sessionDisplayWatcher.SessionLockChanged += OnSessionLockChanged;
            _sessionDisplayWatcher.DisplayPowerChanged += OnDisplayPowerChanged;
        }

        if (_modeLedDaemon is not null)
        {
            _modeLedDaemon.HardwareFlashTriggered += OnHardwareFlashTriggered;
            _modeLedDaemon.ExternalModeObserved += OnExternalModeObserved;
        }

        if (_modeKeySource is not null)
        {
            _modeKeySource.ModeKeyPressed += OnModeKeyPressed;
        }
    }

    public RgbEngineState CurrentState
    {
        get
        {
            lock (_sync)
            {
                return _currentState;
            }
        }
    }

    public event Action<KeyboardZones>? FrameRendered;
    public event Action<RgbEngineState>? StateChanged;

    /// <summary>Measured color profile of this keyboard, or null when colors are always sent unchanged.</summary>
    public KeyboardColorProfile? ColorProfile => _colorProfile;

    public HardwareResult ApplyLighting(KeyboardLightingConfig config, bool isOnAcPower)
    {
        ArgumentNullException.ThrowIfNull(config);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            _activeConfig = config;
            _isOnAcPower = isOnAcPower;
        }

        return ApplyActiveConfiguration(forceSoftwareRepaint: true);
    }

    public HardwareResult OnPowerSourceChanged(bool isOnAcPower)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return HardwareResult.Ok();
        }

        KeyboardLightingConfig? config;
        lock (_sync)
        {
            _isOnAcPower = isOnAcPower;
            config = _activeConfig;
        }

        return config is not null && config.ActiveLayer == KeyboardLightingLayer.SoftwareEffect
            ? ApplyActiveConfiguration(forceSoftwareRepaint: true)
            : HardwareResult.Ok();
    }

    public void OnSystemSuspending()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        KeyboardLightingConfig? config;
        lock (_sync)
        {
            _systemSuspended = true;
            config = _activeConfig;
        }

        if (config is not null && config.ActiveLayer == KeyboardLightingLayer.SoftwareEffect)
        {
            _ = ApplyActiveConfiguration(forceSoftwareRepaint: false);
        }
    }

    public void OnSystemResumed(bool isOnAcPower, bool applyImmediately = true)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        KeyboardLightingConfig? config;
        lock (_sync)
        {
            _systemSuspended = false;
            _isOnAcPower = isOnAcPower;
            config = _activeConfig;
        }

        if (applyImmediately && config is not null)
        {
            _ = ApplyActiveConfiguration(forceSoftwareRepaint: true);
        }
    }

    /// <summary>True while the temperature-reactive software effect is selected, so sensor readings should stay fresh.</summary>
    public bool WantsLiveThermals
    {
        get
        {
            lock (_sync)
            {
                return _activeConfig is { ActiveLayer: KeyboardLightingLayer.SoftwareEffect } config &&
                       string.Equals(config.SoftwareEffectId, Rgb.Effects.TempReactiveEffect.EffectId, StringComparison.Ordinal);
            }
        }
    }

    public void UpdateLiveTelemetry(ThermalSnapshot? thermal, int? batteryPercent)
    {
        lock (_sync)
        {
            _latestThermal = thermal;
            _latestBatteryPercent = batteryPercent;
        }
    }

    public HardwareResult TickOnce()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return HardwareResult.Ok();
        }

        if (Interlocked.CompareExchange(ref _tickInProgress, 1, 0) != 0)
        {
            return HardwareResult.Ok();
        }

        try
        {
            return TickOnceCore();
        }
        finally
        {
            Interlocked.Exchange(ref _tickInProgress, 0);
        }
    }

    public void HoldForPresetFlash(TimeSpan duration)
    {
        if (Volatile.Read(ref _disposed) != 0 || duration <= TimeSpan.Zero)
        {
            return;
        }

        long now = _timeProvider.GetTimestamp();
        long freq = _timeProvider.TimestampFrequency > 0 ? _timeProvider.TimestampFrequency : TimeSpan.TicksPerSecond;
        long targetUntil = now + ToTimestampTicks(duration, freq);

        lock (_sync)
        {
            if (_disposed != 0)
            {
                return;
            }

            _flashGeneration++;
            _forceRepaintAfterYield = true;
            if (targetUntil > _yieldUntilTicks)
            {
                _yieldUntilTicks = targetUntil;
                ArmHoldEndTimerLocked(_timeProvider.GetElapsedTime(now, targetUntil));
            }
        }

        // Every software write runs under the apply gate and checks the hold there first, so once the gate is free no
        // frame is on its way to the keyboard: one being written has finished, and one being rendered will see the hold.
        lock (_applyGate)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_modeLedDaemon is not null)
        {
            _modeLedDaemon.HardwareFlashTriggered -= OnHardwareFlashTriggered;
            _modeLedDaemon.ExternalModeObserved -= OnExternalModeObserved;
        }

        if (_modeKeySource is not null)
        {
            _modeKeySource.ModeKeyPressed -= OnModeKeyPressed;
        }

        if (_sessionDisplayWatcher is not null)
        {
            _sessionDisplayWatcher.SessionLockChanged -= OnSessionLockChanged;
            _sessionDisplayWatcher.DisplayPowerChanged -= OnDisplayPowerChanged;
        }

        ITimer? timerToDispose;
        ITimer? holdEndTimer;
        lock (_sync)
        {
            _loopGeneration++;
            timerToDispose = _timer;
            _timer = null;
            holdEndTimer = _holdEndTimer;
            _holdEndTimer = null;
        }

        timerToDispose?.Dispose();
        holdEndTimer?.Dispose();

        lock (_applyGate)
        {
            lock (_sync)
            {
                _loopGeneration++;
                timerToDispose = _timer;
                _timer = null;
                _currentState = _currentState with
                {
                    IsStreaming = false,
                    IsPaused = true,
                    PauseReason = "Disposed",
                };
            }

            timerToDispose?.Dispose();
            SyncCaptureSources(wantAudio: false, wantTyping: false, wantScreen: false);
        }
    }

    /// <summary>
    /// Bytes for the keyboard: corrected for the measured keyboard unless the lighting asks for raw colors.
    /// Previews and published frames keep the requested colors.
    /// </summary>
    private KeyboardZones ToHardware(KeyboardZones zones, KeyboardLightingConfig config) =>
        config.ColorCorrection && _colorProfile is not null
            ? KeyboardColorCorrection.Correct(zones, _colorProfile)
            : zones;

    private RgbColor ToHardware(RgbColor color, KeyboardLightingConfig config) =>
        config.ColorCorrection && _colorProfile is not null
            ? KeyboardColorCorrection.Correct(color, _colorProfile)
            : color;

    private HardwareResult ApplyActiveConfiguration(bool forceSoftwareRepaint)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return HardwareResult.Ok();
        }

        HardwareResult result;
        RgbEngineState? pendingState = null;
        KeyboardZones? pendingFrame = null;
        bool triggerInitialTick = false;

        lock (_applyGate)
        {
            KeyboardLightingConfig? config;
            bool isOnAcPower;
            bool systemSuspended;
            bool sessionLocked;
            bool displayOff;
            bool heldForFlash;

            lock (_sync)
            {
                if (_disposed != 0 || _activeConfig is null)
                {
                    return HardwareResult.Ok();
                }

                config = _activeConfig;
                isOnAcPower = _isOnAcPower;
                systemSuspended = _systemSuspended;
                sessionLocked = _sessionLocked;
                displayOff = _displayOff;
                heldForFlash = _timeProvider.GetTimestamp() < _yieldUntilTicks;
            }

            if (config.ActiveLayer != KeyboardLightingLayer.SoftwareEffect)
            {
                // A hardware layer changes the keyboard's effect: the next software frame sends the full setup.
                lock (_sync)
                {
                    _lastSentHardwareZones = null;
                }
            }

            if (config.ActiveLayer == KeyboardLightingLayer.HardwareStatic)
            {
                StopSoftwareLoop();
                SyncCaptureSources(wantAudio: false, wantTyping: false, wantScreen: false);

                result = WriteKeyboardWaiting(() => _gamingWmi.SetKeyboardZoneColors(ToHardware(config.StaticZones, config)));
                pendingState = new RgbEngineState(
                    KeyboardLightingLayer.HardwareStatic,
                    config.SoftwareEffectId,
                    IsStreaming: false,
                    IsPaused: false,
                    PauseReason: null,
                    HardwareLayerApplied: result.IsOk,
                    config.StaticZones);
                pendingFrame = config.StaticZones;
            }
            else if (config.ActiveLayer == KeyboardLightingLayer.HardwarePulsar)
            {
                StopSoftwareLoop();
                SyncCaptureSources(wantAudio: false, wantTyping: false, wantScreen: false);

                // The firmware's Static effect ignores the colour in the effect call and shows the stored
                // zone colours, so store the picked colour in all four zones (which applies Static too).
                RgbColor pulsarColor = ToHardware(config.Pulsar.Color, config);
                result = WriteKeyboardWaiting(() => config.Pulsar.Effect == PulsarEffect.Static
                    ? _gamingWmi.SetKeyboardZoneColors(new KeyboardZones(
                        pulsarColor,
                        pulsarColor,
                        pulsarColor,
                        pulsarColor,
                        config.Pulsar.Brightness))
                    : _gamingWmi.SetKeyboardPulsarEffect(config.Pulsar with { Color = pulsarColor }));
                var representative = new KeyboardZones(
                    config.Pulsar.Color,
                    config.Pulsar.Color,
                    config.Pulsar.Color,
                    config.Pulsar.Color,
                    config.Pulsar.Brightness);
                pendingState = new RgbEngineState(
                    KeyboardLightingLayer.HardwarePulsar,
                    config.SoftwareEffectId,
                    IsStreaming: false,
                    IsPaused: false,
                    PauseReason: null,
                    HardwareLayerApplied: result.IsOk,
                    representative);
                pendingFrame = representative;
            }
            else
            {
                IRgbEffect effect = _effectRegistry.GetOrFallback(config.SoftwareEffectId);
                string? pauseReason = ResolvePauseReason(
                    config,
                    isOnAcPower,
                    systemSuspended,
                    sessionLocked,
                    displayOff);

                if (pauseReason is not null)
                {
                    StopSoftwareLoop();
                    SyncCaptureSources(wantAudio: false, wantTyping: false, wantScreen: false);

                    KeyboardZones currentZones;
                    lock (_sync)
                    {
                        currentZones = _currentState.CurrentZones;
                    }

                    // During a preset flash the zero frame waits: the repaint when the hold ends comes back here.
                    if (string.Equals(pauseReason, "BrightnessZero", StringComparison.Ordinal) &&
                        !systemSuspended &&
                        !sessionLocked &&
                        !displayOff &&
                        !heldForFlash &&
                        Volatile.Read(ref _disposed) == 0)
                    {
                        KeyboardZones zeroZones = currentZones with { Brightness = 0 };
                        KeyboardZones zeroHardware = ToHardware(zeroZones, config);
                        HardwareResult zeroResult = WriteKeyboardWaiting(() => _gamingWmi.SetKeyboardZoneColors(zeroHardware));
                        currentZones = zeroZones;
                        lock (_sync)
                        {
                            _lastSentZones = zeroZones;
                            _lastSentHardwareZones = zeroResult.IsOk ? zeroHardware : null;
                        }

                        pendingFrame = zeroZones;
                    }

                    pendingState = new RgbEngineState(
                        KeyboardLightingLayer.SoftwareEffect,
                        effect.Metadata.Id,
                        IsStreaming: false,
                        IsPaused: true,
                        PauseReason: pauseReason,
                        HardwareLayerApplied: false,
                        currentZones);
                    result = HardwareResult.Ok();
                }
                else
                {
                    SyncCaptureSources(
                        wantAudio: effect.Metadata.RequiresAudio,
                        wantTyping: effect.Metadata.RequiresTypingHook,
                        wantScreen: effect.Metadata.RequiresScreenCapture);

                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        return HardwareResult.Ok();
                    }

                    lock (_sync)
                    {
                        if (forceSoftwareRepaint)
                        {
                            _lastSentZones = null;
                            _lastSentHardwareZones = null;
                            _forceRepaintAfterYield = true;
                        }

                        pendingState = new RgbEngineState(
                            KeyboardLightingLayer.SoftwareEffect,
                            effect.Metadata.Id,
                            IsStreaming: true,
                            IsPaused: false,
                            PauseReason: null,
                            HardwareLayerApplied: false,
                            _currentState.CurrentZones);
                    }

                    StartSoftwareLoop(config.SoftwareFpsCap);
                    result = HardwareResult.Ok();
                    triggerInitialTick = true;
                }
            }
        }

        if (pendingState is not null)
        {
            PublishStateAndFrame(pendingState, pendingFrame);
        }

        return triggerInitialTick ? TickOnce() : result;
    }

    private HardwareResult TickOnceCore()
    {
        KeyboardLightingConfig? config;
        bool isOnAcPower;
        bool systemSuspended;
        bool sessionLocked;
        bool displayOff;
        ThermalSnapshot? thermal;
        int? batteryPercent;
        long startTicks;
        long yieldUntilTicks;
        long backoffUntilTicks;
        long flashGen;
        bool forceRepaint;
        KeyboardZones? lastSentZones;

        lock (_sync)
        {
            if (_disposed != 0 || _activeConfig is not { ActiveLayer: KeyboardLightingLayer.SoftwareEffect } cfg)
            {
                return HardwareResult.Ok();
            }

            config = cfg;
            isOnAcPower = _isOnAcPower;
            systemSuspended = _systemSuspended;
            sessionLocked = _sessionLocked;
            displayOff = _displayOff;
            thermal = _latestThermal;
            batteryPercent = _latestBatteryPercent;
            startTicks = _startTimestampTicks;
            yieldUntilTicks = _yieldUntilTicks;
            backoffUntilTicks = _backoffUntilTicks;
            flashGen = _flashGeneration;
            forceRepaint = _forceRepaintAfterYield;
            lastSentZones = _lastSentZones;
        }

        string? pauseReason = ResolvePauseReason(
            config,
            isOnAcPower,
            systemSuspended,
            sessionLocked,
            displayOff);
        if (pauseReason is not null)
        {
            return ApplyActiveConfiguration(forceSoftwareRepaint: false);
        }

        long nowTicks = _timeProvider.GetTimestamp();
        if (nowTicks < yieldUntilTicks || nowTicks < backoffUntilTicks)
        {
            return HardwareResult.Ok();
        }

        IRgbEffect effect = _effectRegistry.GetOrFallback(config.SoftwareEffectId);
        AudioBands audio = effect.Metadata.RequiresAudio && _audioProvider is not null
            ? _audioProvider.GetLatestBands()
            : default;
        TypingPulseSnapshot typing = effect.Metadata.RequiresTypingHook && _typingSource is not null
            ? _typingSource.GetSnapshot()
            : default;
        ScreenColumnColors screen = effect.Metadata.RequiresScreenCapture && _screenSampler is not null
            ? _screenSampler.GetLatestColors()
            : default;

        long freq = _timeProvider.TimestampFrequency > 0 ? _timeProvider.TimestampFrequency : TimeSpan.TicksPerSecond;
        long elapsedTicks = Math.Max(0, nowTicks - startTicks);
        TimeSpan elapsed = _timeProvider.GetElapsedTime(startTicks, nowTicks);

        var frameContext = new RgbFrameContext(
            Elapsed: elapsed,
            ElapsedStopwatchTicks: elapsedTicks,
            StopwatchFrequency: freq,
            Brightness: config.SoftwareBrightness,
            Parameters: config.SoftwareParameters ?? SoftwareEffectParameters.CreateDefault(),
            Thermal: thermal,
            BatteryPercent: batteryPercent,
            IsOnAcPower: isOnAcPower,
            Audio: audio,
            Typing: typing,
            Screen: screen);

        KeyboardZones zones = effect.RenderFrame(frameContext);

        if (!forceRepaint && lastSentZones.HasValue && lastSentZones.Value == zones)
        {
            return HardwareResult.Ok();
        }

        HardwareResult writeRes;
        RgbEngineState? changedState = null;

        lock (_applyGate)
        {
            KeyboardZones? previous;
            lock (_sync)
            {
                // A hold for a preset flash may have started while this frame was rendered.
                if (_disposed != 0 ||
                    _activeConfig is not { ActiveLayer: KeyboardLightingLayer.SoftwareEffect } ||
                    _systemSuspended ||
                    _sessionLocked ||
                    _displayOff ||
                    nowTicks < _yieldUntilTicks)
                {
                    return HardwareResult.Ok();
                }

                // A repaint sends the full static setup (zone colours, the static effect, the brightness): the flash
                // or whatever ran meanwhile may have changed the keyboard's effect. Otherwise only the changed zones.
                previous = _forceRepaintAfterYield ? null : _lastSentHardwareZones;
            }

            KeyboardZones hardwareZones = ToHardware(zones, config);
            if (!_lightingGate.TryRunKeyboard(() => _gamingWmi.SetKeyboardZoneFrame(hardwareZones, previous), out writeRes))
            {
                // A Mode LED write straight to the EC is in progress: this frame is skipped, the next one follows.
                return HardwareResult.Ok();
            }

            lock (_sync)
            {
                if (_disposed != 0)
                {
                    return HardwareResult.Ok();
                }

                if (writeRes.IsOk)
                {
                    _lastSentZones = zones;
                    _lastSentHardwareZones = hardwareZones;
                    if (_flashGeneration == flashGen)
                    {
                        _forceRepaintAfterYield = false;
                    }

                    _backoffUntilTicks = 0;
                }
                else
                {
                    // Some zones may have changed and others not: repaint everything once the backoff is over.
                    _forceRepaintAfterYield = true;
                    _lastSentHardwareZones = null;
                    _backoffUntilTicks = nowTicks + ToTimestampTicks(FailedFrameBackoff, freq);
                }

                RgbEngineState nextState = new(
                    KeyboardLightingLayer.SoftwareEffect,
                    effect.Metadata.Id,
                    IsStreaming: true,
                    IsPaused: false,
                    PauseReason: null,
                    HardwareLayerApplied: false,
                    zones);

                if (nextState != _currentState)
                {
                    _currentState = nextState;
                    changedState = nextState;
                }
            }
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            FrameRendered?.Invoke(zones);
            if (changedState is not null)
            {
                StateChanged?.Invoke(changedState);
            }
        }

        return writeRes;
    }

    private void StartSoftwareLoop(int fpsCap)
    {
        int clampedFps = Math.Clamp(fpsCap, 1, KeyboardLightingConfig.MaxSoftwareFps);
        TimeSpan period = TimeSpan.FromMilliseconds(Math.Round(1000.0 / clampedFps));
        ITimer? oldTimer;

        lock (_sync)
        {
            if (_disposed != 0)
            {
                return;
            }

            oldTimer = _timer;
            long generation = ++_loopGeneration;
            _timer = _timeProvider.CreateTimer(OnTimerTick, generation, period, period);
        }

        oldTimer?.Dispose();
    }

    private void StopSoftwareLoop()
    {
        ITimer? oldTimer;
        lock (_sync)
        {
            _loopGeneration++;
            oldTimer = _timer;
            _timer = null;
        }

        oldTimer?.Dispose();
    }

    private void OnTimerTick(object? state)
    {
        if (state is not long tickGeneration)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed != 0 || tickGeneration != _loopGeneration)
            {
                return;
            }
        }

        try
        {
            _ = TickOnce();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[RgbAnimationEngine] Timer tick error: {ex.Message}");
        }
    }

    // The Mode LED daemon sent a preset (0xCD), or followed a mode change; either way the EC plays its flash.
    private void OnHardwareFlashTriggered(TimeSpan yieldDuration) => HoldForPresetFlash(yieldDuration);

    // A mode change the app didn't make, seen by the EC poll up to a poll interval after the EC's flash began.
    private void OnExternalModeObserved(ThermalMode mode) => HoldForPresetFlash(PresetFlash.Duration);

    // Acer's agent may set the next mode shortly after the press; hold before it does, not when the poll sees it.
    private void OnModeKeyPressed() => HoldForPresetFlash(PresetFlash.AfterModeKeyPress);

    private void ArmHoldEndTimerLocked(TimeSpan due)
    {
        if (due < MinHoldTimerDue)
        {
            due = MinHoldTimerDue;
        }

        if (_holdEndTimer is null)
        {
            _holdEndTimer = _timeProvider.CreateTimer(OnHoldEnded, state: null, due, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _ = _holdEndTimer.Change(due, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnHoldEnded(object? state)
    {
        lock (_sync)
        {
            if (_disposed != 0)
            {
                return;
            }

            long now = _timeProvider.GetTimestamp();
            if (now < _yieldUntilTicks)
            {
                // Fired a little early, or the hold was extended meanwhile.
                ArmHoldEndTimerLocked(_timeProvider.GetElapsedTime(now, _yieldUntilTicks));
                return;
            }
        }

        // Repaint now rather than on the next frame: with brightness 0 there's no frame loop to do it.
        try
        {
            _ = TickOnce();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[RgbAnimationEngine] Repaint after the preset flash failed: {ex.Message}");
        }
    }

    private void OnSessionLockChanged(bool isLocked)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        KeyboardLightingConfig? config;
        lock (_sync)
        {
            _sessionLocked = isLocked;
            config = _activeConfig;
        }

        if (config is not null && config.ActiveLayer == KeyboardLightingLayer.SoftwareEffect)
        {
            _ = ApplyActiveConfiguration(forceSoftwareRepaint: !isLocked);
        }
    }

    private void OnDisplayPowerChanged(bool isDisplayOff)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        KeyboardLightingConfig? config;
        lock (_sync)
        {
            _displayOff = isDisplayOff;
            config = _activeConfig;
        }

        if (config is not null && config.ActiveLayer == KeyboardLightingLayer.SoftwareEffect)
        {
            _ = ApplyActiveConfiguration(forceSoftwareRepaint: !isDisplayOff);
        }
    }

    private void SyncCaptureSources(bool wantAudio, bool wantTyping, bool wantScreen)
    {
        lock (_captureSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                wantAudio = false;
                wantTyping = false;
                wantScreen = false;
            }
            if (!wantAudio && (_lastCaptureWantedAudio || (_audioProvider?.IsActive ?? false)))
            {
                SafeStopCapture(() => _audioProvider?.Stop());
            }

            if (!wantTyping && (_lastCaptureWantedTyping || (_typingSource?.IsActive ?? false)))
            {
                SafeStopCapture(() => _typingSource?.Stop());
            }

            if (!wantScreen && (_lastCaptureWantedScreen || (_screenSampler?.IsActive ?? false)))
            {
                SafeStopCapture(() => _screenSampler?.Stop());
            }

            if (wantAudio && _audioProvider is not null && !_audioProvider.IsActive)
            {
                _ = SafeStartCapture(() => _audioProvider.Start());
            }

            if (wantTyping && _typingSource is not null && !_typingSource.IsActive)
            {
                _ = SafeStartCapture(() => _typingSource.Start());
            }

            if (wantScreen && _screenSampler is not null && !_screenSampler.IsActive)
            {
                _ = SafeStartCapture(() => _screenSampler.Start());
            }

            _lastCaptureWantedAudio = wantAudio;
            _lastCaptureWantedTyping = wantTyping;
            _lastCaptureWantedScreen = wantScreen;
        }
    }

    private void PublishStateAndFrame(RgbEngineState nextState, KeyboardZones? frame)
    {
        bool changed;
        lock (_sync)
        {
            if (_disposed != 0)
            {
                return;
            }

            changed = nextState != _currentState;
            _currentState = nextState;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (frame.HasValue)
        {
            FrameRendered?.Invoke(frame.Value);
        }

        if (changed)
        {
            StateChanged?.Invoke(nextState);
        }
    }

    private static string? ResolvePauseReason(
        KeyboardLightingConfig config,
        bool isOnAcPower,
        bool systemSuspended,
        bool sessionLocked,
        bool displayOff)
    {
        if (systemSuspended)
        {
            return "Suspended";
        }

        if (sessionLocked)
        {
            return "SessionLocked";
        }

        if (displayOff)
        {
            return "DisplayOff";
        }

        if (config.PauseSoftwareOnBattery && !isOnAcPower)
        {
            return "BatteryPaused";
        }

        if (config.SoftwareBrightness == 0)
        {
            return "BrightnessZero";
        }

        return null;
    }

    // A one-off keyboard write (a static colour, a firmware effect): waits for a Mode LED write in progress.
    private HardwareResult WriteKeyboardWaiting(Func<HardwareResult> write)
    {
        _ = _lightingGate.TryRunKeyboard(write, out HardwareResult result, wait: true);
        return result;
    }

    private static long ToTimestampTicks(TimeSpan duration, long frequency)
    {
        double ticks = duration.TotalSeconds * frequency;
        return ticks <= 0.0 ? 0 : (long)Math.Ceiling(ticks);
    }

    private static void SafeStopCapture(Action stopAction)
    {
        try
        {
            stopAction();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[RgbAnimationEngine] Capture stop error: {ex.Message}");
        }
    }

    private static HardwareResult SafeStartCapture(Func<HardwareResult> startAction)
    {
        try
        {
            return startAction();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[RgbAnimationEngine] Capture start error: {ex.Message}");
            return HardwareResult.Fail(HardwareStatus.Unavailable, ex.Message);
        }
    }
}
