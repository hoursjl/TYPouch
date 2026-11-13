using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace TYSearch.App.Tray;

// Pure Win32 tray icon. The message-only window is created through
// RegisterClass/CreateWindowEx instead of HwndSource, so tray presence
// alone never initializes the WPF input/pen stack (memory and threads).
public sealed class TrayIcon : IDisposable
{
    private const int NIM_ADD = 0, NIM_DELETE = 2;
    private const int NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    private const int WM_APP_MSG = 0x0400 + 1;
    private const int WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_DESTROY = 0x0002;
    private const int HWND_MESSAGE_PARENT = -3;
    private static readonly WndProcDelegate _wndProc = WndProcStatic;
    private static IntPtr _classWnd;

    private NOTIFYICONDATA _data;
    private IntPtr _hwnd;
    private Icon? _trayIcon;
    private Icon[]? _attentionIcons;
    private readonly DispatcherTimer _blinkTimer;
    private int _animationIndex;
    private ContextMenu? _menu;
    private MenuItem? _toggleItem;
    private bool _disposed;
    private bool _suppressNextRelease;
    private int _unread, _pending;
    private Color _accent = Color.FromArgb(10, 132, 255);

    public event Action? ToggleRequested;
    public event Action? OpenRequested;
    public event Action? ExitRequested;
    public event Action? HelpRequested;
    public event Action? SettingsRequested;
    public event Action? NotificationClicked;
    public event Action? LanRequested;
    public event Action? ScreenshotRequested;

    public TrayIcon()
    {
        _blinkTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(110)
        };
        _blinkTimer.Tick += OnBlinkTick;
        Instance = this;
        _hwnd = CreateMessageWindow();

        _menu = BuildMenu();

