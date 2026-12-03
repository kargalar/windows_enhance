using System.Diagnostics;
using System.Globalization;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using WinForge.Core;
using WinForge.Modules.NetSpeed;
using static WinForge.Modules.NetSpeed.TaskbarIndicatorPlacement;

internal static class NetworkPlacementChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckPlacement(check);
        CheckSampling(check);
        CheckEmbeddedUpdates(check);
        CheckNativeBadge(check);
    }

    private static void CheckPlacement(Action<bool, string> check)
    {
        var screen = Rect(-1920, 0, 0, 1080);
        var monitor = new Taskbar(IntPtr.Zero, Rect(-1920, 1020, 0, 1080), screen, Rect(-250, 1020, 0, 1080), 144);
        var placement = Calculate(monitor, 192, 28, 10, inside: true);
        check(placement == new Placement(-553, 1029, 288, 42),
            "Network badge places physical pixels on a negative-coordinate 150% DPI monitor");
        check(Calculate(monitor, 192, 28, 10, inside: false) == new Placement(-553, 974, 288, 42),
            "The fallback clears the taskbar without changing the network badge's tray alignment");
        check(Calculate(monitor with { Bounds = Rect(-1920, 1078, 0, 1138) }, 192, 28, 10, inside: true) is null,
            "Auto-hide reveal strip keeps the badge hidden");
        check(Calculate(monitor with { Bounds = Rect(-1920, 1045, 0, 1105) }, 192, 28, 10, inside: true) is null,
            "An inside badge waits until the reveal animation makes enough space");
        check(Calculate(monitor, 105, 53, 10, inside: true) == new Placement(-423, 936, 158, 80),
            "A stacked badge too tall for the bar fits above it without clipping");
        check(Calculate(monitor with { Bounds = Rect(-1920, 0, 0, 60), Tray = null }, 192, 28, 10, inside: false)
            is { Left: -495, Top: 64 }, "An undetected secondary tray reserves clock space on a top taskbar");
        check(Calculate(monitor with { Bounds = Rect(-1920, 0, -1860, 1080), Tray = null }, 105, 39, 10, inside: true)
            is { Left: -1856, Top: 815 }, "A vertical taskbar places a wide badge beside it, clear of its clock");
        check(Calculate(monitor with { Tray = Rect(-1910, 1020, 0, 1080) }, 192, 28, 10, inside: true) is null,
            "The network badge stays hidden when the remaining taskbar area cannot fit it");
    }

    private static void CheckSampling(Action<bool, string> check)
    {
        var sampler = new NetworkRateSampler();
        var second = Stopwatch.Frequency;
        check(sampler.Observe(new() { ["WiFi"] = new(1_000, 500) }, second) is null,
            "First sample establishes a baseline");
        check(sampler.Observe(new() { ["WiFi"] = new(1_250, 625), ["Ethernet"] = new(10_000_000, 5_000_000) }, second + second / 2)
            is { Download: 500, Upload: 250 }, "A new adapter's existing byte count does not inflate the measured rate");
        check(sampler.Observe(new() { ["Ethernet"] = new(10_000_100, 5_000_000) }, second + second / 2 + second) == new NetworkRate(100, 0),
            "Disconnecting one adapter preserves traffic on the remaining adapter");
        check(sampler.Observe(new() { ["Ethernet"] = new(10, 5) }, second * 3) is null &&
            sampler.Observe(new() { ["Ethernet"] = new(100_000, 50_000) }, second * 30) is null,
            "Counter resets and long gaps establish a new baseline");
        check(sampler.Observe(new() { ["Ethernet"] = new(100_000, 50_000) }, second * 31) == new NetworkRate(0, 0) &&
            sampler.Observe(new(), second * 32) is null, "An idle adapter reports zero while an unavailable reading reports no value");
        sampler.Observe(new() { ["Ethernet"] = new(100_000, 50_000) }, second * 33);
        sampler.Reset();
        check(sampler.Observe(new() { ["Ethernet"] = new(900_000, 60_000) }, second * 34) is null,
            "Resuming the indicator establishes a new baseline and ignores traffic while hidden");
        check(RateText.Format(1_250_000, "Mbit/s", CultureInfo.GetCultureInfo("tr-TR")) == new RateText("10,00", "Mbit/s") &&
            RateText.Format(1024d * 1024 * 1024, "Otomatik", CultureInfo.InvariantCulture) == new RateText("1.00", "GB/s"),
            "Network rates use the selected units and number culture");
    }

    private static void CheckEmbeddedUpdates(Action<bool, string> check)
    {
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(5);
        var first = new BadgeConnection();
        var replacement = new BadgeConnection();
        var hidden = new BadgeConnection();
        using var badge = new EmbeddedNetworkBadge(new BadgeLog(), processId =>
        {
            if (processId == 2) return replacement;
            entered.Set();
            if (!resume.Wait(timeout)) throw new TimeoutException("Test connection was not released.");
            return first.IsConnected ? first : hidden;
        });
        var initial = new ShellNetworkSpeed("1.00 KB/s", "2.00 KB/s", 11, 10, false);
        var latest = initial with { Upload = null, FontSize = 18 };
        var pending = badge.Update(1, initial);
        try
        {
            check(entered.Wait(timeout), "Embedded badge connects off the caller thread");
            _ = badge.Update(1, initial with { FontSize = 15 });
            _ = badge.Update(1, latest);
        }
        finally { resume.Set(); }
        Wait(pending);
        check(first.Published.SequenceEqual([latest]), "Connecting publishes only the latest requested rate and layout");

        Wait(badge.Update(1, latest));
        check(first.Published.Count == 1, "An unchanged display does not write a new native revision");
        Wait(badge.Update(2, latest));
        check(!first.IsConnected && replacement.Published.SequenceEqual([latest]),
            "Replacing the Explorer process releases the old connection and republishes the current display");

        entered.Reset();
        resume.Reset();
        pending = badge.Update(1, initial);
        try
        {
            check(entered.Wait(timeout), "Embedded badge can reconnect after a process change");
            _ = badge.Update(0, null);
        }
        finally { resume.Set(); }
        Wait(pending);
        check(!replacement.IsConnected && !hidden.IsConnected && hidden.Published.Count == 0,
            "A hide request received during the connection is applied without a later placement tick");

        void Wait(Task operation) => operation.WaitAsync(timeout).GetAwaiter().GetResult();
    }

    private sealed class BadgeConnection : EmbeddedNetworkBadge.IConnection
    {
        public bool IsConnected { get; private set; } = true;
        public List<ShellNetworkSpeed> Published { get; } = [];
        public void Publish(ShellNetworkSpeed state) => Published.Add(state);
        public void Dispose() => IsConnected = false;
    }

    private sealed class BadgeLog : ILogger
    {
        public string Path => "";
        public void Info(string message) { }
        public void Error(string message, Exception? exception = null) => Console.Error.WriteLine($"{message} {exception}");
    }

    private static void CheckNativeBadge(Action<bool, string> check)
    {
        const int popup = unchecked((int)0x80000000);
        using var taskbar = new HwndSource(new HwndSourceParameters("Test taskbar", 300, 50) { WindowStyle = popup });
        using var badge = new NetworkBadge();
        badge.SetLayout(11, download: true, upload: true, stacked: false);
        badge.RefreshTheme();
        badge.SetRate(new("12.35", "MB/s"), new("860.0", "KB/s"));
        var placement = new Placement(16, 16, (int)badge.Width, (int)badge.Height);
        var foreground = Native.GetForegroundWindow();
        badge.Place(placement, taskbar.Handle);
        var handle = badge.Handle;
        var root = (Border)HwndSource.FromHwnd(handle).RootVisual;
        root.UpdateLayout();
        var style = Native.GetWindowLongPtr(handle, Native.GWL_EXSTYLE).ToInt64();
        var text = ((StackPanel)root.Child).Children.OfType<Grid>().SelectMany(row => row.Children.OfType<TextBlock>()).ToArray();
        check(Native.IsWindowVisible(handle) && Native.GetWindowRect(handle, out var actual) &&
            actual.Equals(Rect(16, 16, 16 + placement.Width, 16 + placement.Height)),
            "Native network badge uses its requested bounds when it can be placed above the taskbar");
        check((style & Native.WS_EX_TRANSPARENT) != 0 && (style & Native.WS_EX_NOACTIVATE) != 0 &&
            (style & Native.WS_EX_TOOLWINDOW) != 0 && Native.GetForegroundWindow() == foreground,
            "Network badge is click-through, stays out of Alt+Tab and preserves focus");
        check(text.Select(part => part.Text).SequenceEqual(["12.35", "MB/s", "860.0", "KB/s"]) &&
            root.ActualWidth > 0 && root.ActualHeight > 0 &&
            text.All(part => part.Foreground is SolidColorBrush && part.ActualWidth > 0),
            "The native WPF layout paints both values and both units");

        badge.Hide();
        check(!Native.IsWindowVisible(handle), "Hiding the badge removes its native window from the desktop");
        badge.SetLayout(18, download: true, upload: true, stacked: true);
        badge.Place(new(16, 16, (int)badge.Width, (int)badge.Height), taskbar.Handle);
        check(badge.Handle == handle && Native.IsWindowVisible(handle) &&
            ((StackPanel)root.Child).Orientation == Orientation.Vertical && text[0].Text == "12.35",
            "The badge restores without recreating its window or resetting the current speed");
        badge.Dispose();
        check(!Native.IsWindow(handle), "Disposing the badge releases the native window");
    }

    private static RECT Rect(int left, int top, int right, int bottom) =>
        new() { Left = left, Top = top, Right = right, Bottom = bottom };
}
