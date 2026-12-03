using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WinForge.Core;

namespace WinForge.RegressionTests;

internal static class TilingInteractionChecks
{
    private const BindingFlags StaticMethods = BindingFlags.Static | BindingFlags.NonPublic;
    private const BindingFlags InstanceMethods = BindingFlags.Instance | BindingFlags.NonPublic;
    private const int WindowStyleIndex = -16;
    private const long TopmostStyle = 0x00000008;

    internal static void Run(Type tilingType, Action<bool, string> check)
    {
        var left = new IntPtr(11);
        var right = new IntPtr(12);
        var third = new IntPtr(13);
        var slots = new List<(IntPtr Handle, RECT Bounds)>
        {
            (left, new RECT { Left = -1000, Top = 0, Right = -510, Bottom = 800 }),
            (right, new RECT { Left = -500, Top = 0, Right = 0, Bottom = 800 })
        };
        var findTarget = tilingType.GetMethod("FindTileDropTarget", StaticMethods)!;
        var target = (IntPtr)findTarget.Invoke(null, [slots, new POINT { X = -800, Y = 100 }])!;
        var order = new List<IntPtr> { left, right, third };
        var swap = tilingType.GetMethod("SwapTileOrder", StaticMethods)!;
        check(target == left && (bool)swap.Invoke(null, [order, right, target])! &&
              order.SequenceEqual([right, left, third]),
            "Dragging the right tile onto the left swaps both windows and preserves other tiles on negative-coordinate monitors");
        check(!(bool)swap.Invoke(null, [order, right, right])! &&
              !(bool)swap.Invoke(null, [order, right, new IntPtr(99)])! &&
              (IntPtr)findTarget.Invoke(null, [slots, new POINT { X = -505, Y = 100 }])! == IntPtr.Zero &&
              (IntPtr)findTarget.Invoke(null, [slots, new POINT { X = 100, Y = 100 }])! == IntPtr.Zero &&
              order.SequenceEqual([right, left, third]),
            "Dropping on the same tile, a gutter, outside the layout, or a stale handle leaves tile order unchanged");
        check((bool)swap.Invoke(null, [order, right, left])! && order.SequenceEqual([left, right, third]),
            "Tile swaps can be repeated in either direction");

        VerifySharedTileResize(tilingType, check);
        VerifyGridBounds(tilingType, check);
        VerifyPreviewUpdates(tilingType, check);
        VerifyDragLifecycle(tilingType, check);
        VerifyDisplayNotifications(tilingType, check);
        VerifyFullscreenStacking(tilingType, check, originallyTopmost: false);
        VerifyFullscreenStacking(tilingType, check, originallyTopmost: true);
        VerifyNewWindowPlacement(tilingType, check);
        VerifyNewWindowPlacementInFullGrid(tilingType, check);
    }

    private static void VerifyPreviewUpdates(Type tilingType, Action<bool, string> check)
    {
        var previewType = tilingType.Assembly.GetType("WinForge.Modules.Tiling.ZonePreviewWindow")!;
        var feature = new PreviewFeature();
        var window = (Window)Activator.CreateInstance(previewType, feature)!;
        var show = previewType.GetMethod("ShowZones")!;
        var hide = previewType.GetMethod("ClosePreview")!;
        var work = new RECT { Left = 100, Top = 100, Right = 500, Bottom = 400 };
        RECT[] zones = [work with { Right = 300 }, work with { Left = 300 }];
        int[] selected = [0];
        void Show() => show.Invoke(window, [work, zones, selected, 1.0, null, true, "#4CC2FF", "#6B6B6B", 2]);
        try
        {
            for (var i = 0; i < 30; i++) Show();
            check(window.IsVisible && feature.Updates == 1,
                "Thirty identical preview ticks send one state update to the feature surface");
            selected[0] = 1;
            Show();
            zones[0].Right--;
            Show();
            hide.Invoke(window, null);
            Show();
            check(window.IsVisible && feature.Updates == 3,
                "Zone geometry and selection changes publish immediately, and reopening reuses the current preview");
        }
        finally { window.Close(); }
    }

