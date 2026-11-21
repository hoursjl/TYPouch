namespace TYPouch.FlyingMouse;

public sealed record DesktopPointer(int X, int Y, int Left, int Top, int Right, int Bottom);

// Count outward motion at the whole desktop boundary, never at an internal monitor seam.
public sealed class EdgeSwitchTracker
{
    private long _generation = -1, _last, _cooldown;
    private int _push, _side, _threshold;
    public GestureDirection Observe(DesktopPointer? pointer, int dx, int dy, long generation, long now, bool enabled, bool neutral, int threshold = 40)
    {
        threshold = Math.Clamp(threshold, 10, 300);
        if (_threshold != threshold) { _threshold = threshold; _push = _side = 0; }
        if (_generation != generation)
        {
            _generation = generation; _push = _side = 0;
            _cooldown = now + 700;
        }
        if (!enabled || !neutral || pointer is null || now < _cooldown || pointer.Right <= pointer.Left || pointer.Bottom <= pointer.Top)
        { _push = _side = 0; return GestureDirection.None; }
        int side = pointer.X <= pointer.Left && dx < 0 ? -1 : pointer.X >= pointer.Right - 1 && dx > 0 ? 1 : 0;
        if (side == 0 || Math.Abs((long)dy) > Math.Abs((long)dx))
        { _push = _side = 0; return GestureDirection.None; }
        if (side != _side || now - _last > 250) _push = 0;
        _side = side; _last = now;
        _push = (int)Math.Min(threshold, _push + Math.Abs((long)dx));
        if (_push < threshold) return GestureDirection.None;
        _push = _side = 0; _cooldown = now + 700;
        return side < 0 ? GestureDirection.Left : GestureDirection.Right;
    }
}
