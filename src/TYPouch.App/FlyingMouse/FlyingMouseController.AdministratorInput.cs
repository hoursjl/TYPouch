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
    internal bool AdministratorInputReady => _administratorRelay?.Ready == true;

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
            EndAdministratorRelay();
            return false;
        }
        return DeliverAdministratorProof(proof, apply);
    }

    private bool DeliverAdministratorProof(AdministratorInputProof proof, bool apply)
    {
        if (_administratorRelay?.Deliver(proof, apply) == true) return true;
        EndAdministratorRelay();
        return false;
    }

    internal void StopAdministratorInput()
    {
        lock (InputGate) EndAdministratorRelay();
    }

    private void EndAdministratorRelay()
    {
        _administratorRelay?.Dispose();
        _administratorRelay = null;
    }
}
