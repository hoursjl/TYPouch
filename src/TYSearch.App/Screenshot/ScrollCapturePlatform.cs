using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace TYSearch.App.Screenshot;

// Wheel messages target the original window; no global hook or foreground input is injected.
internal sealed class ScrollCaptureInput(Int32Rect region)
{
    private IntPtr _target;
    private IntPtr _root;
    private uint _process;
    private uint _thread;
    private bool _stopped;

    // Only an explicit user restart may bind a fresh automatic-scroll target.
    internal void Reset() { _target = IntPtr.Zero; _root = IntPtr.Zero; _process = 0; _thread = 0; _stopped = false; }

    public bool Scroll(ScrollDirection direction) => ScrollStep(direction, reverse: false);

    internal bool ScrollStep(ScrollDirection direction, bool reverse)
    {
        if (_stopped) return false;
        if (direction is not (ScrollDirection.Vertical or ScrollDirection.Horizontal) || region.Width < 1 || region.Height < 1)
            return Stop();
        using var dpi = new CaptureBackend.PhysicalDpiScope();
        var x = (long)region.X + region.Width / 2; var y = (long)region.Y + region.Height / 2;
        // Wheel messages encode screen coordinates as signed 16-bit values.
        if (x < short.MinValue || x > short.MaxValue || y < short.MinValue || y > short.MaxValue) return Stop();
        var point = new NativePoint { X = (int)x, Y = (int)y };
        var target = WindowFromPoint(point);
        var root = GetAncestor(target, 2);
        var thread = GetWindowThreadProcessId(target, out var process);
        if (target == IntPtr.Zero || root == IntPtr.Zero || thread == 0 || process == 0 || process == (uint)Environment.ProcessId)
            return Stop();
        // Bind only after capture chrome is hidden; never retarget an existing automatic run.
        if (_target == IntPtr.Zero) { _target = target; _root = root; _process = process; _thread = thread; }
        if (target != _target || root != _root || process != _process || thread != _thread
            || !IsWindow(_target) || !IsWindowVisible(_target) || !IsWindowVisible(_root) || IsIconic(_root)) return Stop();
        var delta = direction == ScrollDirection.Vertical ? -120 : 120;
        if (reverse) delta = -delta;
        var wparam = new UIntPtr(unchecked((uint)(delta << 16)));
        var lparam = new IntPtr(unchecked((point.Y << 16) | (point.X & 0xffff)));
        if (SendMessageTimeout(_target, direction == ScrollDirection.Vertical ? 0x020aU : 0x020eU,
            wparam, lparam, 0x23, 250, out _) == IntPtr.Zero) return Stop();
        return true;
    }

    private bool Stop() { _stopped = true; return false; }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SendMessageTimeout(IntPtr window, uint message,
        UIntPtr wparam, IntPtr lparam, uint flags, uint timeout, out UIntPtr result);
}

internal static class ScrollCapturePlacement
{
    internal static void Place(Window window, Int32Rect region, bool preview)
    {
        using var dpi = new CaptureBackend.PhysicalDpiScope();
        var rect = new NativeRect { Left = region.X, Top = region.Y, Right = region.X + region.Width, Bottom = region.Y + region.Height };
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var monitor = MonitorFromRect(ref rect, 2);
        if (!GetMonitorInfo(monitor, ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var scale = PresentationSource.FromVisual(window)?.CompositionTarget?.TransformToDevice ?? System.Windows.Media.Matrix.Identity;
        var width = Math.Min((int)Math.Ceiling(window.ActualWidth * scale.M11), info.Work.Right - info.Work.Left);
        var height = Math.Min((int)Math.Ceiling(window.ActualHeight * scale.M22), info.Work.Bottom - info.Work.Top);
        var x = preview ? region.X + region.Width + 10 : region.X + region.Width - width;
        if (preview && x + width > info.Work.Right) x = region.X - width - 10;
        var y = preview ? region.Y : region.Y + region.Height + 8;
        if (!preview && y + height > info.Work.Bottom) y = region.Y - height - 8;
        x = Math.Clamp(x, info.Work.Left, Math.Max(info.Work.Left, info.Work.Right - width));
        y = Math.Clamp(y, info.Work.Top, Math.Max(info.Work.Top, info.Work.Bottom - height));
        // Place only during visible layout; PlaceWindow includes SWP_SHOWWINDOW.
        CaptureBackend.PlaceWindow(window, new(x, y, Math.Max(1, width), Math.Max(1, height)), noActivate: true);
    }

    internal static bool Intersects(Window window, Int32Rect region)
    {
        using var dpi = new CaptureBackend.PhysicalDpiScope();
        if (!window.IsVisible || !GetWindowRect(new WindowInteropHelper(window).Handle, out var r)) return false;
        return r.Left < region.X + region.Width && r.Right > region.X && r.Top < region.Y + region.Height && r.Bottom > region.Y;
    }

    internal static void MakeClickThrough(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        SetWindowLongPtr(handle, -20, new IntPtr(GetWindowLongPtr(handle, -20).ToInt64() | 0x080000a0L));
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref NativeRect rect, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
}
