using System.Runtime.CompilerServices;
using PredatorHelper.App.Infrastructure;

namespace PredatorHelper.App.ViewModels;

/// <summary>
/// Shared unsaved-changes tracking for the secondary editor windows (Fans, RGB Studio, Scenarios).
/// Edits mark the editor dirty; while dirty, config changes made elsewhere (popup, tray, Mode key)
/// no longer silently overwrite the user's in-progress edits. Revert reloads, Save marks clean.
/// </summary>
public abstract class EditorViewModelBase : ViewModelBase
{
    private readonly HashSet<string> _trackedProperties;
    private int _loadDepth;
    private bool _hasUnsavedChanges;
    private bool _hasExternalChanges;

    protected EditorViewModelBase(IEnumerable<string> trackedProperties)
    {
        _trackedProperties = new HashSet<string>(trackedProperties, StringComparer.Ordinal);
        RevertCommand = new RelayCommand(RevertChanges, () => HasUnsavedChanges);
    }

    /// <summary>True after any user edit that has not been saved yet.</summary>
    public bool HasUnsavedChanges
    {
        get => _hasUnsavedChanges;
        private set
        {
            if (SetProperty(ref _hasUnsavedChanges, value))
            {
                RevertCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>True when settings were changed elsewhere while this editor held unsaved edits.</summary>
    public bool HasExternalChanges
    {
        get => _hasExternalChanges;
        private set => SetProperty(ref _hasExternalChanges, value);
    }

    public RelayCommand RevertCommand { get; }

    protected bool IsLoading => _loadDepth > 0;

    /// <summary>Saves every pending edit in this editor. Used by Ctrl+S and the close prompt.</summary>
    public abstract Task<bool> SaveAllAsync();

    /// <summary>Discards pending edits and reloads from the current runtime config.</summary>
    public void RevertChanges()
    {
        HasUnsavedChanges = false;
        HasExternalChanges = false;
        ReloadFromRuntime();
        SetStatus("Unsaved changes discarded.", StatusKind.Info);
    }

    protected abstract void ReloadFromRuntime();

    /// <summary>Wrap programmatic loads so they don't count as user edits.</summary>
    protected IDisposable BeginLoad()
    {
        _loadDepth++;
        return new LoadScope(this);
    }

    protected void MarkDirty()
    {
        if (!IsLoading)
        {
            HasUnsavedChanges = true;
        }
    }

    protected void MarkClean()
    {
        HasUnsavedChanges = false;
        HasExternalChanges = false;
    }

    /// <summary>
    /// Call from ConfigChanged handlers: reloads when there is nothing to lose, otherwise keeps the
    /// user's edits and flags that newer settings exist.
    /// </summary>
    protected void OnExternalConfigChanged()
    {
        if (HasUnsavedChanges)
        {
            HasExternalChanges = true;
            return;
        }

        ReloadFromRuntime();
    }

    protected override void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        base.OnPropertyChanged(propertyName);
        if (propertyName is not null && !IsLoading && _trackedProperties.Contains(propertyName))
        {
            HasUnsavedChanges = true;
        }
    }

    private sealed class LoadScope(EditorViewModelBase owner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                owner._loadDepth = Math.Max(0, owner._loadDepth - 1);
            }
        }
    }
}
