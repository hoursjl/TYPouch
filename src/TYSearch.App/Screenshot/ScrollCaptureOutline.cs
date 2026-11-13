using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace TYSearch.App.Screenshot;

// Four opaque strips lie outside captured pixels and never take part in capture hiding.
internal sealed class ScrollCaptureOutline : Window
{
    private readonly Int32Rect _bounds;

    internal ScrollCaptureOutline(Int32Rect bounds)
    {
        _bounds = bounds;
        Title = "长截图选区"; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true; Background = new SolidColorBrush(Color.FromRgb(54, 155, 230));
        ShowActivated = false; ShowInTaskbar = false; Topmost = true; Focusable = false;
        Width = Height = 2; Opacity = 0;
        // Native ownership would couple visibility to the temporarily hidden toolbar.
        SourceInitialized += (_, _) =>
        {
            ScrollCapturePlacement.MakeClickThrough(this);
            (PresentationSource.FromVisual(this) as HwndSource)?.AddHook(WindowMessage);
        };
    }

    internal void ShowAtBounds()
    {
        using var dpi = new CaptureBackend.PhysicalDpiScope();
        Show();
        var handle = new WindowInteropHelper(this).Handle;
        if (!SetWindowPos(handle, new IntPtr(-1), _bounds.X, _bounds.Y, _bounds.Width, _bounds.Height, 0x0050))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        Opacity = 1;
    }

    internal static Int32Rect[] EdgeBounds(Int32Rect region)
    {
        const int thickness = 2;
        var left = (long)region.X - thickness; var top = (long)region.Y - thickness;
        var right = (long)region.X + region.Width; var bottom = (long)region.Y + region.Height;
        if (region.Width < 1 || region.Height < 1 || left < int.MinValue || top < int.MinValue
            || right + thickness > int.MaxValue || bottom + thickness > int.MaxValue
            || (long)region.Width + thickness * 2 > int.MaxValue)
            throw new ArgumentException("选区边框超出可定位范围，请重新选取较小区域。", nameof(region));
        // Screen edges clip naturally; moving a strip inward would contaminate the image.
        return new[]
        {
            new Int32Rect((int)left, (int)top, region.Width + thickness * 2, thickness),
            new Int32Rect((int)left, (int)bottom, region.Width + thickness * 2, thickness),
            new Int32Rect((int)left, region.Y, thickness, region.Height),
            new Int32Rect((int)right, region.Y, thickness, region.Height)
        };
    }

    private IntPtr WindowMessage(IntPtr window, int message, IntPtr wparam, IntPtr lparam, ref bool handled)
    {
        if (message == 0x0084) { handled = true; return new IntPtr(-1); }
        return IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