    private sealed class PreviewFeature : IFeatureUiService, IFeatureUiSurface
    {
        public int Updates { get; private set; }
        public FrameworkElement Element { get; } = new Border();
        public event Action<string, JsonElement>? MessageReceived { add { } remove { } }
        public void SetState(object state) => Updates++;
        public IFeatureUiSurface CreateSurface(string view) => this;
        public IFeatureUiWindow Open(string key, string view, string title, FeatureUiWindowOptions options) => throw new NotSupportedException();
        public Task<bool> ConfirmAsync(string title, string message, string confirmLabel, string cancelLabel) => throw new NotSupportedException();
        public Task ShowMessageAsync(string title, string message, string closeLabel) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private static void VerifySharedTileResize(Type tilingType, Action<bool, string> check)
    {
        var resize = tilingType.GetMethod("ResizeSharedEdge", StaticMethods)!;
        var bounds = new[]
        {
            new RECT { Left = 0, Top = 0, Right = 500, Bottom = 800 },
            new RECT { Left = 510, Top = 0, Right = 1000, Bottom = 395 },
            new RECT { Left = 510, Top = 405, Right = 1000, Bottom = 800 }
        };
        var shared = tilingType.GetMethod("HasSharedEdge", StaticMethods)!;
        check((bool)shared.Invoke(null, [bounds, 1, true, 500, 10])! &&
              !(bool)shared.Invoke(null, [bounds, 1, true, 1000, 10])! &&
              (bool)shared.Invoke(null, [bounds, 1, false, 395, 10])!,
            "Window Control selects only boundaries shared with another tile");
        var resized = (RECT[])resize.Invoke(null, [bounds, 1, true, 500, 100, 10])!;
        check(resized[0].Right == 600 && resized[1].Left == 610 && resized[2].Left == 610 && bounds[0].Right == 500,
            "Resizing a shared master edge moves every adjacent stack window without changing the original snapshot");
        resized = (RECT[])resize.Invoke(null, [bounds, 1, true, 500, 2000, 10])!;
        check(resized[1].Right - resized[1].Left == 80 && resized[2].Right - resized[2].Left == 80,
            "Shared edge resizing clamps all adjacent windows to the minimum size");
        resized = (RECT[])resize.Invoke(null, [bounds, 1, false, 395, 100, 10])!;
        check(resized[1].Bottom == 495 && resized[2].Top == 505 && resized[0].Bottom == 800,
            "Resizing a stack boundary leaves the master window unchanged");
    }

