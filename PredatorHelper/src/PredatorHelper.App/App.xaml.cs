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
        SessionEnding += OnSessionEnding;

        _runtimeHost = new AppRuntimeHost();
        _trayIconHost = new TrayIconHost();
        _trayIconHost.ExitRequested += () => Shutdown(0);
        _singleInstanceGuard.WakeupRequested += () => Dispatcher.BeginInvoke(() => _ = _runtimeHost);

        _singleInstanceGuard.StartListeningForWakeups();
        _ = await _runtimeHost.InitializeAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupRuntime();
        base.OnExit(e);
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e) => CleanupRuntime();

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e) => CleanupRuntime();

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e) => CleanupRuntime();

    private void CleanupRuntime()
    {
        _trayIconHost?.Dispose();
        _trayIconHost = null;
        _runtimeHost?.Dispose();
        _runtimeHost = null;
        _singleInstanceGuard?.Dispose();
        _singleInstanceGuard = null;
    }
}
