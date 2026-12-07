using System.Collections.ObjectModel;
using System.IO;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.App.ViewModels;

public sealed record ServiceRowItem(
    string ServiceName,
    ServiceGroup Group,
    bool Exists,
    string State,
    string StartType)
{
    public bool IsRunning => Exists && string.Equals(State, "Running", StringComparison.OrdinalIgnoreCase);
    public bool IsEnabled => Exists && !string.Equals(StartType, "disabled", StringComparison.OrdinalIgnoreCase);
    public string StatusSummary => Exists ? $"{State} · StartType={StartType}" : "Not installed";
    public string ToggleLabel => IsRunning || IsEnabled ? "Disable" : "Enable";
}

public sealed class AcerServicesViewModel : ViewModelBase, IDisposable
{
    private readonly AppRuntimeHost _host;
    private readonly Action<Action> _marshalToUi;
    private readonly string _backupJsonPath;
    private readonly string _inpoutBackupPath;
    private bool _disposed;

    private ServiceRowItem? _ecDriverStatus;
    private bool _isEcAvailable;
    private bool _hasConflictingServices;
    private bool _hasServiceBackup;
    private bool _hasInpoutBackup;
    private bool _isBusy;
    private string _statusMessage = string.Empty;

    public AcerServicesViewModel(
        AppRuntimeHost host,
        string? backupJsonPath = null,
        string? inpoutBackupPath = null,
        Action<Action>? marshalToUi = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _marshalToUi = UiMarshal.Resolve(marshalToUi);
        _backupJsonPath = string.IsNullOrWhiteSpace(backupJsonPath)
            ? AcerServiceManager.DefaultBackupJsonPath
            : backupJsonPath;
        _inpoutBackupPath = string.IsNullOrWhiteSpace(inpoutBackupPath)
            ? AcerServiceManager.DefaultInpoutBackupPath
            : inpoutBackupPath;

        RefreshCommand = new RelayCommand(() => _ = RunBackgroundAsync(RefreshStatuses));
        DisableBloatwareCommand = new RelayCommand(() => _ = RunBackgroundAsync(() => _ = DisableBloatware()), () => !IsBusy);
        RestoreBloatwareCommand = new RelayCommand(() => _ = RunBackgroundAsync(() => _ = RestoreBloatware()), () => !IsBusy);
        BackupInpoutCommand = new RelayCommand(() => _ = RunBackgroundAsync(() => _ = BackupInpoutDriver()), () => !IsBusy);
        RecoverInpoutCommand = new RelayCommand(() => _ = RunBackgroundAsync(() => _ = RecoverInpoutDriver()), () => !IsBusy);
        ToggleOptionalServiceCommand = new RelayCommand(p =>
        {
            if (p is ServiceRowItem row)
            {
                _ = RunBackgroundAsync(() => _ = SetOptionalServiceEnabled(row.ServiceName, !(row.IsRunning || row.IsEnabled)));
            }
        }, _ => !IsBusy);

        RefreshStatuses();
    }

    public ObservableCollection<ServiceRowItem> BloatwareServices { get; } = [];
    public ObservableCollection<ServiceRowItem> OptionalServices { get; } = [];

    public RelayCommand RefreshCommand { get; }
    public RelayCommand DisableBloatwareCommand { get; }
    public RelayCommand RestoreBloatwareCommand { get; }
    public RelayCommand BackupInpoutCommand { get; }
    public RelayCommand RecoverInpoutCommand { get; }
    public RelayCommand ToggleOptionalServiceCommand { get; }

    public ServiceRowItem? EcDriverStatus
    {
        get => _ecDriverStatus;
        private set => SetProperty(ref _ecDriverStatus, value);
    }

    public bool IsEcAvailable
    {
        get => _isEcAvailable;
        private set => SetProperty(ref _isEcAvailable, value);
    }

    public bool HasConflictingServices
    {
        get => _hasConflictingServices;
        private set => SetProperty(ref _hasConflictingServices, value);
    }

    public bool HasServiceBackup
    {
        get => _hasServiceBackup;
        private set => SetProperty(ref _hasServiceBackup, value);
    }

