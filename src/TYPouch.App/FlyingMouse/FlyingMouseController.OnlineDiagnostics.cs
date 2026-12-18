namespace TYPouch.App.FlyingMouse;

public sealed partial class FlyingMouseController
{
    internal int DiagnosticProtocol(string id) => _peers.TryGetValue(id, out var peer) ? peer.Channel.PeerDiagnosticProtocol : -1;
    internal FlyingMouseDiagnosticPeer? GetDiagnosticPeer(string id) =>
        _adapter is { } adapter && _peers.TryGetValue(id, out var peer) &&
        peer.Channel.PeerDiagnosticProtocol == FlyingMouseOnlineDiagnostics.Protocol && !peer.Channel.Closed.IsCancellationRequested &&
        Trusted.Any(trust => trust.Fingerprint == id && trust.Certificate == peer.Channel.PeerCertificate)
            ? new(id, peer.Channel.PeerAddress, adapter.Address, peer.Channel.Closed, peer.Channel.PeerRole == "Host") : null;

    // Read published state without taking the input gate.
    internal FlyingMouseDiagnosticRoute ReadDiagnosticRoute()
    {
        var presence = Volatile.Read(ref _controlPresence);
        bool host = Preferences.Host;
        var flags = host ? FlyingMouseDiagnosticFlags.Host : 0;
        if (presence.Sharing) flags |= FlyingMouseDiagnosticFlags.Sharing;
        if (!host && Volatile.Read(ref _receiveRoute) is not null) flags |= FlyingMouseDiagnosticFlags.Receiving;
        if (host && presence.Target.Length > 0 && presence.Target != LocalId) flags |= FlyingMouseDiagnosticFlags.Remote;
        if (presence.Switching) flags |= FlyingMouseDiagnosticFlags.Switching;
        if (IndicatorVisible) flags |= FlyingMouseDiagnosticFlags.Indicator;
        if (RemoteInputPermissionRestricted) flags |= FlyingMouseDiagnosticFlags.PermissionRestricted;
        long sequence = host ? Volatile.Read(ref _inputSequence) : Volatile.Read(ref _appliedPointerSequence);
        return new(presence.Epoch, RouteGeneration, sequence, flags);
    }
}
