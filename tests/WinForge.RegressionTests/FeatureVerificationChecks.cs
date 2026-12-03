using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using WinForge.Core;

namespace WinForge.RegressionTests;

internal static class FeatureVerificationChecks
{
    internal static void Run(string directory, Action<bool, string> check, bool nativeSmoke)
    {
        var extras = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "modules", "WinForge.Modules.Extras.dll"));
        TestKeyboardLayout(extras, check);
        TestMouseSettings(extras, directory, check);
        TestWindowTweaks(extras, directory, check);
        TestWordCorrectionEngine(extras, check);
        TestClassicContextMenu(extras, check);
        TestAppearanceDetailWidth(check);
        TaskbarFeatureChecks.Run(check, nativeSmoke);
        TaskbarCustomizationChecks.Run(directory, check);
        NotificationsPlacementChecks.Run(extras, directory, check, nativeSmoke);
        DisplayBrightnessChecks.Run(extras, check);
        if (!nativeSmoke) return;
        TestScreenCapture(check);
        TestOcr(check);
        TestTilingExclusions(check);
        TestAlwaysOnTop(directory, check);
        TestKeyboardDelivery(extras, check);
    }

    internal static void TestAlwaysOnTop(string directory, Action<bool, string> check)
    {
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "modules", "WinForge.Modules.AlwaysOnTop.dll"));
        var moduleType = assembly.GetType("WinForge.Modules.AlwaysOnTop.AlwaysOnTopModule")!;
        var module = (ITweakModule)Activator.CreateInstance(moduleType)!;
        var context = new FeatureContext(directory);
        context.Settings.Set("border-enabled", false);
        module.Initialize(context);
        var window = new Window
        {
            Title = "WinForge topmost restoration fixture", ShowActivated = false, ShowInTaskbar = false,
            Width = 250, Height = 180, WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000
        };
        var toggle = moduleType.GetMethod("ToggleWindow", BindingFlags.Instance | BindingFlags.NonPublic)!;
        try
        {
            window.Show();
            var handle = new WindowInteropHelper(window).Handle;
            module.Activate();
            toggle.Invoke(module, [handle]);
            check(IsTopmost(handle), "Always On Top sets the real native topmost style on an owned window");
            toggle.Invoke(module, [handle]);
            check(!IsTopmost(handle), "Always On Top toggles an originally normal window back to its original state");
            toggle.Invoke(module, [handle]);
            module.Deactivate();
            check(!IsTopmost(handle), "Disabling Always On Top restores its pinned window's original native style");

            if (!Native.SetWindowPos(handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE))
                throw new InvalidOperationException("Topmost fixture baseline could not be set.");
            module.Activate();
            toggle.Invoke(module, [handle]);
            module.Deactivate();
            check(IsTopmost(handle), "Always On Top preserves a window that was already topmost before WinForge pinned it");
            module.Activate();
            context.Settings.Set("border-enabled", true);
            module.Apply();
            toggle.Invoke(module, [handle]);
            var overlays = (System.Collections.IDictionary)moduleType.GetField("_overlays", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(module)!;
            var overlay = (Window)overlays[handle]!;
            check(overlay.IsVisible, "A native pinned window starts with a visible border");
            var previousLeft = overlay.Left;
            Native.SetWindowPos(handle, IntPtr.Zero, -9700, -9800, 0, 0,
                Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | 0x0004 /* SWP_NOZORDER */);
            PumpUntil(() => Math.Abs(overlay.Left - previousLeft) > 50, TimeSpan.FromSeconds(3), "Pinned border move event");
            check(true, "Windows location events track a pinned window's new position");
            window.Hide();
            PumpUntil(() => !overlay.IsVisible, TimeSpan.FromSeconds(3), "Pinned border hide event");
            window.Show();
            PumpUntil(() => overlay.IsVisible, TimeSpan.FromSeconds(3), "Pinned border show event");
            check(true, "Windows hide and show events control the pinned border's visibility");
            window.WindowState = WindowState.Minimized;
            PumpUntil(() => !overlay.IsVisible, TimeSpan.FromSeconds(3), "Pinned border minimize event");
            window.WindowState = WindowState.Normal;
            PumpUntil(() => overlay.IsVisible, TimeSpan.FromSeconds(3), "Pinned border restore event");
            check(true, "Windows minimize and restore events control the pinned border's visibility");
            window.Close();
            PumpUntil(() => overlays.Count == 0, TimeSpan.FromSeconds(3), "Pinned window destroy event");
            check(!overlay.IsVisible, "Destroying a pinned window closes its border immediately");
            var before = context.Notifications.Count;
            toggle.Invoke(module, [handle]);
            var tracked = (System.Collections.IDictionary)moduleType.GetField("_pinned", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(module)!;
            check(tracked.Count == 0 && context.Notifications.Count == before + 1,
                "Always On Top reports a destroyed target without adding a falsely pinned window");
        }
        finally
        {
            module.Deactivate();
            window.Close();
        }
    }

    private static bool IsTopmost(IntPtr handle) => (Native.GetWindowLongPtr(handle, Native.GWL_EXSTYLE).ToInt64() & 8) != 0;

    internal static void TestWindowTweaks(Assembly extras, string directory, Action<bool, string> check)
    {
        var moduleType = extras.GetType("WinForge.Modules.Extras.WindowTweaksModule")!;
        var handlerType = moduleType.GetNestedType("SystemParametersHandler", BindingFlags.NonPublic)!;
        var fixture = new AnimationSettingsFixture();
        var handler = Delegate.CreateDelegate(handlerType, fixture, nameof(AnimationSettingsFixture.Invoke));
        var constructor = moduleType.GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single();
        var root = @"Software\WinForge\Tests\WindowTweaks." + Guid.NewGuid().ToString("N");
        var prefix = root + @"\";
        var module = (ITweakModule)constructor.Invoke([handler, prefix]);
        var original = (int)moduleType.GetMethod("ReadAnimation", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(module, null)!;
        check(original == 1 && fixture.Calls.Single() == (0x48u, 8u),
            "Animation preference reads pass the native ANIMATIONINFO size in both required fields");
        moduleType.GetMethod("WriteAnimation", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(module, [0]);
        check(fixture.Animation == 0 && fixture.Calls.Last() == (0x49u, 8u),
            "Animation preference writes pass the required native size and the requested setting");

        const string advanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        const string stateKey = @"Software\WinForge\WindowTweaks";
        var context = new FeatureContext(directory);
        module.Initialize(context);
        try
        {
            using var preferences = Registry.CurrentUser.CreateSubKey(prefix + advanced);
            preferences.SetValue("TaskbarAnimations", 1, RegistryValueKind.DWord);
            module.Activate();
            check(fixture.MenuDelay == 0 && !module.IsPersistent,
                "WinForge applies the Windows menu setting via its native API and keeps persistence opt-in");
            context.Settings.Set("keep-when-closed", true);
            context.Settings.Set("menu-delay", 125);
            module.Apply();
            check(module.IsPersistent && fixture.MenuDelay == 125 &&
                  Registry.GetValue(@"HKEY_CURRENT_USER\" + prefix + stateKey, "Original", null) is string,
                "Keeping settings writes the Windows profile and saves an original snapshot before exit");

            var reopened = (ITweakModule)constructor.Invoke([handler, prefix]);
            reopened.Initialize(context);
            reopened.Activate();
            reopened.Deactivate();
            check(fixture.MenuDelay == 450 && (int)preferences.GetValue("TaskbarAnimations")! == 1 &&
                  preferences.GetValue("DisallowShaking") is null && !reopened.IsPersistent &&
                  Registry.GetValue(@"HKEY_CURRENT_USER\" + prefix + stateKey, "Original", null) is null,
                "An explicit disable after reopening restores original profile settings and removes the saved snapshot");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false); }
    }

    private sealed class AnimationSettingsFixture
    {
        public List<(uint Action, uint Parameter)> Calls { get; } = [];
        public int Animation { get; private set; } = 1;
        public int MenuDelay { get; private set; } = 450;

        public bool Invoke(uint action, uint parameter, IntPtr data, uint flags)
        {
            Calls.Add((action, parameter));
            if (action == 0x6A && parameter == 0 && flags == 0 && data != IntPtr.Zero)
            {
                Marshal.WriteInt32(data, MenuDelay);
                return true;
            }
            if (action == 0x6B && flags == 1 && data == IntPtr.Zero)
            {
                MenuDelay = (int)parameter;
                return true;
            }
            if (parameter != 8 || Marshal.ReadInt32(data) != 8) return false;
            if (action == 0x48) Marshal.WriteInt32(data, 4, Animation);
            else if (action == 0x49) Animation = Marshal.ReadInt32(data, 4);
            else return false;
            return true;
        }
    }

    internal static void TestMouseSettings(Assembly extras, string directory, Action<bool, string> check)
    {
        var moduleType = extras.GetType("WinForge.Modules.Extras.MouseTweaksModule")!;
        var handlerType = moduleType.GetNestedType("SystemParametersHandler", BindingFlags.NonPublic)!;
        var constructor = moduleType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        var backend = new MouseSettingsFixture();
        var handler = Delegate.CreateDelegate(handlerType, backend, nameof(MouseSettingsFixture.Invoke));
        var stateKey = @"Software\WinForge\Tests\MouseTweaks." + Guid.NewGuid().ToString("N");
        var module = (ITweakModule)constructor.Invoke([handler, (Func<uint>)(() => backend.DoubleClickTime), stateKey]);
        var context = new FeatureContext(directory);
        context.Settings.Set("keep-when-closed", false);
        module.Initialize(context);
        module.Activate();
        check(backend.DoubleClickTime == 612 && backend.Calls.Select(call => call.Action).SequenceEqual(new[] { 0x03u, 0x68u }),
            "Mouse module opening with unchanged preferences does not call any Windows setters");
        context.Settings.Set("double-click", 400);
        context.Settings.Set("scroll-lines", 7);
        context.Settings.Set("acceleration", true);
        module.Apply();
        check(backend.DoubleClickTime == 400 && backend.WheelLines == 7 && backend.Mouse.SequenceEqual(new[] { 6, 10, 0 }) &&
              backend.Calls.Any(call => call.Action == 0x20 && call.Parameter == 400) &&
              backend.Calls.All(call => call.Flags == 0 && call.Action != 0x21),
            "Mouse tweaks affect the live session without persisting settings, replacing thresholds or swapping mouse buttons");
        var writes = backend.Calls.Count(call => call.Action is 0x04 or 0x20 or 0x69);
        module.Apply();
        check(backend.Calls.Count(call => call.Action is 0x04 or 0x20 or 0x69) == writes,
            "Reapplying mouse preferences does not repeat native writes");
        module.Deactivate();
        check(backend.DoubleClickTime == 612 && backend.WheelLines == 3 && backend.Mouse.SequenceEqual(new[] { 6, 10, 1 }),
            "Disabling mouse tweaks restores its exact captured timing, wheel and acceleration preferences");
        var callsAfterRestore = backend.Calls.Count;
        module.Deactivate();
        check(backend.Calls.Count == callsAfterRestore, "Mouse preference restoration is idempotent");

        module.Activate();
        backend.Invoke(0x69, 5, IntPtr.Zero, 0);
        module.Deactivate();
        check(backend.WheelLines == 5 && backend.DoubleClickTime == 612 && backend.Mouse.SequenceEqual(new[] { 6, 10, 1 }),
            "Closing the module restores its changes and preserves a newer Windows mouse preference");

        var failingBackend = new MouseSettingsFixture { FailRead = true };
        var failingHandler = Delegate.CreateDelegate(handlerType, failingBackend, nameof(MouseSettingsFixture.Invoke));
        var failingModule = (ITweakModule)constructor.Invoke([failingHandler, (Func<uint>)(() => failingBackend.DoubleClickTime), stateKey]);
        failingModule.Initialize(new FeatureContext(directory));
        var failed = false;
        try { failingModule.Activate(); }
        catch (System.ComponentModel.Win32Exception) { failed = true; }
        failingModule.Deactivate();
        check(failed && !failingModule.IsActive && failingBackend.Calls.All(call => call.Action == 0x03),
            "Failed mouse preference capture leaves the module inactive and does not restore invented defaults");

        try
        {
            backend.Invoke(0x69, 3, IntPtr.Zero, 0);
            module.Activate();
            context.Settings.Set("keep-when-closed", true);
            module.Apply();
            check(module.IsPersistent && backend.Calls.Where(call => call.Flags == 1).Select(call => call.Action)
                .SequenceEqual(new[] { 0x04u, 0x69u, 0x20u }), "Opting in writes all three owned mouse preferences to the Windows profile");
            module.Shutdown();
            check(!module.IsActive && backend.WheelLines == 7 && backend.DoubleClickTime == 400 && backend.Mouse[2] == 0,
                "Shutdown retains persistent mouse preferences without keeping the module active");

            var reloaded = (ITweakModule)constructor.Invoke([handler, (Func<uint>)(() => backend.DoubleClickTime), stateKey]);
            reloaded.Initialize(context);
            reloaded.Activate();
            check(backend.Calls.Count(call => call.Flags == 1) == 3, "Reloading persistent mouse preferences keeps the original backup without rewriting Windows");
            backend.Invoke(0x69, 5, IntPtr.Zero, 1);
            reloaded.Deactivate();
            check(backend.DoubleClickTime == 612 && backend.WheelLines == 5 && backend.Mouse.SequenceEqual(new[] { 6, 10, 1 }),
                "Disabling persistent mouse settings after a reload restores the baseline and preserves a newer Windows setting");

            reloaded.Activate();
            context.Settings.Set("keep-when-closed", false);
            reloaded.Apply();
            check(!reloaded.IsPersistent && backend.WheelLines == 7 && backend.Calls.Last(call => call.Action == 0x69).Flags == 0,
                "Turning persistence off removes the profile override and keeps the live session setting");
            reloaded.Deactivate();
            check(backend.WheelLines == 5, "Disabling temporary settings restores the latest Windows profile preference");

            context.Settings.Set("keep-when-closed", true);
            context.Settings.Set("pointer-locator", "Açık");
            reloaded.Activate();
            check(backend.PointerLocator && backend.Calls.Last(call => call.Action == 0x101D).Flags == 1,
                "Mouse locator delegates to native Windows Sonar and persists the preference");
            reloaded.Deactivate();
            check(!backend.PointerLocator, "Disabling Mouse Settings restores the Windows pointer locator preference");
        }
        finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(stateKey, throwOnMissingSubKey: false); }
    }

    private sealed class MouseSettingsFixture
    {
        public List<(uint Action, uint Parameter, uint Flags)> Calls { get; } = [];
        public int[] Mouse { get; private set; } = [6, 10, 1];
        public uint DoubleClickTime { get; private set; } = 612;
        public int WheelLines { get; private set; } = 3;
        public bool PointerLocator { get; private set; }
        public bool FailRead { get; init; }

        public bool Invoke(uint action, uint parameter, IntPtr data, uint flags)
        {
            Calls.Add((action, parameter, flags));
            switch (action)
            {
                case 0x03:
                    if (FailRead) return false;
                    Marshal.Copy(Mouse, 0, data, Mouse.Length);
                    return true;
                case 0x04:
                    Marshal.Copy(data, Mouse, 0, Mouse.Length);
                    return true;
                case 0x68:
                    Marshal.WriteInt32(data, WheelLines);
                    return true;
                case 0x69:
                    WheelLines = checked((int)parameter);
                    return true;
                case 0x20:
                    DoubleClickTime = parameter;
                    return true;
                case 0x101C:
                    Marshal.WriteInt32(data, PointerLocator ? 1 : 0);
                    return true;
                case 0x101D:
                    PointerLocator = data != IntPtr.Zero;
                    return true;
                default:
                    throw new InvalidOperationException($"Unexpected mouse settings API action: {action:X}");
            }
        }
    }

    internal static void TestWindowsOwnedSettings(Assembly extras, string directory, Action<bool, string> check)
    {
        var root = @"Software\WinForge\Tests\NativeSettings." + Guid.NewGuid().ToString("N");
        var registry = Microsoft.Win32.Registry.CurrentUser;
        try
        {
            var states = new Dictionary<uint, bool> { [0x82] = true, [0x90] = true, [0x8E] = true, [0x8C] = true };
            var writes = new List<(uint Action, uint Flags)>();
            var constructor = extras.GetType("WinForge.Modules.Extras.WindowsSnapSettingsModule")!
                .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
            Func<uint, bool> read = action => states[action];
            Action<uint, bool, uint> write = (action, value, flags) => { states[action - 1] = value; writes.Add((action, flags)); };
            var context = new FeatureContext(directory);
            var snap = (ITweakModule)constructor.Invoke([read, write, root]);
            snap.Initialize(context);
            snap.Activate();
            check(snap.IsPersistent && writes.Count == 0, "Windows Snap preserves all native preferences by default");
            context.Settings.Set("dock-moving", "Kapalı");
            snap.Apply();
            check(writes.SequenceEqual(new[] { (0x91u, 1u) }) && !states[0x90], "Windows Snap writes only the requested profile preference");
            var reopened = (ITweakModule)constructor.Invoke([read, write, root]);
            reopened.Initialize(context);
            reopened.Activate();
            check(writes.Count == 1, "Reopening Snap settings does not repeat the profile write");
            reopened.Deactivate();
            check(states[0x90] && writes.Last() == (0x91u, 1u), "Windows Snap restores the exact baseline after reopening WinForge");

            var contextMenuType = extras.GetType("WinForge.Modules.Extras.WindowsContextMenuCommandsModule")!;
            var menu = (ITweakModule)contextMenuType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke([root]);
            var menuContext = new FeatureContext(directory);
            menuContext.Settings.Set("file-items", "Fixture|notepad.exe \"%1\"");
            var menuKey = root + @"\*\shell";
            using (var existing = registry.CreateSubKey(menuKey + @"\WinForge.External")) existing.SetValue(null, "keep");
            menu.Initialize(menuContext);
            menu.Activate();
            using (var command = registry.OpenSubKey(menuKey + @"\WinForge.0\command"))
                check(menu.IsPersistent && command?.GetValue(null) as string == "notepad.exe \"%1\"", "Static File Explorer verb has its original command and can be invoked without WinForge");
            menu.Deactivate();
            using var removed = registry.OpenSubKey(menuKey + @"\WinForge.0");
            using var untouched = registry.OpenSubKey(menuKey + @"\WinForge.External");
            check(removed is null && untouched is not null, "Disabling the Windows verb clears only the registered WinForge commands");
        }
        finally { registry.DeleteSubKeyTree(root, throwOnMissingSubKey: false); }
    }

    private sealed class FeatureContext(string directory) : IModuleContext
    {
        public IModuleSettings Settings { get; } = new ModuleSettings(new Dictionary<string, string>(), () => { });
        public ILogger Log { get; } = new FileLogger(Path.Combine(directory, "feature-verification.log"));
        public IHotkeyService Hotkeys { get; } = new FakeHotkeys();
        public List<string> Notifications { get; } = [];
        public void Notify(string message) => Notifications.Add(message);
    }

    private static void TestKeyboardLayout(Assembly extras, Action<bool, string> check)
    {
        check(Marshal.SizeOf(extras.GetType("WinForge.Modules.Extras.KeyboardInputSender+INPUT")!) == 40,
            "Shared keyboard injection reserves the native x64 INPUT union required by SendInput");
    }

    private static void TestKeyboardDelivery(Assembly extras, Action<bool, string> check)
    {
        var originalForeground = Native.GetForegroundWindow();
        var editor = new TextBox();
        var window = new Window
        {
            Title = "WinForge keyboard delivery fixture", Width = 360, Height = 160,
            Content = editor, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        try
        {
            window.Show();
            var handle = new WindowInteropHelper(window).Handle;
            PumpUntil(() => window.IsLoaded, TimeSpan.FromSeconds(3), "Keyboard fixture load");
            FocusFixture(window, editor, handle);
            PumpUntil(() => Native.GetForegroundWindow() == handle && editor.IsKeyboardFocused,
                TimeSpan.FromSeconds(3), "Keyboard fixture focus");
            const string fixture = "WinForge 12345";
            var accepted = (bool)extras.GetType("WinForge.Modules.Extras.KeyboardManagerModule")!
                .GetMethod("SendText", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [fixture, Array.Empty<int>()])!;
            check(accepted, "Own keyboard engine submits real Unicode input using the Windows INPUT ABI");
            PumpUntil(() => editor.Text == fixture, TimeSpan.FromSeconds(3), "Keyboard Unicode delivery");
            check(editor.Text == fixture, "Own keyboard engine delivers the exact Unicode text to a real fixture editor");
        }
        finally
        {
            window.Close();
            if (originalForeground != IntPtr.Zero && Native.IsWindow(originalForeground)) SetForegroundWindow(originalForeground);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    private static void FocusFixture(Window window, TextBox editor, IntPtr handle)
    {
        var currentThread = GetCurrentThreadId();
        var foregroundThread = Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out _);
        var attached = foregroundThread != 0 && foregroundThread != currentThread &&
                       AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            SetForegroundWindow(handle);
            window.Activate();
            editor.Focus();
            System.Windows.Input.Keyboard.Focus(editor);
        }
        finally { if (attached) AttachThreadInput(currentThread, foregroundThread, false); }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint firstThread, uint secondThread, bool attach);

    private static void TestScreenCapture(Action<bool, string> check)
    {
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "modules", "WinForge.Modules.TextGrabber.dll"));
        var capture = assembly.GetType("WinForge.Modules.TextGrabber.ScreenCapture")!.GetMethod("Capture")!;
        var pixels = ((byte[] Pixels, int Width, int Height))capture.Invoke(null, [0, 0, 32, 24])!;
        check(pixels.Width == 32 && pixels.Height == 24 && pixels.Pixels.Length == 32 * 24 * 4,
            "Screen capture reads every scanline from a detached GDI bitmap");
        try
        {
            capture.Invoke(null, [0, 0, int.MaxValue, int.MaxValue]);
            check(false, "Screen capture rejects an overflowing allocation before requesting GDI resources");
        }
        catch (TargetInvocationException exception) when (exception.InnerException is ArgumentException)
        {
            check(true, "Screen capture rejects an overflowing allocation before requesting GDI resources");
        }
    }

    private static void TestOcr(Action<bool, string> check)
    {
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, 4000, 500));
            drawing.DrawText(new FormattedText("WinForge 12345", CultureInfo.GetCultureInfo("en-US"),
                FlowDirection.LeftToRight, new Typeface("Arial"), 110, Brushes.Black, 1), new Point(120, 100));
        }
        var bitmap = new RenderTargetBitmap(4000, 500, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new byte[4000 * 500 * 4];
        bitmap.CopyPixels(pixels, 4000 * 4, 0);
        for (var index = 3; index < pixels.Length; index += 4) pixels[index] = 0;
        var screenStyleImage = BitmapSource.Create(4000, 500, 96, 96, PixelFormats.Bgra32, null, pixels, 4000 * 4);
        var task = OcrRecognitionService.RecognizeAsync(screenStyleImage);
        PumpUntil(() => task.IsCompleted, TimeSpan.FromSeconds(15), "Local OCR recognition");
        var text = task.GetAwaiter().GetResult();
        check(text.Contains("WinForge", StringComparison.OrdinalIgnoreCase) && text.Contains("12345", StringComparison.Ordinal),
            "Windows OCR recognizes a 4000-pixel-wide fixture with GDI-style zero alpha after bounded scaling");
    }

    private static void TestTilingExclusions(Action<bool, string> check)
    {
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "modules", "WinForge.Modules.Tiling.dll"));
        var moduleType = assembly.GetType("WinForge.Modules.Tiling.TilingModule")!;
        var module = Activator.CreateInstance(moduleType)!;
        moduleType.GetField("_noMinimize", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(module, true);
        var window = new Window
        {
            Title = "WinForge tiling exclusion fixture", ShowActivated = false, ShowInTaskbar = false,
            Width = 200, Height = 160, WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000
        };
        try
        {
            window.Show();
            window.WindowState = WindowState.Minimized;
            var handle = new WindowInteropHelper(window).Handle;
            PumpUntil(() => Native.IsIconic(handle), TimeSpan.FromSeconds(3), "Excluded window minimization");
            object[] parameters = [handle, IntPtr.Zero, new RECT()];
            var eligible = (bool)moduleType.GetMethod("TryTileable", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(module, parameters)!;
            check(!eligible && Native.IsIconic(handle),
                "Tiling checks process exclusions before restoring minimized windows, leaving WinForge's own windows minimized");
        }
        finally { window.Close(); }
    }

    private static void PumpUntil(Func<bool> condition, TimeSpan timeout, string operation)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.Elapsed >= timeout) throw new TimeoutException(operation);
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
    }

    internal static void TestWordCorrectionEngine(Assembly extras, Action<bool, string> check)
    {
        var spellEngineType = extras.GetType("WinForge.Modules.Extras.SpellEngine")!;
        var instanceProp = spellEngineType.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public)!;
        var engine = instanceProp.GetValue(null)!;
        var isAvailableProp = spellEngineType.GetProperty("IsAvailable", BindingFlags.Instance | BindingFlags.Public)!;
        var isAvailable = (bool)isAvailableProp.GetValue(engine)!;
        check(isAvailable, "Native spell engine is available and independent of Windows COM or language packs");

        var isCorrectMethod = spellEngineType.GetMethod("IsCorrect", BindingFlags.Instance | BindingFlags.Public)!;
        var findCorrectionMethod = spellEngineType.GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .First(m => m.Name == "FindCorrection" && m.GetParameters().Length == 8);

        // Real-world typing checks
        var realWorldTypos = new (string Input, string Expected)[]
        {
            ("tamma", "tamam"),
            ("ncak", "ancak"),
            ("düzetlemdi", "düzeltmedi"),
            ("melela", "mesela"),
            ("birsürü", "bir sürü")
        };
        foreach (var (input, expected) in realWorldTypos)
        {
            var isCorrect = (bool)isCorrectMethod.Invoke(engine, [input, "tr-TR"])!;
            var correction = (string?)findCorrectionMethod.Invoke(engine, [input, "tr-TR", null, true, true, true, true, null]);
            check(!isCorrect && correction == expected, $"Real-world typo '{input}' is corrected to '{expected}'");
        }
        foreach (var (input, expected) in new[]
                 {
                     ("dahaa", "daha"),
                     ("yaaa", "ya"),
                     ("tatlımmm", "tatlım")
                 })
        {
            var correction = (string?)findCorrectionMethod.Invoke(engine,
                [input, "tr-TR", null, true, true, true, false, null]);
            check(correction == expected,
                $"High-confidence repeated-character typo '{input}' collapses to '{expected}'");
        }
        check(findCorrectionMethod.Invoke(engine, ["kooperatif", "tr-TR", null, true, true, true, false, null]) is null,
            "Valid Turkish spelling with a legitimate repeated character is preserved");
        check(findCorrectionMethod.Invoke(engine, ["alla", "tr-TR", "ya", true, true, true, false, null]) is null,
            "An internal double letter is not collapsed into a different valid word");
        check((bool)isCorrectMethod.Invoke(engine, ["düzeltmedi", "tr-TR"])!, "Valid conjugated verb 'düzeltmedi' is recognized as correct");

        // Turkish common typos
        var trTypos = new (string Typo, string Expected)[]
        {
            ("herkez", "herkes"),
            ("yanlız", "yalnız"),
            ("yalnış", "yanlış"),
            ("orjinal", "orijinal"),
            ("kiprik", "kirpik"),
            ("süpriz", "sürpriz"),
            ("traş", "tıraş"),
            ("şarz", "şarj"),
            ("egsoz", "egzoz"),
            ("gidicektin", "gidecektin"),
            ("birşey", "bir şey"),
            ("herşey", "her şey"),
            ("tabiki", "tabii ki"),
            ("saol", "sağol")
        };
        foreach (var (typo, expected) in trTypos)
        {
            var isCorrect = (bool)isCorrectMethod.Invoke(engine, [typo, "tr-TR"])!;
            var correction = (string?)findCorrectionMethod.Invoke(engine, [typo, "tr-TR", null, true, true, true, true, null]);
            check(!isCorrect && correction == expected, $"Turkish typo '{typo}' is corrected to '{expected}'");
        }

        // Turkish de-asciification
        var trDeasciify = new (string Ascii, string Expected)[]
        {
            ("calisiyorum", "çalışıyorum"),
            ("tesekkurler", "teşekkürler"),
            ("gorusuruz", "görüşürüz"),
            ("ogrenci", "öğrenci"),
            ("hoscakal", "hoşça kal"),
            ("gunaydin", "günaydın")
        };
        foreach (var (ascii, expected) in trDeasciify)
        {
            var correction = (string?)findCorrectionMethod.Invoke(engine, [ascii, "tr-TR", null, true, true, true, true, null]);
            check(correction == expected, $"Turkish de-asciifier converts '{ascii}' to '{expected}'");
        }

        // English common typos & contractions
        var enTypos = new (string Typo, string Expected)[]
        {
            ("teh", "the"),
            ("dont", "don't"),
            ("cant", "can't"),
            ("recieve", "receive"),
            ("seperate", "separate"),
            ("definately", "definitely")
        };
        foreach (var (typo, expected) in enTypos)
        {
            var isCorrect = (bool)isCorrectMethod.Invoke(engine, [typo, "en-US"])!;
            var correction = (string?)findCorrectionMethod.Invoke(engine, [typo, "en-US", null, true, true, true, true, null]);
            check(!isCorrect && correction == expected, $"English typo '{typo}' is corrected to '{expected}'");
        }

        // Correct words (should not be marked incorrect)
        var correctWords = new (string Word, string Tag)[]
        {
            ("kitap", "tr-TR"),
            ("bilgisayar", "tr-TR"),
            ("kitaplar", "tr-TR"),
            ("evde", "tr-TR"),
            ("computer", "en-US"),
            ("definitely", "en-US"),
            ("playing", "en-US")
        };
        foreach (var (word, tag) in correctWords)
        {
            var isCorrect = (bool)isCorrectMethod.Invoke(engine, [word, tag])!;
            check(isCorrect, $"Valid word '{word}' ({tag}) is recognized as correct");
        }

        // Case preservation
        var autoCorrectModuleType = extras.GetType("WinForge.Modules.Extras.AutoCorrectModule")!;
        var matchCaseMethod = autoCorrectModuleType.GetMethod("MatchCase", BindingFlags.Static | BindingFlags.NonPublic)!;
        var trCulture = CultureInfo.GetCultureInfo("tr-TR");
        var allCaps = (string)matchCaseMethod.Invoke(null, ["HERKEZ", "herkes", trCulture])!;
        var titleCase = (string)matchCaseMethod.Invoke(null, ["Herkez", "herkes", trCulture])!;
        var lowerCase = (string)matchCaseMethod.Invoke(null, ["herkez", "herkes", trCulture])!;
        check(allCaps == "HERKES" && titleCase == "Herkes" && lowerCase == "herkes", "Case matching handles uppercase, titlecase, and lowercase with culture sensitivity");

        // Context analysis tests (Bigram disambiguation & collocation typo fix)
        var contextModelType = extras.GetType("WinForge.Modules.Extras.SpellContextModel")!;
        var tryFindContextMethod = contextModelType.GetMethod("TryFindContextCorrection", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        var contextFixTr = (string?)tryFindContextMethod.Invoke(null, ["her", "ver", "tr-TR"]);
        check(contextFixTr == "yer", "Context model correctly disambiguates collocation typo 'her ver' -> 'her yer'");
        var contextFixEn = (string?)tryFindContextMethod.Invoke(null, ["in", "teh", "en-US"]);
        check(contextFixEn == "the", "Context model correctly fixes English collocation typo 'in teh' -> 'in the'");

        var fullContextCorrection = (string?)findCorrectionMethod.Invoke(engine, ["ver", "tr-TR", "her", true, true, true, true, null]);
        check(fullContextCorrection == "yer", "SpellEngine resolves context correction when previous word is provided");

        // Personalized frequency & adaptive learning tests
        var trackerType = extras.GetType("WinForge.Modules.Extras.UserFrequencyTracker")!;
        var trackerPath = Path.Combine(Path.GetTempPath(), "WinForge.Tests", $"frequency-{Guid.NewGuid():N}.json");
        var tracker = Activator.CreateInstance(trackerType, [trackerPath])!;
        var recordWordMethod = trackerType.GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Single(method => method.Name == "RecordWord" && method.GetParameters().Length == 2);
        var isLearnedMethod = trackerType.GetMethod("IsLearned", BindingFlags.Instance | BindingFlags.Public)!;
        var clearMethod = trackerType.GetMethod("Clear", BindingFlags.Instance | BindingFlags.Public)!;

        clearMethod.Invoke(tracker, null);
        const string customJargon = "AntigravityCore";
        for (var index = 0; index < 10; index++) recordWordMethod.Invoke(tracker, [customJargon, false]);
        check(!(bool)isLearnedMethod.Invoke(tracker, [customJargon])!,
            "Repeatedly typed unknown words are not silently added as correct vocabulary");
        trackerType.GetMethod("LearnWord", BindingFlags.Instance | BindingFlags.Public)!.Invoke(tracker, [customJargon]);
        check((bool)isLearnedMethod.Invoke(tracker, [customJargon])!, "Explicitly accepted words can be added to the personal dictionary");
        clearMethod.Invoke(tracker, null);

        // Module descriptor check
        var module = (ITweakModule)Activator.CreateInstance(autoCorrectModuleType)!;
        check(module.Id == "auto-correct", "AutoCorrectModule ID is 'auto-correct'");
        check(module.Settings.Any(s => s.Key == "undo-on-backspace"), "AutoCorrectModule exposes undo-on-backspace toggle");
        check(module.Settings.Any(s => s.Key == "context-analysis"), "AutoCorrectModule exposes context-analysis toggle");
        check(module.Settings.Any(s => s.Key == "suggestion-strip"), "AutoCorrectModule exposes a selectable suggestion-strip toggle");
        check(module.Settings.Any(s => s.Key == "personalized-frequency" && s.Description!.Contains("birlikte", StringComparison.OrdinalIgnoreCase)),
            "AutoCorrectModule explains personalized word and phrase ranking");
        check(module.Settings.Any(s => s.Key == "personal-dictionary" && s.Kind == SettingKind.Text),
            "AutoCorrectModule exposes a personal dictionary setting for explicit vocabulary");
        check(module.Settings.Any(s => s.Key == "deasciify-turkish"), "AutoCorrectModule exposes deasciify-turkish toggle");
        check(module.Settings.Any(s => s.Key == "text-expansions"), "AutoCorrectModule exposes text-expansions toggle");
        AutoCorrectQualityChecks.Run(extras, check);
    }

    private static void TestClassicContextMenu(Assembly extras, Action<bool, string> check)
    {
        var moduleType = extras.GetType("WinForge.Modules.Extras.ClassicContextMenuModule")!;
        var module = (ITweakModule)Activator.CreateInstance(moduleType)!;
        check(module.Id == "classic-context-menu", "ClassicContextMenuModule ID is 'classic-context-menu'");
        check(module.IsPersistent, "ClassicContextMenuModule is marked as persistent so it is not reverted on app exit");
        check(module.Settings.Any(s => s.Key == "auto-restart" && s.Kind == SettingKind.Toggle), "ClassicContextMenuModule exposes auto-restart toggle setting");
        check(module.Settings.Any(s => s.Key == "restart-explorer" && s.Kind == SettingKind.Action && s.Execute != null), "ClassicContextMenuModule exposes restart-explorer action setting");
    }

    private static void TestAppearanceDetailWidth(Action<bool, string> check)
    {
        var initial = WinForge.App.Appearance.DetailWidth;
        try
        {
            WinForge.App.Appearance.SetDetailWidth(520.5);
            check(Math.Abs(WinForge.App.Appearance.DetailWidth - 520.5) < 0.1, "Appearance sets and remembers detail panel width");
            WinForge.App.Appearance.Load();
            check(Math.Abs(WinForge.App.Appearance.DetailWidth - 520.5) < 0.1, "Appearance loads persisted detail panel width from disk");
        }
        finally
        {
            WinForge.App.Appearance.SetDetailWidth(initial);
        }
    }
}
