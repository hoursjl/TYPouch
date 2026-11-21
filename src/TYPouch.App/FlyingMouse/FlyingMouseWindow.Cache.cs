using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace TYPouch.App.FlyingMouse;

public sealed partial class FlyingMouseWindow
{
    private UIElement BuildCacheSettings()
    {
        var panel = new StackPanel();
        var path = Hint("");
        var usage = Hint("正在统计缓存占用…");
        bool measuring = false;
        var caches = new[] { _controller.ClipboardCache, _controller.DragCache }.OfType<FlyingMouseClipboardCache>().ToArray();
        async Task RefreshUsageAsync()
        {
            if (measuring) return;
            measuring = true;
            try
            {
                long bytes = await Task.Run(() => caches.Sum(cache => cache.Usage()));
                usage.Text = $"缓存占用 {FormatBytes(bytes)}（含以前选用的目录）";
            }
            finally { measuring = false; }
        }
        void RefreshPath() => path.Text = string.IsNullOrEmpty(_controller.Preferences.CacheDirectory)
            ? "使用默认目录\n" + string.Join("\n", caches.Select(cache => cache.Root))
            : Path.Combine(_controller.Preferences.CacheDirectory, "TYPouch-FlyingMouse");
        panel.Children.Add(Heading("飞鼠缓存"));
        panel.Children.Add(path);
        panel.Children.Add(usage);
        panel.Children.Add(Row(ActionButton("选择目录", async () =>
        {
            var dialog = new OpenFolderDialog { Title = "选择飞鼠缓存目录" };
            string current = _controller.Preferences.CacheDirectory;
            if (Directory.Exists(current)) dialog.InitialDirectory = current;
            if (dialog.ShowDialog(this) != true) return;
            var root = await Task.Run(() => FlyingMouseClipboardCache.ValidateRoot(dialog.FolderName));
            var managed = Path.Combine(root, "TYPouch-FlyingMouse");
            if (Directory.Exists(managed)) await Task.Run(() => FlyingMouseClipboardCache.ValidateRoot(managed));
            _controller.SetCacheDirectory(root);
            RefreshPath(); await RefreshUsageAsync();
        }), ActionButton("恢复默认目录", async () =>
        {
            _controller.SetCacheDirectory("");
            RefreshPath(); await RefreshUsageAsync();
        }), ActionButton("清理缓存", async () =>
        {
            if (MessageBox.Show(this, "清理后，已同步但尚未粘贴的文件将无法粘贴，目标应用尚在读取的文件也可能受影响。继续清理？",
                "清理飞鼠缓存", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            int remaining = await Task.Run(() => caches.Sum(cache => cache.Clean()));
            await RefreshUsageAsync();
            MessageBox.Show(this, remaining == 0 ? "缓存清理完成。" : $"已清理可释放的缓存，仍有 {remaining} 项正在使用或无法删除。",
                "飞鼠缓存", MessageBoxButton.OK, MessageBoxImage.Information);
        })));
        panel.Children.Add(ActionButton("交付剪贴板文件", () => _controller.DeliverClipboardFiles?.Invoke()));
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += async (_, _) => await RefreshUsageAsync();
        panel.IsVisibleChanged += async (_, _) =>
        {
            if (panel.IsVisible) { RefreshPath(); timer.Start(); await RefreshUsageAsync(); }
            else timer.Stop();
        };
        panel.Unloaded += (_, _) => timer.Stop();
        RefreshPath();
        return panel;
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824d:0.##} GiB",
        >= 1048576 => $"{bytes / 1048576d:0.##} MiB",
        >= 1024 => $"{bytes / 1024d:0.##} KiB",
        _ => $"{bytes} B"
    };
}
