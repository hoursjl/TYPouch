using System.Runtime.InteropServices;
using TYPouch.App.FlyingMouse;

namespace TYPouch.FlyingMouse.InputHost;

internal sealed class PhysicalInputObserver : IDisposable
{
    private readonly HookCallback _keyboardCallback;
    private readonly HookCallback _mouseCallback;
    private IntPtr _keyboard, _mouse;
    internal FlyingMouseNative Native { get; } = new();
    internal bool Ready => _keyboard != IntPtr.Zero && _mouse != IntPtr.Zero;

    internal PhysicalInputObserver()
    {
        _keyboardCallback = Keyboard;
        _mouseCallback = Mouse;
        IntPtr module = GetModuleHandle(null);
        _keyboard = SetWindowsHookEx(13, _keyboardCallback, module, 0);
        _mouse = SetWindowsHookEx(14, _mouseCallback, module, 0);
    }

    private IntPtr Keyboard(int code, UIntPtr message, IntPtr data)
    {
        if (code >= 0 && (Marshal.ReadInt32(data, 8) & 0x10) == 0)
        {
            uint kind = message.ToUInt32();
            if (kind is 0x100 or 0x101 or 0x104 or 0x105)
                Native.ObservePhysicalKey(Marshal.ReadInt32(data), kind is 0x101 or 0x105);
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    private IntPtr Mouse(int code, UIntPtr message, IntPtr data)
    {
        if (code >= 0 && (Marshal.ReadInt32(data, 12) & 1) == 0)
        {
            uint kind = message.ToUInt32();
            int button = kind switch
            {
                0x201 or 0x202 => 1,
                0x204 or 0x205 => 2,
                0x207 or 0x208 => 3,
                0x20B or 0x20C => (Marshal.ReadInt32(data, 8) >> 16) == 1 ? 4 : 5,
                _ => 0
            };
            if (button != 0) Native.ObservePhysicalButton(button, kind is 0x202 or 0x205 or 0x208 or 0x20C);
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    public void Dispose()
    {
        if (_keyboard != IntPtr.Zero) UnhookWindowsHookEx(_keyboard);
        if (_mouse != IntPtr.Zero) UnhookWindowsHookEx(_mouse);
        _keyboard = _mouse = IntPtr.Zero;
    }

    private delegate IntPtr HookCallback(int code, UIntPtr message, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int id, HookCallback callback, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, UIntPtr message, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? module);
}
