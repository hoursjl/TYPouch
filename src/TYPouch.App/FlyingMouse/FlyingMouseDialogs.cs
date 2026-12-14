using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media;

namespace TYPouch.App.FlyingMouse;

internal static class FlyingMouseDialogs
{
    internal static void RetryDrop(string message, string[] paths, FlyingMouseClipboardCache.Lease lease)
    {
        ShowFileDelivery(message, paths, null, (accepted, saved) => _ = Task.Run(() =>
        {
            if (accepted) lease.CompleteDelivery();
            lease.Dispose();
        }));
        _ = Task.Run(lease.DropArchive);
    }

    internal static Window ShowFileDelivery(string message, string[] paths, Func<string, Task>? save, Action<bool, bool> finished)
    {
        var window = new Window { Title = save is null ? "飞鼠 · 文件交付未完成" : "飞鼠 · 交付剪贴板文件",
            Width = 400, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen };
        var panel = new StackPanel { Margin = new(20) };
        window.Content = panel;
        var status = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
        panel.Children.Add(status);
        panel.Children.Add(new TextBlock { Text = "打开目标窗口后，从下方按住左键把文件拖进去。关闭此窗口也会清理缓存。",
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 14) });
        var retry = new Button { Content = save is null ? $"拖动此处重新交付（{paths.Length} 项）" : $"拖动此处交付（{paths.Length} 项）",
            Padding = new(12, 10, 12, 10) };
        var clean = new Button { Content = "放弃并清理缓存", Padding = new(12, 7, 12, 7), Margin = new(0, 8, 0, 0) };
        panel.Children.Add(retry);
        bool busy = false, accepted = false, saved = false;
        if (save is not null)
        {
            var saveButton = new Button { Content = "保存到文件夹", Padding = new(12, 7, 12, 7), Margin = new(0, 8, 0, 0) };
            panel.Children.Add(saveButton);
            saveButton.Click += async (_, _) =>
            {
                if (busy) return;
                var choose = new Microsoft.Win32.OpenFolderDialog { Title = "选择剪贴板文件的保存位置" };
                if (choose.ShowDialog(window) != true) return;
                busy = true; panel.IsEnabled = false; status.Text = "正在复制到目录";
                try { await save(choose.FolderName); saved = accepted = true; }
                catch (Exception error) when (FlyingMouseController.Expected(error))
                { status.Text = "保存失败：" + error.Message; }
                finally { busy = false; panel.IsEnabled = true; }
                if (accepted) window.Close();
            };
        }
        panel.Children.Add(clean);
        clean.Click += (_, _) => window.Close();
        window.Closing += (_, e) => e.Cancel = busy;
        retry.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (busy) return;
            busy = true;
            try
            {
                accepted = FlyingMouseNativeDrag.DragLocalFiles(paths);
                if (!accepted) status.Text = "目标未接收文件，可以再次拖放。";
            }
            catch (Exception error) when (FlyingMouseController.Expected(error) || error is System.Runtime.InteropServices.ExternalException)
            { status.Text = "无法交付文件，请重新拖放或清理缓存。"; }
            finally { busy = false; }
            if (accepted) window.Close();
        };
        window.Closed += (_, _) => finished(accepted, saved);
        window.Show();
        return window;
    }

    internal static Task<bool> ConfirmAsync(FlyingMousePairPrompt prompt, CancellationToken token)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = "飞鼠 · 双端授权", Width = 450, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterScreen, ShowInTaskbar = true };
        var panel = new StackPanel { Margin = new(25) }; window.Content = panel;
        panel.Children.Add(new TextBlock { Text = prompt.Reconnect ? "允许本次飞鼠连接？" : "核对两端验证码", FontSize = 21, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = prompt.Name + "\n设备身份 " + prompt.Fingerprint[..16], Margin = new(0, 16, 0, 10), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = prompt.Code[..4] + " " + prompt.Code[4..], FontSize = 32, Foreground = Brushes.Teal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 10, 0, 15) });
        panel.Children.Add(new TextBlock { Text = prompt.Host ? "在另一台电脑核对相同验证码；两端均明确允许后才建立配对。" : "允许这台主机在本机启用飞鼠时共享键鼠。配对后，管理员窗口支持会随配对启用。首次配置时按 Windows 提示确认。", TextWrapping = TextWrapping.Wrap, LineHeight = 22 });
        panel.Children.Add(new TextBlock { Text = "启用并配对后，也会按双方设置双向同步新复制的内容和文件。可在设置中分别关闭内容或文件共享；关闭飞鼠立即停止传输。", TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 0) });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 20, 0, 0) }; panel.Children.Add(actions);
        bool allowed = false;
        var deny = new Button { Content = "拒绝", Padding = new(15, 8, 15, 8), Margin = new(0, 0, 8, 0), IsCancel = true };
        var yes = new Button { Content = "验证码一致，允许", Padding = new(15, 8, 15, 8) };
        deny.Click += (_, _) => window.Close(); yes.Click += (_, _) => { if (!token.IsCancellationRequested) allowed = true; window.Close(); };
        actions.Children.Add(deny); actions.Children.Add(yes);
        var registration = token.Register(() => window.Dispatcher.BeginInvoke(() => window.Close()));
        window.Closed += (_, _) => { registration.Dispose(); done.TrySetResult(allowed && !token.IsCancellationRequested); };
        if (token.IsCancellationRequested) { registration.Dispose(); return Task.FromResult(false); }
        window.Show(); return done.Task;
    }
}
