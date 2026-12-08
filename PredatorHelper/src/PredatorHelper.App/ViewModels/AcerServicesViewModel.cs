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
    private static readonly Dictionary<string, string> Descriptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AASSvc"] = "Acer agent behind PredatorSense. Fights PredatorHelper over modes and fans.",
        ["ASMSvc"] = "Acer system monitor service used by PredatorSense.",
        ["AcerLightingService"] = "Acer keyboard lighting service. Overrides your RGB settings.",
        ["AcerCCAgentSvis"] = "Acer Care Center background agent.",
        ["AcerQAAgentSvis"] = "Acer Quick Access background agent.",
        ["AcerDIAgentSvis"] = "Acer device information agent.",
        ["AcerServiceSvc"] = "Generic Acer support service.",
        ["AcerARTAIMMXService"] = "Acer PurifiedVoice / AI noise reduction.",
        ["AcerARTAIMMXDriverService"] = "Driver helper for Acer PurifiedVoice.",
        ["AcerPixyService"] = "Acer webcam effects helper.",
        ["Killer Network Service"] = "Killer network traffic prioritization.",
        ["KAPSService"] = "Killer analytics service.",
        ["KNDBWM"] = "Killer bandwidth manager driver service.",
        ["inpoutx64"] = "Kernel driver PredatorHelper uses to talk to the embedded controller.",
    };

    public bool IsRunning => Exists && string.Equals(State, "Running", StringComparison.OrdinalIgnoreCase);
    public bool IsEnabled => Exists && !string.Equals(StartType, "disabled", StringComparison.OrdinalIgnoreCase);
    public bool IsDisabled => Exists && !IsEnabled;

    public string Description => Descriptions.TryGetValue(ServiceName, out string? d) ? d : string.Empty;

    public string StatusSummary => !Exists
        ? "Not installed"
        : $"{State} · {FriendlyStartType}";

    public string FriendlyStartType => StartType.Trim().ToLowerInvariant() switch
    {
        "auto" or "automatic" => "starts with Windows",
        "demand" or "manual" => "starts when needed",
        "disabled" => "disabled",
        "kernel_driver" or "kernel" => "kernel driver",
        "" => "start type unknown",
        _ => StartType,
    };

    /// <summary>Status dot color: green running, amber stopped-but-enabled, gray disabled/missing.</summary>
    public string DotHex => !Exists
        ? "#3F4859"
        : IsRunning ? "#22C55E" : IsEnabled ? "#F59E0B" : "#6B7280";

    public string ToggleLabel => IsRunning || IsEnabled ? "Disable" : "Enable";
}

