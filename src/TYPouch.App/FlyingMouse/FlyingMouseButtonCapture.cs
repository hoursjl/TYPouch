namespace TYPouch.App.FlyingMouse;

internal sealed class FlyingMouseButtonCapture
{
    private const long MatchMilliseconds = 50;
    private const int MaxPending = 64;
    private readonly object _gate = new();
    private readonly List<Transition> _raw = [], _hook = [];
    private long _generation = -1;
    private bool _overflow;
    private readonly record struct Transition(int Button, bool Up, long Tick);

    internal void Observe(long generation, int button, bool up, long now, bool raw)
    {
        lock (_gate)
        {
            if (generation != _generation)
            {
                _generation = generation;
                _raw.Clear();
                _hook.Clear();
                _overflow = false;
            }

            // RAWINPUT reports physical sides. The hook can report swapped primary buttons.
            int identity = button == 2 ? 1 : button;
            _hook.RemoveAll(item => now - item.Tick > MatchMilliseconds);
            var counterpart = raw ? _hook : _raw;
            int index = counterpart.FindIndex(item => item.Button == identity && item.Up == up &&
                now - item.Tick <= MatchMilliseconds);
            if (index >= 0)
            {
                counterpart.RemoveAt(index);
                return;
            }

            var pending = raw ? _raw : _hook;
            if (pending.Count < MaxPending)
                pending.Add(new(identity, up, now));
            else if (raw)
                _overflow = true;
        }
    }

    internal bool HasMissedButton(long generation, long now)
    {
        lock (_gate)
            return generation == _generation && (_overflow || _raw.Count > 0 && now - _raw[0].Tick > MatchMilliseconds);
    }
}
