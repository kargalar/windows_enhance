using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace WinForge.Core;

/// <summary>Shares one low-level mouse hook. Subscribers must return quickly and queue UI work asynchronously.</summary>
public static class MouseInputHook
{
    private const string NativeLibraryPath = @"native\WinForge.MouseInput.dll";
    private const int FirstMessage = Native.WM_MOUSEMOVE;
    private const int MessageCount = 15; // Through WM_MOUSEHWHEEL.
    private const int FullscreenBit = 1 << (2 * MessageCount);
    private static readonly int ButtonReleaseMask = MessageBit(Native.WM_LBUTTONUP) | MessageBit(Native.WM_RBUTTONUP) |
        MessageBit(Native.WM_MBUTTONUP) | MessageBit(Native.WM_XBUTTONUP);
    private static readonly object Gate = new();
    private static MouseInputHookThread? _thread;

    [DllImport(NativeLibraryPath, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    internal static extern IntPtr InstallMouseInputFilter(Native.LowLevelMouseProc callback, IntPtr mask);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool RefreshHookProc(uint threadId);

    [DllImport(NativeLibraryPath, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RunMouseInputMessageLoop(RefreshHookProc refreshHook);

    [DllImport(NativeLibraryPath, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WakeMouseInputMessageLoop(uint threadId);

    public static IDisposable Subscribe(Func<int, MSLLHOOKSTRUCT, bool> callback, params int[] messages) =>
        Subscribe(callback, allowFullscreen: false, messages);

    /// <summary>Opts a binding into input delivery while a fullscreen window has focus.</summary>
    public static IDisposable Subscribe(Func<int, MSLLHOOKSTRUCT, bool> callback, bool allowFullscreen, params int[] messages)
    {
        var buttons = ToMessageMask(messages);
        lock (Gate)
        {
            if (_thread is not null) return _thread.Add(callback, buttons, allowFullscreen);
            var thread = new MouseInputHookThread();
            var subscription = thread.Add(callback, buttons, allowFullscreen);
            thread.Start();
            _thread = thread;
            return subscription;
        }
    }

    private static int MessageBit(int message)
    {
        var index = (uint)(message - FirstMessage);
        return index < MessageCount ? 1 << (int)index : 0;
    }

    private static int ToMessageMask(int[] messages)
    {
        var result = 0;
        foreach (var message in messages) result |= MessageBit(message);
        if (result == 0) throw new ArgumentException("At least one mouse message is required.", nameof(messages));
        return result;
    }

    private sealed class Subscription(MouseInputHookThread owner, Func<int, MSLLHOOKSTRUCT, bool> callback,
        int messages, bool allowFullscreen) : IDisposable
    {
        internal readonly Func<int, MSLLHOOKSTRUCT, bool> Callback = callback;
        internal readonly int Messages = messages;
        internal readonly bool AllowFullscreen = allowFullscreen;
        internal volatile bool Disposed;

        public void Dispose()
        {
            if (Disposed) return;
            lock (Gate)
            {
                if (Disposed) return;
                Disposed = true;
                owner.Remove(this);
            }
        }
    }

    private sealed class MouseInputHookThread
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Native.LowLevelMouseProc _callback;
        private uint _threadId;
        private int _pendingFullscreen = -1;
        private int _refreshQueued;
        private readonly int[] _pinnedMask = GC.AllocateArray<int>(1, pinned: true);
        private ref int MessageMask => ref _pinnedMask[0];
        private int _normalMessages;
        private int _fullscreenMessages;
        private volatile Subscription[][] _routes = BuildRoutes([]);
        private Subscription[] _subscriptions = [];
        private IntPtr _hook;
        private int _stopping;
        private bool IsFullscreen => (Volatile.Read(ref MessageMask) & FullscreenBit) != 0;
        // Physical and injected presses have separate release pairs.
        private readonly Subscription?[] _pressedButtons = new Subscription?[10];
        private int _pressedCount;

        internal MouseInputHookThread() => _callback = Handle;

        internal void Start()
        {
            var thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "WinForge mouse hook",
                Priority = ThreadPriority.AboveNormal
            };
            thread.Start();
            _ready.Task.GetAwaiter().GetResult();
        }

        internal IDisposable Add(Func<int, MSLLHOOKSTRUCT, bool> callback, int messages, bool allowFullscreen)
        {
            var subscription = new Subscription(this, callback, messages, allowFullscreen);
            _subscriptions = [subscription, .. _subscriptions]; // Match Windows' newest-first hook order.
            PublishRoutes();
            RequestRefresh();
            return subscription;
        }

        internal void Remove(Subscription subscription)
        {
            _subscriptions = _subscriptions.Where(item => item != subscription).ToArray();
            PublishRoutes();
            RequestRefresh();
        }

        private void StopIfIdle()
        {
            // The foreground watcher's recovery tick will retry if registration is busy.
            if (!Monitor.TryEnter(Gate)) return;
            try
            {
                if (_subscriptions.Length != 0 || _pressedCount != 0 || _thread != this) return;
                _thread = null;
                Volatile.Write(ref _stopping, 1);
            }
            finally { Monitor.Exit(Gate); }
        }

        private static Subscription[][] BuildRoutes(Subscription[] subscriptions)
        {
            var routes = new Subscription[MessageCount][];
            for (var index = 0; index < routes.Length; index++)
            {
                var bit = 1 << index;
                routes[index] = subscriptions.Where(item => (item.Messages & bit) != 0).ToArray();
            }
            return routes;
        }

        private void PublishRoutes()
        {
            _routes = BuildRoutes(_subscriptions);
            var normalMessages = 0;
            var fullscreenMessages = 0;
            foreach (var subscription in _subscriptions)
            {
                normalMessages |= subscription.Messages;
                if (subscription.AllowFullscreen) fullscreenMessages |= subscription.Messages;
            }
            Volatile.Write(ref _normalMessages, normalMessages);
            Volatile.Write(ref _fullscreenMessages, fullscreenMessages);
            // A release can clear a captured press even if its subscriber is gone.
            var routes = (normalMessages | ButtonReleaseMask) | ((fullscreenMessages | ButtonReleaseMask) << MessageCount);
            int previous;
            do { previous = Volatile.Read(ref MessageMask); }
            while (Interlocked.CompareExchange(ref MessageMask, routes | (previous & FullscreenBit), previous) != previous);
        }

        private void RequestRefresh()
        {
            var threadId = Volatile.Read(ref _threadId);
            if (threadId == 0 || Volatile.Read(ref _stopping) != 0 || Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
            if (!WakeMouseInputMessageLoop(threadId)) Interlocked.Exchange(ref _refreshQueued, 0);
        }

        private unsafe void Run()
        {
            fixed (int* mask = _pinnedMask)
            {
                Dispatcher? foregroundDispatcher = null;
                try
                {
                    var maskAddress = (IntPtr)mask;
                    var foreground = ForegroundEvents.Start(fullscreen =>
                    {
                        Volatile.Write(ref _pendingFullscreen, fullscreen ? 1 : 0);
                        RequestRefresh();
                    });
                    foregroundDispatcher = foreground.Dispatcher;
                    Interlocked.CompareExchange(ref _pendingFullscreen, foreground.Fullscreen ? 1 : 0, -1);
                    if (!RunMouseInputMessageLoop(threadId => RefreshOnHookThread(threadId, maskAddress)))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                catch (Exception error)
                {
                    if (!_ready.TrySetException(error))
                        PerformanceTrace.Record("input.mouse.loop.failed", 0, error.GetType().Name);
                }
                finally
                {
                    Unhook();
                    Volatile.Write(ref _threadId, 0);
                    foregroundDispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
                    GC.KeepAlive(_callback);
                    lock (Gate) { if (_thread == this) _thread = null; }
                }
            }
        }

        private bool RefreshOnHookThread(uint threadId, IntPtr mask)
        {
            // Exceptions cannot cross the native message loop's callback boundary.
            try
            {
                var initial = Volatile.Read(ref _threadId) == 0;
                if (initial) Volatile.Write(ref _threadId, threadId);
                Interlocked.Exchange(ref _refreshQueued, 0);
                UpdateFullscreen(Volatile.Read(ref _pendingFullscreen) == 1);
                RefreshHook(mask, initial);
                if (initial) _ready.TrySetResult();
                return Volatile.Read(ref _stopping) == 0;
            }
            catch (Exception error)
            {
                if (!_ready.TrySetException(error))
                    PerformanceTrace.Record("input.mouse.refresh.failed", 0, error.GetType().Name);
                return false;
            }
        }

        private void UpdateFullscreen(bool fullscreen)
        {
            if (fullscreen == IsFullscreen || Volatile.Read(ref _stopping) != 0) return;
            if (fullscreen) Interlocked.Or(ref MessageMask, FullscreenBit);
            else Interlocked.And(ref MessageMask, ~FullscreenBit);
            PerformanceTrace.Record(fullscreen ? "input.mouse.fullscreen.entered" : "input.mouse.fullscreen.left", 0);
        }

        private void RefreshHook(IntPtr mask, bool initial = false)
        {
            if (Volatile.Read(ref _stopping) != 0) return;
            if (_pressedCount == 0 && Volatile.Read(ref _normalMessages) == 0)
            {
                StopIfIdle();
                return;
            }
            if (IsFullscreen && Volatile.Read(ref _fullscreenMessages) == 0)
            {
                // Keep paired button releases flowing if a module consumed a press
                // before the foreground application became fullscreen.
                if (_pressedCount == 0 && _hook != IntPtr.Zero)
                {
                    Unhook();
                    PerformanceTrace.Record("input.mouse.fullscreen.suspended", 0);
                }
                return;
            }
            if (_hook != IntPtr.Zero) return;
            var hook = InstallMouseInputFilter(_callback, mask);
            if (hook == IntPtr.Zero)
            {
                if (initial) throw new Win32Exception(Marshal.GetLastWin32Error());
                return; // Retry when the input desktop becomes available.
            }
            Interlocked.Exchange(ref _hook, hook);
            if (Volatile.Read(ref _stopping) != 0) Unhook();
            else PerformanceTrace.Record("input.mouse.hook.installed", 0);
        }

        private void Unhook()
        {
            var hook = Interlocked.Exchange(ref _hook, IntPtr.Zero);
            if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
        }

        private IntPtr Handle(int code, IntPtr message, IntPtr pointer)
        {
            var kind = (int)message;
            var index = (uint)(kind - FirstMessage);
            if (code == 0 && index < MessageCount && Volatile.Read(ref _stopping) == 0)
            {
                var route = _routes[index];
                var isRelease = (ButtonReleaseMask & MessageBit(kind)) != 0;
                if (route.Length != 0 || (isRelease && _pressedCount != 0))
                {
                    var input = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(pointer);
                    var button = ButtonIndex(isRelease ? kind - 1 : kind, input.mouseData);
                    if (button >= 0 && (input.flags & 1) != 0) button += 5;
                    using var timing = kind == Native.WM_MOUSEMOVE ? default : PerformanceTrace.Measure("input.mouse.callback");
                    if (button >= 0 && _pressedButtons[button] is { } owner)
                    {
                        if (!isRelease) return new IntPtr(1);
                        _pressedButtons[button] = null;
                        _pressedCount--;
                        if ((owner.Messages & MessageBit(kind)) != 0 && !owner.Disposed)
                            Invoke(owner, kind, input);
                        if (_pressedCount == 0 && (Volatile.Read(ref _normalMessages) == 0 || IsFullscreen))
                            RequestRefresh();
                        return new IntPtr(1);
                    }
                    foreach (var subscription in route)
                    {
                        if (subscription.Disposed || (IsFullscreen && !subscription.AllowFullscreen) || !Invoke(subscription, kind, input)) continue;
                        if (!isRelease && button >= 0)
                        {
                            _pressedButtons[button] = subscription;
                            _pressedCount++;
                        }
                        return new IntPtr(1);
                    }
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, message, pointer);
        }

        private static bool Invoke(Subscription subscription, int kind, MSLLHOOKSTRUCT input)
        {
            try { return subscription.Callback(kind, input); }
            catch { return false; }
        }

        private static int ButtonIndex(int kind, uint data) => kind switch
        {
            Native.WM_LBUTTONDOWN => 0,
            Native.WM_RBUTTONDOWN => 1,
            Native.WM_MBUTTONDOWN => 2,
            Native.WM_XBUTTONDOWN when (data >> 16) == 1 => 3,
            Native.WM_XBUTTONDOWN when (data >> 16) == 2 => 4,
            _ => -1
        };
    }

    private sealed class ForegroundEvents : IDisposable
    {
        private static readonly TimeSpan RecoveryInterval = TimeSpan.FromSeconds(2);
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
        private readonly Action<bool> _onFullscreen;
        private readonly WindowEventObserver? _focus;
        private readonly DesktopDisplayChangeObserver? _display;
        private readonly List<WindowEventObserver> _windowEvents = [];
        private DispatcherOperation? _pending;
        private bool _fullscreen;
        private IntPtr _window;
        private uint _windowThread;

        internal static (Dispatcher Dispatcher, bool Fullscreen) Start(Action<bool> onFullscreen)
        {
            var ready = new TaskCompletionSource<(Dispatcher, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    // WinEvent delivery, window queries and display broadcasts can back up.
                    // Windows must be able to reach the low-level mouse hook while these run.
                    using var events = new ForegroundEvents(onFullscreen);
                    events._fullscreen = events.ReadFullscreen();
                    var recovery = new DispatcherTimer(DispatcherPriority.Background) { Interval = RecoveryInterval };
                    // Recover from missed notifications and retry hook installation after desktop transitions.
                    recovery.Tick += (_, _) => events.Refresh(retry: true);
                    recovery.Start();
                    ready.SetResult((events._dispatcher, events._fullscreen));
                    try { Dispatcher.Run(); }
                    finally { recovery.Stop(); }
                }
                catch (Exception error)
                {
                    if (!ready.TrySetException(error))
                        PerformanceTrace.Record("input.mouse.foreground.failed", 0, error.GetType().Name);
                }
            }) { IsBackground = true, Name = "WinForge mouse foreground watcher" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return ready.Task.GetAwaiter().GetResult();
        }

        private ForegroundEvents(Action<bool> onFullscreen)
        {
            _onFullscreen = onFullscreen;
            _focus = TryObserve(WindowEventObserver.Foreground, WindowEventObserver.Foreground, _ => QueueRefresh());
            try { _display = new DesktopDisplayChangeObserver(QueueRefresh); }
            catch (Win32Exception) { /* The recovery timer also checks monitor changes. */ }
        }

        private void QueueRefresh()
        {
            if (_pending?.Status == DispatcherOperationStatus.Pending) return;
            _pending = _dispatcher.InvokeAsync(() => Refresh(), DispatcherPriority.Input);
        }

        private void Refresh(bool retry = false)
        {
            var fullscreen = ReadFullscreen();
            if (retry || fullscreen != _fullscreen) _onFullscreen(fullscreen);
            _fullscreen = fullscreen;
        }

        private bool ReadFullscreen()
        {
            var foreground = Native.GetForegroundWindow();
            Watch(foreground);
            return FullscreenActivity.IsFullscreen(foreground);
        }

        private void Watch(IntPtr window)
        {
            if (_window == window) return;
            _window = window;
            var thread = Native.GetWindowThreadProcessId(window, out _);
            if (_windowThread == thread) return;

            ClearWindowEvents();
            _windowThread = thread;
            if (thread == 0) return;
            ObserveWindow(WindowEventObserver.ObjectStateChange, WindowEventObserver.ObjectLocationChange);
            ObserveWindow(WindowEventObserver.ObjectDestroy, WindowEventObserver.ObjectHide);
            ObserveWindow(WindowEventObserver.MinimizeStart, WindowEventObserver.MinimizeEnd);
            ObserveWindow(WindowEventObserver.ObjectCloaked, WindowEventObserver.ObjectUncloaked);
        }

        private void ObserveWindow(uint first, uint last)
        {
            var observer = TryObserve(first, last, change => { if (change.Window == _window) QueueRefresh(); }, _windowThread);
            if (observer is not null) _windowEvents.Add(observer);
        }

        private static WindowEventObserver? TryObserve(uint first, uint last, Action<WindowEventObserver.WindowEvent> callback, uint thread = 0)
        {
            try { return new WindowEventObserver(first, last, callback, _ => { }, thread); }
            catch (Win32Exception) { return null; }
        }

        private void ClearWindowEvents()
        {
            foreach (var observer in _windowEvents) StopObserving(observer);
            _windowEvents.Clear();
        }

        private static void StopObserving(WindowEventObserver? observer)
        {
            try { observer?.Dispose(); }
            catch (Win32Exception) { }
        }

        public void Dispose()
        {
            ClearWindowEvents();
            StopObserving(_focus);
            _display?.Dispose();
        }
    }
}
