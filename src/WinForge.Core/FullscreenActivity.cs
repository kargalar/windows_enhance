using System.ComponentModel;

namespace WinForge.Core;

/// <summary>Detects an application covering its monitor, including borderless fullscreen.</summary>
public static class FullscreenActivity
{
    public static bool IsForegroundFullscreen() => IsFullscreen(Native.GetForegroundWindow());

    public static bool IsFullscreen(IntPtr window)
    {
        if (window == IntPtr.Zero || !Native.IsWindowVisible(window) || Native.IsIconic(window) ||
            ((long)Native.GetWindowLongPtr(window, -16 /* GWL_STYLE */) & 0x00C00000 /* WS_CAPTION */) == 0x00C00000 ||
            !Native.GetWindowRect(window, out var bounds)) return false;

        try
        {
            if (!CoversMonitor(bounds, DesktopDisplays.ForWindow(window).Bounds)) return false;
        }
        catch (Win32Exception) { return false; } // The display may disappear during a mode change.

        var name = Native.ClassNameOf(window);
        return name is not ("" or "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") &&
            !Native.IsShellSwitcherClass(name);
    }

    internal static bool CoversMonitor(RECT window, RECT monitor)
    {
        const int tolerance = 2;
        return window.Left <= monitor.Left + tolerance && window.Top <= monitor.Top + tolerance &&
               window.Right >= monitor.Right - tolerance && window.Bottom >= monitor.Bottom - tolerance;
    }
}