    public bool HasInpoutBackup
    {
        get => _hasInpoutBackup;
        private set => SetProperty(ref _hasInpoutBackup, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                DisableBloatwareCommand.RaiseCanExecuteChanged();
                RestoreBloatwareCommand.RaiseCanExecuteChanged();
                BackupInpoutCommand.RaiseCanExecuteChanged();
                RecoverInpoutCommand.RaiseCanExecuteChanged();
                ToggleOptionalServiceCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string EcDriverBannerText => IsEcAvailable
        ? "IT5570E EC Driver (inpoutx64) is active — 30 Hz software RGB & Mode-LED control enabled."
        : "inpoutx64 EC Driver unavailable — if you uninstalled PredatorSense, click 'Recover & Register inpoutx64'.";

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public void RefreshStatuses()
    {
        IReadOnlyList<ServiceEntryStatus> snapshot = _host.ServiceManager.GetStatusSnapshot();
        _marshalToUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            BloatwareServices.Clear();
            OptionalServices.Clear();
            ServiceRowItem? ecRow = null;

            foreach (ServiceEntryStatus entry in snapshot)
            {
                var row = new ServiceRowItem(entry.Name, entry.Group, entry.Exists, entry.State, entry.StartType);
                switch (entry.Group)
                {
                    case ServiceGroup.AcerBloatware:
                        BloatwareServices.Add(row);
                        break;
                    case ServiceGroup.OptionalThirdParty:
                        OptionalServices.Add(row);
                        break;
                    case ServiceGroup.EcDriver:
                        ecRow = row;
                        break;
                }
            }

            EcDriverStatus = ecRow;
            IsEcAvailable = _host.EcClient.IsAvailable;
            HasConflictingServices = _host.ServiceManager.HasConflictingAcerServicesRunning();
            HasServiceBackup = File.Exists(_backupJsonPath);
            HasInpoutBackup = File.Exists(_inpoutBackupPath);
            OnPropertyChanged(nameof(EcDriverBannerText));
        });
    }

    public HardwareResult DisableBloatware()
    {
        HardwareResult res = _host.ServiceManager.DisableAcerBloatware(_backupJsonPath);
        RefreshStatuses();
        SetStatus(res.IsOk
            ? $"Backed up & disabled conflicting Acer services ({Path.GetFileName(_backupJsonPath)})."
            : (res.Message ?? "Failed disabling Acer bloatware."));
        return res;
    }

    public HardwareResult RestoreBloatware()
    {
        HardwareResult res = _host.ServiceManager.RestoreAcerBloatware(_backupJsonPath);
        RefreshStatuses();
        SetStatus(res.IsOk
            ? "Restored Acer services from backup."
            : (res.Message ?? "Failed restoring Acer services."));
        return res;
    }

    public HardwareResult SetOptionalServiceEnabled(string serviceName, bool enabled)
    {
        HardwareResult res = _host.ServiceManager.SetOptionalServiceEnabled(serviceName, enabled);
        RefreshStatuses();
        SetStatus(res.IsOk
            ? $"Optional service '{serviceName}' {(enabled ? "enabled" : "disabled")}."
            : (res.Message ?? $"Failed updating '{serviceName}'."));
        return res;
    }

    public HardwareResult BackupInpoutDriver()
    {
        HardwareResult res = _host.ServiceManager.BackupInpoutDriver(_inpoutBackupPath);
        RefreshStatuses();
        SetStatus(res.IsOk
            ? $"Backed up inpoutx64.sys to {_inpoutBackupPath}."
            : (res.Message ?? "Failed backing up inpoutx64.sys."));
        return res;
    }

    public HardwareResult RecoverInpoutDriver()
    {
        HardwareResult regRes = _host.ServiceManager.RestoreAndRegisterInpoutDriver(_inpoutBackupPath);
        if (!regRes.IsOk)
        {
            RefreshStatuses();
            SetStatus(regRes.Message ?? "Failed registering inpoutx64 driver.");
            return regRes;
        }

        HardwareResult initRes = _host.EcClient.Initialize();
        RefreshStatuses();
        SetStatus(initRes.IsOk
            ? "inpoutx64 restored, registered as KERNEL_DRIVER (Auto), and EC initialized."
            : $"Driver registered, EC init reported: {initRes.Message}");
        return initRes;
    }

    private async Task RunBackgroundAsync(Action work)
    {
        _marshalToUi(() => IsBusy = true);
        try
        {
            await Task.Run(work);
        }
        finally
        {
            _marshalToUi(() => IsBusy = false);
        }
    }

    private void SetStatus(string text) => _marshalToUi(() =>
    {
        if (!_disposed)
        {
            StatusMessage = text;
        }
    });

    public void Dispose()
    {
        _disposed = true;
    }
}
