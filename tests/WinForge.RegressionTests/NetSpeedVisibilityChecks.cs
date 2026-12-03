using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using WinForge.Core;

namespace WinForge.RegressionTests;

internal static class NetSpeedVisibilityChecks
{
    internal static void RunEmbeddedLive(ModuleHost host, ITweakModule module, Action<bool, string> check)
    {
        var taskbar = Native.FindWindow("Shell_TrayWnd", null);
        Native.GetWindowThreadProcessId(taskbar, out var processId);
        check(processId != 0, "Windows exposes the primary taskbar for the embedded indicator");
        using var observer = ShellDiagnosticsBroker.Acquire(processId, Path.Combine(AppContext.BaseDirectory, "native"));
        var settings = host.SettingsOf(module);
        settings.Set("position", "Görev çubuğunun içinde");
        settings.Set("font-size", 18);
        settings.Set("layout", "Alt alta");
        host.SetEnabled(module, true);
        try
        {
            WaitUntil(() =>
            {
                if (!Native.GetWindowRect(taskbar, out var bounds)) return false;
                var nodes = observer.Session.ReadVisualTree();
                return nodes.Any(node => node.Name == "WinForgeNetworkSpeed" && node.Visibility == "Visible" &&
                    node.ScreenWidth > 0 && node.ScreenHeight > 0 &&
                    node.ScreenLeft >= bounds.Left - 1 && node.ScreenLeft + node.ScreenWidth <= bounds.Right + 1 &&
                    node.ScreenTop >= bounds.Top - 1 && node.ScreenTop + node.ScreenHeight <= bounds.Bottom + 1 &&
                    nodes.Any(parent => parent.Handle == node.Parent && parent.Name == "SystemTrayFrameGrid"));
            }, "The stacked internet indicator fits inside the live system tray");
            check(FindBadge() == IntPtr.Zero, "Inside placement uses an embedded taskbar element");

            settings.Set("show-download", false);
            settings.Set("show-upload", false);
            host.Apply(module);
            WaitUntil(() => observer.Session.ReadVisualTree().Count > 0 &&
                observer.Session.ReadVisualTree().All(node => node.Name != "WinForgeNetworkSpeed"),
                "Disabling both readings removes the embedded indicator");
            settings.Set("show-download", true);
            host.Apply(module);
            WaitUntil(() => observer.Session.ReadVisualTree().Any(node => node.Name == "WinForgeNetworkSpeed"),
                "Re-enabling download restores the embedded indicator");
        }
        finally { host.SetEnabled(module, false); }
        WaitUntil(() => observer.Session.ReadVisualTree().Count > 0 &&
            observer.Session.ReadVisualTree().All(node => node.Name != "WinForgeNetworkSpeed"),
            "Disabling the module restores the tray");

        void WaitUntil(Func<bool> ready, string description)
        {
            var wait = Stopwatch.StartNew();
            while (!ready() && wait.Elapsed < TimeSpan.FromSeconds(8)) PumpFor(TimeSpan.FromMilliseconds(50));
            check(ready(), description);
        }
    }

    internal static void Run(ModuleHost host, ITweakModule module, Action<bool, string> check)
    {
        var settings = host.SettingsOf(module);
        settings.Set("position", "Görev çubuğunun üstünde");
        settings.Set("interval", 3000);
        host.SetEnabled(module, true);
        var badge = FindBadge();
        try
        {
            check(module.IsActive, "The network indicator activates through the normal module host");
            if (badge != IntPtr.Zero)
            {
                check(Native.IsWindowVisible(badge), "A revealed taskbar shows the native indicator");
                Native.SetWindowPos(badge, IntPtr.Zero, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | 0x0004 | 0x0080);
                PumpFor(TimeSpan.FromMilliseconds(600));
                check(Native.IsWindowVisible(badge), "Taskbar visibility recovers independently of the network interval");
            }

            settings.Set("show-download", false);
            settings.Set("show-upload", false);
            host.Apply(module);
            PumpFor(TimeSpan.FromMilliseconds(400));
            var hiddenBadge = FindBadge();
            check(hiddenBadge == IntPtr.Zero || !Native.IsWindowVisible(hiddenBadge),
                "Turning off both values keeps the indicator hidden across taskbar checks");

            settings.Set("show-download", true);
            host.Apply(module);
            if (badge != IntPtr.Zero)
                check(FindBadge() == badge && Native.IsWindowVisible(badge), "Restoring one direction reuses the native indicator");
        }
        finally { host.SetEnabled(module, false); }
        check(!module.IsActive && FindBadge() == IntPtr.Zero, "Stopping the network module releases its indicator");
    }

    private static IntPtr FindBadge()
    {
        var found = IntPtr.Zero;
        Native.EnumWindows((window, _) =>
        {
            Native.GetWindowThreadProcessId(window, out var processId);
            if (processId != (uint)Environment.ProcessId || Native.TitleOf(window) != "WinForge Network Speed")
                return true;
            found = window;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private static void PumpFor(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = duration };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
