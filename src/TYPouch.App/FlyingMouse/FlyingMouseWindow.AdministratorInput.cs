using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Controls;

namespace TYPouch.App.FlyingMouse;

public sealed partial class FlyingMouseWindow
{
    private UIElement BuildAdministratorInputSettings()
    {
        var section = new StackPanel();
        section.Children.Add(Heading("管理员窗口"));
        section.Children.Add(Hint("从机可授权当前已配对主机操作管理员窗口。授权后同一 Windows 用户重新登录可继续使用，也可随时撤销。"));
        var status = Hint("");
        var authorize = Button("授权当前主机");
        var revoke = Button("撤销授权");
        authorize.Click += async (_, _) => await RunAsync(() => ChangeAuthorizationAsync(false));
        revoke.Click += async (_, _) => await RunAsync(() => ChangeAuthorizationAsync(true));
        section.Children.Add(status);
        section.Children.Add(Row(authorize, revoke));
        void RefreshAuthorization()
        {
            bool installed = File.Exists(FlyingMouseAdministratorRelay.InstalledPath);
            string? granted = FlyingMouseAdministratorRelay.AuthorizedHost(_controller.LocalId);
            status.Text = !installed ? "输入组件未安装。请在从机重新运行 TYPouch 安装包，并确认 Windows 管理员授权。" :
                granted is null ? "未授权 · 普通窗口照常使用" :
                granted == _controller.Layout?.Host ? "已授权当前主机 · 下次切入时生效" : "已授权其他主机";
            authorize.IsEnabled = installed && !_controller.Preferences.Host && _controller.Layout is not null && granted != _controller.Layout.Host;
            revoke.IsEnabled = installed && granted is not null;
        }
        async Task ChangeAuthorizationAsync(bool remove)
        {
            var start = new ProcessStartInfo(FlyingMouseAdministratorRelay.InstalledPath) { UseShellExecute = true, Verb = "runas" };
            start.ArgumentList.Add(remove ? "--revoke" : "--enroll");
            start.ArgumentList.Add(FlyingMouseAdministratorRelay.CurrentUserSid);
            if (!remove)
            {
                var peer = _controller.Trusted.SingleOrDefault(t => t.Fingerprint == _controller.Layout?.Host);
                if (peer is null || _controller.Preferences.Host || string.IsNullOrEmpty(_controller.LocalId))
                {
                    status.Text = "请先作为从机完成主机配对。";
                    return;
                }
                using var certificate = new X509Certificate2(Convert.FromBase64String(peer.Certificate));
                using var key = certificate.GetECDsaPublicKey();
                if (key is null || FlyingMouseIdentity.FingerprintOf(certificate) != peer.Fingerprint)
                {
                    status.Text = "主机身份无法核对，请重新配对。";
                    return;
                }
                start.ArgumentList.Add(peer.Fingerprint);
                start.ArgumentList.Add(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
                start.ArgumentList.Add(_controller.LocalId);
            }
            try
            {
                using var process = Process.Start(start);
                if (process is null) { status.Text = "未能启动输入组件。"; return; }
                await process.WaitForExitAsync();
                if (process.ExitCode != 0) { status.Text = "授权设置未更改。"; return; }
                if (remove) _controller.StopAdministratorInput();
                RefreshAuthorization();
            }
            catch (Win32Exception error)
            {
                status.Text = error.NativeErrorCode == 1223 ? "已取消 Windows 授权。" :
                    $"无法启动输入组件（Windows 错误 {error.NativeErrorCode}）。";
            }
        }
        section.Loaded += (_, _) => { RefreshAuthorization(); _controller.Changed += RefreshAuthorization; };
        section.Unloaded += (_, _) => _controller.Changed -= RefreshAuthorization;
        return section;
    }
}
