using System.Windows;
using TYPouch.App.FlyingMouse;

namespace TYPouch.App.Views;

public partial class SettingsWindow
{
    internal void AttachOnlineDiagnostics(FlyingMouseController controller)
    {
        var diagnostics = controller.OnlineDiagnostics;
        DiagnosticChoice[] current = [];
        bool refreshing = false;
        void Refresh()
        {
            if (refreshing) return;
            refreshing = true;
            try
            {
                var selected = diagnostics.Peer ?? DiagnosticDevice.SelectedValue as string;
                var available = controller.Trusted.Select(device =>
                    new DiagnosticChoice(device.Fingerprint, controller.DeviceName(device.Fingerprint))).ToArray();
                if (!current.SequenceEqual(available))
                {
                    current = available;
                    DiagnosticDevice.ItemsSource = current;
                }
                if (selected != DiagnosticDevice.SelectedValue as string) DiagnosticDevice.SelectedValue = selected;
                if (DiagnosticDevice.SelectedIndex < 0 && current.Length > 0) DiagnosticDevice.SelectedIndex = 0;

                bool active = diagnostics.Peer is not null;
                bool host = controller.Preferences.Host;
                string? id = DiagnosticDevice.SelectedValue as string;
                bool supported = id is not null && controller.GetDiagnosticPeer(id) is not null;
                DiagnosticStartPanel.Visibility = Visible(host);
                DiagnosticStart.IsEnabled = host && !active && supported;
                DiagnosticDevice.IsEnabled = !active && current.Length > 0;
                DiagnosticEnd.Visibility = Visible(active);
                DiagnosticCollect.Visibility = Visible(active && diagnostics.Remaining > 0);
                DiagnosticCollect.IsEnabled = diagnostics.CanCollect;
                string hint = !host ? "等待主机开启。开启后会自动收集并保存两端日志。"
                    : supported ? "开启后从机自动加入，两端自动更新日志，直到结束调试模式。"
                    : id is not null && controller.DiagnosticProtocol(id) >= 0 ? "请将两端更新到支持联机调试模式的版本。"
                    : "请先连接已配对的电脑。";
                DiagnosticStatus.Text = diagnostics.Status.Length == 0 ? hint : diagnostics.Status;
            }
            finally { refreshing = false; }
        }

        DiagnosticDevice.SelectionChanged += (_, _) => Refresh();
        DiagnosticStart.Click += async (_, _) =>
        {
            if (DiagnosticDevice.SelectedValue is string id) await diagnostics.StartAsync(id);
        };
        DiagnosticEnd.Click += (_, _) => diagnostics.Stop(true);
        DiagnosticCollect.Click += async (_, _) => await diagnostics.CollectAsync();
        controller.Changed += Refresh;
        diagnostics.Changed += Refresh;
        Closed += (_, _) =>
        {
            controller.Changed -= Refresh;
            diagnostics.Changed -= Refresh;
        };
        Refresh();
    }

    private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    private sealed record DiagnosticChoice(string Id, string Name);
}
