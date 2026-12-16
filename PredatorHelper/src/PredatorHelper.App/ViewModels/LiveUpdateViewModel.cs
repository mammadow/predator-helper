using PredatorHelper.App.Infrastructure;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.App.ViewModels;

/// <summary>
/// The read-only part of PredatorSense's Live Update: which BIOS the laptop runs, and where to get BIOS and driver
/// updates. PredatorHelper never downloads, flashes or installs anything itself.
/// </summary>
public sealed class LiveUpdateViewModel : ViewModelBase
{
    public const string AcerSupportUrl = "https://www.acer.com/support";

    private readonly IFirmwareInfoReader _reader;
    private readonly Action<Action> _marshalToUi;
    private string _modelText = "Reading…";
    private string _biosText = "Reading…";
    private string _biosNote = string.Empty;

    public LiveUpdateViewModel(
        IFirmwareInfoReader reader,
        Action<Action>? marshalToUi = null,
        Func<string, bool>? openUrl = null,
        Func<string, bool>? openSettings = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _marshalToUi = UiMarshal.Resolve(marshalToUi);
        Func<string, bool> url = openUrl ?? ShellLauncher.TryOpenUrl;
        Func<string, bool> settings = openSettings ?? ShellLauncher.TryOpenSettings;
        OpenAcerSupportCommand = new RelayCommand(() => _ = url(AcerSupportUrl));
        OpenOptionalUpdatesCommand = new RelayCommand(() => _ = settings("windowsupdate-optionalupdates"));
        OpenWindowsUpdateCommand = new RelayCommand(() => _ = settings("windowsupdate"));
    }

    public string ModelText { get => _modelText; private set => SetProperty(ref _modelText, value); }
    public string BiosText { get => _biosText; private set => SetProperty(ref _biosText, value); }

    /// <summary>Non-empty when the BIOS differs from the one PredatorHelper was tested with, or couldn't be read.</summary>
    public string BiosNote { get => _biosNote; private set => SetProperty(ref _biosNote, value); }

    public RelayCommand OpenAcerSupportCommand { get; }
    public RelayCommand OpenOptionalUpdatesCommand { get; }
    public RelayCommand OpenWindowsUpdateCommand { get; }

    /// <summary>Reads the BIOS on a worker thread (WMI can take a moment) and shows it.</summary>
    public async Task LoadAsync()
    {
        HardwareResult<FirmwareInfo> read;
        try
        {
            read = await Task.Run(_reader.Read).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            read = HardwareResult<FirmwareInfo>.Fail(HardwareStatus.Unavailable, ex.Message);
        }

        _marshalToUi(() => Apply(read));
    }

    internal void Apply(HardwareResult<FirmwareInfo> read)
    {
        if (!read.IsOk || read.Value is not { } info)
        {
            ModelText = "Unknown";
            BiosText = "Unknown";
            BiosNote = read.Message ?? "Couldn't read the BIOS version.";
            return;
        }

        ModelText = string.IsNullOrWhiteSpace(info.Model) ? "Unknown" : info.Model.Trim();
        BiosText = string.IsNullOrWhiteSpace(info.BiosVendor) ? info.BiosText : $"{info.BiosText} · {info.BiosVendor.Trim()}";
        BiosNote = string.IsNullOrWhiteSpace(info.BiosVersion) || HardwareCompatibility.IsTestedBios(info.BiosVersion)
            ? string.Empty
            : $"PredatorHelper was tested with BIOS {HardwareCompatibility.TestedBiosVersion}; this laptop runs another version.";
    }
}
