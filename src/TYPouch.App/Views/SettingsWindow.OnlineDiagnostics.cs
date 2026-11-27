using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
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

                bool pending = diagnostics.NeedsConsent;
                bool active = diagnostics.Peer is not null;
                string? id = DiagnosticDevice.SelectedValue as string;
                bool supported = id is not null && controller.GetDiagnosticPeer(id) is not null;
                DiagnosticStart.IsEnabled = !active && supported;
                DiagnosticDevice.IsEnabled = !active && current.Length > 0;
                DiagnosticAllow.Visibility = DiagnosticDeny.Visibility = Visible(pending);
                DiagnosticEnd.Visibility = Visible(active && !pending);
                DiagnosticCollect.Visibility = Visible(active && !diagnostics.IsIncoming && diagnostics.Remaining > 0);
                DiagnosticCollect.IsEnabled = diagnostics.CanCollect;
                DiagnosticSave.Visibility = Visible(diagnostics.Report is not null);

                string hint = supported ? "对端允许后采样 10 分钟，可收集两端状态和最近的应用、飞鼠日志。"
                    : id is not null && controller.DiagnosticProtocol(id) >= 0 ? "请将对端更新到支持全局联机诊断的版本。"
                    : "请先连接已配对的电脑。";
                string status = diagnostics.Status.Length == 0 ? hint : diagnostics.Status;
                int remaining = diagnostics.Remaining;
                DiagnosticStatus.Text = remaining > 0 ? $"{status} 剩余 {remaining / 60:D2}:{remaining % 60:D2}。" : status;
            }
            finally { refreshing = false; }
        }

        DiagnosticDevice.SelectionChanged += (_, _) => Refresh();
        DiagnosticStart.Click += async (_, _) =>
        {
            if (DiagnosticDevice.SelectedValue is string id) await diagnostics.StartAsync(id);
        };
        DiagnosticAllow.Click += (_, _) => diagnostics.Confirm(true);
        DiagnosticDeny.Click += (_, _) => diagnostics.Confirm(false);
        DiagnosticEnd.Click += (_, _) => diagnostics.Stop(true);
        DiagnosticCollect.Click += async (_, _) => await diagnostics.CollectAsync();
        DiagnosticSave.Click += async (_, _) =>
        {
            if (diagnostics.Report is not { } report) return;
            var dialog = new SaveFileDialog
            {
                Filter = "JSON 诊断包 (*.json)|*.json",
                FileName = $"TYPouch-联机诊断-{report.EndUtc.ToLocalTime():yyyyMMdd-HHmmss}.json"
            };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                await using var stream = File.Create(dialog.FileName);
                await JsonSerializer.SerializeAsync(stream, report, new JsonSerializerOptions { WriteIndented = true });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                DiagnosticStatus.Text = "保存诊断包失败，请选择其他目录。";
            }
        };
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
