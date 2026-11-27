using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal sealed record FlyingMouseDropPoint(int X, int Y, IntPtr Window, IntPtr Root = default, int Process = 0,
    string? Directory = null, long Captured = 0, bool ShellView = false, bool Desktop = false, IntPtr Tab = default);
internal sealed record FlyingMousePasteTarget(IntPtr Root, int Process, bool Desktop, IntPtr Tab);
internal sealed record FlyingMouseApplicationPasteTarget(FlyingMouseDropTargetAnchor? Anchor);

// Record the Shell location once, before starting the transfer. Only app drops use a window anchor later.
internal static class FlyingMouseDropTarget
{
    internal static FlyingMouseDropPoint? Capture(int? x = null, int? y = null)
    {
        NativePoint point;
        if (x is { } px && y is { } py) point = new() { X = px, Y = py };
        else if (!GetCursorPos(out point)) return null;
        IntPtr window = WindowFromPoint(point), root = GetAncestor(window, 2);
        GetWindowThreadProcessId(root, out int process);
        string name = Class(root);
        bool desktop = name is "Progman" or "WorkerW";
        bool explorer = name is "CabinetWClass" or "ExploreWClass" && IsFolderView(window, root);
        return new(point.X, point.Y, window, root, process, ShellView: desktop || explorer,
            Desktop: desktop, Tab: explorer ? ActiveTab(window, root) : default);
    }

    internal static FlyingMousePasteTarget? CapturePaste()
    {
        IntPtr root = GetForegroundWindow();
        uint thread = GetWindowThreadProcessId(root, out int process);
        if (thread == 0) return null;
        switch (Class(root))
        {
            case "Progman": case "WorkerW": return new(root, process, true, default);
            case "CabinetWClass": case "ExploreWClass":
                var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
                if (!GetGUIThreadInfo(thread, ref info) || info.Caret != IntPtr.Zero ||
                    !IsFolderView(info.Focus, root) || GetAncestor(info.Focus, 2) != root) return null;
                return new(root, process, false, ActiveTab(info.Focus, root));
            default: return CaptureDesktopChild(root, thread);
        }
    }

    private static FlyingMousePasteTarget? CaptureDesktopChild(IntPtr foreground, uint thread)
    {
        // Desktop managers can focus a child window owned by another process.
        IntPtr root = GetAncestor(foreground, 2), shell = GetShellWindow();
        if (root == IntPtr.Zero || root == foreground || shell == IntPtr.Zero) return null;
        GetWindowThreadProcessId(root, out int process);
        if (process == 0) return null;
        if (root != shell)
        {
            GetWindowThreadProcessId(shell, out int shellProcess);
            if (process != shellProcess || Class(root) != "WorkerW") return null;
        }
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (!GetGUIThreadInfo(thread, ref info) || info.Focus == IntPtr.Zero || info.Caret != IntPtr.Zero ||
            (info.Focus != foreground && !IsChild(foreground, info.Focus))) return null;
        return new(root, process, true, default);
    }

    internal static FlyingMouseApplicationPasteTarget? CaptureApplicationPaste()
    {
        IntPtr root = GetForegroundWindow();
        uint thread = GetWindowThreadProcessId(root, out int process);
        if (thread == 0 || Class(root) is "Progman" or "WorkerW" or "CabinetWClass" or "ExploreWClass") return null;
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (!GetGUIThreadInfo(thread, ref info) || info.Focus == IntPtr.Zero || GetAncestor(info.Focus, 2) != root) return null;
        // The keyboard destination is the focused control. Prefer its caret over the pointer.
        FlyingMouseDropTargetAnchor? anchor = null;
        if (info.Caret != IntPtr.Zero && (info.Caret == info.Focus || IsChild(info.Focus, info.Caret)) && info.Bottom > info.Top)
        {
            var caret = new NativePoint { X = info.Left, Y = info.Top + (info.Bottom - info.Top) / 2 };
            if (ClientToScreen(info.Caret, ref caret))
                anchor = FlyingMouseDropTargetAnchor.CaptureForPaste(caret.X, caret.Y, root, info.Focus, process);
        }
        if (anchor is null && GetCursorPos(out var cursor))
            anchor = FlyingMouseDropTargetAnchor.CaptureForPaste(cursor.X, cursor.Y, root, info.Focus, process);
        return new(anchor);
    }

    internal static string? ResolvePaste(FlyingMousePasteTarget target)
    {
        try { return DirectoryPath(target.Root, target.Process, target.Desktop, target.Tab); }
        catch (Exception e) when (Unavailable(e)) { return null; }
    }

    internal static string? Resolve(FlyingMouseDropPoint? point)
    {
        if (point is null || !point.ShellView) return null;
        try { return ResolveCore(point); }
        catch (Exception e) when (Unavailable(e)) { return null; }
    }

    private static bool Unavailable(Exception e) => e is ElementNotAvailableException or ElementNotEnabledException or
        ExternalException or InvalidOperationException or IOException or UnauthorizedAccessException or
        Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    private static bool IsFolderView(IntPtr window, IntPtr root)
    {
        for (; window != IntPtr.Zero && window != root; window = GetParent(window))
        {
            if (Class(window) is "Edit" or "RichEditD2DPT" or "SysTreeView32" or "NamespaceTreeControl") return false;
            if (Class(window) is "SHELLDLL_DefView" or "SysListView32") return true;
        }
        return false;
    }

