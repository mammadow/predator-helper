using System.ComponentModel;
using System.Runtime.CompilerServices;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.App.Infrastructure;

public enum StatusKind
{
    None,
    Info,
    Success,
    Warning,
    Error,
}

public abstract class ViewModelBase : INotifyPropertyChanged
{
    private string _statusMessage = string.Empty;
    private StatusKind _statusKind = StatusKind.None;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Last user-facing result line shown in the window/popup status bar.</summary>
    public string StatusMessage
    {
        get => _statusMessage;
        protected set
        {
            if (SetProperty(ref _statusMessage, value ?? string.Empty))
            {
                // Plain assignments are informational; SetStatus(...) refines the kind afterwards.
                StatusKind = string.IsNullOrEmpty(_statusMessage) ? StatusKind.None : StatusKind.Info;
            }
        }
    }

    /// <summary>Drives status bar color/icon (green success, red error, amber warning).</summary>
    public StatusKind StatusKind
    {
        get => _statusKind;
        private set => SetProperty(ref _statusKind, value);
    }

    protected void SetStatus(string message, StatusKind kind)
    {
        StatusMessage = message;
        StatusKind = string.IsNullOrEmpty(message) ? StatusKind.None : kind;
    }

    protected void SetStatus(HardwareResult result, string okMessage, string? failFallback = null)
    {
        if (result.IsOk)
        {
            SetStatus(okMessage, StatusKind.Success);
        }
        else
        {
            SetStatus(result.Message ?? failFallback ?? "Operation failed.", StatusKind.Error);
        }
    }

    protected bool SetProperty<T>(ref T storage, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(storage, value))
        {
            return false;
        }

        storage = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
