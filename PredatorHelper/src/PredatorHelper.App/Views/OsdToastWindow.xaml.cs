using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.App.Views;

public partial class OsdToastWindow : Window
{
    public static readonly DependencyProperty HeadlineTextProperty = DependencyProperty.Register(
        nameof(HeadlineText), typeof(string), typeof(OsdToastWindow), new PropertyMetadata("Balanced"));

    public static readonly DependencyProperty SubtitleTextProperty = DependencyProperty.Register(
        nameof(SubtitleText), typeof(string), typeof(OsdToastWindow), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush), typeof(Brush), typeof(OsdToastWindow), new PropertyMetadata(Brushes.DeepSkyBlue));

    private const int GwlExStyle = -20;
    private const nint WsExTransparent = 0x00000020;
    private const nint WsExToolWindow = 0x00000080;
    private const nint WsExNoActivate = 0x08000000;

    private readonly DispatcherTimer _hideTimer;

    public OsdToastWindow()
    {
        InitializeComponent();
        _hideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1800),
        };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            FadeOutAndHide();
        };
    }

    public string HeadlineText
    {
        get => (string)GetValue(HeadlineTextProperty);
        set => SetValue(HeadlineTextProperty, value);
    }

    public string SubtitleText
    {
        get => (string)GetValue(SubtitleTextProperty);
        set => SetValue(SubtitleTextProperty, value);
    }

    public Brush AccentBrush
    {
        get => (Brush)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public void ShowModeToast(ThermalMode mode, string scenarioName)
    {
        HeadlineText = $"{ModeVisuals.GetDisplayName(mode)} mode";
        SubtitleText = string.IsNullOrWhiteSpace(scenarioName) ? "PredatorHelper" : scenarioName;
        AccentBrush = ModeVisuals.GetBrush(mode);
        GlyphText.Text = mode switch
        {
            ThermalMode.Eco or ThermalMode.Quiet => "",
            ThermalMode.Balanced => "",
            ThermalMode.Performance => "",
            ThermalMode.Turbo => "",
            _ => "",
        };
        BuildLevelBar(ModeVisuals.GetShortcutDigit(mode), ModeVisuals.GetBrush(mode));
        ShowToast();
    }

    /// <summary>Shows a warning toast, e.g. when a requested mode was rejected (Turbo on battery).</summary>
    public void ShowWarningToast(string headline, string detail)
    {
        HeadlineText = headline;
        SubtitleText = detail;
        AccentBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
        GlyphText.Text = "";
        LevelBar.Children.Clear();
        LevelBar.Visibility = Visibility.Collapsed;
        ShowToast();
    }

    private void BuildLevelBar(int litCount, Brush accent)
    {
        LevelBar.Visibility = Visibility.Visible;
        LevelBar.Children.Clear();
        var dim = new SolidColorBrush(Color.FromArgb(0x40, 0xCB, 0xD5, 0xE1));
        for (int i = 1; i <= 5; i++)
        {
            LevelBar.Children.Add(new Border
            {
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Margin = new Thickness(i == 1 ? 0 : 3, 0, 0, 0),
                Background = i <= litCount ? accent : dim,
            });
        }
    }

    private void ShowToast()
    {
        Rect workArea = SystemParameters.WorkArea;
        Left = workArea.Left + ((workArea.Width - Width) / 2.0);
        Top = workArea.Top + 24;

        BeginAnimation(OpacityProperty, null);
        if (!IsVisible)
        {
            Opacity = 0;
            Show();
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
        }
        else
        {
            Opacity = 1;
        }

        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void FadeOutAndHide()
    {
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(220));
        fade.Completed += (_, _) =>
        {
            if (!_hideTimer.IsEnabled)
            {
                Hide();
                BeginAnimation(OpacityProperty, null);
                Opacity = 1;
            }
        };
        BeginAnimation(OpacityProperty, fade);
    }

    protected override void OnClosed(EventArgs e)
    {
        _hideTimer.Stop();
        base.OnClosed(e);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            nint exStyle = GetWindowLongPtr(hwnd, GwlExStyle);
            SetWindowLongPtr(hwnd, GwlExStyle, exStyle | WsExTransparent | WsExToolWindow | WsExNoActivate);
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr32Or64(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr32Or64(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(nint hWnd, int nIndex, int dwNewLong);

    private static nint GetWindowLongPtr(nint hWnd, int nIndex) =>
        nint.Size == 8 ? GetWindowLongPtr32Or64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

    private static nint SetWindowLongPtr(nint hWnd, int nIndex, nint newLong) =>
        nint.Size == 8 ? SetWindowLongPtr32Or64(hWnd, nIndex, newLong) : SetWindowLong32(hWnd, nIndex, (int)newLong);
}
