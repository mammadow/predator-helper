using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using PredatorHelper.App.Infrastructure;

namespace PredatorHelper.App.Views;

public enum ConfirmDialogResult
{
    Cancel,
    Primary,
    Secondary,
}

/// <summary>Dark-themed confirmation dialog used instead of the light Win32 MessageBox.</summary>
public partial class ConfirmDialog : Window
{
    private ConfirmDialogResult _result = ConfirmDialogResult.Cancel;

    public ConfirmDialog()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => WindowChromeHelper.ApplyDarkTitleBar(this);
    }

    public static bool Confirm(Window? owner, ConfirmationRequest request, IntPtr fallbackOwnerHandle = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ConfirmDialogResult result = Show(
            owner,
            request.Title,
            request.Message,
            request.ConfirmLabel,
            request.CancelLabel,
            secondaryLabel: null,
            request.IsDestructive,
            fallbackOwnerHandle,
            request.CancelIsDefault);
        return result == ConfirmDialogResult.Primary;
    }

    public static ConfirmDialogResult Show(
        Window? owner,
        string title,
        string message,
        string primaryLabel,
        string cancelLabel = "Cancel",
        string? secondaryLabel = null,
        bool isDestructive = false,
        IntPtr fallbackOwnerHandle = default,
        bool cancelIsDefault = false)
    {
        var dialog = new ConfirmDialog();
        if (owner is not null && owner.IsVisible)
        {
            dialog.Owner = owner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.Topmost = true;
            if (fallbackOwnerHandle != IntPtr.Zero)
            {
                // Without an owner WPF borrows the active window, which after a tray-menu click is the
                // menu's popup. Closing the popup would then destroy the dialog with it.
                new WindowInteropHelper(dialog).Owner = fallbackOwnerHandle;
            }
        }

        dialog.TitleText.Text = title;
        dialog.MessageText.Text = message;
        dialog.PrimaryButton.Content = primaryLabel;
        if (string.IsNullOrEmpty(cancelLabel))
        {
            // Information only: one button, which Enter and Esc both press.
            dialog.CancelButton.Visibility = Visibility.Collapsed;
            dialog.PrimaryButton.IsCancel = true;
            dialog.GlyphText.Text = ""; // Segoe Fluent "Info"
            dialog.GlyphText.Foreground = (Brush)dialog.FindResource("AccentCyanBrush");
        }
        else
        {
            dialog.CancelButton.Content = cancelLabel;
        }

        if (!string.IsNullOrWhiteSpace(secondaryLabel))
        {
            dialog.SecondaryButton.Content = secondaryLabel;
            dialog.SecondaryButton.Visibility = Visibility.Visible;
        }

        if (isDestructive)
        {
            dialog.PrimaryButton.Style = (Style)dialog.FindResource("DangerButtonStyle");
            dialog.GlyphText.Foreground = (Brush)dialog.FindResource("AccentRedBrush");
        }

        if (cancelIsDefault)
        {
            // Enter, Escape and the close button all pick the cancel button; the primary action needs a click.
            dialog.PrimaryButton.IsDefault = false;
            dialog.CancelButton.IsDefault = true;
            dialog.Loaded += (_, _) => dialog.CancelButton.Focus();
        }

        _ = dialog.ShowDialog();
        return dialog._result;
    }

    private void OnPrimaryClick(object sender, RoutedEventArgs e)
    {
        _result = ConfirmDialogResult.Primary;
        DialogResult = true;
    }

    private void OnSecondaryClick(object sender, RoutedEventArgs e)
    {
        _result = ConfirmDialogResult.Secondary;
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _result = ConfirmDialogResult.Cancel;
        DialogResult = false;
    }
}