    private static void VerifyGridBounds(Type tilingType, Action<bool, string> check)
    {
        var method = tilingType.GetMethod("GetGridBounds", StaticMethods)!;
        var work = new RECT { Left = -1000, Top = 100, Right = 0, Bottom = 900 };
        for (var count = 1; count <= 7; count++)
        {
            var bounds = (RECT[])method.Invoke(null, [count, work, 10])!;
            var leftCount = count >= 4 ? 2 : 1;
            var valid = bounds.Length == count && (count != 1 ||
                (bounds[0].Left == work.Left && bounds[0].Right == work.Right && bounds[0].Top == work.Top && bounds[0].Bottom == work.Bottom));
            if (count > 1)
            {
                valid &= bounds.Take(leftCount).All(r => r.Left == work.Left && r.Right == -505) &&
                         bounds.Skip(leftCount).All(r => r.Left == -495 && r.Right == work.Right);
                foreach (var column in new[] { bounds.Take(leftCount).ToArray(), bounds.Skip(leftCount).ToArray() })
                {
                    valid &= column[0].Top == work.Top && column[^1].Bottom == work.Bottom;
                    for (var i = 1; i < column.Length; i++) valid &= column[i].Top == column[i - 1].Bottom + 10;
                }
            }
            check(valid, $"Grid places {count} windows in the requested two-column arrangement");
        }
    }
    private static void VerifyNewWindowPlacement(Type tilingType, Action<bool, string> check)
    {
        var fancyType = tilingType.Assembly.GetType("WinForge.Modules.Tiling.FancyZonesModule")!;
        var module = (ITweakModule)Activator.CreateInstance(fancyType)!;
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var placed = (Dictionary<IntPtr, RECT>)tilingType.GetField("_placed", flags)!.GetValue(module)!;
        var queue = tilingType.GetMethod("QueueNewWindowForZonePlacement", InstanceMethods)!;
        var flush = tilingType.GetMethod("PlacePendingWindowsInZones", InstanceMethods)!;
        check(module.Settings.Any(setting => setting.Key == "zone-place-on-cursor-monitor" &&
              setting.Kind == SettingKind.Toggle && setting.Default is true),
            "FancyZones enables cursor-monitor placement by default");
        using var large = new NativeWindowFixture($"WinForge.Zone.Large.{Guid.NewGuid():N}", "Large opening window",
            new RECT { Left = 100, Top = 100, Right = 500, Bottom = 400 }, 0x00CF0000, 0);
        using var delayed = new NativeWindowFixture($"WinForge.Zone.Delayed.{Guid.NewGuid():N}", "",
            new RECT { Left = 100, Top = 100, Right = 500, Bottom = 400 }, 0x00CF0000, 0);
        using var maximized = new NativeWindowFixture($"WinForge.Zone.Maximized.{Guid.NewGuid():N}", "Maximized opening window",
            new RECT { Left = 100, Top = 100, Right = 500, Bottom = 400 }, 0x00CF0000, 0);
        module.Activate();
        try
        {
            // Many small zones keep these fixtures independent of other open desktop windows.
            tilingType.GetField("_defaultZoneLayout", flags)!.SetValue(module, 3);
            tilingType.GetField("_defaultZoneColumns", flags)!.SetValue(module, 6);
            tilingType.GetField("_defaultZoneRows", flags)!.SetValue(module, 4);
            large.Show();
            var monitor = tilingType.GetMethod("MonitorFromWindow", StaticMethods)!.Invoke(null, [large.Handle, 2u])!;
            object[] monitorArguments = [monitor, new RECT()];
            tilingType.GetMethod("TryGetMonitorBounds", StaticMethods)!.Invoke(null, monitorArguments);
            var bounds = (RECT)monitorArguments[1];
            Native.SetWindowPos(large.Handle, IntPtr.Zero, bounds.Left + 10, bounds.Top + 10,
                bounds.Right - bounds.Left - 20, bounds.Bottom - bounds.Top - 40, 0x0004 | Native.SWP_NOACTIVATE);
            queue.Invoke(module, [large.Handle]);
            PumpPlacementTimer();
            check(placed.ContainsKey(large.Handle),
                "A large opening window is fitted to a zone even when it already covers several zones");

            delayed.Show();
            queue.Invoke(module, [delayed.Handle]);
            flush.Invoke(module, null);
            check(!placed.ContainsKey(delayed.Handle), "An opening window without a title waits for initialization");
            SetWindowText(delayed.Handle, "Ready opening window");
            PumpPlacementTimer();
            check(placed.ContainsKey(delayed.Handle),
                "An opening window is retried and placed once ready without another SHOW event");

            maximized.Show();
            ShowWindow(maximized.Handle, 3);
            queue.Invoke(module, [maximized.Handle]);
            PumpPlacementTimer();
            check(placed.ContainsKey(maximized.Handle) && !IsZoomed(maximized.Handle),
                "A window launched maximized is restored and fitted to an available zone");

            VerifyCursorMonitorPlacement(check);

            tilingType.GetField("_zoneAutoPlaceNewWindows", flags)!.SetValue(module, false);
            using var disabled = new NativeWindowFixture($"WinForge.Zone.Disabled.{Guid.NewGuid():N}", "Auto placement disabled",
                new RECT { Left = 100, Top = 100, Right = 500, Bottom = 400 }, 0x00CF0000, 0);
            disabled.Show();
            queue.Invoke(module, [disabled.Handle]);
            PumpPlacementTimer();
            check(!placed.ContainsKey(disabled.Handle), "Disabling automatic zone placement leaves opening windows alone");
        }
        finally { module.Deactivate(); }
    }

