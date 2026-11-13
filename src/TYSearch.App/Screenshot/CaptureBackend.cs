using System.ComponentModel;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace TYSearch.App.Screenshot;

internal sealed record CaptureMonitor(Int32Rect Bounds);
internal sealed record CapturedDesktop(BitmapSource Image, Int32Rect Bounds, IReadOnlyList<CaptureMonitor> Monitors, IReadOnlyList<Rect>? Windows = null);

internal static class CaptureBackend
{
    public const long MaximumPixels = 64L * 1024 * 1024;

    public static CapturedDesktop Capture()
    {
        using var awareness = new PhysicalDpiScope();
        var monitors = new List<CaptureMonitor>();
        MonitorEnum callback = (IntPtr monitor, IntPtr dc, ref NativeRect rect, IntPtr data) =>
        {
            monitors.Add(new(new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top)));
            return true;
        };
        if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero) || monitors.Count == 0)
            throw new Win32Exception("无法获取当前桌面的显示器。");
        var left = monitors.Min(m => m.Bounds.X);
        var top = monitors.Min(m => m.Bounds.Y);
        var right = monitors.Max(m => m.Bounds.X + m.Bounds.Width);
        var bottom = monitors.Max(m => m.Bounds.Y + m.Bounds.Height);
        var bounds = new Int32Rect(left, top, right - left, bottom - top);
        if ((long)bounds.Width * bounds.Height > MaximumPixels)
            throw new InvalidOperationException("桌面总像素超过截图内存上限，请暂时减小显示器分辨率或数量。");
        using var bitmap = new System.Drawing.Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
            graphics.CopyFromScreen(left, top, 0, 0, bitmap.Size, System.Drawing.CopyPixelOperation.SourceCopy);
        var handle = bitmap.GetHbitmap();
        try
        {
            var source = Imaging.CreateBitmapSourceFromHBitmap(handle, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return new(source, bounds, monitors, WindowBounds());
        }
        finally { DeleteObject(handle); }
    }

    private static IReadOnlyList<Rect> WindowBounds()
    {
        var result = new List<Rect>();
        EnumWindow callback = (hwnd, data) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            if (DwmGetWindowAttribute(hwnd, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            NativeRect bounds;
            if (DwmGetWindowAttribute(hwnd, 9, out bounds, Marshal.SizeOf<NativeRect>()) != 0 && !GetWindowRect(hwnd, out bounds)) return true;
            var rect = new Rect(bounds.Left, bounds.Top, Math.Max(0, bounds.Right - bounds.Left), Math.Max(0, bounds.Bottom - bounds.Top));
            if (rect.Width >= 2 && rect.Height >= 2) result.Add(rect);
            return true;
        };
        EnumWindows(callback, IntPtr.Zero);
        return result;
    }

    public static void PlaceWindow(System.Windows.Window window, Int32Rect bounds, bool noActivate = false)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (!SetWindowPos(handle, new IntPtr(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height, noActivate ? 0x0050U : 0x0040U))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public static Point? CursorPosition() => GetPhysicalCursorPos(out var point) ? new Point(point.X, point.Y) : null;

    // Thread scope avoids changing the DPI contract of existing search and LAN windows.
    internal sealed class PhysicalDpiScope : IDisposable
    {
        private readonly IntPtr _previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
        public void Dispose() { if (_previous != IntPtr.Zero) SetThreadDpiAwarenessContext(_previous); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
    private delegate bool MonitorEnum(IntPtr monitor, IntPtr dc, ref NativeRect rect, IntPtr data);
    private delegate bool EnumWindow(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnum callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out NativeRect value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern bool GetPhysicalCursorPos(out NativePoint point);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
}