    private static string? DirectoryPath(IntPtr root, int expectedProcess, bool desktop, IntPtr tab)
    {
        if (!desktop)
        {
            GetWindowThreadProcessId(root, out int process);
            if (process == 0 || process != expectedProcess || Class(root) is not ("CabinetWClass" or "ExploreWClass")) return null;
        }
        string? path = desktop ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) : ExplorerDirectory(root, tab);
        return IsWritablePath(path) ? path : null;
    }

    private static bool IsWritablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !Directory.Exists(path)) return false;
        ClipboardBundle.AssertLocalPath(path);
        return true;
    }

    private static string? ResolveCore(FlyingMouseDropPoint point)
    {
        string? path = DirectoryPath(point.Root, point.Process, point.Desktop, point.Tab);
        if (path is null) return null;
        // The desktop background may be a plain Shell window without a UI Automation list.
        if (point.Desktop && !IsFolderView(point.Window, point.Root)) return path;
        var element = AutomationElement.FromPoint(new Point(point.X, point.Y));
        if (element.Current.ProcessId != point.Process) return null;
        for (int depth = 0; element is not null && depth < 7; depth++, element = TreeWalker.ControlViewWalker.GetParent(element))
        {
            var kind = element.Current.ControlType;
            if (kind == ControlType.TreeItem) return null;
            if (kind == ControlType.ListItem || kind == ControlType.DataItem)
            {
                string name = element.Current.Name;
                if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..") return null;
                string? hovered = ShellFolderPath(point.Root, point.Desktop, point.Tab, name);
                return IsWritablePath(hovered) ? hovered : null;
            }
            if (kind == ControlType.List) return path;
        }
        return path;
    }

    private static IntPtr ActiveTab(IntPtr window, IntPtr root)
    {
        for (; window != IntPtr.Zero && window != root; window = GetParent(window))
            if (Class(window) == "ShellTabWindowClass") return window;
        for (IntPtr tab = IntPtr.Zero; (tab = FindWindowEx(root, tab, "ShellTabWindowClass", null)) != IntPtr.Zero;)
            if (IsWindowVisible(tab)) return tab;
        return IntPtr.Zero;
    }

    private static bool MatchesExplorerTab(object window, IntPtr root, IntPtr tab)
    {
        if ((long)((dynamic)window).HWND != root.ToInt64()) return false;
        if (tab == IntPtr.Zero) return true;
        if (window is not IShellServiceProvider provider) return false;
        Guid service = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
        Guid iid = typeof(IShellBrowserWindow).GUID;
        if (provider.QueryService(ref service, ref iid, out var browser) < 0 || browser is null) return false;
        try { return browser.GetWindow(out var tabWindow) >= 0 && tabWindow == tab; }
        finally { Release(browser); }
    }
    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellServiceProvider
    {
        [PreserveSig] int QueryService(ref Guid service, ref Guid iid, out IShellBrowserWindow? browser);
    }
    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowserWindow
    {
        // IShellBrowser inherits IOleWindow; only the first slot is used.
        [PreserveSig] int GetWindow(out IntPtr window);
    }
    private static string? ShellFolderPath(IntPtr root, bool desktop, IntPtr tab, string display)
    {
        object? shell = null, windows = null, folder = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!);
            if (desktop) folder = ((dynamic)shell!).NameSpace(0);
            else
            {
                windows = ((dynamic)shell!).Windows();
                for (int index = 0; index < (int)((dynamic)windows).Count; index++)
                {
                    object? window = null, document = null;
                    try
                    {
                        window = ((dynamic)windows).Item(index);
                        if (window is null || !MatchesExplorerTab(window, root, tab)) continue;
                        document = ((dynamic)window).Document; folder = ((dynamic)document).Folder; break;
                    }
                    finally { Release(document); Release(window); }
                }
            }
            if (folder is null) return null;
            object? items = null;
            try
            {
                items = ((dynamic)folder).Items(); string? result = null;
                for (int index = 0; index < (int)((dynamic)items).Count; index++)
                {
                    object? item = null;
                    try
                    {
                        item = ((dynamic)items).Item(index);
                        if ((string)((dynamic)item).Name != display) continue;
                        if (!(bool)((dynamic)item).IsFolder || !(bool)((dynamic)item).IsFileSystem || result is not null) return null;
                        result = (string)((dynamic)item).Path;
                    }
                    finally { Release(item); }
                }
                return result;
            }
            finally { Release(items); }
        }
        finally { Release(folder); Release(windows); Release(shell); }
    }
    private static string? ExplorerDirectory(IntPtr root, IntPtr tab)
    {
        object? shell = null, windows = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!);
            windows = ((dynamic)shell!).Windows();
            for (int index = 0; index < (int)((dynamic)windows).Count; index++)
            {
                object? window = null, document = null, folder = null, self = null;
                try
                {
                    window = ((dynamic)windows).Item(index);
                    if (window is null || !MatchesExplorerTab(window, root, tab)) continue;
                    document = ((dynamic)window).Document; folder = ((dynamic)document!).Folder; self = ((dynamic)folder!).Self;
                    return (bool)((dynamic)self!).IsFileSystem ? (string)((dynamic)self).Path : null;
                }
                finally { Release(self); Release(folder); Release(document); Release(window); }
            }
            return null;
        }
        finally { Release(windows); Release(shell); }
    }
    private static void Release(object? value) { if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }
    private static string Class(IntPtr window) { var name = new StringBuilder(256); GetClassName(window, name, name.Capacity); return name.ToString(); }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo
    {
        public int Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string name, string? title);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
}
