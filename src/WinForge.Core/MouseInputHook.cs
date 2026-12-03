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
        private static readonly TimeSpan RecoveryInterval = TimeSpan.FromSeconds(2);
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
            if (allowFullscreen && _hook == IntPtr.Zero) _requestRefresh?.Invoke();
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
            _fullscreenMessages = 0;
            foreach (var subscription in _subscriptions)
            {
                normalMessages |= subscription.Messages;
                if (subscription.AllowFullscreen) _fullscreenMessages |= subscription.Messages;
            }
            Volatile.Write(ref _normalMessages, normalMessages);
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
                try
                {
                    var dispatcher = Dispatcher.CurrentDispatcher;
                    var maskAddress = (IntPtr)mask;
                    var recovery = new DispatcherTimer(DispatcherPriority.Background)
                    {
                        Interval = RecoveryInterval
                    };
                    var refreshQueued = false;
                    ForegroundEvents? events = null;
                    void QueueRefresh()
                    {
                        if (!_ready.Task.IsCompletedSuccessfully || refreshQueued || Volatile.Read(ref _stopping) != 0) return;
                        refreshQueued = true;
                        dispatcher.InvokeAsync(() =>
                        {
                            refreshQueued = false;
                            Refresh();
                        }, DispatcherPriority.Input);
                    }
                    using var monitored = events = new ForegroundEvents(QueueRefresh);
                    void Refresh()
                    {
                        lock (Gate)
                        {
                            if (Volatile.Read(ref _stopping) != 0) return;
                            var foreground = Native.GetForegroundWindow();
                            events?.Watch(foreground);
                            RefreshHook(maskAddress, foreground);
                        }
                        // Recover from missed notifications and desktop transitions that temporarily block hook installation.
                        recovery.Stop();
                        recovery.Start();
                    }
                    // The caller holds Gate until startup reports success or failure.
                    var initial = Native.GetForegroundWindow();
                    monitored.Watch(initial);
                    RefreshHook(maskAddress, initial, initial: true);
                    _requestRefresh = () =>
                    {
                        if (dispatcher.CheckAccess()) QueueRefresh();
                        else dispatcher.InvokeAsync(QueueRefresh, DispatcherPriority.Input);
                    };
                    recovery.Tick += (_, _) => Refresh();
                    recovery.Start();
                    _ready.TrySetResult(dispatcher);
                    try { Dispatcher.Run(); }
                    finally
                    {
                        _requestRefresh = null;
                        recovery.Stop();
                    }
                }
                catch (Exception error) { _ready.TrySetException(error); }
                finally
                {
                    Unhook();
                    GC.KeepAlive(_callback);
                }
            }
        }

        private void RefreshHook(IntPtr mask, IntPtr foreground, bool initial = false)
        {
            if (Volatile.Read(ref _stopping) != 0) return;
            var fullscreen = FullscreenActivity.IsFullscreen(foreground);
            if (fullscreen != _fullscreen)
            {
                PerformanceTrace.Record(fullscreen ? "input.mouse.fullscreen.entered" : "input.mouse.fullscreen.left", 0);
                _fullscreen = fullscreen;
                PublishMessageMask();
            }
            if (fullscreen && _fullscreenMessages == 0)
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
        private readonly Action _changed;
        private readonly WindowEventObserver? _focus;
        private readonly DesktopDisplayChangeObserver? _display;
        private readonly List<WindowEventObserver> _windowEvents = [];
        private IntPtr _window;
        private uint _windowThread;

        internal ForegroundEvents(Action changed)
        {
            _changed = changed;
            _focus = TryObserve(WindowEventObserver.Foreground, WindowEventObserver.Foreground, _ => _changed());
            try { _display = new DesktopDisplayChangeObserver(_changed); }
            catch (Win32Exception) { /* The recovery timer also checks monitor changes. */ }
        }

        internal void Watch(IntPtr window)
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
            var observer = TryObserve(first, last, change => { if (change.Window == _window) _changed(); }, _windowThread);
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
