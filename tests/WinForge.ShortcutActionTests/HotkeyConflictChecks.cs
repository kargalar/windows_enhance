using WinForge.Core;
using System.Windows.Threading;

internal static class HotkeyConflictChecks
{
    internal static int Run()
    {
        using var hotkeys = new HotkeyService();
        var media = new ModuleHotkeyService(hotkeys, "Medya Kısayolları");
        var windows = new ModuleHotkeyService(hotkeys, "Pencere Kısayolları");
        const uint modifiers = HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift;
        uint key = 0;
        IDisposable? binding = null;
        for (uint candidate = 0x82; candidate <= 0x87 && binding is null; candidate++)
        {
            try
            {
                binding = media.Register(modifiers, candidate, () => { }, "Oynat/duraklat");
                key = candidate;
            }
            catch (InvalidOperationException) { }
        }
        if (binding is null) throw new Exception("No free key for native hotkey conflict checks.");
        using (binding)
        {
            var conflict = Failure(() => windows.Register(modifiers, key, () => { }));
            Require(conflict.Contains("Medya Kısayolları → Oynat/duraklat") && conflict.Contains("Ctrl+Alt+Shift+F"),
                "Internal conflict includes owning module, rule and key.");
            Require(Failure(() => windows.Register(modifiers | HotkeyModifiers.NoRepeat, key, () => { })) == conflict,
                "NoRepeat does not hide the internal owner.");
            using (hotkeys.Suspend())
                Require(Failure(() => windows.Register(modifiers, key, () => { })) == conflict,
                    "Capture suspension retains ownership information.");
            using var otherApp = new HotkeyService();
            var triggered = 0;
            using var external = otherApp.Register(modifiers, key, () => triggered++);
            Require(otherApp.ProcessFallback(Native.WM_KEYDOWN, key, modifiers), "External conflict uses a consuming keyboard fallback.");
            Require(otherApp.ProcessFallback(Native.WM_KEYDOWN, key, modifiers), "Held fallback key repeats are consumed.");
            Drain();
            Require(triggered == 1, "Fallback executes once per physical press.");
            Require(otherApp.ProcessFallback(Native.WM_KEYUP, key, 0), "Release is consumed even after modifiers are released.");
            Require(!otherApp.ProcessFallback(Native.WM_KEYDOWN, key, 0), "Unrelated chords pass through.");
            using (otherApp.Suspend())
                Require(!otherApp.ProcessFallback(Native.WM_KEYDOWN, key, modifiers), "Recording suspends fallback capture.");
            Require(otherApp.ProcessFallback(Native.WM_SYSKEYDOWN, key, modifiers), "Resume restores fallback while another app still owns the key.");
            Drain();
            Require(triggered == 2, "Resumed fallback executes.");
            otherApp.ProcessFallback(Native.WM_SYSKEYUP, key, 0);
            Require(otherApp.ProcessFallback(Native.WM_KEYDOWN, key, modifiers), "Matching press queues an action before capture starts.");
            using (otherApp.Suspend())
                Require(otherApp.ProcessFallback(Native.WM_KEYUP, key, 0), "Capture suspension still consumes the paired key-up.");
            Drain();
            Require(triggered == 2, "An action queued before capture does not run after capture ends.");
            Require(Failure(() => otherApp.Register(modifiers, key, () => { })).Contains("WinForge içinde"),
                "Fallback registrations still reject internal duplicates.");
            external.Dispose();
            Require(!otherApp.ProcessFallback(Native.WM_KEYDOWN, key, modifiers), "Disposed fallback stops intercepting.");
        }
        using var replacement = windows.Register(modifiers, key, () => { });
        Require(Failure(() => media.Register(modifiers, key, () => { })).Contains("Pencere Kısayolları"),
            "Disposing a registration clears its previous owner.");
        using var desktop = hotkeys.Register(HotkeyModifiers.Alt | HotkeyModifiers.Win, 0x44, () => { });
        var clipboardOpened = 0;
        using var clipboard = hotkeys.Register(HotkeyModifiers.Win, 'V', () => clipboardOpened++);
        Require(!hotkeys.ProcessFallback(Native.WM_KEYDOWN, 'V', HotkeyModifiers.Control), "Clipboard history leaves Ctrl+V alone.");
        Require(hotkeys.ProcessFallback(Native.WM_KEYDOWN, 'V', HotkeyModifiers.Win), "Win+V is intercepted regardless of the system history setting.");
        Require(hotkeys.ProcessFallback(Native.WM_KEYDOWN, 'V', HotkeyModifiers.Win), "A held Win+V does not toggle the panel again.");
        Require(hotkeys.ProcessFallback(Native.WM_KEYUP, 'V', 0), "The consumed chord's key-up is intercepted too.");
        Drain();
        Require(clipboardOpened == 1, "Only one clipboard history action is dispatched.");
        clipboard.Dispose();
        Require(!hotkeys.ProcessFallback(Native.WM_KEYDOWN, 'V', HotkeyModifiers.Win), "Disabling Clipboard History releases Win+V.");
        const uint escape = 0x1B;
        foreach (var (escapeModifier, message, release) in new[]
        {
            (HotkeyModifiers.Control, Native.WM_KEYDOWN, Native.WM_KEYUP),
            (HotkeyModifiers.Alt, Native.WM_SYSKEYDOWN, Native.WM_SYSKEYUP)
        })
        {
            var triggered = 0;
            using var systemShortcut = hotkeys.Register(escapeModifier, escape, () => triggered++);
            Require(!hotkeys.ProcessFallback(message, escape, escapeModifier | HotkeyModifiers.Shift), "Extra modifiers keep their Escape behavior.");
            Require(hotkeys.ProcessFallback(message, escape, escapeModifier), "Mapped Escape chord uses the consuming hook.");
            Require(hotkeys.ProcessFallback(message, escape, escapeModifier), "Holding Escape consumes repeats.");
            Require(hotkeys.ProcessFallback(release, escape, 0), "Escape release is consumed after the modifier is released.");
            Drain();
            Require(triggered == 1, "Each Escape chord opens its app once per press.");
            systemShortcut.Dispose();
            Require(!hotkeys.ProcessFallback(message, escape, escapeModifier), "The Escape chord passes through when unassigned.");
        }
        foreach (var volumeKey in new[] { 0xADu, 0xAEu, 0xAFu })
        {
            var triggered = 0;
            using var volume = hotkeys.Register(0, volumeKey, () => triggered++);
            Require(hotkeys.ProcessFallback(Native.WM_KEYDOWN, volumeKey, 0), "A volume shortcut is available to the keyboard hook chain.");
            Require(hotkeys.ProcessFallback(Native.WM_KEYDOWN, volumeKey, 0), "Holding a volume shortcut consumes repeated presses.");
            Require(hotkeys.ProcessFallback(Native.WM_KEYUP, volumeKey, 0), "A mapped volume release is consumed.");
            Drain();
            Require(triggered == 1, "A volume shortcut triggers once for each press.");
            volume.Dispose();
            Require(!hotkeys.ProcessFallback(Native.WM_KEYDOWN, volumeKey, 0), "An unassigned volume key reaches the volume handler.");
        }
        var bluetoothPress = new KBDLLHOOKSTRUCT { vkCode = 0xAF, flags = 0x11 };
        Require(HotkeyService.CanTriggerShortcut(bluetoothPress), "Windows-translated Bluetooth volume presses trigger shortcuts.");
        bluetoothPress.flags = 0x91;
        Require(HotkeyService.CanTriggerShortcut(bluetoothPress), "Windows-translated Bluetooth volume releases remain paired.");
        bluetoothPress.dwExtraInfo = (UIntPtr)HotkeyService.GeneratedVolumeKeyMarker;
        Require(!HotkeyService.CanTriggerShortcut(bluetoothPress), "WinForge-generated volume events do not retrigger shortcuts.");
        bluetoothPress.dwExtraInfo = UIntPtr.Zero;
        bluetoothPress.flags = 0x13;
        Require(!HotkeyService.CanTriggerShortcut(bluetoothPress), "Lower-integrity injections do not trigger volume shortcuts.");
        bluetoothPress.flags = 0x11;
        bluetoothPress.scanCode = 0x30;
        Require(!HotkeyService.CanTriggerShortcut(bluetoothPress), "Injected volume events with scan codes are ignored.");
        bluetoothPress.scanCode = 0;
        bluetoothPress.vkCode = 0x53;
        Require(!HotkeyService.CanTriggerShortcut(bluetoothPress), "Other injected keys do not trigger shortcuts.");
        return 57;
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static string Failure(Func<IDisposable> register)
    {
        try { using var unexpected = register(); }
        catch (InvalidOperationException error) { return error.Message; }
        throw new Exception("Expected a hotkey conflict.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