public sealed class AcerServicesViewModel : ViewModelBase, IDisposable, IConfirmingViewModel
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

        RefreshCommand = new RelayCommand(() => _ = RunBackgroundAsync(RefreshStatuses), () => !IsBusy);
        DisableBloatwareCommand = new RelayCommand(() =>
        {
            if (Ask(new ConfirmationRequest(
                    "Disable Acer services?",
                    "Stops the Acer services that fight PredatorHelper for fans, modes and lighting, and sets them to Disabled. "
                    + "Their current state is backed up first, so 'Restore Acer services' puts everything back.",
                    "Back up & disable",
                    IsDestructive: true)))
            {
                _ = RunBackgroundAsync(() => _ = DisableBloatware());
            }
        }, () => !IsBusy);
        RestoreBloatwareCommand = new RelayCommand(() =>
        {
            if (Ask(new ConfirmationRequest(
                    "Restore Acer services?",
                    "Puts the Acer services back the way they were before you disabled them. PredatorSense may start fighting PredatorHelper again.",
                    "Restore")))
            {
                _ = RunBackgroundAsync(() => _ = RestoreBloatware());
            }
        }, () => !IsBusy && HasServiceBackup);
        BackupInpoutCommand = new RelayCommand(() => _ = RunBackgroundAsync(() => _ = BackupInpoutDriver()), () => !IsBusy);
        RecoverInpoutCommand = new RelayCommand(() =>
        {
            if (Ask(new ConfirmationRequest(
                    "Recover the EC driver?",
                    "Copies the backed-up inpoutx64.sys into Windows\\System32\\drivers and registers it as a kernel driver that starts with Windows. "
                    + "Use this only if the EC shows as unavailable after removing PredatorSense.",
                    "Recover driver")))
            {
                _ = RunBackgroundAsync(() => _ = RecoverInpoutDriver());
            }
        }, () => !IsBusy && HasInpoutBackup);
        ToggleOptionalServiceCommand = new RelayCommand(p =>
        {
            if (p is not ServiceRowItem row)
            {
                return;
            }

            bool enable = !(row.IsRunning || row.IsEnabled);
            if (enable || Ask(new ConfirmationRequest(
                    $"Disable {row.ServiceName}?",
                    $"Stops {row.ServiceName} and sets it to Disabled. You can turn it back on here at any time.",
                    "Disable",
                    IsDestructive: true)))
            {
                _ = RunBackgroundAsync(() => _ = SetOptionalServiceEnabled(row.ServiceName, enable));
            }
        }, _ => !IsBusy);

        RefreshStatuses();
    }

    public Func<ConfirmationRequest, bool>? Confirm { get; set; }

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
        private set
        {
            if (SetProperty(ref _hasServiceBackup, value))
            {
                RestoreBloatwareCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasInpoutBackup
    {
        get => _hasInpoutBackup;
        private set
        {
            if (SetProperty(ref _hasInpoutBackup, value))
            {
                RecoverInpoutCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string BackupLocationText => $"Backups: {Path.GetDirectoryName(_backupJsonPath)}";

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RefreshCommand.RaiseCanExecuteChanged();
                DisableBloatwareCommand.RaiseCanExecuteChanged();
                RestoreBloatwareCommand.RaiseCanExecuteChanged();
                BackupInpoutCommand.RaiseCanExecuteChanged();
                RecoverInpoutCommand.RaiseCanExecuteChanged();
                ToggleOptionalServiceCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string EcDriverBannerText => IsEcAvailable
        ? "EC driver (inpoutx64) is working. Software RGB effects and Mode LED control are available."
        : "EC driver (inpoutx64) isn't available. If you removed PredatorSense, back up the driver first, then use Recover driver.";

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
        Report(res, "Acer services backed up and disabled.", "Failed disabling Acer services.");
        return res;
    }

    public HardwareResult RestoreBloatware()
    {
        HardwareResult res = _host.ServiceManager.RestoreAcerBloatware(_backupJsonPath);
        RefreshStatuses();
        Report(res, "Acer services restored from backup.", "Failed restoring Acer services.");
        return res;
    }

    public HardwareResult SetOptionalServiceEnabled(string serviceName, bool enabled)
    {
        HardwareResult res = _host.ServiceManager.SetOptionalServiceEnabled(serviceName, enabled);
        RefreshStatuses();
        Report(res, $"{serviceName} {(enabled ? "enabled" : "disabled")}.", $"Failed updating {serviceName}.");
        return res;
    }

    public HardwareResult BackupInpoutDriver()
    {
        HardwareResult res = _host.ServiceManager.BackupInpoutDriver(_inpoutBackupPath);
        RefreshStatuses();
        Report(res, $"Backed up inpoutx64.sys to {_inpoutBackupPath}.", "Failed backing up inpoutx64.sys.");
        return res;
    }

    public HardwareResult RecoverInpoutDriver()
    {
        HardwareResult regRes = _host.ServiceManager.RestoreAndRegisterInpoutDriver(_inpoutBackupPath);
        if (!regRes.IsOk)
        {
            RefreshStatuses();
            Report(regRes, string.Empty, "Failed registering inpoutx64 driver.");
            return regRes;
        }

        HardwareResult initRes = _host.EcClient.Initialize();
        RefreshStatuses();
        if (initRes.IsOk)
        {
            Report(initRes, "EC driver restored and registered. Software RGB and Mode LED are available again.", null);
        }
        else
        {
            Report($"Driver registered, but the EC didn't respond yet: {initRes.Message}. A restart usually fixes this.", StatusKind.Warning);
        }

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

    private bool Ask(ConfirmationRequest request) => UserPrompt.Ask(Confirm, request);

    private void Report(HardwareResult res, string okMessage, string? failFallback) => _marshalToUi(() =>
    {
        if (!_disposed)
        {
            SetStatus(res, okMessage, failFallback);
        }
    });

    private void Report(string text, StatusKind kind) => _marshalToUi(() =>
    {
        if (!_disposed)
        {
            SetStatus(text, kind);
        }
    });

    public void Dispose()
    {
        _disposed = true;
    }
}
