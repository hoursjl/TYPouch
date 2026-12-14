namespace TYPouch.App.FlyingMouse;

internal sealed class FlyingMousePointerWatchdog
{
    private const long IdleGapMilliseconds = 250;
    private const long ConfirmationTimeoutMilliseconds = 1500;

    private long _latestMovement;
    private long _sampledMovement;
    private long _unconfirmedSince;
    private long _appliedSequence;
    private bool _permissionRestricted;

    internal void RecordPermissionRestricted(bool restricted)
    {
        if (_permissionRestricted == restricted) return;
        _permissionRestricted = restricted;
        _unconfirmedSince = 0;
        _sampledMovement = 0;
    }

    // The hook records motion without waiting for the input gate.
    internal void RecordMovement(long now) => Volatile.Write(ref _latestMovement, now);

    // The receiver heartbeat and the safety worker share the input gate.
    internal void RecordApplied(long sequence)
    {
        if (sequence <= _appliedSequence) return;
        _appliedSequence = sequence;
        _unconfirmedSince = 0;
    }

    internal bool IsOverdue(long now)
    {
        long latest = Volatile.Read(ref _latestMovement);
        // Permission changes restart the grace period. Sustained blocked motion must still recover locally.
        if (latest == 0 || now - latest >= IdleGapMilliseconds)
        {
            _unconfirmedSince = 0;
            return false;
        }
        if (latest != _sampledMovement)
        {
            if (_unconfirmedSince == 0 || latest - _sampledMovement >= IdleGapMilliseconds)
                _unconfirmedSince = latest;
            _sampledMovement = latest;
        }
        return _unconfirmedSince != 0 && now - _unconfirmedSince >= ConfirmationTimeoutMilliseconds;
    }
}
