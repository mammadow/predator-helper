using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.App.Infrastructure;

public sealed class TrayIconHost : IDisposable
{
    private const int WmUser = 0x0400;
    private const int CallbackMessageId = WmUser + 0x101;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const int WmSettingChange = 0x001A;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsExToolWindow = 0x00000080;
    private const int SmCxSmIcon = 49;
    private const uint MsgFltAllow = 1;

    private readonly HwndSource _hwndSource;
    private readonly uint _iconId = 1;
    private readonly string _appTitle;
    private readonly int _taskbarCreatedMessage;
    private readonly Dictionary<ThermalMode, nint> _iconCache = [];
    private readonly Dictionary<ThermalMode, MenuItem> _modeMenuItems = [];

    private nint _currentIconHandle;
    private string _tooltip;
    private ThermalMode _currentMode = ThermalMode.Balanced;
    private ContextMenu? _contextMenu;
    private bool _iconAdded;
    private bool _lightTaskbar;
    private int _disposed;

    public TrayIconHost(string appTitle = "PredatorHelper")
    {
        _appTitle = string.IsNullOrWhiteSpace(appTitle) ? "PredatorHelper" : appTitle;
        _tooltip = _appTitle;

        // A hidden top-level tool window (instead of HWND_MESSAGE) so we receive the broadcast
        // "TaskbarCreated" message and can re-add the icon after Explorer restarts.
        var parameters = new HwndSourceParameters("PredatorHelper_TraySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = WsPopup,
            ExtendedWindowStyle = WsExToolWindow,
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        _taskbarCreatedMessage = Win32TrayNative.RegisterWindowMessageW("TaskbarCreated");
        if (_taskbarCreatedMessage != 0)
        {
            // The app runs elevated; let the (non-elevated) shell's broadcast through UIPI.
            _ = Win32TrayNative.ChangeWindowMessageFilterEx(_hwndSource.Handle, (uint)_taskbarCreatedMessage, MsgFltAllow, 0);
        }

        // Windows announces a light/dark theme switch with WM_SETTINGCHANGE "ImmersiveColorSet".
        _ = Win32TrayNative.ChangeWindowMessageFilterEx(_hwndSource.Handle, WmSettingChange, MsgFltAllow, 0);
        _lightTaskbar = TaskbarUsesLightTheme();

        _currentIconHandle = GetOrCreateModeIcon(_currentMode);
        UpdateNotifyIcon(NimAdd);
        _iconAdded = true;
    }

    /// <summary>The hidden tray window. It lives as long as the app, so app-level dialogs can use it as their owner.</summary>
    public IntPtr Handle => _hwndSource.Handle;

    public event Action? LeftClickRequested;
    public event Action<ThermalMode>? QuickModeRequested;
    public event Action? FansWindowRequested;
    public event Action? RgbWindowRequested;
    public event Action? MonitoringWindowRequested;
    public event Action? ScenariosWindowRequested;
    public event Action? AcerServicesWindowRequested;
    public event Action? CheckForUpdatesRequested;
    public event Action? OverlayToggleRequested;
    public event Action? ExitRequested;

    public ThermalMode CurrentMode => _currentMode;

    public void SetModeState(ThermalMode mode, string tooltipText)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        string nextTooltip = TruncateTooltip(tooltipText);
        bool modeChanged = mode != _currentMode || _currentIconHandle == 0;
        bool tooltipChanged = !string.Equals(nextTooltip, _tooltip, StringComparison.Ordinal);
        if (!modeChanged && !tooltipChanged && _iconAdded)
        {
            return;
        }

        _currentMode = mode;
        _tooltip = nextTooltip;
        if (modeChanged)
        {
            _currentIconHandle = GetOrCreateModeIcon(mode);
            UpdateModeChecks();
        }

        UpdateNotifyIcon(_iconAdded ? NimModify : NimAdd);
        _iconAdded = true;
    }

    public void EnsureContextMenu(ContextMenu menu)
    {
        _contextMenu = menu;
    }

    public ContextMenu BuildDefaultContextMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(CreateMenuItem($"Open {_appTitle}", () => LeftClickRequested?.Invoke(), isDefault: true));
        menu.Items.Add(new Separator());

        _modeMenuItems.Clear();
        foreach (ThermalMode mode in Enum.GetValues<ThermalMode>())
        {
            ThermalMode captured = mode;
            MenuItem item = CreateMenuItem(ModeVisuals.GetDisplayName(mode), () => QuickModeRequested?.Invoke(captured));
            item.Icon = new Ellipse
            {
                Width = 10,
                Height = 10,
                Fill = ModeVisuals.GetBrush(mode),
            };
            item.InputGestureText = ModeVisuals.GetShortcutDigit(mode).ToString();
            _modeMenuItems[mode] = item;
            menu.Items.Add(item);
        }

