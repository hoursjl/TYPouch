using System.Runtime.InteropServices;

namespace TYPouch.App.FlyingMouse;

// A delayed drop belongs to the original HWND and client point, never a later foreground window.
internal sealed class FlyingMouseDropTargetAnchor
{
    private readonly IntPtr _window, _root;
    private readonly uint _process, _thread;
    private readonly Point _client;
    private FlyingMouseDropTargetAnchor(IntPtr window, IntPtr root, uint process, uint thread, Point client)
    { _window = window; _root = root; _process = process; _thread = thread; _client = client; }
    internal static FlyingMouseDropTargetAnchor? Capture(int x, int y)
    {
        var point = new Point { X = x, Y = y };
        IntPtr window = WindowFromPoint(point), root = GetAncestor(window, 2);
        uint thread = GetWindowThreadProcessId(window, out uint process);
        if (window == IntPtr.Zero || root == IntPtr.Zero || thread == 0 || !ScreenToClient(window, ref point)) return null;
        return new(window, root, process, thread, point);
    }
    internal static FlyingMouseDropTargetAnchor? CaptureForPaste(int x, int y, IntPtr root, IntPtr focus, int process)
    {
        var target = Capture(x, y);
        return target is not null && target._root == root && target._process == process &&
            (target._window == focus || IsChild(focus, target._window)) ? target : null;
    }
    internal bool Matches(FlyingMouseDropPoint point) => point.Window == _window && point.Root == _root && point.Process == _process;
    internal bool Alive => IsWindow(_window) && GetAncestor(_window, 2) == _root &&
        GetWindowThreadProcessId(_window, out uint process) == _thread && process == _process;
    internal bool Ready(out (int X, int Y) position)
    {
        var point = _client; position = default;
        if (!Alive || !IsWindowVisible(_window) || IsIconic(_root) || !ClientToScreen(_window, ref point)) return false;
        position = (point.X, point.Y);
        // OLE must hit the original target without activating it or moving the real pointer.
        return WindowFromPoint(point) == _window;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr window, ref Point point);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref Point point);
}
