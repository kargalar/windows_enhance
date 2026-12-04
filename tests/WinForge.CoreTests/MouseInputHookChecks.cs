using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using WinForge.Core;

internal static class MouseInputHookChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var ui = Dispatcher.CurrentDispatcher;
        var uiThread = Environment.CurrentManagedThreadId;
        var marker = (nint)(0x57460000 | (Environment.ProcessId & 0xffff));
        var foreground = Native.GetForegroundWindow();
        var monitor = DesktopDisplays.ForWindow(foreground).Bounds;
        using var window = new HwndSource(new HwndSourceParameters("WinForge mouse hook test")
        {
            WindowStyle = unchecked((int)0x90000000), // WS_VISIBLE | WS_POPUP
            PositionX = monitor.Left,
            PositionY = monitor.Top,
            Width = (monitor.Right - monitor.Left) / 2,
            Height = (monitor.Bottom - monitor.Top) / 2
        });
        check(Focus(window.Handle), "The mouse hook test window has focus");
        var samples = new List<double>();
        var callbacks = new List<string>();
        var workerThread = 0;
        Dispatcher? hookDispatcher = null;
        var delivered = 0;
        var notifications = 0;
        bool IsTestInput(MSLLHOOKSTRUCT input) => input.dwExtraInfo == marker;

        using (MouseInputHook.Subscribe((_, input) =>
        {
            if (!IsTestInput(input)) return false;
            callbacks.Add("oldest");
            return true;
        }, Native.WM_MOUSEWHEEL))
        using (MouseInputHook.Subscribe((_, input) =>
        {
            if (IsTestInput(input)) callbacks.Add("unrelated");
            return false;
        }, Native.WM_MBUTTONDOWN))
        using (MouseInputHook.Subscribe((_, input) =>
        {
            if (!IsTestInput(input)) return false;
            callbacks.Add("consumer");
            workerThread = Environment.CurrentManagedThreadId;
            hookDispatcher = Dispatcher.FromThread(Thread.CurrentThread);
            ui.BeginInvoke(new Action(() => notifications++));
            Interlocked.Increment(ref delivered);
            return true;
        }, Native.WM_MOUSEWHEEL))
        using (MouseInputHook.Subscribe((_, input) =>
        {
            if (!IsTestInput(input)) return false;
            callbacks.Add("newest");
            throw new InvalidOperationException("Intentional subscriber failure");
        }, Native.WM_MOUSEWHEEL))
        {
            var foregroundWatcher = FindForegroundWatcherWindow();
            var foregroundWatcherThread = Native.GetWindowThreadProcessId(foregroundWatcher, out _);
            check(foregroundWatcherThread != 0, "The foreground watcher has a display notification window");
            // Keep the installing dispatcher and foreground watcher blocked during the burst.
            WithBlockedForegroundWatcher(foregroundWatcher, foregroundWatcherThread, marker, () =>
            {
                var burst = Task.Run(() =>
                {
                    for (var i = 0; i < 32; i++)
                    {
                        var started = Stopwatch.GetTimestamp();
                        SendWheel(marker);
                        samples.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    }
                });
                check(burst.Wait(TimeSpan.FromMilliseconds(750)) &&
                      SpinWait.SpinUntil(() => Volatile.Read(ref delivered) == 32, TimeSpan.FromMilliseconds(750)),
                    "Native mouse callbacks complete while foreground monitoring and UI are blocked");
            });
            check(workerThread != 0 && workerThread != uiThread && notifications == 0,
                "Native callbacks run on a dedicated thread and UI work waits in the dispatcher queue");
            check(hookDispatcher is null, "The system-wide mouse hook pumps native messages without a WPF dispatcher");
            check(callbacks.SequenceEqual(Enumerable.Range(0, 32).SelectMany(_ => new[] { "newest", "consumer" })),
                "Message filtering, newest-first order, fault isolation and input suppression work under load");
        }

        var frame = new DispatcherFrame();
        ui.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
        check(notifications == 32, "Queued UI work drains once the dispatcher resumes");

        using var fresh = MouseInputHook.Subscribe((_, input) =>
        {
            if (!IsTestInput(input)) return false;
            callbacks.Add("restarted");
            return true;
        }, Native.WM_MOUSEWHEEL);
        check(Task.Run(() => SendWheel(marker)).Wait(TimeSpan.FromSeconds(5)) && callbacks[^1] == "restarted",
            "The native hook restarts after the last registration is disposed");
        var movements = 0;
        Thread? motionThread = null;
        using var motion = MouseInputHook.Subscribe((_, input) =>
        {
            if (!IsTestInput(input)) return false;
            movements++;
            motionThread = Thread.CurrentThread;
            return true;
        }, Native.WM_MOUSEMOVE);
        var moveBurst = Task.Run(() =>
        {
            for (var i = 0; i < 128; i++) Send(new Input { X = 1, Flags = 0x2001, ExtraInfo = marker });
        });
        check(moveBurst.Wait(TimeSpan.FromSeconds(5)) && movements == 128 && callbacks[^1] == "restarted",
            "Mouse movement bursts remain independent of the UI and of wheel registrations");
        CheckNativeRouting(ui, marker, check);
        motion.Dispose();
        fresh.Dispose();
        check(motionThread?.Join(TimeSpan.FromSeconds(1)) == true, "The native message loop exits promptly after the last subscription is removed");
        CheckButtonOwnership(marker, check);
        CheckFullscreenRouting(window.Handle, monitor, marker, check);
        samples.Sort();
        Console.WriteLine($"Mouse wheel round trip with UI blocked, 32 events: p95={samples[30]:F2} ms, max={samples[^1]:F2} ms.");
    }

    private static nint FindForegroundWatcherWindow()
    {
        nint window = 0;
        while ((window = Native.FindWindowEx(0, window, null, "WinForge display changes")) != 0)
        {
            Native.GetWindowThreadProcessId(window, out var process);
            if (process == Environment.ProcessId) return window;
        }
        return 0;
    }

    private static void WithBlockedForegroundWatcher(nint window, uint thread, nint marker, Action whileBlocked)
    {
        const int callWindowProc = 4;
        const int testMessage = 0x8000;
        using var blocked = new ManualResetEventSlim();
        using var resume = new ManualResetEvent(false);
        Native.LowLevelMouseProc callback = (code, wParam, data) =>
        {
            // The second field in CWPSTRUCT is the target message's WPARAM.
            if (code == 0 && Marshal.ReadIntPtr(data, IntPtr.Size) == marker)
            {
                blocked.Set();
                WaitForSingleObject(resume.SafeWaitHandle, 3000);
            }
            return Native.CallNextHookEx(0, code, wParam, data);
        };
        var hook = Native.SetWindowsHookEx(callWindowProc, callback, 0, thread);
        if (hook == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        var message = Task.Factory.StartNew(() => Native.SendMessageTimeout(window, testMessage, marker, "", Native.SMTO_ABORTIFHUNG, 4000, out _),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            if (!blocked.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException("The foreground watcher did not receive the test message.");
            whileBlocked();
        }
        finally
        {
            resume.Set();
            message.GetAwaiter().GetResult();
            Native.UnhookWindowsHookEx(hook);
            GC.KeepAlive(callback);
        }
    }

    private static bool Focus(nint window)
    {
        var foreground = Native.GetForegroundWindow();
        var foregroundThread = Native.GetWindowThreadProcessId(foreground, out _);
        var testThread = Native.GetWindowThreadProcessId(window, out _);
        var attached = foregroundThread != 0 && foregroundThread != testThread &&
            AttachThreadInput(testThread, foregroundThread, true);
        try
        {
            BringWindowToTop(window);
            Native.SetForegroundWindow(window);
            return Native.GetForegroundWindow() == window;
        }
        finally
        {
            if (attached) AttachThreadInput(testThread, foregroundThread, false);
        }
    }

    private static void CheckButtonOwnership(nint marker, Action<bool, string> check)
    {
        var ownerReleases = 0;
        var laterReleases = 0;
        void Button(bool down) => Task.Run(() => Send(new Input
        {
            Flags = down ? 0x0080u : 0x0100u, Data = 1, ExtraInfo = marker
        })).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        using var owner = MouseInputHook.Subscribe((message, input) =>
        {
            if (input.dwExtraInfo != marker) return false;
            if (message == Native.WM_XBUTTONUP) ownerReleases++;
            return true;
        }, allowFullscreen: true, Native.WM_XBUTTONDOWN, Native.WM_XBUTTONUP);
        Button(true);
        IDisposable Later() => MouseInputHook.Subscribe((_, input) =>
        {
            if (input.dwExtraInfo != marker) return false;
            laterReleases++;
            return true;
        }, allowFullscreen: true, Native.WM_XBUTTONUP);
        using (Later())
        {
            Button(false);
            check(ownerReleases == 1 && laterReleases == 0, "A newer mouse shortcut cannot steal a paired release");
        }

        Button(true);
        owner.Dispose();
        using (Later())
        {
            Button(false);
            check(ownerReleases == 1 && laterReleases == 0, "A consumed release stays paired after its shortcut is removed");
            using (MouseInputHook.Subscribe((_, input) => input.dwExtraInfo == marker,
                allowFullscreen: true, Native.WM_XBUTTONDOWN))
            {
                Button(true);
                Button(false);
                check(laterReleases == 0, "A press-only shortcut still owns its paired release");
            }
            Button(false);
            check(laterReleases == 1, "An unpaired release follows the normal subscription order");
        }
    }

    private static void CheckFullscreenRouting(nint window, RECT monitor, nint marker, Action<bool, string> check)
    {
        bool ResizeWindow(int divisor) => Native.SetWindowPos(window, 0, monitor.Left, monitor.Top,
            (monitor.Right - monitor.Left) / divisor, (monitor.Bottom - monitor.Top) / divisor, Native.SWP_NOACTIVATE);
        check(ResizeWindow(1) && Focus(window) && FullscreenActivity.IsFullscreen(window),
            "The interactive test window becomes fullscreen and retains focus");

        var desktopCalls = 0;
        var shortcutCalls = 0;
        bool DesktopHandler(int _, MSLLHOOKSTRUCT input)
        {
            if (input.dwExtraInfo == marker) Interlocked.Increment(ref desktopCalls);
            return false;
        }
        using var desktop = MouseInputHook.Subscribe(DesktopHandler, Native.WM_MOUSEWHEEL);
        using var shortcut = MouseInputHook.Subscribe((_, input) =>
        {
            if (input.dwExtraInfo != marker) return false;
            Interlocked.Increment(ref shortcutCalls);
            return true;
        }, allowFullscreen: true, Native.WM_MOUSEWHEEL);
        // A newer desktop subscription would see the same input first outside fullscreen.
        using var newerDesktop = MouseInputHook.Subscribe(DesktopHandler, Native.WM_MOUSEWHEEL);
        check(WaitForWheel((desktopEvents, shortcutEvents) => desktopEvents == 0 && shortcutEvents > 0),
            "Opting in while fullscreen enables a shortcut and keeps desktop observers paused");

        check(ResizeWindow(2) && WaitForWheel((desktopEvents, shortcutEvents) => desktopEvents > 0 && shortcutEvents > 0),
            "A Windows resize event resumes desktop observers before the recovery interval");
        // Subscription updates hold this lock. A fullscreen transition must not
        // stop the message loop that Windows calls for every mouse event.
        var registrationGate = typeof(MouseInputHook).GetField("Gate",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        lock (registrationGate)
        {
            check(ResizeWindow(1) && WaitForWheel((desktopEvents, shortcutEvents) => desktopEvents == 0 && shortcutEvents > 0),
                "Fullscreen routing and mouse delivery continue while subscription updates are locked");
        }

        using var other = new HwndSource(new HwndSourceParameters("WinForge mouse focus fixture")
        {
            WindowStyle = unchecked((int)0x90000000),
            PositionX = monitor.Left,
            PositionY = monitor.Top,
            Width = 300,
            Height = 200
        });
        check(Focus(other.Handle) && WaitForWheel((desktopEvents, shortcutEvents) => desktopEvents > 0 && shortcutEvents > 0),
            "A Windows foreground event resumes desktop observers on a different window of the same thread");
        check(Focus(window) && WaitForWheel((desktopEvents, shortcutEvents) => desktopEvents == 0 && shortcutEvents > 0),
            "Refocusing a fullscreen window pauses desktop observers without waiting for recovery");

        var releases = 0;
        using var pairedButton = MouseInputHook.Subscribe((message, input) =>
        {
            if (input.dwExtraInfo != marker) return false;
            if (message == Native.WM_XBUTTONUP) Interlocked.Increment(ref releases);
            return true;
        }, Native.WM_XBUTTONDOWN, Native.WM_XBUTTONUP);
        check(ResizeWindow(2) && WaitForWheel((desktopEvents, _) => desktopEvents > 0),
            "The desktop button binding is eligible before the fullscreen transition");
        void Button(bool down) => Task.Run(() => Send(new Input { Flags = down ? 0x0080u : 0x0100u, Data = 1, ExtraInfo = marker }))
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Button(true);
        try
        {
            check(ResizeWindow(1) && WaitForWheel((desktopEvents, shortcutEvents) => desktopEvents == 0 && shortcutEvents > 0),
                "Windows changes fullscreen routing while an owned button press is active");
        }
        finally { Button(false); }
        check(Volatile.Read(ref releases) == 1, "A button release still reaches its desktop owner after the fullscreen transition");

        bool WaitForWheel(Func<int, int, bool> received) => Task.Run(() =>
        {
            var elapsed = Stopwatch.StartNew();
            do
            {
                var previousDesktopCalls = Volatile.Read(ref desktopCalls);
                var previousShortcutCalls = Volatile.Read(ref shortcutCalls);
                SendWheel(marker);
                if (received(Volatile.Read(ref desktopCalls) - previousDesktopCalls,
                    Volatile.Read(ref shortcutCalls) - previousShortcutCalls)) return true;
                Thread.Sleep(20);
            } while (elapsed.Elapsed < TimeSpan.FromMilliseconds(750));
            return false;
        }).GetAwaiter().GetResult();
    }

    private static void CheckNativeRouting(Dispatcher ui, nint marker, Action<bool, string> check)
    {
        // The older subscriptions consume our tagged events. This newer hook
        // records exactly which messages cross the native-to-managed boundary.
        var received = new List<int>();
        var mask = Marshal.AllocHGlobal(sizeof(int));
        Native.LowLevelMouseProc record = (code, message, data) =>
        {
            if (Marshal.PtrToStructure<MSLLHOOKSTRUCT>(data).dwExtraInfo == marker)
            {
                received.Add((int)message);
                if (message == Native.WM_MOUSEWHEEL) Marshal.WriteInt32(mask, 1); // Only WM_MOUSEMOVE.
            }
            return Native.CallNextHookEx(0, code, message, data);
        };
        nint hook = 0;
        try
        {
            Marshal.WriteInt32(mask, 1 << (Native.WM_MOUSEWHEEL - Native.WM_MOUSEMOVE));
            hook = MouseInputHook.InstallMouseInputFilter(record, mask);
            if (hook == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            var frame = new DispatcherFrame();
            var burst = Task.Run(() =>
            {
                var move = new Input { X = 1, Flags = 0x2001, ExtraInfo = marker };
                for (var i = 0; i < 256; i++) Send(move);
                SendWheel(marker);
                Send(move);
                SendWheel(marker);
            }).WaitAsync(TimeSpan.FromSeconds(5));
            _ = burst.ContinueWith(_ => ui.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            burst.GetAwaiter().GetResult();
            check(received.SequenceEqual([Native.WM_MOUSEWHEEL, Native.WM_MOUSEMOVE]),
                $"Only subscribed events cross the native filter after a route change (received {string.Join(", ", received)})");
        }
        finally
        {
            if (hook != 0) Native.UnhookWindowsHookEx(hook);
            Marshal.FreeHGlobal(mask);
            GC.KeepAlive(record);
        }
    }

    private static void SendWheel(nint marker) => Send(new Input { Flags = 0x0800, Data = 120, ExtraInfo = marker });

    private static void Send(Input input)
    {
        if (SendInput(1, ref input, Marshal.SizeOf<Input>()) != 1)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Mouse input injection failed on the interactive desktop.");
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(8)] public int X;
        [FieldOffset(16)] public int Data;
        [FieldOffset(20)] public uint Flags;
        [FieldOffset(32)] public nint ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, ref Input input, int size);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint from, uint to, bool attach);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(nint window);

    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(Microsoft.Win32.SafeHandles.SafeWaitHandle handle, uint milliseconds);
}