        UpdateModeChecks();

        menu.Items.Add(new Separator());
        menu.Items.Add(CreateMenuItem("Fans & GPU Overclock…", () => FansWindowRequested?.Invoke()));
        menu.Items.Add(CreateMenuItem("RGB Studio…", () => RgbWindowRequested?.Invoke()));
        menu.Items.Add(CreateMenuItem("Scenarios & Hotkeys…", () => ScenariosWindowRequested?.Invoke()));
        menu.Items.Add(CreateMenuItem("Monitoring & Health…", () => MonitoringWindowRequested?.Invoke()));
        menu.Items.Add(CreateMenuItem("Acer Services & Driver…", () => AcerServicesWindowRequested?.Invoke()));
        MenuItem overlay = CreateMenuItem("In-game overlay", () => OverlayToggleRequested?.Invoke());
        overlay.InputGestureText = "Ctrl+Predator";
        menu.Items.Add(overlay);
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = $"Version {AppInfo.DisplayVersion}", IsEnabled = false });
        menu.Items.Add(CreateMenuItem("Check for Updates…", () => CheckForUpdatesRequested?.Invoke()));
        menu.Items.Add(CreateMenuItem($"Exit {_appTitle}", () => ExitRequested?.Invoke()));

        _contextMenu = menu;
        return menu;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_iconAdded)
        {
            _iconAdded = false;
            var data = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwndSource.Handle,
                uID = _iconId,
            };
            _ = Win32TrayNative.Shell_NotifyIconW(NimDelete, ref data);
        }

        foreach (nint icon in _iconCache.Values)
        {
            if (icon != 0)
            {
                _ = Win32TrayNative.DestroyIcon(icon);
            }
        }

        _iconCache.Clear();
        _currentIconHandle = 0;

        try
        {
            _hwndSource.RemoveHook(WndProc);
            if (_hwndSource.CheckAccess())
            {
                _hwndSource.Dispose();
            }
            else if (!_hwndSource.Dispatcher.HasShutdownStarted)
            {
                _ = _hwndSource.Dispatcher.BeginInvoke(() => _hwndSource.Dispose());
            }
        }
        catch
        {
            // Ignore cross-thread / shutdown teardown failures during crash cleanup.
        }
    }

    private static MenuItem CreateMenuItem(string header, Action clickHandler, bool isDefault = false)
    {
        var item = new MenuItem { Header = header };
        if (isDefault)
        {
            item.FontWeight = FontWeights.SemiBold;
        }

        item.Click += (_, _) => clickHandler();
        return item;
    }

    private void UpdateModeChecks()
    {
        foreach ((ThermalMode mode, MenuItem item) in _modeMenuItems)
        {
            item.IsChecked = mode == _currentMode;
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return 0;
        }

        if (_taskbarCreatedMessage != 0 && msg == _taskbarCreatedMessage)
        {
            // Explorer restarted: the old icon is gone, add it again.
            UpdateNotifyIcon(NimAdd);
            _iconAdded = true;
            return 0;
        }

        if (msg == WmSettingChange && lParam != 0 && Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet")
        {
            OnColorSchemeChanged();
            return 0;
        }

        if (msg == CallbackMessageId)
        {
            int mouseMsg = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == WmLButtonUp)
            {
                LeftClickRequested?.Invoke();
                handled = true;
            }
            else if (mouseMsg is WmRButtonUp or WmContextMenu)
            {
                _ = Win32TrayNative.SetForegroundWindow(_hwndSource.Handle);
                ContextMenu menu = _contextMenu ?? BuildDefaultContextMenu();
                menu.IsOpen = true;
                handled = true;
            }
        }

        return 0;
    }

    private void UpdateNotifyIcon(uint message)
    {
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwndSource.Handle,
            uID = _iconId,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = CallbackMessageId,
            hIcon = _currentIconHandle,
            szTip = _tooltip,
        };
        _ = Win32TrayNative.Shell_NotifyIconW(message, ref data);
    }

    private string TruncateTooltip(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return _appTitle;
        }

        return text.Length <= 120 ? text : text[..120];
    }

    // A light taskbar needs the fan's dark edge (Quiet's white fan would vanish without it), so the
    // icons are drawn again when the theme switches.
    private void OnColorSchemeChanged()
    {
        bool light = TaskbarUsesLightTheme();
        if (light == _lightTaskbar)
        {
            return;
        }

        _lightTaskbar = light;
        nint[] previous = [.. _iconCache.Values];
        _iconCache.Clear();
        _currentIconHandle = GetOrCreateModeIcon(_currentMode);
        if (_iconAdded)
        {
            // The shell keeps its own copy of the icon, so the old handles can go once it has the new one.
            UpdateNotifyIcon(NimModify);
        }

        foreach (nint icon in previous)
        {
            if (icon != 0)
            {
                _ = Win32TrayNative.DestroyIcon(icon);
            }
        }
    }

    private static bool TaskbarUsesLightTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return IsLightTheme(key?.GetValue("SystemUsesLightTheme"));
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads Windows' SystemUsesLightTheme value, which the taskbar follows: 1 is light, anything else
    /// (or no value, as before Windows 10 1903, whose taskbar was always dark) is dark.
    /// </summary>
    internal static bool IsLightTheme(object? systemUsesLightTheme) => systemUsesLightTheme is int flag && flag != 0;

    private nint GetOrCreateModeIcon(ThermalMode mode)
    {
        if (_iconCache.TryGetValue(mode, out nint cached) && cached != 0)
        {
            return cached;
        }

        nint created = CreateModeIconHandle(mode, ResolveTrayIconSize(), _lightTaskbar);
        if (created != 0)
        {
            _iconCache[mode] = created;
        }

        return created;
    }

    private static int ResolveTrayIconSize()
    {
        try
        {
            uint dpi = Win32TrayNative.GetDpiForSystem();
            int size = Win32TrayNative.GetSystemMetricsForDpi(SmCxSmIcon, dpi);
            if (size >= 16 && size <= 64)
            {
                return size;
            }
        }
        catch (EntryPointNotFoundException)
        {
            // Pre-1607 Windows: fall back to the system metric below.
        }

        int fallback = Win32TrayNative.GetSystemMetrics(SmCxSmIcon);
        return fallback is >= 16 and <= 64 ? fallback : 16;
    }

    /// <summary>
    /// Draws the app's six-blade fan in the mode's color at the exact tray size, so the icon stays crisp
    /// at 125/150/200% scaling instead of being upscaled from 16 px. On a light taskbar the fan gets a dark
    /// edge.
    /// </summary>
    internal static uint[] RenderModeIconPixels(ThermalMode mode, int size, bool lightTaskbar = false) =>
        TrayIconRenderer.Render(size, ModeVisuals.GetArgb(mode), outlined: lightTaskbar);

    private static unsafe nint CreateModeIconHandle(ThermalMode mode, int size, bool lightTaskbar)
    {
        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = size,
            biHeight = -size, // top-down DIB
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0, // BI_RGB
        };

        nint hbmColor = Win32TrayNative.CreateDIBSection(0, ref bmi, 0, out void* bitsPtr, 0, 0);
        if (hbmColor == 0 || bitsPtr == null)
        {
            return 0;
        }

        nint hbmMask = Win32TrayNative.CreateBitmap(size, size, 1, 1, 0);
        if (hbmMask == 0)
        {
            _ = Win32TrayNative.DeleteObject(hbmColor);
            return 0;
        }

        try
        {
            uint[] rendered = RenderModeIconPixels(mode, size, lightTaskbar);
            uint* pixels = (uint*)bitsPtr;
            for (int i = 0; i < rendered.Length; i++)
            {
                pixels[i] = rendered[i];
            }

            var iconInfo = new ICONINFO
            {
                fIcon = true,
                hbmMask = hbmMask,
                hbmColor = hbmColor,
            };
            return Win32TrayNative.CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            _ = Win32TrayNative.DeleteObject(hbmMask);
            _ = Win32TrayNative.DeleteObject(hbmColor);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uVersionOrTimeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    private static partial class Win32TrayNative
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        internal static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

        [DllImport("gdi32.dll")]
        internal static extern unsafe nint CreateDIBSection(
            nint hdc,
            ref BITMAPINFOHEADER pbmi,
            uint usage,
            out void* ppvBits,
            nint hSection,
            uint offset);

        [DllImport("gdi32.dll")]
        internal static extern nint CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, nint lpBits);

        [DllImport("gdi32.dll")]
        internal static extern bool DeleteObject(nint ho);

        [DllImport("user32.dll")]
        internal static extern nint CreateIconIndirect(ref ICONINFO piconinfo);

        [DllImport("user32.dll")]
        internal static extern bool DestroyIcon(nint hIcon);

        [DllImport("user32.dll")]
        internal static extern bool SetForegroundWindow(nint hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern int RegisterWindowMessageW(string lpString);

        [DllImport("user32.dll")]
        internal static extern bool ChangeWindowMessageFilterEx(nint hwnd, uint message, uint action, nint pChangeFilterStruct);

        [DllImport("user32.dll")]
        internal static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        internal static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

        [DllImport("user32.dll")]
        internal static extern uint GetDpiForSystem();
    }
}
