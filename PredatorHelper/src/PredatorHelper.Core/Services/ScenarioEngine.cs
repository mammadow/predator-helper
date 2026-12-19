using System.Diagnostics;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;

namespace PredatorHelper.Core.Services;

public sealed record ActiveRuntimeState(
    string ActiveScenarioId,
    bool IsAutoMatchedScenario,
    ThermalMode ActiveMode,
    ThermalMode? ManualModeOverride,
    bool IsOnAcPower,
    GpuClockOffset AppliedGpuOc);

public sealed class ScenarioEngine : IDisposable
{
    private const int BatteryRefreshRateHz = 60;

    // The Mode key's cycle. On AC it matches PredatorSense (no Eco); on battery Turbo isn't allowed.
    private static readonly ThermalMode[] AcModeKeyCycle =
        [ThermalMode.Quiet, ThermalMode.Balanced, ThermalMode.Performance, ThermalMode.Turbo];
    private static readonly ThermalMode[] BatteryModeKeyCycle =
        [ThermalMode.Eco, ThermalMode.Quiet, ThermalMode.Balanced, ThermalMode.Performance];

    private enum OsNotificationPolicy
    {
        None,
        OnModeChangeOnly,
        OnModeOrScenarioChange,
    }

    private sealed class PendingEvents
    {
        public ActiveRuntimeState? ChangedState;
        public (ThermalMode Mode, string ScenarioName)? Notification;
    }

    private readonly IAcerGamingWmi _gamingWmi;
    private readonly INvApiController _nvApi;
    private readonly IDisplayController _display;
    private readonly IFanCurveEngine _fanCurveEngine;
    private readonly IModeLedDaemon _modeLedDaemon;
    private readonly IPowerPlanWatcher _powerPlanWatcher;
    private readonly IProcessSnapshotProvider _processSnapshotProvider;
    private readonly IWindowsKeyFilter _windowsKeyFilter;
    private readonly IAcerBatteryWmi? _batteryWmi;
    private readonly IRgbAnimationEngine? _rgbAnimationEngine;
    private readonly IAudioPresetController? _audioPresets;

    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private AppConfig? _config;
    private string _baseScenarioId = string.Empty;
    private string _activeScenarioId = string.Empty;
    private bool _isAutoMatchedScenario;
    private ThermalMode? _manualModeOverride;
    private bool _isOnAcPower;
    private bool _hasAppliedConfig;
    private bool _pendingGlobalHardwareSync;
    private bool _refreshRateOverridden;
    private int? _baselineRefreshRateHz;
    private GpuClockOffset _appliedGpuOc = GpuClockOffset.Stock;
    private ActiveRuntimeState _state;
    private ThermalMode? _modeBeforeCurrent;

    // The scenario and DTS sound mode last switched to. The sound mode is set when the scenario (or its preset)
    // changes, not on every re-apply, so a mode picked in the DTS app afterwards isn't undone by unplugging.
    private (string ScenarioId, AudioPreset Preset)? _appliedAudio;
    private int _suspended;
    private int _disposed;

    public ScenarioEngine(
        IAcerGamingWmi gamingWmi,
        INvApiController nvApi,
        IDisplayController display,
        IFanCurveEngine fanCurveEngine,
        IModeLedDaemon modeLedDaemon,
        IPowerPlanWatcher powerPlanWatcher,
        IProcessSnapshotProvider processSnapshotProvider,
        IWindowsKeyFilter windowsKeyFilter,
        IAcerBatteryWmi? batteryWmi = null,
        IRgbAnimationEngine? rgbAnimationEngine = null,
        IAudioPresetController? audioPresets = null)
    {
        ArgumentNullException.ThrowIfNull(gamingWmi);
        ArgumentNullException.ThrowIfNull(nvApi);
        ArgumentNullException.ThrowIfNull(display);
        ArgumentNullException.ThrowIfNull(fanCurveEngine);
        ArgumentNullException.ThrowIfNull(modeLedDaemon);
        ArgumentNullException.ThrowIfNull(powerPlanWatcher);
        ArgumentNullException.ThrowIfNull(processSnapshotProvider);
        ArgumentNullException.ThrowIfNull(windowsKeyFilter);

        _gamingWmi = gamingWmi;
        _nvApi = nvApi;
        _display = display;
        _fanCurveEngine = fanCurveEngine;
        _modeLedDaemon = modeLedDaemon;
        _powerPlanWatcher = powerPlanWatcher;
        _processSnapshotProvider = processSnapshotProvider;
        _windowsKeyFilter = windowsKeyFilter;
        _batteryWmi = batteryWmi;
        _rgbAnimationEngine = rgbAnimationEngine;
        _audioPresets = audioPresets;

        _isOnAcPower = powerPlanWatcher.IsOnAcPower;
        _state = new ActiveRuntimeState(
            ActiveScenarioId: string.Empty,
            IsAutoMatchedScenario: false,
            ActiveMode: ThermalMode.Balanced,
            ManualModeOverride: null,
            IsOnAcPower: _isOnAcPower,
            AppliedGpuOc: GpuClockOffset.Stock);

        _powerPlanWatcher.PowerSourceChanged += OnWatcherPowerSourceChanged;
        _powerPlanWatcher.SystemSuspending += OnWatcherSystemSuspending;
        _powerPlanWatcher.SystemResumed += OnWatcherSystemResumed;
    }

    public ActiveRuntimeState State => Volatile.Read(ref _state);

    public event Action<ActiveRuntimeState>? StateChanged;
    public event Action<ThermalMode, string>? ModeNotificationRequested;

    public Task<HardwareResult> ApplyConfigAsync(AppConfig config, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(config);
        ct.ThrowIfCancellationRequested();

        if (config.Scenarios is null || config.Scenarios.Count == 0)
        {
            return Task.FromResult(HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                "AppConfig must contain at least one scenario."));
        }

