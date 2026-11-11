using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace TYSearch.App.Hotkey;

// Owned by the WPF dispatcher thread, independently of the search window.
internal sealed class SearchToggleHotkey(uint modifiers, int virtualKey) : IDisposable
{
    private const int HotkeyId = 1;
    private const int WmHotkey = 0x0312;
    private const uint NoRepeat = 0x4000;
    private HwndSource? _source;

    public event Action? Pressed;

    public bool TryStart()
    {
        if (_source is not null) return true;
        try
        {
            var source = new HwndSource(new HwndSourceParameters("TYSearch.SearchToggle")
            {
                ParentWindow = new IntPtr(-3), // HWND_MESSAGE
                WindowStyle = 0
            });
            source.AddHook(WindowProc);
            if (RegisterHotKey(source.Handle, HotkeyId, modifiers | NoRepeat, (uint)virtualKey))
            {
                _source = source;
                return true;
            }
            source.Dispose();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
        return false;
    }

    private IntPtr WindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_source is not null && message == WmHotkey && wParam == (IntPtr)HotkeyId)
        {
            handled = true;
            Pressed?.Invoke();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_source is not { } source) return;
        _source = null;
        UnregisterHotKey(source.Handle, HotkeyId);
        source.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
