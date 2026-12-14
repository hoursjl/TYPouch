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
    internal bool AdministratorInputReady => _administratorRelay?.Ready == true;

    private async Task EnrollAdministratorInputForPairAsync(string host)
    {
        if (Preferences.Host || !Enabled || !LayoutReady || Layout?.Host != host ||
            _administratorEnrollmentInProgress || _administratorEnrollmentRequestedFor == host ||
            !File.Exists(FlyingMouseAdministratorRelay.InstalledPath) ||
            FlyingMouseAdministratorRelay.AuthorizedHost(LocalId) == host) return;

        var peer = Trusted.SingleOrDefault(candidate => candidate.Fingerprint == host);
        if (peer is null || string.IsNullOrEmpty(LocalId)) return;
        _administratorEnrollmentRequestedFor = host;
        _administratorEnrollmentInProgress = true;
        try
        {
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
            start.ArgumentList.Add(LocalId);
            using var process = await Task.Run(() => Process.Start(start));
            if (process is null) throw new InvalidOperationException("The administrator input component did not start.");
            await process.WaitForExitAsync();
            if (process.ExitCode == 0 && FlyingMouseAdministratorRelay.AuthorizedHost(LocalId) == host)
                Log(FlyingMouseEvent.AdministratorEnrollmentCompleted, host);
            else
                Log(FlyingMouseEvent.AdministratorEnrollmentFailed, host,
                    process.ExitCode == 3 ? FlyingMouseReason.Cancelled : FlyingMouseReason.PermissionChanged);
        }
        catch (Exception error) when (error is Win32Exception or CryptographicException or FormatException or InvalidOperationException)
        {
            Log(FlyingMouseEvent.AdministratorEnrollmentFailed, host, FlyingMouseReason.PermissionChanged, error);
        }
        finally
        {
            _administratorEnrollmentInProgress = false;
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
