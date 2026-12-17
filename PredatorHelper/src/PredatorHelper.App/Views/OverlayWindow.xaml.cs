using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.App.Views;

/// <summary>
/// The in-game overlay: a small click-through card that never takes focus, placed in a corner of the monitor the
/// game is on. Shows over borderless and windowed games; a game in exclusive fullscreen draws over it.
/// </summary>
public partial class OverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const nint WsExTransparent = 0x00000020;
    private const nint WsExToolWindow = 0x00000080;
    private const nint WsExNoActivate = 0x08000000;
    private const double MarginDip = 12;

    private readonly OverlayViewModel _viewModel;
    private readonly DispatcherTimer _timer;

    public OverlayWindow(OverlayViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = viewModel;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            _viewModel.Refresh();
            PlaceInCorner();
        };
        SizeChanged += (_, _) => PlaceInCorner();
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    public bool IsOverlayShown => IsVisible;

    public void Toggle()
    {
        if (IsVisible)
        {
            HideOverlay();
        }
        else
        {
            ShowOverlay();
        }
    }

    public void ShowOverlay()
    {
        _viewModel.Activate();
        if (!IsVisible)
        {
            Show();
        }

        PlaceInCorner();
        _timer.Start();
    }

    public void HideOverlay()
    {
        _timer.Stop();
        Hide();
        _viewModel.Deactivate();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            nint exStyle = NativeMethods.GetWindowLongPtr(hwnd, GwlExStyle);
            NativeMethods.SetWindowLongPtr(hwnd, GwlExStyle, exStyle | WsExTransparent | WsExToolWindow | WsExNoActivate);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Deactivate();
        base.OnClosed(e);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OverlayViewModel.Corner) && IsVisible)
        {
            PlaceInCorner();
        }
    }

    /// <summary>
    /// Puts the card in the chosen corner of the foreground window's monitor, in physical pixels so it lands right on
    /// monitors with different scaling, and puts it back on top of other topmost windows.
    /// </summary>
    private void PlaceInCorner()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0 || !IsVisible)
        {
            return;
        }

        nint foreground = ForegroundWindow.Handle();
        nint monitor = NativeMethods.MonitorFromWindow(foreground != 0 ? foreground : hwnd, NativeMethods.MonitorDefaultToNearest);
        var info = new NativeMethods.MonitorInfo { cbSize = (uint)Marshal.SizeOf<NativeMethods.MonitorInfo>() };
        if (monitor == 0 || !NativeMethods.GetMonitorInfo(monitor, ref info) || !NativeMethods.GetWindowRect(hwnd, out NativeMethods.Rect own))
        {
            return;
        }

        // A fullscreen game covers the taskbar, so use the whole monitor; otherwise keep clear of the taskbar. The
        // desktop also covers the whole monitor but leaves the taskbar showing.
        bool foregroundIsFullscreen = foreground != 0
            && !OverlayPlacement.IsDesktopWindowClass(ClassName(foreground))
            && NativeMethods.GetWindowRect(foreground, out NativeMethods.Rect fg)
            && fg.Left <= info.rcMonitor.Left && fg.Top <= info.rcMonitor.Top
            && fg.Right >= info.rcMonitor.Right && fg.Bottom >= info.rcMonitor.Bottom;
        NativeMethods.Rect area = foregroundIsFullscreen ? info.rcMonitor : info.rcWork;

        // The monitor the card is moving to, which may be scaled differently from the one it's on.
        uint dpi = NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MdtEffectiveDpi, out uint dpiX, out _) == 0
            ? dpiX
            : NativeMethods.GetDpiForWindow(hwnd);
        int margin = (int)Math.Round(MarginDip * (dpi == 0 ? 96 : dpi) / 96.0);
        (int x, int y) = OverlayPlacement.GetPosition(
            _viewModel.Corner,
            area.Left, area.Top, area.Right, area.Bottom,
            own.Right - own.Left, own.Bottom - own.Top,
            margin);

        NativeMethods.SetWindowPos(
            hwnd, NativeMethods.HwndTopmost, x, y, 0, 0,
            NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate | NativeMethods.SwpNoOwnerZOrder);
    }

    private static string ClassName(nint hwnd)
    {
        var buffer = new char[64];
        int length = NativeMethods.GetClassName(hwnd, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : string.Empty;
    }

    private static class NativeMethods
    {
        public const int MdtEffectiveDpi = 0;

        [DllImport("shcore.dll")]
        public static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(nint hWnd, char[] lpClassName, int nMaxCount);

        public const uint MonitorDefaultToNearest = 2;
        public const uint SwpNoSize = 0x0001;
        public const uint SwpNoActivate = 0x0010;
        public const uint SwpNoOwnerZOrder = 0x0200;
        public static readonly nint HwndTopmost = -1;

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MonitorInfo
        {
            public uint cbSize;
            public Rect rcMonitor;
            public Rect rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        public static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetMonitorInfo(nint hMonitor, ref MonitorInfo lpmi);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(nint hWnd, out Rect lpRect);

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(nint hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        public static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        public static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);
    }
}

/// <summary>Where the overlay goes inside a monitor's area, in pixels.</summary>
public static class OverlayPlacement
{
    /// <summary>The window classes of the desktop behind all windows (wallpaper and icons).</summary>
    public static bool IsDesktopWindowClass(string className) => className is "Progman" or "WorkerW";

    public static (int X, int Y) GetPosition(
        OverlayCorner corner, int left, int top, int right, int bottom, int width, int height, int margin)
    {
        bool rightSide = corner is OverlayCorner.TopRight or OverlayCorner.BottomRight;
        bool bottomSide = corner is OverlayCorner.BottomLeft or OverlayCorner.BottomRight;
        int x = rightSide ? right - width - margin : left + margin;
        int y = bottomSide ? bottom - height - margin : top + margin;
        return (Math.Max(left, x), Math.Max(top, y));
    }
}
