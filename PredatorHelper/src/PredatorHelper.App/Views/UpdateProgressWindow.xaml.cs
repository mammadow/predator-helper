using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Interop;
using PredatorHelper.App.Infrastructure;

namespace PredatorHelper.App.Views;

/// <summary>Shows download progress for an update. Cancel (or closing the window) stops the download.</summary>
public partial class UpdateProgressWindow : Window
{
    private readonly CancellationTokenSource _cancellation = new();
    private bool _closingInternally;
    private bool _closed;

    public UpdateProgressWindow(string version, Window? owner, IntPtr fallbackOwnerHandle)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => WindowChromeHelper.ApplyDarkTitleBar(this);
        Closed += (_, _) => _closed = true;
        TitleText.Text = $"Downloading PredatorHelper {version}";

        if (owner is { IsVisible: true })
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            Topmost = true;
            if (fallbackOwnerHandle != IntPtr.Zero)
            {
                new WindowInteropHelper(this).Owner = fallbackOwnerHandle;
            }
        }
    }

    public CancellationToken CancellationToken => _cancellation.Token;

    public void SetProgress(double fraction)
    {
        Bar.IsIndeterminate = false;
        Bar.Value = Math.Clamp(fraction, 0, 1);
        DetailText.Text = fraction >= 1
            ? "Checking and unpacking…"
            : string.Format(CultureInfo.CurrentCulture, "{0:P0} downloaded. It's checked against the release's checksum before anything is installed.", fraction);
    }

    /// <summary>Closes the window once the download is done (or failed) without cancelling anything.</summary>
    public void CloseWithoutCancelling()
    {
        _closingInternally = true;
        if (!_closed)
        {
            Close();
        }

        _cancellation.Dispose();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_closingInternally)
        {
            _cancellation.Cancel();
        }

        base.OnClosing(e);
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        DetailText.Text = "Cancelling…";
        _cancellation.Cancel();
    }
}
