using System.Windows;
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

    public static bool Confirm(Window? owner, ConfirmationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ConfirmDialogResult result = Show(
            owner,
            request.Title,
            request.Message,
            request.ConfirmLabel,
            request.CancelLabel,
            secondaryLabel: null,
            request.IsDestructive);
        return result == ConfirmDialogResult.Primary;
    }

    public static ConfirmDialogResult Show(
        Window? owner,
        string title,
        string message,
        string primaryLabel,
        string cancelLabel = "Cancel",
        string? secondaryLabel = null,
        bool isDestructive = false)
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
        }

        dialog.TitleText.Text = title;
        dialog.MessageText.Text = message;
        dialog.PrimaryButton.Content = primaryLabel;
        dialog.CancelButton.Content = cancelLabel;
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