    private static void VerifyNewWindowPlacementInFullGrid(Type tilingType, Action<bool, string> check)
    {
        var fancyType = tilingType.Assembly.GetType("WinForge.Modules.Tiling.FancyZonesModule")!;
        var module = (ITweakModule)Activator.CreateInstance(fancyType)!;
        var display = DesktopDisplays.Enumerate()[0];
        var work = display.WorkArea;
        var middle = work.Left + (work.Right - work.Left) / 2;
        const uint overlappedWindow = 0x00CF0000;
        using var left = new NativeWindowFixture("WinForge.Zone.OccupiedLeft", "Left zone", work with { Right = middle }, overlappedWindow, 0);
        using var right = new NativeWindowFixture("WinForge.Zone.OccupiedRight", "Right zone", work with { Left = middle }, overlappedWindow, 0);
        var openingBounds = new RECT { Left = middle - 120, Top = work.Top + 30, Right = middle + 120, Bottom = work.Top + 190 };
        var openingWindows = new List<NativeWindowFixture>();
        left.Show();
        right.Show();
        module.Activate();
        try
        {
            tilingType.GetField("_zonePlaceOnCursorMonitor", InstanceMethods)!.SetValue(module, false);
            var zones = (IReadOnlyList<RECT>)tilingType.GetMethod("CreateZones", InstanceMethods)!.Invoke(module, [work])!;
            var occupancy = (int[])tilingType.GetMethod("CountOccupiedZones", InstanceMethods)!
                .Invoke(module, [zones, display.Handle, IntPtr.Zero])!;
            check(occupancy.Length == 2 && occupancy.All(count => count > 0), "Both zones are occupied before opening more windows");
            var queue = tilingType.GetMethod("QueueNewWindowForZonePlacement", InstanceMethods)!;
            var flush = tilingType.GetMethod("PlacePendingWindowsInZones", InstanceMethods)!;
            var findZone = tilingType.GetMethod("FindBestZone", StaticMethods)!;
            for (var index = 0; index < 4; index++)
            {
                var isExplorer = index == 3;
                var window = new NativeWindowFixture(isExplorer ? "CabinetWClass" : $"WinForge.Zone.Overflow.{Guid.NewGuid():N}",
                    $"Opening window {index + 1}", isExplorer ? display.Bounds : openingBounds, overlappedWindow, 0);
                openingWindows.Add(window);
                window.Show();
                if (index == 0) ShowWindow(window.Handle, 3);
                var expectedZone = occupancy[0] <= occupancy[1] ? 0 : 1;
                occupancy[expectedZone]++;
                queue.Invoke(module, [window.Handle]);
                flush.Invoke(module, null);
                check(Native.GetWindowRect(window.Handle, out var bounds) &&
                      (int)findZone.Invoke(null, [zones, bounds])! == expectedZone &&
                      bounds.Right - bounds.Left < (work.Right - work.Left) * 3 / 4 &&
                      (Native.GetWindowLongPtr(window.Handle, WindowStyleIndex).ToInt64() & 0x00C00000) == 0x00C00000 &&
                      !IsZoomed(window.Handle),
                    $"FancyZones places opening window {index + 1} in the first least occupied zone with its normal frame");
            }
        }
        finally
        {
            module.Deactivate();
            foreach (var window in openingWindows) window.Dispose();
        }
    }

