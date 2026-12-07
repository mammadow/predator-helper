using System.Windows;
using System.Windows.Threading;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;

namespace PredatorHelper.App;

public partial class App : Application
{
    private SingleInstanceGuard? _singleInstanceGuard;
    private AppRuntimeHost? _runtimeHost;
    private TrayIconHost? _trayIconHost;
    private WindowCoordinator? _windowCoordinator;
    private int _cleanedUp;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceGuard = new SingleInstanceGuard();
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

        _runtimeHost = new AppRuntimeHost();
        _trayIconHost = new TrayIconHost();
        _trayIconHost.ExitRequested += () => Shutdown(0);
        _windowCoordinator = new WindowCoordinator(_runtimeHost, _trayIconHost);

        _singleInstanceGuard.WakeupRequested += () => Dispatcher.BeginInvoke(() => _windowCoordinator?.ShowPopup());
        _singleInstanceGuard.StartListeningForWakeups();

        _ = await _runtimeHost.InitializeAsync();

        bool startMinimized = e.Args.Any(a =>
            string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            _windowCoordinator.ShowPopup();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupRuntime();
        base.OnExit(e);
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e) => CleanupRuntime();

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e) => CleanupRuntime();

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e) => CleanupRuntime();

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
    }

    private void CleanupRuntime()
    {
        if (Interlocked.Exchange(ref _cleanedUp, 1) != 0)
        {
            return;
        }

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