        return ExecuteLockedAsync(ct, (pending, token) => ApplyFullConfigLockedAsync(config, pending, token));
    }

    private async Task<HardwareResult> ApplyFullConfigLockedAsync(
        AppConfig config,
        PendingEvents pending,
        CancellationToken token)
    {
        Volatile.Write(ref _config, config);
        _isOnAcPower = _powerPlanWatcher.IsOnAcPower;
        _manualModeOverride = null;
        _baseScenarioId = ResolveBaseScenario(config, config.ActiveBaseScenarioId).Id;
        _pendingGlobalHardwareSync = true;

        (ScenarioProfile targetScenario, bool isAutoMatched) = ResolveTargetScenario(config);

        if (Volatile.Read(ref _suspended) != 0)
        {
            SyncLogicalStateWhileSuspended(
                targetScenario,
                isAutoMatched,
                _isOnAcPower,
                manualOverride: null,
                pending);
            return HardwareResult.Ok();
        }

        HardwareResult? firstFailure = null;

        if (_batteryWmi is not null)
        {
            RecordFirstFailure(ref firstFailure, _batteryWmi.SetChargeLimit(config.Global.BatteryChargeLimit80));
        }

        if (Volatile.Read(ref _suspended) != 0)
        {
            SyncLogicalStateWhileSuspended(
                targetScenario,
                isAutoMatched,
                _isOnAcPower,
                manualOverride: null,
                pending);
            return firstFailure ?? HardwareResult.Ok();
        }

        RecordOptionalFailure(ref firstFailure, _display.SetBlueLightLevel(config.Global.BlueLight));
        _modeLedDaemon.UpdateRules(config.Global.ModeLedRules, config.Global.RestoreStockModeLedOnExit);
        _pendingGlobalHardwareSync = false;

        if (Volatile.Read(ref _suspended) != 0)
        {
            if (config.Global.BlueLight != BlueLightLevel.Off)
            {
                _ = _display.RestoreGammaRamp();
            }

            _pendingGlobalHardwareSync = true;
            SyncLogicalStateWhileSuspended(
                targetScenario,
                isAutoMatched,
                _isOnAcPower,
                manualOverride: null,
                pending);
            return firstFailure ?? HardwareResult.Ok();
        }

        HardwareResult applyResult = await ApplyScenarioCoreAsync(
            config,
            targetScenario,
            isAutoMatched,
            _isOnAcPower,
            manualOverride: null,
            pending,
            OsNotificationPolicy.None,
            forceStateChanged: true,
            token).ConfigureAwait(false);

        if (Volatile.Read(ref _suspended) != 0)
        {
            _pendingGlobalHardwareSync = true;
            SyncLogicalStateWhileSuspended(
                targetScenario,
                isAutoMatched,
                _isOnAcPower,
                manualOverride: null,
                pending);
        }

        RecordFirstFailure(ref firstFailure, applyResult);
        return firstFailure ?? HardwareResult.Ok();
    }

    /// <summary>
    /// Applies a config that differs from the applied one only in keyboard lighting and Mode LED settings
    /// (<see cref="AppConfigChanges.OnlyLightingChanged"/>): the active scenario's lighting and the Mode LED rule for the
    /// current mode. Unlike <see cref="ApplyConfigAsync"/> it doesn't set the thermal mode again, which makes the EC play
    /// its preset flash on the Mode button and the keyboard and holds software keyboard frames for
    /// <see cref="PresetFlash.Duration"/>, so a lighting change shows at once. Before any config has been applied it's
    /// <see cref="ApplyConfigAsync"/>.
    /// </summary>
    public Task<HardwareResult> ApplyLightingAsync(AppConfig config, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(config);
        ct.ThrowIfCancellationRequested();

        if (config.Scenarios is null || config.Scenarios.Count == 0)
        {
            return Task.FromResult(HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                "AppConfig must contain at least one scenario."));
        }

        if (!Volatile.Read(ref _hasAppliedConfig) || _config is null)
        {
            return ApplyConfigAsync(config, ct);
        }

        return ExecuteLockedAsync(ct, async (pending, token) =>
        {
            if (!_hasAppliedConfig || _config is null)
            {
                // Lost a race with whatever applies the first config: nothing to keep, so apply it in full.
                return await ApplyFullConfigLockedAsync(config, pending, token).ConfigureAwait(false);
            }

            Volatile.Write(ref _config, config);
            _modeLedDaemon.UpdateRules(config.Global.ModeLedRules, config.Global.RestoreStockModeLedOnExit);

            // While suspended the resume re-applies the whole scenario, with this config.
            if (Volatile.Read(ref _suspended) != 0)
            {
                return HardwareResult.Ok();
            }

            HardwareResult? firstFailure = null;
            ScenarioProfile active = GetActiveScenarioLocked(config);
            if (_rgbAnimationEngine is not null)
            {
                RecordOptionalFailure(ref firstFailure, _rgbAnimationEngine.ApplyLighting(active.Lighting, _isOnAcPower));
            }

            HardwareResult ledResult = await _modeLedDaemon.ApplyForModeAsync(
                _state.ActiveMode,
                waitSettleDelay: false,
                token).ConfigureAwait(false);
            RecordOptionalFailure(ref firstFailure, ledResult);
            return firstFailure ?? HardwareResult.Ok();
        });
    }

    public Task<HardwareResult> SelectBaseScenarioAsync(string scenarioId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(scenarioId))
        {
            return Task.FromResult(HardwareResult.Fail(HardwareStatus.InvalidArgument, "Scenario ID cannot be empty."));
        }

        return ExecuteLockedAsync(ct, async (pending, token) =>
        {
            if (_config is null)
            {
                return HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "ScenarioEngine has not been initialized with an AppConfig.");
            }

            ScenarioProfile? selected = FindScenarioById(_config, scenarioId);
            if (selected is null)
            {
                return HardwareResult.Fail(
                    HardwareStatus.InvalidArgument,
                    $"Unknown scenario ID '{scenarioId}'.");
            }

            _baseScenarioId = selected.Id;

            if (_isAutoMatchedScenario)
            {
                return HardwareResult.Ok();
            }

            _manualModeOverride = null;

            if (Volatile.Read(ref _suspended) != 0)
            {
                SyncLogicalStateWhileSuspended(
                    selected,
                    isAutoMatched: false,
                    _isOnAcPower,
                    manualOverride: null,
                    pending);
                return HardwareResult.Ok();
            }

            HardwareResult result = await ApplyScenarioCoreAsync(
                _config,
                selected,
                isAutoMatched: false,
                _isOnAcPower,
                manualOverride: null,
                pending,
                OsNotificationPolicy.OnModeOrScenarioChange,
                forceStateChanged: false,
                token).ConfigureAwait(false);

            if (Volatile.Read(ref _suspended) != 0)
            {
                SyncLogicalStateWhileSuspended(
                    selected,
                    isAutoMatched: false,
                    _isOnAcPower,
                    manualOverride: null,
                    pending);
            }

            return result;
        });
    }

    public Task<HardwareResult> EvaluateRunningProcessesAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref _suspended) != 0)
        {
            return Task.FromResult(HardwareResult.Ok());
        }

        return ExecuteLockedAsync(ct, async (pending, token) =>
        {
            if (_config is null)
            {
                return HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "ScenarioEngine has not been initialized with an AppConfig.");
            }

            if (Volatile.Read(ref _suspended) != 0)
            {
                return HardwareResult.Ok();
            }

            (ScenarioProfile targetScenario, bool isAutoMatched) = ResolveTargetScenario(_config);

            if (_hasAppliedConfig &&
                string.Equals(targetScenario.Id, _activeScenarioId, StringComparison.OrdinalIgnoreCase) &&
                isAutoMatched == _isAutoMatchedScenario)
            {
                return HardwareResult.Ok();
            }

            _manualModeOverride = null;

            HardwareResult result = await ApplyScenarioCoreAsync(
                _config,
                targetScenario,
                isAutoMatched,
                _isOnAcPower,
                manualOverride: null,
                pending,
                OsNotificationPolicy.OnModeOrScenarioChange,
                forceStateChanged: false,
                token).ConfigureAwait(false);

            if (Volatile.Read(ref _suspended) != 0)
            {
                pending.Notification = null;
            }

            return result;
        });
    }

    public Task<HardwareResult> ApplyManualThermalModeOverrideAsync(
        ThermalMode mode,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (!Enum.IsDefined(mode))
        {
            return Task.FromResult(HardwareResult.Fail(HardwareStatus.InvalidArgument, $"Unknown thermal mode '{mode}'."));
        }

        return ExecuteLockedAsync(ct, (pending, token) =>
        {
            if (_config is null)
            {
                return Task.FromResult(HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "ScenarioEngine has not been initialized with an AppConfig."));
            }

            return ApplyManualModeLockedAsync(mode, pending, token);
        });
    }

    /// <summary>
    /// Handles a press of the laptop's Mode key as <see cref="GlobalHardwareConfig.ModeKeyBehavior"/> says: the next mode
    /// in the cycle, or Turbo on/off. The new mode is a manual override, like picking it in the popup.
    /// </summary>
    public Task<HardwareResult> HandleModeKeyPressAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        return ExecuteLockedAsync(ct, (pending, token) =>
        {
            if (_config is null)
            {
                return Task.FromResult(HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "ScenarioEngine has not been initialized with an AppConfig."));
            }

            if (Volatile.Read(ref _suspended) != 0)
            {
                return Task.FromResult(HardwareResult.Ok());
            }

            ThermalMode current = _state.ActiveMode;
            ThermalMode target = _config.Global.ModeKeyBehavior == ModeKeyBehavior.TurboToggle
                ? ResolveTurboToggleTarget(_config, current)
                : NextCycleMode(current, _isOnAcPower);

            return ApplyManualModeLockedAsync(target, pending, token);
        });
    }

    /// <summary>The mode after <paramref name="current"/> in the Mode key's cycle (PredatorSense's order on AC).</summary>
    internal static ThermalMode NextCycleMode(ThermalMode current, bool isOnAcPower)
    {
        ThermalMode[] order = isOnAcPower ? AcModeKeyCycle : BatteryModeKeyCycle;
        int index = Array.IndexOf(order, current);
        if (index >= 0)
        {
            return order[(index + 1) % order.Length];
        }

        // A mode that isn't in the cycle (Eco on AC) moves on to the next faster one that is.
        foreach (ThermalMode mode in order)
        {
            if (mode > current)
            {
                return mode;
            }
        }

        return order[0];
    }

    /// <summary>
    /// Turbo On/Off: Turbo (Performance on battery, where Turbo isn't allowed) unless that's the current mode;
    /// otherwise back to the mode used before it. When that one isn't usable now, the scenario's own mode, or Balanced.
    /// </summary>
    private ThermalMode ResolveTurboToggleTarget(AppConfig config, ThermalMode current)
    {
        ThermalMode boost = _isOnAcPower ? ThermalMode.Turbo : ThermalMode.Performance;
        if (current != boost)
        {
            return boost;
        }

        if (_modeBeforeCurrent is { } before && before != boost && (_isOnAcPower || before != ThermalMode.Turbo))
        {
            return before;
        }

        ThermalMode scenarioMode = ResolveEffectiveMode(GetActiveScenarioLocked(config), _isOnAcPower, manualOverride: null);
        return scenarioMode != boost ? scenarioMode : ThermalMode.Balanced;
    }

    private async Task<HardwareResult> ApplyManualModeLockedAsync(
        ThermalMode mode,
        PendingEvents pending,
        CancellationToken token)
    {
        AppConfig config = _config!;
        if (!_isOnAcPower && mode == ThermalMode.Turbo)
        {
            return HardwareResult.Fail(
                HardwareStatus.RejectedByFirmware,
                "Turbo thermal mode requires AC power.");
        }

        if (Volatile.Read(ref _suspended) != 0)
        {
            return HardwareResult.Ok();
        }

        ScenarioProfile activeScenario = GetActiveScenarioLocked(config);
        HardwareResult wmiResult = SetThermalModeLocked(mode);
        if (!wmiResult.IsOk)
        {
            return wmiResult;
        }

        if (Volatile.Read(ref _suspended) != 0)
        {
            return HardwareResult.Ok();
        }

        HardwareResult? firstFailure = null;
        HardwareResult ocResult = ApplyGpuOverclock(
            config,
            activeScenario,
            mode,
            _isOnAcPower,
            out GpuClockOffset appliedGpuOc);
        RecordOptionalFailure(ref firstFailure, ocResult);

        if (Volatile.Read(ref _suspended) != 0)
        {
            return HardwareResult.Ok();
        }

        ActiveRuntimeState previousState = _state;
        _manualModeOverride = mode;
        ActiveRuntimeState nextState = new(
            ActiveScenarioId: activeScenario.Id,
            IsAutoMatchedScenario: _isAutoMatchedScenario,
            ActiveMode: mode,
            ManualModeOverride: mode,
            IsOnAcPower: _isOnAcPower,
            AppliedGpuOc: appliedGpuOc);
        PublishStateLocked(nextState);

        if (nextState != previousState)
        {
            pending.ChangedState = nextState;
        }

        if (config.Global.ShowModeOsd)
        {
            pending.Notification = (mode, GetScenarioDisplayName(activeScenario));
        }

        HardwareResult ledResult = await _modeLedDaemon.ApplyForModeAsync(
            mode,
            waitSettleDelay: false,
            token).ConfigureAwait(false);
        RecordOptionalFailure(ref firstFailure, ledResult);

        if (Volatile.Read(ref _suspended) != 0)
        {
            pending.Notification = null;
        }

        return firstFailure ?? HardwareResult.Ok();
    }

    public Task<HardwareResult> SyncExternalWmiModeIfChangedAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        return ExecuteLockedAsync(ct, (pending, _) =>
        {
            if (_config is null)
            {
                return Task.FromResult(HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "ScenarioEngine has not been initialized with an AppConfig."));
            }

            if (Volatile.Read(ref _suspended) != 0)
            {
                return Task.FromResult(HardwareResult.Ok());
            }

            HardwareResult<ThermalMode> modeRes = _gamingWmi.GetThermalMode();
            if (!modeRes.IsOk)
            {
                return Task.FromResult(HardwareResult.Ok());
            }

            return Task.FromResult(ApplyExternalModeLocked(modeRes.Value, pending));
        });
    }

    public Task<HardwareResult> SyncExternalThermalModeAsync(
        ThermalMode mode,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (!Enum.IsDefined(mode))
        {
            return Task.FromResult(HardwareResult.Fail(HardwareStatus.InvalidArgument, $"Unknown thermal mode '{mode}'."));
        }

        return ExecuteLockedAsync(ct, (pending, _) =>
        {
            if (_config is null)
            {
                return Task.FromResult(HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "ScenarioEngine has not been initialized with an AppConfig."));
            }

            if (Volatile.Read(ref _suspended) != 0)
            {
                return Task.FromResult(HardwareResult.Ok());
            }

            return Task.FromResult(ApplyExternalModeLocked(mode, pending));
        });
    }

    private HardwareResult ApplyExternalModeLocked(ThermalMode mode, PendingEvents pending)
    {
        if (_state.ActiveMode == mode && _manualModeOverride == mode)
        {
            return HardwareResult.Ok();
        }

        ScenarioProfile activeScenario = GetActiveScenarioLocked(_config!);
        HardwareResult ocResult = ApplyGpuOverclock(
            _config!,
            activeScenario,
            mode,
            _isOnAcPower,
            out GpuClockOffset appliedGpuOc);

        ActiveRuntimeState previousState = _state;
        _manualModeOverride = mode;
        ActiveRuntimeState nextState = new(
            ActiveScenarioId: activeScenario.Id,
            IsAutoMatchedScenario: _isAutoMatchedScenario,
            ActiveMode: mode,
            ManualModeOverride: mode,
            IsOnAcPower: _isOnAcPower,
            AppliedGpuOc: appliedGpuOc);
        PublishStateLocked(nextState);

        if (nextState != previousState)
        {
            pending.ChangedState = nextState;
        }

        if (_config!.Global.ShowModeOsd && nextState.ActiveMode != previousState.ActiveMode)
        {
            pending.Notification = (mode, GetScenarioDisplayName(activeScenario));
        }

        return ocResult;
    }

    public Task<HardwareResult> ClearManualModeOverrideAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        return ExecuteLockedAsync(ct, async (pending, token) =>
        {
            if (_config is null)
            {
                return HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "ScenarioEngine has not been initialized with an AppConfig.");
            }

            if (!_manualModeOverride.HasValue)
            {
                return HardwareResult.Ok();
            }

            ScenarioProfile activeScenario = GetActiveScenarioLocked(_config);
            _manualModeOverride = null;

            if (Volatile.Read(ref _suspended) != 0)
            {
                SyncLogicalStateWhileSuspended(
                    activeScenario,
                    _isAutoMatchedScenario,
                    _isOnAcPower,
                    manualOverride: null,
                    pending);
                return HardwareResult.Ok();
            }

            HardwareResult result = await ApplyScenarioCoreAsync(
                _config,
                activeScenario,
                _isAutoMatchedScenario,
                _isOnAcPower,
                manualOverride: null,
                pending,
                OsNotificationPolicy.OnModeChangeOnly,
                forceStateChanged: false,
                token).ConfigureAwait(false);

            if (Volatile.Read(ref _suspended) != 0)
            {
                SyncLogicalStateWhileSuspended(
                    activeScenario,
                    _isAutoMatchedScenario,
                    _isOnAcPower,
                    manualOverride: null,
                    pending);
            }

            return result;
        });
    }

    public Task<HardwareResult> HandlePowerSourceChangedAsync(bool onAcPower, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        return ExecuteLockedAsync(ct, async (pending, token) =>
        {
            if (_isOnAcPower == onAcPower && _hasAppliedConfig)
            {
                return HardwareResult.Ok();
            }

            _isOnAcPower = onAcPower;
            _manualModeOverride = null;

            if (_config is null)
            {
                ActiveRuntimeState updated = _state with
                {
                    IsOnAcPower = onAcPower,
                    ManualModeOverride = null,
                    AppliedGpuOc = _appliedGpuOc,
                };
                if (updated != _state)
                {
                    PublishStateLocked(updated);
                    pending.ChangedState = updated;
                }

                return HardwareResult.Ok();
            }

            ScenarioProfile activeScenario = GetActiveScenarioLocked(_config);

            if (Volatile.Read(ref _suspended) != 0)
            {
                SyncLogicalStateWhileSuspended(
                    activeScenario,
                    _isAutoMatchedScenario,
                    onAcPower,
                    manualOverride: null,
                    pending);
                return HardwareResult.Ok();
            }

            HardwareResult result = await ApplyScenarioCoreAsync(
                _config,
                activeScenario,
                _isAutoMatchedScenario,
                onAcPower,
                manualOverride: null,
                pending,
                OsNotificationPolicy.OnModeChangeOnly,
                forceStateChanged: false,
                token).ConfigureAwait(false);

            if (Volatile.Read(ref _suspended) != 0)
            {
                SyncLogicalStateWhileSuspended(
                    activeScenario,
                    _isAutoMatchedScenario,
                    onAcPower,
                    manualOverride: null,
                    pending);
            }

            return result;
        });
    }

    public HardwareResult HandleSystemSuspending()
    {
        ThrowIfDisposed();
        Volatile.Write(ref _suspended, 1);

        HardwareResult fanResult = _fanCurveEngine.OnSystemSuspending();
        _rgbAnimationEngine?.OnSystemSuspending();
        _modeLedDaemon.OnSystemSuspending();

        AppConfig? config = Volatile.Read(ref _config);
        if (config is not null && config.Global.BlueLight != BlueLightLevel.Off)
        {
            _ = _display.RestoreGammaRamp();
        }

        return fanResult;
    }

    public Task<HardwareResult> HandleSystemResumedAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        return ExecuteLockedAsync(ct, async (pending, token) =>
        {
            Volatile.Write(ref _suspended, 0);
            bool currentAc = _powerPlanWatcher.IsOnAcPower;
            if (currentAc != _isOnAcPower)
            {
                _isOnAcPower = currentAc;
                _manualModeOverride = null;
            }

            if (_config is null)
            {
                ActiveRuntimeState updated = _state with
                {
                    IsOnAcPower = currentAc,
                    ManualModeOverride = _manualModeOverride,
                };
                if (updated != _state)
                {
                    PublishStateLocked(updated);
                    pending.ChangedState = updated;
                }

                HardwareResult resumeFanResult = _fanCurveEngine.OnSystemResumed();
                _rgbAnimationEngine?.OnSystemResumed(currentAc);
                if (Volatile.Read(ref _suspended) != 0)
                {
                    _ = _fanCurveEngine.OnSystemSuspending();
                    _rgbAnimationEngine?.OnSystemSuspending();
                    return HardwareResult.Ok();
                }

                return resumeFanResult;
            }

            HardwareResult? firstFailure = null;

            if (_pendingGlobalHardwareSync)
            {
                if (_batteryWmi is not null)
                {
                    RecordFirstFailure(ref firstFailure, _batteryWmi.SetChargeLimit(_config.Global.BatteryChargeLimit80));
                }

                if (Volatile.Read(ref _suspended) != 0)
                {
                    return HardwareResult.Ok();
                }

                RecordOptionalFailure(ref firstFailure, _display.SetBlueLightLevel(_config.Global.BlueLight));
                _modeLedDaemon.UpdateRules(_config.Global.ModeLedRules, _config.Global.RestoreStockModeLedOnExit);
                _pendingGlobalHardwareSync = false;

                if (Volatile.Read(ref _suspended) != 0)
                {
                    if (_config.Global.BlueLight != BlueLightLevel.Off)
                    {
                        _ = _display.RestoreGammaRamp();
                    }

                    return HardwareResult.Ok();
                }
            }
            else if (_config.Global.BlueLight != BlueLightLevel.Off)
            {
                RecordOptionalFailure(ref firstFailure, _display.SetBlueLightLevel(_config.Global.BlueLight));

                if (Volatile.Read(ref _suspended) != 0)
                {
                    _ = _display.RestoreGammaRamp();
                    return HardwareResult.Ok();
                }
            }

            _rgbAnimationEngine?.OnSystemResumed(currentAc, applyImmediately: false);
            _modeLedDaemon.OnSystemResumed();

            (ScenarioProfile targetScenario, bool isAutoMatched) = ResolveTargetScenario(_config);

            if (!string.Equals(targetScenario.Id, _activeScenarioId, StringComparison.OrdinalIgnoreCase) ||
                isAutoMatched != _isAutoMatchedScenario)
            {
                _manualModeOverride = null;
            }

            HardwareResult applyResult = await ApplyScenarioCoreAsync(
                _config,
                targetScenario,
                isAutoMatched,
                _isOnAcPower,
                _manualModeOverride,
                pending,
                OsNotificationPolicy.OnModeOrScenarioChange,
                forceStateChanged: false,
                token).ConfigureAwait(false);

            RecordFirstFailure(ref firstFailure, applyResult);
            return firstFailure ?? HardwareResult.Ok();
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _powerPlanWatcher.PowerSourceChanged -= OnWatcherPowerSourceChanged;
        _powerPlanWatcher.SystemSuspending -= OnWatcherSystemSuspending;
        _powerPlanWatcher.SystemResumed -= OnWatcherSystemResumed;

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _disposeCts.Dispose();
        }
    }

    private async Task<HardwareResult> ExecuteLockedAsync(
        CancellationToken callerToken,
        Func<PendingEvents, CancellationToken, Task<HardwareResult>> operation)
    {
        using var linkedCts = CreateLinkedDisposeCts(callerToken);
        var pending = new PendingEvents();
        bool completed = false;
        HardwareResult result;

        try
        {
            await WaitOperationLockAsync(linkedCts.Token, callerToken).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                result = await operation(pending, linkedCts.Token).ConfigureAwait(false);
                completed = true;
            }
            finally
            {
                _operationLock.Release();
            }
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(ScenarioEngine));
        }
        catch (OperationCanceledException)
        {
            RaiseEvents(pending.ChangedState, notification: null);
            throw;
        }

        if (completed)
        {
            RaiseEvents(pending.ChangedState, pending.Notification);
        }

        return result;
    }

    private async Task<HardwareResult> ApplyScenarioCoreAsync(
        AppConfig config,
        ScenarioProfile scenario,
        bool isAutoMatched,
        bool isOnAcPower,
        ThermalMode? manualOverride,
        PendingEvents pending,
        OsNotificationPolicy notificationPolicy,
        bool forceStateChanged,
        CancellationToken ct)
    {
        if (Volatile.Read(ref _suspended) != 0)
        {
            return HardwareResult.Ok();
        }

        HardwareResult? firstFailure = null;
        ThermalMode effectiveMode = ResolveEffectiveMode(scenario, isOnAcPower, manualOverride);

        RecordFirstFailure(ref firstFailure, SetThermalModeLocked(effectiveMode));

        if (Volatile.Read(ref _suspended) != 0)
        {
            return HardwareResult.Ok();
        }

        RecordFirstFailure(ref firstFailure, ApplyScenarioFans(scenario));

        if (Volatile.Read(ref _suspended) != 0)
        {
            _ = _fanCurveEngine.OnSystemSuspending();
            return HardwareResult.Ok();
        }

        HardwareResult ocResult = ApplyGpuOverclock(
            config,
            scenario,
            effectiveMode,
            isOnAcPower,
            out GpuClockOffset appliedGpuOc);
        RecordOptionalFailure(ref firstFailure, ocResult);

        if (Volatile.Read(ref _suspended) != 0)
        {
            return HardwareResult.Ok();
        }

        RecordOptionalFailure(ref firstFailure, ApplyScenarioRefreshRate(config, scenario, isOnAcPower));

        if (Volatile.Read(ref _suspended) != 0)
        {
            return HardwareResult.Ok();
        }

        RecordFirstFailure(ref firstFailure, _windowsKeyFilter.SetLocked(scenario.LockWindowsKey));

        if (Volatile.Read(ref _suspended) != 0)
        {
            return HardwareResult.Ok();
        }

        if (_rgbAnimationEngine is not null)
        {
            RecordOptionalFailure(ref firstFailure, _rgbAnimationEngine.ApplyLighting(scenario.Lighting, isOnAcPower));
            if (Volatile.Read(ref _suspended) != 0)
            {
                _rgbAnimationEngine.OnSystemSuspending();
                return HardwareResult.Ok();
            }
        }

        RecordOptionalFailure(ref firstFailure, ApplyScenarioAudioPreset(scenario));

        if (Volatile.Read(ref _suspended) != 0)
        {
            return HardwareResult.Ok();
        }

        ActiveRuntimeState previousState = _state;
        _activeScenarioId = scenario.Id;
        _isAutoMatchedScenario = isAutoMatched;
        _hasAppliedConfig = true;

        ActiveRuntimeState nextState = new(
            ActiveScenarioId: scenario.Id,
            IsAutoMatchedScenario: isAutoMatched,
            ActiveMode: effectiveMode,
            ManualModeOverride: manualOverride,
            IsOnAcPower: isOnAcPower,
            AppliedGpuOc: appliedGpuOc);
        PublishStateLocked(nextState);

        if (forceStateChanged || nextState != previousState)
        {
            pending.ChangedState = nextState;
        }

        if (config.Global.ShowModeOsd && ShouldNotifyOsd(notificationPolicy, previousState, nextState))
        {
            pending.Notification = (effectiveMode, GetScenarioDisplayName(scenario));
        }

        HardwareResult ledResult = await _modeLedDaemon.ApplyForModeAsync(
            effectiveMode,
            waitSettleDelay: false,
            ct).ConfigureAwait(false);
        RecordOptionalFailure(ref firstFailure, ledResult);

        if (Volatile.Read(ref _suspended) != 0)
        {
            pending.Notification = null;
        }

        return firstFailure ?? HardwareResult.Ok();
    }

    /// <summary>
    /// Sets the thermal mode with software keyboard frames held. Setting the mode, even to the one it already has, makes
    /// the EC play its preset flash on the Mode button and the keyboard, and keyboard frames sent during it once hung
    /// the lighting controller until a full shutdown (see <see cref="PresetFlash"/>). Frames stop before the
    /// call, so none is on its way when the flash starts, and stay stopped until the flash is over.
    /// </summary>
    private HardwareResult SetThermalModeLocked(ThermalMode mode)
    {
        _modeLedDaemon.BeginAppModeTransition(mode);
        _rgbAnimationEngine?.HoldForPresetFlash(PresetFlash.Duration);
        HardwareResult result = _gamingWmi.SetThermalMode(mode);

        // The flash starts about 0.1 s after the call returns, however long the call took. Held even when the call
        // failed: the EC may have taken the mode anyway.
        _rgbAnimationEngine?.HoldForPresetFlash(PresetFlash.Duration);
        return result;
    }

    private HardwareResult ApplyScenarioAudioPreset(ScenarioProfile scenario)
    {
        if (_audioPresets is null || scenario.AudioPreset is not { } preset)
        {
            _appliedAudio = null;
            return HardwareResult.Ok();
        }

        if (_appliedAudio == (scenario.Id, preset))
        {
            return HardwareResult.Ok();
        }

        HardwareResult<AudioPreset> current = _audioPresets.GetPreset();
        HardwareResult result = current.IsOk && current.Value == preset
            ? HardwareResult.Ok()
            : _audioPresets.SetPreset(preset);
        _appliedAudio = result.IsOk ? (scenario.Id, preset) : null;
        return result;
    }

    /// <summary>
    /// Every state change goes through here, so the Mode key's Turbo On/Off knows which mode was active before the
    /// current one, however that one was reached (key, popup, scenario or another program).
    /// </summary>
    private void PublishStateLocked(ActiveRuntimeState nextState)
    {
        ActiveRuntimeState previousState = _state;
        if (nextState.ActiveMode != previousState.ActiveMode)
        {
            _modeBeforeCurrent = previousState.ActiveMode;
        }

        Volatile.Write(ref _state, nextState);
    }

    private void SyncLogicalStateWhileSuspended(
        ScenarioProfile scenario,
        bool isAutoMatched,
        bool isOnAcPower,
        ThermalMode? manualOverride,
        PendingEvents pending)
    {
        ActiveRuntimeState previousState = _state;
        ThermalMode effectiveMode = ResolveEffectiveMode(scenario, isOnAcPower, manualOverride);
        _activeScenarioId = scenario.Id;
        _isAutoMatchedScenario = isAutoMatched;

        ActiveRuntimeState nextState = new(
            ActiveScenarioId: scenario.Id,
            IsAutoMatchedScenario: isAutoMatched,
            ActiveMode: effectiveMode,
            ManualModeOverride: manualOverride,
            IsOnAcPower: isOnAcPower,
            AppliedGpuOc: _appliedGpuOc);
        PublishStateLocked(nextState);

        if (nextState != previousState)
        {
            pending.ChangedState = nextState;
        }

        pending.Notification = null;
    }

    private static bool ShouldNotifyOsd(
        OsNotificationPolicy policy,
        ActiveRuntimeState previousState,
        ActiveRuntimeState nextState) =>
        policy switch
        {
            OsNotificationPolicy.None => false,
            OsNotificationPolicy.OnModeChangeOnly => nextState.ActiveMode != previousState.ActiveMode,
            OsNotificationPolicy.OnModeOrScenarioChange =>
                nextState.ActiveMode != previousState.ActiveMode ||
                !string.Equals(nextState.ActiveScenarioId, previousState.ActiveScenarioId, StringComparison.Ordinal),
            _ => false,
        };

    private HardwareResult ApplyScenarioFans(ScenarioProfile scenario) =>
        scenario.FanMode switch
        {
            FanMode.Auto => _fanCurveEngine.SetAuto(),
            FanMode.Max => _fanCurveEngine.SetMax(),
            FanMode.Custom when !scenario.UseFixedFanSpeed && scenario.CustomFanCurve is not null =>
                _fanCurveEngine.SetCustomCurve(scenario.CustomFanCurve),
            FanMode.Custom =>
                _fanCurveEngine.SetManual(
                    Math.Clamp(scenario.ManualCpuFanPercent, FanCurveEngine.MinFixedFanPercent, 100),
                    Math.Clamp(scenario.ManualGpuFanPercent, FanCurveEngine.MinFixedFanPercent, 100)),
            _ => HardwareResult.Fail(HardwareStatus.InvalidArgument, $"Unknown FanMode '{scenario.FanMode}'."),
        };

    private HardwareResult ApplyGpuOverclock(
        AppConfig config,
        ScenarioProfile scenario,
        ThermalMode effectiveMode,
        bool isOnAcPower,
        out GpuClockOffset appliedGpuOc)
    {
        GpuClockOffset targetOc = GpuClockOffset.Stock;
        if (isOnAcPower)
        {
            if (scenario.GpuOcOverride.HasValue)
            {
                targetOc = scenario.GpuOcOverride.Value;
            }
            else if (config.ModeGpuOcDefaults.TryGetValue(effectiveMode, out GpuClockOffset modeDefault))
            {
                targetOc = modeDefault;
            }
        }

        HardwareResult result = targetOc == GpuClockOffset.Stock
            ? _nvApi.ResetClockOffsets()
            : _nvApi.SetClockOffsets(targetOc);

        if (result.IsOk)
        {
            _appliedGpuOc = targetOc;
        }

        appliedGpuOc = _appliedGpuOc;
        return result;
    }

    private HardwareResult ApplyScenarioRefreshRate(
        AppConfig config,
        ScenarioProfile scenario,
        bool isOnAcPower)
    {
        int? targetHz = null;
        if (!isOnAcPower && config.Global.Auto60HzOnBattery)
        {
            targetHz = BatteryRefreshRateHz;
        }
        else if (scenario.RefreshRateOverrideHz is int overrideHz && overrideHz > 0)
        {
            targetHz = overrideHz;
        }

        if (targetHz.HasValue)
        {
            int? candidateBaseline = _refreshRateOverridden
                ? _baselineRefreshRateHz
                : _display.GetCurrentRefreshRate();

            HardwareResult setResult = _display.SetRefreshRate(targetHz.Value);
            if (setResult.IsOk && !_refreshRateOverridden)
            {
                _baselineRefreshRateHz = candidateBaseline;
                _refreshRateOverridden = true;
            }

            return setResult;
        }

        if (_refreshRateOverridden)
        {
            if (_baselineRefreshRateHz is int hz && hz > 0)
            {
                HardwareResult restoreResult = _display.SetRefreshRate(hz);
                if (restoreResult.IsOk)
                {
                    _refreshRateOverridden = false;
                    _baselineRefreshRateHz = null;
                }

                return restoreResult;
            }

            _refreshRateOverridden = false;
            _baselineRefreshRateHz = null;
        }

        return HardwareResult.Ok();
    }

    private (ScenarioProfile Scenario, bool IsAutoMatched) ResolveTargetScenario(AppConfig config)
    {
        // Listing every process costs a few hundred allocations per tick, so skip it when no scenario links a game.
        bool anyLinkedExecutable = config.Scenarios.Exists(s => s.LinkedExecutables is { Count: > 0 });
        IReadOnlySet<string>? rawRunning = anyLinkedExecutable ? _processSnapshotProvider.GetRunningProcessNames() : null;
        if (rawRunning is not null && rawRunning.Count > 0)
        {
            var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string procName in rawRunning)
            {
                string normalized = WindowsProcessSnapshotProvider.NormalizeExecutableName(procName);
                if (!string.IsNullOrEmpty(normalized))
                {
                    running.Add(normalized);
                }
            }

            if (running.Count > 0)
            {
                foreach (ScenarioProfile scenario in config.Scenarios)
                {
                    if (scenario.LinkedExecutables is null || scenario.LinkedExecutables.Count == 0)
                    {
                        continue;
                    }

                    foreach (string linked in scenario.LinkedExecutables)
                    {
                        string normalizedLinked = WindowsProcessSnapshotProvider.NormalizeExecutableName(linked);
                        if (!string.IsNullOrEmpty(normalizedLinked) && running.Contains(normalizedLinked))
                        {
                            return (scenario, true);
                        }
                    }
                }
            }
        }

        string preferredBaseId = string.IsNullOrEmpty(_baseScenarioId)
            ? config.ActiveBaseScenarioId
            : _baseScenarioId;

        return (ResolveBaseScenario(config, preferredBaseId), false);
    }

    private ScenarioProfile GetActiveScenarioLocked(AppConfig config)
    {
        ScenarioProfile? active = FindScenarioById(config, _activeScenarioId);
        return active ?? ResolveBaseScenario(config, _baseScenarioId);
    }

    private static ScenarioProfile ResolveBaseScenario(AppConfig config, string? preferredId)
    {
        if (!string.IsNullOrWhiteSpace(preferredId))
        {
            ScenarioProfile? preferred = FindScenarioById(config, preferredId);
            if (preferred is not null)
            {
                return preferred;
            }
        }

        return FindScenarioById(config, config.ActiveBaseScenarioId)
            ?? FindScenarioById(config, "daily-use")
            ?? config.Scenarios[0];
    }

    private static ScenarioProfile? FindScenarioById(AppConfig config, string? scenarioId)
    {
        if (string.IsNullOrWhiteSpace(scenarioId))
        {
            return null;
        }

        foreach (ScenarioProfile scenario in config.Scenarios)
        {
            if (string.Equals(scenario.Id, scenarioId, StringComparison.OrdinalIgnoreCase))
            {
                return scenario;
            }
        }

        return null;
    }

    private static ThermalMode ResolveEffectiveMode(
        ScenarioProfile scenario,
        bool isOnAcPower,
        ThermalMode? manualOverride)
    {
        ThermalMode resolved = manualOverride ?? (isOnAcPower ? scenario.AcMode : scenario.DcMode);
        if (!isOnAcPower && resolved == ThermalMode.Turbo)
        {
            return ThermalMode.Performance;
        }

        return resolved;
    }

    private static string GetScenarioDisplayName(ScenarioProfile scenario) =>
        string.IsNullOrWhiteSpace(scenario.Name) ? scenario.Id : scenario.Name;

    private static void RecordFirstFailure(ref HardwareResult? firstFailure, HardwareResult result)
    {
        if (!result.IsOk && firstFailure is null)
        {
            firstFailure = result;
        }
    }

    private static void RecordOptionalFailure(ref HardwareResult? firstFailure, HardwareResult result)
    {
        if (!result.IsOk && result.Status != HardwareStatus.Unavailable && firstFailure is null)
        {
            firstFailure = result;
        }
    }

    private async Task WaitOperationLockAsync(CancellationToken linkedToken, CancellationToken callerToken)
    {
        try
        {
            await _operationLock.WaitAsync(linkedToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(ScenarioEngine));
        }
    }

    private CancellationTokenSource CreateLinkedDisposeCts(CancellationToken callerToken)
    {
        ThrowIfDisposed();
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(callerToken, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(ScenarioEngine));
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private void RaiseEvents(
        ActiveRuntimeState? changedState,
        (ThermalMode Mode, string ScenarioName)? notification)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (changedState is not null)
        {
            StateChanged?.Invoke(changedState);
        }

        if (notification.HasValue && Volatile.Read(ref _disposed) == 0)
        {
            ModeNotificationRequested?.Invoke(notification.Value.Mode, notification.Value.ScenarioName);
        }
    }

    private void OnWatcherPowerSourceChanged(bool onAcPower)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _ = HandlePowerSourceChangedSafeAsync(onAcPower);
    }

    private void OnWatcherSystemSuspending()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _ = HandleSystemSuspending();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"ScenarioEngine suspend handler error: {ex.Message}");
        }
    }

    private void OnWatcherSystemResumed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _ = HandleSystemResumedSafeAsync();
    }

    private async Task HandlePowerSourceChangedSafeAsync(bool onAcPower)
    {
        try
        {
            _ = await HandlePowerSourceChangedAsync(onAcPower).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"ScenarioEngine power source change handler error: {ex.Message}");
        }
    }

    private async Task HandleSystemResumedSafeAsync()
    {
        try
        {
            _ = await HandleSystemResumedAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"ScenarioEngine resume handler error: {ex.Message}");
        }
    }
}
