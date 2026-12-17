using System.IO;
using System.Windows;
using System.Windows.Threading;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.ViewModels;
using PredatorHelper.App.Views;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Services;

namespace PredatorHelper.App.Services;

public sealed class WindowCoordinator : IDisposable
{
    private readonly AppRuntimeHost _host;
    private readonly TrayIconHost _trayIcon;
    private readonly Action<Action> _marshalToUi;

    private MainPopupViewModel? _popupViewModel;
    private PopupWindow? _popupWindow;
    private IDisposable? _popupTelemetryLease;
    private OsdToastWindow? _osdToastWindow;
    private OverlayWindow? _overlayWindow;
    private OverlayViewModel? _overlayViewModel;

    private FansGpuWindow? _fansGpuWindow;
    private RgbStudioWindow? _rgbStudioWindow;
    private ScenariosWindow? _scenariosWindow;
    private MonitoringWindow? _monitoringWindow;
    private AcerServicesWindow? _acerServicesWindow;

    private readonly UpdateChecker _updateChecker = new();
    private bool _updateCheckRunning;
    private bool _disposed;

    /// <summary>The app's command line, passed on to the new copy after an update.</summary>
    public IReadOnlyList<string> StartupArguments { get; init; } = [];

    public WindowCoordinator(AppRuntimeHost host, TrayIconHost trayIcon, Action<Action>? marshalToUi = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _trayIcon = trayIcon ?? throw new ArgumentNullException(nameof(trayIcon));
        _marshalToUi = UiMarshal.Resolve(marshalToUi);

        _trayIcon.EnsureContextMenu(_trayIcon.BuildDefaultContextMenu());
        _trayIcon.LeftClickRequested += TogglePopup;
        _trayIcon.QuickModeRequested += OnTrayQuickModeRequested;
        _trayIcon.FansWindowRequested += OpenFansGpu;
        _trayIcon.RgbWindowRequested += OpenRgbStudio;
        _trayIcon.ScenariosWindowRequested += OpenScenarios;
        _trayIcon.MonitoringWindowRequested += OpenMonitoring;
        _trayIcon.AcerServicesWindowRequested += OpenAcerServices;
        _trayIcon.CheckForUpdatesRequested += OnTrayCheckForUpdatesRequested;
        _trayIcon.OverlayToggleRequested += ToggleOverlay;

        _host.PopupToggleRequested += OnHostPopupToggleRequested;
        _host.OverlayToggleRequested += ToggleOverlay;
        _host.ScenarioEngine.StateChanged += OnScenarioStateChanged;
        _host.ScenarioEngine.ModeNotificationRequested += OnModeNotificationRequested;
        _host.TelemetryUpdated += OnTelemetryUpdated;

        UpdateTrayState(_host.ScenarioEngine.State, _host.CurrentTelemetry);
    }

