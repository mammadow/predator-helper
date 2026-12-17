using System.Collections.ObjectModel;
using System.Globalization;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.Core.Services;

namespace PredatorHelper.App.ViewModels;

/// <summary>One line of the Quick cleanup card: what it clears and how much it holds.</summary>
public sealed class CleanupAreaItem : ViewModelBase
{
    private bool _isSelected = true;
    private string _sizeText = "Checking…";
    private string _note = string.Empty;

    public CleanupAreaItem(CleanupArea area, string title, string description)
    {
        Area = area;
        Title = title;
        Description = description;
    }

    public CleanupArea Area { get; }
    public string Title { get; }
    public string Description { get; }

    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }
    public string SizeText { get => _sizeText; internal set => SetProperty(ref _sizeText, value); }

    /// <summary>Why part of it can't be cleaned now, for example a browser that's open.</summary>
    public string Note { get => _note; internal set => SetProperty(ref _note, value); }

    internal CleanupEstimate? Estimate { get; set; }
}

/// <summary>
/// PredatorSense's Quick Cleanup, in the Monitoring window: shows how much the temporary folder, browser
/// caches and Recycle Bin hold, and clears the ticked ones after asking.
/// </summary>
public sealed class QuickCleanupViewModel : ViewModelBase, IDisposable
{
    private readonly QuickCleanup _cleanup;
    private readonly Func<Func<ConfirmationRequest, bool>?> _confirm;
    private readonly Action<Action> _marshalToUi;
    private readonly CancellationTokenSource _disposeCts = new();
    private bool _isBusy;
    private string _summaryText = "Checking how much space can be freed…";

    public QuickCleanupViewModel(QuickCleanup cleanup, Func<Func<ConfirmationRequest, bool>?> confirm, Action<Action>? marshalToUi = null)
    {
        _cleanup = cleanup ?? throw new ArgumentNullException(nameof(cleanup));
        _confirm = confirm ?? throw new ArgumentNullException(nameof(confirm));
        _marshalToUi = UiMarshal.Resolve(marshalToUi);

        Areas =
        [
            new(CleanupArea.TemporaryFiles, "Temporary files", "Files apps left in your temp folder, apart from ones created or changed in the last day."),
            new(CleanupArea.BrowserCaches, "Browser caches", "Cached web pages and images of Edge, Chrome, Brave and Firefox. Sign-ins, history and bookmarks stay."),
            new(CleanupArea.RecycleBin, "Recycle Bin", "Everything in the Recycle Bin, for good."),
        ];

        MeasureCommand = new RelayCommand(() => _ = MeasureAsync(), () => !IsBusy);
        CleanCommand = new RelayCommand(() => _ = CleanAsync(), () => !IsBusy && Areas.Any(a => a.IsSelected));
        foreach (CleanupAreaItem area in Areas)
        {
            area.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(CleanupAreaItem.IsSelected))
                {
                    CleanCommand.RaiseCanExecuteChanged();
                }
            };
        }
    }

    public ObservableCollection<CleanupAreaItem> Areas { get; }
    public RelayCommand MeasureCommand { get; }
    public RelayCommand CleanCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                MeasureCommand.RaiseCanExecuteChanged();
                CleanCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string SummaryText { get => _summaryText; private set => SetProperty(ref _summaryText, value); }

    public async Task MeasureAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        foreach (CleanupAreaItem area in Areas)
        {
            area.SizeText = "Checking…";
        }

        CleanupArea[] all = [.. Areas.Select(a => a.Area)];
        CancellationToken ct = _disposeCts.Token;
        try
        {
            List<CleanupEstimate> estimates = await Task.Run(
                () => all.Select(area => _cleanup.Measure(area, ct)).ToList(), ct).ConfigureAwait(false);
            _marshalToUi(() => ShowEstimates(estimates));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _marshalToUi(() => IsBusy = false);
        }
    }

    public async Task<IReadOnlyList<CleanupResult>?> CleanAsync()
    {
        List<CleanupAreaItem> selected = [.. Areas.Where(a => a.IsSelected)];
        if (IsBusy || selected.Count == 0)
        {
            return null;
        }

        if (!UserPrompt.Ask(_confirm(), BuildConfirmation(selected)))
        {
            return null;
        }

        IsBusy = true;
        SummaryText = "Cleaning up…";
        CleanupArea[] all = [.. Areas.Select(a => a.Area)];
        CancellationToken ct = _disposeCts.Token;
        try
        {
            (List<CleanupResult> results, List<CleanupEstimate> estimates) = await Task.Run(() =>
            {
                List<CleanupResult> cleaned = selected.Select(a => _cleanup.Clean(a.Area, ct)).ToList();
                return (cleaned, all.Select(area => _cleanup.Measure(area, ct)).ToList());
            }, ct).ConfigureAwait(false);

            _marshalToUi(() =>
            {
                ShowEstimates(estimates);
                SummaryText = DescribeResults(results);
            });
            return results;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _marshalToUi(() => IsBusy = false);
        }
    }

    public void Dispose()
    {
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes:N0} bytes")
            : string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {units[unit]}");
    }

    internal static string DescribeResults(IReadOnlyList<CleanupResult> results)
    {
        long freed = results.Sum(r => r.BytesFreed);
        var parts = new List<string> { freed > 0 ? $"Freed {FormatBytes(freed)}." : "Nothing needed deleting." };
        parts.AddRange(results.Where(r => r.Error is not null).Select(r => r.Error!));
        parts.AddRange(results.SelectMany(r => r.Notes));
        return string.Join(" ", parts);
    }

    private void ShowEstimates(IReadOnlyList<CleanupEstimate> estimates)
    {
        foreach (CleanupEstimate estimate in estimates)
        {
            CleanupAreaItem item = Areas.First(a => a.Area == estimate.Area);
            item.Estimate = estimate;
            item.SizeText = estimate.Area == CleanupArea.RecycleBin
                ? $"{FormatBytes(estimate.Bytes)} · {estimate.Items:N0} {(estimate.Items == 1 ? "item" : "items")}"
                : $"{FormatBytes(estimate.Bytes)} · {estimate.Items:N0} {(estimate.Items == 1 ? "file" : "files")}";
            item.Note = string.Join(" ", estimate.Notes);
        }

        long total = estimates.Sum(e => e.Bytes);
        SummaryText = total > 0
            ? $"About {FormatBytes(total)} can be freed."
            : "There's nothing to clean up right now.";
    }

    private static ConfirmationRequest BuildConfirmation(IReadOnlyList<CleanupAreaItem> selected)
    {
        IEnumerable<string> lines = selected.Select(a => a.Estimate is { } e
            ? $"• {a.Title} ({FormatBytes(e.Bytes)})"
            : $"• {a.Title}");
        string recycleNote = selected.Any(a => a.Area == CleanupArea.RecycleBin)
            ? "\n\nItems in the Recycle Bin can't be restored afterwards."
            : string.Empty;

        return new ConfirmationRequest(
            "Clean up now?",
            $"These will be deleted:\n{string.Join("\n", lines)}{recycleNote}\n\nFiles that are in use are left alone.",
            "Clean up",
            IsDestructive: true,
            CancelIsDefault: true);
    }
}
