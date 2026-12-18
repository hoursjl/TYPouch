using TYPouch.App.Services;

namespace TYPouch.App.FlyingMouse;

[Flags]
internal enum FlyingMouseDiagnosticFlags
{
    Host = 1, Sharing = 2, Receiving = 4, Remote = 8, Switching = 16,
    Indicator = 32, PermissionRestricted = 64
}

internal sealed record FlyingMouseDiagnosticRoute(Guid Epoch, long Generation, long InputSequence, FlyingMouseDiagnosticFlags Flags);
internal sealed record FlyingMouseDiagnosticSample(DateTimeOffset Utc, long Tick, FlyingMouseDiagnosticRoute Route);
internal sealed record FlyingMouseDiagnosticSnapshot(DateTimeOffset StartUtc, DateTimeOffset EndUtc, bool Host, string Version,
    FlyingMouseDiagnosticSample[] Samples, bool Truncated = false, OnlineDiagnosticLog[]? Logs = null)
{
    public int? AppIntegrityLevel { get; init; }
    public int? DesktopShellIntegrityLevel { get; init; }
    public Guid? BuildId { get; init; }
}

internal sealed class FlyingMouseDiagnosticCapture
{
    internal const int WindowSeconds = 60, RetainedSeconds = 600;
    private readonly FlyingMouseDiagnosticSample?[] _samples = new FlyingMouseDiagnosticSample[RetainedSeconds];
    private readonly object _gate = new();
    private long _next;

    internal void Sample(DateTimeOffset now, long tick, FlyingMouseDiagnosticRoute route)
    {
        lock (_gate) _samples[_next++ % RetainedSeconds] = new(now, tick, route);
    }

    internal FlyingMouseDiagnosticSnapshot Snapshot(DateTimeOffset start, DateTimeOffset end, bool host)
    {
        // Read process metadata once per report, outside the input sampling lock.
        var appIntegrity = FlyingMouseForegroundIntegrity.CurrentIntegrity;
        var shellIntegrity = FlyingMouseForegroundIntegrity.ReadDesktopShellIntegrity();
        lock (_gate)
        {
            var samples = new List<FlyingMouseDiagnosticSample>(WindowSeconds + 1);
            bool truncated = false;
            for (long slot = Math.Max(0, _next - RetainedSeconds); slot < _next; slot++)
            {
                var sample = _samples[slot % RetainedSeconds]!;
                if (sample.Utc < start || sample.Utc > end) continue;
                if (samples.Count == WindowSeconds + 1)
                {
                    samples.RemoveAt(0);
                    truncated = true;
                }
                samples.Add(sample);
            }
            return new(start, end, host, typeof(FlyingMouseDiagnosticCapture).Assembly.GetName().Version!.ToString(), samples.ToArray(), truncated)
            {
                AppIntegrityLevel = appIntegrity,
                DesktopShellIntegrityLevel = shellIntegrity,
                BuildId = typeof(FlyingMouseDiagnosticCapture).Module.ModuleVersionId
            };
        }
    }
}
