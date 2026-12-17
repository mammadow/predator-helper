using System.IO;
using System.Windows;
using System.Windows.Threading;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.App.Views;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Services;

namespace PredatorHelper.App;

public partial class App : Application
{
    private const string SimulatedMutexName = @"Local\PredatorHelper_Simulated_SingleInstance";
    private const string SimulatedWakeupEventName = @"Local\PredatorHelper_Simulated_ShowPopupEvent";

    private SingleInstanceGuard? _singleInstanceGuard;
    private AppRuntimeHost? _runtimeHost;
    private TrayIconHost? _trayIconHost;
    private WindowCoordinator? _windowCoordinator;
    private int _cleanedUp;

    /// <summary>
    /// <c>--simulate</c> (alias <c>--preview</c>) runs the full UI on in-memory simulated hardware with
    /// a sandboxed config, so the app can be previewed without touching WMI, the EC, NVAPI or services.
    /// </summary>
    internal static bool IsSimulateArg(string arg) =>
        string.Equals(arg, "--simulate", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(arg, "--preview", StringComparison.OrdinalIgnoreCase);

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool simulate = e.Args.Any(IsSimulateArg);
        bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        string? updatedFrom = UpdateInstaller.ReadUpdatedFrom(e.Args);

        // Started by an update: let the previous copy finish shutting down (it hands the fans back to
        // firmware Auto and releases the EC) before this one takes over the hardware.
        UpdateInstaller.WaitForPreviousInstance(e.Args, TimeSpan.FromSeconds(30));

        _singleInstanceGuard = simulate
            ? new SingleInstanceGuard(SimulatedMutexName, SimulatedWakeupEventName)
            : new SingleInstanceGuard();
        if (!_singleInstanceGuard.IsPrimaryInstance)
        {
            _singleInstanceGuard.SignalPrimaryWakeup();
            Shutdown(0);
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        SessionEnding += OnSessionEnding;

        string? simulationSandbox = null;
        HardwareCompatibilityReport? hardware = null;
        if (simulate)
        {
            simulationSandbox = Path.Combine(Path.GetTempPath(), "PredatorHelper-Simulated");
            CrashLog.LogDirectory = Path.Combine(simulationSandbox, "logs");
        }
        else
        {
            // Read-only model/BIOS check, done before anything below can reach the firmware.
            // --simulate skips it because simulated hardware never touches WMI or the EC.
            hardware = HardwareCompatibility.Check(new WmiSystemIdentityReader());
        }

        string machine = hardware is null ? string.Empty : HardwareWarning.DescribeForLog(hardware) + ", ";
        CrashLog.Write(
            "Startup",
            null,
            $"PredatorHelper {AppInfo.DisplayVersion}{(simulate ? " (simulated)" : string.Empty)} on {machine}Windows {Environment.OSVersion.Version}, .NET {Environment.Version}");

        if (hardware is not null && !PassHardwareCheck(hardware))
        {
            Shutdown(0);
            return;
        }

        _runtimeHost = simulationSandbox is not null
            ? AppRuntimeHost.CreateSimulated(simulationSandbox)
            : new AppRuntimeHost(hardware?.Identity?.Model);

        if (updatedFrom is not null && !simulate && Path.GetDirectoryName(Environment.ProcessPath) is { } installDirectory)
        {
            CrashLog.Write("Update", null, $"Updated from {updatedFrom}");
            UpdateInstaller.CleanUpAfterUpdate(installDirectory, UpdateInstaller.StagingRootFor(installDirectory));
        }

        if (!simulate)
        {
            MoveAutoStartToLauncher(_runtimeHost.TaskScheduler);
        }

        _trayIconHost = new TrayIconHost(simulate ? "PredatorHelper (Simulated)" : "PredatorHelper");
        _trayIconHost.ExitRequested += OnExitRequested;
        _windowCoordinator = new WindowCoordinator(_runtimeHost, _trayIconHost) { StartupArguments = e.Args };

        _singleInstanceGuard.WakeupRequested += () => Dispatcher.BeginInvoke(() => _windowCoordinator?.ShowPopup());
        _singleInstanceGuard.StartListeningForWakeups();

        try
        {
            _ = await _runtimeHost.InitializeAsync();
        }
        catch (Exception ex)
        {
            CrashLog.Write("Startup", ex, "Runtime initialization failed");
        }

        if (updatedFrom is not null)
        {
            // Just the confirmation: the popup hides itself as soon as another window takes focus, so
            // opening both would only flash the popup.
            _windowCoordinator.ShowUpdateCompleted(updatedFrom);
        }
        else if (!startMinimized)
        {
            _windowCoordinator.ShowPopup();
        }
    }

    /// <summary>
    /// Warns once on hardware other than the tested PHN16-71 + BIOS. Returns false when the user picks
    /// Exit, or when the check itself fails (fail closed: nothing has touched the firmware yet).
    /// </summary>
    /// <summary>
    /// Start with Windows used to run PredatorHelper.exe itself. Moves such a task to the launcher next
    /// to it, which keeps the user's .NET environment variables out of the elevated process. Runs off
    /// the UI thread; failures only get logged, and the task keeps working as before.
    /// </summary>
    private static void MoveAutoStartToLauncher(TaskSchedulerHelper scheduler)
    {
        if (Environment.ProcessPath is not { } exePath)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            HardwareResult<bool> moved = scheduler.MoveAutoStartToLauncher(exePath);
            if (!moved.IsOk)
            {
                CrashLog.Write("AutoStart", null, $"Couldn't move Start with Windows to {TaskSchedulerHelper.LauncherFileName}: {moved.Message}");
            }
            else if (moved.Value)
            {
                CrashLog.Write("AutoStart", null, $"Start with Windows now runs {TaskSchedulerHelper.LauncherFileName}");
            }
        });
    }

    private static bool PassHardwareCheck(HardwareCompatibilityReport hardware)
    {
        try
        {
            var gate = new HardwareCompatibilityGate(new AppConfigStore());
            HardwareGateResult result = gate.Evaluate(hardware, ConfirmRunOnHardware);
            if (result.Prompted)
            {
                CrashLog.Write(
                    "Hardware check",
                    null,
                    result.Decision == HardwareGateDecision.Proceed
                        ? $"User chose to continue on {hardware.Description}"
                        : $"User chose to exit on {hardware.Description}");
            }

            if (result.SaveError is not null)
            {
                CrashLog.Write("Hardware check", null, $"Couldn't save the choice, so it will be asked again: {result.SaveError}");
            }

            return result.Decision == HardwareGateDecision.Proceed;
        }
        catch (Exception ex)
        {
            CrashLog.Write("Hardware check", ex, "Hardware check failed; exiting without changing anything");
            try
            {
                MessageBox.Show(
                    "PredatorHelper couldn't finish its hardware check and closed without changing anything.\n\n" +
                    $"Details were saved to:\n{CrashLog.LogFilePath}",
                    "PredatorHelper",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
                // Never let the error dialog itself throw.
            }

            return false;
        }
    }

    private static bool ConfirmRunOnHardware(HardwareCompatibilityReport hardware)
    {
        HardwareWarningPrompt prompt = HardwareWarning.Create(hardware);
        ConfirmDialogResult choice = ConfirmDialog.Show(
            owner: null,
            title: prompt.Title,
            message: prompt.Message,
            primaryLabel: prompt.ContinueLabel,
            cancelLabel: prompt.ExitLabel,
            isDestructive: prompt.IsDestructive,
            cancelIsDefault: prompt.ExitIsDefault);
        return choice == ConfirmDialogResult.Primary;
    }

    private async void OnExitRequested()
    {
        try
        {
            if (_windowCoordinator is not null && !await _windowCoordinator.ConfirmExitAsync())
            {
                return;
            }
        }
        catch (Exception ex)
        {
            CrashLog.Write("Exit", ex, "Saving pending edits before exit failed");
        }

        WindowChromeHelper.IsAppExiting = true;
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupRuntime();
        base.OnExit(e);
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e) => CleanupRuntime();

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        CrashLog.Write("UI thread", e.Exception, "Unhandled exception");

        // Hardware safety restore first, then tell the user what happened before the process exits.
        CleanupRuntime();
        try
        {
            MessageBox.Show(
                "PredatorHelper hit an unexpected error and has restored fans, GPU clocks and the Mode LED to firmware defaults.\n\n" +
                $"Details were saved to:\n{CrashLog.LogFilePath}",
                "PredatorHelper",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch
        {
            // Never let the crash dialog itself throw.
        }
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        CrashLog.Write("Background thread", e.ExceptionObject as Exception, "Unhandled exception");
        CleanupRuntime();
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        CrashLog.Write("Task", e.Exception, "Unobserved task exception");
        e.SetObserved();
    }

    private void CleanupRuntime()
    {
        if (Interlocked.Exchange(ref _cleanedUp, 1) != 0)
        {
            return;
        }

        // Windows are about to close as part of teardown; no per-window save prompts from here on.
        WindowChromeHelper.IsAppExiting = true;

        // Hardware safety restore runs FIRST unconditionally, independent of UI thread affinity.
        try { _runtimeHost?.Dispose(); } catch { }
        _runtimeHost = null;

        try { _windowCoordinator?.Dispose(); } catch { }
        _windowCoordinator = null;

        try { _trayIconHost?.Dispose(); } catch { }
        _trayIconHost = null;

        try { _singleInstanceGuard?.Dispose(); } catch { }
        _singleInstanceGuard = null;
    }
}
