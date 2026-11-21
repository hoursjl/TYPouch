namespace TYPouch.FlyingMouse;

public sealed record InputLatencySummary(long Count, long P50Microseconds, long P95Microseconds,
    long P99Microseconds, long MaxMicroseconds, int PeakBacklog);

// Fixed 100-us buckets bound diagnostic memory independently of mouse report rate.
public sealed class InputLatencyMetrics
{
    private readonly object _gate = new();
    private readonly long[] _buckets = new long[1001];
    private long _count, _max;
    private int _peak;
    public void Observe(long microseconds, int backlog)
    {
        microseconds = Math.Max(0, microseconds);
        lock (_gate)
        {
            _buckets[(int)Math.Min(_buckets.Length - 1, microseconds / 100)]++;
            _count++; _max = Math.Max(_max, microseconds); _peak = Math.Max(_peak, backlog);
        }
    }
    public InputLatencySummary Drain()
    {
        lock (_gate)
        {
            long Percentile(double fraction)
            {
                if (_count == 0) return 0;
                long rank = (long)Math.Ceiling(_count * fraction), seen = 0;
                for (int i = 0; i < _buckets.Length; i++)
                {
                    seen += _buckets[i];
                    if (seen >= rank) return i == _buckets.Length - 1 ? _max : Math.Min(_max, (i + 1) * 100L);
                }
                return _max;
            }
            var summary = new InputLatencySummary(_count, Percentile(.5), Percentile(.95), Percentile(.99), _max, _peak);
            Array.Clear(_buckets); _count = _max = 0; _peak = 0;
            return summary;
        }
    }
}
