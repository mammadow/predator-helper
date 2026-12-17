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
}

public sealed class RgbAnimationEngine : IRgbAnimationEngine
{
    private readonly IAcerGamingWmi _gamingWmi;
    private readonly FastKeyboardRgbDriver _rgbDriver;
    private readonly IIt5570EcClient _ecClient;
    private readonly IModeLedDaemon? _modeLedDaemon;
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
    private long _loopGeneration;
    private long _flashGeneration;
    private long _startTimestampTicks;
    private long _yieldUntilTicks;
    private long _backoffUntilTicks;
    private bool _forceRepaintAfterYield;
    private KeyboardZones? _lastSentZones;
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

    public RgbAnimationEngine(
        IAcerGamingWmi gamingWmi,
        FastKeyboardRgbDriver rgbDriver,
        IIt5570EcClient ecClient,
        IModeLedDaemon? modeLedDaemon = null,
        ISessionDisplayWatcher? sessionDisplayWatcher = null,
        IAudioSpectrumProvider? audioProvider = null,
        ITypingActivitySource? typingSource = null,
        IScreenAmbientSampler? screenSampler = null,
        RgbEffectRegistry? effectRegistry = null,
        TimeProvider? timeProvider = null,
        KeyboardColorProfile? colorProfile = null)
    {
        ArgumentNullException.ThrowIfNull(gamingWmi);
        ArgumentNullException.ThrowIfNull(rgbDriver);
        ArgumentNullException.ThrowIfNull(ecClient);

        _gamingWmi = gamingWmi;
        _rgbDriver = rgbDriver;
        _ecClient = ecClient;
        _modeLedDaemon = modeLedDaemon;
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_modeLedDaemon is not null)
        {
            _modeLedDaemon.HardwareFlashTriggered -= OnHardwareFlashTriggered;
        }

        if (_sessionDisplayWatcher is not null)
        {
            _sessionDisplayWatcher.SessionLockChanged -= OnSessionLockChanged;
            _sessionDisplayWatcher.DisplayPowerChanged -= OnDisplayPowerChanged;
        }

        ITimer? timerToDispose;
        lock (_sync)
        {
            _loopGeneration++;
            timerToDispose = _timer;
            _timer = null;
        }

        timerToDispose?.Dispose();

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
            }

            if (config.ActiveLayer == KeyboardLightingLayer.HardwareStatic)
            {
                StopSoftwareLoop();
                SyncCaptureSources(wantAudio: false, wantTyping: false, wantScreen: false);

                result = _gamingWmi.SetKeyboardZoneColors(ToHardware(config.StaticZones, config));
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
                result = config.Pulsar.Effect == PulsarEffect.Static
                    ? _gamingWmi.SetKeyboardZoneColors(new KeyboardZones(
                        pulsarColor,
                        pulsarColor,
                        pulsarColor,
                        pulsarColor,
                        config.Pulsar.Brightness))
                    : _gamingWmi.SetKeyboardPulsarEffect(config.Pulsar with { Color = pulsarColor });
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
                    displayOff,
                    _ecClient.IsAvailable);

                if (pauseReason is not null)
                {
                    StopSoftwareLoop();
                    SyncCaptureSources(wantAudio: false, wantTyping: false, wantScreen: false);

                    KeyboardZones currentZones;
                    lock (_sync)
                    {
                        currentZones = _currentState.CurrentZones;
                    }

                    if (string.Equals(pauseReason, "BrightnessZero", StringComparison.Ordinal) &&
                        _ecClient.IsAvailable &&
                        !systemSuspended &&
                        !sessionLocked &&
                        !displayOff &&
                        Volatile.Read(ref _disposed) == 0)
                    {
                        KeyboardZones zeroZones = currentZones with { Brightness = 0 };
                        _ = _rgbDriver.ApplyZones(ToHardware(zeroZones, config), waitQuietWindow: false);
                        currentZones = zeroZones;
                        lock (_sync)
                        {
                            _lastSentZones = zeroZones;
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
            displayOff,
            _ecClient.IsAvailable);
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
            lock (_sync)
            {
                if (_disposed != 0 ||
                    _activeConfig is not { ActiveLayer: KeyboardLightingLayer.SoftwareEffect } ||
                    _systemSuspended ||
                    _sessionLocked ||
                    _displayOff)
                {
                    return HardwareResult.Ok();
                }
            }

            writeRes = _rgbDriver.ApplyZones(ToHardware(zones, config), waitQuietWindow: false);

            lock (_sync)
            {
                if (_disposed != 0)
                {
                    return HardwareResult.Ok();
                }

                if (writeRes.IsOk)
                {
                    _lastSentZones = zones;
                    if (_flashGeneration == flashGen)
                    {
                        _forceRepaintAfterYield = false;
                    }

                    _backoffUntilTicks = 0;
                }
                else
                {
                    _forceRepaintAfterYield = true;
                    TimeSpan backoff = _rgbDriver.RecommendedBackoffDelay;
                    if (backoff > TimeSpan.Zero)
                    {
                        _backoffUntilTicks = nowTicks + ToTimestampTicks(backoff, freq);
                    }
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

        if (!_ecClient.IsAvailable)
        {
            _ = ApplyActiveConfiguration(forceSoftwareRepaint: false);
        }

        return writeRes;
    }

    private void StartSoftwareLoop(int fpsCap)
    {
        int clampedFps = Math.Clamp(fpsCap, 1, 30);
        TimeSpan period = TimeSpan.FromMilliseconds(Math.Max(16.0, Math.Round(1000.0 / clampedFps)));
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

    private void OnHardwareFlashTriggered(TimeSpan yieldDuration)
    {
        if (Volatile.Read(ref _disposed) != 0 || yieldDuration <= TimeSpan.Zero)
        {
            return;
        }

        long now = _timeProvider.GetTimestamp();
        long freq = _timeProvider.TimestampFrequency > 0 ? _timeProvider.TimestampFrequency : TimeSpan.TicksPerSecond;
        long targetUntil = now + ToTimestampTicks(yieldDuration, freq);

        lock (_sync)
        {
            if (_disposed != 0)
            {
                return;
            }

            _flashGeneration++;
            _yieldUntilTicks = Math.Max(_yieldUntilTicks, targetUntil);
            _forceRepaintAfterYield = true;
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
        bool displayOff,
        bool ecAvailable)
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

        if (!ecAvailable)
        {
            return "EcUnavailable";
        }

        return null;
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
