using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.App.Infrastructure;

public sealed class TrayIconHost : IDisposable
{
    private const int WmUser = 0x0400;
    private const int CallbackMessageId = WmUser + 0x101;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private readonly HwndSource _hwndSource;
    private readonly uint _iconId = 1;

    private nint _currentIconHandle;
    private string _tooltip = "PredatorHelper";
    private ThermalMode _currentMode = ThermalMode.Balanced;
    private ContextMenu? _contextMenu;
    private bool _iconAdded;
    private int _disposed;

    public TrayIconHost()
    {
        var parameters = new HwndSourceParameters("PredatorHelper_TraySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = new nint(-3), // HWND_MESSAGE
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        _currentIconHandle = CreateModeIconHandle(_currentMode);
        UpdateNotifyIcon(NimAdd);
        _iconAdded = true;
    }

    public event Action? LeftClickRequested;
    public event Action<ThermalMode>? QuickModeRequested;
    public event Action? FansWindowRequested;
    public event Action? RgbWindowRequested;
    public event Action? MonitoringWindowRequested;
    public event Action? ScenariosWindowRequested;
    public event Action? AcerServicesWindowRequested;
    public event Action? ExitRequested;

    public void SetModeState(ThermalMode mode, string tooltipText)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _currentMode = mode;
        _tooltip = TruncateTooltip(tooltipText);

        nint nextIcon = CreateModeIconHandle(mode);
        nint prevIcon = _currentIconHandle;
        _currentIconHandle = nextIcon;

        UpdateNotifyIcon(_iconAdded ? NimModify : NimAdd);
        _iconAdded = true;

        if (prevIcon != 0)
        {
            _ = Win32TrayNative.DestroyIcon(prevIcon);
        }
    }

    public void EnsureContextMenu(ContextMenu menu)
    {
        _contextMenu = menu;
    }

    public ContextMenu BuildDefaultContextMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(CreateMenuItem("Open PredatorHelper", () => LeftClickRequested?.Invoke()));
        menu.Items.Add(new Separator());

        var modeItem = new MenuItem { Header = "Performance Mode" };
        foreach (ThermalMode mode in Enum.GetValues<ThermalMode>())
        {
            ThermalMode captured = mode;
            modeItem.Items.Add(CreateMenuItem(mode.ToString(), () => QuickModeRequested?.Invoke(captured)));
        }

        menu.Items.Add(modeItem);
        menu.Items.Add(CreateMenuItem("Fans & GPU OC...", () => FansWindowRequested?.Invoke()));
        menu.Items.Add(CreateMenuItem("RGB Studio...", () => RgbWindowRequested?.Invoke()));
        menu.Items.Add(CreateMenuItem("Scenarios & Hotkeys...", () => ScenariosWindowRequested?.Invoke()));
        menu.Items.Add(CreateMenuItem("Monitoring & Health...", () => MonitoringWindowRequested?.Invoke()));
        menu.Items.Add(CreateMenuItem("Acer Services & Bloatware...", () => AcerServicesWindowRequested?.Invoke()));
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateMenuItem("Exit PredatorHelper", () => ExitRequested?.Invoke()));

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

        if (_currentIconHandle != 0)
        {
            _ = Win32TrayNative.DestroyIcon(_currentIconHandle);
            _currentIconHandle = 0;
        }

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

    private static MenuItem CreateMenuItem(string header, Action clickHandler)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => clickHandler();
        return item;
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == CallbackMessageId && Volatile.Read(ref _disposed) == 0)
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

    private static string TruncateTooltip(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "PredatorHelper";
        }

        return text.Length <= 120 ? text : text[..120];
    }

    private static unsafe nint CreateModeIconHandle(ThermalMode mode)
    {
        const int size = 16;
        uint bgraColor = mode switch
        {
            ThermalMode.Eco => 0xFF22C55Eu,
            ThermalMode.Quiet => 0xFF14B8A6u,
            ThermalMode.Balanced => 0xFF00AEC7u,
            ThermalMode.Performance => 0xFFF59E0Bu,
            ThermalMode.Turbo => 0xFFEF4444u,
            _ => 0xFF00AEC7u,
        };
        const uint centerWhite = 0xFFF8FAFCu;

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
            uint* pixels = (uint*)bitsPtr;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int dx = Math.Abs(x - 7) + (x > 7 ? 0 : 1);
                    int dy = Math.Abs(y - 7) + (y > 7 ? 0 : 1);
                    int manhattan = Math.Abs((x * 2) - 15) + Math.Abs((y * 2) - 15);
                    if (manhattan <= 4)
                    {
                        pixels[(y * size) + x] = centerWhite;
                    }
                    else if (x >= 2 && x <= 13 && y >= 2 && y <= 13 && manhattan <= 18)
                    {
                        pixels[(y * size) + x] = bgraColor;
                    }
                    else
                    {
                        pixels[(y * size) + x] = 0x00000000u;
                    }

                    _ = dx + dy;
                }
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
    }
}
