using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WinForge.Core;
using static WinForge.Modules.WindowControl.WindowControlNative;

namespace WinForge.Modules.WindowControl;

// Tracks visible shared borders independently of the configured Alt-drag gestures.
internal sealed class SharedBorderResize : IDisposable
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private readonly Func<IntPtr, bool, IReadOnlyList<IntPtr>> candidates;
    private readonly Func<int, bool> isKeyDown;
    private readonly List<(Pair Pair, Window Overlay)> borders = new();
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private volatile Pair[] hitTargets = [];
    private volatile bool disposed;
    private int? lastDelta;
    private Pair? dragging;
    private int minimumDelta;
    private int maximumDelta;
    private POINT start;
    private bool swallowUp;
    private int refresh;
    private long? altPressedAt;
    private bool _suppressedUntilAltRelease;

    internal SharedBorderResize(Func<IntPtr, bool, IReadOnlyList<IntPtr>> candidates, Func<int, bool>? isKeyDown = null)
    {
        this.candidates = candidates;
        this.isKeyDown = isKeyDown ?? KeyDown;
        timer.Tick += (_, _) => Tick();
        if (AltDown()) timer.Start();
    }

    internal void ObserveKey(int message, KBDLLHOOKSTRUCT input)
    {
        if (disposed || input.vkCode is not (0x12 or 0xA4 or 0xA5)) return;
        var down = message is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
        if (!down && message is not (Native.WM_KEYUP or Native.WM_SYSKEYUP)) return;

        // Windows has yet to update the key associated with this callback.
        var right = input.vkCode == 0xA5 || (input.vkCode == 0x12 && (input.flags & 1) != 0);
        var altHeld = down || isKeyDown(right ? 0xA4 : 0xA5);
        dispatcher.InvokeAsync(() =>
        {
            if (disposed) return;
            if (altHeld) timer.Start();
            else if (dragging is null) StopScanning();
        }, DispatcherPriority.Input);
    }

    internal bool Mouse(int message, POINT point)
    {
        if (disposed) return false;
        if (message == Native.WM_RBUTTONUP && swallowUp)
        {
            swallowUp = false;
            dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (disposed) return;
                if (dragging is not null) Move(point);
                dragging = null;
                if (AltDown()) Clear();
                else StopScanning();
            }));
            return true;
        }
        if (message != Native.WM_RBUTTONDOWN || !AltDown() || swallowUp) return false;
        foreach (var pair in hitTargets)
        {
            if (!pair.Hit(point) || !pair.Valid()) continue;
            swallowUp = true;
            dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (disposed || !pair.Valid()) return;
                var (minA, maxA) = Limits(pair.First.Handle, pair.Vertical);
                var (minB, maxB) = Limits(pair.Second.Handle, pair.Vertical);
                minimumDelta = Math.Max(minA - pair.SizeA, pair.SizeB - maxB);
                maximumDelta = Math.Min(maxA - pair.SizeA, pair.SizeB - minB);
                dragging = pair;
                lastDelta = null;
                start = point;
                timer.Start();
            }));
            return true;
        }
        return false;
    }

    private static bool KeyDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;
    private bool AltDown() => isKeyDown(0x12);
    private void Tick()
    {
        if (dragging is not null)
        {
            if (isKeyDown(0x1B))
            {
                if (dragging.Valid())
                {
                    WindowActions.Place(dragging.First.Handle, dragging.First.Outer);
                    WindowActions.Place(dragging.Second.Handle, dragging.Second.Outer);
                }
                dragging = null;
                Clear();
            }
            else if (Native.GetCursorPos(out var point)) Move(point);
            return;
        }
        if (!AltDown()) { StopScanning(); return; }
        if (_suppressedUntilAltRelease) { Clear(); return; }
        if (isKeyDown(0x09) || isKeyDown(0x1B) || isKeyDown(0x20) || isKeyDown(0x73) ||
            isKeyDown(0x5B) || isKeyDown(0x5C) ||
            Native.IsShellSwitcherClass(Native.ClassNameOf(Native.GetForegroundWindow())))
        {
            _suppressedUntilAltRelease = true;
            Clear();
            return;
        }
        altPressedAt ??= Environment.TickCount64;
        if (Environment.TickCount64 - altPressedAt.Value < 500) return;
        if (++refresh % 8 != 1) return;
        Refresh();
    }

    private void StopScanning()
    {
        timer.Stop();
        altPressedAt = null;
        _suppressedUntilAltRelease = false;
        refresh = 0;
        Clear();
    }

    private void Refresh()
    {
        var overlayHandles = borders.Select(x => new WindowInteropHelper(x.Overlay).Handle).ToHashSet();
        var windows = new List<BorderWindow>();
        foreach (var window in candidates(IntPtr.Zero, false))
        {
            if (overlayHandles.Contains(window) || IsZoomed(window) ||
                ((long)Native.GetWindowLongPtr(window, WindowStyleIndex) & ResizableStyle) == 0 ||
                !Native.GetWindowRect(window, out var rect) || Native.GetWindowThreadProcessId(window, out var pid) == 0) continue;
            var outer = WindowBounds.From(rect);
            var visible = Native.DwmGetWindowAttribute(window, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out var frame, Marshal.SizeOf<RECT>()) == 0
                ? WindowBounds.From(frame) : outer;
            windows.Add(new(window, pid, outer, visible));
        }
        var pairs = new List<Pair>();
        for (var i = 0; i < windows.Count; i++)
        for (var j = i + 1; j < windows.Count; j++)
        {
            var pair = Pair.Create(windows[i], windows[j]);
            if (pair is not null) pairs.Add(pair);
        }

        // Keep unchanged windows alive so the indicators do not flash on every scan.
        var old = borders.ToArray();
        borders.Clear();
        foreach (var pair in pairs)
        {
            var existing = Array.FindIndex(old, x => x.Overlay is not null &&
                x.Pair.First.Handle == pair.First.Handle && x.Pair.Second.Handle == pair.Second.Handle &&
                x.Pair.First.ProcessId == pair.First.ProcessId && x.Pair.Second.ProcessId == pair.Second.ProcessId &&
                x.Pair.Vertical == pair.Vertical);
            Window overlay;
            var needsPosition = true;
            if (existing >= 0)
            {
                overlay = old[existing].Overlay;
                needsPosition = old[existing].Pair.Highlight != pair.Highlight;
                old[existing] = default;
            }
            else
            {
                overlay = new Window { WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = new SolidColorBrush(Color.FromArgb(180, 0, 150, 255)),
                    ShowInTaskbar = false, ShowActivated = false, Topmost = true, IsHitTestVisible = false, ResizeMode = ResizeMode.NoResize, Focusable = false, Opacity = 0 };
                overlay.Show();
                var handle = new WindowInteropHelper(overlay).Handle;
                var ex = Native.GetWindowLongPtr(handle, Native.GWL_EXSTYLE).ToInt64();
                SetWindowLongPtr(handle, Native.GWL_EXSTYLE, new IntPtr(ex | 0x20 | 0x80 | 0x08000000));
            }
            if (needsPosition)
            {
                var b = pair.Highlight;
                Native.SetWindowPos(new WindowInteropHelper(overlay).Handle, Native.HWND_TOPMOST, b.X, b.Y, b.Width, b.Height, Native.SWP_NOACTIVATE);
            }
            if (existing < 0) overlay.Opacity = 1;
            borders.Add((pair, overlay));
        }
        foreach (var (_, overlay) in old) overlay?.Close();
        hitTargets = pairs.ToArray();
    }

    private void Move(POINT point)
    {
        if (dragging is not { } p || !p.Valid()) { dragging = null; Clear(); return; }
        if (minimumDelta > maximumDelta) return;
        var delta = Math.Clamp(p.Vertical ? point.X - start.X : point.Y - start.Y, minimumDelta, maximumDelta);
        if (lastDelta == delta) return;
        lastDelta = delta;
        var first = p.First.Outer;
        var second = p.Second.Outer;
        var a = p.Vertical ? first with { Width = first.Width + delta } : first with { Height = first.Height + delta };
        var b = p.Vertical ? second with { X = second.X + delta, Width = second.Width - delta } : second with { Y = second.Y + delta, Height = second.Height - delta };
        WindowActions.Place(p.First.Handle, a);
        WindowActions.Place(p.Second.Handle, b);
        foreach (var (pair, overlay) in borders)
        {
            if (pair != p) { overlay.Hide(); continue; }
            var h = new WindowInteropHelper(overlay).Handle;
            var bounds = p.Highlight;
            Native.SetWindowPos(h, Native.HWND_TOPMOST, bounds.X + (p.Vertical ? delta : 0), bounds.Y + (p.Vertical ? 0 : delta), bounds.Width, bounds.Height, Native.SWP_NOACTIVATE);
        }
    }

    private void Clear()
    {
        if (borders.Count == 0) return;
        hitTargets = [];
        foreach (var (_, overlay) in borders) overlay.Close();
        borders.Clear();
    }

    public void Dispose()
    {
        disposed = true;
        timer.Stop();
        Clear();
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);

    private static (int min, int max) Limits(IntPtr window, bool vertical)
    {
        var info = new MinMaxInfo();
        SendMessageTimeout(window, GetMinMaxInfo, IntPtr.Zero, ref info, Native.SMTO_ABORTIFHUNG, 20, out _);
        var min = Math.Max(vertical ? 64 : 48, vertical ? info.MinTrackSize.X : info.MinTrackSize.Y);
        var max = vertical ? info.MaxTrackSize.X : info.MaxTrackSize.Y;
        return (min, max > 0 ? Math.Max(min, max) : int.MaxValue);
    }

    private readonly record struct BorderWindow(IntPtr Handle, uint ProcessId, WindowBounds Outer, WindowBounds Visible)
    {
        internal bool Valid() => Native.IsWindow(Handle) && Native.GetWindowThreadProcessId(Handle, out var pid) != 0 && pid == ProcessId;
    }

    private sealed record Pair(BorderWindow First, BorderWindow Second, bool Vertical, WindowBounds Highlight)
    {
        internal int SizeA => Vertical ? First.Outer.Width : First.Outer.Height;
        internal int SizeB => Vertical ? Second.Outer.Width : Second.Outer.Height;
        internal bool Hit(POINT p) => p.X >= Highlight.X - 4 && p.X < Highlight.Right + 4 && p.Y >= Highlight.Y - 4 && p.Y < Highlight.Bottom + 4;
        internal bool Valid() => First.Valid() && Second.Valid();
        internal static Pair? Create(BorderWindow first, BorderWindow second)
        {
            var av = first.Visible;
            var bv = second.Visible;
            var verticalOverlap = Math.Min(av.Bottom, bv.Bottom) - Math.Max(av.Y, bv.Y) > 24;
            var horizontalOverlap = Math.Min(av.Right, bv.Right) - Math.Max(av.X, bv.X) > 24;
            bool vertical;
            if (verticalOverlap && Math.Abs(av.Right - bv.X) <= 16) vertical = true;
            else if (verticalOverlap && Math.Abs(bv.Right - av.X) <= 16) { (first, second) = (second, first); vertical = true; }
            else if (horizontalOverlap && Math.Abs(av.Bottom - bv.Y) <= 16) vertical = false;
            else if (horizontalOverlap && Math.Abs(bv.Bottom - av.Y) <= 16) { (first, second) = (second, first); vertical = false; }
            else return null;
            av = first.Visible;
            bv = second.Visible;
            var highlight = vertical ? new WindowBounds((av.Right + bv.X) / 2 - 2, Math.Max(av.Y, bv.Y), 4, Math.Min(av.Bottom, bv.Bottom) - Math.Max(av.Y, bv.Y)) :
                new WindowBounds(Math.Max(av.X, bv.X), (av.Bottom + bv.Y) / 2 - 2, Math.Min(av.Right, bv.Right) - Math.Max(av.X, bv.X), 4);
            return new(first, second, vertical, highlight);
        }
    }
}
