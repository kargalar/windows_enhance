using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace WinForge.Core;

/// <summary>Shares one low-level mouse hook. Subscribers must return quickly and queue UI work asynchronously.</summary>
public static class MouseInputHook
{
    private const int FirstMessage = Native.WM_MOUSEMOVE;
    private const int MessageCount = 15; // Through WM_MOUSEHWHEEL.
    private static readonly int ButtonReleaseMask = MessageBit(Native.WM_LBUTTONUP) | MessageBit(Native.WM_RBUTTONUP) |
        MessageBit(Native.WM_MBUTTONUP) | MessageBit(Native.WM_XBUTTONUP);
    private static readonly object Gate = new();
    private static MouseInputHookThread? _thread;

    [DllImport(@"native\WinForge.MouseInput.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    internal static extern IntPtr InstallMouseInputFilter(Native.LowLevelMouseProc callback, IntPtr mask);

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
        private readonly TaskCompletionSource<Dispatcher> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Native.LowLevelMouseProc _callback;
        private volatile Action? _requestRefresh;
        private int _messageMask;
        private int _normalMessages;
        private int _fullscreenMessages;
        private volatile Subscription[][] _routes = BuildRoutes([]);
        private Subscription[] _subscriptions = [];
        private IntPtr _hook;
        private int _stopping;
        private bool _fullscreen;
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
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            _ready.Task.GetAwaiter().GetResult();
        }

        internal IDisposable Add(Func<int, MSLLHOOKSTRUCT, bool> callback, int messages, bool allowFullscreen)
        {
            var subscription = new Subscription(this, callback, messages, allowFullscreen);
            _subscriptions = [subscription, .. _subscriptions]; // Match Windows' newest-first hook order.
            PublishRoutes();
            if (allowFullscreen && _fullscreen) _requestRefresh?.Invoke();
            return subscription;
        }

        internal void Remove(Subscription subscription)
        {
            _subscriptions = _subscriptions.Where(item => item != subscription).ToArray();
            PublishRoutes();
            if (_subscriptions.Length == 0) _ready.Task.Result.BeginInvoke(StopIfIdle);
            else if (_fullscreen && _fullscreenMessages == 0) _requestRefresh?.Invoke();
        }

        private void StopIfIdle()
        {
            lock (Gate)
            {
                if (_subscriptions.Length != 0 || _pressedCount != 0 || _thread != this) return;
                _thread = null;
                Volatile.Write(ref _stopping, 1);
                _ready.Task.Result.BeginInvokeShutdown(DispatcherPriority.Send);
            }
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
            PublishMessageMask();
        }

        private void PublishMessageMask()
        {
            var mask = _fullscreen ? _fullscreenMessages : _normalMessages;
            // A release can clear a captured press even if its subscriber is gone.
            Volatile.Write(ref _messageMask, mask | ButtonReleaseMask);
        }

        private unsafe void Run()
        {
            // Keep the mask at a stable address until this thread has stopped
            // pumping messages and the hook is removed, including failure paths.
            fixed (int* mask = &_messageMask)
            {
                Dispatcher? foregroundDispatcher = null;
                try
                {
                    var dispatcher = Dispatcher.CurrentDispatcher;
                    var maskAddress = (IntPtr)mask;
                    var foreground = ForegroundEvents.Start(fullscreen => dispatcher.InvokeAsync(() =>
                    {
                        UpdateFullscreen(fullscreen);
                        RefreshHook(maskAddress);
                    }, DispatcherPriority.Input));
                    foregroundDispatcher = foreground.Dispatcher;
                    // The caller holds Gate until startup reports success or failure.
                    _fullscreen = foreground.Fullscreen;
                    PublishMessageMask();
                    if (_fullscreen) PerformanceTrace.Record("input.mouse.fullscreen.entered", 0);
                    RefreshHook(maskAddress, initial: true);
                    _requestRefresh = () => dispatcher.InvokeAsync(() => RefreshHook(maskAddress), DispatcherPriority.Input);
                    _ready.TrySetResult(dispatcher);
                    Dispatcher.Run();
                }
                catch (Exception error) { _ready.TrySetException(error); }
                finally
                {
                    Unhook();
                    _requestRefresh = null;
                    foregroundDispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
                    GC.KeepAlive(_callback);
                }
            }
        }

        private void UpdateFullscreen(bool fullscreen)
        {
            if (fullscreen == _fullscreen) return;
            lock (Gate)
            {
                if (Volatile.Read(ref _stopping) != 0) return;
                _fullscreen = fullscreen;
                PublishMessageMask();
            }
            PerformanceTrace.Record(fullscreen ? "input.mouse.fullscreen.entered" : "input.mouse.fullscreen.left", 0);
        }

        private void RefreshHook(IntPtr mask, bool initial = false)
        {
            if (Volatile.Read(ref _stopping) != 0) return;
            if (_fullscreen && Volatile.Read(ref _fullscreenMessages) == 0)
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
                        if (_pressedCount == 0)
                        {
                            if (Volatile.Read(ref _normalMessages) == 0) _ready.Task.Result.BeginInvoke(StopIfIdle);
                            else if (_fullscreen) _requestRefresh?.Invoke();
                        }
                        return new IntPtr(1);
                    }
                    foreach (var subscription in route)
                    {
                        if (subscription.Disposed || (_fullscreen && !subscription.AllowFullscreen) || !Invoke(subscription, kind, input)) continue;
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
