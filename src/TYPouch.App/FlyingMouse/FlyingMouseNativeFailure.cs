namespace TYPouch.App.FlyingMouse;

internal sealed class FlyingMouseNativeFailure(int nativeCode) : InvalidOperationException("Windows refused input injection.")
{ internal int NativeCode { get; } = nativeCode; }
internal enum FlyingMouseLogProfile { Release, Test }
internal sealed record FlyingMouseDiagnosticContext
{
    public string Local { get; init; } = "";
    public string Peer { get; init; } = "";
    public string Target { get; init; } = "";
    public Guid Operation { get; init; }
    public Guid Session { get; init; }
    public long Generation { get; init; }
    public long Layout { get; init; }
    public long Value { get; init; }
    public long Count { get; init; }
    public long Elapsed { get; init; }
    public long QueueSamples { get; init; }
    public long QueueP50Microseconds { get; init; }
    public long QueueP95Microseconds { get; init; }
    public long QueueP99Microseconds { get; init; }
    public long QueueMaxMicroseconds { get; init; }
    public int QueuePeak { get; init; }
    public int Flags { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
}
