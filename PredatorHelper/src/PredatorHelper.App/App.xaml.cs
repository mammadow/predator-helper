using System.IO;
using System.Windows;
using System.Windows.Threading;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;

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

        if (simulate)
        {
            string sandbox = Path.Combine(Path.GetTempPath(), "PredatorHelper-Simulated");
            CrashLog.LogDirectory = Path.Combine(sandbox, "logs");
            _runtimeHost = AppRuntimeHost.CreateSimulated(sandbox);
        }
        else
        {
            _runtimeHost = new AppRuntimeHost();
        }

        CrashLog.Write(
            "Startup",
            null,
            $"PredatorHelper {AppInfo.DisplayVersion}{(simulate ? " (simulated)" : string.Empty)} on Windows {Environment.OSVersion.Version}, .NET {Environment.Version}");

        if (updatedFrom is not null && !simulate && Path.GetDirectoryName(Environment.ProcessPath) is { } installDirectory)
        {
            CrashLog.Write("Update", null, $"Updated from {updatedFrom}");
            UpdateInstaller.CleanUpAfterUpdate(installDirectory, UpdateInstaller.StagingRootFor(installDirectory));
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
