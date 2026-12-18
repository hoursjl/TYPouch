using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

internal sealed class AdministratorInputSender(Guid challenge, Guid epoch)
{
    internal Guid Challenge { get; } = challenge;
    internal Guid Epoch { get; } = epoch;
    internal long Sequence;
}

public sealed partial class FlyingMouseController
{
    private FlyingMouseAdministratorRelay? _administratorRelay;
    private string? _administratorEnrollmentRequestedFor;
    private bool _administratorEnrollmentInProgress;
    private bool _verifyAdministratorInputAfterInstall;
    internal bool AdministratorInputReady => _administratorRelay?.Ready == true;
    internal bool CanRepairAdministratorInput => !Preferences.Host && Enabled && LayoutReady && !Receiving &&
        Trusted.Any(peer => peer.Fingerprint == Layout?.Host);

    internal Task<string> RepairAdministratorInputAsync()
    {
        if (!CanRepairAdministratorInput || Layout?.Host is not { } host)
            return Task.FromResult("请确认从机已配对并同步布局，再把控制切回主机后重试。");
        if (_administratorEnrollmentInProgress) return Task.FromResult("正在配置管理员输入，请稍后重试。");
        return EnrollAdministratorInputForPairAsync(host, verifyExisting: true);
    }

    private async Task<string> EnrollAdministratorInputForPairAsync(string host, bool verifyExisting = false)
    {
        if (Preferences.Host || !Enabled || !LayoutReady || Layout?.Host != host ||
            _administratorEnrollmentInProgress) return "";
        verifyExisting |= _verifyAdministratorInputAfterInstall;
        _verifyAdministratorInputAfterInstall = false;
        if (!verifyExisting && _administratorEnrollmentRequestedFor == host) return "";
        if (!File.Exists(FlyingMouseAdministratorRelay.InstalledPath)) return "未找到管理员输入组件，请在从机重新运行 Light 安装包。";
        string receiver = LocalId;
        var peer = Trusted.SingleOrDefault(candidate => candidate.Fingerprint == host);
        if (peer is null || receiver.Length == 0) return "当前主机的配对已失效。";
        _administratorEnrollmentInProgress = true;
        try
        {
            if (FlyingMouseAdministratorRelay.AuthorizedHost(receiver) == host)
            {
                if (!verifyExisting) return "";
                if (ProbeAdministratorInput(receiver, host, out _)) return "管理员输入已就绪。";
            }
            _administratorEnrollmentRequestedFor = host;
            using var certificate = new X509Certificate2(Convert.FromBase64String(peer.Certificate));
            using var key = certificate.GetECDsaPublicKey();
            if (key is null || FlyingMouseIdentity.FingerprintOf(certificate) != host)
                throw new CryptographicException("The paired host key does not match its identity.");

            // The protected component asks for Windows consent and binds the exact paired host key.
            var start = new ProcessStartInfo(FlyingMouseAdministratorRelay.InstalledPath) { UseShellExecute = true, Verb = "runas" };
            start.ArgumentList.Add("--enroll");
            start.ArgumentList.Add(FlyingMouseAdministratorRelay.CurrentUserSid);
            start.ArgumentList.Add(host);
            start.ArgumentList.Add(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
            start.ArgumentList.Add(receiver);
            Log(FlyingMouseEvent.AdministratorEnrollmentRequested, host);
            using var process = await Task.Run(() => Process.Start(start));
            if (process is null) throw new InvalidOperationException("The administrator input component did not start.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
            {
                Log(FlyingMouseEvent.AdministratorEnrollmentFailed, host,
                    process.ExitCode == 3 ? FlyingMouseReason.Cancelled : FlyingMouseReason.PermissionChanged);
                return process.ExitCode == 3 ? "已取消管理员输入授权。" : $"管理员输入授权未完成（退出代码 {process.ExitCode}）。";
            }

            // Task Scheduler can acknowledge the start before the worker opens its pipe.
            Exception? failure;
            long deadline = Environment.TickCount64 + 2500;
            do
            {
                if (!Enabled || !LayoutReady || LocalId != receiver || Layout?.Host != host ||
                    !Trusted.Any(candidate => candidate.Fingerprint == host))
                    return "主机配对或布局已变更，请重新确认。";
                if (ProbeAdministratorInput(receiver, host, out failure))
                {
                    Log(FlyingMouseEvent.AdministratorEnrollmentCompleted, host);
                    return "管理员输入已就绪。下次切入本机时生效。";
                }
                await Task.Delay(125);
            } while (Environment.TickCount64 < deadline);

            Log(FlyingMouseEvent.AdministratorPipeConnectFailed, host, error: failure);
            Log(FlyingMouseEvent.AdministratorEnrollmentFailed, host, FlyingMouseReason.NotReady);
            return "已确认授权，但管理员输入组件未连通。请保留联机调试模式。";
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            Log(FlyingMouseEvent.AdministratorEnrollmentFailed, host, FlyingMouseReason.Cancelled, error);
            return "已取消 Windows 管理员权限确认。";
        }
        catch (Exception error) when (error is Win32Exception or CryptographicException or FormatException or InvalidOperationException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log(FlyingMouseEvent.AdministratorEnrollmentFailed, host, FlyingMouseReason.PermissionChanged, error);
            return "管理员输入配置失败。请保留联机调试模式。";
        }
        finally
        {
            _administratorEnrollmentInProgress = false;
        }
    }

    private bool ProbeAdministratorInput(string receiver, string host, out Exception? failure)
    {
        lock (InputGate)
        {
            failure = null;
            // Do not compete with a live grant for the worker's single client connection.
            if (Receiving) return AdministratorInputReady;
            using var probe = FlyingMouseAdministratorRelay.Connect(receiver, host, out failure);
            return probe is not null;
        }
    }

    private AdministratorInputProof? CreateAdministratorPulse(FlyingMousePeer peer, bool initial)
    {
        lock (InputGate)
        {
            if (initial ? !Switching : _sendRoute?.Peer != peer) return null;
            return SignAdministratorEvent(peer, _epoch, null);
        }
    }

    private AdministratorInputProof? SignAdministratorEvent(FlyingMousePeer peer, Guid epoch, AdministratorInputEvent? input)
    {
        if (peer.AdministratorSender is not { } sender || sender.Epoch != epoch) return null;
        using var signer = _identity?.Certificate.GetECDsaPrivateKey();
        return signer is null ? null : AdministratorInputProof.Create(signer, sender.Challenge, epoch,
            ++sender.Sequence, peer.Channel.PeerFingerprint, input);
    }

    internal bool RelayInputToAdministratorHost(ControlInput input, bool apply)
    {
        if (_administratorRelay is null) return false;
        if (input.AdministratorProof is not { } proof || proof.Epoch != _epoch || proof.Recipient != LocalId ||
            proof.Input != AdministratorInputEvent.FromControlInput(input))
        {
            Log(FlyingMouseEvent.AdministratorProofRejected, reason: FlyingMouseReason.PermissionChanged);
            EndAdministratorRelay();
            return false;
        }
        return DeliverAdministratorProof(proof, apply);
    }

    private bool DeliverAdministratorProof(AdministratorInputProof proof, bool apply)
    {
        if (_administratorRelay is not { } relay) return false;
        bool ready = relay.Ready;
        try
        {
            relay.Deliver(proof, apply);
            // Record the initial acknowledgement once, without logging proofs or input data.
            if (!ready) Log(FlyingMouseEvent.AdministratorPipeReady);
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or OperationCanceledException)
        {
            Log(FlyingMouseEvent.AdministratorPipeDeliveryFailed, error: error);
            EndAdministratorRelay();
            return false;
        }
    }

    private void EndAdministratorRelay()
    {
        _administratorRelay?.Dispose();
        _administratorRelay = null;
    }
}
