using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using PredatorHelper.App.ViewModels;

namespace PredatorHelper.App.Views;

public partial class PopupWindow : Window
{
    public PopupWindow(MainPopupViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
        Loaded += (_, _) => AnchorToWorkAreaBottomRight();
        SizeChanged += (_, _) => AnchorToWorkAreaBottomRight();
    }

    public bool AllowClose { get; set; }
    public DateTime LastDeactivatedUtc { get; private set; } = DateTime.MinValue;

    public void ShowAnchored()
    {
        if (DataContext is MainPopupViewModel vm)
        {
            vm.RefreshServiceConflictBanner();
        }

        if (!IsVisible)
        {
            Show();
        }

        AnchorToWorkAreaBottomRight();
        Activate();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }

    private void AnchorToWorkAreaBottomRight()
    {
        Rect workArea = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Math.Min(640, workArea.Height - 24);
        Left = Math.Max(workArea.Left + 8, workArea.Right - w - 12);
        Top = Math.Max(workArea.Top + 8, workArea.Bottom - h - 12);
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        LastDeactivatedUtc = DateTime.UtcNow;
        if (!AllowClose && IsVisible)
        {
            Hide();
        }
    }

    private void OnBrightnessSliderCommit(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainPopupViewModel vm)
        {
            vm.CommitLightingBrightness();
        }
    }

    private void OnBrightnessSliderWheelCommit(object sender, MouseWheelEventArgs e)
    {
        if (DataContext is MainPopupViewModel vm)
        {
            Dispatcher.BeginInvoke(() => vm.CommitLightingBrightness());
        }
    }

    private void OnBrightnessSliderKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End &&
            DataContext is MainPopupViewModel vm)
        {
            vm.CommitLightingBrightness();
        }
    }
}