    private static void VerifyCursorMonitorPlacement(Action<bool, string> check)
    {
        var displays = DesktopDisplays.Enumerate();
        if (displays.Count < 2)
        {
            Console.WriteLine("SKIP: Cursor-monitor placement requires two displays.");
            return;
        }

        var source = displays[0];
        var target = displays[1];
        using var delayed = new NativeWindowFixture($"WinForge.Zone.CursorMonitor.{Guid.NewGuid():N}", "",
            new RECT
            {
                Left = source.WorkArea.Left + 40, Top = source.WorkArea.Top + 40,
                Right = source.WorkArea.Left + 440, Bottom = source.WorkArea.Top + 340
            }, 0x00CF0000, 0);
        if (!Native.GetCursorPos(out var originalCursor)) throw new InvalidOperationException("Could not read the placement fixture cursor.");
        try
        {
            if (!SetCursorPos(target.WorkArea.Left + 40, target.WorkArea.Top + 40))
                throw new InvalidOperationException("Could not move the placement fixture cursor to the target display.");
            delayed.Show();
            PumpPlacementTimer();
            check(DesktopDisplays.ForWindow(delayed.Handle).Handle == source.Handle,
                "A window opening on a different monitor waits for its title");

            if (!SetCursorPos(source.WorkArea.Left + 40, source.WorkArea.Top + 40))
                throw new InvalidOperationException("Could not move the placement fixture cursor back to the source display.");
            SetWindowText(delayed.Handle, "Opening window on the cursor monitor");
            PumpPlacementTimer();
            check(DesktopDisplays.ForWindow(delayed.Handle).Handle == target.Handle,
                "FancyZones places the ready window on the monitor under the cursor when it opened");
        }
        finally { SetCursorPos(originalCursor.X, originalCursor.Y); }
    }

    private static void PumpPlacementTimer()
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(180) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowText(IntPtr window, string text);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr window);

