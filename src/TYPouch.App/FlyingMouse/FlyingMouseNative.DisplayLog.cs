namespace TYPouch.App.FlyingMouse;

internal sealed partial class FlyingMouseNative
{
    internal static void LogDisplays(FlyingMouseDiagnostics? log)
    {
        if (log?.Profile != FlyingMouseLogProfile.Test) return;
        int index = 0;
        MonitorProc callback = (IntPtr monitor, IntPtr dc, ref RectNative rect, IntPtr user) =>
        {
            log.Write(FlyingMouseEvent.DisplayTopology, new() { Count = ++index, X = rect.Left, Y = rect.Top,
                Width = rect.Right - rect.Left, Height = rect.Bottom - rect.Top }); return index < 32;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
    }
}
