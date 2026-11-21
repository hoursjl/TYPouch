namespace TYPouch.FlyingMouse;

// Physical releases may be suppressed by a hook; only successful injection clears ownership.
public sealed class InputOwnership
{
    private readonly HashSet<int> _keys = [], _buttons = [], _physicalKeys = [], _physicalButtons = [];
    public bool PhysicalHeld => _physicalKeys.Count != 0 || _physicalButtons.Count != 0;
    public bool HasInjectedState => _keys.Count != 0 || _buttons.Count != 0;
    public bool KeyHeld(int code) => _keys.Contains(code) || _physicalKeys.Contains(code);
    public bool NeutralExceptLeft => _keys.Count == 0 && _physicalKeys.Count == 0 &&
        _buttons.All(button => button == 1) && _physicalButtons.All(button => button == 1);
    public void Observe(InputKind kind, int code, bool up)
    {
        var physical = kind == InputKind.Key ? _physicalKeys : _physicalButtons;
        if (up) physical.Remove(code); else physical.Add(code);
    }
    public int ReconcilePhysical(Func<InputKind, int, bool> isDown, Func<bool> desktopAvailable)
    {
        // Secure desktops can report every key as up; validate before and after sampling.
        if (!desktopAvailable()) return -1;
        var keys = _physicalKeys.Where(code => !isDown(InputKind.Key, code)).ToArray();
        var buttons = _physicalButtons.Where(code => !isDown(InputKind.Button, code)).ToArray();
        if (!desktopAvailable()) return -1;
        foreach (var key in keys) _physicalKeys.Remove(key);
        foreach (var button in buttons) _physicalButtons.Remove(button);
        return keys.Length + buttons.Length;
    }
    public bool CanInject(InputKind kind, int code, bool up) =>
        !(kind == InputKind.Key ? _physicalKeys : _physicalButtons).Contains(code) &&
        (!up || (kind == InputKind.Key ? _keys : _buttons).Contains(code));
    public void Injected(InputKind kind, int code, bool up)
    {
        var owned = kind == InputKind.Key ? _keys : _buttons;
        if (up) owned.Remove(code); else owned.Add(code);
    }
    public int[] Releases(InputKind kind) => (kind == InputKind.Key ? _keys : _buttons)
        .Where(code => !(kind == InputKind.Key ? _physicalKeys : _physicalButtons).Contains(code)).ToArray();
}