    private static void VerifyDragLifecycle(Type tilingType, Action<bool, string> check)
    {
        using var left = new NativeWindowFixture($"WinForge.Tile.Left.{Guid.NewGuid():N}", "Left tile",
            new RECT { Left = 100, Top = 100, Right = 500, Bottom = 500 }, 0x00CF0000, 0);
        using var right = new NativeWindowFixture($"WinForge.Tile.Right.{Guid.NewGuid():N}", "Right tile",
            new RECT { Left = 520, Top = 100, Right = 920, Bottom = 500 }, 0x00CF0000, 0);
        left.Show();
        right.Show();
        var module = (IWindowZoneDragProvider)Activator.CreateInstance(tilingType)!;
        tilingType.GetProperty("IsActive")!.SetValue(module, true);
        var order = (List<IntPtr>)tilingType.GetField("_order", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(module)!;
        order.AddRange([left.Handle, right.Handle]);
        var move = tilingType.GetMethod("Move", InstanceMethods)!;
        var leftSlot = new RECT { Left = 100, Top = 100, Right = 500, Bottom = 500 };
        var rightSlot = new RECT { Left = 520, Top = 100, Right = 920, Bottom = 500 };
        Native.GetCursorPos(out var originalCursor);
        try
        {
            move.Invoke(module, [left.Handle, leftSlot]);
            move.Invoke(module, [right.Handle, rightSlot]);
            module.BeginWindowZoneDrag(right.Handle);
            module.BeginWindowZoneDrag(right.Handle);
            Native.SetWindowPos(right.Handle, IntPtr.Zero, 150, 150, 0, 0, Native.SWP_NOSIZE | 0x0004 | Native.SWP_NOACTIVATE);
            if (!SetCursorPos(200, 200)) throw new InvalidOperationException("Could not position the drag fixture cursor.");
            check(module.EndWindowZoneDrag(right.Handle, canceled: false) && order.SequenceEqual([right.Handle, left.Handle]),
                "A real window drag swaps the captured tile order, including duplicate native/control drag-start notifications");
            check(!module.EndWindowZoneDrag(right.Handle, canceled: false) && order.SequenceEqual([right.Handle, left.Handle]),
                "Duplicate drag-end notifications cannot undo a tile swap");

            move.Invoke(module, [right.Handle, leftSlot]);
            move.Invoke(module, [left.Handle, rightSlot]);
            module.BeginWindowZoneDrag(left.Handle);
            check(!module.EndWindowZoneDrag(left.Handle, canceled: true) && order.SequenceEqual([right.Handle, left.Handle]),
                "Cancelling a tile drag preserves the previous order");
            module.BeginWindowZoneDrag(left.Handle);
            check(!module.EndWindowZoneDrag(left.Handle, canceled: false) && order.SequenceEqual([right.Handle, left.Handle]),
                "Native drag cancellation or no movement cannot swap a tile merely because the cursor is over its neighbor");
            module.BeginWindowZoneDrag(left.Handle);
            Native.GetWindowRect(left.Handle, out var bounds);
            Native.SetWindowPos(left.Handle, IntPtr.Zero, 150, 150,
                bounds.Right - bounds.Left + 50, bounds.Bottom - bounds.Top, 0x0004 | Native.SWP_NOACTIVATE);
            check(!module.EndWindowZoneDrag(left.Handle, canceled: false) && order.SequenceEqual([right.Handle, left.Handle]),
                "Resizing a real window over another tile cannot change tile order");
        }
        finally
        {
            SetCursorPos(originalCursor.X, originalCursor.Y);
            ((ITweakModule)module).Deactivate();
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    private static void VerifyDisplayNotifications(Type tilingType, Action<bool, string> check)
    {
        const int displayChange = 0x007E;
        const int setWorkArea = 0x002F;
        var auto = (ITweakModule)Activator.CreateInstance(tilingType)!;
        var active = tilingType.GetProperty(nameof(ITweakModule.IsActive))!;
        var observe = tilingType.GetMethod("ObserveDisplayLayout", InstanceMethods)!;
        var observerField = tilingType.GetField("_displayObserver", InstanceMethods)!;
        var scheduled = 0;
        using var layoutTimer = new Timer(_ => Interlocked.Increment(ref scheduled), null, Timeout.Infinite, Timeout.Infinite);
        active.SetValue(auto, true);
        tilingType.GetField("_timer", InstanceMethods)!.SetValue(auto, layoutTimer);
        IntPtr watch;
        try
        {
            observe.Invoke(auto, null);
            watch = ((DesktopDisplayChangeObserver)observerField.GetValue(auto)!).Handle;
            SendWindowMessage(watch, Native.WM_SETTINGCHANGE, 0, 0);
            PumpPlacementTimer();
            check(Volatile.Read(ref scheduled) == 0, "Unrelated Windows preferences do not schedule automatic retiling");
            SendWindowMessage(watch, displayChange, 0, 0);
            SendWindowMessage(watch, Native.WM_SETTINGCHANGE, setWorkArea, 0);
            PumpPlacementTimer();
            check(Volatile.Read(ref scheduled) == 1, "Windows display and work-area messages coalesce into one auto-tile request");
        }
        finally { auto.Deactivate(); }
        check(!Native.IsWindow(watch), "Deactivating tiling releases the Windows display message window");

        var zonesType = tilingType.Assembly.GetType("WinForge.Modules.Tiling.FancyZonesModule")!;
        var zones = (ITweakModule)Activator.CreateInstance(zonesType)!;
        var original = new RECT { Left = 100, Top = 100, Right = 500, Bottom = 400 };
        using var window = new NativeWindowFixture($"WinForge.Tiling.Display.{Guid.NewGuid():N}", "Display transition fixture",
            original, 0x00CF0000, 0);
        window.Show();
        Native.GetWindowRect(window.Handle, out var originalBounds);
        active.SetValue(zones, true);
        try
        {
            observe.Invoke(zones, null);
            var display = DesktopDisplays.ForWindow(window.Handle);
            tilingType.GetMethod("EnterTrueFullscreen", InstanceMethods)!.Invoke(zones, [window.Handle, display.Handle]);
            Native.SetWindowPos(window.Handle, 0, original.Left, original.Top, 400, 300, 0x0004 | Native.SWP_NOACTIVATE);
            watch = ((DesktopDisplayChangeObserver)observerField.GetValue(zones)!).Handle;
            SendWindowMessage(watch, displayChange, 0, 0);
            PumpPlacementTimer();
            check(Native.GetWindowRect(window.Handle, out var fullscreen) && fullscreen.Equals(display.Bounds),
                "FancyZones reflows a tracked fullscreen window on the Windows display message");
        }
        finally { zones.Deactivate(); }
        check(Native.GetWindowRect(window.Handle, out var restored) && restored.Equals(originalBounds),
            "Reflowing a fullscreen window keeps its original placement available for restore");
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendWindowMessage(nint window, int message, nint wParam, nint lParam);

    private static void VerifyFullscreenStacking(Type tilingType, Action<bool, string> check, bool originallyTopmost)
    {
        using var window = new NativeWindowFixture($"WinForge.Tiling.{Guid.NewGuid():N}", "Tiling fullscreen fixture",
            new RECT { Left = 100, Top = 100, Right = 500, Bottom = 400 }, 0x00CF0000,
            originallyTopmost ? (uint)TopmostStyle : 0);
        window.Show();
        var module = Activator.CreateInstance(tilingType)!;
        var enter = tilingType.GetMethod("EnterTrueFullscreen", InstanceMethods)!;
        var restore = tilingType.GetMethod("RestoreFullscreenWindow", InstanceMethods)!;
        var monitor = tilingType.GetMethod("MonitorFromWindow", StaticMethods)!.Invoke(null, [window.Handle, 2u])!;
        var originalStyle = Native.GetWindowLongPtr(window.Handle, WindowStyleIndex);
        Native.GetWindowRect(window.Handle, out var originalBounds);
        try
        {
            enter.Invoke(module, [window.Handle, monitor]);
            var isTopmost = (Native.GetWindowLongPtr(window.Handle, Native.GWL_EXSTYLE).ToInt64() & TopmostStyle) != 0;
            check(isTopmost == originallyTopmost && Native.GetWindowLongPtr(window.Handle, WindowStyleIndex) != originalStyle,
                originallyTopmost
                    ? "FancyZones fullscreen preserves an explicitly pinned window"
                    : "FancyZones fullscreen keeps a normal window in the normal Alt+Tab stacking group");
            if (!originallyTopmost)
            {
                using var other = new NativeWindowFixture($"WinForge.Tiling.Other.{Guid.NewGuid():N}", "Other normal window",
                    new RECT { Left = 200, Top = 200, Right = 600, Bottom = 500 }, 0x00CF0000, 0);
                other.Show();
                Native.SetWindowPos(other.Handle, IntPtr.Zero, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                var firstWindow = IntPtr.Zero;
                Native.EnumWindows((candidate, _) =>
                {
                    if (candidate != window.Handle && candidate != other.Handle) return true;
                    firstWindow = candidate;
                    return false;
                }, IntPtr.Zero);
                check(firstWindow == other.Handle,
                    "Another normal window can be raised above a FancyZones fullscreen window");
            }
        }
        finally
        {
            restore.Invoke(module, [window.Handle, true]);
        }
        Native.GetWindowRect(window.Handle, out var restoredBounds);
        check(Native.GetWindowLongPtr(window.Handle, WindowStyleIndex) == originalStyle &&
              restoredBounds.Left == originalBounds.Left && restoredBounds.Top == originalBounds.Top &&
              restoredBounds.Right == originalBounds.Right && restoredBounds.Bottom == originalBounds.Bottom &&
              ((Native.GetWindowLongPtr(window.Handle, Native.GWL_EXSTYLE).ToInt64() & TopmostStyle) != 0) == originallyTopmost,
            "Leaving FancyZones fullscreen restores the original frame, placement, and pin state");
    }
}