        _data = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_APP_MSG,
            hIcon = LoadBrandIcon(),
            szTip = "TYPouch"
        };
        if (!Shell_NotifyIcon(NIM_ADD, ref _data))
        {
            int error = Marshal.GetLastWin32Error();
            Dispose();
            throw new InvalidOperationException(
                $"Shell_NotifyIcon add failed, error {error}");
        }
    }

    // Balloon notifications do not activate or move the user's foreground window.
    public void ShowNotification(string title, string body)
    {
        if (_disposed) return;
        var notification = _data;
        notification.uFlags = 0x10; // NIF_INFO
        notification.szInfoTitle = title[..Math.Min(title.Length, 63)];
        notification.szInfo = body[..Math.Min(body.Length, 255)];
        notification.dwInfoFlags = 1;
        Shell_NotifyIcon(1, ref notification); // NIM_MODIFY
    }

    public void SetWindowVisible(bool visible)
    {
        if (_toggleItem is not null)
        {
            _toggleItem.Header = visible ? "隐藏搜索框" : "显示/隐藏搜索框";
        }
    }

    private ContextMenu BuildMenu()
    {
        _toggleItem = new MenuItem { Header = "显示/隐藏搜索框" };
        _toggleItem.Click += (_, _) => ToggleRequested?.Invoke();
        var exitItem = new MenuItem { Header = "退出" };
        exitItem.Click += (_, _) => ExitRequested?.Invoke();
        var settingsItem = new MenuItem { Header = "设置" };
        settingsItem.Click += (_, _) => SettingsRequested?.Invoke();
        var helpItem = new MenuItem { Header = "使用帮助" };
        helpItem.Click += (_, _) => HelpRequested?.Invoke();
        var lanItem = new MenuItem { Header = "局域网消息与文件" };
        lanItem.Click += (_, _) => LanRequested?.Invoke();
        var screenshotItem = new MenuItem { Header = "截图" };
        screenshotItem.Click += (_, _) => ScreenshotRequested?.Invoke();
        return new ContextMenu { Items = { _toggleItem, screenshotItem, lanItem, settingsItem, helpItem, new Separator(), exitItem } };
    }

    public void SetUnread(int unread, int pending)
    {
        unread = Math.Max(0, unread); pending = Math.Max(0, pending);
        if (_disposed || (_unread == unread && _pending == pending)) return;
        UpdateGlyph(unread, pending, _accent);
    }

    public void SetAccent(Color accent)
    {
        if (_disposed || _accent == accent) return;
        UpdateGlyph(_unread, _pending, accent);
    }

    // Theme changes redraw the icon even when notification counts stay unchanged.
    private void UpdateGlyph(int unread, int pending, Color accent)
    {
        var next = TrayGlyph.CreateIcon(TargetSize(), unread, pending, accent);
        Icon[]? frames = null;
        try
        {
            if (unread > 0 || pending > 0)
            {
                frames = new Icon[7];
                for (int index = 0; index < frames.Length; index++)
                    frames[index] = TrayGlyph.CreateFrameIcon(TargetSize(), unread, pending, index + 1);
            }
        }
        catch
        {
            next.Dispose();
            if (frames is not null) foreach (var frame in frames) frame?.Dispose();
            throw;
        }
        var changed = _data; changed.uFlags = NIF_ICON | NIF_TIP; changed.hIcon = next.Handle;
        changed.szTip = $"TYPouch · 未读消息 {unread} · 未查看文件 {pending}";
        if (!Shell_NotifyIcon(1, ref changed))
        {
            next.Dispose();
            if (frames is not null) foreach (var frame in frames) frame.Dispose();
            return;
        }
        var previous = _trayIcon; var previousFrames = _attentionIcons;
        _trayIcon = next; _attentionIcons = frames; _animationIndex = 0;
        _data.hIcon = next.Handle; _data.szTip = changed.szTip;
        _unread = unread; _pending = pending; _accent = accent;
        _blinkTimer.Interval = TimeSpan.FromMilliseconds(110);
        _blinkTimer.IsEnabled = frames is not null;
        previous?.Dispose();
        if (previousFrames is not null) foreach (var frame in previousFrames) frame.Dispose();
    }

    // Keep the badge fixed while the pouch swings through cached frames.
    private void OnBlinkTick(object? sender, EventArgs e)
    {
        if (_disposed || _trayIcon is null || _attentionIcons is null) return;
        int nextIndex = (_animationIndex + 1) % 8;
        var changed = _data; changed.uFlags = NIF_ICON;
        changed.hIcon = nextIndex == 0 ? _trayIcon.Handle : _attentionIcons[nextIndex - 1].Handle;
        if (!Shell_NotifyIcon(1, ref changed)) return;
        _animationIndex = nextIndex;
        _data.hIcon = changed.hIcon;
        _blinkTimer.Interval = TimeSpan.FromMilliseconds(nextIndex == 7 ? 480 : 110);
    }
    private static int TargetSize() => Math.Clamp((int)Math.Round(16d * GetDpiForSystem() / 96), 16, 64);
    private static IntPtr LoadBrandIcon()
    {
        var icon = TrayGlyph.CreateIcon(TargetSize(), 0, 0); Instance!._trayIcon = icon; return icon.Handle;
    }

    private static IntPtr CreateMessageWindow()
    {
        const int CS_HREDRAW = 2, CS_VREDRAW = 1;
        string className = "TYSearchTrayMessageWindow";
        var hInstance = GetModuleHandle(null);

        var wndClass = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            style = CS_HREDRAW | CS_VREDRAW,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = className
        };
        ushort atom = RegisterClassEx(ref wndClass);
        if (atom == 0 && Marshal.GetLastWin32Error() != 1410) // ERROR_CLASS_ALREADY_EXISTS
        {
            throw new InvalidOperationException(
                $"RegisterClassEx failed, error {Marshal.GetLastWin32Error()}");
        }

        IntPtr hwnd = CreateWindowEx(
            0, className, "TYSearchTrayHost", 0, 0, 0, 0, 0,
            new IntPtr(HWND_MESSAGE_PARENT), IntPtr.Zero, hInstance, IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"CreateWindowEx failed, error {Marshal.GetLastWin32Error()}");
        }

        _classWnd = hwnd;
        return hwnd;
    }

    private static IntPtr WndProcStatic(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_APP_MSG && _classWnd == hwnd)
        {
            switch ((int)lParam)
            {
                case WM_LBUTTONDBLCLK:
                    // The first release already opened the window; consume the second.
                    if (Instance is { } doubleClick) doubleClick._suppressNextRelease = true;
                    return IntPtr.Zero;
                case WM_LBUTTONUP:
                    if (Instance is { } tray)
                    {
                        if (tray._suppressNextRelease) tray._suppressNextRelease = false;
                        else tray.OpenRequested?.Invoke();
                    }
                    return IntPtr.Zero;
                case 0x0405: // NIN_BALLOONUSERCLICK
                    Instance?.NotificationClicked?.Invoke();
                    return IntPtr.Zero;
                case WM_RBUTTONUP:
                    Instance?.ShowMenu();
                    return IntPtr.Zero;
            }
        }

        if (msg == WM_DESTROY)
        {
            PostQuitMessage(0);
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static TrayIcon? Instance { get; set; }

    private void ShowMenu()
    {
        if (_menu is null)
        {
            return;
        }

        Instance = this;
        _menu.Placement = PlacementMode.MousePoint;
        _menu.IsOpen = true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _blinkTimer.Stop();
        _blinkTimer.Tick -= OnBlinkTick;
        Shell_NotifyIcon(NIM_DELETE, ref _data);
        // The Icon object owns the HICON; its Dispose calls DestroyIcon once.
        _trayIcon?.Dispose();
        if (_attentionIcons is not null) foreach (var frame in _attentionIcons) frame.Dispose();
        _data.hIcon = IntPtr.Zero;
        _trayIcon = null;
        _attentionIcons = null;
        _menu?.Items.Clear();
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
        _menu = null;
        Instance = null;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
    }

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll")]
    private static extern int GetDpiForSystem();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}

