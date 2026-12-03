using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Threading;

namespace WinForge.Core;

/// <summary>Records physical input before Explorer or Windows can execute it.</summary>
public sealed class ShortcutRecorder : IDisposable
{
    private static readonly uint[] ModifierKeys = [0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C];
    private readonly Action<string> _recorded;
    private readonly HashSet<uint> _modifiers = [];
    private readonly HashSet<uint> _consumedKeys = [];
    private readonly object _stateGate = new();
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private KeyboardHookThread? _keyboard;
    private IDisposable? _mouse;
    private bool _completed;
    private volatile bool _disposed;

    public ShortcutRecorder(Action<string> recorded, bool allowMouse = true, bool allowWheel = true)
        : this(recorded, allowMouse, allowWheel, installHooks: true) { }

    internal ShortcutRecorder(Action<string> recorded, bool allowMouse, bool allowWheel, bool installHooks)
    {
        _recorded = recorded;
        if (!installHooks) return;
        foreach (var key in ModifierKeys)
            if ((Native.GetAsyncKeyState((int)key) & 0x8000) != 0) _modifiers.Add(key);
        try
        {
            _keyboard = new KeyboardHookThread(Keyboard);
            int[] messages = (allowMouse, allowWheel) switch
            {
                (true, true) => [Native.WM_XBUTTONDOWN, Native.WM_MOUSEWHEEL],
                (true, false) => [Native.WM_XBUTTONDOWN],
                (false, true) => [Native.WM_MOUSEWHEEL],
                _ => []
            };
            if (messages.Length != 0) _mouse = MouseInputHook.Subscribe(Mouse, allowFullscreen: true, messages);
        }
        catch { Dispose(); throw; }
    }

    private IntPtr Keyboard(int code, IntPtr message, IntPtr data)
    {
        if (code == 0 && ProcessKey(message.ToInt32(), Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(data))) return new IntPtr(1);
        return Native.CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    internal bool ProcessKey(int message, KBDLLHOOKSTRUCT input)
    {
        if (!HotkeyService.CanTriggerShortcut(input)) return false;
        var key = input.vkCode;
        var isModifier = key is 0x10 or 0x11 or 0x12 or (>= 0xA0 and <= 0xA5) or 0x5B or 0x5C;
        lock (_stateGate)
        {
            if (message is Native.WM_KEYUP or Native.WM_SYSKEYUP)
            {
                if (isModifier) _modifiers.Remove(key);
                var consumed = _consumedKeys.Remove(key);
                if (_disposed && _consumedKeys.Count == 0) StopKeyboard();
                return consumed;
            }
            if (message is not (Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN)) return false;
            if (_consumedKeys.Contains(key)) return true;
            if (_disposed || _completed) return false;
            if (isModifier)
            {
                // A modifier already down when recording began belongs to the previous input target.
                if (!_modifiers.Add(key)) return false;
                _consumedKeys.Add(key);
                return true;
            }
            var name = KeyInterop.KeyFromVirtualKey((int)key);
            if (name is Key.None or Key.System or Key.ImeProcessed or Key.DeadCharProcessed) return false;
            _consumedKeys.Add(key);
            Complete(name.ToString());
            return true;
        }
    }

    internal bool Mouse(int kind, MSLLHOOKSTRUCT info)
    {
        if (_disposed || (info.flags & 1) != 0) return false;
        var data = (short)(info.mouseData >> 16);
        var key = kind switch
        {
            Native.WM_XBUTTONDOWN when data == 1 => "MouseX1",
            Native.WM_XBUTTONDOWN when data == 2 => "MouseX2",
            Native.WM_MOUSEWHEEL when data > 0 => "WheelUp",
            Native.WM_MOUSEWHEEL when data < 0 => "WheelDown",
            _ => null
        };
        if (key is null) return false;
        lock (_stateGate)
        {
            if (_disposed || _completed) return false;
            Complete(key);
            return true;
        }
    }

    private void Complete(string key)
    {
        _completed = true;
        var parts = new List<string>();
        if (_modifiers.Overlaps([0x11u, 0xA2u, 0xA3u])) parts.Add("Ctrl");
        if (_modifiers.Overlaps([0x12u, 0xA4u, 0xA5u])) parts.Add("Alt");
        if (_modifiers.Overlaps([0x10u, 0xA0u, 0xA1u])) parts.Add("Shift");
        if (_modifiers.Overlaps([0x5Bu, 0x5Cu])) parts.Add("Win");
        var cancel = key == "Escape" && parts.Count == 0;
        parts.Add(key);
        var chord = cancel ? "" : string.Join("+", parts);
        _dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => { if (!_disposed) _recorded(chord); }));
    }

    public void Dispose()
    {
        lock (_stateGate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_keyboard is null || _consumedKeys.Count == 0) StopKeyboard();
            else _ = StopKeyboardAfterReleaseTimeout();
        }
        Interlocked.Exchange(ref _mouse, null)?.Dispose();
    }

    private void StopKeyboard() => Interlocked.Exchange(ref _keyboard, null)?.Dispose();

    private async Task StopKeyboardAfterReleaseTimeout()
    {
        // Give consumed presses time to release after the editor has closed.
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        StopKeyboard();
    }
}
