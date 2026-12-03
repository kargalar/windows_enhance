using System.ComponentModel;
using WinForge.Core;

namespace WinForge.Modules.NetSpeed;

internal static class TaskbarIndicatorPlacement
{
    internal readonly record struct Taskbar(IntPtr Handle, RECT Bounds, RECT Screen, RECT? Tray, uint Dpi)
    {
        internal IntPtr TrayHandle { get; init; }
    }
    internal readonly record struct Placement(int Left, int Top, int Width, int Height);

    internal static Taskbar? Find()
    {
        try
        {
            var cursorMonitor = Native.GetCursorPos(out var cursor) ? DesktopDisplays.ForPoint(cursor).Handle : IntPtr.Zero;
            var primary = Native.FindWindow("Shell_TrayWnd", null);
            var selected = primary;
            if (primary == IntPtr.Zero || DesktopDisplays.ForWindow(primary).Handle != cursorMonitor)
            {
                var secondary = IntPtr.Zero;
                while ((secondary = Native.FindWindowEx(IntPtr.Zero, secondary, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
                {
                    if (selected == IntPtr.Zero) selected = secondary;
                    if (DesktopDisplays.ForWindow(secondary).Handle != cursorMonitor) continue;
                    selected = secondary;
                    break;
                }
            }
            if (selected == IntPtr.Zero || !Native.IsWindowVisible(selected) ||
                !Native.GetWindowRect(selected, out var bounds)) return null;

            var screen = DesktopDisplays.ForWindow(selected).Bounds;
            if (IsCoveredByFullscreen(selected, screen)) return null;
            var dpi = Native.GetDpiForWindow(selected);
            var tray = Native.FindWindowEx(selected, IntPtr.Zero, "TrayNotifyWnd", null);
            RECT? trayBounds = tray != IntPtr.Zero && Native.IsWindowVisible(tray) &&
                Native.GetWindowRect(tray, out var rect) ? rect : null;
            return new(selected, bounds, screen, trayBounds, dpi == 0 ? 96u : dpi) { TrayHandle = tray };
        }
        catch (Win32Exception)
        {
            // Explorer or the monitor can disappear between native calls.
            return null;
        }
    }

    private static bool IsCoveredByFullscreen(IntPtr taskbar, RECT screen)
    {
        var foreground = Native.GetForegroundWindow();
        if (foreground == IntPtr.Zero || foreground == taskbar) return false;
        const int windowStyle = -16;
        const long caption = 0x00C00000;
        var style = Native.GetWindowLongPtr(foreground, windowStyle).ToInt64();
        if ((style & caption) == caption) return false;
        if ((Native.DwmGetWindowAttribute(foreground, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out var bounds, 16) != 0 &&
                !Native.GetWindowRect(foreground, out bounds)) ||
            bounds.Left > screen.Left || bounds.Top > screen.Top || bounds.Right < screen.Right || bounds.Bottom < screen.Bottom)
            return false;

        var foregroundClass = Native.ClassNameOf(foreground);
        if (foregroundClass is "Progman" or "WorkerW") return false;
        if (foregroundClass != "Windows.UI.Core.CoreWindow") return true;

        // Start and Search can have a screen-sized host even when their visible panel is smaller.
        Native.GetWindowThreadProcessId(foreground, out var processId);
        return Native.ProcessNameOf(processId) is not ("StartMenuExperienceHost" or "SearchHost" or "SearchApp" or "SearchUI");
    }

    internal static Placement? Calculate(Taskbar taskbar, double width, double height, int gap, bool inside)
    {
        var (_, bar, screen, tray, dpi) = taskbar;
        var horizontal = bar.Right - bar.Left >= bar.Bottom - bar.Top;
        var visible = new RECT
        {
            Left = Math.Max(bar.Left, screen.Left), Top = Math.Max(bar.Top, screen.Top),
            Right = Math.Min(bar.Right, screen.Right), Bottom = Math.Min(bar.Bottom, screen.Bottom)
        };
        var barWidth = visible.Right - visible.Left;
        var barHeight = visible.Bottom - visible.Top;
        var thickness = horizontal ? barHeight : barWidth;
        var fullThickness = horizontal ? bar.Bottom - bar.Top : bar.Right - bar.Left;
        if (barWidth <= 0 || barHeight <= 0 || thickness < Math.Max(8, fullThickness / 2.0)) return null;

        int Pixels(double dips) => (int)Math.Round(dips * dpi / 96);
        var w = Pixels(width);
        var h = Pixels(height);
        var edge = Pixels(3);
        var spacing = Pixels(gap);
        if (w > screen.Right - screen.Left || h > screen.Bottom - screen.Top) return null;
        var badgeThickness = horizontal ? h : w;
        var fitsInside = inside && badgeThickness <= fullThickness;
        if (fitsInside && badgeThickness > thickness) return null;

        var area = tray.GetValueOrDefault();
        var trayIsValid = area.Right > area.Left && area.Bottom > area.Top && area.Left < visible.Right &&
            area.Right > visible.Left && area.Top < visible.Bottom && area.Bottom > visible.Top;
        if (horizontal)
        {
            var anchor = trayIsValid ? area.Left : visible.Right - Pixels(128);
            var left = anchor - w - spacing;
            if (left < visible.Left + edge) return null;
            var bottomBar = visible.Top + visible.Bottom > screen.Top + screen.Bottom;
            var top = fitsInside
                ? visible.Top + (barHeight - h) / 2
                : bottomBar ? visible.Top - h - edge : visible.Bottom + edge;
            return top >= screen.Top && top + h <= screen.Bottom ? new(left, top, w, h) : null;
        }

        var trayTop = trayIsValid ? area.Top : visible.Bottom - Pixels(128);
        var y = trayTop - h - spacing;
        if (y < visible.Top + edge) return null;
        var leftBar = visible.Left + visible.Right < screen.Left + screen.Right;
        var x = fitsInside
            ? visible.Left + (barWidth - w) / 2
            : leftBar ? visible.Right + edge : visible.Left - w - edge;
        return x >= screen.Left && x + w <= screen.Right ? new(x, y, w, h) : null;
    }
}
