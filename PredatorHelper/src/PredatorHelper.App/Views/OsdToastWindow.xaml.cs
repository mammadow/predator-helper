using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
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
            Interval = TimeSpan.FromMilliseconds(1500),
        };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            Hide();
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
        HeadlineText = $"{mode} Mode";
        SubtitleText = string.IsNullOrWhiteSpace(scenarioName) ? "PredatorHelper" : scenarioName;
        AccentBrush = mode switch
        {
            ThermalMode.Quiet => new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)),
            ThermalMode.Balanced => new SolidColorBrush(Color.FromRgb(0x00, 0xAE, 0xC7)),
            ThermalMode.Performance => new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)),
            ThermalMode.Turbo => new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
            _ => new SolidColorBrush(Color.FromRgb(0x00, 0xAE, 0xC7)),
        };

        Rect workArea = SystemParameters.WorkArea;
        Left = workArea.Left + ((workArea.Width - Width) / 2.0);
        Top = workArea.Top + 32;

        if (!IsVisible)
        {
            Show();
        }

        _hideTimer.Stop();
        _hideTimer.Start();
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