    public void TogglePopup()
    {
        _marshalToUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (_popupWindow is { } existing &&
                !existing.IsVisible &&
                (DateTime.UtcNow - existing.LastDeactivatedUtc) < TimeSpan.FromMilliseconds(180))
            {
                // Avoid re-opening when clicking tray icon while popup was open (Deactivated hides first).
                return;
            }

            PopupWindow popup = EnsurePopupWindow();
            if (popup.IsVisible)
            {
                popup.Hide();
            }
            else
            {
                popup.ShowAnchored();
                RefreshPopupSystemStateSoon();
            }
        });
    }

    public void ShowPopup()
    {
        _marshalToUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            EnsurePopupWindow().ShowAnchored();
            RefreshPopupSystemStateSoon();
        });
    }

    /// <summary>Service/Task Scheduler checks run on a worker thread so the popup opens instantly.</summary>
    private void RefreshPopupSystemStateSoon()
    {
        if (!_disposed)
        {
            _ = _popupViewModel?.RefreshSystemStateInBackgroundAsync();
        }
    }

    /// <summary>Shows or hides the in-game overlay (Ctrl + Predator key, or the tray menu).</summary>
    public void ToggleOverlay()
    {
        _marshalToUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (_overlayWindow is null)
            {
                _overlayViewModel = new OverlayViewModel(_host, ForegroundWindow.ProcessId);
                _overlayWindow = new OverlayWindow(_overlayViewModel);
            }

            _overlayWindow.Toggle();
        });
    }

    public void OpenFansGpu() =>
        _marshalToUi(() => OpenOrActivate(() => _fansGpuWindow, v => _fansGpuWindow = v, () => new FansGpuWindow(new FansGpuViewModel(_host))));

    public void OpenRgbStudio() =>
        _marshalToUi(() => OpenOrActivate(() => _rgbStudioWindow, v => _rgbStudioWindow = v, () => new RgbStudioWindow(new RgbStudioViewModel(_host))));

    public void OpenScenarios()
    {
        _marshalToUi(() => OpenOrActivate(() => _scenariosWindow, v => _scenariosWindow = v, () => new ScenariosWindow(new ScenariosViewModel(_host, checkForUpdates: () => _ = CheckForUpdatesAsync(_scenariosWindow), toggleOverlay: ToggleOverlay))));

        // The firmware switches can also be changed by PredatorSense or the BIOS setup; show their current state.
        _ = Task.Run(() =>
        {
            try
            {
                _ = _host.RefreshFirmwareSettings();
            }
            catch (ObjectDisposedException)
            {
                // Shutting down.
            }
        });
    }

    public void OpenMonitoring() =>
        _marshalToUi(() => OpenOrActivate(() => _monitoringWindow, v => _monitoringWindow = v, () => new MonitoringWindow(new MonitoringViewModel(_host, toggleOverlay: ToggleOverlay))));

    public void OpenAcerServices() =>
        _marshalToUi(() => OpenOrActivate(() => _acerServicesWindow, v => _acerServicesWindow = v, () => new AcerServicesWindow(new AcerServicesViewModel(_host, _host.ServiceBackupJsonPath, _host.InpoutBackupPath))));

    public void CloseAll()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                try
                {
                    dispatcher.Invoke(CloseAllCore);
                }
                catch
                {
                    // Ignore teardown exceptions if dispatcher is shutting down.
                }
            }

            return;
        }

        CloseAllCore();
    }

    private void CloseAllCore()
    {
        SafeClose(_fansGpuWindow);
        _fansGpuWindow = null;

        SafeClose(_rgbStudioWindow);
        _rgbStudioWindow = null;

        SafeClose(_scenariosWindow);
        _scenariosWindow = null;

        SafeClose(_monitoringWindow);
        _monitoringWindow = null;

        SafeClose(_acerServicesWindow);
        _acerServicesWindow = null;

        SafeClose(_osdToastWindow);
        _osdToastWindow = null;

        SafeClose(_overlayWindow);
        _overlayWindow = null;
        try { _overlayViewModel?.Dispose(); } catch { }
        _overlayViewModel = null;

        if (_popupWindow is not null)
        {
            _popupWindow.IsVisibleChanged -= OnPopupVisibleChanged;
            _popupWindow.AllowClose = true;
            SafeClose(_popupWindow);
            _popupWindow = null;
        }

        _popupTelemetryLease?.Dispose();
        _popupTelemetryLease = null;

        try { _popupViewModel?.Dispose(); } catch { }
        _popupViewModel = null;
    }

    /// <summary>The quick panel is hidden rather than closed, so its live readings follow its visibility.</summary>
    private void OnPopupVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && !_disposed)
        {
            _popupTelemetryLease ??= _host.RequestTelemetryDetail(TelemetryDetail.LiveSensors);
        }
        else
        {
            _popupTelemetryLease?.Dispose();
            _popupTelemetryLease = null;
        }
    }

    private static void SafeClose(Window? window)
    {
        if (window is null)
        {
            return;
        }

        try { window.Close(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _trayIcon.LeftClickRequested -= TogglePopup;
        _trayIcon.QuickModeRequested -= OnTrayQuickModeRequested;
        _trayIcon.FansWindowRequested -= OpenFansGpu;
        _trayIcon.RgbWindowRequested -= OpenRgbStudio;
        _trayIcon.ScenariosWindowRequested -= OpenScenarios;
        _trayIcon.MonitoringWindowRequested -= OpenMonitoring;
        _trayIcon.AcerServicesWindowRequested -= OpenAcerServices;
        _trayIcon.CheckForUpdatesRequested -= OnTrayCheckForUpdatesRequested;
        _trayIcon.OverlayToggleRequested -= ToggleOverlay;

        _host.PopupToggleRequested -= OnHostPopupToggleRequested;
        _host.OverlayToggleRequested -= ToggleOverlay;
        _host.ScenarioEngine.StateChanged -= OnScenarioStateChanged;
        _host.ScenarioEngine.ModeNotificationRequested -= OnModeNotificationRequested;
        _host.TelemetryUpdated -= OnTelemetryUpdated;

        CloseAll();
        _updateChecker.Dispose();
    }

    private void OnTrayCheckForUpdatesRequested() => _marshalToUi(() => _ = CheckForUpdatesAsync(owner: null));

    /// <summary>
    /// Asks GitHub for the latest release (only when the user clicks Check for Updates) and
    /// reports the result. A newer release offers to open its download page.
    /// </summary>
    public async Task CheckForUpdatesAsync(Window? owner)
    {
        if (_updateCheckRunning || _disposed)
        {
            return;
        }

        _updateCheckRunning = true;
        try
        {
            UpdateCheckResult result = await _updateChecker.CheckAsync();
            if (_disposed)
            {
                return;
            }

            Window? dialogOwner = owner is { IsVisible: true } ? owner : null;
            switch (result.Status)
            {
                case UpdateCheckStatus.UpdateAvailable:
                    await OfferUpdateAsync(result, dialogOwner);
                    break;
                case UpdateCheckStatus.UpToDate:
                    _ = ConfirmDialog.Show(
                        dialogOwner,
                        "You're up to date",
                        result.LatestVersion is null || result.LatestVersion == result.CurrentVersion
                            ? $"PredatorHelper {result.CurrentVersion} is the latest version."
                            : $"You have PredatorHelper {result.CurrentVersion}. The latest release is {result.LatestVersion}.",
                        primaryLabel: "OK",
                        cancelLabel: string.Empty,
                        fallbackOwnerHandle: _trayIcon.Handle);
                    break;
                case UpdateCheckStatus.NoReleases:
                    _ = ConfirmDialog.Show(
                        dialogOwner,
                        "No releases yet",
                        $"No PredatorHelper release has been published yet. You have {result.CurrentVersion}.",
                        primaryLabel: "OK",
                        cancelLabel: string.Empty,
                        fallbackOwnerHandle: _trayIcon.Handle);
                    break;
                default:
                    if (ConfirmDialog.Show(
                            dialogOwner,
                            "Couldn't check for updates",
                            $"{result.Error}{Environment.NewLine}{Environment.NewLine}You can also look for a newer version on the releases page.",
                            primaryLabel: "Open releases page",
                            cancelLabel: "Close",
                            fallbackOwnerHandle: _trayIcon.Handle) == ConfirmDialogResult.Primary)
                    {
                        _ = ShellLauncher.TryOpenUrl(result.ReleaseUrl);
                    }

                    break;
            }
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            // The app exited while the check was still running.
        }
        catch (Exception ex)
        {
            CrashLog.Write("Update check", ex, "Checking for updates failed");
        }
        finally
        {
            _updateCheckRunning = false;
        }
    }

    /// <summary>Shown by the new copy right after an update restarted it.</summary>
    public void ShowUpdateCompleted(string previousVersion) => _marshalToUi(() =>
    {
        if (_disposed)
        {
            return;
        }

        _ = ConfirmDialog.Show(
            null,
            "Update complete",
            $"PredatorHelper is now {AppInfo.DisplayVersion}. You were on {previousVersion}.",
            primaryLabel: "OK",
            cancelLabel: string.Empty,
            fallbackOwnerHandle: _trayIcon.Handle);
    });

    private async Task OfferUpdateAsync(UpdateCheckResult result, Window? owner)
    {
        string intro = $"PredatorHelper {result.LatestVersion} is available. You have {result.CurrentVersion}.";
        UpdatePackage? package = UpdateInstaller.SelectPackage(result, UpdateInstaller.DetectFlavor());
        string? cannotInstall =
            _host.IsSimulated ? "Simulation mode doesn't install updates." :
            UpdateInstaller.IsDevelopmentBuild(result.CurrentVersion) ? "This is a development build, so it doesn't update itself." :
            package is null ? "This release has no package PredatorHelper can install by itself." :
            null;

        if (cannotInstall is not null)
        {
            if (ConfirmDialog.Show(
                    owner,
                    "Update available",
                    $"{intro}{Environment.NewLine}{Environment.NewLine}{cannotInstall} You can download it from the release page.",
                    primaryLabel: "Open release page",
                    cancelLabel: "Later",
                    fallbackOwnerHandle: _trayIcon.Handle) == ConfirmDialogResult.Primary)
            {
                _ = ShellLauncher.TryOpenUrl(result.ReleaseUrl);
            }

            return;
        }

        ConfirmDialogResult choice = ConfirmDialog.Show(
            owner,
            "Update available",
            $"{intro}{Environment.NewLine}{Environment.NewLine}Update now? PredatorHelper downloads the update, checks it, and restarts. Your settings are kept.",
            primaryLabel: "Update now",
            cancelLabel: "Later",
            secondaryLabel: "What's new",
            fallbackOwnerHandle: _trayIcon.Handle);
        if (choice == ConfirmDialogResult.Secondary)
        {
            _ = ShellLauncher.TryOpenUrl(result.ReleaseUrl);
        }
        else if (choice == ConfirmDialogResult.Primary)
        {
            await InstallUpdateAsync(package!, result, owner);
        }
    }

    private async Task InstallUpdateAsync(UpdatePackage package, UpdateCheckResult result, Window? owner)
    {
        string installDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        using var installer = new UpdateInstaller(installDirectory, UpdateInstaller.StagingRootFor(installDirectory));

        string prepared;
        var progressWindow = new UpdateProgressWindow(package.Version, owner, _trayIcon.Handle);
        try
        {
            progressWindow.Show();
            prepared = await installer.PrepareAsync(package, new Progress<double>(progressWindow.SetProgress), progressWindow.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (UpdateException ex)
        {
            ShowUpdateFailed(owner, ex.Message, result.ReleaseUrl);
            return;
        }
        finally
        {
            progressWindow.CloseWithoutCancelling();
        }

        // Same path as Exit in the tray menu: unsaved edits get a chance to be saved first.
        if (!await ConfirmExitAsync())
        {
            installer.DiscardPrepared(prepared);
            return;
        }

        try
        {
            installer.Apply(prepared);
            installer.StartNewVersion(
                result.CurrentVersion,
                UpdateInstaller.PassThroughArguments(StartupArguments)
                    .Where(a => !string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase)));
        }
        catch (UpdateException ex)
        {
            WindowChromeHelper.IsAppExiting = false;
            ShowUpdateFailed(owner, ex.Message, result.ReleaseUrl);
            return;
        }

        CrashLog.Write("Update", null, $"Installed {package.Version}; restarting");
        Application.Current?.Shutdown(0);
    }

    private void ShowUpdateFailed(Window? owner, string message, string releaseUrl)
    {
        if (ConfirmDialog.Show(
                owner is { IsVisible: true } ? owner : null,
                "Update didn't finish",
                $"{message}{Environment.NewLine}{Environment.NewLine}You can also download the new version from the release page.",
                primaryLabel: "Open release page",
                cancelLabel: "Close",
                fallbackOwnerHandle: _trayIcon.Handle) == ConfirmDialogResult.Primary)
        {
            _ = ShellLauncher.TryOpenUrl(releaseUrl);
        }
    }

    private PopupWindow EnsurePopupWindow()
    {
        if (_popupWindow is not null)
        {
            return _popupWindow;
        }

        _popupViewModel = new MainPopupViewModel(
            _host,
            openFansGpu: OpenFansGpu,
            openRgbStudio: OpenRgbStudio,
            openScenarios: OpenScenarios,
            openMonitoring: OpenMonitoring,
            openAcerServices: OpenAcerServices,
            inpoutBackupPath: _host.InpoutBackupPath,
            toggleOverlay: ToggleOverlay);

        // The quick panel hides when it loses focus, so its prompts are owned by the tray icon instead.
        _popupViewModel.Confirm = request => ConfirmDialog.Confirm(null, request, _trayIcon.Handle);

        _popupWindow = new PopupWindow(_popupViewModel);
        _popupWindow.IsVisibleChanged += OnPopupVisibleChanged;
        return _popupWindow;
    }

    /// <summary>
    /// Called before the app exits. If any editor holds unsaved edits, asks once whether to save them,
    /// exit without saving, or stay. Returns true when exiting may proceed.
    /// </summary>
    public async Task<bool> ConfirmExitAsync()
    {
        List<(Window Window, EditorViewModelBase Editor)> dirty = new[] { (Window?)_fansGpuWindow, _rgbStudioWindow, _scenariosWindow }
            .Where(w => w is not null)
            .Select(w => (Window: w!, Editor: w!.DataContext as EditorViewModelBase))
            .Where(t => t.Editor is { HasUnsavedChanges: true })
            .Select(t => (t.Window, t.Editor!))
            .ToList();

        if (dirty.Count == 0)
        {
            WindowChromeHelper.IsAppExiting = true;
            return true;
        }

        Window owner = dirty[0].Window;
        if (owner.WindowState == WindowState.Minimized)
        {
            owner.WindowState = WindowState.Normal;
        }

        owner.Activate();
        string names = string.Join(", ", dirty.Select(d => d.Window.Title.Split(" · ")[0]));
        ConfirmDialogResult choice = ConfirmDialog.Show(
            owner,
            "Save changes before exiting?",
            $"These windows have edits that haven't been applied yet: {names}.",
            primaryLabel: "Save & Exit",
            cancelLabel: "Don't Exit",
            secondaryLabel: "Exit Without Saving");

        switch (choice)
        {
            case ConfirmDialogResult.Primary:
                foreach ((Window _, EditorViewModelBase editor) in dirty)
                {
                    if (!await editor.SaveAllAsync())
                    {
                        // Leave the app running so the user can see the error and decide.
                        return false;
                    }
                }

                WindowChromeHelper.IsAppExiting = true;
                return true;
            case ConfirmDialogResult.Secondary:
                WindowChromeHelper.IsAppExiting = true;
                return true;
            default:
                return false;
        }
    }

    private void OpenOrActivate<TWindow>(Func<TWindow?> getter, Action<TWindow?> setter, Func<TWindow> factory)
        where TWindow : Window
    {
        if (_disposed)
        {
            return;
        }

        TWindow? existing = getter();
        if (existing is not null)
        {
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }

            existing.Activate();
            return;
        }

        TWindow created = factory();
        created.Closed += (_, _) =>
        {
            if (ReferenceEquals(getter(), created))
            {
                setter(null);
            }
        };
        setter(created);
        created.Show();
        created.Activate();
    }

    private void OnTrayQuickModeRequested(ThermalMode mode)
    {
        _ = Task.Run(async () =>
        {
            HardwareResult res = await _host.ScenarioEngine.ApplyManualThermalModeOverrideAsync(mode).ConfigureAwait(false);
            if (!res.IsOk)
            {
                _marshalToUi(() =>
                {
                    if (!_disposed)
                    {
                        // Always surface a rejection: the user clicked the tray menu and expects feedback.
                        _osdToastWindow ??= new OsdToastWindow();
                        _osdToastWindow.ShowWarningToast(
                            $"Can't switch to {ModeVisuals.GetDisplayName(mode)}",
                            res.Message ?? "The mode change was rejected.");
                    }
                });
            }
        });
    }

    private void OnHostPopupToggleRequested() => TogglePopup();

    private void OnScenarioStateChanged(ActiveRuntimeState state) =>
        _marshalToUi(() => UpdateTrayState(state, _host.CurrentTelemetry));

    private void OnTelemetryUpdated(LiveHardwareSnapshot snap) =>
        _marshalToUi(() => UpdateTrayState(_host.ScenarioEngine.State, snap));

    private void OnModeNotificationRequested(ThermalMode mode, string scenarioName) =>
        _marshalToUi(() =>
        {
            if (_disposed || !_host.CurrentConfig.Global.ShowModeOsd)
            {
                return;
            }

            _osdToastWindow ??= new OsdToastWindow();
            _osdToastWindow.ShowModeToast(mode, scenarioName);
        });

    private void UpdateTrayState(ActiveRuntimeState state, LiveHardwareSnapshot snap)
    {
        if (_disposed)
        {
            return;
        }

        string cpu = snap.Thermal?.CpuTempC is int ct ? $"CPU {ct}C" : "CPU --";
        string gpu = snap.Gpu?.TemperatureC is int gt ? $"GPU {gt}C" : snap.Thermal?.GpuTempC is int gt2 ? $"GPU {gt2}C" : "GPU --";
        string app = _host.IsSimulated ? "PredatorHelper (Simulated)" : "PredatorHelper";
        string tip = $"{app} · {ModeVisuals.GetDisplayName(state.ActiveMode)} · {cpu} / {gpu}";
        _trayIcon.SetModeState(state.ActiveMode, tip);
    }
}
