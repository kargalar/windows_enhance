using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using WinForge.Core;
using static WinForge.Modules.Extras.KeyboardInputSender;

namespace WinForge.Modules.Extras;

internal readonly record struct ActionShortcut(uint Modifiers, int Key, string Mouse)
{
    internal static ActionShortcut Parse(string text)
    {
        var parts = text.Trim().Split('+', StringSplitOptions.TrimEntries);
        var mouse = parts[^1].ToLowerInvariant() switch { "xbutton1" or "mousexbutton1" => "mousex1", "xbutton2" or "mousexbutton2" => "mousex2", var name => name };
        if (mouse is not ("mouseleft" or "mouseright" or "mousemiddle" or "mousex1" or "mousex2" or "wheelup" or "wheeldown"))
        {
            var key = AutomationCommands.ParseShortcut(text);
            return new(key.Modifiers, key.Key, "");
        }
        var parsed = AutomationCommands.ParseShortcut(string.Join('+', parts[..^1].Append("Space")));
        if (parsed.Modifiers == 0 && mouse is not ("mousex1" or "mousex2")) throw new FormatException("Fare kısayoluna Ctrl, Alt, Shift veya Win ekleyin.");
        return new(parsed.Modifiers, 0, mouse);
    }
}

internal static class ActionInput
{
    internal static bool Down(int key) => (Native.GetAsyncKeyState(key) & 0x8000) != 0;
    internal static uint Modifiers => (Down(0x11) ? 2u : 0) | (Down(0x12) ? 1u : 0) | (Down(0x10) ? 4u : 0) | (Down(0x5B) || Down(0x5C) ? 8u : 0);
    internal static INPUT Key(ushort key, uint flags = 0, ushort scan = 0) => new() { Type = 1, Union = new InputUnion { Keyboard = new() { VirtualKey = key, ScanCode = scan, Flags = flags } } };
    internal static void Send(INPUT[] inputs)
    {
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) == inputs.Length) return;
        var releases = inputs.Where(i => (i.Union.Keyboard.Flags & 2) != 0).ToArray();
        SendInput((uint)releases.Length, releases, Marshal.SizeOf<INPUT>());
        throw new InvalidOperationException("Girdi gönderilemedi. Hedef uygulama yönetici olarak çalışıyorsa WinForge'u da yönetici olarak çalıştırın.");
    }
    internal static void Chord(params ushort[] keys) => Send(keys.Select(k => Key(k, k is >= 0x21 and <= 0x28 ? 1u : 0)).Concat(keys.Reverse().Select(k => Key(k, k is >= 0x21 and <= 0x28 ? 3u : 2u))).ToArray());
    internal static INPUT[] DesktopChord(ushort arrow, IReadOnlyCollection<ushort> held)
    {
        // Keep the physical Windows key down so repeated clicks can switch desktops.
        ushort[] unwanted = held.Where(k => k is 0xA0 or 0xA1 or 0xA4 or 0xA5).ToArray();
        ushort[] required = [.. held.Any(k => k is 0xA2 or 0xA3) ? Array.Empty<ushort>() : new ushort[] { 0xA2 },
            .. held.Any(k => k is 0x5B or 0x5C) ? Array.Empty<ushort>() : new ushort[] { 0x5B }];
        return [.. unwanted.Select(k => Key(k, 2)), .. required.Select(k => Key(k)),
            Key(arrow, 1), Key(arrow, 3), .. required.Reverse().Select(k => Key(k, 2)),
            .. unwanted.Select(k => Key(k))];
    }
    internal static void SwitchDesktop(ushort arrow) => Send(DesktopChord(arrow,
        new ushort[] { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C }.Where(k => Down(k)).ToArray()));
    internal static void Text(string text) => Send(text.SelectMany(c => new[] { Key(0, 4, c), Key(0, 6, c) }).ToArray());
}

/// <summary>One mouse hook for all action modules; matching presses and releases are consumed together.</summary>
internal static class ActionMouseBindings
{
    private static readonly object Gate = new();
    private static volatile ImmutableDictionary<ActionShortcut, Lease> _bindings = ImmutableDictionary<ActionShortcut, Lease>.Empty;
    private static IDisposable? _hook;

    internal static IDisposable Register(ActionShortcut shortcut, Action action)
    {
        var binding = new Lease(shortcut, action, Dispatcher.CurrentDispatcher);
        lock (Gate)
        {
            if (_bindings.ContainsKey(shortcut)) throw new InvalidOperationException("Fare kısayolu başka bir modülde kullanılıyor.");
            // MouseInputHook owns releases for consumed presses, even after the binding is removed.
            _hook ??= MouseInputHook.Subscribe(Handle, allowFullscreen: true, Native.WM_LBUTTONDOWN,
                Native.WM_RBUTTONDOWN, Native.WM_MBUTTONDOWN, Native.WM_XBUTTONDOWN, Native.WM_MOUSEWHEEL);
            _bindings = _bindings.Add(shortcut, binding);
        }
        return binding;
    }

    private sealed class Lease(ActionShortcut shortcut, Action action, Dispatcher dispatcher) : IDisposable
    {
        private volatile bool _disposed;

        internal bool TryQueue()
        {
            if (_disposed) return false;
            dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_disposed && !HotkeyService.IsCapturing) action();
            }));
            return true;
        }

        public void Dispose()
        {
            lock (Gate)
            {
                if (_disposed) return;
                _disposed = true;
                _bindings = _bindings.Remove(shortcut);
                if (!_bindings.IsEmpty) return;
                _hook?.Dispose();
                _hook = null;
            }
        }
    }

    private static bool Handle(int message, MSLLHOOKSTRUCT input) =>
        (input.flags & 1) == 0 && ProcessInput(message, input, ActionInput.Modifiers);

    internal static bool ProcessInput(int message, MSLLHOOKSTRUCT input, uint modifiers)
    {
        if ((input.flags & 1) != 0 || HotkeyService.IsCapturing) return false;
        var mouse = message switch
        {
            Native.WM_LBUTTONDOWN => "mouseleft",
            Native.WM_RBUTTONDOWN => "mouseright",
            Native.WM_MBUTTONDOWN => "mousemiddle",
            Native.WM_XBUTTONDOWN when input.mouseData >> 16 == 1 => "mousex1",
            Native.WM_XBUTTONDOWN when input.mouseData >> 16 == 2 => "mousex2",
            Native.WM_MOUSEWHEEL when (short)(input.mouseData >> 16) > 0 => "wheelup",
            Native.WM_MOUSEWHEEL when (short)(input.mouseData >> 16) < 0 => "wheeldown",
            _ => ""
        };
        return mouse.Length != 0 && _bindings.TryGetValue(new(modifiers, 0, mouse), out var binding) && binding.TryQueue();
    }
}
