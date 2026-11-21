using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace TYPouch.App.FlyingMouse;

internal sealed record ClipboardFileProgress(Guid Operation, long Copied, long Total, string Stage, bool Indeterminate = false);

internal sealed class FlyingMouseClipboardProgressWindow : IDisposable
{
    private readonly TextBlock _status = new() { Foreground = Brushes.White, FontSize = 12 };
    private readonly ProgressBar _bar = new() { Height = 5, Maximum = 100, Margin = new(0, 7, 0, 0), Foreground = Brushes.MediumSeaGreen };
    private Window? _window;

    internal void ShowProgress(ClipboardFileProgress? progress)
    {
        if (progress is null) { _window?.Hide(); return; }
        var window = _window ??= CreateWindow();
        var percent = Math.Clamp(100d * progress.Copied / Math.Max(1, progress.Total), 0, 100);
        _status.Text = progress.Indeterminate ? progress.Stage : $"{progress.Stage} · {(int)percent}%";
        _bar.IsIndeterminate = progress.Indeterminate;
        _bar.Value = percent;
        if (window.IsVisible) return;
        var area = SystemParameters.WorkArea;
        window.Left = Math.Max(area.Left, area.Right - window.Width - 16);
        window.Top = Math.Max(area.Top, area.Bottom - window.Height - 16);
        window.Show();
    }

    private Window CreateWindow()
    {
        var body = new StackPanel();
        body.Children.Add(_status);
        body.Children.Add(_bar);
        var window = new Window
        {
            Title = "飞鼠剪贴板文件进度", Width = 228, Height = 52, WindowStyle = WindowStyle.None,
            AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true, ResizeMode = ResizeMode.NoResize,
            ShowActivated = false, ShowInTaskbar = false, IsHitTestVisible = false, Focusable = false,
            Content = new Border { Background = new SolidColorBrush(Color.FromArgb(240, 31, 41, 45)), CornerRadius = new(8), Padding = new(12, 8, 12, 8), Child = body }
        };
        window.SourceInitialized += (_, _) =>
        {
            const int ExtendedStyle = -20;
            const int NoActivate = 0x08000000, ToolWindow = 0x80, Transparent = 0x20;
            var handle = new WindowInteropHelper(window).Handle;
            SetWindowLong(handle, ExtendedStyle, GetWindowLong(handle, ExtendedStyle) | NoActivate | ToolWindow | Transparent);
        };
        return window;
    }

    public void Dispose() { _window?.Close(); _window = null; }

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr window, int index, int value);
}
