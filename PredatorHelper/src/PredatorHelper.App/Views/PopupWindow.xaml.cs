using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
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
        // Keep the whole panel on screen on small/scaled displays; the body scrolls instead.
        MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height - 16);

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

        // The window has a 10px transparent margin for the drop shadow, so hug the corner a bit tighter.
        Left = Math.Max(workArea.Left, workArea.Right - w - 2);
        Top = Math.Max(workArea.Top, workArea.Bottom - h - 2);
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
            return;
        }

        // 1..5 switch Eco..Turbo, unless the user is typing into or navigating a drop-down.
        if (Keyboard.Modifiers != ModifierKeys.None ||
            e.OriginalSource is TextBox ||
            e.OriginalSource is ComboBox { IsDropDownOpen: true } ||
            e.OriginalSource is ComboBoxItem ||
            DataContext is not MainPopupViewModel vm)
        {
            return;
        }

        int digit = e.Key switch
        {
            >= Key.D1 and <= Key.D5 => e.Key - Key.D0,
            >= Key.NumPad1 and <= Key.NumPad5 => e.Key - Key.NumPad0,
            _ => 0,
        };

        if (digit > 0 && vm.TrySelectModeByShortcut(digit))
        {
            e.Handled = true;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Hide();

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        LastDeactivatedUtc = DateTime.UtcNow;
        if (!AllowClose && IsVisible)
        {
            Hide();
        }
    }
}
