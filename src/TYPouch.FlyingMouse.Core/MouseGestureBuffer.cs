namespace TYPouch.FlyingMouse;

public enum StrokeEventKind { Down, Move, Up }
public readonly record struct StrokeEvent(StrokeEventKind Kind, GesturePoint Point);
public sealed record StrokeDecision(IReadOnlyList<StrokeEvent> Forward, GestureDirection Direction = GestureDirection.None);

// The caller owns routing; this class never injects input or touches a desktop.
public sealed class MouseGestureBuffer(GestureRecognizer recognizer)
{
    private readonly List<StrokeEvent> _pending = [];
    private bool _passing;
    public bool IsBuffering => _pending.Count != 0;
    public long DelayMilliseconds { get; private set; }

    public StrokeDecision Push(StrokeEvent input)
    {
        if (input.Kind == StrokeEventKind.Down)
        {
            if (_pending.Count != 0) return Flush(input);
            _passing = false; _pending.Add(input); return new([]);
        }
        if (_passing || _pending.Count == 0)
        {
            if (input.Kind == StrokeEventKind.Up) _passing = false;
            return new(new[] { input });
        }
        _pending.Add(input);
        DelayMilliseconds = Math.Max(0, input.Point.Milliseconds - _pending[0].Point.Milliseconds);
        if (input.Kind == StrokeEventKind.Up)
        {
            var result = recognizer.Recognize(_pending.Select(e => e.Point).ToArray());
            if (result.Direction == GestureDirection.None) return Flush();
            _pending.Clear(); return new([], result.Direction);
        }
        // The hard bounds prevent an indefinitely captured drag or unbounded memory use.
        if (DelayMilliseconds >= 2000 || _pending.Count >= 512) return Flush();
        if (DelayMilliseconds >= 150 && GestureGeometry.Turn(_pending.Select(e => e.Point).ToArray()).Absolute < .65)
            return Flush();
        return new([]);
    }

    public StrokeDecision Cancel() => Flush();

    // Reuse the current arbitration deadline instead of polling the input queue.
    public int WaitMilliseconds(long now)
    {
        if (_pending.Count == 0) return 2000;
        bool straight = GestureGeometry.Turn(_pending.Select(e => e.Point).ToArray()).Absolute < .65;
        long deadline = _pending[0].Point.Milliseconds + (straight ? 150 : 2000);
        return (int)Math.Clamp(deadline - now, 1, 2000);
    }

    public StrokeDecision Tick(long nowMilliseconds)
    {
        if (_pending.Count == 0) return new([]);
        DelayMilliseconds = Math.Max(0, nowMilliseconds - _pending[0].Point.Milliseconds);
        if (DelayMilliseconds >= 2000 || (DelayMilliseconds >= 150 && GestureGeometry.Turn(_pending.Select(e => e.Point).ToArray()).Absolute < .65)) return Flush();
        return new([]);
    }

    private StrokeDecision Flush(StrokeEvent? extra = null)
    {
        if (extra is { } input) _pending.Add(input);
        var result = _pending.ToArray(); _pending.Clear();
        _passing = result.Length != 0 && result[^1].Kind != StrokeEventKind.Up;
        return new(result);
    }
}
